// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Osctl.Builds;

namespace Osctl.Cli;

/// <summary><c>osctl addon …</c>: the add-on catalog (PLAN.md "Web UI, add-on catalog and stats").</summary>
internal static class AddonCommands
{
    public static Command Create(CliEnvironment env, GlobalOptions globals)
    {
        var command = new Command("addon",
            "The add-on catalog: known OpenSim add-on modules, which 'osctl build addon add <build> <name>' adds by name");
        command.Add(List(env, globals));
        command.Add(Show(env, globals));
        command.Add(Add(env, globals));
        command.Add(Remove(env, globals));
        return command;
    }

    private static Argument<string> AddonName(string description) => new("name") { Description = description };

    private static Command List(CliEnvironment env, GlobalOptions globals)
    {
        var json = new Option<bool>("--json") { Description = "Print the catalog as JSON" };
        var command = new Command("list", "List the catalog: shipped with osctl and your own (/etc/osctl/addons.ini)") { json };
        CliApp.SetAction(command, env, async (parse, _) =>
        {
            var all = new AddonCatalog(globals.Paths(parse)).All();
            if (parse.GetValue(json))
            {
                await env.Out.WriteLineAsync(JsonSerializer.Serialize(all.Select(Json), CliApp.Json));
                return 0;
            }
            Table.Write(env.Out, ["ADDON", "SOURCE", "REF", "SCOPE", "REPOSITORY"],
                all.Select(a => (IReadOnlyList<string>)[a.Name, Source(a.Source), a.Ref, Scope(a.Scope), a.Repository]));
            return 0;
        });
        return command;
    }

    private static Command Show(CliEnvironment env, GlobalOptions globals)
    {
        var name = AddonName("The add-on");
        var json = new Option<bool>("--json") { Description = "Print the entry as JSON" };
        var command = new Command("show", "Show a catalog entry: where it comes from and what it needs") { name, json };
        CliApp.SetAction(command, env, async (parse, _) =>
        {
            var catalog = new AddonCatalog(globals.Paths(parse));
            var a = Find(catalog, parse.GetRequiredValue(name));
            if (parse.GetValue(json))
            {
                await env.Out.WriteLineAsync(JsonSerializer.Serialize(Json(a), CliApp.Json));
                return 0;
            }
            var o = env.Out;
            await o.WriteLineAsync($"Add-on:      {a.Name} ({Source(a.Source)}{(a.Source == AddonSource.Shipped ? "" : $", {catalog.LocalFile}")})");
            if (a.Description is not null)
                await o.WriteLineAsync($"Description: {a.Description}");
            await o.WriteLineAsync($"Repository:  {a.Repository} ({a.Ref})");
            if (a.Homepage is not null)
                await o.WriteLineAsync($"Homepage:    {a.Homepage}");
            if (a.Patches is not null)
                await o.WriteLineAsync($"Patches:     {a.Patches} (applied to OpenSim's source)");
            await o.WriteLineAsync($"Settings:    {ScopeWords(a.Scope)}");
            if (a.Example is not null)
                await o.WriteLineAsync($"Example:     {a.Example} (in the repository; every setting explained)");
            if (a.Required.Count > 0)
                await o.WriteLineAsync($"Needs:       {string.Join(", ", a.Required.Select(Setting))}");
            if (a.RegionKeys.Count > 0)
                await o.WriteLineAsync($"Per region:  {string.Join(", ", a.RegionKeys)} (optional, in a region's own settings)");
            if (a.AddedBy is not null || a.Added is not null)
                await o.WriteLineAsync($"Added:       {a.Added ?? "?"} by {a.AddedBy ?? "?"}");
            return 0;
        });
        return command;
    }

