using System.IO;
using System.Text.RegularExpressions;

namespace GH3_Sync;

// Preserve all unedited lines, including special notes, tempo, lyrics and other instruments.
public sealed class ChartTimeline
{
    private readonly List<string> lines;
    private record Edit(int Index, string[] Before, string[] After);
    private readonly Stack<Edit> undo = new();
    private readonly Stack<Edit> redo = new();
    private static readonly Regex Event = new(@"^\s*(\d+)\s*=\s*(.*)$");
    private static readonly Regex Note = new(@"^\s*(\d+)\s*=\s*N\s+([0-4])\s+(\d+)\s*$");
    public int Resolution { get; }
    public string[] Tracks { get; }
    public bool Changed => undo.Count > 0;
    public IReadOnlyList<string> Lines => lines;

    public ChartTimeline(IEnumerable<string> source)
    {
        lines = source.ToList();
        var resolution = lines.Select(s => Regex.Match(s, @"^\s*Resolution\s*=\s*(\d+)\s*$", RegexOptions.IgnoreCase)).FirstOrDefault(m => m.Success);
        if (resolution == null || !int.TryParse(resolution.Groups[1].Value, out var ticks) || ticks < 4 || ticks > 100000)
            throw new InvalidDataException("This chart has no supported tick resolution.");
        Resolution = ticks;
        Tracks = new[] { "ExpertSingle", "HardSingle", "MediumSingle", "EasySingle" }
            .Where(name => lines.Any(line => line.Trim() == $"[{name}]")).ToArray();
        if (Tracks.Length == 0) throw new InvalidDataException("No five-fret single guitar tracks found.");
        foreach (var track in Tracks) Range(track);
    }

    private (int Start, int End) Range(string track)
    {
        var header = lines.FindIndex(s => s.Trim() == $"[{track}]");
        if (header < 0 || header + 1 >= lines.Count || lines[header + 1].Trim() != "{")
            throw new InvalidDataException("Unsupported chart section.");
        int end = lines.FindIndex(header + 2, s => s.Trim() == "}" || s.TrimStart().StartsWith('['));
        if (end < 0 || lines[end].Trim() != "}") throw new InvalidDataException("Incomplete chart section.");
        return (header + 2, end);
    }

