using System.Runtime.InteropServices;
using System.Text;
using Hermes.Application;

namespace Hermes.Cli;

internal sealed partial class TerminalClipboard
{
    // Delayed-rendering clipboard owners can stop responding. Keep at most one native operation live.
    private static readonly SemaphoreSlim NativeGate = new(1, 1);

    private static async Task<byte[]?> NativeAsync(string? text, CancellationToken token)
    {
        if (!NativeGate.Wait(0, token)) throw new InvalidOperationException();
        var operation = Task.Run(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                return OperatingSystem.IsWindows() ? Windows.Exchange(text, token) : Mac.Exchange(text, token);
            }
            finally { NativeGate.Release(); }
        }, CancellationToken.None);
        return await operation.WaitAsync(token).ConfigureAwait(false);
    }

    private static class Windows
    {
        internal static byte[]? Exchange(string? text, CancellationToken token)
        {
            if (GetSystemMetrics(0x1000) != 0) throw new InvalidOperationException(); // SM_REMOTESESSION
            // A real owner is required when EmptyClipboard transfers ownership to this thread.
            nint owner = CreateWindowExW(0, "STATIC", "", 0, 0, 0, 0, 0, -3, 0, 0, 0);
            if (owner == 0) throw new InvalidOperationException();
            try
            {
                if (!OpenClipboard(owner)) throw new InvalidOperationException();
                try
                {
                    if (text == null) return ReadPng(token);
                    WriteText(text, token);
                    return null;
                }
                finally { CloseClipboard(); }
            }
            finally { DestroyWindow(owner); }
        }

        private static byte[] ReadPng(CancellationToken token)
        {
            uint format = RegisterClipboardFormatW("PNG");
            nint data = format == 0 ? 0 : GetClipboardData(format);
            if (data == 0) throw new InvalidDataException();
            token.ThrowIfCancellationRequested();
            nuint length = GlobalSize(data);
            if (length is 0 or > Attachments.MaxFileBytes) throw new InvalidDataException();
            nint bytes = GlobalLock(data);
            if (bytes == 0) throw new InvalidDataException();
            try
            {
                byte[] result = new byte[(int)length];
                Marshal.Copy(bytes, result, 0, result.Length);
                return result;
            }
            finally { GlobalUnlock(data); }
        }

        private static void WriteText(string text, CancellationToken token)
        {
            byte[] unicode = Encoding.Unicode.GetBytes(text);
            nint data = GlobalAlloc(0x42, (nuint)(unicode.Length + 2)); // movable, zero-terminated
            if (data == 0) throw new InvalidOperationException();
            try
            {
                nint bytes = GlobalLock(data);
                if (bytes == 0) throw new InvalidOperationException();
                try { Marshal.Copy(unicode, 0, bytes, unicode.Length); }
                finally { GlobalUnlock(data); }
                token.ThrowIfCancellationRequested();
                if (!EmptyClipboard() || SetClipboardData(13, data) == 0) throw new InvalidOperationException();
                data = 0; // the clipboard owns CF_UNICODETEXT
            }
            finally { if (data != 0) GlobalFree(data); }
        }

        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern nint CreateWindowExW(uint extended, string name, string title, uint style, int x, int y,
            int width, int height, nint parent, nint menu, nint instance, nint param);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
        [DllImport("user32.dll")] private static extern bool OpenClipboard(nint owner);
        [DllImport("user32.dll")] private static extern bool CloseClipboard();
        [DllImport("user32.dll")] private static extern bool EmptyClipboard();
        [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern uint RegisterClipboardFormatW(string name);
        [DllImport("user32.dll")] private static extern nint GetClipboardData(uint format);
        [DllImport("user32.dll")] private static extern nint SetClipboardData(uint format, nint data);
        [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint flags, nuint bytes);
        [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint data);
        [DllImport("kernel32.dll")] private static extern nuint GlobalSize(nint data);
        [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint data);
        [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint data);
    }

    private static class Mac
    {
        private const string Lib = "/usr/lib/libobjc.A.dylib";
        private static readonly nint AppKit = NativeLibrary.Load("/System/Library/Frameworks/AppKit.framework/AppKit");

        internal static byte[]? Exchange(string? text, CancellationToken token)
        {
            if (AppKit == 0) throw new InvalidOperationException();
            nint pool = objc_autoreleasePoolPush();
            try
            {
                nint clipboard = Send(objc_getClass("NSPasteboard"), Sel("generalPasteboard"));
                if (clipboard == 0) throw new InvalidOperationException();
                if (text != null)
                {
                    nint value = String(text), type = String("public.utf8-plain-text");
                    token.ThrowIfCancellationRequested();
                    Send(clipboard, Sel("clearContents"));
                    if (!Set(clipboard, Sel("setString:forType:"), value, type)) throw new InvalidOperationException();
                    return null;
                }
                nint data = Get(clipboard, Sel("dataForType:"), String("public.png"));
                token.ThrowIfCancellationRequested();
                nint length = Send(data, Sel("length"));
                if (length is <= 0 or > Attachments.MaxFileBytes) throw new InvalidDataException();
                nint bytes = Send(data, Sel("bytes"));
                if (bytes == 0) throw new InvalidDataException();
                byte[] result = new byte[(int)length];
                Marshal.Copy(bytes, result, 0, result.Length);
                return result;
            }
            finally { objc_autoreleasePoolPop(pool); }
        }

        private static nint String(string value)
        {
            nint result = ToString(objc_getClass("NSString"), Sel("stringWithUTF8String:"), value);
            return result == 0 ? throw new InvalidOperationException() : result;
        }

        [DllImport(Lib)] private static extern nint objc_autoreleasePoolPush();
        [DllImport(Lib)] private static extern void objc_autoreleasePoolPop(nint pool);
        [DllImport(Lib)] private static extern nint objc_getClass(string name);
        [DllImport(Lib, EntryPoint = "sel_registerName")] private static extern nint Sel(string name);
        [DllImport(Lib, EntryPoint = "objc_msgSend")] private static extern nint Send(nint obj, nint selector);
        [DllImport(Lib, EntryPoint = "objc_msgSend")] private static extern nint Get(nint obj, nint selector, nint type);
        [DllImport(Lib, EntryPoint = "objc_msgSend")]
        private static extern nint ToString(nint obj, nint selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
        [DllImport(Lib, EntryPoint = "objc_msgSend")]
        [return: MarshalAs(UnmanagedType.I1)]
        private static extern bool Set(nint obj, nint selector, nint value, nint type);
    }
}
