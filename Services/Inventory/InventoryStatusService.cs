using MarketplaceSync.Web.Data;
using MarketplaceSync.Web.Models.Inventory;
using MarketplaceSync.Web.Models.Orders;
using MarketplaceSync.Web.Models.Purchasing;
using MarketplaceSync.Services.MercadoLibre;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceSync.Services.Inventory;

/// <summary>Reserved: ya vendidas y por enviar (siguen en tu bodega). InTransit: compradas y sin recibir.</summary>
public sealed record StockStatus(int Reserved, int InTransit);

/// <summary>
/// Dónde está cada pieza. Lo disponible es <c>ProductVariant.Stock</c> (lo único que se publica); lo vendido sin enviar ya se
/// descontó de ahí, lo dañado se aparta en <c>DamagedStock</c> y lo que viene en camino se suma al recibir.
/// </summary>
public sealed class InventoryStatusService
{
    private readonly AppDbContext _context;
    private readonly InventoryLotService _lots;
    private readonly IStockSyncScheduler _stockSync;

    public InventoryStatusService(AppDbContext context, InventoryLotService lots, IStockSyncScheduler stockSync)
    {
        _context = context;
        _lots = lots;
        _stockSync = stockSync;
    }

    public async Task<IReadOnlyDictionary<int, StockStatus>> GetAsync(Guid org, CancellationToken cancellationToken = default)
    {
        // Lo que de verdad se descontó por cada pedido pendiente de enviar.
        var toShip = SalesOrderShippingQueries.ToShip(_context.SalesOrders.AsNoTracking().Where(o => o.OrganizationId == org)).Select(o => o.Id);
        var reserved = await _context.InventoryMovements.AsNoTracking()
            .Where(m => m.OrganizationId == org && m.SalesOrderId != null && toShip.Contains(m.SalesOrderId.Value))
            .GroupBy(m => m.ProductVariantId)
            .Select(g => new { g.Key, Units = -g.Sum(m => m.QuantityDelta) })
            .ToDictionaryAsync(x => x.Key, x => Math.Max(0, x.Units), cancellationToken);

        var transit = new Dictionary<int, int>();
        void Add(int variantId, int units) => transit[variantId] = transit.GetValueOrDefault(variantId) + units;

        foreach (var item in await _context.SupplyTripItems.AsNoTracking()
                     .Where(i => i.SupplyTrip.OrganizationId == org && i.SupplyTrip.Status == SupplyTripStatus.Planning && i.ProductVariantId != null)
                     .GroupBy(i => i.ProductVariantId!.Value).Select(g => new { g.Key, Units = g.Sum(i => i.Quantity) }).ToListAsync(cancellationToken))
            Add(item.Key, item.Units);

        // Una lista de compra que ya es viaje se cuenta en el viaje; un recomendado, en su propia compra.
        foreach (var item in await _context.PurchaseListItems.AsNoTracking()
                     .Where(i => i.PurchaseList.OrganizationId == org && i.PurchaseList.Status == "approved" && i.ProductVariantId != null && i.CandidateId == null &&
                                 !_context.SupplyTrips.Any(t => t.OrganizationId == org && t.PurchaseListId == i.PurchaseListId))
                     .GroupBy(i => i.ProductVariantId!.Value).Select(g => new { g.Key, Units = g.Sum(i => i.Quantity) }).ToListAsync(cancellationToken))
            Add(item.Key, item.Units);

        foreach (var item in await _context.PurchaseCandidates.AsNoTracking()
                     .Where(c => c.OrganizationId == org && c.Status == PurchaseCandidateStatus.Purchased && c.ProductId != null && c.PurchasedQuantity > 0)
                     .Select(c => new { Units = c.PurchasedQuantity!.Value, Variants = c.Product!.Variants.Where(v => v.IsActive).Select(v => v.Id).Take(2).ToList() })
                     .ToListAsync(cancellationToken))
            if (item.Variants.Count == 1)
                Add(item.Variants[0], item.Units);

        return reserved.Keys.Union(transit.Keys).ToDictionary(id => id, id => new StockStatus(reserved.GetValueOrDefault(id), transit.GetValueOrDefault(id)));
    }

    /// <summary>
    /// damage: aparta piezas disponibles como dañadas. recover: las regresa a disponibles. discard: las quita para siempre.
    /// Regresa (mensaje, error).
    /// </summary>
    public async Task<(string? Message, string? Error)> MoveDamagedAsync(Guid org, int variantId, int units, string action, string? notes, string? userId,
        CancellationToken cancellationToken = default)
    {
        if (units is < 1 or > 1_000_000)
            return (null, "Escribe cuántas piezas.");
        if (action is not ("damage" or "recover" or "discard"))
            return (null, "Elige qué pasó con las piezas.");

        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        await _context.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM "ProductVariants" WHERE "Id" = {variantId} FOR UPDATE""", cancellationToken);
        var variant = await _context.ProductVariants.FirstOrDefaultAsync(v => v.Id == variantId && v.OrganizationId == org, cancellationToken)
                      ?? throw new KeyNotFoundException();
        await _context.Entry(variant).ReloadAsync(cancellationToken);

        if (action == "damage" && units > variant.Stock)
            return (null, $"Solo hay {Math.Max(0, variant.Stock)} disponibles de {variant.Sku}.");
        if (action != "damage" && units > variant.DamagedStock)
            return (null, $"Solo hay {variant.DamagedStock} dañadas de {variant.Sku}.");

        var delta = action switch { "damage" => -units, "recover" => units, _ => 0 };
        variant.Stock += delta;
        variant.DamagedStock += action == "damage" ? units : -units;
        variant.UpdatedAt = DateTime.UtcNow;
        await _lots.ApplyAsync(org, variant.Id, delta, null, null, "Dañadas", cancellationToken);
        var reason = string.IsNullOrWhiteSpace(notes) ? "" : ": " + notes.Trim();
        var text = action switch
        {
            "damage" => $"{units} apartadas por daño",
            "recover" => $"{units} dañadas vuelven a estar disponibles",
            _ => $"{units} dañadas dadas de baja"
        } + reason;
        _context.InventoryMovements.Add(new InventoryMovement
        {
            OrganizationId = org,
            ProductVariantId = variant.Id,
            Type = action switch { "damage" => "Damaged", "recover" => "DamageRecovered", _ => "DamageWriteOff" },
            QuantityDelta = delta,
            StockAfter = variant.Stock,
            Notes = text.Length > 500 ? text[..500] : text,
            CreatedByUserId = userId,
            CreatedAt = DateTime.UtcNow
        });
        await _context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (delta != 0)
            _stockSync.RequestPush(new[] { variant.ProductId });
        return ($"{variant.Sku}: {text}. Quedan {variant.Stock} disponibles y {variant.DamagedStock} dañadas." +
                (delta != 0 ? " Mercado Libre se actualiza en unos segundos." : ""), null);
    }
}
