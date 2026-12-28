using Sds.Core.Security;

namespace Sds.Core.Wds;

// What a WDS server holds, as read by WdsReader for the migration. Values keep the meaning
// they have in WDS; the client that drives the migration maps them to SDS.

/// <summary>Whether this machine is a WDS server.</summary>
/// <param name="Installed">The WDSServer service exists.</param>
/// <param name="Running">The WDSServer service is running, so the server can be migrated.</param>
public sealed record WdsStatus(bool Installed, bool Running);

/// <summary>Everything read from the WDS server on this machine.</summary>
public sealed class WdsInventory
{
    /// <summary>The RemoteInstall folder (WDSTFTP RootFolder).</summary>
    public required string RemoteInstall { get; init; }

    /// <summary>Server policies.</summary>
    public WdsServerSettings Settings { get; } = new();

    /// <summary>Content of the client unattend files, by WDS architecture (x86, x64, arm64, arm, x86uefi, x64uefi).</summary>
    public Dictionary<string, string> ClientUnattend { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Image groups with their install images.</summary>
    public List<WdsImageGroup> ImageGroups { get; } = [];

    /// <summary>Boot images.</summary>
    public List<WdsBootImage> BootImages { get; } = [];

    /// <summary>Driver groups.</summary>
    public List<WdsDriverGroup> DriverGroups { get; } = [];

    /// <summary>Driver packages.</summary>
    public List<WdsDriverPackage> DriverPackages { get; } = [];

    /// <summary>Prestaged devices.</summary>
    public List<WdsClient> Clients { get; } = [];

    /// <summary>Multicast transmissions of install images.</summary>
    public List<WdsTransmission> Transmissions { get; } = [];

    /// <summary>Things that could not be read, or will not carry over as they are.</summary>
    public List<string> Warnings { get; } = [];
}

/// <summary>Server policies (WDS server properties) that have an SDS counterpart.</summary>
public sealed class WdsServerSettings
{
    /// <summary>False: the server answers no client.</summary>
    public bool AnswerClients { get; set; } = true;

    /// <summary>Only known clients are answered.</summary>
    public bool AnswerOnlyKnownClients { get; set; }

    /// <summary>Pending devices policy: unknown clients wait for approval.</summary>
    public bool RequireApproval { get; set; }

    /// <summary>Seconds between two polls of a pending client.</summary>
    public int PollIntervalSeconds { get; set; } = 10;

    /// <summary>Polls before a pending client gives up.</summary>
    public int PollMaxRetry { get; set; } = 2160;

    /// <summary>Message shown on a pending client.</summary>
    public string? PendingMessage { get; set; }

    /// <summary>Days approved records are kept.</summary>
    public int ApprovedRetentionDays { get; set; } = 30;

    /// <summary>Naming policy of new computers.</summary>
    public string? NamingPolicy { get; set; }

    /// <summary>ServerDomain, UserDomain, UserOU or Custom (WDS_MACHINE_OU_TYPE).</summary>
    public string? OuType { get; set; }

    /// <summary>The custom OU.</summary>
    public string? NewMachineOU { get; set; }

    /// <summary>New computers join the domain.</summary>
    public bool JoinDomain { get; set; } = true;

    /// <summary>Pending device defaults (x64): Full or JoinOnly.</summary>
    public string? DefaultJoinRights { get; set; }

    /// <summary>Pending device defaults (x64): the user.</summary>
    public string? DefaultJoinUser { get; set; }

    /// <summary>Client logging.</summary>
    public bool ClientLoggingEnabled { get; set; }

    /// <summary>0 off, 1 errors, 2 warnings, 3 info.</summary>
    public int ClientLogLevel { get; set; } = 3;

    /// <summary>Default boot program (x64).</summary>
    public string? DefaultBootProgram { get; set; }

    /// <summary>First multicast address.</summary>
    public string? MulticastStart { get; set; }

    /// <summary>Last multicast address.</summary>
    public string? MulticastEnd { get; set; }

    /// <summary>First UDP port.</summary>
    public int UdpStartPort { get; set; }

    /// <summary>Last UDP port.</summary>
    public int UdpEndPort { get; set; }

