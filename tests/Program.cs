using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;

namespace PollingRateFix
{
    // Minimal stub so RawMouseThread.cs compiles unmodified in the offline test harness
    internal static class Plugin
    {
        internal static readonly TestLog Log = new TestLog();
    }

    internal sealed class TestLog
    {
        public readonly List<string> Warnings = new List<string>();
        public readonly List<string> Errors = new List<string>();
        public void LogWarning(string msg) => Warnings.Add(msg);
        public void LogError(string msg) => Errors.Add(msg);
    }

    internal static unsafe class TestRunner
    {
        private static int _passed;
        private static int _failed;

        private static void Check(string name, bool condition, string detail = null)
        {
            if (condition)
            {
                _passed++;
            }
            else
            {
                _failed++;
                Console.WriteLine($"[FAIL] {name}{(detail != null ? $" -- {detail}" : "")}");
            }
        }

        private static void CheckOffset<T>(string fieldName, int expected) where T : struct
        {
            int actual = (int)Marshal.OffsetOf<T>(fieldName);
            Check($"OffsetOf<{typeof(T).Name}>.{fieldName} == {expected}", actual == expected, $"actual={actual}");
        }

        private static void CheckSize<T>(int expected) where T : struct
        {
            int actual = Marshal.SizeOf<T>();
            Check($"SizeOf<{typeof(T).Name}> == {expected}", actual == expected, $"actual={actual}");
        }

        public static int Main()
        {
            Console.WriteLine("=== PollingRateFix Offline & Win32 Verification Suite ===");
            Check("Process is 64-bit", IntPtr.Size == 8, $"IntPtr.Size={IntPtr.Size}");

            RunAbiLayoutTests();
            RunUnityParityTests();
            RunPacketDecoderTests();
            RunConcurrencyStressTest();
            RunLiveWin32LifecycleTests();

            Console.WriteLine($"Result: {_passed} passed, {_failed} failed.");
            return _failed == 0 ? 0 : 1;
        }

