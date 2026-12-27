using System;
using System.Collections.Generic;
using System.Linq;

namespace OpenSim.Robust.Protection;

// Per observed IP, with a window that starts on its first admitted attempt.
// Reservations occur atomically, before the backend call.
public sealed class TransferLedger
{
    public sealed class State
    {
        public long WindowStart { get; set; }
        public long MainBytes { get; set; }
        public long BlockUntil { get; set; }
        public long ReserveStart { get; set; }
        public long ReserveBytes { get; set; }
        public long LastSeen { get; set; }
        public State Clone() => (State)MemberwiseClone();
    }

    public enum Disposition { Main, InteractiveReserve, Refused }
    public readonly record struct Decision(Disposition Result, bool NewBlock, long BlockUntil, string Reason);
    public readonly record struct Policy(long MainBytes, long WindowSeconds, long BlockSeconds, long ReserveBytes, long ReserveWindowSeconds);
    private readonly Dictionary<string, State> _states = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly Policy _policy;
    private readonly int _maxSources;

    public TransferLedger(Policy policy, int maxSources = 50000)
    {
        if (policy.MainBytes < 0 || policy.ReserveBytes < 0 || policy.WindowSeconds < 1 || policy.BlockSeconds < 0 || policy.ReserveWindowSeconds < 1)
            throw new ArgumentOutOfRangeException(nameof(policy));
        _policy = policy;
        _maxSources = Math.Max(1, maxSources);
    }

    // Stock OAR/IAR assets have zero creator. Viewer uploads normally have a nonzero
    // creator. This is a hint, not an authenticated user identity.
    public static bool InteractiveCandidate(string? creator, string? name) =>
        Guid.TryParse(creator, out var id) && id != Guid.Empty &&
        !string.Equals(name?.Trim(), "From IAR", StringComparison.OrdinalIgnoreCase);

    private bool Expired(State s, long now) =>
        s.BlockUntil <= now && now - s.LastSeen >= Math.Max(_policy.WindowSeconds, _policy.ReserveWindowSeconds);

    public Decision Record(string source, long bytes, bool interactive, DateTimeOffset time)
    {
        if (bytes < 0) throw new ArgumentOutOfRangeException(nameof(bytes));
        if (_policy.MainBytes == 0) return new(Disposition.Main, false, 0, "disabled");
        long now = time.ToUnixTimeSeconds();
        lock (_gate)
        {
            if (!_states.TryGetValue(source, out var s))
            {
                if (_states.Count >= _maxSources)
                {
                    foreach (var key in _states.Where(x => Expired(x.Value, now)).Select(x => x.Key).ToArray())
                        _states.Remove(key);
                }
                if (_states.Count >= _maxSources) return new(Disposition.Refused, false, 0, "source tracking limit");
                _states[source] = s = new State { WindowStart = now };
            }
            s.LastSeen = Math.Max(now, s.LastSeen);
            bool newBlock = false;
            if (now >= s.BlockUntil)
            {
                if (now - s.WindowStart >= _policy.WindowSeconds)
                {
                    s.WindowStart = now;
                    s.MainBytes = 0;
                }
                if (bytes <= _policy.MainBytes - Math.Min(s.MainBytes, _policy.MainBytes))
                {
                    s.MainBytes += bytes;
                    return new(Disposition.Main, false, 0, "within transfer budget");
                }
                // Refuse the bulk stream without extending cooldown on every retry.
                // With zero explicit cooldown, hold until the main window expires.
                s.BlockUntil = _policy.BlockSeconds == 0
                    ? Math.Max(now + 1, s.WindowStart + _policy.WindowSeconds)
                    : now + _policy.BlockSeconds;
                newBlock = true;
            }

            // Do not whitelist texture/mesh types: archives can carry those too.
            // Admit only plausible interactive writes and cap the separate allowance.
            // The allowance is shared across the same IP, not reset by repeated blocks.
            if (interactive && _policy.ReserveBytes > 0)
            {
                if (s.ReserveStart == 0 || now - s.ReserveStart >= _policy.ReserveWindowSeconds)
                {
                    s.ReserveStart = now;
                    s.ReserveBytes = 0;
                }
                if (bytes <= _policy.ReserveBytes - Math.Min(s.ReserveBytes, _policy.ReserveBytes))
                {
                    s.ReserveBytes += bytes;
                    return new(Disposition.InteractiveReserve, newBlock, s.BlockUntil, "bounded interactive allowance");
                }
            }
            return new(Disposition.Refused, newBlock, s.BlockUntil, interactive ? "interactive allowance exhausted or disabled" : "bulk transfer blocked");
        }
    }

    public Dictionary<string, State> Snapshot(DateTimeOffset time)
    {
        long now = time.ToUnixTimeSeconds();
        lock (_gate)
        {
            foreach (var key in _states.Where(x => Expired(x.Value, now)).Select(x => x.Key).ToArray())
                _states.Remove(key);
            return _states.ToDictionary(x => x.Key, x => x.Value.Clone(), StringComparer.Ordinal);
        }
    }

    public void Restore(Dictionary<string, State> states, DateTimeOffset time)
    {
        long now = time.ToUnixTimeSeconds();
        lock (_gate)
        {
            foreach (var entry in states.Where(x => x.Value != null && !Expired(x.Value, now)).OrderByDescending(x => x.Value.LastSeen).Take(_maxSources))
            {
                var s = entry.Value;
                if (s.MainBytes >= 0 && s.ReserveBytes >= 0 && s.BlockUntil >= 0)
                    _states[entry.Key] = s.Clone();
            }
        }
    }
}
