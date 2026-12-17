using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

using OllamaSharp;
using OllamaSharp.Models;
using OllamaSharp.Models.Exceptions;

using TaskForge.Diagnostics;
using TaskForge.SDK;

namespace TaskForge.AI.Agent;

internal static class LocalServiceChecks
{
    public static async Task<int> CheckTaskForgeAsync(Func<string, string?> getSetting, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        if (!LocalConnection.TryParseLoopbackUrl(getSetting("TaskForge__BaseUrl") ?? LocalConnection.DefaultTaskForgeUrl, out Uri? url))
        {
            error.WriteLine("TaskForge__BaseUrl must be a loopback HTTP or HTTPS service URL.");
            return 2;
        }

        using HttpClient http = LocalConnection.CreateClient(url, TimeSpan.FromSeconds(10));
        using HttpRequestMessage readiness = new(HttpMethod.Get, "api/ready");
        bool ready = await CheckStatusAsync(http, readiness, "TaskForge readiness", output, cancellationToken);

        TaskForgeClientOptions? options = LocalConnection.ReadTaskForgeOptions(getSetting, url);
        if (options is null)
        {
            error.WriteLine("TaskForge application access skipped. Set TaskForge__ApplicationId and a valid TaskForge__ApiKey.");
            return 2;
        }

        using HttpRequestMessage access = new(HttpMethod.Get, $"api/jobs?applicationId={Uri.EscapeDataString(options.ApplicationId)}&pageSize=1");
        access.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        bool authenticated = await CheckStatusAsync(http, access, "TaskForge application access", output, cancellationToken);
        return ready && authenticated ? 0 : 1;
    }

    public static async Task<int> CheckOllamaAsync(Func<string, string?> getSetting, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        if (!TryReadOllamaOptions(getSetting, error, out Uri? url, out string? model))
        {
            return 2;
        }

        using HttpClient http = LocalConnection.CreateClient(url, Timeout.InfiniteTimeSpan);
        using OllamaApiClient client = new(http, model);
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        GenerateRequest request = new()
        {
            Prompt = "Reply with the single word ready.",
            Think = false,
            Options = new RequestOptions { NumPredict = 32 }
        };

        try
        {
            bool receivedText = false;
            await foreach (GenerateResponseStream? response in client.GenerateAsync(request, deadline.Token))
            {
                receivedText |= !string.IsNullOrWhiteSpace(response?.Response);
                if (receivedText && response?.Done == true)
                {
                    output.WriteLine("Ollama inference passed. The local model returned text.");
                    return 0;
                }
            }

            deadline.Token.ThrowIfCancellationRequested();
            error.WriteLine("Ollama inference ended without a complete text response.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            error.WriteLine("Ollama inference timed out.");
        }
        catch (HttpRequestException exception)
        {
            string reason = exception.StatusCode is { } status ? $"HTTP {(int)status}" : "connection error";
            error.WriteLine($"Ollama inference failed ({reason}). Check the local service and installed model.");
        }
        catch (Exception exception) when (exception is OllamaException or JsonException)
        {
            error.WriteLine("Ollama inference failed. Check the local service and installed model.");
        }

        return 1;
    }

    internal static bool TryReadOllamaOptions(Func<string, string?> getSetting, TextWriter error, [NotNullWhen(true)] out Uri? url, [NotNullWhen(true)] out string? model)
    {
        model = null;
        if (!LocalConnection.TryParseLoopbackUrl(getSetting("Ollama__BaseUrl") ?? "http://127.0.0.1:11434", out url))
        {
            error.WriteLine("Ollama__BaseUrl must be a loopback HTTP or HTTPS service URL.");
            return false;
        }

        model = getSetting("Ollama__Model") ?? AgentConsole.DefaultModel;
        if (string.IsNullOrWhiteSpace(model) || model.Any(char.IsWhiteSpace))
        {
            error.WriteLine("Ollama__Model must be a local Ollama model name without whitespace.");
            return false;
        }

        return true;
    }

    private static async Task<bool> CheckStatusAsync(HttpClient http, HttpRequestMessage request, string label, TextWriter output, CancellationToken cancellationToken)
    {
        try
        {
            using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            bool passed = response.StatusCode == HttpStatusCode.OK;
            output.WriteLine($"{label} {(passed ? "passed" : "failed")} (HTTP {(int)response.StatusCode}).");
            return passed;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            output.WriteLine($"{label} timed out.");
        }
        catch (HttpRequestException)
        {
            output.WriteLine($"{label} failed (connection error).");
        }

        return false;
    }
}
