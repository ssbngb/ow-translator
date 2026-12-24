using System.Collections.Immutable;
using System.Globalization;

namespace OwTranslator.Core.Models;

public enum TranslationMode { Free, Ai, LocalOnly }
public enum OcrEngineMode { Auto, OneOcr, WindowsOcr, RapidOcr }
public enum OverlayPosition { Above, Below, Right, Left }
public enum ForegroundState { GameForeground, ReplyBarForeground, ExternalForeground }
public enum ProxyMode { Direct, System, Http, Socks5 }
public enum AppTheme { Dark, Light }

public sealed record ProxyConfig(ProxyMode Mode = ProxyMode.Direct, Uri? Address = null);
public sealed record GlossaryEntry(string Source, string Translation,
    DetectedLanguage SourceLang, DetectedLanguage TargetLang, bool ProtectInline = false);

public sealed record FilterSettings
{
    public bool EnableSystemFilter { get; init; } = true;
    public bool EnableTeam { get; init; } = true;
    public bool EnableAll { get; init; } = true;
    public bool EnableGroup { get; init; } = true;
    public bool EnableWhisper { get; init; } = true;
    public bool EnableSelfEchoFilter { get; init; } = true;
    public string? DisplayName { get; init; }
    public double HighChannelConfidence { get; init; } = 0.8;

    public bool IsChannelEnabled(ChatChannel channel) => channel switch
    {
        ChatChannel.Team => EnableTeam,
        ChatChannel.All => EnableAll,
        ChatChannel.Group => EnableGroup,
        ChatChannel.Whisper => EnableWhisper,
        ChatChannel.Unknown or ChatChannel.SystemAlert => true,
        _ => false
    };
}

public sealed record AppConfig
{
    public const string DefaultApiBaseUrl = "https://api.deepseek.com";
    public const string DefaultAiModel = "deepseek-flash";
    public const int MinAiTimeoutMs = 1500, MaxAiTimeoutMs = 8000, DefaultAiTimeoutMs = 5000;
    public const int MaxCaptureAnchors = 16;
    public const int MaxQuickCallouts = 12, MaxCalloutLength = 48;
    public static ImmutableArray<string> DefaultQuickCallouts { get; } =
        ["集火后排", "需要治疗", "等大招一起进", "注意绕后", "抱歉我的", "打得好"];
    public FilterSettings Filters { get; init; } = new();
    public TranslationMode TranslationMode { get; init; } = TranslationMode.Free;
    public OcrEngineMode OcrEngineMode { get; init; } = OcrEngineMode.Auto;
    public OverlayPosition OverlayPosition { get; init; } = OverlayPosition.Above;
    public ProxyConfig Proxy { get; init; } = new();
    public bool AllowAiFallback { get; init; } = true;
    public bool EnableGoogleFallback { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string ApiBaseUrl { get; init; } = DefaultApiBaseUrl;
    public string Model { get; init; } = DefaultAiModel;
    public int AiTimeoutMs { get; init; } = DefaultAiTimeoutMs;
    public bool EnableAiContext { get; init; } = true;
    [System.Text.Json.Serialization.JsonIgnore]
    public string ApiKey { get; init; } = "";
    internal string? UnreadableApiKey { get; init; }
    internal string? UnreadableApiBaseUrl { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasUnreadableApiKey => UnreadableApiKey != null;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasUnreadableApiBaseUrl => UnreadableApiBaseUrl != null;

    public AppConfig WithApiKey(string key) => this with { ApiKey = key, UnreadableApiKey = null };
    public AppConfig WithApiBaseUrl(string url) => this with { ApiBaseUrl = url, UnreadableApiBaseUrl = null };
    public bool DisableDeepSeekThinking { get; init; } = true;
    public int MaxVisibleLines { get; init; } = 5;
    public double OverlayGapDip { get; init; } = 8;
    public double FontSizeDip { get; init; } = 16;
    public double OverlayOpacity { get; init; } = 0.9;
    public bool OverlayCompactWidth { get; init; } = true;
    public double OverlayMaxWidthDip { get; init; } = 420;
    public bool ShowOriginalInOverlay { get; init; }
    public int IdleFadeSeconds { get; init; } = 12;
    public HotkeySettings Hotkeys { get; init; } = new();
    public CaptureAnchor? CaptureAnchor { get; init; }
    public ImmutableDictionary<string, CaptureAnchor> CaptureAnchors { get; init; } =
        ImmutableDictionary<string, CaptureAnchor>.Empty;
    public bool ReplyConfirmBeforeCopy { get; init; }
    public bool ShowQuickCallouts { get; init; } = true;
    public ImmutableArray<string> QuickCallouts { get; init; } = DefaultQuickCallouts;
    public bool LaunchAtStartup { get; init; }
    public bool StartMinimizedToTray { get; init; }
    public bool CheckUpdatesOnStartup { get; init; } = true;
    public bool AutoMonitorOnGameLaunch { get; init; }
    public RectI? DemoCaptureRect { get; init; }
    public bool HasAcceptedPrivacyNotice { get; init; }
    public bool DemoMode { get; init; }
    public AppTheme Theme { get; init; } = AppTheme.Dark;
    public ImmutableArray<string> OcrLanguagePriority { get; init; } =
        ["en-US", "ko-KR", "ja-JP", "zh-Hans-CN"];

    public CaptureAnchor? FindCaptureAnchor(int width, int height) =>
        CaptureAnchors.GetValueOrDefault(OwTranslator.Core.Models.CaptureAnchor.SizeKey(width, height)) ??
        (CaptureAnchor is { } legacy && legacy.ClientWidth == width && legacy.ClientHeight == height ? legacy : null);

    public AppConfig WithCaptureAnchor(CaptureAnchor anchor) => this with
    {
        CaptureAnchor = anchor,
        CaptureAnchors = LimitCaptureAnchors(CaptureAnchors.SetItem(anchor.Key, anchor), anchor.Key)
    };

    internal static ImmutableDictionary<string, CaptureAnchor> LimitCaptureAnchors(
        ImmutableDictionary<string, CaptureAnchor> anchors, string? preferredKey)
    {
        if (anchors.Count <= MaxCaptureAnchors) return anchors;
        return anchors.OrderByDescending(entry => entry.Key == preferredKey)
            .ThenBy(entry => entry.Key, StringComparer.Ordinal).Take(MaxCaptureAnchors).ToImmutableDictionary();
    }

    public override string ToString() => $"OW Translator configuration ({TranslationMode})";
}

public sealed record HotkeySettings(string Reply = "F5", string Calibrate = "F6",
    string Pause = "F7", string ToggleOverlay = "F8");

/// <summary>Physical pixels relative to the client area at calibration time.</summary>
public sealed record CaptureAnchor(int X, int Y, int Width, int Height, int ClientWidth, int ClientHeight)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string Key => SizeKey(ClientWidth, ClientHeight);

    public static string SizeKey(int width, int height) => string.Create(CultureInfo.InvariantCulture, $"{width}x{height}");
}

/// <summary>Absolute physical desktop pixels. Origins can be negative.</summary>
public sealed record RectI(int X, int Y, int Width, int Height);
