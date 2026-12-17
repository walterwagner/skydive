using NAudio.CoreAudioApi;
using NAudio.Wave;
using Skydive.Core.Audio;

#pragma warning disable CS0618 // WasapiCapture remains rock-solid for callback-driven shared-mode 32-bit float capture

namespace Skydive.Win32;

public sealed record AudioInputDevice(string DeviceId, string Name, int Channels, int SampleRate);

/// <summary>
/// Modern Windows WASAPI shared-mode 32-bit IEEE Float microphone capture (via NAudio.Wasapi).
/// Preserves the full 24-bit USB ADC dynamic range before normalization (preventing 16-bit WinMM
/// quantization hiss on quiet microphones), intelligently downmixes stereo/mono USB mics,
/// feeds native 32-bit float chunks directly into EnergyVad, and resamples cleanly for Live mode.
/// </summary>
public sealed class AudioCaptureService : IDisposable
{
    private const int ChunkMs = 50;

    private readonly object _lock = new();
    private WasapiCapture? _capture;
    private MMDevice? _device;
    private EnergyVad? _vad;
    private readonly List<float> _chunkAccum = new(4096);
    private readonly List<float> _manualFloatBuf = new(65536);
    private int _chunkTargetSamples = 2400;
    private int _liveTargetRate = 24000;
    private volatile bool _recording;
    private volatile bool _autoVad;
    private volatile bool _paused;

    public int ActiveSampleRate { get; private set; } = 48000;
    public int ActiveChannels { get; private set; } = 1;
    public int OutputSampleRate => _autoVad ? 16000 : _liveTargetRate;
    public string ActiveDeviceName { get; private set; } = "Microfone padrão";
    public bool IsRecording => _recording;
    public bool AutoVadEnabled => _autoVad;
    public double CurrentNoiseDb => _vad?.NoiseDb ?? -65.0;

    /// <summary>Fired for every 50 ms captured chunk (PCM16 at OutputSampleRate + logarithmic meter level 0..1).</summary>
    public event Action<byte[], float>? ChunkCaptured;

    /// <summary>Fired when VAD transitions between waiting and actively hearing speech.</summary>
    public event Action<bool>? SpeechDetectedChanged;

    /// <summary>Fired when Auto-VAD detects a complete spoken utterance followed by silence.</summary>
    public event Action<VadUtterance>? UtteranceCompleted;