        private static void RunAbiLayoutTests()
        {
            CheckSize<Win32RawInput.RAWINPUTDEVICE>(16);
            CheckOffset<Win32RawInput.RAWINPUTDEVICE>(nameof(Win32RawInput.RAWINPUTDEVICE.usUsagePage), 0);
            CheckOffset<Win32RawInput.RAWINPUTDEVICE>(nameof(Win32RawInput.RAWINPUTDEVICE.usUsage), 2);
            CheckOffset<Win32RawInput.RAWINPUTDEVICE>(nameof(Win32RawInput.RAWINPUTDEVICE.dwFlags), 4);
            CheckOffset<Win32RawInput.RAWINPUTDEVICE>(nameof(Win32RawInput.RAWINPUTDEVICE.hwndTarget), 8);

            CheckSize<Win32RawInput.RAWINPUTHEADER>(24);
            CheckOffset<Win32RawInput.RAWINPUTHEADER>(nameof(Win32RawInput.RAWINPUTHEADER.dwType), 0);
            CheckOffset<Win32RawInput.RAWINPUTHEADER>(nameof(Win32RawInput.RAWINPUTHEADER.dwSize), 4);
            CheckOffset<Win32RawInput.RAWINPUTHEADER>(nameof(Win32RawInput.RAWINPUTHEADER.hDevice), 8);
            CheckOffset<Win32RawInput.RAWINPUTHEADER>(nameof(Win32RawInput.RAWINPUTHEADER.wParam), 16);

            CheckSize<Win32RawInput.RAWMOUSE>(24);
            CheckOffset<Win32RawInput.RAWMOUSE>(nameof(Win32RawInput.RAWMOUSE.usFlags), 0);
            CheckOffset<Win32RawInput.RAWMOUSE>(nameof(Win32RawInput.RAWMOUSE.usButtonFlags), 4);
            CheckOffset<Win32RawInput.RAWMOUSE>(nameof(Win32RawInput.RAWMOUSE.usButtonData), 6);
            CheckOffset<Win32RawInput.RAWMOUSE>(nameof(Win32RawInput.RAWMOUSE.ulRawButtons), 8);
            CheckOffset<Win32RawInput.RAWMOUSE>(nameof(Win32RawInput.RAWMOUSE.lLastX), 12);
            CheckOffset<Win32RawInput.RAWMOUSE>(nameof(Win32RawInput.RAWMOUSE.lLastY), 16);
            CheckOffset<Win32RawInput.RAWMOUSE>(nameof(Win32RawInput.RAWMOUSE.ulExtraInformation), 20);

            CheckSize<Win32RawInput.WNDCLASSEXW>(80);
            CheckOffset<Win32RawInput.WNDCLASSEXW>(nameof(Win32RawInput.WNDCLASSEXW.cbSize), 0);
            CheckOffset<Win32RawInput.WNDCLASSEXW>(nameof(Win32RawInput.WNDCLASSEXW.style), 4);
            CheckOffset<Win32RawInput.WNDCLASSEXW>(nameof(Win32RawInput.WNDCLASSEXW.lpfnWndProc), 8);
            CheckOffset<Win32RawInput.WNDCLASSEXW>(nameof(Win32RawInput.WNDCLASSEXW.cbClsExtra), 16);
            CheckOffset<Win32RawInput.WNDCLASSEXW>(nameof(Win32RawInput.WNDCLASSEXW.cbWndExtra), 20);
            CheckOffset<Win32RawInput.WNDCLASSEXW>(nameof(Win32RawInput.WNDCLASSEXW.hInstance), 24);
            CheckOffset<Win32RawInput.WNDCLASSEXW>(nameof(Win32RawInput.WNDCLASSEXW.hIcon), 32);
            CheckOffset<Win32RawInput.WNDCLASSEXW>(nameof(Win32RawInput.WNDCLASSEXW.hCursor), 40);
            CheckOffset<Win32RawInput.WNDCLASSEXW>(nameof(Win32RawInput.WNDCLASSEXW.hbrBackground), 48);
            CheckOffset<Win32RawInput.WNDCLASSEXW>(nameof(Win32RawInput.WNDCLASSEXW.lpszMenuName), 56);
            CheckOffset<Win32RawInput.WNDCLASSEXW>(nameof(Win32RawInput.WNDCLASSEXW.lpszClassName), 64);
            CheckOffset<Win32RawInput.WNDCLASSEXW>(nameof(Win32RawInput.WNDCLASSEXW.hIconSm), 72);

            CheckSize<Win32RawInput.MSG>(48);
            CheckOffset<Win32RawInput.MSG>(nameof(Win32RawInput.MSG.hwnd), 0);
            CheckOffset<Win32RawInput.MSG>(nameof(Win32RawInput.MSG.message), 8);
            CheckOffset<Win32RawInput.MSG>(nameof(Win32RawInput.MSG.wParam), 16);
            CheckOffset<Win32RawInput.MSG>(nameof(Win32RawInput.MSG.lParam), 24);
            CheckOffset<Win32RawInput.MSG>(nameof(Win32RawInput.MSG.time), 32);
            CheckOffset<Win32RawInput.MSG>(nameof(Win32RawInput.MSG.ptX), 36);
            CheckOffset<Win32RawInput.MSG>(nameof(Win32RawInput.MSG.ptY), 40);

            CheckSize<Win32RawInput.POINT>(8);
            CheckOffset<Win32RawInput.POINT>(nameof(Win32RawInput.POINT.X), 0);
            CheckOffset<Win32RawInput.POINT>(nameof(Win32RawInput.POINT.Y), 4);

            CheckSize<Win32RawInput.RECT>(16);
            CheckOffset<Win32RawInput.RECT>(nameof(Win32RawInput.RECT.Left), 0);
            CheckOffset<Win32RawInput.RECT>(nameof(Win32RawInput.RECT.Top), 4);
            CheckOffset<Win32RawInput.RECT>(nameof(Win32RawInput.RECT.Right), 8);
            CheckOffset<Win32RawInput.RECT>(nameof(Win32RawInput.RECT.Bottom), 12);
        }

