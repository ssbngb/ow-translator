using System.Text.RegularExpressions;

namespace OwTranslator.Core.Parsing;

public static partial class SystemMessageFilter
{
    // Both ends are anchored so event phrases embedded in conversation stay intact.
    private const string Actor = @"(?:[•·●▪►▸★☆]\s*)?(?:\[[^\[\]\r\n]+\]|[^\s\[\]():：]+)";
    private const string Target = @"(?<hero>[\p{L}\p{N}][\p{L}\p{N}\p{M}\p{Pd}.:：'’・ ·]*?)";
    private const string Ending = @"[.!。！]?\z";
    private const string HeroCharacter = @"[\p{L}\p{N}\p{M}\p{Pd}.:：'’・·]";
    private const string PreviousHero = @"[\p{L}\p{N}](?>" + HeroCharacter + @"*(?: +" + HeroCharacter + @"+)*)";
    private const string ChinesePrevious =
        @"(?:\s*[（(]\s*(?:原[为為先]?|之前[为為是]?|曾使用|曾[为為是]?|原英雄)\s*(?:[:：]\s*)?" + PreviousHero + @"\s*[）)])?";
    private const string KoreanPrevious = @"(?:\s*[（(]\s*이전\s*[:：]\s*" + PreviousHero + @"\s*[）)])?";
    private const string JapanesePrevious = @"(?:\s*[（(]\s*変更前\s*[:：]\s*" + PreviousHero + @"\s*[）)])?";
    private const int HeroChangeTimeoutMs = 50;
    private const RegexOptions IgnoreCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    [GeneratedRegex("^" + Actor + @"\s+(?:has\s+)?(?:joined|left|entered|exited)\s+(?:the\s+)?" +
        @"(?:game|match|lobby|room|(?:team\s+|group\s+|match\s+)?voice\s+(?:chat(?:\s+channel)?|channel))" + Ending, IgnoreCase)]
    private static partial Regex EnglishMembership();

    [GeneratedRegex(@"^(?:(?:You\s+(?:have\s+)?)?(?:joined|entered|left|exited)|entering|leaving)\s+(?:the\s+)?" +
        @"(?:team\s+|group\s+|match\s+)?voice\s+(?:chat(?:\s+channel)?|channel)" +
        @"(?:\s*[-–—:]\s*\d+\s+players?\s+in\s+channel)?(?:\.{1,3}|[!])?\z", IgnoreCase)]
    private static partial Regex EnglishVoiceChannelNotice();

    [GeneratedRegex("^" + Actor + @"\s*(?:已[经經]?)?(?:加入|[进進]入|退出|[离離][开開])了?\s*" +
        @"(?:[游遊][戏戲]|[对對]局|比[赛賽]|房[间間]|大[厅廳]|(?:[队隊]伍|小[队隊]|[团團][队隊]|比[赛賽])?[语語]音(?:聊天|通[话話])?(?:[频頻]道)?)" + Ending)]
    private static partial Regex ChineseMembership();

    [GeneratedRegex(@"^(?:已[经經]?)?(?:加入|[进進]入|退出|[离離][开開])了?\s*" +
        @"(?:[队隊]伍|小[队隊]|[团團][队隊]|比[赛賽])?[语語]音(?:聊天|通[话話])?(?:[频頻]\s*道)?" +
        @"(?:\s*[-–—:：]\s*(?:[频頻]\s*道[内內中]?有?\s*\d+\s*名?玩家|" +
        @"(?:自由[发發]言|按[键鍵][说說][话話])" +
        @"(?:\s*[。.]\s*\d+\s*名?玩家在\s*[频頻]\s*道\s*中?(?:\s*按\s*下\s*[A-Za-z0-9]+\s*[进進]\s*入\s*[频頻]\s*道)?)?))?" + Ending)]
    private static partial Regex ChineseVoiceChannelNotice();

    [GeneratedRegex("^" + Actor + @"\s*(?:(?:님[이가]?|[이가])\s*)?" +
        @"(?:게임|경기|대기실|방|(?:(?:팀|그룹|경기)\s*)?음성\s*(?:채널|(?:대화|채팅)(?:\s*채널)?))(?:에|에서|을|를)\s*" +
        @"(?:(?:참가|참여|입장|퇴장|접속|이탈)(?:했습니다|하였습니다|합니다)|들어왔습니다|나갔습니다|떠났습니다)" + Ending)]
    private static partial Regex KoreanMembership();

    [GeneratedRegex(@"^(?:(?:팀|그룹|경기)\s*)?음성\s*(?:채널|(?:대화|채팅)(?:\s*채널)?)(?:에|에서)\s*" +
        @"(?:(?:참가|참여|입장|퇴장|이탈)(?:했습니다|하였습니다|합니다)|들어왔습니다|나갔습니다)" +
        @"(?:\s*[-–—:]\s*채널에\s*\d+명의\s*플레이어가\s*있습니다)?" + Ending)]
    private static partial Regex KoreanVoiceChannelNotice();

