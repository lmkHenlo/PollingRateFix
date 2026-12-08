using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Threading;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.InputSystem.LowLevel;

namespace PollingRateFix
{
    internal enum BridgeMode
    {
        Off,
        /// <summary>
        /// RIDEV_NOLEGACY | RIDEV_INPUTSINK (0x130): suppresses all legacy Win32 mouse messages
        /// to Unity's window and injects coalesced full MouseState (position, delta, scroll, buttons)
        /// once per frame. Active in locked gameplay AND in unlocked SBG menus while cursor is inside
        /// the client area and no legacy-dependent overlay (Steam Overlay, ReConfig, DevConsole) is open.
        /// </summary>
        NoLegacy,
        /// <summary>
        /// RIDEV_INPUTSINK only (0x100): offloads WM_INPUT while keeping Windows legacy mouse
        /// messages active for Steam Overlay, ReConfig (IMGUI), DevConsole, or windowed titlebar/borders.
        /// </summary>
        LegacyPassthrough
    }

    /// <summary>
    /// Bridges RawMouseThread into Unity's InputSystem with global RIDEV_NOLEGACY (0x130)
    /// across gameplay and in-game menus, automatically yielding to LegacyPassthrough (0x100)
    /// for Steam Overlay, ReConfig / IMGUI overlays, and windowed titlebar/border interaction,
    /// and restoring vanilla Unity Mouse RawInput on focus loss, disable, or shutdown.
    /// </summary>
    internal sealed class MouseBridge : MonoBehaviour
    {
        private const int MaxConsecutiveFailures = 3;

        private static readonly PropertyInfo ScrollDeltaBehaviorProperty =
            typeof(InputSettings).GetProperty("scrollDeltaBehavior", BindingFlags.Public | BindingFlags.Instance);

        private readonly List<ushort> _transitionsScratch = new List<ushort>(16);
        private readonly OverlayDetector _overlays = new OverlayDetector();
        private readonly object _regLock = new object();

        private RawMouseThread _thread;
        private bool _active;
        private bool _fixUnlockedMenus;
        private BridgeMode _mode = BridgeMode.Off;
        private bool _subscribedBeforeUpdate;
        private bool _hasSavedUnityReg;
        private Win32RawInput.RAWINPUTDEVICE _unityMouseReg;
        private int _consecutiveFailures;
        private int _shutdownStarted;
        private bool _swapLeftRight;
        private ushort _heldFromNoLegacyMask;

        private float _verifyTimer;
        private float _statsTimer;
        private long _lastStatsPackets;
        private long _lastStatsBatches;
        private long _injectedEvents;
        private long _lastStatsInjected;
        private long _beforeUpdateCalls;
        private long _lastStatsBeforeUpdate;
        private long _reconcileCount;
        private long _lastStatsReconciles;

        internal bool Active => _active;
        internal BridgeMode Mode => _mode;

        internal void Initialize(RawMouseThread thread, bool startActive, bool fixUnlockedMenus)
        {
            _thread = thread;
            _active = startActive;
            _fixUnlockedMenus = fixUnlockedMenus;
            Application.focusChanged += OnFocusChanged;
            Application.quitting += OnAppQuitting;
        }

        internal void SetActive(bool active)
        {
            if (_active == active)
                return;

            _active = active;
            if (active)
                _consecutiveFailures = 0;
            else
                TransitionTo(BridgeMode.Off, "disabled", flushNoLegacy: true);

            Plugin.Log.LogInfo(
                $"PollingRateFix {(active ? "ENABLED" : "DISABLED")} (lock={Cursor.lockState}, " +
                $"focused={Application.isFocused}, unlockedMenus={_fixUnlockedMenus}).");
        }

        internal void SetFixUnlockedMenus(bool enabled)
        {
            if (_fixUnlockedMenus == enabled)
                return;

            _fixUnlockedMenus = enabled;
            Plugin.Log.LogInfo($"FixUnlockedMenus {(enabled ? "ENABLED" : "DISABLED")} (lock={Cursor.lockState}, currentMode={_mode}).");
        }

