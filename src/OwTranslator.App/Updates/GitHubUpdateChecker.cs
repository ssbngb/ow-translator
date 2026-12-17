using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using OwTranslator.Core.Models;
using OwTranslator.Core.Translation;

namespace OwTranslator.App.Updates;

internal enum UpdateCheckStatus { UpToDate, UpdateAvailable, NoReleases, Failed }
internal enum UpdateCheckFailure { Network, Timeout, RateLimited, Http, InvalidResponse, InvalidCurrentVersion }
internal sealed record UpdateRelease(string Tag, Uri PageUri, string Notes, bool Prerelease = false);
internal sealed record UpdateCheckResult(UpdateCheckStatus Status, UpdateRelease? Release = null, UpdateCheckFailure? Failure = null);

internal sealed class GitHubUpdateChecker(HttpClient client, string currentReleaseTag,
    bool includePrereleases = false, TimeSpan? timeout = null)
{
    internal static readonly Uri ReleasesPage = new("https://github.com/ssbngb/ow-translator/releases");
    private const string Api = "https://api.github.com/repos/ssbngb/ow-translator/releases";
    private const int MaxResponseBytes = 2 * 1024 * 1024;

    internal static async Task<UpdateCheckResult> CheckCurrentAsync(ProxyConfig proxy, CancellationToken cancellationToken)
    {
        using var http = new HttpClient(ProxyHttpClientFactory.CreateHandler(new Uri(Api), proxy));
        bool beta = ReleaseVersion.TryParse(AppRelease.CurrentVersion, out var version) && version.IsPrerelease;
        return await new GitHubUpdateChecker(http, AppRelease.CurrentReleaseTag, beta)
            .CheckAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ReleaseVersion.TryParse(currentReleaseTag, out var current)) return Failure(UpdateCheckFailure.InvalidCurrentVersion);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(10));
        try
        {
            UpdateRelease? best = null;
            ReleaseVersion? bestVersion = null;
            for (int page = 1; page <= 10; page++)
            {
                // Construct every page locally so a Link header cannot redirect the checker to another host.
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{Api}?per_page=100&page={page}");
                request.Headers.UserAgent.ParseAdd($"OWTranslator/{currentReleaseTag.TrimStart('v', 'V')}");
                request.Headers.Accept.ParseAdd("application/vnd.github+json");
                request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                    return Failure(UpdateCheckFailure.RateLimited);
                if (!response.IsSuccessStatusCode) return Failure(UpdateCheckFailure.Http);
                var bytes = await ReadBoundedAsync(response.Content, deadline.Token).ConfigureAwait(false);
                var releases = JsonSerializer.Deserialize<ReleaseDto[]>(bytes);
                if (releases == null) return Failure(UpdateCheckFailure.InvalidResponse);
                foreach (var release in releases)
                {
                    if (release is null || release.Draft == null || release.Prerelease == null || release.Tag == null)
                        return Failure(UpdateCheckFailure.InvalidResponse);
                    if (release.Draft == true || !ReleaseVersion.TryParse(release.Tag, out var version)) continue;
                    bool prerelease = release.Prerelease == true || version.IsPrerelease;
                    if (prerelease && !includePrereleases) continue;
                    if (bestVersion != null && version.CompareTo(bestVersion) <= 0) continue;
                    bestVersion = version;
                    string notes = release.Body ?? "";
                    if (notes.Length > 12000) notes = notes[..12000] + "\n\n更多内容请前往 GitHub Release 查看。";
                    best = new(release.Tag, new Uri($"{ReleasesPage}/tag/{Uri.EscapeDataString(release.Tag)}"), notes, prerelease);
                }
                bool hasNext = response.Headers.TryGetValues("Link", out var links) &&
                    links.Any(link => link.Contains("rel=\"next\"", StringComparison.Ordinal));
                if (!hasNext) return bestVersion == null ? new(UpdateCheckStatus.NoReleases)
                    : new(bestVersion.CompareTo(current) > 0 ? UpdateCheckStatus.UpdateAvailable : UpdateCheckStatus.UpToDate, best);
            }
            return Failure(UpdateCheckFailure.InvalidResponse);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { return Failure(UpdateCheckFailure.Timeout); }
        catch (HttpRequestException) { return Failure(UpdateCheckFailure.Network); }
        catch (IOException) { return Failure(UpdateCheckFailure.Network); }
        catch (JsonException) { return Failure(UpdateCheckFailure.InvalidResponse); }
        catch (InvalidDataException) { return Failure(UpdateCheckFailure.InvalidResponse); }
    }

    private static UpdateCheckResult Failure(UpdateCheckFailure failure) => new(UpdateCheckStatus.Failed, Failure: failure);

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > MaxResponseBytes) throw new InvalidDataException();
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[8192];
        while (true)
        {
            int count = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (count == 0) return buffer.ToArray();
            if (buffer.Length + count > MaxResponseBytes) throw new InvalidDataException();
            buffer.Write(chunk, 0, count);
        }
    }

    private sealed record ReleaseDto(
        [property: JsonPropertyName("tag_name")] string? Tag,
        [property: JsonPropertyName("draft")] bool? Draft,
        [property: JsonPropertyName("prerelease")] bool? Prerelease,
        [property: JsonPropertyName("body")] string? Body);
}
