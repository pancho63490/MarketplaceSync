using System.Net;
using MarketplaceSync.Services.Ai;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace MarketplaceSync.Tests;

/// <summary>Los modelos actuales rechazan ajustes viejos y piensan antes de contestar: la petición tiene que ir bien formada.</summary>
public class ClaudeTests
{
    private static ClaudeClient Client(FakeHttp http) => new(http,
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Anthropic:ApiKey"] = "prueba" }).Build(), NullLogger<ClaudeClient>.Instance);

    private static readonly object Answer = new { content = new object[] { new { type = "thinking", thinking = "" }, new { type = "text", text = "Hola" } } };

    [Fact]
    public async Task Nunca_manda_temperature_y_deja_espacio_para_la_respuesta()
    {
        var http = new FakeHttp(_ => (HttpStatusCode.OK, Answer));
        var claude = Client(http);
        Assert.Equal("Hola", await claude.CompleteAsync("s", "x", 700));
        Assert.Equal("Hola", await claude.ChatAsync("s", new[] { new ChatTurn("user", "x") }, 900, "claude-sonnet-5-5"));
        Assert.All(http.Calls, c => Assert.DoesNotContain("temperature", c.Body));
        Assert.Contains("\"disabled\"", http.Calls[0].Body);
        Assert.DoesNotContain("disabled", http.Calls[1].Body); // Sonnet no deja apagarlo
        Assert.Contains("\"max_tokens\":4900", http.Calls[1].Body);
        Assert.Null(claude.LastProblem);
    }

    [Fact]
    public async Task Si_falla_dice_por_que()
    {
        var claude = Client(new FakeHttp(_ => (HttpStatusCode.BadRequest, new { error = new { type = "invalid_request_error", message = "Your credit balance is too low" } })));
        Assert.Null(await claude.CompleteAsync("s", "x", 50));
        Assert.Contains("no tiene saldo", claude.LastProblem);
    }
}
