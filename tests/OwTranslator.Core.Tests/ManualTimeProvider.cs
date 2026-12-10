namespace OwTranslator.Core.Tests;

/// <summary>Advance runs all due timers in timestamp order, including timers scheduled by their callbacks.</summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly object sync = new();
    private readonly HashSet<ManualTimer> timers = [];
    private long ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() { lock (sync) return ticks; }
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp());

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan duration)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(duration.Ticks);
        long target = checked(GetTimestamp() + duration.Ticks);
        while (true)
        {
            ManualTimer? timer;
            lock (sync)
            {
                timer = timers.MinBy(t => t.Due);
                if (timer is null || timer.Due > target)
                {
                    ticks = target;
                    return;
                }
                ticks = timer.Due;
                if (timer.Period > 0) timer.Due += timer.Period;
                else timers.Remove(timer);
            }
            timer.Fire();
        }
    }

    private sealed class ManualTimer(ManualTimeProvider clock, TimerCallback callback, object? state) : ITimer
    {
        private bool disposed;
        internal long Due { get; set; }
        internal long Period { get; private set; }
        internal void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock.sync)
            {
                if (disposed) return false;
                clock.timers.Remove(this);
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    Due = clock.ticks + dueTime.Ticks;
                    Period = period.Ticks;
                    clock.timers.Add(this);
                }
                return true;
            }
        }

        public void Dispose()
        {
            lock (clock.sync)
            {
                disposed = true;
                clock.timers.Remove(this);
            }
        }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
