using System.Text.Json.Serialization;

namespace OwTranslator.Ocr.RapidOcr;

public enum RapidOcrPackState { NotInstalled, Installed, Corrupted }

public sealed record RapidOcrPackFileEntry(
    [property: JsonPropertyName("Path")] string Path,
    [property: JsonPropertyName("SHA256")] string SHA256);

public sealed record RapidOcrPackManifest(
    [property: JsonPropertyName("Format")] int Format,
    [property: JsonPropertyName("Version")] string Version,
    [property: JsonPropertyName("Runtime")] string Runtime,
    [property: JsonPropertyName("EntryAssembly")] string EntryAssembly,
    [property: JsonPropertyName("Files")] RapidOcrPackFileEntry[] Files)
{
    public const string FileName = "pack-manifest.json";
    public const string ExpectedRuntime = "win-x64";
    public const string ExpectedEntryAssembly = "OwTranslator.RapidOcrWorker.dll";
    public const string PackAssetName = "OWTranslator-ocr-pack-win-x64.zip";

    public static string DefaultPackDirectory => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OWTranslator", "ocr-pack");

    public static IReadOnlyList<Uri> DefaultDownloadUrls { get; } =
    [
        new Uri($"https://github.com/ssbngb/ow-translator/releases/latest/download/{PackAssetName}")
    ];

    public static IReadOnlyCollection<string> RequiredRuntimeFiles { get; } =
    [
        ExpectedEntryAssembly,
        "Microsoft.ML.OnnxRuntime.dll",
        "runtimes/win-x64/native/onnxruntime.dll"
    ];

    // Pinned official RapidOCR v3.10.0 PP-OCRv5 mobile models & dictionaries.
    public static IReadOnlyDictionary<string, string> PinnedModelHashes { get; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["models/v5/ch_PP-OCRv5_mobile_det.onnx"] = "4d97c44a20d30a81aad087d6a396b08f786c4635742afc391f6621f5c6ae78ae",
            ["models/v5/ch_PP-OCRv5_rec_mobile.onnx"] = "5825fc7ebf84ae7a412be049820b4d86d77620f204a041697b0494669b1742c5",
            ["models/v5/ppocrv5_dict.txt"] = "d1979e9f794c464c0d2e0b70a7fe14dd978e9dc644c0e71f14158cdf8342af1b",
            ["models/v5/korean_PP-OCRv5_rec_mobile.onnx"] = "cd6e2ea50f6943ca7271eb8c56a877a5a90720b7047fe9c41a2e541a25773c9b",
            ["models/v5/ppocrv5_korean_dict.txt"] = "a88071c68c01707489baa79ebe0405b7beb5cca229f4fc94cc3ef992328802d7"
        };
}

public sealed record RapidOcrPackStatus(
    RapidOcrPackState State,
    string DirectoryPath,
    string? Version = null,
    string? Detail = null)
{
    public bool IsInstalled => State == RapidOcrPackState.Installed;
}

public sealed record PackInstallProgress(
    string Stage,
    double? Fraction,
    long BytesReceived = 0,
    long? TotalBytes = null);
