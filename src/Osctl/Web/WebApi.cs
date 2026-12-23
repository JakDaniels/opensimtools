// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Osctl.Web;

/// <summary>
/// The web interface's read API. Each route runs one osctl command with --json and returns its output unchanged,
/// so the API has the same shapes as the CLI (PLAN.md: "Same code as the CLI"). Names from the URL are checked
/// before they become arguments, so none can be taken for an option.
/// </summary>
internal static class WebApi
{
    public static void Map(RouteGroupBuilder api)
    {
        Read(api, "/status", _ => ["status"]);
        Read(api, "/doctor", _ => ["doctor"]);
        Read(api, "/instances", _ => ["instance", "list"]);
        Read(api, "/instances/{name}", r => ["instance", "show", Name(r, "name")]);
        Read(api, "/regions", _ => ["region", "list"]);
        Read(api, "/regions/{name}", r => ["region", "get", Name(r, "name"), .. Instance(r)]);
        Read(api, "/region-defaults", r => ["region", "defaults", "get", .. Instance(r) is { Length: > 0 } i ? i : ["--global"]]);
        Read(api, "/grids", _ => ["grid", "list"]);
        Read(api, "/builds", _ => ["build", "list"]);
        Read(api, "/builds/{name}", r => ["build", "show", Name(r, "name")]);
        Read(api, "/addons", _ => ["addon", "list"]);
        Read(api, "/addons/{name}", r => ["addon", "show", Name(r, "name")]);
        Read(api, "/configsets", _ => ["configset", "list"]);
        Read(api, "/configsets/{name}", r => ["configset", "show", Name(r, "name")]);
        Read(api, "/backups", r => ["backup", "list", .. r.Query["instance"].FirstOrDefault() is { Length: > 0 } i ? [Check(i)] : Array.Empty<string>()]);
        Read(api, "/schedules", _ => ["schedule", "list"]);
        Read(api, "/visitors", r => ["visitors", .. Since(r)]);
        Read(api, "/config/{name}", r => ["config", "show", Name(r, "name"), .. r.Query["regions"] == "1" ? ["--regions"] : Array.Empty<string>()]);
        Read(api, "/config/{name}/diff", r => ["config", "diff", Name(r, "name")]);
        Read(api, "/config/{name}/describe", r => ["config", "describe", Name(r, "name"),
            .. r.Query["section"].FirstOrDefault() is { Length: > 0 } section && r.Query["key"].FirstOrDefault() is { Length: > 0 } key
                ? [Check(section), Check(key)] : Array.Empty<string>(),
            .. r.Query["regions"] == "1" ? ["--regions"] : Array.Empty<string>()]);

        api.MapGet("/logs/{name}", (HttpRequest r, WebServerOptions options) => Guard(() =>
        {
            var name = Name(r, "name");
            var kind = r.Query["file"].FirstOrDefault() ?? "opensim";
            var logs = new LogFiles(WebServer.Instances(options));
            var lines = int.TryParse(r.Query["lines"], out var n) ? n : 200;
            return r.Query["q"].FirstOrDefault() is { Length: > 0 } q
                ? Results.Json(logs.Search(name, kind, q, lines), WebServer.Json)
                : Results.Json(logs.Tail(name, kind, lines), WebServer.Json);
        }));

        // Live follow: server-sent events with what is added to the log after 'from' (a byte position from a tail).
        api.MapGet("/logs/{name}/follow", async (HttpContext context, WebServerOptions options) =>
        {
            var r = context.Request;
            string file;
            try
            {
                file = new LogFiles(WebServer.Instances(options)).Path(Name(r, "name"), r.Query["file"].FirstOrDefault() ?? "opensim");
            }
            catch (Exception e) when (e is OsctlException or BadName)
            {
                context.Response.StatusCode = e is BadName ? StatusCodes.Status400BadRequest : StatusCodes.Status404NotFound;
                await context.Response.WriteAsJsonAsync(new { error = e.Message }, WebServer.Json);
                return;
            }
            var position = long.TryParse(r.Query["from"], out var from) ? from : 0;
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Accel-Buffering"] = "no";
            var ct = context.RequestAborted;
            var quiet = 0;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    (var text, position) = LogFiles.ReadFrom(file, position);
                    if (text.Length > 0 || ++quiet >= 30)
                    {
                        quiet = 0;
                        var data = JsonSerializer.Serialize(new { text, position }, WebServer.Json);
                        await context.Response.WriteAsync($"data: {data}\n\n", ct);
                        await context.Response.Body.FlushAsync(ct);
                    }
                    await Task.Delay(500, ct);
                }
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    internal sealed record JobRequest(string[]? Args, string? Input, bool Confirmed, string[][]? Steps = null, string? Title = null)
    {
        public IReadOnlyList<IReadOnlyList<string>> All => Steps is { Length: > 0 } ? Steps : [Args ?? []];
    }

    /// <summary>Jobs (#14): run any command the web offers, follow its output, look at earlier ones.</summary>
    public static void MapJobs(RouteGroupBuilder api)
    {
        api.MapGet("/commands", (WebServerOptions options) => Results.Json(new
        {
            commands = WebCommandCatalog.All(options.Settings),
            supervisor = options.Settings.Supervisor.Mode.ToString().ToLowerInvariant(),
            root = Environment.IsPrivilegedProcess,
        }, WebServer.Json));

        api.MapGet("/jobs", (WebJobs jobs) => Results.Json(jobs.List().Select(View), WebServer.Json));

        api.MapGet("/jobs/{id}", async (string id, WebJobs jobs, HttpContext context) =>
            await jobs.ReadAsync(id, 0, TimeSpan.Zero, context.RequestAborted) is { } read
                ? Results.Json(new { job = View(read.Record), output = read.Text, next = read.Next }, WebServer.Json)
                : Results.Json(new { error = $"There is no job '{id}'" }, WebServer.Json, statusCode: StatusCodes.Status404NotFound));

        // Live output: server-sent events, each {text, next, job}; the last one has the job ended.
        api.MapGet("/jobs/{id}/events", async (string id, HttpContext context, WebJobs jobs) =>
        {
            var position = long.TryParse(context.Request.Query["from"], out var from) ? from : 0;
            var ct = context.RequestAborted;
            if (jobs.Find(id) is null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                await context.Response.WriteAsJsonAsync(new { error = $"There is no job '{id}'" }, WebServer.Json);
                return;
            }
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Accel-Buffering"] = "no";
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    if (await jobs.ReadAsync(id, position, TimeSpan.FromSeconds(15), ct) is not { } read)
                        return;
                    position = read.Next;
                    var data = JsonSerializer.Serialize(new { text = read.Text, next = read.Next, job = View(read.Record) }, WebServer.Json);
                    await context.Response.WriteAsync($"data: {data}\n\n", ct);
                    await context.Response.Body.FlushAsync(ct);
                    if (read.Record.State != JobRecord.Running)
                        return;
                }
            }
            catch (OperationCanceledException)
            {
            }
        });

        api.MapPost("/jobs", async (HttpContext context, WebJobs jobs) =>
        {
            JobRequest? request;
            try
            {
                request = await context.Request.ReadFromJsonAsync<JobRequest>(WebServer.Json);
            }
            catch (JsonException)
            {
                return Results.Json(new { error = "Expected JSON: {\"args\": [...], \"confirmed\": …}" }, WebServer.Json, statusCode: StatusCodes.Status400BadRequest);
            }
            try
            {
                if (request?.Title is { Length: > 200 })
                    return Results.Json(new { error = "The title is too long" }, WebServer.Json, statusCode: StatusCodes.Status400BadRequest);
                var record = jobs.Start(context.User.Identity?.Name ?? "?", request?.All ?? [[]], request?.Input, request?.Confirmed == true, request?.Title);
                return Results.Json(View(record), WebServer.Json, statusCode: StatusCodes.Status202Accepted);
            }
            catch (JobRefused e)
            {
                return Results.Json(new { error = e.Message }, WebServer.Json,
                    statusCode: e.Busy ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest);
            }
        });

        // A wizard's steps checked before anything runs: each step's command, what it touches, or its error.
        api.MapPost("/jobs/check", async (HttpContext context, WebJobs jobs) =>
        {
            JobRequest? request;
            try
            {
                request = await context.Request.ReadFromJsonAsync<JobRequest>(WebServer.Json);
            }
            catch (JsonException)
            {
                return Results.Json(new { error = "Expected JSON: {\"steps\": [[...], ...]}" }, WebServer.Json, statusCode: StatusCodes.Status400BadRequest);
            }
            var steps = jobs.Check(request?.All ?? [[]], request?.Confirmed == true);
            return Results.Json(new { ok = steps.All(x => x.Error is null), steps }, WebServer.Json);
        });

        // What an add-on's example file sets (#15): for the add-on wizard, from the instance's build.
        api.MapGet("/addon-settings/{name}", (HttpRequest r, WebServerOptions options) => Guard(() =>
            Results.Json(AddonSettings.Read(options.Paths, Name(r, "name"), Check(r.Query["instance"].FirstOrDefault() ?? "")), WebServer.Json)));

        // A git repository's branches and default branch (#15: the build and add-on wizards check a repository first).
        api.MapGet("/git/refs", async (HttpRequest r, WebServerOptions options, HttpContext context) =>
        {
            var repo = r.Query["repo"].FirstOrDefault() ?? "";
            try
            {
                return Results.Json(await GitRefs.ListAsync(options.Environment(TextWriter.Null, TextWriter.Null).Runner, repo, context.RequestAborted), WebServer.Json);
            }
            catch (OsctlException e)
            {
                return Results.Json(new { error = e.Message }, WebServer.Json, statusCode: StatusCodes.Status400BadRequest);
            }
        });

        api.MapPost("/jobs/{id}/cancel", (string id, WebJobs jobs) => jobs.Cancel(id)
            ? Results.NoContent()
            : Results.Json(new { error = $"Job '{id}' is not running" }, WebServer.Json, statusCode: StatusCodes.Status409Conflict));
    }

