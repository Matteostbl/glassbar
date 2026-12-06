using System.Runtime.InteropServices;

namespace GlassBar.Host;

/// <summary>
/// Studio-grade procedural macOS notification sound synthesizer (48 kHz, 16-bit stereo PCM).
/// Replaces the harsh legacy Windows MessageBeep with silky, crystalline macOS-inspired chimes
/// played asynchronously via winmm.dll with zero external audio assets required.
/// </summary>
internal static class MacNotificationSound
{
    public readonly record struct SoundPreset(string Id, string Label);

    public static readonly SoundPreset[] Presets =
    [
        new("glass", "Verre"),
        new("note", "Note"),
        new("droplet", "Goutte"),
        new("chime", "Carillon"),
        new("none", "Muet")
    ];

    private const int SampleRate = 48000;
    private const uint SND_ASYNC = 0x0001;
    private const uint SND_NODEFAULT = 0x0002;
    private const uint SND_MEMORY = 0x0004;

    private static readonly object SyncLock = new();
    private static readonly Dictionary<string, byte[]> WavCache = new(StringComparer.OrdinalIgnoreCase);
    private static GCHandle _activeHandle;
    private static bool _hasActiveHandle;

    public static void Play(string soundId, float volume = 0.72f, bool ignoreMuteSetting = false)
    {
        if (string.IsNullOrWhiteSpace(soundId))
            soundId = "glass";

        if (!ignoreMuteSetting && soundId.Equals("none", StringComparison.OrdinalIgnoreCase))
            return;

        if (soundId.Equals("none", StringComparison.OrdinalIgnoreCase))
            return;

        float clampedVol = Math.Clamp(volume, 0f, 1f);
        if (clampedVol <= 0.01f)
            return;

        try
        {
            byte[] wav = GetOrBuildWav(soundId, clampedVol);
            lock (SyncLock)
            {
                // Stop any in-flight sound before unpinning its memory buffer
                PlaySoundW(0, 0, 0);
                if (_hasActiveHandle)
                {
                    _activeHandle.Free();
                    _hasActiveHandle = false;
                }

                _activeHandle = GCHandle.Alloc(wav, GCHandleType.Pinned);
                _hasActiveHandle = true;
                PlaySoundW(_activeHandle.AddrOfPinnedObject(), 0, SND_MEMORY | SND_ASYNC | SND_NODEFAULT);
            }
        }
        catch
        {
            // Never crash UI on audio device failure
        }
    }

    public static void Stop()
    {
        try
        {
            lock (SyncLock)
            {
                PlaySoundW(0, 0, 0);
                if (_hasActiveHandle)
                {
                    _activeHandle.Free();
                    _hasActiveHandle = false;
                }
            }
        }
        catch { }
    }

    private static byte[] GetOrBuildWav(string soundId, float volume)
    {
        int volBucket = (int)MathF.Round(volume * 20f); // 5% buckets
        string key = $"{soundId.ToLowerInvariant()}_{volBucket}";

        lock (SyncLock)
        {
            if (WavCache.TryGetValue(key, out byte[]? cached))
                return cached;
        }

        float effVol = volBucket / 20f;
        byte[] wav = soundId.ToLowerInvariant() switch
        {
            "note" => SynthesizeNote(effVol),
            "droplet" => SynthesizeDroplet(effVol),
            "chime" => SynthesizeChime(effVol),
            _ => SynthesizeGlass(effVol)
        };

        lock (SyncLock)
        {
            WavCache[key] = wav;
        }
        return wav;
    }

    /// <summary>
    /// "Verre" — Inspired by macOS Glass: crisp crystalline bell resonance with subtle stereo shimmer.
    /// </summary>
    private static byte[] SynthesizeGlass(float volume)
    {
        const double durationSec = 0.68;
        int frames = (int)(SampleRate * durationSec);
        var left = new double[frames];
        var right = new double[frames];

        // G5 (784 Hz) + D6 (1175 Hz) + G6 (1568 Hz) + fleeting crystal overtone
        AddBellTone(left, right, 0.000, 783.99, 0.56, 0.48, 0.003, stereoDetuneHz: 0.55, pan: -0.08);
        AddBellTone(left, right, 0.000, 1174.66, 0.30, 0.36, 0.003, stereoDetuneHz: 0.70, pan: 0.12);
        AddBellTone(left, right, 0.000, 1567.98, 0.24, 0.28, 0.002, stereoDetuneHz: 0.85, pan: -0.10);
        // High crystalline "ping" partial (non-integer bell ratio 2.756x, ultra fast decay)
        AddSineTone(left, right, 0.000, 2160.7, 0.14, 0.055, 0.0015, pan: 0.14);
        AddSineTone(left, right, 0.018, 2349.32, 0.10, 0.22, 0.004, pan: -0.14);

        return EncodeStereoWav(left, right, volume * 0.62);
    }

