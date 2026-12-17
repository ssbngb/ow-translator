using System.Reflection;

namespace OwTranslator.App.Updates;

internal static class AppRelease
{
    private static readonly Assembly Assembly = typeof(AppRelease).Assembly;
    internal static string CurrentVersion { get; } =
        Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "unknown";
    internal static string CurrentReleaseTag { get; } = Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(attribute => attribute.Key == "GitHubReleaseTag")?.Value ?? $"v{CurrentVersion}";
}
