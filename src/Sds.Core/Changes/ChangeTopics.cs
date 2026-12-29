namespace Sds.Core.Changes;

/// <summary>The kinds of data clients are told about, and which tables they depend on.</summary>
public static class ChangeTopics
{
    /// <summary>Image groups and their image counts.</summary>
    public const string ImageGroups = "imageGroups";

    /// <summary>Images and their filters.</summary>
    public const string Images = "images";

    /// <summary>Driver packages.</summary>
    public const string Drivers = "drivers";

    /// <summary>Driver groups, their filters and packages.</summary>
    public const string DriverGroups = "driverGroups";

    /// <summary>Known computers.</summary>
    public const string Computers = "computers";

    /// <summary>Pending devices.</summary>
    public const string PendingDevices = "pendingDevices";

    /// <summary>Multicast transmissions and their clients.</summary>
    public const string Multicast = "multicast";

    /// <summary>Client log entries.</summary>
    public const string ClientLogs = "clientLogs";

    /// <summary>Background jobs, including their progress.</summary>
    public const string Jobs = "jobs";

    /// <summary>Server settings and server wide client unattend files.</summary>
    public const string Settings = "settings";

    // Deletes cascade inside the database, so a table also stands for the lists that show its rows.
    private static readonly Dictionary<string, string[]> ByTable = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ImageGroups"] = [ImageGroups, Images, Multicast],
        ["Images"] = [Images, ImageGroups, Multicast],
        ["ImageFilters"] = [Images],
        ["DriverPackages"] = [Drivers, DriverGroups],
        ["DriverHardwareIds"] = [Drivers],
        ["DriverGroupPackages"] = [Drivers, DriverGroups],
        ["DriverGroups"] = [DriverGroups, Drivers],
        ["DriverGroupFilters"] = [DriverGroups],
        ["Computers"] = [Computers],
        ["PendingDevices"] = [PendingDevices],
        ["MulticastTransmissions"] = [Multicast],
        ["MulticastClients"] = [Multicast],
        ["ClientLogs"] = [ClientLogs],
        ["Jobs"] = [Jobs],
        ["Settings"] = [Settings],
        ["ClientUnattends"] = [Settings],
    };

    /// <summary>The topics that depend on a table. Empty for a table clients do not see.</summary>
    public static IReadOnlyList<string> OfTable(string table) => ByTable.GetValueOrDefault(table, []);
}
