# Changelog

## 0.1.0-alpha (2026-12-27) — initial development
- Independent .NET 8 ROBUST connectors for asset and inventory HTTP services.
- Separate RobustProtection.ini, monitor-only default, configurable fixed UTC hourly/daily attempt limits, IP/owner/global counters.
- Optional filesystem capacity and Linux inode monitoring, persisted counters, and logging.
- Initial CI passed: official OpenSimulator .NET 8 reference build, quota-ledger self-tests, external DLL compilation and alpha artifact upload ([run #1](https://github.com/Vlad-BloodMoon/OpenSim-Robust-Protection/actions/runs/52128732810)). Live ROBUST and large OAR/IAR compatibility have not yet been validated.
