using MarketplaceSync.Web.Data;
using MarketplaceSync.Web.Models;
using MarketplaceSync.Web.Models.Marketplace;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceSync.Services.Products;

/// <summary>
/// Separa un producto con varias variantes en un producto por variante. Las cuentas con el formato nuevo de Mercado Libre
/// piden una publicación por color o medida; al llevar el mismo nombre de familia, Mercado Libre las junta en su página.
/// El SKU, sus piezas y su historial se van con cada variante.
/// </summary>
public sealed class VariantSplitService
{
    private readonly AppDbContext _context;
    public VariantSplitService(AppDbContext context) => _context = context;

    /// <summary>Regresa los productos resultantes (el original primero) o el motivo por el que no se puede.</summary>
    public async Task<(IReadOnlyList<int> ProductIds, string? Error)> SplitAsync(Guid organizationId, int productId, CancellationToken cancellationToken = default)
    {
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        // Bloquea el producto: dos clics no lo separan dos veces.
        await _context.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM "Products" WHERE "Id" = {productId} FOR UPDATE""", cancellationToken);
        var product = await _context.Products.Include(p => p.Variants).Include(p => p.MarketplacePublications)
            .FirstOrDefaultAsync(p => p.Id == productId && p.OrganizationId == organizationId, cancellationToken)
            ?? throw new KeyNotFoundException();

        var active = product.Variants.Where(v => v.IsActive).OrderBy(v => v.Id).ToList();
        if (active.Count < 2)
            return (Array.Empty<int>(), "Este producto ya no tiene varias variantes que separar.");
        if (product.MarketplacePublications.Any(p => !string.IsNullOrWhiteSpace(p.ExternalItemId) || p.PublishingStartedAt != null))
            return (Array.Empty<int>(), "Este producto ya está publicado o se está publicando; no se puede separar.");
        if (active.FirstOrDefault(v => string.IsNullOrWhiteSpace(v.AttributesJson) || v.AttributesJson.Trim() == "{}") is { } plain)
            return (Array.Empty<int>(), $"El SKU {plain.Sku} no dice en qué se distingue. Ponle un atributo en SKU y variantes (por ejemplo COLOR=Rojo).");

        var created = new List<Product>();
        foreach (var variant in active.Skip(1))
        {
            var copy = new Product();
            _context.Entry(copy).CurrentValues.SetValues(product);
            copy.Id = 0;
            copy.SourceGtin = null; // el código de barras es de una sola variante
            copy.SourceGtinCheckedAt = null;
            copy.SourceGtinOrigin = null;
            copy.CreatedAt = DateTime.UtcNow;
            copy.UpdatedAt = DateTime.UtcNow;
            foreach (var draft in product.MarketplacePublications)
                copy.MarketplacePublications.Add(new MarketplacePublication
                {
                    Product = copy,
                    MarketplaceAccountId = draft.MarketplaceAccountId,
                    Marketplace = draft.Marketplace,
                    Price = variant.Price ?? draft.Price,
                    Stock = Math.Max(0, variant.Stock),
                    CurrencyId = draft.CurrencyId,
                    CategoryId = draft.CategoryId,
                    ListingTypeId = draft.ListingTypeId,
                    Condition = draft.Condition,
                    AttributesJson = draft.AttributesJson,
                    UpdatedAt = DateTime.UtcNow
                });
            _context.Products.Add(copy);
            await _context.SaveChangesAsync(cancellationToken);
            variant.Product = copy;
            variant.ProductId = copy.Id;
            variant.UpdatedAt = DateTime.UtcNow;
            await _context.SupplyTripItems
                .Where(i => i.ProductVariantId == variant.Id && i.SupplyTrip.OrganizationId == organizationId)
                .ExecuteUpdateAsync(u => u.SetProperty(i => i.ProductId, copy.Id), cancellationToken);
            created.Add(copy);
        }
        foreach (var draft in product.MarketplacePublications)
        {
            draft.Price = active[0].Price ?? draft.Price;
            draft.Stock = Math.Max(0, active[0].Stock);
        }
        product.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (created.Select(p => p.Id).Prepend(product.Id).ToList(), null);
    }
}
