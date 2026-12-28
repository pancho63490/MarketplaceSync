using System.Net.Http.Headers;
using System.Text.Json;

namespace MarketplaceSync.Services.MercadoLibre;

/// <summary>Lo que se pide hoy por un producto del catálogo: solo ofertas nuevas en pesos.</summary>
public sealed record CatalogOffers(decimal? Lowest, decimal? Middle, int Count);

public sealed record CatalogProduct(string Id, string Name, string? Brand, string? Model, string? PartNumber, CatalogOffers Offers, int? BestSellerPosition)
{
    public string Link => $"https://www.mercadolibre.com.mx/p/{Id}";
}

/// <summary><see cref="Problem"/>: por qué no se pudo buscar (null = la búsqueda sí funcionó, aunque venga vacía).</summary>
public sealed record CatalogSearchResult(IReadOnlyList<CatalogProduct> Products, string? CategoryName, IReadOnlyList<CatalogProduct> BestSellers, string? Problem);

/// <summary>
/// Busca qué se vende y a qué precio. Mercado Libre cerró la búsqueda abierta (<c>/sites/MLM/search</c>) y los datos de
/// publicaciones ajenas (<c>/items/{id}</c>), que responden 403; el catálogo (<c>/products/search</c>, <c>/products/{id}</c> y
/// <c>/products/{id}/items</c>) sigue abierto con la cuenta conectada. No trae piezas vendidas: la señal de demanda es el
/// número de vendedores y el lugar en los más vendidos.
/// </summary>
public sealed class CatalogMarketService
{
    private const int MaxProducts = 12;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<CatalogMarketService> _logger;
    private readonly string _apiBase;

    public CatalogMarketService(IHttpClientFactory httpClientFactory, IConfiguration configuration, ILogger<CatalogMarketService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _apiBase = configuration["MercadoLibre:ApiBaseUrl"] is { Length: > 0 } v ? v.TrimEnd('/') : "https://api.mercadolibre.com";
    }

    public async Task<CatalogSearchResult> SearchAsync(string accessToken, string query, CancellationToken cancellationToken = default)
    {
        var q = Uri.EscapeDataString(query.Trim());
        var (search, status) = await GetAsync($"/products/search?status=active&site_id=MLM&limit={MaxProducts}&q={q}", accessToken, cancellationToken);
        using (search)
        {
            if (search is null)
                return new(Array.Empty<CatalogProduct>(), null, Array.Empty<CatalogProduct>(), status switch
                {
                    401 => "Mercado Libre pidió volver a conectar la cuenta (Configuración → Cuentas de Mercado Libre).",
                    403 => "Mercado Libre no le dio permiso a la app para buscar en el catálogo (403).",
                    429 => "Mercado Libre pidió esperar: demasiadas búsquedas seguidas.",
                    0 => "No hubo conexión con Mercado Libre.",
                    _ => $"Mercado Libre respondió con un error ({status})."
                });

            var found = Items(search.RootElement, "results").Take(MaxProducts).ToList();
            var (categoryName, ranking) = await RankingAsync(q, accessToken, cancellationToken);

            using var gate = new SemaphoreSlim(4);
            async Task<CatalogProduct?> BuildAsync(JsonElement? known, string id, int? position)
            {
                await gate.WaitAsync(cancellationToken);
                try
                {
                    JsonDocument? detail = null;
                    if (known is null && (detail = (await GetAsync($"/products/{Uri.EscapeDataString(id)}", accessToken, cancellationToken)).Document) is null)
                        return null;
                    using (detail)
                    {
                        var root = known ?? detail!.RootElement;
                        var name = Str(root, "name") ?? Str(root, "title");
                        return name is null ? null : new CatalogProduct(id, name, Attribute(root, "BRAND"), Attribute(root, "MODEL"),
                            Attribute(root, "PART_NUMBER") ?? Attribute(root, "MPN"), await OffersAsync(id, accessToken, cancellationToken), position);
                    }
                }
                finally { gate.Release(); }
            }

            var products = await Task.WhenAll(found.Where(r => Str(r, "id") is not null)
                .Select(r => BuildAsync(r, Str(r, "id")!, ranking.TryGetValue(Str(r, "id")!, out var p) ? p : null)));
            var ids = found.Select(r => Str(r, "id")).ToHashSet();
            var best = await Task.WhenAll(ranking.Where(r => !ids.Contains(r.Key)).OrderBy(r => r.Value).Take(8).Select(r => BuildAsync(null, r.Key, r.Value)));
            return new(products.OfType<CatalogProduct>().ToList(), categoryName, best.OfType<CatalogProduct>().ToList(), null);
        }
    }

