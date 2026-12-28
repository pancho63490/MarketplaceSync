using MarketplaceSync.Services.Auth;
using MarketplaceSync.Web.Data;
using MarketplaceSync.Web.Models;
using MarketplaceSync.Web.Models.Automation;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceSync.Services.Ai;

/// <summary>
/// Llave de la IA puesta en Configuración → Inteligencia artificial. Tiene preferencia sobre la variable del servidor
/// y se usa al momento, sin reiniciar. Se lee al arrancar y al guardar; nunca se manda a una pantalla ni a la bitácora.
/// </summary>
public sealed class AiKeyStore
{
    private volatile string? _apiKey;
    public string? ApiKey => _apiKey;

    public async Task LoadAsync(AppDbContext context, CancellationToken cancellationToken = default)
    {
        var saved = await context.AiSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Id == AiSettings.SingleId, cancellationToken);
        _apiKey = string.IsNullOrWhiteSpace(saved?.ApiKey) ? null : saved.ApiKey;
    }

    /// <summary>Guarda (o quita, con null) la llave.</summary>
    public async Task SaveAsync(AppDbContext context, string? apiKey, string? userId, CancellationToken cancellationToken = default)
    {
        if (apiKey is not null && !SecretCipher.IsConfigured)
            throw new InvalidOperationException("Falta Security__EncryptionKey: la llave no se guarda sin cifrar.");
        var settings = await context.AiSettings.FirstOrDefaultAsync(s => s.Id == AiSettings.SingleId, cancellationToken);
        if (settings is null)
            context.AiSettings.Add(settings = new AiSettings());
        settings.ApiKey = apiKey;
        settings.UpdatedByUserId = userId;
        settings.UpdatedAt = DateTime.UtcNow;
        await context.SaveChangesAsync(cancellationToken);
        _apiKey = apiKey;
    }

    /// <summary>La llave es de todo el servidor: solo la cambia el dueño del primer negocio registrado.</summary>
    public static async Task<bool> CanManageAsync(AppDbContext context, Guid organizationId, string? userId, CancellationToken cancellationToken = default)
    {
        // Se cuentan los negocios con dueño: las migraciones dejan un «Negocio heredado» sin nadie.
        var first = await context.OrganizationMemberships.AsNoTracking().Where(m => m.Role == OrganizationRoles.Owner)
            .OrderBy(m => m.Organization.CreatedAt).ThenBy(m => m.OrganizationId).Select(m => m.OrganizationId).FirstOrDefaultAsync(cancellationToken);
        return first == organizationId && await context.OrganizationMemberships.AsNoTracking()
            .AnyAsync(m => m.OrganizationId == organizationId && m.UserId == userId && m.IsActive && m.Role == OrganizationRoles.Owner, cancellationToken);
    }
}
