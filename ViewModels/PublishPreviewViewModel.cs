using MarketplaceSync.Services.Publishing;
using MarketplaceSync.Web.Models;

namespace MarketplaceSync.Web.ViewModels;

public sealed class PublishPreviewViewModel
{
    public required PublishToMercadoLibreRequest Input { get; init; }
    public required PublishReview Review { get; init; }
    public string? AccountName { get; init; }
    public string? OriginalImageUrl { get; init; }
    public bool IsUpdate { get; init; }
    public bool MustAccept { get; init; }
    public IReadOnlyList<ProductVariant> Variants { get; init; } = Array.Empty<ProductVariant>();
}
