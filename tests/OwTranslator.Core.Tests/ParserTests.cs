using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class ParserTests
{
    private static ParsedMessage? Parse(string text, ChatChannel channel = ChatChannel.Team,
        bool systemFilter = true, bool channelEnabled = true, double confidence = 1)
    {
        var settings = new FilterSettings
        {
            EnableSystemFilter = systemFilter,
            EnableTeam = channelEnabled,
            EnableGroup = channelEnabled,
            EnableWhisper = channelEnabled,
            EnableAll = channelEnabled
        };
        var row = new OcrLine(text, new RectD(0, 0, 100, 20), channel, confidence);
        return OwChatParser.Parse(Assert.Single(LineMerger.Merge([row])), settings);
    }

    [Theory]
    [InlineData("[Kim]: I switched to Ana")]
    [InlineData("[Kim]：I switched to Ana")]
    [InlineData("［Kim］：I switched to Ana")]
    [InlineData("(Kim]: I switched to Ana")]
    [InlineData("[Kim): I switched to Ana")]
    [InlineData("(Kim): I switched to Ana")]
    [InlineData("【Kim】: I switched to Ana")]
    [InlineData("【Kim]: I switched to Ana")]
    [InlineData("[Kim】: I switched to Ana")]
    [InlineData("※[Kim]: I switched to Ana")]
    [InlineData("i[Kim]: I switched to Ana")]
    [InlineData("• [Kim]: I switched to Ana")]
    public void PlayerTextTakesPriorityOverSystemTemplate(string text)
    {
        foreach (bool systemFilter in new[] { false, true })
        {
            var parsed = Assert.IsType<ParsedMessage>(Parse(text, systemFilter: systemFilter));
            Assert.Equal("Kim", parsed.SenderName);
            Assert.Equal("I switched to Ana", parsed.Body);
            Assert.Equal(MessageStatus.Pending, parsed.Status);
        }
    }

    [Theory]
    [InlineData("foo[Kim]: not a prefix")]
    [InlineData("I [Kim]: spaced letter is not an icon")]
    [InlineData("a(Kim): paren is not a square bracket")]
    public void MultiCharOrSpacedLetterBeforeBracketIsNotStrippedAsChannelIcon(string text)
    {
        Assert.NotEqual(ChatLinePrefixKind.Player, ChatLinePrefixRecognizer.Recognize(text).Kind);
    }

    [Theory]
    [InlineData("Ana")]
    [InlineData("安娜")]
    [InlineData("아나")]
    [InlineData("アナ")]
    [InlineData("Soldier: 76")]
    [InlineData("士兵：76")]
    [InlineData("솔저: 76")]
    public void WheelRequiresKnownHeroAndUsesPlayerChannelGate(string hero)
    {
        string text = $"[Kim] ({hero}): I need healing";
        Assert.Null(Parse(text));
        Assert.Null(Parse(text, systemFilter: false, channelEnabled: false));
        var parsed = Assert.IsType<ParsedMessage>(Parse(text, systemFilter: false));
        Assert.Equal($"Kim ({hero})", parsed.SenderName);
        Assert.Equal("I need healing", parsed.Body);
        Assert.Equal(DetectedLanguage.English, parsed.SourceLang);
        Assert.Equal(MessageStatus.SkippedLocal, parsed.Status);
        Assert.False(parsed.IsAiContextEligible);
        Assert.NotNull(Parse(text, ChatChannel.SystemAlert, false, false));
        Assert.NotNull(Parse(text, ChatChannel.Unknown, false, false));
    }

    [Fact]
    public void UnrecognizedParentheticalIsNotAWheel()
    {
        Assert.Equal(ChatLinePrefixKind.Ambiguous,
            ChatLinePrefixRecognizer.Recognize("[Kim] (InventedHero): I need healing").Kind);
        Assert.Equal("Kim", Parse("[Kim]: I need healing")!.SenderName);
    }

    [Theory]
    [InlineData("[Kim] （安娜）：需要治疗")]
    [InlineData("［Kim］（安娜）：需要治疗")]
    [InlineData("※[Kim] (Ana): I need healing")]
    public void FullwidthVoiceWheelRequiresKnownHero(string text) =>
        Assert.Equal(ChatLinePrefixKind.VoiceWheel, ChatLinePrefixRecognizer.Recognize(text).Kind);

    [Theory]
    [InlineData("BlueFox 01］集合")]
    [InlineData("BlueFox 01：集合")]
    [InlineData("BlueFox 01]hold this point")]
    [InlineData("BlueFox 01）hold this point")]
    [InlineData("BlueFox］ joined the game.")]
    [InlineData("BlueFox 01：")]
    [InlineData("Brigitte_01:hold this point")]
    [InlineData("[BlueFox 01 hold this point")]
    [InlineData("BlueFox (Ana)：集合")]
    [InlineData("［蓝狐（安娜）:集合")]
    [InlineData("푸른여우］(아나)：集合")]
    [InlineData("青狐（アナ）：集合")]
    public void MissingPrefixDelimitersAreStrongLocalBoundaries(string text)
    {
        var prefix = ChatLinePrefixRecognizer.Recognize(text);
        Assert.Equal(ChatLinePrefixKind.Ambiguous, prefix.Kind);
        Assert.True(prefix.IsStrongBoundary);
        Assert.Equal(MessageStatus.SkippedLocal, Parse(text)!.Status);
    }

    [Theory]
    [InlineData("10:30 push")]
    [InlineData("2:1 hold")]
    [InlineData("２：１ hold")]
    public void TimeAndScoreBodiesContinuePlayerChatWithoutStandaloneFalsePositives(string text)
    {
        Assert.Equal(ChatLinePrefixKind.None, ChatLinePrefixRecognizer.Recognize(text).Kind);
        Assert.Null(Parse(text));

        var merged = Assert.Single(LineMerger.Merge([
            new("[RedWolf]: wait", new(0, 0, 100, 20), ChatChannel.Team, 1),
            new(text, new(0, 22, 100, 42), ChatChannel.Team, 1)
        ]));
        var parsed = Assert.IsType<ParsedMessage>(OwChatParser.Parse(merged, new FilterSettings()));
        Assert.Equal(MessageStatus.Pending, parsed.Status);
        Assert.Equal("RedWolf", parsed.SenderName);
        Assert.Equal("wait " + text, parsed.Body);
    }

    [Theory]
    [InlineData("[System]:")]
    [InlineData("[系统]:")]
    [InlineData("[系統]：")]
    [InlineData("[시스템]:")]
    [InlineData("[システム]:")]
    public void ReservedNamesBypassPlayerGateAndNeverProduceASender(string prefix)
    {
        string text = prefix + " Game starting";
        Assert.Null(Parse(text));
        var parsed = Assert.IsType<ParsedMessage>(Parse(text, systemFilter: false, channelEnabled: false));
        Assert.Null(parsed.SenderName);
        Assert.Equal("Game starting", parsed.Body);
        Assert.Equal(MessageStatus.SkippedLocal, parsed.Status);
        Assert.False(parsed.IsAiContextEligible);
    }

    [Theory]
    [InlineData("Kim switched to Ana.")]
    [InlineData("Kim changed hero to Ana")]
    [InlineData("Kim changed hero to Aha")]
    [InlineData("Kim has joined the game.")]
    [InlineData("Kim left the game.")]
    [InlineData("Kim joined the team voice channel.")]
    [InlineData("Kim left group voice chat.")]
    [InlineData("Kim joined team voice chat channel.")]
    [InlineData("Kim切换为了安娜")]
    [InlineData("Kim更換了英雄為安娜")]
    [InlineData("Kim切换为了安娜（原为 天使）")]
    [InlineData("Kim更換了英雄為安娜 (原為：天使)。")]
    [InlineData("Kim加入了遊戲。")]
    [InlineData("Kim离开了队伍语音频道")]
    [InlineData("Kim加入了小隊語音聊天頻道。")]
    [InlineData("Kim님이 아나로 영웅을 변경했습니다.")]
    [InlineData("Kim님이 아나로 영웅을 변경했습니다 (이전: 메르시).")]
    [InlineData("Kim님이 게임에 참가했습니다.")]
    [InlineData("Kim님이 음성 채널에서 나갔습니다.")]
    [InlineData("Kim님이 팀 음성 대화 채널에 참가했습니다.")]
    [InlineData("Kimがアナに変更しました。")]
    [InlineData("Kimがアナに変更しました（変更前：マーシー）。")]
    [InlineData("Kimがゲームに参加しました。")]
    [InlineData("Kimがボイスチャットから退出しました。")]
    [InlineData("Kimがチーム・ボイスチャットに参加しました。")]
    public void CompleteSystemEventsRemainIndependentAndUseWholeBody(string text)
    {
        var lines = new[] {
            new OcrLine("[A]: go", new RectD(0, 0, 50, 20), ChatChannel.Team, 1),
            new OcrLine(text, new RectD(0, 21, 70, 41), ChatChannel.Team, 1)
        };
        var rows = LineMerger.Merge(lines);
        Assert.Equal(2, rows.Count);
        Assert.Null(OwChatParser.Parse(rows[1], new FilterSettings()));
        var parsed = Assert.IsType<ParsedMessage>(Parse(text, systemFilter: false, channelEnabled: false));
        Assert.Null(parsed.SenderName);
        Assert.Equal(text, parsed.Body);
        Assert.Equal(MessageStatus.SkippedLocal, parsed.Status);
        Assert.False(parsed.IsAiContextEligible);
    }

    [Theory]
    [InlineData("Kim switched to")]
    [InlineData("Kim switched to .")]
    [InlineData("Kim changed hero to !!!")]
    [InlineData("Kim更换了英雄。")]
    [InlineData("I think Kim joined the game yesterday")]
    [InlineData("Kim asked if someone left the game")]
    [InlineData("Kim joined the game to help")]
    [InlineData("someone switched to a different strategy today")]
    [InlineData("Kim加入了游戏之后我们就赢了")]
    public void IncompleteOrConversationalTextIsNotASystemEvent(string text) =>
        Assert.Equal(ChatLinePrefixKind.None, ChatLinePrefixRecognizer.Recognize(text).Kind);

    [Theory]
    [InlineData("Kim joined the game.", "Welcome", "Kim joined the game. Welcome")]
    [InlineData("Kim joined", "the game.", "Kim joined the game.")]
    public void SystemClassificationSurvivesWrapping(string first, string second, string expectedBody)
    {
        var rows = LineMerger.Merge([
            new OcrLine(first, new RectD(0, 0, 100, 20), ChatChannel.Team, 1),
            new OcrLine(second, new RectD(0, 22, 100, 42), ChatChannel.Team, 1)
        ]);
        var block = Assert.Single(rows);
        Assert.Null(OwChatParser.Parse(block, new FilterSettings()));
        var parsed = Assert.IsType<ParsedMessage>(
            OwChatParser.Parse(block, new FilterSettings { EnableSystemFilter = false, EnableTeam = false }));
        Assert.Null(parsed.SenderName);
        Assert.Equal(expectedBody, parsed.Body);
    }

    public static IEnumerable<object[]> FilterMatrix()
    {
        foreach (bool filter in new[] { true, false })
        foreach (var channel in Enum.GetValues<ChatChannel>())
        foreach (bool enabled in new[] { true, false })
        {
            bool player = channel is ChatChannel.Team or ChatChannel.Group or ChatChannel.Whisper or ChatChannel.All;
            yield return ["[K]: hello there", channel, filter, enabled, 0d, !player || enabled, MessageStatus.Pending];
            yield return ["[K] (Ana): hello there", channel, filter, enabled, 0d, !filter && (!player || enabled), MessageStatus.SkippedLocal];
            yield return ["[System]: hello there", channel, filter, enabled, 0d, !filter, MessageStatus.SkippedLocal];
            yield return ["]: hello there", channel, filter, enabled, 0d,
                player ? enabled : channel == ChatChannel.Unknown || !filter, MessageStatus.Pending];
            yield return ["): hello there", channel, filter, enabled, 0d,
                !filter && (!player || enabled), MessageStatus.SkippedLocal];
            yield return ["： hello there", channel, filter, enabled, 0d, false, MessageStatus.SkippedLocal];
            yield return ["hello there", channel, filter, enabled, 0.8d, false, MessageStatus.SkippedLocal];
            yield return ["hello there", channel, filter, enabled, 0.7999d, false, MessageStatus.SkippedLocal];
        }
    }

    [Theory]
    [MemberData(nameof(FilterMatrix))]
    public void ChannelAndConfidenceMatrix(string text, ChatChannel channel, bool filter, bool enabled,
        double confidence, bool keep, MessageStatus expectedStatus)
    {
        var parsed = Parse(text, channel, filter, enabled, confidence);
        Assert.Equal(keep, parsed is not null);
        if (parsed is null) return;
        Assert.Equal(channel, parsed.Channel);
        Assert.Equal("hello there", parsed.Body);
        Assert.Equal(expectedStatus, parsed.Status);
        if (expectedStatus == MessageStatus.SkippedLocal) Assert.False(parsed.IsAiContextEligible);
        if (text[0] != '[') Assert.Null(parsed.SenderName);
    }

    [Theory]
    [InlineData("你好")]
    [InlineData("隊友好棒")]
    [InlineData("123!?")]
    [InlineData("对面tank diff")]
    [InlineData("快c9了")]
    [InlineData("对面1hp")]
    public void LocalBodiesAreSkippedForStructuredRowsAndDroppedForUnstructuredRows(string body)
    {
        foreach (bool filter in new[] { true, false })
        {
            Assert.Equal(MessageStatus.SkippedLocal, Parse("[Kim]: " + body, systemFilter: filter)!.Status);
            Assert.Null(Parse("]: " + body, systemFilter: filter));
            Assert.Null(Parse(": " + body, systemFilter: filter));
            Assert.Null(Parse(body, systemFilter: filter));
        }
        Assert.Equal(MessageStatus.SkippedLocal, Parse("[System]: " + body, systemFilter: false)!.Status);
        Assert.Equal(MessageStatus.SkippedLocal, Parse("[Kim] (Ana): " + body, systemFilter: false)!.Status);
    }

    [Theory]
    [InlineData("EXIT", ChatChannel.Team)]
    [InlineData("RAMEN SHOP", ChatChannel.All)]
    [InlineData("SHAMBALI MONASTERY", ChatChannel.Group)]
    [InlineData("WELCOME TO BUSAN", ChatChannel.Whisper)]
    [InlineData("A", ChatChannel.Team)]
    [InlineData("Press H to change hero", ChatChannel.Team)]
    public void UnprefixedMapAndHudTextAreNeverAcceptedByColorAlone(string text, ChatChannel channel)
    {
        Assert.Null(Parse(text, channel, systemFilter: true, channelEnabled: true, confidence: 1.0));
        Assert.Null(Parse(text, channel, systemFilter: false, channelEnabled: true, confidence: 1.0));
    }

    [Theory]
    [InlineData("Kim 已切换为 安娜（之前为 天使）。")]
    [InlineData("Kim 切换为了 雾子（之前是 安娜）")]
    [InlineData("Kim 切换到了 安娜")]
    [InlineData("Kim 切换英雄为 雾子")]
    [InlineData("Kim 已将英雄切换为 安娜")]
    [InlineData("Mercy切换至雾子（曾使用黑影）")]
    [InlineData("Mercy切换至雾子（曾使用　黑影）")]
    [InlineData("Kim switched to Ana(was Mercy).")]
    [InlineData("Kim switched to Soldier 76 (was Wrecking Ball).")]
    [InlineData("Kimさんはアナに変更しました（変更前：マーシー）。")]
    [InlineData("Joined Team Voice Chat - 3 players in channel.")]
    [InlineData("Entered Team Voice Chat - 3 players in channel.")]
    [InlineData("Left Team Voice Chat.")]
    [InlineData("已加入队伍语音频道 - 频道内有 3 名玩家")]
    [InlineData("已加入队伍语音聊天 - 自由发言。4名玩家在频道中按下P进入频道。")]
    [InlineData("已加入队伍语音聊天 - 按键说话。2名玩家在频道中按下P进入频道。")]
    [InlineData("已加入小队语音聊天 - 自由发言。1名玩家在频道中按下P进入频道。")]
    [InlineData("已离开队伍语音频道")]
    public void ExtendedSystemEventsRemainIndependentAndAreFiltered(string text)
    {
        var lines = new[] {
            new OcrLine("[A]: go", new RectD(0, 0, 50, 20), ChatChannel.Team, 1),
            new OcrLine(text, new RectD(0, 21, 140, 41), ChatChannel.Team, 1)
        };
        var rows = LineMerger.Merge(lines);
        Assert.Equal(2, rows.Count);
        Assert.Equal(ChatLinePrefixKind.System, ChatLinePrefixRecognizer.Recognize(text).Kind);
        Assert.Equal("go", OwChatParser.Parse(rows[0], new FilterSettings())?.Body);
        Assert.Null(OwChatParser.Parse(rows[1], new FilterSettings()));
    }

    [Theory]
    [InlineData("we can go left (Ana) then push")]
    [InlineData("我切换到了另一个频道")]
    public void ConversationalWrapDoesNotTurnIntoAQuickCommandOrAChangeEvent(string tail)
    {
        var rows = LineMerger.Merge([
            new("[Lee]: wait a bit", new(0, 0, 100, 20), ChatChannel.Team, 1),
            new(tail, new(0, 22, 170, 42), ChatChannel.Team, 1)
        ]);
        Assert.Equal("wait a bit " + tail, OwChatParser.Parse(Assert.Single(rows), new())?.Body);
    }

    [Fact]
    public void HeroChangeWithLongWhitespaceStillHasABoundedMatch()
    {
        // Warm up the matcher before timing the rejected OCR row.
        Assert.True(SystemMessageFilter.IsCompleteSystemEvent("Kim 切换为 安娜（之前为 天使）"));
        string damaged = "Kim 切换为 安娜（之前为 天使" + new string(' ', 32_768) + "。";
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(SystemMessageFilter.IsCompleteSystemEvent(damaged));
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(2), $"Rejected hero change took {elapsed.Elapsed}.");
    }

    [Fact]
    public void WheelPrefixWithLongWhitespaceStillHasABoundedMatch()
    {
        Assert.Equal(ChatLinePrefixKind.VoiceWheel, ChatLinePrefixRecognizer.Recognize("Kim (Ana) wants to attack the objective!").Kind);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(ChatLinePrefixKind.None, ChatLinePrefixRecognizer.Recognize("Kim" + new string(' ', 65_536) + "left").Kind);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(2), $"Rejected nickname took {elapsed.Elapsed}.");
    }

    [Theory]
    [InlineData("[Kim] (Ana) wants to attack the objective!")]
    [InlineData("Kim (Ana) wants to attack the objective!")]
    [InlineData("Kim (安娜) 想要进攻目标点！")]
    [InlineData("Mercy (黑影)正在等待复活！(7秒)")]
    [InlineData("推车公主 (莫伊拉)对Mercy (雾子)说：你好！")]
    [InlineData("Mercy (雾子)对推车公主 (莫伊拉)说：你好！")]
    [InlineData("Kim (安娜) 正在赶来！")]
    [InlineData("Kim (安娜) 我上了！")]
    [InlineData("Kim (安娜) 我跟着你！")]
    [InlineData("Kim (安娜) 倒计时：3……2……1")]
    [InlineData("Kim (安娜) 我的终极技能准备好了！")]
    [InlineData("Kim (安娜) 发现了敌人！")]
    [InlineData("Kim (安娜) 干得好！")]
    [InlineData("Kim (Ana) is waiting to respawn! (7s)")]
    [InlineData("Kim (Ana) to Mercy (Kiriko): Hello!")]
    [InlineData("Kim (Ana) is counting down: 3... 2... 1...")]
    [InlineData("Kim (Ana) is going in!")]
    [InlineData("Kim (Ana) is watching here!")]
    [InlineData("Kim (Ana) says thanks!")]
    [InlineData("Kim (Ana) My ultimate is ready!")]
    [InlineData("[Kim] (아나) 부활 대기 중입니다! (7초)")]
    [InlineData("[Kim] (아나): Mercy (키리코)님에게: 안녕하세요!")]
    [InlineData("[Kim] (アナ) リスポーン待機中 (7秒)")]
    [InlineData("[Kim] (アナ): Mercy (キリコ)に挨拶しました")]
    [InlineData("Mercy (霧子)對Kim（士兵：76）說：你好！")]
    [InlineData("Mercy (黑影)正 在 等 待 復 活！(7 秒)")]
    [InlineData("Kim (安娜) 我的終極技能準備好了！")]
    [InlineData("Da3 (瑞稀) 的终极技能 (护魂结界) 已就绪！")]
    [InlineData("Da3 (瑞稀) 的终极技能 (护魂结界) 官 已就绪！")]
    [InlineData("狮成税片 (安娜）的终极技能(纳米激素) 就绪！")]
    [InlineData("Da3 (瑞稀) 的终极技能 (护魂结界) 正在充能：85%")]
    [InlineData("[Kim] (士兵:76): 需要治疗")]
    [InlineData("[Kim] (Soldier 76): I need healing")]
    public void ColonlessAndOcrVariantQuickCommandsAreFilteredAndDoNotMerge(string text)
    {
        var lines = new[] {
            new OcrLine("[A]: push left", new RectD(0, 0, 100, 20), ChatChannel.Team, 1),
            new OcrLine(text, new RectD(0, 21, 200, 41), ChatChannel.Team, 1)
        };
        var rows = LineMerger.Merge(lines);
        Assert.Equal(2, rows.Count);
        Assert.Equal(ChatLinePrefixKind.VoiceWheel, ChatLinePrefixRecognizer.Recognize(text).Kind);
        Assert.Equal("push left", OwChatParser.Parse(rows[0], new FilterSettings())?.Body);
        Assert.Null(OwChatParser.Parse(rows[1], new FilterSettings()));
    }

    [Fact]
    public void WrappedChineseUltimateReadyWheelDoesNotMergeIntoPlayerChat()
    {
        var rows = LineMerger.Merge([
            new OcrLine("[A]: push left", new RectD(0, 0, 100, 20), ChatChannel.Team, 1),
            new OcrLine("Da3 (瑞稀) 的终极技能 (护魂结界) 官 已就", new RectD(0, 21, 240, 41), ChatChannel.Team, 1),
            new OcrLine("绪！", new RectD(0, 42, 40, 62), ChatChannel.Team, 1)
        ]);
        Assert.Equal(2, rows.Count);
        Assert.Equal("push left", OwChatParser.Parse(rows[0], new FilterSettings())?.Body);
        Assert.Null(OwChatParser.Parse(rows[1], new FilterSettings()));
    }

    [Fact]
    public void WrappedChineseVoiceJoinAndUltimateWithoutYiDoNotMergeIntoPlayerChat()
    {
        var voiceRows = LineMerger.Merge([
            new OcrLine("[봄속에]: 아쉽네요", new RectD(0, 0, 160, 20), ChatChannel.Team, 1),
            new OcrLine("已加入队伍语音聊天-自由发言。4名玩家在频", new RectD(0, 25, 320, 45), ChatChannel.Team, 1),
            new OcrLine("道中按下P进入频道。", new RectD(0, 48, 160, 68), ChatChannel.Team, 1)
        ]);
        Assert.Equal(2, voiceRows.Count);
        Assert.Equal("아쉽네요", OwChatParser.Parse(voiceRows[0], new FilterSettings())?.Body);
        Assert.Null(OwChatParser.Parse(voiceRows[1], new FilterSettings()));

        var ultRows = LineMerger.Merge([
            new OcrLine("[狮成税片]: 초월 빠지면 뽕 줄랬는데", new RectD(0, 0, 240, 20), ChatChannel.Team, 1),
            new OcrLine("狮成税片 (安娜）的终极技能(纳米激素)", new RectD(0, 25, 280, 45), ChatChannel.Team, 1),
            new OcrLine("就绪！", new RectD(0, 48, 60, 68), ChatChannel.Team, 1)
        ]);
        Assert.Equal(2, ultRows.Count);
        Assert.Equal("초월 빠지면 뽕 줄랬는데", OwChatParser.Parse(ultRows[0], new FilterSettings())?.Body);
        Assert.Null(OwChatParser.Parse(ultRows[1], new FilterSettings()));
    }

    [Theory]
    [InlineData("their tank (D.Va) is ready to dive, so hold bubble")]
    [InlineData("我觉得对面辅助（莫伊拉）不行！她总一个人开团")]
    [InlineData("우리 탱커 (라인하르트) 후퇴하지 말고 앞으로 가자")]
    [InlineData("タンク (D.Va) 集合地点から離れないで")]
    public void CompleteWheelTemplateDoesNotTruncatePlayerContinuation(string text)
    {
        var rows = LineMerger.Merge([
            new("[Kim]: wait for me", new(0, 0, 120, 20), ChatChannel.Team, 1),
            new(text, new(0, 21, 200, 41), ChatChannel.Team, 1)
        ]);
        Assert.Equal("wait for me " + text, OwChatParser.Parse(Assert.Single(rows), new())?.Body);
    }

    [Theory]
    [InlineData("Kim (Kirlko): I need healing")]
    [InlineData("): I need healing!")]
    [InlineData("）: 需要治疗")]
    [InlineData(": I need healing!")]
    public void DamagedQuickCommandsAndAmbiguousResidualsDoNotTranslateWhenSystemFilterEnabled(string text)
    {
        var parsed = Parse(text, ChatChannel.Team, systemFilter: true, channelEnabled: true, confidence: 1.0);
        Assert.True(parsed is null || parsed.Status == MessageStatus.SkippedLocal);
    }
}
