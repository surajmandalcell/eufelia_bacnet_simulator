using System.Globalization;
using System.Text;

namespace Eufelia.FieldNode.Offline;

internal readonly record struct HistorySample(DateTimeOffset Time, string Point, double? Value, string Unit, string Quality);

internal static class HistoryImport
{
    const int MaxColumns = 16384;
    static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static IEnumerable<HistorySample> Read(string path, TextWriter? warnings = null)
    {
        bool excel = Path.GetExtension(path).Equals(".xlsx", StringComparison.OrdinalIgnoreCase);
        using var file = File.OpenRead(path);
        bool epoch1904 = false;
        int row = 1;
        using var rows = (excel ? HistoryWorkbook.Rows(file, value => epoch1904 = value, n => row = n)
            : Csv(file)).GetEnumerator();
        if (!rows.MoveNext()) throw new InvalidDataException("History has no header.");
        var header = rows.Current;
        var keys = header.Select(h => h.ToLowerInvariant().Replace(" ", "").Replace("_", "")).ToArray();
        int Column(params string[] aliases) => Array.FindIndex(keys, aliases.Contains);
        int time = Column("timestamp", "datetime", "time", "date/time", "timeutc", "timestamputc", "date");
        int point = Column("point", "tag", "tagname", "pointname", "name", "sensor", "item", "itemid");
        int value = Column("value", "reading", "presentvalue", "pv");
        int unit = Column("unit", "units", "engineeringunits", "eu");
        int quality = Column("quality", "status", "qualitycode", "validity");
        if (time < 0) throw new InvalidDataException("Expected a timestamp column.");
        if (point >= 0 && value < 0) throw new InvalidDataException("Expected a value column with point.");
        var channels = new List<(int Index, string Name, string Unit, int Quality)>();
        if (point < 0)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            var qualities = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < header.Length; i++)
                if (header[i].EndsWith(".quality", StringComparison.OrdinalIgnoreCase))
                    qualities.Add(header[i][..^8], i);
            for (int i = 0; i < header.Length; i++)
            {
                if (i == time || i == quality || header[i].EndsWith(".quality", StringComparison.OrdinalIgnoreCase)) continue;
                string name = header[i], units = "";
                if (name.LastIndexOf('[') is > 0 and var pos && name.EndsWith(']'))
                    (name, units) = (name[..pos].TrimEnd(), name[(pos + 1)..^1].Trim());
                if (name == "" || !names.Add(name)) throw new InvalidDataException($"Empty or duplicate point '{name}'.");
                channels.Add((i, name, units, qualities.GetValueOrDefault(name, quality)));
            }
            if (channels.Count == 0) throw new InvalidDataException("Expected at least one point column.");
        }

        while (rows.MoveNext())
        {
            if (!excel) row++;
            var cells = rows.Current;
            if (cells.Length > header.Length) throw new InvalidDataException($"Row {row} exceeds the header width.");
            string Get(int i) => i < 0 || i >= cells.Length ? "" : cells[i];
            var date = Get(time);
            DateTimeOffset instant;
            if (excel && double.TryParse(date, NumberStyles.Float, Invariant, out double serial)
                && serial is >= 0 and < 2957000)
            {
                // Excel reserves a whole day for a date that never occurred.
                if (!epoch1904 && serial is >= 60 and < 61)
                {
                    (warnings ?? Console.Error).WriteLine($"Row {row} skipped. Excel serial {serial:R} refers to the nonexistent date 1900-02-29.");
                    continue;
                }
                var epoch = epoch1904 ? new DateTime(1904, 1, 1) : new DateTime(1899, 12, serial < 60 ? 31 : 30);
                // Decimal Excel days can fall a few ticks short of an exact hour.
                double milliseconds = Math.Round(serial * TimeSpan.FromDays(1).TotalMilliseconds);
                instant = new DateTimeOffset(epoch.AddMilliseconds(milliseconds), TimeSpan.Zero);
            }
            else if (!TryTime(date, out instant))
                throw new InvalidDataException($"Row {row} has an invalid timestamp '{date}'.");
            if (point >= 0)
                yield return Sample(instant, Get(point), Get(value), Get(unit), Get(quality), row);
            else
                foreach (var channel in channels)
                    yield return Sample(instant, channel.Name, Get(channel.Index), channel.Unit, Get(channel.Quality), row);
        }
    }

    internal static bool TryTime(string text, out DateTimeOffset time)
    {
        time = default;
        if (text.Length is 10 or 13 && long.TryParse(text, NumberStyles.None, Invariant, out long unix))
        {
            time = DateTimeOffset.FromUnixTimeMilliseconds(text.Length == 10 ? unix * 1000 : unix);
            return true;
        }
        // A time without a date would silently depend on today's date.
        return text.Count(c => c is '-' or '/') >= 2 && DateTimeOffset.TryParse(text, Invariant,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out time);
    }

    static HistorySample Sample(DateTimeOffset time, string point, string raw, string unit, string quality, int row)
    {
        if (point.Length is 0 or > 512 || unit.Length > 128 || quality.Length > 128)
            throw new InvalidDataException($"Row {row} needs a point (1–512 characters), unit and quality (up to 128 each).");
        if (quality.ToLowerInvariant() is not ("" or "good" or "valid" or "ok" or "true" or "1" or "192" or "0xc0" or "good (192)" or "interpolated"))
            return new(time, point, null, unit, quality);
        var token = raw.ToLowerInvariant();
        if (token is "" or "-" or "null" or "nan" or "n/a" or "#n/a" or "missing" or "no data")
            return new(time, point, null, unit, "missing");
        double? number = token switch
        {
            "on" or "true" or "active" or "occupied" => 1,
            "off" or "false" or "inactive" or "unoccupied" => 0,
            _ => null
        };
        if (number.HasValue && unit == "") unit = "binary";
        if (!number.HasValue)
        {
            if (!double.TryParse(raw, NumberStyles.Float, Invariant, out double parsed) || !double.IsFinite(parsed))
                return new(time, point, null, unit, "invalid");
            number = parsed;
        }
        return new(time, point, number, unit, quality == "" ? "good" : quality);
    }

    static IEnumerable<string[]> Csv(Stream file)
    {
        using var reader = new StreamReader(file, new UTF8Encoding(false, true));
        var fields = new List<string>();
        var text = new StringBuilder();
        char delimiter = '\0';
        bool quoted = false, closed = false;
        int length = 0;
        while (true)
        {
            int next = reader.Read();
            if (next < 0 && quoted) throw new InvalidDataException("Unterminated CSV quote.");
            char c = next < 0 ? '\n' : (char)next;
            if (++length > 4_194_304 || text.Length > 65536)
                throw new InvalidDataException("CSV exceeds 4 Mi characters per row or 64 Ki per field.");
            if (quoted)
            {
                if (c != '"') text.Append(c);
                else if (reader.Peek() == '"') { reader.Read(); text.Append('"'); }
                else { quoted = false; closed = true; }
                continue;
            }
            if (delimiter == '\0' && c is ',' or ';' or '\t' or '|') delimiter = c;
            if (c is '\r' or '\n' || c == delimiter)
            {
                if (fields.Count == MaxColumns) throw new InvalidDataException("Too many CSV columns.");
                fields.Add(text.ToString().Trim());
                text.Clear();
                closed = false;
                if (c == delimiter) continue;
                if (c == '\r' && reader.Peek() == '\n') reader.Read();
                if (fields.Count > 1 || fields[0] != "") yield return fields.ToArray();
                if (next < 0) yield break;
                fields.Clear();
                length = 0;
            }
            else if (c == '"' && text.Length == 0 && !closed) quoted = true;
            else if (closed || c == '"') throw new InvalidDataException("Unexpected character in quoted CSV field.");
            else text.Append(c);
        }
    }
}