        private static void RunUnityParityTests()
        {
            CheckSize<MouseState>(30);
            CheckOffset<MouseState>(nameof(MouseState.position), 0);
            CheckOffset<MouseState>(nameof(MouseState.delta), 8);
            CheckOffset<MouseState>(nameof(MouseState.scroll), 16);
            CheckOffset<MouseState>(nameof(MouseState.buttons), 24);
            CheckOffset<MouseState>(nameof(MouseState.displayIndex), 26);
            CheckOffset<MouseState>(nameof(MouseState.clickCount), 28);

            Check("MouseButton.Left == bit 0", (int)MouseButton.Left == 0);
            Check("MouseButton.Right == bit 1", (int)MouseButton.Right == 1);
            Check("MouseButton.Middle == bit 2", (int)MouseButton.Middle == 2);
            Check("MouseButton.Forward == bit 3", (int)MouseButton.Forward == 3);
            Check("MouseButton.Back == bit 4", (int)MouseButton.Back == 4);

            var ms = default(MouseState)
                .WithButton(MouseButton.Left, true)
                .WithButton(MouseButton.Forward, true)
                .WithButton(MouseButton.Back, true);
            Check("MouseState.WithButton(Left|Forward|Back) == 0x0019",
                ms.buttons == ((1 << 0) | (1 << 3) | (1 << 4)), $"actual=0x{ms.buttons:X4}");

            Check("Key.None == 0 && Key.Space == 1", (int)Key.None == 0 && (int)Key.Space == 1);
        }

        private static int WriteMousePacket(
            byte* buf, int offset, uint dwSize,
            ushort usFlags, ushort usButtonFlags, short usButtonData,
            int dx, int dy)
        {
            var hdr = (Win32RawInput.RAWINPUTHEADER*)(buf + offset);
            hdr->dwType = Win32RawInput.RimTypeMouse;
            hdr->dwSize = dwSize;
            hdr->hDevice = IntPtr.Zero;
            hdr->wParam = IntPtr.Zero;

            if (dwSize >= 48)
            {
                var m = (Win32RawInput.RAWMOUSE*)(buf + offset + 24);
                m->usFlags = usFlags;
                m->usButtonFlags = usButtonFlags;
                m->usButtonData = unchecked((ushort)usButtonData);
                m->ulRawButtons = 0;
                m->lLastX = dx;
                m->lLastY = dy;
                m->ulExtraInformation = 0;
            }

            return (int)(((ulong)offset + dwSize + 7UL) & ~7UL);
        }