        private void OnFocusChanged(bool focused)
        {
            if (!focused && _mode != BridgeMode.Off)
                TransitionTo(BridgeMode.Off, "focus lost", flushNoLegacy: true);
        }

        private void OnAppQuitting()
        {
            Shutdown();
        }

        private void OnDestroy()
        {
            Shutdown();
        }

        internal void Shutdown()
        {
            if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0)
                return;

            Application.focusChanged -= OnFocusChanged;
            Application.quitting -= OnAppQuitting;
            UnsubscribeBeforeUpdate();

            if (_mode != BridgeMode.Off)
                TransitionTo(BridgeMode.Off, "shutdown", flushNoLegacy: false);

            RawMouseThread thread = Interlocked.Exchange(ref _thread, null);
            thread?.Dispose();
        }

        /// <summary>
        /// Thread-safe teardown invoked from AppDomain.ProcessExit (which may run off Unity's main
        /// thread). Avoids Unity and InputSystem APIs and only performs native Win32 restore + stop.
        /// </summary>
        internal void ShutdownFromProcessExit()
        {
            if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0)
                return;

            Win32RawInput.RAWINPUTDEVICE savedReg;
            bool hasSaved;
            lock (_regLock)
            {
                savedReg = _unityMouseReg;
                hasSaved = _hasSavedUnityReg;
            }

            if (hasSaved)
                Win32RawInput.RegisterMouse(savedReg.hwndTarget, savedReg.dwFlags, out _);

