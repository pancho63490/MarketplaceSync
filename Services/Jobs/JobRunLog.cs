using Hangfire.Common;
using Hangfire.Server;
using MarketplaceSync.Web.Data;
using MarketplaceSync.Web.Models.Automation;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceSync.Services.Jobs;

/// <summary>
/// Anota cuándo corrió cada tarea programada y cómo terminó. También se entera de los errores que la tarea
/// atrapó por dentro (por ejemplo, una cuenta que falló mientras las demás siguieron): esos quedan como aviso.
/// </summary>
public sealed class JobRunFilter : JobFilterAttribute, IServerFilter
{
    private const int KeepPerJob = 20;
    private const string Key = "JobRun";
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<JobRunFilter> _logger;

    public JobRunFilter(IServiceScopeFactory scopes, ILogger<JobRunFilter> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    public void OnPerforming(PerformingContext context)
    {
        string? job = null;
        try { job = context.GetJobParameter<string>("RecurringJobId"); }
        catch (Exception exception) { _logger.LogDebug(exception, "Job without a recurring id."); }
        if (string.IsNullOrWhiteSpace(job)) return;

        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var run = new JobRun { Job = job.Length > 80 ? job[..80] : job };
            db.JobRuns.Add(run);
            db.SaveChanges();
            context.Items[Key] = run.Id;
            JobProblems.Start();
        }
        catch (Exception exception)
        {
            // La bitácora nunca debe impedir que corra la tarea.
            _logger.LogWarning(exception, "Could not record the start of {Job}.", job);
        }
    }

    public void OnPerformed(PerformedContext context)
    {
        var problem = JobProblems.Stop();
        if (context.Items.TryGetValue(Key, out var value) != true || value is not long id) return;
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var run = db.JobRuns.Single(r => r.Id == id);
            var error = context.Exception is null ? null : context.Exception.InnerException ?? context.Exception;
            run.FinishedAt = DateTime.UtcNow;
            run.Status = error is not null ? JobRunStatus.Failed : problem is not null ? JobRunStatus.Warning : JobRunStatus.Ok;
            run.Message = Short(error?.Message ?? problem);
            db.SaveChanges();
            // Las últimas ejecuciones y, aparte, las últimas con problema: las que salieron bien no las borran.
            db.Database.ExecuteSqlInterpolated($"""
                DELETE FROM "JobRuns" WHERE "Job" = {run.Job}
                AND "Id" NOT IN (SELECT "Id" FROM "JobRuns" WHERE "Job" = {run.Job} ORDER BY "Id" DESC LIMIT {KeepPerJob})
                AND "Id" NOT IN (SELECT "Id" FROM "JobRuns" WHERE "Job" = {run.Job} AND "Status" IN ('warning', 'failed') ORDER BY "Id" DESC LIMIT {KeepPerJob})
                """);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Could not record the end of job run {Id}.", id);
        }
    }

    private static string? Short(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Length > 400 ? text[..400] : text;
}

/// <summary>El primer error que se registró mientras corre la tarea actual.</summary>
public static class JobProblems
{
    private sealed class Box { public string? First; }
    private static readonly AsyncLocal<Box?> Current = new();

    public static void Start() => Current.Value = new Box();

    public static string? Stop()
    {
        var first = Current.Value?.First;
        Current.Value = null;
        return first;
    }

    internal static void Report(string message)
    {
        if (Current.Value is { } box) Interlocked.CompareExchange(ref box.First, message, null);
    }
}

/// <summary>Escucha los errores del registro de la app solo mientras corre una tarea programada.</summary>
public sealed class JobProblemLoggerProvider : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) =>
        categoryName.StartsWith("MarketplaceSync", StringComparison.Ordinal) ? new Listener() : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    public void Dispose() { }

    private sealed class Listener : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Warning;

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (level >= LogLevel.Error || (level == LogLevel.Warning && exception is not null))
                JobProblems.Report(exception?.Message ?? formatter(state, null));
        }
    }
}

/// <summary>Nombre y horario de cada tarea, como se muestran en Automático.</summary>
public static class JobCatalog
{
    public static readonly (string Id, string Name, string Every)[] All =
    {
        ("sync-mercadolibre-orders", "Traer pedidos y calcular su ganancia", "cada 5 minutos"),
        ("sync-mercadolibre-questions", "Traer preguntas", "cada 10 minutos"),
        ("sync-postsale", "Traer mensajes y reclamos", "cada 10 minutos"),
        ("sync-mercadolibre-listings", "Actualizar publicaciones", "cada 30 minutos"),
        ("refresh-mercadolibre-token", "Renovar la sesión de Mercado Libre", "cada 30 minutos"),
        ("health-check", "Revisar que todo funcione", "cada hora"),
        ("telegram-poll", "Leer mensajes de Telegram", "cada minuto"),
        ("telegram-sweep", "Mandar avisos por Telegram", "cada 5 minutos"),
        ("update-exchange-rate", "Actualizar el dólar", "4:00 y 11:00"),
        ("sync-auto-prices", "Revisar precio automático de Mercado Libre", "19:35 y 7:35"),
        ("monitor-source-prices-and-stock", "Revisar precio y existencia en la tienda de origen", "cada 4 horas"),
        ("refresh-catalog", "Revisar competencia en catálogo", "cada 2 horas"),
        ("refresh-packages", "Rastrear paquetes", "cada 2 horas"),
        ("reconcile-payments", "Revisar pagos de Mercado Pago", "cada 3 horas"),
        ("refresh-reviews", "Traer opiniones", "cada 6 horas"),
        ("refresh-listing-quality", "Revisar calidad de publicaciones", "2:15"),
        ("capture-mercadolibre-ranking-history", "Guardar los más vendidos", "5:15"),
        ("discover-watched-categories", "Buscar en categorías vigiladas", "5:20"),
        ("refresh-purchase-radar", "Actualizar Qué comprar", "5:45"),
        ("prepare-top-candidates", "Agente de importación", "6:15"),
    };

    public static string NameOf(string id) => All.FirstOrDefault(j => j.Id == id).Name ?? id;
}