    private static Command Add(CliEnvironment env, GlobalOptions globals)
    {
        var name = AddonName("The add-on's name: its directory in OpenSim's addon-modules/");
        var repo = new Option<string>("--repo") { Description = "Its git repository", Required = true };
        var gitRef = new Option<string?>("--ref") { Description = "Branch, tag or commit (default: the repository's default branch)" };
        var patches = new Option<string?>("--patches") { Description = "A directory in the add-on whose *.patch files apply to OpenSim, e.g. core-patches" };
        var description = new Option<string?>("--description") { Description = "What it does, in a line" };
        var homepage = new Option<string?>("--homepage") { Description = "Its web page" };
        var example = new Option<string?>("--example") { Description = "Its example configuration file, as a path in the repository" };
        var scope = new Option<string?>("--scope") { Description = "Where its settings go: simulator (default), region or both" };
        var required = new Option<string[]>("--required")
        {
            Description = "A setting it needs, as Section|Key (Region|Key for a per-region one); repeat for more",
            AllowMultipleArgumentsPerToken = true,
        };
        var regionKeys = new Option<string[]>("--region-key")
        {
            Description = "An optional setting it reads from a region's own section; repeat for more",
            AllowMultipleArgumentsPerToken = true,
        };
        var yes = new Option<bool>("--yes") { Description = "Really add it: an add-on is code that runs inside OpenSim" };
        var command = new Command("add", "Add an add-on to your catalog (/etc/osctl/addons.ini), or replace an entry")
            { name, repo, gitRef, patches, description, homepage, example, scope, required, regionKeys, yes };
        CliApp.SetAction(command, env, async (parse, _) =>
        {
            var catalog = new AddonCatalog(globals.Paths(parse));
            var addonName = Names.Check(parse.GetRequiredValue(name), "add-on");
            var existing = catalog.Find(addonName);
            var entry = new CatalogAddon(
                addonName,
                Repository(parse.GetRequiredValue(repo)),
                parse.GetValue(gitRef) ?? BuildDefinition.DefaultRef,
                parse.GetValue(patches),
                parse.GetValue(description),
                parse.GetValue(homepage),
                parse.GetValue(example),
                AddonCatalog.ParseScope(parse.GetValue(scope), "--scope"),
                [.. (parse.GetValue(required) ?? []).SelectMany(r => AddonCatalog.List(r)).Select(r => AddonCatalog.CheckRequired(r, "--required"))],
                [.. (parse.GetValue(regionKeys) ?? []).SelectMany(r => AddonCatalog.List(r))],
                AddonSource.Local,
                User(),
                env.Clock.GetLocalNow().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));

            var o = env.Out;
            var replaces = existing switch
            {
                null => "",
                { Source: AddonSource.Shipped } => " (replacing the shipped entry of that name)",
                _ => " (replacing your entry of that name)",
            };
            await o.WriteLineAsync($"Add-on '{entry.Name}'{replaces}: {entry.Repository} ({entry.Ref}){(entry.Patches is null ? "" : $", patches {entry.Patches}")}");
            if (globals.IsDryRun(parse) || !parse.GetValue(yes))
            {
                await o.WriteLineAsync($"would add it to {catalog.LocalFile}");
                if (globals.IsDryRun(parse))
                    return 0;
                await o.WriteLineAsync("An add-on is code that runs inside OpenSim, with OpenSim's access to its databases and files: " +
                    "add only repositories you trust. Add --yes to add it.");
                return CliApp.ExitFailure;
            }
            catalog.AddLocal(entry);
            await o.WriteLineAsync($"Added to {catalog.LocalFile}. A build adds it with: osctl build addon add <build> {entry.Name}");
            return 0;
        });
        return command;
    }

    private static Command Remove(CliEnvironment env, GlobalOptions globals)
    {
        var name = AddonName("The add-on");
        var command = new Command("remove",
            "Remove an add-on from your catalog (a shipped entry it replaced comes back; builds that have it keep it)") { name };
        CliApp.SetAction(command, env, async (parse, _) =>
        {
            var catalog = new AddonCatalog(globals.Paths(parse));
            var addonName = parse.GetRequiredValue(name);
            var entry = Find(catalog, addonName);
            if (entry.Source == AddonSource.Shipped)
                throw new OsctlException($"'{addonName}' is in the catalog shipped with osctl, which 'osctl addon remove' does not change");
            if (globals.IsDryRun(parse))
            {
                await env.Out.WriteLineAsync($"would remove '{addonName}' from {catalog.LocalFile}");
                return 0;
            }
            catalog.RemoveLocal(addonName);
            await env.Out.WriteLineAsync(entry.Source == AddonSource.LocalOverride
                ? $"Removed your '{addonName}' from {catalog.LocalFile}: the shipped entry applies again."
                : $"Removed '{addonName}' from {catalog.LocalFile}.");
            return 0;
        });
        return command;
    }

    /// <summary>The entry, or an error listing the catalog.</summary>
    public static CatalogAddon Find(AddonCatalog catalog, string name) =>
        catalog.Find(name) ?? throw new OsctlException(
            $"There is no add-on '{name}' in the catalog ({string.Join(", ", catalog.All().Select(a => a.Name))}); " +
            "'osctl addon add' adds one");

    private static string Repository(string repo) => Directory.Exists(repo) ? Path.GetFullPath(repo) : repo;

    /// <summary>Who is adding it: the user behind sudo, if any.</summary>
    private static string User() =>
        Environment.GetEnvironmentVariable("SUDO_USER") is { Length: > 0 } sudoUser ? sudoUser : Environment.UserName;

    private static string Source(AddonSource source) => source switch
    {
        AddonSource.Shipped => "shipped",
        AddonSource.Local => "local",
        _ => "local (replaces shipped)",
    };

    /// <summary>Section|Key as "[Section] Key".</summary>
    private static string Setting(string required)
    {
        var bar = required.IndexOf('|');
        var (section, key) = (required[..bar], required[(bar + 1)..]);
        return section == "Region" ? $"{key} (per region)" : $"[{section}] {key}";
    }

    private static string Scope(AddonScope scope) => scope.ToString().ToLowerInvariant();

    private static string ScopeWords(AddonScope scope) => scope switch
    {
        AddonScope.Simulator => "per simulator (OpenSim.ini sections: an override file)",
        AddonScope.Region => "per region (a section named after each region: a file in the instance's regions/)",
        _ => "per simulator (an override file) and per region (a file in the instance's regions/)",
    };

    private static object Json(CatalogAddon a) => new
    {
        a.Name,
        Source = a.Source switch { AddonSource.Shipped => "shipped", AddonSource.Local => "local", _ => "local-override" },
        a.Repository,
        a.Ref,
        a.Patches,
        a.Description,
        a.Homepage,
        a.Example,
        Scope = Scope(a.Scope),
        a.Required,
        a.RegionKeys,
        a.AddedBy,
        a.Added,
    };
}
