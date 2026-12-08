using System;
using System.Runtime.InteropServices;

namespace RawInputFix
{
    /// <summary>
    /// 64-bit Windows Raw Input and message-only window P/Invoke definitions.
    /// Struct layouts match the Windows SDK winuser.h definitions on x64.
    /// </summary>
    internal static class Win32RawInput
    {
        internal const ushort HidUsagePageGeneric = 0x01;
        internal const ushort HidUsageGenericMouse = 0x02;

        internal const uint RimTypeMouse = 0;

        internal const uint RidevRemove = 0x00000001;
        internal const uint RidevNoLegacy = 0x00000030;
        internal const uint RidevInputSink = 0x00000100;

        internal const ushort MouseMoveAbsolute = 0x0001;

        internal const ushort RiMouseLeftButtonDown = 0x0001;
        internal const ushort RiMouseLeftButtonUp = 0x0002;
        internal const ushort RiMouseRightButtonDown = 0x0004;
        internal const ushort RiMouseRightButtonUp = 0x0008;
        internal const ushort RiMouseMiddleButtonDown = 0x0010;
        internal const ushort RiMouseMiddleButtonUp = 0x0020;
        internal const ushort RiMouseButton4Down = 0x0040; // Back / XBUTTON1
        internal const ushort RiMouseButton4Up = 0x0080;
        internal const ushort RiMouseButton5Down = 0x0100; // Forward / XBUTTON2
        internal const ushort RiMouseButton5Up = 0x0200;
        internal const ushort RiMouseWheel = 0x0400;
        internal const ushort RiMouseHWheel = 0x0800;

        internal const uint WmInput = 0x00FF;
        internal const uint PmRemove = 0x0001;

        internal const uint QsPostMessage = 0x0008;
        internal const uint QsSendMessage = 0x0040;
        internal const uint QsRawInput = 0x0400;
        internal const uint MwmoInputAvailable = 0x0004;
        internal const uint WaitObject0 = 0x00000000;
        internal const uint WaitFailed = 0xFFFFFFFF;

        internal const int ErrorInsufficientBuffer = 122;

        internal static readonly IntPtr HwndMessage = new IntPtr(-3);

        [ThreadStatic]
        private static RAWINPUTDEVICE[] _queryScratch;

        [ThreadStatic]
        private static RAWINPUTDEVICE[] _registerScratch;

        [StructLayout(LayoutKind.Sequential)]
        internal struct RAWINPUTDEVICE
        {
            public ushort usUsagePage;
            public ushort usUsage;
            public uint dwFlags;
            public IntPtr hwndTarget;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct RAWINPUTHEADER
        {
            public uint dwType;
            public uint dwSize;
            public IntPtr hDevice;
            public IntPtr wParam;
        }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        internal struct RAWMOUSE
        {
            [FieldOffset(0)] public ushort usFlags;
            [FieldOffset(4)] public ushort usButtonFlags;
            [FieldOffset(6)] public ushort usButtonData;
            [FieldOffset(8)] public uint ulRawButtons;
            [FieldOffset(12)] public int lLastX;
            [FieldOffset(16)] public int lLastY;
            [FieldOffset(20)] public uint ulExtraInformation;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct WNDCLASSEXW
        {
            public uint cbSize;
            public uint style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public UIntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int ptX;
            public int ptY;
        }

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool RegisterRawInputDevices(
            [In] RAWINPUTDEVICE[] pRawInputDevices,
            uint uiNumDevices,
            uint cbSize);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern uint GetRegisteredRawInputDevices(
            [Out] RAWINPUTDEVICE[] pRawInputDevices,
            ref uint puiNumDevices,
            uint cbSize);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern uint GetRawInputBuffer(
            IntPtr pData,
            ref uint pcbSize,
            uint cbSizeHeader);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern ushort RegisterClassExW([In] ref WNDCLASSEXW lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern IntPtr CreateWindowExW(
            uint dwExStyle,
            string lpClassName,
            string lpWindowName,
            uint dwStyle,
            int x,
            int y,
            int nWidth,
            int nHeight,
            IntPtr hWndParent,
            IntPtr hMenu,
            IntPtr hInstance,
            IntPtr lpParam);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        internal static extern bool PeekMessageW(
            out MSG lpMsg,
            IntPtr hWnd,
            uint wMsgFilterMin,
            uint wMsgFilterMax,
            uint wRemoveMsg);

        [DllImport("user32.dll")]
        internal static extern bool TranslateMessage([In] ref MSG lpMsg);

        [DllImport("user32.dll")]
        internal static extern IntPtr DispatchMessageW([In] ref MSG lpMsg);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern uint MsgWaitForMultipleObjectsEx(
            uint nCount,
            [In] IntPtr[] pHandles,
            uint dwMilliseconds,
            uint dwWakeMask,
            uint dwFlags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern IntPtr GetModuleHandleW(string lpModuleName);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true, ExactSpelling = true)]
        internal static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern IntPtr CreateEventW(
            IntPtr lpEventAttributes,
            bool bManualReset,
            bool bInitialState,
            string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool SetEvent(IntPtr hEvent);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool CloseHandle(IntPtr hObject);

        internal static bool TryGetRegisteredMouse(out RAWINPUTDEVICE mouseDevice)
        {
            mouseDevice = default;
            uint size = (uint)Marshal.SizeOf<RAWINPUTDEVICE>();
            uint count = 0;
            GetRegisteredRawInputDevices(null, ref count, size);
            if (count == 0)
                return false;

            RAWINPUTDEVICE[] devices = _queryScratch;
            if (devices == null || devices.Length < count)
            {
                devices = new RAWINPUTDEVICE[count];
                _queryScratch = devices;
            }

            uint capacity = (uint)devices.Length;
            uint got = GetRegisteredRawInputDevices(devices, ref capacity, size);
            if (got == uint.MaxValue)
                return false;

            for (int i = 0; i < got; i++)
            {
                if (devices[i].usUsagePage == HidUsagePageGeneric && devices[i].usUsage == HidUsageGenericMouse)
                {
                    mouseDevice = devices[i];
                    return true;
                }
            }

            return false;
        }

        internal static bool RegisterMouse(IntPtr hwndTarget, uint flags, out int lastError)
        {
            RAWINPUTDEVICE[] devices = _registerScratch;
            if (devices == null)
            {
                devices = new RAWINPUTDEVICE[1];
                _registerScratch = devices;
            }

            devices[0] = new RAWINPUTDEVICE
            {
                usUsagePage = HidUsagePageGeneric,
                usUsage = HidUsageGenericMouse,
                dwFlags = flags,
                hwndTarget = hwndTarget
            };

            bool ok = RegisterRawInputDevices(devices, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
            lastError = ok ? 0 : Marshal.GetLastWin32Error();
            return ok;
        }
    }
}
