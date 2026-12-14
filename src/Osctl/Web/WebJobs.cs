// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.CommandLine;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Osctl.Cli;
using Osctl.Instances;

namespace Osctl.Web;

/// <summary>A job's record, as kept in /var/lib/osctl/web/jobs/&lt;id&gt;.json and returned by the API.</summary>
public sealed record JobRecord(
    string Id,
    string User,
    string Command,
    IReadOnlyList<string> Args,
    IReadOnlyList<string> Targets,
    string State,
    DateTimeOffset Started,
    DateTimeOffset? Ended = null,
    int? Exit = null,
    string? Title = null,
    IReadOnlyList<JobStep>? Steps = null)
{
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
    public const string Interrupted = "interrupted";

    /// <summary>The command as typed at a shell (secret values masked).</summary>
    public string CommandLine => Steps is { Count: > 1 } ? string.Join(" && ", Steps.Select(s => s.CommandLine)) : Line(Args);

    internal static string Line(IReadOnlyList<string> args) => "osctl " + string.Join(' ', args.Select(Quote));

    private static string Quote(string arg) =>
        arg.Length > 0 && arg.All(c => char.IsLetterOrDigit(c) || "-_.,:/=@+%".Contains(c)) ? arg : $"'{arg.Replace("'", "'\\''")}'";
}

/// <summary>One step of a job of several (a wizard's): its command (secrets masked) and how it went.</summary>
public sealed record JobStep(IReadOnlyList<string> Args, string State, int? Exit = null)
{
    public const string Pending = "pending";
    public const string Running = "running";
    public const string Skipped = "skipped";

    public string CommandLine => JobRecord.Line(Args);
}

/// <summary>Why a job cannot start: a bad request (400), or something it would touch is busy (409).</summary>
public sealed class JobRefused(string message, bool busy = false) : Exception(message)
{
    public bool Busy { get; } = busy;
}

/// <summary>
/// Jobs (PLAN.md "Web UI": every change is a job): each runs one osctl command in-process, as the CLI would, with
/// its output kept in a file and followed live. One job at a time per instance or build; jobs on different ones
/// run side by side. Records and output stay in /var/lib/osctl/web/jobs/ and are pruned (the newest
/// <see cref="Keep"/>, none older than <see cref="KeepDays"/> days).
/// </summary>
public sealed class WebJobs
{
    public const int Keep = 500;
    public const int KeepDays = 30;

    /// <summary>The most output kept in memory for a running job (the file has all of it).</summary>
    private const int MaxMemory = 4 * 1024 * 1024;

    private readonly WebServerOptions options;
    private readonly ILogger logger;
    private readonly string dir;
    private readonly Lock gate = new();
    private readonly Dictionary<string, RunningJob> running = [];

