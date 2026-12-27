using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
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
    private readonly QuotaLedger _ledger;
    private readonly QuotaLedger.Limits _assetIp, _assetGlobal, _invOwner, _invIp, _invGlobal;
    private readonly long _single, _minFreeBytes;
    private readonly int _minInodes;
    private readonly bool _monitor, _logViolations, _persist, _logStats;
    private readonly string _statePath, _storagePath, _expectedMount;
    private readonly HashSet<string> _exempt;
    private readonly object _maintenanceGate = new();
    private readonly object _logGate = new();
    private Timer? _timer;
    private string? _storageIssue;
    private long _nextAlert, _nextStats;
    private readonly int _statsMinutes;
    public bool Enabled { get; }

    public static ProtectionRuntime Get(IConfigSource robustConfig)
    {
        lock (Init) return Instance ??= new ProtectionRuntime(robustConfig);
    }

    private ProtectionRuntime(IConfigSource robustConfig)
    {
        // Relative to ROBUST's working directory; no changes to OpenSimulator's INI parser.
        var bootstrap = robustConfig.Configs["RobustProtection"];
        string file = bootstrap?.GetString("ConfigFile", "RobustProtection.ini") ?? "RobustProtection.ini";
        IConfig? c = File.Exists(file) ? new IniConfigSource(file).Configs["RobustProtection"] : null;
        if (c == null) Log.Warn("[ROBUST PROTECTION] Missing configuration section/file; protection disabled.");
        bool B(string name, bool fallback) => c?.GetBoolean(name, fallback) ?? fallback;
        int N(string name, int fallback) => Math.Max(0, c?.GetInt(name, fallback) ?? fallback);
        string S(string name, string fallback) => c?.GetString(name, fallback) ?? fallback;
        long MB(string name, int fallback) => N(name, fallback) * 1048576L;

        Enabled = c != null && B("Enabled", true);
        _monitor = B("MonitorOnly", true);
        _logViolations = B("LogViolations", true);
        _logStats = B("LogStatistics", true);
        _statsMinutes = Math.Max(1, N("StatisticsIntervalMinutes", 15));
        _persist = B("PersistCounters", true);
        _statePath = Path.GetFullPath(S("StateFile", "robust-protection-state.json"));
        _storagePath = S("StoragePath", "");
        _expectedMount = S("ExpectedMountPoint", "");
        _minFreeBytes = N("MinFreeDiskSpaceGB", 200) * 1073741824L;
        _minInodes = Math.Min(100, N("MinFreeInodesPercent", 10));
        _single = MB("MaxAssetSizeMB", 128);
        _assetIp = new(MB("MaxAssetUploadMBPerIPPerHour", 51200), MB("MaxAssetUploadMBPerIPPerDay", 204800), N("MaxAssetWritesPerIPPerHour", 200000), N("MaxAssetWritesPerIPPerDay", 500000));
        _assetGlobal = new(MB("MaxAssetUploadMBGlobalPerHour", 0), MB("MaxAssetUploadMBGlobalPerDay", 0), N("MaxAssetWritesGlobalPerHour", 0), N("MaxAssetWritesGlobalPerDay", 0));
        _invOwner = new(0, 0, N("MaxInventoryWritesPerAvatarPerHour", 100000), N("MaxInventoryWritesPerAvatarPerDay", 250000));
        _invIp = new(0, 0, N("MaxInventoryWritesPerIPPerHour", 0), N("MaxInventoryWritesPerIPPerDay", 0));
        _invGlobal = new(0, 0, N("MaxInventoryWritesGlobalPerHour", 0), N("MaxInventoryWritesGlobalPerDay", 0));
        _ledger = new QuotaLedger(Math.Max(10, N("MaxTrackedKeys", 50000)));
        _exempt = new HashSet<string>(S("ExemptIPs", "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);
        if (!Enabled) return;
        if (_persist && File.Exists(_statePath))
        {
            try
            {
                var saved = JsonSerializer.Deserialize<Dictionary<string, QuotaLedger.Counter>>(File.ReadAllText(_statePath));
                if (saved != null) _ledger.Restore(saved, DateTimeOffset.UtcNow);
            }
            catch (Exception e)
            {
                Log.Error("[ROBUST PROTECTION] Unable to restore counters; check state file.", e);
                if (!_monitor) throw new InvalidOperationException("Cannot restore protection counters in enforcement mode.", e);
            }
        }
        Log.Info("[ROBUST PROTECTION] Started; monitor-only=" + _monitor + "; config=" + Path.GetFullPath(file));
        Maintenance();
        int seconds = Math.Clamp(N("MaintenanceIntervalSeconds", 30), 5, 3600);
        _timer = new Timer(_ => Maintenance(), null, TimeSpan.FromSeconds(seconds), TimeSpan.FromSeconds(seconds));
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { lock (_maintenanceGate) Save(); };
    }

    public bool AdmitAsset(string ip, long bytes)
    {
        if (!Enabled) return true;
        var dimensions = new List<(string, QuotaLedger.Limits)> { ("global:assets", _assetGlobal) };
        if (!_exempt.Contains(ip)) dimensions.Add(("asset-ip:" + ip, _assetIp));
        string? reason = _ledger.Record(DateTimeOffset.UtcNow, bytes, dimensions);
        if (_single > 0 && bytes > _single) reason = "single asset size";
        reason = Volatile.Read(ref _storageIssue) ?? reason;
        return Decision(ip, reason);
    }

    public bool AdmitInventory(string ip, string owner)
    {
        if (!Enabled) return true;
        var dimensions = new List<(string, QuotaLedger.Limits)> { ("global:inventory", _invGlobal) };
        if (!_exempt.Contains(ip))
        {
            dimensions.Add(("inventory-ip:" + ip, _invIp));
            dimensions.Add(("inventory-avatar:" + owner, _invOwner));
        }
        return Decision(ip, _ledger.Record(DateTimeOffset.UtcNow, 0, dimensions));
    }

    private bool Decision(string ip, string? reason)
    {
        if (reason == null) return true;
        if (_logViolations)
        {
            lock (_logGate)
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (now >= _nextAlert)
                {
                    _nextAlert = now + 5;
                    Log.Warn("[ROBUST PROTECTION] " + (_monitor ? "WOULD BLOCK" : "BLOCKED") + " IP=" + ip + " reason=" + reason);
                }
            }
        }
        return _monitor;
    }

    private void Maintenance()
    {
        if (!Monitor.TryEnter(_maintenanceGate)) return;
        try
        {
            // Probe out of the request path; never enumerate the asset directory.
            if (!string.IsNullOrWhiteSpace(_storagePath))
            {
                try { Volatile.Write(ref _storageIssue, ProbeStorage()); }
                catch (Exception e)
                {
                    Volatile.Write(ref _storageIssue, "storage probe unavailable");
                    Log.Warn("[ROBUST PROTECTION] Storage probe failed: " + e.Message);
                }
            }
            Save();
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (_logStats && now >= _nextStats)
            {
                _nextStats = now + _statsMinutes * 60L;
                var state = _ledger.Snapshot(DateTimeOffset.UtcNow);
                long hour = now / 3600, day = hour / 24;
                foreach (string key in new[] { "global:assets", "global:inventory" })
                {
                    if (state.TryGetValue(key, out var counter))
                        Log.Info($"[ROBUST PROTECTION] {key} hourly count={(counter.Hour == hour ? counter.HourCount : 0)} bytes={(counter.Hour == hour ? counter.HourBytes : 0)} daily count={(counter.Day == day ? counter.DayCount : 0)} bytes={(counter.Day == day ? counter.DayBytes : 0)}");
                }
                Log.Info($"[ROBUST PROTECTION] tracked keys={state.Count}; storage={Volatile.Read(ref _storageIssue) ?? "no reported issue"}");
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
        catch (Exception e) { Log.Error("[ROBUST PROTECTION] Counter persistence failed: " + e.Message); }
    }

    private string? ProbeStorage()
    {
        string path = Path.GetFullPath(_storagePath);
        if (!Directory.Exists(path)) return "storage directory missing";
        var target = new DirectoryInfo(path).ResolveLinkTarget(true);
        if (target != null) path = target.FullName;
        string P(string p) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p));
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var drive = DriveInfo.GetDrives().Where(d =>
            path.Equals(P(d.Name), comparison) || path.StartsWith(Path.EndsInDirectorySeparator(P(d.Name)) ? P(d.Name) : P(d.Name) + Path.DirectorySeparatorChar, comparison))
            .OrderByDescending(d => d.Name.Length).FirstOrDefault();
        if (drive == null) return "storage mount not found";
        if (!string.IsNullOrWhiteSpace(_expectedMount) && !P(drive.Name).Equals(P(_expectedMount), comparison))
            return "unexpected storage mount";
        if (_minFreeBytes > 0 && drive.AvailableFreeSpace < _minFreeBytes) return "low free disk space";
        if (_minInodes > 0 && OperatingSystem.IsLinux())
        {
            var psi = new ProcessStartInfo("df") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("-Pi"); psi.ArgumentList.Add("--"); psi.ArgumentList.Add(path);
            psi.Environment["LC_ALL"] = "C";
            using var proc = Process.Start(psi) ?? throw new IOException("Cannot run df");
            var output = proc.StandardOutput.ReadToEndAsync();
            var errors = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(3000)) { proc.Kill(); throw new IOException("df timeout"); }
            if (proc.ExitCode != 0) throw new IOException(errors.GetAwaiter().GetResult());
            string[] lines = output.GetAwaiter().GetResult().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var fields = lines.Last().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 6 || !long.TryParse(fields[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long total) ||
                !long.TryParse(fields[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out long free) || total <= 0)
                throw new IOException("Cannot determine inode usage");
            if (100.0 * free / total < _minInodes) return "low free inodes";
        }
        return null;
    }
}
