// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using System.Text.RegularExpressions;

namespace Osctl.Ini;

/// <summary>
/// A setting's help as an ini file's comments give it: the text above it, OpenSim's <c>;#</c> markup (question,
/// choices, default) and the commented-out values next to it (examples). <see cref="File"/>:<see cref="Line"/> is
/// where the setting (or its commented-out line) is.
/// </summary>
public sealed record SettingHelp(
    string Text,
    string? Question,
    IReadOnlyList<string> Choices,
    string? Default,
    IReadOnlyList<string> Examples,
    string File,
    int Line)
{
    public bool IsEmpty => Text.Length == 0 && Question is null && Choices.Count == 0 && Default is null && Examples.Count == 0;

    /// <summary>This help with the parts it lacks taken from <paramref name="other"/> (a later file's).</summary>
    public SettingHelp Fill(SettingHelp other) => this with
    {
        Text = Text.Length > 0 ? Text : other.Text,
        Question = Question ?? other.Question,
        Choices = Choices.Count > 0 ? Choices : other.Choices,
        Default = Default ?? other.Default,
        Examples = Examples.Count > 0 ? Examples : other.Examples,
    };

    /// <summary>The help as plain text: the comment, then choices, default and examples on lines of their own.</summary>
    public string ToText()
    {
        var text = new StringBuilder();
        if (Question is not null)
            text.AppendLine(Question);
        if (Text.Length > 0)
            text.AppendLine(Text);
        if (Choices.Count > 0)
            text.AppendLine($"Choices: {string.Join(", ", Choices)}");
        if (Default is not null)
            text.AppendLine($"Default: {Default}");
        if (Examples.Count > 0)
            text.AppendLine($"Example{(Examples.Count > 1 ? "s" : "")}: {string.Join(", ", Examples)}");
        return text.ToString().TrimEnd();
    }
}

/// <summary>A comment above a setting in one of the user's own files (an override, a config set's file).</summary>
public sealed record SettingNote(string File, int Line, string Text);

/// <summary>
/// Reads the comments in an ini file as help for its settings (#26). The rules, made for OpenSim's own files:
/// <list type="bullet">
/// <item>The comment lines above a setting are its help; they also cover the settings straight after it, up to a
/// blank line or the next comment (<c>world_gravityx/y/z</c> under one comment).</item>
/// <item>A commented-out setting (<c>; physics = POS</c>, but not <c>;;</c> text) gets the comment above it too, so a
/// setting <c>OpenSim.ini.example</c> documents above a commented-out line is found; its value is an example.</item>
/// <item><c>;# {Key} {depends} {question} {choices} default</c> (OpenSim's configuration-wizard markup) gives the
/// question, the choices (<c>*</c>, "may be empty", left out) and the default.</item>
/// <item><c>## heading</c> lines are dropped; a leading <c>*</c> (Regions.ini.example's style) is taken off.</item>
/// </list>
/// The first help for a setting in a file wins. Keys are matched without regard to case, as Nini does.
/// </summary>
public static partial class IniComments
{
    [GeneratedRegex(@"^([A-Za-z_][\w.\-]*)\s*=\s*(.*)$")]
    private static partial Regex Option();

    /// <summary>The help in one file, by section and key; <paramref name="section"/>|key, lower-case.</summary>
    public static Dictionary<string, SettingHelp> Read(string file) => Read(File.ReadAllLines(file), file);

    public static Dictionary<string, SettingHelp> Read(IEnumerable<string> lines, string file)
    {
        var found = new Dictionary<string, SettingHelp>(StringComparer.Ordinal);
        var examples = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var markup = new Dictionary<string, (string? Question, List<string> Choices, string? Default, int Line)>(StringComparer.Ordinal);
        Scan(lines, (section, key, comment, line, example) =>
        {
            var id = Id(section, key);
            if (example is not null)
            {
                var list = examples.TryGetValue(id, out var l) ? l : examples[id] = [];
                if (!list.Contains(example))
                    list.Add(example);
            }
            if (comment.Length > 0 && (!found.TryGetValue(id, out var earlier) || earlier.Text.Length == 0))
                found[id] = new SettingHelp(comment, null, [], null, [], file, line);
            else if (!found.ContainsKey(id) && example is not null)
                found[id] = new SettingHelp("", null, [], null, [], file, line);
        }, (section, key, question, choices, @default, line) => markup.TryAdd(Id(section, key), (question, choices, @default, line)));

        foreach (var id in found.Keys.Union(markup.Keys).ToList())
        {
            var help = found.GetValueOrDefault(id)
                ?? new SettingHelp("", null, [], null, [], file, markup.TryGetValue(id, out var at) ? at.Line : 0);
            var key = id[(id.IndexOf('|') + 1)..];
            if (markup.TryGetValue(id, out var m))
                help = help with
                {
                    Question = m.Question is { Length: > 0 } q && !q.Equals(key, StringComparison.OrdinalIgnoreCase) ? q : null,
                    Choices = m.Choices,
                    Default = m.Default,
                };
            if (examples.TryGetValue(id, out var ex))
                help = help with { Examples = ex };
            if (help.IsEmpty)
                found.Remove(id);
            else
                found[id] = help;
        }
        return found;
    }

