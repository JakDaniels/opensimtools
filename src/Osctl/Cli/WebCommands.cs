// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.CommandLine;
using System.Text.Json;
using Osctl.Web;

namespace Osctl.Cli;

/// <summary><c>osctl web …</c>: the web interface (PLAN.md "Web UI, add-on catalog and stats").</summary>
internal static class WebCommands
{
    public static Command Create(CliEnvironment env, GlobalOptions globals)
    {
        var listen = new Option<string?>("--listen") { Description = "The address to listen on (default: [Web] Listen in osctl.ini, 127.0.0.1)" };
        var port = new Option<int?>("--port") { Description = "The port (default: [Web] Port in osctl.ini, 8180)" };
        var command = new Command("web", "Run the web interface (osctl-web.service runs this); set a password first with 'osctl web set-password'")
        {
            listen, port,
        };
        CliApp.SetAction(command, env, async (parse, ct) =>
        {
            var paths = globals.Paths(parse);
            var settings = globals.Settings(parse);
            if (parse.GetValue(listen) is { } address && address != "localhost" && !System.Net.IPAddress.TryParse(address, out _))
                throw new OsctlException($"--listen {address}: expected an IP address (or localhost)");
            var options = new WebServerOptions(paths, settings,
                (output, error) => env with { Out = output, Error = error, Input = TextReader.Null },
                env.Clock, parse.GetValue(listen), parse.GetValue(port));
            await using var app = WebServer.Build(options);
            var users = new WebUsers(paths);
            if (users.All().Count == 0)
                await env.Error.WriteLineAsync($"osctl: warning: nobody can log in yet: set a password with 'sudo osctl web set-password' ({users.File})");
            await env.Out.WriteLineAsync(
                $"osctl web {WebServer.Version} on http://{options.Listen ?? settings.Web.Listen}:{options.Port ?? settings.Web.Port}/ (Ctrl-c stops)");
            await app.StartAsync(ct);
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
            }
            await app.StopAsync(CancellationToken.None);
            return 0;
        });
        command.Add(SetPassword(env, globals));
        command.Add(Users(env, globals));
        command.Add(RemoveUser(env, globals));
        return command;
    }

    private static Option<string> UserOption() => new("--user")
    {
        Description = $"The user (default: {WebUsers.DefaultUser})",
        DefaultValueFactory = _ => WebUsers.DefaultUser,
    };

    private static Command SetPassword(CliEnvironment env, GlobalOptions globals)
    {
        var user = UserOption();
        var command = new Command("set-password",
            "Set a web interface user's password (making the user if new); their sessions elsewhere end") { user };
        CliApp.SetAction(command, env, async (parse, _) =>
        {
            var users = new WebUsers(globals.Paths(parse));
            var name = parse.GetRequiredValue(user);
            WebUsers.CheckName(name);
            var password = env.ReadSecret($"New password for {name}: ");
            var again = env.ReadSecret("Again: ");
            if (password != again)
                throw new OsctlException("The passwords differ; nothing changed");
            if (globals.IsDryRun(parse))
            {
                await env.Out.WriteLineAsync($"would set the password of '{name}' in {users.File}");
                return 0;
            }
            var isNew = users.Find(name) is null;
            users.SetPassword(name, password, env.Clock.GetUtcNow());
            await env.Out.WriteLineAsync(isNew
                ? $"User '{name}' can now log in to the web interface ({users.File})."
                : $"Password of '{name}' changed; their other sessions have ended.");
            return 0;
        });
        return command;
    }

    private static Command Users(CliEnvironment env, GlobalOptions globals)
    {
        var json = new Option<bool>("--json") { Description = "Print the users as JSON" };
        var command = new Command("users", "List the web interface's users") { json };
        CliApp.SetAction(command, env, async (parse, _) =>
        {
            var users = new WebUsers(globals.Paths(parse)).All().Select(u => new { u.Name, u.Changed }).ToList();
            if (parse.GetValue(json))
                await env.Out.WriteLineAsync(JsonSerializer.Serialize(users, CliApp.Json));
            else if (users.Count == 0)
                await env.Out.WriteLineAsync("No users yet: 'sudo osctl web set-password' makes the admin user.");
            else
                Table.Write(env.Out, ["USER", "PASSWORD CHANGED"],
                    users.Select(u => (IReadOnlyList<string>)[u.Name, u.Changed?.ToString("yyyy-MM-dd HH:mm") ?? "-"]));
            return 0;
        });
        return command;
    }

    private static Command RemoveUser(CliEnvironment env, GlobalOptions globals)
    {
        var name = new Argument<string>("user") { Description = "The user" };
        var command = new Command("remove-user", "Remove a web interface user; their sessions end") { name };
        CliApp.SetAction(command, env, async (parse, _) =>
        {
            var users = new WebUsers(globals.Paths(parse));
            var who = parse.GetRequiredValue(name);
            if (users.Find(who) is null)
                throw new OsctlException($"There is no web user '{who}'");
            if (globals.IsDryRun(parse))
            {
                await env.Out.WriteLineAsync($"would remove '{who}' from {users.File}");
                return 0;
            }
            users.Remove(who);
            await env.Out.WriteLineAsync($"User '{who}' removed; their sessions have ended.");
            return 0;
        });
        return command;
    }
}
