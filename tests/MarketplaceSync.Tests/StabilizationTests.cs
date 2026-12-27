using System.Net;
using MarketplaceSync.Services.Auth;
using MarketplaceSync.Services.Automation;
using MarketplaceSync.Services.CrossBorder;
using MarketplaceSync.Services.Jobs;
using MarketplaceSync.Services.Purchasing;
using MarketplaceSync.Web.Data;
using MarketplaceSync.Web.Models;
using MarketplaceSync.Web.Models.CrossBorder;
using MarketplaceSync.Web.Models.Orders;
using MarketplaceSync.Web.Models.Purchasing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MarketplaceSync.Tests;

/// <summary>Fase 1: dólar, precios, recepción de mercancía, costo por venta, cifrado, tareas y separación de negocios.</summary>
[Collection("db")]
public sealed class StabilizationTests
{
    private readonly TestDatabase _db;
    public StabilizationTests(TestDatabase db) => _db = db;

    private static readonly CrossBorderSettings Costs = new()
    {
        UsdToMxnRate = 20m, ImportFeePercent = 15m, DefaultMarketplaceFeePercent = 15.5m,
        PlatformTaxWithholdingPercent = 9.05m, EstimatedShippingMxn = 122.50m, MinProfitAmountMxn = 20m, TargetProfitMarginPercent = 25m
    };

    private static ExchangeRateService Rates(AppDbContext context, FakeHttp http) =>
        new(http, FakeHttp.Configuration, context, NullLogger<ExchangeRateService>.Instance);

    private static SupplyTripService Trips(AppDbContext context) =>
        new(context, new CrossBorderPricingService(context), new FakeStockSync());

    private static OrderProfitService Profits(AppDbContext context) =>
        new(context, new FakeAuth(), new CrossBorderPricingService(context), new FakeHttp(_ => (HttpStatusCode.NotFound, new { })),
            FakeHttp.Configuration, NullLogger<OrderProfitService>.Instance);

    // ── Dólar ──

    [Fact]
    public async Task Una_cuenta_nueva_empieza_con_el_dolar_real_y_sin_automatismos_comerciales()
    {
        var shop = await _db.NewShopAsync();
        var http = new FakeHttp(_ => (HttpStatusCode.OK, new { date = "2026-12-24", rates = new { MXN = 19.9364m } }));
        await using var context = _db.NewContext();
        var settings = await new CrossBorderPricingService(context, Rates(context, http)).GetOrCreateSettingsAsync(shop.Org);
        Assert.Equal(19.9364m, settings.UsdToMxnRate);
        Assert.False(settings.ExchangeRateIsStale);
        Assert.False(settings.PublishOnReceipt);
        Assert.False(settings.ImportAgentEnabled);
        Assert.False(settings.AutoPublishEnabled);
    }

    [Fact]
    public async Task Si_la_fuente_falla_se_avisa_que_el_dolar_es_de_ejemplo()
    {
        var shop = await _db.NewShopAsync();
        await using var context = _db.NewContext();
        var http = new FakeHttp(_ => (HttpStatusCode.ServiceUnavailable, new { }));
        var settings = await new CrossBorderPricingService(context, Rates(context, http)).GetOrCreateSettingsAsync(shop.Org);
        Assert.True(settings.ExchangeRateIsStale);
        settings.AutoExchangeRate = false;
        Assert.False(settings.ExchangeRateIsStale);
    }

