// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Osctl.Cli;
using Osctl.Settings;
using Osctl.Tests.Instances;
using Osctl.Web;

namespace Osctl.Tests.Web;

// The web server on an in-memory TestServer, over an instance made by the real commands (InstanceFixture).
public sealed class WebServerTests : IAsyncLifetime
{
    private const string Password = "correct horse";
    private readonly InstanceFixture f = new();
    private WebApplication app = null!;
    private HttpClient client = null!;

    public async Task InitializeAsync()
    {
        Osctl.Ini.IniFileEditor.SetValue(f.Paths.SecretsFile, "Database", "Password", "dbpass");
        await f.Ok("instance", "add", "Test1", "--db", "sqlite", "--estate-owner", "Test User");
        await f.Ok("region", "add", "Welcome", "--instance", "Test1", "--location", "1000,1000");
        new WebUsers(f.Paths).SetPassword("admin", Password, DateTimeOffset.UtcNow);
        app = Start(SettingsLoader.Load(f.Paths).Settings);
        client = Client(app);
    }

    public async Task DisposeAsync()
    {
        client.Dispose();
        await app.DisposeAsync();
        f.Dispose();
    }

    private WebApplication Start(OsctlSettings settings)
    {
        var options = new WebServerOptions(f.Paths, settings,
            (output, error) => new CliEnvironment(f.Runner, output, error, Downloader: f.Web, Ports: f.Ports, Databases: f.Databases),
            TimeProvider.System, Configure: b => b.WebHost.UseTestServer());
        var web = WebServer.Build(options);
        web.StartAsync().GetAwaiter().GetResult();
        return web;
    }

    private static HttpClient Client(WebApplication web)
    {
        var c = web.GetTestServer().CreateClient();
        c.DefaultRequestHeaders.Add(WebServer.CsrfHeader, "1");
        return c;
    }

