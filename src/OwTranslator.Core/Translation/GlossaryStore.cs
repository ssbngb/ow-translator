using System.Text.Json;
using OwTranslator.Core.Models;
using OwTranslator.Core.Storage;

namespace OwTranslator.Core.Translation;

public sealed class GlossaryStore
{
    public const int MaxImportBytes = 2 * 1024 * 1024;
    public const int MaxEntries = 20_000, MaxSourceLength = 128, MaxTranslationLength = 256;
    internal string? FilePath => path;

    private static readonly JsonSerializerOptions ImportOptions = new()
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };
    internal static readonly DetectedLanguage[] Languages =
        [DetectedLanguage.English, DetectedLanguage.Chinese, DetectedLanguage.Korean, DetectedLanguage.Japanese];
    private static readonly Lazy<GlossaryEngine> BuiltIn = new(LoadBuiltIn);
    private readonly object sync = new();
    private readonly string? path;
    private GlossaryEngine snapshot;
    private sealed record SavedGlossary(GlossaryEntry[] Entries);

    /// <param name="path">Optional location for an edited dictionary. Omit for a session-only store.</param>
    public GlossaryStore(string? path = null)
    {
        this.path = path is null ? null : Path.GetFullPath(path);
        snapshot = BuiltIn.Value;
        if (this.path is null) return;
        byte[]? original = null;
        try
        {
            original = File.ReadAllBytes(this.path);
            using var json = JsonDocument.Parse(original);
            bool legacy = json.RootElement.ValueKind == JsonValueKind.Array;
            var saved = (legacy ? json.RootElement.Deserialize<GlossaryEntry[]>() :
                json.RootElement.Deserialize<SavedGlossary>()?.Entries) ?? throw new JsonException("Invalid glossary.");
            HashSet<GlossaryEngine.Key> keys = [];
            foreach (var entry in saved)
            {
                Validate(entry);
                if (!keys.Add(GlossaryEngine.GetKey(entry.Source, entry.SourceLang, entry.TargetLang)))
                    throw new JsonException("Duplicate glossary entry.");
            }
            var newCallouts = legacy ? BuiltIn.Value.Entries.Where(entry =>
                entry.SourceLang == DetectedLanguage.Chinese && AppConfig.DefaultQuickCallouts.Contains(entry.Source) &&
                keys.Add(EntryKey(entry))) : [];
            snapshot = BuildSnapshot(saved.Concat(newCallouts));
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidDataException)
        {
            string backup = AtomicJsonFile.Quarantine(this.path, original!);
            RecoveryNotice = $"自定义词典损坏，已备份为 {backup}，并恢复内置词典。";
        }
        finally
        {
            if (original != null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(original);
        }
    }

    public string? RecoveryNotice { get; }
    public GlossaryEngine Snapshot => Volatile.Read(ref snapshot);

    public void Upsert(GlossaryEntry entry)
    {
        Validate(entry);
        var key = GlossaryEngine.GetKey(entry.Source, entry.SourceLang, entry.TargetLang);
        lock (sync)
        {
            Publish(snapshot.Entries.Where(e => GlossaryEngine.GetKey(e.Source, e.SourceLang, e.TargetLang) != key)
                .Append(entry with { Source = entry.Source.Trim(), Translation = entry.Translation.Trim() }));
        }
    }

    public bool Remove(string text, DetectedLanguage source, DetectedLanguage target)
    {
        var key = GlossaryEngine.GetKey(text, source, target);
        lock (sync)
        {
            var remaining = snapshot.Entries.Where(e => GlossaryEngine.GetKey(e.Source, e.SourceLang, e.TargetLang) != key).ToArray();
            if (remaining.Length == snapshot.Entries.Count) return false;
            Publish(remaining);
            return true;
        }
    }

    private sealed record RemovedKey(string Source, DetectedLanguage SourceLang, DetectedLanguage TargetLang);
    private sealed record Patch(int Version, GlossaryEntry[] Upserts, RemovedKey[] RemovedKeys);

    public int Import(string inputPath) => Import(inputPath, false);

    public int Import(string inputPath, bool applyRemovals)
    {
        using var input = File.OpenRead(inputPath);
        if (input.Length > MaxImportBytes) throw new InvalidDataException("Glossary import exceeds the size limit.");
        byte[] bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw new InvalidDataException("Glossary import changed during reading.");
        ReadOnlySpan<byte> json = bytes.AsSpan();
        if (json.StartsWith<byte>([0xef, 0xbb, 0xbf])) json = json[3..];
        var reader = new Utf8JsonReader(json);
        if (!reader.Read()) throw new JsonException();
        RemovedKey[] removed = [];
        GlossaryEntry[] imported;
        if (reader.TokenType == JsonTokenType.StartArray)
            imported = JsonSerializer.Deserialize<GlossaryEntry[]>(json, ImportOptions) ?? throw new JsonException();
        else
        {
            var patch = JsonSerializer.Deserialize<Patch>(json, ImportOptions);
            if (patch is not { Version: 1, Upserts: not null, RemovedKeys: not null })
                throw new JsonException("Invalid glossary patch.");
            imported = patch.Upserts;
            removed = patch.RemovedKeys;
        }
        Dictionary<GlossaryEngine.Key, GlossaryEntry> updates = [];
        foreach (var entry in imported)
        {
            Validate(entry);
            var trimmed = entry with { Source = entry.Source.Trim(), Translation = entry.Translation.Trim() };
            if (!updates.TryAdd(EntryKey(trimmed), trimmed)) throw new JsonException("Duplicate glossary entry.");
        }
        HashSet<GlossaryEngine.Key> removals = [];
        if (removed.Length > 0)
        {
            var defaults = BuiltIn.Value.Entries.Select(EntryKey).ToHashSet();
            foreach (var item in removed)
            {
                if (item == null || string.IsNullOrWhiteSpace(item.Source) || item.Source.Length > MaxSourceLength)
                    throw new JsonException("Invalid removal.");
                var key = GlossaryEngine.GetKey(item.Source, item.SourceLang, item.TargetLang);
                if (!defaults.Contains(key) || updates.ContainsKey(key) || !removals.Add(key))
                    throw new JsonException("Invalid removal.");
            }
        }
        if (!applyRemovals) removals.Clear();
        if (updates.Count + removals.Count == 0) return 0;
        lock (sync)
            Publish(snapshot.Entries.Where(entry => !updates.ContainsKey(EntryKey(entry)) &&
                !removals.Contains(EntryKey(entry))).Concat(updates.Values));
        return updates.Count + removals.Count;
    }

    public int Export(string outputPath, bool changesOnly)
    {
        outputPath = AtomicJsonFile.ValidateExportPath(outputPath, [path]);
        var entries = Snapshot.Entries;
        if (changesOnly)
        {
            var defaults = BuiltIn.Value.Entries.ToDictionary(EntryKey);
            var present = entries.Select(EntryKey).ToHashSet();
            var removed = defaults.Where(pair => !present.Contains(pair.Key))
                .Select(pair => new RemovedKey(pair.Value.Source, pair.Value.SourceLang, pair.Value.TargetLang)).ToArray();
            var updates = entries.Where(entry => !defaults.TryGetValue(EntryKey(entry), out var original) ||
                entry != original).ToArray();
            AtomicJsonFile.Write(outputPath, new Patch(1, updates, removed));
            return updates.Length + removed.Length;
        }
        AtomicJsonFile.Write(outputPath, entries);
        return entries.Count;
    }

    public void RestoreDefaults()
    {
        lock (sync) Publish(BuiltIn.Value.Entries);
    }

    public bool RestoreDefaultEntry(string text, DetectedLanguage source, DetectedLanguage target)
    {
        var key = GlossaryEngine.GetKey(text, source, target);
        var original = BuiltIn.Value.Entries.FirstOrDefault(entry => EntryKey(entry) == key);
        if (original == null) return false;
        Upsert(original);
        return true;
    }

    private static GlossaryEngine.Key EntryKey(GlossaryEntry entry) =>
        GlossaryEngine.GetKey(entry.Source, entry.SourceLang, entry.TargetLang);

    private void Publish(IEnumerable<GlossaryEntry> entries)
    {
        var next = BuildSnapshot(entries);
        if (path is not null) AtomicJsonFile.Write(path, new SavedGlossary([.. next.Entries]));
        Volatile.Write(ref snapshot, next);
    }

    private static GlossaryEngine BuildSnapshot(IEnumerable<GlossaryEntry> entries)
    {
        var bounded = entries.Take(MaxEntries + 1).ToArray();
        if (bounded.Length > MaxEntries) throw new InvalidDataException("Glossary exceeds the entry limit.");
        return new GlossaryEngine(bounded);
    }

    private static void Validate(GlossaryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.Source);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.Translation);
        if (entry.Source.Length > MaxSourceLength || entry.Translation.Length > MaxTranslationLength ||
            entry.Source.Any(char.IsControl) || entry.Translation.Any(char.IsControl))
            throw new ArgumentException("Invalid glossary entry text.");
        if (entry.SourceLang == entry.TargetLang || !Languages.Contains(entry.SourceLang) || !Languages.Contains(entry.TargetLang))
            throw new ArgumentException("A glossary entry requires two distinct supported languages.");
    }

    private static GlossaryEngine LoadBuiltIn()
    {
        using var stream = typeof(GlossaryStore).Assembly.GetManifestResourceStream("OwTranslator.Glossary")
            ?? throw new InvalidOperationException("The embedded glossary is missing.");
        var concepts = JsonSerializer.Deserialize<Dictionary<string,string[]>[]>(stream)!;
        Dictionary<GlossaryEngine.Key, GlossaryEntry> entries = [];
        foreach (var concept in concepts)
        foreach (var source in Languages)
        foreach (var target in Languages)
        {
            if (source == target) continue;
            string translation = concept[target.ToString()][0];
            foreach (string alias in concept[source.ToString()])
            {
                var key = GlossaryEngine.GetKey(alias, source, target);
                if (!entries.TryAdd(key, new(alias, translation, source, target)))
                    throw new InvalidDataException($"Duplicate glossary alias: {alias} ({source}).");
            }
        }
        return new GlossaryEngine(entries.Values);
    }
}
