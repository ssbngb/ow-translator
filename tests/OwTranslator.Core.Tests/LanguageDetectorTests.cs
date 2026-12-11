using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class LanguageDetectorTests
{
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
