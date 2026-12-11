// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;

namespace Osctl.Web;

/// <summary>
/// Throttles logins (as SpatialAudioServer's admin UI): after <see cref="MaxFailures"/> failures from one address
/// within the window, that address is refused until the window has passed since its last failure; after
/// <see cref="MaxFailuresOverall"/> failures from anywhere within the window, everyone is (a guesser spread over many
/// addresses). Old entries are dropped, so the table cannot grow without bound.
/// </summary>
public sealed class LoginThrottle(TimeProvider time)
{
    public const int MaxFailures = 5;
    public const int MaxFailuresOverall = 30;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, (int Count, DateTimeOffset Last)> failures = new();
    private readonly Queue<DateTimeOffset> recent = new();

    public bool Blocked(string address)
    {
        var now = time.GetUtcNow();
        lock (recent)
        {
            Expire(now);
            if (recent.Count >= MaxFailuresOverall)
                return true;
        }
        return failures.TryGetValue(address, out var f) && f.Count >= MaxFailures && now - f.Last < Window;
    }

    public void Failed(string address)
    {
        var now = time.GetUtcNow();
        failures.AddOrUpdate(address, _ => (1, now), (_, f) => (now - f.Last < Window ? f.Count + 1 : 1, now));
        lock (recent)
        {
            recent.Enqueue(now);
            Expire(now);
        }
        if (failures.Count > 1000)
        {
            foreach (var (key, f) in failures)
            {
                if (now - f.Last >= Window)
                    failures.TryRemove(key, out _);
            }
        }
    }

    public void Succeeded(string address) => failures.TryRemove(address, out _);

    private void Expire(DateTimeOffset now)
    {
        while (recent.Count > 0 && now - recent.Peek() >= Window)
            recent.Dequeue();
    }
}