        private static void RunPacketDecoderTests()
        {
            uint headerSize = (uint)Marshal.SizeOf<Win32RawInput.RAWINPUTHEADER>();
            IntPtr mem = Marshal.AllocHGlobal(4096);
            ushort* transitions = stackalloc ushort[RawMouseThread.MaxQueuedTransitions];
            var scratch = new List<ushort>(16);

            try
            {
                byte* buf = (byte*)mem;
                using var decoder = new RawMouseThread();

                // Test 1: Multi-packet coalescing + odd dwSize 8-byte alignment + MOUSE_MOVE_ABSOLUTE skip
                decoder.SetAccepting(true, true, 0);
                int off = 0;
                off = WriteMousePacket(buf, off, 49, 0, 0, 0, 10, -5);                           // odd dwSize=49 -> next at 56
                off = WriteMousePacket(buf, off, 48, Win32RawInput.MouseMoveAbsolute, 0, 0, 999, 999); // absolute -> ignored
                off = WriteMousePacket(buf, off, 48, 0, 0, 0, -3, 12);
                decoder.ProcessRawInputBuffer(mem, off, 3, headerSize, transitions);

                bool has1 = decoder.TryTakeFrameInput(out int dx, out int dy, out int sx, out int sy, out ushort btn, scratch);
                Check("Multi-packet delta coalescing + alignment + absolute filter",
                    has1 && dx == 7 && dy == 7 && sx == 0 && sy == 0 && btn == 0 && scratch.Count == 0,
                    $"has={has1} dx={dx} dy={dy} sx={sx} sy={sy} btn=0x{btn:X4} t={scratch.Count}");

                // Test 2: Same-packet simultaneous button down + up (L2)
                decoder.SetAccepting(true, true, 0);
                off = WriteMousePacket(buf, 0, 48, 0,
                    (ushort)(Win32RawInput.RiMouseLeftButtonDown | Win32RawInput.RiMouseLeftButtonUp), 0, 0, 0);
                decoder.ProcessRawInputBuffer(mem, off, 1, headerSize, transitions);

                bool has2 = decoder.TryTakeFrameInput(out _, out _, out _, out _, out btn, scratch);
                Check("Same-packet LMB down+up emits both transitions (0x0001 then 0x0000)",
                    has2 && scratch.Count == 2 && scratch[0] == 0x0001 && scratch[1] == 0x0000 && btn == 0x0000,
                    $"has={has2} count={scratch.Count} btn=0x{btn:X4}");

                // Test 3: All 5 buttons mapping + signed vertical/horizontal scroll
                decoder.SetAccepting(true, true, 0);
                off = 0;
                off = WriteMousePacket(buf, off, 48, 0, Win32RawInput.RiMouseRightButtonDown, 0, 0, 0);
                off = WriteMousePacket(buf, off, 48, 0, Win32RawInput.RiMouseMiddleButtonDown, 0, 0, 0);
                off = WriteMousePacket(buf, off, 48, 0, Win32RawInput.RiMouseButton5Down, 0, 0, 0); // Forward = bit 3
                off = WriteMousePacket(buf, off, 48, 0, Win32RawInput.RiMouseButton4Down, 0, 0, 0); // Back = bit 4
                off = WriteMousePacket(buf, off, 48, 0, Win32RawInput.RiMouseWheel, -120, 0, 0);
                off = WriteMousePacket(buf, off, 48, 0, Win32RawInput.RiMouseWheel, 240, 0, 0);
                off = WriteMousePacket(buf, off, 48, 0, Win32RawInput.RiMouseHWheel, -240, 0, 0);
                decoder.ProcessRawInputBuffer(mem, off, 7, headerSize, transitions);

                bool has3 = decoder.TryTakeFrameInput(out _, out _, out sx, out sy, out btn, scratch);
                ushort expectedMask = (1 << 1) | (1 << 2) | (1 << 3) | (1 << 4);
                Check("All 5 buttons & signed V/H scroll decoded accurately",
                    has3 && btn == expectedMask && scratch.Count == 4 && sy == 120 && sx == -240,
                    $"btn=0x{btn:X4} (exp 0x{expectedMask:X4}) t={scratch.Count} sx={sx} sy={sy}");

                // Test 4: Unlocked mode (trackButtons=false) preserves delta only, ignores buttons/scroll
                decoder.SetAccepting(true, false, 0);
                off = WriteMousePacket(buf, 0, 48, 0,
                    (ushort)(Win32RawInput.RiMouseLeftButtonDown | Win32RawInput.RiMouseWheel), 120, 15, -20);
                decoder.ProcessRawInputBuffer(mem, off, 1, headerSize, transitions);

                bool has4 = decoder.TryTakeFrameInput(out dx, out dy, out sx, out sy, out btn, scratch);
                Check("Unlocked mode (trackButtons=false) captures delta only",
                    has4 && dx == 15 && dy == -20 && sx == 0 && sy == 0 && btn == 0 && scratch.Count == 0,
                    $"dx={dx} dy={dy} sx={sx} sy={sy} btn=0x{btn:X4} t={scratch.Count}");

                // Test 5: Malformed truncated dwSize (L3) stops cleanly without reading past packet
                decoder.SetAccepting(true, true, 0);
                off = WriteMousePacket(buf, 0, 24, 0, 0, 0, 0, 0); // header-only mouse packet (dwSize < 48)
                decoder.ProcessRawInputBuffer(mem, 48, 1, headerSize, transitions);
                bool has5 = decoder.TryTakeFrameInput(out dx, out dy, out _, out _, out _, scratch);
                Check("Malformed header-only mouse packet (dwSize=24) safely ignored", !has5 && dx == 0 && dy == 0);

                // Test 6: Malformed huge dwSize exceeding buffer stops cleanly
                off = WriteMousePacket(buf, 0, 999999, 0, 0, 0, 50, 50);
                decoder.ProcessRawInputBuffer(mem, 48, 1, headerSize, transitions);
                bool has6 = decoder.TryTakeFrameInput(out dx, out dy, out _, out _, out _, scratch);
                Check("Malformed oversize dwSize safely ignored", !has6 && dx == 0 && dy == 0);

                // Test 7: Epoch switch does not let Unlocked batch clobber Locked seedButtons (M2)
                decoder.SetAccepting(true, false, 0);
                off = WriteMousePacket(buf, 0, 48, 0, 0, 0, 4, 4);
                decoder.ProcessRawInputBuffer(mem, off, 1, headerSize, transitions); // syncs workerEpoch to Unlocked
                decoder.SetAccepting(true, true, 0x0001); // switch to Locked with LMB held
                decoder.ProcessRawInputBuffer(mem, off, 1, headerSize, transitions); // motion-only packet
                bool has7 = decoder.TryTakeFrameInput(out dx, out dy, out _, out _, out btn, scratch);
                Check("Mode transition preserves seeded LMB=0x0001 across motion batch",
                    has7 && dx == 4 && dy == 4 && btn == 0x0001,
                    $"dx={dx} dy={dy} btn=0x{btn:X4}");

                // Test 8: ReconcileButtons resets stuck button without discarding accumulated delta/scroll
                decoder.SetAccepting(true, true, 0x0001);
                off = WriteMousePacket(buf, 0, 48, 0, Win32RawInput.RiMouseWheel, 120, 12, -8);
                decoder.ProcessRawInputBuffer(mem, off, 1, headerSize, transitions);
                decoder.ReconcileButtons(0x0000);
                bool has8 = decoder.TryTakeFrameInput(out dx, out dy, out _, out sy, out btn, scratch);
                Check("ReconcileButtons updates buttons without dropping delta/scroll",
                    has8 && dx == 12 && dy == -8 && sy == 120 && btn == 0x0000 && scratch.Count == 0,
                    $"dx={dx} dy={dy} sy={sy} btn=0x{btn:X4} t={scratch.Count}");

                // Test 9: Swapped left/right mouse buttons map physical LMB -> bit 1 and physical RMB -> bit 0
                decoder.SetAccepting(true, true, 0, swapLeftRight: true);
                off = WriteMousePacket(buf, 0, 48, 0, Win32RawInput.RiMouseLeftButtonDown, 0, 0, 0);
                decoder.ProcessRawInputBuffer(mem, off, 1, headerSize, transitions);
                bool has9 = decoder.TryTakeFrameInput(out _, out _, out _, out _, out btn, scratch);
                Check("swapLeftRight=true maps physical LMB to logical Right (bit 1)",
                    has9 && btn == (1 << 1) && scratch.Count == 1 && scratch[0] == (1 << 1),
                    $"btn=0x{btn:X4} t={scratch.Count}");

                // Test 10: Live Win32 ReadHardwareMouseButtons returns valid 5-bit mask
                ushort hw = Win32RawInput.ReadHardwareMouseButtons(Win32RawInput.IsMouseButtonsSwapped());
                Check("Live ReadHardwareMouseButtons returns valid 5-bit mask", (hw & ~0x1F) == 0, $"hw=0x{hw:X4}");
            }
            finally
            {
                Marshal.FreeHGlobal(mem);
            }
        }

