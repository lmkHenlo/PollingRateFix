using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace PollingRateFix
{
    /// <summary>
    /// Dedicated background thread hosting a Win32 message-only window (HWND_MESSAGE) that
    /// batch-drains mouse Raw Input via GetRawInputBuffer() and coalesces movement, scroll,
    /// and ordered button transitions for single-frame consumption by Unity's main thread.
    /// </summary>
    internal sealed class RawMouseThread : IDisposable
    {
        private const int InitialBufferBytes = 64 * 1024;
        private const int MaxBufferBytes = 512 * 1024;
        internal const int MaxQueuedTransitions = 64;

        private readonly object _sync = new object();
        private readonly ManualResetEventSlim _ready = new ManualResetEventSlim(false);
        private readonly List<ushort> _buttonTransitions = new List<ushort>(16);

        private Thread _thread;
        private IntPtr _stopEvent;
        private IntPtr _hwnd;
        private volatile bool _stopping;
        private int _disposed;
        private string _startupError;

        // Shared configuration & accumulated state guarded by _sync
        private int _epoch;
        private int _buttonSyncEpoch;
        private bool _accepting;
        private bool _trackButtonsAndScroll;
        private bool _swapLeftRight;
        private int _dx;
        private int _dy;
        private int _scrollXRaw;
        private int _scrollYRaw;
        private ushort _buttons;

        // Worker-thread-only cached epoch & button state (avoids locking before each batch)
        private int _workerEpoch = -1;
        private int _workerButtonSyncEpoch = -1;
        private bool _workerAccepting;
        private bool _workerTrackButtons;
        private bool _workerSwapLeftRight;
        private ushort _workerButtons;

        // Rolling diagnostics (updated on worker thread, read via Volatile/Interlocked on main thread)
        private long _totalPackets;
        private long _totalBatches;
        private int _maxPacketsInBatch;
        private long _bufferErrors;

        internal IntPtr Hwnd => Volatile.Read(ref _hwnd);
        internal bool IsRunning => Volatile.Read(ref _hwnd) != IntPtr.Zero && !_stopping;
        internal string StartupError => _startupError;

        internal long TotalPackets => Interlocked.Read(ref _totalPackets);
        internal long TotalBatches => Interlocked.Read(ref _totalBatches);
        internal int MaxPacketsInBatch => Volatile.Read(ref _maxPacketsInBatch);
        internal long BufferErrors => Interlocked.Read(ref _bufferErrors);

        internal bool Start()
        {
            if (IntPtr.Size != 8)
            {
                _startupError = "Only 64-bit Windows is supported.";
                return false;
            }

            _stopEvent = Win32RawInput.CreateEventW(IntPtr.Zero, true, false, null);
            if (_stopEvent == IntPtr.Zero)
            {
                _startupError = $"CreateEventW failed (err={Marshal.GetLastWin32Error()}).";
                return false;
            }

            _stopping = false;
            _thread = new Thread(ThreadMain)
            {
                Name = "PollingRateFix.MouseThread",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
            _thread.Start();

            if (!_ready.Wait(3000))
            {
                _startupError = "Timed out waiting for message-only window startup.";
                Dispose();
                return false;
            }

            return Volatile.Read(ref _hwnd) != IntPtr.Zero;
        }

        internal void SetAccepting(bool accepting, bool trackButtonsAndScroll, ushort seedButtons, bool swapLeftRight = false)
        {
            lock (_sync)
            {
                _accepting = accepting;
                _trackButtonsAndScroll = trackButtonsAndScroll;
                _swapLeftRight = swapLeftRight;
                _dx = 0;
                _dy = 0;
                _scrollXRaw = 0;
                _scrollYRaw = 0;
                _buttons = seedButtons;
                _buttonTransitions.Clear();
                Volatile.Write(ref _epoch, _epoch + 1);
                Volatile.Write(ref _buttonSyncEpoch, _buttonSyncEpoch + 1);
            }
        }

        /// <summary>
        /// Resynchronizes tracked button state with live hardware state without discarding
        /// in-flight motion or scroll deltas.
        /// </summary>
        internal void ReconcileButtons(ushort hwButtons)
        {
            lock (_sync)
            {
                _buttons = hwButtons;
                _buttonTransitions.Clear();
                Volatile.Write(ref _buttonSyncEpoch, _buttonSyncEpoch + 1);
            }
        }

        /// <summary>
        /// Atomically grabs all accumulated mouse motion, scroll, and button transitions since
        /// the previous frame. Returns false if nothing happened.
        /// </summary>
        internal bool TryTakeFrameInput(
            out int dx, out int dy,
            out int scrollXRaw, out int scrollYRaw,
            out ushort currentButtons,
            List<ushort> transitionsOut)
        {
            transitionsOut.Clear();
            lock (_sync)
            {
                dx = _dx;
                dy = _dy;
                scrollXRaw = _scrollXRaw;
                scrollYRaw = _scrollYRaw;
                currentButtons = _buttons;

                int tCount = _buttonTransitions.Count;
                for (int i = 0; i < tCount; i++)
                    transitionsOut.Add(_buttonTransitions[i]);

                _dx = 0;
                _dy = 0;
                _scrollXRaw = 0;
                _scrollYRaw = 0;
                _buttonTransitions.Clear();

                return dx != 0 || dy != 0 || scrollXRaw != 0 || scrollYRaw != 0 || tCount > 0;
            }
        }

        /// <summary>
        /// Decodes a GetRawInputBuffer block of <paramref name="count"/> packets inside
        /// [<paramref name="buffer"/>, <paramref name="buffer"/> + <paramref name="bufferBytes"/>)
        /// and commits accumulated results under _sync if the mode epoch did not change mid-batch.
        /// Exposed as internal for offline unit verification.
        /// </summary>
        internal unsafe void ProcessRawInputBuffer(
            IntPtr buffer,
            int bufferBytes,
            uint count,
            uint headerSize,
            ushort* localTransitions)
        {
            int curEpoch = Volatile.Read(ref _epoch);
            int curBtnEpoch = Volatile.Read(ref _buttonSyncEpoch);
            if (curEpoch != _workerEpoch || curBtnEpoch != _workerButtonSyncEpoch)
            {
                lock (_sync)
                {
                    _workerEpoch = _epoch;
                    _workerButtonSyncEpoch = _buttonSyncEpoch;
                    _workerAccepting = _accepting;
                    _workerTrackButtons = _trackButtonsAndScroll;
                    _workerSwapLeftRight = _swapLeftRight;
                    _workerButtons = _buttons;
                }
            }

            int batchEpoch = _workerEpoch;
            int batchBtnEpoch = _workerButtonSyncEpoch;
            bool accept = _workerAccepting;
            bool trackButtons = _workerTrackButtons;
            bool swapLeftRight = _workerSwapLeftRight;
            ushort batchButtons = _workerButtons;

            int localDx = 0;
            int localDy = 0;
            int localScrollX = 0;
            int localScrollY = 0;
            int packets = 0;
            int localTransitionCount = 0;

            byte* cur = (byte*)buffer;
            byte* end = cur + bufferBytes;
            uint minMousePacketSize = headerSize + (uint)sizeof(Win32RawInput.RAWMOUSE);

            for (uint i = 0; i < count; i++)
            {
                if (cur >= end || (ulong)(end - cur) < headerSize)
                    break;

                Win32RawInput.RAWINPUTHEADER* header = (Win32RawInput.RAWINPUTHEADER*)cur;
                uint dwSize = header->dwSize;
                if (dwSize < headerSize || dwSize > (ulong)(end - cur))
                    break;

                if (header->dwType == Win32RawInput.RimTypeMouse && dwSize >= minMousePacketSize)
                {
                    packets++;
                    if (accept)
                    {
                        Win32RawInput.RAWMOUSE* m = (Win32RawInput.RAWMOUSE*)(cur + headerSize);

                        if ((m->usFlags & Win32RawInput.MouseMoveAbsolute) == 0)
                        {
                            localDx += m->lLastX;
                            localDy += m->lLastY;
                        }

                        ushort bf = m->usButtonFlags;
                        if (trackButtons && bf != 0)
                        {
                            // Apply button-down flags first, then button-up flags, so a same-packet
                            // click (down + up) preserves both transitions instead of cancelling out.
                            ushort leftBit = swapLeftRight ? (ushort)(1 << 1) : (ushort)(1 << 0);
                            ushort rightBit = swapLeftRight ? (ushort)(1 << 0) : (ushort)(1 << 1);

                            ushort downMask = 0;
                            if ((bf & Win32RawInput.RiMouseLeftButtonDown) != 0) downMask |= leftBit;
                            if ((bf & Win32RawInput.RiMouseRightButtonDown) != 0) downMask |= rightBit;
                            if ((bf & Win32RawInput.RiMouseMiddleButtonDown) != 0) downMask |= 1 << 2;
                            if ((bf & Win32RawInput.RiMouseButton5Down) != 0) downMask |= 1 << 3; // Forward
                            if ((bf & Win32RawInput.RiMouseButton4Down) != 0) downMask |= 1 << 4; // Back

                            if (downMask != 0)
                            {
                                ushort afterDown = (ushort)(batchButtons | downMask);
                                if (afterDown != batchButtons)
                                {
                                    batchButtons = afterDown;
                                    if (localTransitionCount < MaxQueuedTransitions)
                                        localTransitions[localTransitionCount++] = batchButtons;
                                }
                            }

                            ushort upMask = 0;
                            if ((bf & Win32RawInput.RiMouseLeftButtonUp) != 0) upMask |= leftBit;
                            if ((bf & Win32RawInput.RiMouseRightButtonUp) != 0) upMask |= rightBit;
                            if ((bf & Win32RawInput.RiMouseMiddleButtonUp) != 0) upMask |= 1 << 2;
                            if ((bf & Win32RawInput.RiMouseButton5Up) != 0) upMask |= 1 << 3; // Forward
                            if ((bf & Win32RawInput.RiMouseButton4Up) != 0) upMask |= 1 << 4; // Back

                            if (upMask != 0)
                            {
                                ushort afterUp = (ushort)(batchButtons & unchecked((ushort)~upMask));
                                if (afterUp != batchButtons)
                                {
                                    batchButtons = afterUp;
                                    if (localTransitionCount < MaxQueuedTransitions)
                                        localTransitions[localTransitionCount++] = batchButtons;
                                }
                            }

                            if ((bf & Win32RawInput.RiMouseWheel) != 0)
                                localScrollY += (short)m->usButtonData;
                            if ((bf & Win32RawInput.RiMouseHWheel) != 0)
                                localScrollX += (short)m->usButtonData;
                        }
                    }
                }

                // NEXTRAWINPUTBLOCK on Win64: 8-byte (QWORD) aligned
                ulong nextAddr = ((ulong)cur + dwSize + 7UL) & ~7UL;
                cur = (byte*)nextAddr;
            }

            _workerButtons = batchButtons;

            Interlocked.Increment(ref _totalBatches);
            if (packets > 0)
                Interlocked.Add(ref _totalPackets, packets);
            if (packets > Volatile.Read(ref _maxPacketsInBatch))
                Volatile.Write(ref _maxPacketsInBatch, packets);

            if (accept && (localDx != 0 || localDy != 0 || localScrollX != 0 || localScrollY != 0 || localTransitionCount > 0))
            {
                lock (_sync)
                {
                    // Drop batch if SetAccepting() switched modes while we were scanning it
                    if (_epoch == batchEpoch && _accepting)
                    {
                        _dx += localDx;
                        _dy += localDy;
                        _scrollXRaw += localScrollX;
                        _scrollYRaw += localScrollY;
                        if (trackButtons && _buttonSyncEpoch == batchBtnEpoch)
                        {
                            _buttons = batchButtons;
                            for (int t = 0; t < localTransitionCount && _buttonTransitions.Count < MaxQueuedTransitions; t++)
                                _buttonTransitions.Add(localTransitions[t]);
                        }
                    }
                }
            }
        }

        private void SignalReadySafe()
        {
            try { _ready.Set(); }
            catch (ObjectDisposedException) { /* Start() timed out and disposed */ }
        }

        private unsafe void ThreadMain()
        {
            string className = $"PollingRateFix_MsgOnly_{Guid.NewGuid():N}";
            IntPtr hInstance = Win32RawInput.GetModuleHandleW(null);
            IntPtr user32 = Win32RawInput.GetModuleHandleW("user32.dll");
            IntPtr defWndProc = user32 != IntPtr.Zero
                ? Win32RawInput.GetProcAddress(user32, "DefWindowProcW")
                : IntPtr.Zero;

            if (defWndProc == IntPtr.Zero)
            {
                _startupError = $"Failed to resolve DefWindowProcW (err={Marshal.GetLastWin32Error()}).";
                SignalReadySafe();
                return;
            }

            var wc = new Win32RawInput.WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<Win32RawInput.WNDCLASSEXW>(),
                lpfnWndProc = defWndProc,
                hInstance = hInstance,
                lpszClassName = className
            };

            if (Win32RawInput.RegisterClassExW(ref wc) == 0)
            {
                _startupError = $"RegisterClassExW failed (err={Marshal.GetLastWin32Error()}).";
                SignalReadySafe();
                return;
            }

            IntPtr hwnd = Win32RawInput.CreateWindowExW(
                0, className, "", 0, 0, 0, 0, 0,
                Win32RawInput.HwndMessage, IntPtr.Zero, hInstance, IntPtr.Zero);

            if (hwnd == IntPtr.Zero)
            {
                _startupError = $"CreateWindowExW(HWND_MESSAGE) failed (err={Marshal.GetLastWin32Error()}).";
                Win32RawInput.UnregisterClassW(className, hInstance);
                SignalReadySafe();
                return;
            }

            Volatile.Write(ref _hwnd, hwnd);
            SignalReadySafe();

            int bufCap = InitialBufferBytes;
            IntPtr buffer = IntPtr.Zero;
            uint headerSize = (uint)Marshal.SizeOf<Win32RawInput.RAWINPUTHEADER>();
            var waitHandles = new[] { _stopEvent };
            const uint wakeMask = Win32RawInput.QsRawInput | Win32RawInput.QsPostMessage | Win32RawInput.QsSendMessage;

            try
            {
                buffer = Marshal.AllocHGlobal(bufCap);

                while (!_stopping)
                {
                    DrainRawInputBuffer(ref buffer, ref bufCap, headerSize);

                    uint wait = Win32RawInput.MsgWaitForMultipleObjectsEx(
                        1,
                        waitHandles,
                        4,
                        wakeMask,
                        Win32RawInput.MwmoInputAvailable);

                    if (wait == Win32RawInput.WaitObject0)
                        break;

                    if (wait == Win32RawInput.WaitFailed)
                    {
                        Plugin.Log?.LogError($"MsgWaitForMultipleObjectsEx failed (Win32 err={Marshal.GetLastWin32Error()}); stopping worker thread.");
                        break;
                    }

                    // Drain raw input immediately on wakeup before touching any other message
                    DrainRawInputBuffer(ref buffer, ref bufCap, headerSize);
                    DrainNonRawMessages();
                }
            }
            catch (Exception e)
            {
                Plugin.Log?.LogError($"RawMouseThread crashed: {e}");
            }
            finally
            {
                if (buffer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(buffer);
                    buffer = IntPtr.Zero;
                }
                Volatile.Write(ref _hwnd, IntPtr.Zero);
                Win32RawInput.DestroyWindow(hwnd);
                Win32RawInput.UnregisterClassW(className, hInstance);
            }
        }

        private unsafe void DrainRawInputBuffer(ref IntPtr buffer, ref int bufCap, uint headerSize)
        {
            // Hoisted outside the drain loop so repeated iterations reuse a single 128-byte stack slot.
            ushort* localTransitions = stackalloc ushort[MaxQueuedTransitions];

            while (!_stopping)
            {
                uint size = (uint)bufCap;
                uint count = Win32RawInput.GetRawInputBuffer(buffer, ref size, headerSize);
                if (count == 0)
                    return;

                if (count == uint.MaxValue)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == Win32RawInput.ErrorInsufficientBuffer && bufCap < MaxBufferBytes)
                    {
                        int requested = size <= (uint)MaxBufferBytes ? (int)size : MaxBufferBytes;
                        int newCap = Math.Min(MaxBufferBytes, Math.Max(bufCap * 2, requested));
                        IntPtr newBuf = Marshal.AllocHGlobal(newCap);
                        Marshal.FreeHGlobal(buffer);
                        buffer = newBuf;
                        bufCap = newCap;
                        continue;
                    }
                    Interlocked.Increment(ref _bufferErrors);
                    return;
                }

                ProcessRawInputBuffer(buffer, bufCap, count, headerSize, localTransitions);
            }
        }

        private static void DrainNonRawMessages()
        {
            Win32RawInput.MSG msg;
            while (Win32RawInput.PeekMessageW(out msg, IntPtr.Zero, 0, Win32RawInput.WmInput - 1, Win32RawInput.PmRemove))
            {
                Win32RawInput.TranslateMessage(ref msg);
                Win32RawInput.DispatchMessageW(ref msg);
            }
            while (Win32RawInput.PeekMessageW(out msg, IntPtr.Zero, Win32RawInput.WmInput + 1, 0xFFFFFFFF, Win32RawInput.PmRemove))
            {
                Win32RawInput.TranslateMessage(ref msg);
                Win32RawInput.DispatchMessageW(ref msg);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            _stopping = true;
            SetAccepting(false, false, 0);

            if (_stopEvent != IntPtr.Zero)
                Win32RawInput.SetEvent(_stopEvent);

            bool joined = true;
            if (_thread != null && _thread.IsAlive)
            {
                joined = _thread.Join(1000);
                if (!joined)
                    Plugin.Log?.LogWarning("RawMouseThread did not exit within 1000 ms; skipping handle close to avoid closing an active wait handle.");
            }
            _thread = null;

            if (joined)
            {
                if (_stopEvent != IntPtr.Zero)
                {
                    Win32RawInput.CloseHandle(_stopEvent);
                    _stopEvent = IntPtr.Zero;
                }
                _ready.Dispose();
            }
        }
    }
}
