using System.Runtime.InteropServices;

namespace OwTranslator.App.Runtime;

internal static class ProcessResourceProbe
{
    private const uint GrGdiObjects = 0;
    private const uint GrUserObjects = 1;

    internal static (int WorkingSetMiB, int GdiHandles, int UserHandles) ReadCurrent()
    {
        nint process = GetCurrentProcess();
        int workingSetMiB = (int)Math.Clamp(Environment.WorkingSet / (1024L * 1024L), 0, int.MaxValue);
        int gdi = (int)Math.Min(int.MaxValue, GetGuiResources(process, GrGdiObjects));
        int user = (int)Math.Min(int.MaxValue, GetGuiResources(process, GrUserObjects));
        return (workingSetMiB, gdi, user);
    }

    [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
    [DllImport("user32.dll")] private static extern uint GetGuiResources(nint hProcess, uint uiFlags);
}
