using System.Net;
using MarketplaceSync.Services.Inventory;
using MarketplaceSync.Services.MercadoLibre;
using MarketplaceSync.Web.Data;
using MarketplaceSync.Web.Models;
using MarketplaceSync.Web.Models.Marketplace;
using MarketplaceSync.Web.Models.Orders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MarketplaceSync.Tests;

/// <summary>Toda venta de un producto que controla la app se descuenta una sola vez, traiga o no SKU.</summary>
[Collection("db")]
public sealed class InventoryTests
{
    private readonly TestDatabase _db;
    public InventoryTests(TestDatabase db) => _db = db;

    private static InventoryService Service(AppDbContext context, FakeStockSync? push = null) =>
        new(context, NullLogger<InventoryService>.Instance, push ?? new FakeStockSync(), new InventoryLotService(context));

    private async Task<int> AddSkuAsync(Shop shop, string sku, int stock = 3, DateTime? createdAt = null, bool active = true)
    {
        await using var context = _db.NewContext();
        var variant = new ProductVariant
        {
            OrganizationId = shop.Org, ProductId = shop.Product, Sku = sku, Stock = stock, IsActive = active,
            CreatedAt = createdAt ?? DateTime.UtcNow.AddDays(-1)
        };
        context.Add(variant);
        await context.SaveChangesAsync();
        return variant.Id;
    }

    private async Task<int> AddOrderAsync(Shop shop, string? sku = null, int quantity = 1, string status = "paid",
        string? variationId = null, DateTime? reviewedAt = null, int lines = 1)
    {
        await using var context = _db.NewContext();
        var order = new SalesOrder
        {
            OrganizationId = shop.Org, MarketplaceAccountId = shop.Account, ExternalOrderId = Guid.NewGuid().ToString("N"),
            Status = status, DateCreated = DateTime.UtcNow, LastUpdated = DateTime.UtcNow, InventoryReconciledAt = reviewedAt
        };
        for (var i = 0; i < lines; i++)
            order.Items.Add(new SalesOrderItem { ExternalItemId = shop.ItemId, ExternalVariationId = variationId, SellerSku = sku, Quantity = quantity, UnitPrice = 1200m, Title = "Balatas" });
        context.Add(order);
        await context.SaveChangesAsync();
        return order.Id;
    }

    private async Task ReconcileAsync(int orderId, string? status = null)
    {
        await using var context = _db.NewContext();
        if (status is not null)
        {
            // Como al sincronizar: el pedido vuelve de Mercado Libre, otra vez sin SKU.
            var order = await context.SalesOrders.Include(o => o.Items).SingleAsync(o => o.Id == orderId);
            order.Status = status;
            order.LastUpdated = DateTime.UtcNow.AddMinutes(1);
            foreach (var item in order.Items) item.SellerSku = null;
            await context.SaveChangesAsync();
        }
        await Service(context).ReconcileOrderAsync(orderId);
    }

    private async Task<int> StockAsync(int variantId)
    {
        await using var context = _db.NewContext();
        return await context.ProductVariants.Where(v => v.Id == variantId).Select(v => v.Stock).SingleAsync();
    }

    private async Task<SalesOrder> OrderAsync(int id)
    {
        await using var context = _db.NewContext();
        return await context.SalesOrders.Include(o => o.Items).SingleAsync(o => o.Id == id);
    }

    [Fact]
    public async Task Venta_sin_SKU_se_descuenta_por_la_publicacion()
    {
        var shop = await _db.NewShopAsync();
        var variant = await AddSkuAsync(shop, "ML-1");
        var order = await AddOrderAsync(shop);

        await ReconcileAsync(order);

        Assert.Equal(2, await StockAsync(variant));
        var saved = await OrderAsync(order);
        Assert.Equal("ML-1", saved.Items.Single().SellerSku);
        Assert.Null(saved.InventoryIssue);
    }

    [Fact]
    public async Task Volver_a_sincronizar_no_descuenta_dos_veces_y_cancelar_regresa_la_pieza()
    {
        var shop = await _db.NewShopAsync();
        var variant = await AddSkuAsync(shop, "ML-2");
        var order = await AddOrderAsync(shop);

        await ReconcileAsync(order);
        await ReconcileAsync(order, "paid");
        await ReconcileAsync(order, "paid");
        Assert.Equal(2, await StockAsync(variant));

        await ReconcileAsync(order, "cancelled");
        await ReconcileAsync(order, "cancelled");
        Assert.Equal(3, await StockAsync(variant));
    }

