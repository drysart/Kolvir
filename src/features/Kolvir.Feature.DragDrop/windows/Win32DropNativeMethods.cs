using System.Runtime.InteropServices;

namespace Kolvir.Feature.DragDrop;

/// <summary>
/// The native side of the Windows half of this feature: the OLE entry points that hand the shell a
/// drop target, and the clipboard formats a drag carries.
/// </summary>
/// <remarks>
/// These live here rather than in the backend's own <c>NativeMethods</c> so that a backend an
/// application never opts in to contains no trace of drag and drop: no import, no constant, no
/// struct. Nothing in this class is reachable unless something retained names it, and the only
/// thing that does is <see cref="Win32DropTarget"/>.
/// </remarks>
internal static class Win32DropNativeMethods
{
    /// <summary><c>CF_TEXT</c>: an ANSI text rendering.</summary>
    internal const uint CfText = 1;

    /// <summary><c>CF_DIB</c>: a device-independent bitmap.</summary>
    internal const uint CfDib = 8;

    /// <summary><c>CF_UNICODETEXT</c>: the format a drag of text is offered as.</summary>
    internal const uint CfUnicodeText = 13;

    /// <summary><c>CF_HDROP</c>: the format a drag of files is offered as.</summary>
    internal const uint CfHDrop = 15;

    /// <summary><c>CF_DIBV5</c>: a version 5 device-independent bitmap.</summary>
    internal const uint CfDibV5 = 17;

    /// <summary><c>DATADIR_GET</c>: the direction passed to <c>EnumFormatEtc</c>.</summary>
    internal const uint DatadirGet = 1;

    /// <summary><c>TYMED_HGLOBAL</c>: the transfer medium is global memory.</summary>
    internal const uint TymedHGlobal = 1;

    /// <summary><c>TYMED_ISTREAM</c>: the transfer medium is an <c>IStream</c>.</summary>
    internal const uint TymedIStream = 4;

    /// <summary><c>DROPEFFECT_NONE</c>: the target will not take the drop.</summary>
    internal const uint DropEffectNone = 0x00000000;

    /// <summary><c>DROPEFFECT_COPY</c>.</summary>
    internal const uint DropEffectCopy = 1;

    /// <summary><c>DROPEFFECT_MOVE</c>.</summary>
    internal const uint DropEffectMove = 2;

    /// <summary><c>DROPEFFECT_LINK</c>.</summary>
    internal const uint DropEffectLink = 4;

    // The MK_* bits IDropTarget receives in its key state argument.
    internal const uint MkShift = 0x0004;
    internal const uint MkControl = 0x0008;
    internal const uint MkAlt = 0x0020;
    internal const uint MkLButton = 0x0001;
    internal const uint MkRButton = 0x0002;
    internal const uint MkMButton = 0x0010;

    // The HRESULTs the IDropTarget / IDataObject / IDropSource entry points return.
    internal const int SOk = 0;
    internal const int ENoInterface = unchecked((int)0x80004002);
    internal const int EPointer = unchecked((int)0x80004003);
    internal const int EInvalidArgument = unchecked((int)0x80070057);
    internal const int ENotImpl = unchecked((int)0x80004001);
    internal const int EFail = unchecked((int)0x80004005);
    internal const int SDrop = 0x00040100;
    internal const int SCancel = 0x00040101;
    internal const int SUseDefaultCursors = 0x00040102;
    internal const int DvEFormatEtc = unchecked((int)0x80040064);
    internal const int DvETymed = unchecked((int)0x80040069);
    internal const int DvEAspect = unchecked((int)0x8004006B);
    internal const int OleEAdviseNotSupported = unchecked((int)0x80040003);

    internal const uint GmemMoveable = 0x0002;
    internal const uint GmemZeroInit = 0x0040;

    /// <summary><c>POINT</c>: a location in screen pixels, as the OLE entry points receive it.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct POINT
    {
        public int X;
        public int Y;
    }

    /// <summary>
    /// <c>STGMEDIUM</c>: the transfer medium <c>IDataObject.GetData</c> returns. The middle field
    /// is a union; for the global-memory medium this feature asks for it holds an <c>HGLOBAL</c>.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct STGMEDIUM
    {
        public uint Tymed;
        public IntPtr Handle;
        public IntPtr UnknownForRelease;
    }

    // RegisterDragDrop hands the shell a COM object it calls into for the rest of the drag, and
    // needs the thread to be in a single-threaded apartment that OLE has set up, which no other
    // part of the library asks for.
    [DllImport("ole32.dll", ExactSpelling = true)]
    internal static extern int OleInitialize(IntPtr reserved);

    [DllImport("ole32.dll", ExactSpelling = true)]
    internal static extern int RegisterDragDrop(IntPtr hwnd, IntPtr dropTarget);

    [DllImport("ole32.dll", ExactSpelling = true)]
    internal static extern int RevokeDragDrop(IntPtr hwnd);

    [DllImport("ole32.dll", ExactSpelling = true)]
    internal static extern void ReleaseStgMedium(ref STGMEDIUM medium);

    [DllImport("ole32.dll", ExactSpelling = true)]
    internal static extern int DoDragDrop(
        IntPtr dataObject,
        IntPtr dropSource,
        uint allowedEffects,
        out uint effect);

    [DllImport("ole32.dll", ExactSpelling = true)]
    internal static extern int CreateStreamOnHGlobal(
        IntPtr hGlobal,
        [MarshalAs(UnmanagedType.Bool)] bool deleteOnRelease,
        out IntPtr stream);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    internal static extern IntPtr GlobalAlloc(uint flags, nuint bytes);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    internal static extern IntPtr GlobalFree(IntPtr memory);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern uint DragQueryFileW(IntPtr hDrop, uint index, [Out] char[]? fileName, uint cch);

    // Pins the block a text drag was handed over in while it is read out of the medium.
    [DllImport("kernel32.dll", ExactSpelling = true)]
    internal static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    internal static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    internal static extern nuint GlobalSize(IntPtr hMem);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern uint RegisterClipboardFormatW(
        [MarshalAs(UnmanagedType.LPWStr)] string lpszFormat);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern int GetClipboardFormatNameW(
        uint format,
        [Out] char[] lpszFormatName,
        int cchMaxCount);
}
