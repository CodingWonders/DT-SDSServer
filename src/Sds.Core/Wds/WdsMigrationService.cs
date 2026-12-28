using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sds.Core.Jobs;
using Sds.Core.Maintenance;
using Sds.Core.Storage;
using Sds.Data;
using Sds.Data.Entities;

namespace Sds.Core.Wds;

/// <summary>
/// The parts of a WDS to SDS migration that need this machine: reading WDS, copying image
/// groups and the boot image, and stopping WDS. The client drives the migration and does the
/// rest (settings, drivers, computers, multicast) through the normal endpoints, so it can run
/// on any machine. Paths are always built here from the WDS configuration; callers only name
/// groups and files. WDS is only read, except by <see cref="StopAsync"/>.
/// </summary>
public sealed class WdsMigrationService(
    IWdsServer wds,
    ShareLayout layout,
    IDbContextFactory<SdsDbContext> dbFactory,
    JobService jobs,
    Reconciler reconciler,
    ILogger<WdsMigrationService> logger)
{
    /// <summary>Whether this machine is a WDS server that can be migrated.</summary>
    public WdsStatus GetStatus() => wds.GetStatus();

    /// <summary>Reads the WDS server. This can take a minute.</summary>
    public Task<WdsInventory> ReadAsync(CancellationToken ct = default)
    {
        RequireRunning();
        return Task.Run(wds.Read, ct);
    }

    /// <summary>
    /// Queues the copy of a WDS image group. WDS and SDS keep a group the same way (Res.RWM,
    /// one metadata WIM per image, ImageUnattend.xml), so the files are copied as they are and
    /// then registered.
    /// </summary>
    public async Task<Job> QueueCopyGroupAsync(string groupName, WdsCopyGroupRequest request, string? requestedBy, CancellationToken ct = default)
    {
        var name = ShareLayout.ValidateName(groupName, "Group name");
        var images = request.Images.Select(i => ShareLayout.ValidateName(i, "File name")).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (images.FirstOrDefault(i => !i.EndsWith(".wim", StringComparison.OrdinalIgnoreCase)) is { } other)
        {
            throw new SdsValidationException($"'{other}' is not an install image file.");
        }

        var source = Path.Combine(RequireRunning(), "Images", name);
        if (!Directory.Exists(source))
        {
            throw new SdsNotFoundException($"WDS has no image group '{name}'.");
        }

        var target = layout.GroupDirectory(name);
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            if (Directory.Exists(target) || await db.ImageGroups.AnyAsync(g => g.Name == name, ct))
            {
                throw new SdsConflictException($"Image group '{name}' already exists.");
            }
        }

        return await jobs.EnqueueAsync("CopyWdsImageGroup", $"Copy image group {name} from WDS", requestedBy,
            async (ctx, token) => await CopyGroupAsync(name, source, target, images, ctx, token), ct);
    }

    private async Task<WdsCopyGroupResult> CopyGroupAsync(string name, string source, string target, List<string> images, JobContext ctx, CancellationToken ct)
    {
        var warnings = new List<string>();
        var plan = new List<(FileInfo Source, string Target)>();
        void Add(string file)
        {
            var info = new FileInfo(file);
            if (info.Exists)
            {
                plan.Add((info, Path.Combine(target, Path.GetRelativePath(source, file))));
            }
            else
            {
                warnings.Add($"Not found, not copied: {file}");
            }
        }

        // The metadata WIM of an image goes last: a reconcile that runs meanwhile registers an
        // image when it sees that file.
        if (images.Count > 0)
        {
            Add(Path.Combine(source, "Res.RWM"));
        }

        foreach (var image in images)
        {
            // <image base name>\Unattend\ImageUnattend.xml, the same place in SDS.
            var extras = Path.Combine(source, Path.GetFileNameWithoutExtension(image));
            if (Directory.Exists(extras))
            {
                foreach (var file in Directory.GetFiles(extras, "*", SearchOption.AllDirectories))
                {
                    Add(file);
                }
            }

            Add(Path.Combine(source, image));
        }

        var total = plan.Sum(p => p.Source.Length);
        var drive = new DriveInfo(Path.GetPathRoot(layout.Images)!);
        if (drive.AvailableFreeSpace < total)
        {
            throw new SdsConflictException($"Not enough free space on {drive.Name}: the group needs {total / 1048576} MB and {drive.AvailableFreeSpace / 1048576} MB are free.");
        }

        // The group may have been created since the job was queued.
        if (Directory.Exists(target))
        {
            throw new SdsConflictException($"Image group '{name}' already exists.");
        }

        Directory.CreateDirectory(target);
        try
        {
            long copied = 0;
            foreach (var (file, destination) in plan)
            {
                ctx.SetStage($"Copying {Path.GetRelativePath(source, file.FullName)}");
                var before = copied;
                await CopyFileAsync(file.FullName, destination, bytes => ctx.Report(total == 0 ? 95 : (int)((before + bytes) * 95 / total)), ct);
                copied += file.Length;
            }

            ctx.SetStage("Registering the images");
            var report = await reconciler.RunAsync(ct);
            warnings.AddRange(report.Errors);
            logger.LogInformation("Copied image group {Group} from WDS with {Count} image(s)", name, images.Count);
            return new WdsCopyGroupResult(name, images.Count, total, warnings);
        }
        catch
        {
            // Leave nothing behind, so the group can be copied again.
            await RemoveGroupAsync(name, target);
            throw;
        }
    }

    private async Task RemoveGroupAsync(string name, string target)
    {
        try
        {
            Directory.Delete(target, recursive: true);
            await using var db = await dbFactory.CreateDbContextAsync();
            if (await db.ImageGroups.FirstOrDefaultAsync(g => g.Name == name) is { } group)
            {
                db.ImageGroups.Remove(group);
                await db.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The partial copy of image group {Group} could not be removed", name);
        }
    }

    /// <summary>Queues making a WDS boot image the boot image SharpPXE serves; the previous one is kept as boot.wim.bak.</summary>
    public async Task<Job> QueueBootImageAsync(WdsBootImageRequest request, string? requestedBy, CancellationToken ct = default)
    {
        var architecture = ShareLayout.ValidateName(request.Architecture, "Architecture");
        var fileName = ShareLayout.ValidateName(request.FileName, "File name");
        var source = Path.Combine(RequireRunning(), "Boot", architecture, "Images", fileName);
        if (!File.Exists(source))
        {
            throw new SdsNotFoundException($"WDS has no {architecture} boot image '{fileName}'.");
        }

        return await jobs.EnqueueAsync("CopyWdsBootImage", $"Use the WDS boot image {fileName}", requestedBy, async (ctx, token) =>
        {
            var target = BootImagePath(layout.PxeCore);
            var temporary = target + ".new";
            var length = new FileInfo(source).Length;
            try
            {
                await CopyFileAsync(source, temporary, bytes => ctx.Report(length == 0 ? 100 : (int)(bytes * 100 / length)), token);
                if (File.Exists(target))
                {
                    File.Replace(temporary, target, target + ".bak", ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(temporary, target);
                }
            }
            finally
            {
                File.Delete(temporary);
            }

            logger.LogInformation("The WDS boot image {Source} is now the SDS boot image", source);
            return new { path = target };
        }, ct);
    }

    /// <summary>Stops WDS and sets it to Disabled. WDS data is left in place.</summary>
    public async Task<WdsStopResult> StopAsync(CancellationToken ct = default)
    {
        if (!wds.GetStatus().Installed)
        {
            throw new SdsConflictException("Windows Deployment Services is not installed on the SDS server.");
        }

        var result = await Task.Run(wds.StopAndDisable, ct);
        logger.LogInformation("WDS was stopped and disabled");
        return result;
    }

    /// <summary>Returns the RemoteInstall folder.</summary>
    private string RequireRunning()
    {
        if (!wds.GetStatus().Running)
        {
            throw new SdsConflictException("Windows Deployment Services is not running on the SDS server.");
        }

        return wds.RemoteInstall ?? throw new SdsConflictException("The RemoteInstall folder of WDS was not found. Is the WDS server configured?");
    }

    /// <summary>
    /// The boot image SharpPXE serves: winpe\boot.wim under its root folder, which is root= in
    /// section [server] of PXECORE\SharpPXE.ini (default files, relative to PXECORE).
    /// </summary>
    internal static string BootImagePath(string pxeCore)
    {
        var root = "files";
        var ini = Path.Combine(pxeCore, "SharpPXE.ini");
        var section = string.Empty;
        foreach (var line in File.Exists(ini) ? File.ReadAllLines(ini).Select(l => l.Trim()) : [])
        {
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].Trim();
            }
            else if (section.Equals("server", StringComparison.OrdinalIgnoreCase) && !line.StartsWith(';') && !line.StartsWith('#')
                && line.Split('=', 2) is [var key, var value] && key.Trim().Equals("root", StringComparison.OrdinalIgnoreCase) && value.Trim().Length > 0)
            {
                root = value.Trim();
            }
        }

        return Path.GetFullPath(Path.Combine(pxeCore, root, "winpe", "boot.wim"));
    }

    private static async Task CopyFileAsync(string source, string target, Action<long> progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = target + ".copying";
        try
        {
            // WDS may hold the files open while it serves them: share read and write.
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, useAsync: true))
            await using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 1, useAsync: true))
            {
                var buffer = new byte[1 << 20];
                long copied = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, ct)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    copied += read;
                    progress(copied);
                }
            }

            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
