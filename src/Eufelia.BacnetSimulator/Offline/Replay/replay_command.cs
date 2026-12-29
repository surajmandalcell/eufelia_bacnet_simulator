using System.Globalization;
using System.Xml;

namespace Eufelia.FieldNode.Offline;

internal static class ReplayCommand
{
    const string Usage = """
        eufelia-fieldnode offline replay --input HISTORY [--speed FACTOR] [--seek UTC]
            [--interpolate POINT]... [--interval SECONDS] [--loop] [--interactive] [--paused]
        Output is simulated history in UTC CSV. See replay.md for import formats.
        Controls on stdin: pause, play, seek UTC, rewind, speed FACTOR, loop on|off, show, quit
        """;

    public static int Run(string[] args) => Run(args, Console.In, Console.Out, Console.Error);

    internal static int Run(string[] args, TextReader input, TextWriter output, TextWriter error,
        TimeProvider? timer = null)
    {
        timer ??= TimeProvider.System;
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        try
        {
            string? path = null;
            DateTimeOffset? seek = null;
            TimeSpan? interval = null;
            decimal speed = 1;
            bool interactive = false, paused = false, loop = false;
            var analog = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < args.Length; i++)
            {
                string Value() => ++i < args.Length ? args[i] :
                    throw new ArgumentException($"Missing value for {args[i - 1]}.");
                switch (args[i])
                {
                    case "--input": path = Value(); break;
                    case "--speed": speed = Number(Value()); break;
                    case "--seek": seek = Time(Value()); break;
                    case "--interval":
                        var seconds = Number(Value());
                        if (seconds is < 0.0000001m or > 31536000m)
                            throw new ArgumentException("Interval must be between one tick and 365 days.");
                        interval = TimeSpan.FromTicks((long)(seconds * TimeSpan.TicksPerSecond));
                        break;
                    case "--interpolate":
                        if (analog.Count == 65536) throw new ArgumentException("Too many interpolation points.");
                        analog.Add(Value());
                        break;
                    case "--interactive": interactive = true; break;
                    case "--paused": interactive = paused = true; break;
                    case "--loop": loop = true; break;
                    default:
                        if (path != null || args[i].StartsWith('-')) throw new ArgumentException($"Unknown option {args[i]}.");
                        path = args[i];
                        break;
                }
            }
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException(Usage);

            using var stop = new CancellationTokenSource();
            void Cancel(object? sender, ConsoleCancelEventArgs e) { e.Cancel = true; stop.Cancel(); }
            Console.CancelKeyPress += Cancel;
            try
            {
                using var index = new HistoryIndex(HistoryImport.Read(path, error), cancellation: stop.Token);
                var clock = new ReplayClock(index, analog, interval) { Speed = speed, Loop = loop };
                if (seek.HasValue) clock.Seek(seek.Value);
                if (!paused) clock.Play();
                void Write(HistorySample sample) => output.WriteLine(string.Join(',',
                    sample.Time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), Csv(sample.Point),
                    sample.Value?.ToString("R", CultureInfo.InvariantCulture), Csv(sample.Unit), Csv(sample.Quality)));
                void Show()
                {
                    foreach (var sample in clock.Snapshot()) Write(sample);
                }

                output.WriteLine("timestamp,point,value,unit,quality");
                Show();
                output.Flush();
                if (interactive) error.WriteLine(Usage);
                Task<string?>? command = interactive ? Task.Run(input.ReadLine) : null;
                bool ControlPending() => command is { IsCompletedSuccessfully: true, Result: not null };
                var last = timer.GetTimestamp();
                while (!stop.IsCancellationRequested)
                {
                    long now = timer.GetTimestamp();
                    clock.Advance(timer.GetElapsedTime(last, now), Write, stop.Token, ControlPending);
                    last = now;
                    output.Flush();
                    if (command is { IsCompleted: true })
                    {
                        string? line = command.GetAwaiter().GetResult();
                        if (line == null) command = null;
                        else
                        {
                            var parts = line.Trim().Split(' ', 2, StringSplitOptions.TrimEntries);
                            switch (parts)
                            {
                                case [""]: break;
                                case ["quit"]: return 0;
                                case ["pause"]: clock.Pause(); Show(); break;
                                case ["play"]: clock.Play(); break;
                                case ["rewind"]: clock.Rewind(); Show(); break;
                                case ["seek", var date]: clock.Seek(Time(date)); Show(); break;
                                case ["speed", var factor]: clock.Speed = Number(factor); break;
                                case ["loop", "on"]: clock.Loop = true; break;
                                case ["loop", "off"]: clock.Loop = false; break;
                                case ["show"]: Show(); break;
                                default: error.WriteLine($"Unknown replay control '{line}'."); break;
                            }
                            output.Flush();
                            command = Task.Run(input.ReadLine);
                            continue;
                        }
                    }
                    if (command != null) Task.WaitAny([command], clock.WaitMilliseconds, stop.Token);
                    else if (clock.Paused) break;
                    else stop.Token.WaitHandle.WaitOne(clock.WaitMilliseconds);
                }
                return 0;
            }
            finally { Console.CancelKeyPress -= Cancel; }
        }
        catch (OperationCanceledException) { return 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidDataException or XmlException or NotSupportedException)
        {
            error.WriteLine($"Replay failed. {ex.Message}");
            return 2;
        }
    }

    static string Csv(string value) => value.IndexOfAny([',', '"', '\n', '\r']) < 0
        ? value : "\"" + value.Replace("\"", "\"\"") + "\"";

    static decimal Number(string value) =>
        decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number)
            ? number : throw new ArgumentException($"Invalid number '{value}'.");

    static DateTimeOffset Time(string value) => HistoryImport.TryTime(value, out var result)
        ? result : throw new ArgumentException($"Invalid timestamp '{value}'.");
}