            RawMouseThread thread = Interlocked.Exchange(ref _thread, null);
            thread?.Dispose();
        }

        private void SubscribeBeforeUpdate()
        {
            if (_subscribedBeforeUpdate)
                return;
            InputSystem.onBeforeUpdate += OnBeforeInputUpdate;
            _subscribedBeforeUpdate = true;
        }

        private void UnsubscribeBeforeUpdate()
        {
            if (!_subscribedBeforeUpdate)
                return;
            try { InputSystem.onBeforeUpdate -= OnBeforeInputUpdate; }
            catch { /* ignore on shutdown */ }
            _subscribedBeforeUpdate = false;
        }

        private void Update()
        {
            if (Volatile.Read(ref _shutdownStarted) != 0)
                return;

            Keyboard kb = Keyboard.current;
            if (kb != null)
            {
                if (IsKeyPressed(kb, Plugin.ToggleKey.Value))
                {
                    bool next = !_active;
                    Plugin.Enabled.Value = next;
                    SetActive(next);
                }

                if (IsKeyPressed(kb, Plugin.UnlockedMenuToggleKey.Value))
                {
                    bool next = !_fixUnlockedMenus;
                    Plugin.FixUnlockedMenus.Value = next;
                    SetFixUnlockedMenus(next);
                }
            }

            if (_thread == null || !_thread.IsRunning)
            {
                if (_mode != BridgeMode.Off)
                {
                    Plugin.Log.LogError("Background RawMouseThread stopped unexpectedly; restoring vanilla Unity Mouse RawInput.");
                    TransitionTo(BridgeMode.Off, "worker thread stopped", flushNoLegacy: false);
                }
                _active = false;
                return;
            }

            BridgeMode desired = ComputeDesiredMode(out string reason);
            if (desired != _mode)
            {
                TransitionTo(desired, reason, flushNoLegacy: true);
            }
            else if (_mode != BridgeMode.Off)
            {
                _verifyTimer += Time.unscaledDeltaTime;
                if (_verifyTimer >= 0.5f)
                {
                    _verifyTimer = 0f;
                    VerifyRegistration();
                }

                if (Plugin.LogStats.Value)
                {
                    _statsTimer += Time.unscaledDeltaTime;
                    if (_statsTimer >= 5.0f)
                    {
                        EmitStats(_statsTimer);
                        _statsTimer = 0f;
                    }
                }
            }
        }

        private static bool IsKeyPressed(Keyboard kb, Key key)
        {
            if (key == Key.None)
                return false;

            int index = (int)key - (int)Key.Space;
            if ((uint)index >= (uint)kb.allKeys.Count)
                return false;

            KeyControl control = kb[key];
            return control != null && control.wasPressedThisFrame;
        }

        private IntPtr GetGameHwnd()
        {
            lock (_regLock)
            {
                if (_hasSavedUnityReg && _unityMouseReg.hwndTarget != IntPtr.Zero)
                    return _unityMouseReg.hwndTarget;
            }
            return Win32RawInput.GetForegroundWindow();
        }

        private BridgeMode ComputeDesiredMode(out string reason)
        {
            if (!_active)
            {
                reason = "disabled";
                return BridgeMode.Off;
            }
            if (!Application.isFocused)
            {
                reason = "unfocused";
                return BridgeMode.Off;
            }
            if (Mouse.current == null)
            {
                reason = "no mouse";
                return BridgeMode.Off;
            }

            if (Cursor.lockState == CursorLockMode.Locked)
            {
                reason = "cursor Locked";
                return BridgeMode.NoLegacy;
            }

            if (!_fixUnlockedMenus)
            {
                reason = $"cursor {Cursor.lockState}";
                return BridgeMode.Off;
            }

            // Yield RIDEV_NOLEGACY for overlays that read Win32 WM_* or Unity IMGUI Event.current
            if (_overlays.IsLegacyOverlayOpen(out string overlayName))
            {
                reason = $"overlay {overlayName}";
                return BridgeMode.LegacyPassthrough;
            }

            // Yield RIDEV_NOLEGACY when cursor is on window titlebar/border or outside client area
            IntPtr gameHwnd = GetGameHwnd();
            if (gameHwnd != IntPtr.Zero && !Win32RawInput.TryGetClientCursor(gameHwnd, out _, out _, out _, out _))
            {
                reason = "cursor outside client";
                return BridgeMode.LegacyPassthrough;
            }

            reason = $"cursor {Cursor.lockState}";
            return BridgeMode.NoLegacy;
        }

        private static uint FlagsForMode(BridgeMode mode)
        {
            return mode == BridgeMode.NoLegacy
                ? (Win32RawInput.RidevNoLegacy | Win32RawInput.RidevInputSink)
                : Win32RawInput.RidevInputSink;
        }

        private void RecordFailure(string context)
        {
            _consecutiveFailures++;
            if (_consecutiveFailures >= MaxConsecutiveFailures)
            {
                _active = false;
                Plugin.Log.LogError(
                    $"Disabling PollingRateFix for this session after {_consecutiveFailures} consecutive failures ({context}). " +
                    "Toggle Enabled off/on in config to retry.");
            }
        }

        private void TransitionTo(BridgeMode target, string reason, bool flushNoLegacy)
        {
            if (target == _mode)
                return;

            BridgeMode previous = _mode;

            // If leaving NoLegacy normally, flush any final button transitions before handing back legacy messages
            if (flushNoLegacy && previous == BridgeMode.NoLegacy)
            {
                try { FlushNoLegacyToUnity(); }
                catch (Exception e) { Plugin.Log.LogWarning($"Flush on leaving NoLegacy mode failed: {e.Message}"); }
            }

            if (target == BridgeMode.Off)
            {
                _mode = BridgeMode.Off;
                UnsubscribeBeforeUpdate();
                _thread?.SetAccepting(false, false, 0);

                Win32RawInput.RAWINPUTDEVICE savedReg;
                bool hasSaved;
                lock (_regLock)
                {
                    savedReg = _unityMouseReg;
                    hasSaved = _hasSavedUnityReg;
                }

                if (hasSaved)
                {
                    if (!Win32RawInput.RegisterMouse(savedReg.hwndTarget, savedReg.dwFlags, out int err))
                    {
                        Plugin.Log.LogError(
                            $"Failed to restore Unity Mouse RawInput (hwnd=0x{savedReg.hwndTarget.ToInt64():X}, " +
                            $"flags=0x{savedReg.dwFlags:X}, Win32 err={err})!");
                    }
                }

                if (flushNoLegacy && previous == BridgeMode.NoLegacy)
                    ReconcileButtonsAfterLeavingNoLegacy();

                if (Plugin.LogStats.Value && _thread != null)
                {
                    long pkt = _thread.TotalPackets - _lastStatsPackets;
                    long batches = _thread.TotalBatches - _lastStatsBatches;
                    long inj = _injectedEvents - _lastStatsInjected;
                    Plugin.Log.LogInfo(
                        $"Disengaged {previous} -> Off ({reason}): drained {pkt} raw packets in {batches} batches " +
                        $"(maxBatch={_thread.MaxPacketsInBatch}, bufErr={_thread.BufferErrors}) -> {inj} Unity events.");
                }
                return;
            }

            // Transitioning into NoLegacy or LegacyPassthrough
            try
            {
                IntPtr bgHwnd = _thread.Hwnd;
                if (bgHwnd == IntPtr.Zero)
                    return;

                bool hasSaved;
                Win32RawInput.RAWINPUTDEVICE savedReg;
                if (Win32RawInput.TryGetRegisteredMouse(out Win32RawInput.RAWINPUTDEVICE current))
                {
                    lock (_regLock)
                    {
                        if (current.hwndTarget != bgHwnd)
                        {
                            _unityMouseReg = current;
                            _hasSavedUnityReg = true;
                        }
                        hasSaved = _hasSavedUnityReg;
                        savedReg = _unityMouseReg;
                    }
                }
                else
                {
                    lock (_regLock)
                    {
                        hasSaved = _hasSavedUnityReg;
                        savedReg = _unityMouseReg;
                    }
                    if (!hasSaved)
                    {
                        // Wait until Unity finishes registering its mouse RawInput device on boot
                        return;
                    }
                }

                bool trackButtons = target == BridgeMode.NoLegacy;
                _swapLeftRight = Win32RawInput.IsMouseButtonsSwapped();
                ushort seedButtons = trackButtons ? Win32RawInput.ReadHardwareMouseButtons(_swapLeftRight) : (ushort)0;
                _thread.SetAccepting(true, trackButtons, seedButtons, _swapLeftRight);

                uint flags = FlagsForMode(target);
                if (!Win32RawInput.RegisterMouse(bgHwnd, flags, out int err))
                {
                    _thread.SetAccepting(false, false, 0);
                    Plugin.Log.LogError($"RegisterRawInputDevices(bgHwnd, 0x{flags:X}) failed (Win32 err={err}). Staying in {previous}.");
                    if (previous != BridgeMode.Off)
                        TransitionTo(BridgeMode.Off, "register failed", flushNoLegacy: false);
                    RecordFailure($"RegisterRawInputDevices err={err}");
                    return;
                }

                if (trackButtons)
                {
                    _heldFromNoLegacyMask = 0;
                    ushort postHw = Win32RawInput.ReadHardwareMouseButtons(_swapLeftRight);
                    if (postHw != seedButtons)
                        _thread.ReconcileButtons(postHw);
                    SyncUnityButtonsIfMismatched(Mouse.current, postHw, "enter NoLegacy");
                }
                else if (previous == BridgeMode.NoLegacy)
                {
                    ReconcileButtonsAfterLeavingNoLegacy();
                }

                SubscribeBeforeUpdate();
                _mode = target;
                _consecutiveFailures = 0;
                _verifyTimer = 0f;
                _statsTimer = 0f;
                _lastStatsPackets = _thread.TotalPackets;
                _lastStatsBatches = _thread.TotalBatches;
                _lastStatsInjected = _injectedEvents;
                _lastStatsBeforeUpdate = _beforeUpdateCalls;
                _lastStatsReconciles = _reconcileCount;

                if (Plugin.LogStats.Value)
                {
                    Plugin.Log.LogInfo(
                        $"Mode {previous} -> {target} ({reason}): bgHwnd=0x{bgHwnd.ToInt64():X}, flags=0x{flags:X} " +
                        $"(saved Unity hwnd=0x{savedReg.hwndTarget.ToInt64():X}, flags=0x{savedReg.dwFlags:X}).");
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogError($"Error transitioning to {target}: {e}");
                TransitionTo(BridgeMode.Off, "transition error", flushNoLegacy: false);
                RecordFailure($"transition exception: {e.GetType().Name}");
            }
        }

        private void VerifyRegistration()
        {
            if (_mode == BridgeMode.Off || _thread == null)
                return;

            IntPtr bgHwnd = _thread.Hwnd;
            if (bgHwnd == IntPtr.Zero)
                return;

            uint expectedFlags = FlagsForMode(_mode);
            bool hasReg = Win32RawInput.TryGetRegisteredMouse(out Win32RawInput.RAWINPUTDEVICE current);

            if (hasReg && current.hwndTarget == bgHwnd && current.dwFlags == expectedFlags)
                return;

            if (hasReg && current.hwndTarget != bgHwnd)
            {
                lock (_regLock)
                {
                    _unityMouseReg = current;
                    _hasSavedUnityReg = true;
                }
            }

            if (Win32RawInput.RegisterMouse(bgHwnd, expectedFlags, out int err))
            {
                _consecutiveFailures = 0;
                Plugin.Log.LogInfo(
                    $"Reclaimed Mouse RawInput for {_mode} mode (flags=0x{expectedFlags:X}, " +
                    $"prior={(hasReg ? $"hwnd=0x{current.hwndTarget.ToInt64():X}" : "none")}).");
            }
            else
            {
                Plugin.Log.LogWarning($"Failed to reclaim Mouse RawInput (Win32 err={err}); disengaging.");
                TransitionTo(BridgeMode.Off, "reclaim failed", flushNoLegacy: false);
                RecordFailure($"reclaim err={err}");
            }
        }

        private void OnBeforeInputUpdate()
        {
            _beforeUpdateCalls++;
            if (_mode == BridgeMode.Off || _thread == null)
                return;

            InputUpdateType updateType = InputState.currentUpdateType;
            InputSettings settings = InputSystem.settings;
            InputUpdateType expected = (settings != null && settings.updateMode == InputSettings.UpdateMode.ProcessEventsInFixedUpdate)
                ? InputUpdateType.Fixed
                : InputUpdateType.Dynamic;
            if (updateType != expected)
                return;

            try
            {
                if (_mode == BridgeMode.NoLegacy)
                    FlushNoLegacyToUnity();
                else if (_mode == BridgeMode.LegacyPassthrough)
                    FlushLegacyPassthroughDeltaToUnity();
            }
            catch (Exception e)
            {
                Plugin.Log.LogError($"Error injecting coalesced mouse input ({_mode}); disabling for this session: {e}");
                _active = false;
                TransitionTo(BridgeMode.Off, "inject error", flushNoLegacy: false);
            }
        }

        private static float GetScrollScale()
        {
            if (ScrollDeltaBehaviorProperty == null)
                return 1f;

            InputSettings settings = InputSystem.settings;
            if (settings == null)
                return 1f / 120f;

            object value = ScrollDeltaBehaviorProperty.GetValue(settings);
            return value != null && Convert.ToInt32(value, CultureInfo.InvariantCulture) == 1 ? 1f : (1f / 120f);
        }

        private Vector2 ReadCurrentCursorPositionForNoLegacy(Mouse mouse, out bool positionChanged)
        {
            Vector2 currentUnityPos = mouse.position.ReadValue();
            if (Cursor.lockState == CursorLockMode.Locked)
            {
                positionChanged = false;
                return currentUnityPos;
            }

            IntPtr gameHwnd = GetGameHwnd();
            if (!Win32RawInput.TryGetClientCursor(gameHwnd, out int cx, out int cy, out int cw, out int ch))
            {
                positionChanged = false;
                return currentUnityPos;
            }

            int sw = Screen.width;
            int sh = Screen.height;
            float x = cw == sw ? cx : (float)cx * sw / cw;
            float y = ch == sh ? (ch - 1 - cy) : (float)(ch - 1 - cy) * sh / ch;
            Vector2 livePos = new Vector2(x, y);
            positionChanged = (livePos - currentUnityPos).sqrMagnitude > 0.01f;
            return livePos;
        }

        private void FlushNoLegacyToUnity()
        {
            if (_thread == null)
                return;

            Mouse mouse = Mouse.current;
            if (mouse == null || !mouse.added)
                return;

            bool hasInput = _thread.TryTakeFrameInput(
                out int dx, out int dy,
                out int scrollXRaw, out int scrollYRaw,
                out ushort currentButtons,
                _transitionsScratch);

            ushort hwButtons = Win32RawInput.ReadHardwareMouseButtons(_swapLeftRight);
            Vector2 pos = ReadCurrentCursorPositionForNoLegacy(mouse, out bool positionChanged);
            int tCount = _transitionsScratch.Count;

            if (tCount == 0)
            {
                ushort unityButtons = ReadCurrentUnityButtons(mouse);
                bool buttonDesync = hwButtons != unityButtons || hwButtons != currentButtons;
                if (buttonDesync)
                {
                    _thread.ReconcileButtons(hwButtons);
                    _reconcileCount++;
                    if (Plugin.LogStats.Value)
                    {
                        Plugin.Log.LogInfo(
                            $"[Reconcile NoLegacy] unity=0x{unityButtons:X2} thread=0x{currentButtons:X2} -> hw=0x{hwButtons:X2}");
                    }
                }

                if (!hasInput && !buttonDesync && !positionChanged)
                    return;

                ushort displayIndex = (ushort)mouse.displayIndex.ReadValue();
                Vector2 delta = new Vector2(dx, -dy);
                Vector2 scroll = (scrollXRaw != 0 || scrollYRaw != 0)
                    ? new Vector2(scrollXRaw * GetScrollScale(), scrollYRaw * GetScrollScale())
                    : Vector2.zero;

                var state = new MouseState
                {
                    position = pos,
                    delta = delta,
                    scroll = scroll,
                    buttons = hwButtons,
                    displayIndex = displayIndex,
                    clickCount = 0
                };
                InputSystem.QueueStateEvent(mouse, state);
                _injectedEvents++;
                return;
            }

            ushort tDisplayIndex = (ushort)mouse.displayIndex.ReadValue();
            Vector2 tDelta = new Vector2(dx, -dy);
            Vector2 tScroll = (scrollXRaw != 0 || scrollYRaw != 0)
                ? new Vector2(scrollXRaw * GetScrollScale(), scrollYRaw * GetScrollScale())
                : Vector2.zero;

            for (int i = 0; i < tCount; i++)
            {
                var state = new MouseState
                {
                    position = pos,
                    delta = i == 0 ? tDelta : Vector2.zero,
                    scroll = i == 0 ? tScroll : Vector2.zero,
                    buttons = _transitionsScratch[i],
                    displayIndex = tDisplayIndex,
                    clickCount = 0
                };
                InputSystem.QueueStateEvent(mouse, state);
                _injectedEvents++;
            }
        }

        private void FlushLegacyPassthroughDeltaToUnity()
        {
            if (_thread == null)
                return;

            Mouse mouse = Mouse.current;
            if (mouse == null || !mouse.added)
                return;

            if (_heldFromNoLegacyMask != 0)
            {
                ushort hwButtons = Win32RawInput.ReadHardwareMouseButtons(_swapLeftRight);
                ushort released = (ushort)(_heldFromNoLegacyMask & ~hwButtons);
                if (released != 0)
                {
                    _heldFromNoLegacyMask &= hwButtons;
                    ushort unityButtons = ReadCurrentUnityButtons(mouse);
                    ushort stillStuck = (ushort)(unityButtons & released);
                    if (stillStuck != 0)
                    {
                        ushort cleaned = (ushort)(unityButtons & ~stillStuck);
                        SyncUnityButtonsIfMismatched(mouse, cleaned, "release carried-over NoLegacy button");
                    }
                }
            }

            if (!_thread.TryTakeFrameInput(
                out int dx, out int dy,
                out _, out _,
                out _,
                _transitionsScratch))
            {
                return;
            }

            if (dx == 0 && dy == 0)
                return;

            InputSystem.QueueDeltaStateEvent(mouse.delta, new Vector2(dx, -dy));
            _injectedEvents++;
        }

        private void ReconcileButtonsAfterLeavingNoLegacy()
        {
            Mouse mouse = Mouse.current;
            if (mouse == null || !mouse.added)
            {
                _heldFromNoLegacyMask = 0;
                return;
            }

            ushort unityButtons = ReadCurrentUnityButtons(mouse);
            if (unityButtons == 0)
            {
                _heldFromNoLegacyMask = 0;
                return;
            }

            ushort hwButtons = Win32RawInput.ReadHardwareMouseButtons(_swapLeftRight);
            ushort cleaned = (ushort)(unityButtons & hwButtons);
            if (cleaned != unityButtons)
                SyncUnityButtonsIfMismatched(mouse, cleaned, "leave NoLegacy");

            _heldFromNoLegacyMask = cleaned;
        }

        private void SyncUnityButtonsIfMismatched(Mouse mouse, ushort desiredButtons, string context)
        {
            if (mouse == null || !mouse.added)
                return;

            ushort unityButtons = ReadCurrentUnityButtons(mouse);
            if (unityButtons == desiredButtons)
                return;

            var state = new MouseState
            {
                position = mouse.position.ReadValue(),
                delta = Vector2.zero,
                scroll = Vector2.zero,
                buttons = desiredButtons,
                displayIndex = (ushort)mouse.displayIndex.ReadValue(),
                clickCount = 0
            };
            InputSystem.QueueStateEvent(mouse, state);
            _injectedEvents++;
            _reconcileCount++;

            if (Plugin.LogStats.Value)
                Plugin.Log.LogInfo($"[Reconcile {context}] unity=0x{unityButtons:X2} -> 0x{desiredButtons:X2}");
        }

        private void EmitStats(float seconds)
        {
            long totalPackets = _thread.TotalPackets;
            long totalBatches = _thread.TotalBatches;
            long pkt = totalPackets - _lastStatsPackets;
            long batches = totalBatches - _lastStatsBatches;
            long inj = _injectedEvents - _lastStatsInjected;
            long beforeUpd = _beforeUpdateCalls - _lastStatsBeforeUpdate;
            long reconciles = _reconcileCount - _lastStatsReconciles;
            _lastStatsPackets = totalPackets;
            _lastStatsBatches = totalBatches;
            _lastStatsInjected = _injectedEvents;
            _lastStatsBeforeUpdate = _beforeUpdateCalls;
            _lastStatsReconciles = _reconcileCount;

            if (pkt == 0 && inj == 0 && reconciles == 0)
                return;

            double avgBatch = batches > 0 ? (double)pkt / batches : 0;
            Plugin.Log.LogInfo(
                $"[Stats {_mode}/{Cursor.lockState} {seconds:0.0}s] rawPkt/s={pkt / seconds:0} batches/s={batches / seconds:0} " +
                $"avgPkt/batch={avgBatch:0.0} maxBatch={_thread.MaxPacketsInBatch} beforeUpd/s={beforeUpd / seconds:0} " +
                $"injectedEv/s={inj / seconds:0} reconcile={reconciles} bufErr={_thread.BufferErrors}");
        }

        private static ushort ReadCurrentUnityButtons(Mouse mouse)
        {
            if (mouse == null)
                return 0;

            ushort b = 0;
            if (mouse.leftButton.isPressed) b |= 1 << 0;
            if (mouse.rightButton.isPressed) b |= 1 << 1;
            if (mouse.middleButton.isPressed) b |= 1 << 2;
            if (mouse.forwardButton.isPressed) b |= 1 << 3;
            if (mouse.backButton.isPressed) b |= 1 << 4;
            return b;
        }
    }
}