    /// <summary>
    /// "Note" — Inspired by macOS Sequoia Rebound / Note: two warm marimba-bell tones in an uplifting fifth.
    /// </summary>
    private static byte[] SynthesizeNote(float volume)
    {
        const double durationSec = 0.64;
        int frames = (int)(SampleRate * durationSec);
        var left = new double[frames];
        var right = new double[frames];

        // First soft mallet hit: F5 (698.46 Hz)
        AddMarimbaTone(left, right, 0.000, 698.46, 0.52, 0.24, pan: -0.16);
        // Second luminous hit: C6 (1046.50 Hz) 92 ms later
        AddMarimbaTone(left, right, 0.092, 1046.50, 0.62, 0.42, pan: 0.16);
        AddSineTone(left, right, 0.092, 2093.00, 0.13, 0.18, 0.003, pan: 0.18);

        return EncodeStereoWav(left, right, volume * 0.64);
    }

    /// <summary>
    /// "Goutte" — Ultra-clean organic droplet/pop: soft upward pitch bloom + silky airy overtone.
    /// </summary>
    private static byte[] SynthesizeDroplet(float volume)
    {
        const double durationSec = 0.34;
        int frames = (int)(SampleRate * durationSec);
        var left = new double[frames];
        var right = new double[frames];

        double phaseL = 0.0;
        double phaseR = 0.0;
        for (int i = 0; i < frames; i++)
        {
            double t = i / (double)SampleRate;
            // Smooth upward pitch curve (490 Hz -> 880 Hz in ~42 ms)
            double sweep = 1.0 - Math.Exp(-t / 0.018);
            double freq = 490.0 + 390.0 * sweep;

            double attack = Math.Min(1.0, t / 0.0045);
            double env = attack * Math.Exp(-t / 0.072);

            phaseL += 2.0 * Math.PI * (freq - 0.6) / SampleRate;
            phaseR += 2.0 * Math.PI * (freq + 0.6) / SampleRate;

            double sigL = Math.Sin(phaseL) * 0.72 + Math.Sin(phaseL * 2.0) * 0.16 * Math.Exp(-t / 0.030);
            double sigR = Math.Sin(phaseR) * 0.72 + Math.Sin(phaseR * 2.0) * 0.16 * Math.Exp(-t / 0.030);

            left[i] += sigL * env;
            right[i] += sigR * env;
        }

        // Delicate high harmonic sparkle on top of the droplet
        AddSineTone(left, right, 0.022, 1760.0, 0.16, 0.12, 0.005, pan: 0.12);

        return EncodeStereoWav(left, right, volume * 0.66);
    }

    /// <summary>
    /// "Carillon" — Inspired by macOS Breeze: serene 3-note sunlit major-9th arpeggio.
    /// </summary>
    private static byte[] SynthesizeChime(float volume)
    {
        const double durationSec = 0.86;
        int frames = (int)(SampleRate * durationSec);
        var left = new double[frames];
        var right = new double[frames];

        // E5 -> G#5 -> B5 -> delicate F#6 shimmer
        AddBellTone(left, right, 0.000, 659.25, 0.42, 0.44, 0.005, stereoDetuneHz: 0.5, pan: -0.22);
        AddBellTone(left, right, 0.068, 830.61, 0.40, 0.44, 0.005, stereoDetuneHz: 0.5, pan: 0.00);
        AddBellTone(left, right, 0.136, 987.77, 0.44, 0.52, 0.005, stereoDetuneHz: 0.6, pan: 0.22);
        AddSineTone(left, right, 0.195, 1479.98, 0.16, 0.42, 0.008, pan: 0.10);

        return EncodeStereoWav(left, right, volume * 0.58);
    }

    private static void AddBellTone(
        double[] left, double[] right,
        double startSec, double freqHz, double amp, double decaySec, double attackSec,
        double stereoDetuneHz, double pan)
    {
        int startIdx = Math.Max(0, (int)(startSec * SampleRate));
        double panL = Math.Cos((pan + 1.0) * Math.PI * 0.25);
        double panR = Math.Sin((pan + 1.0) * Math.PI * 0.25);

        for (int i = startIdx; i < left.Length; i++)
        {
            double t = (i - startIdx) / (double)SampleRate;
            double attack = attackSec <= 0 ? 1.0 : Math.Min(1.0, t / attackSec);
            double envMain = attack * Math.Exp(-t / decaySec);
            if (envMain < 1e-4 && t > attackSec)
                break;

            double envHarm = attack * Math.Exp(-t / (decaySec * 0.42));
            double sL = Math.Sin(2.0 * Math.PI * (freqHz - stereoDetuneHz) * t) * envMain
                      + 0.22 * Math.Sin(2.0 * Math.PI * (freqHz * 2.0 - stereoDetuneHz) * t) * envHarm;
            double sR = Math.Sin(2.0 * Math.PI * (freqHz + stereoDetuneHz) * t) * envMain
                      + 0.22 * Math.Sin(2.0 * Math.PI * (freqHz * 2.0 + stereoDetuneHz) * t) * envHarm;

            left[i] += sL * amp * panL;
            right[i] += sR * amp * panR;
        }
    }

