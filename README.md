# Starcraft Command

Lightweight Windows tray flyout for thermal, power, CPU, and fan control on the **HP ENVY x360 13-ay0xxx** (motherboard `876E`, codename *StarcraftUMA*, AMD Ryzen 4000 "Renoir"). Replaces HP Command Center with direct WMI, AMD SMU, Windows power plan, and Embedded Controller (EC) control.

<p align="center">
  <img src="docs/flyout.png" alt="Starcraft Command tray flyout" width="380" />
</p>

> **Hardware Warning**
> Direct EC and SMU control is hardware-specific. Starcraft Command verifies that the motherboard is **HP `876E`** before touching EC ports (`0x62`/`0x66`) and verifies **AMD Renoir (PM table `0x370005`)** before writing SMU power/temperature limits. On other hardware, EC and SMU writes are refused automatically. Use at your own risk.

## Features

- **HP Command Center key switcher** — listens for HP's WMI hotkey (`hpqBEvnt` EventID 29) and lets you cycle profiles with the HP key or arrow keys.
- **HP firmware presets + custom profiles** — wraps HP's built-in WMI thermal modes (Performance, Balanced, Cool, Quiet) and adds custom profiles (e.g. *Extreme*, *Silent*, *Trickle*) with custom STAPM / Slow PPT / Fast PPT, Tctl limit, CPU turbo/frequency/EPP/core parking, and fan behavior.
- **Custom fan curves & failsafe** — drives the EC fan controller smoothly (200 RPM/s ramp limit, hysteresis, stall-zone floor at 1700 RPM), with an automatic high-temp failsafe and guaranteed fan hand-back to the EC on exit or crash.
- **AC / Battery auto-switching** — automatically switches profiles when plugging in or unplugging, with a settle delay and manual-override pause.
- **Live telemetry & diagnostics** — 1 Hz CPU temp, fan RPM, package power, skin temp sparklines, plus raw EC register and SMU PM table inspection.

## Requirements

