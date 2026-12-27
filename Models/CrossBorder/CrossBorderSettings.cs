using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;

namespace MarketplaceSync.Web.Models.CrossBorder;

public class CrossBorderSettings
{
    [Key]
    public int Id { get; set; }

    public Guid OrganizationId { get; set; }

    [ValidateNever]
    public Organization? Organization { get; set; }

    /// <summary>
    /// Tipo de cambio USD a MXN (ej. 20.25).
    /// </summary>
    [Column(TypeName = "numeric(10,4)")]
    public decimal UsdToMxnRate { get; set; } = 20.0000m;

    /// <summary>Actualizar el tipo de cambio solo todos los días (oficial + el margen de abajo).</summary>
    public bool AutoExchangeRate { get; set; } = true;

    /// <summary>
    /// Cuánto más caro que el oficial te cuesta el dólar (tarjeta o casa de cambio). Ej. 2.00 = 2% arriba.
    /// </summary>
    [Column(TypeName = "numeric(5,2)")]
    public decimal ExchangeRateMarkupPercent { get; set; } = 0.00m;

    /// <summary>Tipo de cambio oficial de la última actualización (sin margen).</summary>
    [Column(TypeName = "numeric(10,4)")]
    public decimal? OfficialUsdToMxnRate { get; set; }

    public DateTime? ExchangeRateUpdatedAt { get; set; }

    [MaxLength(60)]
    public string? ExchangeRateSource { get; set; }

    /// <summary>El tipo de cambio automático nunca se leyó o lleva más de dos días sin actualizarse.</summary>
    [NotMapped]
    public bool ExchangeRateIsStale =>
        AutoExchangeRate && (ExchangeRateUpdatedAt is not { } at || DateTime.UtcNow - at > TimeSpan.FromHours(48));

    /// <summary>
    /// Porcentaje estimado de cruce e importación (arancel + DTA + IVA fronterizo o comisión de comercializadora).
    /// Ejemplo: 15.00 para 15%.
    /// </summary>
    [Column(TypeName = "numeric(6,2)")]
    public decimal ImportFeePercent { get; set; } = 15.00m;

    /// <summary>
    /// Cuota fija adicional en USD por paquete (ej. manejo en PO Box El Paso o costo de puente).
    /// </summary>
    [Column(TypeName = "numeric(10,2)")]
    public decimal AdditionalHandlingFeeUsd { get; set; } = 0.00m;

    /// <summary>
    /// Margen neto de ganancia deseado en porcentaje (ej. 25.00 para 25%).
    /// </summary>
    [Column(TypeName = "numeric(6,2)")]
    public decimal TargetProfitMarginPercent { get; set; } = 25.00m;

    /// <summary>
    /// Ganancia neta mínima en pesos mexicanos (ej. $150.00 MXN).
    /// </summary>
    [Column(TypeName = "numeric(10,2)")]
    public decimal MinProfitAmountMxn { get; set; } = 150.00m;

    /// <summary>
    /// Costo de Mercado Envíos asumido por el vendedor en productos >= $299 MXN (ej. $110.00 MXN).
    /// </summary>
    [Column(TypeName = "numeric(10,2)")]
    public decimal EstimatedShippingMxn { get; set; } = 122.50m;

    /// <summary>
    /// Comisión de Mercado Libre predeterminada para autopartes si no se conoce la categoría exacta (ej. 14.50%).
    /// </summary>
    [Column(TypeName = "numeric(6,2)")]
    public decimal DefaultMarketplaceFeePercent { get; set; } = 15.50m;

    /// <summary>
    /// Porcentaje de retención de impuestos de Mercado Libre (1% ISR + 8% IVA = 9% para persona física con RFC).
    /// </summary>
    [Column(TypeName = "numeric(6,2)")]
    public decimal PlatformTaxWithholdingPercent { get; set; } = 31.03m;

    /// <summary>
    /// Si está habilitado, los productos extraídos que cumplan atributos y margen se publican automáticamente.
    /// </summary>
    public bool AutoPublishEnabled { get; set; } = false;

    /// <summary>
    /// Cuántos productos del radar (los de más demanda y ganancia) se dejan preparados por semana, sin publicar.
    /// 0 = no preparar en automático.
    /// </summary>
    public int AutoPrepareWeekly { get; set; } = 10;

    /// <summary>Al marcar una compra como recibida, publicar el producto si ya está completo.</summary>
    public bool PublishOnReceipt { get; set; } = false;

    /// <summary>
    /// El agente de importación revisa cada día los candidatos del Radar con IA (que coincida la pieza,
    /// que no esté repetida, que el margen aguante) e importa los que valen la pena, hasta AutoPrepareWeekly por semana.
    /// </summary>
    public bool ImportAgentEnabled { get; set; } = false;

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
