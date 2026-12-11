using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using OwTranslator.Core.Models;
using OwTranslator.Core.Translation;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class PolicyGateTests
{
    private static readonly Uri TokenUri = new("https://cn.bing.com/translator");
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) => send(r, ct);
    }

    private sealed class Recorder : ITranslatorDiagnostics
    {
        internal ConcurrentQueue<TranslatorDiagnostic> Entries { get; } = new();
        public void Record(ProviderId provider, TransportErrorKind outcome, TranslatorDiagnostic diagnostic) => Entries.Enqueue(diagnostic);
    }

    private sealed class FailingSink : ITranslatorDiagnostics
    {
        public void Record(ProviderId provider, TransportErrorKind outcome, TranslatorDiagnostic diagnostic) => throw new IOException("Log sink unavailable.");
    }

    private sealed class ReadBarrierHandler(HttpMessageHandler inner, TaskCompletionSource buffering,
        TaskCompletionSource bodyCancelled) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            response.Content = new ReadBarrierContent(response.Content, buffering, bodyCancelled);
            return response;
        }
    }

    private sealed class ReadBarrierContent(HttpContent inner, TaskCompletionSource buffering,
        TaskCompletionSource bodyCancelled) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = inner.Headers.ContentLength ?? 0;
            return inner.Headers.ContentLength.HasValue;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, default);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            try
            {
                using var wire = await inner.ReadAsStreamAsync(ct);
                var first = new byte[1];
                Assert.Equal(1, await wire.ReadAsync(first, ct));
                await stream.WriteAsync(first, ct);
                buffering.TrySetResult();
                await wire.CopyToAsync(stream, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                bodyCancelled.TrySetResult();
                throw;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task LoopbackReturns429BeforeSlowBodyAndCancelsSlowSuccessfulBody()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        string origin = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var log = new Recorder();
        var buffering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bodyCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var gate = new PolicyGate(new() { TranslationMode = TranslationMode.Ai, ApiBaseUrl = origin + "/private-fixture" },
            (uri, proxy) => new ReadBarrierHandler(ProxyHttpClientFactory.CreateHandler(uri, proxy), buffering, bodyCancelled),
            diagnostics: log);
        foreach (int status in new[] { 429, 200 })
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            using var req = new HttpRequestMessage(HttpMethod.Get, origin + "/private-fixture/v1/chat/completions");
            var pending = gate.SendAsync(ProviderId.OpenAiCompatible, req, 0, null, cancellation.Token);
            using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
            using var wire = peer.GetStream();
            using var reader = new StreamReader(wire, Encoding.ASCII, leaveOpen: true);
            while (await reader.ReadLineAsync(deadline.Token) is { Length: > 0 }) { }
            await wire.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {status} Fixture\r\nRetry-After: 61\r\nContent-Length: 9000\r\nConnection: close\r\n\r\n"), deadline.Token);
            if (status == 429)
            {
                using var response = await pending.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
                Assert.Equal(TimeSpan.FromSeconds(61), response.Headers.RetryAfter?.Delta);
            }
            else
            {
                await wire.WriteAsync("{"u8.ToArray(), deadline.Token);
                await buffering.Task.WaitAsync(deadline.Token);
                Assert.False(pending.IsCompleted);
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
                await bodyCancelled.Task.WaitAsync(deadline.Token);
            }
        }
        Assert.Equal(new int?[] { 429, null }, log.Entries.Select(entry => entry.StatusCode));
        Assert.All(log.Entries, entry => Assert.DoesNotContain("private-fixture", entry.ToString()));
    }

    [Fact]
    public async Task DiagnosticIoFailureCannotTriggerAnotherProvider()
    {
        using var gate = new PolicyGate(new(), (_, _) => new Handler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))), new FailingSink());
        using var request = new HttpRequestMessage(HttpMethod.Get, TokenUri);
        using var response = await gate.SendAsync(ProviderId.EdgeFree, request, 0, null, default);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task DispatchStartsUnderReadLockAndCancellationCanReenterAfterWriteLock()
    {
        PolicyGate? gate = null;
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reentered = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var config = new AppConfig();
        using var owner = new PolicyGate(config, (_, _) => new Handler((_, ct) =>
        {
            Assert.Throws<LockRecursionException>(() => gate!.UpdatePolicy(config));
            ct.Register(() =>
            {
                var snapshot = gate!.Snapshot;
                gate.UpdatePolicy(snapshot.Config with { AllowAiFallback = false });
                reentered.TrySetResult(snapshot.Generation);
            });
            return response.Task;
        }));
        gate = owner;
        var gen = gate.Snapshot.Generation;
        using var request = new HttpRequestMessage(HttpMethod.Get, TokenUri);
        var underway = gate.SendAsync(ProviderId.EdgeFree, request, gen, 0, default);
        try
        {
            await Task.Run(() => gate.UpdatePolicy(config with { TranslationMode = TranslationMode.LocalOnly }))
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(gen + 1, await reentered.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(gen + 2, gate.Snapshot.Generation);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => underway.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { response.TrySetResult(new(HttpStatusCode.OK)); }
    }

    [Fact]
    public async Task LocalSettingsUpdateSnapshotWithoutCancellingTransportOrReplacingClients()
    {
        var headers = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        int handlers = 0;
        using var gate = new PolicyGate(new(), (_, _) =>
        {
            handlers++;
            return new Handler((_, _) => headers.Task);
        });
        using var request = new HttpRequestMessage(HttpMethod.Get, TokenUri);
        var transport = gate.SendAsync(ProviderId.EdgeFree, request, 0, null, default);
        gate.UpdatePolicy(gate.Snapshot.Config with { FontSizeDip = 25, Filters = new() { EnableTeam = false } });
        Assert.Equal(0, gate.Snapshot.Generation);
        Assert.False(gate.Snapshot.Config.Filters.EnableTeam);
        headers.SetResult(new(HttpStatusCode.OK));
        using var response = await transport;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, handlers);
    }

    [Theory]
    [InlineData(ProviderId.EdgeFree, "https://cn.bing.com/translator", 2 * 1024 * 1024)]
    [InlineData(ProviderId.EdgeFree, "https://cn.bing.com/ttranslatev3", 512 * 1024)]
    [InlineData(ProviderId.MyMemory, "https://api.mymemory.translated.net/get", 512 * 1024)]
    public async Task ActualResponseBytesAreBoundedEvenWithUnderreportedLength(ProviderId provider, string route, int cap)
    {
        using var gate = new PolicyGate(new(), (_, _) => new Handler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new MemoryStream(new byte[cap + 1]))
            };
            response.Content.Headers.ContentLength = 1;
            return Task.FromResult(response);
        }));
        using var request = new HttpRequestMessage(HttpMethod.Get, route);
        await Assert.ThrowsAsync<HttpRequestException>(() => gate.SendAsync(provider, request, 0, null, default));
    }

    [Fact]
    public async Task SmallGzipResponseCannotExpandBeyondJsonLimit()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        string origin = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        async Task ServeAsync()
        {
            using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
            using var wire = peer.GetStream();
            using var reader = new StreamReader(wire, Encoding.ASCII, leaveOpen: true);
            while (await reader.ReadLineAsync(deadline.Token) is { Length: > 0 }) { }
            using var compressed = new MemoryStream();
            using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
                gzip.Write(new byte[512 * 1024 + 1]);
            Assert.True(compressed.Length < 8192);
            byte[] headers = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Encoding: gzip\r\nContent-Length: {compressed.Length}\r\nConnection: close\r\n\r\n");
            await wire.WriteAsync(headers, deadline.Token);
            await wire.WriteAsync(compressed.ToArray(), deadline.Token);
        }
        var server = ServeAsync();
        using var gate = new PolicyGate(new() { TranslationMode = TranslationMode.Ai, ApiBaseUrl = origin });
        using var request = new HttpRequestMessage(HttpMethod.Get, origin + "/v1/chat/completions");
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            gate.SendAsync(ProviderId.OpenAiCompatible, request, 0, null, deadline.Token));
        await server;
    }

    [Fact]
    public async Task EpochAndOriginAreCheckedBeforeStartingTransportAndAfterResponse()
    {
        int dispatched = 0;
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var gate = new PolicyGate(new(), (_, _) => new Handler((_, _) =>
        {
            Interlocked.Increment(ref dispatched);
            return response.Task;
        }));
        gate.SetTimelineEpoch(5);
        var gen = gate.Snapshot.Generation;
        async Task Reject(ProviderId id, Uri uri, long generation, long? epoch)
        {
            using var r = new HttpRequestMessage(HttpMethod.Get, uri);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gate.SendAsync(id, r, generation, epoch, default));
        }
        await Reject(ProviderId.EdgeFree, TokenUri, gen - 1, 5);
        await Reject(ProviderId.EdgeFree, TokenUri, gen, 4);
        await Reject(ProviderId.EdgeFree, new("http://cn.bing.com/translator"), gen, 5);
        await Reject(ProviderId.EdgeFree, new("https://cn.bing.com:8443/translator"), gen, 5);
        await Reject(ProviderId.EdgeFree, new("https://cn.bing.com.example.org/translator"), gen, 5);
        await Reject(ProviderId.EdgeFree, new("https://api.mymemory.translated.net/get"), gen, 5);
        await Reject(ProviderId.EdgeFree, new("https://edge.microsoft.com/translate/auth"), gen, 5);
        await Reject(ProviderId.EdgeFree, new("https://cn.bing.com/unrelated"), gen, 5);
        Assert.Equal(0, dispatched);
        using var req = new HttpRequestMessage(HttpMethod.Get, TokenUri);
        var late = gate.SendAsync(ProviderId.EdgeFree, req, gen, 5, default);
        gate.SetTimelineEpoch(6);
        response.SetResult(new(HttpStatusCode.OK));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => late);
        Assert.False(gate.TryAccept(gen, 5, () => Assert.Fail("stale result accepted")));
        Assert.True(gate.IsCurrent(gen, null));
        Assert.Equal(1, dispatched);
    }

    [Theory]
    [InlineData("http://example.org")]
    [InlineData("ftp://localhost")]
    [InlineData("http://127.1")]
    [InlineData("http://127.0.0.2")]
    [InlineData("http://2130706433")]
    [InlineData("http://localhost.example.org")]
    [InlineData("https://name:pass@example.org")]
    public void InvalidEndpointDoesNotReplaceActivePolicy(string url)
    {
        var config = new AppConfig();
        using var gate = new PolicyGate(config);
        var before = gate.Snapshot;
        Assert.Throws<ArgumentException>(() => gate.UpdatePolicy(config with { ApiBaseUrl = url }));
        Assert.Equal(before, gate.Snapshot);
    }

    [Theory]
    [InlineData("http://localhost:1234/v1", ProxyMode.System)]
    [InlineData("http://127.0.0.1/v1", ProxyMode.Http)]
    [InlineData("http://[::1]/v1", ProxyMode.Socks5)]
    [InlineData("https://localhost/v1", ProxyMode.Http)]
    public void LoopbackBypassesProxyAndEveryHandlerDisablesRedirect(string endpoint, ProxyMode mode)
    {
        var proxy = new ProxyConfig(mode, new Uri(mode == ProxyMode.Socks5 ? "socks5://proxy:1080" : "http://proxy:8080"));
        using var handler = ProxyHttpClientFactory.CreateHandler(new(endpoint), proxy);
        Assert.False(handler.UseProxy);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
    }

    [Theory]
    [InlineData(ProxyMode.Direct, false)]
    [InlineData(ProxyMode.System, true)]
    [InlineData(ProxyMode.Http, true)]
    [InlineData(ProxyMode.Socks5, true)]
    public void RemoteTransportHonorsProxyMode(ProxyMode mode, bool enabled)
    {
        var address = new Uri(mode == ProxyMode.Socks5 ? "socks5://proxy:1080" : "http://proxy:8080");
        using var handler = ProxyHttpClientFactory.CreateHandler(TokenUri, new(mode, address));
        Assert.Equal(enabled, handler.UseProxy);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        if (mode is ProxyMode.Socks5 or ProxyMode.Http) Assert.Equal(address, handler.Proxy!.GetProxy(TokenUri));
        if (mode == ProxyMode.System) Assert.Null(handler.Proxy);
    }

    [Fact]
    public async Task DiagnosticsExposeOnlySafeRouteAndStatusForKeysInPathQueryAndHeaders()
    {
        var log = new Recorder();
        var config = new AppConfig { ApiBaseUrl = "https://gateway.example/private-token", ApiKey = "private-token" };
        using var gate = new PolicyGate(config, (_, _) => new Handler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests))), log);
        using var free = new HttpRequestMessage(HttpMethod.Get, "https://api.mymemory.translated.net/get?q=personal-message");
        using var freeResponse = await gate.SendAsync(ProviderId.MyMemory, free, 0, null, default);
        gate.UpdatePolicy(config with { TranslationMode = TranslationMode.Ai });
        using var ai = new HttpRequestMessage(HttpMethod.Post, config.ApiBaseUrl + "/v1/chat/completions");
        ai.Headers.Authorization = new("Bearer", config.ApiKey);
        using var aiResponse = await gate.SendAsync(ProviderId.OpenAiCompatible, ai, 1, null, default);
        var entries = log.Entries.ToArray();
        Assert.Equal(2, entries.Length);
        Assert.Equal("/get", entries[0].Path);
        Assert.Equal("[redacted]", entries[1].Host);
        Assert.Equal(429, entries[1].StatusCode);
        string data = string.Join("\n", entries.Select(e => e.ToString()));
        Assert.DoesNotContain("private-token", data);
        Assert.DoesNotContain("personal-message", data);
        Assert.DoesNotContain("q=", data);
        Assert.DoesNotContain("https://", data);
    }

    [Fact]
    public async Task BingDiagnosticsContainOnlyFourTransportFieldsForBothRequests()
    {
        var log = new Recorder();
        using var gate = new PolicyGate(new(), (_, _) => new Handler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))), log);
        using var page = new HttpRequestMessage(HttpMethod.Get, TokenUri);
        using var pageResponse = await gate.SendAsync(ProviderId.EdgeFree, page, 0, null, default);
        using var post = new HttpRequestMessage(HttpMethod.Post, "https://cn.bing.com/ttranslatev3?IG=private-ig&IID=private-iid")
        {
            Content = new StringContent("text=private-chat&token=private-token&key=private-key")
        };
        post.Headers.Add("Cookie", "page=private-cookie");
        using var response = await gate.SendAsync(ProviderId.EdgeFree, post, 0, null, default);
        Assert.Equal(new[] { "/translator", "/ttranslatev3" }, log.Entries.Select(x => x.Path));
        foreach (var entry in log.Entries)
        {
            Assert.Equal("cn.bing.com", entry.Host);
            Assert.Equal(200, entry.StatusCode);
            Assert.True(entry.LatencyMs >= 0);
            var json = System.Text.Json.JsonSerializer.SerializeToElement(entry);
            Assert.Equal(new[] { "Host", "LatencyMs", "Path", "StatusCode" }, json.EnumerateObject().Select(p => p.Name).Order());
            Assert.DoesNotContain("private-", json.GetRawText());
        }
    }

    [Fact]
    public async Task ActivePolicyRestrictsProvidersEvenForDirectCallers()
    {
        var config = new AppConfig { TranslationMode = TranslationMode.Ai, AllowAiFallback = false, ApiBaseUrl = "https://gateway.example:8443" };
        int sends = 0;
        using var gate = new PolicyGate(config, (_, _) => new Handler((_, _) =>
        {
            sends++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));
        async Task Send(ProviderId provider, string address, bool allowed)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            if (allowed)
            {
                using var response = await gate.SendAsync(provider, request, gate.Snapshot.Generation, null, default);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }
            else
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    gate.SendAsync(provider, request, gate.Snapshot.Generation, null, default));
        }
        const string ai = "https://gateway.example:8443/v1/chat/completions";
        const string google = "https://translate.googleapis.com/translate_a/single";
        await Send(ProviderId.OpenAiCompatible, ai, true);
        await Send(ProviderId.OpenAiCompatible, "https://gateway.example/v1/chat/completions", false);
        await Send(ProviderId.MyMemory, "https://api.mymemory.translated.net/get", false);
        gate.UpdatePolicy(config with { AllowAiFallback = true });
        await Send(ProviderId.MyMemory, "https://api.mymemory.translated.net/get", true);
        await Send(ProviderId.GoogleFree, google, false);
        gate.UpdatePolicy(config with { TranslationMode = TranslationMode.Free, Proxy = new(ProxyMode.System) });
        await Send(ProviderId.GoogleFree, google, true);
        await Send(ProviderId.OpenAiCompatible, ai, false);
        gate.UpdatePolicy(config with { TranslationMode = TranslationMode.LocalOnly, EnableGoogleFallback = true });
        await Send(ProviderId.GoogleFree, google, false);
        await Send(ProviderId.OpenAiCompatible, ai, false);
        Assert.Equal(3, sends);
    }
}
