# OpenSim-Robust-Protection

Independent optional .NET 8 ROBUST protection module for OpenSimulator. Designed for open grids with externally hosted simulators: no simulator update, core patch or replacement of original DLLs required.

**Status: 0.1.0-alpha — compiled and unit-tested, not production-ready.** [First CI run and downloadable test artifact](https://github.com/Vlad-BloodMoon/OpenSim-Robust-Protection/actions/runs/52128732810). Start in monitor-only on a disposable test ROBUST. A successful CI build is not proof of safe grid deployment.

## Scope

ROBUST receives asset and inventory operations rather than the original OAR/IAR container. This module protects authenticated asset Store/UpdateContent and inventory AddItem/AddFolder calls through the configured HTTP connectors, regardless of archive type. It deliberately does not attempt to identify IARs by filename or untrusted metadata. It cannot enforce an exact IAR file-size limit, guarantee all direct internal backend callers are covered, or provide transactional rollback of an archive. An enforced limit can cause a partial OAR/IAR import; keep backups and test first.

The native services still perform all actual writes. The asset connector retains original GET, existence, delete and administrative console operations; inventory uses the native handler and authentication. The optional module changes only the relevant [ServiceList] entries. All other backend settings remain unchanged.

## Installation (test instance first)

1. Compile against compatible OpenSimulator .NET 8 assemblies. Back up Robust.ini or Robust.HG.ini and the databases/asset storage; stop the test ROBUST.
2. Copy only `OpenSim.Robust.Protection.dll` and `RobustProtection.ini` into the ROBUST bin/working directory. Do not copy replacement OpenSimulator DLLs.
3. In the existing `[ServiceList]`, replace the four corresponding entries **in place**; do not add duplicate handlers. Preserve your configured ports and config-name prefixes. A non-HG grid only needs the first two.

~~~ini
[ServiceList]
AssetServiceConnector = "${Const|PrivatePort}/OpenSim.Robust.Protection.dll:ProtectedAssetConnector"
InventoryInConnector = "${Const|PrivatePort}/OpenSim.Robust.Protection.dll:ProtectedInventoryConnector"
HGAssetServiceConnector = "HGAssetService@${Const|PublicPort}/OpenSim.Robust.Protection.dll:ProtectedAssetConnector"
HGInventoryServiceConnector = "HGInventoryService@${Const|PublicPort}/OpenSim.Robust.Protection.dll:ProtectedInventoryConnector"
~~~

The existing [AssetService], [InventoryService], [HGAssetService] and [HGInventoryService] sections, including LocalServiceModule, remain unchanged. Preserve all unrelated services. Optional override in the main config: [RobustProtection] with ConfigFile = "/absolute/path/RobustProtection.ini". All policy options are in the separate file. Relative paths are relative to the ROBUST working directory.

4. Leave `Enabled = true` and `MonitorOnly = true`. Set StoragePath to the real asset filesystem directory and optionally the expected mount point. Do not enable blocking yet.
5. Start test ROBUST; verify [ROBUST PROTECTION] startup and normal login, inventory, texture retrieval, uploads, HG travel, OAR/IAR restore and console commands. Observe logs for 7–14 days on representative traffic before selecting enforcement thresholds. A restart reloads the configuration; hot reload is not implemented.
6. Rollback: stop ROBUST, restore original ServiceList entries, restart. No data migration is needed. Counter state is independent of grid databases.

## Configuration reference

All numeric quotas use 0 to disable the condition. Units MB/GB mean MiB/GiB; counters use UTC fixed hour/day windows (not rolling). Limits are illustrative high starting points, not safe universal values.

| Setting | Meaning |
|---|---|
| Enabled, MonitorOnly | Disabled bypasses policies; monitor-only records attempts and logs would-block without rejecting. |
| MaxAssetSizeMB | Asset payload size (not archive or HTTP-encoded size). |
| MaxAssetUploadMBPerIPPerHour / PerDay | Total attempted asset payload bytes per observed source IP. |
| MaxAssetWritesPerIPPerHour / PerDay | Number of attempted asset Store and UpdateContent operations. |
| MaxAssetUploadMBGlobalPerHour / PerDay, MaxAssetWritesGlobalPerHour / PerDay | Shared grid-wide attempt limits across configured asset connectors. Defaults disabled; configure from monitoring. |
| MaxInventoryWritesPerAvatarPerHour / PerDay | Number of item and folder creation attempts for the supplied owner UUID. |
| MaxInventoryWritesPerIPPerHour / PerDay, MaxInventoryWritesGlobalPerHour / PerDay | Additional inventory quotas across accounts and sources. |
| ExemptIPs | Comma-separated exact observed IPs; bypass per-IP and per-avatar quotas, not global/asset-size/storage checks. Use sparingly; never trust a shared proxy IP. |
| StoragePath, ExpectedMountPoint | Optional actual asset volume directory and exact expected mount. Empty StoragePath disables this feature. |
| MinFreeDiskSpaceGB, MinFreeInodesPercent | Reject new asset writes in enforcement when the last probe reports low capacity. Inode check uses Linux df; no inode check on Windows. Reads remain available. |
| PersistCounters, StateFile | Periodic atomic JSON snapshots of counters. Use a private, persistent path outside public web directories, preferably on another volume. |
| MaintenanceIntervalSeconds | Probe/persistence interval (5–3600 s). Sudden stops may lose up to one interval of counters. |
| MaxTrackedKeys | Bound number of distinct counter keys; exhaustion is a quota violation. Minimum 10. |
| LogViolations, LogStatistics, StatisticsIntervalMinutes | Rate-limited alerts and periodic aggregate stats. No asset content or passwords are logged. |

Missing configuration disables the protection and logs a warning. A missing configured storage directory or failed probe causes would-block / block for asset writes; it does not stop reads. Storage checking is periodic, not a physical disk quota. Configure Linux mount safeguards and external disk/inode monitoring independently.

## Limits and safety considerations

- Counts **attempted** writes and payload bytes, including duplicates, updates and backend failures. FSAssets deduplication can make real disk growth much lower. Exact unique-content accounting is not implemented.
- Source is the network endpoint reported by OpenSimulator; it is not a verified simulator identity. Multiple regions behind NAT/proxy share one quota. Configure global limits for distributed sources; never blindly trust forwarded headers.
- Native authenticated HTTP POST handlers deserialize request bodies before the service-level size check. HTTP request-body and connection limits at the network layer are still necessary.
- Rejected native operations return failure (empty asset ID / false). Archive loaders may continue after a failed write; no all-or-nothing transaction.
- Counters are process-local with periodic persistent snapshots, not coordinated across multiple ROBUST processes. Configure each instance appropriately. Counter persistence failures are logged, not treated as durable success.
- Disk/inode checks are advisory between probes; separate filesystem quotas/monitoring and tested restorable backups are essential.
- Direct internal backend calls not routed through these HTTP connectors are outside this first version.
- Relative paths and mount detection must be verified for symlinked storage on the target deployment. The initial storage guard targets FSAssets; it does not monitor the MySQL data volume.

## Build locally

Requires .NET SDK 8 and the exact installed OpenSimulator build's bin assemblies.

~~~bash
dotnet build src/OpenSim.Robust.Protection.csproj -c Release -p:OpenSimBin=/path/to/opensim/bin
dotnet run --project tests/QuotaTests.csproj -c Release
~~~

If building OpenSimulator from source, run its normal runprebuild.sh then dotnet build. CI builds against a pinned official .NET 8 OpenSimulator source revision and publishes a short-lived alpha artifact. No auto-deployment or stable release is configured. For other versions, recompile and test against that version's assemblies.

## Validation checklist

- [x] CI builds against upstream OpenSimulator .NET 8; quota-ledger tests and module compilation passed in [run #1](https://github.com/Vlad-BloodMoon/OpenSim-Robust-Protection/actions/runs/52128732810) on 2026-12-27.
- [ ] Load both private and public connectors with normal native auth.
- [ ] Verify ordinary assets/inventory and HG traffic, plus restoration of a large OAR and IAR with monitor-only enabled.
- [ ] Verify thresholds and refusal behavior on an isolated test grid, including parallel uploads, restart, low disk/inodes and exemptions.
- [ ] Establish real traffic baselines before enabling enforcement.

See [CHANGELOG.md](CHANGELOG.md) for milestones and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for upstream code attribution. BSD 3-Clause licensed. Independent community project, not endorsed by OpenSimulator.
