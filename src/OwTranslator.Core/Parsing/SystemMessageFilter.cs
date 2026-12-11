using System.Text.RegularExpressions;

namespace OwTranslator.Core.Parsing;

public static partial class SystemMessageFilter
{
    // Both ends are anchored so event phrases embedded in conversation stay intact.
    private const string Actor = @"(?:\[[^\[\]\r\n]+\]|[^\s\[\]():：]+)";
    private const string Target = @"(?<hero>[\p{L}\p{N}][\p{L}\p{N}\p{M}\p{Pd}.:：'’・ ·]*?)";
    private const string Ending = @"[.!。！]?\z";
    private const string PreviousHero = @"[\p{L}\p{N}][\p{L}\p{N}\p{M}\p{Pd}.:：'’・ ·]*";
    private const string ChinesePrevious = @"(?:\s*[（(]\s*原[为為]\s*[:：]?\s*" + PreviousHero + @"\s*[）)])?";
    private const string KoreanPrevious = @"(?:\s*[（(]\s*이전\s*[:：]\s*" + PreviousHero + @"\s*[）)])?";
    private const string JapanesePrevious = @"(?:\s*[（(]\s*変更前\s*[:：]\s*" + PreviousHero + @"\s*[）)])?";
    private const RegexOptions IgnoreCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    [GeneratedRegex("^" + Actor + @"\s+(?:has\s+)?(?:joined|left|entered|exited)\s+(?:the\s+)?" +
        @"(?:game|match|lobby|room|(?:team\s+|group\s+|match\s+)?voice\s+(?:chat(?:\s+channel)?|channel))" + Ending, IgnoreCase)]
    private static partial Regex EnglishMembership();

    [GeneratedRegex("^" + Actor + @"\s*(?:已[经經]?)?(?:加入|[进進]入|退出|[离離][开開])了?\s*" +
        @"(?:[游遊][戏戲]|[对對]局|比[赛賽]|房[间間]|大[厅廳]|(?:[队隊]伍|小[队隊]|[团團][队隊]|比[赛賽])?[语語]音(?:聊天|通[话話])?(?:[频頻]道)?)" + Ending)]
    private static partial Regex ChineseMembership();

    [GeneratedRegex("^" + Actor + @"\s*(?:님[이가]?|[이가])?\s*" +
        @"(?:게임|경기|대기실|방|(?:(?:팀|그룹|경기)\s*)?음성\s*(?:채널|(?:대화|채팅)(?:\s*채널)?))(?:에|에서|을|를)\s*" +
        @"(?:(?:참가|참여|입장|퇴장|접속|이탈)(?:했습니다|하였습니다|합니다)|들어왔습니다|나갔습니다|떠났습니다)" + Ending)]
    private static partial Regex KoreanMembership();

    [GeneratedRegex("^" + Actor + @"\s*(?:さん)?[がは]\s*" +
        @"(?:ゲーム|マッチ|試合|ロビー|ルーム|部屋|(?:(?:チーム|グループ|マッチ)[・ ]?)?(?:ボイスチャット|音声チャンネル|ボイスチャンネル))" +
        @"(?:に|を|から)(?:参加|入室|退出|退室|離脱)しました" + Ending)]
    private static partial Regex JapaneseMembership();

    [GeneratedRegex("^" + Actor + @"\s+(?:has\s+)?(?:(?<generic>switched\s+to)|changed\s+hero(?:es)?(?:\s+to)?)\s+" +
        Target + @"(?:\s+\(was\s+[^()]+\))?" + Ending, IgnoreCase)]
    private static partial Regex EnglishHeroChange();

    [GeneratedRegex("^" + Actor + @"\s*(?:切[换換](?:[为為]了?|成了?|至)|更[换換]了?英雄(?:[为為]|成|至)?|[变變]更英雄(?:[为為]|至))\s*" +
        Target + ChinesePrevious + Ending)]
    private static partial Regex ChineseHeroChange();

    [GeneratedRegex("^" + Actor + @"\s*(?:님[이가]?|[이가])?\s*(?:영웅을\s*)?" +
        Target + @"(?:으)?로\s*(?:영웅을\s*)?변경(?:했습니다|하였습니다|함)" + KoreanPrevious + Ending)]
    private static partial Regex KoreanHeroChange();

    [GeneratedRegex("^" + Actor + @"\s*[がは]\s*(?:ヒーローを)?" + Target + @"に変更しました" + JapanesePrevious + Ending)]
    private static partial Regex JapaneseHeroChange();

    [GeneratedRegex("^" + Actor + @"\s*(?:영웅을\s*변경\s+" + Target + KoreanPrevious +
        @"|に変更しました\s+" + Target + JapanesePrevious + ")" + Ending)]
    private static partial Regex HeroAfterVerb();

    public static bool IsCompleteSystemEvent(string text)
    {
        text = text.Trim();
        return EnglishMembership().IsMatch(text) || ChineseMembership().IsMatch(text)
            || KoreanMembership().IsMatch(text) || JapaneseMembership().IsMatch(text)
            || IsEnglishHeroChange(text) || ChineseHeroChange().IsMatch(text)
            || KoreanHeroChange().IsMatch(text) || JapaneseHeroChange().IsMatch(text)
            || HeroAfterVerb().IsMatch(text);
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
