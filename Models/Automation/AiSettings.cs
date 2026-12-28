using System.ComponentModel.DataAnnotations;

namespace MarketplaceSync.Web.Models.Automation;

/// <summary>Llave de la IA puesta desde la app (una sola fila para todo el servidor). Se guarda cifrada.</summary>
public sealed class AiSettings
{
    public const int SingleId = 1;

    [System.ComponentModel.DataAnnotations.Schema.DatabaseGenerated(System.ComponentModel.DataAnnotations.Schema.DatabaseGeneratedOption.None)]
    public int Id { get; set; } = SingleId;

    [MaxLength(1000)]
    public string? ApiKey { get; set; }

    [MaxLength(450)]
    public string? UpdatedByUserId { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
