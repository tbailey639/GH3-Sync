using System.IO;
using System.Text.RegularExpressions;

namespace GH3_Sync;

// Preserve all unedited lines, including special notes, tempo, lyrics and other instruments.
public sealed class ChartTimeline
{
    private readonly List<string> lines;
    private readonly Stack<(int Index, string Line, bool Remove)> undo = new();
    private readonly Stack<(int Index, string Line, bool Remove)> redo = new();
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
            undo.Push((i, lines[i], false));
            redo.Clear();
            lines.RemoveAt(i);
            return;
        }
        var text = $"  {tick} = N {fret} {length}";
        lines.Insert(insert, text);
        redo.Clear();
        undo.Push((insert, text, true));
    }

    public void Step(bool forward)
    {
        var source = forward ? redo : undo;
        if (!source.TryPop(out var change)) return;
        if (change.Remove) lines.RemoveAt(change.Index);
        else lines.Insert(change.Index, change.Line);
        (forward ? undo : redo).Push((change.Index, change.Line, !change.Remove));
    }
}
