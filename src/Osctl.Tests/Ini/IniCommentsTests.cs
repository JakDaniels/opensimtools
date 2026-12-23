// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using Osctl.Ini;

namespace Osctl.Tests.Ini;

/// <summary>Settings' help from ini comments (#26): the rules in <see cref="IniComments"/>.</summary>
public class IniCommentsTests
{
    private static Dictionary<string, SettingHelp> Read(string text) => IniComments.Read(text.Split('\n'), "test.ini");

    [Fact]
    public void TheCommentAboveASettingIsItsHelpAndCoversTheSettingsStraightAfter()
    {
        var help = Read("""
            [ODE]
                ; Gravity. Feel like falling up?
                ; m/s
                world_gravityx = 0
                world_gravityz = -9.8
                ; Terminal velocity
                terminal = 54

                after_blank = 1
            """);
        Assert.Equal("Gravity. Feel like falling up?\nm/s", help["ode|world_gravityx"].Text);
        Assert.Equal(help["ode|world_gravityx"].Text, help["ode|world_gravityz"].Text);
        Assert.Equal("Terminal velocity", help["ode|terminal"].Text);   // a comment after settings starts afresh
        Assert.Equal(4, help["ode|world_gravityx"].Line);
        Assert.False(help.ContainsKey("ode|after_blank"));
    }

    [Fact]
    public void ACommentedOutSettingGetsTheCommentAndItsValuesAreExamples()
    {
        var help = Read("""
            [Startup]
                ;# {ConsolePrompt} {} {ConsolePrompt} {} "Region (\R) "
                ;; Console prompt
                ;; \R - Region name
                ; ConsolePrompt = "Region (\R) "

                ; Select the physics simulation engine
                ; physics = BulletSim
                ; physics = POS
                physics = ubODE
            """);
        var prompt = help["startup|consoleprompt"];
        Assert.Equal("Console prompt\n\\R - Region name", prompt.Text);
        Assert.Null(prompt.Question);                 // the question only repeats the key
        Assert.Equal("Region (\\R) ", prompt.Default);
        Assert.Equal(["Region (\\R) "], prompt.Examples);
        Assert.Equal(["BulletSim", "POS"], help["startup|physics"].Examples);
        Assert.Equal("Select the physics simulation engine", help["startup|physics"].Text);
    }

    [Fact]
    public void MarkupGivesTheQuestionChoicesAndDefaultWithNestedBraces()
    {
        var help = Read("""
            [Const]
                ;# {BaseURL} {} {The address} {"http://${Const|BaseHostname"}} "http://${Const|BaseHostname}"
                BaseURL = http://${Const|BaseHostname}
                ;# {PublicPort} {} {PublicPort} {8002 9000 *} "9000"
                PublicPort = "9000"
            """);
        var url = help["const|baseurl"];
        Assert.Equal("The address", url.Question);
        Assert.Equal(["http://${Const|BaseHostname"], url.Choices);   // as OpenSim's own line, quote out of place
        Assert.Equal("http://${Const|BaseHostname}", url.Default);
        Assert.Equal(["8002", "9000"], help["const|publicport"].Choices);   // '*' (may be empty) left out
        Assert.Contains("Choices: http://${Const|BaseHostname", url.ToText());
        Assert.Null(IniComments.Markup(" {Key} {unclosed"));
    }

    [Fact]
    public void HeadingsAreDroppedStarsTakenOffAndABlockCommentCoversWhatFollowsOneBlankLine()
    {
        var help = Read("""
            [Region]
            ; ##
            ; ## SYSTEM
            ; ##
            ; * Prim data
            ; * This limits prims
            ; *

            ; MaxPrims = 15000
            MaxAgents = 100

            ; Own comment
            ClampPrimSize = False
            """);
        Assert.Equal("Prim data\nThis limits prims", help["region|maxprims"].Text);
        Assert.Equal(help["region|maxprims"].Text, help["region|maxagents"].Text);
        Assert.Equal("Own comment", help["region|clampprimsize"].Text);
    }

    [Fact]
    public void ALaterFileOnlyFillsInWhatTheFirstLacks()
    {
        var first = new SettingHelp("", null, [], "1", [], "a.ini", 3);
        var filled = first.Fill(new SettingHelp("From the second", "Q?", ["x"], "2", ["y"], "b.ini", 9));
        Assert.Equal(("From the second", "Q?", "1", "a.ini"), (filled.Text, filled.Question, filled.Default, filled.File));
        Assert.Equal(["x"], filled.Choices);
    }

    [Fact]
    public void NotesAreTheCommentsAboveSettingsThatAreSet()
    {
        using var dir = new TempDir();
        var file = Path.Combine(dir.Path, "60-note.ini");
        File.WriteAllText(file, "; my overrides\n\n[Startup]\n    ; Raised for Saturday\n    MaxPoolThreads = 400\n    ; old = 1\n");
        var notes = IniComments.Notes(file);
        Assert.Equal([("Startup", "MaxPoolThreads", 5, "Raised for Saturday")], notes);
    }

    [SkippableFact]
    public void MostOfOpenSimsOwnSettingsGetHelp()
    {
        var bin = RepoPaths.OpenSimBin();
        Skip.If(bin is null, "No OpenSim bin/ (set OSCTL_TEST_OPENSIM_BIN)");

        var example = Read(File.ReadAllText(Path.Combine(bin, "OpenSim.ini.example")));
        var defaults = IniComments.Read(Path.Combine(bin, "OpenSimDefaults.ini"));
        Assert.Contains("stun", example["startup|stunservers"].Text);
        Assert.Contains("BulletSim", example["startup|physics"].Choices);

        var set = IniParser.ParseFile(Path.Combine(bin, "OpenSimDefaults.ini"), skipped: []);
        var keys = set.Sections.SelectMany(s => s.Keys.Select(k => IniComments.Id(s.Name, k))).ToList();
        var covered = keys.Count(k => defaults.ContainsKey(k) || example.ContainsKey(k));
        Assert.True(covered > keys.Count * 3 / 4, $"{covered} of {keys.Count} settings have help");
    }
}