- **Hardware:** HP ENVY x360 13-ay0xxx (board `876E`, AMD Renoir)
- **OS:** Windows 10 / 11 (x64)
- **Driver (required for fan curves, custom power/temp limits & live telemetry):** [PawnIO](https://pawnio.eu/) installed to `C:\Program Files\PawnIO\`
  - *Without PawnIO:* HP WMI thermal presets (Performance / Balanced / Cool / Quiet), Windows CPU options (turbo, frequency cap, EPP, core parking), and the HP-key switcher still work, but EC fan curves/overrides, custom SMU power/temperature limits, and live EC/SMU telemetry are disabled.
- **Build:** [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (with Windows Desktop / WPF workload)

## Building & Installing

```powershell
# Build & test (non-elevated)
dotnet build StarcraftCommand.csproj -c Release
dotnet build StarcraftCommand.Mcp/StarcraftCommand.Mcp.csproj -c Release
dotnet test StarcraftCommand.Tests/StarcraftCommand.Tests.csproj -c Release

# Install to C:\Program Files\StarcraftCommand (run from an elevated PowerShell; add -SkipBuild if already built above)
.\install.ps1

# Optional: also register an elevated logon task to start with Windows
.\install.ps1 -StartupTask
```

Installing under `C:\Program Files\StarcraftCommand` is strongly recommended because `StarcraftCommand.exe` runs elevated (`requireAdministrator`); keeping the binary in an admin-writable directory prevents unprivileged processes from tampering with it.

## AI assistants (MCP)

`StarcraftCommand.Mcp.exe` is a small [Model Context Protocol](https://modelcontextprotocol.io) server, so Claude or another MCP client can read the laptop's temperatures and switch profiles. `install.ps1` puts it in `C:\Program Files\StarcraftCommand\Mcp\`. The tray app has to be running.

| Tool | What it does |
|---|---|
| `get_telemetry` | CPU temperature, fan RPM, package power, SMU limits, skin temperature, AC or battery, active profile |
| `list_profiles` | The profiles shown in the flyout, with ids |
| `get_status` | Whether AI control is allowed, EC/SMU errors, the allowed fan range |
| `apply_profile` | Switch to a profile from `list_profiles` |
| `set_fan_override` | `auto`, `max`, or `fixed` with 1700–6100 RPM, until the next profile change |
| `clear_fan_override` | Fan follows the profile again |

The last three only work after you tick **Settings → General → Allow AI control**. It is off by default. Each change shows a notification naming the client that made it, such as "Changed by Claude Code".

If the tray app isn't running, the MCP server starts it: through your elevated logon task if you registered one (no prompt), otherwise from the install folder, which shows the Windows admin prompt for you to accept or cancel. It never starts a second copy. The MCP server and the tray app must be from the same install, so reinstall both together.

**Claude Code:**

```powershell
claude mcp add starcraft -- "C:\Program Files\StarcraftCommand\Mcp\StarcraftCommand.Mcp.exe"
```

**Claude Desktop** (`%APPDATA%\Claude\claude_desktop_config.json`):

```json
{
  "mcpServers": {
    "starcraft": {
      "command": "C:\\Program Files\\StarcraftCommand\\Mcp\\StarcraftCommand.Mcp.exe"
    }
  }
}
```

### Security model

The tray app runs as Administrator and the MCP server runs as you, so the bridge between them is built so that an MCP client can do no more than you can already do from the flyout.

- **Local only.** The MCP server speaks stdio and opens no network port. It talks to the tray app over the named pipe `\\.\pipe\StarcraftCommand.Ai`.
- **Your account only.** The pipe's ACL grants read/write to your user SID alone and denies network logons. The tray app creates it as the first and only instance, and refuses to listen if the name is already taken. The MCP server checks that the pipe is owned by your user SID and won't talk to it otherwise. (.NET's `PipeOptions.CurrentUserOnly` doesn't fit here: on either side of an elevated process it works with the Administrators group instead of your user.)
- **Fixed, small protocol.** One JSON request per connection, at most 1 KiB, strict UTF-8, a 5-second deadline. Six verbs, no unknown or duplicate fields, an optional client name of at most 40 plain ASCII characters, profile ids must exist and be visible, fan RPM must be 1700–6100. There is no verb for raw EC or SMU access, power limits, curves or settings. The parser is in [Services/AiProtocol.cs](Services/AiProtocol.cs) and covered by tests.
- **Writes are opt-in, visible and slowed down.** Profile and fan changes need "Allow AI control", are limited to one every 2 seconds, show a Windows notification, and are written to `%ProgramData%\StarcraftCommand\starcraft.log`.
- **Same code path as the UI.** Every request goes through `HardwareService`, so the existing clamps, the overheat failsafe and the fan hand-back on exit still apply.

Known limit: if the tray app isn't running, another program running as you could create the pipe first and answer the MCP server with fake readings. It gains nothing it couldn't already do as you, and the tray app logs that it couldn't start the bridge.

## Security & Transparency Notes

- **Why Administrator?** Reading/writing HP BIOS WMI (`root\wmi`), Windows power plan processor settings, and PawnIO kernel modules requires elevation.
- **What are `Assets/PawnIO/LpcACPIEC.bin` and `RyzenSMU.bin`?**
  They are pre-compiled, cryptographically signed modules from [PawnIO.Modules](https://github.com/namazso/PawnIO.Modules) (v0.2.11, LGPL-2.1+, license in [Assets/PawnIO/COPYING](Assets/PawnIO/COPYING)). PawnIO only executes modules signed by its author and restricts each module to narrow hardware operations (`LpcACPIEC.bin` for EC ports `0x62`/`0x66`; `RyzenSMU.bin` for AMD Ryzen SMU mailbox/PM table). `PawnIOLib.dll` is loaded strictly from `%ProgramFiles%\PawnIO\`, and Win32 P/Invoke DLLs resolve strictly from `System32`.
  - `LpcACPIEC.bin` SHA-256: `C38FD116E7AFF4D1FDB0A494E296BE0A6708E5A22FC72F14587442FB7F8F7906`
  - `RyzenSMU.bin` SHA-256: `301D9CA397108E09F31BFBD5AC4C9BB4F352A5DE68532C32DB3BA7DDCDE93450`
- **Why low-level keyboard/mouse hooks?**
  Because the HP key arrives via WMI rather than standard keyboard input, Windows will not give the flyout keyboard focus. `KeyboardHook` (`WH_KEYBOARD_LL`) is installed **only while the profile switcher is open** to handle arrow keys, Enter, and Esc, and is unhooked immediately when it closes. `MouseHook` (`WH_MOUSE_LL`) is installed **only while the flyout is visible** to dismiss it on outside clicks. Neither hook logs or transmits input.
- **Safety bounds:** Settings and logs live in `%ProgramData%\StarcraftCommand` (protected by an Administrators/SYSTEM-write, Users-read ACL). All settings are size-capped and clamped to safe hardware ranges on load, saves are written atomically, and symlink/reparse-point paths are rejected.

## Documentation

- [docs/EC_MAP.md](docs/EC_MAP.md) — Embedded Controller register map and live testing notes for board `876E`.
- [tools/](tools/) — the PowerShell research scripts behind that map (ACPI dump, SMU probe and limits, profile power mapping).

## License

Starcraft Command is licensed under the [MIT License](LICENSE).

## Third-Party Licenses

- [WPF-UI](https://github.com/lepoco/wpfui) — MIT License
- [PawnIO.Modules](https://github.com/namazso/PawnIO.Modules) (`LpcACPIEC.bin`, `RyzenSMU.bin`) — LGPL-2.1+ (see [Assets/PawnIO/COPYING](Assets/PawnIO/COPYING))
