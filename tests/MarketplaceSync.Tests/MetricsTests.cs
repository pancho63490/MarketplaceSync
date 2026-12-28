using System.Net;
using MarketplaceSync.Services.CrossBorder;
using MarketplaceSync.Services.Metrics;
using MarketplaceSync.Web.Models.Orders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace MarketplaceSync.Tests;

[Collection("db")]
public sealed class MetricsTests
{
    private readonly TestDatabase _db;
    public MetricsTests(TestDatabase db) => _db = db;

    /// <summary>10 visitas cada día; las visitas por publicación solo aceptan una a la vez.</summary>
    private static FakeHttp MercadoLibre() => new(c =>
    {
        if (c.Path.Contains("/items_visits/time_window"))
        {
            var last = int.Parse(System.Text.RegularExpressions.Regex.Match(c.Path, @"last=(\d+)").Groups[1].Value);
            return last > 150
                ? (HttpStatusCode.BadRequest, new { message = "too long" })
                : (HttpStatusCode.OK, new { results = Enumerable.Range(0, last).Select(n => new { date = MetricsService.Today.AddDays(-n).ToString("yyyy-MM-dd") + "T00:00:00Z", total = 10 }) });
        }
        if (c.Path.Contains("/items/visits"))
            return c.Path.Contains(',') || c.Path.Contains("%2C") ? (HttpStatusCode.BadRequest, new { message = "one id" }) : (HttpStatusCode.OK, new[] { new { item_id = System.Text.RegularExpressions.Regex.Match(c.Path, "ids=([^&]+)").Groups[1].Value, total_visits = 40 } });
        return (HttpStatusCode.OK, new { id = 1 });
    });

    private async Task<MetricsReport> ReportAsync(Shop shop, FakeHttp http, int days)
    {
        await using var context = _db.NewContext();
        return await new MetricsService(context, new CrossBorderPricingService(context), new FakeAuth(), http, FakeHttp.Configuration,
            NullLogger<MetricsService>.Instance, new MemoryCache(new MemoryCacheOptions())).GetAsync(shop.Org, MetricsService.Today.AddDays(1 - days), MetricsService.Today);
    }

    [Fact]
    public async Task Compara_dia_con_dia_y_muestra_tambien_lo_que_no_se_ha_vendido()
    {
        var shop = await _db.NewShopAsync();
        string item;
        await using (var context = _db.NewContext())
        {
            var publication = await context.MarketplacePublications.FirstAsync(p => p.ProductId == shop.Product);
            item = publication.ExternalItemId ??= "MLM" + shop.Product;
            publication.IsPublished = true;
            publication.Status = "active";
            var other = new MarketplaceSync.Web.Models.Product { OrganizationId = shop.Org, Title = "Sin ventas" };
            other.MarketplacePublications.Add(new() { Product = other, MarketplaceAccountId = shop.Account, ExternalItemId = "MLM9" + shop.Product, IsPublished = true, Status = "active", Stock = 3 });
            context.Add(other);
            await context.MarketplaceAccounts.Where(a => a.Id == shop.Account).ExecuteUpdateAsync(u => u.SetProperty(a => a.Status, "Connected"));
            foreach (var (ago, status) in new[] { (0, "paid"), (8, "paid"), (1, "cancelled") })
                context.SalesOrders.Add(new SalesOrder
                {
                    OrganizationId = shop.Org, MarketplaceAccountId = shop.Account, ExternalOrderId = Guid.NewGuid().ToString("N")[..12], Status = status, TotalAmount = 1000m,
                    DateCreated = DateTime.UtcNow.AddDays(-ago), Items = { new SalesOrderItem { ExternalItemId = item, Quantity = 2, UnitPrice = 500m, SaleFee = 80m } }
                });
            await context.SaveChangesAsync();
        }
        var report = await ReportAsync(shop, MercadoLibre(), 7);
        Assert.Equal((1000m, 1000m, 2m, 1, 1000m), (report.Sales.Value, report.Sales.Previous!.Value, report.Units.Value, report.Cancelled, report.CancelledAmount));
        Assert.Equal((70m, 70m), (report.Visits!.Value, report.Visits.Previous!.Value));
        Assert.Equal(2.86m, report.ConversionPercent);
        Assert.Equal(7, report.PreviousDaily.Count);
        Assert.Equal((2, 10), (report.Daily[^1].Units, report.Daily[^1].Visits!.Value));
        Assert.Equal(2, report.PreviousDaily[^2].Units); // hace 8 días, junto a hace 1 día
        Assert.Equal(1, report.Hours.Sum(h => h.Orders));
        Assert.Equal(new[] { 2, 0 }, report.TopProducts.Select(p => p.Units));
        Assert.All(report.TopProducts, p => Assert.Equal(40, p.Visits)); // una por una cuando no acepta varias
    }

    [Fact]
    public async Task A_90_dias_hay_visitas_pero_no_se_compara_contra_un_historial_incompleto()
    {
        var shop = await _db.NewShopAsync();
        await using (var context = _db.NewContext())
            await context.MarketplaceAccounts.Where(a => a.Id == shop.Account).ExecuteUpdateAsync(u => u.SetProperty(a => a.Status, "Connected"));
        var report = await ReportAsync(shop, MercadoLibre(), 90);
        Assert.Equal(900m, report.Visits!.Value);
        Assert.Null(report.Visits.Previous);
        Assert.Null(report.PreviousDaily[0].Visits);
    }
}
