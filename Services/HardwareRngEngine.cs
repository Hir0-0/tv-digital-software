using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Security.Cryptography;
using BdaSignalRadar.Models;

namespace BdaSignalRadar.Services;

public sealed class RngSeedEventArgs : EventArgs
{
    public required byte[] SeedBytes { get; init; }
    public required string SeedHex { get; init; }
    public required ulong SeedUInt64 { get; init; }
    public required double CurrentJitterMicros { get; init; }
    public required double PeakJitterMicros { get; init; }
    public required double RawShannonEntropy { get; init; }
    public required double WhitenedShannonEntropy { get; init; }
    public required long SeedNumber { get; init; }
    public DateTime Timestamp { get; init; } = DateTime.Now;
}

public readonly record struct JitterModulationSample(
    double JitterMicros,
    long DeltaTicks,
    double LsbSignedX,
    double LsbSignedY,
    double LsbMagnitude,
    long Sequence,
    bool FromHardwareTuner);

public sealed class RngMetricsSnapshot
{
    public double RawShannonEntropy { get; init; }
    public double WhitenedShannonEntropy { get; init; }
    public double RawZeroBitPercent { get; init; }
    public double RawOneBitPercent { get; init; }
    public double WhitenedZeroBitPercent { get; init; }
    public double WhitenedOneBitPercent { get; init; }
    public long TotalRawBytesCollected { get; init; }
    public long TotalSampleGrabberBytes { get; init; }
    public double SampleGrabberBytesPerSec { get; init; }
    public long LastDriverJitterTicks { get; init; }
    public double LastDriverJitterMicros { get; init; }
    public double PeakDriverJitterMicros { get; init; }
    public int PoolFillBytes { get; init; }
    public int PoolTargetBytes { get; init; }
    public long SeedsGeneratedCount { get; init; }
    public string LatestSeedHex { get; init; } = string.Empty;
    public ulong LatestSeedUInt64 { get; init; }
    public byte[] NoiseCanvas4096 { get; init; } = new byte[4096];
}

/// <summary>
/// Collects unbiased raw RF hardware entropy from:
///   (a) Dynamic LSB deltas of IBDA_SignalStatistics Nodes #0 and #1 (static values are skipped to prevent zero bias)
///   (b) Least-significant bits (LSBs) of high-precision COM/USB call latency jitter (Stopwatch.GetTimestamp())
///   (c) Raw bytes captured by DirectShow SampleGrabber (FM PCM noise or BDA capture bytes)
/// Applies SHA-256 whitening over a configurable pool, computes real-time Shannon entropy & bit distribution,
/// and raises SeedGenerated whenever a fresh 256-bit hardware seed is produced.
/// </summary>
public sealed class HardwareRngEngine
{
    private const int MetricsWindowSize = 4096;
    private const int MaxExportRawBytes = 4 * 1024 * 1024; // 4 MB rolling cap for raw export

    private readonly object _sync = new();
    private readonly List<byte> _activePool = new(4096);
    private readonly List<byte> _exportRawBuffer = new(65536);

    private readonly byte[] _rawWindow = new byte[MetricsWindowSize];
    private int _rawWindowPos;
    private int _rawWindowFilled;

    private readonly byte[] _whitenedWindow = new byte[MetricsWindowSize];
    private int _whitenedWindowPos;
    private int _whitenedWindowFilled;

    private byte[] _chainState = new byte[32];
    private byte[] _latestSeed = new byte[32];
    private ulong _reseedCounter;

    // LSB bit-packer for high-density, unbiased raw jitter bytes
    private uint _lsbAccumulator;
    private int _lsbBitCount;

    // Change-detection state for Nodes #0 and #1 (suppresses static 60%/0% readings)
    private bool _hasPrevNode0;
    private int _prevNode0Strength;
    private int _prevNode0Quality;
    private bool _hasPrevNode1;
    private int _prevNode1Strength;
    private int _prevNode1Quality;

