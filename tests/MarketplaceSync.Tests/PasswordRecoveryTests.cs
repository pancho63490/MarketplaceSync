using MarketplaceSync.Services.Auth;
using MarketplaceSync.Web.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MarketplaceSync.Tests;

[Collection("db")]
public sealed class PasswordRecoveryTests
{
    private readonly TestDatabase _db;
    public PasswordRecoveryTests(TestDatabase db) => _db = db;

    private async Task<(UserManager<IdentityUser> Users, IdentityUser User, string Id, string Token)> LinkAsync(TimeSpan? lifetime = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection();
        services.AddDbContext<AppDbContext>(o => o.UseNpgsql(_db.ConnectionString));
        services.AddIdentityCore<IdentityUser>().AddEntityFrameworkStores<AppDbContext>()
            .AddErrorDescriber<SpanishIdentityErrorDescriber>().AddDefaultTokenProviders();
        services.Configure<DataProtectionTokenProviderOptions>(o => o.TokenLifespan = lifetime ?? PasswordRecoveryService.LinkLifetime);
        var users = services.BuildServiceProvider().CreateScope().ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var email = Guid.NewGuid().ToString("N") + "@prueba.com";
        var user = new IdentityUser { UserName = email, Email = email };
        Assert.True((await users.CreateAsync(user, "Vieja123!")).Succeeded);

        var link = await PasswordRecoveryService.CreateLinkAsync(users, email.ToUpperInvariant(), "https://app.test/");
        Assert.StartsWith("https://app.test/Account/ResetPassword?", link);
        var query = QueryHelpers.ParseQuery(new Uri(link!).Query);
        return (users, user, query["userId"]!, query["token"]!);
    }

    [Fact]
    public async Task El_enlace_cambia_la_contrasena_una_sola_vez()
    {
        var (users, user, id, token) = await LinkAsync();
        Assert.True((await PasswordRecoveryService.ResetAsync(users, id, token, "Nueva123!")).Succeeded);
        Assert.True(await users.CheckPasswordAsync(user, "Nueva123!"));
        Assert.False(await users.CheckPasswordAsync(user, "Vieja123!"));
        Assert.False((await PasswordRecoveryService.ResetAsync(users, id, token, "Otra123!x")).Succeeded);
    }

    [Fact]
    public async Task Una_contrasena_debil_no_gasta_el_enlace_y_lo_explica_en_espanol()
    {
        var (users, _, id, token) = await LinkAsync();
        var weak = await PasswordRecoveryService.ResetAsync(users, id, token, "abcdef");
        Assert.Contains(weak.Errors, e => e.Description.Contains("número"));
        Assert.True((await PasswordRecoveryService.ResetAsync(users, id, token, "Nueva123!")).Succeeded);
    }

    [Fact]
    public async Task Un_enlace_vencido_alterado_o_de_otra_cuenta_no_sirve()
    {
        var expired = await LinkAsync(TimeSpan.Zero);
        Assert.False((await PasswordRecoveryService.ResetAsync(expired.Users, expired.Id, expired.Token, "Nueva123!")).Succeeded);
        var (users, _, id, token) = await LinkAsync();
        var (_, _, otherId, _) = await LinkAsync();
        Assert.False((await PasswordRecoveryService.ResetAsync(users, otherId, token, "Nueva123!")).Succeeded);
        Assert.False((await PasswordRecoveryService.ResetAsync(users, id, "%%no", "Nueva123!")).Succeeded);
        Assert.False((await PasswordRecoveryService.ResetAsync(users, null, token, "Nueva123!")).Succeeded);
    }

    [Fact]
    public async Task Sin_cuenta_no_hay_enlace()
    {
        var (users, _, _, _) = await LinkAsync();
        Assert.Null(await PasswordRecoveryService.CreateLinkAsync(users, "nadie@prueba.com", null));
    }
}
