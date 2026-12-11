// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using Osctl.Instances;
using Osctl.Running;

namespace Osctl.Web;

/// <summary>What the web interface shows of a log: the last lines, or the lines matching a search.</summary>
public sealed record LogView(string Instance, string Kind, string File, bool Exists, long Size, long Position,
    IReadOnlyList<LogLine> Lines, bool Truncated);

/// <summary>A line and its number in the file (0 when only the end of a large file was read).</summary>
public sealed record LogLine(long Number, string Text);

/// <summary>
/// The logs 'osctl logs' shows, read for the web interface: only the end of a large file, a search through all of
/// it, and what was added after a position (for live follow). ANSI colour codes are removed.
/// </summary>
public sealed class LogFiles(InstanceStore store)
{
    public static readonly string[] Kinds = ["opensim", "console", "runner"];

    /// <summary>How much of the end of a file a tail reads at most.</summary>
    public const int TailBytes = 4 * 1024 * 1024;

    public const int MaxLines = 5000;

    public string Path(string instance, string kind)
    {
        var definition = store.Load(instance);
        return kind switch
        {
            "console" => store.ConsoleLog(definition.Name),
            "runner" => System.IO.Path.Combine(store.LogDir(definition.Name), "runner.log"),
            "opensim" => System.IO.Path.Combine(store.LogDir(definition.Name), definition.IsRobust ? "Robust.log" : "OpenSim.log"),
            _ => throw new OsctlException($"'{kind}' is not a log: expected {string.Join(", ", Kinds)}"),
        };
    }

    public LogView Tail(string instance, string kind, int lines)
    {
        lines = Math.Clamp(lines, 1, MaxLines);
        var file = Path(instance, kind);
        if (!File.Exists(file))
            return new(instance, kind, file, false, 0, 0, [], false);
        using var stream = Open(file);
        var size = stream.Length;
        var start = Math.Max(0, size - TailBytes);
        stream.Position = start;
        var text = ReadToEnd(stream);
        var all = text.Split('\n');
        // The last element is what follows the final newline (usually empty); a partial first line is dropped.
        var complete = all[..^1];
        if (start > 0 && complete.Length > 0)
            complete = complete[1..];
        var shown = complete.TakeLast(lines).Select(l => new LogLine(0, l.TrimEnd('\r'))).ToList();
        return new(instance, kind, file, true, size, size, shown, start > 0 || complete.Length > lines);
    }

    /// <summary>The last <paramref name="max"/> lines containing <paramref name="query"/> (ignoring case), with their numbers.</summary>
    public LogView Search(string instance, string kind, string query, int max)
    {
        max = Math.Clamp(max, 1, MaxLines);
        var file = Path(instance, kind);
        if (!File.Exists(file))
            return new(instance, kind, file, false, 0, 0, [], false);
        using var stream = Open(file);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var found = new Queue<LogLine>();
        var dropped = false;
        long number = 0;
        while (reader.ReadLine() is { } line)
        {
            number++;
            var clean = InstanceRunner.StripAnsi(line);
            if (!clean.Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;
            found.Enqueue(new LogLine(number, clean));
            if (found.Count > max)
            {
                found.Dequeue();
                dropped = true;
            }
        }
        return new(instance, kind, file, true, stream.Length, stream.Length, [.. found], dropped);
    }

    /// <summary>
    /// What was added after <paramref name="position"/>, and the new position. A file that got shorter (rotated or
    /// truncated) is read from its start.
    /// </summary>
    public static (string Text, long Position) ReadFrom(string file, long position)
    {
        if (!File.Exists(file))
            return ("", 0);
        using var stream = Open(file);
        if (stream.Length < position)
            position = 0;
        if (stream.Length - position > TailBytes)
            position = stream.Length - TailBytes;
        stream.Position = position;
        var raw = new byte[stream.Length - position];
        stream.ReadExactly(raw);
        // Hand out whole lines only; the rest comes next time.
        var end = Array.LastIndexOf(raw, (byte)'\n');
        if (end < 0)
            return ("", position);
        return (InstanceRunner.StripAnsi(Encoding.UTF8.GetString(raw, 0, end + 1)), position + end + 1);
    }

    private static FileStream Open(string file) =>
        new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static string ReadToEnd(Stream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        return InstanceRunner.StripAnsi(reader.ReadToEnd());
    }
}
