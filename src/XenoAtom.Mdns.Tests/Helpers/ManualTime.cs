// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;

namespace XenoAtom.Mdns.Tests;

/// <summary>
/// A clock that only moves when the test says so. What is due happens on the thread of the test, in the order of its time, and at the same time in the order in which it was planned.
/// </summary>
internal sealed class ManualTime : TimeProvider
{
    /// <summary>In real time. It only ends a test that has failed, and is long enough for a computer that is busy with other things.</summary>
    private static readonly TimeSpan s_longestWait = TimeSpan.FromSeconds(30);

    private static readonly DateTimeOffset s_start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly Lock _gate = new();
    private readonly PriorityQueue<(ManualTimer? Timer, int Version, Action? Action), (long Time, long Order)> _queue = new();
    private long _now;
    private long _order;
    private long _sleep;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>Gets the time since the start.</summary>
    internal TimeSpan Now => new(Volatile.Read(ref _now));

    /// <summary>Gets how many timers wait.</summary>
    internal int ActiveTimers { get; private set; }

    /// <summary>Gets how often a timer has fired.</summary>
    internal long FiredTimers { get; private set; }

    public override long GetTimestamp() => Volatile.Read(ref _now);

    public override DateTimeOffset GetUtcNow() => s_start + new TimeSpan(Volatile.Read(ref _now) + Volatile.Read(ref _sleep));

    /// <summary>The computer sleeps: only the clock on the wall goes on.</summary>
    internal void Sleep(TimeSpan time) => Interlocked.Add(ref _sleep, time.Ticks);

    /// <summary>Does something later.</summary>
    internal void Plan(TimeSpan delay, Action action)
    {
        lock (_gate) _queue.Enqueue((null, 0, action), (_now + delay.Ticks, _order++));
    }

    internal void Advance(double seconds) => Advance(TimeSpan.FromSeconds(seconds));

    internal void Advance(TimeSpan time)
    {
        var end = _now + time.Ticks;
        while (RunNext(end))
        {
        }
        Volatile.Write(ref _now, end);
    }

    /// <summary>
    /// Moves the clock from one event to the next until something has happened. When nothing is due, this waits in real time without moving the clock: another thread can need a moment to see what has happened, or to plan the next thing.
    /// </summary>
    /// <param name="condition">What is waited for.</param>
    /// <param name="limit">The time on this clock after which the test has failed.</param>
    internal async Task AdvanceUntilAsync(Func<bool> condition, TimeSpan limit)
    {
        var end = _now + limit.Ticks;
        var waiting = Stopwatch.StartNew();
        while (!condition())
        {
            if (RunNext(end))
            {
                waiting.Restart();
                continue;
            }
            if (waiting.Elapsed > s_longestWait) Assert.Fail($"It has not happened, and nothing more is due in {limit}. The time is {Now}.");
            await Task.Delay(1);
        }
    }

    /// <summary>Moves the clock by a time that ends in any case, and lets the task end that waits for it.</summary>
    internal async Task<T> FinishAsync<T>(Task<T> task, double seconds)
    {
        Advance(seconds);
        return await task.WaitAsync(s_longestWait);
    }

    /// <summary>Waits in real time until another thread has done something. The clock does not move.</summary>
    internal static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var waiting = Stopwatch.StartNew(); !condition(); await Task.Delay(1))
        {
            if (waiting.Elapsed > s_longestWait) Assert.Fail("It has not happened");
        }
    }

    /// <summary>Moves the clock until a task has ended.</summary>
    internal async Task<T> AdvanceUntilAsync<T>(Task<T> task, TimeSpan limit)
    {
        await AdvanceUntilAsync(() => task.IsCompleted, limit);
        return await task;
    }

    /// <summary>Moves the clock until a task has ended.</summary>
    internal async Task AdvanceUntilAsync(Task task, TimeSpan limit)
    {
        await AdvanceUntilAsync(() => task.IsCompleted, limit);
        await task;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Assert.AreEqual(Timeout.InfiniteTimeSpan, period);
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Does the next thing that is due.</summary>
    private bool RunNext(long end)
    {
        Action? action;
        lock (_gate)
        {
            (ManualTimer? Timer, int Version, Action? Action) next;
            (long Time, long Order) priority;
            while (_queue.TryPeek(out next, out priority) && next.Timer is { } changed && changed.Version != next.Version) _queue.Dequeue(); // It was changed meanwhile, so the clock does not stop here.
            if (_queue.Count == 0 || priority.Time > end) return false;
            _queue.Dequeue();
            Volatile.Write(ref _now, Math.Max(_now, priority.Time));
            action = next.Action;
            if (next.Timer is { } timer)
            {
                timer.Version++;
                timer.IsActive = false;
                ActiveTimers--;
                FiredTimers++;
                action = timer.Fire;
            }
        }
        action!();
        return true;
    }

    private sealed class ManualTimer(ManualTime time, TimerCallback callback, object? state) : ITimer
    {
        internal int Version;
        internal bool IsActive;

        internal void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (time._gate)
            {
                Version++;
                if (IsActive) time.ActiveTimers--;
                IsActive = dueTime != Timeout.InfiniteTimeSpan;
                if (!IsActive) return true;
                time.ActiveTimers++;
                time._queue.Enqueue((this, Version, null), (time._now + dueTime.Ticks, time._order++));
            }
            return true;
        }

        public void Dispose() => Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
