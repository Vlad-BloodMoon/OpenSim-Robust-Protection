# Changelog

## 0.2.0-alpha — focused bulk transfer limiter (2026-12-27)
- Replaces v0.1 broad quota system with one configurable asset payload budget per observed IP, configurable window and cooldown.
- Adds a separate bounded reserve for plausible ordinary creator uploads during bulk cooldown; stock OAR/IAR creator markers are excluded. Metadata hints are not trusted as identity.
- Removes inventory protection, asset-count limits, disk/inode monitoring and inventory connector from the module. Existing native inventory services remain untouched.
- Persists source windows, cooldowns and reserve counters; records only admitted/simulated admitted asset payload attempts.
- New standalone configuration and state schema, migration/rollback documentation, expanded limiter tests.
- CI passed: reference build, transfer limiter tests (bulk rejection, independent reserve, IP isolation, restart snapshot, parallel requests and cooldown) and module compilation/artifact generation ([run #2](https://github.com/Vlad-BloodMoon/OpenSim-Robust-Protection/actions/runs/52131315114)). Live ROBUST validation remains pending.

## 0.1.0-alpha (2026-12-27) — initial development
- Independent .NET 8 ROBUST connectors for asset and inventory HTTP services.
- Separate RobustProtection.ini, monitor-only default, configurable fixed UTC hourly/daily attempt limits, IP/owner/global counters.
- Optional filesystem capacity and Linux inode monitoring, persisted counters, and logging.
- Initial CI passed: official OpenSimulator .NET 8 reference build, quota-ledger self-tests, external DLL compilation and alpha artifact upload ([run #1](https://github.com/Vlad-BloodMoon/OpenSim-Robust-Protection/actions/runs/52128732810)). Live ROBUST and large OAR/IAR compatibility have not yet been validated.
