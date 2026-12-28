using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Sds.Core.Wds;

namespace Sds.Tests;

/// <summary>Migration endpoints, against a stand-in for the WDS role with real files on disk.</summary>
public sealed class WdsMigrationTests : IClassFixture<SdsFactory>, IDisposable
{
    private readonly SdsFactory _factory;
    private readonly FakeWds _wds = new();
    private readonly HttpClient _admin;

    /// <summary>Creates the test class.</summary>
    public WdsMigrationTests(SdsFactory factory)
    {
        _factory = factory;
        _admin = Client("admin");
    }

    private string SdsRoot => Path.Combine(_factory.Root, "SDSREMINST");

    /// <inheritdoc />
    public void Dispose() => Directory.Delete(_wds.Root, recursive: true);

    private HttpClient Client(string user)
    {
        var client = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IWdsServer>(_wds))).CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User", user);
        return client;
    }

    private void AddFile(string relative, string content)
    {
        var file = Path.Combine(_wds.Root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
    }

    private async Task<JsonNode> RunJobAsync(string path, object body)
    {
        var response = await _admin.PostAsJsonAsync(path, body);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var id = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["id"]!.GetValue<string>();
        for (var i = 0; i < 300; i++)
        {
            var job = JsonNode.Parse(await _admin.GetStringAsync($"/api/jobs/{id}"))!;
            if (job["status"]!.GetValue<string>() is "Succeeded" or "Failed")
            {
                return job;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException();
    }

    /// <summary>Only administrators may read, copy or stop; WDS must run.</summary>
    [Fact]
    public async Task Requires_admin_and_running_wds()
    {
        var user = Client("user");
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync("/api/server/wds/inventory")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.PostAsync("/api/server/wds/stop", null)).StatusCode);

        var status = JsonNode.Parse(await _admin.GetStringAsync("/api/server/wds"))!;
        Assert.True(status["running"]!.GetValue<bool>());
        var inventory = JsonNode.Parse(await _admin.GetStringAsync("/api/server/wds/inventory"))!;
        Assert.Equal("Lab", inventory["imageGroups"]![0]!["name"]!.GetValue<string>());

        _wds.Running = false;
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.GetAsync("/api/server/wds/inventory")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.PostAsJsonAsync("/api/server/wds/image-groups/Lab/copy", new { images = Array.Empty<string>() })).StatusCode);
    }

    /// <summary>The chosen files are copied, the others are not, and the group is registered.</summary>
    [Fact]
    public async Task Copies_and_registers_group()
    {
        AddFile(@"Images\Copy\Res.RWM", "resources");
        AddFile(@"Images\Copy\a.wim", "a");
        AddFile(@"Images\Copy\b.wim", "b");
        AddFile(@"Images\Copy\a\Unattend\ImageUnattend.xml", "<a/>");

        var job = await RunJobAsync("/api/server/wds/image-groups/Copy/copy", new { images = new[] { "a.wim" } });
        Assert.Equal("Succeeded", job["status"]!.GetValue<string>());
        var target = Path.Combine(SdsRoot, "IMAGES", "Copy");
        Assert.Equal("resources", File.ReadAllText(Path.Combine(target, "Res.RWM")));
        Assert.True(File.Exists(Path.Combine(target, "a.wim")));
        Assert.True(File.Exists(Path.Combine(target, "a", "Unattend", "ImageUnattend.xml")));
        Assert.False(File.Exists(Path.Combine(target, "b.wim")));
        Assert.Empty(Directory.GetFiles(target, "*.copying"));
        Assert.Contains("\"Copy\"", await _admin.GetStringAsync("/api/image-groups"));

        Assert.Equal(HttpStatusCode.Conflict, (await _admin.PostAsJsonAsync("/api/server/wds/image-groups/Copy/copy", new { images = new[] { "a.wim" } })).StatusCode);
    }

    /// <summary>A copy that fails leaves no group behind.</summary>
    [Fact]
    public async Task Failed_copy_is_removed()
    {
        AddFile(@"Images\Broken\Res.RWM", "resources");
        AddFile(@"Images\Broken\a.wim", "a");
        using (new FileStream(Path.Combine(_wds.Root, @"Images\Broken\a.wim"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var job = await RunJobAsync("/api/server/wds/image-groups/Broken/copy", new { images = new[] { "a.wim" } });
            Assert.Equal("Failed", job["status"]!.GetValue<string>());
        }

        Assert.False(Directory.Exists(Path.Combine(SdsRoot, "IMAGES", "Broken")));
    }

    /// <summary>Names cannot lead outside RemoteInstall.</summary>
    [Theory]
    [InlineData("/api/server/wds/image-groups/..%5C..%5CWindows/copy", "{\"images\":[]}")]
    [InlineData("/api/server/wds/image-groups/Lab/copy", "{\"images\":[\"..\\\\..\\\\secret.wim\"]}")]
    [InlineData("/api/server/wds/image-groups/Lab/copy", "{\"images\":[\"secret.txt\"]}")]
    [InlineData("/api/server/wds/boot-image", "{\"architecture\":\"..\",\"fileName\":\"boot.wim\"}")]
    [InlineData("/api/server/wds/boot-image", "{\"architecture\":\"x64\",\"fileName\":\"..\\\\boot.wim\"}")]
    public async Task Rejects_paths(string path, string body)
    {
        var response = await _admin.PostAsync(path, new StringContent(body, System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>The boot image goes where SharpPXE.ini says, and the old one is kept.</summary>
    [Fact]
    public async Task Replaces_boot_image()
    {
        AddFile(@"Boot\x64\Images\boot.wim", "new");
        var winpe = Path.Combine(SdsRoot, "PXECORE", "www", "winpe");
        Directory.CreateDirectory(winpe);
        File.WriteAllText(Path.Combine(SdsRoot, "PXECORE", "SharpPXE.ini"), "[dhcp]\r\nroot=no\r\n[server]\r\n;root=no\r\nroot = www\r\n");
        File.WriteAllText(Path.Combine(winpe, "boot.wim"), "old");

        var job = await RunJobAsync("/api/server/wds/boot-image", new { architecture = "x64", fileName = "boot.wim" });
        Assert.Equal("Succeeded", job["status"]!.GetValue<string>());
        Assert.Equal("new", File.ReadAllText(Path.Combine(winpe, "boot.wim")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(winpe, "boot.wim.bak")));
    }

    /// <summary>Stopping reaches the role.</summary>
    [Fact]
    public async Task Stops_wds()
    {
        var response = await _admin.PostAsync("/api/server/wds/stop", null);
        response.EnsureSuccessStatusCode();
        Assert.True(_wds.Stopped);
    }

    /// <summary>Include and exclude come from the metadata rule of the tag that holds the values.</summary>
    [Fact]
    public void Reads_filter_operator_and_paths()
    {
        string[] entries =
        [
            "WDS.Client.Property.SMBIOS.Manufacturer[NotEqual;AtLeastOneOf;MatchGroup=WDS.Filters.Image]='WDS.Filter.Image.SMBIOS.Manufacturer'",
            "WDS.Filter.Image.SMBIOS.Manufacturer='O''Neil'",
        ];
        Assert.Equal("NotEqual", WdsReader.FilterOperator(entries, ["O'Neil"]));
        Assert.Null(WdsReader.FilterOperator(entries, ["Dell"]));
        Assert.Equal("OU=Lab,DC=x", WdsReader.ParentDn(@"CN=PC\,1,OU=Lab,DC=x"));
        Assert.Equal(@"D:\RI\Stores\a.inf", WdsReader.LocalPath(@"D:\RI", @"\\srv\REMINST\Stores\a.inf"));
    }

    private sealed class FakeWds : IWdsServer
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("sds-wds-").FullName;

        public bool Running { get; set; } = true;

        public bool Stopped { get; private set; }

        public string? RemoteInstall => Root;

        public WdsStatus GetStatus() => new(true, Running);

        public WdsInventory Read()
        {
            var inventory = new WdsInventory { RemoteInstall = Root };
            inventory.ImageGroups.Add(new WdsImageGroup { Name = "Lab" });
            return inventory;
        }

        public WdsStopResult StopAndDisable()
        {
            Stopped = true;
            return new WdsStopResult(false, null);
        }
    }
}