    /// <summary>The comments right above each setting that is set (not commented out): notes in the user's own files.</summary>
    public static List<(string Section, string Key, int Line, string Text)> Notes(string file)
    {
        var notes = new List<(string, string, int, string)>();
        Scan(File.ReadAllLines(file), (section, key, comment, line, example) =>
        {
            if (example is null && comment.Length > 0)
                notes.Add((section, key, line, comment));
        }, (_, _, _, _, _, _) => { });
        return notes;
    }

    public static string Id(string section, string key) => $"{section}|{key}".ToLowerInvariant();

    private delegate void OnSetting(string section, string key, string comment, int line, string? example);

    private delegate void OnMarkup(string section, string key, string? question, List<string> choices, string? @default, int line);

    private static void Scan(IEnumerable<string> lines, OnSetting onSetting, OnMarkup onMarkup)
    {
        var section = "";
        var comment = new List<string>();
        var afterSetting = false;   // the last line that was not blank was a setting (set or commented out)
        var blockHasSetting = false;
        // A comment block with no settings, then one blank line: it covers the settings that follow if they have no
        // comment of their own (Regions.ini.example's "; * Prim data" above its commented-out settings).
        var orphan = "";
        var number = 0;
        foreach (var raw in lines)
        {
            number++;
            var line = raw.Trim();
            if (line.Length == 0)
            {
                orphan = comment.Count > 0 && !blockHasSetting ? Text(comment) : "";
                comment.Clear();
                afterSetting = false;
                blockHasSetting = false;
                continue;
            }
            if (line.StartsWith('[') && line.Contains(']'))
            {
                section = line[1..line.IndexOf(']')].Trim();
                comment.Clear();
                orphan = "";
                afterSetting = false;
                continue;
            }
            if (line.StartsWith(';'))
            {
                if (line.StartsWith(";#", StringComparison.Ordinal) && Markup(line[2..]) is { } m)
                {
                    onMarkup(section, m.Key, m.Question, m.Choices, m.Default, number);
                    continue;
                }
                var body = line.TrimStart(';').Trim();
                if (!line.StartsWith(";;", StringComparison.Ordinal) && Option().Match(body) is { Success: true } option)
                {
                    onSetting(section, option.Groups[1].Value, Covering(), number, Unquote(StripComment(option.Groups[2].Value)));
                    afterSetting = blockHasSetting = true;
                    continue;
                }
                if (afterSetting)
                {
                    comment.Clear();   // a comment after settings starts a new topic
                    afterSetting = false;
                }
                if (body.StartsWith("##", StringComparison.Ordinal))
                    continue;
                body = body.TrimStart('*', '#').Trim();
                orphan = "";
                if (body.Length == 0)
                {
                    if (comment.Count > 0 && comment[^1].Length > 0)
                        comment.Add("");
                }
                else
                    comment.Add(body);
                continue;
            }
            var eq = line.IndexOf('=');
            if (eq > 0)
            {
                onSetting(section, line[..eq].Trim(), Covering(), number, null);
                afterSetting = blockHasSetting = true;
            }
        }

        string Covering() => comment.Count > 0 ? Text(comment) : orphan;
    }

    private static string Text(List<string> comment) => string.Join('\n', comment).Trim();

    private static string StripComment(string value)
    {
        var v = value.Trim();
        if (v.StartsWith('"'))
            return v;
        var semi = v.IndexOf(';');
        return (semi >= 0 ? v[..semi] : v).Trim();
    }

    private static string Unquote(string value) =>
        value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value;

    /// <summary>
    /// <c>{Key} {depends} {question} {choices} default</c>, braces nested and quotes respected
    /// (<c>{"http://${Const|BaseHostname"}}</c>); null when the line is not that.
    /// </summary>
    internal static (string Key, string? Question, List<string> Choices, string? Default)? Markup(string text)
    {
        var groups = new List<string>();
        var i = 0;
        while (groups.Count < 4)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i]))
                i++;
            if (i >= text.Length || text[i] != '{')
                return null;
            var start = ++i;
            int depth = 1;
            var quoted = false;
            for (; i < text.Length && depth > 0; i++)
            {
                if (text[i] == '"')
                    quoted = !quoted;
                else if (!quoted && text[i] == '{')
                    depth++;
                else if (!quoted && text[i] == '}')
                    depth--;
            }
            if (depth > 0)
                return null;
            groups.Add(text[start..(i - 1)].Trim());
        }
        if (groups[0].Length == 0)
            return null;
        // A stray '}' before the default: OpenSim.ini.example's BaseURL line has a quote out of place.
        var @default = text[i..].Trim().TrimStart('}').Trim();
        return (groups[0], groups[2].Length > 0 ? groups[2] : null,
            [.. Words(groups[3]).Where(c => c != "*")], @default.Length > 0 ? Unquote(@default) : null);
    }

    /// <summary>Space-separated words, a quoted one kept whole (without its quotes).</summary>
    private static IEnumerable<string> Words(string text)
    {
        var word = new StringBuilder();
        var quoted = false;
        foreach (var c in text)
        {
            if (c == '"')
                quoted = !quoted;
            else if (char.IsWhiteSpace(c) && !quoted)
            {
                if (word.Length > 0)
                    yield return word.ToString();
                word.Clear();
            }
            else
                word.Append(c);
        }
        if (word.Length > 0)
            yield return word.ToString();
    }
}
