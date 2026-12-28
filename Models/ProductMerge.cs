using System.ComponentModel.DataAnnotations;

namespace MarketplaceSync.Web.Models;

/// <summary>Constancia de dos productos repetidos que se unieron: qué se quedó y una copia de los datos del que se quitó.</summary>
public sealed class ProductMerge
{
    public long Id { get; set; }
    public Guid OrganizationId { get; set; }
    public int KeptProductId { get; set; }
    public int RemovedProductId { get; set; }

    [MaxLength(300)]
    public string? RemovedTitle { get; set; }

    /// <summary>Datos del producto quitado, sus SKU y sus borradores, por si hay que consultarlos.</summary>
    public string SnapshotJson { get; set; } = "{}";

    public int UnitsMoved { get; set; }

    [MaxLength(450)]
    public string? CreatedByUserId { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
