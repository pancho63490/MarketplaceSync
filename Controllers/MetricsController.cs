using MarketplaceSync.Services.Metrics;
using MarketplaceSync.Web.Services.Tenancy;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MarketplaceSync.Web.Controllers;

public sealed record MetricsViewModel(string Period, MetricsReport Report);

/// <summary>KPIs de la tienda: ventas, ganancia, reputación, visitas, conversión y preguntas.</summary>
[Authorize]
public sealed class MetricsController : Controller
{
    private readonly MetricsService _metrics;
    private readonly IOrganizationContext _organizationContext;

    public MetricsController(MetricsService metrics, IOrganizationContext organizationContext)
    {
        _metrics = metrics;
        _organizationContext = organizationContext;
    }

    /// <summary>period: hoy, ayer, 7, 30, 90, mes o fechas (con from y to). days se conserva para enlaces guardados.</summary>
    [HttpGet]
    public async Task<IActionResult> Index(string? period = null, DateOnly? from = null, DateOnly? to = null, int? days = null, CancellationToken cancellationToken = default)
    {
        var organizationId = await _organizationContext.RequireCurrentOrganizationIdAsync(cancellationToken);
        var today = MetricsService.Today;
        period = from is not null || to is not null ? "fechas" : period ?? days?.ToString() ?? "30";
        var (start, end) = period switch
        {
            "fechas" when from is not null || to is not null => (from ?? to!.Value, to ?? today),
            "hoy" => (today, today),
            "ayer" => (today.AddDays(-1), today.AddDays(-1)),
            "7" => (today.AddDays(-6), today),
            "90" => (today.AddDays(-89), today),
            "mes" => (new DateOnly(today.Year, today.Month, 1), today),
            _ => (today.AddDays(-29), today)
        };
        if (period is not ("fechas" or "hoy" or "ayer" or "7" or "90" or "mes"))
            period = "30";
        if (start > end)
            (start, end) = (end, start);
        return View(new MetricsViewModel(period, await _metrics.GetAsync(organizationId, start, end, cancellationToken)));
    }
}
