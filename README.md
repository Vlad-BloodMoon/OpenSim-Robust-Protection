# OpenSim-Robust-Protection

Optional .NET 8 ROBUST module for limiting large incoming asset transfers from external simulators without modifying OpenSimulator core, closing the grid to self-hosted regions, or requiring simulator updates.

**Status: 0.2.0-alpha — compiled and automated transfer tests passed; not production-ready.** [CI build and downloadable test artifact](https://github.com/Vlad-BloodMoon/OpenSim-Robust-Protection/actions/runs/52131315114). Start in monitor-only on a disposable test ROBUST. A successful CI build is not proof of safe grid deployment.

## Goal

Prevent massive OAR/IAR-like transfers from writing unbounded asset payloads to ROBUST. Preserve ordinary creation as far as the existing OpenSimulator protocol allows. ROBUST receives individual assets, not the original archive; it cannot know the archive's compressed size, distinguish all OAR/IAR imports, or stop the remote console command itself.

The v0.2 module is deliberately focused on asset transfer volume. It does not impose an inventory-size limit, count assets as a separate quota, scan FSAssets, check disk space, or change inventory handling.

## How it works

The protected connector installs a guard around the native authenticated asset POST handler. Stock GET, existence checks, delete, console commands and service authentication are preserved. Private and Hypergrid asset connectors can share the same in-process guard. The original asset backend is still responsible for storage.

1. For each observed source IP, count incoming asset payload bytes admitted to the backend within a configurable first-write window. OAR/IAR, ordinary uploads, updates and duplicate asset attempts use this main budget.
2. If the next asset would exceed the budget, start a configurable bulk cooldown. Reject subsequent bulk/unknown asset writes using the normal native failure response; do not crash ROBUST, disconnect the simulator, delete existing assets, or stop reads. Retrying rejected writes does not extend an existing cooldown.
3. During cooldown, plausible interactive writes may use a **separate, bounded reserve** shared by that IP. This helps ordinary texture, mesh and related object uploads continue even while a standard archive import is refused. No asset type receives an unlimited exemption.
4. After the cooldown, normal admission resumes if the main window has expired or sufficient budget remains. If the main window is still full, the next excess write can start another cooldown.

### Why there is an interactive reserve instead of an unconditional exception

In the checked OpenSimulator .NET 8 source, the stock IAR loader gives new assets the name `From IAR` with a zero creator UUID; the stock OAR loader uses an empty name and zero creator UUID. Ordinary viewer texture/mesh uploads normally supply the creator UUID. We use a nonzero, syntactically valid creator UUID (excluding the stock IAR name) as a **best-effort hint**, not authenticated identity.

Sources: [IAR loader](https://github.com/Vlad-BloodMoon/opensim/blob/v0.9.3.1-webrtc.3/OpenSim/Region/CoreModules/Avatar/Inventory/Archiver/InventoryArchiveReadRequest.cs), [OAR loader](https://github.com/Vlad-BloodMoon/opensim/blob/v0.9.3.1-webrtc.3/OpenSim/Region/CoreModules/World/Archiver/ArchiveReadRequest.cs), [viewer upload](https://github.com/Vlad-BloodMoon/opensim/blob/v0.9.3.1-webrtc.3/OpenSim/Region/ClientStack/Linden/Caps/BunchOfCaps/BunchOfCaps.cs).

A modified external simulator can submit arbitrary metadata. Therefore the reserve is capped by bytes and time and cannot become an unlimited exemption for textures or meshes contained in archives. All sources sharing an IP share both budgets. Ordinary writes may still fail if they lack the hint, the reserve is exhausted, or the backend fails. The remote archive loader may continue and produce an incomplete restore. This is not a guaranteed per-archive stop or transactional rollback.

## Installation (test instance first)

1. Compile against compatible OpenSimulator .NET 8 assemblies. Back up Robust.ini or Robust.HG.ini and the databases/asset storage; stop the test ROBUST.
2. Copy only `OpenSim.Robust.Protection.dll` and `RobustProtection.ini` into the ROBUST working directory. Do not copy replacement core DLLs.
3. In the existing `[ServiceList]`, replace only the corresponding asset service entries **in place**; do not add duplicate handlers. Preserve your configured ports and config-name prefixes. A non-HG grid only needs the first entry.

~~~ini
[ServiceList]
AssetServiceConnector = "${Const|PrivatePort}/OpenSim.Robust.Protection.dll:ProtectedAssetConnector"
HGAssetServiceConnector = "HGAssetService@${Const|PublicPort}/OpenSim.Robust.Protection.dll:ProtectedAssetConnector"
~~~

The existing [AssetService] and [HGAssetService] sections, including LocalServiceModule, remain unchanged. Preserve all unrelated services, especially the native inventory connectors. Optional config path override in the main config: [RobustProtection] with ConfigFile = "/absolute/path/RobustProtection.ini". Relative paths are relative to the ROBUST working directory.

4. Leave `Enabled = true` and `MonitorOnly = true`. Test with normal asset uploads, mesh plus texture uploads, Hypergrid movement, archive restore and native console commands.
5. On isolated test infrastructure, use a small test threshold by adjusting the interval and using a test transfer; verify the block and reserve first. Observe real traffic before selecting enforcement values. A restart reloads the configuration; hot reload is not implemented.
6. Rollback: stop ROBUST, restore original asset ServiceList entries, restart. No data migration is needed. Counter state is independent of grid databases.

### Migration from v0.1.0-alpha

Stop the test ROBUST. Restore the original inventory entries in ServiceList if you changed them:

~~~ini
InventoryInConnector = "${Const|PrivatePort}/OpenSim.Server.Handlers.dll:XInventoryInConnector"
HGInventoryServiceConnector = "HGInventoryService@${Const|PublicPort}/OpenSim.Server.Handlers.dll:XInventoryInConnector"
~~~

The new DLL no longer exposes ProtectedInventoryConnector. Replace the old INI with the v0.2 example (do not mix schemas); state defaults to a new file, `robust-transfer-state.json`. The old v0.1 JSON is not compatible. Keep a backup for rollback. The v0.1 artifact and documentation remain available through its Git commit and CI history.

## Configuration reference

All sizes refer to raw asset payload bytes (GB = GiB, MB = MiB), not archive file size, HTTP-encoded size or net filesystem growth. Defaults are illustrative, not universal safety limits.

| Setting | Meaning |
|---|---|
| Enabled | Master switch. Missing config disables the guard with a warning. |
| MonitorOnly | Default true: simulate decisions and log without denying any requests. |
| MaxUploadGB | Main budget per IP. 0 disables the transfer guard. |
| TimeWindowMinutes | Main per-IP first-write window; minimum 1 minute. |
| BlockDurationMinutes | Bulk cooldown triggered by the first write exceeding the budget. 0 holds until the main window ends. |
| InteractiveAllowanceMB | Additional approximate viewer-upload budget during cooldown, per IP and per reserve window. 0 disables it. |
| InteractiveWindowMinutes | Separate reserve renewal interval starting with the first reserve use (minimum 1 minute). Repeated blocked attempts do not renew it. |
| PersistCounters / StateFile | Periodic atomic JSON snapshots of windows, cooldowns and reserve counters. Keep the state file in a private persistent directory. |
| MaintenanceIntervalSeconds | Snapshot interval (5–3600 s); abrupt stops may lose up to one interval of counters. |
| MaxTrackedIPs | Memory bound on distinct retained sources; expired sources are pruned. |
| LogViolations / LogStatistics / StatisticsIntervalMinutes | Logs new cooldowns, rate-limited refusals and top-five source usage statistics. No asset contents or passwords logged. |

Illustration: with 20 GiB/60 min and a 1 GiB/60 min reserve, a stock bulk transfer reaching the main budget is refused on its next excess asset while a normal viewer texture or mesh upload can still use the remaining reserve. If an archive comes from a nonstandard source with misleading creator metadata, its additional admitted volume is also bounded by the reserve.

## Limitations and safeguards

- This limits **admitted incoming payload attempts**, not verified unique stored content. Duplicate assets and backend failures can consume the allowance; refused writes do not. Compression and deduplication make the archive and on-disk sizes different.
- A per-IP window is not a true per-archive boundary or per-region identity. NAT/proxy and multiple simulators share a budget; multiple source IPs have distinct budgets. A sustained stream can resume after cooldown. Select longer windows for cumulative growth control and use separate aggregate monitoring, authenticated access policies and tested backups.
- Neither bulk protection nor the bounded reserve replaces format validation, request-size/connection limits, or filesystem monitoring. Native HTTP deserialization happens before this check. Direct internal backend calls bypass this HTTP guard; zero/tiny payload metadata floods are outside the volume-only scope.
- Counter snapshots are process-local, not coordinated across multiple ROBUST processes. Monitor-only simulates decisions; when changing to enforcement, review/remove simulated state on an isolated test instance before use.
- No filesystem scan, inventory quota, or auto-deletion is performed. Keep external storage/inode monitoring and backups.

## Build locally

Requires .NET SDK 8 and the exact installed OpenSimulator build's bin assemblies.

~~~bash
dotnet build src/OpenSim.Robust.Protection.csproj -c Release -p:OpenSimBin=/path/to/opensim/bin
dotnet run --project tests/QuotaTests.csproj -c Release
~~~

CI builds against a pinned official .NET 8 OpenSimulator source revision and publishes a short-lived alpha artifact. No auto-deployment or stable release is configured. For other versions, recompile and test against that version's assemblies.

## Validation checklist

- [x] CI builds against official OpenSimulator .NET 8 and transfer tests pass ([run #2](https://github.com/Vlad-BloodMoon/OpenSim-Robust-Protection/actions/runs/52131315114), 2026-12-27).
- [ ] Load both private and public asset connectors with normal native auth.
- [ ] Observe a large OAR/IAR in monitor mode, then verify bulk denial on isolated test grid.
- [ ] Upload textures and meshes from a viewer behind the same IP while bulk is blocked; verify reserve admission and inventory delivery.
- [ ] Verify ordinary login, reads, HG traffic, simultaneous remote writes, cooldown expiry and restart.
- [ ] Establish real traffic baselines before enabling enforcement.

See [CHANGELOG.md](CHANGELOG.md) for milestones and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for upstream code attribution. BSD 3-Clause licensed. Independent community project, not endorsed by OpenSimulator.
