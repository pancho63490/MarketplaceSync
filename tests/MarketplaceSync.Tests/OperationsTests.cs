using MarketplaceSync.Services.CrossBorder;
using MarketplaceSync.Services.Interfaces;
using MarketplaceSync.Services.Inventory;
using MarketplaceSync.Services.Products;
using MarketplaceSync.Services.Publishing;
using MarketplaceSync.Web.Data;
using MarketplaceSync.Web.Models;
using MarketplaceSync.Web.Models.Inventory;
using MarketplaceSync.Web.Models.Orders;
using MarketplaceSync.Web.Models.Purchasing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MarketplaceSync.Tests;

/// <summary>Fase 2: vista previa, rechazos, variantes separadas, estados del inventario y productos repetidos.</summary>
[Collection("db")]
public sealed class OperationsTests
{
    private readonly TestDatabase _db;
    public OperationsTests(TestDatabase db) => _db = db;

    private sealed class NoFees : IMercadoLibreFeeService
    {
        public Task<MercadoLibreFeeEstimate> EstimateAsync(string accessToken, string categoryId, decimal price, string currencyId, string listingTypeId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new MercadoLibreFeeEstimate(price * 0.18m, 18m, 0m, "MXN", listingTypeId));
    }

    private static InventoryStatusService Status(AppDbContext context, FakeStockSync sync) => new(context, new InventoryLotService(context), sync);

    /// <summary>Producto sin publicar, con un SKU por cada (atributos, piezas).</summary>
    private async Task<Product> ProductAsync(Guid org, int? account, params (string Attributes, int Stock)[] skus)
    {
        await using var context = _db.NewContext();
        var product = new Product
        {
            OrganizationId = org, Title = "Calaveras Jetta", SourceMarketplace = "eBay", SourceProductId = "111", SourceUrl = "https://www.ebay.com/itm/111",
            SourcePrice = 40m, SourceCurrency = "USD", Brand = "VLAND", Model = "YAB-0215"
        };
        foreach (var (attributes, stock) in skus)
            product.Variants.Add(new ProductVariant { OrganizationId = org, Sku = "S-" + Guid.NewGuid().ToString("N")[..8], AttributesJson = attributes, Stock = stock });
        if (account is not null)
            product.MarketplacePublications.Add(new() { Product = product, MarketplaceAccountId = account, Price = 1200m, CategoryId = "MLM1", AttributesJson = "[]" });
        context.Add(product);
        await context.SaveChangesAsync();
        foreach (var variant in product.Variants.Where(v => v.Stock > 0))
            context.InventoryMovements.Add(new InventoryMovement { OrganizationId = org, ProductVariantId = variant.Id, Type = "PurchaseReceipt", QuantityDelta = variant.Stock, StockAfter = variant.Stock });
        await context.SaveChangesAsync();
        return product;
    }

    private async Task<PublishReview> ReviewAsync(Shop shop, decimal price, bool ownStock = true, Action<Product>? change = null)
    {
        await using var context = _db.NewContext();
        var product = await context.Products.SingleAsync(p => p.Id == shop.Product);
        product.PhotoCheck = "ok";
        change?.Invoke(product);
        await context.SaveChangesAsync();
        return await new PublishReviewService(context, new CrossBorderPricingService(context), new NoFees(), NullLogger<PublishReviewService>.Instance)
            .ReviewAsync(shop.Org, product, new PublishDraft("Balatas Delanteras", price, 2, "MLM1", "gold_pro", "https://x/f.jpg", "token", ownStock));
    }

    [Fact]
    public async Task La_vista_previa_cuadra_y_solo_bloquea_si_hay_perdida()
    {
        var shop = await _db.NewShopAsync();
        var good = await ReviewAsync(shop, 3000m);
        // US$40 × 20 × 1.15 = 920; comisión real 18 %; envío 122.50; retención 31.03 %
        Assert.Equal(920m, good.CostMxn);
        Assert.Equal(3000m - 920m - 540m - 122.50m - 930.90m, good.ProfitMxn);
        Assert.False(good.HasBlocks);

        var bad = await ReviewAsync(shop, 1200m);
        Assert.True(bad.ProfitMxn < 0);
        Assert.Contains(bad.Warnings, w => w.Blocks && w.Message.Contains("pierdes"));
    }

    [Fact]
    public async Task Sin_costo_no_inventa_ganancia_y_avisa_si_no_tienes_las_piezas()
    {
        var shop = await _db.NewShopAsync();
        var review = await ReviewAsync(shop, 3000m, ownStock: false, p => p.SourcePrice = null);
        Assert.Null(review.ProfitMxn);
        Assert.True(review.HasBlocks);
        Assert.Contains(review.Warnings, w => !w.Blocks && w.Message.Contains("no están en tu Inventario"));
    }

