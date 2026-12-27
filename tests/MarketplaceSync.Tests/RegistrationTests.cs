using MarketplaceSync.Services.Auth;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceSync.Tests;

public sealed class RegistrationTests
{
    [Fact]
    public async Task Solo_la_primera_cuenta_se_crea_sin_permiso_del_servidor()
    {
        var db = new TestDatabase(); // base propia: aquí importa que no haya usuarios
        await db.InitializeAsync();
        try
        {
            await using var context = db.NewContext();
            Assert.True(await RegistrationPolicy.IsOpenAsync(context, FakeHttp.Configuration));
            context.Users.Add(new IdentityUser("dueno@prueba.com"));
            await context.SaveChangesAsync();
            Assert.False(await RegistrationPolicy.IsOpenAsync(context, FakeHttp.Configuration));
            var open = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Registration:Open"] = "true" }).Build();
            Assert.True(await RegistrationPolicy.IsOpenAsync(context, open));
        }
        finally
        {
            await db.DisposeAsync();
        }
    }
}
