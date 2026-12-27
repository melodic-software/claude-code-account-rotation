namespace ClaudeCodeAccountRotation.App.Tests.Switching;

internal sealed class TimerDrivenClock(DateTimeOffset start) : TimeProvider
{
    private readonly Lock _mutex = new();
    private readonly List<ScheduledTimer> _timers = [];
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_mutex)
        {
            return _now;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ScheduledTimer timer = new(this, callback, state);
        lock (_mutex)
        {
            _timers.Add(timer);
        }

        _ = timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan amount)
    {
        List<ScheduledTimer> ready = [];
        lock (_mutex)
        {
            _now += amount;
            foreach (ScheduledTimer timer in _timers)
            {
                if (!timer.Disposed && timer.DueAt is DateTimeOffset dueAt && _now >= dueAt)
                {
                    timer.DueAt = null;
                    ready.Add(timer);
                }
            }
        }

        foreach (ScheduledTimer timer in ready)
        {
            timer.Invoke();
        }
    }

    private sealed class ScheduledTimer(TimerDrivenClock owner, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset? DueAt { get; set; }

        public bool Disposed { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            _ = period;
            lock (owner._mutex)
            {
                if (Disposed)
                {
                    return false;
                }

                DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;
                return true;
            }
        }

        public void Invoke() => callback(state);

        public void Dispose()
        {
            lock (owner._mutex)
            {
                Disposed = true;
                DueAt = null;
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
