// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using Osctl.Builds;
using Osctl.Ini;
using Osctl.Settings;

namespace Osctl.Instances;

/// <summary>
/// The help for an instance's settings (#26), from the comments in the files of its own build, so it matches the
/// OpenSim it runs. Looked up in this order, the first file with help for a setting wins (a later one only fills
/// in what it lacks): OpenSim.ini.example (Robust.HG.ini.example and Robust.ini.example for Robust),
/// OpenSimDefaults.ini, config-include/*.ini, config-include/*.example, then the build's add-ons' example files.
/// Region settings: Regions/Regions.ini.example and the per-region add-ons' examples, by key alone.
/// Notes: the comments above a setting in the user's own files (overrides, a config set's own files, region
/// defaults and region files).
/// </summary>
public sealed class SettingHelpIndex
{
    private readonly Dictionary<string, SettingHelp> settings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SettingHelp> regionSettings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<SettingNote>> notes = new(StringComparer.Ordinal);
    // Region notes by "region|key"; "*|key" for the region defaults, which every region gets.
    private readonly Dictionary<string, List<SettingNote>> regionNotes = new(StringComparer.Ordinal);

    public static SettingHelpIndex For(OsctlPaths paths, GeneratedConfig generated)
    {
        var index = new SettingHelpIndex();
        var bin = generated.Bin;
        var robust = generated.MainFile == ConfigGenerator.RobustFile;
        var instance = new InstanceStore(paths).Load(generated.Instance);
        var builds = new BuildStore(paths);
        // A file of OpenSim's, from the release; else from the build's source (a release's Regions/ is empty:
        // OpenSim's build leaves Regions.ini.example out of it).
        var sourceBin = Path.Combine(builds.SourceDir(instance.Build), "bin");
        string Locate(string relative) =>
            File.Exists(Path.Combine(bin, relative)) ? Path.Combine(bin, relative) : Path.Combine(sourceBin, relative);

        var mainFiles = robust
            ? new[] { "Robust.HG.ini.example", "Robust.ini.example" }
            : new[] { "OpenSim.ini.example", "OpenSimDefaults.ini" };
        var files = mainFiles.Select(Locate).ToList();
        if (!robust)
        {
            var include = Path.Combine(bin, "config-include");
            if (Directory.Exists(include))
            {
                files.AddRange(Directory.GetFiles(include, "*.ini").Order(StringComparer.Ordinal));
                files.AddRange(Directory.GetFiles(include, "*.example").Order(StringComparer.Ordinal));
            }
        }
        var regionFiles = robust ? new List<string>() : [Locate(Path.Combine("Regions", "Regions.ini.example"))];

        // The build's add-ons: the catalog's example file, or any *.ini.example at the top of the add-on or in config/.
        if (builds.Exists(instance.Build))
        {
            var catalog = new AddonCatalog(paths);
            foreach (var addon in builds.Load(instance.Build).Addons)
            {
                var dir = builds.AddonDir(instance.Build, addon.Name);
                var entry = catalog.Find(addon.Name);
                var examples = entry?.Example is { } example
                    ? [Path.Combine(dir, example)]
                    : new[] { dir, Path.Combine(dir, "config") }.Where(Directory.Exists)
                        .SelectMany(d => Directory.GetFiles(d, "*.ini.example").Order(StringComparer.Ordinal)).ToList();
                var scope = entry?.Scope ?? AddonScope.Simulator;
                if (scope != AddonScope.Region)
                    files.AddRange(examples);
                if (scope != AddonScope.Simulator && !robust)
                    regionFiles.AddRange(examples);
            }
        }

        foreach (var file in files.Where(File.Exists))
        {
            foreach (var (id, help) in IniComments.Read(file))
                Add(index.settings, id, help);
        }
        foreach (var file in regionFiles.Where(File.Exists))
        {
            // The sections stand for regions: the key alone counts.
            foreach (var (id, help) in IniComments.Read(file))
                Add(index.regionSettings, id[(id.IndexOf('|') + 1)..], help);
        }

        // The user's own files: overrides and a config set's own files (not the build's, read above).
        var binPrefix = Path.GetFullPath(bin).TrimEnd('/') + "/";
        foreach (var file in generated.Layers.Where(l => l.Path != ConfigGenerator.OsctlLayer)
                     .Select(l => l.ReadFrom).Distinct()
                     .Where(f => !Path.GetFullPath(f).StartsWith(binPrefix, StringComparison.Ordinal) && File.Exists(f)))
        {
            foreach (var (section, key, line, text) in IniComments.Notes(file))
                AddNote(index.notes, IniComments.Id(section, key), new SettingNote(file, line, text));
        }
        if (!robust)
        {
            var instances = new InstanceStore(paths);
            foreach (var file in new[] { paths.RegionDefaultsFile, instances.RegionDefaultsFile(instance.Name) }.Where(File.Exists))
            {
                foreach (var (section, key, line, text) in IniComments.Notes(file).Where(n => n.Section == "Region Defaults"))
                    AddNote(index.regionNotes, IniComments.Id("*", key), new SettingNote(file, line, text));
            }
            if (Directory.Exists(instances.RegionsDir(instance.Name)))
            {
                foreach (var file in Directory.GetFiles(instances.RegionsDir(instance.Name), "*.ini").Order(StringComparer.Ordinal))
                {
                    foreach (var (section, key, line, text) in IniComments.Notes(file))
                        AddNote(index.regionNotes, IniComments.Id(section, key), new SettingNote(file, line, text));
                }
            }
        }
        return index;
    }

    private static void Add(Dictionary<string, SettingHelp> into, string id, SettingHelp help) =>
        into[id] = into.TryGetValue(id, out var earlier) ? earlier.Fill(help) : help;

    private static void AddNote(Dictionary<string, List<SettingNote>> into, string id, SettingNote note)
    {
        if (!into.TryGetValue(id, out var list))
            into[id] = list = [];
        list.Add(note);
    }

    public SettingHelp? Find(string section, string key) => settings.GetValueOrDefault(IniComments.Id(section, key));

    public SettingHelp? FindRegion(string key) => regionSettings.GetValueOrDefault(key.ToLowerInvariant());

    public IReadOnlyList<SettingNote> Notes(string section, string key) =>
        notes.GetValueOrDefault(IniComments.Id(section, key)) ?? [];

    public IReadOnlyList<SettingNote> RegionNotes(string region, string key) =>
        [.. regionNotes.GetValueOrDefault(IniComments.Id("*", key)) ?? [], .. regionNotes.GetValueOrDefault(IniComments.Id(region, key)) ?? []];

    /// <summary>Every setting with help: (section, key) as the files spell them lower-case; for the CLI's listing.</summary>
    public IEnumerable<(string Id, SettingHelp Help)> All => settings.Select(p => (p.Key, p.Value));

    public IEnumerable<(string Key, SettingHelp Help)> AllRegion => regionSettings.Select(p => (p.Key, p.Value));
}
