namespace OwTranslator.Core.Translation;

public sealed class CircuitBreaker(TimeProvider clock)
{
    private readonly object sync = new();
    private int failures;
    private long? openedAt;
    private TimeSpan cooldown = TimeSpan.FromSeconds(60);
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

    public void Record(long ticket, bool success, TimeSpan? retryAfter = null)
    {
        lock (sync)
        {
            if (ticket != cycle || openedAt.HasValue && !probing) return;
            bool wasProbing = probing;
            probing = false;
            if (success)
            {
                openedAt = null;
                failures = 0;
            }
            else if (wasProbing || retryAfter.HasValue || ++failures >= 3)
            {
                openedAt = clock.GetTimestamp();
                cooldown = retryAfter is { } delay && delay > TimeSpan.FromSeconds(60)
                    ? delay : TimeSpan.FromSeconds(60);
                cycle++;
            }
        }
    }

    public void Abandon(long ticket)
    {
        lock (sync)
            if (cycle == ticket && probing) probing = false;
    }
}
