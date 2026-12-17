using Skydive.Core.Audio;
using Xunit;

namespace Skydive.Core.Tests;

public class EnergyVadTests
{
    private static byte[] MakeToneChunk(int rate, int ms, double amplitude, double freqHz = 300.0)
    {
        var samples = rate * ms / 1000;
        var bytes = new byte[samples * 2];
        for (var i = 0; i < samples; i++)
        {
            var v = Math.Sin(2.0 * Math.PI * freqHz * i / rate) * amplitude;
            var s = (short)Math.Clamp(Math.Round(v * 32767.0), short.MinValue, short.MaxValue);
            bytes[i * 2] = (byte)(s & 0xFF);
            bytes[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
        }
        return bytes;
    }

    [Fact]
    public void QuietUsbMic_DetectsSpeechAndClosesPromptlyAfterSilence()
    {
        // Simulate Microfone (WIND): -72 dBFS ambient floor, -38 dBFS quiet speech (~0.018 peak)
        var vad = new EnergyVad(16000);
        var ambient = MakeToneChunk(16000, 50, 0.00035, 60.0);
        var speech = MakeToneChunk(16000, 50, 0.018, 280.0);

        // 500 ms ambient calibration
        for (var i = 0; i < 10; i++)
            Assert.Null(vad.Feed(ambient, out _, out _));

        // 900 ms speech
        var opened = false;
        for (var i = 0; i < 18; i++)
        {
            Assert.Null(vad.Feed(speech, out _, out var changed));
            if (changed && vad.IsSpeaking) opened = true;
        }
        Assert.True(opened, "VAD must open on quiet -38 dBFS USB mic speech");

        // Silence hangover: must close within <= 900 ms (800 ms target, NOT hang for 30 s!)
        VadUtterance? result = null;
        var silenceChunks = 0;
        for (var i = 0; i < 30; i++)
        {
            silenceChunks++;
            result = vad.Feed(ambient, out _, out _);
            if (result is not null) break;
        }

        Assert.NotNull(result);
        Assert.InRange(silenceChunks * 50, 750, 900);
        Assert.False(vad.IsSpeaking);
        // Verify peak normalization boosted quiet speech to crisp headroom
        var normedDb = EnergyVad.ComputeRmsDbfs(result!.Pcm16);
        Assert.True(normedDb > -20.0, $"Expected normalized RMS > -20 dBFS, got {normedDb:F1} dBFS");
    }

    [Fact]
    public void ShortClickBelowMinSpeech_ResetsCleanlyInsteadOfHanging30Seconds()
    {
        // Regression test for the old Line 248 stuck-VAD bug
        var vad = new EnergyVad(16000);
        var ambient = MakeToneChunk(16000, 50, 0.0003, 60.0);
        var click = MakeToneChunk(16000, 50, 0.05, 800.0);

        for (var i = 0; i < 6; i++) vad.Feed(ambient, out _, out _);
        // 100 ms click opens VAD (StartMs = 100) but stays below MinUtteranceSpeechMs = 200
        vad.Feed(click, out _, out _);
        vad.Feed(click, out _, out _);
        Assert.True(vad.IsSpeaking);

        // 1.0 second of silence (> 800 ms hangover) MUST cleanly close & discard the click
        for (var i = 0; i < 20; i++)
            Assert.Null(vad.Feed(ambient, out _, out _));

        Assert.False(vad.IsSpeaking);
    }

    [Fact]
    public void SteadyFanNoiseAfterSpeech_TriggersNoiseEscapeAndCloses()
    {
        var vad = new EnergyVad(16000);
        var quiet = MakeToneChunk(16000, 50, 0.0005, 60.0);
        var loudSpeech = MakeToneChunk(16000, 50, 0.25, 320.0);
        var fanHum = MakeToneChunk(16000, 50, 0.03, 120.0); // steady noise -18 dB below speech peak

        for (var i = 0; i < 6; i++) vad.Feed(quiet, out _, out _);
        for (var i = 0; i < 12; i++) vad.Feed(loudSpeech, out _, out _);
        Assert.True(vad.IsSpeaking);

        VadUtterance? result = null;
        for (var i = 0; i < 30; i++) // <= 1.5s
        {
            result = vad.Feed(fanHum, out _, out _);
            if (result is not null) break;
        }

        Assert.NotNull(result);
        Assert.False(vad.IsSpeaking);
    }

    [Fact]
    public void VeryQuietSpeechWithSoftLeadingTrailingSyllables_PreservesFullPhraseAndBoostsRms()
    {
        // Simulates a quiet USB mic (-55 dBFS noise, -46 dBFS soft leading/trailing syllables, -42 dBFS vowel core)
        var vad = new EnergyVad(16000);
        var ambient = MakeToneChunk(16000, 50, 0.0025, 60.0);    // ~ -55 dBFS
        var softSyll = MakeToneChunk(16000, 50, 0.007, 240.0);   // ~ -46 dBFS
        var mainSpeech = MakeToneChunk(16000, 50, 0.011, 300.0); // ~ -42 dBFS

        for (var i = 0; i < 10; i++) vad.Feed(ambient, out _, out _);
        for (var i = 0; i < 6; i++) vad.Feed(softSyll, out _, out _);    // 300 ms soft opening
        for (var i = 0; i < 12; i++) vad.Feed(mainSpeech, out _, out _); // 600 ms main phrase
        for (var i = 0; i < 6; i++) vad.Feed(softSyll, out _, out _);    // 300 ms soft ending

        VadUtterance? result = null;
        for (var i = 0; i < 30; i++)
        {
            result = vad.Feed(ambient, out _, out _);
            if (result is not null) break;
        }

        Assert.NotNull(result);
        // Full 1.2s spoken phrase + padding must remain intact (NOT chopped down to a 0.4s fragment!)
        Assert.True(result!.DurationSeconds >= 1.2, $"Expected >= 1.2s preserved audio, got {result.DurationSeconds:F2}s");
        var normedDb = EnergyVad.ComputeRmsDbfs(result.Pcm16);
        Assert.True(normedDb > -23.0, $"Expected distortion-free peak boost > -23 dBFS, got {normedDb:F1} dBFS");
    }

    [Fact]
    public void Native48kCapture_DownsamplesCleanlyTo16kWithHighPassAndZeroClipping()
    {
        var vad = new EnergyVad(48000);
        var ambient = MakeToneChunk(48000, 50, 0.0003, 50.0);
        var speech = MakeToneChunk(48000, 50, 0.025, 440.0);

        for (var i = 0; i < 8; i++) vad.Feed(ambient, out _, out _);
        for (var i = 0; i < 16; i++) vad.Feed(speech, out _, out _); // 800 ms speech

        VadUtterance? result = null;
        for (var i = 0; i < 30; i++)
        {
            result = vad.Feed(ambient, out _, out _);
            if (result is not null) break;
        }

        Assert.NotNull(result);
        Assert.Equal(16000, result!.SampleRate);
        Assert.True(result.DurationSeconds >= 0.8, $"Expected >= 0.8s downsampled audio, got {result.DurationSeconds:F2}s");
        Assert.Equal((int)Math.Round(result.DurationSeconds * 16000) * 2, result.Pcm16.Length);

        // Verify zero clipping (max sample strictly below 22000)
        var maxSample = 0;
        for (var i = 0; i < result.Pcm16.Length / 2; i++)
        {
            var s = Math.Abs((short)(result.Pcm16[i * 2] | (result.Pcm16[i * 2 + 1] << 8)));
            if (s > maxSample) maxSample = s;
        }
        Assert.InRange(maxSample, 5000, 22000);
    }

    [Fact]
    public void Wasapi32BitFloat_QuietMinus45DbfsSpeech_PreservesFullPhraseAndBoostsCleanly()
    {
        // Simulates Microfone (WIND) over WASAPI 48 kHz 32-bit float at -45 dBFS (0.008 peak)
        var vad = new EnergyVad(48000);
        float[] MakeFloatChunk(int ms, float amp, double freq)
        {
            var n = 48000 * ms / 1000;
            var arr = new float[n];
            for (var i = 0; i < n; i++)
                arr[i] = (float)(Math.Sin(2.0 * Math.PI * freq * i / 48000.0) * amp);
            return arr;
        }

        var ambient = MakeFloatChunk(50, 0.00025f, 60.0); // -75 dBFS
        var quietSpeech = MakeFloatChunk(50, 0.008f, 340.0); // -45 dBFS

        for (var i = 0; i < 8; i++) vad.FeedFloat(ambient, out _, out _);
        for (var i = 0; i < 16; i++) vad.FeedFloat(quietSpeech, out _, out _); // 800 ms

        VadUtterance? result = null;
        for (var i = 0; i < 30; i++)
        {
            result = vad.FeedFloat(ambient, out _, out _);
            if (result is not null) break;
        }

        Assert.NotNull(result);
        Assert.Equal(16000, result!.SampleRate);
        var rmsDb = EnergyVad.ComputeRmsDbfs(result.Pcm16);
        Assert.True(rmsDb > -18.0, $"Expected 32-bit float peak normalization > -18 dBFS, got {rmsDb:F1} dBFS");
    }
}
