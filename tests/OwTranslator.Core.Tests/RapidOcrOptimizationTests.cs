using OwTranslator.Core.Models;
using OwTranslator.Ocr;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class RapidOcrOptimizationTests
{
    [Fact]
    public void KoreanShortBodyMaskRejectsFullSizeDateAndSeparatesSmallGlyphsFromName()
    {
        var frame = new CaptureFrame(120, 32, 480, new byte[480 * 32], 0, 0, 0);
        void Draw(int x, int y, int width, int height)
        {
            for (int row = y; row < y + height; row++)
                frame.BgraData.AsSpan(row * frame.Stride + x * 4, width * 4).Fill(255);
        }
        Draw(55, 8, 3, 16);
        Draw(70, 12, 16, 2);
        Draw(84, 12, 2, 8);
        Draw(94, 12, 14, 8);
        var box = new RectD(0, 0, 116, 32);
        using var mask = RapidJamoCrop.TryCreate(frame, box, "[Fox]:1日");
        Assert.NotNull(mask);
        Assert.Null(RapidJamoCrop.TryCreate(frame, box, "[Fox]:12"));
        Draw(94, 6, 14, 20);
        Assert.Null(RapidJamoCrop.TryCreate(frame, box, "[Fox]:1日"));
    }

    [Fact]
    public void KoreanShortBodyKeepsReadablePrefixFromSameBox()
    {
        var named = ("[小队长]：", .96f);
        var body = ("[]:지금 모여주세요", .94f);
        Assert.Equal("[小队长]：지금 모여주세요", RapidChatRecognizer.Select(named, body).Text);
        Assert.Equal(body, RapidChatRecognizer.Select(("[小队长]：", .42f), body));
        Assert.Equal(body, RapidChatRecognizer.Select(("[小队长]", .96f), body));
    }

    [Fact]
    public void CtcCollapsesOnlyAdjacentRepeatsAndScoresEmittedCharacters()
    {
        string[] alphabet = ["", "한", " ", "2"];
        float[] probabilities =
        [
            .1f, .8f, .1f, 0,
            0, .99f, .01f, 0,
            1, 0, 0, 0,
            0, .7f, .3f, 0,
            .1f, 0, .9f, 0,
            .2f, 0, .2f, .6f
        ];
        var result = RapidLineReader.Decode(probabilities, alphabet.Length, alphabet);
        Assert.Equal("한한 2", result.Text);
        Assert.Equal(.75f, result.Score, 5);
    }

    [Fact]
    public void VocabularyTailAndTiedScoresUseFirstMaximum()
    {
        var alphabet = Enumerable.Range(0, 67).Select(i => i.ToString()).ToArray();
        float[] values = new float[134];
        values[66] = values[67 + 17] = values[67 + 66] = .9f;
        Assert.Equal("6617", RapidLineReader.Decode(values, 67, alphabet).Text);
    }

    private static CaptureFrame Frame(long time, byte background, int generation = 1)
    {
        var data = Enumerable.Repeat(background, 96 * 16).ToArray();
        return new CaptureFrame(20, 16, 96, data, time, generation, 0);
    }

    [Fact]
    public void BackgroundReuseRequiresStableInkAndExpiresEvenOnAStaticFrame()
    {
        var cache = new RapidFrameCache();
        var box = new RectD(2, 2, 17, 13);
        const string text = "[Fox]:push now";
        CaptureFrame Text(long time, byte background)
        {
            var frame = Frame(time, background);
            for (int y = 4; y < 12; y++)
            for (int x = 4; x < 12; x += 2)
                frame.BgraData.AsSpan(y * frame.Stride + x * 4, 3).Fill(245);
            return frame;
        }
        var first = Text(0, 20);
        cache.Begin(first, 30, 24);
        cache.Save(first, [new(text, box)]);
        var moved = Text(300, 60);
        Assert.Null(cache.Begin(moved, 30, 24));
        Assert.Equal(text, cache.FindText(moved, box));
        Assert.Equal(text, cache.FindText(moved, new RectD(2.4, 1.8, 17.4, 13.5)));
        cache.Save(moved, [new(text, box)]);
        var changed = Text(500, 55);
        changed.BgraData[5 * changed.Stride + 8 * 4] = 30;
        Assert.Null(cache.Begin(changed, 30, 24));
        Assert.Null(cache.FindText(changed, box));
        Assert.Null(cache.FindText(changed, new RectD(2.4, 1.8, 17.4, 13.5)));
        var stale = Text(1100, 60);
        Assert.Null(cache.Begin(stale, 30, 24));
        Assert.Null(cache.FindText(stale, box));
    }

    [Fact]
    public void AChangedDimStrokeInAShortChatRowInvalidatesItsCachedReading()
    {
        var cache = new RapidFrameCache();
        var box = new RectD(2, 2, 17, 13);
        CaptureFrame ShortChat(long time, byte stroke)
        {
            var frame = Frame(time, 20);
            for (int y = 4; y < 12; y++)
            for (int x = 4; x < 12; x++)
                frame.BgraData.AsSpan(y * frame.Stride + x * 4, 3).Fill(190);
            frame.BgraData.AsSpan(6 * frame.Stride + 14 * 4, 3).Fill(stroke);
            return frame;
        }

        var first = ShortChat(0, 20);
        cache.Begin(first, 30, 24);
        var result = cache.Save(first, [new("[Fox]:ㄲㅂ", box)]);
        var identical = ShortChat(150, 20);
        Assert.Same(result, cache.Begin(identical, 30, 24));
        Assert.Equal("[Fox]:ㄲㅂ", cache.FindText(identical, box));
        var changed = ShortChat(300, 125); // Above the short-body mask threshold (114).
        Assert.Null(cache.Begin(changed, 30, 24));
        Assert.Null(cache.FindText(changed, box));
    }

    [Fact]
    public void EmptyProbeRequiresPriorDetectionAndCannotHideNewTextOrPersist()
    {
        var cache = new RapidFrameCache();
        var first = Frame(100, 15);
        cache.Begin(first, 30, 24);
        Assert.False(cache.CanSkipEmpty(first));
        cache.Save(first, []);
        var blank = Frame(500, 35);
        cache.Begin(blank, 30, 24);
        Assert.True(cache.CanSkipEmpty(blank));
        cache.Save(blank, [], skippedDetection: true);
        var text = Frame(800, 35);
        text.BgraData[4] = text.BgraData[12] = 220;
        cache.Begin(text, 30, 24);
        Assert.False(cache.CanSkipEmpty(text));
        var retry = Frame(1100, 35);
        Assert.Null(cache.Begin(retry, 30, 24));
        Assert.False(cache.CanSkipEmpty(retry));
        var reset = Frame(600, 35, 2);
        cache.Begin(reset, 30, 24);
        Assert.False(cache.CanSkipEmpty(reset));
    }
}
