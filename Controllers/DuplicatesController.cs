using System.Security.Claims;
using MarketplaceSync.Services.Products;
using MarketplaceSync.Web.Services.Tenancy;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MarketplaceSync.Web.Controllers;

/// <summary>Productos repetidos: compararlos y unirlos.</summary>
[Authorize]
public sealed class DuplicatesController : Controller
{
    private readonly DuplicateProductService _duplicates;
    private readonly IOrganizationContext _organizationContext;

    public DuplicatesController(DuplicateProductService duplicates, IOrganizationContext organizationContext)
    {
        _duplicates = duplicates;
        _organizationContext = organizationContext;
    }

    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken cancellationToken) =>
        View(await _duplicates.FindAsync(await _organizationContext.RequireCurrentOrganizationIdAsync(cancellationToken), cancellationToken));

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Merge(int keepId, int removeId, CancellationToken cancellationToken)
    {
        var organizationId = await _organizationContext.RequireCurrentOrganizationIdAsync(cancellationToken);
        var error = await _duplicates.MergeAsync(organizationId, keepId, removeId, User.FindFirstValue(ClaimTypes.NameIdentifier), cancellationToken);
        TempData[error is null ? "Success" : "Error"] = error ?? "Listo: los productos quedaron unidos, con sus piezas, movimientos y compras.";
        return RedirectToAction(nameof(Index));
    }
}