    [Fact]
    public async Task Varias_pantallas_a_la_vez_crean_una_sola_configuracion()
    {
        var shop = await _db.NewShopAsync();
        var ids = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            await using var context = _db.NewContext();
            return (await new CrossBorderPricingService(context).GetOrCreateSettingsAsync(shop.Org)).Id;
        }));
        Assert.Single(ids.Distinct());
    }

    // ── Precio ──

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(35)]
    public void El_precio_sugerido_y_la_ganancia_a_ese_precio_dicen_lo_mismo(int usd)
    {
        var pricing = new CrossBorderPricingService(null!);
        var suggested = pricing.CalculatePricing(usd, Costs);
        var check = pricing.CalculateProfitAtPrice(usd, suggested.SuggestedListingPriceMxn, Costs);
        Assert.Equal(check.NetProfitMxn, suggested.EffectiveNetProfitMxn);
        Assert.Equal(suggested.SuggestedListingPriceMxn < 299m ? 25m : 122.50m, suggested.EstimatedShippingMxn);
        Assert.True(suggested.EffectiveNetProfitMxn >= suggested.TargetNetProfitMxn);
    }

    // ── Recepción ──

    private async Task<(int Trip, int Variant)> TripAsync(Shop shop, bool withSku, int quantity = 4)
    {
        await using var context = _db.NewContext();
        var variant = new ProductVariant { OrganizationId = shop.Org, ProductId = shop.Product, Sku = "V" + Guid.NewGuid().ToString("N")[..8], Stock = 1 };
        context.Add(variant);
        await context.SaveChangesAsync();
        var trip = new SupplyTrip { OrganizationId = shop.Org, Name = "Viaje", Date = SupplyTripService.TodayJuarez, ExchangeRate = 20m, FuelMxn = 100m };
        trip.Items.Add(new SupplyTripItem { ProductVariantId = withSku ? variant.Id : null, Description = "Balatas", Quantity = quantity, UnitCostUsd = 10m });
        context.Add(trip);
        await context.SaveChangesAsync();
        return (trip.Id, variant.Id);
    }

    private async Task<int> StockAsync(int variant)
    {
        await using var context = _db.NewContext();
        return await context.ProductVariants.Where(v => v.Id == variant).Select(v => v.Stock).SingleAsync();
    }

    private async Task<(bool Ok, string Message)> ReceiveAsync(Guid org, int trip, bool confirmed = false, int[]? skip = null)
    {
        await using var context = _db.NewContext();
        return await Trips(context).ReceiveAsync(org, trip, true, confirmed, skip);
    }

    [Fact]
    public async Task Un_viaje_con_piezas_sin_SKU_no_se_cierra_en_silencio()
    {
        var shop = await _db.NewShopAsync();
        var (trip, variant) = await TripAsync(shop, withSku: false);
        var first = await ReceiveAsync(shop.Org, trip);
        Assert.False(first.Ok);
        Assert.Contains("no tiene SKU", first.Message);

        await using (var context = _db.NewContext())
        {
            var sku = await context.ProductVariants.Where(v => v.Id == variant).Select(v => v.Sku).SingleAsync();
            var item = await context.SupplyTripItems.SingleAsync(i => i.SupplyTripId == trip);
            Assert.True((await Trips(context).LinkSkuAsync(shop.Org, trip, item.Id, sku)).Ok);
        }
        Assert.True((await ReceiveAsync(shop.Org, trip)).Ok);
        Assert.Equal(5, await StockAsync(variant));
    }

    [Fact]
    public async Task Confirmar_piezas_sin_SKU_dice_cuantas_no_se_sumaron()
    {
        var shop = await _db.NewShopAsync();
        var (trip, variant) = await TripAsync(shop, withSku: false);
        var result = await ReceiveAsync(shop.Org, trip, confirmed: true);
        Assert.True(result.Ok);
        Assert.Contains("4 piezas sin SKU no se sumaron", result.Message);
        Assert.Equal(1, await StockAsync(variant));
    }

    [Fact]
    public async Task Varios_clics_al_mismo_tiempo_suman_el_viaje_una_vez()
    {
        var shop = await _db.NewShopAsync();
        var (trip, variant) = await TripAsync(shop, withSku: true);
        await using (var context = _db.NewContext())
            await new CrossBorderPricingService(context).GetOrCreateSettingsAsync(shop.Org);
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => ReceiveAsync(shop.Org, trip)));
        Assert.Single(results, r => r.Ok);
        Assert.Equal(5, await StockAsync(variant));
    }

    private async Task<long> CandidateAsync(Shop shop, string status, int quantity)
    {
        await using var context = _db.NewContext();
        var candidate = new PurchaseCandidate
        {
            OrganizationId = shop.Org, ProductId = shop.Product, CategoryId = "MLM1", MarketExternalId = Guid.NewGuid().ToString("N"), MarketName = "Balatas",
            Status = status, PurchasedQuantity = quantity, PurchasedAt = DateTime.UtcNow, ReceivedAt = status == PurchaseCandidateStatus.Received ? DateTime.UtcNow : null
        };
        context.Add(candidate);
        await context.SaveChangesAsync();
        return candidate.Id;
    }

    [Theory]
    [InlineData(4, PurchaseCandidateStatus.Received, 4)]
    [InlineData(10, PurchaseCandidateStatus.Purchased, 6)]
    public async Task Lo_que_llega_en_el_viaje_deja_de_estar_en_camino(int bought, string status, int left)
    {
        var shop = await _db.NewShopAsync();
        var candidate = await CandidateAsync(shop, PurchaseCandidateStatus.Purchased, bought);
        var (trip, variant) = await TripAsync(shop, withSku: true);
        await using (var context = _db.NewContext())
            Assert.Equal("Viaje", await SupplyTripService.OpenTripWithAsync(context, shop.Org, shop.Product));
        Assert.True((await ReceiveAsync(shop.Org, trip)).Ok);
        await using var check = _db.NewContext();
        var saved = await check.PurchaseCandidates.SingleAsync(c => c.Id == candidate);
        Assert.Equal((status, left), (saved.Status, saved.PurchasedQuantity!.Value));
        Assert.Equal(5, await StockAsync(variant));
    }

    [Fact]
    public async Task Lo_ya_recibido_en_Que_comprar_no_se_suma_otra_vez()
    {
        var shop = await _db.NewShopAsync();
        await CandidateAsync(shop, PurchaseCandidateStatus.Received, 4);
        var (trip, variant) = await TripAsync(shop, withSku: true);
        var blocked = await ReceiveAsync(shop.Org, trip);
        Assert.False(blocked.Ok);
        Assert.Contains("ya se recibió", blocked.Message);
        int item;
        await using (var context = _db.NewContext())
            item = await context.SupplyTripItems.Where(i => i.SupplyTripId == trip).Select(i => i.Id).SingleAsync();
        Assert.True((await ReceiveAsync(shop.Org, trip, confirmed: true, skip: new[] { item })).Ok);
        Assert.Equal(1, await StockAsync(variant));
        await using var check = _db.NewContext();
        // El costo real sí se guarda: (4 × US$10 × 20 + $100 de gasolina) / 4.
        Assert.Equal(225m, await check.Products.Where(p => p.Id == shop.Product).Select(p => p.RealLandedCostMxn).SingleAsync());
    }

    // ── Costo de cada venta ──

    private async Task<SalesOrder> ProfitAsync(Shop shop, int order, Action<AppDbContext>? change = null)
    {
        await using var context = _db.NewContext();
        await new CrossBorderPricingService(context).GetOrCreateSettingsAsync(shop.Org);
        change?.Invoke(context);
        await context.SaveChangesAsync();
        // Como si hubiera pasado medio día desde el cálculo anterior.
        await context.SalesOrders.Where(o => o.Id == order && o.ProfitComputedAt != null)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.ProfitComputedAt, DateTime.UtcNow.AddDays(-1)));
        await Profits(context).ComputePendingAsync(shop.Org);
        await using var fresh = _db.NewContext();
        return await fresh.SalesOrders.SingleAsync(o => o.Id == order);
    }

    private async Task<int> SaleAsync(Shop shop, int daysAgo = 0)
    {
        await using var context = _db.NewContext();
        var order = new SalesOrder
        {
            OrganizationId = shop.Org, MarketplaceAccountId = shop.Account, ExternalOrderId = Guid.NewGuid().ToString("N"), Status = "paid",
            TotalAmount = 1200m, DateCreated = DateTime.UtcNow.AddDays(-daysAgo), LastUpdated = DateTime.UtcNow,
            Items = { new SalesOrderItem { ExternalItemId = shop.ItemId, Quantity = 1, UnitPrice = 1200m, SaleFee = 100m, Title = "Balatas" } }
        };
        context.Add(order);
        await context.SaveChangesAsync();
        return order.Id;
    }

    [Fact]
    public async Task La_ganancia_de_una_venta_no_cambia_con_el_dolar_de_hoy()
    {
        var shop = await _db.NewShopAsync();
        var order = await SaleAsync(shop);
        Product Product(AppDbContext c) => c.Products.Single(p => p.Id == shop.Product);

        var first = await ProfitAsync(shop, order);
        Assert.Equal((920m, false, 20m), (first.ProductCostMxn, first.ProductCostIsReal, first.CostUsdToMxnRate));
        var later = await ProfitAsync(shop, order, c => c.CrossBorderSettings.Single(s => s.OrganizationId == shop.Org).UsdToMxnRate = 25m);
        Assert.Equal((first.ProductCostMxn, first.RealProfitMxn), (later.ProductCostMxn, later.RealProfitMxn));

        // El costo real del viaje reemplaza al estimado, una sola vez.
        var real = await ProfitAsync(shop, order, c => Product(c).RealLandedCostMxn = 800m);
        Assert.Equal((800m, true), (real.ProductCostMxn, real.ProductCostIsReal));
        var next = await ProfitAsync(shop, order, c => Product(c).RealLandedCostMxn = 950m);
        Assert.Equal(800m, next.ProductCostMxn);

        // Y el vendedor puede corregirlo a mano, pero solo el suyo.
        await using (var context = _db.NewContext())
        {
            Assert.False(await Profits(context).RefreshCostAsync(Guid.NewGuid(), order));
            Assert.True(await Profits(context).RefreshCostAsync(shop.Org, order));
        }
        await using var check = _db.NewContext();
        Assert.Equal(950m, (await check.SalesOrders.SingleAsync(o => o.Id == order)).ProductCostMxn);
    }

    [Fact]
    public async Task Una_venta_vieja_sin_costo_se_completa_cuando_se_captura()
    {
        var shop = await _db.NewShopAsync();
        var order = await SaleAsync(shop, daysAgo: 120);
        var without = await ProfitAsync(shop, order, c => c.Products.Single(p => p.Id == shop.Product).SourcePrice = null);
        Assert.NotNull(without.ProfitComputedAt);
        Assert.Null(without.RealProfitMxn);
        var with = await ProfitAsync(shop, order, c => c.Products.Single(p => p.Id == shop.Product).SourcePrice = 40m);
        Assert.Equal(920m, with.ProductCostMxn);
    }

    // ── Cifrado ──

    [Fact]
    public async Task Los_accesos_se_cifran_en_la_base_y_sin_la_llave_no_se_leen()
    {
        try
        {
            var shop = await _db.NewShopAsync();
            await using (var context = _db.NewContext())
            {
                context.Add(new MercadoLibreToken { OrganizationId = shop.Org, MarketplaceAccountId = shop.Account, UserId = "1", AccessToken = "acceso-viejo", RefreshToken = "renovar-viejo" });
                await context.SaveChangesAsync();
            }
            async Task<string> RawAsync()
            {
                await using var context = _db.NewContext();
                return await context.Database.SqlQuery<string>($"""SELECT "AccessToken" || ' ' || "RefreshToken" AS "Value" FROM "MercadoLibreTokens" WHERE "OrganizationId" = {shop.Org}""").SingleAsync();
            }
            async Task<(string, string?)> ReadAsync()
            {
                await using var context = _db.NewContext();
                var token = await context.MercadoLibreTokens.AsNoTracking().SingleAsync(t => t.OrganizationId == shop.Org);
                return (token.AccessToken, token.RefreshToken);
            }
            Assert.Contains("acceso-viejo", await RawAsync());

            SecretCipher.Configure(Convert.ToBase64String(new byte[32]));
            await using (var context = _db.NewContext())
            {
                Assert.True(await SecretCipher.EncryptExistingAsync(context) >= 2);
                Assert.Equal(0, await SecretCipher.EncryptExistingAsync(context));
            }
            Assert.DoesNotContain("viejo", await RawAsync());
            Assert.Equal(("acceso-viejo", "renovar-viejo"), await ReadAsync());

            SecretCipher.Configure(Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray()));
            Assert.Equal(("", ""), await ReadAsync());
            Assert.Throws<InvalidOperationException>(() => SecretCipher.Configure("corta"));
        }
        finally { SecretCipher.Configure(null); }
    }

    // ── Tareas ──

    [Fact]
    public async Task Un_error_atrapado_dentro_de_la_tarea_queda_anotado()
    {
        var logger = new JobProblemLoggerProvider().CreateLogger("MarketplaceSync.Prueba");
        logger.LogError("fuera de una tarea no cuenta");
        JobProblems.Start();
        logger.LogWarning("un aviso sin error no cuenta");
        await Task.Run(() => logger.LogWarning(new InvalidOperationException("Mercado Libre no respondió"), "x"));
        Assert.Equal("Mercado Libre no respondió", JobProblems.Stop());
        Assert.Null(JobProblems.Stop());
    }

    // ── Separación de negocios ──

    [Fact]
    public async Task Otro_negocio_no_puede_ver_ni_mover_un_viaje_ajeno()
    {
        var mine = await _db.NewShopAsync();
        var other = await _db.NewShopAsync();
        var (trip, variant) = await TripAsync(mine, withSku: true);
        Assert.False((await ReceiveAsync(other.Org, trip, confirmed: true)).Ok);
        await using var context = _db.NewContext();
        var trips = Trips(context);
        Assert.Null(await trips.LoadAsync(other.Org, trip));
        var item = await context.SupplyTripItems.AsNoTracking().SingleAsync(i => i.SupplyTripId == trip);
        Assert.False(await trips.RemoveItemAsync(other.Org, trip, item.Id));
        Assert.Null(await SupplyTripService.OpenTripWithAsync(context, other.Org, mine.Product));

        // Un viaje propio no puede ligarse al SKU de otro negocio.
        var (own, _) = await TripAsync(other, withSku: false);
        var ownItem = await context.SupplyTripItems.AsNoTracking().SingleAsync(i => i.SupplyTripId == own);
        var foreignSku = await context.ProductVariants.Where(v => v.Id == variant).Select(v => v.Sku).SingleAsync();
        Assert.False((await trips.LinkSkuAsync(other.Org, own, ownItem.Id, foreignSku)).Ok);
        Assert.Equal(1, await StockAsync(variant));
    }
}