    /// <summary>None, AutoDisconnect or Multistream (WDSTRANSPORT_SLOW_CLIENT_HANDLING_TYPE).</summary>
    public string? SlowClientPolicy { get; set; }

    /// <summary>Speed below which slow clients are disconnected.</summary>
    public int AutoDisconnectKbps { get; set; }

    /// <summary>Number of streams.</summary>
    public int MultistreamCount { get; set; } = 2;

    /// <summary>Disconnected clients continue over unicast.</summary>
    public bool SlowClientFallback { get; set; } = true;

    /// <summary>Multicast TTL.</summary>
    public int MulticastTtl { get; set; }
}

/// <summary>An image group.</summary>
public sealed class WdsImageGroup
{
    /// <summary>Name, which is also the folder name under RemoteInstall\Images.</summary>
    public required string Name { get; init; }

    /// <summary>Size of Res.RWM and the metadata WIMs: what copying the group takes.</summary>
    public long Bytes { get; set; }

    /// <summary>Permissions set on the folder itself (the WDS user filter); null when it only inherits.</summary>
    public AclDto? Acl { get; set; }

    /// <summary>Install images.</summary>
    public List<WdsInstallImage> Images { get; } = [];
}

/// <summary>An install image.</summary>
public sealed class WdsInstallImage
{
    /// <summary>The WDS image id, {GUID}; driver group InstallImage filters name images by it.</summary>
    public string? Id { get; init; }

    /// <summary>Group name.</summary>
    public required string Group { get; init; }

    /// <summary>Metadata WIM file name.</summary>
    public required string FileName { get; init; }

    /// <summary>Name.</summary>
    public string? Name { get; init; }

    /// <summary>Description.</summary>
    public string? Description { get; init; }

    /// <summary>WDS display order; lower is listed first.</summary>
    public long Priority { get; init; }

    /// <summary>True when the priority was never set (the WDS default).</summary>
    public bool PriorityDefaulted { get; init; }

    /// <summary>Enabled.</summary>
    public bool Enabled { get; init; }

    /// <summary>WDS architecture: x86, x64, arm64...</summary>
    public string? Architecture { get; init; }

    /// <summary>Size.</summary>
    public long Size { get; init; }

    /// <summary>The image has an unattend file.</summary>
    public bool HasUnattend { get; init; }

    /// <summary>Permissions set on the file itself (the WDS user filter); null when it only inherits.</summary>
    public AclDto? Acl { get; set; }

    /// <summary>Image filters (SMBIOS): which clients see the image.</summary>
    public List<WdsFilter> Filters { get; } = [];
}

/// <summary>A boot image.</summary>
public sealed class WdsBootImage
{
    /// <summary>Name.</summary>
    public string? Name { get; init; }

    /// <summary>Description.</summary>
    public string? Description { get; init; }

    /// <summary>File name under RemoteInstall\Boot\&lt;architecture&gt;\Images.</summary>
    public required string FileName { get; init; }

    /// <summary>WDS architecture: x86, x64, arm64...</summary>
    public required string Architecture { get; init; }

    /// <summary>WDS display order.</summary>
    public long Priority { get; init; }

    /// <summary>Enabled.</summary>
    public bool Enabled { get; init; }

    /// <summary>Size.</summary>
    public long Size { get; init; }
}

/// <summary>A driver package.</summary>
public sealed class WdsDriverPackage
{
    /// <summary>Id.</summary>
    public string? Id { get; init; }

    /// <summary>Name.</summary>
    public string? Name { get; init; }

    /// <summary>The INF of the package on this machine; import it with POST /api/drivers/import.</summary>
    public string? InfPath { get; init; }

    /// <summary>Enabled.</summary>
    public bool Enabled { get; init; }

    /// <summary>WDS architecture.</summary>
    public string? Architecture { get; init; }

    /// <summary>Device class.</summary>
    public string? ClassName { get; init; }

    /// <summary>Provider.</summary>
    public string? Provider { get; init; }

    /// <summary>Version.</summary>
    public string? Version { get; init; }

    /// <summary>Driver groups the package belongs to.</summary>
    public List<string> Groups { get; } = [];
}

/// <summary>A driver group.</summary>
public sealed class WdsDriverGroup
{
    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Enabled.</summary>
    public bool Enabled { get; init; }

