using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Sds.Core.Changes;

namespace Sds.Tests;

/// <summary>GET /api/changes and what feeds it. Has a server of its own: other tests would change its data.</summary>
public class ChangesTests(SdsFactory factory) : IClassFixture<SdsFactory>
{
    private HttpClient Client(string? user = "admin")
    {
        var client = factory.CreateClient();
        if (user is not null)
        {
            client.DefaultRequestHeaders.Add("X-Test-User", user);
        }

        return client;
    }

    private static async Task<(string Token, bool All, string[] Changed)> ReadAsync(HttpClient client, string? since, int wait)
    {
        var json = (await client.GetFromJsonAsync<JsonNode>($"/api/changes?wait={wait}" + (since is null ? "" : "&since=" + since)))!;
        return (json["token"]!.GetValue<string>(), json["all"]!.GetValue<bool>(), [.. json["changed"]!.AsArray().Select(c => c!.GetValue<string>())]);
    }

    [Fact]
    public async Task Waits_for_a_change_and_names_it()
    {
        var client = Client();
        var start = await ReadAsync(client, null, 30);
        Assert.True(start.All);

        var waiting = ReadAsync(client, start.Token, 30);
        await Task.Delay(300);
        Assert.False(waiting.IsCompleted);

        var clock = Stopwatch.StartNew();
        var name = "live-" + Guid.NewGuid().ToString("N")[..8];
        (await client.PostAsJsonAsync("/api/driver-groups", new { name })).EnsureSuccessStatusCode();
        var created = await waiting;
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5));
        Assert.False(created.All);
        Assert.Contains(ChangeTopics.DriverGroups, created.Changed);
        Assert.DoesNotContain(ChangeTopics.Computers, created.Changed);

        // Changes made between two requests are not missed.
        (await client.DeleteAsync("/api/driver-groups/" + name)).EnsureSuccessStatusCode();
        var deleted = await ReadAsync(client, created.Token, 0);
        Assert.Contains(ChangeTopics.DriverGroups, deleted.Changed);

        // Reading changes nothing.
        (await client.GetAsync("/api/driver-groups")).EnsureSuccessStatusCode();
        var quiet = await ReadAsync(client, deleted.Token, 1);
        Assert.Empty(quiet.Changed);
        Assert.Equal(deleted.Token, quiet.Token);
    }

    [Fact]
    public async Task A_token_of_another_run_means_everything()
    {
        Assert.True((await ReadAsync(Client(), "0123456789ab-5", 30)).All);
    }

    [Fact]
    public async Task Needs_a_reader()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client(null).GetAsync("/api/changes?wait=0")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Client("user").GetAsync("/api/changes?wait=0")).StatusCode);
    }

    [Theory]
    [InlineData("SELECT * FROM \"Jobs\"", "")]
    [InlineData("UPDATE \"Jobs\" SET \"Progress\" = @p0", "jobs")]
    [InlineData("UPDATE \"Computers\" AS \"c\" SET \"LastSeenUtc\" = @p", "computers")]
    [InlineData("DELETE FROM \"PendingDevices\" AS \"p\" WHERE 1", "pendingDevices")]
    [InlineData("INSERT INTO \"ClientLogs\" (\"Id\") VALUES (@p0) RETURNING \"Id\";", "clientLogs")]
    [InlineData("INSERT INTO \"DriverHardwareIds\" (\"Id\") VALUES (1);\nUPDATE \"Settings\" SET \"Value\" = 1;", "drivers,settings")]
    [InlineData("PRAGMA journal_mode=WAL;", "")]
    public void Finds_the_tables_a_command_writes_to(string sql, string topics) =>
        Assert.Equal(topics, string.Join(',', ChangeInterceptor.TopicsOf(sql).Order(StringComparer.Ordinal)));
}
