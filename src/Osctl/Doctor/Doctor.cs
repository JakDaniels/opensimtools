// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Text.RegularExpressions;
using Osctl.Builds;
using Osctl.Databases;
using Osctl.Ini;
using Osctl.Processes;
using Osctl.Settings;

namespace Osctl.Doctor;

public enum CheckStatus
{
    Ok,
    Warning,
    Failed,
}

/// <summary>One check's outcome. <see cref="Hint"/>: what to do about a warning or failure.</summary>
public sealed record CheckResult(string Name, CheckStatus Status, string Detail, string? Hint = null);

/// <summary>
/// <c>osctl doctor</c>: checks that the machine has what osctl and OpenSim need. Failures are things osctl
/// cannot work without; warnings are things only some features need.
/// </summary>
public sealed partial class Doctor(IProcessRunner runner, OsctlPaths paths, IDatabaseFactory? databases = null)
{
    /// <summary>tmux 3.3 added <c>server-access</c>, which the group-shared consoles use.</summary>
    public static readonly Version MinimumTmux = new(3, 3);

    public async Task<IReadOnlyList<CheckResult>> RunAsync(CancellationToken cancellationToken = default)
    {
        var results = new List<CheckResult>();
        var settings = CheckSettings(results);
        results.Add(await CheckGit(cancellationToken));
        results.Add(await CheckTmux(cancellationToken));
        var needed = NeededDotnet();
        results.Add(await CheckDotnetSdk(needed, cancellationToken));
        results.AddRange(await CheckDotnetRuntimes(needed, cancellationToken));
        results.Add(await CheckLibgdiplus(cancellationToken));
        results.Add(await CheckMariaDbClient(cancellationToken));
        results.Add(await CheckSqlite(cancellationToken));
        results.Add(await CheckSystemd(cancellationToken));
        results.Add(await CheckAccount(settings.Account, cancellationToken));
        if (databases is not null)
            results.Add(await CheckDatabase(settings.Database, cancellationToken));
        return results;
    }

    private OsctlSettings CheckSettings(List<CheckResult> results)
    {
        SettingsLoadResult loaded;
        try
        {
            loaded = SettingsLoader.Load(paths);
        }
        catch (Exception e) when (e is IniParseException or SettingsException or IOException or UnauthorizedAccessException)
        {
            results.Add(new("settings", CheckStatus.Failed, e.Message, $"Fix {paths.SettingsFile}"));
            return OsctlSettings.Default;
        }

        if (!loaded.SettingsFileFound)
            results.Add(new("settings", CheckStatus.Warning, $"{paths.SettingsFile} not found; defaults in use",
                "The osctl package installs it; for a development root, create it or leave the defaults"));
        else if (loaded.Warnings.Count > 0)
            results.Add(new("settings", CheckStatus.Warning, string.Join("; ", loaded.Warnings)));
        else
            results.Add(new("settings", CheckStatus.Ok, paths.SettingsFile));
        return loaded.Settings;
    }

    private async Task<CheckResult> CheckGit(CancellationToken ct)
    {
        var r = await runner.RunAsync("git", ["--version"], cancellationToken: ct);
        return r.Succeeded
            ? new("git", CheckStatus.Ok, FirstLine(r.StandardOutput))
            : new("git", CheckStatus.Failed, "git not found", "sudo apt install git");
    }

    private async Task<CheckResult> CheckTmux(CancellationToken ct)
    {
        var r = await runner.RunAsync("tmux", ["-V"], cancellationToken: ct);
        if (!r.Succeeded)
            return new("tmux", CheckStatus.Failed, "tmux not found", "sudo apt install tmux");
        var version = ParseVersion(r.StandardOutput);
        if (version is null)
            return new("tmux", CheckStatus.Warning, $"could not read the version from '{FirstLine(r.StandardOutput)}'");
        return version >= MinimumTmux
            ? new("tmux", CheckStatus.Ok, FirstLine(r.StandardOutput))
            : new("tmux", CheckStatus.Failed, $"{FirstLine(r.StandardOutput)} is too old; {MinimumTmux} or later is needed");
    }

    /// <summary>
    /// The .NET major versions this machine's builds need: each build's current release (what it was built for),
    /// or what its definition asks for, or OpenSim's default. Just the default when there are no builds yet.
    /// </summary>
    public SortedSet<int> NeededDotnet()
    {
        var store = new BuildStore(paths);
        var needed = new SortedSet<int>();
        foreach (var name in store.Names())
        {
            int? major = null;
            if (store.Current(name) is { } release)
                major = Dotnet.Read(Path.Combine(store.ReleaseDir(name, release), "bin")) is { Major: > 0 } f ? f.Major : null;
            if (major is null)
            {
                try { major = store.Load(name).Dotnet; }
                catch (OsctlException) { }
            }
            needed.Add(major ?? Dotnet.DefaultMajor);
        }
        if (needed.Count == 0)
            needed.Add(Dotnet.DefaultMajor);
        return needed;
    }

    private static string Majors(IEnumerable<int> majors) => string.Join(" and ", majors.Select(m => $".NET {m}"));

    private async Task<CheckResult> CheckDotnetSdk(SortedSet<int> needed, CancellationToken ct)
    {
        // An SDK builds for its own .NET and every earlier one, so the newest needed decides.
        var newest = needed.Max;
        var sdks = await Dotnet.SdksAsync(runner, ct);
        if (sdks is null)
            return new(".NET SDK", CheckStatus.Failed, "dotnet not found", $"sudo apt install dotnet-sdk-{newest}.0");
        var usable = sdks.Where(v => Dotnet.MajorOf(v) >= newest).ToList();
        return usable.Count > 0
            ? new(".NET SDK", CheckStatus.Ok, string.Join(", ", usable))
            : new(".NET SDK", CheckStatus.Failed,
                $"no .NET SDK {newest} or later (needed to build for {Majors(needed)}; installed: {(sdks.Count == 0 ? "none" : string.Join(", ", sdks))})",
                $"sudo apt install dotnet-sdk-{newest}.0");
    }

