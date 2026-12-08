using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Threading;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.InputSystem.LowLevel;

namespace RawInputFix
{
    internal enum BridgeMode
    {
        Off,
        Locked,
        Unlocked
    }

    /// <summary>
    /// Bridges RawMouseThread into Unity's InputSystem:
    /// - Locked mode (Cursor.lockState == Locked &amp;&amp; focused): registers bgHwnd with
    ///   RIDEV_NOLEGACY | RIDEV_INPUTSINK (0x130) and injects coalesced full MouseState events
    ///   (motion, scroll, buttons) in InputSystem.onBeforeUpdate.
    /// - Unlocked mode (Cursor.lockState != Locked &amp;&amp; focused, when FixUnlockedMenus is enabled):
    ///   registers bgHwnd with RIDEV_INPUTSINK only (0x100, no RIDEV_NOLEGACY) so Windows legacy
    ///   cursor, clicks, scroll, and overlays stay 100% native while WM_INPUT is drained off
    ///   Unity's main thread and coalesced delta is fed via QueueDeltaStateEvent(mouse.delta).
    /// - Off (unfocused, disabled, shutdown, error): immediately restores Unity's saved Mouse
    ///   RawInput registration.
    /// </summary>
    internal sealed class MouseBridge : MonoBehaviour
    {
        private const int MaxConsecutiveFailures = 3;

        private static readonly PropertyInfo ScrollDeltaBehaviorProperty =
            typeof(InputSettings).GetProperty("scrollDeltaBehavior", BindingFlags.Public | BindingFlags.Instance);

        private readonly List<ushort> _transitionsScratch = new List<ushort>(16);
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

        private float _verifyTimer;
        private float _statsTimer;
        private long _lastStatsPackets;
        private long _lastStatsBatches;
        private long _injectedEvents;
        private long _lastStatsInjected;
        private long _beforeUpdateCalls;
        private long _lastStatsBeforeUpdate;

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
                TransitionTo(BridgeMode.Off, "disabled", flushLocked: true);

            Plugin.Log.LogInfo(
                $"RawInputFix {(active ? "ENABLED" : "DISABLED")} (lock={Cursor.lockState}, " +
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
                TransitionTo(BridgeMode.Off, "focus lost", flushLocked: true);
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
                TransitionTo(BridgeMode.Off, "shutdown", flushLocked: false);

            if (_thread != null)
            {
                _thread.Dispose();
                _thread = null;
            }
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
                    TransitionTo(BridgeMode.Off, "worker thread stopped", flushLocked: false);
                }
                _active = false;
                return;
            }

