using System.Security.Claims;
using System.Text.RegularExpressions;
using MarketplaceSync.Services.Ai;
using MarketplaceSync.Services.Auth;
using MarketplaceSync.Web.Data;
using MarketplaceSync.Web.Services.Tenancy;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MarketplaceSync.Web.Controllers;

/// <summary>De dónde sale la llave: app, server (variable del servidor) o none.</summary>
public sealed record AiSettingsViewModel(string Source, string? LastFour, bool CanManage, bool CanEncrypt);

/// <summary>Configuración → Inteligencia artificial: poner, probar o quitar la llave. Nunca se muestra completa.</summary>
[Authorize]
public sealed class AiController : Controller
{
    private readonly AppDbContext _context;
    private readonly IOrganizationContext _organizationContext;
    private readonly AiKeyStore _keys;
    private readonly ClaudeClient _claude;

    public AiController(AppDbContext context, IOrganizationContext organizationContext, AiKeyStore keys, ClaudeClient claude)
    {
        _context = context;
        _organizationContext = organizationContext;
        _keys = keys;
        _claude = claude;
    }

    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        var canManage = await CanManageAsync(cancellationToken);
        return View(new AiSettingsViewModel(
            _keys.ApiKey is not null ? "app" : _claude.IsConfigured ? "server" : "none",
            canManage && _keys.ApiKey is { Length: > 20 } key ? key[^4..] : null, canManage, SecretCipher.IsConfigured));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Save(string? apiKey, CancellationToken cancellationToken)
    {
        if (!await CanManageAsync(cancellationToken))
            return NotFound();
        apiKey = Regex.Replace(apiKey ?? string.Empty, @"\s", string.Empty);
        if (!Regex.IsMatch(apiKey, @"^sk-ant-[A-Za-z0-9_-]{20,400}$"))
        {
            TempData["Error"] = "Eso no parece una llave de Claude: empieza con sk-ant-. Cópiala completa.";
            return RedirectToAction(nameof(Index));
        }
        if (!SecretCipher.IsConfigured)
        {
            TempData["Error"] = "El servidor todavía no tiene su llave de cifrado. Actualízalo con actualizar.sh y vuelve a intentar.";
            return RedirectToAction(nameof(Index));
        }

        var (ok, message) = await _claude.TestAsync(cancellationToken, apiKey);
        // Una llave que Claude no reconoce no reemplaza a la que ya funciona.
        if (!ok && !message.StartsWith("La clave sirve", StringComparison.Ordinal))
        {
            TempData["Error"] = "No la guardé. " + message;
            return RedirectToAction(nameof(Index));
        }
        await _keys.SaveAsync(_context, apiKey, User.FindFirstValue(ClaimTypes.NameIdentifier), cancellationToken);
        TempData[ok ? "Success" : "Warning"] = ok ? "Llave guardada. La IA ya funciona." : "Llave guardada, pero falta algo: " + message;
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Test(CancellationToken cancellationToken)
    {
        if (!await CanManageAsync(cancellationToken))
            return NotFound();
        var (ok, message) = await _claude.TestAsync(cancellationToken);
        TempData[ok ? "Success" : "Error"] = message;
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Remove(CancellationToken cancellationToken)
    {
        if (!await CanManageAsync(cancellationToken))
            return NotFound();
        await _keys.SaveAsync(_context, null, User.FindFirstValue(ClaimTypes.NameIdentifier), cancellationToken);
        TempData["Success"] = _claude.IsConfigured
            ? "Quité la llave de la app. Ahora se usa la que está en el servidor."
            : "Quité la llave. La IA queda apagada; lo demás sigue funcionando.";
        return RedirectToAction(nameof(Index));
    }

    private async Task<bool> CanManageAsync(CancellationToken cancellationToken) =>
        await AiKeyStore.CanManageAsync(_context, await _organizationContext.RequireCurrentOrganizationIdAsync(cancellationToken),
            User.FindFirstValue(ClaimTypes.NameIdentifier), cancellationToken);
}
