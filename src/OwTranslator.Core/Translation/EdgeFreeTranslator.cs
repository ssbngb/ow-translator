using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using OwTranslator.Core.Models;

namespace OwTranslator.Core.Translation;

internal sealed partial class EdgeFreeTranslator(PolicyGate gate, TimeProvider clock)
    : RemoteTranslator(gate, ProviderId.EdgeFree, TimeSpan.FromMilliseconds(2200))
{
    private static readonly Uri Page = new("https://cn.bing.com/translator");
    private static readonly Uri Endpoint = new("https://cn.bing.com/ttranslatev3");
    private readonly SemaphoreSlim sessionLock = new(1);
    private Session? cached;
    private long failureVersion;
    private long failedGeneration;
    private TranslationHttpException? sessionHttpFailure;

    private sealed record Session(long Generation, long Started, TimeSpan Lifetime, string Ig,
        string Iid, string Key, string Token, CookieContainer Cookies);

    [GeneratedRegex("""\bIG["']?\s*:\s*["']([\w-]+)["']""")]
    private static partial Regex PageIg();

    [GeneratedRegex("""<div\b[^>]*\bid\s*=\s*["']rich_tta["'][^>]*>""", RegexOptions.IgnoreCase)]
    private static partial Regex TranslatorElement();

    [GeneratedRegex("""\bdata-iid\s*=\s*["']([\w.-]+)["']""", RegexOptions.IgnoreCase)]
    private static partial Regex ElementIid();

    [GeneratedRegex("""\bparams_AbusePreventionHelper\s*=\s*\[\s*(\d{1,19})\s*,\s*"([^"\\\s]{1,4096})"\s*,\s*(\d{1,10})\s*\]""")]
    private static partial Regex SessionParameters();

    // The normal HTML contains JavaScript defining the showCaptcha event. Only an
    // active signal or a rendered challenge form should terminate a normal session.
    [GeneratedRegex("""(?:["']?\bshowCaptcha\b["']?\s*[:=]\s*(?:true\b|1\b)|["'](?:action|error)["']\s*:\s*["']showCaptcha["']|<\w+\b[^>]*\bid\s*=\s*["']b_captcha["']|<(?:form|iframe)\b[^>]*\b(?:id|src|action)\s*=\s*["'][^"']*captcha[^"']*["'])""", RegexOptions.IgnoreCase)]
    private static partial Regex Challenge();

    public override string CacheIdentity(AppConfig config) => Endpoint.AbsoluteUri;

    private async Task<Session> GetSessionAsync(TranslationRequest request, Session? rejected, TranslationBudget budget)
    {
        long priorFailure = Volatile.Read(ref failureVersion);
        await sessionLock.WaitAsync(budget.Token).ConfigureAwait(false);
        try
        {
            if (cached is { } current && current.Generation == request.PolicyGeneration &&
                !ReferenceEquals(current, rejected) && clock.GetElapsedTime(current.Started) < current.Lifetime)
                return current;
            if (priorFailure != failureVersion && failedGeneration == request.PolicyGeneration)
            {
                if (sessionHttpFailure is { } failure)
                    throw new TranslationHttpException(failure.StatusCode.GetValueOrDefault(), failure.RetryAfter);
                throw new InvalidDataException("Translation session unavailable.");
            }

            cached = null;
            long started = clock.GetTimestamp();
            using var get = new HttpRequestMessage(HttpMethod.Get, Page);
            using var response = await Gate.SendAsync(Id, get, request.PolicyGeneration, request.TimelineEpoch,
                budget.Token, budget).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode is >= 500 and <= 599)
                throw StatusFailure(response);
            if (response.StatusCode != HttpStatusCode.OK) throw new InvalidDataException("Session page unavailable.");
            string html = await response.Content.ReadAsStringAsync(budget.Token).ConfigureAwait(false);
            var ig = PageIg().Match(html);
            var iid = ElementIid().Match(TranslatorElement().Match(html).Value);
            var parameters = SessionParameters().Match(html);
            if (Challenge().IsMatch(html) || !ig.Success || !iid.Success || !parameters.Success ||
                !int.TryParse(parameters.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int ttl) || ttl <= 0)
                throw new InvalidDataException("Translation session unavailable.");

            // Never install this jar on a shared HTTP handler. Domain, path, secure
            // and expiry are evaluated solely for the constant HTTPS POST destination.
            var cookies = new CookieContainer();
            if (response.Headers.TryGetValues("Set-Cookie", out var headers))
                foreach (string header in headers)
                {
                    try { cookies.SetCookies(Page, header); }
                    catch (CookieException) { /* Malformed or unrelated domain. */ }
                }

            var lifetime = TimeSpan.FromMilliseconds(ttl);
            if (!budget.IsOpen || clock.GetElapsedTime(started) >= lifetime)
                throw new TimeoutException("Translation session expired during acquisition.");
            return cached = new(request.PolicyGeneration, started, lifetime, ig.Groups[1].Value,
                iid.Groups[1].Value, parameters.Groups[1].Value, parameters.Groups[2].Value, cookies);
        }
        catch (Exception ex) when (ex is InvalidDataException or TimeoutException or HttpRequestException or IOException ||
                                   ex is OperationCanceledException && budget.Remaining <= TimeSpan.Zero)
        {
            if (priorFailure == failureVersion)
            {
                failedGeneration = request.PolicyGeneration;
                sessionHttpFailure = ex as TranslationHttpException;
                Interlocked.Increment(ref failureVersion);
            }
            throw;
        }
        finally { sessionLock.Release(); }
    }

    private static string? BingLanguage(DetectedLanguage language) =>
        language == DetectedLanguage.Chinese ? "zh-Hans" : LanguageCode(language);

    public override async Task<string?> TranslateAsync(TranslationRequest request, AppConfig config, TranslationBudget budget)
    {
        string? target = BingLanguage(request.TargetLang);
        if (target is null) return null;
        Session? rejected = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var session = await GetSessionAsync(request, rejected, budget).ConfigureAwait(false);
            var url = new Uri(Endpoint, $"?isVertical=1&IG={Uri.EscapeDataString(session.Ig)}&IID={Uri.EscapeDataString(session.Iid)}");
            using var post = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["fromLang"] = BingLanguage(request.SourceLang) ?? "auto-detect",
                    ["to"] = target,
                    ["text"] = request.Text,
                    ["token"] = session.Token,
                    ["key"] = session.Key
                })
            };
            string cookie = session.Cookies.GetCookieHeader(Endpoint);
            if (cookie.Length > 0) post.Headers.Add("Cookie", cookie);
            post.Headers.Referrer = Page;
            post.Headers.Add("Origin", Page.GetLeftPart(UriPartial.Authority));
            using var response = await Gate.SendAsync(Id, post, request.PolicyGeneration, request.TimelineEpoch,
                budget.Token, budget).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode is >= 500 and <= 599)
                throw StatusFailure(response);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                Interlocked.CompareExchange(ref cached, null, session);
                rejected = session;
                continue;
            }
            if (response.StatusCode != HttpStatusCode.OK) return null;
            string body = await response.Content.ReadAsStringAsync(budget.Token).ConfigureAwait(false);
            if (Challenge().IsMatch(body)) return null;
            using var json = JsonDocument.Parse(body);
            return StringProperty(First(Property(First(json.RootElement), "translations")), "text");
        }
        return null;
    }
}
