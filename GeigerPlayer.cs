using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

namespace Pulse;

/// <summary>
/// Real-time Geiger-Müller counter audio player whose click rate follows
/// network traffic using a sample-accurate Poisson process.
///
/// Plays 24 isolated real clicks recorded from a 1960s militarized vacuum-tube
/// Geiger-Müller radiation detector ("old fashioned geiger counter clicks" by
/// Jon5515, Freesound #870330, CC BY 4.0), mixed polyphonically into a
/// low-latency 44.1 kHz PCM stream via winmm.dll so high traffic naturally
/// blends into an authentic Chernobyl-style radiation crackle.
/// </summary>
public sealed class GeigerPlayer : IDisposable
{
    private const int SampleRate = 44100;
    private const int BufferSamples = 1024; // ~23.2 ms per buffer
    private const int BufferCount = 3;

    // Realistic GM tube dead time (~250 µs)
    private const int DeadTimeSamples = 11;

    // Subtle natural background radiation (~0.4 clicks/sec) when idle
    private const double BackgroundCps = 0.4;
    private const double MaxCps = 140.0;

    private readonly float[][] _clickSamples;
    private readonly int _clickLength;

    private readonly object _stateLock = new();
    private Thread? _audioThread;
    private AutoResetEvent? _bufferEvent;
    private volatile bool _running;
    private volatile bool _disposed;

    private double _targetCps = BackgroundCps;
    private double _volume = 0.85;
    private int _pendingManualClicks;

    // Audio-thread playback state
    private double _smoothedCps = BackgroundCps;
    private double _samplesUntilNextClick = SampleRate * 0.25;
    private readonly float[] _tail;
    private int _lastClickIndex = -1;
    private readonly Random _rng = new();

    public GeigerPlayer()
    {
        (_clickSamples, _clickLength) = LoadRealClickSamples();
        _tail = new float[Math.Max(256, _clickLength)];
    }

    public bool Enabled
    {
        get => _running;
        set
        {
            if (_disposed) return;
            lock (_stateLock)
            {
                if (value && !_running)
                    StartLocked();
                else if (!value && _running)
                    StopLocked();
            }
        }
    }

    /// <summary>Master volume 0.0 (silent) to 1.0 (full).</summary>
    public double Volume
    {
        get => Volatile.Read(ref _volume);
        set => Volatile.Write(ref _volume, Math.Clamp(value, 0.0, 1.0));
    }

    /// <summary>Triggers a short audible burst immediately (feedback when enabling).</summary>
    public void ClickOnce()
    {
        Interlocked.Add(ref _pendingManualClicks, 2);
        _bufferEvent?.Set();
    }

    /// <summary>Update the Poisson click rate (counts/sec) from total traffic.</summary>
    public void SetRate(double totalBytesPerSec)
    {
        double cps;
        if (totalBytesPerSec < 400)
        {
            cps = BackgroundCps;
        }
        else
        {
            // Smooth logarithmic-power curve:
            //   ~2 KB/s   -> ~5 cps   (sparse ticks)
            //   ~100 KB/s -> ~22 cps  (active chatter)
            //   ~1 MB/s   -> ~39 cps  (rapid clicking)
            //   ~50 MB/s  -> ~82 cps  (intense radiation crackle)
            double log = Math.Log10(totalBytesPerSec / 100.0);
            cps = BackgroundCps + 2.2 * Math.Pow(Math.Max(0, log), 2.05);
            if (cps > MaxCps) cps = MaxCps;
        }

        Volatile.Write(ref _targetCps, cps);
    }

    private static (float[][] Samples, int Length) LoadRealClickSamples()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using var stream = asm.GetManifestResourceStream("Pulse.Assets.geiger_clicks.bin");
            if (stream == null) return (Array.Empty<float[]>(), 0);

            using var br = new BinaryReader(stream);
            int count = br.ReadInt32();
            int len = br.ReadInt32();
            if (count <= 0 || len <= 0) return (Array.Empty<float[]>(), 0);

