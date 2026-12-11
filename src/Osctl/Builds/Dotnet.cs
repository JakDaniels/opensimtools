// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.Json;
using Osctl.Processes;

namespace Osctl.Builds;

/// <summary>The .NET a release was built for, from <c>bin/OpenSim.runtimeconfig.json</c>.</summary>
public sealed record DotnetFramework(string Tfm, string Name, string Version)
{
    /// <summary>The runtime's major version: 8 for net8.0.</summary>
    public int Major => int.TryParse(Version.Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var m) ? m : 0;
}

/// <summary>
/// Which .NET OpenSim needs (PLAN.md "Builds", ".NET versions"). OpenSim master builds for .NET 8 with
/// <c>runprebuild.sh</c> and for .NET 10 with <c>runprebuildnet10.sh</c> (since 2026-12-07); add-ons follow it,
/// as prebuild's <c>/targetframework</c> overrides every project's own. A release runs on the runtime its
/// runtimeconfig names, rolling forward only within that major version.
/// </summary>
public static class Dotnet
{
    /// <summary>OpenSim's default while upstream builds for .NET 8 unless told otherwise.</summary>
    public const int DefaultMajor = 8;

    public const string RuntimeName = "Microsoft.NETCore.App";

    /// <summary>The prebuild script for a .NET major version, when it is not OpenSim's default one.</summary>
    public static string PrebuildScript(int major) => $"runprebuildnet{major}.sh";

    /// <summary>The framework of the OpenSim (or Robust) in a bin/ directory, or null if it cannot be read.</summary>
    public static DotnetFramework? Read(string bin, string app = "OpenSim")
    {
        var path = Path.Combine(bin, app + ".runtimeconfig.json");
        if (!File.Exists(path))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var options = doc.RootElement.GetProperty("runtimeOptions");
            var tfm = options.TryGetProperty("tfm", out var t) ? t.GetString() ?? "" : "";
            // Usually "framework"; some apps list several under "frameworks".
            var framework = options.TryGetProperty("framework", out var f) ? f
                : options.TryGetProperty("frameworks", out var fs) && fs.GetArrayLength() > 0 ? fs[0] : default;
            if (framework.ValueKind != JsonValueKind.Object)
                return null;
            return new DotnetFramework(tfm, framework.GetProperty("name").GetString() ?? "", framework.GetProperty("version").GetString() ?? "");
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    /// <summary>The installed versions of the .NET runtime (Microsoft.NETCore.App), or null if dotnet is not there.</summary>
    public static async Task<IReadOnlyList<string>?> RuntimesAsync(IProcessRunner runner, CancellationToken ct)
    {
        var r = await runner.RunAsync("dotnet", ["--list-runtimes"], cancellationToken: ct);
        if (!r.Succeeded)
            return null;
        return [.. Lines(r.StandardOutput)
            .Select(l => l.Split(' '))
            .Where(p => p.Length >= 2 && p[0] == RuntimeName)
            .Select(p => p[1])];
    }

    /// <summary>The installed .NET SDK versions, or null if dotnet is not there.</summary>
    public static async Task<IReadOnlyList<string>?> SdksAsync(IProcessRunner runner, CancellationToken ct)
    {
        var r = await runner.RunAsync("dotnet", ["--list-sdks"], cancellationToken: ct);
        return r.Succeeded ? [.. Lines(r.StandardOutput).Select(l => l.Split(' ')[0])] : null;
    }

    public static int MajorOf(string version) =>
        int.TryParse(version.Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var m) ? m : 0;

    /// <summary>
    /// Throws when the release in <paramref name="bin"/> needs a .NET runtime that is not installed. Says nothing
    /// when that cannot be told (no runtimeconfig, or no dotnet to ask: OpenSim's own start then reports it).
    /// </summary>
    public static async Task CheckRuntimeAsync(IProcessRunner runner, string bin, string build, CancellationToken ct, string app = "OpenSim")
    {
        if (Read(bin, app) is not { Major: > 0 } framework || await RuntimesAsync(runner, ct) is not { } installed)
            return;
        if (!installed.Any(v => MajorOf(v) == framework.Major))
            throw new OsctlException(
                $"Build '{build}' needs the .NET {framework.Major} runtime ({framework.Tfm}), which is not installed " +
                $"(installed: {(installed.Count == 0 ? "none" : string.Join(", ", installed))}): sudo apt install dotnet-runtime-{framework.Major}.0");
    }

    private static IEnumerable<string> Lines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
