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
        Assert.Equal(MessageStatus.Pending, parsed.Status);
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
    public void TimeAndScoreBodiesCanStartOrContinueChat(string text)
    {
        var parsed = Assert.IsType<ParsedMessage>(Parse(text));
        Assert.Equal(MessageStatus.Pending, parsed.Status);
        Assert.Null(parsed.SenderName);
        Assert.Equal(text, parsed.Body);

        var merged = Assert.Single(LineMerger.Merge([
            new("[RedWolf]: wait", new(0, 0, 100, 20), ChatChannel.Team, 1),
            new(text, new(0, 22, 100, 42), ChatChannel.Team, 1)
        ]));
        Assert.Equal("wait " + text, OwChatParser.Parse(merged, new FilterSettings())!.Body);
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
        Assert.Equal(MessageStatus.Pending, parsed.Status);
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
            yield return ["[K]: hello there", channel, filter, enabled, 0d, !player || enabled];
            yield return ["[K] (Ana): hello there", channel, filter, enabled, 0d, !filter && (!player || enabled)];
            yield return ["[System]: hello there", channel, filter, enabled, 0d, !filter];
            yield return ["]: hello there", channel, filter, enabled, 0d,
                player ? enabled : channel == ChatChannel.Unknown || !filter];
            yield return ["： hello there", channel, filter, enabled, 0d,
                player ? enabled : channel == ChatChannel.Unknown];
            yield return ["hello there", channel, filter, enabled, 0.8d, player && enabled];
            yield return ["hello there", channel, filter, enabled, 0.7999d, false];
        }
    }

    [Theory]
    [MemberData(nameof(FilterMatrix))]
    public void ChannelAndConfidenceMatrix(string text, ChatChannel channel, bool filter, bool enabled,
        double confidence, bool keep)
    {
        var parsed = Parse(text, channel, filter, enabled, confidence);
        Assert.Equal(keep, parsed is not null);
        if (parsed is null) return;
        Assert.Equal(channel, parsed.Channel);
        Assert.Equal("hello there", parsed.Body);
        Assert.Equal(MessageStatus.Pending, parsed.Status);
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
}
