using System.IO;
using System.Text;
using System.Text.Json;
using OwTranslator.App.Runtime;
using OwTranslator.Core.Models;
using OwTranslator.Core.Storage;
using OwTranslator.Core.Translation;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class QuickCalloutStoreTests
{
    [Fact]
    public void ExportAndImportRoundTripsBundleAndPlainArrayAndHandlesUtf8Bom()
    {
        var dir = Directory.CreateTempSubdirectory("ow-callouts-");
        try
        {
            string bundlePath = Path.Combine(dir.FullName, "bundle.json");
            string[] phrases = ["集火安娜", "等大招", "注意后面"];
            Assert.Equal(3, QuickCalloutStore.Export(bundlePath, phrases));
            Assert.Equal(phrases, QuickCalloutStore.Import(bundlePath));

            string arrayPath = Path.Combine(dir.FullName, "array.json");
            byte[] withBom = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("""["  集火后排  ", "打得好"]""")];
            File.WriteAllBytes(arrayPath, withBom);
            Assert.Equal<string>(["集火后排", "打得好"], QuickCalloutStore.Import(arrayPath));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ImportRejectsOversizedDuplicatesUnknownFieldsControlCharsAndTooManyItems()
    {
        var dir = Directory.CreateTempSubdirectory("ow-callouts-bad-");
        try
        {
            string Write(string name, string content)
            {
                string path = Path.Combine(dir.FullName, name);
                File.WriteAllText(path, content, Encoding.UTF8);
                return path;
            }

            // Duplicate
            Assert.Throws<ArgumentException>(() => QuickCalloutStore.Import(Write("dup.json", """["集火", "集火"]""")));
            // Too long (>48 chars)
            Assert.Throws<ArgumentException>(() => QuickCalloutStore.Import(Write("long.json", $"[\"{new string('a', 49)}\"]")));
            // Control char
            Assert.Throws<ArgumentException>(() => QuickCalloutStore.Import(Write("ctrl.json", """["line1\nline2"]""")));
            // Too many (>12)
            string thirteen = JsonSerializer.Serialize(Enumerable.Range(1, 13).Select(i => $"phrase {i}").ToArray());
            Assert.Throws<ArgumentException>(() => QuickCalloutStore.Import(Write("many.json", thirteen)));
            // Wrong version
            Assert.Throws<JsonException>(() => QuickCalloutStore.Import(Write("ver.json", """{"Version":2,"QuickCallouts":["a"]}""")));
            // Unknown field
            Assert.Throws<JsonException>(() => QuickCalloutStore.Import(Write("extra.json", """{"Version":1,"QuickCallouts":["a"],"Extra":true}""")));
            // Oversized file (>64 KiB)
            string bigPath = Path.Combine(dir.FullName, "big.json");
            File.WriteAllBytes(bigPath, new byte[QuickCalloutStore.MaxImportBytes + 1]);
            Assert.Throws<InvalidDataException>(() => QuickCalloutStore.Import(bigPath));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ExportRejectsManagedPathsAndHostImportRestorePreservesConfig()
    {
        var dir = Directory.CreateTempSubdirectory("ow-callouts-host-");
        try
        {
            string configPath = Path.Combine(dir.FullName, "config.json");
            string glossaryPath = Path.Combine(dir.FullName, "glossary.json");
            string exportPath = Path.Combine(dir.FullName, "team-callouts.json");

            using var host = new AppRuntimeHost(configPath, glossaryPath);
            host.UpdateConfig(host.Config with { FontSizeDip = 20 });

            // Export cannot overwrite managed config or glossary files.
            Assert.ThrowsAny<ArgumentException>(() => host.ExportQuickCallouts(configPath));
            Assert.ThrowsAny<ArgumentException>(() => host.ExportQuickCallouts(glossaryPath));

            Assert.Equal(AppConfig.DefaultQuickCallouts.Length, host.ExportQuickCallouts(exportPath));

            string customPath = Path.Combine(dir.FullName, "custom.json");
            File.WriteAllText(customPath, """{"Version":1,"QuickCallouts":["保安娜","一起进点"]}""", Encoding.UTF8);

            var imported = host.ImportQuickCallouts(customPath);
            Assert.Equal<string>(["保安娜", "一起进点"], imported);
            Assert.Equal<string>(["保安娜", "一起进点"], host.Config.QuickCallouts);
            Assert.Equal(20, host.Config.FontSizeDip);

            host.RestoreDefaultQuickCallouts();
            Assert.Equal<string>(AppConfig.DefaultQuickCallouts, host.Config.QuickCallouts);
            Assert.Equal(20, host.Config.FontSizeDip);
        }
        finally { dir.Delete(true); }
    }
}