    private static void AddMarimbaTone(
        double[] left, double[] right,
        double startSec, double freqHz, double amp, double decaySec, double pan)
    {
        int startIdx = Math.Max(0, (int)(startSec * SampleRate));
        double panL = Math.Cos((pan + 1.0) * Math.PI * 0.25);
        double panR = Math.Sin((pan + 1.0) * Math.PI * 0.25);

        for (int i = startIdx; i < left.Length; i++)
        {
            double t = (i - startIdx) / (double)SampleRate;
            double attack = Math.Min(1.0, t / 0.0028);
            double env1 = attack * Math.Exp(-t / decaySec);
            if (env1 < 1e-4 && t > 0.005)
                break;

            // Classic marimba 4x partial dies very quickly, leaving a warm woody fundamental
            double env4 = attack * Math.Exp(-t / 0.028);
            double sample = Math.Sin(2.0 * Math.PI * freqHz * t) * env1
                          + 0.14 * Math.Sin(2.0 * Math.PI * (freqHz * 2.0) * t) * Math.Exp(-t / (decaySec * 0.35)) * attack
                          + 0.18 * Math.Sin(2.0 * Math.PI * (freqHz * 3.98) * t) * env4;

            left[i] += sample * amp * panL;
            right[i] += sample * amp * panR;
        }
    }

    private static void AddSineTone(
        double[] left, double[] right,
        double startSec, double freqHz, double amp, double decaySec, double attackSec, double pan)
    {
        int startIdx = Math.Max(0, (int)(startSec * SampleRate));
        double panL = Math.Cos((pan + 1.0) * Math.PI * 0.25);
        double panR = Math.Sin((pan + 1.0) * Math.PI * 0.25);

        for (int i = startIdx; i < left.Length; i++)
        {
            double t = (i - startIdx) / (double)SampleRate;
            double attack = attackSec <= 0 ? 1.0 : Math.Min(1.0, t / attackSec);
            double env = attack * Math.Exp(-t / decaySec);
            if (env < 1e-4 && t > attackSec)
                break;

            double s = Math.Sin(2.0 * Math.PI * freqHz * t) * env * amp;
            left[i] += s * panL;
            right[i] += s * panR;
        }
    }

    private static byte[] EncodeStereoWav(double[] left, double[] right, double gain)
    {
        int frames = left.Length;
        int fadeOutFrames = Math.Min(frames, (int)(SampleRate * 0.018));

        // Normalize gently if peak exceeds 0.92 and apply soft tanh warmth
        double peak = 0.0001;
        for (int i = 0; i < frames; i++)
        {
            double a = Math.Max(Math.Abs(left[i]), Math.Abs(right[i]));
            if (a > peak) peak = a;
        }
        double norm = peak > 0.92 ? 0.92 / peak : 1.0;

        int dataBytes = frames * 4; // 2 channels * 2 bytes (16-bit PCM)
        var wav = new byte[44 + dataBytes];

        // RIFF WAVE header
        WriteAscii(wav, 0, "RIFF");
        BitConverter.TryWriteBytes(wav.AsSpan(4, 4), 36 + dataBytes);
        WriteAscii(wav, 8, "WAVE");
        WriteAscii(wav, 12, "fmt ");
        BitConverter.TryWriteBytes(wav.AsSpan(16, 4), 16);             // PCM fmt chunk size
        BitConverter.TryWriteBytes(wav.AsSpan(20, 2), (short)1);       // AudioFormat = PCM
        BitConverter.TryWriteBytes(wav.AsSpan(22, 2), (short)2);       // NumChannels = 2 (Stereo)
        BitConverter.TryWriteBytes(wav.AsSpan(24, 4), SampleRate);     // SampleRate = 48000
        BitConverter.TryWriteBytes(wav.AsSpan(28, 4), SampleRate * 4); // ByteRate
        BitConverter.TryWriteBytes(wav.AsSpan(32, 2), (short)4);       // BlockAlign
        BitConverter.TryWriteBytes(wav.AsSpan(34, 2), (short)16);      // BitsPerSample
        WriteAscii(wav, 36, "data");
        BitConverter.TryWriteBytes(wav.AsSpan(40, 4), dataBytes);

        int pos = 44;
        for (int i = 0; i < frames; i++)
        {
            double tail = 1.0;
            int rem = frames - 1 - i;
            if (rem < fadeOutFrames)
                tail = rem / (double)fadeOutFrames;

            double l = Math.Tanh(left[i] * norm * gain) * tail;
            double r = Math.Tanh(right[i] * norm * gain) * tail;

            short sl = (short)Math.Clamp(l * 32767.0, short.MinValue, short.MaxValue);
            short sr = (short)Math.Clamp(r * 32767.0, short.MinValue, short.MaxValue);

            wav[pos++] = (byte)(sl & 0xFF);
            wav[pos++] = (byte)((sl >> 8) & 0xFF);
            wav[pos++] = (byte)(sr & 0xFF);
            wav[pos++] = (byte)((sr >> 8) & 0xFF);
        }

        return wav;
    }

    private static void WriteAscii(byte[] buffer, int offset, string text)
    {
        for (int i = 0; i < text.Length; i++)
            buffer[offset + i] = (byte)text[i];
    }

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySoundW(nint pszSound, nint hmod, uint fdwSound);
}
