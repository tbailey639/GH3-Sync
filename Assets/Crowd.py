"""Render an audience response from a separated vocal. Time zero stays aligned to the song."""
import sys, subprocess
import numpy as np
import soundfile as sf
from scipy import ndimage, signal

def render(source, dest, ffmpeg):
    rate = 24000
    pcm = subprocess.run([ffmpeg, '-nostdin', '-v', 'error', '-i', source, '-vn', '-ac', '1',
                          '-ar', str(rate), '-f', 'f32le', '-'], check=True, capture_output=True)
    voice = np.frombuffer(pcm.stdout, dtype='<f4')
    if len(voice) < rate:
        raise ValueError('Vocal stem too short')
    def band(x, lo, hi):
        return signal.sosfilt(signal.butter(2, [lo, hi], fs=rate, btype='bandpass', output='sos'), x).astype('f')
    voice = band(voice, 145, 4600)
    hop = rate // 20
    power = np.sqrt(np.mean(np.pad(voice, (0, -len(voice) % hop)).reshape(-1, hop)**2, axis=1))
    peak = np.percentile(power, 96)
    if peak < 0.002:
        raise ValueError('No strong vocals to chant')
    # Leave room for solo lines and breaths. Sustained vocal phrases bring in more singers.
    presence = ndimage.gaussian_filter1d(power, 2)
    phrases = ndimage.gaussian_filter1d(power, 18)
    envelope = np.clip((presence/peak - 0.08)*4, 0, 1) * (0.32 + 0.68*np.clip(phrases/peak*1.9, 0, 1))
    rng = np.random.default_rng(243)
    n = len(voice)
    mono = voice * np.interp(np.arange(n), np.arange(len(power))*hop, envelope).astype('f')
    crowd = np.zeros((n,2), dtype='f')
    # Separate vocal colours and small, independent timing drifts around the original pitch.
    for group in range(6):
        part = band(mono, rng.uniform(150,320), rng.uniform(2100,4300))
        for singer in range(5):
            pan = (singer + rng.random())/5
            delay = rng.uniform(0.026,0.115)
            for off in range(0,n,rate*8):
                t = np.arange(off,min(n, off+rate*8))
                if off == 0:
                    knots = rng.normal(0,0.004, n//(rate//4)+2)
                drift = np.interp(t/(rate//4), np.arange(len(knots)), knots)
                start = max(0, off-rate//5)
                end = off+len(t)
                v = np.interp(t-(delay+drift)*rate, np.arange(start,end),part[start:end],left=0).astype('f')
                crowd[off:off+len(t),0] += v*np.sqrt(1-pan)
                crowd[off:off+len(t),1] += v*np.sqrt(pan)
    for ch in range(2):
        ir = band(rng.standard_normal(rate), 180, 3600)*np.exp(-5*np.arange(rate)/rate)
        ir[:int(rate*0.032)] = 0
        ir /= np.linalg.norm(ir)
        crowd[:,ch] += 0.58*signal.oaconvolve(crowd[:,ch],ir.astype('f'))[:n]
    # Preserve phrase dynamics with one gain for the track. No loudness pumping in gaps.
    rms = np.sqrt(np.mean(crowd**2))
    crowd *= min(0.6/max(1e-8,np.max(np.abs(crowd))), 0.18*np.sqrt(np.mean(voice**2))/max(1e-8,rms))
    with sf.SoundFile(dest, mode='w', samplerate=48000, channels=2, subtype='PCM_16') as out:
        out.write(signal.resample_poly(crowd,2,1,axis=0))

if __name__ == '__main__':
    render(*sys.argv[1:])
