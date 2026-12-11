using System.Reflection;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class ScaffoldSmokeTests
{
    [Fact]
    public void StartupCommandQuotesThePortablePathAndOptionallyRequestsTrayStartup()
    {
        const string path = @"C:\Applications\OW Translator\OwTranslator.App.exe";
        Assert.Equal($"\"{path}\"", OwTranslator.App.Runtime.StartupRegistration.Command(path, false));
        Assert.Equal($"\"{path}\" --minimized", OwTranslator.App.Runtime.StartupRegistration.Command(path, true));
        Assert.Throws<ArgumentException>(() => OwTranslator.App.Runtime.StartupRegistration.Command(new string('x', 260), false));
    }

    [Fact]
    public void StartupRegistrationCanRemoveAndRestoreTheCurrentUserValue()
    {
        var root = Microsoft.Win32.Registry.CurrentUser;
        string fixture = @"Software\OWTranslator.Tests." + Guid.NewGuid().ToString("N");
        try
        {
            string command = OwTranslator.App.Runtime.StartupRegistration.Command(@"C:\Portable\OwTranslator.App.exe", true);
            var undoAdd = OwTranslator.App.Runtime.StartupRegistration.Apply(root, fixture, command);
            using var key = root.OpenSubKey(fixture)!;
            Assert.Equal(command, key.GetValue("OWTranslator"));
            var undoDelete = OwTranslator.App.Runtime.StartupRegistration.Apply(root, fixture, null);
            Assert.Null(key.GetValue("OWTranslator"));
            undoDelete();
            Assert.Equal(command, key.GetValue("OWTranslator"));
            undoAdd();
            Assert.Null(key.GetValue("OWTranslator"));
        }
        finally { root.DeleteSubKeyTree(fixture, throwOnMissingSubKey: false); }
    }
    [Fact]
    public void StartupReconcilesInterruptedConfigureAndDoesNotUndoAnExternalChange()
    {
        var root = Microsoft.Win32.Registry.CurrentUser;
        string fixture = @"Software\OWTranslator.Tests." + Guid.NewGuid().ToString("N");
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var store = new OwTranslator.Core.Storage.ConfigStore(Path.Combine(folder.FullName, "settings.test.json"));
            store.Save(new() { HasAcceptedPrivacyNotice = true });
            const string currentPath = @"C:\Portable Current\OwTranslator.App.exe";
            const string external = "\"C:\\External\\OwTranslator.App.exe\"";
            Action Apply(bool enable, bool minimize) => OwTranslator.App.Runtime.StartupRegistration.Apply(root, fixture,
                enable ? OwTranslator.App.Runtime.StartupRegistration.Command(currentPath, minimize) : null);

            _ = Apply(true, false); // Simulate a crash after Run write and before preference commit.
            using var key = root.OpenSubKey(fixture, writable: true)!;
            Assert.NotNull(key.GetValue("OWTranslator"));
            OwTranslator.App.Runtime.StartupRegistration.Reconcile(store.Load() with { HasAcceptedPrivacyNotice = false }, Apply);
            Assert.NotNull(key.GetValue("OWTranslator"));
            OwTranslator.App.Runtime.StartupRegistration.Reconcile(store.Load(), Apply);
            Assert.Null(key.GetValue("OWTranslator"));

            store.Save(store.Load() with { LaunchAtStartup = true, StartMinimizedToTray = true });
            OwTranslator.App.Runtime.StartupRegistration.Reconcile(store.Load(), Apply);
            Assert.Equal($"\"{currentPath}\" --minimized", key.GetValue("OWTranslator"));
            var rollback = Apply(false, false);
            key.SetValue("OWTranslator", external);
            rollback();
            Assert.Equal(external, key.GetValue("OWTranslator"));
            rollback = Apply(true, false);
            key.SetValue("OWTranslator", external);
            rollback();
            Assert.Equal(external, key.GetValue("OWTranslator"));
        }
        finally
        {
            root.DeleteSubKeyTree(fixture, throwOnMissingSubKey: false);
            folder.Delete(true);
        }
    }

    [Fact]
    public void CoreAndOcrAssembliesCanBeLoaded()
    {
        foreach (string name in new[] { "OwTranslator.Core", "OwTranslator.Ocr" })
        {
            var assembly = Assembly.Load(name);
            Assert.Equal(name, assembly.GetName().Name);
        }
    }
}