    public WebJobs(WebServerOptions options, ILogger logger)
    {
        this.options = options;
        this.logger = logger;
        dir = Path.Combine(options.Paths.Lib, "web", "jobs");
        if (!Directory.Exists(dir))
            Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute);
        // Jobs that were running when the service last stopped did not finish here.
        foreach (var record in Records().Where(r => r.State == JobRecord.Running))
            Save(record with { State = JobRecord.Interrupted, Ended = File.GetLastWriteTimeUtc(LogFile(record.Id)) });
        Prune();
    }

    public string Dir => dir;

    private string RecordFile(string id) => Path.Combine(dir, id + ".json");

    private string LogFile(string id) => Path.Combine(dir, id + ".log");

    /// <summary>Starts a job, or says why not. <paramref name="input"/>: what the command reads on stdin (a secret).</summary>
    public JobRecord Start(string user, IReadOnlyList<string> args, string? input, bool confirmed) =>
        Start(user, [args], input, confirmed, null);

    /// <summary>
    /// Starts a job of one or more steps (a wizard's), run in order until one fails; or says why not. Every step is
    /// checked first, so a mistake in the last step stops the job before the first runs.
    /// </summary>
    public JobRecord Start(string user, IReadOnlyList<IReadOnlyList<string>> steps, string? input, bool confirmed, string? title)
    {
        var checkedSteps = Check(steps, confirmed);
        if (checkedSteps.FirstOrDefault(c => c.Error is not null) is { } bad)
            throw new JobRefused(steps.Count > 1 ? $"Step {checkedSteps.IndexOf(bad) + 1}: {bad.Error}" : bad.Error!);
        var targets = checkedSteps.SelectMany(c => c.Targets).Distinct().ToList();
        var multi = steps.Count > 1;
        lock (gate)
        {
            foreach (var other in running.Values)
            {
                var clash = targets.FirstOrDefault(t => other.Record.Targets.Any(o => Clash(t, o)));
                if (clash is not null)
                    throw new JobRefused(
                        $"{Describe(clash)} is busy with job {other.Record.Id} ({other.Record.Title ?? other.Record.CommandLine}, started by {other.Record.User}): wait for it to end",
                        busy: true);
            }
            var record = new JobRecord(NewId(), user, multi ? "wizard" : checkedSteps[0].Path, Mask(steps[0]), targets,
                JobRecord.Running, options.Time.GetUtcNow(), Title: title,
                Steps: multi ? [.. steps.Select(a => new JobStep(Mask(a), JobStep.Pending))] : null);
            var job = new RunningJob(record, LogFile(record.Id));
            running[record.Id] = job;
            Save(record);
            logger.LogInformation("Job {Id} by {User}: {Command}", record.Id, user,
                multi ? $"{title ?? "steps"}: {string.Join(" ; ", record.Steps!.Select(x => x.CommandLine))}" : record.CommandLine);
            _ = Task.Run(() => RunAsync(job, steps, input));
            return record;
        }
    }

    /// <summary>A step as checked: the command it runs, what it touches, or why it cannot run.</summary>
    public sealed record CheckedStep(string Path, IReadOnlyList<string> Targets, string? Error);

    /// <summary>Checks steps as <see cref="Start(string, IReadOnlyList{IReadOnlyList{string}}, string?, bool, string?)"/> would, without running anything.</summary>
    public List<CheckedStep> Check(IReadOnlyList<IReadOnlyList<string>> steps, bool confirmed)
    {
        if (steps.Count == 0)
            return [new CheckedStep("", [], "No command given")];
        if (steps.Count > 50)
            return [new CheckedStep("", [], "Too many steps")];
        return [.. steps.Select(args => CheckOne(args, confirmed))];
    }

    private CheckedStep CheckOne(IReadOnlyList<string> args, bool confirmed)
    {
        if (args.Count == 0)
            return new("", [], "No command given");
        foreach (var arg in args)
        {
            if (arg.Length > 4096 || arg.Any(c => c == '\0'))
                return new("", [], "An argument is too long or has a NUL in it");
            // --root would reach outside this machine's osctl; '@file' would be read as a response file.
            if (arg == "--root" || arg.StartsWith("--root=", StringComparison.Ordinal) || arg.StartsWith('@'))
                return new("", [], $"'{arg}' cannot be given from the web interface");
        }
        var parse = CliApp.Build(CliEnvironment.Console()).Parse([.. args]);
        var path = PathOf(parse.CommandResult);
        var command = WebCommandCatalog.Find(options.Settings, path);
        if (command is null)
            return new(path, [], path.Length == 0 ? "No command given" : $"'osctl {path}' cannot be run from the web interface");
        if (parse.Errors.Count > 0)
            return new(path, [], string.Join("; ", parse.Errors.Select(e => e.Message)));
        if (command.NeedsRoot)
            return new(path, [], $"'osctl {path}' needs root: run it on the server as 'sudo osctl {string.Join(' ', args)}'");
        if (command.Destructive && !confirmed)
            return new(path, [], $"'osctl {path}' changes or removes things that cannot be put back: confirm it first");
        return new(path, command.Changes ? Targets(path, parse) : [], null);
    }

    private async Task RunAsync(RunningJob job, IReadOnlyList<IReadOnlyList<string>> steps, string? input)
    {
        var exit = 0;
        var multi = steps.Count > 1;
        var stepStates = job.Record.Steps?.ToList();
        var failedAt = -1;
        for (var i = 0; i < steps.Count; i++)
        {
            if (multi)
            {
                stepStates![i] = stepStates[i] with { State = JobStep.Running };
                job.Update(job.Record with { Steps = [.. stepStates] });
                job.Writer.WriteLine($"{(i > 0 ? "\n" : "")}==> Step {i + 1} of {steps.Count}: {stepStates[i].CommandLine}");
            }
            try
            {
                var env = options.Environment(job.Writer, job.Writer) with { Input = new StringReader(input ?? "") };
                exit = await CliApp.RunAsync([.. steps[i], "--root", options.Paths.Root], env, job.Cancel.Token);
            }
            catch (OperationCanceledException)
            {
                exit = -1;
            }
            catch (Exception e)
            {
                job.Writer.WriteLine($"osctl: unexpected error: {e.Message}");
                logger.LogError(e, "Job {Id} failed", job.Record.Id);
                exit = CliApp.ExitError;
            }
            if (job.Cancel.IsCancellationRequested && exit == 0)
                exit = -1;
            if (multi)
            {
                stepStates![i] = stepStates[i] with
                {
                    State = job.Cancel.IsCancellationRequested ? JobRecord.Cancelled : exit == 0 ? JobRecord.Succeeded : JobRecord.Failed,
                    Exit = exit,
                };
                job.Update(job.Record with { Steps = [.. stepStates] });
            }
            if (exit != 0)
            {
                failedAt = i;
                break;
            }
        }
        var state = job.Cancel.IsCancellationRequested ? JobRecord.Cancelled : exit == 0 ? JobRecord.Succeeded : JobRecord.Failed;
        if (state == JobRecord.Cancelled)
            job.Writer.WriteLine("(cancelled)");
        if (multi && failedAt >= 0)
        {
            for (var i = failedAt + 1; i < steps.Count; i++)
                stepStates![i] = stepStates[i] with { State = JobStep.Skipped };
            job.Writer.WriteLine();
            job.Writer.WriteLine($"==> Stopped at step {failedAt + 1} of {steps.Count}.");
            job.Writer.WriteLine(failedAt == 0 ? "Nothing was done." : $"Done: {string.Join("; ", stepStates!.Take(failedAt).Select(x => x.CommandLine))}");
            job.Writer.WriteLine($"Not done: {string.Join("; ", stepStates!.Skip(failedAt).Select(x => x.CommandLine))}");
        }
        else if (multi)
        {
            job.Writer.WriteLine();
            job.Writer.WriteLine($"==> All {steps.Count} steps done.");
        }
        var record = job.Record with { State = state, Ended = options.Time.GetUtcNow(), Exit = exit, Steps = stepStates };
        lock (gate)
        {
            Save(record);
            job.Finish(record);
            running.Remove(record.Id);
        }
        logger.LogInformation("Job {Id} {State} (exit {Exit})", record.Id, state, exit);
        Prune();
    }

    /// <summary>Asks a running job to stop; false when it is not running.</summary>
    public bool Cancel(string id)
    {
        lock (gate)
        {
            if (!running.TryGetValue(id, out var job))
                return false;
            job.Cancel.Cancel();
            return true;
        }
    }

    /// <summary>Stops every running job (the service is stopping: their processes must not be left behind).</summary>
    public void CancelAll()
    {
        lock (gate)
        {
            foreach (var job in running.Values)
                job.Cancel.Cancel();
        }
    }

    public JobRecord? Find(string id)
    {
        if (!IsId(id))
            return null;
        lock (gate)
        {
            if (running.TryGetValue(id, out var job))
                return job.Record;
        }
        return Load(RecordFile(id));
    }

    /// <summary>The newest jobs first.</summary>
    public IReadOnlyList<JobRecord> List(int max = 100)
    {
        var list = Records().OrderByDescending(r => r.Id, StringComparer.Ordinal).Take(max).ToList();
        lock (gate)
        {
            for (var i = 0; i < list.Count; i++)
                if (running.TryGetValue(list[i].Id, out var job))
                    list[i] = job.Record;
        }
        return list;
    }

    /// <summary>
    /// The job's output from character <paramref name="from"/>: what there is now, where to read next, and whether
    /// the job has ended (so nothing more will come). Waits up to <paramref name="wait"/> for more while it runs.
    /// </summary>
    public async Task<(string Text, long Next, JobRecord Record)?> ReadAsync(string id, long from, TimeSpan wait, CancellationToken ct)
    {
        RunningJob? job;
        lock (gate)
            running.TryGetValue(id, out job);
        if (job is not null)
            return await job.ReadAsync(from, wait, ct);
        if (Find(id) is not { } record)
            return null;
        var text = File.Exists(LogFile(id)) ? await File.ReadAllTextAsync(LogFile(id), ct) : "";
        from = Math.Clamp(from, 0, text.Length);
        return (text[(int)from..], text.Length, record);
    }

    private IEnumerable<JobRecord> Records() =>
        Directory.EnumerateFiles(dir, "*.json").Select(Load).OfType<JobRecord>();

    private static JobRecord? Load(string file)
    {
        try
        {
            return JsonSerializer.Deserialize<JobRecord>(File.ReadAllText(file), WebServer.Json);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void Save(JobRecord record)
    {
        var file = RecordFile(record.Id);
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(record, WebServer.Json));
        File.Move(file + ".tmp", file, overwrite: true);
    }

    private void Prune()
    {
        try
        {
            var cutoff = options.Time.GetUtcNow().AddDays(-KeepDays);
            HashSet<string> busy;
            lock (gate)
                busy = [.. running.Keys];
            var old = Records().Where(r => !busy.Contains(r.Id)).OrderByDescending(r => r.Id, StringComparer.Ordinal)
                .Select((r, i) => (r, i)).Where(x => x.i >= Keep || (x.r.Ended ?? x.r.Started) < cutoff).Select(x => x.r.Id);
            foreach (var id in old.ToList())
            {
                File.Delete(RecordFile(id));
                File.Delete(LogFile(id));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Could not prune old jobs in {Dir}: {Message}", dir, e.Message);
        }
    }

    private string NewId() =>
        $"{options.Time.GetUtcNow():yyyyMMdd-HHmmss}-{Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(3))}";

    private static bool IsId(string id) => id.Length is > 0 and <= 40 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    internal static string PathOf(System.CommandLine.Parsing.CommandResult result)
    {
        var names = new List<string>();
        for (var r = result; r is not null && r.Command is not RootCommand; r = r.Parent as System.CommandLine.Parsing.CommandResult)
            names.Insert(0, r.Command.Name);
        return string.Join(' ', names);
    }

    /// <summary>The arguments with secret option values replaced, as kept in the record and shown.</summary>
    internal static List<string> Mask(IReadOnlyList<string> args)
    {
        var shown = new List<string>(args);
        for (var i = 0; i < shown.Count; i++)
        {
            var eq = shown[i].IndexOf('=');
            if (eq > 0 && WebCommandCatalog.IsSecret(shown[i][..eq]))
                shown[i] = shown[i][..eq] + "=********";
            else if (WebCommandCatalog.IsSecret(shown[i]) && i + 1 < shown.Count)
                shown[++i] = "********";
        }
        return shown;
    }

    /// <summary>
    /// What a command changes, for one-job-at-a-time: "instance:NAME", "build:NAME", "instance:*" / "build:*" for
    /// all of them, or "osctl" for settings that belong to no instance or build.
    /// </summary>
    internal List<string> Targets(string path, ParseResult parse)
    {
        var words = path.Split(' ');
        var values = parse.CommandResult.Children.OfType<System.CommandLine.Parsing.ArgumentResult>()
            .ToDictionary(a => a.Argument.Name, a => a.Tokens.Select(t => t.Value).ToList());
        var targets = new List<string>();
        void Add(string kind, IEnumerable<string> names) => targets.AddRange(names.Select(n => $"{kind}:{n}"));
        var options = parse.CommandResult.Children.OfType<System.CommandLine.Parsing.OptionResult>()
            .ToDictionary(o => o.Option.Name, o => o.Tokens.Select(t => t.Value).ToList());

        switch (words[0])
        {
            case "build":
                var builds = values.GetValueOrDefault("name") ?? values.GetValueOrDefault("names") ?? [];
                if (builds.Count == 0)
                    targets.Add("build:*");
                Add("build", builds);
                break;
            case "addon" or "configset":
                // The add-on catalog and config sets' downloads: osctl's own files, no instance's.
                break;
            case "grid":
                // A grid's commands reach its Robust instance and all its simulators.
                targets.Add("instance:*");
                break;
            case "region":
                if (words.Length > 1 && words[1] == "defaults")
                {
                    Add("instance", options.GetValueOrDefault("--instance") ?? []);
                    break;
                }
                var given = options.GetValueOrDefault("--instance") ?? [];
                Add("instance", given);
                // A region named without --instance locks its instance; one that does not exist yet, itself.
                if (given.Count == 0)
                    foreach (var region in values.GetValueOrDefault("region") ?? [])
                        targets.Add(InstanceOf(region) is { } owner ? $"instance:{owner}" : $"region:{region}");
                Add("instance", options.GetValueOrDefault("--to") ?? []);
                break;
            default:
                var named = new List<string>();
                foreach (var key in new[] { "name", "names", "instance", "instances" })
                    named.AddRange(values.GetValueOrDefault(key) ?? []);
                named.AddRange(options.GetValueOrDefault("--instance") ?? []);
                if (named.Count > 0)
                    Add("instance", named);
                else if (values.ContainsKey("names") || parse.CommandResult.Command.Arguments.Any(a => a.Name is "names" or "instances"))
                    targets.Add("instance:*");
                break;
        }
        if (targets.Count == 0)
            targets.Add("osctl");
        return [.. targets.Distinct()];
    }

    private string? InstanceOf(string region)
    {
        try
        {
            var store = new InstanceStore(options.Paths);
            foreach (var name in store.Names())
                if (store.Regions(name).Any(r => string.Equals(r.Name, region, StringComparison.OrdinalIgnoreCase)))
                    return name;
        }
        catch (Exception e) when (e is OsctlException or IOException)
        {
        }
        return null;
    }

    internal static bool Clash(string a, string b)
    {
        if (a == b)
            return true;
        var (ka, na) = Split(a);
        var (kb, nb) = Split(b);
        return ka == kb && (na == "*" || nb == "*");
    }

    private static (string Kind, string Name) Split(string target) =>
        target.IndexOf(':') is var i and >= 0 ? (target[..i], target[(i + 1)..]) : (target, "");

    private static string Describe(string target) => Split(target) switch
    {
        ("instance", "*") => "Every instance",
        ("build", "*") => "Every build",
        ("instance", var n) => $"Instance '{n}'",
        ("build", var n) => $"Build '{n}'",
        ("region", var n) => $"Region '{n}'",
        _ => "osctl's settings",
    };

    /// <summary>A job while it runs: its output (to the file and memory), and who is waiting for more.</summary>
    private sealed class RunningJob
    {
        private readonly Lock gate = new();
        private readonly StringBuilder text = new();
        private long dropped;
        private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public RunningJob(JobRecord record, string logFile)
        {
            Record = record;
            Writer = new JobWriter(this, new StreamWriter(logFile, append: false, new UTF8Encoding(false)) { AutoFlush = true });
        }

        public JobRecord Record { get; private set; }

        public JobWriter Writer { get; }

        public CancellationTokenSource Cancel { get; } = new();

        public void Append(string value)
        {
            TaskCompletionSource wake;
            lock (gate)
            {
                text.Append(value);
                if (text.Length > MaxMemory)
                {
                    var cut = text.Length - MaxMemory / 2;
                    text.Remove(0, cut);
                    dropped += cut;
                }
                wake = changed;
                changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            wake.TrySetResult();
        }

        /// <summary>A new state while it runs (a step started or ended): readers waiting are told.</summary>
        public void Update(JobRecord record)
        {
            TaskCompletionSource wake;
            lock (gate)
            {
                Record = record;
                wake = changed;
                changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            wake.TrySetResult();
        }

        public void Finish(JobRecord record)
        {
            Writer.Close();
            TaskCompletionSource wake;
            lock (gate)
            {
                Record = record;
                wake = changed;
            }
            wake.TrySetResult();
        }

        public async Task<(string Text, long Next, JobRecord Record)> ReadAsync(long from, TimeSpan wait, CancellationToken ct)
        {
            Task waitFor;
            lock (gate)
            {
                var end = dropped + text.Length;
                if (from < end || Record.State != JobRecord.Running)
                    return Take(from);
                waitFor = changed.Task;
            }
            try
            {
                await waitFor.WaitAsync(wait, ct);
            }
            catch (TimeoutException)
            {
            }
            lock (gate)
                return Take(from);
        }

        private (string, long, JobRecord) Take(long from)
        {
            var end = dropped + text.Length;
            from = Math.Clamp(from, dropped, end);
            return (text.ToString((int)(from - dropped), (int)(end - from)), end, Record);
        }
    }

    /// <summary>The job's stdout and stderr together: to its log file and to readers.</summary>
    private sealed class JobWriter(RunningJob job, StreamWriter file) : TextWriter
    {
        private readonly Lock gate = new();
        private bool closed;

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value) => Write(value.ToString());

        public override void Write(string? value)
        {
            if (string.IsNullOrEmpty(value))
                return;
            lock (gate)
            {
                if (!closed)
                    file.Write(value);
            }
            job.Append(value);
        }

        public override void Write(char[] buffer, int index, int count) => Write(new string(buffer, index, count));

        public override Task WriteAsync(string? value)
        {
            Write(value);
            return Task.CompletedTask;
        }

        public override Task WriteAsync(char value)
        {
            Write(value);
            return Task.CompletedTask;
        }

        public override Task WriteLineAsync(string? value)
        {
            WriteLine(value);
            return Task.CompletedTask;
        }

        public override void Close()
        {
            lock (gate)
            {
                if (closed)
                    return;
                closed = true;
                file.Dispose();
            }
        }

        protected override void Dispose(bool disposing)
        {
            // The command's writers are not ours to close: the job closes this when it ends.
        }
    }
}
