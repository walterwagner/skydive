namespace Skydive.Core.Audio;

public sealed record VadUtterance(
    byte[] Pcm16,
    int SampleRate,
    double DurationSeconds,
    double SpeechSeconds,
    double PeakDb,
    double NoiseDb);

/// <summary>
/// Adaptive-noise-floor energy VAD operating natively in 32-bit float precision
/// (matching WASAPI shared-mode capture) with pre-roll, hangover, noise-escape,
/// clean short-click rejection, 85 Hz high-pass filtering, distortion-free linear
/// peak normalization (prior to 16-bit quantization), and anti-aliased 16 kHz
/// decimation.
/// </summary>
public sealed class EnergyVad
{
    public int SampleRate { get; }
    public double MinSpeechDb { get; set; } = -56.0;
    public double MarginDb { get; set; } = 7.5;
    public int StartMs { get; set; } = 100;
    public int HangoverMs { get; set; } = 800;
    public int MinUtteranceSpeechMs { get; set; } = 200;
    public int NoiseEscapeMs { get; set; } = 850;
    public double NoiseEscapeDb { get; set; } = 10.0;
    public double NoiseSteadyDb { get; set; } = 6.0;
    public int MaxUtteranceMs { get; set; } = 20_000;
    public int PreRollChunks { get; set; } = 10; // ~500 ms at 50 ms/chunk

    public double NoiseDb { get; private set; } = -65.0;
    public bool IsSpeaking => _active;

    private bool _calibrated;
    private bool _active;
    private int _voicedStartSamples;
    private int _utteranceVoicedSamples;
    private int _silentSamples;
    private int _steadySamples;
    private double _steadyLo;
    private double _steadyHi;
    private double _peakDb = -120.0;
    private readonly Queue<float[]> _preRoll = new();
    private readonly List<float> _buf = new(65536);

    public EnergyVad(int sampleRate = 16000)
    {
        SampleRate = sampleRate;
    }

    public void Reset()
    {
        _active = false;
        _voicedStartSamples = 0;
        _utteranceVoicedSamples = 0;
        _silentSamples = 0;
        _steadySamples = 0;
        _peakDb = -120.0;
        _preRoll.Clear();
        _buf.Clear();
    }