    /// <summary>Precio más bajo, precio de en medio y cuántos venden ese producto del catálogo.</summary>
    public async Task<CatalogOffers> OffersAsync(string productId, string accessToken, CancellationToken cancellationToken = default)
    {
        var (document, _) = await GetAsync($"/products/{Uri.EscapeDataString(productId)}/items", accessToken, cancellationToken);
        using (document)
        {
            if (document is null)
                return new(null, null, 0); // sin vendedores ahora mismo
            var prices = Items(document.RootElement, "results")
                .Where(r => Str(r, "condition") is null or "new" && Str(r, "currency_id") is null or "MXN")
                .Select(r => Dec(r, "price")).Where(p => p > 0).Select(p => p!.Value).OrderBy(p => p).ToList();
            var total = document.RootElement.TryGetProperty("paging", out var paging) && Dec(paging, "total") is { } t ? (int)t : 0;
            return prices.Count == 0 ? new(null, null, 0) : new(prices[0], prices[prices.Count / 2], Math.Max(total, prices.Count));
        }
    }

    /// <summary>Categoría probable de la búsqueda y el lugar de cada producto de catálogo en sus más vendidos.</summary>
    private async Task<(string? CategoryName, Dictionary<string, int> Positions)> RankingAsync(string q, string accessToken, CancellationToken cancellationToken)
    {
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        using var domains = (await GetAsync($"/sites/MLM/domain_discovery/search?q={q}&limit=1", accessToken, cancellationToken)).Document;
        if (domains is null || domains.RootElement.ValueKind != JsonValueKind.Array || domains.RootElement.GetArrayLength() == 0 ||
            Str(domains.RootElement[0], "category_id") is not { } categoryId)
            return (null, positions);
        using var highlights = (await GetAsync($"/highlights/MLM/category/{Uri.EscapeDataString(categoryId)}", accessToken, cancellationToken)).Document;
        if (highlights is not null)
            foreach (var (entry, index) in Items(highlights.RootElement, "content").Select((e, i) => (e, i)))
                if (Str(entry, "type") == "PRODUCT" && Str(entry, "id") is { } id)
                    positions.TryAdd(id, Dec(entry, "position") is { } p ? (int)p : index + 1);
        return (Str(domains.RootElement[0], "category_name"), positions);
    }

    private async Task<(JsonDocument? Document, int Status)> GetAsync(string path, string accessToken, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, _apiBase + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var response = await _httpClientFactory.CreateClient().SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogInformation("Mercado Libre catalog returned {Status} for {Path}.", (int)response.StatusCode, path);
                return (null, (int)response.StatusCode);
            }
            return (JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken)), 200);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogInformation(exception, "Mercado Libre catalog failed for {Path}.", path);
            return (null, 0);
        }
    }

    private static IEnumerable<JsonElement> Items(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : Enumerable.Empty<JsonElement>();

    private static string? Attribute(JsonElement e, string id) =>
        Items(e, "attributes").Where(a => Str(a, "id") == id).Select(a => Str(a, "value_name")).FirstOrDefault();

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static decimal? Dec(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d) ? d : null;
}
