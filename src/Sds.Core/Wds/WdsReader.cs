using System.Collections;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Sds.Core.Security;

namespace Sds.Core.Wds;

/// <summary>The WDS server role of this machine. An interface so tests can stand in for it.</summary>
public interface IWdsServer
{
    /// <summary>Whether the role is here and running.</summary>
    WdsStatus GetStatus();

    /// <summary>The RemoteInstall folder, or null when WDS is not configured.</summary>
    string? RemoteInstall { get; }

    /// <summary>Reads everything the migration carries over.</summary>
    WdsInventory Read();

    /// <summary>Stops WDS and sets it to Disabled, then lets SharpPXE take over its ports.</summary>
    WdsStopResult StopAndDisable();
}

/// <summary>
/// Reads the Windows Deployment Services server running on this machine: server policies from
/// the WDSServer registry key, everything else from the WDS management COM API (WdsMgmt,
/// WdsTptMgmt), which wdsutil, the WDS PowerShell module and the WDS console use too. Every
/// source gives values, numbers or the language neutral WDS metadata, never text meant for
/// people, so the reader works on any system language. The API is 64 bit only and is installed
/// with the role, which is why the reading happens here and not in the management client.
/// Nothing in WDS is changed.
/// </summary>
public sealed partial class WdsReader : IWdsServer
{
    private const string ServiceName = "WDSServer";
    private const string PxeServiceName = "SharpPXE";
    private const string ServiceKey = @"SYSTEM\CurrentControlSet\Services\WDSServer";
    private const string BinlKey = ServiceKey + @"\Providers\WDSPXE\Providers\BINLSVC";
    private const string ImgSrvKey = ServiceKey + @"\Providers\WdsImgSrv";

    /// <summary>The HRESULT IWdsDriverPackageSearch.GetNext ends with after the last page.</summary>
    private const int SearchEnded = unchecked((int)0xC103017C);

    // ------------------------------------------------------------------
    // Section: service
    // ------------------------------------------------------------------

    /// <inheritdoc />
    public WdsStatus GetStatus()
    {
        try
        {
            using var service = new ServiceController(ServiceName);
            return new WdsStatus(true, service.Status == ServiceControllerStatus.Running);
        }
        catch (InvalidOperationException)
        {
            // No such service: the role is not installed.
            return new WdsStatus(false, false);
        }
    }

