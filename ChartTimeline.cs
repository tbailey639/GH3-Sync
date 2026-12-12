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

    private static readonly Regex Tempo = new(@"^B\s+(\d+)\s*$");
    private static readonly Regex Section = new("^E\\s+\"section\\s+([^\"]+)\"\\s*$", RegexOptions.IgnoreCase);

    private (int Index, string Value) Marker(long tick, bool tempo)
    {
        var (start, end) = Range(tempo ? "SyncTrack" : "Events");
        for (int i = start; i < end; i++)
        {
            var evt = Event.Match(lines[i]);
            if (!evt.Success) continue;
            var at = long.Parse(evt.Groups[1].Value);
            if (at > tick) return (i, "");
            if (at != tick) continue;
            var marker = (tempo ? Tempo : Section).Match(evt.Groups[2].Value);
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
