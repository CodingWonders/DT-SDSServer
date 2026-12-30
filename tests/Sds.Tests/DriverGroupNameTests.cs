using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Sds.Tests;

/// <summary>
/// Driver groups whose names have characters with a meaning in a URL. Runs on Kestrel, which
/// decodes the path of the request, instead of the in memory server.
/// </summary>
public class DriverGroupNameTests
{
    [Fact]
    public async Task Names_with_special_characters_work_in_every_call()
    {
        await using var factory = new SdsFactory();
        factory.UseKestrel(0);
        factory.StartServer();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User", "admin");

        foreach (var name in new[]
        {
            "Dell Pro Desktops Dell Pro Tower Plus QBT1250/Dell Pro Tower QCT1250",
            "A/B/C", "/start and end/", "literal %2F", "literal %2F and /", "100% + #1 & more?", @"back\slash", "Größe; (x) [y]",
        })
        {
            var created = await client.PostAsJsonAsync("/api/driver-groups", new { name });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            Assert.Equal(name, await NameAsync(await client.GetAsync(created.Headers.Location)));

            var url = "/api/driver-groups/" + Uri.EscapeDataString(name);
            Assert.Equal(name, await NameAsync(await client.GetAsync(url)));
            Assert.Equal(name, await NameAsync(await client.PutAsJsonAsync(url, new { name, description = "changed" })));
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(url + "/packages")).StatusCode);
            Assert.Equal(name, await NameAsync(await client.PostAsJsonAsync(url + "/packages", new { packageIds = Array.Empty<Guid>() })));
            Assert.Equal(name, await NameAsync(await client.PostAsJsonAsync(url + "/packages/remove", new { packageIds = Array.Empty<Guid>() })));
            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(url)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(url)).StatusCode);
        }
    }

    private static async Task<string?> NameAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {body}");
        return (string?)JsonNode.Parse(body)!["name"];
    }
}
