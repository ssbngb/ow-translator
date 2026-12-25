using OwTranslator.Core.Models;
using OwTranslator.Core.Translation;
using Xunit;
using static OwTranslator.Core.Models.DetectedLanguage;

namespace OwTranslator.Core.Tests;

public sealed class GlossaryTests
{
    [Theory]
    [InlineData("화이팅", "加油")]
    [InlineData("피1", "一丝血")]
    [InlineData("야타 원힐", "禅雅塔单奶")]
    [InlineData("잘버텄다", "守得漂亮")]
    public void KoreanCalloutsUseGameMeanings(string body, string expected)
    {
        Assert.True(new GlossaryStore().Snapshot.TryTranslate(body, Korean, Chinese, out var translation));
        Assert.Equal(expected, translation);
    }

    [Theory]
    [InlineData("""[{"Source":"x","Translation":"y","SourceLang":0,"TargetLang":1}]""")]
    [InlineData("""[{"Source":"x","Translation":" ","SourceLang":2,"TargetLang":1}]""")]
    [InlineData("""[{"Source":"x","Translation":"译","SourceLang":2,"TargetLang":1},{"Source":"Ｘ","Translation":"另","SourceLang":2,"TargetLang":1}]""")]
    [InlineData("""[{"Source":"x","Source":"z","Translation":"译","SourceLang":2,"TargetLang":1}]""")]
    [InlineData("""[{"Source":"x","Translation":"译","SourceLang":2,"TargetLang":1,"Unexpected":true}]""")]
    public void ImportRejectsMalformedOrDuplicateEntriesWithoutChangingMemoryOrDisk(string contents)
    {
        using var fixture = new GlossaryIoFixture();
        var store = fixture.Store;
        store.Upsert(new("track opponents", "盯住对手", DetectedLanguage.English, DetectedLanguage.Chinese));
        var snapshot = store.Snapshot;
        byte[] previous = File.ReadAllBytes(fixture.LivePath);
        File.WriteAllText(fixture.ExternalPath, contents);
        var error = Record.Exception(() => store.Import(fixture.ExternalPath));
        Assert.True(error is ArgumentException or System.Text.Json.JsonException);
        Assert.Same(snapshot, store.Snapshot);
        Assert.Equal(previous, File.ReadAllBytes(fixture.LivePath));
    }

    [Fact]
    public void GlossaryImportAndExportMergeAtomicallyAndRestoreSingleAndAllDefaults()
    {
        using var fixture = new GlossaryIoFixture();
        var store = fixture.Store;
        var english = DetectedLanguage.English;
        var chinese = DetectedLanguage.Chinese;
        int baseline = store.Snapshot.Entries.Count;
        Assert.True(store.Snapshot.TryTranslate("gg", english, chinese, out var original));
        File.WriteAllText(fixture.ExternalPath, """
            [{"Source":" gg ","Translation":"胜负已定","SourceLang":2,"TargetLang":1},
             {"Source":"watch their dive","Translation":"注意对面突进","SourceLang":2,"TargetLang":1,"ProtectInline":true}]
            """);
        Assert.Equal(2, store.Import(fixture.ExternalPath));
        Assert.Equal(baseline + 1, store.Snapshot.Entries.Count);
        Assert.True(new GlossaryStore(fixture.LivePath).Snapshot.TryTranslate("gg", english, chinese, out var overridden));
        Assert.Equal("胜负已定", overridden);
        Assert.Equal(2, store.Export(fixture.ExternalPath, changesOnly: true));
        Assert.Equal(2, new GlossaryStore().Import(fixture.ExternalPath));
        Assert.Equal(baseline + 1, store.Export(fixture.ExternalPath, changesOnly: false));
        Assert.Equal(baseline + 1, new GlossaryStore().Import(fixture.ExternalPath));
        Assert.True(store.RestoreDefaultEntry("gg", english, chinese));
        Assert.False(store.RestoreDefaultEntry("watch their dive", english, chinese));
        Assert.True(store.Snapshot.TryTranslate("gg", english, chinese, out var restored));
        Assert.Equal(original, restored);
        store.RestoreDefaults();
        Assert.Equal(baseline, new GlossaryStore(fixture.LivePath).Snapshot.Entries.Count);
        Assert.Equal(0, store.Export(fixture.ExternalPath, changesOnly: true));
    }

