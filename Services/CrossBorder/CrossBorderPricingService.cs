using MarketplaceSync.Services.Interfaces;
using MarketplaceSync.Web.Data;
using MarketplaceSync.Web.Models.CrossBorder;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceSync.Services.CrossBorder;

public sealed class CrossBorderPricingService : ICrossBorderPricingService
{
    private readonly AppDbContext _dbContext;
    private readonly ExchangeRateService? _exchangeRates;

    public CrossBorderPricingService(AppDbContext dbContext, ExchangeRateService? exchangeRates = null)
    {
        _dbContext = dbContext;
        _exchangeRates = exchangeRates;
    }

    /// <summary>Desde este precio el envío gratis corre por cuenta del vendedor.</summary>
    private const decimal FreeShippingFromMxn = 299m;

    /// <summary>Cargo fijo aproximado de Mercado Libre abajo de ese precio.</summary>
    private const decimal FixedFeeMxn = 25m;

    public async Task<CrossBorderSettings> GetOrCreateSettingsAsync(
        Guid organizationId,
        CancellationToken cancellationToken = default)
    {
        var settings = await _dbContext.CrossBorderSettings
            .FirstOrDefaultAsync(x => x.OrganizationId == organizationId, cancellationToken);

        if (settings is not null)
            return settings;

        settings = new CrossBorderSettings
        {
            OrganizationId = organizationId,
            UsdToMxnRate = 20.0000m,
            ImportFeePercent = 15.00m,
            AdditionalHandlingFeeUsd = 0.00m,
            TargetProfitMarginPercent = 25.00m,
            MinProfitAmountMxn = 150.00m,
            EstimatedShippingMxn = 122.50m,
            DefaultMarketplaceFeePercent = 15.50m,
            PlatformTaxWithholdingPercent = 31.03m,
            AutoPublishEnabled = false,
            UpdatedAt = DateTime.UtcNow
        };

        _dbContext.CrossBorderSettings.Add(settings);
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            // Otra pantalla o tarea la creó en este mismo momento: se usa esa.
            _dbContext.Entry(settings).State = EntityState.Detached;
            return await _dbContext.CrossBorderSettings.SingleAsync(x => x.OrganizationId == organizationId, cancellationToken);
        }