        private static void RunConcurrencyStressTest()
        {
            uint headerSize = (uint)Marshal.SizeOf<Win32RawInput.RAWINPUTHEADER>();
            IntPtr mem = Marshal.AllocHGlobal(256);
            try
            {
                int off = WriteMousePacket((byte*)mem, 0, 48, 0, 0, 0, 1, -1);
                using var decoder = new RawMouseThread();
                decoder.SetAccepting(true, true, 0x0001);

                bool stop = false;
                Exception producerError = null;
                var producer = Task.Run(() =>
                {
                    try
                    {
                        ushort* localTrans = stackalloc ushort[RawMouseThread.MaxQueuedTransitions];
                        while (!Volatile.Read(ref stop))
                            decoder.ProcessRawInputBuffer(mem, off, 1, headerSize, localTrans);
                    }
                    catch (Exception e)
                    {
                        producerError = e;
                    }
                });

                var scratch = new List<ushort>(16);
                bool buttonClobbered = false;
                for (int i = 0; i < 2000; i++)
                {
                    // Repeatedly switch between Unlocked (seed 0) and Locked (seed 0x0001) while producer pounds batches
                    decoder.SetAccepting(true, false, 0);
                    decoder.TryTakeFrameInput(out _, out _, out _, out _, out _, scratch);

                    decoder.SetAccepting(true, true, 0x0001);
                    decoder.TryTakeFrameInput(out _, out _, out _, out _, out ushort btn, scratch);
                    if (btn != 0x0001)
                    {
                        buttonClobbered = true;
                        break;
                    }
                }

                Volatile.Write(ref stop, true);
                producer.Wait(3000);
                Check("Concurrent epoch/mode-switch stress test preserves seeded buttons (no TOCTOU clobber)",
                    producerError == null && !buttonClobbered,
                    $"err={producerError?.Message} clobbered={buttonClobbered}");
            }
            finally
            {
                Marshal.FreeHGlobal(mem);
            }
        }

