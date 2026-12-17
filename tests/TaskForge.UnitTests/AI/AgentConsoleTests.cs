using TaskForge.AI.Agent;
using TaskForge.Diagnostics;

namespace TaskForge.UnitTests.AI;

public sealed class AgentConsoleTests
{
    [Fact]
    public async Task HelpWorksWithoutConfiguration()
    {
        using StringWriter output = new();

        int exitCode = await AgentConsole.RunAsync(["--help"], _ => throw new InvalidOperationException(), output, TextWriter.Null, CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.Contains("check-taskforge", output.ToString());
        Assert.Contains("check-ollama", output.ToString());
        Assert.Contains("replay <jobId>", output.ToString());
    }

    [Fact]
    public async Task UnknownCommandFailsBeforeReadingSettings()
    {
        using StringWriter error = new();

        int exitCode = await AgentConsole.RunAsync(["invalid"], _ => throw new InvalidOperationException(), TextWriter.Null, error, CancellationToken.None);

        Assert.Equal(2, exitCode);
        Assert.Contains("Unknown command", error.ToString());
    }

    [Theory]
    [InlineData("check-taskforge", "TaskForge__BaseUrl")]
    [InlineData("check-ollama", "Ollama__BaseUrl")]
    public async Task CheckRejectsRemoteEndpointWithoutEchoingIt(string command, string setting)
    {
        const string url = "https://example.test";
        using StringWriter error = new();

        int exitCode = await AgentConsole.RunAsync([command], key => key == setting ? url : null, TextWriter.Null, error, CancellationToken.None);

        Assert.Equal(2, exitCode);
        Assert.Contains(setting, error.ToString());
        Assert.DoesNotContain(url, error.ToString());
    }

    [Fact]
    public async Task OllamaCheckRejectsInvalidModelBeforeConnecting()
    {
        using StringWriter error = new();

        int exitCode = await AgentConsole.RunAsync(["check-ollama"], key => key == "Ollama__Model" ? " " : null, TextWriter.Null, error, CancellationToken.None);

        Assert.Equal(2, exitCode);
        Assert.Contains("Ollama__Model", error.ToString());
    }

    [Fact]
    public async Task ReadCommandRequiresCredentialsBeforeConnecting()
    {
        using StringWriter error = new();

        int exitCode = await AgentConsole.RunAsync(["get_job", Guid.NewGuid().ToString("D")], _ => null, TextWriter.Null, error, CancellationToken.None);

        Assert.Equal(2, exitCode);
        Assert.Contains("TaskForge__ApiKey", error.ToString());
    }

    [Fact]
    public async Task ReadCommandRejectsAnEmptyJobIdBeforeReadingSettings()
    {
        int exitCode = await AgentConsole.RunAsync(["get_attempts", Guid.Empty.ToString("D")], _ => throw new InvalidOperationException(),
            TextWriter.Null, TextWriter.Null, CancellationToken.None);

        Assert.Equal(2, exitCode);
    }

    [Theory]
    [InlineData("http://localhost:8275", true)]
    [InlineData("http://127.0.0.1:11434", true)]
    [InlineData("https://[::1]:8275", true)]
    [InlineData("ftp://localhost", false)]
    [InlineData("http://0.0.0.0:8275", false)]
    [InlineData("http://localhost.example.test", false)]
    [InlineData("http://localhost@remote.example.test", false)]
    [InlineData("http://secret@localhost:8275", false)]
    [InlineData("http://localhost:8275/path?key=secret", false)]
    [InlineData("/localhost", false)]
    public void RequiresAnAbsoluteLoopbackServiceUrl(string value, bool expected)
    {
        Assert.Equal(expected, LocalConnection.TryParseLoopbackUrl(value, out _));
    }
}
