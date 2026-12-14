// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using Osctl.Builds;
using Osctl.Instances;
using Osctl.Settings;

namespace Osctl.Web;

/// <summary>A setting an add-on reads: its example value, the comment above it, and whether the add-on needs it.</summary>
public sealed record AddonSetting(string Key, string? Example, string? Help, bool Required, IReadOnlyList<string>? Choices = null);

/// <summary>A section of an add-on's settings; <see cref="PerRegion"/>: it goes in each region's own section.</summary>
public sealed record AddonSettingsSection(string Name, bool PerRegion, IReadOnlyList<AddonSetting> Settings);

public sealed record AddonSettingsView(
    string Addon,
    string Instance,
    string Build,
    string? Description,
    string Scope,
    string? Example,
    bool InBuild,
    IReadOnlyList<AddonSettingsSection> Sections,
    IReadOnlyList<string> Regions);

/// <summary>
/// What an add-on's configuration wizard offers (#15): the settings in the add-on's example file, from the source
/// of the instance's build, with the comments above them as help; the catalog's required settings are marked (and
/// added when the example lacks them). For a per-region add-on, every setting goes in each region's own section.
/// </summary>
public static class AddonSettings
{
    public static AddonSettingsView Read(OsctlPaths paths, string addonName, string instanceName)
    {
        var entry = new AddonCatalog(paths).Find(addonName)
            ?? throw new OsctlException($"There is no add-on '{addonName}' in the catalog ('osctl addon list')");
        var instances = new InstanceStore(paths);
        var instance = instances.Load(instanceName);
        var builds = new BuildStore(paths);
        var inBuild = builds.Exists(instance.Build) && builds.Load(instance.Build).Addons.Any(a => a.Name == entry.Name);
        var example = entry.Example is null ? null : Path.Combine(builds.AddonDir(instance.Build, entry.Name), entry.Example);
        var parsed = example is not null && File.Exists(example) ? Scan(File.ReadAllLines(example)) : [];

        var required = entry.Required.Select(r => r.Split('|', 2)).Select(p => (Section: p[0], Key: p[1])).ToList();
        var sections = new List<AddonSettingsSection>();
        if (entry.Scope == AddonScope.Region)
        {
            // The example's sections stand for regions ("[Test Region 1]"): one set of keys for each region.
            var keys = parsed.SelectMany(s => s.Settings).GroupBy(s => s.Key).Select(g => g.First()).ToList();
            sections.Add(new("Region", true, Mark(keys, required.Where(r => r.Section == "Region").Select(r => r.Key))));
        }
        else
        {
            foreach (var section in parsed)
                sections.Add(new(section.Name, false, Mark(section.Settings, required.Where(r => r.Section == section.Name).Select(r => r.Key))));
            var regionKeys = entry.RegionKeys.Concat(required.Where(r => r.Section == "Region").Select(r => r.Key)).Distinct().ToList();
            if (regionKeys.Count > 0)
                sections.Add(new("Region", true, Mark(regionKeys.Select(k => new AddonSetting(k, null, null, false)).ToList(),
                    required.Where(r => r.Section == "Region").Select(r => r.Key))));
        }
        // Required settings the example does not show.
        foreach (var (section, key) in required.Where(r => r.Section != "Region"))
        {
            var i = sections.FindIndex(s => s.Name == section && !s.PerRegion);
            if (i < 0)
                sections.Insert(sections.Count(s => !s.PerRegion), new(section, false, [new(key, null, null, true)]));
            else if (sections[i].Settings.All(s => s.Key != key))
                sections[i] = sections[i] with { Settings = [.. sections[i].Settings, new(key, null, null, true)] };
        }

        return new AddonSettingsView(entry.Name, instance.Name, instance.Build, entry.Description,
            entry.Scope.ToString().ToLowerInvariant(), example is not null && File.Exists(example) ? example : null, inBuild,
            sections, [.. instances.Regions(instance.Name).Select(r => r.Name)]);
    }

    private static List<AddonSetting> Mark(IReadOnlyList<AddonSetting> settings, IEnumerable<string> required)
    {
        var need = required.ToHashSet(StringComparer.Ordinal);
        var list = settings.Select(s => s with { Required = need.Contains(s.Key) }).ToList();
        // Required ones first, the rest as the example has them.
        return [.. list.Where(s => s.Required), .. list.Where(s => !s.Required)];
    }

    /// <summary>
    /// Reads an example ini the way people write them: comment lines (';') above a key are its help. Nini's rules
    /// for keys and values (key = value, a value's surrounding quotes dropped); lines it would refuse are skipped.
    /// </summary>
    internal static List<AddonSettingsSection> Scan(IEnumerable<string> lines)
    {
        var sections = new List<(string Name, List<AddonSetting> Settings)>();
        var help = new List<string>();
        // OpenSim's config-wizard markup: ";# {Key} {depends} {question} {choice choice} default".
        var markup = new Dictionary<string, (string Question, string[] Choices)>(StringComparer.Ordinal);
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                help.Clear();
                continue;
            }
            if (line.StartsWith(';') || line.StartsWith('#'))
            {
                var text = line.TrimStart(';', '#', ' ', '\t');
                if (line.StartsWith(";#", StringComparison.Ordinal))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(text, @"^\{(\w+)\}\s*\{[^}]*\}\s*\{([^}]*)\}\s*\{([^}]*)\}");
                    if (m.Success)
                        markup[m.Groups[1].Value] = (m.Groups[2].Value.Trim(), m.Groups[3].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries));
                    else if (text.Length > 0)
                        help.Add(text);
                }
                else if (text.Length > 0)
                    help.Add(text);
                continue;
            }
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                sections.Add((line[1..^1].Trim(), []));
                help.Clear();
                continue;
            }
            var eq = line.IndexOf('=');
            if (eq <= 0 || sections.Count == 0)
            {
                help.Clear();
                continue;
            }
            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
                value = value[1..^1];
            var settings = sections[^1].Settings;
            if (settings.All(s => s.Key != key))
            {
                var wizard = markup.GetValueOrDefault(key);
                var text = string.Join(' ', wizard.Question is { Length: > 0 } q ? [q, .. help] : help);
                settings.Add(new AddonSetting(key, value, text.Length > 0 ? text : null, false,
                    wizard.Choices is { Length: > 0 } c ? c : null));
            }
            help.Clear();
        }
        return [.. sections.Where(s => s.Settings.Count > 0).Select(s => new AddonSettingsSection(s.Name, false, s.Settings))];
    }
}
