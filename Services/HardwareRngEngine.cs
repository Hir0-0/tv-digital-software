using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Security.Cryptography;
using BdaSignalRadar.Models;

namespace BdaSignalRadar.Services;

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
    public int PoolFillBytes { get; init; }
    public int PoolTargetBytes { get; init; }
    public long SeedsGeneratedCount { get; init; }
    public string LatestSeedHex { get; init; } = string.Empty;
    public ulong LatestSeedUInt64 { get; init; }
    public byte[] NoiseCanvas4096 { get; init; } = new byte[4096];
}

/// <summary>
/// Collects raw RF hardware entropy from 3 simultaneous sources:
///   (a) Raw SignalStrength / SignalQuality from IBDA_SignalStatistics Nodes #0 and #1
///   (b) High-precision COM/USB driver call latency jitter (Stopwatch.GetTimestamp())
///   (c) Raw bytes captured by DirectShow SampleGrabber (FM PCM noise or BDA capture bytes)
/// Applies SHA-256 whitening over a configurable pool and computes Shannon entropy,
/// bit distribution, and a live 64x64 noise pixel buffer.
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

    private int _prevNode0Strength;
    private int _prevNode1Strength;
    private long _prevJitterTicks;

    private long _totalRawBytes;
    private long _totalSampleGrabberBytes;
    private long _sgWindowBytes;
    private long _sgWindowStartTs = Stopwatch.GetTimestamp();
    private double _sgBytesPerSec;
    private DateTime _lastSgUtc = DateTime.MinValue;
    private long _lastJitterTicks;

    public int PoolTargetBytes { get; set; } = 1024;

    /// <summary>
    /// Source (a) + (b): Ingests raw Node #0/#1 IBDA_SignalStatistics readings + Stopwatch latency jitter.
    /// </summary>
    public void IngestDriverSample(IReadOnlyList<NodeSignalReading> nodes, int fallbackStrength, int fallbackQuality, long callDurationTicks)
    {
        Span<byte> buf = stackalloc byte[64];
        int pos = 0;

        // Source (b): high-precision COM/USB driver call latency jitter
        long nowTs = Stopwatch.GetTimestamp();
        long jitterDelta = callDurationTicks ^ _prevJitterTicks;
        _prevJitterTicks = callDurationTicks;

        BinaryPrimitives.WriteInt64LittleEndian(buf.Slice(pos, 8), callDurationTicks); pos += 8;
        BinaryPrimitives.WriteInt64LittleEndian(buf.Slice(pos, 8), jitterDelta); pos += 8;
        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(pos, 4), (int)(nowTs & 0xFFFFFFFF)); pos += 4;

        // Source (a): raw Node #0 and Node #1 IBDA_SignalStatistics values (strength + quality + flags)
        if (nodes.Count > 0)
        {
            for (int i = 0; i < Math.Min(nodes.Count, 2); i++)
            {
                var n = nodes[i];
                int prev = i == 0 ? _prevNode0Strength : _prevNode1Strength;
                int delta = n.RawStrength ^ prev;
                if (i == 0) _prevNode0Strength = n.RawStrength;
                else _prevNode1Strength = n.RawStrength;

                BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(pos, 4), n.RawStrength); pos += 4;
                BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(pos, 4), delta); pos += 4;
                buf[pos++] = (byte)(n.QualityPercent & 0xFF);
                buf[pos++] = (byte)((n.SignalPresent ? 1 : 0) | (n.SignalLocked ? 2 : 0) | ((n.NodeId & 0x0F) << 4));
            }
        }
        else
        {
            BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(pos, 4), fallbackStrength); pos += 4;
            buf[pos++] = (byte)(fallbackQuality & 0xFF);
        }

        lock (_sync)
        {
            _lastJitterTicks = callDurationTicks;
            IngestRawBytesLocked(buf[..pos]);
        }
    }

    /// <summary>
    /// Source (c): Ingests raw bytes from DirectShow SampleGrabber (FM PCM noise or BDA capture pin).
    /// </summary>
    public void IngestSampleGrabberBytes(byte[] data)
    {
        if (data == null || data.Length == 0) return;

        long nowTs = Stopwatch.GetTimestamp();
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

            // Cap per-callback ingestion to 1024 bytes (striding across full buffer) so UI/hashing stays ultra-light
            if (data.Length <= 1024)
            {
                IngestRawBytesLocked(data);
            }
            else
            {
                Span<byte> slice = stackalloc byte[512];
                int stride = data.Length / slice.Length;
                for (int i = 0; i < slice.Length; i++)
                    slice[i] = data[i * stride];
                IngestRawBytesLocked(slice);
            }
        }
    }

    /// <summary>
    /// Forces immediate SHA-256 seed generation from the current pool + high-precision timestamp.
    /// </summary>
    public (string Hex256, ulong UInt64Seed) ForceGenerateSeed()
    {
        lock (_sync)
        {
            Span<byte> ts = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(ts, Stopwatch.GetTimestamp());
            IngestRawBytesLocked(ts);
            WhiteningStepLocked();
            return (Convert.ToHexString(_latestSeed), BinaryPrimitives.ReadUInt64BigEndian(_latestSeed));
        }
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
                LastDriverJitterMicros = _lastJitterTicks * 1_000_000.0 / Stopwatch.Frequency,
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
            _totalRawBytes = 0;
            _totalSampleGrabberBytes = 0;
            _sgWindowBytes = 0;
            _sgBytesPerSec = 0;
            _lastJitterTicks = 0;
        }
    }

    private void IngestRawBytesLocked(ReadOnlySpan<byte> bytes)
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

        int target = Math.Clamp(PoolTargetBytes, 64, 16384);
        while (_activePool.Count >= target)
        {
            WhiteningStepLocked(target);
        }
    }

    private void WhiteningStepLocked(int? takeCount = null)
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