    [Fact]
    public async Task Dos_renglones_de_la_misma_pieza_se_suman()
    {
        var shop = await _db.NewShopAsync();
        var variant = await AddSkuAsync(shop, "ML-3", stock: 10);
        var order = await AddOrderAsync(shop, quantity: 2, lines: 2);

        await ReconcileAsync(order);
        await ReconcileAsync(order, "paid");

        Assert.Equal(6, await StockAsync(variant));
    }

    [Fact]
    public async Task El_SKU_del_pedido_tiene_prioridad()
    {
        var shop = await _db.NewShopAsync();
        var red = await AddSkuAsync(shop, "ROJO");
        var blue = await AddSkuAsync(shop, "AZUL");
        var order = await AddOrderAsync(shop, sku: "azul");

        await ReconcileAsync(order);

        Assert.Equal(3, await StockAsync(red));
        Assert.Equal(2, await StockAsync(blue));
    }

    [Fact]
    public async Task Variante_publicada_se_liga_por_su_variacion()
    {
        var shop = await _db.NewShopAsync();
        var red = await AddSkuAsync(shop, "R");
        var blue = await AddSkuAsync(shop, "B");
        await using (var context = _db.NewContext())
        {
            context.AddRange(
                new MarketplacePublicationVariant { MarketplacePublicationId = shop.Publication, ProductVariantId = red, ExternalVariationId = "111" },
                new MarketplacePublicationVariant { MarketplacePublicationId = shop.Publication, ProductVariantId = blue, ExternalVariationId = "222" });
            await context.SaveChangesAsync();
        }

        await ReconcileAsync(await AddOrderAsync(shop, variationId: "222"));

        Assert.Equal(3, await StockAsync(red));
        Assert.Equal(2, await StockAsync(blue));
    }

    [Fact]
    public async Task Si_no_se_sabe_que_SKU_se_vendio_no_adivina_y_lo_avisa()
    {
        var shop = await _db.NewShopAsync();
        var a = await AddSkuAsync(shop, "A1");
        var b = await AddSkuAsync(shop, "B1");
        var order = await AddOrderAsync(shop);

        await ReconcileAsync(order);

        Assert.Equal(3, await StockAsync(a));
        Assert.Equal(3, await StockAsync(b));
        Assert.Contains("Balatas", (await OrderAsync(order)).InventoryIssue);
    }

    [Fact]
    public async Task Producto_que_controla_Mercado_Libre_no_genera_aviso()
    {
        var shop = await _db.NewShopAsync();
        var order = await AddOrderAsync(shop);
        await ReconcileAsync(order);
        Assert.Null((await OrderAsync(order)).InventoryIssue);
    }

    [Fact]
    public async Task Venta_anterior_al_SKU_no_se_resta_otra_vez()
    {
        var shop = await _db.NewShopAsync();
        var variant = await AddSkuAsync(shop, "ML-4", createdAt: DateTime.UtcNow.AddHours(1));
        await ReconcileAsync(await AddOrderAsync(shop));
        await ReconcileAsync(await AddOrderAsync(shop, sku: "ML-4"));
        Assert.Equal(3, await StockAsync(variant));
    }

    [Fact]
    public async Task Venta_ya_revisada_antes_de_esta_version_no_cambia_el_stock_corregido_a_mano()
    {
        var shop = await _db.NewShopAsync();
        var variant = await AddSkuAsync(shop, "ML-5");
        await ReconcileAsync(await AddOrderAsync(shop, reviewedAt: DateTime.UtcNow));
        Assert.Equal(3, await StockAsync(variant));
    }

    // ── Controlar desde la app ──

    private AppStockControlService Control(AppDbContext context, FakeHttp http) =>
        new(context, new FakeAuth(), http,
            new MercadoLibreListingClient(http, NullLogger<MercadoLibreListingClient>.Instance, FakeHttp.Configuration),
            NullLogger<AppStockControlService>.Instance);

    [Fact]
    public async Task Controlar_desde_la_app_guarda_el_SKU_en_Mercado_Libre_y_usa_el_stock_de_ese_momento()
    {
        var shop = await _db.NewShopAsync();
        var http = new FakeHttp(_ => (HttpStatusCode.OK, new { id = shop.ItemId, available_quantity = 7, attributes = Array.Empty<object>() }));
        await using var context = _db.NewContext();

        var result = await Control(context, http).StartAsync(shop.Org, shop.Publication);

        Assert.True(result!.Ok, result.Message);
        var put = Assert.Single(http.Writes);
        Assert.Contains("SELLER_SKU", put.Body);
        Assert.Contains($"ML-{shop.ItemId}", put.Body);
        Assert.Equal(7, (await context.ProductVariants.SingleAsync(v => v.ProductId == shop.Product)).Stock);
    }

