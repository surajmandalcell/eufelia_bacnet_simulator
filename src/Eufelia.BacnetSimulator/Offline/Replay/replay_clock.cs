using Eufelia.FieldNode.Simulation;

namespace Eufelia.FieldNode.Offline;

// The index owns disk storage. One clock owns the current pair of samples for every point.
internal sealed class ReplayClock
{
    readonly HistoryIndex history;
    readonly PriorityQueue<Cursor, (long Time, int Id)> pending = new();
    readonly Cursor[] cursors;
    readonly TimeSpan? interval;
    DateTimeOffset? frame;
    decimal fraction;
    decimal speed = 1;

    public DateTimeOffset Start => history.Start;
    public DateTimeOffset End => history.End;
    public DateTimeOffset Now { get; private set; }
    public bool Paused { get; private set; } = true;
    public bool Loop { get; set; }
    public decimal Speed
    {
        get => speed;
        set => speed = value is >= 0.001m and <= 1000000m ? value :
            throw new ArgumentException("Use a speed from 0.001 to 1000000.");
    }

    sealed class Cursor(HistoryIndex.Series series, int id, bool linear)
    {
        public readonly HistoryIndex.Series Series = series;
        public readonly int Id = id;
        public int Position;
        public HistorySample? Previous, Next;

        public HistorySample At(DateTimeOffset now)
        {
            if (Previous is not { } before)
                return new(now, Series.Name, null, Next?.Unit ?? "", "missing");
            if (!linear || before.Time == now || before.Value is not double a ||
                Next is not { Value: double b } after || before.Unit != after.Unit ||
                before.Unit.ToLowerInvariant() is "binary" or "bool" or "boolean" or "state" or "enum" or "on/off")
                return before with { Time = now };
            var part = (double)(now - before.Time).Ticks / (after.Time - before.Time).Ticks;
            return before with { Time = now, Value = a * (1 - part) + b * part, Quality = "interpolated" };
        }
    }

    public ReplayClock(HistoryIndex history, IEnumerable<string>? interpolate = null, TimeSpan? interval = null)
    {
        this.history = history;
        if (interval <= TimeSpan.Zero) throw new ArgumentException("Interval must be positive.");
        this.interval = interval;
        var analog = new HashSet<string>(interpolate ?? [], StringComparer.Ordinal);
        cursors = history.Points.Select((point, id) => new Cursor(point, id, analog.Remove(point.Name))).ToArray();
        if (analog.Count > 0) throw new ArgumentException($"Unknown interpolation point '{analog.First()}'.");
        Rewind();
    }

    public void Pause() => Paused = true;
    public void Play() => Paused = false;
    public void Rewind() => Seek(Start);
    public void Sync(SimClock clock) => Seek(new DateTimeOffset(clock.Now, TimeSpan.Zero));

    public void Seek(DateTimeOffset time)
    {
        if (time < Start || time > End) throw new ArgumentException($"Seek outside {Start:O} to {End:O}.");
        Now = time.ToUniversalTime();
        fraction = 0;
        pending.Clear();
        foreach (var cursor in cursors)
        {
            cursor.Position = history.UpperBound(cursor.Series, Now);
            cursor.Previous = cursor.Position == 0 ? null : history.Read(cursor.Series, cursor.Position - 1);
            Schedule(cursor);
        }
        ScheduleFrame();
    }

    void Schedule(Cursor cursor)
    {
        cursor.Next = cursor.Position < cursor.Series.Count ? history.Read(cursor.Series, cursor.Position) : null;
        if (cursor.Next is { } sample) pending.Enqueue(cursor, (sample.Time.UtcTicks, cursor.Id));
    }

    void ScheduleFrame() => frame = interval is { } step && step <= End - Now ? Now + step : null;

    public IEnumerable<HistorySample> Snapshot()
    {
        foreach (var cursor in cursors) yield return cursor.At(Now);
    }

    DateTimeOffset NextTime()
    {
        var next = pending.TryPeek(out var c, out _) ? c.Next!.Value.Time : End;
        return frame is { } tick && tick < next ? tick : next;
    }

    public int WaitMilliseconds => Paused ? 100 :
        (int)Math.Clamp(decimal.Ceiling((NextTime() - Now).Ticks / Speed / TimeSpan.TicksPerMillisecond), 1, 100);

    // Process recorded events even when a slow writer causes one update to span multiple samples.
    public void Advance(TimeSpan elapsed, Action<HistorySample> emit, CancellationToken token = default,
        Func<bool>? controlPending = null)
    {
        if (elapsed < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(elapsed));
        if (Paused) return;
        decimal ticks = elapsed.Ticks * Speed + fraction;
        fraction = ticks % 1;
        ticks -= fraction;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (Now == End)
            {
                if (!Loop || Start == End) { Pause(); return; }
                var remainder = fraction;
                Rewind();
                fraction = remainder;
                foreach (var sample in Snapshot()) emit(sample);
            }
            var due = NextTime();
            long distance = (due - Now).Ticks;
            if (ticks < distance) { Now = Now.AddTicks((long)ticks); return; }
            ticks -= distance;
            Now = due;
            bool full = frame == Now;
            while (pending.TryPeek(out var cursor, out var key) && key.Time == Now.UtcTicks)
            {
                pending.Dequeue();
                var sample = cursor.Next!.Value;
                cursor.Previous = sample;
                cursor.Position++;
                Schedule(cursor);
                if (!full) emit(sample);
            }
            if (full)
            {
                foreach (var sample in Snapshot()) emit(sample);
                ScheduleFrame();
            }
            // A short loop at high speed can generate events faster than stdout can accept them.
            // Yield at a complete timestamp so a pending command still acts on a coherent frame.
            if (controlPending?.Invoke() == true) return;
        }
    }
}