    [Fact]
    public async Task El_mismo_rechazo_se_junta_y_se_cierra_al_publicar()
    {
        var shop = await _db.NewShopAsync();
        await using var context = _db.NewContext();
        var service = new ListingIncidentService(context);
        await service.RecordAsync(shop.Org, shop.Product, shop.Account, ListingIncidentService.Rejected, "Formulario", "Falta la marca", new string('x', 9000));
        await service.RecordAsync(shop.Org, shop.Product, shop.Account, ListingIncidentService.Rejected, "Piloto con IA", "Falta la marca");
        await service.RecordAsync(shop.Org, shop.Product, shop.Account, ListingIncidentService.Rejected, "Formulario", "Falta el modelo");
        var rows = await context.ListingIncidents.Where(i => i.ProductId == shop.Product).OrderBy(i => i.Id).ToListAsync();
        Assert.Equal(new[] { 2, 1 }, rows.Select(r => r.Times));
        await service.ResolveAsync(shop.Org, shop.Product, shop.Account);
        Assert.Equal(0, await context.ListingIncidents.CountAsync(i => i.ProductId == shop.Product && i.ResolvedAt == null));
    }

    [Fact]
    public async Task Separar_variantes_conserva_SKU_piezas_e_historial()
    {
        var shop = await _db.NewShopAsync();
        var product = await ProductAsync(shop.Org, shop.Account, ("{\"COLOR\":\"Rojo\"}", 3), ("{\"COLOR\":\"Humo\"}", 2));
        await using (var context = _db.NewContext())
        {
            var (ids, error) = await new VariantSplitService(context).SplitAsync(shop.Org, product.Id);
            Assert.Null(error);
            Assert.Equal(2, ids.Count);
        }
        await using var check = _db.NewContext();
        var parts = await check.Products.Include(p => p.Variants).ThenInclude(v => v.InventoryMovements).Include(p => p.MarketplacePublications)
            .Where(p => p.OrganizationId == shop.Org && p.Title == "Calaveras Jetta").OrderBy(p => p.Id).ToListAsync();
        Assert.Equal(2, parts.Count);
        Assert.All(parts, p =>
        {
            var variant = Assert.Single(p.Variants);
            Assert.Single(variant.InventoryMovements);
            Assert.Equal(variant.Stock, Assert.Single(p.MarketplacePublications).Stock);
        });
        // No son repetidos: son colores distintos del mismo anuncio.
        Assert.Empty(await new DuplicateProductService(check, new FakeStockSync()).FindAsync(shop.Org));
        Assert.NotNull((await new VariantSplitService(check).SplitAsync(shop.Org, product.Id)).Error);
    }

    [Fact]
    public async Task Unir_repetidos_suma_piezas_y_conserva_todo_el_historial()
    {
        var shop = await _db.NewShopAsync();
        var first = await ProductAsync(shop.Org, shop.Account, ("{}", 3));
        var second = await ProductAsync(shop.Org, null, ("{}", 1));
        int trip;
        await using (var context = _db.NewContext())
        {
            await context.Products.Where(p => p.Id == first.Id).ExecuteUpdateAsync(u => u.SetProperty(p => p.RealLandedCostMxn, 900m));
            await context.Products.Where(p => p.Id == second.Id).ExecuteUpdateAsync(u => u.SetProperty(p => p.RealLandedCostMxn, 1100m).SetProperty(p => p.SourceGtin, "0123"));
            var item = new SupplyTrip { OrganizationId = shop.Org, Name = "Viaje", Items = { new SupplyTripItem { ProductId = second.Id, ProductVariantId = second.Variants.First().Id, Quantity = 5 } } };
            context.Add(item);
            await context.SaveChangesAsync();
            trip = item.Id;
        }
        await using (var context = _db.NewContext())
        {
            var service = new DuplicateProductService(context, new FakeStockSync());
            var group = Assert.Single(await service.FindAsync(shop.Org));
            Assert.Equal(first.Id, group.Keep.Id);
            Assert.Null(Assert.Single(group.Others).Blocker);
            Assert.Null(await service.MergeAsync(shop.Org, first.Id, second.Id, null));
        }
        await using var check = _db.NewContext();
        Assert.False(await check.Products.AnyAsync(p => p.Id == second.Id));
        var kept = await check.Products.Include(p => p.Variants).ThenInclude(v => v.InventoryMovements).SingleAsync(p => p.Id == first.Id);
        var sku = Assert.Single(kept.Variants);
        Assert.Equal(4, sku.Stock);
        Assert.Equal(4, sku.InventoryMovements.Sum(m => m.QuantityDelta));
        Assert.Equal(950m, kept.RealLandedCostMxn); // (900×3 + 1100×1) ÷ 4
        Assert.Equal("0123", kept.SourceGtin);
        Assert.Equal(sku.Id, (await check.SupplyTripItems.SingleAsync(i => i.SupplyTripId == trip)).ProductVariantId);
        var record = await check.ProductMerges.SingleAsync(m => m.OrganizationId == shop.Org);
        Assert.Contains(second.Variants.First().Sku, record.SnapshotJson);
    }

