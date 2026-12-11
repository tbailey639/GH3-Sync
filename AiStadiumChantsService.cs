using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace GH3_Sync;

public record StadiumChantsResult(bool Success, string Message, double DurationSeconds);

/// <summary>
/// Full-Song Per-Song Stadium Crowd Singalong Engine (v3):
/// Strictly uses THIS song's own vocal/melodic audio (zero foreign song bleed, zero chorus claps).
/// Combines a -12 st (octave-down) chest unison layer, 16-voice stereo arena choir (S/M ~ 2.0),
/// and a key-tuned crowd sustain bed continuously audible across Intro, Verses, Solos, and Choruses.
/// Mixed directly into Backing Stream 2 during Honeycomb compilation so it plays cleanly in all modes.
/// </summary>
public class AiStadiumChantsService
{
    public static readonly string PortablePythonExe = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "GH3-Sync", "tools", "ai", "python", "python.exe");

    public async Task<StadiumChantsResult> GenerateStadiumChantsAsync(
        string songAudioPath,
        string chartPath,
        double bpm,
        Action<int, string>? onProgress = null,
        string? stemsDirectory = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(songAudioPath) || !File.Exists(songAudioPath))
                return new StadiumChantsResult(false, "Song audio file not found.", 0);

            var ffmpeg = HoneycombCompilerService.EnsureFfmpeg(HoneycombCompilerService.FindHoneycombDirectory());
            if (string.IsNullOrEmpty(ffmpeg) || !File.Exists(ffmpeg))
                return new StadiumChantsResult(false, "FFmpeg engine not found.", 0);

            string songDir = Path.GetDirectoryName(songAudioPath)!;
            string outCrowdWav = Path.Combine(songDir, "song_crowd.wav");

            onProgress?.Invoke(15, "Scanning song energy & melodic sections for full-song stadium chanting...");

            // Locate stems directory if already separated (preferred for crystal-clear vocal + hook isolation)
            string resolvedStemsDir = "";
            if (!string.IsNullOrWhiteSpace(stemsDirectory) && Directory.Exists(stemsDirectory))
            {
                resolvedStemsDir = stemsDirectory;
            }
            else
            {
                var stemsSub = Path.Combine(songDir, "stems");
                if (Directory.Exists(stemsSub))
                {
                    var foundVox = Directory.GetFiles(stemsSub, "vocals.wav", SearchOption.AllDirectories).FirstOrDefault()
                                ?? Directory.GetFiles(stemsSub, "guitar.wav", SearchOption.AllDirectories).FirstOrDefault();
                    if (!string.IsNullOrEmpty(foundVox))
                        resolvedStemsDir = Path.GetDirectoryName(foundVox)!;
                }
            }

            if (File.Exists(PortablePythonExe))
            {
                onProgress?.Invoke(35, "Synthesizing full-song stadium crowd (-12 st unison + 16-voice stereo arena choir)...");
                var (pyOk, durSec, pyErr) = await RunPythonFullSongCrowdAsync(
                    songAudioPath, chartPath, resolvedStemsDir, outCrowdWav, ffmpeg, onProgress);
                if (pyOk && File.Exists(outCrowdWav) && new FileInfo(outCrowdWav).Length > 100_000)
                {
                    SetSongIniCrowdFlag(songDir, true);
                    onProgress?.Invoke(100, $"Full-song stadium crowd track ready ({durSec:F1}s)!");
                    return new StadiumChantsResult(true, $"Generated full-song per-song stadium crowd track ({durSec:F1}s).", durSec);
                }
            }

            // Pure-FFmpeg self-contained fallback when AI Python is not installed
            onProgress?.Invoke(45, "Synthesizing full-song stereo stadium choir via FFmpeg DSP...");
            var (ffOk, ffDur, ffErr) = await RunFfmpegFallbackCrowdAsync(songAudioPath, outCrowdWav, ffmpeg);
            if (ffOk && File.Exists(outCrowdWav) && new FileInfo(outCrowdWav).Length > 50_000)
            {
                SetSongIniCrowdFlag(songDir, true);
                onProgress?.Invoke(100, $"Full-song stadium crowd track ready ({ffDur:F1}s)!");
                return new StadiumChantsResult(true, $"Generated full-song stadium crowd track via FFmpeg ({ffDur:F1}s).", ffDur);
            }

            return new StadiumChantsResult(false, $"Stadium crowd synthesis failed: {ffErr}", 0);
        }
        catch (Exception ex)
        {
            return new StadiumChantsResult(false, $"Error generating stadium chants: {ex.Message}", 0);
        }
    }

    public static void SetSongIniCrowdFlag(string projectDir, bool enabled)
    {
        try
        {
            var iniPath = Path.Combine(projectDir, "song.ini");
            if (!File.Exists(iniPath)) return;
            var lines = File.ReadAllLines(iniPath).ToList();
            int idx = lines.FindIndex(l => l.TrimStart().StartsWith("enable_stadium_chants", StringComparison.OrdinalIgnoreCase));
            if (enabled)
            {
                if (idx >= 0) lines[idx] = "enable_stadium_chants = true";
                else lines.Add("enable_stadium_chants = true");
            }
            else if (idx >= 0)
            {
                lines.RemoveAt(idx);
            }
            File.WriteAllLines(iniPath, lines);
        }
        catch { }
    }

    private static async Task<(bool Ok, double DurationSeconds, string Error)> RunPythonFullSongCrowdAsync(
        string songAudioPath,
        string chartPath,
        string stemsDir,
        string outCrowdWav,
        string ffmpegExe,
        Action<int, string>? onProgress)
    {
        string tempScript = Path.Combine(Path.GetTempPath(), $"gh3_chant_v3_{Guid.NewGuid():N}.py");
        try
        {
            var pyCode = """
import sys, os, math, re, subprocess, json
import numpy as np
import soundfile as sf
import librosa
from scipy import signal, ndimage

song_path = sys.argv[1]
chart_path = sys.argv[2] if len(sys.argv) > 2 else ""
stems_dir = sys.argv[3] if len(sys.argv) > 3 else ""
out_wav = sys.argv[4]
ffmpeg = sys.argv[5]

SR = 48000
SR_P = 24000

def decode_48k_stereo(src, tmp_p):
    subprocess.run([ffmpeg, "-y", "-i", src, "-ac", "2", "-ar", str(SR), "-c:a", "pcm_s16le", tmp_p], check=True, capture_output=True)
    y, _ = sf.read(tmp_p, dtype="float32", always_2d=True)
    try: os.remove(tmp_p)
    except: pass
    return y

def pad_trim(arr, n):
    if len(arr) >= n: return arr[:n]
    out = np.zeros((n, arr.shape[1]), dtype=np.float32)
    out[:len(arr)] = arr
    return out

def bp(data, lo, hi, sr=SR):
    sos = signal.butter(3, [lo, min(hi, sr * 0.45)], btype="bandpass", fs=sr, output="sos")
    out = np.empty_like(data)
    for ch in range(data.shape[1]):
        out[:, ch] = signal.sosfiltfilt(sos, data[:, ch]).astype(np.float32)
    return out

def strip_claps(stereo):
    mono = stereo.mean(axis=1)
    hop = 240
    pad = (hop - (len(mono) % hop)) % hop
    fr = np.sqrt(np.mean(np.pad(mono, (0, pad)).reshape(-1, hop) ** 2, axis=1) + 1e-10)
    fast = ndimage.uniform_filter1d(fr, size=3)
    slow = ndimage.median_filter(fr, size=31)
    ratio = fast / (slow + 0.006)
    g = ndimage.uniform_filter1d(np.where(ratio > 1.75, 1.0 / (1.0 + ((ratio - 1.75) ** 2) * 4.0), 1.0), size=5)
    t_f = np.arange(len(g)) * hop + hop * 0.5
    gs = np.interp(np.arange(len(stereo), dtype=np.float64), t_f, g).astype(np.float32)
    return stereo * gs[:, None]

tmp_base = os.path.join(os.path.dirname(out_wav), f"_chant_tmp_{os.getpid()}")
master = decode_48k_stereo(song_path, tmp_base + "_m.wav")
n = len(master)

has_stems = bool(stems_dir and os.path.isdir(stems_dir))
vox_p = os.path.join(stems_dir, "vocals.wav") if has_stems else ""
gtr_p = os.path.join(stems_dir, "guitar.wav") if has_stems else ""
oth_p = os.path.join(stems_dir, "other.wav") if has_stems else ""
pno_p = os.path.join(stems_dir, "piano.wav") if has_stems else ""

if os.path.exists(vox_p) and (os.path.exists(gtr_p) or os.path.exists(oth_p)):
    vox_raw = pad_trim(decode_48k_stereo(vox_p, tmp_base + "_v.wav"), n)
    gtr_raw = pad_trim(decode_48k_stereo(gtr_p, tmp_base + "_g.wav"), n) if os.path.exists(gtr_p) else np.zeros((n,2), dtype=np.float32)
    oth_raw = pad_trim(decode_48k_stereo(oth_p, tmp_base + "_o.wav"), n) if os.path.exists(oth_p) else np.zeros((n,2), dtype=np.float32)
    pno_raw = pad_trim(decode_48k_stereo(pno_p, tmp_base + "_p.wav"), n) if os.path.exists(pno_p) else np.zeros((n,2), dtype=np.float32)
    hook_raw = 0.45 * gtr_raw + 0.40 * oth_raw + 0.35 * pno_raw
else:
    # Mid-channel vocal/melody extraction when stems absent
    mid_sig = 0.5 * (master[:, 0] + master[:, 1])
    side_sig = 0.5 * (master[:, 0] - master[:, 1])
    vox_raw = np.stack([mid_sig, mid_sig], axis=1).astype(np.float32)
    hook_raw = np.stack([0.6 * mid_sig + 0.4 * side_sig, 0.6 * mid_sig - 0.4 * side_sig], axis=1).astype(np.float32)

vox_c = bp(strip_claps(vox_raw), 200.0, 3800.0)
hook_c = bp(strip_claps(hook_raw), 220.0, 2600.0)
if float(np.sqrt(np.mean(vox_c ** 2))) < 0.008:
    vox_c = hook_c

# Tight open-air stadium diffuser IR (1.05s tail with distinct early reflections, zero muddy cathedral smear)
rng = np.random.default_rng(2026)
ir_len = int(1.05 * SR_P)
t_ir = np.arange(ir_len, dtype=np.float32) / SR_P
dec_ir = np.exp(-5.4 * t_ir)
sos_ir = signal.butter(3, [200.0, 3400.0], btype="bandpass", fs=SR_P, output="sos")
ir = np.zeros((ir_len, 2), dtype=np.float32)
for ch in range(2):
    f_ir = signal.sosfilt(sos_ir, rng.standard_normal(ir_len).astype(np.float32)).astype(np.float32) * dec_ir
    f_ir[:int(0.018 * SR_P)] = 0.0
    ir[:, ch] = f_ir
ir /= (np.sqrt(np.sum(ir ** 2) / 2.0) + 1e-9)

v24 = vox_c[::2].astype(np.float32)
h24 = hook_c[::2].astype(np.float32)
n24 = len(v24)
vm = 0.5 * (v24[:, 0] + v24[:, 1])
hm = 0.5 * (h24[:, 0] + h24[:, 1])

hop24 = 240
pad24 = (hop24 - (n24 % hop24)) % hop24
vr = np.sqrt(np.mean(np.pad(vm, (0, pad24)).reshape(-1, hop24) ** 2, axis=1) + 1e-10)
vn = np.clip(ndimage.uniform_filter1d(vr, size=18) / (float(np.percentile(vr, 72)) + 0.012), 0.0, 1.0)
v_pres = np.interp(np.arange(n24, dtype=np.float64), np.arange(len(vn)) * hop24 + hop24 * 0.5, vn).astype(np.float32)

def pshift(sig, st):
    y = librosa.effects.pitch_shift(sig, sr=SR_P, n_steps=st, n_fft=1024, hop_length=256)[:n24]
    if len(y) < n24: y = np.pad(y, (0, n24 - len(y)))
    return y

def m_rms(sig, tgt=0.08):
    r = float(np.sqrt(np.mean(sig ** 2))) + 1e-8
    return (sig * (tgt / r)).astype(np.float32)

# Unison/octave-locked stadium crowd layers (natural chest + articulated syllable core + bright air)
oct_v = pshift(vm, -12.0)
sub_v = pshift(vm, -0.24)
up_v = pshift(vm, +0.22)
air_v = pshift(vm, +0.52)
oct_h = pshift(hm, -12.0)

v_core = 0.34 * m_rms(oct_v) + 0.28 * m_rms(sub_v) + 0.24 * m_rms(up_v) + 0.14 * m_rms(air_v)
h_core = 0.55 * m_rms(oct_h, 0.065) + 0.45 * m_rms(hm, 0.065)
sm_l = signal.fftconvolve(h_core, ir[:, 0], mode="full")[:n24]
sm_r = signal.fftconvolve(h_core, ir[:, 1], mode="full")[:n24]

bed_w = 0.32 + 0.68 * (1.0 - v_pres)
vox_w = 0.72 + 0.28 * v_pres
idx_base = np.arange(n24, dtype=np.float64)
t_sec = idx_base / SR_P
src_a = v_core * vox_w + 0.36 * sm_l * bed_w
src_b = v_core * vox_w + 0.36 * sm_r * bed_w

# 16-voice staggered stadium crowd (tighter 8-48ms delays so words & chants stay punchy and readable)
vl = np.zeros(n24, dtype=np.float32); vr_s = np.zeros(n24, dtype=np.float32)
n_v = 16
for v in range(n_v):
    b_s = (8.0 + 42.0 * v / (n_v - 1) + rng.uniform(-1.8, 1.8)) * 0.001 * SR_P
    lfo = 0.28 + rng.uniform(0.0, 0.55)
    ph = rng.uniform(0.0, 2.0 * math.pi)
    sw = rng.uniform(2.0, 4.2) * 0.001 * SR_P
    si = np.clip(idx_base - b_s - np.sin(2.0 * math.pi * lfo * t_sec + ph) * sw, 0.0, n24 - 1.0001)
    lay = np.interp(si, idx_base, src_a if v % 2 == 0 else src_b).astype(np.float32)
    pan = 0.06 + 0.88 * (v / (n_v - 1))
    pol = 1.0 if (v % 4 < 2) else -1.0
    vl += lay * math.cos(pan * math.pi * 0.5)
    vr_s += lay * math.sin(pan * math.pi * 0.5) * (1.0 if abs(pan - 0.5) < 0.22 else pol)

choir = np.tanh(np.stack([vl / (n_v * 0.35), vr_s / (n_v * 0.35)], axis=1) * 1.40).astype(np.float32) * 0.82
wet = np.stack([
    signal.fftconvolve(choir[:, 0], ir[:, 0], mode="full")[:n24],
    signal.fftconvolve(choir[:, 1], ir[:, 1], mode="full")[:n24]
], axis=1).astype(np.float32)

# Favor articulated dry multi-voice choir (68%) over stadium reflections (26%) + subtle riff chant bed
blended = 0.68 * choir + 0.26 * wet + 0.16 * np.stack([sm_l, sm_r], axis=1) * bed_w[:, None]
mid_s = 0.5 * (blended[:, 0] + blended[:, 1]) * 0.72
side_s = 0.5 * (blended[:, 0] - blended[:, 1]) * 1.30
wide = np.stack([mid_s + side_s, mid_s - side_s], axis=1).astype(np.float32)
sos_eq = signal.butter(3, [200.0, 3600.0], btype="bandpass", fs=SR_P, output="sos")
b1, a1 = signal.iirpeak(380.0, 0.85, fs=SR_P)
b2, a2 = signal.iirpeak(1750.0, 0.95, fs=SR_P)
for ch in range(2):
    x = signal.sosfiltfilt(sos_eq, wide[:, ch]).astype(np.float32)
    wide[:, ch] = x + 0.22 * signal.lfilter(b1, a1, x).astype(np.float32) + 0.38 * signal.lfilter(b2, a2, x).astype(np.float32)
wide = strip_claps(wide)

up_l = signal.resample_poly(wide[:, 0], 2, 1)[:n]
up_r = signal.resample_poly(wide[:, 1], 2, 1)[:n]
if len(up_l) < n:
    up_l = np.pad(up_l, (0, n - len(up_l)))
    up_r = np.pad(up_r, (0, n - len(up_r)))
choir48 = np.stack([up_l, up_r], axis=1).astype(np.float32)

# Dynamic section swell across the entire song (verses/solos sit clearly at 0.80, choruses/peaks swell to 1.00)
hop_g = 1200
n_g = (n + hop_g - 1) // hop_g
t_g = (np.arange(n_g) * hop_g + hop_g * 0.5) / SR
dur_s = n / SR
pad_m = (hop_g - (n % hop_g)) % hop_g
m_fr = np.sqrt(np.mean(np.pad(master.mean(axis=1), (0, pad_m)).reshape(-1, hop_g) ** 2, axis=1) + 1e-10)
m_norm = np.clip(ndimage.uniform_filter1d(m_fr, size=48) / (float(np.percentile(m_fr, 85)) + 1e-5), 0.0, 1.0)
sec_g = (0.78 + 0.22 * m_norm).astype(np.float32)

fade_in = np.clip((t_g - 0.25) / 1.15, 0.0, 1.0)
fade_out = np.clip(((dur_s - 0.35) - t_g) / 1.25, 0.0, 1.0)
gate = np.interp(np.arange(n, dtype=np.float64), t_g * SR, sec_g * fade_in * fade_out).astype(np.float32)

# 2s AGC leveling so Crowd maintains clear, unmistakable stadium audibility (~ -5.5 dB rel mix across full song)
hop_agc = 2400
n_agc = n // hop_agc
m_sq = np.mean((master[:n_agc * hop_agc].reshape(n_agc, hop_agc, 2)) ** 2, axis=(1, 2))
c_sq = np.mean((choir48[:n_agc * hop_agc].reshape(n_agc, hop_agc, 2)) ** 2, axis=(1, 2))
em_2s = np.sqrt(ndimage.uniform_filter1d(m_sq, size=35) + 1e-10)
ec_2s = np.sqrt(ndimage.uniform_filter1d(c_sq, size=35) + 1e-10)
desired_ratio = 10.0 ** (-5.6 / 20.0)
g_agc = np.interp(np.arange(n_agc) * hop_agc, np.arange(len(gate)) * (n / len(gate)), gate)
active_em = em_2s[em_2s > 0.020]
base_scale = float(np.median(active_em * desired_ratio)) / max(1e-5, float(np.median(ec_2s[ec_2s > 0.005]))) if len(active_em) else 0.45
raw_gain = np.clip(np.where(em_2s >= 0.012, (em_2s * desired_ratio * np.clip(g_agc, 0.0, 1.0)) / np.maximum(ec_2s, 1e-4), 0.0), 0.0, base_scale * 2.8)
sm_gain = ndimage.gaussian_filter1d(raw_gain.astype(np.float64), sigma=14.0) * np.clip((em_2s - 0.008) / 0.010, 0.0, 1.0)
gain_n = np.interp(np.arange(n, dtype=np.float64), (np.arange(n_agc) + 0.5) * hop_agc, sm_gain).astype(np.float32)
edge_f = np.where(gate > 0.0, np.clip(gate / 0.25, 0.0, 1.0), 0.0)

final_crowd = (choir48 * (gain_n * edge_f)[:, None]).astype(np.float32)
pk = float(np.max(np.abs(final_crowd))) + 1e-9
if pk > 0.92:
    final_crowd = final_crowd * (0.92 / pk)
sf.write(out_wav, final_crowd, SR, subtype="PCM_16")
print(json.dumps({"ok": True, "duration_s": round(dur_s, 2)}))
""";
            File.WriteAllText(tempScript, pyCode);

            var psi = new ProcessStartInfo
            {
                FileName = PortablePythonExe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add(tempScript);
            psi.ArgumentList.Add(songAudioPath);
            psi.ArgumentList.Add(chartPath ?? "");
            psi.ArgumentList.Add(stemsDir ?? "");
            psi.ArgumentList.Add(outCrowdWav);
            psi.ArgumentList.Add(ffmpegExe);

            var p = Process.Start(psi);
            if (p == null) return (false, 0, "Could not launch Python.");
            string stdout = await p.StandardOutput.ReadToEndAsync();
            string stderr = await p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();

            double dur = 0;
            var m = Regex.Match(stdout, @"""duration_s""\s*:\s*([0-9.]+)");
            if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                dur = d;
            if (dur <= 0) dur = ProbeDurationSec(ffmpegExe, songAudioPath);
            return (p.ExitCode == 0 && File.Exists(outCrowdWav), dur, stderr);
        }
        catch (Exception ex)
        {
            return (false, 0, ex.Message);
        }
        finally
        {
            try { if (File.Exists(tempScript)) File.Delete(tempScript); } catch { }
        }
    }

    private static async Task<(bool Ok, double DurationSeconds, string Error)> RunFfmpegFallbackCrowdAsync(
        string songAudioPath, string outCrowdWav, string ffmpegExe)
    {
        try
        {
            double dur = ProbeDurationSec(ffmpegExe, songAudioPath);
            // Full-song pitch-shifted octave chest unison + wide diffused arena hall + dynaudnorm (zero claps)
            string fc =
                "[0:a]pan=mono|c0=0.5*c0+0.5*c1,highpass=f=180,lowpass=f=3000,asplit=3[v0][v1][v2];" +
                "[v0]asetrate=24000,aresample=48000,atempo=2.0,volume=0.85[oct];" +
                "[v1]asetrate=47350,aresample=48000,atempo=1.0137,volume=0.55[det1];" +
                "[v2]asetrate=48650,aresample=48000,atempo=0.9866,volume=0.55[det2];" +
                "[oct][det1][det2]amix=inputs=3:duration=longest:normalize=0," +
                "aecho=0.85:0.78:32|59|91|137:0.42|0.34|0.26|0.18," +
                "chorus=0.6:0.8:42:0.4:0.25:2," +
                "extrastereo=m=2.2," +
                "dynaudnorm=f=400:g=15:p=0.5:m=4," +
                "volume=-8dB,alimiter=limit=0.92[out]";

            var psi = new ProcessStartInfo
            {
                FileName = ffmpegExe,
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(songAudioPath);
            psi.ArgumentList.Add("-filter_complex");
            psi.ArgumentList.Add(fc);
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("[out]");
            psi.ArgumentList.Add("-ar");
            psi.ArgumentList.Add("48000");
            psi.ArgumentList.Add("-ac");
            psi.ArgumentList.Add("2");
            psi.ArgumentList.Add("-c:a");
            psi.ArgumentList.Add("pcm_s16le");
            psi.ArgumentList.Add(outCrowdWav);

            using var proc = Process.Start(psi);
            if (proc == null) return (false, 0, "Could not launch FFmpeg.");
            string err = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();
            return (proc.ExitCode == 0 && File.Exists(outCrowdWav), dur, err);
        }
        catch (Exception ex)
        {
            return (false, 0, ex.Message);
        }
    }

    private static double ProbeDurationSec(string ffmpegExe, string audioPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpegExe,
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(audioPath);
            using var p = Process.Start(psi);
            if (p == null) return 0;
            string stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(5000);
            var m = Regex.Match(stderr, @"Duration:\s*(\d+):(\d+):([0-9.]+)");
            if (m.Success)
                return int.Parse(m.Groups[1].Value) * 3600 + int.Parse(m.Groups[2].Value) * 60 + double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
        }
        catch { }
        return 0;
    }
}
