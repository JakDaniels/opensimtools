// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.CommandLine;
using System.CommandLine.Completions;
using Osctl.Cli;
using Osctl.Settings;

namespace Osctl.Web;

/// <summary>An argument or option of a command, as the web interface's forms show it.</summary>
public sealed record WebParameter(
    string Name,
    string? Description,
    string Kind,
    bool Required,
    bool Many,
    string? Default,
    IReadOnlyList<string> Choices,
    bool Secret);

/// <summary>A command the web interface can run, made from the CLI's own definition so the forms cannot drift from it.</summary>
public sealed record WebCommand(
    string Path,
    string? Description,
    IReadOnlyList<WebParameter> Arguments,
    IReadOnlyList<WebParameter> Options,
    bool Destructive,
    bool NeedsRoot,
    bool Changes,
    string? Input);

/// <summary>
/// The commands the web interface offers (PLAN.md "Web UI": every command, as forms). They are read from the CLI's
/// command tree; a few are left out because they need a terminal or are the web service itself.
/// </summary>
public static class WebCommandCatalog
{
    /// <summary>Not run from the web: they need a terminal, run for ever, or are the web service itself.</summary>
    private static readonly string[] Excluded = ["web", "run", "run-stop", "console", "help", "init"];

    /// <summary>Commands that only read: the UI runs them without a confirmation and marks them as such.</summary>
    private static readonly string[] Reads =
    [
        "doctor", "build list", "build show", "addon list", "addon show", "configset list", "configset show",
        "instance list", "instance show", "region list", "region get", "region defaults get", "grid list", "grid show",
        "list", "config show", "config explain", "config diff", "config tree", "status", "logs", "visitors",
        "backup list", "schedule list", "units show",
    ];

    /// <summary>Commands a user may type in a secret for, on stdin: the form asks for it without showing it.</summary>
    private static readonly Dictionary<string, string> Inputs = new()
    {
        ["backup iar-password"] = "The user's password",
    };

    /// <summary>Options whose values are secret (--password, --estate-owner-password): masked in the job's record and its CLI line.</summary>
    public static bool IsSecret(string option) => option.StartsWith("--", StringComparison.Ordinal) && option.EndsWith("password", StringComparison.Ordinal);

    /// <summary>Values the CLI checks by hand (not visible in its definition), so the forms can offer them.</summary>
    private static readonly Dictionary<string, string[]> KnownChoices = new()
    {
        ["instance add --db"] = ["mariadb", "sqlite"],
        ["schedule remove job"] = ["restart", "backup"],
        ["build add --dotnet"] = ["8", "10"],
        ["build set --dotnet"] = ["8", "10", "default"],
    };

    public static IReadOnlyList<WebCommand> All(OsctlSettings settings)
    {
        var root = CliApp.Build(CliEnvironment.Console());
        var list = new List<WebCommand>();
        Walk(root, "", settings, list);
        return list;
    }

    /// <summary>The command a path names, or null when the web does not offer it.</summary>
    public static WebCommand? Find(OsctlSettings settings, string path) => All(settings).FirstOrDefault(c => c.Path == path);

    private static void Walk(Command command, string prefix, OsctlSettings settings, List<WebCommand> list)
    {
        foreach (var sub in command.Subcommands.Where(c => !c.Hidden))
        {
            var path = prefix.Length == 0 ? sub.Name : $"{prefix} {sub.Name}";
            if (prefix.Length == 0 && Excluded.Contains(sub.Name))
                continue;
            if (sub.Action is not null)
                list.Add(Describe(sub, path, settings));
            Walk(sub, path, settings, list);
        }
    }

    private static WebCommand Describe(Command command, string path, OsctlSettings settings)
    {
        var arguments = command.Arguments.Where(a => !a.Hidden).Select(a => new WebParameter(
            a.Name, a.Description, Kind(a.ValueType), a.Arity.MinimumNumberOfValues > 0, a.Arity.MaximumNumberOfValues > 1,
            a.HasDefaultValue ? Text(a.GetDefaultValue()) : null, Choices(a, path), false)).ToList();
        var options = command.Options
            .Where(o => !o.Hidden && !o.Recursive && o is not System.CommandLine.Help.HelpOption and not VersionOption && o.Name != "--json")
            .Select(o => new WebParameter(
                o.Name, o.Description, Kind(o.ValueType), o.Required, o.Arity.MaximumNumberOfValues > 1 && o.ValueType != typeof(bool),
                o.HasDefaultValue && o.ValueType != typeof(bool) ? Text(o.GetDefaultValue()) : null, Choices(o, path),
                IsSecret(o.Name))).ToList();
        var reads = Reads.Contains(path);
        var destructive = command.Options.Any(o => o.Name == "--yes")
            || path.Split(' ')[^1] is "delete" or "remove" or "prune" or "restore";
        return new WebCommand(path, command.Description, arguments, options, destructive, NeedsRoot(path, settings), !reads,
            Inputs.GetValueOrDefault(path));
    }

    /// <summary>
    /// Commands the web service (running as opensim) cannot do: the polkit rule lets it start, stop and restart
    /// instances, but writing system units and making database users need root (PLAN.md "Packaging").
    /// </summary>
    private static bool NeedsRoot(string path, OsctlSettings settings) =>
        path == "db init"
        || (settings.Supervisor.Mode == SupervisorMode.Systemd && !Environment.IsPrivilegedProcess
            && path is "units install" or "enable" or "disable" or "schedule restart" or "schedule backup" or "schedule remove");

    private static string Kind(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type.IsArray)
            type = type.GetElementType()!;
        return type == typeof(bool) ? "bool" : type == typeof(int) || type == typeof(long) ? "number" : "text";
    }

    private static string? Text(object? value) => value switch
    {
        null => null,
        string s => s,
        Array a => a.Length == 0 ? null : string.Join(' ', a.Cast<object>()),
        _ => value.ToString(),
    };

    private static List<string> Choices(Symbol symbol, string path)
    {
        if (KnownChoices.TryGetValue($"{path} {symbol.Name}", out var known))
            return [.. known];
        if (symbol is Option { ValueType: var t } && (t == typeof(bool) || t == typeof(bool?)))
            return [];
        try
        {
            return symbol.GetCompletions(CompletionContext.Empty).Select(c => c.Label).Distinct().ToList();
        }
        catch (Exception)
        {
            return [];
        }
    }
}
