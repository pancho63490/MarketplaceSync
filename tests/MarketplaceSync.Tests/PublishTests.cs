using System.Net;
using MarketplaceSync.Services.MercadoLibre;
using MarketplaceSync.Web.Data;
using MarketplaceSync.Web.Models.Marketplace;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MarketplaceSync.Tests;

/// <summary>Un producto se crea una sola vez en Mercado Libre, aunque el envío se repita o la respuesta se pierda.</summary>
[Collection("db")]
public sealed class PublishTests
{
    private readonly TestDatabase _db;
    public PublishTests(TestDatabase db) => _db = db;

    private static MercadoLibreListingClient Client(FakeHttp http) =>
        new(http, NullLogger<MercadoLibreListingClient>.Instance, FakeHttp.Configuration);
    private static PublishGuard Guard(AppDbContext context, FakeHttp http) =>
        new(context, Client(http), http, NullLogger<PublishGuard>.Instance);

    private async Task<Shop> DraftAsync(DateTime? startedAt = null)
    {
        var shop = await _db.NewShopAsync();
        await using var context = _db.NewContext();
        await context.MarketplacePublications.Where(p => p.Id == shop.Publication).ExecuteUpdateAsync(u => u
            .SetProperty(p => p.ExternalItemId, (string?)null).SetProperty(p => p.IsPublished, false).SetProperty(p => p.PublishingStartedAt, startedAt));
        return shop;
    }

    private async Task<PublishClaim> ClaimAsync(Shop shop, FakeHttp http)
    {
        await using var context = _db.NewContext();
        var publication = await context.MarketplacePublications.Include(p => p.Product).SingleAsync(p => p.Id == shop.Publication);
        return await Guard(context, http).ClaimAsync(publication, shop.Org, "token");
    }

    private static FakeHttp Found(params string[] ids) => new(_ => (HttpStatusCode.OK, new { results = ids }));

    [Fact]
    public async Task De_varios_envios_a_la_vez_solo_uno_publica()
    {
        var shop = await DraftAsync();
        var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => ClaimAsync(shop, Found())));
        Assert.Single(claims, c => c.Message is null);
        Assert.All(claims.Where(c => c.Message is not null), c => Assert.Equal(PublishGuard.Busy, c.Message));
    }

    [Fact]
    public async Task Dos_envios_que_crean_el_registro_a_la_vez_no_truenan()
    {
        var shop = await _db.NewShopAsync();
        await using (var context = _db.NewContext())
            await context.MarketplacePublications.Where(p => p.Id == shop.Publication).ExecuteDeleteAsync();

        async Task<PublishClaim> NewAsync()
        {
            await using var context = _db.NewContext();
            var publication = new MarketplacePublication { Product = await context.Products.SingleAsync(p => p.Id == shop.Product), MarketplaceAccountId = shop.Account };
            context.Add(publication);
            return await Guard(context, Found()).ClaimAsync(publication, shop.Org, "token");
        }

        var claims = await Task.WhenAll(NewAsync(), NewAsync(), NewAsync());
        Assert.Single(claims, c => c.Message is null);
    }

    [Fact]
    public async Task Si_el_intento_sin_respuesta_si_se_publico_se_liga_y_no_se_crea_otro()
    {
        var shop = await DraftAsync(DateTime.UtcNow.AddMinutes(-10));
        var http = Found("MLM777");

        var claim = await ClaimAsync(shop, http);

        Assert.True(claim.AlreadyPublished);
        Assert.Contains($"sku=MS-P{shop.Product}", Assert.Single(http.Calls).Path);
        await using var context = _db.NewContext();
        var saved = await context.MarketplacePublications.SingleAsync(p => p.Id == shop.Publication);
        Assert.Equal("MLM777", saved.ExternalItemId);
        Assert.Null(saved.PublishingStartedAt);
    }

    [Fact]
    public async Task Si_el_intento_anterior_no_se_publico_deja_publicar()
    {
        var shop = await DraftAsync(DateTime.UtcNow.AddMinutes(-10));
        Assert.Null((await ClaimAsync(shop, Found())).Message);
    }

    [Fact]
    public async Task Si_no_puede_verificar_no_publica()
    {
        var shop = await DraftAsync(DateTime.UtcNow.AddMinutes(-10));
        var claim = await ClaimAsync(shop, new FakeHttp(_ => (HttpStatusCode.ServiceUnavailable, new { })));
        Assert.False(claim.AlreadyPublished);
        Assert.NotNull(claim.Message);
    }

    [Fact]
    public async Task Un_rechazo_permite_corregir_y_volver_a_publicar_de_inmediato()
    {
        var shop = await DraftAsync();
        await using (var context = _db.NewContext())
        {
            var publication = await context.MarketplacePublications.Include(p => p.Product).SingleAsync(p => p.Id == shop.Publication);
            Assert.Null((await Guard(context, Found()).ClaimAsync(publication, shop.Org, "token")).Message);
            publication.PublishingStartedAt = null; // como hace el piloto al recibir el rechazo
            await context.SaveChangesAsync();
        }
        Assert.Null((await ClaimAsync(shop, Found())).Message);
    }

    [Fact]
    public async Task Producto_simple_lleva_SKU_y_marca_y_un_error_del_servidor_no_cuenta_como_rechazo()
    {
        var http = new FakeHttp(_ => (HttpStatusCode.Created, new { id = "MLM1", status = "active" }));
        Task<ListingPublishResult> Publish(FakeHttp h) => Client(h).PublishSimpleItemAsync("t", null, "Balatas", "MLM1111", 1200m, 2, "new", "gold_pro", null,
            new[] { new SavedAttributeValue("SELLER_SKU", null, "RC-7") }, null, default, MercadoLibreListingClient.PublishMark(7));

        Assert.True((await Publish(http)).Success);
        Assert.Contains("RC-7", http.Calls[0].Body);
        Assert.Contains("MS-P7", http.Calls[0].Body);
        await Assert.ThrowsAsync<HttpRequestException>(() => Publish(new FakeHttp(_ => (HttpStatusCode.BadGateway, new { }))));
        Assert.False((await Publish(new FakeHttp(_ => (HttpStatusCode.BadRequest, new { message = "x" })))).Success);
    }
}
