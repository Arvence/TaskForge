using System.Diagnostics.CodeAnalysis;
using System.Net;

using TaskForge.SDK;

namespace TaskForge.Diagnostics;

internal static class LocalConnection
{
    internal const string DefaultTaskForgeUrl = "http://127.0.0.1:8275";

    internal static bool TryParseLoopbackUrl(string value, [NotNullWhen(true)] out Uri? uri)
    {
        uri = null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? address)
            || address.Scheme is not ("http" or "https")
            || address.UserInfo.Length != 0
            || address.AbsolutePath != "/"
            || address.Query.Length != 0
            || address.Fragment.Length != 0)
        {
            return false;
        }

        if (!address.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            && !(IPAddress.TryParse(address.DnsSafeHost, out IPAddress? ip) && IPAddress.IsLoopback(ip)))
        {
            return false;
        }

        uri = address;
        return true;
    }

    internal static TaskForgeClientOptions? ReadTaskForgeOptions(Func<string, string?> getSetting, Uri url)
    {
        string? application = getSetting("TaskForge__ApplicationId")?.Trim();
        string? key = getSetting("TaskForge__ApiKey");
        if (application is not { Length: > 0 and <= 100 }
            || application.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-'))
            || key is not { Length: >= 32 and <= 128 }
            || key.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_')))
        {
            return null;
        }

        return new TaskForgeClientOptions
        {
            BaseUrl = url,
            ApplicationId = application,
            ApiKey = key,
            RequestTimeout = TimeSpan.FromSeconds(10)
        };
    }

    internal static HttpClient CreateClient(Uri url, TimeSpan timeout) => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false
    })
    {
        BaseAddress = url,
        Timeout = timeout
    };
}
