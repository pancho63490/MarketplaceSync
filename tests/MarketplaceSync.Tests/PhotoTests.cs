using MarketplaceSync.Services.Photos;

namespace MarketplaceSync.Tests;

/// <summary>El fondo solo se cambia por blanco cuando no hay riesgo de borrar partes de la pieza.</summary>
public class PhotoTests
{
    // Muestra de 64×64: fondo (que puede variar de arriba hacia abajo) y un producto al centro.
    private static byte[] Sample(int top, int bottom, byte product)
    {
        var rgb = new byte[64 * 64 * 3];
        for (var y = 0; y < 64; y++)
        for (var x = 0; x < 64; x++)
        {
            var inside = x is > 8 and < 55 && y is > 8 and < 55;
            var value = inside ? product : (byte)(top + (bottom - top) * y / 63);
            for (var c = 0; c < 3; c++) rgb[(y * 64 + x) * 3 + c] = value;
        }
        return rgb;
    }

    [Theory]
    [InlineData(200, 200, "plain")] // gris claro parejo: se puede cambiar
    [InlineData(25, 25, "busy")]    // fondo oscuro: borraría la pieza
    [InlineData(20, 60, "busy")]    // oscuro con degradado
    [InlineData(180, 230, "busy")]  // claro, pero con sombra o reflejo
    public void Solo_se_cambia_un_fondo_claro_y_parejo(int top, int bottom, string expected) =>
        Assert.Equal(expected, PhotoStudioService.Classify(1200, 1200, Sample(top, bottom, 90)));

    [Fact]
    public void Una_foto_con_fondo_blanco_sigue_lista()
    {
        var rgb = Enumerable.Repeat((byte)255, 64 * 64 * 3).ToArray();
        for (var y = 4; y < 60; y++)
            Array.Fill(rgb, (byte)40, (y * 64 + 4) * 3, 56 * 3);
        Assert.Equal("ok", PhotoStudioService.Classify(1200, 1200, rgb));
    }
}
