using OwTranslator.Core.Models;

namespace OwTranslator.Core.Translation;

public sealed record PolicySnapshot(long Generation, AppConfig Config);

/// <summary>Serializes transport dispatch and result acceptance against policy and epoch changes.</summary>
public sealed class PolicyGate : IDisposable
{
    private readonly ReaderWriterLockSlim gate = new();
    private readonly Func<Uri, ProxyConfig, HttpMessageHandler> handlerFactory;
    private readonly ITranslatorDiagnostics? diagnostics;
    private readonly TimeProvider time;
    private GenerationState active;
    private long timelineEpoch;
    private bool disposed;

    public PolicyGate(AppConfig config, Func<Uri, ProxyConfig, HttpMessageHandler>? handlerFactory = null,
        ITranslatorDiagnostics? diagnostics = null, TimeProvider? timeProvider = null)
    {
        this.handlerFactory = handlerFactory ?? ProxyHttpClientFactory.CreateHandler;
        this.diagnostics = diagnostics;
        time = timeProvider ?? TimeProvider.System;
        active = new GenerationState(0, config);
    }

    public PolicySnapshot Snapshot
    {
        get
        {
            gate.EnterReadLock();
            try
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                return active.Snapshot;
            }
            finally { gate.ExitReadLock(); }
        }
    }

    public void UpdatePolicy(AppConfig config) => ApplyConfiguration(config)?.Invoke();

    /// <summary>Commits the snapshot under the gate. Invoke the returned action once, outside
    /// caller locks, to cancel the old generation and dispose its transport.</summary>
    public Action? ApplyConfiguration(AppConfig config)
    {
        GenerationState old;
        gate.EnterWriteLock();
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            old = active;
            ValidateConfiguration(config);
            var previous = old.Snapshot.Config;
            if (previous.TranslationMode == config.TranslationMode && previous.AllowAiFallback == config.AllowAiFallback &&
                previous.EnableGoogleFallback == config.EnableGoogleFallback && previous.ApiBaseUrl == config.ApiBaseUrl &&
                previous.HasUnreadableApiBaseUrl == config.HasUnreadableApiBaseUrl &&
                previous.Model == config.Model && previous.ApiKey == config.ApiKey && previous.Proxy == config.Proxy &&
                previous.AiTimeoutMs == config.AiTimeoutMs && previous.EnableAiContext == config.EnableAiContext &&
                (config.TranslationMode != TranslationMode.Ai || !config.EnableAiContext || previous.Filters == config.Filters) &&
                OpenAiCompatibleTranslator.DisablesThinking(previous) == OpenAiCompatibleTranslator.DisablesThinking(config))
            {
                old.RefreshSnapshot(config);
                return null;
            }
            active = new GenerationState(checked(old.Snapshot.Generation + 1), config);
        }
        finally { gate.ExitWriteLock(); }
        return old.Retire;
    }

    public static void ValidateConfiguration(AppConfig config)
    {
        ProxyHttpClientFactory.ValidateApiBase(config.ApiBaseUrl);
        ProxyHttpClientFactory.ValidateProxy(config.Proxy);
        if (config.AiTimeoutMs is < AppConfig.MinAiTimeoutMs or > AppConfig.MaxAiTimeoutMs)
            throw new ArgumentOutOfRangeException(nameof(config), "AI timeout must be between 1500 and 8000 milliseconds.");
    }

    public void SetTimelineEpoch(long epoch)
    {
        gate.EnterWriteLock();
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (epoch < timelineEpoch) throw new ArgumentOutOfRangeException(nameof(epoch));
            timelineEpoch = epoch;
        }
        finally { gate.ExitWriteLock(); }
    }

    private bool Current(long generation, long? epoch) =>
        !disposed && active.Snapshot.Generation == generation && (epoch == null || timelineEpoch == epoch);

    public bool IsCurrent(long generation, long? timelineEpoch)
    {
        gate.EnterReadLock();
        try { return Current(generation, timelineEpoch); }
        finally { gate.ExitReadLock(); }
    }

    /// <summary>The acceptance action runs synchronously under a read lock and must not reenter this gate.</summary>
    public bool TryAccept(long generation, long? timelineEpoch, Action accept)
    {
        gate.EnterReadLock();
        try
        {
            if (!Current(generation, timelineEpoch)) return false;
            accept();
            return true;
        }
        finally { gate.ExitReadLock(); }
    }

    public Task<HttpResponseMessage> SendAsync(ProviderId provider, HttpRequestMessage request,
        long generation, long? timelineEpoch, CancellationToken ct)
        => SendAsync(provider, request, generation, timelineEpoch, ct, null);

    internal async Task<HttpResponseMessage> SendAsync(ProviderId provider, HttpRequestMessage request,
        long generation, long? timelineEpoch, CancellationToken ct, TranslationBudget? budget)
    {
        Uri? destination = request.RequestUri;
        GenerationState state;
        CancellationTokenSource linked;
        Task<HttpResponseMessage> transport;
        long start = time.GetTimestamp();

        gate.EnterReadLock();
        try
        {
            state = active;
            if (!Current(generation, timelineEpoch) || destination == null ||
                request.Headers.Host != null || !state.Allows(provider, destination))
                throw new OperationCanceledException("Transport denied by the active policy or timeline epoch.");

            ct.ThrowIfCancellationRequested();
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct, state.Cancellation.Token);
            HttpClient client;
            try { client = state.AcquireClient(destination, handlerFactory); }
            catch { linked.Dispose(); throw; }

            try
            {
                linked.Token.ThrowIfCancellationRequested();
                if (budget != null && !budget.IsOpen) throw new TimeoutException("Translation deadline reached.");
                if (provider == ProviderId.EdgeFree) budget?.BeginSend(request.Method);
                transport = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            }
            catch
            {
                state.Release();
                linked.Dispose();
                throw;
            }
        }
        finally { gate.ExitReadLock(); }

        int limit = provider == ProviderId.EdgeFree && destination.AbsolutePath == "/translator"
            ? 2 * 1024 * 1024 : 512 * 1024;
        transport = BufferResponseAsync(transport, limit, linked.Token);
        // Keep the generation's handler alive until the actual send settles, even
        // if a handler ignores cancellation and the caller's wait ends early.
        int? status = null;
        var error = TransportErrorKind.Network;
        bool releaseHere = true;
        try
        {
            var response = await transport.WaitAsync(linked.Token).ConfigureAwait(false);
            status = (int)response.StatusCode;
            if (linked.IsCancellationRequested || !IsCurrent(generation, timelineEpoch))
            {
                response.Dispose();
                throw new OperationCanceledException("Discarded a stale response.", linked.Token);
            }
            if (budget != null && !budget.IsOpen)
            {
                response.Dispose();
                throw new TimeoutException("Translation deadline reached.");
            }
            error = response.IsSuccessStatusCode ? TransportErrorKind.None : TransportErrorKind.HttpStatus;
            return response;
        }
        catch (OperationCanceledException)
        {
            error = TransportErrorKind.Cancelled;
            if (status == null)
            {
                releaseHere = false;
                _ = DrainCancelledSendAsync(transport, linked, state);
            }
            throw;
        }
        finally
        {
            if (releaseHere)
            {
                linked.Dispose();
                state.Release();
            }
            if (diagnostics != null)
                RecordDiagnostic(state.Snapshot.Generation, provider, destination, state.Snapshot.Config.ApiKey, start, status, error);
        }
    }

    private static async Task<HttpResponseMessage> BufferResponseAsync(Task<HttpResponseMessage> headers,
        int limit, CancellationToken token)
    {
        var response = await headers.ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            // SocketsHttpHandler has already removed transfer/content encoding here.
            // This bounds actual bytes even when Content-Length is absent or misleading.
            if (response.IsSuccessStatusCode)
                await response.Content.LoadIntoBufferAsync(limit, token).ConfigureAwait(false);
            return response;
        }
        catch { response.Dispose(); throw; }
    }

    private static async Task DrainCancelledSendAsync(Task<HttpResponseMessage> transport,
        CancellationTokenSource linked, GenerationState state)
    {
        try { (await transport.ConfigureAwait(false)).Dispose(); }
        catch (Exception) { /* The cancelled caller has already been released. */ }
        finally
        {
            linked.Dispose();
            state.Release();
        }
    }

    internal TimeSpan? GetRetryAfter(HttpResponseMessage response)
    {
        var retry = response.Headers.RetryAfter;
        var delay = retry?.Delta ?? (retry?.Date is { } date ? date - time.GetUtcNow() : (TimeSpan?)null);
        return delay > TimeSpan.Zero ? delay : null;
    }

    private void RecordDiagnostic(long generation, ProviderId provider, Uri destination, string? apiKey,
        long start, int? status, TransportErrorKind error)
    {
        string host = provider == ProviderId.OpenAiCompatible &&
            destination.IdnHost is not ("api.deepseek.com" or "localhost" or "127.0.0.1" or "::1")
            ? "[redacted]" : destination.IdnHost;
        string path = (provider, destination.AbsolutePath) switch
        {
            (ProviderId.EdgeFree, "/translator" or "/ttranslatev3") or
            (ProviderId.MyMemory, "/get") or (ProviderId.GoogleFree, "/translate_a/single") or
            (ProviderId.OpenAiCompatible, "/v1/chat/completions" or "/chat/completions") => destination.AbsolutePath,
            _ => "/[redacted]"
        };
        if (!string.IsNullOrEmpty(apiKey))
        {
            if (host.Contains(apiKey, StringComparison.OrdinalIgnoreCase)) host = "[redacted]";
            if (path.Contains(apiKey, StringComparison.OrdinalIgnoreCase)) path = "/[redacted]";
        }
        try
        {
            diagnostics!.Record(generation, provider, error, new(host, path, status, (long)time.GetElapsedTime(start).TotalMilliseconds));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // An unavailable diagnostic sink must not change the transport result or trigger fallback.
        }
    }

    public void Dispose()
    {
        GenerationState old;
        gate.EnterWriteLock();
        try
        {
            if (disposed) return;
            disposed = true;
            old = active;
        }
        finally { gate.ExitWriteLock(); }
        old.Retire();
        // Late responses still need to read the disposed flag under this lock.
    }

    private sealed class GenerationState
    {
        private readonly object sync = new();
        private readonly Dictionary<string, HttpClient> clients = new(StringComparer.OrdinalIgnoreCase);
        private readonly Uri aiBase;
        private int outstanding;
        private bool retired;

        internal GenerationState(long generation, AppConfig config)
        {
            aiBase = ProxyHttpClientFactory.ValidateApiBase(config.ApiBaseUrl);
            ProxyHttpClientFactory.ValidateProxy(config.Proxy);
            Snapshot = new(generation, config);
            Cancellation = new();
        }

        internal PolicySnapshot Snapshot { get; private set; }
        internal void RefreshSnapshot(AppConfig config) => Snapshot = Snapshot with { Config = config };
        internal CancellationTokenSource Cancellation { get; }

        internal bool Allows(ProviderId provider, Uri uri)
        {
            if (!ProxyHttpClientFactory.IsSafeDestination(uri)) return false;
            var config = Snapshot.Config;
            if (provider == ProviderId.OpenAiCompatible)
                return config.TranslationMode == TranslationMode.Ai && !config.HasUnreadableApiBaseUrl &&
                    aiBase.Scheme == uri.Scheme &&
                    aiBase.IdnHost.Equals(uri.IdnHost, StringComparison.OrdinalIgnoreCase) && aiBase.Port == uri.Port;
            bool allowFree = config.TranslationMode == TranslationMode.Free ||
                config.TranslationMode == TranslationMode.Ai && config.AllowAiFallback;
            if (!allowFree || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort) return false;
            return provider switch
            {
                ProviderId.EdgeFree => uri.IdnHost == "cn.bing.com" && uri.AbsolutePath is "/translator" or "/ttranslatev3",
                ProviderId.MyMemory => uri.IdnHost == "api.mymemory.translated.net",
                ProviderId.GoogleFree => uri.IdnHost == "translate.googleapis.com" &&
                    (config.EnableGoogleFallback || config.Proxy.Mode != ProxyMode.Direct),
                _ => false
            };
        }

        internal HttpClient AcquireClient(Uri uri, Func<Uri, ProxyConfig, HttpMessageHandler> factory)
        {
            lock (sync)
            {
                string origin = uri.GetLeftPart(UriPartial.Authority);
                if (!clients.TryGetValue(origin, out var client))
                {
                    client = new HttpClient(factory(uri, Snapshot.Config.Proxy)) { Timeout = Timeout.InfiniteTimeSpan };
                    clients.Add(origin, client);
                }
                outstanding++;
                return client;
            }
        }

        internal void Release()
        {
            lock (sync)
            {
                outstanding--;
                if (retired && outstanding == 0) DisposeTransport();
            }
        }

        internal void Retire()
        {
            // Token callbacks may synchronously call UpdatePolicy or Get Snapshot.
            try { Cancellation.Cancel(); }
            finally
            {
                lock (sync)
                {
                    retired = true;
                    if (outstanding == 0) DisposeTransport();
                }
            }
        }

        private void DisposeTransport()
        {
            foreach (var client in clients.Values) client.Dispose();
            Cancellation.Dispose();
        }
    }
}
