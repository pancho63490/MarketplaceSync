using MarketplaceSync.Web.Data;
using MarketplaceSync.Web.Models.Marketplace;
using MarketplaceSync.Web.Services.Tenancy;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceSync.Web.Controllers;

public sealed record ListingIncidentsViewModel(bool ShowClosed, int OpenCount, int ClosedCount, IReadOnlyList<ListingIncident> Rows);

/// <summary>Publicaciones que Mercado Libre rechazó o no confirmó.</summary>
[Authorize]
public sealed class ListingIncidentsController : Controller
{
    private readonly AppDbContext _context;
    private readonly IOrganizationContext _organizationContext;

    public ListingIncidentsController(AppDbContext context, IOrganizationContext organizationContext)
    {
        _context = context;
        _organizationContext = organizationContext;
    }

    [HttpGet]
    public async Task<IActionResult> Index(bool closed, CancellationToken cancellationToken)
    {
        var org = await _organizationContext.RequireCurrentOrganizationIdAsync(cancellationToken);
        var all = _context.ListingIncidents.AsNoTracking().Where(i => i.OrganizationId == org);
        return View(new ListingIncidentsViewModel(closed,
            await all.CountAsync(i => i.ResolvedAt == null, cancellationToken),
            await all.CountAsync(i => i.ResolvedAt != null, cancellationToken),
            await all.Include(i => i.Product).Where(i => i.ResolvedAt != null == closed).OrderByDescending(i => i.LastAt).Take(200).ToListAsync(cancellationToken)));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Dismiss(long id, CancellationToken cancellationToken)
    {
        var org = await _organizationContext.RequireCurrentOrganizationIdAsync(cancellationToken);
        var changed = await _context.ListingIncidents.Where(i => i.Id == id && i.OrganizationId == org && i.ResolvedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(i => i.ResolvedAt, DateTime.UtcNow).SetProperty(i => i.Resolution, "dismissed"), cancellationToken);
        if (changed == 0)
            return NotFound();
        TempData["Success"] = "Quedó en Resueltos.";
        return RedirectToAction(nameof(Index));
    }
}
