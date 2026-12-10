namespace OwTranslator.Core.Translation;

public sealed class CircuitBreaker(TimeProvider clock)
{
    private readonly object sync = new();
    private int failures;
    private long? openedAt;
    private long cycle;

    public bool IsCoolingDown
    {
        get { lock (sync) return openedAt is long start && clock.GetElapsedTime(start) < TimeSpan.FromSeconds(60); }
    }

    public bool TryEnter(out long ticket)
    {
        lock (sync)
        {
            ticket = cycle;
            if (openedAt is not long opened) return true;
            if (clock.GetElapsedTime(opened) < TimeSpan.FromSeconds(60)) return false;
            openedAt = null;
            failures = 0;
            return true;
        }
    }

    public void Record(long ticket, bool success)
    {
        lock (sync)
        {
            if (ticket != cycle || openedAt.HasValue) return;
            if (success) failures = 0;
            else if (++failures >= 3)
            {
                openedAt = clock.GetTimestamp();
                cycle++;
            }
        }
    }
}
