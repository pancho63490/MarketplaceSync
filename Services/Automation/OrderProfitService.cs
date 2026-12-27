using System.Net.Http.Headers;
using System.Text.Json;
using MarketplaceSync.Services.Interfaces;
using MarketplaceSync.Web.Data;
using MarketplaceSync.Web.Models.Orders;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceSync.Services.Automation;

/// <summary>
/// Ganancia de cada venta pagada: cobrado − comisión real (sale_fee del pedido) − envío real que pagó el vendedor
/// (GET /shipments/{id}/costs) − retención de ISR e IVA (tasa de Costos de cruce: con o sin RFC) − costo puesto en Juárez.
/// El envío y la retención se ajustan unos días; el costo del producto queda fijo desde el primer cálculo.
/// </summary>
public sealed class OrderProfitService
{
    private const int BatchSize = 40;
    private static readonly TimeSpan Settle = TimeSpan.FromDays(10);

    private readonly AppDbContext _context;
    private readonly IMercadoLibreAuthService _auth;
    private readonly ICrossBorderPricingService _pricing;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<OrderProfitService> _logger;

    public OrderProfitService(
        AppDbContext context,
        IMercadoLibreAuthService auth,
        ICrossBorderPricingService pricing,
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILogger<OrderProfitService> logger)
    {
        _context = context;
        _auth = auth;
        _pricing = pricing;
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _logger = logger;
    }

    private string ApiBase => _configuration["MercadoLibre:ApiBaseUrl"] is { Length: > 0 } b ? b.TrimEnd('/') : "https://api.mercadolibre.com";

    /// <summary>Calcula las ventas pendientes (nuevas o recientes). Regresa cuántas actualizó.</summary>
    public async Task<int> ComputePendingAsync(Guid org, CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var recalcBefore = now.AddHours(-12);
        var orders = await _context.SalesOrders
            .Include(o => o.Items)
            .Where(o => o.OrganizationId == org && o.Status == "paid" &&
                        (o.ProfitComputedAt == null ||
                         (o.DateCreated >= now - Settle && o.ProfitComputedAt < recalcBefore) ||
                         // Se vendió sin costo y ya se capturó el de todas sus piezas.
                         (o.ProductCostMxn == null && o.Items.Any() && o.Items.All(i => _context.MarketplacePublications.Any(p =>
                             p.Product.OrganizationId == org && p.ExternalItemId == i.ExternalItemId &&
                             (p.Product.RealLandedCostMxn > 0 ||
                              (p.Product.SourcePrice > 0 && p.Product.SourceMarketplace != "MercadoLibre" &&
                               p.Product.SourceMarketplace != "MercadoLibreInsights")))))))
            .OrderByDescending(o => o.DateCreated)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);
        if (orders.Count == 0)
            return 0;

        // Un carrito son varios pedidos en un solo envío: se calculan juntos para repartir ese costo una sola vez.
        var shipments = orders.Where(o => !string.IsNullOrWhiteSpace(o.ShippingId)).Select(o => o.ShippingId!).Distinct().ToList();
        var loaded = orders.Select(o => o.Id).ToList();
        orders.AddRange(await _context.SalesOrders
            .Include(o => o.Items)
            .Where(o => o.OrganizationId == org && o.Status == "paid" && o.ShippingId != null &&
                        shipments.Contains(o.ShippingId) && !loaded.Contains(o.Id))
            .ToListAsync(cancellationToken));

        var settings = await _pricing.GetOrCreateSettingsAsync(org, cancellationToken);
        var items = orders.SelectMany(o => o.Items).ToList();
        var landed = await LandedCostsAsync(org, items, settings, cancellationToken);
        var real = await RealCostItemsAsync(org, items, cancellationToken);
        var tokens = new Dictionary<int, string?>();

