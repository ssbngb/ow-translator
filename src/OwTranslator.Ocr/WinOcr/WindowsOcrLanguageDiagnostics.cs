namespace OwTranslator.Ocr.WinOcr;

public sealed record WindowsOcrLanguageCoverage(
    IReadOnlyList<string> MissingInstalled,
    IReadOnlyList<string> InactiveInstalled)
{
    public bool HasGap => MissingInstalled.Count > 0 || InactiveInstalled.Count > 0;

    public string? DashboardBadge => MissingInstalled.Count > 0 ? "· 缺语言包" :
        InactiveInstalled.Count > 0 ? "· 语言不全" : null;

    public string? DashboardSummary => MissingInstalled.Count > 0
        ? $"缺少{string.Join("、", MissingInstalled)} OCR 语言包，对应语言无法识别"
        : InactiveInstalled.Count > 0
            ? $"{string.Join("、", InactiveInstalled)}未在前 3 优先级，当前不会启用"
            : null;

    public string? SettingsWarning => MissingInstalled.Count > 0
        ? $"使用 Windows OCR 时缺少{string.Join("、", MissingInstalled)}语言包，对应外语将无法识别。请在 Windows「语言选项」安装对应语言的“光学字符识别（OCR）”功能后点击「刷新」。"
        : InactiveInstalled.Count > 0
            ? $"使用 Windows OCR 时{string.Join("、", InactiveInstalled)}已安装但未排在前 3 优先级，当前不会启用。可调整右侧顺序并点击「应用」。"
            : null;
}

public static class WindowsOcrLanguageDiagnostics
{
    private static readonly (string Subtag, string DisplayName)[] CoreForeignLanguages =
    [
        ("en", "英语"),
        ("ko", "韩语"),
        ("ja", "日语")
    ];

    public static WindowsOcrLanguageCoverage Inspect(
        IEnumerable<string> availableLanguages,
        IEnumerable<string> activeLanguages)
    {
        ArgumentNullException.ThrowIfNull(availableLanguages);
        ArgumentNullException.ThrowIfNull(activeLanguages);

        var installed = ExtractPrimarySubtags(availableLanguages);
        var active = ExtractPrimarySubtags(activeLanguages);
        var missing = new List<string>(CoreForeignLanguages.Length);
        var inactive = new List<string>(CoreForeignLanguages.Length);
        foreach (var (subtag, name) in CoreForeignLanguages)
        {
            if (!installed.Contains(subtag)) missing.Add(name);
            else if (!active.Contains(subtag)) inactive.Add(name);
        }
        return new(missing, inactive);
    }

    private static HashSet<string> ExtractPrimarySubtags(IEnumerable<string> tags)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in tags)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var span = raw.AsSpan().Trim();
            int sep = span.IndexOfAny('-', '_');
            string subtag = (sep >= 0 ? span[..sep] : span).ToString();
            if (subtag.Length > 0) result.Add(subtag);
        }
        return result;
    }
}
