using MarketplaceSync.Services.Interfaces;
using MarketplaceSync.Web.Data;
using MarketplaceSync.Web.Models;
using MarketplaceSync.Web.Models.Inventory;
using MarketplaceSync.Web.Models.Orders;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceSync.Services.Inventory;

public sealed class InventoryService : IInventoryService
{
    private static readonly HashSet<string> FinalCancelledStatuses =
        new(StringComparer.OrdinalIgnoreCase) { "cancelled", "invalid" };

    private readonly AppDbContext _dbContext;
    private readonly ILogger<InventoryService> _logger;

    private readonly MarketplaceSync.Services.MercadoLibre.IStockSyncScheduler _stockSync;
    private readonly InventoryLotService _lots;

    public InventoryService(
        AppDbContext dbContext,
        ILogger<InventoryService> logger,
        MarketplaceSync.Services.MercadoLibre.IStockSyncScheduler stockSync,
        InventoryLotService lots)
    {
        _lots = lots;
        _stockSync = stockSync;
        _dbContext = dbContext;
        _logger = logger;
    }

    public async Task<InventoryReconciliationResult> ReconcileOrderAsync(
        int salesOrderId,
        CancellationToken cancellationToken = default)
    {
        var order = await _dbContext.SalesOrders
            .Include(x => x.Items)
            .SingleAsync(x => x.Id == salesOrderId, cancellationToken);

        var paid = string.Equals(order.Status, "paid", StringComparison.OrdinalIgnoreCase);
        var cancelled = FinalCancelledStatuses.Contains(order.Status);
        if (!paid && !cancelled)
            return new InventoryReconciliationResult(0, 0, 0);

        var currentDeltasByVariant = await _dbContext.InventoryMovements
            .AsNoTracking()
            .Where(x => x.SalesOrderId == order.Id &&
                        (x.Type == "OrderSale" || x.Type == "OrderReversal" || x.Type == "ReturnRestock"))
            .GroupBy(x => x.ProductVariantId)
            .Select(group => new { VariantId = group.Key, Delta = group.Sum(x => x.QuantityDelta) })
            .ToDictionaryAsync(x => x.VariantId, x => x.Delta, cancellationToken);
        // Devoluciones ya registradas (la pieza regresó): un pedido pagado con devolución queda en -cantidad + devuelto,
        // y si después se cancela solo se regresa lo que faltaba.
        var returnedByVariant = await _dbContext.InventoryMovements
            .AsNoTracking()
            .Where(x => x.SalesOrderId == order.Id && x.Type == "ReturnRestock")
            .GroupBy(x => x.ProductVariantId)
            .Select(group => new { VariantId = group.Key, Delta = group.Sum(x => x.QuantityDelta) })
            .ToDictionaryAsync(x => x.VariantId, x => x.Delta, cancellationToken);
        var existingVariantIds = currentDeltasByVariant.Keys.ToArray();
        var variantsById = await _dbContext.ProductVariants
            .Where(x => x.OrganizationId == order.OrganizationId && existingVariantIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, cancellationToken);
        var targetDeltasByVariant = new Dictionary<int, int>();
        var movementsCreated = 0;
        var unitsChanged = 0;
        var firstReview = order.InventoryReconciledAt is null;
        var unmatched = new List<string>();

        foreach (var (item, match) in await MatchItemsAsync(order, cancellationToken))
        {
            if (match.Variant is not { } variant)
            {
                if (match.ControlledByApp)
                    unmatched.Add(item.Title ?? item.ExternalItemId);
                continue;
            }

            if (!currentDeltasByVariant.ContainsKey(variant.Id))
            {
                // El stock con el que nació el SKU ya no incluía las ventas anteriores: descontarlas sería restarlas dos veces.
                if (order.DateCreated < variant.CreatedAt)
                    continue;
                // Una venta que ya se revisó sin SKU no se descuenta después por su cuenta: el stock pudo corregirse a mano.
                if (!match.BySku && !firstReview)
                    continue;
            }

            variantsById[variant.Id] = variant;
            // El resto de la app (devoluciones, empaque, resurtido) reconoce la pieza por su SKU.
            if (!match.BySku)
                item.SellerSku = variant.Sku;
            targetDeltasByVariant[variant.Id] = paid
                ? targetDeltasByVariant.GetValueOrDefault(variant.Id, returnedByVariant.GetValueOrDefault(variant.Id)) - item.Quantity
                : 0;
        }

        var issue = paid && unmatched.Count > 0
            ? "No se descontó del inventario: " + string.Join(", ", unmatched)
            : null;
        order.InventoryIssue = issue is { Length: > 300 } ? issue[..299] + "…" : issue;
        order.InventoryReconciledAt ??= DateTime.UtcNow;

        foreach (var existingVariantId in existingVariantIds)
            targetDeltasByVariant.TryAdd(existingVariantId, 0);

        foreach (var (variantId, targetOrderDelta) in targetDeltasByVariant)
        {
            if (!variantsById.TryGetValue(variantId, out var variant))
                continue;

            var currentOrderDelta = currentDeltasByVariant.GetValueOrDefault(variantId);
            var adjustment = targetOrderDelta - currentOrderDelta;
            if (adjustment == 0)
                continue;

            variant.Stock += adjustment;
            variant.UpdatedAt = DateTime.UtcNow;
            // Venta: sale primero lo que caduca antes. Cancelación: regresa a ese mismo lote.
            await _lots.ApplyAsync(order.OrganizationId, variant.Id, adjustment, null, null, "Venta", cancellationToken);
            var movementType = adjustment < 0 ? "OrderSale" : "OrderReversal";
            var referenceKey = string.Join(':',
                "order",
                order.MarketplaceAccountId,
                order.ExternalOrderId,
                variant.Id,
                order.LastUpdated.Ticks,
                targetOrderDelta);

            _dbContext.InventoryMovements.Add(new InventoryMovement
            {
                OrganizationId = order.OrganizationId,
                ProductVariantId = variant.Id,
                SalesOrderId = order.Id,
                Type = movementType,
                QuantityDelta = adjustment,
                StockAfter = variant.Stock,
                ReferenceKey = referenceKey,
                Notes = $"Pedido Mercado Libre #{order.ExternalOrderId}",
                CreatedAt = DateTime.UtcNow
            });
            movementsCreated++;
            unitsChanged += adjustment;
        }

        await _dbContext.SaveChangesAsync(cancellationToken);
        if (movementsCreated > 0)
        {
            _stockSync.RequestPush(targetDeltasByVariant.Keys
                .Where(variantsById.ContainsKey)
                .Select(id => variantsById[id].ProductId));
        }

        if (unmatched.Count > 0)
        {
            _logger.LogWarning(
                "Order {SalesOrderId} has {Unmatched} item(s) controlled by the app without a matching SKU.",
                order.Id,
                unmatched.Count);
        }

        return new InventoryReconciliationResult(movementsCreated, unitsChanged, unmatched.Count);
    }

