namespace OwTranslator.Core.Models;

public enum ChatChannel { Unknown, Team, All, Group, Whisper, SystemAlert }
public enum DetectedLanguage { Unknown, Chinese, English, Korean, Japanese, Mixed }
public enum MessageStatus
{
    Pending, Translated, SkippedLocal, SuppressedSelfEcho, Failed, Cancelled, Expired, DroppedBackpressure
}

public sealed record OcrLine(string Text, RectD BBox,
    ChatChannel Channel = ChatChannel.Unknown, double ChannelConfidence = 0.0)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public OcrNativeGeometry? NativeGeometry { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public RectD RawBox => BBox;
    [System.Text.Json.Serialization.JsonIgnore]
    public RectD? InkBox { get; init; }
    // A tied vote and an empty sampling area also report Unknown/0, but neither is neutral text.
    internal bool InconclusiveColorSample { get; init; }
}

public sealed record OcrNativeGeometry(float X1, float Y1, float X2, float Y2,
    float X3, float Y3, float X4, float Y4, int ImageWidth, int ImageHeight);

public sealed record ParsedMessage(string? SenderName, string Body, ChatChannel Channel,
    DetectedLanguage SourceLang, MessageStatus Status = MessageStatus.Pending)
{
    internal bool IsAiContextEligible { get; init; }
    public DetectedLanguage PrimaryLanguage { get; init; } = DetectedLanguage.Unknown;
    public bool MayUseAsContext => IsAiContextEligible;
    public bool MayTranslateRemotely { get; init; }
    internal RectD PlayerRowAnchor { get; init; }
    internal RectD ClosingBracketResidualAnchor { get; init; }
    internal bool AllowLocalGlossary { get; init; }
    internal bool HasWrappedBody { get; init; }
}

public sealed record ChatMessage(long Seq, string? SenderName, string Body, ChatChannel Channel,
    DetectedLanguage SourceLang, long FirstObservedAtMs, long TimelineEpoch,
    MessageStatus Status = MessageStatus.Pending, string? TranslatedText = null)
{
    internal decimal? RecoveredPosition { get; init; }
    internal (decimal Position, long Seq) DisplayOrder => (RecoveredPosition ?? Seq, Seq);
    internal bool IsAiContextEligible { get; init; }
    public DetectedLanguage PrimaryLanguage { get; init; } = DetectedLanguage.Unknown;
    public bool MayUseAsContext => IsAiContextEligible;
    public bool MayTranslateRemotely { get; init; }
}

public sealed record TranslationHistoryEntry(ChatMessage Message, DateTimeOffset ObservedAt);

public sealed record CommitResult(ChatMessage Message, bool SuppressAutoTargetLangUpdate = false,
    string? SuggestedDisplayName = null);
