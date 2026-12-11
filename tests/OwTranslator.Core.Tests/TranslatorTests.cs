using System.Net;
using System.Text;
using System.Text.Json;
using OwTranslator.Core.Models;
using OwTranslator.Core.Translation;
using Xunit;

namespace OwTranslator.Core.Tests;

public sealed class TranslatorTests
{
    private const string Chat = "meet me by the bridge";
    private sealed class DelayedTimerClock : TimeProvider
    {
        private readonly ManualTimeProvider timers = new();
        private long ticks;
        public Action<TimeSpan>? OnCreate { get; init; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        // Simulate a worker stall while the timer callback has not been scheduled yet.
        public void Elapse(TimeSpan delay) => ticks += delay.Ticks;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan due, TimeSpan period)
        {
            OnCreate?.Invoke(due);
            return timers.CreateTimer(callback, state, due, period);
        }
    }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }

    private static HttpResponseMessage Reply(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8) };

    private static string Page(string token = "session-token", int ttl = 60000) =>
        $$"""<script>_G={IG:"fixture-IG"}; var params_AbusePreventionHelper = [123,"{{token}}",{{ttl}}];</script><div id="rich_tta" data-iid="translator.1000"></div>""";

    private static TranslationRequest Request(PolicyGate gate, string text = Chat) =>
        new(text, DetectedLanguage.English, DetectedLanguage.Chinese, TranslationDirection.Incoming, gate.Snapshot.Generation);

    [Fact]
    public async Task AiFallbackOnlyCachesUnderTheServingProviderAndOfflineStopsAtL0()
    {
        var config = new AppConfig { TranslationMode = TranslationMode.Ai, AllowAiFallback = true };
        List<string> hosts = [];
        using var gate = new PolicyGate(config, (_, _) => new Handler((req, ct) =>
        {
            var host = req.RequestUri!.Host;
            hosts.Add(host);
            var response = host switch
            {
                "api.deepseek.com" => Reply("", HttpStatusCode.BadGateway),
                "cn.bing.com" when req.Method == HttpMethod.Get => Reply(Page()),
                _ => Reply("""[{"translations":[{"text":"桥边见"}]}]""")
            };
            return Task.FromResult(response);
        }));
        var hybrid = new HybridTranslator(gate, new GlossaryStore());
        async Task<TranslationResult?> Translate(string body = Chat) =>
            await hybrid.TranslateAsync(Request(gate, body), TimeSpan.FromSeconds(4), default);

        Assert.Equal(ProviderId.EdgeFree, (await Translate())!.Provider);
        Assert.Equal(3, hosts.Count);
        Assert.Equal(ProviderId.EdgeFree, (await Translate())!.Provider);
        Assert.Equal(4, hosts.Count);
        gate.UpdatePolicy(config with { TranslationMode = TranslationMode.Free });
        Assert.Equal("桥边见", (await Translate())!.Text);
        Assert.Equal(4, hosts.Count);
        gate.UpdatePolicy(config with { AllowAiFallback = false });
        Assert.Null(await Translate());
        Assert.Equal("api.deepseek.com", hosts[^1]);
        gate.UpdatePolicy(config with { TranslationMode = TranslationMode.LocalOnly });
        Assert.Null(await Translate());
        Assert.Equal(ProviderId.LocalGlossary, (await Translate("tank diff"))!.Provider);
        await Assert.ThrowsAsync<InvalidOperationException>(() => hybrid.TestConnectivityAsync());
        Assert.Equal(5, hosts.Count);
    }

    [Fact]
    public async Task InvalidAiResponsesExposeProviderFailureAndCooldownDespiteHttpSuccess()
    {
        var clock = new ManualTimeProvider();
        int sends = 0;
        using var gate = new PolicyGate(new AppConfig { TranslationMode = TranslationMode.Ai, AllowAiFallback = false },
            (_, _) => new Handler((_, _) =>
            {
                sends++;
                return Task.FromResult(Reply("""{"choices":[]}"""));
            }), timeProvider: clock);
        var hybrid = new HybridTranslator(gate, new GlossaryStore(), clock);
        List<ProviderObservation> observations = [];
        hybrid.ProviderObserved += observations.Add;
        for (int i = 0; i < 4; i++)
            Assert.Null(await hybrid.TranslateAsync(Request(gate), TimeSpan.FromSeconds(3), default));
        Assert.Equal(3, sends);
        Assert.All(observations, observation => Assert.Equal(ProviderId.OpenAiCompatible, observation.Provider));
        Assert.Equal([ProviderOutcome.Failed, ProviderOutcome.Failed, ProviderOutcome.CoolingDown, ProviderOutcome.CoolingDown],
            observations.Select(observation => observation.Outcome));
    }

    [Fact]
    public async Task RecoveredAiWinsOverAnEarlierEdgeFallbackCacheEntry()
    {
        int attempts = 0;
        using var gate = new PolicyGate(new AppConfig { TranslationMode = TranslationMode.Ai }, (_, _) =>
            new Handler((req, _) => Task.FromResult(req.RequestUri!.Host switch
            {
                "api.deepseek.com" when ++attempts == 1 => Reply("", HttpStatusCode.BadGateway),
                "api.deepseek.com" => Reply("""{"choices":[{"message":{"content":"AI recovered"}}]}"""),
                "cn.bing.com" when req.Method == HttpMethod.Get => Reply(Page()),
                _ => Reply("""[{"translations":[{"text":"edge fallback"}]}]""")
            })));
        var hybrid = new HybridTranslator(gate, new GlossaryStore());
        Task<TranslationResult?> Run() => hybrid.TranslateAsync(Request(gate), TimeSpan.FromSeconds(3), default);
        Assert.Equal(ProviderId.EdgeFree, (await Run())?.Provider);
        Assert.Equal(ProviderId.OpenAiCompatible, (await Run())?.Provider);
        Assert.Equal("AI recovered", (await Run())?.Text);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task HotGlossaryChangeInvalidatesL1AndDamagedPlaceholdersUseNextLane()
    {
        int edgePosts = 0, memoryGets = 0, originalRetries = 0;
        var store = new GlossaryStore();
        using var gate = new PolicyGate(new AppConfig(), (_, _) => new Handler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath == "/translator") return Reply(Page());
            if (req.RequestUri.Host == "api.mymemory.translated.net")
            {
                memoryGets++;
                var q = Uri.UnescapeDataString(req.RequestUri.Query);
                Assert.Contains("⟪OW0⟫", q);
                return Reply("""{"responseData":{"translatedText":"请用⟪OW0⟫"},"responseStatus":200}""");
            }
            edgePosts++;
            var fields = System.Web.HttpUtility.ParseQueryString(await req.Content!.ReadAsStringAsync(ct));
            if (fields["text"] == "please use shatter") originalRetries++;
            else Assert.Equal("please use ⟪OW0⟫", fields["text"]);
            return Reply("""[{"translations":[{"text":"请用OW0"}]}]""");
        }));
        var hybrid = new HybridTranslator(gate, store);
        var request = Request(gate, "please use shatter");
        store.Upsert(new("shatter", "裂地猛击", DetectedLanguage.English, DetectedLanguage.Chinese));
        async Task<TranslationResult?> Run() => await hybrid.TranslateAsync(request, TimeSpan.FromSeconds(3), default);
        Assert.Equal(new TranslationResult("请用裂地猛击", ProviderId.MyMemory), await Run());
        Assert.Equal(new TranslationResult("请用裂地猛击", ProviderId.MyMemory), await Run());
        Assert.Equal(1, memoryGets);
        store.Upsert(new("shatter", "裂地击", DetectedLanguage.English, DetectedLanguage.Chinese));
        Assert.Equal("请用裂地击", (await Run())!.Text);
        Assert.Equal((4, 2, 2), (edgePosts, memoryGets, originalRetries));
    }

    [Theory]
    [InlineData(400, true)]
    [InlineData(600, false)]
    public async Task RawTextRetrySharesDeadlineAndCachesOnlyTheAcceptedTranslation(int retryMs, bool succeeds)
    {
        var clock = new DelayedTimerClock();
        List<string> texts = [];
        using var gate = new PolicyGate(new(), (_, _) => new Handler(async (req, ct) =>
        {
            Assert.Equal("cn.bing.com", req.RequestUri!.Host);
            if (req.Method == HttpMethod.Get) return Reply(Page());
            var fields = System.Web.HttpUtility.ParseQueryString(await req.Content!.ReadAsStringAsync(ct));
            texts.Add(fields["text"]!);
            clock.Elapse(TimeSpan.FromMilliseconds(texts.Count == 1 ? 450 : retryMs));
            return Reply(texts.Count == 1 ? """[{"translations":[{"text":"OW0"}]}]"""
                : """[{"translations":[{"text":"请使用裂地猛击"}]}]""");
        }), timeProvider: clock);
        var hybrid = new HybridTranslator(gate, new GlossaryStore(), clock);
        var request = Request(gate, "please use shatter");
        var result = await hybrid.TranslateAsync(request, TimeSpan.FromSeconds(1), default);
        if (succeeds)
        {
            Assert.Equal(new TranslationResult("请使用裂地猛击", ProviderId.EdgeFree), result);
            Assert.Equal(result, await hybrid.TranslateAsync(request, TimeSpan.FromSeconds(1), default));
        }
        else Assert.Null(result);
        Assert.Equal(new[] { "please use ⟪OW0⟫", "please use shatter" }, texts);
    }

    [Fact]
    public async Task BingSessionSendsOnlyApplicableCookiesAndExpiresOrChangesWithPolicy()
    {
        var clock = new ManualTimeProvider();
        var config = new AppConfig();
        int gets = 0, posts = 0;
        using var gate = new PolicyGate(config, (_, _) => new Handler(async (req, ct) =>
        {
            Assert.Equal("cn.bing.com", req.RequestUri!.Host);
            if (req.Method == HttpMethod.Get)
            {
                Assert.Equal("/translator", req.RequestUri.AbsolutePath);
                Assert.False(req.Headers.Contains("Cookie"));
                var page = Reply(Page("private-" + ++gets, ttl: 5000));
                page.Headers.TryAddWithoutValidation("Set-Cookie", new[]
                {
                    $"page=private-session-{gets}; Domain=.bing.com; Path=/; Secure; HttpOnly",
                    "unrelated=private; Domain=other.test; Path=/", "offpath=private; Path=/translator",
                    "expired=private; Path=/; Expires=Thu, 01 Jan 1970 00:00:00 GMT"
                });
                return page;
            }
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/ttranslatev3", req.RequestUri.AbsolutePath);
            Assert.Equal("?isVertical=1&IG=fixture-IG&IID=translator.1000", req.RequestUri.Query);
            Assert.Equal("application/x-www-form-urlencoded", req.Content!.Headers.ContentType!.MediaType);
            var fields = System.Web.HttpUtility.ParseQueryString(await req.Content.ReadAsStringAsync(ct));
            Assert.Equal("en", fields["fromLang"]);
            Assert.Equal("zh-Hans", fields["to"]);
            Assert.Equal("message " + ++posts + " &=+", fields["text"]);
            Assert.Equal("private-" + gets, fields["token"]);
            Assert.Equal("123", fields["key"]);
            Assert.Equal("page=private-session-" + gets, req.Headers.GetValues("Cookie").Single());
            return Reply("""[{"translations":[{"text":"成功"}]}]""");
        }), timeProvider: clock);
        var hybrid = new HybridTranslator(gate, new GlossaryStore(), clock);
        async Task Translate(int id) => Assert.Equal(ProviderId.EdgeFree,
            (await hybrid.TranslateAsync(Request(gate, $"message {id} &=+"), TimeSpan.FromSeconds(3), default))?.Provider);
        await Translate(1);
        clock.Advance(TimeSpan.FromMilliseconds(4999));
        await Translate(2);
        Assert.Equal(1, gets);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await Translate(3);
        Assert.Equal(2, gets);
        gate.UpdatePolicy(config with { EnableGoogleFallback = true });
        await Translate(4);
        Assert.Equal((3, 4), (gets, posts));
    }

    [Theory]
    [InlineData("missing IG", 0)]
    [InlineData("missing IID", 0)]
    [InlineData("missing key", 0)]
    [InlineData("missing token", 0)]
    [InlineData("missing ttl", 0)]
    [InlineData("page challenge", 0)]
    [InlineData("page redirect", 0)]
    [InlineData("page non-200 success", 0)]
    [InlineData("post redirect", 3)]
    [InlineData("post non-200 success", 3)]
    [InlineData("challenge with auth failure", 3)]
    [InlineData("challenge with HTTP 200", 3)]
    [InlineData("forbidden", 6)]
    [InlineData("unauthorized", 6)]
    [InlineData("broken placeholder", 6)]
    [InlineData("empty", 3)]
    public async Task BingProtocolFailureFallsBackAndOpensCircuit(string fault, int expectedPosts)
    {
        int gets = 0, posts = 0;
        var glossary = new GlossaryStore();
        glossary.Upsert(new("shatter", "裂地击", DetectedLanguage.English, DetectedLanguage.Chinese));
        using var gate = new PolicyGate(new(), (_, _) => new Handler((req, _) =>
        {
            if (req.RequestUri!.Host == "api.mymemory.translated.net")
            {
                Assert.False(req.Headers.Contains("Cookie"));
                return Task.FromResult(Reply("", HttpStatusCode.TooManyRequests));
            }
            Assert.Equal("cn.bing.com", req.RequestUri.Host);
            if (req.Method == HttpMethod.Get)
            {
                gets++;
                var page = fault switch
                {
                    "missing IG" => Reply(Page().Replace("IG:", "unrelated:")),
                    "missing IID" => Reply(Page().Replace("data-iid=", "data-other=")),
                    "missing key" => Reply(Page().Replace("[123,", "[null,")),
                    "missing token" => Reply(Page("")),
                    "missing ttl" => Reply(Page(ttl: 0)),
                    "page challenge" => Reply(Page() + """<form id="captcha"></form>"""),
                    "page redirect" => Reply(Page(), HttpStatusCode.Found),
                    "page non-200 success" => Reply(Page(), HttpStatusCode.Created),
                    _ => Reply(Page())
                };
                page.Headers.TryAddWithoutValidation("Set-Cookie", "page=private; Path=/");
                return Task.FromResult(page);
            }
            posts++;
            return Task.FromResult(fault switch
            {
                "post redirect" => Reply("", HttpStatusCode.Found),
                "post non-200 success" => Reply("""[{"translations":[{"text":"⟪OW0⟫"}]}]""", HttpStatusCode.Created),
                "challenge with auth failure" => Reply("""{"showCaptcha":true}""", HttpStatusCode.Forbidden),
                "challenge with HTTP 200" => Reply("""[{"showCaptcha":true,"translations":[{"text":"⟪OW0⟫"}]}]"""),
                "forbidden" => Reply("", HttpStatusCode.Forbidden),
                "unauthorized" => Reply("", HttpStatusCode.Unauthorized),
                "broken placeholder" => Reply("""[{"translations":[{"text":"请用OW0"}]}]"""),
                "empty" => Reply("""[{"translations":[{"text":" "}]}]"""),
                _ => throw new InvalidOperationException("Unexpected translation POST")
            });
        }));
        var hybrid = new HybridTranslator(gate, glossary);
        List<ProviderObservation> events = [];
        hybrid.ProviderObserved += events.Add;
        for (int i = 0; i < 4; i++)
            Assert.Null(await hybrid.TranslateAsync(Request(gate, "please use shatter"), TimeSpan.FromSeconds(3), default));
        Assert.Equal(expectedPosts == 0 ? 3 : fault is "forbidden" or "unauthorized" ? 6 : 1, gets);
        Assert.Equal(expectedPosts, posts);
        Assert.Equal(new[] { ProviderOutcome.Failed, ProviderOutcome.Failed, ProviderOutcome.CoolingDown, ProviderOutcome.CoolingDown },
            events.Where(e => e.Provider == ProviderId.EdgeFree).Select(e => e.Outcome));
        Assert.Equal(4, events.Count(e => e.Provider == ProviderId.MyMemory));
    }

    [Theory]
    [InlineData("https://api.deepseek.com", true, true)]
    [InlineData("https://api.deepseek.com/v1", true, true)]
    [InlineData("https://api.deepseek.com/v1/chat/completions", false, false)]
    [InlineData("https://example.test/v1/chat/completions", true, false)]
    public async Task AiBuildsOneCompletionPathAndUsesDeepSeekSpecificThinking(string url, bool disable, bool included)
    {
        var config = new AppConfig { TranslationMode = TranslationMode.Ai, ApiBaseUrl = url,
            ApiKey = "test-credential", DisableDeepSeekThinking = disable };
        using var gate = new PolicyGate(config, (_, _) => new Handler(async (req, ct) =>
        {
            Assert.Equal("/v1/chat/completions", req.RequestUri!.AbsolutePath);
            Assert.Equal("test-credential", req.Headers.Authorization?.Parameter);
            using var doc = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
            Assert.Equal("deepseek-flash", doc.RootElement.GetProperty("model").GetString());
            Assert.Equal(included, doc.RootElement.TryGetProperty("thinking", out var thinking));
            if (included) Assert.Equal("disabled", thinking.GetProperty("type").GetString());
            return Reply("""{"choices":[{"message":{"content":"桥边见"}}]}""");
        }));
        Assert.Equal("桥边见", (await new HybridTranslator(gate, new GlossaryStore())
            .TranslateAsync(Request(gate), TimeSpan.FromSeconds(4), default))!.Text);
    }
    [Theory]
    [InlineData("warning")]
    [InlineData("warningInResponse")]
    [InlineData("429")]
    [InlineData("empty")]
    public async Task ThreeProviderFailuresCoolForSixtySeconds(string failure)
    {
        var clock = new ManualTimeProvider();
        var count = 0;
        using var gate = new PolicyGate(new(), (_, _) => new Handler((req, ct) =>
        {
            if (req.RequestUri!.Host != "api.mymemory.translated.net")
                return Task.FromResult(Reply("", HttpStatusCode.ServiceUnavailable));
            count++;
            return Task.FromResult(failure switch
            {
                "warning" => Reply("""{"responseData":{"translatedText":"MYMEMORY WARNING: quota exceeded"}}"""),
                "warningInResponse" => Reply("""{"responseData":{"translatedText":"桥边见"},"warning":"MYMEMORY WARNING: quota exhausted"}"""),
                "429" => Reply("", HttpStatusCode.TooManyRequests),
                _ => Reply("""{"responseData":{"translatedText":"  "}}""")
            });
        }), timeProvider: clock);
        var hybrid = new HybridTranslator(gate, new GlossaryStore(), clock);
        async Task Run() => Assert.Null(await hybrid.TranslateAsync(Request(gate), TimeSpan.FromSeconds(3), default));
        for (int i = 0; i < 5; i++) await Run();
        Assert.Equal(3, count);
        clock.Advance(TimeSpan.FromMilliseconds(59999));
        await Run();
        Assert.Equal(3, count);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await Run();
        Assert.Equal(4, count);
    }

    [Theory]
    [InlineData(250, true)]
    [InlineData(251, false)]
    public async Task MyMemoryCountsUtf8BytesAndSuppliesExplicitPair(int chars, bool expected)
    {
        var hits = 0;
        using var gate = new PolicyGate(new(), (_, _) => new Handler((req, ct) =>
        {
            if (req.RequestUri!.Host != "api.mymemory.translated.net")
                return Task.FromResult(Reply("", HttpStatusCode.ServiceUnavailable));
            hits++;
            Assert.Contains("langpair=en|zh-CN", Uri.UnescapeDataString(req.RequestUri.Query));
            Assert.Contains("q=" + new string('é', chars), Uri.UnescapeDataString(req.RequestUri.Query));
            return Task.FromResult(Reply("""{"responseData":{"translatedText":"成功"}}"""));
        }));
        var hybrid = new HybridTranslator(gate, new GlossaryStore());
        var result = await hybrid.TranslateAsync(Request(gate, new string('é', chars)), TimeSpan.FromSeconds(3), default);
        Assert.Equal(expected, result != null);
        Assert.Equal(expected ? 1 : 0, hits);
    }

    [Theory]
    [InlineData(false, ProxyMode.Direct, false)]
    [InlineData(true, ProxyMode.Direct, true)]
    [InlineData(false, ProxyMode.System, true)]
    public async Task OptionalGoogleFallbackUsesDetectedSourceAndJoinsSegments(bool enabled, ProxyMode proxy, bool expected)
    {
        var googleCalls = 0;
        var config = new AppConfig { EnableGoogleFallback = enabled, Proxy = new(proxy) };
        using var gate = new PolicyGate(config, (_, _) => new Handler((req, ct) =>
        {
            if (req.RequestUri!.Host == "cn.bing.com")
                return Task.FromResult(Reply("", HttpStatusCode.ServiceUnavailable));
            Assert.Equal("translate.googleapis.com", req.RequestUri.Host);
            Assert.Contains("sl=auto", req.RequestUri.Query);
            googleCalls++;
            return Task.FromResult(Reply("""[[["甲","a"],["乙","b"]]]"""));
        }));
        var hybrid = new HybridTranslator(gate, new GlossaryStore());
        var req = Request(gate, "지금 follow me") with { SourceLang = DetectedLanguage.Mixed };
        var result = await hybrid.TranslateAsync(req, TimeSpan.FromSeconds(3), default);
        Assert.Equal(expected ? "甲乙" : null, result?.Text);
        Assert.Equal(expected ? 1 : 0, googleCalls);
    }

    [Theory]
    [InlineData(TranslationMode.Ai, "api.deepseek.com")]
    [InlineData(TranslationMode.Free, "cn.bing.com")]
    public async Task ConnectivityBypassesCachingAndNeverFallsBack(TranslationMode mode, string expectedHost)
    {
        var calls = 0;
        var config = new AppConfig { TranslationMode = mode, AllowAiFallback = true, EnableGoogleFallback = true };
        using var gate = new PolicyGate(config, (_, _) => new Handler((req, ct) =>
        {
            Assert.Equal(expectedHost, req.RequestUri!.Host);
            calls++;
            return Task.FromResult(Reply("", HttpStatusCode.BadGateway));
        }));
        var hybrid = new HybridTranslator(gate, new GlossaryStore());
        Assert.False(await hybrid.TestConnectivityAsync());
        Assert.False(await hybrid.TestConnectivityAsync());
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task AiElapsedTimeConsumesFreeChainBudgetAndLateHandlerCannotPopulateCache()
    {
        var clock = new ManualTimeProvider();
        var aiEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aiResponse = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenResponse = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<string>();
        var config = new AppConfig { TranslationMode = TranslationMode.Ai, AllowAiFallback = true };
        using var gate = new PolicyGate(config, (_, _) => new Handler((req, ct) =>
        {
            string host = req.RequestUri!.Host;
            calls.Add(host);
            if (host == "api.deepseek.com")
            {
                aiEntered.TrySetResult();
                return aiResponse.Task;
            }
            Assert.Equal("cn.bing.com", host);
            tokenEntered.TrySetResult();
            return tokenResponse.Task;
        }), timeProvider: clock);
        var hybrid = new HybridTranslator(gate, new GlossaryStore(), clock);
        var result = hybrid.TranslateAsync(Request(gate), TimeSpan.FromSeconds(4), default);
        await aiEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        clock.Advance(TimeSpan.FromMilliseconds(2200));
        await tokenEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        clock.Advance(TimeSpan.FromMilliseconds(799));
        Assert.False(result.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Null(await result.WaitAsync(TimeSpan.FromSeconds(3)));
        aiResponse.SetResult(Reply("""{"choices":[{"message":{"content":"too late"}}]}"""));
        tokenResponse.SetResult(Reply("late-token"));
        Assert.Equal(new[] { "api.deepseek.com", "cn.bing.com" }, calls);
    }

    [Fact]
    public async Task ColdEdgeAuthAndPostShareOneLaneDeadline()
    {
        var clock = new ManualTimeProvider();
        var auth = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var post = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredPost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var gate = new PolicyGate(new(), (_, _) => new Handler((req, ct) =>
        {
            switch (req.RequestUri!.AbsolutePath)
            {
                case "/translator": return auth.Task;
                case "/ttranslatev3":
                    enteredPost.SetResult();
                    return post.Task;
                default:
                    Assert.Equal("api.mymemory.translated.net", req.RequestUri.Host);
                    return Task.FromResult(Reply("""{"responseData":{"translatedText":"已降级"}}"""));
            }
        }), timeProvider: clock);
        var hybrid = new HybridTranslator(gate, new GlossaryStore(), clock);
        var result = hybrid.TranslateAsync(Request(gate), TimeSpan.FromSeconds(3), default);
        clock.Advance(TimeSpan.FromMilliseconds(1000));
        auth.SetResult(Reply(Page()));
        await enteredPost.Task.WaitAsync(TimeSpan.FromSeconds(3));
        clock.Advance(TimeSpan.FromMilliseconds(1199));
        Assert.False(result.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(ProviderId.MyMemory, (await result.WaitAsync(TimeSpan.FromSeconds(3)))!.Provider);
        post.SetResult(Reply("""[{"translations":[{"text":"迟到"}]}]"""));
    }

    [Fact]
    public async Task UserCancellationsNeverOpenCircuitOrStartFallback()
    {
        var count = 0;
        using var gate = new PolicyGate(new(), (_, _) => new Handler(async (req, ct) =>
        {
            Assert.Equal("cn.bing.com", req.RequestUri!.Host);
            count++;
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Reply("");
        }));
        var hybrid = new HybridTranslator(gate, new GlossaryStore());
        for (int i = 0; i < 4; i++)
        {
            using var cts = new CancellationTokenSource();
            var result = hybrid.TranslateAsync(Request(gate), TimeSpan.FromSeconds(3), cts.Token);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => result);
        }
        Assert.Equal(4, count);
    }

    [Fact]
    public async Task RejectedEdgeTokenRefreshesOnlyOnceAndReusesFreshToken()
    {
        int tokens = 0, posts = 0;
        using var gate = new PolicyGate(new(), (_, _) => new Handler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath == "/translator")
                return Reply(Page("token-" + ++tokens));
            posts++;
            Assert.Contains(posts == 1 ? "token=token-1" : "token=token-2", await req.Content!.ReadAsStringAsync(ct));
            return posts == 1 ? Reply("", HttpStatusCode.Unauthorized) :
                Reply("""[{"translations":[{"text":"成功"}]}]""");
        }));
        var hybrid = new HybridTranslator(gate, new GlossaryStore());
        foreach (string text in new[] { Chat, "meet me at the gate" })
            Assert.Equal(ProviderId.EdgeFree, (await hybrid.TranslateAsync(Request(gate, text), TimeSpan.FromSeconds(3), default))!.Provider);
        Assert.Equal((2, 3), (tokens, posts));
    }

    [Fact]
    public async Task MyMemoryRejectsOversizedOriginalEvenIfPlaceholderIsShort()
    {
        var terms = new GlossaryStore();
        string term = new string('z', 600);
        terms.Upsert(new(term, "术语", DetectedLanguage.English, DetectedLanguage.Chinese));
        using var gate = new PolicyGate(new(), (_, _) => new Handler((req, ct) =>
        {
            Assert.Equal("cn.bing.com", req.RequestUri!.Host);
            return Task.FromResult(Reply("", HttpStatusCode.ServiceUnavailable));
        }));
        var hybrid = new HybridTranslator(gate, terms);
        Assert.Null(await hybrid.TranslateAsync(Request(gate, term + " urgent"), TimeSpan.FromSeconds(3), default));
    }

    [Fact]
    public async Task ProviderCircuitSurvivesUnrelatedPolicySettingChange()
    {
        int callCount = 0;
        var config = new AppConfig { TranslationMode = TranslationMode.Ai, AllowAiFallback = false };
        using var gate = new PolicyGate(config, (_, _) => new Handler((req, ct) =>
        {
            callCount++;
            return Task.FromResult(Reply("", HttpStatusCode.BadGateway));
        }));
        var hybrid = new HybridTranslator(gate, new GlossaryStore());
        async Task Run() => Assert.Null(await hybrid.TranslateAsync(Request(gate), TimeSpan.FromSeconds(3), default));
        for (int i = 0; i < 3; i++) await Run();
        gate.UpdatePolicy(config with { EnableGoogleFallback = true });
        await Run();
        Assert.Equal(3, callCount);
    }

    [Fact]
    public async Task PolicyChangeDuringAiNeverStartsFreeFallbackOrCachesLateBody()
    {
        var late = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        int aiCalls = 0;
        var config = new AppConfig { TranslationMode = TranslationMode.Ai, AllowAiFallback = true };
        using var gate = new PolicyGate(config, (_, _) => new Handler((req, ct) =>
        {
            Assert.Equal("api.deepseek.com", req.RequestUri!.Host);
            if (++aiCalls == 1) return late.Task;
            return Task.FromResult(Reply("""{"choices":[{"message":{"content":"新策略"}}]}"""));
        }));
        var hybrid = new HybridTranslator(gate, new GlossaryStore());
        var pending = hybrid.TranslateAsync(Request(gate), TimeSpan.FromSeconds(3), default);
        gate.UpdatePolicy(config with { AllowAiFallback = false });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
        late.SetResult(Reply("""{"choices":[{"message":{"content":"旧策略"}}]}"""));
        Assert.Equal("新策略", (await hybrid.TranslateAsync(Request(gate), TimeSpan.FromSeconds(3), default))!.Text);
        Assert.Equal(2, aiCalls);
    }

    [Fact]
    public async Task L1SeparatesDirectionsLanguagePairsModelAndEndpoint()
    {
        int requests = 0;
        var config = new AppConfig { TranslationMode = TranslationMode.Ai };
        using var gate = new PolicyGate(config, (_, _) => new Handler((req, ct) =>
        {
            requests++;
            return Task.FromResult(Reply("""{"choices":[{"message":{"content":"answer"}}]}"""));
        }));
        var hybrid = new HybridTranslator(gate, new GlossaryStore());
        async Task Run(TranslationRequest request) =>
            Assert.NotNull(await hybrid.TranslateAsync(request, TimeSpan.FromSeconds(3), default));
        var incoming = Request(gate);
        await Run(incoming);
        await Run(incoming with { Text = "  meet   me by the bridge  " });
        Assert.Equal(1, requests);
        await Run(incoming with { Direction = TranslationDirection.Outgoing });
        await Run(incoming with { TargetLang = DetectedLanguage.Korean });
        await Run(incoming with { SourceLang = DetectedLanguage.Mixed });
        gate.UpdatePolicy(config with { Model = "another-model" });
        await Run(Request(gate));
        gate.UpdatePolicy(config with { Model = "another-model", ApiBaseUrl = "https://another.test" });
        await Run(Request(gate));
        Assert.Equal(6, requests);
    }

    [Fact]
    public async Task StalledLaneTimerCreationCannotStartOrCacheAiPastAbsoluteBudget()
    {
        DelayedTimerClock? clock = null;
        bool delay = true;
        clock = new DelayedTimerClock { OnCreate = due =>
        {
            if (delay && due == TimeSpan.FromMilliseconds(2200)) clock!.Elapse(TimeSpan.FromMilliseconds(3001));
        } };
        int sends = 0;
        var config = new AppConfig { TranslationMode = TranslationMode.Ai, AllowAiFallback = true };
        using var gate = new PolicyGate(config, (_, _) => new Handler((req, ct) =>
        {
            sends++;
            return Task.FromResult(Reply("""{"choices":[{"message":{"content":"ok"}}]}"""));
        }), timeProvider: clock);
        var hybrid = new HybridTranslator(gate, new GlossaryStore(), clock);
        Assert.Null(await hybrid.TranslateAsync(Request(gate), TimeSpan.FromSeconds(4), default));
        Assert.Equal(0, sends);
        delay = false;
        Assert.NotNull(await hybrid.TranslateAsync(Request(gate), TimeSpan.FromSeconds(4), default));
        Assert.Equal(1, sends);
    }

    [Fact]
    public async Task LateSessionPageWithoutTimerCallbackCannotDispatchPost()
    {
        var clock = new DelayedTimerClock();
        List<string> hosts = [];
        using var gate = new PolicyGate(new(), (uri, _) =>
        {
            return new Handler((req, ct) =>
            {
                hosts.Add(req.RequestUri!.Host);
                clock.Elapse(TimeSpan.FromSeconds(3));
                return Task.FromResult(Reply(Page()));
            });
        }, timeProvider: clock);
        var hybrid = new HybridTranslator(gate, new GlossaryStore(), clock);
        Assert.Null(await hybrid.TranslateAsync(Request(gate), TimeSpan.FromSeconds(3), default));
        Assert.Equal(new[] { "cn.bing.com" }, hosts);
    }

}

