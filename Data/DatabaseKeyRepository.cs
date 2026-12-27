using System.ComponentModel.DataAnnotations;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceSync.Web.Data;

/// <summary>Llave con la que ASP.NET Core protege la sesión y los formularios.</summary>
public class DataProtectionKey
{
    public int Id { get; set; }

    [MaxLength(200)]
    public string? FriendlyName { get; set; }

    [Required]
    public string Xml { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Guarda esas llaves en PostgreSQL para que reiniciar o volver a desplegar no cierre la sesión.</summary>
public sealed class DatabaseKeyRepository : IXmlRepository
{
    private readonly IServiceScopeFactory _scopes;

    public DatabaseKeyRepository(IServiceScopeFactory scopes) => _scopes = scopes;

    public IReadOnlyCollection<XElement> GetAllElements()
    {
        using var scope = _scopes.CreateScope();
        return scope.ServiceProvider.GetRequiredService<AppDbContext>().DataProtectionKeys
            .AsNoTracking()
            .OrderBy(x => x.Id)
            .Select(x => x.Xml)
            .ToList()
            .Select(XElement.Parse)
            .ToList();
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        using var scope = _scopes.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        context.DataProtectionKeys.Add(new DataProtectionKey { FriendlyName = friendlyName, Xml = element.ToString(SaveOptions.DisableFormatting) });
        context.SaveChanges();
    }
}