    private static object View(JobRecord r) => new
    {
        r.Id, r.User, r.Command, r.Args, r.CommandLine, r.Targets, r.State, r.Started, r.Ended, r.Exit, r.Title, r.Steps,
    };

    private static string[] Since(HttpRequest r) =>
        r.Query["since"].FirstOrDefault() is { Length: > 0 and <= 40 } since && !since.StartsWith('-') ? ["--since", since] : [];

    private static string[] Instance(HttpRequest r) =>
        r.Query["instance"].FirstOrDefault() is { Length: > 0 } i ? ["--instance", Check(i)] : [];

    private static string Name(HttpRequest r, string key) => Check(r.RouteValues[key]?.ToString() ?? "");

    /// <summary>
    /// Names as osctl allows them (instances, builds, regions: no leading '-' or '@', no '/'), so a URL cannot add an
    /// option or a response file.
    /// </summary>
    private static string Check(string name) =>
        name.Length is > 0 and <= 128 && !name.StartsWith('-') && !name.StartsWith('@') && !name.Contains('/') && !name.Any(char.IsControl)
            ? name
            : throw new BadName(name);

    private sealed class BadName(string name) : Exception($"'{name}' is not a valid name");

    private static void Read(RouteGroupBuilder api, string pattern, Func<HttpRequest, string[]> args) =>
        api.MapGet(pattern, async (HttpContext context, WebServerOptions options) =>
        {
            string[] argv;
            try
            {
                argv = args(context.Request);
            }
            catch (BadName e)
            {
                return Results.Json(new { error = e.Message }, WebServer.Json, statusCode: StatusCodes.Status400BadRequest);
            }
            var (exit, output, error) = await WebServer.RunAsync(options, [.. argv, "--json"], context.RequestAborted);
            // A command that finds problems (doctor, config diff) exits 1 and still prints its JSON.
            if (output.Length > 0 && IsJson(output))
                return Results.Text(output, "application/json; charset=utf-8");
            var message = error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(l => l.StartsWith("osctl: ", StringComparison.Ordinal) ? l[7..] : l)
                .FirstOrDefault() ?? $"osctl {string.Join(' ', argv)} failed (exit {exit})";
            var notFound = message.StartsWith("There is no", StringComparison.Ordinal) || message.Contains("does not exist", StringComparison.Ordinal);
            return Results.Json(new { error = message }, WebServer.Json,
                statusCode: notFound ? StatusCodes.Status404NotFound : StatusCodes.Status400BadRequest);
        });

    private static IResult Guard(Func<IResult> read)
    {
        try
        {
            return read();
        }
        catch (Exception e) when (e is OsctlException or BadName)
        {
            var notFound = e.Message.StartsWith("There is no", StringComparison.Ordinal);
            return Results.Json(new { error = e.Message }, WebServer.Json,
                statusCode: notFound ? StatusCodes.Status404NotFound : StatusCodes.Status400BadRequest);
        }
    }

    private static bool IsJson(string text)
    {
        try
        {
            using var _ = JsonDocument.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
