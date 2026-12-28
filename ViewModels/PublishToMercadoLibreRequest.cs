using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc.Rendering;
using MarketplaceSync.Web.Services;

namespace MarketplaceSync.Web.ViewModels
{
    public class PublishToMercadoLibreRequest
    {
        /// <summary>De dónde salió el código de barras prellenado (para mostrarlo bajo el campo).</summary>
        public string? GtinSource { get; set; }

        /// <summary>Tipos de publicación que la cuenta puede usar en la categoría (null = no se pudo consultar).</summary>
        public List<MarketplaceSync.Services.MercadoLibre.ListingTypeOption>? ListingTypeOptions { get; set; }

        /// <summary>Aviso cuando se cambió el tipo elegido porque no estaba disponible.</summary>
        public string? ListingTypeNote { get; set; }

        /// <summary>Respuesta original de Mercado Libre al rechazar (se muestra plegada).</summary>
        public string? MercadoLibreRawError { get; set; }

        /// <summary>Códigos de barras posibles encontrados en internet cuando ninguno coincidió del todo.</summary>
        public List<MarketplaceSync.Services.Products.BarcodeCandidate> GtinCandidates { get; set; } = new();

        /// <summary>El vendedor ya vio la vista previa y confirmó. Sin esto nada se manda a Mercado Libre.</summary>
        public bool Confirmed { get; set; }

        /// <summary>Aceptó expresamente publicar con una advertencia grave (por ejemplo, con pérdida).</summary>
        public bool AcceptRisks { get; set; }

        /// <summary>La cuenta pide una publicación por variante: se ofrece separar el producto.</summary>
        public bool CanSplitVariants { get; set; }

        public int ProductId { get; set; }

        [Required(ErrorMessage = "Selecciona la cuenta de Mercado Libre.")]
        public int? MarketplaceAccountId { get; set; }

        public List<SelectListItem> Accounts { get; set; } = new();

        [Required(ErrorMessage = "El título es requerido.")]
        [MaxLength(60, ErrorMessage = "Mercado Libre permite máximo 60 caracteres en el título.")]
        public string Title { get; set; } = string.Empty;

        public string? Description { get; set; }

        [Required(ErrorMessage = "El precio es requerido.")]
        [Range(1, 999999999, ErrorMessage = "El precio debe ser mayor a 0.")]
        public decimal Price { get; set; }

        [Required(ErrorMessage = "El stock es requerido.")]
        [Range(1, 999999, ErrorMessage = "El stock debe ser mayor a 0.")]
        public int Stock { get; set; } = 1;

        [Required(ErrorMessage = "La moneda es requerida.")]
        public string CurrencyId { get; set; } = "MXN";

        [Required(ErrorMessage = "La categoría es requerida.")]
        public string CategoryId { get; set; } = string.Empty;

        [Required(ErrorMessage = "La condición es requerida.")]
        public string Condition { get; set; } = "new";

        [Required(ErrorMessage = "El tipo de publicación es requerido.")]
        public string ListingTypeId { get; set; } = MarketplaceSync.Services.MercadoLibre.MercadoLibreListingClient.DefaultListingTypeId;

        public string? ImageUrl { get; set; }

        public string? Brand { get; set; }

        public string? Model { get; set; }

        public string? ErrorMessage { get; set; }

        public List<MercadoLibreAttributeInput> Attributes { get; set; } = new();

        public bool AttributesLoaded { get; set; }

        public string? AttributeLoadError { get; set; }

        [Range(0, 999999999, ErrorMessage = "El costo unitario no puede ser negativo.")]
        public decimal? UnitCost { get; set; }

        [Range(0, 999999999, ErrorMessage = "El costo de envío no puede ser negativo.")]
        public decimal ShippingCost { get; set; }

        [Range(0, 999999999, ErrorMessage = "Los otros costos no pueden ser negativos.")]
        public decimal OtherCosts { get; set; }

        [Range(0, 100, ErrorMessage = "La tasa de impuestos debe estar entre 0 y 100.")]
        public decimal TaxRate { get; set; }

        public List<MercadoLibreCategorySuggestion> CategorySuggestions { get; set; } = new();
    }

    public class MercadoLibreAttributeInput
    {
        public string Id { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public bool Required { get; set; }

        /// <summary>Mercado Libre puede pedirlo según el producto (conditional_required / catalog_required).</summary>
        public bool Conditional { get; set; }

        /// <summary>Mercado Libre lo pidió al rechazar la publicación.</summary>
        public bool Flagged { get; set; }

        /// <summary>Lo llenó la IA (se muestra para que el vendedor lo revise).</summary>
        public bool AutoFilled { get; set; }

        public string? ValueType { get; set; }

        public string? ValueId { get; set; }

        public string? ValueName { get; set; }

        public List<MercadoLibreAttributeValueOption> Values { get; set; } = new();
    }

    public class MercadoLibreAttributeValueOption
    {
        public string? Id { get; set; }

        public string Name { get; set; } = string.Empty;
    }
}
