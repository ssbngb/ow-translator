using OwTranslator.Core.Models;
using OwTranslator.Core.Translation;
using Xunit;
using static OwTranslator.Core.Models.DetectedLanguage;

namespace OwTranslator.Core.Tests;

public sealed class GlossaryTests
{
    [Theory]
    [InlineData(" tank　DIFF ", English, Japanese, "タンク差")]
    [InlineData("탱차이", Korean, Chinese, "坦克差距")]
    [InlineData("タンク差", Japanese, English, "tank diff")]
    [InlineData("补师差距", Chinese, Korean, "힐차이")]
    [InlineData("ヒール", Japanese, Chinese, "治疗")]
    public void BuiltInPhrasesTranslateAcrossAllFourLanguages(string text, DetectedLanguage source,
        DetectedLanguage target, string expected)
    {
        var terms = new GlossaryStore().Snapshot;
        Assert.True(terms.TryTranslate(text, source, target, out var translated));
        Assert.Equal(expected, translated);
    }

    [Fact]
    public void ProtectionUsesWholeLatinTokensLongestPhraseAndOneToOneValidation()
    {
        var terms = new GlossaryStore().Snapshot;
        var phrase = terms.Protect("tank diff and anti, anticipate nano", English, Chinese);
        Assert.Equal("⟪OW0⟫ and ⟪OW1⟫, anticipate ⟪OW2⟫", phrase.Text);
        Assert.True(phrase.TryRestore("⟪OW2⟫ / ⟪OW1⟫ / ⟪OW0⟫", out var translation));
        Assert.Contains("坦克差距", translation);
        foreach (var broken in new[] { "", "OW0 and ⟪OW1⟫, ⟪OW2⟫", "⟪OW0⟫ ⟪OW0⟫ ⟪OW1⟫ ⟪OW2⟫",
            "⟪OW0⟫ ⟪OW1⟫ ⟪OW2⟫ ⟪OW3⟫", "⟪OW0⟫ ⟪OW1⟫ ⟪OW02⟫" })
            Assert.False(phrase.TryRestore(broken, out _));
    }

    [Fact]
    public void LiteralMarkerInInputSurvivesARoundTrip()
    {
        var text = new GlossaryStore().Snapshot.Protect("nano ⟪OW0⟫", English, Chinese);
        Assert.True(text.TryRestore(text.Text, out var restored));
        Assert.EndsWith(" ⟪OW0⟫", restored);
    }

    [Fact]
    public void EditsPublishNewVersionAndPreserveOldSnapshot()
    {
        var store = new GlossaryStore();
        var first = store.Snapshot;
        store.Upsert(new("nano", "激素", English, Chinese));
        Assert.NotEqual(first.GlossaryVersionHash, store.Snapshot.GlossaryVersionHash);
        Assert.True(store.Snapshot.TryTranslate("nano", English, Chinese, out var edited));
        Assert.Equal("激素", edited);
        Assert.True(first.TryTranslate("nano", English, Chinese, out var original));
        Assert.NotEqual(original, edited);
        Assert.True(store.Remove("nano", English, Chinese));
        Assert.False(store.Snapshot.TryTranslate("nano", English, Chinese, out _));
    }

    [Fact]
    public void PersistedEditsAndDeletesSurviveRestartWithTheSameHash()
    {
        string folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string path = Path.Combine(folder, "glossary.json");
            var store = new GlossaryStore(path);
            store.Upsert(new("team code", "集合暗号", English, Chinese));
            Assert.True(store.Remove("shatter", English, Japanese));
            var reloaded = new GlossaryStore(path).Snapshot;
            Assert.Equal(store.Snapshot.GlossaryVersionHash, reloaded.GlossaryVersionHash);
            Assert.True(reloaded.TryTranslate("team code", English, Chinese, out var translation));
            Assert.Equal("集合暗号", translation);
            Assert.False(reloaded.TryTranslate("shatter", English, Japanese, out _));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void LruReadRefreshesRecencyAndReplacementKeepsOneEntry()
    {
        var cache = new LruCache<int,string>(2);
        cache.Set(1,"a");
        cache.Set(2,"b");
        Assert.True(cache.TryGet(1, out _));
        cache.Set(3,"c");
        cache.Set(1,"A");
        Assert.False(cache.TryGet(2, out _));
        Assert.True(cache.TryGet(1, out var value));
        Assert.Equal("A", value);
    }
}
