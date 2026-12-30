# PollingRateFix

[![license](https://img.shields.io/badge/license-MIT--0-blue.svg?style=flat-square)](https://github.com/lmkHenlo/PollingRateFix/blob/master/LICENSE)

Fixes high polling rate (>500 Hz, up to 8000 Hz) mouse stuttering and frame freezes in Super Battle Golf. Client-side: only you need it.

Version 0.1.0, tested on Super Battle Golf 1.4.1-823 (Unity 6000.3.27f2) with BepInEx 5.4.23.5.

## What it does

On Windows, moving a 1000–8000 Hz mouse in Super Battle Golf can flood Unity's main Win32 message loop with `WM_INPUT` packets, causing severe camera hitches and multi-hundred-millisecond freezes (especially alongside overlays such as Steam Overlay or RTSS).

PollingRateFix offloads Win32 Mouse Raw Input onto a dedicated background thread that batch-drains packets with `GetRawInputBuffer()`, coalesces them per frame, and feeds them directly into Unity's Input System with identical vanilla sensitivity, buttons, and scroll behavior.

- **Gameplay & menus:** Eliminates camera-turn and menu cursor stutters/freezes at 1000–8000 Hz while keeping 1:1 raw delta, scroll, live cursor positioning, and hardware-reconciled mouse buttons.
- **Automatic overlay & window fallbacks:** Automatically yields legacy mouse messages while Steam Overlay, ReConfig, or DevConsole is open, or when the cursor moves onto window titlebars, borders, or a second monitor.
- **Safe restore:** Automatically restores vanilla Unity Raw Input on Alt-Tab / focus loss, when disabled, or on exit.

## Install

You need [BepInEx 5](https://github.com/BepInEx/BepInEx) (`BepInEx-BepInExPack-5.4.2305`, installed automatically by mod managers). Windows x64 only.

- **With r2modman or another Thunderstore mod manager:** install `PollingRateFix`.
- **By hand:** copy `PollingRateFix.dll` into `Super Battle Golf/BepInEx/plugins/PollingRateFix/`.

Client-side only: works in any lobby regardless of host or other players' mods.

## Settings

Edit `BepInEx/config/com.lmkhenlo.pollingratefix.cfg`, use r2modman's **Config editor**, or change settings live in-game with ReConfig:

| Setting | Default | What it does |
|---|---|---|
| `General.Enabled` | `true` | Turns PollingRateFix on or off live. `false` immediately restores vanilla Unity Mouse Raw Input. |
| `General.FixUnlockedMenus` | `true` | Also applies `RIDEV_NOLEGACY` Raw Input offloading in unlocked menus (automatically yields for Steam Overlay, ReConfig, DevConsole, and window borders). |
| `General.ToggleKey` | `None` | Optional hotkey to toggle `General.Enabled` live in-game (stays in sync with config). |
| `General.UnlockedMenuToggleKey` | `None` | Optional hotkey to toggle `General.FixUnlockedMenus` live in-game (stays in sync with config). |
| `Debug.LogStats` | `false` | Logs mode transitions and periodic raw-packet coalescing statistics to `BepInEx/LogOutput.log`. |

## Good to know

- **Windows x64 only.** On other platforms the plugin logs a warning and stays inactive.
- **Compatible with SliderSens, ReConfig, LightGreen, VCTextLobby, and SBGVR.** PollingRateFix does not patch `GameAssembly.dll` and touches no game networking.

## Contact

Questions and bug reports: lmkHenlo, <ps.meiisbei@gmail.com>. Please attach `BepInEx/LogOutput.log` when reporting a problem.

## License

MIT-0 © 2026 lmkHenlo
