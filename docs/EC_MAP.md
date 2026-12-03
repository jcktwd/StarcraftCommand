# EC Register Map (HP StarcraftUMA, board 876E)

Derived from the decompiled DSDT, dumped with [`tools/dump-acpi.ps1`](../tools/dump-acpi.ps1) and decompiled with `iasl -d` (the dump is HP firmware, so it is not in this repo). Device path `\_SB.PCI0.LPC0.EC0`, ports `0x62`/`0x66`.

The scripts named below are in [`tools/`](../tools/). `hp-thermal.ps1`, `profile-map-test.ps1` and the `logs/` CSVs were earlier throwaway experiments and are not included.

## Access paths

- **ACPI EC ports** `0x62`/`0x66`: standard 256-byte EC space (`ERAM`, `ECPR`, `ECRM` regions).
- **Memory-mapped mirror** at physical `0xFE0B0000` (4 KiB, `ECMP`/`ECMM`): EC byte `N` = `0xFE0B0800 + N`.
  Verified by identical fields in both views: `BMNN@0x90` = `BMFN@0x890`, `BMN9@0x5A` = `BMNE@0x85A`, `OSRF@0xF1.6` = `ORRF@0x8F1.6`.
- **Indexed window** (`EIDR`/`EIDW`, used by `FANG`/`FANW`): write 16-bit index to `ERIB` (`0x5D`–`0x5E`), then read/write `ERBD` (`0x5F`). Reaches EC internal RAM beyond 256 bytes.

## Port access behaviour (measured)

- All 256 addresses are readable; no protected range.
- Reads never return inconsistent values, but ~5–35% of transactions lose the response (`OBF` never sets, all-or-nothing, status clean beforehand). Likely consumed by Windows' GPE-driven EC driver. Retry is sufficient for reads; EC WRITE has no OBF phase so is unaffected.

## SMU power table vs EC (smu-probe.ps1 -PmTable)

Renoir, SMU firmware 55.92.0, PM table 0x370005 (RyzenAdj layout confirmed by matching values). Quiet profile, on battery:

| SMU PM table | Value | EC | Relationship |
|---|---|---|---|
| STAPM limit | 10.0 W | `0x0A` MINL = 10 | equal |
| Fast PPT limit | 16.2 W | `0x0B` FPPT = 18 | 90 % |
| Slow PPT limit | 10.8 W | `0x0C` SPPT = 12 | 90 % (possibly a battery derate; check on AC) |
| APU skin temp limit | 36.0 °C | `0x0D` SAPU = 36 | equal: **SAPU is the STT skin-temperature limit (confirmed)** |
| Tctl limit | 75.0 °C | – | Quiet's Tctl limit (Performance allows about 100 °C: CTMP reached 101) |

At idle: 7.2 W package, Tctl 65.9 °C, skin 36.3 °C (at its limit, so STT is actively limiting power).

### Direct SMU writes (smu-limits.ps1, MP1 mailbox) on battery