        // Una cuenta nueva no debe calcular con el dólar de ejemplo hasta la siguiente actualización programada.
        if (_exchangeRates is not null)
            await _exchangeRates.UpdateAllAsync(organizationId, cancellationToken);
        return settings;
    }

    public async Task<CrossBorderSettings> SaveSettingsAsync(
        CrossBorderSettings settings,
        CancellationToken cancellationToken = default)
    {
        settings.UpdatedAt = DateTime.UtcNow;
        if (settings.Id == 0)
        {
            _dbContext.CrossBorderSettings.Add(settings);
        }
        else
        {
            _dbContext.CrossBorderSettings.Update(settings);
        }

        await _dbContext.SaveChangesAsync(cancellationToken);
        return settings;
    }

    public CrossBorderPricingBreakdown CalculatePricing(
        decimal sourcePriceUsd,
        CrossBorderSettings settings,
        decimal? customMarketplaceFeePercent = null)
    {
        var exchangeRate = settings.UsdToMxnRate > 0 ? settings.UsdToMxnRate : 20.0000m;
        var productCostMxn = Math.Round(sourcePriceUsd * exchangeRate, 2);
        return CalculateInternal(
            sourcePriceUsd,
            exchangeRate,
            productCostMxn,
            settings,
            customMarketplaceFeePercent);
    }

    public CrossBorderPricingBreakdown CalculatePricingFromMxn(
        decimal productCostMxn,
        CrossBorderSettings settings,
        decimal? customMarketplaceFeePercent = null)
    {
        var exchangeRate = settings.UsdToMxnRate > 0 ? settings.UsdToMxnRate : 20.0000m;
        var sourcePriceUsd = exchangeRate > 0 ? Math.Round(productCostMxn / exchangeRate, 2) : 0m;
        return CalculateInternal(
            sourcePriceUsd,
            exchangeRate,
            productCostMxn,
            settings,
            customMarketplaceFeePercent);
    }

    public CrossBorderProfitEstimate CalculateProfitAtPrice(
        decimal sourcePriceUsd,
        decimal listingPriceMxn,
        CrossBorderSettings settings,
        decimal? customMarketplaceFeePercent = null)
    {
        var usd = Math.Max(0m, sourcePriceUsd);
        return Estimate(LandedCostMxn(usd, "USD", settings), listingPriceMxn, settings, customMarketplaceFeePercent, null) with { SourcePriceUsd = sourcePriceUsd };
    }

    public KitSuggestion? SuggestKit(decimal landedCostMxn, decimal unitPriceMxn, CrossBorderSettings settings)
    {
        const decimal threshold = 299m;
        if (unitPriceMxn <= 0 || unitPriceMxn >= threshold || landedCostMxn <= 0)
            return null;

        var quantity = (int)Math.Ceiling(threshold / unitPriceMxn);
        if (quantity > 6)
            return null; // un kit de más de 6 piezas ya no es razonable

        // El kit se ofrece con un pequeño descuento (5%) para que sea atractivo, redondeado a pesos.
        var kitPrice = Math.Max(threshold, Math.Ceiling(unitPriceMxn * quantity * 0.95m));
        var single = CalculateProfitFromLandedCost(landedCostMxn, unitPriceMxn, settings);
        var kit = CalculateProfitFromLandedCost(landedCostMxn * quantity, kitPrice, settings);
        var kitPerUnit = Math.Round(kit.NetProfitMxn / quantity, 2);

        return new KitSuggestion(
            quantity,
            kitPrice,
            single.NetProfitMxn,
            kit.NetProfitMxn,
            kitPerUnit,
            kit.NetProfitMxn > single.NetProfitMxn * quantity);
    }

    public decimal LandedCostMxn(decimal sourceCost, string? currency, CrossBorderSettings settings)
    {
        if (string.Equals(currency, "MXN", StringComparison.OrdinalIgnoreCase))
            return Math.Round(sourceCost, 2); // ya está en pesos y en Juárez

        var exchangeRate = settings.UsdToMxnRate > 0 ? settings.UsdToMxnRate : 20.0000m;
        var productCostMxn = sourceCost * exchangeRate;
        var importFeeRate = Math.Max(0m, settings.ImportFeePercent / 100m);
        return Math.Round(productCostMxn * (1 + importFeeRate) + settings.AdditionalHandlingFeeUsd * exchangeRate, 2);
    }

    /// <summary>
    /// Precio para ganar lo que pide Costos de cruce (margen objetivo o ganancia mínima, lo que sea mayor)
    /// partiendo del costo ya puesto en Juárez. <paramref name="feePercent"/> es la comisión real de la publicación si se conoce.
    /// </summary>
    public decimal SuggestPriceFromLandedCost(decimal landedCostMxn, CrossBorderSettings settings, decimal? feePercent = null)
    {
        var target = TargetProfit(landedCostMxn, settings);
        var deductionRate = Math.Clamp(
            ((feePercent ?? settings.DefaultMarketplaceFeePercent) + settings.PlatformTaxWithholdingPercent) / 100m,
            0.05m, 0.85m);

        var price = (landedCostMxn + settings.EstimatedShippingMxn + target) / (1m - deductionRate);
        if (price < FreeShippingFromMxn)
            price = (landedCostMxn + FixedFeeMxn + target) / (1m - deductionRate);
        return Math.Ceiling(price);
    }

    public CrossBorderProfitEstimate CalculateProfitFromLandedCost(
        decimal landedCostMxn,
        decimal listingPriceMxn,
        CrossBorderSettings settings,
        decimal? actualSaleFeeMxn = null) =>
        Estimate(landedCostMxn, listingPriceMxn, settings, null, actualSaleFeeMxn);

    /// <summary>
    /// La única cuenta de ganancia a un precio dado. Desde $299 el vendedor paga el envío; abajo, Mercado Libre
    /// cobra un cargo fijo (la comisión real de listing_prices ya lo trae incluido).
    /// </summary>
    private static CrossBorderProfitEstimate Estimate(
        decimal landedCostMxn, decimal listingPriceMxn, CrossBorderSettings settings, decimal? feePercent, decimal? actualSaleFeeMxn)
    {
        var exchangeRate = Rate(settings);
        var marketplaceFeeMxn = actualSaleFeeMxn ??
            Math.Round(listingPriceMxn * ((feePercent ?? settings.DefaultMarketplaceFeePercent) / 100m), 2);
        var shippingOrFixedFeeMxn = listingPriceMxn >= FreeShippingFromMxn ? settings.EstimatedShippingMxn
            : actualSaleFeeMxn.HasValue ? 0m : FixedFeeMxn;
        var taxWithholdingMxn = Math.Round(listingPriceMxn * (settings.PlatformTaxWithholdingPercent / 100m), 2);

        var netProfitMxn = Math.Round(
            listingPriceMxn - landedCostMxn - shippingOrFixedFeeMxn - marketplaceFeeMxn - taxWithholdingMxn, 2);
        var netMarginPercent = listingPriceMxn > 0 ? Math.Round(netProfitMxn / listingPriceMxn * 100m, 2) : 0m;

        return new CrossBorderProfitEstimate(
            exchangeRate > 0 ? Math.Round(landedCostMxn / exchangeRate, 2) : 0m,
            exchangeRate, landedCostMxn, listingPriceMxn, shippingOrFixedFeeMxn, marketplaceFeeMxn,
            taxWithholdingMxn, netProfitMxn, netMarginPercent, netProfitMxn >= settings.MinProfitAmountMxn);
    }

    private static decimal Rate(CrossBorderSettings settings) => settings.UsdToMxnRate > 0 ? settings.UsdToMxnRate : 20.0000m;

    private CrossBorderPricingBreakdown CalculateInternal(
        decimal sourcePriceUsd,
        decimal exchangeRate,
        decimal productCostMxn,
        CrossBorderSettings settings,
        decimal? customMarketplaceFeePercent)
    {
        var importTaxesMxn = Math.Round(
            productCostMxn * Math.Max(0m, settings.ImportFeePercent / 100m) + settings.AdditionalHandlingFeeUsd * exchangeRate, 2);
        var landed = productCostMxn + importTaxesMxn;
        var feePercent = customMarketplaceFeePercent ?? settings.DefaultMarketplaceFeePercent;
        var price = SuggestPriceFromLandedCost(landed, settings, feePercent);
        var estimate = Estimate(landed, price, settings, feePercent, null);

        return new CrossBorderPricingBreakdown(
            sourcePriceUsd, exchangeRate, productCostMxn, importTaxesMxn, landed,
            estimate.ShippingOrFixedFeeMxn, TargetProfit(landed, settings),
            feePercent, estimate.MarketplaceFeeMxn,
            settings.PlatformTaxWithholdingPercent, estimate.TaxWithholdingMxn,
            price, estimate.NetProfitMxn, estimate.NetMarginPercent, estimate.IsProfitable);
    }

    private static decimal TargetProfit(decimal landedCostMxn, CrossBorderSettings settings) => Math.Max(
        Math.Round(landedCostMxn * (Math.Max(0m, settings.TargetProfitMarginPercent) / 100m), 2),
        settings.MinProfitAmountMxn);
}