    /// <summary>Matched or All.</summary>
    public string? Applicability { get; init; }

    /// <summary>Filters.</summary>
    public List<WdsFilter> Filters { get; } = [];

    /// <summary>Ids of the packages in the group.</summary>
    public List<string> PackageIds { get; } = [];
}

/// <summary>An image or driver group filter.</summary>
public sealed class WdsFilter
{
    /// <summary>The SDS filter type when SDS has one (Manufacturer, BiosVendor...), else the WDS key (DeviceGroup...).</summary>
    public required string Type { get; init; }

    /// <summary>Include or Exclude; a WDS operator SDS lacks (GreaterOrEqual, LessOrEqual, Contains) stays as it is.</summary>
    public required string Policy { get; init; }

    /// <summary>Values.</summary>
    public required List<string> Values { get; init; }
}

/// <summary>A prestaged device (WDS client).</summary>
public sealed class WdsClient
{
    /// <summary>MAC address or SMBIOS GUID.</summary>
    public string? DeviceId { get; init; }

    /// <summary>Computer name.</summary>
    public string? Name { get; init; }

    /// <summary>Image group.</summary>
    public string? Group { get; init; }

    /// <summary>Boot image path.</summary>
    public string? BootImagePath { get; init; }

    /// <summary>Boot program.</summary>
    public string? BootProgram { get; init; }

    /// <summary>Referral server.</summary>
    public string? ReferralServer { get; init; }

    /// <summary>User with join rights.</summary>
    public string? User { get; init; }

    /// <summary>Full or JoinOnly.</summary>
    public string? JoinRights { get; init; }

    /// <summary>Join the domain.</summary>
    public bool JoinDomain { get; init; }

    /// <summary>Domain.</summary>
    public string? Domain { get; init; }

    /// <summary>Container of the computer account.</summary>
    public string? OrganizationalUnit { get; init; }

    /// <summary>The client unattend file WDS names for the device.</summary>
    public string? UnattendFile { get; init; }

    /// <summary>Its content; null when there is none or it could not be read (then there is a warning).</summary>
    public string? UnattendXml { get; init; }
}

/// <summary>A multicast transmission of an install image.</summary>
public sealed class WdsTransmission
{
    /// <summary>Name.</summary>
    public string? Name { get; init; }

    /// <summary>Image group.</summary>
    public required string ImageGroup { get; init; }

    /// <summary>Image file name.</summary>
    public required string FileName { get; init; }

    /// <summary>Image name.</summary>
    public string? ImageName { get; init; }

    /// <summary>AutoCast or ScheduledCast.</summary>
    public required string Type { get; init; }

    /// <summary>Clients that start the transmission.</summary>
    public int? ClientThreshold { get; init; }

    /// <summary>Start time (UTC).</summary>
    public DateTime? StartTime { get; init; }
}

/// <summary>Body of POST /api/server/wds/image-groups/{name}/copy.</summary>
public sealed record WdsCopyGroupRequest
{
    /// <summary>File names of the install images to copy; an empty list copies the group without images.</summary>
    public List<string> Images { get; init; } = [];
}

/// <summary>Result of a CopyWdsImageGroup job.</summary>
/// <param name="Group">Group name.</param>
/// <param name="Images">Number of install images copied.</param>
/// <param name="Bytes">Bytes copied.</param>
/// <param name="Warnings">Files that were missing in WDS, and problems registering the images.</param>
public sealed record WdsCopyGroupResult(string Group, int Images, long Bytes, List<string> Warnings);

/// <summary>Body of POST /api/server/wds/boot-image.</summary>
public sealed record WdsBootImageRequest
{
    /// <summary>WDS architecture (the folder under RemoteInstall\Boot).</summary>
    public string? Architecture { get; init; }

    /// <summary>File name.</summary>
    public string? FileName { get; init; }
}

/// <summary>Result of POST /api/server/wds/stop.</summary>
/// <param name="PxeServerRestarted">SharpPXE was running and was restarted, so it could take over the PXE ports.</param>
/// <param name="Warning">Why SharpPXE could not be restarted.</param>
public sealed record WdsStopResult(bool PxeServerRestarted, string? Warning);
