using System.ComponentModel.DataAnnotations;

namespace MarketplaceSync.Web.Models.Automation;

/// <summary>Una ejecución de una tarea automática. Se conservan las últimas de cada tarea.</summary>
public sealed class JobRun
{
    public long Id { get; set; }

    [MaxLength(80)]
    public string Job { get; set; } = string.Empty;

    public DateTime StartedAt { get; set; } = DateTime.UtcNow;
    public DateTime? FinishedAt { get; set; }

    /// <summary>running, ok, warning (terminó pero algo falló adentro) o failed.</summary>
    [MaxLength(10)]
    public string Status { get; set; } = JobRunStatus.Running;

    [MaxLength(400)]
    public string? Message { get; set; }
}

public static class JobRunStatus
{
    public const string Running = "running";
    public const string Ok = "ok";
    public const string Warning = "warning";
    public const string Failed = "failed";
}