    /// <summary>Con qué SKU se liga una pieza vendida. ControlledByApp: el producto sí lleva inventario en la app.</summary>
    private sealed record ItemMatch(ProductVariant? Variant, bool BySku, bool ControlledByApp);

    /// <summary>
    /// Liga cada pieza del pedido con su SKU: 1) el SKU que manda Mercado Libre, 2) la variación publicada,
    /// 3) la publicación, si su producto tiene un solo SKU activo. Si hay varios SKU y no se sabe cuál, no se adivina.
    /// </summary>
    private async Task<List<(SalesOrderItem Item, ItemMatch Match)>> MatchItemsAsync(SalesOrder order, CancellationToken cancellationToken)
    {
        var items = order.Items.Where(x => x.Quantity > 0).ToList();
        var skus = items.Where(x => !string.IsNullOrWhiteSpace(x.SellerSku))
            .Select(x => x.SellerSku!.Trim().ToUpperInvariant()).Distinct().ToArray();
        var bySku = (await _dbContext.ProductVariants
                .Where(x => x.OrganizationId == order.OrganizationId && skus.Contains(x.Sku.ToUpper()))
                .ToListAsync(cancellationToken))
            .GroupBy(x => x.Sku, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var itemIds = items.Select(x => x.ExternalItemId).Distinct().ToArray();
        var publications = await _dbContext.MarketplacePublications
            .Include(x => x.Product).ThenInclude(x => x.Variants)
            .Include(x => x.Variants)
            .Where(x => x.Product.OrganizationId == order.OrganizationId && x.Marketplace == "MercadoLibre" &&
                        x.ExternalItemId != null && itemIds.Contains(x.ExternalItemId))
            .ToListAsync(cancellationToken);

        return items.Select(item =>
        {
            if (!string.IsNullOrWhiteSpace(item.SellerSku) && bySku.TryGetValue(item.SellerSku.Trim(), out var variant))
                return (item, new ItemMatch(variant, true, true));

            var publication = publications.FirstOrDefault(x => string.Equals(x.ExternalItemId, item.ExternalItemId, StringComparison.OrdinalIgnoreCase));
            if (publication is null)
                return (item, new ItemMatch(null, false, false));

            var active = publication.Product.Variants.Where(x => x.IsActive).ToList();
            if (!string.IsNullOrWhiteSpace(item.ExternalVariationId))
            {
                var link = publication.Variants.FirstOrDefault(x => x.ExternalVariationId == item.ExternalVariationId);
                if (link is not null && publication.Product.Variants.FirstOrDefault(x => x.Id == link.ProductVariantId) is { } linked)
                    return (item, new ItemMatch(linked, false, true));
            }

            // Con variaciones en Mercado Libre, un solo SKU no dice cuál se vendió.
            return active.Count == 1 && string.IsNullOrWhiteSpace(item.ExternalVariationId)
                ? (item, new ItemMatch(active[0], false, true))
                : (item, new ItemMatch(null, false, active.Any(x => x.CreatedAt <= order.DateCreated)));
        }).ToList();
    }
}
