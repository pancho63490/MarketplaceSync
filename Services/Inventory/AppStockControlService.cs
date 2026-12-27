using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MarketplaceSync.Services.Interfaces;
using MarketplaceSync.Services.MercadoLibre;
using MarketplaceSync.Web.Data;
using MarketplaceSync.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceSync.Services.Inventory;

public sealed record StockControlResult(bool Ok, string Message);

/// <summary>
/// "Controlar desde la app": crea el SKU con las piezas que tiene Mercado Libre y guarda ese mismo SKU en la publicación
/// (atributo SELLER_SKU). Sin ese dato los pedidos llegan sin SKU. Si Mercado Libre no lo acepta, no se cambia nada.
/// </summary>
public sealed class AppStockControlService
{
    private readonly AppDbContext _context;
    private readonly IMercadoLibreAuthService _auth;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly MercadoLibreListingClient _listing;
    private readonly ILogger<AppStockControlService> _logger;

    public AppStockControlService(
        AppDbContext context,
        IMercadoLibreAuthService auth,
        IHttpClientFactory httpClientFactory,
        MercadoLibreListingClient listing,
        ILogger<AppStockControlService> logger)
    {
        _context = context;
        _auth = auth;
        _httpClientFactory = httpClientFactory;
        _listing = listing;
        _logger = logger;
    }

    /// <summary>Regresa null si la publicación no es de este negocio.</summary>
    public async Task<StockControlResult?> StartAsync(Guid organizationId, int publicationId, CancellationToken cancellationToken = default)
    {
        var publication = await _context.MarketplacePublications
            .Include(p => p.Product).ThenInclude(p => p.Variants)
            .FirstOrDefaultAsync(p => p.Id == publicationId && p.Product.OrganizationId == organizationId, cancellationToken);
        if (publication is null)
            return null;

        if (publication.Product.Variants.Any(v => v.IsActive))
            return new StockControlResult(false, "Este producto ya controla su stock desde la app.");
        if (string.IsNullOrWhiteSpace(publication.ExternalItemId) || publication.MarketplaceAccountId is null)
            return new StockControlResult(false, "Primero publica el producto en Mercado Libre.");

        try
        {
            var token = await _auth.GetValidAccessTokenAsync(organizationId, publication.MarketplaceAccountId.Value);
            var (read, content) = await SendAsync(HttpMethod.Get, publication.ExternalItemId, token, null, cancellationToken);
            if (!read)
                return NotChanged("Mercado Libre no dejó leer la publicación.");

            using var document = JsonDocument.Parse(content);
            var item = document.RootElement;
            if (item.TryGetProperty("variations", out var variations) && variations.ValueKind == JsonValueKind.Array && variations.GetArrayLength() > 0)
                return NotChanged("Esta publicación tiene variantes en Mercado Libre y cada una necesita su propio SKU. Sigue manejando su stock en Mercado Libre.");
            if (!item.TryGetProperty("available_quantity", out var quantity) || !quantity.TryGetInt32(out var stock))
                return NotChanged("Mercado Libre no dijo cuántas piezas tiene la publicación.");

            var remoteSku = MercadoLibreListingClient.ReadSellerSku(item);
            var sku = remoteSku is { Length: <= 100 } ? remoteSku : $"ML-{publication.ExternalItemId}";
            var taken = await _context.ProductVariants
                .Where(v => v.OrganizationId == organizationId && v.Sku.ToUpper() == sku.ToUpper())
                .Select(v => v.Product.Title)
                .FirstOrDefaultAsync(cancellationToken);
            if (taken is not null || await _context.ProductVariants.AnyAsync(v => v.OrganizationId == organizationId && v.Sku.ToUpper() == sku.ToUpper(), cancellationToken))
                return NotChanged($"El SKU {sku} ya lo usa «{taken ?? "otro producto"}» en tu inventario. Cámbialo en uno de los dos y vuelve a intentar.");

            if (!string.Equals(remoteSku, sku, StringComparison.Ordinal))
            {
                var (saved, error) = await SendAsync(HttpMethod.Put, publication.ExternalItemId, token,
                    new { attributes = new[] { new { id = MercadoLibreListingClient.SellerSkuId, value_name = sku } } }, cancellationToken);
                if (!saved)
                    return NotChanged("Mercado Libre no aceptó el SKU: " + MercadoLibreListingClient.DescribeError(error));
            }

            stock = Math.Max(0, stock);
            publication.Stock = stock;
            publication.Product.Variants.Add(new ProductVariant
            {
                OrganizationId = organizationId,
                Sku = sku,
                AttributesJson = "{}",
                Price = publication.Price,
                Stock = stock,
                IsActive = true,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            await _context.SaveChangesAsync(cancellationToken);
            return new StockControlResult(true,
                $"Listo: el SKU {sku} empieza con {stock} piezas y ya quedó guardado en Mercado Libre. " +
                "Desde ahora las ventas, recepciones y ajustes de Inventario actualizan Mercado Libre.");
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is InvalidOperationException or HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning(exception, "Could not start stock control for publication {PublicationId}.", publicationId);
            return NotChanged("No hubo respuesta de Mercado Libre. Revisa que la cuenta esté conectada y vuelve a intentar en unos minutos.");
        }
    }

    private static StockControlResult NotChanged(string why) => new(false, why + " No se cambió nada.");

    private async Task<(bool Ok, string Content)> SendAsync(HttpMethod method, string itemId, string token, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method,
            $"{_listing.ApiBase}/items/{Uri.EscapeDataString(itemId)}{(method == HttpMethod.Get ? "?include_attributes=all" : "")}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var response = await _httpClientFactory.CreateClient().SendAsync(request, cancellationToken);
        return (response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(cancellationToken));
    }
}