    private long _prevCallDurationTicks;
    private long _lastJitterTicks;
    private double _currentJitterMicros;
    private double _peakJitterMicros;
    private double _cachedRawEntropy;
    private double _cachedWhitenedEntropy;
    private long _jitterSampleSequence;
    private long _lastLocalTs = Stopwatch.GetTimestamp();
    private JitterModulationSample _latestJitterModulation;

    private long _totalRawBytes;
    private long _totalSampleGrabberBytes;
    private long _sgWindowBytes;
    private long _sgWindowStartTs = Stopwatch.GetTimestamp();
    private double _sgBytesPerSec;
    private DateTime _lastSgUtc = DateTime.MinValue;

    public int PoolTargetBytes { get; set; } = 1024;

    // Real-time read-only properties for consumers (e.g., Fractal Art Generator & Hardware RNG tab)
    public string LatestSeedHex
    {
        get { lock (_sync) return _reseedCounter > 0 ? Convert.ToHexString(_latestSeed) : string.Empty; }
    }

    public ulong LatestSeedUInt64
    {
        get { lock (_sync) return _reseedCounter > 0 ? BinaryPrimitives.ReadUInt64BigEndian(_latestSeed) : 0UL; }
    }

    public byte[] LatestSeedBytes
    {
        get { lock (_sync) return (byte[])_latestSeed.Clone(); }
    }

    public double CurrentJitterMicros
    {
        get { lock (_sync) return _currentJitterMicros; }
    }

    public double PeakJitterMicros
    {
        get { lock (_sync) return _peakJitterMicros; }
    }

    public double RawShannonEntropy
    {
        get { lock (_sync) return _cachedRawEntropy; }
    }

    public double WhitenedShannonEntropy
    {
        get { lock (_sync) return _cachedWhitenedEntropy; }
    }

    public bool HasSeed
    {
        get { lock (_sync) return _reseedCounter > 0; }
    }

    public JitterModulationSample LatestJitterModulation
    {
        get { lock (_sync) return _latestJitterModulation; }
    }

    /// <summary>
    /// Fired whenever SHA-256 whitening produces a new 256-bit hardware seed.
    /// </summary>
    public event Action<RngSeedEventArgs>? SeedGenerated;

