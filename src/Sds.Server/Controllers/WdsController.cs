using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Sds.Core.Wds;
using Sds.Server.Security;

namespace Sds.Server.Controllers;

/// <summary>
/// The WDS server on this machine, for migrating it to SDS from any client. Reading and copying
/// happen here because the WDS management API only exists on the WDS server.
/// </summary>
[ApiController]
[Route("api/server/wds")]
[Authorize(Policy = SdsPolicies.Admin)]
public sealed class WdsController(WdsMigrationService wds) : ControllerBase
{
    /// <summary>Whether this machine has WDS and it is running.</summary>
    [HttpGet]
    [Authorize(Policy = SdsPolicies.Reader)]
    public WdsStatus Status() => wds.GetStatus();

    /// <summary>
    /// Everything the migration can carry over. Admin only: unattend files may hold passwords.
    /// Can take a minute.
    /// </summary>
    [HttpGet("inventory")]
    public Task<WdsInventory> Inventory(CancellationToken ct) => wds.ReadAsync(ct);

    /// <summary>Copies an image group to SDS and registers it. Returns 202 with the job to poll.</summary>
    [HttpPost("image-groups/{name}/copy")]
    public async Task<IActionResult> CopyGroup(string name, WdsCopyGroupRequest request, CancellationToken ct) =>
        JobsController.Accepted(this, await wds.QueueCopyGroupAsync(name, request, User.Identity?.Name, ct));

    /// <summary>Makes a WDS boot image the SDS boot image. Returns 202 with the job to poll.</summary>
    [HttpPost("boot-image")]
    public async Task<IActionResult> UseBootImage(WdsBootImageRequest request, CancellationToken ct) =>
        JobsController.Accepted(this, await wds.QueueBootImageAsync(request, User.Identity?.Name, ct));

    /// <summary>Stops WDS and disables it, then restarts SharpPXE so it can use the PXE ports.</summary>
    [HttpPost("stop")]
    public Task<WdsStopResult> Stop(CancellationToken ct) => wds.StopAsync(ct);
}
