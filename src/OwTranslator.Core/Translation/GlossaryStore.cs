using System.Text.Json;
using OwTranslator.Core.Models;
using OwTranslator.Core.Storage;

namespace OwTranslator.Core.Translation;

public sealed class GlossaryStore
{
    internal static readonly DetectedLanguage[] Languages =
        [DetectedLanguage.English, DetectedLanguage.Chinese, DetectedLanguage.Korean, DetectedLanguage.Japanese];
    private static readonly Lazy<GlossaryEngine> BuiltIn = new(LoadBuiltIn);
    private readonly object sync = new();
    private readonly string? path;
    private GlossaryEngine snapshot;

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
            var saved = JsonSerializer.Deserialize<GlossaryEntry[]>(original) ?? throw new JsonException("Invalid glossary.");
            HashSet<GlossaryEngine.Key> keys = [];
            foreach (var entry in saved)
            {
                Validate(entry);
                if (!keys.Add(GlossaryEngine.GetKey(entry.Source, entry.SourceLang, entry.TargetLang)))
                    throw new JsonException("Duplicate glossary entry.");
            }
            snapshot = new GlossaryEngine(saved);
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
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

    private void Publish(IEnumerable<GlossaryEntry> entries)
    {
        var next = new GlossaryEngine(entries);
        if (path is not null) AtomicJsonFile.Write(path, next.Entries);
        Volatile.Write(ref snapshot, next);
    }

    private static void Validate(GlossaryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.Source);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.Translation);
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

