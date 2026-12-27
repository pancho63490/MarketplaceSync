using System.Net;
using System.Text;
using System.Text.Json;
using MarketplaceSync.Services.Interfaces;
using MarketplaceSync.Services.MercadoLibre;
using MarketplaceSync.Web.Data;
using MarketplaceSync.Web.Models;
using MarketplaceSync.Web.Models.Marketplace;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace MarketplaceSync.Tests;

/// <summary>
/// Base PostgreSQL desechable con todas las migraciones aplicadas. Usa el servidor de MS_TEST_DB
/// (por omisión localhost, usuario postgres, contraseña dev) y borra solo la base que crea.
/// </summary>
public sealed class TestDatabase : IAsyncLifetime
{
    private readonly string _name = "ms_test_" + Guid.NewGuid().ToString("N");
    private static string Server => Environment.GetEnvironmentVariable("MS_TEST_DB") is { Length: > 0 } value
        ? value
        : "Host=localhost;Username=postgres;Password=dev";

    public string ConnectionString => new NpgsqlConnectionStringBuilder(Server) { Database = _name }.ConnectionString;

    public AppDbContext NewContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(ConnectionString).Options);

    public async Task InitializeAsync()
    {
        await using var context = NewContext();
        await context.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await using var context = NewContext();
        await context.Database.EnsureDeletedAsync();
    }

    /// <summary>Un negocio con cuenta conectada y un producto publicado.</summary>
    public async Task<Shop> NewShopAsync(string? itemId = null)
    {
        await using var context = NewContext();
        var key = Guid.NewGuid().ToString("N")[..10];
        var organization = new Organization { Name = "Prueba", Slug = key };
        var account = new MarketplaceAccount
        {
            Organization = organization,
            ExternalAccountId = key,
            LastOrdersSyncAt = DateTime.UtcNow
        };
        var product = new Product
        {
            Organization = organization,
            Title = "Balatas delanteras",
            SourceMarketplace = "Manual",
            SourceUrl = "",
            SourcePrice = 40m,
            SourceCurrency = "USD"
        };
        var publication = new MarketplacePublication
        {
            Product = product,
            MarketplaceAccount = account,
            ExternalItemId = itemId ?? "MLM" + key,
            Price = 1200m,
            Stock = 3,
            Status = "active",
            IsPublished = true
        };
        context.AddRange(organization, account, product, publication);
        await context.SaveChangesAsync();
        return new Shop(organization.Id, account.Id, product.Id, publication.Id, publication.ExternalItemId!);
    }
}

public sealed record Shop(Guid Org, int Account, int Product, int Publication, string ItemId);

[CollectionDefinition("db")]
public sealed class DatabaseCollection : ICollectionFixture<TestDatabase>;

public sealed class FakeAuth : IMercadoLibreAuthService
{
    public Task<string> GetValidAccessTokenAsync(Guid organizationId, int marketplaceAccountId) => Task.FromResult("token");
    public Task<bool> RefreshTokenAsync(int tokenId) => Task.FromResult(true);
    public Task<int> RefreshExpiringTokensAsync() => Task.FromResult(0);
}

public sealed class FakeStockSync : IStockSyncScheduler
{
    public List<int> Requested { get; } = new();
    public void RequestPush(IEnumerable<int> productIds) => Requested.AddRange(productIds);
}

public sealed record Call(string Method, string Path, string Body);

/// <summary>Mercado Libre de mentira: contesta lo que diga la prueba y anota cada llamada. Nunca sale a internet.</summary>
public sealed class FakeHttp : HttpMessageHandler, IHttpClientFactory
{
    private readonly Func<Call, (HttpStatusCode Status, object Body)> _answer;
    public List<Call> Calls { get; } = new();
    public IEnumerable<Call> Writes => Calls.Where(c => c.Method != "GET");

    public FakeHttp(Func<Call, (HttpStatusCode, object)> answer) => _answer = answer;

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var call = new Call(request.Method.Method, request.RequestUri!.PathAndQuery,
            request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
        lock (Calls) Calls.Add(call);
        var (status, body) = _answer(call);
        return new HttpResponseMessage(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    }

    public static IConfiguration Configuration { get; } = new ConfigurationBuilder().Build();
}