        private static void RunLiveWin32LifecycleTests()
        {
            for (int cycle = 1; cycle <= 5; cycle++)
            {
                using var thread = new RawMouseThread();
                bool started = thread.Start();
                Check($"Cycle {cycle}: RawMouseThread.Start() succeeds", started && thread.Hwnd != IntPtr.Zero && thread.IsRunning, thread.StartupError);

                if (!started)
                    continue;

                bool regUnlocked = Win32RawInput.RegisterMouse(thread.Hwnd, Win32RawInput.RidevInputSink, out int err1);
                Check($"Cycle {cycle}: RegisterMouse(0x100 Unlocked) succeeds", regUnlocked, $"err={err1}");

                bool got1 = Win32RawInput.TryGetRegisteredMouse(out var dev1);
                Check($"Cycle {cycle}: GetRegisteredRawInputDevices matches 0x100",
                    got1 && dev1.hwndTarget == thread.Hwnd && dev1.dwFlags == Win32RawInput.RidevInputSink);

                bool regLocked = Win32RawInput.RegisterMouse(thread.Hwnd, Win32RawInput.RidevNoLegacy | Win32RawInput.RidevInputSink, out int err2);
                Check($"Cycle {cycle}: RegisterMouse(0x130 Locked) succeeds", regLocked, $"err={err2}");

                bool got2 = Win32RawInput.TryGetRegisteredMouse(out var dev2);
                Check($"Cycle {cycle}: GetRegisteredRawInputDevices matches 0x130",
                    got2 && dev2.hwndTarget == thread.Hwnd && dev2.dwFlags == (Win32RawInput.RidevNoLegacy | Win32RawInput.RidevInputSink));

                bool unreg = Win32RawInput.RegisterMouse(IntPtr.Zero, Win32RawInput.RidevRemove, out int err3);
                Check($"Cycle {cycle}: RegisterMouse(RIDEV_REMOVE) succeeds", unreg, $"err={err3}");

                bool got3 = Win32RawInput.TryGetRegisteredMouse(out _);
                Check($"Cycle {cycle}: TryGetRegisteredMouse returns false after remove", !got3);

                var sw = Stopwatch.StartNew();
                thread.Dispose();
                thread.Dispose(); // Verify idempotent double-Dispose
                sw.Stop();
                Check($"Cycle {cycle}: Dispose() is idempotent and exits promptly (<500 ms)",
                    !thread.IsRunning && sw.ElapsedMilliseconds < 500, $"elapsed={sw.ElapsedMilliseconds}ms");
            }

            Check("No warnings or errors logged during live lifecycle cycles",
                Plugin.Log.Warnings.Count == 0 && Plugin.Log.Errors.Count == 0,
                $"warn={Plugin.Log.Warnings.Count} err={Plugin.Log.Errors.Count}");
        }
    }
}
