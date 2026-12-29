using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Sds.Core.Changes;
using Sds.Server.Security;

namespace Sds.Server.Controllers;

/// <summary>
/// Lets a management client keep its lists up to date: the request waits until something
/// changes, so the client neither polls nor reads lists that are still the same.
/// </summary>
[ApiController]
[Route("api/changes")]
[Authorize(Policy = SdsPolicies.Reader)]
public sealed class ChangesController(ChangeFeed feed, IHostApplicationLifetime lifetime) : ControllerBase
{
    private const int MaxWaitSeconds = 60;

    /// <summary>Returns what changed since a token, waiting for a change when there is none yet.</summary>
    /// <param name="since">The token of the previous answer. Without one, the answer comes at once and only has a token.</param>
    /// <param name="wait">Longest time to wait, in seconds (0 to 60).</param>
    /// <param name="ct">Ends the wait when the client goes away.</param>
    [HttpGet]
    public async Task<ActionResult<ChangeSet>> Get(string? since = null, int wait = 20, CancellationToken ct = default)
    {
        // A stopping server must not wait for its clients.
        using var ends = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping);
        try
        {
            return await feed.WaitAsync(since, TimeSpan.FromSeconds(Math.Clamp(wait, 0, MaxWaitSeconds)), ends.Token);
        }
        catch (OperationCanceledException) when (ends.IsCancellationRequested)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }
}
