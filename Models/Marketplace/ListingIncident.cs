using System.ComponentModel.DataAnnotations;

namespace MarketplaceSync.Web.Models.Marketplace;

/// <summary>Una publicación que Mercado Libre rechazó o no confirmó. Se cierra sola cuando el producto sí se publica.</summary>
public sealed class ListingIncident
{
    public long Id { get; set; }
    public Guid OrganizationId { get; set; }
    public int ProductId { get; set; }
    public Product Product { get; set; } = null!;
    public int? MarketplaceAccountId { get; set; }

    /// <summary>rejected (Mercado Libre dijo que no) o unconfirmed (no contestó).</summary>
    [MaxLength(20)]
    public string Kind { get; set; } = "rejected";

    /// <summary>Formulario o Piloto con IA.</summary>
    [MaxLength(40)]
    public string Source { get; set; } = string.Empty;

    [MaxLength(1000)]
    public string Message { get; set; } = string.Empty;

    /// <summary>Respuesta original de Mercado Libre.</summary>
    [MaxLength(4000)]
    public string? RawError { get; set; }

    public int Times { get; set; } = 1;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime LastAt { get; set; } = DateTime.UtcNow;
    public DateTime? ResolvedAt { get; set; }

    /// <summary>published (se publicó) o dismissed (el vendedor lo descartó).</summary>
    [MaxLength(20)]
    public string? Resolution { get; set; }
}
