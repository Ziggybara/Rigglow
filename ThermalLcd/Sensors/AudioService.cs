using NAudio.CoreAudioApi;
using NAudio.Dsp;
using NAudio.Wave;

// WasapiLoopbackCapture is marked obsolete in NAudio 3 in favour of a builder API, but it is the simple,
// still-supported way to hear the whole system mix (the replacement targets per-process capture).
#pragma warning disable CS0618

namespace ThermalLcd.Sensors;

/// <summary>
/// Listens to what the PC is playing (WASAPI loopback of the default output device) for the audio visualizer.
/// Capture starts the first time a visualizer asks for data and stops again after a few seconds without one,
/// so nothing listens while no visualizer is on screen. Follows the default device when it changes (e.g. headphones).
/// </summary>
public static class AudioService
{
    private const int FftSize = 2048;          // ~43 ms at 48 kHz: good bass resolution, still responsive
    private const int FftBits = 11;

    private static readonly object Lock = new();
    private static readonly float[] Ring = new float[FftSize * 2];
    private static int _ringPos;
    private static int _sampleRate = 48000;
    private static long _lastDataTicks;

    private static WasapiLoopbackCapture? _capture;
    private static string? _deviceId;
    private static DateTime _lastUsed, _nextDeviceCheck, _nextRetry;
    private static System.Threading.Timer? _idleTimer;

    /// <summary>Why capture isn't running (no output device, access denied…), for the item's placeholder.</summary>
    public static string? Error { get; private set; }

    /// <summary>
    /// Loudness of <paramref name="bands"/> frequency bands from <paramref name="minHz"/> to <paramref name="maxHz"/>
    /// (log spaced, like an equaliser), each 0..1. All zeros while silent.
    /// </summary>
    public static float[] Spectrum(int bands, float minHz = 40, float maxHz = 16000, float gainDb = 0)
    {
        EnsureRunning();
        var result = new float[bands];
        var buffer = new Complex[FftSize];
        int rate;
        lock (Lock)
        {
            // WASAPI loopback sends nothing at all while nothing plays: treat stale data as silence.
            if (Environment.TickCount64 - _lastDataTicks > 250) return result;
            rate = _sampleRate;
            int start = (_ringPos - FftSize + Ring.Length) % Ring.Length;
            for (int i = 0; i < FftSize; i++)
                buffer[i].X = Ring[(start + i) % Ring.Length] * (float)FastFourierTransform.HannWindow(i, FftSize);
        }
        FastFourierTransform.FFT(true, FftBits, buffer);

        float binHz = (float)rate / FftSize;
        maxHz = Math.Min(maxHz, rate / 2f);
        double logMin = Math.Log(minHz), logMax = Math.Log(maxHz);
        for (int b = 0; b < bands; b++)
        {
            float lo = (float)Math.Exp(logMin + (logMax - logMin) * b / bands);
            float hi = (float)Math.Exp(logMin + (logMax - logMin) * (b + 1) / bands);
            int i0 = Math.Clamp((int)(lo / binHz), 1, FftSize / 2 - 1);
            int i1 = Math.Clamp((int)Math.Ceiling(hi / binHz), i0 + 1, FftSize / 2);
            float peak = 0;
            for (int i = i0; i < i1; i++)
            {
                float mag = MathF.Sqrt(buffer[i].X * buffer[i].X + buffer[i].Y * buffer[i].Y);
                if (mag > peak) peak = mag;
            }
            // NAudio's forward FFT divides by N; a full-scale sine lands near 0.25 after the Hann window.
            // Treble naturally carries less energy: tilt it up a little so the right side isn't always flat.
            float tilt = 1 + 2.5f * b / Math.Max(1, bands - 1);
            float db = 20 * MathF.Log10(peak * 4 * tilt + 1e-9f) + gainDb;
            result[b] = Math.Clamp((db + 60) / 60, 0, 1); // -60 dB .. 0 dB → 0..1
        }
        return result;
    }