    [GeneratedRegex("^" + Actor + @"\s*(?:さん)?[がは]\s*" +
        @"(?:ゲーム|マッチ|試合|ロビー|ルーム|部屋|(?:(?:チーム|グループ|マッチ)[・ ]?)?(?:ボイスチャット|音声チャンネル|ボイスチャンネル))" +
        @"(?:に|を|から)(?:参加|入室|退出|退室|離脱)しました" + Ending)]
    private static partial Regex JapaneseMembership();

    [GeneratedRegex(@"^(?:(?:チーム|グループ|マッチ)[・ ]?)?(?:ボイスチャット|音声チャンネル|ボイスチャンネル)" +
        @"(?:に|から)(?:参加|入室|退出|退室|離脱)しました(?:\s*[（(][^()（）\r\n]+[）)])?" + Ending)]
    private static partial Regex JapaneseVoiceChannelNotice();

    [GeneratedRegex("^" + Actor + @"\s+(?:has\s+)?(?:(?<generic>switched\s+to)|changed\s+hero(?:es)?(?:\s+to)?)\s+" +
        Target + @"(?:\s*[（(]\s*was\s+[^()（）]+[）)])?" + Ending, IgnoreCase, HeroChangeTimeoutMs)]
    private static partial Regex EnglishHeroChange();

    [GeneratedRegex("^" + Actor +
        @"\s*(?:已[经經]?)?(?:[将將](?<explicit>英雄))?(?:(?<generic>切[换換])(?<explicit>英雄)?(?:[为為]了?|成了?|到了?|至|[:：])|更[换換]了?英雄(?:[为為]|成|至|[:：])?|[变變]更了?英雄(?:[为為]|至|[:：])?)\s*" +
        Target + ChinesePrevious + Ending, RegexOptions.None, HeroChangeTimeoutMs)]
    private static partial Regex ChineseHeroChange();

    [GeneratedRegex("^" + Actor + @"\s*(?:(?:님[이가]?|[이가])\s*)?(?:영웅을\s*)?" +
        Target + @"(?:으)?로\s*(?:영웅을\s*)?변경(?:했습니다|하였습니다|함)" + KoreanPrevious + Ending, RegexOptions.None, HeroChangeTimeoutMs)]
    private static partial Regex KoreanHeroChange();

    [GeneratedRegex("^" + Actor + @"\s*(?:さん)?[がは]\s*(?:ヒーローを)?" + Target + @"に変更しました" + JapanesePrevious + Ending,
        RegexOptions.None, HeroChangeTimeoutMs)]
    private static partial Regex JapaneseHeroChange();

    [GeneratedRegex("^" + Actor + @"\s*(?:영웅을\s*변경\s+" + Target + KoreanPrevious +
        @"|に変更しました\s+" + Target + JapanesePrevious + ")" + Ending, RegexOptions.None, HeroChangeTimeoutMs)]
    private static partial Regex HeroAfterVerb();

    public static bool IsCompleteSystemEvent(string text) =>
        TryIsCompleteSystemEvent(text, out bool isEvent) && isEvent;

    internal static bool TryIsCompleteSystemEvent(string text, out bool isEvent)
    {
        text = text.Trim();
        try
        {
            isEvent = EnglishMembership().IsMatch(text) || EnglishVoiceChannelNotice().IsMatch(text)
                || ChineseMembership().IsMatch(text) || ChineseVoiceChannelNotice().IsMatch(text)
                || KoreanMembership().IsMatch(text) || KoreanVoiceChannelNotice().IsMatch(text)
                || JapaneseMembership().IsMatch(text) || JapaneseVoiceChannelNotice().IsMatch(text)
                || IsEnglishHeroChange(text) || IsChineseHeroChange(text)
                || KoreanHeroChange().IsMatch(text) || JapaneseHeroChange().IsMatch(text)
                || HeroAfterVerb().IsMatch(text);
            return true;
        }
        catch (RegexMatchTimeoutException)
        {
            isEvent = false;
            return false;
        }
    }

    private static bool IsChineseHeroChange(string text)
    {
        var match = ChineseHeroChange().Match(text);
        return match.Success && (!match.Groups["generic"].Success || match.Groups["explicit"].Success ||
            HeroNames.Contains(match.Groups["hero"].Value.Trim()));
    }

    private static bool IsEnglishHeroChange(string text)
    {
        var match = EnglishHeroChange().Match(text);
        if (!match.Success) return false;

        // "changed hero" is explicit. A generic "switched to" with a prose tail can
        // be player chatter. Accept a single OCR label or a known multiword hero.
        string target = match.Groups["hero"].Value.Trim();
        return !match.Groups["generic"].Success || !target.Any(char.IsWhiteSpace) || HeroNames.Contains(target);
    }
}
