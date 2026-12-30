# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [Unreleased]

### Changed

- **License:** relicensed from MIT to MIT No Attribution (`MIT-0`).

## [0.1.0] - 2026-12-08

### Added

- Dedicated background Win32 Raw Input thread (`GetRawInputBuffer`) that batch-drains high-polling-rate (>500 Hz, up to 8000 Hz) mouse packets off Unity's main message queue and injects a single coalesced `MouseState` per frame into `Unity.InputSystem`, eliminating camera-turn and menu freezes in Super Battle Golf.
- Global `RIDEV_NOLEGACY` offloading across both locked gameplay and unlocked menus (`General.FixUnlockedMenus`, enabled by default), keeping vanilla camera sensitivity, scroll wheel scaling, and live client cursor tracking intact.
- Hardware button state reconciliation (`GetAsyncKeyState` with left/right button swap support) across mode transitions and idle frames to prevent stuck mouse buttons.
- Automatic `LegacyPassthrough` fallback while Steam Overlay, ReConfig, DevConsole, or BepInEx ConfigurationManager is open, or while the cursor moves onto window titlebars, borders, or another monitor.
- Automatic restore of Unity's saved Mouse Raw Input registration on Alt-Tab / focus loss, when disabled, or on shutdown, plus periodic ownership verification and failure circuit-breaking.
- Live config settings (`BepInEx/config/com.lmkhenlo.pollingratefix.cfg`) with optional in-game toggle hotkeys (`General.ToggleKey`, `General.UnlockedMenuToggleKey`) and optional diagnostics (`Debug.LogStats`).
- Support for Windows x64 (`BepInEx 5.4.2305`, tested on Super Battle Golf `1.4.1-823`). Client-side only with zero `GameAssembly.dll` references or Harmony patches.
