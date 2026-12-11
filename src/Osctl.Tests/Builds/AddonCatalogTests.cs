// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Osctl.Builds;
using Osctl.Tests.Instances;

namespace Osctl.Tests.Builds;

public class AddonCatalogTests
{
    [Fact]
    public async Task TheShippedCatalogListsTheKnownAddons()
    {
        using var f = new InstanceFixture();

        var list = await f.Ok("addon", "list");
        foreach (var name in new[] { "os-webrtc-sas", "OpenSimBirds", "OpenSimTide" })
            Assert.Contains(name, list);

        var sas = new AddonCatalog(f.Paths).Find("os-webrtc-sas")!;
        Assert.Equal(("https://github.com/JakDaniels/os-webrtc-sas.git", "main", "core-patches", AddonScope.Both, AddonSource.Shipped),
            (sas.Repository, sas.Ref, sas.Patches, sas.Scope, sas.Source));
        Assert.Contains("Startup|StunServers", sas.Required);
        Assert.Contains("SasEngine", sas.RegionKeys);
        Assert.Equal(AddonScope.Region, new AddonCatalog(f.Paths).Find("OpenSimTide")!.Scope);

        var show = await f.Ok("addon", "show", "os-webrtc-sas");
        Assert.Contains("[Startup] StunServers", show);
        Assert.Contains("os-webrtc-sas.ini.example", show);
        Assert.Contains("and web users as NPCs", show);   // no ';' in a value: it would start a comment
        Assert.Contains("Needs:       TideEnabled (per region)", await f.Ok("addon", "show", "OpenSimTide"));

        var json = JsonDocument.Parse(await f.Ok("addon", "list", "--json")).RootElement;
        Assert.Equal(3, json.GetArrayLength());
        Assert.Equal("shipped", json[0].GetProperty("source").GetString());

        Assert.Contains("There is no add-on 'nope' in the catalog", (await f.Osctl("addon", "show", "nope")).Err);
    }

    [Fact]
    public async Task AddingNeedsYesAndALocalEntryReplacesAShippedOne()
    {
        using var f = new InstanceFixture();
        var catalog = new AddonCatalog(f.Paths);

        var (exit, output, _) = await f.Osctl("addon", "add", "MyModule", "--repo", "https://example.org/my.git");
        Assert.Equal(1, exit);
        Assert.Contains("add only repositories you trust", output);
        Assert.False(File.Exists(catalog.LocalFile));

        await f.Ok("addon", "add", "MyModule", "--repo", "https://example.org/my.git", "--ref", "v2", "--scope", "region",
            "--required", "Region|MyEnabled", "--region-key", "MySpeed", "--description", "Mine", "--yes");
        var mine = catalog.Find("MyModule")!;
        Assert.Equal(("v2", AddonScope.Region, AddonSource.Local, "Mine"), (mine.Ref, mine.Scope, mine.Source, mine.Description));
        Assert.Equal(["Region|MyEnabled"], mine.Required);
        Assert.Equal(["MySpeed"], mine.RegionKeys);
        Assert.False(string.IsNullOrEmpty(mine.AddedBy));
        Assert.NotNull(mine.Added);

        // Replacing a shipped entry, then removing it again.
        Assert.Contains("replacing the shipped entry",
            await f.Ok("addon", "add", "OpenSimTide", "--repo", "https://example.org/fork.git", "--yes"));
        Assert.Equal((AddonSource.LocalOverride, "https://example.org/fork.git"),
            (catalog.Find("OpenSimTide")!.Source, catalog.Find("OpenSimTide")!.Repository));
        Assert.Contains("the shipped entry applies again", await f.Ok("addon", "remove", "OpenSimTide"));
        Assert.Equal(AddonSource.Shipped, catalog.Find("OpenSimTide")!.Source);

        Assert.Contains("shipped with osctl", (await f.Osctl("addon", "remove", "OpenSimBirds")).Err);
        await f.Ok("addon", "remove", "MyModule");
        Assert.Null(catalog.Find("MyModule"));
    }

    [Theory]
    [InlineData("--scope", "everywhere", "expected simulator, region or both")]
    [InlineData("--required", "JustAKey", "expected Section|Key")]
    public async Task BadEntriesAreRefused(string option, string value, string message)
    {
        using var f = new InstanceFixture();
        Assert.Contains(message, (await f.Osctl("addon", "add", "X", "--repo", "r", option, value, "--yes")).Err);
    }

    [Fact]
    public async Task ABadLocalCatalogIsAnError()
    {
        using var f = new InstanceFixture();
        f.Write("etc/osctl/addons.ini", "[Addon Broken]\n    Ref = main\n");
        Assert.Contains("[Addon Broken]: Repository is missing", (await f.Osctl("addon", "list")).Err);
    }

    [Fact]
    public async Task ABuildAddsAnAddonByItsCatalogName()
    {
        using var f = new InstanceFixture();
        var builds = new BuildStore(f.Paths);

        var output = await f.Ok("build", "addon", "add", "b1", "os-webrtc-sas");
        Assert.Contains("From the catalog: https://github.com/JakDaniels/os-webrtc-sas.git (main), patches core-patches", output);
        await f.Ok("build", "addon", "add", "b1", "OpenSimTide", "--ref", "my-branch");
        await f.Ok("build", "addon", "add", "b1", "Other", "--repo", "https://example.org/other.git");

        Assert.Equal(
            [
                new AddonDefinition("os-webrtc-sas", "https://github.com/JakDaniels/os-webrtc-sas.git", "main", "core-patches"),
                new AddonDefinition("OpenSimTide", "https://github.com/JakDaniels/OpenSimTide.git", "my-branch"),
                new AddonDefinition("Other", "https://example.org/other.git"),
            ],
            builds.Load("b1").Addons);

        Assert.Contains("is not in the add-on catalog", (await f.Osctl("build", "addon", "add", "b1", "Unknown")).Err);
    }
}
