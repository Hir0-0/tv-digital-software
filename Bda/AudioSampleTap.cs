using System.Diagnostics;
using System.Runtime.InteropServices;
using DirectShowLib;

namespace BdaSignalRadar.Bda;

/// <summary>
/// Thread-safe ISampleGrabberCB callback that captures raw stream / 16-bit PCM audio bytes
/// directly from DirectShow's streaming thread without blocking rendering.
/// Feeds the FM Oscilloscope, Stereo VU Meter, and Hardware RNG entropy collector.
/// </summary>
public sealed class AudioSampleTap : ISampleGrabberCB
{
    private readonly object _sync = new();
    private readonly float[] _waveform = new float[512];
    private int _waveWriteIndex;

    private float _peakLeft;
    private float _peakRight;
    private float _rmsLeft;
    private float _rmsRight;

    private long _totalBytes;
    private long _windowBytes;
    private long _windowStartTimestamp = Stopwatch.GetTimestamp();
    private double _bytesPerSecond;
    private DateTime _lastCallbackUtc = DateTime.MinValue;

    public bool IsPcm16Bit { get; set; } = true;
    public int Channels { get; set; } = 2;
    public int SampleRate { get; set; } = 48000;

    /// <summary>
    /// Optional subscriber (e.g., Hardware RNG engine) that receives raw byte slices from each DirectShow buffer.
    /// </summary>
    public event Action<byte[]>? RawBytesReceived;

    public long TotalBytes => Interlocked.Read(ref _totalBytes);

    public double BytesPerSecond
    {
        get
        {
            lock (_sync)
            {
                if ((DateTime.UtcNow - _lastCallbackUtc).TotalSeconds > 1.5)
                    return 0.0;
                return _bytesPerSecond;
            }
        }
    }

    public int SampleCB(double sampleTime, IMediaSample pSample) => 0;

    public int BufferCB(double sampleTime, IntPtr pBuffer, int bufferLen)
    {
        if (pBuffer == IntPtr.Zero || bufferLen <= 0)
            return 0;

        byte[] copy = new byte[bufferLen];
        Marshal.Copy(pBuffer, copy, 0, bufferLen);

        Interlocked.Add(ref _totalBytes, bufferLen);

        long nowTs = Stopwatch.GetTimestamp();
        lock (_sync)
        {
            _lastCallbackUtc = DateTime.UtcNow;
            _windowBytes += bufferLen;
            double elapsedSec = (nowTs - _windowStartTimestamp) / (double)Stopwatch.Frequency;
            if (elapsedSec >= 0.4)
            {
                _bytesPerSecond = _windowBytes / elapsedSec;
                _windowBytes = 0;
                _windowStartTimestamp = nowTs;
            }

            if (IsPcm16Bit && bufferLen >= 2)
            {
                ProcessPcm16(copy);
            }
            else
            {
                ProcessRawBytesAsWaveform(copy);
            }
        }

        // Forward raw bytes to any entropy listener (cap slice per callback to keep CPU tiny)
        var listener = RawBytesReceived;
        if (listener != null)
        {
            try
            {
                listener.Invoke(copy);
            }
            catch
            {
                // Never throw back into unmanaged DirectShow streaming thread
            }
        }

        return 0;
    }

    public void CopySnapshot(float[] destWaveform, out float rmsL, out float rmsR, out float peakL, out float peakR)
    {
        lock (_sync)
        {
            int len = Math.Min(destWaveform.Length, _waveform.Length);
            int start = (_waveWriteIndex - len + _waveform.Length) % _waveform.Length;
            for (int i = 0; i < len; i++)
            {
                destWaveform[i] = _waveform[(start + i) % _waveform.Length];
            }

            // Gentle decay if no fresh audio callbacks arrived recently
            if ((DateTime.UtcNow - _lastCallbackUtc).TotalMilliseconds > 350)
            {
                _rmsLeft *= 0.7f;
                _rmsRight *= 0.7f;
                _peakLeft *= 0.7f;
                _peakRight *= 0.7f;
            }

            rmsL = _rmsLeft;
            rmsR = _rmsRight;
            peakL = _peakLeft;
            peakR = _peakRight;
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            Array.Clear(_waveform);
            _waveWriteIndex = 0;
            _peakLeft = 0;
            _peakRight = 0;
            _rmsLeft = 0;
            _rmsRight = 0;
            _windowBytes = 0;
            _bytesPerSecond = 0;
            _windowStartTimestamp = Stopwatch.GetTimestamp();
            _lastCallbackUtc = DateTime.MinValue;
        }
        Interlocked.Exchange(ref _totalBytes, 0);
    }

    private void ProcessPcm16(byte[] data)
    {
        int channels = Math.Max(1, Channels);
        int bytesPerFrame = channels * 2;
        int frameCount = data.Length / bytesPerFrame;
        if (frameCount <= 0) return;

        double sumSqL = 0, sumSqR = 0;
        float maxL = 0, maxR = 0;

        // Downsample smoothly into 512-point ring buffer
        int step = Math.Max(1, frameCount / 128);

        for (int f = 0; f < frameCount; f++)
        {
            int offset = f * bytesPerFrame;
            short sL = BitConverter.ToInt16(data, offset);
            float fL = sL / 32768f;
            float absL = Math.Abs(fL);
            sumSqL += fL * fL;
            if (absL > maxL) maxL = absL;

            float fR = fL;
            if (channels >= 2 && offset + 3 < data.Length)
            {
                short sR = BitConverter.ToInt16(data, offset + 2);
                fR = sR / 32768f;
            }

            float absR = Math.Abs(fR);
            sumSqR += fR * fR;
            if (absR > maxR) maxR = absR;

            if (f % step == 0)
            {
                _waveform[_waveWriteIndex] = (fL + fR) * 0.5f;
                _waveWriteIndex = (_waveWriteIndex + 1) % _waveform.Length;
            }
        }

        _rmsLeft = (float)Math.Sqrt(sumSqL / frameCount);
        _rmsRight = (float)Math.Sqrt(sumSqR / frameCount);
        _peakLeft = maxL;
        _peakRight = maxR;
    }

    private void ProcessRawBytesAsWaveform(byte[] data)
    {
        int step = Math.Max(1, data.Length / 128);
        double sumSq = 0;
        float maxVal = 0;
        int count = 0;

        for (int i = 0; i < data.Length; i += step)
        {
            float v = (data[i] - 128f) / 128f;
            _waveform[_waveWriteIndex] = v;
            _waveWriteIndex = (_waveWriteIndex + 1) % _waveform.Length;
            sumSq += v * v;
            float abs = Math.Abs(v);
            if (abs > maxVal) maxVal = abs;
            count++;
        }

        float rms = count > 0 ? (float)Math.Sqrt(sumSq / count) : 0f;
        _rmsLeft = rms;
        _rmsRight = rms;
        _peakLeft = maxVal;
        _peakRight = maxVal;
    }
}
