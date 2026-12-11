using System.Collections.Frozen;

namespace OwTranslator.Core.Parsing;

internal static class HeroNames
{
    // Official hero directory snapshot, 2026-12-10. Each row follows en-US, zh-CN,
    // zh-TW, ko-KR, ja-JP. Keys are local to avoid network access during parsing.
    private static readonly FrozenSet<string> Names = new string[]
    {
        "Ana", "安娜", "安娜", "아나", "アナ",
        "Anran", "安燃", "安燃", "안란", "アンラン",
        "Ashe", "艾什", "艾西", "애쉬", "アッシュ",
        "Baptiste", "巴蒂斯特", "巴帝斯特", "바티스트", "バティスト",
        "Bastion", "堡垒", "壁壘機兵", "바스티온", "バスティオン",
        "Brigitte", "布丽吉塔", "碧姬", "브리기테", "ブリギッテ",
        "Cassidy", "卡西迪", "卡西迪", "캐서디", "キャスディ",
        "D.Mon", "D.Mon", "D.Mon", "D.Mon", "D.Mon",
        "Doctrine", "血律", "血律", "독트린", "ドクトリン",
        "Domina", "金驭", "多米娜", "도미나", "ドミナ",
        "Doomfist", "末日铁拳", "毀滅拳王", "둠피스트", "ドゥームフィスト",
        "D.Va", "D.VA", "D.Va", "D.Va", "D.Va",
        "Echo", "回声", "迴音", "에코", "エコー",
        "Emre", "埃姆雷", "伊默", "엠레", "エムレ",
        "Freja", "弗蕾娅", "弗蕾亞", "프레야", "フレイヤ",
        "Genji", "源氏", "源氏", "겐지", "ゲンジ",
        "Hanzo", "半藏", "半藏", "한조", "ハンゾー",
        "Hazard", "骇灾", "災害", "해저드", "ハザード",
        "Hudson", "哈德逊", "哈德遜", "허드슨", "ハドソン",
        "Illari", "伊拉锐", "伊拉里", "일리아리", "イラリー",
        "Jetpack Cat", "飞天猫", "火箭貓", "제트팩 캣", "ジェットパック・キャット",
        "Junker Queen", "渣客女王", "垃圾鎮女王", "정커퀸", "ジャンカー・クイーン",
        "Junkrat", "狂鼠", "炸彈鼠", "정크랫", "ジャンクラット",
        "Juno", "朱诺", "朱諾", "주노", "ジュノ",
        "Kiriko", "雾子", "霧子", "키리코", "キリコ",
        "Lifeweaver", "生命之梭", "織命", "라이프위버", "ライフウィーバー",
        "Lúcio", "卢西奥", "路西歐", "루시우", "ルシオ",
        "Mauga", "毛加", "莫加", "마우가", "マウガ",
        "Mei", "美", "小美", "메이", "メイ",
        "Mercy", "天使", "慈悲", "메르시", "マーシー",
        "Mizuki", "瑞稀", "瑞稀", "미즈키", "ミズキ",
        "Moira", "莫伊拉", "莫伊拉", "모이라", "モイラ",
        "Orisa", "奥丽莎", "歐瑞莎", "오리사", "オリーサ",
        "Pharah", "法老之鹰", "法拉", "파라", "ファラ",
        "Ramattra", "拉玛刹", "拉瑪塔", "라마트라", "ラマットラ",
        "Reaper", "死神", "死神", "리퍼", "リーパー",
        "Reinhardt", "莱因哈特", "萊因哈特", "라인하르트", "ラインハルト",
        "Roadhog", "路霸", "攔路豬", "로드호그", "ロードホッグ",
        "Shion", "死怨", "死怨", "시온", "シオン",
        "Sierra", "西拉", "席艾拉", "시에라", "シエラ",
        "Sigma", "西格玛", "席格馬", "시그마", "シグマ",
        "Sojourn", "索杰恩", "索潔恩", "소전", "ソジョーン",
        "Soldier: 76", "士兵：76", "士兵76", "솔저: 76", "ソルジャー76",
        "Sombra", "黑影", "駭影", "솜브라", "ソンブラ",
        "Symmetra", "秩序之光", "辛梅塔", "시메트라", "シンメトラ",
        "Torbjörn", "托比昂", "托比昂", "토르비욘", "トールビョーン",
        "Tracer", "猎空", "閃光", "트레이서", "トレーサー",
        "Vendetta", "斩仇", "宿怨", "벤데타", "ヴェンデッタ",
        "Venture", "探奇", "無畏", "벤처", "ベンチャー",
        "Widowmaker", "黑百合", "奪命女", "위도우메이커", "ウィドウメイカー",
        "Winston", "温斯顿", "溫斯頓", "윈스턴", "ウィンストン",
        "Wrecking Ball", "破坏球", "火爆鋼球", "레킹볼", "レッキング・ボール",
        "Wuyang", "无漾", "無漾", "우양", "ウーヤン",
        "Zarya", "查莉娅", "札莉雅", "자리야", "ザリア",
        "Zenyatta", "禅雅塔", "禪亞塔", "젠야타", "ゼニヤッタ",
        // Common unaccented and punctuation OCR spellings of official names.
        "Lucio", "Torbjorn",
        "Soldier 76", "Soldier:76", "士兵:76", "士兵: 76", "士兵 76", "솔저 76", "솔저:76",
        "D Va", "DVA", "WreckingBall", "JunkerQueen", "JetpackCat",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal static bool Contains(string name) => Names.Contains(name);
    internal static IEnumerable<string> LatinSpellings => Names.Where(name => char.IsAsciiLetter(name[0]));
}
