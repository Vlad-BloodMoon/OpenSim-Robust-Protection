using System;
using System.Collections.Generic;
using System.Linq;

namespace OpenSim.Robust.Protection;

// UTC fixed windows. Counts attempts, not successful writes: no expensive per-asset lookup.
public sealed class QuotaLedger
{
    public sealed class Counter
    {
        public long Hour { get; set; }
        public long Day { get; set; }
        public long HourBytes { get; set; }
        public long DayBytes { get; set; }
        public long HourCount { get; set; }
        public long DayCount { get; set; }
        public Counter Clone() => (Counter)MemberwiseClone();
    }

    public readonly record struct Limits(long HourBytes, long DayBytes, long HourCount, long DayCount);
    private readonly Dictionary<string, Counter> _counters = new(StringComparer.Ordinal);
    private readonly int _maxKeys;
    private readonly object _gate = new();

    public QuotaLedger(int maxKeys) { _maxKeys = Math.Max(10, maxKeys); }

    private static long Add(long a, long b) => a > long.MaxValue - b ? long.MaxValue : a + b;
    private static bool Exceeds(long value, long limit) => limit > 0 && value > limit;

    // Reserve all dimensions under one lock so parallel uploads cannot exceed a quota unnoticed.
    public string? Record(DateTimeOffset now, long bytes, IReadOnlyList<(string key, Limits limits)> dimensions)
    {
        long hour = now.ToUnixTimeSeconds() / 3600, day = hour / 24;
        lock (_gate)
        {
            string? reason = null;
            foreach (var (key, limits) in dimensions)
            {
                if (!_counters.TryGetValue(key, out var c))
                {
                    if (_counters.Count >= _maxKeys)
                    {
                        foreach (var stale in _counters.Where(p => p.Value.Day < day && !p.Key.StartsWith("global:", StringComparison.Ordinal)).Select(p => p.Key).ToArray())
                            _counters.Remove(stale);
                    }
                    if (_counters.Count >= _maxKeys) { reason ??= "tracking capacity"; continue; }
                    _counters[key] = c = new Counter { Hour = hour, Day = day };
                }
                if (c.Hour != hour) { c.Hour = hour; c.HourBytes = 0; c.HourCount = 0; }
                if (c.Day != day) { c.Day = day; c.DayBytes = 0; c.DayCount = 0; }
                c.HourBytes = Add(c.HourBytes, bytes); c.DayBytes = Add(c.DayBytes, bytes);
                c.HourCount = Add(c.HourCount, 1); c.DayCount = Add(c.DayCount, 1);
                if (Exceeds(c.HourBytes, limits.HourBytes)) reason ??= key + " hourly bytes";
                if (Exceeds(c.DayBytes, limits.DayBytes)) reason ??= key + " daily bytes";
                if (Exceeds(c.HourCount, limits.HourCount)) reason ??= key + " hourly operations";
                if (Exceeds(c.DayCount, limits.DayCount)) reason ??= key + " daily operations";
            }
            return reason;
        }
    }

    public Dictionary<string, Counter> Snapshot(DateTimeOffset now)
    {
        long day = now.ToUnixTimeSeconds() / 86400;
        lock (_gate)
            return _counters.Where(p => p.Value.Day >= day || p.Key.StartsWith("global:", StringComparison.Ordinal))
                .ToDictionary(p => p.Key, p => p.Value.Clone(), StringComparer.Ordinal);
    }

    public void Restore(Dictionary<string, Counter> counters, DateTimeOffset now)
    {
        long day = now.ToUnixTimeSeconds() / 86400;
        lock (_gate)
        {
            foreach (var p in counters.Where(p => p.Value != null && p.Value.Day == day).OrderByDescending(p => p.Key.StartsWith("global:", StringComparison.Ordinal)).Take(_maxKeys))
            {
                var c = p.Value;
                if (c.HourBytes >= 0 && c.DayBytes >= 0 && c.HourCount >= 0 && c.DayCount >= 0)
                    _counters[p.Key] = c.Clone();
            }
        }
    }
}
