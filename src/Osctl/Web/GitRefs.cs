// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using Osctl.Processes;

namespace Osctl.Web;

/// <summary>A repository as 'git ls-remote' sees it: whether it answers, its default branch, branches and tags.</summary>
public sealed record GitRefsView(string Repository, string? DefaultBranch, IReadOnlyList<string> Branches, IReadOnlyList<string> Tags);

/// <summary>
/// Looks at a git repository before a wizard uses it (#15: a build's repository, an add-on's), with 'git ls-remote'
/// (no clone). Only URLs git fetches over the network (https, ssh, git) and absolute local paths; git never asks for
/// a password here.
/// </summary>
public static class GitRefs
{
    public static async Task<GitRefsView> ListAsync(IProcessRunner runner, string repository, CancellationToken ct)
    {
        repository = repository.Trim();
        var ok = repository.Length is > 0 and <= 512 && !repository.Any(char.IsControl) && !repository.StartsWith('-')
            && (repository.StartsWith("https://", StringComparison.Ordinal) || repository.StartsWith("http://", StringComparison.Ordinal)
                || repository.StartsWith("ssh://", StringComparison.Ordinal) || repository.StartsWith("git://", StringComparison.Ordinal)
                || System.Text.RegularExpressions.Regex.IsMatch(repository, @"^[\w.-]+@[\w.-]+:[\w./~-]+$")
                || (repository.StartsWith('/') && !repository.Contains("..", StringComparison.Ordinal)));
        if (!ok)
            throw new OsctlException("Give the repository as an https://, ssh:// or git@host:path URL, or an absolute path on this machine");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        ProcessResult result;
        try
        {
            result = await runner.RunAsync("git", ["ls-remote", "--symref", "--", repository], new ProcessRunOptions(
                Environment: new Dictionary<string, string>
                {
                    ["GIT_TERMINAL_PROMPT"] = "0",
                    ["GIT_SSH_COMMAND"] = "ssh -o BatchMode=yes -o ConnectTimeout=15",
                }), timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new OsctlException($"{repository} did not answer within 30 seconds");
        }
        if (result.NotFound)
            throw new OsctlException("git is not installed");
        if (!result.Succeeded)
        {
            var why = result.StandardError.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            throw new OsctlException($"{repository} is not a git repository osctl can read{(why is null ? "" : $": {why}")}");
        }
        return Parse(repository, result.StandardOutput);
    }

    internal static GitRefsView Parse(string repository, string output)
    {
        string? head = null;
        var branches = new List<string>();
        var tags = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("ref: refs/heads/", StringComparison.Ordinal) && line.EndsWith("\tHEAD", StringComparison.Ordinal))
            {
                head = line["ref: refs/heads/".Length..line.IndexOf('\t')];
                continue;
            }
            var parts = line.Split('\t');
            if (parts.Length != 2)
                continue;
            if (parts[1].StartsWith("refs/heads/", StringComparison.Ordinal))
                branches.Add(parts[1]["refs/heads/".Length..]);
            else if (parts[1].StartsWith("refs/tags/", StringComparison.Ordinal))
                tags.Add(parts[1]["refs/tags/".Length..].Replace("^{}", "", StringComparison.Ordinal));
        }
        return new GitRefsView(repository, head, branches, [.. tags.Reverse().Take(50)]);
    }
}
