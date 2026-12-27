using System.Security.Cryptography;
using System.Text;
using MarketplaceSync.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceSync.Services.Auth;

/// <summary>
/// Cifra los accesos que se guardan en la base (sesión de Mercado Libre y bot de Telegram) con AES-GCM.
/// La llave (<c>Security:EncryptionKey</c>, 32 bytes en base64) vive fuera de la base: una copia de la base o un
/// respaldo no alcanza para usar las cuentas. Sin llave se guarda como antes y Salud lo advierte.
/// </summary>
public static class SecretCipher
{
    private const string Prefix = "enc:v1:";
    private const int NonceSize = 12, TagSize = 16;
    private static byte[]? _key;

    public static bool IsConfigured => _key is not null;

    public static void Configure(string? base64Key)
    {
        if (string.IsNullOrWhiteSpace(base64Key))
        {
            _key = null;
            return;
        }
        var bytes = new byte[64];
        if (!Convert.TryFromBase64String(base64Key.Trim(), bytes, out var length) || length != 32)
            throw new InvalidOperationException("Security__EncryptionKey debe ser una llave de 32 bytes en base64 (openssl rand -base64 32).");
        _key = bytes[..32];
    }

    public static string Protect(string value)
    {
        if (_key is null || value.Length == 0 || value.StartsWith(Prefix, StringComparison.Ordinal))
            return value;
        var plain = Encoding.UTF8.GetBytes(value);
        var output = new byte[NonceSize + TagSize + plain.Length];
        var nonce = output.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(_key, TagSize);
        aes.Encrypt(nonce, plain, output.AsSpan(NonceSize + TagSize), output.AsSpan(NonceSize, TagSize));
        return Prefix + Convert.ToBase64String(output);
    }

    /// <summary>Con otra llave no se puede leer: regresa vacío y la app pide conectar la cuenta otra vez.</summary>
    public static string Unprotect(string value)
    {
        if (!value.StartsWith(Prefix, StringComparison.Ordinal))
            return value;
        if (_key is null)
            return string.Empty;
        try
        {
            var input = Convert.FromBase64String(value[Prefix.Length..]);
            var plain = new byte[input.Length - NonceSize - TagSize];
            using var aes = new AesGcm(_key, TagSize);
            aes.Decrypt(input.AsSpan(0, NonceSize), input.AsSpan(NonceSize + TagSize), input.AsSpan(NonceSize, TagSize), plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or OverflowException)
        {
            return string.Empty;
        }
    }

    /// <summary>Cifra lo que se guardó antes de tener la llave. Regresa cuántas filas cambió.</summary>
    public static async Task<int> EncryptExistingAsync(AppDbContext context, CancellationToken cancellationToken = default)
    {
        if (_key is null) return 0;
        var changed = 0;
        foreach (var (table, column) in new[] { ("MercadoLibreTokens", "AccessToken"), ("MercadoLibreTokens", "RefreshToken"), ("NotificationSettings", "TelegramBotToken") })
        {
#pragma warning disable EF1002 // Los nombres de tabla y columna son constantes de arriba.
            var rows = await context.Database.SqlQueryRaw<StoredSecret>(
                $"SELECT \"Id\", \"{column}\" AS \"Value\" FROM \"{table}\" WHERE \"{column}\" <> '' AND \"{column}\" NOT LIKE '{Prefix}%'").ToListAsync(cancellationToken);
            foreach (var row in rows)
                changed += await context.Database.ExecuteSqlRawAsync(
                    $"UPDATE \"{table}\" SET \"{column}\" = {{0}} WHERE \"Id\" = {{1}} AND \"{column}\" = {{2}}",
                    new object[] { Protect(row.Value), row.Id, row.Value }, cancellationToken);
#pragma warning restore EF1002
        }
        return changed;
    }

    private sealed record StoredSecret(int Id, string Value);
}
