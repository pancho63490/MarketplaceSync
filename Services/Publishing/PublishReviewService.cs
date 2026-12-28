using System.Globalization;
using System.Text.RegularExpressions;
using MarketplaceSync.Services.Automation;
using MarketplaceSync.Services.Interfaces;
using MarketplaceSync.Services.Photos;
using MarketplaceSync.Web.Data;
using MarketplaceSync.Web.Models;
using MarketplaceSync.Web.Models.CrossBorder;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceSync.Services.Publishing;

/// <summary>Lo que se va a publicar. Los costos escritos en el formulario mandan sobre los calculados.</summary>
public sealed record PublishDraft(
    string? Title, decimal Price, int Stock, string? CategoryId, string ListingTypeId, string? ImageUrl, string? AccessToken, bool HasOwnStock,
    decimal? UnitCostMxn = null, decimal? ShippingMxn = null, decimal? TaxPercent = null, decimal OtherCostsMxn = 0);

/// <summary><see cref="Blocks"/>: el piloto no publica; a mano hay que aceptarlo expresamente.</summary>
public sealed record PublishWarning(string Message, bool Blocks);

public sealed record PublishReview(
    decimal PriceMxn, decimal? CostMxn, bool CostIsReal, decimal FeeMxn, bool FeeIsReal, decimal ShippingOrFixedFeeMxn,
    decimal TaxMxn, decimal TaxPercent, decimal OtherCostsMxn, decimal? ProfitMxn, decimal? MarginPercent, decimal? SuggestedPriceMxn,
    IReadOnlyList<PublishWarning> Warnings)
{
    public bool HasBlocks => Warnings.Any(w => w.Blocks);
}

/// <summary>Revisión final antes de publicar: cuánto queda y qué puede salir mal. La usan la vista previa y el piloto con IA.</summary>
public sealed class PublishReviewService
{
    private delegate void WarnAction(string message, bool blocks);

    private static readonly CultureInfo Mx = CultureInfo.GetCultureInfo("es-MX");

    private readonly AppDbContext _context;
    private readonly ICrossBorderPricingService _pricing;
    private readonly IMercadoLibreFeeService _fees;
    private readonly PhotoStudioService? _photos;
    private readonly ILogger<PublishReviewService> _logger;

    public PublishReviewService(AppDbContext context, ICrossBorderPricingService pricing, IMercadoLibreFeeService fees,
        ILogger<PublishReviewService> logger, PhotoStudioService? photos = null)
    {
        _context = context;
        _pricing = pricing;
        _fees = fees;
        _logger = logger;
        _photos = photos;
    }

