using System.Runtime.InteropServices;

namespace GlassBar.Host;

/// <summary>
/// Warm, studio-crafted macOS notification sound synthesizer (48 kHz, 16-bit stereo PCM).
/// Uses mellow mid-register voicings, felt-hammer envelopes, dynamic low-pass filtering,
/// and a silky stereo room reverb so every chime feels organic, soft, and pleasant.
/// </summary>
internal static class MacNotificationSound
{
    public readonly record struct SoundPreset(string Id, string Label);

    public static readonly SoundPreset[] Presets =
    [
        new("rebound", "Rebond"),
        new("bamboo", "Bambou"),
        new("aurora", "Aurore"),
        new("pearl", "Perle"),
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

    public static string NormalizeSoundId(string? raw) => raw?.ToLowerInvariant() switch
    {
        "rebound" or "glass" => "rebound",
        "bamboo" or "note" => "bamboo",
        "aurora" or "chime" => "aurora",
        "pearl" or "droplet" => "pearl",
        "none" => "none",
        _ => "rebound"
    };

    public static void Play(string soundId, float volume = 0.72f, bool ignoreMuteSetting = false)
    {
        string id = NormalizeSoundId(soundId);
        if (id == "none")
            return;

        float clampedVol = Math.Clamp(volume, 0f, 1f);
        if (clampedVol <= 0.01f)
            return;

        try
        {
            byte[] wav = GetOrBuildWav(id, clampedVol);
            lock (SyncLock)
            {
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
            // Never interrupt UI on audio subsystem failure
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
        int volBucket = (int)MathF.Round(volume * 20f);
        string key = $"{soundId}_{volBucket}";

        lock (SyncLock)
        {
            if (WavCache.TryGetValue(key, out byte[]? cached))
                return cached;
        }

        float effVol = volBucket / 20f;
        byte[] wav = soundId switch
        {
            "bamboo" => SynthesizeBamboo(effVol),
            "aurora" => SynthesizeAurora(effVol),
            "pearl" => SynthesizePearl(effVol),
            _ => SynthesizeRebound(effVol)
        };

        lock (SyncLock)
        {
            WavCache[key] = wav;
        }
        return wav;
    }

    /// <summary>
    /// "Rebond" — Inspired by Apple's macOS Sequoia / iOS 17 Rebound:
    /// two velvety felt-Rhodes tones in a warm mid-register interval with silky room bloom.
    /// </summary>
    private static byte[] SynthesizeRebound(float volume)
    {
        const double durationSec = 1.95;
        int frames = (int)(SampleRate * durationSec);
        var left = new double[frames];
        var right = new double[frames];

        // Soft warm interval: F4 (349.23 Hz) -> C5 (523.25 Hz) with gentle octave halo
        AddRhodesVoice(left, right, startSec: 0.000, freqHz: 349.23, amp: 0.56, decaySec: 0.34, attackSec: 0.011, pan: -0.18);
        AddRhodesVoice(left, right, startSec: 0.000, freqHz: 523.25, amp: 0.22, decaySec: 0.26, attackSec: 0.014, pan: 0.06);
        AddRhodesVoice(left, right, startSec: 0.115, freqHz: 523.25, amp: 0.64, decaySec: 0.50, attackSec: 0.012, pan: 0.18);
        AddRhodesVoice(left, right, startSec: 0.115, freqHz: 659.25, amp: 0.18, decaySec: 0.42, attackSec: 0.018, pan: -0.10);

        ApplyWarmLowPass(left, cutoffHz: 2600.0);
        ApplyWarmLowPass(right, cutoffHz: 2600.0);
        ApplyStudioReverb(left, right, wet: 0.28, decay: 0.52);

        return EncodeStereoWav(left, right, volume * 0.68);
    }

    /// <summary>
    /// "Bambou" — Inspired by Apple's Bamboo / soft felt kalimba:
    /// warm hollow woody double-tap, super gentle and calming.
    /// </summary>
    private static byte[] SynthesizeBamboo(float volume)
    {
        const double durationSec = 1.55;
        int frames = (int)(SampleRate * durationSec);
        var left = new double[frames];
        var right = new double[frames];

        // Warm hollow wood tones: G4 (392.00 Hz) -> B4 (493.88 Hz) -> gentle D5 tail
        AddWoodVoice(left, right, startSec: 0.000, freqHz: 392.00, amp: 0.62, decaySec: 0.16, pan: -0.16);
        AddWoodVoice(left, right, startSec: 0.110, freqHz: 493.88, amp: 0.70, decaySec: 0.24, pan: 0.16);
        AddRhodesVoice(left, right, startSec: 0.112, freqHz: 587.33, amp: 0.14, decaySec: 0.26, attackSec: 0.015, pan: 0.04);

        ApplyWarmLowPass(left, cutoffHz: 2100.0);
        ApplyWarmLowPass(right, cutoffHz: 2100.0);
        ApplyStudioReverb(left, right, wet: 0.24, decay: 0.44);

        return EncodeStereoWav(left, right, volume * 0.70);
    }

    /// <summary>
    /// "Aurore" — Lush rolled major-9th felt electric piano chord (Apple Aurora / Chord vibe):
    /// warm, atmospheric, zero harshness.
    /// </summary>
    private static byte[] SynthesizeAurora(float volume)
    {
        const double durationSec = 2.45;
        int frames = (int)(SampleRate * durationSec);
        var left = new double[frames];
        var right = new double[frames];

        // Gently rolled Cmaj9 chord in the cozy middle register
        AddRhodesVoice(left, right, startSec: 0.000, freqHz: 261.63, amp: 0.36, decaySec: 0.66, attackSec: 0.018, pan: -0.26); // C4
        AddRhodesVoice(left, right, startSec: 0.032, freqHz: 329.63, amp: 0.34, decaySec: 0.64, attackSec: 0.018, pan: -0.10); // E4
        AddRhodesVoice(left, right, startSec: 0.064, freqHz: 392.00, amp: 0.34, decaySec: 0.62, attackSec: 0.016, pan: 0.08);  // G4
        AddRhodesVoice(left, right, startSec: 0.096, freqHz: 493.88, amp: 0.32, decaySec: 0.62, attackSec: 0.016, pan: 0.20);  // B4
        AddRhodesVoice(left, right, startSec: 0.128, freqHz: 587.33, amp: 0.28, decaySec: 0.68, attackSec: 0.018, pan: 0.30);  // D5

        ApplyWarmLowPass(left, cutoffHz: 2300.0);
        ApplyWarmLowPass(right, cutoffHz: 2300.0);
        ApplyStudioReverb(left, right, wet: 0.34, decay: 0.58);

        return EncodeStereoWav(left, right, volume * 0.64);
    }

    /// <summary>
    /// "Perle" — Single soft crystalline harp/water-pearl note in a pleasant mid-high register:
    /// clean, subtle, and never piercing.
    /// </summary>
    private static byte[] SynthesizePearl(float volume)
    {
        const double durationSec = 1.75;
        int frames = (int)(SampleRate * durationSec);
        var left = new double[frames];
        var right = new double[frames];

        // Warm sub-anchor E4 + glowing E5 pearl + hushed B5 sheen
        AddRhodesVoice(left, right, startSec: 0.000, freqHz: 329.63, amp: 0.26, decaySec: 0.38, attackSec: 0.012, pan: -0.12);
        AddRhodesVoice(left, right, startSec: 0.004, freqHz: 659.25, amp: 0.60, decaySec: 0.42, attackSec: 0.008, pan: 0.08);
        AddRhodesVoice(left, right, startSec: 0.018, freqHz: 987.77, amp: 0.16, decaySec: 0.30, attackSec: 0.014, pan: 0.18);

        ApplyWarmLowPass(left, cutoffHz: 2500.0);
        ApplyWarmLowPass(right, cutoffHz: 2500.0);
        ApplyStudioReverb(left, right, wet: 0.30, decay: 0.50);

        return EncodeStereoWav(left, right, volume * 0.66);
    }

    /// <summary>
    /// Warm felt electric-piano / vibraphone voice:
    /// smooth cosine attack, mellow fundamental, subtle 2nd harmonic warmth, and soft fading 3rd partial.
    /// </summary>
    private static void AddRhodesVoice(
        double[] left, double[] right,
        double startSec, double freqHz, double amp, double decaySec, double attackSec, double pan)
    {
        int startIdx = Math.Max(0, (int)(startSec * SampleRate));
        double panL = Math.Cos((pan + 1.0) * Math.PI * 0.25);
        double panR = Math.Sin((pan + 1.0) * Math.PI * 0.25);
        double detune = 0.35; // gentle stereo warmth

        for (int i = startIdx; i < left.Length; i++)
        {
            double t = (i - startIdx) / (double)SampleRate;
            double atk = t < attackSec ? 0.5 - 0.5 * Math.Cos(Math.PI * t / attackSec) : 1.0;

            double env1 = atk * Math.Exp(-t / decaySec);
            if (env1 < 1e-4 && t > attackSec)
                break;

            // Gentle acoustic harmonic roll-off (bright only on attack, pure silk on tail)
            double env2 = atk * Math.Exp(-t / (decaySec * 0.42));
            double env3 = atk * Math.Exp(-t / (decaySec * 0.18));

            double wL = 2.0 * Math.PI * (freqHz - detune) * t;
            double wR = 2.0 * Math.PI * (freqHz + detune) * t;

            double sL = Math.Sin(wL) * env1
                      + 0.20 * Math.Sin(wL * 2.0) * env2
                      + 0.055 * Math.Sin(wL * 3.0) * env3;
            double sR = Math.Sin(wR) * env1
                      + 0.20 * Math.Sin(wR * 2.0) * env2
                      + 0.055 * Math.Sin(wR * 3.0) * env3;

            left[i] += sL * amp * panL;
            right[i] += sR * amp * panR;
        }
    }

    /// <summary>
    /// Organic hollow bamboo / felt-mallet marimba voice with subtle downward pitch settle on attack.
    /// </summary>
    private static void AddWoodVoice(
        double[] left, double[] right,
        double startSec, double freqHz, double amp, double decaySec, double pan)
    {
        int startIdx = Math.Max(0, (int)(startSec * SampleRate));
        double panL = Math.Cos((pan + 1.0) * Math.PI * 0.25);
        double panR = Math.Sin((pan + 1.0) * Math.PI * 0.25);

        double phaseL = 0.0;
        double phaseR = 0.0;
        for (int i = startIdx; i < left.Length; i++)
        {
            double t = (i - startIdx) / (double)SampleRate;
            double atk = t < 0.006 ? 0.5 - 0.5 * Math.Cos(Math.PI * t / 0.006) : 1.0;
            double env = atk * Math.Exp(-t / decaySec);
            if (env < 1e-4 && t > 0.01)
                break;

            // Tiny organic pitch bloom (+2.5% -> 0% over 14 ms) like struck hollow wood
            double f = freqHz * (1.0 + 0.025 * Math.Exp(-t / 0.014));
            phaseL += 2.0 * Math.PI * (f - 0.3) / SampleRate;
            phaseR += 2.0 * Math.PI * (f + 0.3) / SampleRate;

            double woodModeEnv = atk * Math.Exp(-t / 0.022);
            double sL = Math.Sin(phaseL) * env
                      + 0.16 * Math.Sin(phaseL * 2.0) * Math.Exp(-t / (decaySec * 0.35)) * atk
                      + 0.09 * Math.Sin(phaseL * 3.92) * woodModeEnv;
            double sR = Math.Sin(phaseR) * env
                      + 0.16 * Math.Sin(phaseR * 2.0) * Math.Exp(-t / (decaySec * 0.35)) * atk
                      + 0.09 * Math.Sin(phaseR * 3.92) * woodModeEnv;

            left[i] += sL * amp * panL;
            right[i] += sR * amp * panR;
        }
    }

    /// <summary>
    /// 2-stage zero-ringing warm low-pass filter to remove any digital edge.
    /// </summary>
    private static void ApplyWarmLowPass(double[] buf, double cutoffHz)
    {
        double rc = 1.0 / (2.0 * Math.PI * cutoffHz);
        double dt = 1.0 / SampleRate;
        double alpha = dt / (rc + dt);

        double y1 = 0.0;
        double y2 = 0.0;
        for (int i = 0; i < buf.Length; i++)
        {
            y1 += alpha * (buf[i] - y1);
            y2 += alpha * (y1 - y2);
            buf[i] = y2;
        }
    }

    /// <summary>
    /// Silky stereo Schroeder room reverb (parallel damped comb filters + stereo cross-diffusion).
    /// Gives chimes a lush Apple studio sense of space.
    /// </summary>
    private static void ApplyStudioReverb(double[] left, double[] right, double wet, double decay)
    {
        int n = left.Length;
        var wetL = new double[n];
        var wetR = new double[n];

        int[] delaysL = [1187, 1511, 1877, 2269];
        int[] delaysR = [1231, 1559, 1931, 2333];

        for (int c = 0; c < delaysL.Length; c++)
        {
            RunDampedComb(left, wetL, delaysL[c], decay * (0.94 - c * 0.04));
            RunDampedComb(right, wetR, delaysR[c], decay * (0.94 - c * 0.04));
        }

        // Gentle stereo cross-blend so each ear hears a cohesive warm room
        double dry = 1.0 - wet * 0.35;
        for (int i = 0; i < n; i++)
        {
            double rl = (wetL[i] * 0.72 + wetR[i] * 0.28) * 0.25;
            double rr = (wetR[i] * 0.72 + wetL[i] * 0.28) * 0.25;
            left[i] = left[i] * dry + rl * wet;
            right[i] = right[i] * dry + rr * wet;
        }
    }

    private static void RunDampedComb(double[] input, double[] accOutput, int delaySamples, double feedback)
    {
        var ring = new double[delaySamples];
        int idx = 0;
        double dampState = 0.0;
        const double damp = 0.34; // absorbs harsh highs on every reflection

        for (int i = 0; i < input.Length; i++)
        {
            double delayed = ring[idx];
            dampState = delayed * (1.0 - damp) + dampState * damp;
            ring[idx] = input[i] + dampState * feedback;
            accOutput[i] += delayed;
            idx++;
            if (idx >= delaySamples) idx = 0;
        }
    }

    private static byte[] EncodeStereoWav(double[] left, double[] right, double gain)
    {
        int audioFrames = left.Length;
        int silencePadFrames = (int)(SampleRate * 0.065); // 65 ms pure silence tail so winmm never clips last DMA buffer
        int totalFrames = audioFrames + silencePadFrames;
        int fadeOutFrames = Math.Min(audioFrames, (int)(SampleRate * 0.34)); // silky 340 ms cosine fade-out

        double peak = 0.0001;
        for (int i = 0; i < audioFrames; i++)
        {
            double a = Math.Max(Math.Abs(left[i]), Math.Abs(right[i]));
            if (a > peak) peak = a;
        }
        double norm = 0.86 / peak;

        int dataBytes = totalFrames * 4;
        var wav = new byte[44 + dataBytes];

        WriteAscii(wav, 0, "RIFF");
        BitConverter.TryWriteBytes(wav.AsSpan(4, 4), 36 + dataBytes);
        WriteAscii(wav, 8, "WAVE");
        WriteAscii(wav, 12, "fmt ");
        BitConverter.TryWriteBytes(wav.AsSpan(16, 4), 16);
        BitConverter.TryWriteBytes(wav.AsSpan(20, 2), (short)1);
        BitConverter.TryWriteBytes(wav.AsSpan(22, 2), (short)2);
        BitConverter.TryWriteBytes(wav.AsSpan(24, 4), SampleRate);
        BitConverter.TryWriteBytes(wav.AsSpan(28, 4), SampleRate * 4);
        BitConverter.TryWriteBytes(wav.AsSpan(32, 2), (short)4);
        BitConverter.TryWriteBytes(wav.AsSpan(34, 2), (short)16);
        WriteAscii(wav, 36, "data");
        BitConverter.TryWriteBytes(wav.AsSpan(40, 4), dataBytes);

        int pos = 44;
        for (int i = 0; i < audioFrames; i++)
        {
            double tail = 1.0;
            int rem = audioFrames - 1 - i;
            if (rem < fadeOutFrames)
            {
                double x = rem / (double)fadeOutFrames; // 1 -> 0
                tail = 0.5 - 0.5 * Math.Cos(Math.PI * x);
            }

            double l = Math.Tanh(left[i] * norm * gain) * tail;
            double r = Math.Tanh(right[i] * norm * gain) * tail;

            short sl = (short)Math.Clamp(l * 32767.0, short.MinValue, short.MaxValue);
            short sr = (short)Math.Clamp(r * 32767.0, short.MinValue, short.MaxValue);

            wav[pos++] = (byte)(sl & 0xFF);
            wav[pos++] = (byte)((sl >> 8) & 0xFF);
            wav[pos++] = (byte)(sr & 0xFF);
            wav[pos++] = (byte)((sr >> 8) & 0xFF);
        }

        // Remaining silencePadFrames are already zero-initialized in wav[]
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
