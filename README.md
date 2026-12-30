# PollingRateFix

[![license](https://img.shields.io/badge/license-MIT--0-blue.svg?style=flat-square)](LICENSE)
[![standard-readme compliant](https://img.shields.io/badge/readme%20style-standard-brightgreen.svg?style=flat-square)](https://github.com/RichardLitt/standard-readme)

Fixes high polling rate (>500 Hz, up to 8000 Hz) mouse stuttering in Super Battle Golf. Client-side: only you need it.

Moving a high-polling-rate mouse in Super Battle Golf floods Unity's main Win32 message queue with `WM_INPUT` packets, stalling the main thread during camera turns and menus. PollingRateFix moves Win32 Mouse Raw Input onto a dedicated background thread that batch-drains packets via `GetRawInputBuffer()`, coalesces motion, scroll, and button transitions, and injects them cleanly into Unity's Input System once per frame. Sensitivity, camera feel, mouse buttons, scroll wheel, menus, Alt-Tab, and Steam Overlay behave like vanilla—without the stutter.

## Table of Contents

- [Background](#background)
- [Install](#install)
- [Usage](#usage)
- [How it works](#how-it-works)
- [Known issues](#known-issues)
- [Building from source](#building-from-source)
- [Verification](#verification)
- [Files](#files)
- [API](#api)
- [Maintainers](#maintainers)
- [Contributing](#contributing)
- [License](#license)

## Background

Profiling Super Battle Golf (`1.4.1-823`, Unity `6000.3.27f2`, `Unity.InputSystem 1.20.1`) at 500–8000 Hz showed that managed `Unity.InputSystem` (`FastMouse.MergeForward`) merges thousands of mouse events in under 0.4 ms. The freezes (52 ms at 2000 Hz, 345 ms at 4000 Hz, and up to 1,348 ms at 8000 Hz) happen inside native Win32 message pumping on Unity's main `HWND`, where Unity registers Mouse Raw Input with default flags (`0x0`, foreground + legacy messages enabled) alongside overlay hooks such as Steam Overlay (`gameoverlayrenderer64.dll`) and RivaTuner (`RTSSHooks64.dll`).

Measured on an 8000 Hz mouse at 360 Hz (2560x1440):

| Context | Vanilla (8000 Hz) | With PollingRateFix (8000 Hz) |
|---|---|---|
| Gameplay camera turns (`Locked`) | 25–169 FPS, 371–922 ms freezes | 360.0 FPS locked, 2.9–3.0 ms p95, 0 spikes >12 ms |
| Main Menu / Pause (`Unlocked`) | 254–307 FPS, 67–159 ms freezes | 355–360 FPS, 2.9–3.6 ms p95, 0 spikes >12 ms |
| Steam Overlay (`Unlocked`) | Severe hitches | 352 FPS, 3.45 ms p95, 0 spikes >12 ms |

PollingRateFix is a BepInEx 5 plugin for Windows x64. It uses zero Harmony patches and has no reference to `GameAssembly.dll`.

### See Also

- [BepInEx](https://github.com/BepInEx/BepInEx), the mod loader
- [Win32 `GetRawInputBuffer`](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getrawinputbuffer), the Windows Raw Input batch API

## Install

### Dependencies

- [BepInEx 5](https://github.com/BepInEx/BepInEx) for Windows x64 (`BepInEx-BepInExPack-5.4.2305` on Thunderstore).
- **Client-side only.** Only you need it; works in any lobby with any host.

### With a mod manager

Install `PollingRateFix` from Thunderstore using r2modman or another Thunderstore mod manager. BepInEx is installed automatically as a dependency.

### By hand

Install BepInEx 5 into the game folder, launch the game once, and copy `PollingRateFix.dll` into the plugins folder:

```
Super Battle Golf/
└── BepInEx/
    └── plugins/
        └── PollingRateFix/
            └── PollingRateFix.dll
```

## Usage

PollingRateFix works automatically on launch with no setup required.

Settings are stored in `BepInEx/config/com.lmkhenlo.pollingratefix.cfg` (created on first launch) and can be edited live in-game with ReConfig, via r2modman's **Config editor**, or by hand:

```ini
[General]
## Offload high-polling-rate mouse Raw Input to a dedicated background GetRawInputBuffer thread.
Enabled = true

## Also apply RIDEV_NOLEGACY Raw Input offloading in unlocked menus (auto-yields for Steam Overlay, ReConfig, DevConsole, and window borders).
FixUnlockedMenus = true

## Optional hotkey to toggle PollingRateFix on/off in-game (synced with config; None disables the hotkey).
ToggleKey = None

## Optional hotkey to toggle FixUnlockedMenus on/off in-game (synced with config; None disables the hotkey).
UnlockedMenuToggleKey = None

[Debug]
## Log mode transitions and periodic raw packet drain / batch coalescing statistics.
LogStats = false
```

Toggling `General.Enabled` or `General.FixUnlockedMenus`—whether through ReConfig or a bound hotkey—takes effect immediately and stays in sync with the config file.

To confirm the plugin loaded, check `BepInEx/LogOutput.log` for `PollingRateFix 0.1.0 loaded (...)`.

## How it works

PollingRateFix runs a dedicated background thread (`RawMouseThread`) owning a hidden Win32 message-only window (`HWND_MESSAGE`) and coordinates it with Unity's main thread (`MouseBridge`):

- **Global `NoLegacy` mode (`0x130` = `RIDEV_NOLEGACY | RIDEV_INPUTSINK`):** Saves Unity's original Mouse Raw Input registration (`GetRegisteredRawInputDevices`) and registers the background `HWND_MESSAGE` with `RIDEV_NOLEGACY | RIDEV_INPUTSINK`. Because Win32 Mouse Raw Input registration is per-process, high-polling-rate `WM_INPUT` and legacy mouse message storms bypass Unity's main thread across both locked gameplay and unlocked Super Battle Golf menus (`FixUnlockedMenus = true`). `RawMouseThread` batch-drains packets via `GetRawInputBuffer()`, and `MouseBridge` injects a single coalesced `MouseState` per frame in `InputSystem.onBeforeUpdate` (using live `GetCursorPos` + `ScreenToClient` coordinates in unlocked menus, exact ordered button transitions, raw `(dx, -dy)` deltas, and scroll scaled to `InputSettings.scrollDeltaBehavior`).
- **Live hardware button reconciliation:** Uses `GetAsyncKeyState` (respecting `SM_SWAPBUTTON`) to seed button state on mode transitions, reconcile any missed/delayed releases within one frame, and track carried-over held buttons when leaving `NoLegacy` mode so mouse buttons cannot stick.
- **Automatic `LegacyPassthrough` fallback (`0x100` = `RIDEV_INPUTSINK`):** Automatically drops `RIDEV_NOLEGACY` while **Steam Overlay** (`GameManager.IsSteamOverlayActive`), **ReConfig**, **DevConsoleGui**, or **BepInEx ConfigurationManager** is open (detected via optional reflection with zero hard dependencies), or while the cursor leaves the game client rectangle (windowed titlebar, borders, close button, or another monitor).
- **Exact restore & fault isolation:** On focus loss / Alt-Tab, disabling `Enabled`, shutdown, `AppDomain.ProcessExit`, or worker failure, Unity's saved Mouse Raw Input registration is immediately restored. A periodic check reclaims registration if an overlay clears or replaces it, and a consecutive-failure circuit breaker prevents retry spam if the OS denies registration.

## Known issues

- **Windows x64 only.** Uses 64-bit Win32 Raw Input struct layouts; stays inactive on non-Windows or 32-bit platforms.
- **Unknown third-party IMGUI (`OnGUI`) mod overlays:** Steam Overlay, ReConfig, DevConsoleGui, and BepInEx ConfigurationManager are detected automatically. Any other mod overlay that reads mouse input exclusively from Unity's `OnGUI` (`Event.current`) instead of `Unity.InputSystem.Mouse` will not receive clicks in menus while `FixUnlockedMenus` is enabled; set `General.FixUnlockedMenus = false` or bind `General.UnlockedMenuToggleKey` if needed.
- **`Mouse.current.clickCount` in `NoLegacy` mode:** Coalesced `MouseState` events write `clickCount = 0`. Unity's `InputSystemUIInputModule` tracks its own click-count timer and is unaffected.

## Building from source

**A. Without the .NET SDK (PowerShell 7):**

```powershell
pwsh ./build.ps1
```

Optional parameters: `-GameDir`, `-ManagedDir`, `-BepInExCore`, `-OutDir`, `-InstallTo`, and `-Package`. Output defaults to `build/plugins/PollingRateFix.dll`.

**B. With the .NET SDK:**

```powershell
dotnet build plugin/PollingRateFix.csproj -c Release
```

Output is `plugin/bin/Release/PollingRateFix.dll`. Neither build copies into r2modman profiles automatically unless `-InstallTo` is explicitly passed.

**Running the offline verification suite (.NET 8+):**

```powershell
dotnet run --project tests/PollingRateFix.Tests.csproj -c Release
```

## Verification

- **In game (Super Battle Golf `1.4.1-823`, BepInEx `5.4.23.5`, 8000 Hz mouse):** Verified gameplay camera movement, LMB/RMB hold/release, scroll, Main Menu, Pause menu, Alt-Tab, ReConfig, and Steam Overlay across `NoLegacy` and automatic `LegacyPassthrough` fallbacks.
- **Automated offline & live Win32 test suite (`tests/PollingRateFix.Tests.csproj`):** Verifies x64 struct sizes and field offsets (`RAWINPUTDEVICE`, `RAWINPUTHEADER`, `RAWMOUSE`, `WNDCLASSEXW`, `MSG`, `POINT`, `RECT`), `Unity.InputSystem.LowLevel.MouseState` and `MouseButton` parity, synthetic `RAWINPUT` packet decoding (8-byte `NEXTRAWINPUTBLOCK` alignment, `MOUSE_MOVE_ABSOLUTE` filtering, same-packet button down+up transitions, signed 16-bit scroll, malformed `dwSize` guards, mode-switch epoch isolation, hardware button reconciliation, left/right button swap), concurrent producer/mode-switch stress testing, and repeated live Win32 `HWND_MESSAGE` + `RegisterRawInputDevices` lifecycle cycles (114/114 checks).
- **Strict compilation:** Builds with `WarningLevel=5`, `AnalysisLevel=latest`, and `TreatWarningsAsErrors=true` (0 warnings, 0 errors), and references no `GameAssembly.dll` or networking assemblies.

## Files

| Area | File | Purpose |
|---|---|---|
| **Plugin** | `plugin/PollingRateFix.csproj` | .NET SDK project file |
| | `plugin/src/AssemblyInfo.cs` | Assembly version metadata |
| | `plugin/src/Plugin.cs` | BepInEx entry point and config bindings |
| | `plugin/src/Win32RawInput.cs` | Win32 x64 Raw Input, cursor, and async button P/Invoke definitions |
| | `plugin/src/RawMouseThread.cs` | Background `HWND_MESSAGE` thread and `GetRawInputBuffer` coalescer |
| | `plugin/src/OverlayDetector.cs` | Optional reflection detection for Steam Overlay and IMGUI overlays |
| | `plugin/src/MouseBridge.cs` | Unity Input System bridge, mode state machine, reconciliation, and restore logic |
| **Tests** | `tests/PollingRateFix.Tests.csproj` | Offline ABI, decoder, concurrency, and Win32 lifecycle test project |
| | `tests/Program.cs` | Automated verification suite entry point |
| **Thunderstore** | `thunderstore/manifest.json` | Thunderstore package metadata |
| | `thunderstore/icon.png` | Thunderstore package icon (`256×256` PNG) |
| | `thunderstore/README.md` | Short player-facing Thunderstore README |
| **Build & Repo** | `build.ps1` | SDK-free PowerShell 7 build and Thunderstore packager |
| | `README.md` | Project documentation |
| | `CHANGELOG.md` | Release history |
| | `LICENSE` | MIT-0 license |
| | `.editorconfig` | Formatting and naming conventions |
| | `.gitattributes` | Line-ending and binary rules |
| | `.gitignore` | Build and editor ignores |

## API

PollingRateFix is a plugin, not a library. Other BepInEx plugins can reference its GUID:

```csharp
[BepInDependency(PollingRateFix.Plugin.Guid, BepInDependency.DependencyFlags.SoftDependency)] // "com.lmkhenlo.pollingratefix"
public class MyPlugin : BaseUnityPlugin { }
```

- `PollingRateFix.Plugin.Guid`, `Name`, and `Version` are public constants. There is no other public API.

## Maintainers

lmkHenlo, <ps.meiisbei@gmail.com>

## Contributing

Questions, bug reports, and contributions are welcome by email to <ps.meiisbei@gmail.com>. Please attach `BepInEx/LogOutput.log` when reporting a problem.

Commit messages follow [Conventional Commits](https://www.conventionalcommits.org/en/v1.0.0/): `feat:`, `fix:`, `perf:`, `refactor:`, `style:`, `docs:`, and `chore:`, with `BREAKING CHANGE:` for removed or renamed config settings.

If you edit this README, please follow the [standard-readme](https://github.com/RichardLitt/standard-readme) specification.

## License

[MIT-0](LICENSE) © 2026 lmkHenlo
