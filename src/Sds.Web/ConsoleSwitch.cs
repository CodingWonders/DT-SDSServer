using System.Net;
using System.Text.Json;

namespace Sds.Web;

/// <summary>
/// Serves a short notice instead of the console while the SDS server has it turned off (server
/// setting <c>webConsoleEnabled</c>, asked with GET /api/web-console). This process keeps
/// running, so turning the console on again needs no restart. When the server does not answer,
/// or is too old to have the setting, the last answer stays; the console is on until told otherwise.
/// </summary>
internal sealed class ConsoleSwitch : IDisposable
{
    private static readonly TimeSpan KeepAnswer = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan KeepFailure = TimeSpan.FromSeconds(10);

    // The answer is one public yes or no and nothing secret is sent, so the server's self-signed
    // certificate, which also does not name "localhost" as an authority would, is accepted.
    private readonly HttpClient _http = new(new HttpClientHandler
    {
        ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
        UseProxy = false,
    })
    {
        Timeout = TimeSpan.FromSeconds(1),
    };

    private readonly string[] _addresses;
    private readonly string _languages;

    // A reference, so concurrent requests always read a whole answer.
    private sealed record Answer(bool Enabled, DateTime Until);

    private volatile Answer _last = new(true, DateTime.MinValue);

    /// <param name="addresses">Base addresses of the API, tried in order.</param>
    /// <param name="languages">The folder with the language files of the console.</param>
    public ConsoleSwitch(IEnumerable<string> addresses, string languages)
    {
        _addresses = [.. addresses];
        _languages = languages;
    }

    /// <summary>Middleware: the notice while the console is off, else the next step.</summary>
    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        if (await IsEnabledAsync())
        {
            await next(context);
            return;
        }

        var (language, texts) = await ReadTextsAsync(context.Request);
        string Text(string english) => WebUtility.HtmlEncode(texts.GetValueOrDefault(english, english));

        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.WriteAsync($$"""
            <!doctype html>
            <html lang="{{language}}">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <title>SDS Console</title>
              <style>
                :root { color-scheme: light dark; }
                body { font: 16px/1.5 "Segoe UI", system-ui, sans-serif; max-width: 34rem; margin: 20vh auto 0; padding: 0 1.5rem; }
                h1 { font-size: 1.5rem; font-weight: 600; }
              </style>
            </head>
            <body>
              <h1>{{Text("The web console is turned off")}}</h1>
              <p>{{Text("An administrator can turn it on in SDS Manager: Settings, Web console.")}}</p>
            </body>
            </html>
            """);
    }

    private async Task<bool> IsEnabledAsync()
    {
        var last = _last;
        if (DateTime.UtcNow < last.Until)
        {
            return last.Enabled;
        }

        foreach (var address in _addresses)
        {
            try
            {
                using var answer = JsonDocument.Parse(await _http.GetStringAsync($"{address}/api/web-console"));
                var enabled = answer.RootElement.GetProperty("enabled").GetBoolean();
                _last = new Answer(enabled, DateTime.UtcNow + KeepAnswer);
                return enabled;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
            {
                // The next address, else the last answer.
            }
        }

        _last = new Answer(last.Enabled, DateTime.UtcNow + KeepFailure);
        return last.Enabled;
    }

    /// <summary>The console's texts in the first language of the browser that has a file, else none (English).</summary>
    private async Task<(string Language, Dictionary<string, string> Texts)> ReadTextsAsync(HttpRequest request)
    {
        var files = Directory.Exists(_languages) ? Directory.GetFiles(_languages, "*.json") : [];
        foreach (var wanted in request.GetTypedHeaders().AcceptLanguage.OrderByDescending(l => l.Quality ?? 1).Select(l => l.Value.ToString()))
        {
            var file = files.FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).Equals(wanted, StringComparison.OrdinalIgnoreCase))
                ?? files.FirstOrDefault(f => Path.GetFileName(f).Split('-')[0].Equals(wanted.Split('-')[0], StringComparison.OrdinalIgnoreCase));
            if (file is null)
            {
                continue;
            }

            try
            {
                await using var stream = File.OpenRead(file);
                return (Path.GetFileNameWithoutExtension(file), await JsonSerializer.DeserializeAsync<Dictionary<string, string>>(stream) ?? []);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                break;
            }
        }

        return ("en-US", []);
    }

    public void Dispose() => _http.Dispose();
}