- Sent STAPM 6 W, slow 7 W, fast 8 W, Tctl 70 °C: all `OK`. Read back STAPM 6.0, **fast 7.2, slow 6.3** (90 %), Tctl 70.0. **The SMU itself derates fast/slow PPT requests to 90 %**, including direct ones, so the trim is not HP's EC/WMI scaling its own values. **Confirmed on AC too** (4.4 → 4.0 W), so it is a fixed platform derate, not battery-dependent.
- Limits (slow/fast/Tctl) survived plugging in the charger. At 4 W the SMU clamps core clocks well below the lowest P-state (Task Manager shows 0.8 and 0.4 GHz).
- **Profile switches never reset Tctl**: the 70 °C sent in a test stayed in force through every HP profile (Starcraft Command's learned AC defaults all show Tctl 70). Presumably only a restart clears it.
- Shortly after, **only STAPM** was back at 10.0 (= EC `MINL` for Quiet); fast/slow/Tctl kept our values. HP firmware appears to manage STAPM actively (STT loop). Slow/fast PPT still cap sustained power (6.2 W measured under a 6.3 W slow limit), so STAPM reverting doesn't defeat a low-power profile.

## Profiles measured on AC and battery (profile-power-map.ps1, 2026-09-26, fresh boot)

Enforced SMU limits (sustained STAPM / slow / fast, W) and skin limit. **Tctl 100 °C in every profile**: the restart cleared the 70 °C test value, and profiles never set Tctl (the 75 °C once seen under Quiet predates testing).

| Profile | AC | Battery |
|---|---|---|
| Performance | 28-30 / 22.5 / 27, skin 46 | ~17 / 19.8 / 27, skin 40 (= Balanced) |
| Recommended | 14-16 / 19.8 / 27, skin 40 | same |
| Cool | 8 / 9 / 13.5, skin 38 | same |
| Quiet | 10 / 10.8 / 16.2, skin 36 | same |

Only Performance depends on the power source. EC profile bytes can lag >10 s after a switch; use the SMU.

**How Starcraft Command uses this (2026-09-26):** the table above is built in (`Defaults.Firmware`) and is the fallback when restoring firmware limits after a custom profile (learned values still win); it no longer reads EC `0x0A`-`0x0C` for that, because of the lag. Tctl is treated as a constant 100 °C: never learned, restored to 100 when leaving a custom-Tctl profile, and put back to 100 by the sampling loop whenever no custom Tctl is active (including at startup) because HP switches never re-send it.

## CPU P-states (SSDT9 `_PSS`)

Per core: P0 2000 MHz / 2437 mW, P1 1700 MHz / 1615 mW, P2 1400 MHz / 1277 mW. No `_CPC`, so Windows uses these legacy P-states only; boost above 2000 MHz is hardware-managed on top of P0. A frequency cap below 1700 lands on 1400 (the minimum); idle cores still drop to C-states.

## Byte 0x0F bit by bit

| Bit | Name | Used in firmware | Notes |
|---|---|---|---|
| 0 | `FANE` | `_Q14` fan-fault check | Fan OK. Never write. |
| 1 | `CPUO` | – | Unused by ACPI (EC/SMM internal) |
| 2 | `M4GO` | – | Unused by ACPI. Other HP models' NBFC configs reset 0x0F to `5`, setting this bit; on this board it idles at 0. |
| 3 | `FNSW` | `FSSP` | **Manual fan mode** ("fan switch") |
| 4 | `SBTC` | SSDT5 `SBCO`/`GBCO` (WMI `0x2B`) | Battery charge-control mode, alongside `BTNO`, `SBIS`, `WACL` |
| 5 | `VGAP` | – | Unused by ACPI |
| 6 | `WPFM` | – | Unused by ACPI |
| 7 | `EHP1` | – | Unused by ACPI |

## Same EC family on other HP models (nbfc-linux configs)

Six other configs use this exact interface (read `0x11`, write `0x14`, manual via `0x0F |= 8`): HP 15-BW00x, Compaq 15-s103tx, ENVY m6 1206dx / Sleekbook / m6-1254eo, Laptop 15s-gr0xxx. They span 2012 to about 2020, so it's a long-lived HP/AMD EC firmware lineage. Their max values (41–68) are consistent with RPM/100. A sibling variant uses mode `0x15 = 1`, write `0x19`, read `0x11` (255 G8, 15-ac1xxx, 15-ba010ng).

Across all 102 HP configs: 61 use a mode/override register, 41 write the target directly. Target scales are percent-like (50) or inverted raw PWM (49, lower = faster). Most common layout: write `0x2F` / read `0x2E` (36 configs, EliteBook/ProBook).

## Linux hp-wmi

- Generic path (non-Omen/Victus): if WMI `0x4C` read works, it registers `platform_profile` with performance/balanced/cool/quiet. Should apply to this board.
- Kernel numbering: `PERFORMANCE = 0`, `DEFAULT = 1`, `COOL = 2`, `QUIET = 3`. `hp-thermal.ps1` uses `Default = 0`, `Performance = 1`. EC `0x29` read `0` while `hp-thermal` "Performance" (sent 1) was active. **Unresolved: labels may be swapped in hp-thermal.ps1.**
- `profile-map-test.ps1` run 1 (value 0 row's EC reads failed): WMI value 1 → `0x29` = 1, limits 14/30/22 (same fast boost, much lower sustained: balanced-like); 2 → 8/15/10 (Cool); 3 → 10/18/12 (Quiet). The earlier 24/30/25 state had `0x29` = 0. Evidence favours Linux numbering (0 = Performance, 1 = Default). Clean value-0 reading pending.
- Run 2 (all reads OK): values 0 and 1 gave **identical** limits (14/30/22, SAPU 40), so limits cannot distinguish them in this state (the earlier 24/30/25 was likely a different power-source/thermal condition).
- **Resolved from HP's own code:** `HPCC.Cross.CommonLib ...SysInfoHsaClient.Wmi.ThermalProfileModeEnum` = Performance 0, Recommended 1, Cool 2, Quiet 3, PowerSaving 4 (the WMI values). The app's internal `HPCC.Cross.PerformanceControl.PerformanceMode` = Default 0, Performance 1, Cool 2, Quiet 3. `hp-thermal.ps1` had copied the app enum; **fixed** to send WMI values (Performance 0, Default 1) and keep app numbering only for the registry sync. EC `0x29` mirrors the WMI value. WMI value 4 (PowerSaving) **rejected** on this board: rc 6, which is not one of the ACPI handler's own codes (2–5), so it is the SMM handler's error passed back via `GHWI` → `HWRC` → `RTCC`. HP's app ties PowerSaving to its `DptfWithPowerSaver` feature (Intel DPTF, battery-only), so it is not expected on this AMD board.
- Run 3 on battery: Performance (0) and Recommended (1) again identical (14/30/22). An AC run is needed to confirm whether Performance pulls ahead when plugged in.
- hp-wmi's fan features (fan count `0x10`, speed `0x11`, max get/set `0x26`/`0x27`) all use the **GM (gaming) command `0x20008`**. This board's `WHCM` only accepts commands `1`, `2`, `0x20002`, `0x2000B`, so the whole GM namespace is absent: no fan readout or fan-max via hp-wmi. (Regular read `0x28` `GTDC` does return fan %, but hp-wmi doesn't use it.)

## Fan and thermal fields (EC offsets)

| Offset | Field | Evidence | Meaning |
|---|---|---|---|
| `0x0F` b0 | `FANE` | `_Q14`: `If (!FANE) FFAL = 1` | Fan OK/present status. **Do not write.** |
| `0x0F` b3 | `FNSW` | `FSSP` pattern; Hold test | **Manual fan mode enable (confirmed)** |
| `0x11` | `FRPM` | `FRSP` returns `FRPM * 100`; live read `0x1D` | Live fan speed, units of 100 RPM (2900 RPM observed) |
| `0x12` | `FNMX` | `FMAX` returns `FNMX * 100`; live read `0x39` | "Max" ×100 RPM (5700 observed) |
| `0x13` | `FNMN` | `FMIN` returns `FNMN * 100`; live read `0x2D` | "Min" ×100 RPM, but 4500 is implausible as a minimum; meaning unconfirmed |
| `0x14` | `FWPM` | Hold test | **Manual fan target (confirmed)**; `0xFF` when idle/auto; units unresolved |
| `0x16` | `CPTV` | name only | CPU temp value? |
| `0x17` | `GPTV` | name only | GPU temp value? |
| `0x19` | `FNTV` | name only | Fan-zone temp value? |
| `0xAB` b4–b6 | `FAN1`/`FAN2`/`FANT` | name only | Fan status flags |
| `0xAC` | `SDTM` | name only | Unknown |
| `0xAD` lo/hi | `FSSN`/`FANU` | name only | Unknown, 4 bits each |
| `0xB0` | `CTMP` | `TSZ0._TMP` = `2732 + CTMP*10`; live 75 °C vs iGPU 71 °C | CPU temperature, °C (confirmed) |

## Observed during profile switching (logs/idle-to-load.csv, Quiet→Performance→Cool→Quiet)

| Offset | DSDT name | Quiet | Perf | Cool | Meaning |
|---|---|---|---|---|---|
| `0x29` | – | 3 | 0 | 2 | Active profile (EC encoding; WMI Performance=1 lands as 0) |
| `0x0A` | `MINL` | 10 | 24 | 8 | Sustained/STAPM limit, W (likely) |
| `0x0B` | `FPPT` | 18 | 30 | 15 | Fast PPT, W |
| `0x0C` | `SPPT` | 12 | 25 | 10 | Slow PPT, W |
| `0x0D` | `SAPU` | 36 | 46 | 38 | APU skin-temperature (STT) limit °C (confirmed via SMU PM table) |

Fan behaviour: Quiet settles at 2900 RPM (~72 °C); Performance ramps to 5700 (= `FNMX`) with CTMP 101 °C; Cool pins 5700 regardless of temp. Ramp rate ~100 RPM/s both ways.

- `FWPM` (0x14) stayed `0xFF` throughout: not the EC's live target. No exposed byte tracks a fan target; only `FRPM` moves with the fan.
- `FNMN` (0x13) = 45 but fan ran at 29, so it is not a floor.
- `0xA7` (`CATT`): stepwise-updated temperature (every 15–30 s), candidate filtered control temp.
- `0xB2`, `0xB6`, `0xB7`: slow temperatures in 45–56 range (`EST3`/`EST1`/`EST2`). `0xB6` had two outlier reads (7, 4).
- `0xE3`/`0xE5`/`0xE7` (16-bit LE with next byte): ~0x109B–0x10A0, likely battery cell mV.
- `0xDB` toggles bit 4, `0xF1`/`0xF2` free-running counters.

## Write experiments

| Date | Sequence | Value | Result |
|---|---|---|---|
| 2026-09-25 | Direct (FWPM only) | `0x39` | Accepted and held for 20 s (EC did not overwrite), fan unchanged at 2900 RPM. Restore to `0xFF` verified. FWPM alone is inert. |
| 2026-09-25 | Pulse (FNSW 1→FWPM→FNSW 0) | `0x39` | `FRPM` transiently read back the strobed value (57), then 0, then real 2900 within ~1.5 s. Restore strobe of `0xFF` did the same (255 → 0 → 29). FNSW is a strobe the EC reacts to; effect is momentary. No other bytes changed. |
| 2026-09-25 | Hold (FNSW=1 for 20 s) | `0x39` | **Manual control works.** Fan audibly ramped; CPU 73→68 °C. `FRPM` read `0x39` from t=0 (shows target, not tach, in manual mode). No watchdog over 20 s (single write, never refreshed). `0xAB` bit 3 (`INIT`) 1→0 and `0x06` bit 6 1→0 while manual. On FNSW=0: FRPM 0,0,0 → 3500 → 3000 → 2800 → 2900 (auto resumed in ~2 s). |

### Manual fan control protocol (confirmed)

1. `0x0F` |= `0x08` (FNSW=1, read-modify-write, keep FANE bit 0)
2. `0x14` = target in **units of 100 RPM** (confirmed: `0x1D` held idle 2900 with no audible change and first post-release tach 2800; `0x39` sounded the same as Cool mode's 5700). Keep below `0x80` (signedness unknown; `0xFF` = sentinel).
3. Release: `0x0F` &= ~`0x08` (FNSW=0), `0x14` = `0xFF`. EC resumes auto in ~2 s.

- Speed range: `0x64` (10000) audibly louder than Cool mode's 5700, so profiles cap below the hardware limit. A/B steps 6100↔max (12 s each, starting from idle) showed a difference only in round one; likely confounded by the EC's ~100 RPM/s slew still ramping. Working conclusion: physical max ≈ 6100 (`0x3D`, matching `GTDC`'s 100% constant). Clean confirmation pending (settle at max first).
- **Minimum**: steps 2900→2500→2100→1700→1300 ran steadily; **900 stalled** (stop/start clicking = speed loop hunting). CPU 65→71 °C over the 90 s run at idle. Recommended floor `0x11` (1700 RPM).
- After release from 900, tach went 0 → 2500 in ~1 s, so the EC is not always slew-limited to ~100 RPM/s (that was seen only during auto profile transitions). The manual-mode ramp rate is unknown, which weakens the slew explanation for the 6100-vs-max A/B result.
- **Large FWPM changes cause a brief audible surge; small ones do not.** 400 RPM steps surged; rewriting the same value (2100→2100) and 100 RPM changes (2100↔2200) did not. Likely speed-loop overshoot on large steps. Controller should move the target in small increments (≤100–200 RPM per update), not jump. Threshold between 100 and 400 RPM not yet measured.
- No watchdog observed: if a controller dies with FNSW=1 the fan stays fixed. Controller must handle crash/exit.
- While FNSW=1, `0x11` echoes the target; there is no known live tach reading in manual mode.
- `FNSW` pulse (set→clear) only yields a ~1 cycle flicker.

## HP WMI handler (SSDT5, `\_SB.WMID.WMAA` → `WHCM`)

No firmware code writes `FWPM` except the uncalled `FSSP`, so there is no driver-free fan-set path.

| Cmd | Read | Write | Notes |
|---|---|---|---|
| `0x27` | – | returns `0xFF` | Stubbed regular-namespace feature (purpose unknown). **Not** Linux's fan-max, which is `0x27` in the separate GM namespace (command `0x20008`) |
| `0x28` | `GTDC(n)` | `STDC` | Read: `n=0` CTMP °C, `1` GPTP, `2` PHTP, `3` fan % = `FRPM*100/6100*100`, `4` BTTP. **Driver-free telemetry.** |
| `0x29` | `GFCC` | `SFCC` | Both go to SMM via `GHWI` (opaque) |
| `0x4C` | `GTPS` | `STPS` | Thermal profile; SMM via `GHWI(0x4C, 2)` → `SSMP = 0xC3` |

`GHWI` puts the payload in `HWBF` and triggers an SMI (`SSMP = 0xC3`); the logic runs in SMM, invisible to the OS. `GTDC` implies the fan's max speed is 6100 RPM.

## Thermal zones

- `TSZ2` is a fan-fault indicator, not a sensor: returns 20 °C normally, 90 °C when `FFAL` is set (via `_Q14` when `FANE == 0`).

## Thermal zone TSZ0 limits

- `_HOT` = `0x0F02` (111 °C)
- `_CRT` = `0x1388` (226.8 °C, effectively disabled; silicon PROCHOT/THERMTRIP protects instead)
