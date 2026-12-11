namespace OwTranslator.Core.Models;

public enum TranslationMode { Free, Ai, LocalOnly }
public enum OcrEngineMode { Auto, OneOcr, WindowsOcr }
public enum OverlayPosition { Above, Below }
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
    public FilterSettings Filters { get; init; } = new();
    public TranslationMode TranslationMode { get; init; } = TranslationMode.Free;
    public OcrEngineMode OcrEngineMode { get; init; } = OcrEngineMode.Auto;
    public OverlayPosition OverlayPosition { get; init; } = OverlayPosition.Above;
    public ProxyConfig Proxy { get; init; } = new();
    public bool AllowAiFallback { get; init; } = true;
    public bool EnableGoogleFallback { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string ApiBaseUrl { get; init; } = DefaultApiBaseUrl;
    public string Model { get; init; } = "deepseek-flash";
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
    public int IdleFadeSeconds { get; init; } = 12;
    public HotkeySettings Hotkeys { get; init; } = new();
    public CaptureAnchor? CaptureAnchor { get; init; }
    public RectI? DemoCaptureRect { get; init; }
    public bool HasAcceptedPrivacyNotice { get; init; }
    public bool DemoMode { get; init; }
    public AppTheme Theme { get; init; } = AppTheme.Dark;
    public System.Collections.Immutable.ImmutableArray<string> OcrLanguagePriority { get; init; } =
        ["en-US", "ko-KR", "ja-JP", "zh-Hans-CN"];

    public override string ToString() => $"OW Translator configuration ({TranslationMode})";
}

public sealed record HotkeySettings(string Reply = "F6", string Calibrate = "F7",
    string Pause = "F8", string ToggleOverlay = "F9");

/// <summary>Physical pixels relative to the client area at calibration time.</summary>
public sealed record CaptureAnchor(int X, int Y, int Width, int Height, int ClientWidth, int ClientHeight);

/// <summary>Absolute physical desktop pixels. Origins can be negative.</summary>
public sealed record RectI(int X, int Y, int Width, int Height);
