using System.Runtime.InteropServices;

namespace OwTranslator.App.Reply;

public interface IForegroundWindowService
{
    nint GetForegroundWindow();
    bool TrySetForegroundWindow(nint handle);
}

public sealed class Win32ForegroundWindowService : IForegroundWindowService
{
    public nint GetForegroundWindow() => ReadForeground();
    public bool TrySetForegroundWindow(nint handle) => handle != 0 && IsWindow(handle) && SetForegroundWindow(handle);

    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")]
    private static extern nint ReadForeground();
    [DllImport("user32.dll")] private static extern bool IsWindow(nint handle);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint handle);
}
