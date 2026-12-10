using System.Runtime.InteropServices;
using System.Text;

namespace OwTranslator.App.Reply;

public enum ClipboardWriteResult { Success, Busy, Failed }

/// <summary>Attempts one write. The controller schedules up to three short lock-contention retries.</summary>
public interface IReplyClipboard
{
    ClipboardWriteResult TrySetText(nint owner, string text);
}

public sealed class Win32ReplyClipboard : IReplyClipboard
{
    public ClipboardWriteResult TrySetText(nint owner, string text)
    {
        if (owner == 0 || text.Contains('\0')) return ClipboardWriteResult.Failed;
        byte[] bytes = Encoding.Unicode.GetBytes(text + '\0');
        nint memory = GlobalAlloc(0x0002 /* GMEM_MOVEABLE */, (nuint)bytes.Length);
        if (memory == 0) return ClipboardWriteResult.Failed;
        try
        {
            nint pointer = GlobalLock(memory);
            if (pointer == 0) return ClipboardWriteResult.Failed;
            try { Marshal.Copy(bytes, 0, pointer, bytes.Length); }
            finally { GlobalUnlock(memory); }
            if (!OpenClipboard(owner)) return ClipboardWriteResult.Busy;
            try
            {
                if (!EmptyClipboard() || SetClipboardData(13 /* CF_UNICODETEXT */, memory) == 0)
                    return ClipboardWriteResult.Failed;
                memory = 0; // On success the system owns the allocation.
                return ClipboardWriteResult.Success;
            }
            finally { CloseClipboard(); }
        }
        finally { if (memory != 0) GlobalFree(memory); }
    }

    [DllImport("user32.dll")] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern nint SetClipboardData(uint format, nint memory);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint memory);
    [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint memory);
}
