using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using OwTranslator.Core.Models;

namespace OwTranslator.Core.Storage;

/// <summary>
/// Validates and atomically imports/exports custom tactical quick-callout lists (UTF-8 JSON).
/// </summary>
public static class QuickCalloutStore
{
    public const int MaxImportBytes = 64 * 1024;

    private static readonly JsonSerializerOptions ImportOptions = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    private sealed record CalloutBundle(int Version, string[] QuickCallouts);

    public static ImmutableArray<string> ValidateAndNormalize(IEnumerable<string> phrases)
    {
        ArgumentNullException.ThrowIfNull(phrases);
        var builder = ImmutableArray.CreateBuilder<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string raw in phrases)
        {
            if (raw is null) throw new ArgumentException("Callout phrase cannot be null.");
            string trimmed = raw.Trim();
            if (trimmed.Length == 0 || trimmed.Length > AppConfig.MaxCalloutLength ||
                trimmed.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
                throw new ArgumentException("Invalid tactical callout phrase.");
            if (!seen.Add(trimmed))
                throw new ArgumentException("Duplicate tactical callout phrase.");
            builder.Add(trimmed);
            if (builder.Count > AppConfig.MaxQuickCallouts)
                throw new ArgumentException("Too many tactical callout phrases.");
        }
        return builder.ToImmutable();
    }

    public static ImmutableArray<string> Import(string inputPath)
    {
        using var input = File.OpenRead(inputPath);
        if (input.Length > MaxImportBytes)
            throw new InvalidDataException("Quick callout import exceeds the 64 KiB limit.");
        byte[] bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1)
            throw new InvalidDataException("Quick callout file changed during reading.");

        ReadOnlySpan<byte> json = bytes.AsSpan();
        if (json.StartsWith<byte>([0xef, 0xbb, 0xbf])) json = json[3..];
        var reader = new Utf8JsonReader(json);
        if (!reader.Read()) throw new JsonException("Empty quick callout file.");

        string[] rawPhrases;
        if (reader.TokenType == JsonTokenType.StartArray)
        {
            rawPhrases = JsonSerializer.Deserialize<string[]>(json, ImportOptions)
                ?? throw new JsonException("Invalid quick callout array.");
        }
        else
        {
            var bundle = JsonSerializer.Deserialize<CalloutBundle>(json, ImportOptions);
            if (bundle is not { Version: 1, QuickCallouts: not null })
                throw new JsonException("Invalid quick callout bundle.");
            rawPhrases = bundle.QuickCallouts;
        }
        return ValidateAndNormalize(rawPhrases);
    }

    public static int Export(string outputPath, IReadOnlyList<string> callouts,
        string?[]? managedFiles = null, string? managedDirectory = null)
    {
        var normalized = ValidateAndNormalize(callouts);
        string resolved = AtomicJsonFile.ValidateExportPath(outputPath, managedFiles ?? [], managedDirectory);
        AtomicJsonFile.Write(resolved, new CalloutBundle(1, [.. normalized]), MaxImportBytes);
        return normalized.Length;
    }
}
