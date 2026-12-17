using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Skydive.Win32;

/// <summary>
/// Thread-safe, low-latency WinMM PCM16 mono 24 kHz audio playback stream for real-time
/// Gemini Live / OpenAI Realtime neural voice output (MediaKind.AudioOut), with instant
/// barge-in interruption via Clear().
/// </summary>
public sealed class AudioPlaybackService : IDisposable
{
    private const uint WAVE_MAPPER = 0xFFFFFFFF;
    private const uint CALLBACK_EVENT = 0x00050000;
    private const uint WHDR_DONE = 0x00000001;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR
    {
        public nint lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public nuint dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public nint lpNext;
        public nuint reserved;
    }

    [DllImport("winmm.dll")]
    private static extern uint waveOutOpen(out nint phwo, uint uDeviceID, ref WAVEFORMATEX pwfx, nint dwCallback, nuint dwInstance, uint fdwOpen);
    [DllImport("winmm.dll")]
    private static extern uint waveOutPrepareHeader(nint hwo, nint pwh, uint cbwh);
    [DllImport("winmm.dll")]
    private static extern uint waveOutUnprepareHeader(nint hwo, nint pwh, uint cbwh);
    [DllImport("winmm.dll")]
    private static extern uint waveOutWrite(nint hwo, nint pwh, uint cbwh);
    [DllImport("winmm.dll")]
    private static extern uint waveOutReset(nint hwo);
    [DllImport("winmm.dll")]
    private static extern uint waveOutClose(nint hwo);

    private readonly object _lock = new();
    private readonly ConcurrentQueue<byte[]> _queue = new();
    private readonly List<(nint HeaderPtr, nint DataPtr)> _inFlight = [];
    private nint _hWaveOut;
    private AutoResetEvent? _event;
    private Thread? _thread;
    private volatile bool _running;
    private volatile bool _resetRequested;

    public bool IsPlaying => _inFlight.Count > 0 || !_queue.IsEmpty;

    public void EnsureStarted(int sampleRate = 24000)
    {
        lock (_lock)
        {
            if (_running) return;
            _event = new AutoResetEvent(false);
            var evHandle = _event.SafeWaitHandle.DangerousGetHandle();
            var fmt = new WAVEFORMATEX
            {
                wFormatTag = 1,
                nChannels = 1,
                nSamplesPerSec = (uint)sampleRate,
                wBitsPerSample = 16,
                nBlockAlign = 2,
                nAvgBytesPerSec = (uint)(sampleRate * 2),
                cbSize = 0
            };
            var err = waveOutOpen(out _hWaveOut, WAVE_MAPPER, ref fmt, evHandle, 0, CALLBACK_EVENT);
            if (err != 0)
            {
                _event.Dispose();
                _event = null;
                return;
            }

            _running = true;
            _thread = new Thread(PlaybackLoop)
            {
                Name = "Skydive-AudioPlayback",
                IsBackground = true
            };
            _thread.Start();
        }
    }

    public void EnqueuePcm24k(byte[] pcm16Bytes)
    {
        if (pcm16Bytes is null || pcm16Bytes.Length < 2) return;
        EnsureStarted(24000);
        if (!_running) return;
        _queue.Enqueue(pcm16Bytes);
        _event?.Set();
    }

    public void Clear()
    {
        while (_queue.TryDequeue(out _)) { }
        _resetRequested = true;
        _event?.Set();
    }

    private void PlaybackLoop()
    {
        var hdrSize = (uint)Marshal.SizeOf<WAVEHDR>();
        while (_running)
        {
            _event?.WaitOne(80);
            if (!_running) break;

            if (_resetRequested)
            {
                _resetRequested = false;
                while (_queue.TryDequeue(out _)) { }
                if (_hWaveOut != 0) waveOutReset(_hWaveOut);
                ReclaimCompleted(hdrSize, forceAll: true);
                continue;
            }

            ReclaimCompleted(hdrSize, forceAll: false);

            while (_running && !_resetRequested && _inFlight.Count < 32 && _queue.TryDequeue(out var chunk))
            {
                if (_hWaveOut == 0 || chunk.Length < 2) continue;
                var dataPtr = Marshal.AllocHGlobal(chunk.Length);
                Marshal.Copy(chunk, 0, dataPtr, chunk.Length);
                var hdrPtr = Marshal.AllocHGlobal((int)hdrSize);
                var hdr = new WAVEHDR { lpData = dataPtr, dwBufferLength = (uint)chunk.Length };
                Marshal.StructureToPtr(hdr, hdrPtr, false);
                if (waveOutPrepareHeader(_hWaveOut, hdrPtr, hdrSize) == 0
                    && waveOutWrite(_hWaveOut, hdrPtr, hdrSize) == 0)
                {
                    _inFlight.Add((hdrPtr, dataPtr));
                }
                else
                {
                    waveOutUnprepareHeader(_hWaveOut, hdrPtr, hdrSize);
                    Marshal.FreeHGlobal(hdrPtr);
                    Marshal.FreeHGlobal(dataPtr);
                }
            }
        }

        if (_hWaveOut != 0)
        {
            waveOutReset(_hWaveOut);
            ReclaimCompleted(hdrSize, forceAll: true);
        }
    }

    private void ReclaimCompleted(uint hdrSize, bool forceAll)
    {
        for (var i = _inFlight.Count - 1; i >= 0; i--)
        {
            var (hdrPtr, dataPtr) = _inFlight[i];
            var hdr = Marshal.PtrToStructure<WAVEHDR>(hdrPtr);
            if (forceAll || (hdr.dwFlags & WHDR_DONE) != 0)
            {
                if (_hWaveOut != 0) waveOutUnprepareHeader(_hWaveOut, hdrPtr, hdrSize);
                Marshal.FreeHGlobal(hdrPtr);
                Marshal.FreeHGlobal(dataPtr);
                _inFlight.RemoveAt(i);
            }
        }
    }

    public void Stop()
    {
        Thread? toJoin;
        lock (_lock)
        {
            if (!_running && _hWaveOut == 0) return;
            _running = false;
            _event?.Set();
            toJoin = _thread;
            _thread = null;
        }

        toJoin?.Join(TimeSpan.FromSeconds(2));

        lock (_lock)
        {
            while (_queue.TryDequeue(out _)) { }
            if (_hWaveOut != 0)
            {
                waveOutReset(_hWaveOut);
                ReclaimCompleted((uint)Marshal.SizeOf<WAVEHDR>(), forceAll: true);
                waveOutClose(_hWaveOut);
                _hWaveOut = 0;
            }
            _event?.Dispose();
            _event = null;
        }
    }

    public void Dispose() => Stop();
}
