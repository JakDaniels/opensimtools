// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using Osctl.Ini;
using Osctl.Settings;
using Osctl.Setup;

namespace Osctl.Builds;

/// <summary>Where an add-on's settings go: OpenSim.ini sections (an override file), per-region sections, or both.</summary>
public enum AddonScope
{
    Simulator,
    Region,
    Both,
}

/// <summary>Where a catalog entry comes from.</summary>
public enum AddonSource
{
    /// <summary>The catalog shipped inside osctl.</summary>
    Shipped,

    /// <summary>/etc/osctl/addons.ini only.</summary>
    Local,

    /// <summary>/etc/osctl/addons.ini, replacing a shipped entry of the same name.</summary>
    LocalOverride,
}

/// <summary>
/// A known add-on module (PLAN.md "Web UI, add-on catalog and stats"). <see cref="Required"/>: settings it needs
/// before it does anything, as <c>Section|Key</c> (<c>Region|Key</c> for a per-region one). <see cref="RegionKeys"/>:
/// optional settings it also reads from a region's own section. <see cref="AddedBy"/> and <see cref="Added"/> are
/// recorded for local entries.
/// </summary>
public sealed record CatalogAddon(
    string Name,
    string Repository,
    string Ref,
    string? Patches,
    string? Description,
    string? Homepage,
    string? Example,
    AddonScope Scope,
    IReadOnlyList<string> Required,
    IReadOnlyList<string> RegionKeys,
    AddonSource Source,
    string? AddedBy = null,
    string? Added = null)
{
    /// <summary>The build's addon definition this entry gives, with the ref and patches overridable.</summary>
    public AddonDefinition ToDefinition(string? gitRef = null, string? patches = null) =>
        new(Name, Repository, gitRef ?? Ref, patches ?? Patches);
}

/// <summary>
/// The add-on catalog: the default one shipped inside osctl (<c>Defaults/addons.ini</c>), then the local one,
/// <c>/etc/osctl/addons.ini</c>, whose entries add to it and replace shipped ones of the same name.
/// </summary>
public sealed class AddonCatalog(OsctlPaths paths)
{
    public const string ShippedFile = "addons.ini";
    private const string SectionPrefix = "Addon ";

    private static readonly string[] Header =
    [
        "Your own add-ons for osctl's catalog (PLAN.md \"Web UI, add-on catalog and stats\"), written by 'osctl addon add'.",
        "An entry here replaces a shipped one of the same name ('osctl addon list' shows them all). The fields are",
        "described in the shipped catalog: 'osctl addon show <name>'.",
    ];

    public string LocalFile => Path.Combine(paths.Etc, "addons.ini");

    /// <summary>Every entry, shipped and local, by name (case-sensitive, as add-on directories are).</summary>
    public IReadOnlyList<CatalogAddon> All()
    {
        var shipped = Read(IniParser.Parse(DefaultFiles.Read(ShippedFile), "osctl's shipped addons.ini"), AddonSource.Shipped);
        var local = File.Exists(LocalFile) ? Read(IniParser.ParseFile(LocalFile), AddonSource.Local) : [];
        var byName = shipped.ToDictionary(a => a.Name, StringComparer.Ordinal);
        foreach (var entry in local)
            byName[entry.Name] = byName.ContainsKey(entry.Name) ? entry with { Source = AddonSource.LocalOverride } : entry;
        return [.. byName.Values.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)];
    }

    public CatalogAddon? Find(string name) => All().FirstOrDefault(a => a.Name == name);

    /// <summary>Adds (or replaces) a local entry.</summary>
    public void AddLocal(CatalogAddon entry)
    {
        var doc = File.Exists(LocalFile) ? IniParser.ParseFile(LocalFile) : new IniDocument();
        var section = SectionPrefix + entry.Name;
        doc.RemoveSection(section);
        foreach (var (key, value) in Fields(entry))
            doc.Set(section, key, value);
        IniWriter.WriteFile(LocalFile, doc, Header);
    }

    /// <summary>Removes a local entry; false if there is none.</summary>
    public bool RemoveLocal(string name)
    {
        if (!File.Exists(LocalFile))
            return false;
        var doc = IniParser.ParseFile(LocalFile);
        if (!doc.RemoveSection(SectionPrefix + name))
            return false;
        IniWriter.WriteFile(LocalFile, doc, Header);
        return true;
    }

    /// <summary>An entry's settings as its section in addons.ini, in order.</summary>
    public static IEnumerable<(string Key, string Value)> Fields(CatalogAddon a)
    {
        yield return ("Repository", a.Repository);
        yield return ("Ref", a.Ref);
        if (a.Patches is not null)
            yield return ("Patches", a.Patches);
        if (a.Description is not null)
            yield return ("Description", a.Description);
        if (a.Homepage is not null)
            yield return ("Homepage", a.Homepage);
        if (a.Example is not null)
            yield return ("Example", a.Example);
        yield return ("Scope", a.Scope.ToString().ToLowerInvariant());
        if (a.Required.Count > 0)
            yield return ("Required", string.Join(", ", a.Required));
        if (a.RegionKeys.Count > 0)
            yield return ("RegionKeys", string.Join(", ", a.RegionKeys));
        if (a.AddedBy is not null)
            yield return ("AddedBy", a.AddedBy);
        if (a.Added is not null)
            yield return ("Added", a.Added);
    }

    public static AddonScope ParseScope(string? text, string where) => text?.Trim().ToLowerInvariant() switch
    {
        null or "" or "simulator" => AddonScope.Simulator,
        "region" => AddonScope.Region,
        "both" => AddonScope.Both,
        _ => throw new OsctlException($"{where}: Scope = {text}: expected simulator, region or both"),
    };

    /// <summary>Checks a <c>Required</c> item: <c>Section|Key</c>.</summary>
    public static string CheckRequired(string item, string where)
    {
        var bar = item.IndexOf('|');
        if (bar <= 0 || bar == item.Length - 1 || item.IndexOf('|', bar + 1) >= 0)
            throw new OsctlException($"{where}: Required {item}: expected Section|Key (Region|Key for a per-region setting)");
        return item;
    }

    public static IReadOnlyList<string> List(string? text) =>
        string.IsNullOrWhiteSpace(text) ? [] : [.. text.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0)];

    private static List<CatalogAddon> Read(IniDocument doc, AddonSource source)
    {
        var result = new List<CatalogAddon>();
        foreach (var section in doc.Sections.Where(s => s.Name.StartsWith(SectionPrefix, StringComparison.Ordinal)))
        {
            var where = $"addons.ini [{section.Name}]";
            var name = Names.Check(section.Name[SectionPrefix.Length..].Trim(), "add-on");
            var repository = NonEmpty(section["Repository"]) ?? throw new OsctlException($"{where}: Repository is missing");
            result.Add(new CatalogAddon(
                name,
                repository,
                NonEmpty(section["Ref"]) ?? BuildDefinition.DefaultRef,
                NonEmpty(section["Patches"]),
                NonEmpty(section["Description"]),
                NonEmpty(section["Homepage"]),
                NonEmpty(section["Example"]),
                ParseScope(section["Scope"], where),
                [.. List(section["Required"]).Select(r => CheckRequired(r, where))],
                List(section["RegionKeys"]),
                source,
                NonEmpty(section["AddedBy"]),
                NonEmpty(section["Added"])));
        }
        return result;
    }

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