    private async Task<IEnumerable<CheckResult>> CheckDotnetRuntimes(SortedSet<int> needed, CancellationToken ct)
    {
        var runtimes = await Dotnet.RuntimesAsync(runner, ct);
        return needed.Select(major =>
        {
            var name = $".NET {major} runtime";
            if (runtimes is null)
                return new CheckResult(name, CheckStatus.Failed, "dotnet not found", $"sudo apt install dotnet-runtime-{major}.0");
            var versions = runtimes.Where(v => Dotnet.MajorOf(v) == major).ToList();
            return versions.Count > 0
                ? new CheckResult(name, CheckStatus.Ok, string.Join(", ", versions))
                : new CheckResult(name, CheckStatus.Failed, $"{Dotnet.RuntimeName} {major}.x not installed (OpenSim builds here run on it)",
                    $"sudo apt install dotnet-runtime-{major}.0");
        }).ToList();
    }

    private async Task<CheckResult> CheckLibgdiplus(CancellationToken ct)
    {
        var r = await runner.RunAsync("ldconfig", ["-p"], cancellationToken: ct);
        if (!r.Succeeded)
            return new("libgdiplus", CheckStatus.Warning, "could not run ldconfig -p to look for it");
        return r.StandardOutput.Contains("libgdiplus.so", StringComparison.Ordinal)
            ? new("libgdiplus", CheckStatus.Ok, "installed")
            : new("libgdiplus", CheckStatus.Warning, "not installed; OpenSim needs it for map tiles and textures",
                "sudo apt install libgdiplus");
    }

    private async Task<CheckResult> CheckMariaDbClient(CancellationToken ct)
    {
        var r = await runner.RunAsync("mariadb", ["--version"], cancellationToken: ct);
        if (r.NotFound)
            r = await runner.RunAsync("mysql", ["--version"], cancellationToken: ct);
        return r.Succeeded
            ? new("MariaDB client", CheckStatus.Ok, FirstLine(r.StandardOutput))
            : new("MariaDB client", CheckStatus.Warning, "not found; needed only for MariaDB instances",
                "sudo apt install mariadb-client (and mariadb-server for a local database)");
    }

    private async Task<CheckResult> CheckSqlite(CancellationToken ct)
    {
        var r = await runner.RunAsync("sqlite3", ["--version"], cancellationToken: ct);
        return r.Succeeded
            ? new("sqlite3", CheckStatus.Ok, FirstLine(r.StandardOutput))
            : new("sqlite3", CheckStatus.Warning, "not found; 'osctl backup' needs it for SQLite instances", "sudo apt install sqlite3");
    }

    private async Task<CheckResult> CheckSystemd(CancellationToken ct)
    {
        var r = await runner.RunAsync("systemctl", ["--version"], cancellationToken: ct);
        return r.Succeeded
            ? new("systemd", CheckStatus.Ok, FirstLine(r.StandardOutput))
            : new("systemd", CheckStatus.Warning, "systemctl not found; instances can only run in the foreground");
    }

    private async Task<CheckResult> CheckAccount(AccountSettings account, CancellationToken ct)
    {
        const string name = "account";
        var user = await runner.RunAsync("getent", ["passwd", account.User], cancellationToken: ct);
        if (!user.Succeeded)
            return new(name, CheckStatus.Warning, $"user '{account.User}' does not exist",
                "The osctl package creates it");

        var groups = await runner.RunAsync("id", ["-nG"], cancellationToken: ct);
        var mine = groups.Succeeded
            ? groups.StandardOutput.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];
        if (Environment.UserName == "root" || Environment.UserName == account.User || mine.Contains(account.Group))
            return new(name, CheckStatus.Ok, $"user '{account.User}' exists; you can manage instances");
        return new(name, CheckStatus.Warning, $"you are not in group '{account.Group}'",
            $"sudo usermod -aG {account.Group} {Environment.UserName} (then log in again)");
    }

    private async Task<CheckResult> CheckDatabase(DatabaseSettings db, CancellationToken ct)
    {
        const string name = "database";
        if (string.IsNullOrEmpty(db.AdminPassword))
            return new(name, CheckStatus.Warning, "not set up (no admin password in secrets.ini); needed only for MariaDB instances",
                "sudo osctl db init");
        try
        {
            var (version, packet) = await databases!.Admin(db).ProbeAsync(ct);
            return packet < DatabaseLimits.RecommendedMaxAllowedPacket
                ? new(name, CheckStatus.Warning, $"{version} at {db.Host}:{db.Port}; max_allowed_packet is only {packet / (1024 * 1024)} MB",
                    "Set max_allowed_packet = 128M under [mysqld] and restart MariaDB")
                : new(name, CheckStatus.Ok, $"{version} at {db.Host}:{db.Port} as {db.AdminUser}");
        }
        catch (OsctlException e)
        {
            return new(name, CheckStatus.Warning, e.Message, "sudo osctl db init");
        }
    }

    /// <summary>The first dotted version number in a text ("tmux 3.3a" → 3.3, "tmux next-3.4" → 3.4).</summary>
    public static Version? ParseVersion(string text)
    {
        var match = VersionPattern().Match(text);
        return match.Success && Version.TryParse(match.Value, out var version) ? version : null;
    }

    private static string FirstLine(string text) => Lines(text).FirstOrDefault() ?? "";

    private static IEnumerable<string> Lines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    [GeneratedRegex(@"\d+(\.\d+)+")]
    private static partial Regex VersionPattern();
}
