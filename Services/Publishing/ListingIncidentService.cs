using MarketplaceSync.Web.Data;
using MarketplaceSync.Web.Models.Marketplace;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceSync.Services.Publishing;

/// <summary>Historial de publicaciones rechazadas o sin confirmar. El mismo error repetido suma veces en lugar de llenar la lista.</summary>
public sealed class ListingIncidentService
{
    public const string Rejected = "rejected";
    public const string Unconfirmed = "unconfirmed";

    private readonly AppDbContext _context;
    public ListingIncidentService(AppDbContext context) => _context = context;

    public async Task RecordAsync(Guid organizationId, int productId, int? accountId, string kind, string source,
        string message, string? rawError = null, CancellationToken cancellationToken = default)
    {
        message = Cut(string.IsNullOrWhiteSpace(message) ? "Mercado Libre no dio detalles." : message.Trim(), 1000)!;
        var open = await _context.ListingIncidents
            .Where(i => i.OrganizationId == organizationId && i.ProductId == productId && i.MarketplaceAccountId == accountId &&
                        i.ResolvedAt == null && i.Kind == kind && i.Message == message)
            .OrderByDescending(i => i.Id).FirstOrDefaultAsync(cancellationToken);
        if (open is null)
            _context.ListingIncidents.Add(open = new ListingIncident
            {
                OrganizationId = organizationId, ProductId = productId, MarketplaceAccountId = accountId, Kind = kind, Message = message
            });
        else
            open.Times++;
        open.Source = source;
        open.RawError = Cut(rawError, 4000);
        open.LastAt = DateTime.UtcNow;
        await _context.SaveChangesAsync(cancellationToken);
    }

    public Task<int> ResolveAsync(Guid organizationId, int productId, int? accountId, CancellationToken cancellationToken = default) =>
        _context.ListingIncidents
            .Where(i => i.OrganizationId == organizationId && i.ProductId == productId && i.MarketplaceAccountId == accountId && i.ResolvedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(i => i.ResolvedAt, DateTime.UtcNow).SetProperty(i => i.Resolution, "published"), cancellationToken);

    private static string? Cut(string? value, int max) => value is { } v && v.Length > max ? v[..max] : value;
}
