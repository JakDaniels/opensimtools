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
    [InlineData("region set New MaxAgents=20", "region:New")]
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

// Wizards (#15): jobs of several steps, the add-on settings they offer, repositories they look at.
public sealed class WebWizardTests : IAsyncLifetime
{
    private readonly InstanceFixture f = new();
    private WebJobs jobs = null!;

    public async Task InitializeAsync()
    {
        Osctl.Ini.IniFileEditor.SetValue(f.Paths.SecretsFile, "Database", "Password", "dbpass");
        await f.Ok("instance", "add", "Test1", "--db", "sqlite", "--estate-owner", "Test User");
        await f.Ok("region", "add", "Welcome", "--instance", "Test1", "--location", "1000,1000");
        jobs = new WebJobs(new WebServerOptions(f.Paths, SettingsLoader.Load(f.Paths).Settings,
            (output, error) => new CliEnvironment(f.Runner, output, error, Downloader: f.Web, Ports: f.Ports, Databases: f.Databases),
            TimeProvider.System), NullLogger.Instance);
    }

    public Task DisposeAsync()
    {
        f.Dispose();
        return Task.CompletedTask;
    }

    private async Task<(JobRecord Record, string Output)> WaitAsync(JobRecord started)
    {
        // Read on from where the last read ended: from 0 each time, a read returns at once once there is output,
        // and the tries ran out in milliseconds while a step was still running.
        var output = new System.Text.StringBuilder();
        long from = 0;
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            var read = await jobs.ReadAsync(started.Id, from, TimeSpan.FromMilliseconds(200), CancellationToken.None);
            output.Append(read!.Value.Text);
            from = read.Value.Next;
            if (read.Value.Record.State != JobRecord.Running)
                return (read.Value.Record, output.ToString());
        }
        throw new TimeoutException();
    }

    [Fact]
    public async Task StepsRunInOrder()
    {
        var job = jobs.Start("admin", [
            ["region", "add", "Two", "--instance", "Test1", "--location", "1001,1000"],
            ["region", "set", "Two", "MaxAgents=20", "--instance", "Test1"],
        ], null, false, "Two regions");
        Assert.Equal("wizard", job.Command);
        Assert.Equal(["instance:Test1"], job.Targets);
        var (record, output) = await WaitAsync(job);
        Assert.Equal(JobRecord.Succeeded, record.State);
        Assert.Equal("Two regions", record.Title);
        Assert.All(record.Steps!, s => Assert.Equal(JobRecord.Succeeded, s.State));
        Assert.Contains("==> Step 2 of 2: osctl region set Two MaxAgents=20 --instance Test1", output);
        Assert.Contains("All 2 steps done", output);
        Assert.Contains("MaxAgents", await f.Ok("region", "get", "Two", "--own"));
    }

    [Fact]
    public async Task AFailedStepStopsTheRestAndSaysWhatWasDone()
    {
        var job = jobs.Start("admin", [
            ["region", "add", "Two", "--instance", "Test1", "--location", "1001,1000"],
            ["region", "add", "Clash", "--instance", "Test1", "--location", "1000,1000"],
            ["region", "add", "Three", "--instance", "Test1", "--location", "1002,1000"],
        ], null, false, null);
        var (record, output) = await WaitAsync(job);
        Assert.Equal(JobRecord.Failed, record.State);
        Assert.Equal([JobRecord.Succeeded, JobRecord.Failed, JobStep.Skipped], record.Steps!.Select(s => s.State));
        Assert.Contains("Stopped at step 2 of 3", output);
        Assert.Contains("Done: osctl region add Two", output);
        Assert.Contains("Not done: osctl region add Clash", output);
        Assert.DoesNotContain("Three", await f.Ok("region", "list"));
    }

    [Fact]
    public void EveryStepIsCheckedBeforeAnyRuns()
    {
        var refused = Assert.Throws<JobRefused>(() => jobs.Start("admin", [
            ["region", "add", "Two", "--instance", "Test1", "--location", "1001,1000"],
            ["db", "init"],
        ], null, false, null));
        Assert.StartsWith("Step 2: ", refused.Message);
        Assert.Empty(jobs.List());
        var check = jobs.Check([["instance", "show", "Test1"], ["region", "remove", "Welcome", "--yes"]], confirmed: false);
        Assert.Null(check[0].Error);
        Assert.Contains("confirm", check[1].Error);
        Assert.Null(jobs.Check([["region", "remove", "Welcome", "--yes"]], confirmed: true)[0].Error);
    }

    [Fact]
    public void AnAddonsSettingsComeFromItsExampleAndTheCatalog()
    {
        // The fixture's build has no add-ons: os-webrtc-sas is not in it, and only the catalog's required settings show.
        var view = AddonSettings.Read(f.Paths, "os-webrtc-sas", "Test1");
        Assert.False(view.InBuild);
        Assert.Contains(view.Sections, s => s.Name == "SasWebRtcVoice" && s.Settings.Any(x => x.Key == "APIKey" && x.Required));
        Assert.Contains(view.Sections, s => s.Name == "Startup" && s.Settings.Any(x => x.Key == "StunServers"));
        Assert.Contains(view.Sections, s => s.PerRegion && s.Settings.Any(x => x.Key == "SasEngine"));
        Assert.Equal(["Welcome"], view.Regions);
        Assert.Throws<OsctlException>(() => AddonSettings.Read(f.Paths, "Nope", "Test1"));
    }

    [Fact]
    public void ExampleFilesGiveHelpAndChoices()
    {
        var sections = AddonSettings.Scan([
            "; A heading comment", "", "[Tide]",
            "\t;# {TideEnabled} {} {Enable the tide?} {true false} false",
            "\t;; more words", "\tTideEnabled = True",
            "    ; How often", "    Rate = \"50\"", "    no equals here",
        ]);
        var tide = Assert.Single(sections);
        Assert.Equal("Tide", tide.Name);
        Assert.Equal(("TideEnabled", "True", "Enable the tide? more words"), (tide.Settings[0].Key, tide.Settings[0].Example, tide.Settings[0].Help));
        Assert.Equal(["true", "false"], tide.Settings[0].Choices);
        Assert.Equal(("Rate", "50", "How often"), (tide.Settings[1].Key, tide.Settings[1].Example, tide.Settings[1].Help));
    }

    [Fact]
    public async Task RepositoriesAreLookedAtWithLsRemote()
    {
        var parsed = GitRefs.Parse("r", "ref: refs/heads/main\tHEAD\nabc\tHEAD\nabc\trefs/heads/main\ndef\trefs/heads/dev\n111\trefs/tags/v1\n111\trefs/tags/v1^{}\n");
        Assert.Equal("main", parsed.DefaultBranch);
        Assert.Equal(["main", "dev"], parsed.Branches);
        Assert.Equal(["v1"], parsed.Tags);
        foreach (var bad in new[] { "--upload-pack=x", "file:///etc", "../x", "relative/path", "" })
            await Assert.ThrowsAsync<OsctlException>(() => GitRefs.ListAsync(f.Runner, bad, CancellationToken.None));
    }
}
