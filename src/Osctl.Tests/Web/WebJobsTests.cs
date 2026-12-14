// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging.Abstractions;
using Osctl.Cli;
using Osctl.Settings;
using Osctl.Tests.Instances;
using Osctl.Web;

namespace Osctl.Tests.Web;

// Jobs (#14): commands run from the web, on an in-memory TestServer over an instance made by the real commands.
public sealed class WebJobsTests : IAsyncLifetime
{
    private const string Password = "correct horse";
    private readonly InstanceFixture f = new();
    private WebApplication app = null!;
    private HttpClient client = null!;
    private string cookie = "";

    public async Task InitializeAsync()
    {
        Osctl.Ini.IniFileEditor.SetValue(f.Paths.SecretsFile, "Database", "Password", "dbpass");
        await f.Ok("instance", "add", "Test1", "--db", "sqlite", "--estate-owner", "Test User");
        await f.Ok("region", "add", "Welcome", "--instance", "Test1", "--location", "1000,1000");
        new WebUsers(f.Paths).SetPassword("admin", Password, DateTimeOffset.UtcNow);
        app = WebServer.Build(Options(SettingsLoader.Load(f.Paths).Settings, b => b.WebHost.UseTestServer()));
        await app.StartAsync();
        client = app.GetTestServer().CreateClient();
        client.DefaultRequestHeaders.Add(WebServer.CsrfHeader, "1");
        var login = await client.PostAsync("/api/login", Body(new { user = "admin", password = Password }));
        cookie = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(WebServer.CookieName, StringComparison.Ordinal)).Split(';')[0];
    }

    public async Task DisposeAsync()
    {
        client.Dispose();
        await app.DisposeAsync();
        f.Dispose();
    }

    private WebServerOptions Options(OsctlSettings settings, Action<WebApplicationBuilder>? configure = null) =>
        new(f.Paths, settings,
            (output, error) => new CliEnvironment(f.Runner, output, error, Downloader: f.Web, Ports: f.Ports, Databases: f.Databases),
            TimeProvider.System, Configure: configure);

    private static StringContent Body(object value) => new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = body is null ? null : Body(body) };
        request.Headers.Add("Cookie", cookie);
        return await client.SendAsync(request);
    }

    private async Task<JsonElement> JsonAsync(HttpResponseMessage res) => JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;

    /// <summary>Starts a job and waits for it to end; returns the job and its output.</summary>
    private async Task<(JsonElement Job, string Output)> RunAsync(object request)
    {
        var res = await SendAsync(HttpMethod.Post, "/api/jobs", request);
        Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);
        var id = (await JsonAsync(res)).GetProperty("id").GetString();
        for (var i = 0; i < 200; i++)
        {
            var view = await JsonAsync(await SendAsync(HttpMethod.Get, $"/api/jobs/{id}"));
            if (view.GetProperty("job").GetProperty("state").GetString() != JobRecord.Running)
                return (view.GetProperty("job"), view.GetProperty("output").GetString()!);
            await Task.Delay(50);
        }
        throw new TimeoutException($"job {id} did not end");
    }

    [Fact]
    public async Task TheCommandsComeFromTheCli()
    {
        var info = await JsonAsync(await SendAsync(HttpMethod.Get, "/api/commands"));
        var commands = info.GetProperty("commands").EnumerateArray().ToDictionary(c => c.GetProperty("path").GetString()!);
        Assert.Contains(commands["region add"].GetProperty("options").EnumerateArray(), o => o.GetProperty("name").GetString() == "--location");
        Assert.DoesNotContain("web", commands.Keys);
        Assert.DoesNotContain("web set-password", commands.Keys);
        Assert.DoesNotContain("run", commands.Keys);
        Assert.DoesNotContain("console", commands.Keys);
        Assert.True(commands["db init"].GetProperty("needsRoot").GetBoolean());
        Assert.True(commands["instance delete"].GetProperty("destructive").GetBoolean());
        Assert.False(commands["build rollback"].GetProperty("destructive").GetBoolean());
        Assert.False(commands["instance list"].GetProperty("changes").GetBoolean());
        Assert.Contains(commands["user create"].GetProperty("options").EnumerateArray(),
            o => o.GetProperty("name").GetString() == "--password" && o.GetProperty("secret").GetBoolean());
        Assert.Equal(["mariadb", "sqlite"], commands["instance add"].GetProperty("options").EnumerateArray()
            .First(o => o.GetProperty("name").GetString() == "--db").GetProperty("choices").EnumerateArray().Select(c => c.GetString()));
        Assert.Equal("The user's password", commands["backup iar-password"].GetProperty("input").GetString());
    }

    [Fact]
    public async Task AJobRunsTheCommandAndKeepsItsOutput()
    {
        var (job, output) = await RunAsync(new { args = new[] { "region", "add", "Second", "--instance", "Test1", "--location", "1001,1000" } });
        Assert.Equal(JobRecord.Succeeded, job.GetProperty("state").GetString());
        Assert.Equal(0, job.GetProperty("exit").GetInt32());
        Assert.Equal("admin", job.GetProperty("user").GetString());
        Assert.Equal("osctl region add Second --instance Test1 --location 1001,1000", job.GetProperty("commandLine").GetString());
        Assert.Equal(["instance:Test1"], job.GetProperty("targets").EnumerateArray().Select(t => t.GetString()));
        Assert.Contains("Second", output);
        Assert.Contains("Second", await f.Ok("region", "list"));

        // Kept: in the list, on disk, and readable as events.
        var id = job.GetProperty("id").GetString()!;
        var list = await JsonAsync(await SendAsync(HttpMethod.Get, "/api/jobs"));
        Assert.Equal(id, list[0].GetProperty("id").GetString());
        Assert.True(File.Exists(Path.Combine(f.Paths.Lib, "web", "jobs", id + ".log")));
        var events = await (await SendAsync(HttpMethod.Get, $"/api/jobs/{id}/events")).Content.ReadAsStringAsync();
        var last = JsonDocument.Parse(events.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)[^1]["data: ".Length..]).RootElement;
        Assert.Equal(JobRecord.Succeeded, last.GetProperty("job").GetProperty("state").GetString());
        Assert.Contains("Second", last.GetProperty("text").GetString());
    }

    [Fact]
    public async Task AFailingCommandIsAFailedJob()
    {
        var (job, output) = await RunAsync(new { args = new[] { "region", "add", "Clash", "--instance", "Test1", "--location", "1000,1000" } });
        Assert.Equal(JobRecord.Failed, job.GetProperty("state").GetString());
        Assert.Equal(CliApp.ExitError, job.GetProperty("exit").GetInt32());
        Assert.Contains("osctl: ", output);
    }

    [Theory]
    [InlineData("--root", "cannot be given from the web")]
    [InlineData("@/etc/passwd", "cannot be given from the web")]
    public async Task ArgumentsThatReachOutsideAreRefused(string arg, string message)
    {
        var res = await SendAsync(HttpMethod.Post, "/api/jobs", new { args = new[] { "instance", "show", arg } });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Contains(message, (await JsonAsync(res)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task CommandsTheWebDoesNotOfferAreRefused()
    {
        foreach (var args in new[] { new[] { "web", "users" }, ["run", "Test1"], ["console", "Test1"], ["nonsense"], [] })
        {
            var res = await SendAsync(HttpMethod.Post, "/api/jobs", new { args });
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }
        var root = await SendAsync(HttpMethod.Post, "/api/jobs", new { args = new[] { "db", "init" } });
        Assert.Contains("sudo osctl db init", (await JsonAsync(root)).GetProperty("error").GetString());
        var bad = await SendAsync(HttpMethod.Post, "/api/jobs", new { args = new[] { "region", "add" } });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Fact]
    public async Task DestructiveCommandsNeedConfirming()
    {
        var res = await SendAsync(HttpMethod.Post, "/api/jobs", new { args = new[] { "region", "remove", "Welcome", "--yes" } });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Contains("confirm", (await JsonAsync(res)).GetProperty("error").GetString());
        Assert.Contains("Welcome", await f.Ok("region", "list"));

        var (job, _) = await RunAsync(new { args = new[] { "region", "remove", "Welcome", "--yes" }, confirmed = true });
        Assert.Equal(JobRecord.Succeeded, job.GetProperty("state").GetString());
        Assert.DoesNotContain("Welcome", await f.Ok("region", "list"));
    }

    [Fact]
    public async Task SecretsAreNotKept()
    {
        var (job, _) = await RunAsync(new { args = new[] { "user", "create", "Test1", "Some One", "--password", "hunter22" } });
        Assert.Equal("osctl user create Test1 'Some One' --password '********'", job.GetProperty("commandLine").GetString());
        var id = job.GetProperty("id").GetString()!;
        Assert.DoesNotContain("hunter22", await File.ReadAllTextAsync(Path.Combine(f.Paths.Lib, "web", "jobs", id + ".json")));
        Assert.Equal(["--password=********"], WebJobs.Mask(["--password=x"]));
        Assert.Equal(["--estate-owner-password", "********"], WebJobs.Mask(["--estate-owner-password", "x"]));
    }

    [Fact]
    public void JobsOnTheSameThingClash()
    {
        Assert.True(WebJobs.Clash("instance:A", "instance:A"));
        Assert.True(WebJobs.Clash("instance:*", "instance:A"));
        Assert.False(WebJobs.Clash("instance:A", "instance:B"));
        Assert.False(WebJobs.Clash("instance:*", "build:A"));
        Assert.True(WebJobs.Clash("build:A", "build:*"));
        Assert.True(WebJobs.Clash("osctl", "osctl"));
    }

    [Theory]
    [InlineData("start Test1", "instance:Test1")]
    [InlineData("start", "instance:*")]
    [InlineData("backup create", "instance:*")]
    [InlineData("region set Welcome MaxAgents=20", "instance:Test1")]
    [InlineData("region defaults set MaxAgents=20 --global", "osctl")]
    [InlineData("build update", "build:*")]
    [InlineData("build addon add master OpenSimTide", "build:master")]
    [InlineData("grid start G", "instance:*")]
    [InlineData("config set Startup A=1 --instance Test1", "instance:Test1")]
    [InlineData("addon remove X", "osctl")]
    [InlineData("configset fetch osgrid", "osctl")]
    public void WhatAJobTouches(string command, string target)
    {
        var jobs = new WebJobs(Options(SettingsLoader.Load(f.Paths).Settings), NullLogger.Instance);
        var args = command.Split(' ');
        var parse = CliApp.Build(CliEnvironment.Console()).Parse(args);
        Assert.Equal([target], jobs.Targets(WebJobs.PathOf(parse.CommandResult), parse));
    }

    [Fact]
    public void JobsLeftRunningAreMarkedInterruptedAndOldOnesPruned()
    {
        var dir = Path.Combine(f.Paths.Lib, "web", "jobs");
        Directory.CreateDirectory(dir);
        var now = DateTimeOffset.UtcNow;
        void Write(string id, string state, DateTimeOffset started) =>
            File.WriteAllText(Path.Combine(dir, id + ".json"),
                JsonSerializer.Serialize(new JobRecord(id, "admin", "start", ["start"], [], state, started), WebServer.Json));
        Write("20000101-000000-aaaaaa", JobRecord.Succeeded, now.AddDays(-WebJobs.KeepDays - 1));
        Write("29990101-000000-bbbbbb", JobRecord.Running, now);
        File.WriteAllText(Path.Combine(dir, "29990101-000000-bbbbbb.log"), "half");

        var jobs = new WebJobs(Options(SettingsLoader.Load(f.Paths).Settings), NullLogger.Instance);
        Assert.Equal(JobRecord.Interrupted, jobs.Find("29990101-000000-bbbbbb")!.State);
        Assert.Null(jobs.Find("20000101-000000-aaaaaa"));
        Assert.Null(jobs.Find("../../etc/passwd"));
    }
}