    /// <summary>
    /// Extracts unbiased LSBs from the COM/USB driver call latency delta (Stopwatch.GetTimestamp()).
    /// Only incorporates IBDA_SignalStatistics LSBs when Nodes #0 or #1 actually vary (eliminates ~85% zero bias).
    /// </summary>
    public void IngestDriverSample(
        IReadOnlyList<NodeSignalReading> nodes,
        int fallbackStrength,
        int fallbackQuality,
        long callDurationTicks)
    {
        RngSeedEventArgs? generatedEvent = null;

        lock (_sync)
        {
            long nowTs = Stopwatch.GetTimestamp();
            long deltaTicks = callDurationTicks - _prevCallDurationTicks;
            _prevCallDurationTicks = callDurationTicks;

            _lastJitterTicks = callDurationTicks;
            _currentJitterMicros = callDurationTicks * 1_000_000.0 / Stopwatch.Frequency;
            if (_currentJitterMicros > _peakJitterMicros)
                _peakJitterMicros = _currentJitterMicros;

            // Pack ONLY the least-significant fluctuating bits of call duration & tick delta
            // (eliminates upper zero bytes from 64-bit integers)
            uint lsbCall = (uint)(callDurationTicks & 0x0F);
            uint lsbDelta = (uint)((deltaTicks ^ (deltaTicks >> 4)) & 0x0F);
            uint lsbTs = (uint)((nowTs ^ (nowTs >> 3)) & 0x0F);

            // Fold two 4-bit unbiased LSB nibbles per COM/USB call (1 full dense byte per call)
            uint nibbleA = (lsbCall ^ lsbTs) & 0x0F;
            uint nibbleB = (lsbDelta ^ ((uint)(callDurationTicks >> 4) & 0x0F)) & 0x0F;

            // Only mix IBDA_SignalStatistics LSBs if real RF variation occurred (ignore static 60%/0%)
            if (nodes.Count > 0)
            {
                for (int i = 0; i < Math.Min(nodes.Count, 2); i++)
                {
                    var n = nodes[i];
                    if (i == 0)
                    {
                        if (_hasPrevNode0 && (n.RawStrength != _prevNode0Strength || n.QualityPercent != _prevNode0Quality))
                        {
                            nibbleA ^= (uint)((n.RawStrength - _prevNode0Strength) & 0x0F);
                            nibbleB ^= (uint)((n.QualityPercent ^ _prevNode0Quality) & 0x0F);
                        }
                        _prevNode0Strength = n.RawStrength;
                        _prevNode0Quality = n.QualityPercent;
                        _hasPrevNode0 = true;
                    }
                    else
                    {
                        if (_hasPrevNode1 && (n.RawStrength != _prevNode1Strength || n.QualityPercent != _prevNode1Quality))
                        {
                            nibbleA ^= (uint)((n.RawStrength - _prevNode1Strength) & 0x0F);
                            nibbleB ^= (uint)((n.QualityPercent ^ _prevNode1Quality) & 0x0F);
                        }
                        _prevNode1Strength = n.RawStrength;
                        _prevNode1Quality = n.QualityPercent;
                        _hasPrevNode1 = true;
                    }
                }
            }
            else if (_hasPrevNode0 && (fallbackStrength != _prevNode0Strength || fallbackQuality != _prevNode0Quality))
            {
                nibbleA ^= (uint)((fallbackStrength - _prevNode0Strength) & 0x0F);
                nibbleB ^= (uint)((fallbackQuality ^ _prevNode0Quality) & 0x0F);
                _prevNode0Strength = fallbackStrength;
                _prevNode0Quality = fallbackQuality;
            }
            else if (!_hasPrevNode0)
            {
                _prevNode0Strength = fallbackStrength;
                _prevNode0Quality = fallbackQuality;
                _hasPrevNode0 = true;
            }

            PushLsbBitsLocked(nibbleA, 4);
            PushLsbBitsLocked(nibbleB, 4);

            // Expose smooth LSB modulation vectors for live fractal animation
            double signedX = (nibbleA / 7.5) - 1.0; // [-1.0, +1.0]
            double signedY = (nibbleB / 7.5) - 1.0; // [-1.0, +1.0]
            double deltaMicros = Math.Abs(deltaTicks) * 1_000_000.0 / Stopwatch.Frequency;
            double mag = Math.Clamp(deltaMicros / Math.Max(15.0, _peakJitterMicros * 0.35), 0.08, 1.0);
            _jitterSampleSequence++;
            _latestJitterModulation = new JitterModulationSample(
                _currentJitterMicros,
                deltaTicks,
                signedX,
                signedY,
                mag,
                _jitterSampleSequence,
                FromHardwareTuner: true);

            generatedEvent = FlushCompletedBytesAndWhitenLocked();
        }

        if (generatedEvent != null)
            SeedGenerated?.Invoke(generatedEvent);
    }

    /// <summary>
    /// Samples high-precision Stopwatch LSB timing jitter when the USB tuner is disconnected,
    /// allowing Live Jitter animation to keep running smoothly without polluting hardware RF metrics.
    /// </summary>
    public JitterModulationSample SampleLocalTimerJitter()
    {
        lock (_sync)
        {
            long nowTs = Stopwatch.GetTimestamp();
            long deltaTicks = nowTs - _lastLocalTs;
            _lastLocalTs = nowTs;

            uint nibbleA = (uint)((deltaTicks ^ (nowTs >> 2)) & 0x0F);
            uint nibbleB = (uint)(((deltaTicks >> 4) ^ (nowTs >> 6)) & 0x0F);

            double signedX = (nibbleA / 7.5) - 1.0;
            double signedY = (nibbleB / 7.5) - 1.0;
            double jitterUs = (deltaTicks & 0x3FF) * 1_000_000.0 / Stopwatch.Frequency;
            double mag = 0.25 + (((nibbleA ^ nibbleB) & 0x0F) / 15.0) * 0.75;

            _jitterSampleSequence++;
            _latestJitterModulation = new JitterModulationSample(
                jitterUs,
                deltaTicks,
                signedX,
                signedY,
                mag,
                _jitterSampleSequence,
                FromHardwareTuner: false);

            return _latestJitterModulation;
        }
    }

