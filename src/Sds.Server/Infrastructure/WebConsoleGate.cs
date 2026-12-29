using Microsoft.AspNetCore.Mvc;
using Sds.Core.Settings;

namespace Sds.Server.Infrastructure;

/// <summary>
/// Refuses the requests of the Web Console while <see cref="ServerSettings.WebConsoleEnabled"/>
/// is off, so that console pages that are already open stop working too. The console is known by
/// its origin: any host on port <c>Sds:ConsolePort</c>. Browsers send the origin on every call
/// the console makes. Other clients (SDS Manager, scripts) are not affected, and neither are
/// their rights: this is an on/off switch, not an access control.
/// </summary>
public sealed class WebConsoleGate(RequestDelegate next, IConfiguration configuration)
{
    private readonly int _consolePort = configuration.GetValue("Sds:ConsolePort", 8351);

    public async Task InvokeAsync(HttpContext context, SettingsService settings, IProblemDetailsService problems)
    {
        if (!IsConsole(context.Request.Headers.Origin.ToString(), _consolePort)
            || (await settings.GetAsync(context.RequestAborted)).WebConsoleEnabled)
        {
            await next(context);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await problems.WriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            ProblemDetails = new ProblemDetails
            {
                Status = StatusCodes.Status403Forbidden,
                Title = "Web console turned off",
                Detail = "The web console is turned off on this server. An administrator can turn it on in the settings of SDS Manager.",
            },
        });
    }

    /// <summary>True when <paramref name="origin"/> is http(s)://&lt;any host&gt;:&lt;console port&gt;. A port of 0 turns this off.</summary>
    internal static bool IsConsole(string origin, int consolePort) =>
        consolePort > 0
        && Uri.TryCreate(origin, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && uri.Port == consolePort;
}