    public IEnumerable<(long Tick, int Fret, long Length)> Notes(string track)
    {
        var (start, end) = Range(track);
        for (int i = start; i < end; i++)
        {
            var m = Note.Match(lines[i]);
            if (m.Success) yield return (long.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), long.Parse(m.Groups[3].Value));
        }
    }

    public void Toggle(string track, long tick, int fret, long length)
    {
        if (tick < 0 || fret is < 0 or > 4 || length < 0) throw new ArgumentOutOfRangeException();
        var (start, end) = Range(track);
        var insert = end;
        for (int i = start; i < end; i++)
        {
            var m = Event.Match(lines[i]);
            if (!m.Success) continue;
            var at = long.Parse(m.Groups[1].Value);
            if (at > tick) { insert = i; break; }
            if (at != tick) continue;
            if (Regex.IsMatch(m.Groups[2].Value, @"^N\s+7\b")) throw new InvalidOperationException("This tick contains an open note.");
            var note = Note.Match(lines[i]);
            if (!note.Success || int.Parse(note.Groups[2].Value) != fret) continue;
            Replace(i, 1, []);
            return;
        }
        var text = $"  {tick} = N {fret} {length}";
        Replace(insert, 0, [text]);
    }

    private void Replace(int start, int count, string[] after)
    {
        var before = lines.GetRange(start, count).ToArray();
        if (before.SequenceEqual(after)) return;
        lines.RemoveRange(start, count);
        lines.InsertRange(start, after);
        undo.Push(new(start, before, after));
        redo.Clear();
    }

    public (long Offset, int Fret, long Length)[] CopyBar(string track, long tick) =>
        Notes(track).Where(n => n.Tick >= tick && n.Tick < tick + 4L * Resolution)
            .Select(n => (n.Tick - tick, n.Fret, n.Length)).ToArray();

    public void PasteBar(string track, long tick, (long Offset, int Fret, long Length)[] notes)
    {
        if (notes.Length == 0) throw new InvalidOperationException("Copy four beats containing notes first.");
        var (start, end) = Range(track);
        var ordered = notes.OrderBy(n => n.Offset).ToArray();
        var output = new List<string>();
        int first = end, next = 0;
        var targets = ordered.Select(n => (Tick: checked(n.Offset + tick), n.Fret)).ToHashSet();
        var ticks = targets.Select(n => n.Tick).ToHashSet();
        void InsertUntil(long limit)
        {
            while (next < ordered.Length && ordered[next].Offset + tick < limit)
            {
                var n = ordered[next++];
                output.Add($"  {tick + n.Offset} = N {n.Fret} {n.Length}");
            }
        }
        int i = start;
        for (; i < end; i++)
        {
            var evt = Event.Match(lines[i]);
            if (evt.Success)
            {
                long at = long.Parse(evt.Groups[1].Value);
                if (at < tick) continue;
                if (at >= tick + 4L * Resolution) break;
                first = Math.Min(first, i);
                var match = Note.Match(lines[i]);
                if ((match.Success && targets.Contains((at, int.Parse(match.Groups[2].Value)))) ||
                    (ticks.Contains(at) && Regex.IsMatch(evt.Groups[2].Value, @"^N\s+7\b")))
                    throw new InvalidOperationException($"Paste stopped at tick {at}. A fret or open note overlaps.");
                InsertUntil(at);
            }
            if (first != end) output.Add(lines[i]);
        }
        InsertUntil(long.MaxValue);
        first = Math.Min(first, i);
        Replace(first, i - first, output.ToArray());
    }

    public int RebuildDifficultyWindow(string track, long tick)
    {
        var (gap, maxFret, chord) = track switch
        {
            "HardSingle" => (Resolution / 2, 4, 2),
            "MediumSingle" => (Resolution * 3 / 4, 3, 2),
            "EasySingle" => (Resolution, 2, 1),
            _ => throw new InvalidOperationException("Choose Easy, Medium or Hard to rebuild from Expert.")
        };
        long limit = checked(tick + 4L * Resolution);
        var expert = CopyBar("ExpertSingle", tick);
        if (expert.Length == 0) throw new InvalidOperationException("No fretted Expert notes in these four beats.");
        var (start, end) = Range(track);
        int first = start;
        long At(int index)
        {
            var evt = Event.Match(lines[index]);
            if (!evt.Success || !long.TryParse(evt.Groups[1].Value, out var time))
                throw new InvalidDataException("Unsupported event in this track.");
            return time;
        }
        while (first < end && At(first) < tick) first++;
        int after = first;
        var events = new List<(long Tick, string Line)>();
        while (after < end && At(after) < limit)
        {
            var line = lines[after];
            if (!Note.IsMatch(line))
            {
                if (Regex.IsMatch(line, @"=\s*N\s+"))
                    throw new InvalidOperationException("Open or modified notes in the destination need manual editing.");
                events.Add((At(after), line));
            }
            after++;
        }
        if (Notes(track).Any(n => n.Tick < tick && n.Length > tick - n.Tick))
            throw new InvalidOperationException("An earlier sustain crosses this window. Choose an earlier beat.");
        int added = 0;
        long last = -gap;
        var groups = expert.GroupBy(n => n.Offset).OrderBy(g => g.Key).ToArray();
        for (int i = 0; i < groups.Length; i++)
        {
            var group = groups[i];
            if (group.Key - last < gap) continue;
            last = group.Key;
            long next = groups.Skip(i + 1).FirstOrDefault(g => g.Key - last >= gap)?.Key ?? limit - tick;
            foreach (var n in group.OrderBy(n => n.Fret).DistinctBy(n => Math.Min(maxFret, n.Fret)).Take(chord))
            {
                long at = tick + n.Offset;
                events.Add((at, $"  {at} = N {Math.Min(maxFret, n.Fret)} {Math.Min(n.Length, next - n.Offset)}"));
                added++;
            }
        }
        Replace(first, after - first, events.OrderBy(e => e.Tick).Select(e => e.Line).ToArray());
        return added;
    }

    private static readonly Regex Tempo = new(@"^B\s+(\d+)\s*$");
    private static readonly Regex Section = new("^E\\s+\"section\\s+([^\"]+)\"\\s*$", RegexOptions.IgnoreCase);

    private static readonly Regex Anchor = new(@"^A\s+(\d+)\s*$");

    private (int Index, string Value) Marker(long tick, bool tempo, bool anchor = false)
    {
        var (start, end) = Range(tempo ? "SyncTrack" : "Events");
        for (int i = start; i < end; i++)
        {
            var evt = Event.Match(lines[i]);
            if (!evt.Success) continue;
            var at = long.Parse(evt.Groups[1].Value);
            if (at > tick) return (i, "");
            if (at != tick) continue;
            var marker = (anchor ? Anchor : tempo ? Tempo : Section).Match(evt.Groups[2].Value);
            if (marker.Success) return (i, marker.Groups[1].Value);
        }
        return (end, "");
    }

    public string ReadMarker(long tick, bool tempo)
    {
        var value = Marker(tick, tempo).Value;
        return tempo && int.TryParse(value, out int bpm) ? (bpm / 1000m).ToString() : value;
    }

    public void SetMarker(long tick, bool tempo, string value)
    {
        var (index, existing) = Marker(tick, tempo);
        value = value.Trim();
        string payload;
        if (tempo)
        {
            if (!decimal.TryParse(value, System.Globalization.NumberStyles.AllowDecimalPoint, null, out var bpm)
                || bpm < 1 || bpm > 999) throw new ArgumentException("Enter a BPM from 1 to 999.");
            payload = $"B {decimal.Round(bpm * 1000)}";
        }
        else
        {
            if (value.Length is 0 or > 80 || value.Any(char.IsControl) || value.IndexOfAny(['"', '\\', '{', '}']) >= 0)
                throw new ArgumentException("Use a short section name without quotes, braces or backslashes.");
            payload = $"E \"section {value}\"";
        }
        Replace(index, existing.Length == 0 ? 0 : 1, [$"  {tick} = {payload}"]);
    }

    public string ReadAnchor(long tick)
    {
        var raw = Marker(tick, true, true).Value;
        return long.TryParse(raw, out var micros) ? (micros / 1000000m).ToString("0.######") : "";
    }

    public void SetAnchor(long tick, string value)
    {
        if (tick < 0) throw new ArgumentOutOfRangeException(nameof(tick));
        var (index, existing) = Marker(tick, true, true);
        string[] replacement = [];
        if (!string.IsNullOrWhiteSpace(value))
        {
            if (!decimal.TryParse(value.Trim(), System.Globalization.NumberStyles.AllowDecimalPoint, null, out var time)
                || time < 0 || time > long.MaxValue / 1000000m)
                throw new ArgumentException("Enter a nonnegative time in seconds.");
            replacement = [$"  {tick} = A {decimal.Round(time * 1000000m)}"];
        }
        else if (existing.Length == 0) return;
        // Validate a copy so a rejected edit cannot destroy redo history.
        int count = existing.Length == 0 ? 0 : 1;
        var candidate = new ChartTimeline(lines.Take(index).Concat(replacement).Concat(lines.Skip(index + count)));
        candidate.AudioGrid(tick / Resolution);
        Replace(index, count, replacement);
    }

    // Audio positions at each of the sixteen grid columns and the end of the loop.
    public double[] AudioGrid(long beat)
    {
        var (start, end) = Range("SyncTrack");
        double seconds = 0;
        var offset = lines.FirstOrDefault(s => Regex.IsMatch(s, @"^\s*Offset\s*=", RegexOptions.IgnoreCase));
        if (offset != null && (!double.TryParse(offset.Split('=', 2)[1].Trim().Trim('"'),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out seconds)
            || !double.IsFinite(seconds))) throw new InvalidDataException("Unsupported chart offset.");

        var changes = new List<(long Tick, int Rate)>();
        var anchors = new List<(long Tick, double Time)>();
        long previousTick = 0;
        for (int i = start; i < end; i++)
        {
            var evt = Event.Match(lines[i]);
            if (!evt.Success) continue;
            var body = evt.Groups[2].Value;
            if (!Regex.IsMatch(body, @"^[AB](?:\s|$)")) continue;
            if (!long.TryParse(evt.Groups[1].Value, out var tick) || tick < previousTick)
                throw new InvalidDataException("Timing events must be in tick order.");
            previousTick = tick;
            if (body.StartsWith('A'))
            {
                var marker = Anchor.Match(body);
                if (!marker.Success || !long.TryParse(marker.Groups[1].Value, out var micros))
                    throw new InvalidDataException($"Invalid timing anchor at tick {tick}.");
                var time = micros / 1000000d;
                if (anchors.Count > 0 && (tick == anchors[^1].Tick || time <= anchors[^1].Time)
                    || tick > 0 && time <= 0)
                    throw new InvalidDataException("Anchor ticks and times must increase.");
                anchors.Add((tick, time));
                continue;
            }
            var tempo = Tempo.Match(body);
            if (!tempo.Success || !int.TryParse(tempo.Groups[1].Value, out var rate) || rate <= 0)
                throw new InvalidDataException("Check BPM values.");
            changes.Add((tick, rate));
        }
        if (changes.Count == 0 || changes[0].Tick != 0)
            throw new InvalidDataException("Set BPM at beat 1 for audio preview.");
        // Integrate BPM first. Scale elapsed time between locked points, keeping
        // relative tempo changes inside each span. Offset is applied only once.
        int current = 0;
        double elapsed = 0;
        double Nominal(long target)
        {
            while (current + 1 < changes.Count && changes[current + 1].Tick <= target)
            {
                elapsed += (changes[current + 1].Tick - changes[current].Tick) * 60000d / Resolution / changes[current].Rate;
                current++;
            }
            return elapsed + (target - changes[current].Tick) * 60000d / Resolution / changes[current].Rate;
        }

        if (anchors.Count == 0 || anchors[0].Tick != 0) anchors.Insert(0, (0, 0));
        var points = anchors.Select(a => (At: Nominal(a.Tick), a.Time)).ToArray();
        current = 0;
        elapsed = 0;
        int segment = 0;
        var grid = new double[17];
        for (int i = 0; i < grid.Length; i++)
        {
            var at = Nominal(checked(beat * Resolution + (long)i * Resolution / 4));
            while (segment + 1 < points.Length && points[segment + 1].At <= at) segment++;
            var left = points[segment];
            double delta = at - left.At;
            if (segment + 1 < points.Length)
            {
                var right = points[segment + 1];
                delta *= (right.Time - left.Time) / (right.At - left.At);
            }
            grid[i] = seconds + left.Time + delta;
            if (!double.IsFinite(grid[i]) || i > 0 && grid[i] <= grid[i - 1])
                throw new InvalidDataException("Check anchor spacing and chart offset.");
        }
        return grid;
    }

    public void Step(bool forward)
    {
        var source = forward ? redo : undo;
        if (!source.TryPop(out var change)) return;
        var replacement = forward ? change.After : change.Before;
        lines.RemoveRange(change.Index, forward ? change.Before.Length : change.After.Length);
        lines.InsertRange(change.Index, replacement);
        (forward ? undo : redo).Push(change);
    }
}
