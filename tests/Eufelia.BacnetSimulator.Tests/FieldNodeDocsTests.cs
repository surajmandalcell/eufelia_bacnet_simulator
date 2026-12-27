using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Eufelia.Tests;

/// <summary>Keeps the public FieldNode documents true to the program.</summary>
public sealed class FieldNodeDocsTests(FieldNodeRuntimeTests.PiHost host) : IClassFixture<FieldNodeRuntimeTests.PiHost>
{
    // bin/<configuration>/net10.0/eufelia-fieldnode.dll
    private string Folder => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(host.Binary)!, "..", "..", "..", "..", ".."));
    private string Read(params string[] path) => File.ReadAllText(Path.Combine(
        [path.Length == 1 ? Folder : Path.Combine(Folder, "src", "Eufelia.BacnetSimulator"), .. path])).ReplaceLineEndings("\n");

    [Fact]
    public async Task The_template_in_the_readme_loads()
    {
        var json = Regex.Match(Read("README.md"), "```json\n(.*?)```", RegexOptions.Singleline).Groups[1].Value;
        using var body = new StringContent(json, Encoding.UTF8, "application/json");
        var reply = await host.Http.PostAsync("/api/templates/validate", body);
        var result = JsonDocument.Parse(await reply.Content.ReadAsStringAsync()).RootElement;
        Assert.True(result.GetProperty("valid").GetBoolean(), result.ToString());
        Assert.Equal(4, result.GetProperty("pointCount").GetInt32());
    }

    [Fact]
    public async Task The_readme_lists_every_endpoint_behavior_and_preset()
    {
        var readme = Read("README.md");
        var routes = Regex.Matches(Read("Runtime", "LabStatusServer.cs"), "\"(/api/[a-z/-]*[a-z])\"").Select(m => m.Groups[1].Value).ToHashSet();
        var listed = Regex.Matches(readme, @"(?m)^\| `(?:GET|POST) (/api/\S+)`").Select(m => m.Groups[1].Value).ToHashSet();
        Assert.Equal(routes.Order(), listed.Order());
        Assert.Contains("| `PUT /api/devices/{id}/points/{name}/behavior` |", readme);

        var kinds = Regex.Matches(Read("Behaviors", "BehaviorCompiler.cs"), "case \"([a-zA-Z]+)\":").Select(m => m.Groups[1].Value).ToHashSet();
        Assert.Equal(9, kinds.Count);
        Assert.All(kinds, kind => Assert.Matches($@"(?m)^\| `{kind}` \|", readme));

        var templates = JsonDocument.Parse(await host.Http.GetStringAsync("/api/templates")).RootElement;
        foreach (var preset in templates.GetProperty("presets").EnumerateArray())
            Assert.Matches($@"(?m)^\| `{preset.GetProperty("id").GetString()}`[^|]*\| {preset.GetProperty("deviceCount")} \| {preset.GetProperty("pointCount").GetInt32():N0} \|$", readme);
    }

    [Fact]
    public void The_first_screen_says_what_is_simulated()
    {
        var readme = Read("README.md");
        var first = readme[..readme.IndexOf("## ", StringComparison.Ordinal)];
        Assert.Contains("BACnet/IP, with devices behind a virtual MS/TP router", first);
        Assert.Contains("no RS-485 hardware is involved", first);
        // The disclaimer comes before the first vendor of a controller.
        var disclaimer = readme.IndexOf("not\naffiliated with, or endorsed by, any of them", StringComparison.Ordinal);
        Assert.InRange(disclaimer, 0, readme.IndexOf("Siemens", StringComparison.Ordinal));
        Assert.InRange(disclaimer, 0, readme.IndexOf("eight vendors", StringComparison.Ordinal));
    }

    [Fact]
    public void The_readme_explains_hosts_the_clock_and_docker()
    {
        var readme = Read("README.md");
        foreach (var part in new[] { "--allowed-host", "FIELDNODE_ALLOWED_HOSTS", "--start 2026-07-15T14:00", "--speed 0",
                     "--fault 5101:stuck-damper", "\"deviceId\": 5101", "network_mode: host", "Docker Desktop", "\"numberOfStates\"", "\"stateText\"" })
            Assert.Contains(part, readme);
    }

    [Fact]
    public void The_conformance_page_lists_every_service_the_dispatcher_handles()
    {
        var page = Read("CONFORMANCE.md");
        var split = page.IndexOf("## Not yet implemented", StringComparison.Ordinal);
        var services = Regex.Matches(Read("Protocol", "ServiceDispatcher.cs"), @"case ConfirmedService\.(\w+)").Select(m => m.Groups[1].Value).ToHashSet();
        Assert.Equal(11, services.Count);
        Assert.All(services, name => Assert.Contains(name, page[..split], StringComparison.OrdinalIgnoreCase));
        foreach (var name in new[] { "Multi-state Input", "Multi-state Output", "Multi-state Value", "Database_Revision", "Priority_Array", "BBMD" })
            Assert.Contains(name, page[..split]);
        foreach (var name in new[] { "SubscribeCOVProperty", "ReadRange for anything other", "CreateObject" }) Assert.Contains(name, page[split..]);
    }

    [Theory]
    [InlineData("README.md")]
    [InlineData("CONFORMANCE.md")]
    [InlineData("CONTRIBUTING.md")]
    public void Links_lead_somewhere(string file)
    {
        var text = Read(file);
        var headings = Regex.Matches(text, "(?m)^#+ (.+)$")
            .Select(m => Regex.Replace(m.Groups[1].Value.ToLowerInvariant(), "[^a-z0-9 -]", "").Replace(' ', '-')).ToHashSet();
        var links = Regex.Matches(text, "href=\"([^\"]+)\"|\\]\\(([^)]+)\\)").Select(m => m.Groups[1].Value + m.Groups[2].Value).ToArray();
        Assert.NotEmpty(links);
        foreach (var link in links.Where(l => !l.StartsWith("https://")))
            Assert.True(link[0] == '#' ? headings.Contains(link[1..]) : File.Exists(Path.Combine(Folder, link)), $"{file}: {link} is broken");
        // The only pictures are the badges until real screenshots exist.
        Assert.All(Regex.Matches(text, "<img[^>]*src=\"([^\"]+)\""), m => Assert.StartsWith("https://img.shields.io/badge/", m.Groups[1].Value));
    }

    [Fact]
    public void The_license_is_MIT()
    {
        var license = Read("LICENSE");
        Assert.StartsWith("MIT License\n\nCopyright (c) 2026 Suraj Mandal\n", license);
        Assert.Contains("THE SOFTWARE IS PROVIDED \"AS IS\"", license);
    }
}