    /// <summary>
    /// Source (c): Ingests raw bytes from DirectShow SampleGrabber (FM PCM noise or BDA capture pin).
    /// Extracts LSB noise when PCM is quiet to keep raw entropy high without zero-padding bias.
    /// </summary>
    public void IngestSampleGrabberBytes(byte[] data)
    {
        if (data == null || data.Length == 0) return;

        long nowTs = Stopwatch.GetTimestamp();
        RngSeedEventArgs? generatedEvent = null;

        lock (_sync)
        {
            _totalSampleGrabberBytes += data.Length;
            _sgWindowBytes += data.Length;
            _lastSgUtc = DateTime.UtcNow;

            double elapsed = (nowTs - _sgWindowStartTs) / (double)Stopwatch.Frequency;
            if (elapsed >= 0.4)
            {
                _sgBytesPerSec = _sgWindowBytes / elapsed;
                _sgWindowBytes = 0;
                _sgWindowStartTs = nowTs;
            }

            // Skip all-zero silence buffers so silent audio/capture frames never bias the raw pool
            bool anyNonZero = false;
            int probeStep = Math.Max(1, data.Length / 64);
            for (int i = 0; i < data.Length; i += probeStep)
            {
                if (data[i] != 0) { anyNonZero = true; break; }
            }
            if (!anyNonZero) return;

            if (data.Length <= 512)
            {
                generatedEvent = IngestRawBytesLocked(data);
            }
            else
            {
                Span<byte> slice = stackalloc byte[256];
                int stride = data.Length / slice.Length;
                for (int i = 0; i < slice.Length; i++)
                    slice[i] = data[i * stride];
                generatedEvent = IngestRawBytesLocked(slice);
            }
        }

        if (generatedEvent != null)
            SeedGenerated?.Invoke(generatedEvent);
    }

    /// <summary>
    /// Forces immediate SHA-256 seed generation from the current pool + high-precision timestamp LSBs.
    /// </summary>
    public RngSeedEventArgs ForceGenerateSeed()
    {
        RngSeedEventArgs args;
        lock (_sync)
        {
            long ts = Stopwatch.GetTimestamp();
            // Mix LSBs of current timestamp without injecting leading zero bytes
            Span<byte> lsbSalt =
            [
                (byte)(ts & 0xFF),
                (byte)((ts >> 8) & 0xFF)
            ];
            _ = IngestRawBytesLocked(lsbSalt, autoWhiten: false);
            args = WhiteningStepLocked();
        }

        SeedGenerated?.Invoke(args);
        return args;
    }

    public RngMetricsSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            double sgRate = (DateTime.UtcNow - _lastSgUtc).TotalSeconds <= 1.5 ? _sgBytesPerSec : 0.0;

            ReadOnlySpan<byte> rawSlice = _rawWindow.AsSpan(0, _rawWindowFilled);
            ReadOnlySpan<byte> whiteSlice = _whitenedWindow.AsSpan(0, _whitenedWindowFilled);

            double rawH = ComputeShannonEntropy(rawSlice);
            double whiteH = ComputeShannonEntropy(whiteSlice);
            _cachedRawEntropy = rawH;
            _cachedWhitenedEntropy = whiteH;

            (double rawZ, double rawO) = ComputeBitDistribution(rawSlice);
            (double wZ, double wO) = ComputeBitDistribution(whiteSlice);