    /// <summary>The most recent <paramref name="points"/> samples (−1..1), for a waveform display.</summary>
    public static float[] Waveform(int points)
    {
        EnsureRunning();
        var result = new float[points];
        lock (Lock)
        {
            if (Environment.TickCount64 - _lastDataTicks > 250) return result;
            int span = FftSize; // ~43 ms of sound across the box
            int start = (_ringPos - span + Ring.Length) % Ring.Length;
            for (int p = 0; p < points; p++)
                result[p] = Ring[(start + p * span / points) % Ring.Length];
        }
        return result;
    }

    private static void EnsureRunning()
    {
        lock (Lock)
        {
            _lastUsed = DateTime.UtcNow;
            _idleTimer ??= new System.Threading.Timer(_ => CheckIdle(), null, 2000, 2000);
            var now = DateTime.UtcNow;

            // Default output changed (headphones plugged in, etc.): follow it.
            if (_capture != null && now >= _nextDeviceCheck)
            {
                _nextDeviceCheck = now.AddSeconds(3);
                if (CurrentDefaultId() is { } id && id != _deviceId) StopLocked();
            }
            if (_capture != null || now < _nextRetry) return;

            try
            {
                using var enumerator = new MMDeviceEnumerator();
                if (!enumerator.TryGetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia, out var device))
                {
                    Error = "no audio output device";
                    _nextRetry = now.AddSeconds(5);
                    return;
                }
                var capture = new WasapiLoopbackCapture(device);
                _sampleRate = capture.WaveFormat.SampleRate;
                var format = capture.WaveFormat;
                capture.DataAvailable += (_, e) => OnData(format, e.Buffer, e.BytesRecorded);
                capture.RecordingStopped += (_, e) =>
                {
                    lock (Lock)
                    {
                        if (e.Exception != null) Error = e.Exception.Message;
                        if (_capture == capture) { _capture = null; _nextRetry = DateTime.UtcNow.AddSeconds(2); }
                    }
                    capture.Dispose();
                };
                capture.StartRecording();
                _capture = capture;
                _deviceId = device.ID;
                _nextDeviceCheck = now.AddSeconds(3);
                Error = null;
            }
            catch (Exception ex)
            {
                Error = ex.Message;
                _nextRetry = now.AddSeconds(5);
            }
        }
    }

    private static string? CurrentDefaultId()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            return enumerator.TryGetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia, out var d) ? d.ID : null;
        }
        catch { return null; }
    }

    /// <summary>Mix to mono and append to the ring buffer.</summary>
    private static void OnData(WaveFormat format, byte[] data, int bytes)
    {
        int channels = Math.Max(1, format.Channels);
        // Windows' shared-mode mix format is 32-bit float, usually wrapped as "extensible".
        bool isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat
                       || (format.Encoding == WaveFormatEncoding.Extensible && format.BitsPerSample == 32);
        int bytesPerSample = format.BitsPerSample / 8;
        if (bytesPerSample == 0) return;
        int frames = bytes / (bytesPerSample * channels);

        lock (Lock)
        {
            for (int f = 0; f < frames; f++)
            {
                float sum = 0;
                for (int c = 0; c < channels; c++)
                {
                    int at = (f * channels + c) * bytesPerSample;
                    sum += isFloat && bytesPerSample == 4 ? BitConverter.ToSingle(data, at)
                         : bytesPerSample == 2 ? BitConverter.ToInt16(data, at) / 32768f
                         : bytesPerSample == 4 ? BitConverter.ToInt32(data, at) / 2147483648f
                         : 0;
                }
                Ring[_ringPos] = sum / channels;
                _ringPos = (_ringPos + 1) % Ring.Length;
            }
            if (frames > 0) _lastDataTicks = Environment.TickCount64;
        }
    }

    private static void CheckIdle()
    {
        lock (Lock)
        {
            if (_capture != null && DateTime.UtcNow - _lastUsed > TimeSpan.FromSeconds(5)) StopLocked();
        }
    }

    private static void StopLocked()
    {
        var c = _capture;
        _capture = null;
        _deviceId = null;
        try { c?.StopRecording(); } catch { /* already stopped */ }
    }

    public static void Stop()
    {
        lock (Lock) StopLocked();
    }
}
