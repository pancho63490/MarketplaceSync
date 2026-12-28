using System.Net;
using MarketplaceSync.Services.MercadoLibre;
using Microsoft.Extensions.Logging.Abstractions;

namespace MarketplaceSync.Tests;

/// <summary>La búsqueda abierta de Mercado Libre está cerrada (403): el agente busca en el catálogo.</summary>
public class CatalogTests
{
    private static Task<CatalogSearchResult> SearchAsync(FakeHttp http) =>
        new CatalogMarketService(http, FakeHttp.Configuration, NullLogger<CatalogMarketService>.Instance).SearchAsync("token", "balatas jetta");

    [Fact]
    public async Task Encuentra_precios_vendedores_y_lugar_en_mas_vendidos_sin_usar_lo_cerrado()
    {
        var http = new FakeHttp(c =>
            c.Path.StartsWith("/products/search") ? (HttpStatusCode.OK, new { results = new[] {
                new { id = "MLM1", name = "Balatas Akebono Jetta", attributes = new[] { new { id = "BRAND", value_name = "Akebono" }, new { id = "PART_NUMBER", value_name = "ACT1107" } } },
                new { id = "MLM2", name = "Balatas sin vendedores", attributes = new[] { new { id = "BRAND", value_name = "X" }, new { id = "MODEL", value_name = "Y" } } } } })
            : c.Path.StartsWith("/products/MLM1/items") || c.Path.StartsWith("/products/MLM9/items") ? (HttpStatusCode.OK, new { paging = new { total = 7 }, results = new object[] {
                new { price = 900, condition = "new", currency_id = "MXN" }, new { price = 750, condition = "new", currency_id = "MXN" },
                new { price = 800.5, condition = "new", currency_id = "MXN" }, new { price = 100, condition = "used", currency_id = "MXN" } } })
            : c.Path.StartsWith("/products/MLM9") ? (HttpStatusCode.OK, new { id = "MLM9", name = "Balatas más vendidas" })
            : c.Path.StartsWith("/sites/MLM/domain_discovery") ? (HttpStatusCode.OK, new[] { new { category_id = "MLM55", category_name = "Balatas" } })
            : c.Path.StartsWith("/highlights") ? (HttpStatusCode.OK, new { content = new object[] {
                new { id = "MLM9", position = 1, type = "PRODUCT" }, new { id = "MLM777", position = 2, type = "ITEM" }, new { id = "MLM1", position = 3, type = "PRODUCT" } } })
            : (HttpStatusCode.NotFound, new { }));

        var result = await SearchAsync(http);

        Assert.Null(result.Problem);
        var first = result.Products[0];
        Assert.Equal(("Akebono", "ACT1107", 750m, 800.5m, 7, 3), (first.Brand, first.PartNumber, first.Offers.Lowest, first.Offers.Middle, first.Offers.Count, first.BestSellerPosition));
        Assert.Null(result.Products[1].Offers.Lowest); // sin vendedores no se inventa precio
        Assert.Equal("MLM9", Assert.Single(result.BestSellers).Id);
        Assert.DoesNotContain(http.Calls, c => c.Path.StartsWith("/sites/MLM/search") || c.Path.StartsWith("/items/"));
    }

    [Fact]
    public async Task Un_bloqueo_se_dice_y_no_parece_que_no_hay_ventas()
    {
        var result = await SearchAsync(new FakeHttp(_ => (HttpStatusCode.Forbidden, new { message = "forbidden" })));
        Assert.Contains("403", result.Problem);
        Assert.Null((await SearchAsync(new FakeHttp(c => c.Path.StartsWith("/products/search") ? (HttpStatusCode.OK, new { results = Array.Empty<object>() }) : (HttpStatusCode.NotFound, new { })))).Problem);
    }
}