    private static StringContent Body(object value) => new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    /// <summary>Logs in and returns the session cookie (TestServer's client keeps no cookies).</summary>
    private async Task<string> LoginAsync(string password = Password, HttpClient? c = null)
    {
        var res = await (c ?? client).PostAsync("/api/login", Body(new { user = "admin", password }));
        Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
        return res.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(WebServer.CookieName, StringComparison.Ordinal)).Split(';')[0];
    }

    private async Task<HttpResponseMessage> GetAsync(string path, string cookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Cookie", cookie);
        return await client.SendAsync(request);
    }

    [Fact]
    public async Task TheApiNeedsALogin()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/instances")).StatusCode);
        var session = await client.GetFromJsonAsync<JsonElement>("/api/session");
        Assert.False(session.GetProperty("loggedIn").GetBoolean());
        Assert.True(session.GetProperty("usersExist").GetBoolean());
    }

    [Fact]
    public async Task ReadsReturnWhatTheCommandPrints()
    {
        var cookie = await LoginAsync();
        var res = await GetAsync("/api/instances", cookie);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("no-store", res.Headers.CacheControl?.ToString());
        var (_, cli, _) = await f.Osctl("instance", "list", "--json");
        Assert.Equal(cli, await res.Content.ReadAsStringAsync());

        var regions = JsonDocument.Parse(await (await GetAsync("/api/regions", cookie)).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("Welcome", regions[0].GetProperty("name").GetString());

        var config = JsonDocument.Parse(await (await GetAsync("/api/config/Test1", cookie)).Content.ReadAsStringAsync()).RootElement;
        var startup = config.GetProperty("sections").EnumerateArray().First(s => s.GetProperty("name").GetString() == "Startup");
        Assert.Contains(startup.GetProperty("entries").EnumerateArray(), e => e.GetProperty("from").GetProperty("file").GetString() == "osctl");
    }

    [Fact]
    public async Task NamesAreCheckedAndUnknownOnesAreNotFound()
    {
        var cookie = await LoginAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await GetAsync("/api/instances/--help", cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await GetAsync("/api/instances/@args", cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await GetAsync("/api/config/Test1/describe?section=Startup&key=--root", cookie)).StatusCode);
        var described = JsonDocument.Parse(await (await GetAsync("/api/config/Test1/describe?section=Startup&key=physics", cookie)).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("physics", described.GetProperty("settings")[0].GetProperty("key").GetString());
        var missing = await GetAsync("/api/instances/Nope", cookie);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains("There is no instance", await missing.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ChangesNeedTheCsrfHeader()
    {
        using var bare = app.GetTestServer().CreateClient();
        var res = await bare.PostAsync("/api/login", Body(new { password = Password }));
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Fact]
    public async Task WrongPasswordsAreThrottled()
    {
        for (var i = 0; i < LoginThrottle.MaxFailures; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/login", Body(new { password = "wrong" }))).StatusCode);
        var blocked = await client.PostAsync("/api/login", Body(new { password = Password }));
        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
    }

    [Fact]
    public async Task ChangingThePasswordEndsSessions()
    {
        var cookie = await LoginAsync();
        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/api/instances", cookie)).StatusCode);
        new WebUsers(f.Paths).SetPassword("admin", "another password", DateTimeOffset.UtcNow);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync("/api/instances", cookie)).StatusCode);
    }

    [Fact]
    public async Task ThePageIsServedWithSecurityHeaders()
    {
        var res = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("text/html", res.Content.Headers.ContentType?.MediaType);
        Assert.Contains("app.js", await res.Content.ReadAsStringAsync());
        Assert.Contains("frame-ancestors 'none'", res.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("nosniff", res.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/app.js")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/nothing.js")).StatusCode);
    }

    [Fact]
    public async Task LogsShowTheEndAndSearchAll()
    {
        var log = Path.Combine(f.Instances.LogDir("Test1"), "OpenSim.log");
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        File.WriteAllText(log, string.Join("\n", Enumerable.Range(1, 50).Select(i => $"line {i}{(i % 10 == 0 ? " ERROR here" : "")}")) + "\n");
        var cookie = await LoginAsync();

        var tail = JsonDocument.Parse(await (await GetAsync("/api/logs/Test1?lines=3", cookie)).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(["line 48", "line 49", "line 50 ERROR here"], tail.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("text").GetString()));

        var found = JsonDocument.Parse(await (await GetAsync("/api/logs/Test1?q=error", cookie)).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal([10L, 20, 30, 40, 50], found.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("number").GetInt64()));

        Assert.Equal(HttpStatusCode.BadRequest, (await GetAsync("/api/logs/Test1?file=passwd", cookie)).StatusCode);
    }
}

public class WebPartsTests
{
    [Fact]
    public void FollowingALogHandsOutWholeLinesAndStartsAgainAfterRotation()
    {
        using var dir = new TempDir();
        var file = dir.Write("a.log", "one\n\u001b[32mtwo\u001b[0m\nthr");
        var (text, position) = LogFiles.ReadFrom(file, 0);
        Assert.Equal("one\ntwo\n", text);
        File.AppendAllText(file, "ee\n");
        (text, position) = LogFiles.ReadFrom(file, position);
        Assert.Equal("three\n", text);
        File.WriteAllText(file, "new\n");
        (text, _) = LogFiles.ReadFrom(file, position);
        Assert.Equal("new\n", text);
    }

    [Fact]
    public void UsersAreKeptHashedAndCanBeRemoved()
    {
        using var dir = new TempDir();
        var users = new WebUsers(new OsctlPaths(dir.Path));
        users.SetPassword("admin", "secret password", DateTimeOffset.UtcNow);
        users.SetPassword("other", "another secret", DateTimeOffset.UtcNow);

        Assert.DoesNotContain("secret password", File.ReadAllText(users.File));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, File.GetUnixFileMode(users.File));
        Assert.NotNull(users.Verify("admin", "secret password"));
        Assert.Null(users.Verify("admin", "another secret"));
        Assert.Null(users.Verify("nobody", "secret password"));
        Assert.Throws<OsctlException>(() => users.SetPassword("admin", "short", DateTimeOffset.UtcNow));
        Assert.Throws<OsctlException>(() => users.SetPassword("-x", "long enough", DateTimeOffset.UtcNow));

        Assert.True(users.Remove("admin"));
        Assert.Equal(["other"], users.All().Select(u => u.Name));
        Assert.DoesNotContain("[User admin]", File.ReadAllText(users.File));
    }

    [Fact]
    public async Task SetPasswordAsksTwiceAndRefusesADifference()
    {
        using var dir = new TempDir();
        var output = new StringWriter();
        var error = new StringWriter();
        var env = new CliEnvironment(new FakeRunner(), output, error, Input: new StringReader("first one\nsecond one\n"));
        Assert.Equal(2, await CliApp.RunAsync(["web", "set-password", "--root", dir.Path], env));
        Assert.Contains("differ", error.ToString());

        env = env with { Input = new StringReader("good password\ngood password\n") };
        Assert.Equal(0, await CliApp.RunAsync(["web", "set-password", "--user", "sam", "--root", dir.Path], env));
        Assert.NotNull(new WebUsers(new OsctlPaths(dir.Path)).Verify("sam", "good password"));
    }

    [Theory]
    [InlineData("TrustedProxies = 10.0.0.1, 192.168.21.0/24", null)]
    [InlineData("TrustedProxies = nonsense", "is not an address or network")]
    [InlineData("RequireHttps = maybe", "expected true or false")]
    public void WebSettingsAreChecked(string line, string? error)
    {
        using var dir = new TempDir();
        dir.Write("etc/osctl/osctl.ini", $"[Web]\n{line}\n");
        var paths = new OsctlPaths(dir.Path);
        if (error is null)
            Assert.Equal(["10.0.0.1", "192.168.21.0/24"], SettingsLoader.Load(paths).Settings.Web.Proxies);
        else
            Assert.Contains(error, Assert.Throws<SettingsException>(() => SettingsLoader.Load(paths)).Message);
    }
}
