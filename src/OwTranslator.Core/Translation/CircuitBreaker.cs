namespace OwTranslator.Core.Translation;

public sealed class CircuitBreaker(TimeProvider clock)
{
    public static readonly TimeSpan MinCooldown = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan MaxRetryAfterCooldown = TimeSpan.FromMinutes(15);
    private readonly object sync = new();
    private int failures, networkFailures;
    private long? openedAt;
    private TimeSpan cooldown = MinCooldown;
    private bool probing;
    private long cycle;

    public bool IsCoolingDown
    {
        get { lock (sync) return openedAt is long start && (probing || clock.GetElapsedTime(start) < cooldown); }
    }

    public bool TryEnter(out long ticket)
    {
        lock (sync)
        {
            ticket = cycle;
            if (openedAt is not long opened) return true;
            if (probing || clock.GetElapsedTime(opened) < cooldown) return false;
            probing = true;
            ticket = ++cycle;
            return true;
        }
    }

    public void Record(long ticket, bool success, TimeSpan? retryAfter = null, bool networkFailure = false)
    {
        lock (sync)
        {
            if (ticket != cycle || openedAt.HasValue && !probing) return;
            bool wasProbing = probing;
            probing = false;
            if (success)
            {
                openedAt = null;
                failures = networkFailures = 0;
            }
            else
            {
                failures++;
                if (networkFailure) networkFailures++;
                if (wasProbing || retryAfter.HasValue || failures >= 3)
                {
                    openedAt = clock.GetTimestamp();
                    cooldown = retryAfter is { } delay && delay > MinCooldown
                        ? (delay < MaxRetryAfterCooldown ? delay : MaxRetryAfterCooldown)
                        : MinCooldown;
                    cycle++;
                }
            }
        }
    }

    internal void ResetNetworkFailures()
    {
        lock (sync)
        {
            if (networkFailures == 0) return;
            if (networkFailures >= failures)
            {
                openedAt = null;
                probing = false;
                cycle++;
            }
            failures = Math.Max(0, failures - networkFailures);
            networkFailures = 0;
        }
    }

    public void Abandon(long ticket)
    {
        lock (sync)
            if (cycle == ticket && probing) probing = false;
    }
}