    [Fact]
    public async Task No_une_dos_publicados_ni_productos_de_otro_negocio()
    {
        var shop = await _db.NewShopAsync();
        var other = await _db.NewShopAsync();
        var a = await ProductAsync(shop.Org, shop.Account, ("{}", 3));
        var b = await ProductAsync(shop.Org, shop.Account, ("{}", 1));
        await using var context = _db.NewContext();
        var service = new DuplicateProductService(context, new FakeStockSync());
        Assert.NotNull(await service.MergeAsync(other.Org, a.Id, b.Id, null));
        Assert.NotNull(await service.MergeAsync(shop.Org, a.Id, shop.Product, null)); // no son el mismo producto
        await context.MarketplacePublications.Where(p => p.ProductId == a.Id).ExecuteUpdateAsync(u => u.SetProperty(p => p.ExternalItemId, "MLMA" + a.Id));
        await context.MarketplacePublications.Where(p => p.ProductId == b.Id).ExecuteUpdateAsync(u => u.SetProperty(p => p.ExternalItemId, "MLMB" + b.Id));
        context.ChangeTracker.Clear();
        Assert.Contains("Los dos tienen publicación", await service.MergeAsync(shop.Org, a.Id, b.Id, null));
        Assert.Equal(3, await context.Products.CountAsync(p => p.OrganizationId == shop.Org));
    }

    [Fact]
    public async Task Danadas_salen_de_lo_disponible_y_nunca_quedan_en_negativo()
    {
        var shop = await _db.NewShopAsync();
        var product = await ProductAsync(shop.Org, null, ("{}", 3));
        var id = product.Variants.First().Id;
        var sync = new FakeStockSync();
        async Task<string?> Move(int units, string action)
        {
            await using var context = _db.NewContext();
            return (await Status(context, sync).MoveDamagedAsync(shop.Org, id, units, action, "golpe", null)).Error;
        }
        Assert.Null(await Move(2, "damage"));
        Assert.NotNull(await Move(2, "damage"));
        Assert.NotNull(await Move(3, "discard"));
        Assert.Null(await Move(1, "recover"));
        Assert.Null(await Move(1, "discard"));
        await using var check = _db.NewContext();
        var variant = await check.ProductVariants.SingleAsync(v => v.Id == id);
        Assert.Equal((2, 0), (variant.Stock, variant.DamagedStock));
        Assert.Equal(2, sync.Requested.Count); // dar de baja no cambia lo publicado
        Assert.Equal(variant.Stock, await check.InventoryMovements.Where(m => m.ProductVariantId == id).SumAsync(m => m.QuantityDelta));

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Move(1, "damage")));
        Assert.Equal(2, results.Count(r => r is null)); // solo había 2
    }

    [Fact]
    public async Task Cuenta_lo_vendido_sin_enviar_y_lo_que_viene_en_camino()
    {
        var shop = await _db.NewShopAsync();
        var product = await ProductAsync(shop.Org, null, ("{}", 3));
        var id = product.Variants.First().Id;
        await using var context = _db.NewContext();
        SalesOrder Order(string shipping) => new()
        {
            OrganizationId = shop.Org, MarketplaceAccountId = shop.Account, ExternalOrderId = Guid.NewGuid().ToString("N")[..12],
            Status = "paid", ShippingStatus = shipping, DateCreated = DateTime.UtcNow
        };
        var pending = Order("ready_to_ship");
        var sent = Order("delivered");
        context.AddRange(pending, sent);
        await context.SaveChangesAsync();
        context.InventoryMovements.AddRange(
            new InventoryMovement { OrganizationId = shop.Org, ProductVariantId = id, SalesOrderId = pending.Id, Type = "OrderSale", QuantityDelta = -2 },
            new InventoryMovement { OrganizationId = shop.Org, ProductVariantId = id, SalesOrderId = sent.Id, Type = "OrderSale", QuantityDelta = -1 });
        context.SupplyTrips.AddRange(
            new SupplyTrip { OrganizationId = shop.Org, Name = "Va", Items = { new SupplyTripItem { ProductVariantId = id, Quantity = 4 } } },
            new SupplyTrip { OrganizationId = shop.Org, Name = "Ya", Status = SupplyTripStatus.Received, Items = { new SupplyTripItem { ProductVariantId = id, Quantity = 9 } } });
        await context.SaveChangesAsync();
        Assert.Equal(new StockStatus(2, 4), (await Status(context, new FakeStockSync()).GetAsync(shop.Org))[id]);
    }
}
