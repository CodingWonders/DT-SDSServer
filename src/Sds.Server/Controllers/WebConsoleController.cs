using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Sds.Core.Settings;

namespace Sds.Server.Controllers;

/// <summary>Whether the Web Console is turned on.</summary>
/// <param name="Enabled">The setting <c>webConsoleEnabled</c>.</param>
public sealed record WebConsoleState(bool Enabled);

/// <summary>
/// Tells the Web Console host (Sds.Web) whether to serve the console. Anonymous, because that
/// host holds no credentials.
/// </summary>
[ApiController]
[Route("api/web-console")]
[AllowAnonymous]
public sealed class WebConsoleController(SettingsService settings) : ControllerBase
{
    /// <summary>Returns whether the Web Console is turned on.</summary>
    [HttpGet]
    public async Task<WebConsoleState> Get(CancellationToken ct) => new((await settings.GetAsync(ct)).WebConsoleEnabled);
}