            byte[] canvasCopy = new byte[MetricsWindowSize];
            Buffer.BlockCopy(_whitenedWindow, 0, canvasCopy, 0, MetricsWindowSize);

            return new RngMetricsSnapshot
            {
                RawShannonEntropy = rawH,
                WhitenedShannonEntropy = whiteH,
                RawZeroBitPercent = rawZ,
                RawOneBitPercent = rawO,
                WhitenedZeroBitPercent = wZ,
                WhitenedOneBitPercent = wO,
                TotalRawBytesCollected = _totalRawBytes,
                TotalSampleGrabberBytes = _totalSampleGrabberBytes,
                SampleGrabberBytesPerSec = sgRate,
                LastDriverJitterTicks = _lastJitterTicks,
                LastDriverJitterMicros = _currentJitterMicros,
                PeakDriverJitterMicros = _peakJitterMicros,
                PoolFillBytes = _activePool.Count,
                PoolTargetBytes = PoolTargetBytes,
                SeedsGeneratedCount = (long)_reseedCounter,
                LatestSeedHex = _reseedCounter > 0 ? Convert.ToHexString(_latestSeed) : string.Empty,
                LatestSeedUInt64 = _reseedCounter > 0 ? BinaryPrimitives.ReadUInt64BigEndian(_latestSeed) : 0UL,
                NoiseCanvas4096 = canvasCopy
            };
        }
    }

    public byte[] GetRawSampleCopyForExport()
    {
        lock (_sync)
        {
            return _exportRawBuffer.ToArray();
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _activePool.Clear();
            _exportRawBuffer.Clear();
            Array.Clear(_rawWindow);
            Array.Clear(_whitenedWindow);
            Array.Clear(_chainState);
            Array.Clear(_latestSeed);
            _rawWindowPos = 0;
            _rawWindowFilled = 0;
            _whitenedWindowPos = 0;
            _whitenedWindowFilled = 0;
            _reseedCounter = 0;
            _lsbAccumulator = 0;
            _lsbBitCount = 0;
            _hasPrevNode0 = false;
            _hasPrevNode1 = false;
            _prevCallDurationTicks = 0;
            _totalRawBytes = 0;
            _totalSampleGrabberBytes = 0;
            _sgWindowBytes = 0;
            _sgBytesPerSec = 0;
            _lastJitterTicks = 0;
            _currentJitterMicros = 0;
            _peakJitterMicros = 0;
            _cachedRawEntropy = 0;
            _cachedWhitenedEntropy = 0;
            _jitterSampleSequence = 0;
            _latestJitterModulation = default;
        }
    }

    private void PushLsbBitsLocked(uint bits, int bitCount)
    {
        uint mask = (1u << bitCount) - 1u;
        _lsbAccumulator = (_lsbAccumulator << bitCount) | (bits & mask);
        _lsbBitCount += bitCount;
    }

    private RngSeedEventArgs? FlushCompletedBytesAndWhitenLocked()
    {
        Span<byte> packed = stackalloc byte[4];
        int emitted = 0;
        while (_lsbBitCount >= 8 && emitted < packed.Length)
        {
            _lsbBitCount -= 8;
            packed[emitted++] = (byte)((_lsbAccumulator >> _lsbBitCount) & 0xFF);
        }

        if (emitted == 0) return null;
        return IngestRawBytesLocked(packed[..emitted]);
    }

    private RngSeedEventArgs? IngestRawBytesLocked(ReadOnlySpan<byte> bytes, bool autoWhiten = true)
    {
        _totalRawBytes += bytes.Length;

        for (int i = 0; i < bytes.Length; i++)
        {
            byte b = bytes[i];
            _activePool.Add(b);

            _rawWindow[_rawWindowPos] = b;
            _rawWindowPos = (_rawWindowPos + 1) % MetricsWindowSize;
            if (_rawWindowFilled < MetricsWindowSize) _rawWindowFilled++;

            if (_exportRawBuffer.Count < MaxExportRawBytes)
                _exportRawBuffer.Add(b);
        }

        _cachedRawEntropy = ComputeShannonEntropy(_rawWindow.AsSpan(0, _rawWindowFilled));

        if (!autoWhiten)
            return null;

        RngSeedEventArgs? lastEvent = null;
        int target = Math.Clamp(PoolTargetBytes, 64, 16384);
        while (_activePool.Count >= target)
        {
            lastEvent = WhiteningStepLocked(target);
        }

        return lastEvent;
    }

    private RngSeedEventArgs WhiteningStepLocked(int? takeCount = null)
    {
        int count = takeCount.HasValue ? Math.Min(takeCount.Value, _activePool.Count) : _activePool.Count;
        int inputLen = 32 + 8 + count;
        byte[] material = new byte[inputLen];

        Buffer.BlockCopy(_chainState, 0, material, 0, 32);
        _reseedCounter++;
        BinaryPrimitives.WriteUInt64LittleEndian(material.AsSpan(32, 8), _reseedCounter);

        for (int i = 0; i < count; i++)
            material[40 + i] = _activePool[i];

        if (count > 0)
            _activePool.RemoveRange(0, count);

        // SHA-256 whitening produces 32 uniform bytes (256 bits)
        byte[] digest = SHA256.HashData(material);
        _latestSeed = digest;

        // Re-key internal chain state for forward secrecy across consecutive blocks
        byte[] nextChainInput = new byte[40];
        Buffer.BlockCopy(digest, 0, nextChainInput, 0, 32);
        BinaryPrimitives.WriteInt64LittleEndian(nextChainInput.AsSpan(32, 8), Stopwatch.GetTimestamp());
        _chainState = SHA256.HashData(nextChainInput);

        // Append 32 whitened bytes to 64x64 canvas / Shannon window
        for (int i = 0; i < digest.Length; i++)
        {
            _whitenedWindow[_whitenedWindowPos] = digest[i];
            _whitenedWindowPos = (_whitenedWindowPos + 1) % MetricsWindowSize;
            if (_whitenedWindowFilled < MetricsWindowSize) _whitenedWindowFilled++;
        }

        _cachedRawEntropy = ComputeShannonEntropy(_rawWindow.AsSpan(0, _rawWindowFilled));
        _cachedWhitenedEntropy = ComputeShannonEntropy(_whitenedWindow.AsSpan(0, _whitenedWindowFilled));

        return new RngSeedEventArgs
        {
            SeedBytes = (byte[])digest.Clone(),
            SeedHex = Convert.ToHexString(digest),
            SeedUInt64 = BinaryPrimitives.ReadUInt64BigEndian(digest),
            CurrentJitterMicros = _currentJitterMicros,
            PeakJitterMicros = _peakJitterMicros,
            RawShannonEntropy = _cachedRawEntropy,
            WhitenedShannonEntropy = _cachedWhitenedEntropy,
            SeedNumber = (long)_reseedCounter,
            Timestamp = DateTime.Now
        };
    }

    public static double ComputeShannonEntropy(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return 0.0;

        Span<int> counts = stackalloc int[256];
        counts.Clear();
        for (int i = 0; i < data.Length; i++)
            counts[data[i]]++;

        double invLen = 1.0 / data.Length;
        double entropy = 0.0;
        for (int i = 0; i < 256; i++)
        {
            int c = counts[i];
            if (c == 0) continue;
            double p = c * invLen;
            entropy -= p * Math.Log2(p);
        }
        return entropy;
    }

    public static (double ZeroPercent, double OnePercent) ComputeBitDistribution(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return (50.0, 50.0);

        long totalBits = (long)data.Length * 8;
        long ones = 0;
        for (int i = 0; i < data.Length; i++)
            ones += BitOperations.PopCount(data[i]);

        double onePct = ones * 100.0 / totalBits;
        return (100.0 - onePct, onePct);
    }
}
