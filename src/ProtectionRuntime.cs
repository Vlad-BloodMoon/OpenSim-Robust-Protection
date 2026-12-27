using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using log4net;
using Nini.Config;

namespace OpenSim.Robust.Protection;

internal sealed class ProtectionRuntime
{
    private static readonly ILog Log = LogManager.GetLogger("OpenSim.Robust.Protection");
    private static readonly object Init = new();
    private static ProtectionRuntime? Instance;
    private readonly TransferLedger _ledger;
    private readonly bool _monitor, _logViolations, _persist, _logStats;
    private readonly string _statePath;
    private readonly object _maintenanceGate = new();
    private readonly object _logGate = new();
    private Timer? _timer;
    private long _nextAlert, _nextStats;
    private readonly int _statsMinutes;
    public bool Enabled { get; }

    public static ProtectionRuntime Get(IConfigSource robustConfig)
    {
        lock (Init) return Instance ??= new ProtectionRuntime(robustConfig);
    }

    private ProtectionRuntime(IConfigSource robustConfig)
    {
        var bootstrap = robustConfig.Configs["RobustProtection"];
        string file = bootstrap?.GetString("ConfigFile", "RobustProtection.ini") ?? "RobustProtection.ini";
        IConfig? c = File.Exists(file) ? new IniConfigSource(file).Configs["RobustProtection"] : null;
        if (c == null) Log.Warn("[ROBUST PROTECTION] Missing configuration section/file; protection disabled.");
        bool B(string name, bool fallback) => c?.GetBoolean(name, fallback) ?? fallback;
        // Reject negative values, rather than silently making a typo disable protection.
        int N(string name, int fallback)
        {
            int value = c?.GetInt(name, fallback) ?? fallback;
            if (value < 0) throw new ArgumentOutOfRangeException(name, "Must not be negative");
            return value;
        }
        string S(string name, string fallback) => c?.GetString(name, fallback) ?? fallback;
        long gb = N("MaxUploadGB", 20);
        Enabled = c != null && B("Enabled", true) && gb > 0;
        _monitor = B("MonitorOnly", true);
        _logViolations = B("LogViolations", true);
        _logStats = B("LogStatistics", true);
        _statsMinutes = Math.Max(1, N("StatisticsIntervalMinutes", 15));
        _persist = B("PersistCounters", true);
        _statePath = Path.GetFullPath(S("StateFile", "robust-transfer-state.json"));
        var policy = new TransferLedger.Policy(
            gb * 1073741824L, Math.Max(1, N("TimeWindowMinutes", 60)) * 60L,
            N("BlockDurationMinutes", 60) * 60L,
            N("InteractiveAllowanceMB", 1024) * 1048576L,
            Math.Max(1, N("InteractiveWindowMinutes", 60)) * 60L);
        _ledger = new TransferLedger(policy, Math.Max(1, N("MaxTrackedIPs", 50000)));
        if (!Enabled) { Log.Info("[ROBUST PROTECTION] Transfer protection disabled."); return; }
        if (_persist && File.Exists(_statePath))
        {
            try
            {
                var saved = JsonSerializer.Deserialize<Dictionary<string, TransferLedger.State>>(File.ReadAllText(_statePath));
                if (saved != null) _ledger.Restore(saved, DateTimeOffset.UtcNow);
            }
            catch (Exception e)
            {
                Log.Error("[ROBUST PROTECTION] Unable to restore transfer counters.", e);
                if (!_monitor) throw new InvalidOperationException("Cannot restore counters in enforcement mode.", e);
            }
        }
        // Old alpha has a different config and inventory connector; refuse accidental
        // v0.1 policy reuse in enforcement mode. Monitor-only always remains non-blocking.
        if (c!.GetString("MaxAssetUploadMBPerIPPerHour", "") != "" || c.GetString("MaxInventoryWritesPerAvatarPerHour", "") != "")
        {
            Log.Warn("[ROBUST PROTECTION] Old alpha settings detected; replace RobustProtection.ini with the v0.2 example.");
            if (!_monitor) throw new InvalidOperationException("Use the new v0.2 configuration before enforcement.");
        }
        Log.Info($"[ROBUST PROTECTION] Transfer guard started; monitor-only={_monitor}, max={gb} GiB per IP, window={policy.WindowSeconds / 60} min, cooldown={policy.BlockSeconds / 60} min, interactive allowance={policy.ReserveBytes / 1048576} MiB per {policy.ReserveWindowSeconds / 60} min.");
        Maintenance();
        int seconds = Math.Clamp(N("MaintenanceIntervalSeconds", 30), 5, 3600);
        _timer = new Timer(_ => Maintenance(), null, TimeSpan.FromSeconds(seconds), TimeSpan.FromSeconds(seconds));
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { lock (_maintenanceGate) Save(); };
    }

    public bool Admit(string ip, long bytes, bool interactive)
    {
        if (!Enabled) return true;
        var d = _ledger.Record(ip, bytes, interactive, DateTimeOffset.UtcNow);
        if (_logViolations && (d.NewBlock || d.Result == TransferLedger.Disposition.Refused))
        {
            lock (_logGate)
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (d.NewBlock || now >= _nextAlert)
                {
                    _nextAlert = now + 5;
                    string until = d.BlockUntil > 0 ? DateTimeOffset.FromUnixTimeSeconds(d.BlockUntil).ToString("O") : "n/a";
                    Log.Warn($"[ROBUST PROTECTION] {(_monitor ? "MONITOR" : "ENFORCE")} IP={ip}, decision={d.Result}, reason={d.Reason}, bytes={bytes}, blocked-until={until}");
                }
            }
        }
        return _monitor || d.Result != TransferLedger.Disposition.Refused;
    }

    private void Maintenance()
    {
        if (!Monitor.TryEnter(_maintenanceGate)) return;
        try
        {
            Save();
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (_logStats && now >= _nextStats)
            {
                _nextStats = now + _statsMinutes * 60L;
                var snapshot = _ledger.Snapshot(DateTimeOffset.UtcNow);
                Log.Info($"[ROBUST PROTECTION] tracked IPs={snapshot.Count}, bulk-blocked IPs={snapshot.Count(x => x.Value.BlockUntil > now)}");
                foreach (var entry in snapshot.OrderByDescending(x => x.Value.MainBytes).Take(5))
                    Log.Info($"[ROBUST PROTECTION] IP={entry.Key}, main-window bytes={entry.Value.MainBytes}, reserve-window bytes={entry.Value.ReserveBytes}, blocked={(entry.Value.BlockUntil > now)}");
            }
        }
        finally { Monitor.Exit(_maintenanceGate); }
    }

    private void Save()
    {
        if (!_persist || !Enabled) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
            string temp = _statePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_ledger.Snapshot(DateTimeOffset.UtcNow)));
            File.Move(temp, _statePath, true);
        }
        catch (Exception e) { Log.Error("[ROBUST PROTECTION] Transfer counter persistence failed: " + e.Message); }
    }
}
