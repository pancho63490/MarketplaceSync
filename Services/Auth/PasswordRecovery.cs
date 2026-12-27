using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;

namespace MarketplaceSync.Services.Auth;

/// <summary>
/// "Olvidé mi contraseña" para el dueño del servidor: con PasswordRecovery__Email puesto, al arrancar se escribe en los
/// registros un enlace de un solo uso (1 hora). Solo lo ve quien entra al panel del servidor; nunca se muestra en la web.
/// </summary>
public sealed class PasswordRecoveryService : IHostedService
{
    public const string EmailKey = "PasswordRecovery:Email";
    public static readonly TimeSpan LinkLifetime = TimeSpan.FromHours(1);

    private readonly IServiceScopeFactory _scopes;
    private readonly IConfiguration _configuration;
    private readonly ILogger<PasswordRecoveryService> _logger;

    public PasswordRecoveryService(IServiceScopeFactory scopes, IConfiguration configuration, ILogger<PasswordRecoveryService> logger)
    {
        _scopes = scopes;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var email = _configuration[EmailKey]?.Trim();
        if (string.IsNullOrWhiteSpace(email))
            return;

        try
        {
            using var scope = _scopes.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
            if (await CreateLinkAsync(users, email, _configuration["App:PublicUrl"] ?? _configuration["RENDER_EXTERNAL_URL"]) is { } link)
                _logger.LogWarning(
                    "RECUPERAR CONTRASEÑA: abre este enlace en la próxima hora (sirve una sola vez) y después quita PasswordRecovery__Email: {Link}",
                    link);
            else
                _logger.LogWarning("RECUPERAR CONTRASEÑA: no hay ninguna cuenta con el correo de PasswordRecovery__Email. Revisa que esté bien escrito.");
        }
        catch (Exception exception)
        {
            // La recuperación nunca debe impedir que la app arranque.
            _logger.LogError(exception, "RECUPERAR CONTRASEÑA: no se pudo crear el enlace.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Null si no existe la cuenta. Sin dirección del servidor regresa solo la ruta.</summary>
    public static async Task<string?> CreateLinkAsync(UserManager<IdentityUser> users, string email, string? baseUrl)
    {
        var user = await users.FindByEmailAsync(email);
        if (user is null)
            return null;
        var token = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(await users.GeneratePasswordResetTokenAsync(user)));
        return $"{baseUrl?.TrimEnd('/')}/Account/ResetPassword?userId={Uri.EscapeDataString(user.Id)}&token={token}";
    }

    /// <summary>Cambia la contraseña si el enlace sigue vigente. Al cambiarla, ese enlace y los anteriores dejan de servir.</summary>
    public static async Task<IdentityResult> ResetAsync(UserManager<IdentityUser> users, string? userId, string? token, string newPassword)
    {
        var user = string.IsNullOrWhiteSpace(userId) ? null : await users.FindByIdAsync(userId);
        if (user is null || string.IsNullOrWhiteSpace(token))
            return IdentityResult.Failed(users.ErrorDescriber.InvalidToken());
        string decoded;
        try
        {
            decoded = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(token));
        }
        catch (FormatException)
        {
            return IdentityResult.Failed(users.ErrorDescriber.InvalidToken());
        }
        var result = await users.ResetPasswordAsync(user, decoded, newPassword);
        if (result.Succeeded)
        {
            await users.ResetAccessFailedCountAsync(user);
            await users.SetLockoutEndDateAsync(user, null);
        }
        return result;
    }
}

/// <summary>Errores de cuenta y contraseña en español.</summary>
public sealed class SpanishIdentityErrorDescriber : IdentityErrorDescriber
{
    private static IdentityError Error(string code, string description) => new() { Code = code, Description = description };

    public override IdentityError InvalidToken() => Error(nameof(InvalidToken), "Este enlace ya se usó o venció. Reinicia la app para obtener uno nuevo.");
    public override IdentityError DuplicateUserName(string userName) => Error(nameof(DuplicateUserName), "Ya existe una cuenta con ese correo.");
    public override IdentityError DuplicateEmail(string email) => Error(nameof(DuplicateEmail), "Ya existe una cuenta con ese correo.");
    public override IdentityError PasswordTooShort(int length) => Error(nameof(PasswordTooShort), $"La contraseña debe tener al menos {length} caracteres.");
    public override IdentityError PasswordRequiresDigit() => Error(nameof(PasswordRequiresDigit), "Agrega al menos un número.");
    public override IdentityError PasswordRequiresLower() => Error(nameof(PasswordRequiresLower), "Agrega al menos una letra minúscula.");
    public override IdentityError PasswordRequiresUpper() => Error(nameof(PasswordRequiresUpper), "Agrega al menos una letra mayúscula.");
    public override IdentityError PasswordRequiresNonAlphanumeric() => Error(nameof(PasswordRequiresNonAlphanumeric), "Agrega al menos un símbolo, por ejemplo ! o #.");
}
