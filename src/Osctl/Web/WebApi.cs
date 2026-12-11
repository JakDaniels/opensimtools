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

    private static string[] Since(HttpRequest r) =>
        r.Query["since"].FirstOrDefault() is { Length: > 0 and <= 40 } since && !since.StartsWith('-') ? ["--since", since] : [];

    private static string[] Instance(HttpRequest r) =>
        r.Query["instance"].FirstOrDefault() is { Length: > 0 } i ? ["--instance", Check(i)] : [];

    private static string Name(HttpRequest r, string key) => Check(r.RouteValues[key]?.ToString() ?? "");

    /// <summary>Names as osctl allows them (instances, builds, regions: no leading '-', no '/'), so a URL cannot add an option.</summary>
    private static string Check(string name) =>
        name.Length is > 0 and <= 128 && !name.StartsWith('-') && !name.Contains('/') && !name.Any(char.IsControl)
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
