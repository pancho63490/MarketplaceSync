using System.Net;
using System.Reflection;
using MarketplaceSync.Services.Automation;
using MarketplaceSync.Services.CrossBorder;
using MarketplaceSync.Services.Monitor;
using MarketplaceSync.Web.Models.CrossBorder;
using MarketplaceSync.Web.Models.Orders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MarketplaceSync.Tests;

/// <summary>El envío de un carrito se cobra una sola vez y nadie cambia precios sin confirmación.</summary>
[Collection("db")]
public sealed class MoneyTests
{
    private readonly TestDatabase _db;
    public MoneyTests(TestDatabase db) => _db = db;

    private static readonly CrossBorderSettings Settings = new() { UsdToMxnRate = 20m, ImportFeePercent = 15m, EstimatedShippingMxn = 122.50m, PlatformTaxWithholdingPercent = 31.03m };

    private static SalesOrder Order(decimal total, string? shipment = "7", string item = "MLM1") => new()
    {
        TotalAmount = total, ShippingId = shipment, Status = "paid", ExternalOrderId = Guid.NewGuid().ToString("N"),
        DateCreated = DateTime.UtcNow, LastUpdated = DateTime.UtcNow,
        Items = { new SalesOrderItem { ExternalItemId = item, Quantity = 1, UnitPrice = total, SaleFee = 100m } }
    };

    private static readonly Dictionary<string, decimal?> Cost = new() { ["MLM1"] = 100m };

    [Fact]
    public void El_envio_del_carrito_se_reparte_y_suma_exacto()
    {
        var orders = new[] { Order(1000m), Order(500m), Order(333.33m) };
        OrderProfitService.ComputeShipment(orders, Cost, Settings, 122.50m);
        Assert.Equal(122.50m, orders.Sum(o => o.SellerShippingCostMxn));
        Assert.True(orders[0].SellerShippingCostMxn > orders[1].SellerShippingCostMxn);
        Assert.All(orders, o => Assert.Equal(true, o.ShippingCostIsReal));
        Assert.All(orders, o => Assert.Equal(
            o.TotalAmount - 100m - o.SellerShippingCostMxn!.Value - Math.Round(o.TotalAmount * 0.3103m, 2) - 100m, o.RealProfitMxn));
    }

    [Fact]
    public void Una_sola_venta_paga_todo_su_envio()
    {
        var order = Order(1200m);
        OrderProfitService.ComputeShipment(new[] { order }, Cost, Settings, 122.50m);
        Assert.Equal(122.50m, order.SellerShippingCostMxn);
    }

    [Theory]
    [InlineData(1200, 122.50)]
    [InlineData(200, 0)]
    public void Sin_dato_de_Mercado_Libre_se_estima_un_solo_envio(decimal total, decimal expected)
    {
        var orders = new[] { Order(total), Order(total) };
        OrderProfitService.ComputeShipment(orders, Cost, Settings, null);
        Assert.Equal(expected, orders.Sum(o => o.SellerShippingCostMxn));
        Assert.All(orders, o => Assert.Equal(false, o.ShippingCostIsReal));
    }

    [Fact]
    public async Task El_segundo_pedido_del_carrito_corrige_al_primero_y_el_envio_se_consulta_una_vez()
    {
        var shop = await _db.NewShopAsync();
        var shipment = Guid.NewGuid().ToString("N");
        var http = new FakeHttp(_ => (HttpStatusCode.OK, new { senders = new[] { new { cost = 122.50m } } }));

        async Task AddAndComputeAsync()
        {
            await using var context = _db.NewContext();
            var order = Order(1200m, shipment, shop.ItemId);
            order.OrganizationId = shop.Org;
            order.MarketplaceAccountId = shop.Account;
            context.Add(order);
            await context.SaveChangesAsync();
            await new OrderProfitService(context, new FakeAuth(), new CrossBorderPricingService(context), http, FakeHttp.Configuration,
                NullLogger<OrderProfitService>.Instance).ComputePendingAsync(shop.Org);
        }

        await AddAndComputeAsync();
        await AddAndComputeAsync();

        await using var check = _db.NewContext();
        var saved = await check.SalesOrders.Where(o => o.OrganizationId == shop.Org).ToListAsync();
        Assert.Equal(new decimal?[] { 61.25m, 61.25m }, saved.Select(o => o.SellerShippingCostMxn));
        Assert.Equal(saved[0].RealProfitMxn, saved[1].RealProfitMxn);
        Assert.Equal(2, http.Calls.Count);
    }

    [Fact]
    public async Task La_migracion_corrige_carritos_guardados_sin_tocar_las_demas_ventas()
    {
        var shop = await _db.NewShopAsync();
        await using var context = _db.NewContext();
        SalesOrder Saved(string shipment, decimal total)
        {
            var o = Order(total, shipment, shop.ItemId);
            (o.OrganizationId, o.MarketplaceAccountId, o.SellerShippingCostMxn, o.RealProfitMxn, o.MpExpectedNet) = (shop.Org, shop.Account, 100m, 10m, 500m);
            return o;
        }
        var cart = new[] { Saved("carrito", 300m), Saved("carrito", 100m) };
        var single = Saved("solo", 300m);
        context.AddRange(cart[0], cart[1], single);
        await context.SaveChangesAsync();

        var migration = new Web.Migrations.SplitSharedShippingCost();
        foreach (var sql in migration.UpOperations.OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>())
            await context.Database.ExecuteSqlRawAsync(sql.Sql);

        foreach (var o in cart.Append(single)) await context.Entry(o).ReloadAsync();
        Assert.Equal((75m, 35m, 525m), (cart[0].SellerShippingCostMxn, cart[0].RealProfitMxn, cart[0].MpExpectedNet));
        Assert.Equal((25m, 85m, 575m), (cart[1].SellerShippingCostMxn, cart[1].RealProfitMxn, cart[1].MpExpectedNet));
        Assert.Equal((100m, 10m, 500m), (single.SellerShippingCostMxn, single.RealProfitMxn, single.MpExpectedNet));
    }

    [Fact]
    public void El_monitor_de_la_tienda_no_puede_cambiar_precios()
    {
        // No depende de calcular precios ni tiene cómo mandarlos: solo pausa o reactiva por existencias.
        var parameters = typeof(SourcePriceMonitorService).GetConstructors().Single().GetParameters();
        Assert.DoesNotContain(parameters, p => p.ParameterType == typeof(Services.Interfaces.ICrossBorderPricingService));
        Assert.DoesNotContain(typeof(SourcePriceMonitorService).GetMethods(BindingFlags.NonPublic | BindingFlags.Instance), m => m.Name.Contains("Price"));
    }
}
