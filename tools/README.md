# Research scripts

The PowerShell scripts used to build [docs/EC_MAP.md](../docs/EC_MAP.md). They need [PawnIO](https://pawnio.eu/) installed and use the modules in `Assets/PawnIO`. Run them from an elevated PowerShell on the HP ENVY x360 (board `876E`); the SMU scripts are Renoir-only and refuse other CPUs.

| Script | What it does | Changes anything? |
|---|---|---|
| `dump-acpi.ps1` | Saves every ACPI table Windows exposes to `tools/acpi/` (skips `MSDM`, the OEM product key). Decompile with `iasl -d`. | No |
| `smu-probe.ps1` | SMU firmware version and PM table version; `-PmTable` prints the live limits. | No |
| `smu-limits.ps1` | Sets STAPM, fast/slow PPT and Tctl through the MP1 mailbox (allowlisted messages only), then reads them back. `-Show` only reads. | Yes, until reboot |
| `profile-power-map.ps1` | Switches through the four HP profiles, records EC bytes and SMU limits to `tools/logs/`, restores the original profile. | Profile only, restored |
| `ec-common.ps1`, `smu-common.ps1` | Shared helpers, dot-sourced by the scripts above. EC writes are refused unless a caller passes an address/bit-mask allowlist. | – |

ACPI dumps are HP firmware, so `tools/acpi/` and `tools/logs/` are git-ignored.
