using OwTranslator.Core.Models;
using OwTranslator.Ocr;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class RapidOcrOptimizationTests
{
    [Theory]
    [InlineData(9, true)]
    [InlineData(20, false)]
    [InlineData(0, false)]
    public void ShortJamoInkExcludesFullHeightHanAndEmptyCrops(int height, bool expected)
    {
        var pixels = new byte[80 * 30 * 4];
        for (int y = 5; y < 5 + height; y++)
            for (int x = 30; x < 65; x += 2)
            {
                int p = (y * 80 + x) * 4;
                pixels[p] = 255;
                pixels[p + 1] = 200;
            }
        var frame = new CaptureFrame(80, 30, 320, pixels, 0, 0, 0);
        Assert.Equal(expected, RapidChatRecognizer.HasShortJamoInk(frame, new(0, 0, 80, 30), new(28, 0, 80, 30)));
    }

    [Fact]
    public void DetDimensionsScaleToMaxSideAndAlignToMultiplesOf32()
    {
        Assert.Equal((640, 192), RapidImageOps.ComputeDetDimensions(600, 180, 640));
        Assert.Equal((640, 448), RapidImageOps.ComputeDetDimensions(600, 432, 640));
        Assert.Equal((640, 352), RapidImageOps.ComputeDetDimensions(1280, 720, 640));
        Assert.Equal((32, 32), RapidImageOps.ComputeDetDimensions(10, 10, 640));
    }

    [Fact]
    public void CropResizeToNchwNormalizesBgrChannelsAndZeroPadsBatchTail()
    {
        // 4x2 BGRA image where right half (x=2..3) is solid B=255, G=127.5(~128), R=0.
        var bgra = new byte[4 * 2 * 4];
        for (int y = 0; y < 2; y++)
        for (int x = 2; x < 4; x++)
        {
            int p = y * 16 + x * 4;
            bgra[p] = 255; bgra[p + 1] = 128; bgra[p + 2] = 0; bgra[p + 3] = 255;
        }
        float[] nchw = new float[3 * 2 * 4]; // dstH=2, batchW=4, valid dstW=2
        Array.Fill(nchw, 99f);
        RapidImageOps.CropResizeToNchw(bgra, 4, 2, 16, 2, 0, 4, 2, 2, 2, nchw,
            [127.5f, 127.5f, 127.5f], [1f / 127.5f, 1f / 127.5f, 1f / 127.5f], batchWidth: 4);
        int plane = 2 * 4;
        Assert.Equal(1.0f, nchw[0], 3);                    // B channel valid pixel
        Assert.Equal((128f - 127.5f) / 127.5f, nchw[plane], 3); // G channel valid pixel
        Assert.Equal(-1.0f, nchw[2 * plane], 3);           // R channel valid pixel
        Assert.Equal(0f, nchw[2], 5);                      // right-padded column is 0
        Assert.Equal(0f, nchw[plane + 3], 5);              // right-padded column is 0
    }

    [Fact]
    public void DbNetExtractBoxesFindsUnclippedHorizontalRowsAndDropsWeakNoise()
    {
        const int w = 64, h = 32;
        float[] map = new float[w * h];
        // Strong text blob at x=8..40, y=6..14
        for (int y = 6; y < 14; y++)
        for (int x = 8; x < 40; x++) map[y * w + x] = 0.85f;
        // Weak noise blob at x=4..12, y=22..26 (above boxThresh 0.28, below boxScoreThresh 0.45)
        for (int y = 22; y < 26; y++)
        for (int x = 4; x < 12; x++) map[y * w + x] = 0.35f;

        var boxes = RapidBoxDetector.ExtractBoxes(map, w, h, origW: 128, origH: 64,
            boxThresh: 0.28f, boxScoreThresh: 0.45f, unclipRatio: 1.4f);
        var box = Assert.Single(boxes);
        Assert.True(box.Left < 16 && box.Right > 80, $"Expected unclipped horizontal span, got {box}");
        Assert.True(box.Top < 12 && box.Bottom > 28, $"Expected unclipped vertical span, got {box}");
    }

    [Fact]
    public void MergeAndExtendChatBoxesReattachesSplitFragmentsAndTrailingChannelInk()
    {
        var frame = new CaptureFrame(220, 40, 220 * 4, new byte[220 * 40 * 4], 0, 0, 0);
        void PaintTeam(int x0, int y0, int x1, int y1)
        {
            for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                int p = y * frame.Stride + x * 4;
                frame.BgraData[p] = 255; frame.BgraData[p + 1] = 197; frame.BgraData[p + 2] = 84; frame.BgraData[p + 3] = 255;
            }
        }
        PaintTeam(10, 10, 80, 28);   // Prefix "[Fox]:"
        PaintTeam(92, 16, 118, 26);  // Short trailing Korean jamo "ㄲㅂ" missed by DBNet
        PaintTeam(195, 10, 215, 28); // Distant unrelated HUD indicator (gap > 1.15 * h)

        var merged = RapidBoxDetector.MergeAndExtendChatBoxes(
            [new RectD(8, 8, 50, 30), new RectD(54, 9, 82, 30)], frame);
        var box = Assert.Single(merged);
        Assert.True(box.Right >= 118 && box.Right < 160, $"Expected trailing jamo included without distant HUD, got {box}");
    }

    [Fact]
    public void MergeAndExtendChatBoxesDoesNotMergeNeutralHudIntoColoredChatRow()
    {
        var frame = new CaptureFrame(280, 48, 280 * 4, new byte[280 * 48 * 4], 0, 0, 0);
        void Paint(int x0, int y0, int x1, int y1, byte b, byte g, byte r)
        {
            for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                int p = y * frame.Stride + x * 4;
                frame.BgraData[p] = b; frame.BgraData[p + 1] = g; frame.BgraData[p + 2] = r; frame.BgraData[p + 3] = 255;
            }
        }
        // Team-blue chat text on the left, white rank HUD ("翡翠1") 35px to the right on the same Y row.
        Paint(20, 12, 160, 34, b: 255, g: 197, r: 84);
        Paint(195, 12, 250, 34, b: 240, g: 240, r: 240);

        var merged = RapidBoxDetector.MergeAndExtendChatBoxes(
            [new RectD(16, 8, 164, 38), new RectD(192, 9, 254, 37)], frame);
        Assert.Equal(2, merged.Count);
        Assert.True(merged[0].Right < 185, $"Colored chat box must not swallow white HUD: {merged[0]}");
        Assert.True(merged[1].Left >= 190, $"White HUD box must stay separate: {merged[1]}");
    }

    [Fact]
    public void MergeAndExtendChatBoxesTrimsLeadingChannelIconWithoutClippingNormalWords()
    {
        var frame = new CaptureFrame(280, 120, 280 * 4, new byte[280 * 120 * 4], 0, 0, 0);
        void Paint(int x0, int y0, int x1, int y1, byte b, byte g, byte r)
        {
            for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                int p = y * frame.Stride + x * 4;
                frame.BgraData[p] = b; frame.BgraData[p + 1] = g; frame.BgraData[p + 2] = r; frame.BgraData[p + 3] = 255;
            }
        }
        // Row 0 (Team): icon x=19..42 (w=24), gap 17px, text x=60..200 (h=28)
        Paint(19, 10, 43, 28, b: 255, g: 197, r: 84);
        Paint(60, 8, 200, 30, b: 255, g: 197, r: 84);
        // Row 1 (All): orange diamond x=25..36 (w=11), gap 24px, text x=60..200 (h=28)
        Paint(25, 50, 36, 62, b: 60, g: 145, r: 245);
        Paint(60, 44, 200, 66, b: 60, g: 145, r: 245);
        // Row 2 (Team wrapped text, NO icon): first char x=60..78, normal 7px word space, rest x=85..200 (h=28)
        Paint(60, 82, 78, 104, b: 255, g: 197, r: 84);
        Paint(85, 82, 200, 104, b: 255, g: 197, r: 84);

        var merged = RapidBoxDetector.MergeAndExtendChatBoxes(
            [new RectD(15, 5, 204, 33), new RectD(20, 41, 204, 69), new RectD(56, 79, 204, 107)], frame);
        Assert.Equal(3, merged.Count);
        Assert.InRange(merged[0].Left, 50, 60);
        Assert.InRange(merged[1].Left, 50, 60);
        Assert.True(merged[2].Left <= 60, $"Normal wrapped row must not lose its leading character: {merged[2]}");
    }

    [Fact]
    public void CtcDecodeTracksTokenStepsAndLocatesPrefixColon()
    {
        string[] alphabet = ["", "[", "小", "队", "长", "]", ":", "1", "日"];
        // Timesteps: 0='[', 1='小', 2='队', 3='长', 4=']', 5=':', 6=blank, 7='1', 8='日', 9=blank
        int classes = alphabet.Length;
        float[] probs = new float[10 * classes];
        void Put(int t, int idx, float score) => probs[t * classes + idx] = score;
        Put(0, 1, .99f); Put(1, 2, .99f); Put(2, 3, .99f); Put(3, 4, .99f);
        Put(4, 5, .99f); Put(5, 6, .98f); Put(6, 0, .99f); Put(7, 7, .62f);
        Put(8, 8, .58f); Put(9, 0, .99f);

        var decoded = RapidLineReader.DecodeDetailed(probs, classes, alphabet);
        Assert.Equal("[小队长]:1日", decoded.Text);
        Assert.Equal(10, decoded.Steps);
        Assert.True(decoded.TryFindPrefixColon(out string prefix, out string body, out float prefixScore, out float bodyScore, out double bodyStartFraction));
        Assert.Equal("[小队长]:", prefix);
        Assert.Equal("1日", body);
        Assert.True(prefixScore > .98f);
        Assert.InRange(bodyScore, .59f, .61f);
        Assert.InRange(bodyStartFraction, .55, .70);
    }

    [Fact]
    public void BodySliceRoutingKeepsChinesePrefixAndReplacesLowConfidenceOrJamoBody()
    {
        var general = new RapidDecodedLine("[小队长]:1日", .91f, 10,
            [new("[", .99f, 0, 0), new("小", .99f, 1, 1), new("队", .99f, 2, 2), new("长", .99f, 3, 3),
             new("]", .99f, 4, 4), new(":", .98f, 5, 5), new("1", .62f, 7, 7), new("日", .58f, 8, 8)]);
        Assert.True(RapidChatRecognizer.ShouldRecheckBodyKorean(general, out string prefix, out _, out double frac));
        Assert.Equal("[小队长]:", prefix);
        Assert.InRange(frac, .55, .70);
        var merged = RapidChatRecognizer.CombinePrefixAndKoreanBody(general, prefix, "1日", .60f, ("ㄲㅂ", .92f));
        Assert.Equal("[小队长]:ㄲㅂ", merged.Text);

        var cleanChinese = new RapidDecodedLine("[小队长]:请保护队友", .98f, 12,
            [new("[", .99f, 0, 0), new("小", .99f, 1, 1), new("队", .99f, 2, 2), new("长", .99f, 3, 3),
             new("]", .99f, 4, 4), new(":", .99f, 5, 5), new("请", .99f, 6, 6), new("保", .99f, 7, 7),
             new("护", .99f, 8, 8), new("队", .99f, 9, 9), new("友", .99f, 10, 10)]);
        Assert.False(RapidChatRecognizer.ShouldRecheckBodyKorean(cleanChinese, out _, out _, out _));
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
    public void SelectDoesNotLetTruncatedKoreanDropChineseSystemOrQuickChatSuffix()
    {
        // Real log #85/#86: general preserves "离开了语音频道。", Korean drops all Chinese leaving bare nickname.
        var generalLeave = ("告日离开了语音频道。", .84f);
        var koreanTruncated = ("니얼굴입구컷 ", .97f);
        Assert.Equal(generalLeave, RapidChatRecognizer.Select(generalLeave, koreanTruncated));

        // Real log 17164359: general preserves quick-chat hero + action, Korean drops Chinese leaving "()!".
        var generalWheel = ("吗叶子引早引今（查莉娅）：集合！", .82f);
        var koreanWheel = ("딱따구리부리압수()!", .95f);
        Assert.Equal(generalWheel, RapidChatRecognizer.Select(generalWheel, koreanWheel));
    }

    [Fact]
    public void SelectPreservesChinesePrefixWhenKoreanFallbackDropsHanFromSender()
    {
        // Real log #153 & #213: general keeps Chinese characters in [Sender]: while Korean drops them.
        var general = ("[xX泰硬霸辣Xx]:1日", .78f);
        var korean = ("[xXXx]:에코한테 뒤지기만하고", .96f);
        Assert.Equal("[xX泰硬霸辣Xx]:에코한테 뒤지기만하고", RapidChatRecognizer.Select(general, korean).Text);

        var generalPureZh = ("[狮成税片]:1日", .79f);
        var koreanEmpty = ("[]:궁 하나만 쓰지", .95f);
        Assert.Equal("[狮成税片]:궁 하나만 쓰지", RapidChatRecognizer.Select(generalPureZh, koreanEmpty).Text);
    }

    [Fact]
    public void SelectSenderPrefixRecoversHangulNicknameWithoutOverwritingChineseNickname()
    {
        // Hangul nickname [봄속에] misread by Chinese general as [今]: / [景今]：
        Assert.Equal("[봄속에]:", RapidChatRecognizer.SelectSenderPrefix("[今]:", .93f, ("[봄속에]:", .91f), bodyHasHangul: true));
        Assert.Equal("[봄속에]：", RapidChatRecognizer.SelectSenderPrefix("[景今]：", .96f, ("[봄속에]", .90f), bodyHasHangul: true));

        // Real Chinese nicknames must NOT be overwritten when Korean outputs empty/Latin-only brackets.
        Assert.Equal("[狮成税片]:", RapidChatRecognizer.SelectSenderPrefix("[狮成税片]:", .88f, ("[]:", .96f), bodyHasHangul: true));
        Assert.Equal("[xX泰硬霸辣Xx]:", RapidChatRecognizer.SelectSenderPrefix("[xX泰硬霸辣Xx]:", .85f, ("[xXXx]:", .97f), bodyHasHangul: true));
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

    [Fact]
    public void ForegroundInkCacheReusesScrolledChannelRowAcrossBrightMovingBackdropAndRejectsChangedText()
    {
        var cache = new RapidFrameCache();
        CaptureFrame RenderColoredRow(long time, int rowY, byte bgLum, bool alternateText)
        {
            const int w = 160, h = 80, stride = w * 4;
            var data = new byte[stride * h];
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int p = y * stride + x * 4;
                data[p] = bgLum; data[p + 1] = bgLum; data[p + 2] = bgLum; data[p + 3] = 255;
            }
            void PaintTeam(int x0, int y0, int x1, int y1)
            {
                for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    int p = y * stride + x * 4;
                    data[p] = 255; data[p + 1] = 197; data[p + 2] = 84; data[p + 3] = 255;
                }
            }
            // Draw "[Fox]: push now" vs "[Fox]: fall back" foreground ink blocks.
            PaintTeam(12, rowY + 4, 48, rowY + 14);
            if (!alternateText)
            {
                PaintTeam(56, rowY + 4, 72, rowY + 14);
                PaintTeam(80, rowY + 6, 110, rowY + 14);
            }
            else
            {
                PaintTeam(56, rowY + 2, 64, rowY + 16);
                PaintTeam(72, rowY + 4, 96, rowY + 10);
                PaintTeam(102, rowY + 8, 128, rowY + 16);
            }
            return new CaptureFrame(w, h, stride, data, time, 1, 0);
        }

        var first = RenderColoredRow(0, rowY: 44, bgLum: 30, alternateText: false);
        var firstBox = new RectD(8, 40, 120, 62);
        cache.Begin(first, 240, 120);
        cache.Save(first, [new("[Fox]: push now", firstBox)]);

        // Scrolled up 32px AND backdrop jumped from dark (30) to bright sunlit sky (195) AND detector box jittered by 2px!
        var scrolled = RenderColoredRow(350, rowY: 12, bgLum: 195, alternateText: false);
        var scrolledBox = new RectD(6, 9, 123, 32);
        Assert.Null(cache.Begin(scrolled, 240, 120));
        Assert.Equal("[Fox]: push now", cache.FindText(scrolled, scrolledBox));

        // Different text at same scrolled position must MISS.
        var different = RenderColoredRow(700, rowY: 12, bgLum: 195, alternateText: true);
        Assert.Null(cache.Begin(different, 240, 120));
        Assert.Null(cache.FindText(different, new RectD(6, 9, 134, 32)));

        // Still reused at 1100ms (no synchronized 1s thundering-herd spike on colored chat rows).
        var stillFresh = RenderColoredRow(1100, rowY: 12, bgLum: 195, alternateText: false);
        Assert.Null(cache.Begin(stillFresh, 240, 120));
        Assert.Equal("[Fox]: push now", cache.FindText(stillFresh, scrolledBox));

        // After the 3500ms per-row refresh TTL, staggered refresh forces a fresh recheck.
        var expired = RenderColoredRow(3600, rowY: 12, bgLum: 195, alternateText: false);
        Assert.Null(cache.Begin(expired, 240, 120));
        Assert.Null(cache.FindText(expired, scrolledBox));
    }

    [Fact]
    public void MatchBoxesDeterministicallyRefreshesOldestExpiredRowFirst()
    {
        var cache = new RapidFrameCache();
        CaptureFrame RenderTwoRows(long time, byte bgLum)
        {
            const int w = 160, h = 80, stride = w * 4;
            var data = new byte[stride * h];
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int p = y * stride + x * 4;
                data[p] = bgLum; data[p + 1] = bgLum; data[p + 2] = bgLum; data[p + 3] = 255;
            }
            void PaintTeam(int x0, int y0, int x1, int y1)
            {
                for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    int p = y * stride + x * 4;
                    data[p] = 255; data[p + 1] = 197; data[p + 2] = 84; data[p + 3] = 255;
                }
            }
            // Row 0: top row
            PaintTeam(12, 10, 48, 20);
            PaintTeam(56, 10, 110, 20);
            // Row 1: bottom row (distinct shape)
            PaintTeam(12, 46, 48, 56);
            PaintTeam(56, 44, 72, 58);
            PaintTeam(80, 46, 122, 56);
            return new CaptureFrame(w, h, stride, data, time, 1, 0);
        }

        var box0 = new RectD(8, 6, 118, 26);
        var box1 = new RectD(8, 40, 130, 62);
        var initial = RenderTwoRows(500, bgLum: 30);
        cache.Begin(initial, 240, 120);
        // Row 0 was verified more recently (t=500) than Row 1 (t=0).
        cache.Save(initial,
            [new("[Fox]: push now", box0), new("[Hanzo]: fall back", box1)],
            verifiedAtMs: [500, 0]);

        // At t=4100 over a moved bright backdrop, both rows have passed the 3500ms TTL,
        // but Row 1 is older (age 4100 vs 3600). MatchBoxes must deterministically refresh
        // ONLY Row 1 (null) and reuse Row 0 regardless of box order.
        var later = RenderTwoRows(4100, bgLum: 190);
        Assert.Null(cache.Begin(later, 240, 120));
        var hits = cache.MatchBoxes(later, [box0, box1]);
        Assert.NotNull(hits[0]);
        Assert.Equal("[Fox]: push now", hits[0]!.Value.Text);
        Assert.Null(hits[1]);
    }

    [Fact]
    public void SessionOptionsEnableArenaOnlyForFixedShapeDetector()
    {
        using var det = RapidChatRecognizer.CreateSessionOptions(threads: 2, fixedInputShape: true);
        using var rec = RapidChatRecognizer.CreateSessionOptions(threads: 1, fixedInputShape: false);
        Assert.True(det.EnableCpuMemArena);
        Assert.True(det.EnableMemoryPattern);
        Assert.Equal(2, det.IntraOpNumThreads);
        Assert.False(rec.EnableCpuMemArena);
        Assert.False(rec.EnableMemoryPattern);
        Assert.Equal(1, rec.IntraOpNumThreads);
    }
}
