using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using OpenSim.Robust.Protection;

static void Check(bool value, string message) { if (!value) throw new Exception(message); }
var time = DateTimeOffset.Parse("2026-01-01T10:00:00Z");
var q = new QuotaLedger(100);
var limits = new[] { ("asset-ip:test", new QuotaLedger.Limits(100, 200, 3, 5)) };
Check(q.Record(time, 50, limits) == null, "first write");
Check(q.Record(time, 50, limits) == null, "exact limit");
Check(q.Record(time, 1, limits) != null, "hourly byte limit");
Check(q.Record(time.AddHours(1), 50, limits) == null, "hour resets");
Check(q.Record(time.AddHours(1), 50, limits) != null, "day remains");
var restored = new QuotaLedger(100);
restored.Restore(q.Snapshot(time), time.AddHours(1));
Check(restored.Record(time.AddHours(1), 1, limits) != null, "persisted day quota");
Check(restored.Record(time.AddDays(1), 50, limits) == null, "day resets");
var p = new QuotaLedger(100);
var count = new[] { ("global:assets", new QuotaLedger.Limits(0,0,10,0)) };
int accepted = 0;
Parallel.For(0, 100, _ => { if (p.Record(time, 0, count) == null) System.Threading.Interlocked.Increment(ref accepted); });
Check(accepted == 10, "concurrent attempts cannot race past quota");
Check(p.Snapshot(time)["global:assets"].HourCount == 100, "all attempts are recorded");
Console.WriteLine("Quota ledger tests passed.");