    public static List<AudioInputDevice> ListInputDevices()
    {
        var list = new List<AudioInputDevice>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                using (dev)
                using (var ac = dev.CreateAudioClient())
                {
                    var fmt = ac.MixFormat;
                    list.Add(new AudioInputDevice(dev.ID, dev.FriendlyName, fmt.Channels, fmt.SampleRate));
                }
            }
        }
        catch { }
        return list;
    }

    public void SetPaused(bool paused)
    {
        _paused = paused;
        if (paused)
        {
            lock (_lock)
            {
                _vad?.Reset();
                _chunkAccum.Clear();
            }
            SpeechDetectedChanged?.Invoke(false);
        }
    }

    public void Start(bool enableAutoVad = true, int preferredSampleRate = 48000)
    {
        lock (_lock)
        {
            if (_recording)
            {
                _autoVad = enableAutoVad;
                return;
            }

            _autoVad = enableAutoVad;
            _paused = false;
            _liveTargetRate = preferredSampleRate > 0 ? preferredSampleRate : 24000;
            _chunkAccum.Clear();
            _manualFloatBuf.Clear();

            using var enumerator = new MMDeviceEnumerator();
            _device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
            ActiveDeviceName = _device.FriendlyName;

            _capture = new WasapiCapture(_device);
            var wf = _capture.WaveFormat;
            ActiveSampleRate = wf.SampleRate;
            ActiveChannels = wf.Channels;
            _chunkTargetSamples = Math.Max(400, ActiveSampleRate * ChunkMs / 1000);
            _vad = new EnergyVad(ActiveSampleRate);

            _capture.DataAvailable += OnWasapiDataAvailable;
            _capture.RecordingStopped += (_, _) => { };

            _recording = true;
            _capture.StartRecording();
        }
    }

    private void OnWasapiDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (!_recording || e.BytesRecorded <= 0) return;

        var capture = _capture;
        if (capture is null) return;
        var wf = capture.WaveFormat;

        var mono = ExtractMonoFloat(e.Buffer, e.BytesRecorded, wf);
        if (mono.Length == 0) return;

        if (_paused)
        {
            ChunkCaptured?.Invoke([], 0f);
            return;
        }

        List<float[]>? readyChunks = null;
        lock (_lock)
        {
            if (!_recording) return;
            _chunkAccum.AddRange(mono);
            while (_chunkAccum.Count >= _chunkTargetSamples)
            {
                readyChunks ??= [];
                var slice = new float[_chunkTargetSamples];
                _chunkAccum.CopyTo(0, slice, 0, _chunkTargetSamples);
                _chunkAccum.RemoveRange(0, _chunkTargetSamples);
                readyChunks.Add(slice);
            }
        }

        if (readyChunks is null) return;

        foreach (var chunk in readyChunks)
            ProcessChunk(chunk);
    }

    private void ProcessChunk(float[] mono)
    {
        var vad = _vad;
        if (!_autoVad || vad is null)
        {
            var db = EnergyVad.ComputeRmsDbfs(mono);
            var livePcm = EnergyVad.ConvertLiveFloatChunkToPcm16(mono, ActiveSampleRate, _liveTargetRate);
            ChunkCaptured?.Invoke(livePcm, EnergyVad.DbToMeterLevel(db));
            return;
        }

        lock (_lock)
        {
            if (_manualFloatBuf.Count < ActiveSampleRate * 30)
                _manualFloatBuf.AddRange(mono);
        }

        var utterance = vad.FeedFloat(mono, out var chunkDb, out var stateChanged);
        ChunkCaptured?.Invoke([], EnergyVad.DbToMeterLevel(chunkDb));

        if (stateChanged)
        {
            var speaking = vad.IsSpeaking;
            ThreadPool.QueueUserWorkItem(_ => SpeechDetectedChanged?.Invoke(speaking));
        }

        if (utterance is not null)
        {
            lock (_lock) _manualFloatBuf.Clear();
            ThreadPool.QueueUserWorkItem(_ => UtteranceCompleted?.Invoke(utterance));
        }
    }

    /// <summary>
    /// Converts interleaved WASAPI buffer (32-bit IEEE Float or 16-bit PCM, mono or stereo)
    /// into crisp mono float samples. If a 2-channel USB mic carries signal on only one channel,
    /// selects the active channel directly instead of losing 6 dB averaging with zeros.
    /// </summary>
    private static float[] ExtractMonoFloat(byte[] buffer, int bytesRecorded, WaveFormat wf)
    {
        var ch = Math.Max(1, wf.Channels);
        if (wf.Encoding == WaveFormatEncoding.IeeeFloat || wf.BitsPerSample == 32)
        {
            var bytesPerFrame = ch * 4;
            var frames = bytesRecorded / bytesPerFrame;
            if (frames <= 0) return [];

            if (ch == 1)
            {
                var mono = new float[frames];
                Buffer.BlockCopy(buffer, 0, mono, 0, frames * 4);
                return mono;
            }

            // Detect mono-on-one-channel stereo USB interfaces (common on Windows WASAPI)
            double e0 = 0, e1 = 0;
            for (var f = 0; f < frames; f++)
            {
                var off = f * bytesPerFrame;
                var l = BitConverter.ToSingle(buffer, off);
                var r = BitConverter.ToSingle(buffer, off + 4);
                e0 += (double)l * l;
                e1 += (double)r * r;
            }

            var outMono = new float[frames];
            var leftOnly = e0 > e1 * 16.0 && e0 > 1e-12;
            var rightOnly = e1 > e0 * 16.0 && e1 > 1e-12;

            for (var f = 0; f < frames; f++)
            {
                var off = f * bytesPerFrame;
                if (leftOnly)
                    outMono[f] = BitConverter.ToSingle(buffer, off);
                else if (rightOnly)
                    outMono[f] = BitConverter.ToSingle(buffer, off + 4);
                else
                {
                    float sum = 0;
                    for (var c = 0; c < ch; c++)
                        sum += BitConverter.ToSingle(buffer, off + c * 4);
                    outMono[f] = sum / ch;
                }
            }
            return outMono;
        }
        else
        {
            // Fallback for 16-bit PCM WASAPI devices
            var bytesPerFrame = ch * 2;
            var frames = bytesRecorded / bytesPerFrame;
            if (frames <= 0) return [];
            var outMono = new float[frames];
            for (var f = 0; f < frames; f++)
            {
                float sum = 0;
                var off = f * bytesPerFrame;
                for (var c = 0; c < ch; c++)
                    sum += BitConverter.ToInt16(buffer, off + c * 2) / 32768f;
                outMono[f] = sum / ch;
            }
            return outMono;
        }
    }

    public VadUtterance? StopAndFlush()
    {
        WasapiCapture? cap;
        MMDevice? dev;
        VadUtterance? flushed;
        float[] manualSnapshot;
        int rate;
        double noiseDb;

        lock (_lock)
        {
            if (!_recording && _capture is null) return null;
            _recording = false;
            cap = _capture;
            dev = _device;
            _capture = null;
            _device = null;
            rate = ActiveSampleRate;
            noiseDb = _vad?.NoiseDb ?? -65.0;
        }

        if (cap is not null)
        {
            try { cap.StopRecording(); } catch { }
            try { cap.Dispose(); } catch { }
        }
        dev?.Dispose();

        lock (_lock)
        {
            flushed = _vad?.Flush();
            manualSnapshot = _manualFloatBuf.ToArray();
            _vad = null;
            _chunkAccum.Clear();
            _manualFloatBuf.Clear();
        }

        SpeechDetectedChanged?.Invoke(false);

        if (flushed is not null)
            return flushed;

        // If the user clicked Stop manually before VAD closed, finalize directly from the 32-bit float buffer
        if (manualSnapshot.Length >= rate / 5)
        {
            var peakDb = EnergyVad.ComputeRmsDbfs(manualSnapshot);
            var dur = manualSnapshot.Length / (double)rate;
            return EnergyVad.FinalizeFloatUtterance(manualSnapshot, rate, dur, peakDb, noiseDb, minDurationSec: 0.20);
        }
        return null;
    }

    public void Stop() => _ = StopAndFlush();

    public void Dispose() => Stop();
}