    [Fact]
    public void OversizedGlossaryAndWriteFailurePreserveTheActiveSnapshot()
    {
        using var fixture = new GlossaryIoFixture();
        fixture.Store.RestoreDefaults();
        var snapshot = fixture.Store.Snapshot;
        using (var input = File.Create(fixture.ExternalPath)) input.SetLength(GlossaryStore.MaxImportBytes + 1);
        Assert.Throws<InvalidDataException>(() => fixture.Store.Import(fixture.ExternalPath));
        File.WriteAllText(fixture.ExternalPath, """[{"Source":"gg","Translation":"替换","SourceLang":2,"TargetLang":1}]""");
        using (File.Open(fixture.LivePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.True(Record.Exception(() => fixture.Store.Import(fixture.ExternalPath)) is IOException or UnauthorizedAccessException);
        Assert.Same(snapshot, fixture.Store.Snapshot);
    }

    [Fact]
    public void DefaultCalloutsWorkOfflineInEachTargetIncludingWithLegacyEditedGlossary()
    {
        using var fixture = new GlossaryIoFixture();
        File.WriteAllText(fixture.LivePath, """[{"Source":"gg","Translation":"旧配置保留","SourceLang":2,"TargetLang":1}]""");
        var legacy = new GlossaryStore(fixture.LivePath);
        foreach (var store in new[] { fixture.Store, legacy })
        foreach (string callout in AppConfig.DefaultQuickCallouts)
        foreach (var target in new[] { DetectedLanguage.English, DetectedLanguage.Korean, DetectedLanguage.Japanese })
            Assert.True(store.Snapshot.TryTranslate(callout, DetectedLanguage.Chinese, target, out _), $"{callout} ({target})");
        Assert.True(legacy.Snapshot.TryTranslate("gg", DetectedLanguage.English, DetectedLanguage.Chinese, out var custom));
        Assert.Equal("旧配置保留", custom);
    }

    private sealed class GlossaryIoFixture : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
        public string LivePath => Path.Combine(directory.FullName, "glossary.json");
        public string ExternalPath => Path.Combine(directory.FullName, "export.json");
        public GlossaryStore Store => store ??= new(LivePath);
        private GlossaryStore? store;
        public void Dispose() => directory.Delete(recursive: true);
    }
    [Theory]
    [InlineData(" tank　DIFF ", English, Japanese, "タンク差")]
    [InlineData("탱차이", Korean, Chinese, "坦克差距")]
    [InlineData("タンク差", Japanese, English, "tank diff")]
    [InlineData("补师差距", Chinese, Korean, "힐차이")]
    [InlineData("ヒール", Japanese, Chinese, "治疗")]
    [InlineData("ㄱㄱ", Korean, Chinese, "走起")]
    [InlineData("ㅈㅅ", Korean, Chinese, "我的锅")]
    [InlineData("ㅅㄱ", Korean, Chinese, "打得好，辛苦了")]
    [InlineData("ㄴㄴ", Korean, Chinese, "没事")]
    [InlineData("정치질", Korean, Chinese, "压力队友")]
    [InlineData("한타", Korean, Chinese, "团战")]
    [InlineData("궁온", Korean, Chinese, "大招好了")]
    [InlineData("집결", Korean, Chinese, "集结号令")]
    [InlineData("アンチピック", Japanese, Chinese, "针对换人")]
    [InlineData("リグル", Japanese, Chinese, "集合")]
    [InlineData("ドンマイ", Japanese, Chinese, "没事")]
    [InlineData("パーク", Japanese, Chinese, "威能")]
    [InlineData("widow", English, Chinese, "黑百合")]
    [InlineData("mercy", English, Chinese, "天使")]
    [InlineData("wuyang", English, Chinese, "无漾")]
    [InlineData("backcap", English, Chinese, "偷车")]
    [InlineData("nanoblade", English, Chinese, "激素刀")]
    public void BuiltInPhrasesTranslateAcrossAllFourLanguages(string text, DetectedLanguage source,
        DetectedLanguage target, string expected)
    {
        var terms = new GlossaryStore().Snapshot;
        Assert.True(terms.TryTranslate(text, source, target, out var translated));
        Assert.Equal(expected, translated);
    }

    [Fact]
    public void BuiltInGlossaryPreventsFalsePositivesAndSubstringCollisions()
    {
        var terms = new GlossaryStore().Snapshot;

        Assert.Equal("we can beat them", terms.Protect("we can beat them", English, Chinese).Text);
        Assert.Equal("join my discord", terms.Protect("join my discord", English, Chinese).Text);

        var turret = terms.Protect("avoid the turret", English, Chinese);
        Assert.Matches(@"^avoid the ⟪OWX[A-F0-9]{8}_0⟫$", turret.Text);
        Assert.True(turret.TryRestore(turret.Text, out var turretRestored));
        Assert.Equal("avoid the 炮台", turretRestored);

        var reinShield = terms.Protect("라인 방벽 깨졌어", Korean, Chinese);
        Assert.True(reinShield.TryRestore(reinShield.Text, out var reinShieldRestored));
        Assert.Equal("莱因哈特 护盾 깨졌어", reinShieldRestored);

        var frontline = terms.Protect("앞라인 밀려", Korean, Chinese);
        Assert.True(frontline.TryRestore(frontline.Text, out var frontlineRestored));
        Assert.Equal("前排 밀려", frontlineRestored);

        var callout = terms.Protect("브리핑 좀", Korean, Chinese);
        Assert.True(callout.TryRestore(callout.Text, out var calloutRestored));
        Assert.Equal("报点 좀", calloutRestored);

        var blizzard = terms.Protect("ブリザード来た", Japanese, Chinese);
        Assert.True(blizzard.TryRestore(blizzard.Text, out var blizzardRestored));
        Assert.Equal("暴雪来た", blizzardRestored);

        var supportOut = terms.Protect("请保护一下辅助", Chinese, English);
        Assert.True(supportOut.TryRestore(supportOut.Text, out var supportRestored));
        Assert.Equal("请保护一下support", supportRestored);
    }

    [Fact]
    public void BuiltInGlossaryCoversAllHeroesAndHasNoMixedLookupConflicts()
    {
        var terms = new GlossaryStore().Snapshot;

        string[] heroes =
        [
            "Ana", "Anran", "Ashe", "Baptiste", "Bastion", "Brigitte", "Cassidy", "D.Mon", "Doctrine",
            "Domina", "Doomfist", "D.Va", "Echo", "Emre", "Freja", "Genji", "Hanzo", "Hazard", "Hudson",
            "Illari", "Jetpack Cat", "Junker Queen", "Junkrat", "Juno", "Kiriko", "Lifeweaver", "Lúcio",
            "Mauga", "Mei", "Mercy", "Mizuki", "Moira", "Orisa", "Pharah", "Ramattra", "Reaper",
            "Reinhardt", "Roadhog", "Shion", "Sierra", "Sigma", "Sojourn", "Soldier: 76", "Sombra",
            "Symmetra", "Torbjörn", "Tracer", "Vendetta", "Venture", "Widowmaker", "Winston",
            "Wrecking Ball", "Wuyang", "Zarya", "Zenyatta"
        ];
        foreach (string hero in heroes)
        {
            Assert.True(terms.TryTranslate(hero, English, Chinese, out _), $"Missing hero EN->ZH: {hero}");
            Assert.True(terms.TryTranslate(hero, English, Korean, out _), $"Missing hero EN->KO: {hero}");
            Assert.True(terms.TryTranslate(hero, English, Japanese, out _), $"Missing hero EN->JA: {hero}");
        }

        // Shared cross-language tokens must agree unambiguously under Mixed lookup.
        foreach (string shared in new[] { "C9", "EMP", "GG", "DPS", "AFK", "D.Va", "D.Mon" })
            Assert.True(terms.TryTranslate(shared, Mixed, Chinese, out _), $"Mixed lookup conflict: {shared}");
    }

    [Theory]
    [InlineData("캐릭터 하이라이트 스트레스 온라인 살아나 게이지", Korean, Chinese)]
    [InlineData("ヒーロー フォロー スロー メイン ハイブリッド", Japanese, Chinese)]
    [InlineData("我不明白 我没有大 更好的 闪光弹 漂亮", Chinese, English)]
    [InlineData("I need to sleep and focus. Please show mercy, don't touch.", English, Chinese)]
    public void AmbiguousAliasesAndWordFragmentsStayInTheirSentence(string text, DetectedLanguage source, DetectedLanguage target)
    {
        Assert.Equal(text, new GlossaryStore().Snapshot.Protect(text, source, target).Text);
    }

    [Theory]
    [InlineData("enemy 1hp, nanoblade now", English, "enemy ⟪OW0⟫, ⟪OW1⟫ now")]
    [InlineData("탱차이 심해", Korean, "⟪OW0⟫ 심해")]
    [InlineData("タンク差だ", Japanese, "⟪OW0⟫だ")]
    public void DistinctiveInlineTermsRemainProtected(string text, DetectedLanguage source, string expected)
    {
        var actual = new GlossaryStore().Snapshot.Protect(text, source, Chinese).Text;
        Assert.Equal(expected, System.Text.RegularExpressions.Regex.Replace(actual, @"OWX[A-F0-9]{8}_", "OW"));
    }

    [Fact]
    public void ProtectionUsesWholeLatinTokensLongestPhraseAndOneToOneValidation()
    {
        var terms = new GlossaryStore().Snapshot;
        var phrase = terms.Protect("tank diff and anti, anticipate nano", English, Chinese);
        string prefix = phrase.Text[1..(phrase.Text.IndexOf('_') + 1)];
        string Markers(string template) => template.Replace("⟪OW", "⟪" + prefix);
        Assert.Equal(Markers("⟪OW0⟫ and ⟪OW1⟫, anticipate ⟪OW2⟫"), phrase.Text);
        Assert.True(phrase.TryRestore(Markers("⟪OW2⟫ / ⟪OW1⟫ / ⟪OW0⟫"), out var translation));
        Assert.Contains("坦克差距", translation);
        foreach (var broken in new[] { "", "OW0 and ⟪OW1⟫, ⟪OW2⟫", "⟪OW0⟫ ⟪OW0⟫ ⟪OW1⟫ ⟪OW2⟫",
            "⟪OW0⟫ ⟪OW1⟫ ⟪OW2⟫ ⟪OW3⟫", "⟪OW0⟫ ⟪OW1⟫ ⟪OW02⟫" })
            Assert.False(phrase.TryRestore(Markers(broken), out _));
    }

    [Fact]
    public void SplitAndCaseFoldedSlotsRestoreOnceAndDetectDuplicateOrMalformedCopies()
    {
        var phrase = new GlossaryStore().Snapshot.Protect("nano", English, Chinese);
        string split = string.Join(" \t", phrase.Text.ToLowerInvariant().ToCharArray());
        Assert.True(phrase.TryRestore(split, out var restored));
        Assert.Equal("纳米激素", restored);
        Assert.True(phrase.HasArtifact(split));
        Assert.True(phrase.HasArtifact(split.TrimEnd('⟫')));
        Assert.False(phrase.TryRestore($"{phrase.Text} {split}", out _));
        Assert.False(phrase.TryRestore($"{phrase.Text} {split.TrimEnd('⟫')}", out _));
        Assert.False(phrase.HasArtifact("Use OW2"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NormalizedMarkerCopiesAreRejectedWithoutChangingSurroundingText(bool fullWidth)
    {
        var phrase = new GlossaryStore().Snapshot.Protect("nano", English, Chinese);
        string variant = fullWidth ? new string(phrase.Text.Select(c => c switch
        {
            '⟪' => '［',
            '⟫' => '］',
            _ => (char)(c + 0xfee0)
        }).ToArray()) : phrase.Text.Insert(2, "\u200b").Insert(6, "\u2060");

        Assert.True(phrase.HasArtifact(variant));
        Assert.False(phrase.TryRestore($"{phrase.Text} {variant}", out _));
        Assert.True(phrase.TryRestore($"ＯＷ２ {variant} end\u200b!", out var restored));
        Assert.Equal("ＯＷ２ 纳米激素 end\u200b!", restored);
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

    [Theory]
    [InlineData("[")]
    [InlineData("[null]")]
    [InlineData("""[{"Source":"s","Translation":"t","SourceLang":99,"TargetLang":42}]""")]
    public void DamagedGlossaryPreservesOriginalAndReturnsBuiltInSnapshot(string bad)
    {
        string folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string path = Path.Combine(folder, "glossary.json");
            File.WriteAllText(path, bad);
            var store = new GlossaryStore(path);
            Assert.True(store.Snapshot.TryTranslate("C9", English, Chinese, out _));
            Assert.NotNull(store.RecoveryNotice);
            var backup = File.ReadAllBytes(Assert.Single(Directory.GetFiles(folder, "glossary.json.dpapi-backup-*")));
            Assert.Equal(bad, System.Text.Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(
                backup, null, System.Security.Cryptography.DataProtectionScope.CurrentUser)));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Theory]
    [InlineData("source length")]
    [InlineData("translation length")]
    [InlineData("line break")]
    [InlineData("carriage return")]
    [InlineData("nul")]
    public void ImportAndUpsertRejectInvalidTextWithoutChangingDiskOrSnapshot(string invalid)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(directory.FullName, "glossary.json");
            string import = Path.Combine(directory.FullName, "import.json");
            var store = new GlossaryStore(path);
            var valid = new GlossaryEntry("fixture valid term", "样例", English, Chinese);
            store.Upsert(valid);
            byte[] before = File.ReadAllBytes(path);
            var snapshot = store.Snapshot;
            GlossaryEntry bad = invalid switch
            {
                "source length" => valid with { Source = new string('s', GlossaryStore.MaxSourceLength + 1) },
                "translation length" => valid with { Translation = new string('译', GlossaryStore.MaxTranslationLength + 1) },
                "line break" => valid with { Translation = "换\n行" },
                "carriage return" => valid with { Source = "source\r" },
                _ => valid with { Source = "source\0" }
            };
            File.WriteAllText(import, System.Text.Json.JsonSerializer.Serialize(new[] { valid with { Translation = "更改" }, bad }));
            Assert.ThrowsAny<ArgumentException>(() => store.Import(import));
            Assert.ThrowsAny<ArgumentException>(() => store.Upsert(bad));
            Assert.Same(snapshot, store.Snapshot);
            Assert.Equal(before, File.ReadAllBytes(path));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void TotalEntryLimitRejectsMergedImportAndAdditionalUpsertBeforePublication()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(directory.FullName, "glossary.json");
            string input = Path.Combine(directory.FullName, "import.json");
            var store = new GlossaryStore(path);
            store.RestoreDefaults();
            byte[] before = File.ReadAllBytes(path);
            int slots = GlossaryStore.MaxEntries - store.Snapshot.Entries.Count;
            var fixture = Enumerable.Range(0, slots + 1).Select(i => new GlossaryEntry($"guard-fixture-{i}", "a", English, Chinese)).ToArray();
            File.WriteAllText(input, System.Text.Json.JsonSerializer.Serialize(fixture));
            Assert.True(new FileInfo(input).Length <= GlossaryStore.MaxImportBytes);
            var snapshot = store.Snapshot;
            Assert.Throws<InvalidDataException>(() => store.Import(input));
            Assert.Same(snapshot, store.Snapshot);
            Assert.Equal(before, File.ReadAllBytes(path));

            File.WriteAllText(input, System.Text.Json.JsonSerializer.Serialize(fixture[..^1]));
            Assert.Equal(slots, store.Import(input));
            before = File.ReadAllBytes(path);
            snapshot = store.Snapshot;
            Assert.Equal(GlossaryStore.MaxEntries, snapshot.Entries.Count);
            Assert.Throws<InvalidDataException>(() => store.Upsert(fixture[^1]));
            Assert.Same(snapshot, store.Snapshot);
            Assert.Equal(before, File.ReadAllBytes(path));
        }
        finally { directory.Delete(true); }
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

    [Theory]
    [InlineData("use ＮＡＮＯ now", English)]
    [InlineData("tank  diff now", English)]
    [InlineData("방벽이 없어", Korean)]
    public void InlineNormalizationMatchesWholePhrase(string input, DetectedLanguage source)
    {
        var phrase = new GlossaryStore().Snapshot.Protect(input, source, Chinese);
        Assert.Contains("⟪OWX", phrase.Text);
        Assert.True(phrase.TryRestore(phrase.Text, out var translated));
        Assert.NotEqual(input, translated);
    }

    [Fact]
    public void CompoundAndBrokenDuplicateAreNotTerms()
    {
        var engine = new GlossaryStore().Snapshot;
        Assert.Equal("大招牌", engine.Protect("大招牌", Chinese, English).Text);
        Assert.Contains("⟪OWX", engine.Protect("大招全交", Chinese, English).Text);
        Assert.Contains("⟪OWX", engine.Protect("炮台拆掉", Chinese, English).Text);
        Assert.Contains("⟪OWX", engine.Protect("辅助别送", Chinese, English).Text);
        var term = engine.Protect("nano", English, Chinese);
        Assert.False(term.TryRestore(term.Text + term.Text[..9], out _));
    }

    [Fact]
    public void PatchRoundTripsRemovedBuiltInAndOverrides()
    {
        using var fixture = new GlossaryIoFixture();
        var store = fixture.Store;
        var en = DetectedLanguage.English;
        var zh = DetectedLanguage.Chinese;
        Assert.True(store.Remove("gg", en, zh));
        var first = store.Snapshot.Entries.First();
        store.Upsert(first with { Translation = "替换" });
        store.Upsert(new("custom patch", "新增", en, zh));
        Assert.Equal(3, store.Export(fixture.ExternalPath, true));
        var other = new GlossaryStore();
        other.Import(fixture.ExternalPath);
        Assert.True(other.Snapshot.TryTranslate("gg", en, zh, out _));
        for (int i = 0; i < 2; i++)
        {
            other.Import(fixture.ExternalPath, applyRemovals: true);
            Assert.Equal(store.Snapshot.GlossaryVersionHash, other.Snapshot.GlossaryVersionHash);
        }
    }

    [Theory]
    [InlineData("너두", Korean, Chinese, "你也是")]
    [InlineData("너도", Korean, Chinese, "你也是")]
    [InlineData("넏우", Korean, Chinese, "你也是")]
    [InlineData("넏오", Korean, Chinese, "你也是")]
    [InlineData("나도", Korean, Chinese, "我也是")]
    [InlineData("나두", Korean, Chinese, "我也是")]
    [InlineData("낟오", Korean, Chinese, "我也是")]
    [InlineData("낟우", Korean, Chinese, "我也是")]
    [InlineData("고마워", Korean, Chinese, "谢谢")]
    [InlineData("곰아워", Korean, Chinese, "谢谢")]
    [InlineData("좋은 팀이야", Korean, Chinese, "好队伍")]
    [InlineData("좋은팀이야", Korean, Chinese, "好队伍")]
    public void CommonKoreanRepliesAndLiaisonTyposResolveLocally(string input, DetectedLanguage source,
        DetectedLanguage target, string expected)
    {
        var terms = new GlossaryStore().Snapshot;
        Assert.True(terms.TryTranslate(input, source, target, out var actual));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void HangulLiaisonFallbackDoesNotMatchNonGlossaryWords()
    {
        var terms = new GlossaryStore().Snapshot;
        Assert.False(terms.TryTranslate("먹어", Korean, Chinese, out _));
    }
}
