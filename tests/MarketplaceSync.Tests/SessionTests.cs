using MarketplaceSync.Web.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MarketplaceSync.Tests;

[Collection("db")]
public sealed class SessionTests
{
    private readonly TestDatabase _db;
    public SessionTests(TestDatabase db) => _db = db;

    /// <summary>Un servidor recién arrancado: sin nada en memoria ni en disco, solo la base.</summary>
    private ServiceProvider NewServer()
    {
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o => o.UseNpgsql(_db.ConnectionString));
        services.AddDataProtection().SetApplicationName("MarketplaceSync");
        services.AddOptions<KeyManagementOptions>().Configure<IServiceScopeFactory>((o, scopes) => o.XmlRepository = new DatabaseKeyRepository(scopes));
        return services.BuildServiceProvider();
    }

    [Fact]
    public void La_sesion_sigue_valida_despues_de_reiniciar_el_servidor()
    {
        string cookie;
        using (var before = NewServer())
            cookie = before.GetRequiredService<IDataProtectionProvider>().CreateProtector("sesion").Protect("francisco");
        using var after = NewServer();
        Assert.Equal("francisco", after.GetRequiredService<IDataProtectionProvider>().CreateProtector("sesion").Unprotect(cookie));
    }
}