    public async Task<PublishReview> ReviewAsync(Guid organizationId, Product product, PublishDraft draft, CancellationToken cancellationToken = default)
    {
        var settings = await _pricing.GetOrCreateSettingsAsync(organizationId, cancellationToken);
        var warnings = new List<PublishWarning>();
        void Warn(string message, bool blocks = false) => warnings.Add(new PublishWarning(message, blocks));

        var realFee = await RealFeeAsync(draft, cancellationToken);
        var costs = new CrossBorderSettings
        {
            UsdToMxnRate = settings.UsdToMxnRate,
            ImportFeePercent = settings.ImportFeePercent,
            AdditionalHandlingFeeUsd = settings.AdditionalHandlingFeeUsd,
            TargetProfitMarginPercent = settings.TargetProfitMarginPercent,
            MinProfitAmountMxn = settings.MinProfitAmountMxn,
            DefaultMarketplaceFeePercent = settings.DefaultMarketplaceFeePercent,
            EstimatedShippingMxn = draft.ShippingMxn is > 0 ? draft.ShippingMxn.Value : settings.EstimatedShippingMxn,
            PlatformTaxWithholdingPercent = draft.TaxPercent ?? settings.PlatformTaxWithholdingPercent
        };
        var calculated = ProductCost.Landed(product, settings, _pricing);
        var cost = draft.UnitCostMxn is > 0 ? draft.UnitCostMxn : calculated;
        var estimate = _pricing.CalculateProfitFromLandedCost(cost ?? 0m, draft.Price, costs, realFee);
        decimal? profit = cost is null ? null : estimate.NetProfitMxn - draft.OtherCostsMxn;
        decimal? suggested = cost is null ? null : _pricing.SuggestPriceFromLandedCost(cost.Value + draft.OtherCostsMxn, costs,
            realFee is { } fee && draft.Price > 0 ? Math.Round(fee / draft.Price * 100m, 2) : null);

        // Dinero
        if (profit is null)
            Warn("No sé cuánto te cuesta, así que no puedo decirte si ganas o pierdes. Escribe el costo antes de publicar.", true);
        else if (profit < 0)
            Warn($"A este precio pierdes {Money(-profit.Value)} por pieza.", true);
        else if (profit < settings.MinProfitAmountMxn)
            Warn($"Ganas {Money(profit.Value)}, menos de tu mínimo de {Money(settings.MinProfitAmountMxn)}.");
        if (suggested is > 0 && draft.Price > suggested * 1.5m)
            Warn($"El precio es mucho más alto que el sugerido ({Money(suggested.Value)}). Revisa que no sobre un número.");
        if (settings.ExchangeRateIsStale)
            Warn("El dólar no está actualizado: revisa Costos de cruce antes de confiar en la ganancia.");

        if (draft.TaxPercent == 0 && settings.PlatformTaxWithholdingPercent > 0)
            Warn($"La retención de impuestos está en 0%, pero en Costos de cruce tienes {settings.PlatformTaxWithholdingPercent.ToString("0.##", Mx)}%. Con esa ganarías menos.");

        // Piezas
        if (!draft.HasOwnStock)
            Warn($"{(draft.Stock == 1 ? "Esta pieza no está" : $"Estas {draft.Stock} piezas no están")} en tu Inventario. Publica solo lo que ya tienes: si te compran, tendrás que entregar a tiempo.");

        // Foto
        await ReviewPhotoAsync(product, draft, Warn, cancellationToken);

        // Título
        foreach (var issue in Ai.TitleQuality.Review(draft.Title ?? string.Empty).Where(i => !i.Blocks))
            Warn("Título: " + issue.Message);
        if (Regex.IsMatch(draft.Title ?? string.Empty, @"\b(19|20)\d{2}\b"))
            Warn("El título menciona años de vehículo: confirma que la pieza les queda a todos.");

        // Repetido
        if (await _context.MarketplacePublications.AsNoTracking().AnyAsync(p =>
                p.ProductId != product.Id && p.IsPublished && p.Product.OrganizationId == organizationId && p.Status != "closed" &&
                ((product.SourceProductId != null && product.SourceProductId != "" && p.Product.SourceProductId == product.SourceProductId &&
                  p.Product.SourceMarketplace == product.SourceMarketplace)) &&
                p.Product.Title == product.Title && !p.Product.Variants.Any(v => v.IsActive && v.AttributesJson != "{}"), cancellationToken))
            Warn("Ya tienes publicado otro producto del mismo anuncio. Revísalo en Productos → Repetidos antes de duplicarlo.", true);

        return new PublishReview(draft.Price, cost, draft.UnitCostMxn is null or 0 ? product.RealLandedCostMxn is > 0 : draft.UnitCostMxn == product.RealLandedCostMxn,
            estimate.MarketplaceFeeMxn, realFee is not null, estimate.ShippingOrFixedFeeMxn, estimate.TaxWithholdingMxn,
            costs.PlatformTaxWithholdingPercent, draft.OtherCostsMxn, profit,
            profit is null || draft.Price <= 0 ? null : Math.Round(profit.Value / draft.Price * 100m, 1), suggested,
            warnings.OrderByDescending(w => w.Blocks).ToList());
    }

    private async Task<decimal?> RealFeeAsync(PublishDraft draft, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(draft.AccessToken) || string.IsNullOrWhiteSpace(draft.CategoryId) || draft.Price <= 0)
            return null;
        try
        {
            var fee = (await _fees.EstimateAsync(draft.AccessToken, draft.CategoryId, draft.Price, "MXN", draft.ListingTypeId, cancellationToken)).SaleFeeAmount;
            return fee > 0 ? fee : null;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation(exception, "Real fee unavailable for {Category}; using the estimated percentage.", draft.CategoryId);
            return null;
        }
    }

    private async Task ReviewPhotoAsync(Product product, PublishDraft draft, WarnAction warn, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(draft.ImageUrl))
        {
            warn("No tiene foto.", true);
            return;
        }
        // Solo se conoce la revisión de la foto guardada; si en el formulario se puso otra, se mira en la vista previa.
        if (!string.Equals(draft.ImageUrl, product.ImageUrl, StringComparison.Ordinal))
            return;
        if (product.PhotoCheck is null && _photos is { ToolAvailable: true })
        {
            try
            {
                await _photos.CheckAsync(product, cancellationToken);
                await _context.SaveChangesAsync(cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogInformation(exception, "Photo check unavailable for product {Product}.", product.Id);
            }
        }
        if (product.PhotoCheck is "busy" or "small" or "error" or "plain")
        {
            var state = PhotoStudioService.Describe(product.PhotoCheck);
            warn($"Foto · {state.Label}: {state.Help}", false);
        }
        if (!string.IsNullOrWhiteSpace(product.OriginalImageUrl))
            warn("La app cambió el fondo de la foto. Compárala con la original antes de publicar.", false);
    }

    private static string Money(decimal value) => value.ToString("C0", Mx);
}
