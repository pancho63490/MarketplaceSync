using MarketplaceSync.Web.Models.Inventory;
using MarketplaceSync.Web.Models;

namespace MarketplaceSync.Web.ViewModels.Inventory;

public sealed class InventoryIndexViewModel
{
    public IReadOnlyList<InventoryVariantRowViewModel> Variants { get; init; }
        = Array.Empty<InventoryVariantRowViewModel>();
    public IReadOnlyList<InventoryMovement> RecentMovements { get; init; }
        = Array.Empty<InventoryMovement>();
    public string? Search { get; init; }
    public bool LowStockOnly { get; init; }
    public int TotalVariants { get; init; }
    public int TotalUnits { get; init; }
    public int LowStockVariants { get; init; }
    public int OutOfStockVariants { get; init; }

    public IReadOnlyDictionary<int, MarketplaceSync.Services.Inventory.StockStatus> Status { get; init; }
        = new Dictionary<int, MarketplaceSync.Services.Inventory.StockStatus>();
    public int ReservedUnits { get; init; }
    public int InTransitUnits { get; init; }
    public int DamagedUnits { get; init; }

    /// <summary>Piezas por SKU que no se publican (reserva general).</summary>
    public int StockReserve { get; init; }
    public IReadOnlyList<MarketplaceSync.Services.Inventory.ExpiringLot> ExpiringLots { get; init; }
        = Array.Empty<MarketplaceSync.Services.Inventory.ExpiringLot>();
    public IReadOnlyDictionary<int, (DateOnly ExpiresOn, int Units, int LotUnits)> NextExpiryByVariant { get; init; }
        = new Dictionary<int, (DateOnly ExpiresOn, int Units, int LotUnits)>();
}

public sealed class InventoryVariantRowViewModel
{
    public ProductVariant Variant { get; init; } = null!;
    public int NetSoldUnits { get; init; }
}
