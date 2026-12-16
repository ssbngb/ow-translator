using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class LanguageDetectorTests
{
    [Fact]
    public void DamagedOcrBesideKanjiDoesNotTurnIntoAWholeCallout()
    {
        Assert.Equal(DetectedLanguage.Chinese, LanguageDetector.Analyze("集団戦\uD800").Language);
    }

    [Theory]
    [InlineData("please wait for me ㅋㅋ", DetectedLanguage.English)]
    [InlineData("ＰＬＥＡＳＥ　ｗａｉｔ　ｆｏｒ　ｍｅ ㅎㅎ！", DetectedLanguage.English)]
    [InlineData("go to baseᄏᄒ", DetectedLanguage.English)]
    [InlineData("Lúcio wait for me ㅋㅋ", DetectedLanguage.English)]
    [InlineData("go to it ㅋㅋ", DetectedLanguage.Unknown)]
    [InlineData("please wait Junker Queen 42 gg ㅋㅋ", DetectedLanguage.Unknown)]
    [InlineData("please wait for me 지금 ㅋㅋ", DetectedLanguage.Unknown)]
    [InlineData("지금 follow me", DetectedLanguage.Unknown)]
    [InlineData("Ana 뒤에 있어", DetectedLanguage.Korean)]
    [InlineData("对面ＴＡＮＫ ＤＩＦＦ", DetectedLanguage.Chinese)]
    public void MixedEnglishRequiresEnoughOrdinaryWordsAndOnlyLaughterAsOtherScript(
        string body, DetectedLanguage primary)
    {
        var analysis = LanguageDetector.Analyze(body);
        Assert.Equal(DetectedLanguage.Mixed, analysis.Language);
        Assert.Equal(primary, analysis.PrimaryLanguage);
    }

    [Theory]
    [InlineData("集団戦", DetectedLanguage.Japanese)]
    [InlineData("　延長戦　", DetectedLanguage.Japanese)]
    [InlineData("回復阻害", DetectedLanguage.Japanese)]
    [InlineData("回復阻害", DetectedLanguage.Japanese)]
    [InlineData("「集団戦」", DetectedLanguage.Chinese)]
    [InlineData("集合", DetectedLanguage.Chinese)]
    [InlineData("我方的回復阻害时间到了", DetectedLanguage.Chinese)]
    [InlineData("对面说 集団戦 别急", DetectedLanguage.Chinese)]
    public void DistinctiveKanjiCalloutsMustMatchTheEntireBody(string body, DetectedLanguage expected)
    {
        var analysis = LanguageDetector.Analyze(body);
        Assert.Equal(expected, analysis.Language);
        Assert.Equal(expected, analysis.PrimaryLanguage);
        Assert.Equal(expected == DetectedLanguage.Japanese, analysis.HasSubstantiveForeignText);
    }

    [Theory]
    [InlineData("", DetectedLanguage.Unknown, false)]
    [InlineData("123４５！～🎮", DetectedLanguage.Unknown, false)]
    [InlineData("Ⅳ ㎏ ™ ①", DetectedLanguage.Unknown, false)]
    [InlineData("治疗™", DetectedLanguage.Chinese, false)]
    [InlineData("重２㎏", DetectedLanguage.Chinese, false)]
    [InlineData("对面ＴＡＮＫ™ ＤＩＦＦ", DetectedLanguage.Mixed, false)]
    [InlineData("这边需要治疗", DetectedLanguage.Chinese, false)]
    [InlineData("這邊需要治療", DetectedLanguage.Chinese, false)]
    [InlineData("𠮷在这边", DetectedLanguage.Chinese, false)]
    [InlineData("对面tank diff", DetectedLanguage.Mixed, false)]
    [InlineData("救一下ana", DetectedLanguage.Mixed, false)]
    [InlineData("对面mercy", DetectedLanguage.Mixed, false)]
    [InlineData("我选genji", DetectedLanguage.Mixed, false)]
    [InlineData("味方 diff", DetectedLanguage.Mixed, true)]
    [InlineData("利敵 report", DetectedLanguage.Mixed, true)]
    [InlineData("利敵", DetectedLanguage.Japanese, true)]
    [InlineData("风味方法", DetectedLanguage.Chinese, false)]
    [InlineData("快c9了", DetectedLanguage.Mixed, false)]
    [InlineData("对面１ＨＰ", DetectedLanguage.Mixed, false)]
    [InlineData("对面tank needs healing", DetectedLanguage.Mixed, true)]
    [InlineData("tank diff", DetectedLanguage.English, true)]
    [InlineData("c9", DetectedLanguage.English, true)]
    [InlineData("heal plz", DetectedLanguage.English, true)]
    [InlineData("힐좀", DetectedLanguage.Korean, true)]
    [InlineData("ㄱㄱ", DetectedLanguage.Korean, true)]
    [InlineData("タンク差", DetectedLanguage.Japanese, true)]
    [InlineData("回復して", DetectedLanguage.Japanese, true)]
    [InlineData("ﾋｰﾙ", DetectedLanguage.Japanese, true)]
    [InlineData("힐 please", DetectedLanguage.Mixed, true)]
    [InlineData("我来heal", DetectedLanguage.Mixed, true)]
    [InlineData("我来힐", DetectedLanguage.Mixed, true)]
    public void DetectsLanguageAndWhetherTranslationIsNeeded(
        string body, DetectedLanguage expectedLanguage, bool hasForeignText)
    {
        var result = LanguageDetector.Analyze(body);
        Assert.Equal(expectedLanguage, result.Language);
        Assert.Equal(hasForeignText, result.HasSubstantiveForeignText);
    }
}