            BridgeMode desired = ComputeDesiredMode();
            if (desired != _mode)
            {
                string reason = desired == BridgeMode.Off
                    ? (!_active ? "disabled" : !Application.isFocused ? "unfocused" : Mouse.current == null ? "no mouse" : $"cursor {Cursor.lockState}")
                    : $"cursor {Cursor.lockState}";
                TransitionTo(desired, reason, flushLocked: true);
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

        private BridgeMode ComputeDesiredMode()
        {
            if (!_active || !Application.isFocused || Mouse.current == null)
                return BridgeMode.Off;

            if (Cursor.lockState == CursorLockMode.Locked)
                return BridgeMode.Locked;

            return _fixUnlockedMenus ? BridgeMode.Unlocked : BridgeMode.Off;
        }

        private static uint FlagsForMode(BridgeMode mode)
        {
            return mode == BridgeMode.Locked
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
                    $"Disabling RawInputFix for this session after {_consecutiveFailures} consecutive failures ({context}). " +
                    "Toggle Enabled off/on in config to retry.");
            }
        }

        private void TransitionTo(BridgeMode target, string reason, bool flushLocked)
        {
            if (target == _mode)
                return;

            BridgeMode previous = _mode;

            // If leaving Locked mode normally, flush any final button transitions before handing back legacy messages
            if (flushLocked && previous == BridgeMode.Locked)
            {
                try { FlushLockedToUnity(); }
                catch (Exception e) { Plugin.Log.LogWarning($"Flush on leaving Locked mode failed: {e.Message}"); }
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

            // Transitioning into Locked or Unlocked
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

                bool trackButtons = target == BridgeMode.Locked;
                ushort seedButtons = trackButtons ? ReadCurrentUnityButtons(Mouse.current) : (ushort)0;
                _thread.SetAccepting(true, trackButtons, seedButtons);

                uint flags = FlagsForMode(target);
                if (!Win32RawInput.RegisterMouse(bgHwnd, flags, out int err))
                {
                    _thread.SetAccepting(false, false, 0);
                    Plugin.Log.LogError($"RegisterRawInputDevices(bgHwnd, 0x{flags:X}) failed (Win32 err={err}). Staying in {previous}.");
                    if (previous != BridgeMode.Off)
                        TransitionTo(BridgeMode.Off, "register failed", flushLocked: false);
                    RecordFailure($"RegisterRawInputDevices err={err}");
                    return;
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
                TransitionTo(BridgeMode.Off, "transition error", flushLocked: false);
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

            // Reclaim whether another component replaced our registration or cleared it to [none]
            // (e.g., Steam Overlay closing while remaining in an unlocked menu).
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
                TransitionTo(BridgeMode.Off, "reclaim failed", flushLocked: false);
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
                if (_mode == BridgeMode.Locked)
                    FlushLockedToUnity();
                else if (_mode == BridgeMode.Unlocked)
                    FlushUnlockedDeltaToUnity();
            }
            catch (Exception e)
            {
                Plugin.Log.LogError($"Error injecting coalesced mouse input ({_mode}); disabling for this session: {e}");
                _active = false;
                TransitionTo(BridgeMode.Off, "inject error", flushLocked: false);
            }
        }

        private static float GetScrollScale()
        {
            // InputSettings.scrollDeltaBehavior was added in Unity.InputSystem 1.9.0.
            // Use cached reflection so older InputSystem versions fall back cleanly to 1f (native 120/notch).
            if (ScrollDeltaBehaviorProperty == null)
                return 1f;

            InputSettings settings = InputSystem.settings;
            if (settings == null)
                return 1f / 120f;

            object value = ScrollDeltaBehaviorProperty.GetValue(settings);
            // UniformAcrossAllPlatforms == 0, KeepPlatformSpecificInputRange == 1
            return value != null && Convert.ToInt32(value, CultureInfo.InvariantCulture) == 1 ? 1f : (1f / 120f);
        }

        private void FlushLockedToUnity()
        {
            if (_thread == null)
                return;

            Mouse mouse = Mouse.current;
            if (mouse == null || !mouse.added)
                return;

            if (!_thread.TryTakeFrameInput(
                out int dx, out int dy,
                out int scrollXRaw, out int scrollYRaw,
                out ushort currentButtons,
                _transitionsScratch))
            {
                return;
            }

            Vector2 pos = mouse.position.ReadValue();
            ushort displayIndex = (ushort)mouse.displayIndex.ReadValue();
            Vector2 delta = new Vector2(dx, -dy);
            Vector2 scroll = (scrollXRaw != 0 || scrollYRaw != 0)
                ? new Vector2(scrollXRaw * GetScrollScale(), scrollYRaw * GetScrollScale())
                : Vector2.zero;

            int tCount = _transitionsScratch.Count;
            if (tCount == 0)
            {
                var state = new MouseState
                {
                    position = pos,
                    delta = delta,
                    scroll = scroll,
                    buttons = currentButtons,
                    displayIndex = displayIndex,
                    clickCount = 0
                };
                InputSystem.QueueStateEvent(mouse, state);
                _injectedEvents++;
                return;
            }

            for (int i = 0; i < tCount; i++)
            {
                var state = new MouseState
                {
                    position = pos,
                    delta = i == 0 ? delta : Vector2.zero,
                    scroll = i == 0 ? scroll : Vector2.zero,
                    buttons = _transitionsScratch[i],
                    displayIndex = displayIndex,
                    clickCount = 0
                };
                InputSystem.QueueStateEvent(mouse, state);
                _injectedEvents++;
            }
        }

        /// <summary>
        /// In Unlocked mode, Windows legacy messages (WM_MOUSEMOVE, clicks, scroll) remain native
        /// and update position, buttons, and scroll directly. We only inject coalesced delta so
        /// Mouse.current.delta (e.g. gamepad-to-mouse UI switching) remains accurate without
        /// touching position, buttons, or clickCount.
        /// </summary>
        private void FlushUnlockedDeltaToUnity()
        {
            if (_thread == null)
                return;

            Mouse mouse = Mouse.current;
            if (mouse == null || !mouse.added)
                return;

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

        private void EmitStats(float seconds)
        {
            long totalPackets = _thread.TotalPackets;
            long totalBatches = _thread.TotalBatches;
            long pkt = totalPackets - _lastStatsPackets;
            long batches = totalBatches - _lastStatsBatches;
            long inj = _injectedEvents - _lastStatsInjected;
            long beforeUpd = _beforeUpdateCalls - _lastStatsBeforeUpdate;
            _lastStatsPackets = totalPackets;
            _lastStatsBatches = totalBatches;
            _lastStatsInjected = _injectedEvents;
            _lastStatsBeforeUpdate = _beforeUpdateCalls;

            if (pkt == 0 && inj == 0)
                return;

            double avgBatch = batches > 0 ? (double)pkt / batches : 0;
            Plugin.Log.LogInfo(
                $"[Stats {_mode} {seconds:0.0}s] rawPkt/s={pkt / seconds:0} batches/s={batches / seconds:0} " +
                $"avgPkt/batch={avgBatch:0.0} maxBatch={_thread.MaxPacketsInBatch} beforeUpd/s={beforeUpd / seconds:0} " +
                $"injectedEv/s={inj / seconds:0} bufErr={_thread.BufferErrors}");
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
