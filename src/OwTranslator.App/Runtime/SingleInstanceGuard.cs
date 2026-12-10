using System.Security.Principal;

namespace OwTranslator.App.Runtime;

/// <summary>Retains a named kernel object for the lifetime of the GUI instance in this logon session.</summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private readonly Mutex? handle;
    public bool IsFirstInstance { get; }

    public SingleInstanceGuard(string? name = null)
    {
        if (name == null)
        {
            using var identity = WindowsIdentity.GetCurrent();
            name = @"Local\OWTranslator.Gui." + identity.User!.Value;
        }
        var mutex = new Mutex(false, name, out bool createdNew);
        IsFirstInstance = createdNew;
        if (createdNew) handle = mutex;
        else mutex.Dispose();
    }

    public void Dispose() => handle?.Dispose();
}
