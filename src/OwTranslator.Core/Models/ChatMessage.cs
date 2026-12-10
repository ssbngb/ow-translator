namespace OwTranslator.Core.Models;

public enum ChatChannel { Unknown, Team, All, Group, Whisper, SystemAlert }
public enum DetectedLanguage { Unknown, Chinese, English, Korean, Japanese, Mixed }
public enum MessageStatus
{
    Pending, Translated, SkippedLocal, SuppressedSelfEcho, Failed, Cancelled, Expired, DroppedBackpressure
}

public sealed record OcrLine(string Text, RectD BBox,
    ChatChannel Channel = ChatChannel.Unknown, double ChannelConfidence = 0.0);

public sealed record ParsedMessage(string? SenderName, string Body, ChatChannel Channel,
    DetectedLanguage SourceLang, MessageStatus Status = MessageStatus.Pending);

public sealed record ChatMessage(long Seq, string? SenderName, string Body, ChatChannel Channel,
    DetectedLanguage SourceLang, long FirstObservedAtMs, long TimelineEpoch,
    MessageStatus Status = MessageStatus.Pending, string? TranslatedText = null);

public sealed record CommitResult(ChatMessage Message, bool SuppressAutoTargetLangUpdate = false,
    string? SuggestedDisplayName = null);
