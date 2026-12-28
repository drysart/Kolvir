using System.Runtime.InteropServices;
using System.Text;

namespace Kolvir.Backend.Win32;

/// <summary>
/// The Win32 surface used by the Windows backend: window creation, GDI double buffering, input
/// and clipboard helpers. Nothing here is needed by the UI library itself - a macOS or Linux
/// backend calls its own native API instead.
/// </summary>
internal static class NativeMethods
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern IntPtr LoadLibraryW(string fileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    internal static extern IntPtr GetProcAddress(IntPtr module, string procName);

    // Window styles and messages.
    internal const uint WsOverlappedWindow = 0x00CF0000;
    internal const uint CsHRedraw = 0x0002;
    internal const uint CsVRedraw = 0x0001;
    internal const uint CsDblClks = 0x0008;

    internal const int BlackBrush = 4;

    internal const uint WmDestroy = 0x0002;
    internal const uint WmSize = 0x0005;
    internal const uint WmSetFocus = 0x0007;
    internal const uint WmKillFocus = 0x0008;
    internal const uint WmPaint = 0x000F;
    internal const uint WmClose = 0x0010;
    internal const uint WmEraseBkgnd = 0x0014;
    internal const uint WmPrintClient = 0x0318;
    internal const uint WmGetMinMaxInfo = 0x0024;
    internal const uint WmTimer = 0x0113;
    internal const uint WmMouseMove = 0x0200;
    internal const uint WmLButtonDown = 0x0201;
    internal const uint WmLButtonUp = 0x0202;
    internal const uint WmLButtonDblClk = 0x0203;
    internal const uint WmRButtonDown = 0x0204;
    internal const uint WmRButtonUp = 0x0205;
    internal const uint WmRButtonDblClk = 0x0206;
    internal const uint WmMButtonDown = 0x0207;
    internal const uint WmMButtonUp = 0x0208;
    internal const uint WmMButtonDblClk = 0x0209;
    internal const uint WmMouseWheel = 0x020A;
    internal const uint WmMouseHWheel = 0x020E;
    internal const uint WmKeyDown = 0x0100;
    internal const uint WmKeyUp = 0x0101;
    internal const uint WmSysKeyDown = 0x0104;
    internal const uint WmChar = 0x0102;
    internal const uint WmSysChar = 0x0106;
    internal const uint WmSetCursor = 0x0020;
    internal const uint WmMouseLeave = 0x02A3;
    internal const uint WmDpiChanged = 0x02E0;
    internal const uint WmContextMenu = 0x007B;
    internal const uint WmSettingChange = 0x001A;
    internal const uint WmThemeChanged = 0x031A;
    internal const uint WmNull = 0x0000;

    // Input method editor. The message values are from winuser.h and the IMM values from imm.h; the
    // names below are the ones the composition path reads, and each is copied from the header rather
    // than from memory, because two of them are easy to get wrong (CFS_POINT is 0x0002, and the
    // nearby 0x0020 is CFS_FORCE_POSITION; NI_COMPOSITIONSTR is 0x0015).
    internal const uint WmImeSetContext = 0x0281;
    internal const uint WmImeStartComposition = 0x010D;
    internal const uint WmImeEndComposition = 0x010E;
    internal const uint WmImeComposition = 0x010F;

    /// <summary>
    /// A character the input method produced, sent after the composition that carries it. The default
    /// window procedure turns it into a <c>WM_CHAR</c>, which is one half of the doubling hazard.
    /// </summary>
    internal const uint WmImeChar = 0x0286;

    /// <summary>The composition string, which is what the user has not committed yet.</summary>
    internal const uint GcsCompStr = 0x0008;

    /// <summary>Where the input method's own caret sits inside the composition string.</summary>
    internal const uint GcsCursorPos = 0x0080;

    /// <summary>The committed text of a composition.</summary>
    internal const uint GcsResultStr = 0x0800;

    /// <summary>
    /// What an input method asks the focused window about the caret. The emoji panel and the touch
    /// keyboard send it before they decide where to appear.
    /// </summary>
    internal const uint WmImeRequest = 0x0288;

    /// <summary>The one <c>WM_IME_REQUEST</c> this backend answers: where the caret is on screen.</summary>
    internal const uint ImrQueryCharPosition = 0x0006;

    /// <summary>
    /// Set in the <c>WM_IME_SETCONTEXT</c> <c>lParam</c>; clearing it stops the system drawing its own
    /// composition window over the preedit the library draws.
    /// </summary>
    internal const uint IscShowUiCompositionWindow = 0x80000000;

    /// <summary>Position the composition window at a point, which is what <c>ptCurrentPos</c> holds.</summary>
    internal const uint CfsPoint = 0x0002;

    internal const uint NiCompositionStr = 0x0015;
    internal const uint CpsCancel = 0x0004;

    // Menus.
    internal const uint MfString = 0x00000000;
    internal const uint MfPopup = 0x00000010;
    internal const uint MfSeparator = 0x00000800;
    internal const uint MfGrayed = 0x00000001;
    internal const uint MfChecked = 0x00000008;
    internal const uint MfDefault = 0x00001000;
    internal const uint MfByPosition = 0x00000400;
    internal const uint MfByCommand = 0x00000000;
    internal const uint TpmLeftAlign = 0x0000;
    internal const uint TpmTopAlign = 0x0000;
    internal const uint TpmRightButton = 0x0002;
    internal const uint TpmReturnCmd = 0x0100;

    internal const int HtClient = 1;
    internal const int HtTransparent = -1;

    /// <summary>Dragging the window body with the left button held: the system's own move loop.</summary>
    internal const int HtCaption = 2;

    /// <summary>Resize bands a borderless window reports from its own hit test.</summary>
    internal const int HtLeft = 10;
    internal const int HtRight = 11;
    internal const int HtTop = 12;
    internal const int HtTopLeft = 13;
    internal const int HtTopRight = 14;
    internal const int HtBottom = 15;
    internal const int HtBottomLeft = 16;
    internal const int HtBottomRight = 17;
    internal const int SwShow = 5;
    internal const int SwShowNoActivate = 4;

    /// <summary><c>SW_SHOWMINNOACTIVE</c>: minimised, without taking the foreground.</summary>
    internal const int SwShowMinNoActive = 7;
    internal const int SwHide = 0;
    internal const uint SwpNoZOrder = 0x0004;
    internal const uint SwpNoActivate = 0x0010;
    internal const uint SwpFrameChanged = 0x0020;
    internal const uint SwpShowWindow = 0x0040;

    /// <summary>SetWindowPos z-order insert-after values.</summary>
    /// <remarks>
    /// <c>HWND_NOTOPMOST</c> is the only value that takes a window out of the topmost band.
    /// <c>HWND_TOP</c> only reorders it within whatever band it is already in, so it cannot undo
    /// <c>HWND_TOPMOST</c>.
    /// </remarks>
    internal static readonly IntPtr HwndTopMost = new(-1);
    internal static readonly IntPtr HwndNoTopMost = new(-2);

    // Popup menu window.
    internal const uint WsPopup = 0x80000000;

    /// <summary>
    /// Set on every window that is on the screen. It comes back from <c>GW_STYLE</c>, and passing it to
    /// <c>CreateWindowExW</c> shows the window during creation - which is how a window's opening
    /// transition would start before anything could be said about transitions.
    /// </summary>
    internal const uint WsVisible = 0x10000000;

    internal const uint WsClipChildren = 0x02000000;
    internal const uint WsExToolWindow = 0x00000080;
    internal const uint WsExTopmost = 0x00000008;
    internal const uint WsExLayered = 0x00080000;

    /// <summary>Clicking the window leaves the active window alone, so a popup never steals focus.</summary>
    internal const uint WsExNoActivate = 0x08000000;

    /// <summary>Mouse input passes through the window to whatever is underneath it.</summary>
    internal const uint WsExTransparent = 0x00000020;
    internal const int GwlpHwndParent = -8;

    internal const uint WmActivate = 0x0006;
    internal const uint WmActivateApp = 0x001C;
    internal const uint WmCaptureChanged = 0x0215;
    internal const uint WmNcHitTest = 0x0084;
    internal const uint WmNcCalcSize = 0x0083;

    /// <summary>
    /// Starts the system's own non-client move or resize loop; the hit test code in <c>wParam</c>
    /// says which. Dispatching this is how an application-drawn title bar gets native dragging.
    /// </summary>
    internal const uint WmNcLButtonDown = 0x00A1;

    /// <summary>Carries a window-level command such as minimise, maximise or restore.</summary>
    internal const uint WmSysCommand = 0x0112;
    internal const int ScMinimize = 0xF020;
    internal const int ScMaximize = 0xF030;
    internal const int ScRestore = 0xF120;

    /// <summary>The height of a caption bar at a given DPI: what an emulated one has to match.</summary>
    internal const int SmCaption = 4;

    /// <summary>
    /// The resize frame around a window. The caption band is this plus
    /// <see cref="SmCaption"/> plus <see cref="SmCxPaddedBorder"/>: <see cref="SmCaption"/> is only
    /// the band the text sits in, and a caption button fills the whole band.
    /// </summary>
    internal const int SmCySizeFrame = 33;

    /// <summary>
    /// The border DWM pads around a window, which is what makes the frame look wider than it is.
    /// Zero when composition is off, so adding it needs no branch.
    /// </summary>
    internal const int SmCxPaddedBorder = 92;
    internal const uint WmMouseActivate = 0x0021;
    internal const uint WmMove = 0x0003;

    /// <summary><c>WM_DISPLAYCHANGE</c>: a display's mode or resolution changed.</summary>
    /// <remarks>
    /// The output's own colour description, and the colour spaces its chain accepts, can both move
    /// with a mode change - HDR is switched per output and the panel's peak can follow the mode - so
    /// this is one of the moments the present ladder has to be asked again.
    /// </remarks>
    internal const uint WmDisplayChange = 0x007E;
    internal const int WaInactive = 0;
    internal const int MaNoActivate = 3;

    internal const int VkReturn = 0x0D;
    internal const int VkEscape = 0x1B;
    internal const int VkSpace = 0x20;
    internal const int VkTab = 0x09;
    internal const int VkF4 = 0x73;
    internal const int VkEnd = 0x23;
    internal const int VkHome = 0x24;
    internal const int VkLeft = 0x25;
    internal const int VkUp = 0x26;
    internal const int VkRight = 0x27;
    internal const int VkDown = 0x28;

    // Painting.
    internal const uint SrcCopy = 0x00CC0020;

    /// <summary>Includes layered windows in the copy, which plain <c>SRCCOPY</c> skips.</summary>
    internal const uint CaptureBlt = 0x40000000;

    internal const uint DibRgbColors = 0;
    internal const uint BiRgb = 0;

    // OpenGL (WGL). The pixel-format flags are the minimum a double-buffered window context needs;
    // the sample and stencil counts are queried back rather than assumed.
    internal const uint PfdDoubleBuffer = 0x00000001;
    internal const uint PfdDrawToWindow = 0x00000004;
    internal const uint PfdSupportOpenGl = 0x00000020;
    internal const byte PfdTypeRgba = 0;
    internal const uint GlSamples = 0x80A9;
    internal const uint GlVendor = 0x1F00;
    internal const uint GlRenderer = 0x1F01;

    // Mouse.
    internal const uint TmeLeave = 0x00000002;
    internal const int SmCxDoubleClk = 36;
    internal const int SmCyDoubleClk = 37;
    internal const int VkShift = 0x10;
    internal const int VkControl = 0x11;
    internal const int VkMenu = 0x12;

    // System cursors (MAKEINTRESOURCE ids).
    internal const int IdiApplication = 32512;
    internal const int IdcArrow = 32512;
    internal const int IdcIBeam = 32513;
    internal const int IdcCross = 32515;
    internal const int IdcSizeAll = 32646;
    internal const int IdcSizeNs = 32645;
    internal const int IdcSizeWe = 32644;
    internal const int IdcHand = 32649;

    // Window icons. Windows keeps two per window: the small one for the title bar and the big one
    // for Alt-Tab and the taskbar.
    internal const uint WmSetIcon = 0x0080;
    internal const int IconSmall = 0;
    internal const int IconBig = 1;
    internal const int SmCxIcon = 11;
    internal const int SmCyIcon = 12;
    internal const int SmCxSmIcon = 49;
    internal const int SmCySmIcon = 50;

    // Clipboard.
    internal const uint CfText = 1;
    internal const uint CfBitmap = 2;
    internal const uint CfDib = 8;
    internal const uint CfUnicodeText = 13;
    internal const uint CfHDrop = 15;
    internal const uint CfDibV5 = 17;
    internal const uint GmemMoveable = 0x0002;
    internal const uint WmClipboardUpdate = 0x031D;

    // Waitable timers.
    internal const uint CreateWaitableTimerHighResolution = 0x00000002;
    internal const uint TimerAllAccess = 0x1F0003;
    internal const uint WaitObject0 = 0;
    internal const uint Infinite = 0xFFFFFFFF;

    // DPI.
    internal const uint SpiGetWorkArea = 0x0030;
    internal const uint MonitorDefaultToNearest = 0x00000002;
    internal const uint MonitorInfoPrimary = 0x00000001;
    internal static readonly IntPtr DpiAwarenessUnaware = new(-1);
    internal static readonly IntPtr DpiAwarenessSystem = new(-2);
    internal static readonly IntPtr DpiAwarenessPerMonitorV2 = new(-4);

    /// <summary><c>EnumDisplaySettings</c> mode: the display's current mode.</summary>
    internal const uint EnumCurrentSettings = 0xFFFFFFFF;

    /// <summary><c>GetDpiForMonitor</c> mode: the effective (post-scaling) DPI.</summary>
    internal const int MdtEffectiveDpi = 0;

    /// <summary>The pseudo-window that owns a message-only window, which never appears on screen.</summary>
    internal static readonly IntPtr HwndMessage = new(-3);

    /// <summary>The parent console, for <c>AttachConsole</c>.</summary>
    internal const uint AttachParentProcess = 0xFFFFFFFF;

    // Window styles toggled by IWindowBackend.Resizable.
    internal const uint WsThickFrame = 0x00040000;
    internal const uint WsMinimizeBox = 0x00020000;
    internal const uint WsMaximizeBox = 0x00010000;
    internal const int GwlStyle = -16;

    internal const uint SwpNoSize = 0x0001;
    internal const uint SwpNoMove = 0x0002;
    internal const int SwMinimize = 6;
    internal const int SwMaximize = 3;
    internal const int SwRestore = 9;

    // WM_SIZE wParam values, which are also how a state change is observed.
    internal const int SizeRestored = 0;
    internal const int SizeMinimized = 1;
    internal const int SizeMaximized = 2;

    /// <summary><c>PM_NOREMOVE</c>: asks whether a message is waiting without taking it.</summary>
    internal const uint PmNoRemove = 0x0000;

    /// <summary>First message id an application may define. Backend loop messages live from here.</summary>
    internal const uint WmApp = 0x8000;

    /// <summary>Posted to the message-only window to drain queued <c>Invoke</c> callbacks.</summary>
    internal const uint WmAppInvoke = WmApp + 1;

    /// <summary>Posted to the message-only window to end the loop on the thread that runs it.</summary>
    internal const uint WmAppQuit = WmApp + 2;

    /// <summary><c>AllowSetForegroundWindow</c> argument meaning "any process may take the foreground".</summary>
    internal const int AsfwAny = -1;

    /// <summary>Flash every window of the process, continuously until it comes to the foreground.</summary>
    internal const uint FlashwAll = 0x00000003;
    internal const uint FlashwTimerNoForeground = 0x0000000C;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT lprcMonitor, IntPtr dwData);

    /// <summary><c>wglSwapIntervalEXT</c>, resolved through <c>wglGetProcAddress</c>.</summary>
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate int WglSwapIntervalProc(int interval);

    [StructLayout(LayoutKind.Sequential)]
    internal struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    /// <summary>
    /// Where <c>ImmSetCompositionWindow</c> puts the input method's window: <c>ptCurrentPos</c> is the
    /// caret in client coordinates under <see cref="CfsPoint"/>, and <c>rcArea</c> is unused by it.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct COMPOSITIONFORM
    {
        public uint dwStyle;
        public POINT ptCurrentPos;
        public RECT rcArea;
    }

    /// <summary>
    /// The answer to <c>IMR_QUERYCHARPOSITION</c>: where the caret is, in screen coordinates, and the
    /// client rectangle it sits in. The caller sets <c>dwSize</c> and <c>dwCharPos</c>; the window
    /// procedure fills the rest.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct IMECHARPOSITION
    {
        public uint dwSize;
        public uint dwCharPos;
        public POINT pt;
        public uint cLineHeight;
        public RECT rcDocument;
    }

    /// <summary>
    /// The shape <c>GetWindowPlacement</c> and <c>SetWindowPlacement</c> exchange.
    /// </summary>
    /// <remarks>
    /// <c>rcNormalPosition</c> is the rectangle the window restores to, in workspace coordinates, and it
    /// is the only way to learn where a window belongs while it is maximised or minimised: for those
    /// states <c>GetWindowRect</c> reports the maximised rectangle, or somewhere off the bottom of the
    /// screen, and neither is the restored size.
    /// </remarks>
    [StructLayout(LayoutKind.Sequential)]
    internal struct WINDOWPLACEMENT
    {
        public int length;
        public int flags;
        public int showCmd;
        public POINT ptMinPosition;
        public POINT ptMaxPosition;
        public RECT rcNormalPosition;
    }

    /// <summary>
    /// The <c>lParam</c> of <c>WM_NCCALCSIZE</c> when <c>wParam</c> is TRUE.
    /// </summary>
    /// <remarks>
    /// <c>rgrc0</c> arrives as the proposed window rect and leaves as the client rect the handler
    /// computed. <c>rgrc1</c> is the current window rect and is stale after a move or a maximize -
    /// never derive an inset from it.
    /// </remarks>
    [StructLayout(LayoutKind.Sequential)]
    internal struct NCCALCSIZE_PARAMS
    {
        public RECT rgrc0;
        public RECT rgrc1;
        public RECT rgrc2;
        public IntPtr lppos;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
        public uint lPrivate;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct MONITORINFOEX
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;

        /// <summary>The display device name, such as <c>\\.\DISPLAY1</c>, which <c>EnumDisplaySettings</c> takes.</summary>
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    /// <summary>
    /// <c>DEVMODEW</c>, the display-mode record <c>EnumDisplaySettings</c> fills in. Only
    /// <c>dmDisplayFrequency</c> is read, but the layout up to it has to be exact.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;

        // The union that follows dmFields. A display mode uses the position arm; a printer mode
        // uses orientation and paper size, which occupy the same sixteen bytes.
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;

        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;

        // The tail of the native record. Nothing reads it, but EnumDisplaySettingsW fills in the
        // whole structure, so it has to be there for the buffer to be the size Windows expects.
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [StructLayout(LayoutKind.Sequential, Size = 32)]
    internal struct Reserved32
    {
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PAINTSTRUCT
    {
        public IntPtr hdc;
        public int fErase;
        public RECT rcPaint;
        public int fRestore;
        public int fIncUpdate;
        public Reserved32 rgbReserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct TRACKMOUSEEVENT
    {
        public uint cbSize;
        public uint dwFlags;
        public IntPtr hwndTrack;
        public uint dwHoverTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ICONINFO
    {
        /// <summary>Non-zero for an icon, zero for a cursor.</summary>
        public int fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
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
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SIZE
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FLASHWINFO
    {
        public uint cbSize;
        public IntPtr hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    /// <summary>
    /// <c>PIXELFORMATDESCRIPTOR</c>. The layout is fixed by Windows, so the byte fields stay
    /// separate rather than being folded into a larger integer.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct PIXELFORMATDESCRIPTOR
    {
        public ushort nSize;
        public ushort nVersion;
        public uint dwFlags;
        public byte iPixelType;
        public byte cColorBits;
        public byte cRedBits;
        public byte cRedShift;
        public byte cGreenBits;
        public byte cGreenShift;
        public byte cBlueBits;
        public byte cBlueShift;
        public byte cAlphaBits;
        public byte cAlphaShift;
        public byte cAccumBits;
        public byte cAccumRedBits;
        public byte cAccumGreenBits;
        public byte cAccumBlueBits;
        public byte cAccumAlphaBits;
        public byte cDepthBits;
        public byte cStencilBits;
        public byte cAuxBuffers;
        public byte iLayerType;
        public byte bReserved;
        public uint dwLayerMask;
        public uint dwVisibleMask;
        public uint dwDamageMask;
    }

    // user32 - window management.
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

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

    [DllImport("user32.dll")]
    internal static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    internal static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    internal static extern bool ShowWindow(IntPtr hwnd, int nCmdShow);

    [DllImport("user32.dll")]
    internal static extern bool UpdateWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    internal static extern bool InvalidateRect(IntPtr hwnd, IntPtr lpRect, bool bErase);

    [DllImport("user32.dll")]
    internal static extern bool InvalidateRect(IntPtr hwnd, ref RECT lpRect, bool bErase);

    /// <summary>The thread that created <paramref name="hwnd"/>, which is the only one that may redraw it.</summary>
    /// <param name="hwnd">The window.</param>
    /// <param name="processId">The process that owns it, or zero when it is not wanted.</param>
    /// <returns>The owning thread's id, or zero when the window does not exist.</returns>
    [DllImport("user32.dll")]
    internal static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    /// <summary>The calling thread's id, for the check above.</summary>
    /// <returns>The calling thread's id.</returns>
    [DllImport("kernel32.dll")]
    internal static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    internal static extern bool ValidateRect(IntPtr hwnd, IntPtr lpRect);

    [DllImport("user32.dll")]
    internal static extern bool GetClientRect(IntPtr hwnd, out RECT lpRect);

    [DllImport("user32.dll")]
    internal static extern int FillRect(IntPtr hdc, ref RECT lprc, IntPtr hbr);

    /// <summary>The bounding rectangle of what Windows still wants painted, in client coordinates.</summary>
    [DllImport("user32.dll")]
    internal static extern bool GetUpdateRect(IntPtr hwnd, out RECT lpRect, bool bErase);

    [DllImport("user32.dll")]
    internal static extern bool SetWindowPos(IntPtr hwnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    internal static extern IntPtr SetCapture(IntPtr hwnd);

    [DllImport("user32.dll")]
    internal static extern IntPtr GetCapture();

    [DllImport("user32.dll")]
    internal static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    internal static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    internal static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    internal static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern IntPtr SendMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    /// <summary>Builds an icon from a colour bitmap plus the monochrome mask that describes its transparency.</summary>
    [DllImport("user32.dll", SetLastError = true)]
    internal static extern IntPtr CreateIconIndirect(ref ICONINFO piconinfo);

    /// <summary>Releases an icon created by <see cref="CreateIconIndirect"/>. System icons must not be passed to it.</summary>
    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    internal static extern nuint SetTimer(IntPtr hwnd, nuint nIDEvent, uint uElapse, IntPtr lpTimerFunc);

    [DllImport("user32.dll")]
    internal static extern bool KillTimer(IntPtr hwnd, nuint uIDEvent);

    [DllImport("user32.dll")]
    internal static extern short GetKeyState(int nVirtKey);

    [DllImport("user32.dll")]
    internal static extern uint GetDoubleClickTime();

    [DllImport("user32.dll")]
    internal static extern int GetSystemMetrics(int nIndex);

    /// <summary>System metrics for a specific DPI, so an icon matches the display it is drawn on.</summary>
    [DllImport("user32.dll")]
    internal static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);

    [DllImport("user32.dll")]
    internal static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT lpEventTrack);

    // imm32 - text composition. The context is per window and is taken and released around a single
    // message, so a composition can never outlive the call that asked about it.
    [DllImport("imm32.dll")]
    internal static extern IntPtr ImmGetContext(IntPtr hwnd);

    [DllImport("imm32.dll")]
    internal static extern bool ImmReleaseContext(IntPtr hwnd, IntPtr himc);

    /// <summary>
    /// Reads part of a composition: the string types size with a null buffer, which is why
    /// <paramref name="lpBuf"/> is nullable. A negative return is an IMM error, never a length.
    /// </summary>
    [DllImport("imm32.dll")]
    internal static extern int ImmGetCompositionStringW(IntPtr himc, uint dwIndex, byte[]? lpBuf, uint dwBufLen);

    [DllImport("imm32.dll")]
    internal static extern bool ImmSetCompositionWindow(IntPtr himc, ref COMPOSITIONFORM lpCompositionForm);

    /// <summary>
    /// Reads back the form <see cref="ImmSetCompositionWindow"/> stored, which is what the tests use to
    /// show the form follows the caret. A context nothing has set yet answers false.
    /// </summary>
    [DllImport("imm32.dll")]
    internal static extern bool ImmGetCompositionWindow(IntPtr himc, out COMPOSITIONFORM lpCompositionForm);

    [DllImport("imm32.dll")]
    internal static extern bool ImmSetCompositionFontW(IntPtr himc, ref LOGFONTW lplf);

    [DllImport("imm32.dll")]
    internal static extern bool ImmNotifyIME(IntPtr himc, uint dwAction, uint dwIndex, uint dwValue);

    // user32 - the thread's system caret. The library draws its own caret, so this one is created
    // one pixel square and never shown: it exists only so anything that asks the thread where the
    // insertion point is (an input method, the emoji panel, the touch keyboard) has an answer.
    [DllImport("user32.dll")]
    internal static extern bool CreateCaret(IntPtr hwnd, IntPtr hBitmap, int nWidth, int nHeight);

    [DllImport("user32.dll")]
    internal static extern bool SetCaretPos(int x, int y);

    [DllImport("user32.dll")]
    internal static extern bool DestroyCaret();

    /// <summary>Makes the thread's caret visible; only a diagnostic experiment ever calls it.</summary>
    [DllImport("user32.dll")]
    internal static extern bool ShowCaret(IntPtr hwnd);

    /// <summary>The window of this thread that holds the keyboard focus, for the IME trace.</summary>
    [DllImport("user32.dll")]
    internal static extern IntPtr GetFocus();

    [StructLayout(LayoutKind.Sequential)]
    internal struct GUITHREADINFO
    {
        public uint cbSize;
        public uint flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public RECT rcCaret;
    }

    /// <summary>The thread's input state, which is where a diagnostic finds the caret Windows would report.</summary>
    [DllImport("user32.dll")]
    internal static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, ref RECT pvParam, uint fWinIni);

    [DllImport("user32.dll")]
    internal static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode)]
    internal static extern bool GetMonitorInfoExW(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    [DllImport("user32.dll", EntryPoint = "EnumDisplaySettingsW", CharSet = CharSet.Unicode)]
    internal static extern bool EnumDisplaySettingsW(string? lpszDeviceName, uint iModeNum, ref DEVMODEW lpDevMode);

    [DllImport("user32.dll")]
    internal static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll")]
    internal static extern uint GetDpiForSystem();

    /// <summary>Returns an HRESULT; anything non-zero means the fallback DPI should be used.</summary>
    [DllImport("Shcore.dll")]
    internal static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll")]
    internal static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    internal static extern bool AdjustWindowRectExForDpi(ref RECT lpRect, uint dwStyle, bool bMenu, uint dwExStyle, uint dpi);

    [DllImport("user32.dll")]
    internal static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    /// <summary><c>PeekMessageW</c>: takes the next message without waiting for one.</summary>
    /// <param name="lpMsg">The message, when there is one.</param>
    /// <param name="hWnd">The window to read for, or zero for any.</param>
    /// <param name="wMsgFilterMin">The first message to read.</param>
    /// <param name="wMsgFilterMax">The last message to read.</param>
    /// <param name="wRemoveMsg">Whether the message is removed, as <c>PM_REMOVE</c>.</param>
    [DllImport("user32.dll")]
    internal static extern bool PeekMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    internal static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    internal static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    internal static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    internal static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    internal static extern bool AllowSetForegroundWindow(int processId);

    [DllImport("user32.dll")]
    internal static extern bool FlashWindowEx(ref FLASHWINFO info);

    [DllImport("user32.dll")]
    internal static extern IntPtr SetFocus(IntPtr hwnd);

    [DllImport("user32.dll")]
    internal static extern IntPtr SetActiveWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    internal static extern IntPtr GetActiveWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern IntPtr SetWindowLongPtrW(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern IntPtr GetWindowLongPtrW(IntPtr hwnd, int index);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern bool SetWindowTextW(IntPtr hwnd, string lpString);

    [DllImport("user32.dll")]
    internal static extern bool GetWindowRect(IntPtr hwnd, out RECT lpRect);

    [DllImport("user32.dll")]
    internal static extern bool EnableWindow(IntPtr hwnd, bool bEnable);

    [DllImport("user32.dll")]
    internal static extern bool IsWindowEnabled(IntPtr hwnd);

    [DllImport("user32.dll")]
    internal static extern bool IsZoomed(IntPtr hwnd);

    [DllImport("user32.dll")]
    internal static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    internal static extern bool GetWindowPlacement(IntPtr hwnd, ref WINDOWPLACEMENT placement);

    [DllImport("user32.dll")]
    internal static extern bool SetWindowPlacement(IntPtr hwnd, ref WINDOWPLACEMENT placement);

    [DllImport("user32.dll")]
    internal static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    internal static extern bool ScreenToClient(IntPtr hwnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    internal static extern bool ClientToScreen(IntPtr hwnd, ref POINT lpPoint);

    // user32 - popup menus.
    [DllImport("user32.dll", SetLastError = true)]
    internal static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, IntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern int TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    internal static extern int GetMenuItemCount(IntPtr hMenu);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern int GetMenuStringW(IntPtr hMenu, uint uIDItem, [Out] char[]? lpString, int cchMax, uint flags);

    [DllImport("user32.dll")]
    internal static extern uint GetMenuState(IntPtr hMenu, uint uId, uint uFlags);

    // user32 - painting and GDI.
    [DllImport("user32.dll")]
    internal static extern IntPtr BeginPaint(IntPtr hwnd, out PAINTSTRUCT lpPaint);

    [DllImport("user32.dll")]
    internal static extern bool EndPaint(IntPtr hwnd, ref PAINTSTRUCT lpPaint);

    [DllImport("user32.dll")]
    internal static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    internal static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);

    [DllImport("gdi32.dll")]
    internal static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    internal static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    internal static extern IntPtr SelectObject(IntPtr hdc, IntPtr hObject);

    [DllImport("gdi32.dll")]
    internal static extern bool DeleteObject(IntPtr hObject);

    /// <summary>
    /// Returns one of the system's shared stock objects. A brush it returns must not be deleted, and
    /// is the only kind that may be put in a registered window class.
    /// </summary>
    [DllImport("gdi32.dll")]
    internal static extern IntPtr GetStockObject(int objectIndex);

    /// <summary>A solid brush in a colour the caller owns, and so must delete.</summary>
    [DllImport("gdi32.dll")]
    internal static extern IntPtr CreateSolidBrush(uint colorRef);

    /// <summary>Creates a device-dependent bitmap, used here for an icon's monochrome AND mask.</summary>
    [DllImport("gdi32.dll")]
    internal static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, byte[] lpvBits);

    [DllImport("gdi32.dll")]
    internal static extern IntPtr CreateDIBSection(
        IntPtr hdc,
        ref BITMAPINFO pbmi,
        uint usage,
        out IntPtr ppvBits,
        IntPtr hSection,
        uint offset);

    [DllImport("gdi32.dll")]
    internal static extern bool BitBlt(IntPtr hdc, int x, int y, int cx, int cy, IntPtr hdcSrc, int x1, int y1, uint rop);

    // gdi32 - the app-facing pixel-format calls. These route through the display driver to the
    // registered ICD, which is what a vendor driver expects. They are tried first on a throwaway
    // window; the opengl32 wgl* pair below is the fallback for a stack that stands in for the whole
    // implementation (Mesa).
    [DllImport("gdi32.dll", SetLastError = true)]
    internal static extern int ChoosePixelFormat(IntPtr hdc, ref PIXELFORMATDESCRIPTOR ppfd);

    [DllImport("gdi32.dll", SetLastError = true)]
    internal static extern bool SetPixelFormat(IntPtr hdc, int format, ref PIXELFORMATDESCRIPTOR ppfd);

    [DllImport("gdi32.dll", SetLastError = true)]
    internal static extern int DescribePixelFormat(IntPtr hdc, int format, uint nBytes, ref PIXELFORMATDESCRIPTOR ppfd);

    // opengl32 - the ICD-facing pixel-format calls, the context and the core GL queries needed to
    // describe the framebuffer. Never assumed to be the only face: the flavour probe decides.
    [DllImport("opengl32.dll", SetLastError = true)]
    internal static extern int wglChoosePixelFormat(IntPtr hdc, ref PIXELFORMATDESCRIPTOR ppfd);

    [DllImport("opengl32.dll", SetLastError = true)]
    internal static extern bool wglSetPixelFormat(IntPtr hdc, int format, ref PIXELFORMATDESCRIPTOR ppfd);

    [DllImport("opengl32.dll", SetLastError = true)]
    internal static extern int wglDescribePixelFormat(IntPtr hdc, int format, uint nBytes, ref PIXELFORMATDESCRIPTOR ppfd);

    [DllImport("opengl32.dll", SetLastError = true)]
    internal static extern bool wglSwapBuffers(IntPtr hdc);

    [DllImport("opengl32.dll", SetLastError = true)]
    internal static extern IntPtr wglCreateContext(IntPtr hdc);

    [DllImport("opengl32.dll", SetLastError = true)]
    internal static extern bool wglDeleteContext(IntPtr hglrc);

    [DllImport("opengl32.dll", SetLastError = true)]
    internal static extern bool wglMakeCurrent(IntPtr hdc, IntPtr hglrc);

    [DllImport("opengl32.dll", SetLastError = true)]
    internal static extern IntPtr wglGetProcAddress(string lpszProc);

    [DllImport("opengl32.dll")]
    internal static extern void glGetIntegerv(uint pname, out int data);

    [DllImport("opengl32.dll")]
    internal static extern IntPtr glGetString(uint name);

    // The BLENDFUNCTION used to describe a premultiplied surface to the compositor.
    internal const byte AcSrcOver = 0;
    internal const byte AcSrcAlpha = 1;

    // UpdateLayeredWindow flags.
    internal const uint UlwAlpha = 0x00000002;

    /// <summary>
    /// Hands a premultiplied 32bpp DIB to the compositor as the whole content of a layered window,
    /// so the alpha channel in it decides what the desktop shows through.
    /// </summary>
    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool UpdateLayeredWindow(
        IntPtr hwnd,
        IntPtr hdcDst,
        ref POINT pptDst,
        ref SIZE psize,
        IntPtr hdcSrc,
        ref POINT pptSrc,
        uint crKey,
        ref BLENDFUNCTION pblend,
        uint dwFlags);

    // kernel32.
    [DllImport("kernel32.dll")]
    internal static extern uint GetLastError();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    internal static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern unsafe uint GetEnvironmentVariableW(string lpName, char* lpBuffer, uint nSize);

    [DllImport("kernel32.dll")]
    internal static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern unsafe bool WriteFile(
        IntPtr hFile,
        byte* lpBuffer,
        uint nNumberOfBytesToWrite,
        out uint lpNumberOfBytesWritten,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll")]
    internal static extern bool AttachConsole(uint dwProcessId);

    /// <summary>A console for a windowed executable that nothing started one for.</summary>
    [DllImport("kernel32.dll")]
    internal static extern bool AllocConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool SetStdHandle(int nStdHandle, IntPtr hHandle);

    /// <summary>Opens a device such as <c>CONOUT$</c>, which is how a windowed process rebinds stdout.</summary>
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern IntPtr CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    /// <summary>Standard output, for <c>SetStdHandle</c>.</summary>
    internal const int StdOutputHandle = -11;

    internal const uint GenericRead = 0x80000000;
    internal const uint GenericWrite = 0x40000000;
    internal const uint FileShareReadWrite = 0x00000003;
    internal const uint OpenExisting = 3;

    // Waitable timers. A timer created with CreateWaitableTimerHighResolution is not bound by the
    // 15.625 ms system timer period, which is what lets a sub-period interval actually tick at its
    // own rate instead of being rounded up to the period.
    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern IntPtr CreateWaitableTimerExW(IntPtr lpTimerAttributes, IntPtr lpTimerName, uint dwFlags, uint dwDesiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool SetWaitableTimer(IntPtr hTimer, ref long lpDueTime, int lPeriod, IntPtr pfnCompletionRoutine, IntPtr lpArgToCompletionRoutine, bool fResume);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool CancelWaitableTimer(IntPtr hTimer);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool CloseHandle(IntPtr hObject);

    // Clipboard.
    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern uint EnumClipboardFormats(uint format);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern uint RegisterClipboardFormatW(string lpszFormat);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern int GetClipboardFormatNameW(uint format, StringBuilder lpszFormatName, int cchMaxCount);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("kernel32.dll")]
    internal static extern IntPtr GlobalAlloc(uint uFlags, nuint dwBytes);

    [DllImport("kernel32.dll")]
    internal static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    internal static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    internal static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("kernel32.dll")]
    internal static extern nuint GlobalSize(IntPtr hMem);

    /// <summary>Opts the process into per-monitor DPI awareness so the UI is crisp at any scale.</summary>
    internal static bool TryEnablePerMonitorDpi() => SetProcessDpiAwarenessContext(DpiAwarenessPerMonitorV2);

    /// <summary>Working area of the primary monitor, in physical pixels.</summary>
    internal static RECT GetPrimaryWorkArea()
    {
        var work = new RECT { Right = 1920, Bottom = 1080 };
        SystemParametersInfoW(SpiGetWorkArea, 0, ref work, 0);
        return work;
    }

    /// <summary>Working area of the monitor that hosts <paramref name="hwnd"/>, in physical pixels.</summary>
    internal static RECT GetWorkArea(IntPtr hwnd)
    {
        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor != IntPtr.Zero)
        {
            var info = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfoW(monitor, ref info))
            {
                return info.rcWork;
            }
        }

        return GetPrimaryWorkArea();
    }

    /// <summary>
    /// The refresh rate of a display in Hz, or null when Windows does not report one. Drivers that
    /// run a display at its "hardware default" report 0 or 1 rather than a real rate.
    /// </summary>
    internal static float? GetRefreshRate(string? deviceName)
    {
        var mode = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
        if (!EnumDisplaySettingsW(deviceName, EnumCurrentSettings, ref mode))
        {
            return null;
        }

        return mode.dmDisplayFrequency > 1 ? mode.dmDisplayFrequency : (float?)null;
    }

    /// <summary>Extracts the signed low word of a packed coordinate.</summary>
    internal static int LowWord(IntPtr value) => (short)((long)value & 0xFFFF);

    /// <summary>Extracts the signed high word of a packed coordinate.</summary>
    internal static int HighWord(IntPtr value) => (short)(((long)value >> 16) & 0xFFFF);

    // Appearance. The system's app-mode preference lives in the registry; WM_SETTINGCHANGE with
    // "ImmersiveColorSet" and WM_THEMECHANGED are the two notifications that say it may have moved.
    internal static readonly IntPtr HkeyCurrentUser = new(0x80000001);

    private const uint RrfRtRegDword = 0x00000010;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;

    // Windows 11 only. Both take a COLORREF, and both also take DWMWA_COLOR_DEFAULT instead of one,
    // which is how an attribute is handed back to DWM rather than set to a colour.
    private const int DwmwaBorderColor = 34;
    private const int DwmwaCaptionColor = 35;
    internal const uint DwmColorDefault = 0xFFFFFFFF;

    /// <summary><c>DWMWA_TRANSITIONS_FORCEDISABLED</c>: suppresses the show, hide and zoom animations.</summary>
    private const int DwmwaTransitionsForceDisabled = 3;

    /// <summary>
    /// <c>DWMWA_CLOAKED</c>: non-zero while DWM is not painting the window - another virtual
    /// desktop, or a window the compositor has been told to leave out.
    /// </summary>
    private const int DwmwaCloaked = 14;

    /// <summary>
    /// True while DWM is composing the desktop, which is what makes <c>DwmFlush</c> a wait rather
    /// than an immediate return.
    /// </summary>
    internal static bool IsDwmCompositionEnabled =>
        DwmIsCompositionEnabled(out var enabled) == 0 && enabled;

    /// <summary>
    /// True when DWM is not painting <paramref name="hwnd"/>, for any of its reasons - another
    /// virtual desktop being the one this library cares about.
    /// </summary>
    /// <param name="hwnd">The window.</param>
    /// <remarks>
    /// A handle DWM will not answer about is reported as cloaked. The handle is published by the UI
    /// thread and a frame thread may ask after it has gone, and a window whose frame cannot be shown
    /// is refused rather than delivered to; so is one DWM declines to describe.
    /// </remarks>
    internal static bool IsWindowCloaked(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return true;
        }

        return DwmGetWindowAttribute(hwnd, DwmwaCloaked, out var value, sizeof(int)) != 0 || value != 0;
    }

    /// <summary>
    /// Suppresses, or restores, the system's transition animations for one window.
    /// </summary>
    /// <param name="hwnd">The window.</param>
    /// <param name="disabled">True to suppress the animations, false to put them back.</param>
    /// <returns>The <c>HRESULT</c> DWM answered with: zero when it accepted the setting.</returns>
    /// <remarks>
    /// DWM documents this as the switch that forcibly disables its transitions, and it is what keeps a
    /// replacement window from animating in. Whether a particular build honours it is answered by the
    /// <c>HRESULT</c> it returns, which is why that is handed back rather than a bool: a call that DWM
    /// rejects is the difference between "the system ignored the setting" and "the setting was never
    /// applied".
    /// </remarks>
    internal static int SetTransitionsDisabled(IntPtr hwnd, bool disabled)
    {
        if (hwnd == IntPtr.Zero)
        {
            return unchecked((int)0x80070057);
        }

        var value = disabled ? 1 : 0;
        return DwmSetWindowAttribute(hwnd, DwmwaTransitionsForceDisabled, ref value, sizeof(int));
    }

    /// <summary>Reads a REG_DWORD from HKEY_CURRENT_USER, or null when the value is absent.</summary>
    internal static uint? ReadUserDword(string subKey, string valueName)
    {
        uint type;
        uint data;
        uint size = sizeof(uint);
        int status = RegGetValueW(HkeyCurrentUser, subKey, valueName, RrfRtRegDword, out type, out data, ref size);
        return status == 0 && size == sizeof(uint) ? data : null;
    }

    /// <summary>
    /// Undocumented uxtheme export that reports the system-wide dark mode switch. Only consulted
    /// when the per-app value is missing, which happens on builds older than Windows 10 1903.
    /// </summary>
    internal static bool ShouldSystemUseDarkMode()
    {
        try
        {
            return ShouldSystemUseDarkModeNative();
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>Asks DWM to draw the non-client area (title bar, borders) dark.</summary>
    internal static void SetDarkTitleBar(IntPtr hwnd, bool dark)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        int value = dark ? 1 : 0;
        // 20 is DWMWA_USE_IMMERSIVE_DARK_MODE on Windows 10 2004+; 19 on 1809-1909.
        if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref value, sizeof(int)) != 0)
        {
            DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref value, sizeof(int));
        }
    }

        /// <summary>
        /// Whether this Windows build implements <c>DWMWA_CAPTION_COLOR</c> and <c>DWMWA_BORDER_COLOR</c>.
        /// </summary>
        /// <param name="buildNumber">The OS build, from <see cref="Environment.OSVersion"/>.</param>
        /// <returns>True from Windows 11 (build 22000) on.</returns>
        /// <remarks>
        /// Older builds reject the attributes with <c>E_INVALIDARG</c> rather than ignoring them, which is
        /// exactly what makes the capability reportable instead of guessable.
        /// </remarks>
        internal static bool SupportsWindowColors(int buildNumber) => buildNumber >= 22000;

        /// <summary>Sets the colour DWM paints the caption strip in, or hands it back to DWM.</summary>
        /// <param name="hwnd">The window.</param>
        /// <param name="colorRef">A <c>COLORREF</c>, or null for DWM's own colour.</param>
        /// <returns>True when DWM accepted the attribute.</returns>
        internal static bool SetCaptionColor(IntPtr hwnd, uint? colorRef) =>
            SetDwmColor(hwnd, DwmwaCaptionColor, colorRef);

        /// <summary>Sets the colour of the line DWM draws around the window, or hands it back to DWM.</summary>
        /// <param name="hwnd">The window.</param>
        /// <param name="colorRef">A <c>COLORREF</c>, or null for DWM's own colour.</param>
        /// <returns>True when DWM accepted the attribute.</returns>
        internal static bool SetBorderColor(IntPtr hwnd, uint? colorRef) =>
            SetDwmColor(hwnd, DwmwaBorderColor, colorRef);

        /// <summary>Reads back the caption colour DWM is using.</summary>
        /// <param name="hwnd">The window.</param>
        /// <param name="colorRef">The <c>COLORREF</c> DWM reports, or <c>DWMWA_COLOR_DEFAULT</c>.</param>
        /// <returns>True when DWM answered.</returns>
        internal static bool TryGetCaptionColor(IntPtr hwnd, out uint colorRef) =>
            TryGetDwmColor(hwnd, DwmwaCaptionColor, out colorRef);

        /// <summary>Reads back the border colour DWM is using.</summary>
        /// <param name="hwnd">The window.</param>
        /// <param name="colorRef">The <c>COLORREF</c> DWM reports, or a sentinel.</param>
        /// <returns>True when DWM answered.</returns>
        internal static bool TryGetBorderColor(IntPtr hwnd, out uint colorRef) =>
            TryGetDwmColor(hwnd, DwmwaBorderColor, out colorRef);

        private static bool SetDwmColor(IntPtr hwnd, int attribute, uint? colorRef)
        {
            if (hwnd == IntPtr.Zero)
            {
                return false;
            }

            // DWMWA_COLOR_DEFAULT is what hands an attribute back to DWM, so a null colour is a value
            // rather than a separate call.
            var value = (int)(colorRef ?? DwmColorDefault);
            return DwmSetWindowAttribute(hwnd, attribute, ref value, sizeof(int)) == 0;
        }

        private static bool TryGetDwmColor(IntPtr hwnd, int attribute, out uint colorRef)        {
            colorRef = 0;
            if (hwnd == IntPtr.Zero)
            {
                return false;
            }

            var ok = DwmGetWindowAttribute(hwnd, attribute, out var value, sizeof(int)) == 0;
            colorRef = (uint)value;
            return ok;
        }

    /// <summary>
    /// Windows 11 (build 22000) is the first release whose menus use the modern rounded, softly
    /// shadowed style, so that is the cut-off for drawing one instead of calling
    /// <c>TrackPopupMenuEx</c>.
    /// </summary>
    internal static bool SupportsModernPopups => Environment.OSVersion.Version.Build >= 22000;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegGetValueW(
        IntPtr hkey,
        string lpSubKey,
        string lpValue,
        uint dwFlags,
        out uint pdwType,
        out uint pvData,
        ref uint pcbData);

    [DllImport("uxtheme.dll", ExactSpelling = true, EntryPoint = "#104")]
    private static extern bool ShouldSystemUseDarkModeNative();

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmIsCompositionEnabled(out bool enabled);

    /// <summary>
    /// Blocks until DWM has completed the desktop's next composition pass, which is the wait the
    /// frame clock is built on. Zero when it waited; non-zero when DWM refused.
    /// </summary>
    [DllImport("dwmapi.dll")]
    internal static extern int DwmFlush();

    // Message box: the flags, the ids it returns, and the one call.
    internal const uint MbOk = 0x00000000;
    internal const uint MbOkCancel = 0x00000001;
    internal const uint MbAbortRetryIgnore = 0x00000002;
    internal const uint MbYesNoCancel = 0x00000003;
    internal const uint MbYesNo = 0x00000004;
    internal const uint MbRetryCancel = 0x00000005;
    internal const uint MbIconError = 0x00000010;
    internal const uint MbIconQuestion = 0x00000020;
    internal const uint MbIconWarning = 0x00000030;
    internal const uint MbIconInformation = 0x00000040;
    internal const uint MbDefButton1 = 0x00000000;
    internal const uint MbDefButton2 = 0x00000100;
    internal const uint MbDefButton3 = 0x00000200;
    internal const uint MbTopMost = 0x00040000;

    internal const int IdOk = 1;
    internal const int IdCancel = 2;
    internal const int IdAbort = 3;
    internal const int IdRetry = 4;
    internal const int IdIgnore = 5;
    internal const int IdYes = 6;
    internal const int IdNo = 7;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern int MessageBoxW(IntPtr hwnd, string text, string caption, uint type);

    // The font dialog. ChooseFontW is the old common dialog, not the shell's IFileDialog family,
    // because no modern replacement exists: it is modal on its own loop and needs no apartment.
    internal const uint CfScreenFonts = 0x00000001;
    internal const uint CfInittLogFontStruct = 0x00000040;
    internal const uint CfLimitSize = 0x00002000;
    internal const uint CfForceFontExist = 0x00010000;
    internal const uint CfScalableOnly = 0x00020000;
    internal const uint CfNoVertFonts = 0x01000000;

    /// <summary>
    /// <c>LOGFONTW</c>, the font description <c>ChooseFontW</c> edits. Only the fields the dialog
    /// reads and writes are named; the rest keep the native layout.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct LOGFONTW
    {
        public int lfHeight;
        public int lfWidth;
        public int lfEscapement;
        public int lfOrientation;
        public int lfWeight;
        public byte lfItalic;
        public byte lfUnderline;
        public byte lfStrikeOut;
        public byte lfCharSet;
        public byte lfOutPrecision;
        public byte lfClipPrecision;
        public byte lfQuality;
        public byte lfPitchAndFamily;

        /// <summary><c>WCHAR lfFaceName[LF_FACESIZE]</c>, stored in place so the struct stays blittable.</summary>
        public fixed char lfFaceName[32];
    }

    /// <summary><c>CHOOSEFONT</c>; the names and the two alignment words follow the native header.</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct CHOOSEFONT
    {
        public int lStructSize;
        public IntPtr hwndOwner;
        public IntPtr hDC;
        public IntPtr lpLogFont;
        public int iPointSize;
        public uint Flags;
        public int rgbColors;
        public IntPtr lCustData;
        public IntPtr lpfnHook;
        public IntPtr lpTemplateName;
        public IntPtr hInstance;
        public IntPtr lpszStyle;
        public ushort nFontType;
        public ushort reservedAlignment;
        public int nSizeMin;
        public int nSizeMax;
    }

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern bool ChooseFontW(ref CHOOSEFONT chooseFont);

    // Shell execution, used to hand a URI to whatever handler owns its scheme.
    internal const int SwShowNormal = 1;

    /// <summary>ShellExecuteW reports success as any value above this; below it is an error code.</summary>
    internal const int ShellExecuteSuccess = 32;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern IntPtr ShellExecuteW(
        IntPtr hwnd,
        string? operation,
        string file,
        string? parameters,
        string? directory,
        int showCommand);

    // COM activation for the file dialogs.
    internal const uint ClsCtxInprocServer = 0x00000001;
    internal const int ErrorCancelled = unchecked((int)0x800704C7);

    // Apartment initialization. The shell's file dialogs are in-proc COM objects that only work on
    // a single-threaded apartment.
    internal const uint CoInitApartmentThreaded = 0x00000002;
    internal const int SOk = 0;
    internal const int SFalse = 1;
    internal const int ENoInterface = unchecked((int)0x80004002);
    internal const int EPointer = unchecked((int)0x80004003);
    internal const int EInvalidArgument = unchecked((int)0x80070057);

    [DllImport("ole32.dll", ExactSpelling = true)]
    internal static extern int CoInitializeEx(IntPtr reserved, uint flags);

    [DllImport("ole32.dll", ExactSpelling = true)]
    internal static extern void CoUninitialize();

    [DllImport("ole32.dll", ExactSpelling = true)]
    internal static extern int CoCreateInstance(
        in Guid classId,
        IntPtr outer,
        uint context,
        in Guid interfaceId,
        out IntPtr instance);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern int SHCreateItemFromParsingName(
        string path,
        IntPtr bindContext,
        in Guid interfaceId,
        out IntPtr item);
}
