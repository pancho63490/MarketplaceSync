using System.Net.Http.Headers;
using System.Text.Json;
using MarketplaceSync.Web.Data;
using MarketplaceSync.Web.Models.Marketplace;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceSync.Services.MercadoLibre;

/// <summary>Message == null: se puede publicar. AlreadyPublished: ya existía y quedó ligada al producto.</summary>
public sealed record PublishClaim(bool AlreadyPublished, string? Message);

/// <summary>
/// Un producto se crea una sola vez en Mercado Libre. Antes de crear se aparta la publicación en la base (solo un envío
/// gana). Si el intento anterior quedó sin respuesta, primero se busca en Mercado Libre por la marca interna del producto.
/// </summary>
public sealed class PublishGuard
{
    /// <summary>Más que el tiempo máximo de espera de una llamada (100 s).</summary>
    private static readonly TimeSpan InProgress = TimeSpan.FromMinutes(3);

    public const string NotConfirmed =
        "Mercado Libre no confirmó si se publicó. Espera 3 minutos y vuelve a intentar: antes de crear otra, reviso si esta ya quedó.";

    public const string Busy = "Este producto ya se está publicando. Espera 3 minutos antes de volver a intentar.";

    private readonly AppDbContext _context;
    private readonly MercadoLibreListingClient _listing;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<PublishGuard> _logger;

    public PublishGuard(AppDbContext context, MercadoLibreListingClient listing, IHttpClientFactory httpClientFactory, ILogger<PublishGuard> logger)
    {
        _context = context;
        _listing = listing;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public async Task<PublishClaim> ClaimAsync(
        MarketplacePublication publication, Guid organizationId, string accessToken, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(publication.ExternalItemId))
            return new PublishClaim(false, null); // es una actualización: no crea nada

        if (publication.Id == 0)
        {
            try
            {
                await _context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException exception) when (exception.InnerException is Npgsql.PostgresException { SqlState: "23505" })
            {
                // Otro envío creó la misma publicación en este instante.
                _context.Entry(publication).State = EntityState.Detached;
                return new PublishClaim(false, Busy);
            }
        }

        var now = DateTime.UtcNow;
        var previous = await _context.MarketplacePublications.AsNoTracking()
            .Where(p => p.Id == publication.Id && p.Product.OrganizationId == organizationId)
            .Select(p => p.PublishingStartedAt)
            .FirstOrDefaultAsync(cancellationToken);
        var staleBefore = now - InProgress;
        var claimed = await _context.MarketplacePublications
            .Where(p => p.Id == publication.Id && p.Product.OrganizationId == organizationId &&
                        (p.ExternalItemId == null || p.ExternalItemId == "") &&
                        (p.PublishingStartedAt == null || p.PublishingStartedAt < staleBefore))
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.PublishingStartedAt, now), cancellationToken);
        if (claimed == 0)
        {
            var itemId = await _context.MarketplacePublications.AsNoTracking()
                .Where(p => p.Id == publication.Id).Select(p => p.ExternalItemId).FirstOrDefaultAsync(cancellationToken);
            return string.IsNullOrWhiteSpace(itemId)
                ? new PublishClaim(false, Busy)
                : new PublishClaim(true, $"Este producto ya está publicado en Mercado Libre ({itemId}); no se creó otra publicación.");
        }

        Remember(publication, now);
        if (previous is null)
            return new PublishClaim(false, null);

        // El intento anterior no tuvo respuesta: ¿sí se creó?
        var sellerId = await _context.MarketplaceAccounts.AsNoTracking()
            .Where(a => a.Id == publication.MarketplaceAccountId && a.OrganizationId == organizationId)
            .Select(a => a.ExternalAccountId)
            .FirstOrDefaultAsync(cancellationToken);
        try
        {
            var found = sellerId is null ? null : await FindAsync(sellerId, publication.ProductId, accessToken, cancellationToken);
            if (found is null)
                return new PublishClaim(false, null);

            publication.ExternalItemId = found;
            publication.Status = "active";
            publication.IsPublished = true;
            publication.PublishedAt = now;
            publication.PublishingStartedAt = null;
            await _context.SaveChangesAsync(cancellationToken);
            return new PublishClaim(true, $"El intento anterior sí se publicó ({found}): ya quedó ligado y no se creó otra publicación.");
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning(exception, "Could not check previous publication of product {ProductId}.", publication.ProductId);
            return new PublishClaim(false, "No pude revisar en Mercado Libre si el intento anterior se publicó, así que no creé otra. Vuelve a intentar en 3 minutos.");
        }
    }

    /// <summary>Mercado Libre rechazó la publicación: no se creó nada y se puede intentar de nuevo.</summary>
    public async Task ReleaseAsync(MarketplacePublication publication, CancellationToken cancellationToken = default)
    {
        Remember(publication, null);
        await _context.MarketplacePublications.Where(p => p.Id == publication.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.PublishingStartedAt, (DateTime?)null), cancellationToken);
    }

    /// <summary>El valor ya está en la base (ExecuteUpdate): se refleja en la entidad para que los cambios siguientes sí se guarden.</summary>
    private void Remember(MarketplacePublication publication, DateTime? value)
    {
        var property = _context.Entry(publication).Property(p => p.PublishingStartedAt);
        property.CurrentValue = value;
        property.OriginalValue = value;
        property.IsModified = false;
    }

    private async Task<string?> FindAsync(string sellerId, int productId, string accessToken, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"{_listing.ApiBase}/users/{Uri.EscapeDataString(sellerId)}/items/search?sku={Uri.EscapeDataString(MercadoLibreListingClient.PublishMark(productId))}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await _httpClientFactory.CreateClient().SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return document.RootElement.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array
            ? results.EnumerateArray().Select(x => x.GetString()).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))
            : null;
    }
}