    /// <summary>
    /// Feeds one 16-bit mono PCM chunk (convenience wrapper over 32-bit float VAD).
    /// </summary>
    public VadUtterance? Feed(byte[] pcm16, out double chunkDb, out bool speechStateChanged)
    {
        var count = pcm16.Length / 2;
        if (count <= 0)
        {
            chunkDb = -120.0;
            speechStateChanged = false;
            return null;
        }
        var floats = new float[count];
        for (var i = 0; i < count; i++)
        {
            short s = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8));
            floats[i] = s / 32768f;
        }
        return FeedFloat(floats, out chunkDb, out speechStateChanged);
    }

    /// <summary>
    /// Feeds one 32-bit float mono chunk (-1..+1). Returns a completed 16 kHz PCM16
    /// utterance when end-of-speech triggers, or null while idle/speaking.
    /// </summary>
    public VadUtterance? FeedFloat(ReadOnlySpan<float> samples, out double chunkDb, out bool speechStateChanged)
    {
        speechStateChanged = false;
        chunkDb = ComputeRmsDbfs(samples);
        var count = samples.Length;
        if (count <= 0) return null;

        if (!_calibrated)
        {
            _calibrated = true;
            NoiseDb = Math.Clamp(chunkDb, -85.0, -48.0);
        }

        var thresholdDb = Math.Max(MinSpeechDb, NoiseDb + MarginDb);
        var voiced = chunkDb > thresholdDb;

        if (!voiced && !_active)
        {
            NoiseDb = Math.Clamp(0.92 * NoiseDb + 0.08 * chunkDb, -90.0, -44.0);
        }

        if (!_active)
        {
            _preRoll.Enqueue(samples.ToArray());
            while (_preRoll.Count > PreRollChunks) _preRoll.Dequeue();

            if (voiced)
            {
                _voicedStartSamples += count;
                _peakDb = Math.Max(_peakDb, chunkDb);
            }
            else
            {
                _voicedStartSamples = 0;
                _peakDb = -120.0;
            }

            if ((long)_voicedStartSamples * 1000 >= (long)StartMs * SampleRate)
            {
                _active = true;
                _utteranceVoicedSamples = _voicedStartSamples;
                _silentSamples = 0;
                _steadySamples = 0;
                _buf.Clear();
                foreach (var pre in _preRoll)
                    _buf.AddRange(pre);
                _preRoll.Clear();
                speechStateChanged = true;
            }
            return null;
        }

        // Inside an active utterance
        foreach (var s in samples)
            _buf.Add(s);

        if (voiced)
        {
            _utteranceVoicedSamples += count;
            _peakDb = Math.Max(_peakDb, chunkDb);
            _silentSamples = 0;
        }
        else
        {
            _silentSamples += count;
        }

        TrackSteadyNoise(chunkDb, voiced, count);

        var escaped = NoiseEscapeMs > 0 && (long)_steadySamples * 1000 >= (long)NoiseEscapeMs * SampleRate;
        if (escaped)
            NoiseDb = Math.Clamp(Math.Max(NoiseDb, _steadyHi), -90.0, -44.0);

        var silentEnough = (long)_silentSamples * 1000 >= (long)HangoverMs * SampleRate;
        var timedOut = _buf.Count * 1000L >= (long)MaxUtteranceMs * SampleRate;

        if (!silentEnough && !escaped && !timedOut)
            return null;

        var raw = _buf.ToArray();
        var voicedMs = (double)_utteranceVoicedSamples * 1000.0 / SampleRate;
        var peakDb = _peakDb;
        var noiseDb = NoiseDb;

        Reset();
        speechStateChanged = true;

        if (voicedMs < MinUtteranceSpeechMs)
            return null;

        return FinalizeFloatUtterance(raw, SampleRate, voicedMs / 1000.0, peakDb, noiseDb, minDurationSec: 0.20);
    }

    /// <summary>
    /// Flushes any currently open utterance (e.g. when user manually clicks Stop).
    /// </summary>
    public VadUtterance? Flush()
    {
        if (!_active || _buf.Count == 0)
        {
            Reset();
            return null;
        }

        var raw = _buf.ToArray();
        var voicedMs = (double)_utteranceVoicedSamples * 1000.0 / SampleRate;
        var peakDb = _peakDb;
        var noiseDb = NoiseDb;
        Reset();

        return FinalizeFloatUtterance(raw, SampleRate, voicedMs / 1000.0, peakDb, noiseDb, minDurationSec: 0.10);
    }

    public static VadUtterance? FinalizeFloatUtterance(
        float[] rawFloat,
        int sampleRate,
        double speechSeconds,
        double peakDb,
        double noiseDb,
        double minDurationSec = 0.20)
    {
        var (pcm16, outRate) = ProcessFloatToPcm16(rawFloat, sampleRate, peakDb, noiseDb);
        if (pcm16.Length < (int)(outRate * 2 * minDurationSec))
            return null;

        return new VadUtterance(
            pcm16,
            outRate,
            pcm16.Length / (2.0 * outRate),
            speechSeconds,
            peakDb,
            noiseDb);
    }

    private void TrackSteadyNoise(double db, bool voiced, int samples)
    {
        if (!voiced) return;
        if (db > _peakDb - NoiseEscapeDb)
        {
            _steadySamples = 0;
            return;
        }
        var lo = Math.Min(_steadyLo, db);
        var hi = Math.Max(_steadyHi, db);
        if (_steadySamples > 0 && (hi - lo) <= NoiseSteadyDb)
        {
            _steadyLo = lo;
            _steadyHi = hi;
            _steadySamples += samples;
        }
        else
        {
            _steadyLo = _steadyHi = db;
            _steadySamples = samples;
        }
    }

    public static double ComputeRmsDbfs(ReadOnlySpan<float> samples)
    {
        if (samples.Length <= 0) return -120.0;
        double acc = 0;
        for (var i = 0; i < samples.Length; i++)
        {
            double v = samples[i];
            acc += v * v;
        }
        var rms = Math.Sqrt(acc / samples.Length);
        if (rms <= 1e-9) return -120.0;
        return 20.0 * Math.Log10(rms);
    }

    public static double ComputeRmsDbfs(ReadOnlySpan<byte> pcm16)
    {
        var samples = pcm16.Length / 2;
        if (samples <= 0) return -120.0;
        double acc = 0;
        for (var i = 0; i < samples; i++)
        {
            short s = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8));
            double norm = s / 32768.0;
            acc += norm * norm;
        }
        var rms = Math.Sqrt(acc / samples);
        if (rms <= 1e-9) return -120.0;
        return 20.0 * Math.Log10(rms);
    }

    /// <summary>
    /// Maps dBFS (-68..-12) smoothly to 0..1 for the UI voice activity bar.
    /// </summary>
    public static float DbToMeterLevel(double db) =>
        (float)Math.Clamp((db + 68.0) / 56.0, 0.0, 1.0);

    /// <summary>
    /// Full 32-bit float -> 16 kHz PCM16 conditioning pipeline:
    /// (1) generous silence trim (360 ms padding, protected against quiet-syllable clipping),
    /// (2) 85 Hz high-pass filter removing DC offset / AC hum / desk rumble,
    /// (3) distortion-free linear peak normalization BEFORE 16-bit quantization (up to 32x clean float gain,
    ///     peak strictly &lt;= -3.7 dBFS so zero clipping ever occurs while preserving full 24-bit ADC detail),
    /// (4) anti-aliased triangular low-pass decimation to 16 kHz mono.
    /// </summary>
    public static (byte[] Pcm16, int OutputRate) ProcessFloatToPcm16(
        float[] raw,
        int sampleRate,
        double peakDb = -30.0,
        double noiseDb = -65.0,
        int targetRate = 16000)
    {
        var totalSamples = raw.Length;
        if (totalSamples < sampleRate / 10)
            return ([], Math.Min(sampleRate, targetRate));

        var frameSamples = Math.Max(160, sampleRate / 50); // 20 ms frames
        // Protect quiet utterances (-45 dBFS): threshold stays well below peak so soft syllables never clip
        var trimThresholdDb = Math.Min(peakDb - 14.0, Math.Max(-62.0, noiseDb + 4.0));
        var firstVoicedFrame = -1;
        var lastVoicedFrame = -1;
        var frameCount = totalSamples / frameSamples;

        for (var f = 0; f < frameCount; f++)
        {
            var db = ComputeRmsDbfs(raw.AsSpan(f * frameSamples, frameSamples));
            if (db > trimThresholdDb)
            {
                if (firstVoicedFrame < 0) firstVoicedFrame = f;
                lastVoicedFrame = f;
            }
        }

        if (firstVoicedFrame < 0 || lastVoicedFrame < firstVoicedFrame)
            return ([], Math.Min(sampleRate, targetRate));

        const int padFrames = 18; // 360 ms padding on each side
        var startSample = Math.Max(0, (firstVoicedFrame - padFrames) * frameSamples);
        var endSample = Math.Min(totalSamples, (lastVoicedFrame + padFrames + 1) * frameSamples);
        var count = endSample - startSample;
        if (count <= 0) return ([], Math.Min(sampleRate, targetRate));

        // 1. 85 Hz 1st-order high-pass filter in double precision
        var filtered = new double[count];
        var dt = 1.0 / Math.Max(8000, sampleRate);
        var rc = 1.0 / (2.0 * Math.PI * 85.0);
        var alpha = rc / (rc + dt);
        double prevX = 0, prevY = 0, maxAbs = 0;
        for (var i = 0; i < count; i++)
        {
            double x = raw[startSample + i];
            double y = alpha * (prevY + x - prevX);
            prevX = x;
            prevY = y;
            filtered[i] = y;
            var a = Math.Abs(y);
            if (a > maxAbs) maxAbs = a;
        }

        // 2. Distortion-free linear peak normalization BEFORE 16-bit quantization
        //    Preserves full 24-bit USB ADC dynamic range on quiet -45 dBFS microphones
        double gain = 1.0;
        if (maxAbs >= 0.0005 && maxAbs < 0.65)
        {
            const double targetPeak = 0.65; // ~ -3.7 dBFS, strictly zero clipping
            gain = Math.Min(32.0, targetPeak / maxAbs);
        }

        for (var i = 0; i < count; i++)
            filtered[i] *= gain;

        // 3. Anti-aliased triangular low-pass downsample in double precision
        double[] finalSamples = filtered;
        int outRate = sampleRate;
        if (sampleRate > targetRate)
        {
            finalSamples = DownsampleDouble(filtered, sampleRate, targetRate);
            outRate = targetRate;
        }

        // 4. Quantize to crisp 16-bit signed PCM only at the final step
        var pcm = new byte[finalSamples.Length * 2];
        for (var i = 0; i < finalSamples.Length; i++)
        {
            var s = Math.Clamp((int)Math.Round(finalSamples[i] * 32767.0), short.MinValue, short.MaxValue);
            pcm[i * 2] = (byte)(s & 0xFF);
            pcm[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
        }
        return (pcm, outRate);
    }

    public static double[] DownsampleDouble(double[] input, int fromRate, int toRate)
    {
        if (fromRate <= toRate || input.Length < 2) return input;
        var ratio = (double)fromRate / toRate;
        var outSamples = (int)Math.Floor(input.Length / ratio);
        if (outSamples <= 0) return [];

        var output = new double[outSamples];
        var halfWin = Math.Max(1, (int)Math.Ceiling(ratio));
        for (var o = 0; o < outSamples; o++)
        {
            var center = o * ratio;
            var iCenter = (int)Math.Round(center);
            double num = 0, den = 0;
            for (var k = -halfWin; k <= halfWin; k++)
            {
                var idx = iCenter + k;
                if (idx < 0 || idx >= input.Length) continue;
                var dist = Math.Abs(idx - center) / ratio;
                if (dist >= 1.0) continue;
                var w = 1.0 - dist;
                num += input[idx] * w;
                den += w;
            }
            output[o] = den > 0 ? num / den : 0.0;
        }
        return output;
    }

    /// <summary>
    /// Downsamples mono float chunk cleanly (used for real-time Live streaming chunks).
    /// </summary>
    public static byte[] ConvertLiveFloatChunkToPcm16(float[] mono, int fromRate, int toRate, double boostGain = 10.0)
    {
        if (mono.Length == 0) return [];
        var db = ComputeRmsDbfs(mono);
        var applyGain = db is >= -62.0 and <= -18.0 ? boostGain : 1.0;

        var buf = new double[mono.Length];
        for (var i = 0; i < mono.Length; i++)
        {
            var v = mono[i] * applyGain;
            if (Math.Abs(v) > 0.85)
                v = Math.Sign(v) * (0.85 + 0.14 * Math.Tanh((Math.Abs(v) - 0.85) / 0.14));
            buf[i] = v;
        }

        var resampled = fromRate > toRate ? DownsampleDouble(buf, fromRate, toRate) : buf;
        var pcm = new byte[resampled.Length * 2];
        for (var i = 0; i < resampled.Length; i++)
        {
            var s = Math.Clamp((int)Math.Round(resampled[i] * 32767.0), short.MinValue, short.MaxValue);
            pcm[i * 2] = (byte)(s & 0xFF);
            pcm[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
        }
        return pcm;
    }
}
