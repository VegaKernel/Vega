namespace Vega.Core.Authorization;

// One verifier per address/account pair. Entries survive disconnects, including slot reuse.
internal sealed class LoginAttemptLimiter(AuthenticationOptions options, TimeProvider clock)
{
    private readonly object sync = new();
    private readonly Dictionary<(string, string), Entry> entries = [];
    private readonly TimeSpan cooldown = TimeSpan.FromSeconds(options.LoginCooldownSeconds);
    private const int Capacity = 8192;
    private long? lastCleanup;

    public bool TryBegin((string, string) key)
    {
        lock (sync)
        {
            long now = clock.GetTimestamp();
            if (!entries.TryGetValue(key, out var entry))
            {
                if (entries.Count >= Capacity && (lastCleanup is null || clock.GetElapsedTime(lastCleanup.Value, now) >= TimeSpan.FromSeconds(1)))
                {
                    foreach (var expired in entries.Where(p => !p.Value.Busy && clock.GetElapsedTime(p.Value.LastFailure, now) >= cooldown)
                                 .Select(p => p.Key).ToArray())
                        entries.Remove(expired);
                    lastCleanup = now;
                }
                if (entries.Count >= Capacity) return false;
                entries.Add(key, entry = new());
            }
            if (entry.Busy) return false;
            if (entry.Failures > 0 && clock.GetElapsedTime(entry.LastFailure, now) >= cooldown) entry.Failures = 0;
            if (entry.Failures >= options.MaximumLoginAttempts) return false;
            entry.Busy = true;
            return true;
        }
    }

    public void Finish((string, string) key, bool invalid, bool verified)
    {
        lock (sync)
        {
            var entry = entries[key];
            if (invalid)
            {
                entry.LastFailure = clock.GetTimestamp();
                entry.Failures++;
            }
            entry.Busy = false;
            if (verified || entry.Failures == 0) entries.Remove(key);
        }
    }

    private sealed class Entry
    {
        public int Failures;
        public long LastFailure;
        public bool Busy;
    }
}
