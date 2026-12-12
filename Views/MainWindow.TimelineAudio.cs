using System.IO;
using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace GH3_Sync.Views;

public partial class MainWindow
{
    private Action<long> AddTimelineAudio(Window owner, StackPanel panel, ChartTimeline chart, string source)
    {
        string audio = CrAudioPathBox.Text.Trim();
        if (!File.Exists(audio))
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(source))!;
            audio = new[] { "song.ogg", "song.wav", "song.mp3", "guitar.ogg" }
                .Select(name => Path.Combine(folder, name)).FirstOrDefault(File.Exists) ?? "";
        }
        var controls = new WrapPanel();
        var caption = LabelText("");
        var waveform = new Canvas { Height = 64, ClipToBounds = true, Background = GetFrozenBrush("#101724") };
        var strip = new Grid();
        strip.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        strip.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16, GridUnitType.Star) });
        Grid.SetColumn(waveform, 1);
        strip.Children.Add(waveform);
        panel.Children.Add(controls);
        panel.Children.Add(strip);
        SoundPlayer? player = null;
        MemoryStream? stream = null;
        TimelineAudio? clip = null;
        double[]? positions = null;
        CancellationTokenSource? decoding = null;
        long current = 0;
        void Stop()
        {
            if (player != null)
            {
                player.Stop();
                player.Dispose();
                player = null;
            }
            stream?.Dispose();
            stream = null;
        }
        void Render()
        {
            waveform.Children.Clear();
            if (clip == null || waveform.ActualWidth <= 0) return;
            var width = waveform.ActualWidth / clip.Peaks.Length;
            double max = Math.Max(0.01, clip.Peaks.Max());
            for (int i = 0; i < clip.Peaks.Length; i++)
            {
                var height = Math.Max(1, clip.Peaks[i] * 56 / max);
                var bar = new System.Windows.Shapes.Rectangle
                {
                    Width = Math.Max(1, width - 1), Height = height,
                    Fill = GetFrozenBrush((i / 40) % 2 == 0 ? "#48C6F5" : "#FCA742")
                };
                Canvas.SetLeft(bar, i * width);
                Canvas.SetTop(bar, (64 - height) / 2);
                waveform.Children.Add(bar);
            }
        }
        var loop = ActionButton("Loop 4 beats", () =>
        {
            if (clip == null) return;
            Stop();
            try
            {
                StopAudioPreview();
                stream = new MemoryStream(clip.Wave, writable: false);
                player = new SoundPlayer(stream);
                player.PlayLooping();
                caption.Text = $"Looping beats {current + 1}–{current + 4} • {Path.GetFileName(audio)}";
            }
            catch (Exception ex) { Stop(); caption.Text = ex.Message; }
        });
        loop.IsEnabled = false;
        var stop = ActionButton("Stop", () =>
        {
            Stop();
            if (clip != null) caption.Text = $"Stopped • {Path.GetFileName(audio)}";
        });
        void Clear()
        {
            decoding?.Cancel();
            decoding = null;
            Stop();
            loop.IsEnabled = false;
            clip = null;
            positions = null;
            waveform.Children.Clear();
        }
        async void Refresh(long beat)
        {
            current = beat;
            if (!File.Exists(audio)) { Clear(); caption.Text = "Choose audio for a waveform and loop."; return; }
            double[] grid;
            try { grid = chart.AudioGrid(beat); }
            catch (Exception ex) { Clear(); caption.Text = ex.Message; return; }
            if (positions != null && grid.SequenceEqual(positions)) return;
            Clear();
            positions = grid;
            using var job = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            decoding = job;
            caption.Text = $"Reading {Path.GetFileName(audio)}…";
            try
            {
                await Task.Delay(140, job.Token);
                var preview = await Task.Run(async () =>
                {
                    var ff = HoneycombCompilerService.EnsureFfmpeg(HoneycombCompilerService.FindHoneycombDirectory());
                    if (!File.Exists(ff)) throw new IOException("Install FFmpeg in Tools & Stems for audio preview.");
                    return await TimelineAudio.DecodeAsync(ff, audio, grid, AppConfig.Current.AudioPreviewVolume, job.Token);
                }, job.Token);
                if (job != decoding) return;
                clip = preview;
                loop.IsEnabled = true;
                caption.Text = $"{Path.GetFileName(audio)} • {grid[0]:0.000}–{grid[^1]:0.000} s";
                Render();
            }
            catch (Exception ex)
            {
                if (job != decoding) return;
                positions = null;
                caption.Text = job.IsCancellationRequested ? "Audio preview timed out." : ex.Message;
            }
            finally { if (job == decoding) decoding = null; }
        }
        controls.Children.Add(ActionButton("Choose audio", () =>
        {
            var picker = new Microsoft.Win32.OpenFileDialog { Filter = "Preview audio|*.wav;*.mp3;*.ogg;*.flac;*.m4a" };
            if (picker.ShowDialog(owner) != true) return;
            Clear();
            audio = picker.FileName;
            Refresh(current);
        }));
        controls.Children.Add(loop);
        controls.Children.Add(stop);
        controls.Children.Add(caption);
        waveform.SizeChanged += (_, _) => Render();
        owner.Closed += (_, _) => Clear();
        return Refresh;
    }
}