    [Fact]
    public async Task Si_la_publicacion_ya_tiene_SKU_se_respeta()
    {
        var shop = await _db.NewShopAsync();
        var http = new FakeHttp(_ => (HttpStatusCode.OK, new { available_quantity = 2, attributes = new[] { new { id = "SELLER_SKU", value_name = "MI-SKU" } } }));
        await using var context = _db.NewContext();

        Assert.True((await Control(context, http).StartAsync(shop.Org, shop.Publication))!.Ok);

        Assert.Empty(http.Writes);
        Assert.Equal("MI-SKU", (await context.ProductVariants.SingleAsync(v => v.ProductId == shop.Product)).Sku);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_Mercado_Libre_no_acepta_el_SKU_o_hay_variantes_no_cambia_nada(bool hasVariations)
    {
        var shop = await _db.NewShopAsync();
        var http = new FakeHttp(call => call.Method == "PUT"
            ? (HttpStatusCode.BadRequest, new { message = "no" })
            : (HttpStatusCode.OK, new { available_quantity = 2, variations = hasVariations ? new[] { new { id = 1 } } : Array.Empty<object>() }));
        await using var context = _db.NewContext();

        var result = await Control(context, http).StartAsync(shop.Org, shop.Publication);

        Assert.False(result!.Ok);
        Assert.Contains("No se cambió nada", result.Message);
        Assert.False(await context.ProductVariants.AnyAsync(v => v.ProductId == shop.Product));
    }

    [Fact]
    public async Task Otro_negocio_no_puede_controlar_la_publicacion()
    {
        var shop = await _db.NewShopAsync();
        var http = new FakeHttp(_ => (HttpStatusCode.OK, new { }));
        await using var context = _db.NewContext();
        Assert.Null(await Control(context, http).StartAsync(Guid.NewGuid(), shop.Publication));
        Assert.Empty(http.Calls);
    }

    // ── No reponer lo que se acaba de vender ──

    private sealed class NoFees : MarketplaceSync.Services.Interfaces.IMercadoLibreFeeService
    {
        public Task<MarketplaceSync.Services.Interfaces.MercadoLibreFeeEstimate> EstimateAsync(string accessToken, string categoryId, decimal price,
            string currencyId, string listingTypeId, CancellationToken cancellationToken = default) => throw new HttpRequestException("sin comisión");
    }

    [Fact]
    public async Task Una_venta_sin_procesar_no_repone_el_stock_en_Mercado_Libre()
    {
        var shop = await _db.NewShopAsync();
        await AddSkuAsync(shop, "ML-6"); // la app cree que hay 3
        var remote = 2;                  // en Mercado Libre se vendió 1
        var http = new FakeHttp(call => call.Path.Contains("/items/search")
            ? (HttpStatusCode.OK, new { results = call.Path.Contains("status=active") ? new[] { shop.ItemId } : Array.Empty<string>(), paging = new { total = 1 } })
            : (HttpStatusCode.OK, new[] { new { code = 200, body = new { id = shop.ItemId, status = "active", price = 1200, available_quantity = remote } } }));

        async Task SyncAsync()
        {
            await using var context = _db.NewContext();
            await new MercadoLibreListingSyncService(context, http, new FakeAuth(), new NoFees(), FakeHttp.Configuration,
                NullLogger<MercadoLibreListingSyncService>.Instance).SyncOrganizationAsync(shop.Org);
        }

        await SyncAsync();
        await SyncAsync(); // los pedidos aún no se revisan después de ver la baja
        Assert.Empty(http.Writes);

        // Pedidos al día y sin venta que lo explique: ahora sí manda el inventario de la app.
        await using (var context = _db.NewContext())
        {
            (await context.MarketplaceAccounts.SingleAsync(a => a.Id == shop.Account)).LastOrdersSyncAt = DateTime.UtcNow;
            await context.SaveChangesAsync();
        }
        await SyncAsync();
        Assert.Contains("3", Assert.Single(http.Writes).Body);
    }

    [Fact]
    public void Con_los_pedidos_fallando_no_se_sube_stock()
    {
        var now = DateTime.UtcNow;
        Assert.False(MercadoLibreListingSyncService.CanRaiseStock(new MarketplaceAccount { LastOrdersSyncAt = now, LastOrdersSyncError = "HTTP 500" }, 2, 2, now.AddMinutes(-30)));
        Assert.False(MercadoLibreListingSyncService.CanRaiseStock(new MarketplaceAccount { LastOrdersSyncAt = now.AddHours(-2) }, 2, 2, now.AddHours(-3)));
        Assert.False(MercadoLibreListingSyncService.CanRaiseStock(new MarketplaceAccount(), 2, 2, null));
        Assert.True(MercadoLibreListingSyncService.CanRaiseStock(new MarketplaceAccount { LastOrdersSyncAt = now }, 2, 2, now.AddMinutes(-30)));
    }
}
