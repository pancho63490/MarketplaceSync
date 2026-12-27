using MarketplaceSync.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceSync.Services.Auth;

/// <summary>Quién puede crear cuentas: la primera persona, o cualquiera si el servidor pone Registration__Open=true.</summary>
public static class RegistrationPolicy
{
    public static async Task<bool> IsOpenAsync(AppDbContext context, IConfiguration configuration) =>
        configuration.GetValue<bool>("Registration:Open") || !await context.Users.AnyAsync();
}