    /// <inheritdoc />
    public string? RemoteInstall
    {
        get
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            return RegString(hklm, ServiceKey + @"\Providers\WDSTFTP", "RootFolder");
        }
    }

    /// <inheritdoc />
    public WdsStopResult StopAndDisable()
    {
        using (var service = new ServiceController(ServiceName))
        {
            if (service.Status != ServiceControllerStatus.Stopped)
            {
                service.Stop();
                service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromMinutes(2));
            }
        }

        using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
        using (var key = hklm.OpenSubKey(ServiceKey, writable: true))
        {
            // Start = 4 is "Disabled", what sc config start= disabled writes.
            key?.SetValue("Start", 4, RegistryValueKind.DWord);
        }

        // SharpPXE could not bind UDP 67, 69 and 4011 while WDS held them.
        try
        {
            using var pxe = new ServiceController(PxeServiceName);
            if (pxe.Status != ServiceControllerStatus.Running)
            {
                return new WdsStopResult(false, null);
            }

            pxe.Stop();
            pxe.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(60));
            pxe.Start();
            pxe.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(60));
            return new WdsStopResult(true, null);
        }
        catch (InvalidOperationException ex) when (ex.InnerException is System.ComponentModel.Win32Exception { NativeErrorCode: 1060 })
        {
            // ERROR_SERVICE_DOES_NOT_EXIST: SharpPXE does not run as a service here.
            return new WdsStopResult(false, null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ServiceProcess.TimeoutException)
        {
            return new WdsStopResult(false, ex.Message);
        }
    }

    // ------------------------------------------------------------------
    // Section: registry
    // ------------------------------------------------------------------

    /// <inheritdoc />
    public WdsInventory Read()
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        var root = RegString(hklm, ServiceKey + @"\Providers\WDSTFTP", "RootFolder")
            ?? throw new SdsConflictException("The RemoteInstall folder of WDS was not found (WDSTFTP RootFolder). Is the WDS server configured?");
        var inventory = new WdsInventory { RemoteInstall = root };
        ReadSettings(hklm, inventory.Settings);
        ReadClientUnattend(hklm, inventory);
        ReadObjects(inventory);
        return inventory;
    }

    private static void ReadSettings(RegistryKey hklm, WdsServerSettings s)
    {
        s.AnswerClients = RegBool(hklm, BinlKey, "netbootAnswerRequests", true);
        s.AnswerOnlyKnownClients = RegBool(hklm, BinlKey, "netbootAnswerOnlyValidClients", false);
        s.NamingPolicy = RegString(hklm, BinlKey, "netbootNewMachineNamingPolicy");
        s.NewMachineOU = RegString(hklm, BinlKey, "netbootNewMachineOU");
        s.JoinDomain = RegInt(hklm, BinlKey, "NewMachineDomainJoin", 1) != 0;

        const string autoApprove = BinlKey + @"\AutoApprove";
        s.RequireApproval = RegInt(hklm, autoApprove, "Policy", 0) == 1;
        s.PollIntervalSeconds = RegInt(hklm, autoApprove, "PollInterval", 10);
        s.PollMaxRetry = RegInt(hklm, autoApprove, "PollMaxRetry", 2160);
        s.PendingMessage = RegString(hklm, autoApprove, "PendingMessage");
        s.ApprovedRetentionDays = RegInt(hklm, autoApprove, "ApprovedRetention", 30);

        // Pending device defaults: SDS has one set, WDS one per architecture; x64 is the common one.
        s.DefaultJoinUser = RegString(hklm, autoApprove + @"\x64", "User");
        s.DefaultJoinRights = RegInt(hklm, autoApprove + @"\x64", "JoinRights", 0) == 1 ? "Full" : "JoinOnly";

        s.ClientLoggingEnabled = RegInt(hklm, ImgSrvKey + @"\ClientLogging", "Enabled", 0) == 1;
        s.ClientLogLevel = RegInt(hklm, ImgSrvKey + @"\ClientLogging", "LogLevel", 3);
        s.DefaultBootProgram = RegString(hklm, BinlKey + @"\BootPrograms\x64", "Default");

        const string parameters = ServiceKey + @"\Parameters";
        s.MulticastStart = RegString(hklm, parameters, "McStartAddr");
        s.MulticastEnd = RegString(hklm, parameters, "McEndAddr");
        s.UdpStartPort = RegInt(hklm, parameters, "UdpStartPort", 0);
        s.UdpEndPort = RegInt(hklm, parameters, "UdpEndPort", 0);
        const string protocol = ServiceKey + @"\Providers\WDSMC\Protocol";
        s.MulticastTtl = RegInt(hklm, protocol, "TpMulticastTTL", 0);
        s.MultistreamCount = RegInt(hklm, protocol, "TpMultistreamCount", 2);
        s.SlowClientFallback = RegInt(hklm, protocol, "TpSlowClientFallback", 1) == 1;
        s.AutoDisconnectKbps = RegInt(hklm, protocol, "TpAutoKickThreshold", 0) / 1024;

        // Same codes as the COM API, which ReadObjects prefers; this is the fallback. The OU type
        // comes only from the COM API: NewMachineOUType in the registry uses other codes.
        s.SlowClientPolicy = SlowClientPolicy(RegInt(hklm, protocol, "TpSlowClientHandling", 1));
    }

    private static void ReadClientUnattend(RegistryKey hklm, WdsInventory inventory)
    {
        const string unattendKey = ImgSrvKey + @"\Unattend";
        var enabled = RegInt(hklm, unattendKey, "Enabled", 0) == 1;
        using var key = hklm.OpenSubKey(unattendKey);
        foreach (var arch in key?.GetSubKeyNames() ?? [])
        {
            var file = RegString(hklm, unattendKey + "\\" + arch, "FilePath");
            if (file is null)
            {
                continue;
            }

            if (!enabled)
            {
                inventory.Warnings.Add($"The WDS client unattend file for {arch} is set but the unattend policy is disabled in WDS; it is not migrated.");
            }
            else if (ReadText(inventory, file, $"The WDS client unattend file for {arch}") is { } xml)
            {
                inventory.ClientUnattend[arch] = xml;
            }
        }
    }

    // ------------------------------------------------------------------
    // Section: WDS management API
    // ------------------------------------------------------------------

    /// <summary>
    /// Images, driver packages and groups, prestaged devices, filters, the OU type, the slow
    /// client policy and transmissions, called late bound. Each part that fails becomes a
    /// warning and the others are still read.
    /// </summary>
    private static void ReadObjects(WdsInventory inventory)
    {
        if (!Environment.Is64BitProcess)
        {
            throw new SdsConflictException("The SDS server must run as a 64 bit process to read WDS: the WDS management API has no 32 bit version.");
        }

        dynamic server;
        try
        {
            server = CreateObject("WdsMgmt.WdsManager").GetWdsServer(Environment.MachineName);
        }
        catch (Exception ex)
        {
            throw new SdsConflictException("The WDS management API (WdsMgmt) could not be used: " + ex.Message);
        }

        // Packages before groups, which name their packages; images before everything that names images.
        Section(inventory, "install images", () => ReadInstallImages(server, inventory));
        Section(inventory, "boot images", () => ReadBootImages(server, inventory));
        Section(inventory, "driver packages", () => ReadDriverPackages(server, inventory));
        Section(inventory, "driver groups", () => ReadDriverGroups(server, inventory));
        Section(inventory, "prestaged devices", () => ReadDevices(server, inventory));
        Section(inventory, "computer account OU type",
            () => inventory.Settings.OuType = OuType((int)server.ConfigurationManager.DirectoryServicesUsePolicy.NewMachineOUType));

        dynamic? transport = null;
        Section(inventory, "multicast", () => transport = CreateObject("WdsTptMgmt.WdsTransportManager").GetWdsTransportServer(Environment.MachineName));
        if (transport is not null)
        {
            Section(inventory, "slow client policy",
                () => inventory.Settings.SlowClientPolicy = SlowClientPolicy((int)transport.ConfigurationManager.MulticastSessionPolicy.SlowClientHandling));
            Section(inventory, "multicast transmissions", () => ReadTransmissions(transport, inventory));
        }
    }

    private static void ReadInstallImages(dynamic server, WdsInventory inventory)
    {
        foreach (dynamic g in Items(server.ImageManager.RetrieveInstallImageGroups()))
        {
            var group = new WdsImageGroup { Name = Text(g.Name)! };
            var folder = Path.Combine(inventory.RemoteInstall, "Images", group.Name);
            group.Acl = ReadAcl(folder, inventory);
            inventory.ImageGroups.Add(group);
            foreach (dynamic i in Items(g.RetrieveImages("")))
            {
                var image = new WdsInstallImage
                {
                    Id = Text(i.Id),
                    Group = group.Name,
                    FileName = Text(i.FileName)!,
                    Name = Text(i.Name),
                    Description = Text(i.Description),
                    Priority = Convert.ToInt64((object)i.Priority, CultureInfo.InvariantCulture),
                    PriorityDefaulted = (bool)i.PriorityDefaulted,
                    Enabled = (bool)i.Enabled,
                    Architecture = Architecture((int)i.Architecture),
                    Size = Convert.ToInt64((object)i.Size, CultureInfo.InvariantCulture),
                    HasUnattend = (bool)i.UnattendFilePresent,
                };
                image.Acl = ReadAcl(Path.Combine(folder, image.FileName), inventory);
                group.Images.Add(image);
                try
                {
                    ReadImageFilters(server, i, image, inventory);
                }
                catch (Exception ex)
                {
                    inventory.Warnings.Add($"{image.Group}/{image.FileName}: the image filters could not be read: {ex.Message}");
                }
            }

            group.Bytes = group.Images.Select(i => i.FileName).Prepend("Res.RWM")
                .Select(f => new FileInfo(Path.Combine(folder, f))).Where(f => f.Exists).Sum(f => f.Length);
        }
    }

    /// <summary>
    /// The filters of one install image. IWdsImage.RetrieveFilter gives the values of each key
    /// but ignores the operator it is asked for, so the policy comes from the image metadata,
    /// where a filter is a rule entry and value entries:
    /// WDS.Client.Property.SMBIOS.Manufacturer[Equal;AtLeastOneOf;MatchGroup=WDS.Filters.Image]='WDS.Filter.Image.SMBIOS.Manufacturer'
    /// WDS.Filter.Image.SMBIOS.Manufacturer='Lenovo'
    /// The rule names the tag that holds the values; Equal or NotEqual is its operator.
    /// </summary>
    private static void ReadImageFilters(dynamic server, dynamic source, WdsInstallImage image, WdsInventory inventory)
    {
        // WDS_IMAGE_FILTER_KEY_TYPE 1 to 7; a key without a filter throws.
        var found = new List<(int Key, List<string> Values)>();
        for (var key = 1; key <= 7; key++)
        {
            try
            {
                List<string> values = Strings(source.RetrieveFilter(key, 1));
                if (values.Count > 0)
                {
                    found.Add((key, values));
                }
            }
            catch (Exception)
            {
                // No filter of this kind.
            }
        }

        if (found.Count == 0)
        {
            return;
        }

        List<string> entries = MetadataEntries(server.MetadataManager.RetrieveMetadata(image.Id));
        foreach (var (key, values) in found)
        {
            var type = ImageFilterType(key);
            var op = FilterOperator(entries, values);
            if (op is null)
            {
                inventory.Warnings.Add($"{image.Group}/{image.FileName}: the include or exclude policy of the {type} image filter could not be read; it is taken as include.");
            }

            image.Filters.Add(new WdsFilter
            {
                Type = type,
                Policy = string.Equals(op, "NotEqual", StringComparison.OrdinalIgnoreCase) ? "Exclude" : "Include",
                Values = values,
            });
        }
    }

    /// <summary>The operator of the metadata rule whose tag holds exactly <paramref name="values"/>, or null.</summary>
    internal static string? FilterOperator(IEnumerable<string> entries, List<string> values)
    {
        var tagValues = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var tagOperators = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var rule = FilterRuleRegex().Match(entry);
            if (rule.Success)
            {
                tagOperators[rule.Groups["tag"].Value] = rule.Groups["op"].Value;
                continue;
            }

            var value = FilterValueRegex().Match(entry);
            if (value.Success)
            {
                var tag = value.Groups["tag"].Value;
                if (!tagValues.TryGetValue(tag, out var list))
                {
                    tagValues[tag] = list = [];
                }

                list.Add(value.Groups["value"].Value.Replace("''", "'"));
            }
        }

        foreach (var (tag, tagged) in tagValues)
        {
            if (tagged.Count == values.Count && values.All(v => tagged.Contains(v, StringComparer.OrdinalIgnoreCase)) && tagOperators.TryGetValue(tag, out var op))
            {
                return op;
            }
        }

        return null;
    }

    /// <summary>Boot images, per architecture. Groups that cannot exist (the UEFI codes) throw and are skipped.</summary>
    private static void ReadBootImages(dynamic server, WdsInventory inventory)
    {
        // WDS_CPU_ARCHITECTURE_TYPE: 1 x86, 3 x64, 2 arm64, 5 arm.
        foreach (var code in new[] { 1, 3, 2, 5 })
        {
            dynamic group;
            try
            {
                group = server.ImageManager.RetrieveBootImageGroup(code);
            }
            catch (Exception)
            {
                continue;
            }

            foreach (dynamic b in Items(group.RetrieveImages("")))
            {
                inventory.BootImages.Add(new WdsBootImage
                {
                    Name = Text(b.Name),
                    Description = Text(b.Description),
                    FileName = Text(b.FileName)!,
                    Architecture = Architecture(code),
                    Priority = Convert.ToInt64((object)b.Priority, CultureInfo.InvariantCulture),
                    Enabled = (bool)b.Enabled,
                    Size = Convert.ToInt64((object)b.Size, CultureInfo.InvariantCulture),
                });
            }
        }
    }

    /// <summary>Driver packages, from a paged search; the search ends with SearchEnded after its last page.</summary>
    private static void ReadDriverPackages(dynamic server, WdsInventory inventory)
    {
        dynamic search = server.DriverManager.RetrieveDriverPackages(100u, 0u);
        do
        {
            List<object> packages;
            try
            {
                packages = Items(search.GetNext());
            }
            catch (Exception ex) when (HasHResult(ex, SearchEnded))
            {
                break;
            }

            if (packages.Count == 0)
            {
                break;
            }

            foreach (dynamic p in packages)
            {
                inventory.DriverPackages.Add(new WdsDriverPackage
                {
                    Id = Text(p.Id),
                    Name = Text(p.Name),
                    InfPath = LocalPath(inventory.RemoteInstall, Text(p.FilePath)),
                    Enabled = (bool)p.Enabled,
                    Architecture = Architecture((int)p.Architecture),
                    ClassName = Text(p.ClassName),
                    Provider = Text(p.Provider),
                    Version = Text(p.Version),
                });
            }
        }
        while ((bool)search.SearchRunning);
    }

    /// <summary>Driver groups: filters with key, operator and values, and the ids of their packages.</summary>
    private static void ReadDriverGroups(dynamic server, WdsInventory inventory)
    {
        foreach (dynamic dg in Items(server.DriverManager.RetrieveDriverGroups(0u)))
        {
            // WDS_DRIVER_GROUP_APPLICABILITY_TYPE: 1 Matched (also Default), 2 All.
            var group = new WdsDriverGroup
            {
                Name = Text(dg.Name)!,
                Enabled = (bool)dg.Enabled,
                Applicability = (int)dg.Applicability == 2 ? "All" : "Matched",
            };
            foreach (dynamic f in Items(dg.RetrieveFilters()))
            {
                group.Filters.Add(new WdsFilter
                {
                    Type = DriverFilterType((int)f.Key),
                    Policy = DriverFilterPolicy((int)f.Operator),
                    Values = Strings(f.RetrieveValues()),
                });
            }

            foreach (dynamic p in Items(dg.RetrievePackages(0u)))
            {
                if (Text(p.Id) is string id)
                {
                    group.PackageIds.Add(id);
                }
            }

            inventory.DriverGroups.Add(group);

            // Package membership is kept on both sides; the migration imports a package into its groups.
            foreach (var package in inventory.DriverPackages.Where(p => group.PackageIds.Contains(p.Id!, StringComparer.OrdinalIgnoreCase) && !p.Groups.Contains(group.Name)))
            {
                package.Groups.Add(group.Name);
            }
        }
    }

    /// <summary>Prestaged devices (IWdsDevice), from AD or, on a standalone server, the WDS device database.</summary>
    private static void ReadDevices(dynamic server, WdsInventory inventory)
    {
        dynamic result = server.DeviceManager.GetPrestagedDevices();
        while (!(bool)result.Eof)
        {
            dynamic? d = result.GetNext();
            if (d is null)
            {
                break;
            }

            string? name = Text(d.Name);
            string? unattend = Text(d.WdsUnattendFilePath);
            inventory.Clients.Add(new WdsClient
            {
                DeviceId = Text(d.Id),
                Name = name,
                Group = Text(d.Group),
                BootImagePath = Text(d.BootImagePath),
                BootProgram = Text(d.BootProgramPath),
                ReferralServer = Text(d.DesignatedServer),
                User = Text(d.User),
                JoinRights = (int)d.JoinRights == 1 ? "Full" : "JoinOnly",
                JoinDomain = (bool)d.JoinDomain,
                Domain = Text(d.Domain),
                OrganizationalUnit = ParentDn(Text(d.Dn)),
                UnattendFile = unattend,
                UnattendXml = string.IsNullOrWhiteSpace(unattend) ? null : ReadText(inventory, unattend, $"The client unattend file of device {name}"),
            });
        }
    }

    /// <summary>
    /// Install image transmissions: IWdsTransportNamespace objects of the WDS content provider,
    /// named WDS:&lt;group&gt;/&lt;file&gt;/&lt;index&gt;. Other namespaces (boot images) are left out.
    /// </summary>
    private static void ReadTransmissions(dynamic transport, WdsInventory inventory)
    {
        foreach (dynamic n in Items(transport.NamespaceManager.RetrieveNamespaces("", "", false)))
        {
            string? ns = Text(n.Name);
            var m = NamespaceRegex().Match(ns ?? string.Empty);
            if (!m.Success)
            {
                continue;
            }

            var group = m.Groups["group"].Value;
            var file = m.Groups["file"].Value;

            // WDSTRANSPORT_NAMESPACE_TYPE: 1 AutoCast, 2 ScheduledCast started by hand, 3 ScheduledCast started by clients or time.
            var type = (int)n.Type;
            int? threshold = null;
            DateTime? start = null;
            if (type == 3)
            {
                // IWdsTransportNamespaceScheduledCastAutoStart; either criterion may be unset.
                try
                {
                    var clients = (int)n.MinimumClients;
                    threshold = clients > 0 ? clients : null;
                }
                catch (Exception)
                {
                }

                try
                {
                    var time = (DateTime)n.StartTime;
                    start = time.Year > 1900 ? DateTime.SpecifyKind(time, DateTimeKind.Local).ToUniversalTime() : null;
                }
                catch (Exception)
                {
                }
            }

            inventory.Transmissions.Add(new WdsTransmission
            {
                ImageGroup = group,
                FileName = file,
                Name = Text(n.FriendlyName) ?? Path.GetFileNameWithoutExtension(file),
                ImageName = inventory.ImageGroups.SelectMany(g => g.Images).FirstOrDefault(i =>
                    string.Equals(i.Group, group, StringComparison.OrdinalIgnoreCase) && string.Equals(i.FileName, file, StringComparison.OrdinalIgnoreCase))?.Name,
                Type = type is 2 or 3 ? "ScheduledCast" : "AutoCast",
                ClientThreshold = threshold,
                StartTime = start,
            });
        }
    }

    /// <summary>Runs one part of the reading; a failure becomes a warning.</summary>
    private static void Section(WdsInventory inventory, string name, Action read)
    {
        try
        {
            read();
        }
        catch (Exception ex)
        {
            inventory.Warnings.Add($"WDS {name} could not be read: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------
    // Section: WDS codes
    // ------------------------------------------------------------------

    /// <summary>WDS_CPU_ARCHITECTURE_TYPE; the UEFI codes as their base architecture.</summary>
    private static string Architecture(int code) => code switch
    {
        1 or 6 => "x86",
        2 => "arm64",
        3 or 4 => "x64",
        5 => "arm",
        _ => "unknown",
    };

    /// <summary>WDS_MACHINE_OU_TYPE.</summary>
    private static string OuType(int value) => value switch
    {
        1 => "UserDomain",
        2 => "UserOU",
        3 => "Custom",
        _ => "ServerDomain",
    };

    /// <summary>WDSTRANSPORT_SLOW_CLIENT_HANDLING_TYPE.</summary>
    private static string SlowClientPolicy(int value) => value switch
    {
        2 => "AutoDisconnect",
        3 => "Multistream",
        _ => "None",
    };

    /// <summary>WDS_IMAGE_FILTER_KEY_TYPE as the SDS image filter type.</summary>
    private static string ImageFilterType(int key) => key switch
    {
        1 => "Manufacturer",
        2 => "BiosVendor",
        3 => "BiosVersion",
        4 => "ChassisType",
        5 => "Uuid",
        6 => "Model",
        7 => "DeviceGroup",
        _ => "Unknown" + key,
    };

    /// <summary>WDS_DRIVER_GROUP_FILTER_KEY_TYPE as the SDS driver filter type.</summary>
    private static string DriverFilterType(int key) => key switch
    {
        1 => "Manufacturer",
        2 => "BiosVendor",
        3 => "BiosVersion",
        4 => "ChassisType",
        5 => "Uuid",
        6 => "OsVersion",
        7 => "OsEdition",
        8 => "OsLanguage",
        9 => "Model",
        10 => "DeviceGroup",
        11 => "InstallImage",
        _ => "Unknown" + key,
    };

    /// <summary>WDS_DRIVER_MGMT_FILTER_OPERATOR_TYPE: Include, Exclude, or an operator SDS has no counterpart for.</summary>
    private static string DriverFilterPolicy(int op) => op switch
    {
        1 => "Include",
        2 => "Exclude",
        3 => "GreaterOrEqual",
        4 => "LessOrEqual",
        5 => "Contains",
        _ => "Unknown",
    };

    // ------------------------------------------------------------------
    // Section: COM helpers
    // ------------------------------------------------------------------

    /// <summary>
    /// IWdsMetadata, as far as the reader uses it. RetrieveMetadata returns an
    /// IWdsMetadataBuilder, which derives from it and has no IDispatch, so it cannot be called
    /// late bound. The IIDs and method order are those of the wdsmgmt.dll type library.
    /// </summary>
    [ComImport, Guid("BBBEB120-F973-4378-B785-4E1C72FC41DE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IWdsMetadata
    {
        /// <summary>Number of entries.</summary>
        uint EntryCount();

        /// <summary>One entry.</summary>
        [return: MarshalAs(UnmanagedType.IUnknown)]
        object GetEntryByIndex(uint index);
    }

    /// <summary>
    /// IWdsMetadataEntry: only ToString, the 13th method, is called; it gives the entry as
    /// "Tag[filter]=value". The members before it hold their vtable slots and are never called.
    /// </summary>
    [ComImport, Guid("AED06655-9679-4B3D-BEC2-68EB3234E6A7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IWdsMetadataEntry
    {
#pragma warning disable CS1591
        void Slot0();
        void Slot1();
        void Slot2();
        void Slot3();
        void Slot4();
        void Slot5();
        void Slot6();
        void Slot7();
        void Slot8();
        void Slot9();
        void Slot10();
        void Slot11();
#pragma warning restore CS1591

        /// <summary>The entry as text.</summary>
        [return: MarshalAs(UnmanagedType.BStr)]
        string EntryText();
    }

    private static dynamic CreateObject(string progId) =>
        Activator.CreateInstance(Type.GetTypeFromProgID(progId, throwOnError: true)!)!;

    private static List<string> MetadataEntries(object metadata)
    {
        var list = new List<string>();
        var m = (IWdsMetadata)metadata;
        var count = m.EntryCount();
        for (uint i = 0; i < count; i++)
        {
            try
            {
                list.Add(((IWdsMetadataEntry)m.GetEntryByIndex(i)).EntryText());
            }
            catch (COMException)
            {
                // An entry that cannot be shown is not a filter entry the reader needs.
            }
        }

        return list;
    }

    /// <summary>The items of an IWdsCollection, whose indexes start at 1.</summary>
    private static List<object> Items(dynamic? collection)
    {
        var list = new List<object>();
        if (collection is null)
        {
            return list;
        }

        var count = (int)collection.Count;
        for (var i = 1; i <= count; i++)
        {
            list.Add((object)collection.Item(i));
        }

        return list;
    }

    /// <summary>A COM string, or null.</summary>
    private static string? Text(object? value) =>
        value is null or DBNull ? null : Convert.ToString(value, CultureInfo.InvariantCulture);

    /// <summary>The non-empty strings of a SAFEARRAY (strings or variants).</summary>
    private static List<string> Strings(object? value) => value switch
    {
        string s => s.Length > 0 ? [s] : [],
        IEnumerable items => items.Cast<object?>().Select(Text).Where(s => !string.IsNullOrEmpty(s)).Select(s => s!).ToList(),
        _ => [],
    };

    private static bool HasHResult(Exception? ex, int hresult)
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            if (ex.HResult == hresult)
            {
                return true;
            }
        }

        return false;
    }

    // ------------------------------------------------------------------
    // Section: helpers
    // ------------------------------------------------------------------

    /// <summary>The container of an object from its distinguished name: CN=PC1,OU=Lab,DC=x gives OU=Lab,DC=x.</summary>
    internal static string? ParentDn(string? dn)
    {
        for (var i = 0; i < (dn?.Length ?? 0); i++)
        {
            if (dn![i] == '\\')
            {
                i++;
            }
            else if (dn[i] == ',')
            {
                return dn[(i + 1)..].Trim();
            }
        }

        return null;
    }

    /// <summary>A path WDS gave as \\server\REMINST\..., as the local path under RemoteInstall.</summary>
    internal static string? LocalPath(string remoteInstall, string? path)
    {
        var m = RemInstRegex().Match(path ?? string.Empty);
        return m.Success ? Path.Combine(remoteInstall, m.Groups["rest"].Value) : path;
    }

    /// <summary>Reads a file WDS names, by a full path, a REMINST path or one relative to RemoteInstall.</summary>
    private static string? ReadText(WdsInventory inventory, string path, string what)
    {
        var full = Path.Combine(inventory.RemoteInstall, LocalPath(inventory.RemoteInstall, path.Trim())!);
        try
        {
            return File.ReadAllText(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            inventory.Warnings.Add($"{what} could not be read, so it is not migrated ({full}): {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// The permissions set on a WDS group folder or image file itself (the WDS user filter):
    /// explicit entries, and whether inheritance is blocked. Null when it only inherits. The
    /// entry of the WDS service account is dropped, it means nothing to SDS.
    /// </summary>
    private static AclDto? ReadAcl(string path, WdsInventory inventory)
    {
        try
        {
            if (!File.Exists(path) && !Directory.Exists(path))
            {
                return null;
            }

            var acl = FileAclService.Get(path);
            var service = $@"NT SERVICE\{ServiceName}";
            var entries = acl.Entries.Where(e => !e.Inherited).ToList();
            return entries.Count == 0 && acl.InheritFromParent
                ? null
                : acl with { Entries = entries.Where(e => !string.Equals(e.Identity, service, StringComparison.OrdinalIgnoreCase)).ToList() };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PrivilegeNotHeldException or IdentityNotMappedException)
        {
            inventory.Warnings.Add($"The permissions of {path} could not be read: {ex.Message}");
            return null;
        }
    }

    private static string? RegString(RegistryKey hklm, string keyPath, string name)
    {
        using var key = hklm.OpenSubKey(keyPath);
        var text = Convert.ToString(key?.GetValue(name), CultureInfo.InvariantCulture)?.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static int RegInt(RegistryKey hklm, string keyPath, string name, int fallback) =>
        int.TryParse(RegString(hklm, keyPath, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : fallback;

    /// <summary>The netboot* values are strings TRUE / FALSE.</summary>
    private static bool RegBool(RegistryKey hklm, string keyPath, string name, bool fallback) =>
        RegString(hklm, keyPath, name) is { } value ? value.Equals("TRUE", StringComparison.OrdinalIgnoreCase) || value == "1" : fallback;

    [GeneratedRegex(@"^[^\[=]+\[(?<op>\w+);[^\]]*MatchGroup=WDS\.Filters\.Image\]='(?<tag>WDS\.Filter\.Image\.[^']+)'$")]
    private static partial Regex FilterRuleRegex();

    [GeneratedRegex(@"^(?<tag>WDS\.Filter\.Image\.[^\[=]+)='(?<value>.*)'$")]
    private static partial Regex FilterValueRegex();

    [GeneratedRegex(@"^WDS:(?<group>[^/]+)/(?<file>[^/]+)/(?<index>\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex NamespaceRegex();

    [GeneratedRegex(@"^\\\\[^\\]+\\REMINST\\(?<rest>.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex RemInstRegex();
}