            var bank = new float[count][];
            for (int c = 0; c < count; c++)
            {
                var buf = new float[len];
                for (int i = 0; i < len; i++)
                    buf[i] = br.ReadInt16() / 32768.0f;
                bank[c] = buf;
            }
            return (bank, len);
        }
        catch
        {
            return (Array.Empty<float[]>(), 0);
        }
    }

    private void StartLocked()
    {
        if (_clickSamples.Length == 0) return;

        _running = true;
        _bufferEvent = new AutoResetEvent(false);
        _audioThread = new Thread(AudioLoop)
        {
            Name = "Pulse.GeigerAudio",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _audioThread.Start();
    }

    private void StopLocked()
    {
        _running = false;
        _bufferEvent?.Set();

        var thread = _audioThread;
        _audioThread = null;
        if (thread != null && thread.IsAlive)
            thread.Join(500);

        _bufferEvent?.Dispose();
        _bufferEvent = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_stateLock)
        {
            if (_running)
                StopLocked();
        }
    }

    private void AudioLoop()
    {
        var ev = _bufferEvent;
        if (ev == null) return;

        var format = new WAVEFORMATEX
        {
            wFormatTag = 1, // WAVE_FORMAT_PCM
            nChannels = 1,
            nSamplesPerSec = SampleRate,
            wBitsPerSample = 16,
            nBlockAlign = 2,
            nAvgBytesPerSec = SampleRate * 2,
            cbSize = 0
        };

        IntPtr hWaveOut = IntPtr.Zero;
        int res = waveOutOpen(
            out hWaveOut,
            WAVE_MAPPER,
            ref format,
            ev.SafeWaitHandle.DangerousGetHandle(),
            IntPtr.Zero,
            CALLBACK_EVENT);

        if (res != 0 || hWaveOut == IntPtr.Zero)
        {
            _running = false;
            return;
        }

        var pcmBuffers = new short[BufferCount][];
        var pcmPins = new GCHandle[BufferCount];
        var hdrPtrs = new IntPtr[BufferCount];
        var mixBuffer = new float[BufferSamples + _tail.Length];

        Array.Clear(_tail, 0, _tail.Length);
        _smoothedCps = Volatile.Read(ref _targetCps);
        _samplesUntilNextClick = NextPoissonIntervalSamples(_smoothedCps);

        try
        {
            int hdrSize = Marshal.SizeOf<WAVEHDR>();
            for (int i = 0; i < BufferCount; i++)
            {
                pcmBuffers[i] = new short[BufferSamples];
                pcmPins[i] = GCHandle.Alloc(pcmBuffers[i], GCHandleType.Pinned);
                hdrPtrs[i] = Marshal.AllocHGlobal(hdrSize);

                var hdr = new WAVEHDR
                {
                    lpData = pcmPins[i].AddrOfPinnedObject(),
                    dwBufferLength = (uint)(BufferSamples * sizeof(short)),
                    dwFlags = 0
                };
                Marshal.StructureToPtr(hdr, hdrPtrs[i], false);
                waveOutPrepareHeader(hWaveOut, hdrPtrs[i], (uint)hdrSize);

                FillBuffer(pcmBuffers[i], mixBuffer);
                waveOutWrite(hWaveOut, hdrPtrs[i], (uint)hdrSize);
            }

            while (_running)
            {
                ev.WaitOne(50);
                if (!_running) break;

                for (int i = 0; i < BufferCount; i++)
                {
                    if (!_running) break;
                    var hdr = Marshal.PtrToStructure<WAVEHDR>(hdrPtrs[i]);
                    if ((hdr.dwFlags & WHDR_DONE) != 0)
                    {
                        FillBuffer(pcmBuffers[i], mixBuffer);
                        waveOutWrite(hWaveOut, hdrPtrs[i], (uint)hdrSize);
                    }
                }
            }
        }
        catch
        {
            // Audio errors must never crash the widget.
        }
        finally
        {
            try { waveOutReset(hWaveOut); } catch { }

            int hdrSize = Marshal.SizeOf<WAVEHDR>();
            for (int i = 0; i < BufferCount; i++)
            {
                if (hdrPtrs[i] != IntPtr.Zero)
                {
                    try { waveOutUnprepareHeader(hWaveOut, hdrPtrs[i], (uint)hdrSize); } catch { }
                    Marshal.FreeHGlobal(hdrPtrs[i]);
                }
                if (pcmPins[i].IsAllocated)
                    pcmPins[i].Free();
            }

            try { waveOutClose(hWaveOut); } catch { }
        }
    }

    private void FillBuffer(short[] dst, float[] mix)
    {
        // Carry over any unfinished click tails from the previous buffer.
        Array.Copy(_tail, 0, mix, 0, _tail.Length);
        Array.Clear(mix, _tail.Length, BufferSamples);

        double target = Volatile.Read(ref _targetCps);
        _smoothedCps += (target - _smoothedCps) * 0.25;

        int manual = Interlocked.Exchange(ref _pendingManualClicks, 0);
        if (manual > 0)
        {
            MixRealClick(mix, 8, ampScale: 0.95f);
            if (manual > 1 && BufferSamples > 700)
                MixRealClick(mix, 420 + _rng.Next(220), ampScale: 0.85f);
        }

        int cursor = 0;
        while (cursor < BufferSamples)
        {
            if (_samplesUntilNextClick <= 0)
            {
                MixRealClick(mix, cursor, ampScale: 1.0f);
                _samplesUntilNextClick = NextPoissonIntervalSamples(_smoothedCps);
            }

            int step = (int)Math.Ceiling(_samplesUntilNextClick);
            if (step < 1) step = 1;

            if (cursor + step >= BufferSamples)
            {
                _samplesUntilNextClick -= (BufferSamples - cursor);
                break;
            }

            cursor += step;
            _samplesUntilNextClick = 0;
        }

        // Save overlap tail for the next buffer.
        Array.Copy(mix, BufferSamples, _tail, 0, _tail.Length);

        // Soft-clip polyphonic overlaps cleanly without harsh digital distortion.
        const float masterGain = 0.85f;
        float vol = (float)Volatile.Read(ref _volume);
        for (int i = 0; i < BufferSamples; i++)
        {
            double v = Math.Tanh(mix[i] * 1.1) * masterGain * vol;
            dst[i] = (short)(v * short.MaxValue);
        }
    }

    private void MixRealClick(float[] mix, int offset, float ampScale)
    {
        int count = _clickSamples.Length;
        if (count == 0) return;

        // Avoid repeating the exact same recording back-to-back.
        int idx = _rng.Next(count);
        if (count > 1 && idx == _lastClickIndex)
            idx = (idx + 1 + _rng.Next(count - 1)) % count;
        _lastClickIndex = idx;

        float[] clip = _clickSamples[idx];
        float gain = (0.78f + (float)_rng.NextDouble() * 0.27f) * ampScale;
        int len = Math.Min(clip.Length, mix.Length - offset);

        for (int i = 0; i < len; i++)
            mix[offset + i] += clip[i] * gain;
    }

    private double NextPoissonIntervalSamples(double cps)
    {
        if (cps <= 0.01) return SampleRate * 10.0;
        double u = Math.Max(1e-7, _rng.NextDouble());
        double seconds = -Math.Log(u) / cps;
        return Math.Max(DeadTimeSamples, seconds * SampleRate);
    }

    #region winmm.dll P/Invoke

    private const uint WAVE_MAPPER = 0xFFFFFFFF;
    private const uint CALLBACK_EVENT = 0x00050000;
    private const uint WHDR_DONE = 0x00000001;

    [StructLayout(LayoutKind.Sequential)]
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
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [DllImport("winmm.dll")]
    private static extern int waveOutOpen(
        out IntPtr hWaveOut,
        uint uDeviceID,
        ref WAVEFORMATEX lpFormat,
        IntPtr dwCallback,
        IntPtr dwInstance,
        uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern int waveOutPrepareHeader(IntPtr hWaveOut, IntPtr lpWaveOutHdr, uint uSize);

    [DllImport("winmm.dll")]
    private static extern int waveOutWrite(IntPtr hWaveOut, IntPtr lpWaveOutHdr, uint uSize);

    [DllImport("winmm.dll")]
    private static extern int waveOutUnprepareHeader(IntPtr hWaveOut, IntPtr lpWaveOutHdr, uint uSize);

    [DllImport("winmm.dll")]
    private static extern int waveOutReset(IntPtr hWaveOut);

    [DllImport("winmm.dll")]
    private static extern int waveOutClose(IntPtr hWaveOut);

    #endregion
}