        foreach (var group in orders.GroupBy(o => (o.MarketplaceAccountId, Shipment: string.IsNullOrWhiteSpace(o.ShippingId) ? "order:" + o.Id : o.ShippingId!)))
        {
            var order = group.First();
            if (!tokens.TryGetValue(order.MarketplaceAccountId, out var token))
            {
                try { token = await _auth.GetValidAccessTokenAsync(org, order.MarketplaceAccountId); }
                catch (Exception exception) { _logger.LogWarning(exception, "No token for profit of account {Account}.", order.MarketplaceAccountId); token = null; }
                tokens[order.MarketplaceAccountId] = token;
            }

            decimal? shipping = null;
            if (token is not null && !string.IsNullOrWhiteSpace(order.ShippingId))
                shipping = await SellerShippingCostAsync(token, order.ShippingId!, cancellationToken);

            ComputeShipment(group.OrderBy(o => o.Id).ToList(), landed, settings, shipping, real);
        }

        await _context.SaveChangesAsync(cancellationToken);
        return orders.Count;
    }

    /// <summary>Las ventas de un mismo envío: el costo del envío se reparte según lo cobrado en cada una.</summary>
    public static void ComputeShipment(
        IReadOnlyList<SalesOrder> orders,
        IReadOnlyDictionary<string, decimal?> landedByItem,
        MarketplaceSync.Web.Models.CrossBorder.CrossBorderSettings settings,
        decimal? realShipping,
        IReadOnlySet<string>? realCostItems = null)
    {
        // Sin dato de Mercado Libre se estima un solo envío, si alguna de las ventas lo lleva.
        var total = realShipping ?? orders.Max(o => EstimatedShipping(o, settings));
        var charged = orders.Sum(o => o.TotalAmount);
        var left = total;
        for (var i = 0; i < orders.Count; i++)
        {
            var share = i == orders.Count - 1 ? left
                : Math.Round(charged > 0 ? total * orders[i].TotalAmount / charged : total / orders.Count, 2);
            left -= share;
            Compute(orders[i], landedByItem, settings, share, realShipping.HasValue, realCostItems);
        }
    }

    private static decimal EstimatedShipping(SalesOrder order, MarketplaceSync.Web.Models.CrossBorder.CrossBorderSettings settings) =>
        order.TotalAmount >= 299m && order.ShippingId is not null ? settings.EstimatedShippingMxn : 0m;

    /// <summary>La cuenta de una venta con la parte del envío que le toca.</summary>
    private static void Compute(
        SalesOrder order,
        IReadOnlyDictionary<string, decimal?> landedByItem,
        MarketplaceSync.Web.Models.CrossBorder.CrossBorderSettings settings,
        decimal shipping,
        bool shippingIsReal,
        IReadOnlySet<string>? realCostItems)
    {
        var fees = order.Items.Sum(i => (i.SaleFee ?? 0) * i.Quantity);
        var tax = Math.Round(order.TotalAmount * settings.PlatformTaxWithholdingPercent / 100m, 2);

        decimal? cost = 0m;
        foreach (var item in order.Items)
        {
            var unit = landedByItem.GetValueOrDefault(item.ExternalItemId);
            if (unit is null) { cost = null; break; }
            cost += unit.Value * item.Quantity;
        }

        order.SellerShippingCostMxn = shipping;
        order.ShippingCostIsReal = shippingIsReal;
        order.TaxWithheldMxn = tax;
        var costIsReal = cost is not null && realCostItems is not null && order.Items.All(i => realCostItems.Contains(i.ExternalItemId));
        if (cost is not null && (order.ProductCostMxn is null || (costIsReal && order.ProductCostIsReal != true)))
        {
            order.ProductCostMxn = Math.Round(cost.Value, 2);
            order.ProductCostIsReal = costIsReal;
            order.CostUsdToMxnRate = settings.UsdToMxnRate;
        }
        order.RealProfitMxn = order.ProductCostMxn is { } known ? Math.Round(order.TotalAmount - fees - shipping - tax - known, 2) : null;
        order.ProfitComputedAt = DateTime.UtcNow;
    }

    /// <summary>Costo puesto en Juárez por pieza, por número de publicación MLM (null = sin costo capturado).</summary>
    public async Task<Dictionary<string, decimal?>> LandedCostsAsync(
        Guid org, List<SalesOrderItem> items, MarketplaceSync.Web.Models.CrossBorder.CrossBorderSettings settings, CancellationToken cancellationToken)
    {
        var itemIds = items.Select(i => i.ExternalItemId).Distinct().ToList();
        var products = await _context.MarketplacePublications.AsNoTracking()
            .Where(p => p.Product.OrganizationId == org && p.ExternalItemId != null && itemIds.Contains(p.ExternalItemId))
            .Select(p => new { p.ExternalItemId, p.Product.SourcePrice, p.Product.SourceCurrency, p.Product.SourceMarketplace, p.Product.RealLandedCostMxn })
            .ToListAsync(cancellationToken);

        var result = new Dictionary<string, decimal?>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in itemIds)
        {
            var product = products.FirstOrDefault(p => string.Equals(p.ExternalItemId, id, StringComparison.OrdinalIgnoreCase));
            result[id] = product is null ? null
                : ProductCost.Landed(product.RealLandedCostMxn, product.SourcePrice, product.SourceCurrency, product.SourceMarketplace, settings, _pricing);
        }
        return result;
    }

    /// <summary>Publicaciones cuyo producto ya tiene el costo real de un viaje.</summary>
    private async Task<HashSet<string>> RealCostItemsAsync(Guid org, List<SalesOrderItem> items, CancellationToken cancellationToken)
    {
        var ids = items.Select(i => i.ExternalItemId).Distinct().ToList();
        return (await _context.MarketplacePublications.AsNoTracking()
            .Where(p => p.Product.OrganizationId == org && p.ExternalItemId != null && ids.Contains(p.ExternalItemId) && p.Product.RealLandedCostMxn > 0)
            .Select(p => p.ExternalItemId!).ToListAsync(cancellationToken)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>El vendedor corrigió el costo del producto: vuelve a fijar el de esta venta con el actual.</summary>
    public async Task<bool> RefreshCostAsync(Guid org, int orderId, CancellationToken cancellationToken = default)
    {
        var order = await _context.SalesOrders.Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.Id == orderId && o.OrganizationId == org && o.Status == "paid", cancellationToken);
        if (order is null || order.ProfitComputedAt is null) return false;
        var settings = await _pricing.GetOrCreateSettingsAsync(org, cancellationToken);
        var items = order.Items.ToList();
        var landed = await LandedCostsAsync(org, items, settings, cancellationToken);
        if (items.Any(i => landed.GetValueOrDefault(i.ExternalItemId) is null)) return false;
        order.ProductCostMxn = null;
        Compute(order, landed, settings, order.SellerShippingCostMxn ?? 0, order.ShippingCostIsReal == true, await RealCostItemsAsync(org, items, cancellationToken));
        await _context.SaveChangesAsync(cancellationToken);
        return true;
    }

    private async Task<decimal?> SellerShippingCostAsync(string token, string shipmentId, CancellationToken cancellationToken)
    {
        try
        {
            var client = _httpClientFactory.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiBase}/shipments/{Uri.EscapeDataString(shipmentId)}/costs");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return null;
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (!document.RootElement.TryGetProperty("senders", out var senders) || senders.ValueKind != JsonValueKind.Array)
                return null;
            decimal total = 0;
            var any = false;
            foreach (var sender in senders.EnumerateArray())
            {
                if (sender.TryGetProperty("cost", out var cost) && cost.ValueKind == JsonValueKind.Number)
                {
                    total += cost.GetDecimal();
                    any = true;
                }
            }
            return any ? Math.Round(total, 2) : null;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "Could not read shipping costs of shipment {Shipment}.", shipmentId);
            return null;
        }
    }
}
