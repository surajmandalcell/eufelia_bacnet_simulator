namespace Eufelia.FieldNode.Offline;

// External merge sort. One fixed-size batch in memory and one contiguous disk range per point.
// The source ordinal makes the last correction at a duplicate timestamp deterministic.
internal sealed class HistoryIndex : IDisposable
{
    internal const int BatchSize = 65536;
    const int RecordSize = 32;
    readonly FileStream storage;
    readonly BinaryReader reader;
    readonly List<string> labels = [];
    internal sealed class Series(string name)
    {
        public string Name { get; } = name;
        public int Start;
        public int Count;
    }
    public IReadOnlyList<Series> Points { get; }
    public DateTimeOffset Start { get; }
    public DateTimeOffset End { get; }

    readonly record struct Entry(int Id, long Time, int Order, double Value, int Unit, int Quality)
    {
        public (int, long, int) Key => (Id, Time, Order);
        public void Write(BinaryWriter writer)
        {
            writer.Write(Id);
            writer.Write(Time);
            writer.Write(Order);
            writer.Write(Value);
            writer.Write(Unit);
            writer.Write(Quality);
        }

        public static Entry Read(BinaryReader source) => new(source.ReadInt32(), source.ReadInt64(),
            source.ReadInt32(), source.ReadDouble(), source.ReadInt32(), source.ReadInt32());
    }

    public HistoryIndex(IEnumerable<HistorySample> samples, string? scratch = null, CancellationToken cancellation = default)
    {
        FileStream Temp() => new(Path.Combine(scratch ?? Path.GetTempPath(), Path.GetRandomFileName()),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 8192, FileOptions.DeleteOnClose);

        storage = Temp();
        reader = new(storage);
        try
        {
            using var runs = Temp();
            var ids = new Dictionary<string, int>(StringComparer.Ordinal);
            var names = new Dictionary<string, int>(StringComparer.Ordinal);
            int Label(string text)
            {
                if (names.TryGetValue(text, out int key)) return key;
                if (names.Count == 65536 || text.Length > 128)
                    throw new InvalidDataException("Replay permits 65,536 distinct unit and quality labels of up to 128 characters.");
                names.Add(text, labels.Count);
                labels.Add(text);
                return labels.Count - 1;
            }

            var points = new List<Series>();
            var batch = new List<Entry>(BatchSize);
            using var writer = new BinaryWriter(runs);
            void FlushBatch()
            {
                batch.Sort(static (a, b) => a.Key.CompareTo(b.Key));
                foreach (var entry in batch) entry.Write(writer);
                batch.Clear();
            }

            Start = DateTimeOffset.MaxValue;
            End = DateTimeOffset.MinValue;
            int count = 0;
            foreach (var sample in samples)
            {
                cancellation.ThrowIfCancellationRequested();
                if (count == 512 * BatchSize) throw new InvalidDataException("History exceeds 33,554,432 samples.");
                if (!ids.TryGetValue(sample.Point, out int id))
                {
                    if (points.Count == 65536 || sample.Point.Length is 0 or > 512)
                        throw new InvalidDataException("Replay permits 65,536 point names of 1–512 characters.");
                    id = points.Count;
                    ids.Add(sample.Point, id);
                    points.Add(new(sample.Point));
                }
                if (sample.Time < Start) Start = sample.Time.ToUniversalTime();
                if (sample.Time > End) End = sample.Time.ToUniversalTime();
                batch.Add(new(id, sample.Time.UtcTicks, count++, sample.Value ?? double.NaN,
                    Label(sample.Unit), Label(sample.Quality)));
                if (batch.Count == BatchSize) FlushBatch();
            }
            if (count == 0) throw new InvalidDataException("History has no samples.");
            FlushBatch();
            writer.Flush();
            Points = points;
            Merge(runs, count, cancellation);
        }
        catch { Dispose(); throw; }
    }

    void Merge(FileStream runs, int count, CancellationToken cancellation)
    {
        using var output = new BinaryWriter(storage, System.Text.Encoding.UTF8, leaveOpen: true);
        var queue = new PriorityQueue<Entry, (int, long, int)>();
        // Buffer a page per run so interleaved time series do not force a disk seek for every sample.
        int runCount = (count + BatchSize - 1) / BatchSize;
        const int pageSize = 128;
        var pages = new BinaryReader[runCount];
        void Push(int run, int offset)
        {
            if (offset % pageSize == 0)
            {
                var buffer = (MemoryStream)pages[run].BaseStream;
                runs.Position = (long)offset * RecordSize;
                runs.ReadExactly(buffer.GetBuffer(), 0, Math.Min(count - offset, pageSize) * RecordSize);
                buffer.Position = 0;
            }
            var entry = Entry.Read(pages[run]);
            // Order is needed to resolve ties. The run follows from the original order.
            queue.Enqueue(entry, entry.Key);
        }
        int[] next = new int[runCount];
        for (int run = 0; run < next.Length; run++)
        {
            var page = new MemoryStream(pageSize * RecordSize);
            page.SetLength(page.Capacity);
            pages[run] = new BinaryReader(page);
            next[run] = run * BatchSize + 1;
            Push(run, run * BatchSize);
        }
        int written = 0;
        while (queue.TryDequeue(out var entry, out _))
        {
            int run = entry.Order / BatchSize;
            if (next[run] < Math.Min(count, (run + 1) * BatchSize)) Push(run, next[run]++);
            else pages[run].Dispose();
            cancellation.ThrowIfCancellationRequested();
            if (queue.TryPeek(out var following, out _) && following.Id == entry.Id && following.Time == entry.Time)
                continue;
            var point = Points[entry.Id];
            if (point.Count++ == 0) point.Start = written;
            entry.Write(output);
            written++;
        }
    }

    public HistorySample Read(Series point, int index)
    {
        long offset = (long)(point.Start + index) * RecordSize;
        if (storage.Position != offset) storage.Position = offset;
        var item = Entry.Read(reader);
        return new(new(item.Time, TimeSpan.Zero), point.Name, double.IsNaN(item.Value) ? null : item.Value,
            labels[item.Unit], labels[item.Quality]);
    }

    public int UpperBound(Series point, DateTimeOffset time)
    {
        int lo = 0, hi = point.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (Read(point, mid).Time <= time) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    public void Dispose() => reader.Dispose();
}
