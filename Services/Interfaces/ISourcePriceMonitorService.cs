namespace MarketplaceSync.Services.Interfaces;

/// <summary>
/// Result of a single product source check for the price/stock monitor.
/// </summary>
public sealed record SourceCheckResult(
    int ProductId,
    bool StockChanged,
    bool PriceChanged,
    int? NewStock,
    decimal? NewSourcePrice,
    decimal? NewListingPriceMxn,
    string Outcome);

public interface ISourcePriceMonitorService
{
    /// <summary>
    /// Checks all active products that have a SourceUrl from eBay/Amazon/AliExpress.
    /// Updates stock/cost in DB; pauses or restores listings on stock changes, never changes their price.
    /// Returns the organizations whose source cost changed.
    /// Designed to be called by Hangfire every 4 hours.
    /// </summary>
    Task<IReadOnlyCollection<Guid>> MonitorAllProductsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks a single product's source price/stock.
    /// </summary>
    Task<SourceCheckResult> CheckProductAsync(int productId, CancellationToken cancellationToken = default);
}
