using System.Net;
using System.Text;
using System.Text.Json;
using OwTranslator.App.Updates;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class UpdateCheckTests
{
    [Theory]
    [InlineData("0.3.10", "0.3.9", 1)]
    [InlineData("v0.4.0", "0.3.20", 1)]
    [InlineData("0.3.2", "0.3.2-beta", 1)]
    [InlineData("0.3.2-beta.10", "0.3.2-beta.2", 1)]
    [InlineData("0.3.2-rc.1", "0.3.2-beta.9", 1)]
    [InlineData("0.3.2-beta", "0.3.2-beta.1", -1)]
    [InlineData("0.3.2-1", "0.3.2-alpha", -1)]
    [InlineData("0.3.2-beta+abc123", "v0.3.2-beta+other", 0)]
    [InlineData("0.3.2", "0.3.2", 0)]
    public void VersionsUseSemanticOrdering(string left, string right, int expected)
    {
        Assert.True(ReleaseVersion.TryParse(left, out var a));
        Assert.True(ReleaseVersion.TryParse(right, out var b));
        Assert.Equal(expected, Math.Sign(a!.CompareTo(b)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("latest")]
    [InlineData("0.3")]
    [InlineData("0.3.2.0")]
    [InlineData("0.03.2")]
    [InlineData("0.3.2-beta.01")]
    [InlineData("0.3.2\n")]
    [InlineData("0.3.2/evil")]
    public void InvalidVersionsCannotBecomeUpdates(string? version) =>
        Assert.False(ReleaseVersion.TryParse(version, out _));

    [Fact]
    public async Task ChoosesHighestPublishedVersionAndUsesOnlyTheProjectReleasePage()
    {
        using var client = Client((request, _) =>
        {
            Assert.Equal("https://api.github.com/repos/ssbngb/ow-translator/releases?per_page=100&page=1", request.RequestUri!.AbsoluteUri);
            Assert.Contains("OWTranslator/", request.Headers.UserAgent.ToString());
            Assert.Contains("application/vnd.github+json", request.Headers.Accept.ToString());
            Assert.Equal("2022-11-28", Assert.Single(request.Headers.GetValues("X-GitHub-Api-Version")));
            Assert.Null(request.Headers.Authorization);
            Assert.Null(request.Content);
            return Task.FromResult(Json("[" + string.Join(",",
                Release("v0.3.9"), Release("v0.3.20", draft: true), Release("v0.3.10", url: "file:///C:/unsafe.exe"),
                Release("nightly"), Release("v0.4.0-beta", prerelease: true)) + "]"));
        });
        var result = await new GitHubUpdateChecker(client, "v0.3.2").CheckAsync(default);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.Equal("v0.3.10", result.Release!.Tag);
        Assert.Equal("https://github.com/ssbngb/ow-translator/releases/tag/v0.3.10", result.Release.PageUri.AbsoluteUri);
        Assert.Equal("release notes", result.Release.Notes);
    }

    [Theory]
    [InlineData("v0.3.2", false, UpdateCheckStatus.UpToDate)]
    [InlineData("v0.3.1", false, UpdateCheckStatus.UpToDate)]
    [InlineData("v0.3.3-beta.1", false, UpdateCheckStatus.NoReleases)]
    [InlineData("v0.3.3-beta.1", true, UpdateCheckStatus.UpdateAvailable)]
    public async Task SameOrOlderReleaseDoesNotPromptAndBetaChannelIsExplicit(
        string tag, bool includePrereleases, object expected)
    {
        // This repository publishes Beta builds under numeric tags such as v0.3.2.
        using var client = Client((_, _) => Task.FromResult(Json("[" + Release(tag, prerelease: tag.Contains('-')) + "]")));
        var result = await new GitHubUpdateChecker(client, "v0.3.2", includePrereleases).CheckAsync(default);
        Assert.Equal((UpdateCheckStatus)expected, result.Status);
    }

    [Fact]
    public async Task PrereleaseInTagCannotEnterStableChannelWhenGithubFlagIsFalse()
    {
        using var client = Client((_, _) => Task.FromResult(Json("[" + Release("v0.4.0-beta") + "]")));
        Assert.Equal(UpdateCheckStatus.NoReleases,
            (await new GitHubUpdateChecker(client, "v0.3.2").CheckAsync(default)).Status);
    }

    [Fact]
    public async Task InstalledBetaBuildUsesItsPublishedNumericTag()
    {
        string tag = "v" + AppRelease.CurrentVersion.Split('-')[0];
        Assert.Equal(tag, AppRelease.CurrentReleaseTag);
        using var client = Client((_, _) => Task.FromResult(Json("[" + Release(tag) + "]")));
        var result = await new GitHubUpdateChecker(client, AppRelease.CurrentReleaseTag, includePrereleases: true).CheckAsync(default);
        Assert.Equal(UpdateCheckStatus.UpToDate, result.Status);
    }

    [Fact]
    public async Task CancellationDuringAnActiveRequestStillCancels()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = Client(async (_, ct) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        });
        using var cancellation = new CancellationTokenSource();
        var check = new GitHubUpdateChecker(client, "v0.3.2").CheckAsync(cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check);
    }

    [Fact]
    public async Task InvalidInstalledVersionDoesNotSendARequest()
    {
        using var client = Client((_, _) => throw new InvalidOperationException("Must not send without a valid version."));
        var result = await new GitHubUpdateChecker(client, "unknown").CheckAsync(default);
        Assert.Equal(UpdateCheckFailure.InvalidCurrentVersion, result.Failure);
    }

    [Fact]
    public async Task ReleaseNotesAreBoundedButTheFullReleaseRemainsAccessible()
    {
        using var client = Client((_, _) => Task.FromResult(Json("[" + Release("v0.3.3", notes: new string('x', 15000)) + "]")));
        var result = await new GitHubUpdateChecker(client, "v0.3.2").CheckAsync(default);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.InRange(result.Release!.Notes.Length, 12000, 12200);
        Assert.Equal("https://github.com/ssbngb/ow-translator/releases/tag/v0.3.3", result.Release.PageUri.AbsoluteUri);
    }

    [Fact]
    public async Task FollowsPaginationWithoutTrustingTheReturnedNextUrl()
    {
        int requests = 0;
        using var client = Client((request, _) =>
        {
            requests++;
            if (requests == 1)
            {
                var response = Json("[" + Release("v0.3.4") + "]");
                response.Headers.TryAddWithoutValidation("Link", "<https://untrusted.invalid/>; rel=\"next\"");
                return Task.FromResult(response);
            }
            Assert.Equal("https://api.github.com/repos/ssbngb/ow-translator/releases?per_page=100&page=2", request.RequestUri!.AbsoluteUri);
            return Task.FromResult(Json("[" + Release("v0.3.8") + "]"));
        });
        var result = await new GitHubUpdateChecker(client, "v0.3.2").CheckAsync(default);
        Assert.Equal("v0.3.8", result.Release!.Tag);
        Assert.Equal(2, requests);
    }

    [Theory]
    [InlineData(403, UpdateCheckFailure.RateLimited)]
    [InlineData(429, UpdateCheckFailure.RateLimited)]
    [InlineData(404, UpdateCheckFailure.Http)]
    [InlineData(500, UpdateCheckFailure.Http)]
    public async Task HttpErrorsReturnAnActionableFailure(int status, object expected)
    {
        using var client = Client((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)));
        var result = await new GitHubUpdateChecker(client, "v0.3.2").CheckAsync(default);
        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Equal((UpdateCheckFailure)expected, result.Failure);
        Assert.Null(result.Release);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("[{}]")]
    [InlineData("[{\"tag_name\":\"v0.4.0\",\"draft\":false,\"prerelease\":false,\"body\":42}]")]
    public async Task MalformedResponsesNeverClaimTheApplicationIsCurrent(string json)
    {
        using var client = Client((_, _) => Task.FromResult(Json(json)));
        var result = await new GitHubUpdateChecker(client, "v0.3.2").CheckAsync(default);
        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Equal(UpdateCheckFailure.InvalidResponse, result.Failure);
    }

    [Fact]
    public async Task NoPublishedReleasesIsDifferentFromAFailedCheck()
    {
        using var client = Client((_, _) => Task.FromResult(Json("[]")));
        Assert.Equal(UpdateCheckStatus.NoReleases,
            (await new GitHubUpdateChecker(client, "v0.3.2").CheckAsync(default)).Status);
    }

    [Fact]
    public async Task NetworkFailureDoesNotLeakResponseOrExceptionDetails()
    {
        using var client = Client((_, _) => throw new HttpRequestException("private-proxy-secret"));
        var result = await new GitHubUpdateChecker(client, "v0.3.2").CheckAsync(default);
        Assert.Equal(UpdateCheckFailure.Network, result.Failure);
        Assert.DoesNotContain("private-proxy-secret", result.ToString());
    }

    [Fact]
    public async Task TimeoutIsReportedAndCallerCancellationStillCancels()
    {
        using var client = Client(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        });
        var checker = new GitHubUpdateChecker(client, "v0.3.2", timeout: TimeSpan.FromMilliseconds(50));
        Assert.Equal(UpdateCheckFailure.Timeout, (await checker.CheckAsync(default)).Failure);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => checker.CheckAsync(cancellation.Token));
    }

    [Fact]
    public async Task ExcessivelyLargeResponseIsRejected()
    {
        using var client = Client((_, _) => Task.FromResult(Json("[" + Release("v0.3.4", notes: new string('x', 2 * 1024 * 1024)) + "]")));
        Assert.Equal(UpdateCheckFailure.InvalidResponse,
            (await new GitHubUpdateChecker(client, "v0.3.2").CheckAsync(default)).Failure);
    }

    private static string Release(string tag, bool draft = false, bool prerelease = false,
        string url = "https://github.com/ssbngb/ow-translator/releases/tag/unused", string notes = "release notes") =>
        JsonSerializer.Serialize(new { tag_name = tag, draft, prerelease, html_url = url, body = notes, name = tag });

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private static HttpClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) => new(new Handler(send));

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
