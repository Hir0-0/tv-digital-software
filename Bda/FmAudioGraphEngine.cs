using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using BdaSignalRadar.Models;
using DirectShowLib;
using DirectShowLib.BDA;

namespace BdaSignalRadar.Bda;

public enum FmGraphPathKind
{
    None,
    AnalogCrossbarFm,
    BdaAudioFallback
}

public sealed class FmSignalStatus
{
    public double FrequencyMHz { get; init; }
    public double StrengthNormalizedPercent { get; init; }
    public int RawStrength { get; init; }
    public int QualityPercent { get; init; }
    public bool SignalPresent { get; init; }
    public bool SignalLocked { get; init; }
    public long DriverCallTicks { get; init; }
    public IReadOnlyList<NodeSignalReading> NodeReadings { get; init; } = [];
}

/// <summary>
/// Manages the DirectShow FM Radio audio graph for ZT-UB10 (87.5 - 108.0 MHz).
/// Path 1: Analog/FM (IAMTVTuner AMTunerModeType.FMRadio + IAMCrossbar Audio_Tuner -> Audio_AudioDecoder -> SampleGrabber PCM 16-bit -> DSoundRender).
/// Path 2: Fallback BDA Audio (NetworkProvider -> BDA Tuner in kHz -> Capture -> MPEG-2 Demux / Audio Decoder -> SampleGrabber -> DSoundRender).
/// All COM calls execute on the STA UI thread.
/// </summary>
public sealed class FmAudioGraphEngine : IDisposable
{
    private readonly List<object> _ownedComObjects = [];
    private readonly List<(int NodeId, string FilterLabel, IBDA_SignalStatistics Stats)> _bdaStatsNodes = [];
    private readonly List<IBDA_FrequencyFilter> _bdaFreqFilters = [];
    private readonly List<IBDA_AutoDemodulate> _bdaAutoDemods = [];

    private IFilterGraph2? _graphBuilder;
    private ICaptureGraphBuilder2? _captureBuilder;
    private IMediaControl? _mediaControl;
    private IBasicAudio? _basicAudio;
    private IAMTVTuner? _analogTuner;
    private IBaseFilter? _bdaTunerFilter;
    private IBaseFilter? _bdaCaptureFilter;
    private ITuner? _bdaNetTuner;
    private IDVBTuningSpace2? _bdaTuningSpace;
    private ISampleGrabber? _sampleGrabber;

    private bool _disposed;
    private int _volumePercent = 85;
    private bool _muted;

    public bool IsRunning { get; private set; }
    public FmGraphPathKind ActivePath { get; private set; } = FmGraphPathKind.None;
    public double CurrentFrequencyMHz { get; private set; } = 95.5;
    public string TopologySummary { get; private set; } = "FM Desligado";
    public AudioSampleTap SampleTap { get; } = new() { IsPcm16Bit = true, Channels = 2, SampleRate = 48000 };

    public event Action<DiagnosticLogEntry>? LogEmitted;

    public bool Start(BdaDeviceInfo? preferredDevice, NetworkProviderMode bdaMode, double initialFrequencyMHz)
    {
        Teardown();
        SampleTap.Reset();

        CurrentFrequencyMHz = Math.Clamp(Math.Round(initialFrequencyMHz, 1), 87.5, 108.0);
        Log(LogLevel.Info, "FM", $"=== Iniciando Grafo de Rádio FM ({CurrentFrequencyMHz:F1} MHz) ===");

        // Path 1: Try Analog/FM (IAMTVTuner + IAMCrossbar + KSCATEGORY_TVAUDIO + PCM SampleGrabber -> DSoundRender)
        if (TryBuildAnalogFmGraph(preferredDevice, CurrentFrequencyMHz))
        {
            ActivePath = FmGraphPathKind.AnalogCrossbarFm;
            IsRunning = true;
            ApplyVolumeAndMute();
            Log(LogLevel.Success, "FM", $"Rádio FM ativo via Caminho 1 (Analógico/Crossbar): {TopologySummary}");
            return true;
        }

        Log(LogLevel.Warning, "FM",
            "Caminho 1 (Analógico/IAMTVTuner/Crossbar) indisponível neste driver. Iniciando Caminho 2 (Fallback BDA Áudio)...");
        Teardown(silent: true);

        // Path 2: Fallback BDA Audio Graph
        if (preferredDevice != null && TryBuildBdaFallbackFmGraph(preferredDevice, bdaMode, CurrentFrequencyMHz))
        {
            ActivePath = FmGraphPathKind.BdaAudioFallback;
            IsRunning = true;
            ApplyVolumeAndMute();
            Log(LogLevel.Success, "FM", $"Rádio FM ativo via Caminho 2 (Fallback BDA): {TopologySummary}");
            return true;
        }

        Log(LogLevel.Error, "FM",
            "Não foi possível montar o grafo de Rádio FM por nenhum dos dois caminhos (Analógico ou Fallback BDA). Verifique os HRESULTs acima.");
        Teardown(silent: true);
        return false;
    }

    public int TuneFrequency(double frequencyMHz, bool verbose = true)
    {
        CurrentFrequencyMHz = Math.Clamp(Math.Round(frequencyMHz, 1), 87.5, 108.0);
        if (!IsRunning)
            return unchecked((int)0x80040227);

        if (ActivePath == FmGraphPathKind.AnalogCrossbarFm && _analogTuner != null)
        {
            int freqHz = (int)Math.Round(CurrentFrequencyMHz * 1_000_000.0);
            int hr = _analogTuner.put_Channel(freqHz, AMTunerSubChannel.Default, AMTunerSubChannel.Default);
            if (verbose || hr < 0)
            {
                Log(hr >= 0 ? LogLevel.Success : LogLevel.Warning, "FM-TUNE",
                    $"IAMTVTuner.put_Channel({CurrentFrequencyMHz:F1} MHz / {freqHz} Hz)", hr);
            }
            return hr;
        }

        if (ActivePath == FmGraphPathKind.BdaAudioFallback)
        {
            int freqKHz = (int)Math.Round(CurrentFrequencyMHz * 1000.0);
            return TuneBdaFmKHz(freqKHz, verbose);
        }

        return unchecked((int)0x80004005);
    }

    public void SetVolume(int percent0To100, bool muted)
    {
        _volumePercent = Math.Clamp(percent0To100, 0, 100);
        _muted = muted;
        ApplyVolumeAndMute();
    }

    public FmSignalStatus ReadSignalStatus()
    {
        long t0 = Stopwatch.GetTimestamp();

        if (!IsRunning)
        {
            return new FmSignalStatus { FrequencyMHz = CurrentFrequencyMHz };
        }

        if (ActivePath == FmGraphPathKind.AnalogCrossbarFm && _analogTuner != null)
        {
            int hrSig = _analogTuner.SignalPresent(out AMTunerSignalStrength sig);
            long dt = Stopwatch.GetTimestamp() - t0;

            float[] tmpWave = new float[64];
            SampleTap.CopySnapshot(tmpWave, out float rmsL, out float rmsR, out _, out _);
            double audioLevelPct = Math.Clamp(Math.Max(rmsL, rmsR) * 180.0, 0.0, 100.0);

            bool present = hrSig >= 0 && sig == AMTunerSignalStrength.SignalPresent;
            double strengthPct = hrSig >= 0 && sig != AMTunerSignalStrength.HasNoSignalStrength
                ? (present ? Math.Max(75.0, audioLevelPct) : Math.Min(15.0, audioLevelPct))
                : audioLevelPct;

            int qualPct = present ? (int)Math.Round(Math.Max(70.0, audioLevelPct)) : (int)Math.Round(audioLevelPct * 0.4);

            return new FmSignalStatus
            {
                FrequencyMHz = CurrentFrequencyMHz,
                StrengthNormalizedPercent = strengthPct,
                RawStrength = (int)sig,
                QualityPercent = Math.Clamp(qualPct, 0, 100),
                SignalPresent = present || audioLevelPct > 20.0,
                SignalLocked = present,
                DriverCallTicks = dt
            };
        }

        if (ActivePath == FmGraphPathKind.BdaAudioFallback)
        {
            var readings = new List<NodeSignalReading>(_bdaStatsNodes.Count);
            int rawStr = 0;
            double normStr = 0;
            int qual = 0;
            bool pres = false;
            bool locked = false;
            bool hasStr = false;
            bool hasQual = false;

            foreach (var (nodeId, filterLabel, stats) in _bdaStatsNodes)
            {
                int hrS = stats.get_SignalStrength(out int s);
                int hrQ = stats.get_SignalQuality(out int q);
                int hrP = stats.get_SignalPresent(out bool p);
                int hrL = stats.get_SignalLocked(out bool l);

                int cq = hrQ >= 0 ? Math.Clamp(q, 0, 100) : 0;
                double ns = hrS >= 0 ? SignalTelemetry.NormalizeStrength(s) : 0.0;

                readings.Add(new NodeSignalReading
                {
                    FilterLabel = filterLabel,
                    NodeId = nodeId,
                    RawStrength = hrS >= 0 ? s : 0,
                    NormalizedStrengthPercent = ns,
                    QualityPercent = cq,
                    SignalPresent = hrP >= 0 && p,
                    SignalLocked = hrL >= 0 && l,
                    StrengthHResult = hrS,
                    QualityHResult = hrQ,
                    PresentHResult = hrP,
                    LockedHResult = hrL
                });

                if (hrS >= 0 && (!hasStr || (rawStr == 0 && s != 0) || (s != 0 && ns >= normStr)))
                {
                    hasStr = true;
                    rawStr = s;
                    normStr = ns;
                }

                if (hrQ >= 0 && (!hasQual || cq >= qual))
                {
                    hasQual = true;
                    qual = cq;
                }

                if (hrP >= 0 && p) pres = true;
                if (hrL >= 0 && l) locked = true;
            }

            long dt = Stopwatch.GetTimestamp() - t0;

            return new FmSignalStatus
            {
                FrequencyMHz = CurrentFrequencyMHz,
                StrengthNormalizedPercent = normStr,
                RawStrength = rawStr,
                QualityPercent = qual,
                SignalPresent = pres,
                SignalLocked = locked,
                DriverCallTicks = dt,
                NodeReadings = readings
            };
        }

        return new FmSignalStatus { FrequencyMHz = CurrentFrequencyMHz, DriverCallTicks = Stopwatch.GetTimestamp() - t0 };
    }

    public void Teardown(bool silent = false)
    {
        bool wasActive = IsRunning || _graphBuilder != null;
        IsRunning = false;
        ActivePath = FmGraphPathKind.None;
        TopologySummary = "FM Desligado";

        try
        {
            if (_sampleGrabber != null)
                _ = _sampleGrabber.SetCallback(null, 1);

            if (_mediaControl != null)
            {
                int hr = _mediaControl.Stop();
                if (wasActive && !silent)
                    Log(LogLevel.Info, "FM", "IMediaControl.Stop() executado no grafo FM.", hr);
            }
        }
        catch (Exception ex)
        {
            if (!silent)
                Log(LogLevel.Warning, "FM", $"Aviso ao parar grafo FM: {ex.Message}", ex.HResult);
        }

        _bdaStatsNodes.Clear();
        _bdaFreqFilters.Clear();
        _bdaAutoDemods.Clear();
        _analogTuner = null;
        _basicAudio = null;
        _sampleGrabber = null;
        _bdaTunerFilter = null;
        _bdaCaptureFilter = null;
        _bdaNetTuner = null;
        _bdaTuningSpace = null;
        _mediaControl = null;
        _captureBuilder = null;
        _graphBuilder = null;

        // Release all tracked unique COM RCWs in reverse acquisition order
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        for (int i = _ownedComObjects.Count - 1; i >= 0; i--)
        {
            object obj = _ownedComObjects[i];
            if (seen.Add(obj) && Marshal.IsComObject(obj))
            {
                try { Marshal.ReleaseComObject(obj); } catch { }
            }
        }
        _ownedComObjects.Clear();

        if (wasActive && !silent)
            Log(LogLevel.Info, "FM", "Recursos COM do grafo FM liberados.");
    }

    // =========================================================================
    // PATH 1: ANALOG / FM (IAMTVTuner + IAMCrossbar + TVAudio + SampleGrabber PCM -> DSoundRender)
    // =========================================================================

    private bool TryBuildAnalogFmGraph(BdaDeviceInfo? preferred, double freqMHz)
    {
        try
        {
            _graphBuilder = (IFilterGraph2)TrackCom(new FilterGraph());
            _mediaControl = (IMediaControl)_graphBuilder;
            _captureBuilder = (ICaptureGraphBuilder2)TrackCom(new CaptureGraphBuilder2());
            int setFgHr = _captureBuilder.SetFiltergraph(_graphBuilder);
            Log(LogLevel.Debug, "FM-ANALOG", "CaptureGraphBuilder2.SetFiltergraph()", setFgHr);

            string? vidPid = ExtractUsbVidPid(preferred?.DevicePath ?? string.Empty);

            // Enumerate analog categories for diagnostics
            var tvTuners = EnumerateAndLogCategory(FilterCategory.AMKSTVTuner, "KSCATEGORY_TVTUNER");
            var crossbars = EnumerateAndLogCategory(FilterCategory.AMKSCrossbar, "KSCATEGORY_CROSSBAR");
            var tvAudios = EnumerateAndLogCategory(FilterCategory.AMKSTVAudio, "KSCATEGORY_TVAUDIO");
            var wdmCaptures = EnumerateAndLogCategory(FilterCategory.AMKSCapture, "KSCATEGORY_CAPTURE");
            var audioInputs = EnumerateAndLogCategory(FilterCategory.AudioInputDevice, "CLSID_AudioInputDevice");

            try
            {
                DsDevice? tunerDev = PickBestDevice(tvTuners, preferred, vidPid);
                if (tunerDev == null)
                {
                    Log(LogLevel.Warning, "FM-ANALOG",
                        "Nenhum filtro em KSCATEGORY_TVTUNER encontrado (driver provavelmente é BDA puro).");
                    return false;
                }

                int hrTuner = _graphBuilder.AddSourceFilterForMoniker(tunerDev.Mon, null, tunerDev.Name, out IBaseFilter tvTunerFilter);
                if (hrTuner < 0 || tvTunerFilter == null)
                {
                    Log(LogLevel.Error, "FM-ANALOG", $"Falha ao adicionar TVTuner \"{tunerDev.Name}\".", hrTuner);
                    return false;
                }
                TrackCom(tvTunerFilter);
                Log(LogLevel.Success, "FM-ANALOG", $"TVTuner adicionado: \"{tunerDev.Name}\".", hrTuner);
                LogFilterPins(tvTunerFilter, tunerDev.Name);

                // Configure IAMTVTuner for FM Radio
                _analogTuner = tvTunerFilter as IAMTVTuner;
                if (_analogTuner != null)
                {
                    int hrModes = _analogTuner.GetAvailableModes(out AMTunerModeType availModes);
                    Log(LogLevel.Info, "FM-ANALOG", $"IAMTVTuner.GetAvailableModes() = {availModes}", hrModes);

                    int hrMode = _analogTuner.put_Mode(AMTunerModeType.FMRadio);
                    Log(hrMode >= 0 ? LogLevel.Success : LogLevel.Warning, "FM-ANALOG",
                        "IAMTVTuner.put_Mode(AMTunerModeType.FMRadio)", hrMode);

                    _ = _analogTuner.put_CountryCode(55); // Brazil
                    int freqHz = (int)Math.Round(freqMHz * 1_000_000.0);
                    int hrChan = _analogTuner.put_Channel(freqHz, AMTunerSubChannel.Default, AMTunerSubChannel.Default);
                    Log(hrChan >= 0 ? LogLevel.Success : LogLevel.Warning, "FM-ANALOG",
                        $"IAMTVTuner.put_Channel({freqMHz:F1} MHz / {freqHz} Hz)", hrChan);
                }

                // Add Crossbar if available
                IBaseFilter? crossbarFilter = null;
                DsDevice? xbarDev = PickBestDevice(crossbars, preferred, vidPid);
                if (xbarDev != null)
                {
                    int hrXb = _graphBuilder.AddSourceFilterForMoniker(xbarDev.Mon, null, xbarDev.Name, out crossbarFilter);
                    if (hrXb >= 0 && crossbarFilter != null)
                    {
                        TrackCom(crossbarFilter);
                        Log(LogLevel.Success, "FM-ANALOG", $"Crossbar adicionado: \"{xbarDev.Name}\".", hrXb);
                        LogFilterPins(crossbarFilter, xbarDev.Name);
                        ConfigureCrossbarAudioRouting(crossbarFilter, xbarDev.Name);
                    }
                }

                // Add TVAudio if available
                IBaseFilter? tvAudioFilter = null;
                DsDevice? tvAudioDev = PickBestDevice(tvAudios, preferred, vidPid);
                if (tvAudioDev != null)
                {
                    int hrTa = _graphBuilder.AddSourceFilterForMoniker(tvAudioDev.Mon, null, tvAudioDev.Name, out tvAudioFilter);
                    if (hrTa >= 0 && tvAudioFilter != null)
                    {
                        TrackCom(tvAudioFilter);
                        Log(LogLevel.Success, "FM-ANALOG", $"TVAudio adicionado: \"{tvAudioDev.Name}\".", hrTa);
                        LogFilterPins(tvAudioFilter, tvAudioDev.Name);
                    }
                }

                // Add WDM Capture / Audio Capture device matching tuner
                IBaseFilter? captureFilter = null;
                DsDevice? capDev = PickBestDevice(wdmCaptures, preferred, vidPid)
                                   ?? PickBestDevice(audioInputs, preferred, vidPid, requireMatch: true);
                if (capDev != null)
                {
                    int hrCap = _graphBuilder.AddSourceFilterForMoniker(capDev.Mon, null, capDev.Name, out captureFilter);
                    if (hrCap >= 0 && captureFilter != null)
                    {
                        TrackCom(captureFilter);
                        Log(LogLevel.Success, "FM-ANALOG", $"Capture/Audio adicionado: \"{capDev.Name}\".", hrCap);
                        LogFilterPins(captureFilter, capDev.Name);
                    }
                }

                // Connect upstream chain: TVTuner -> Crossbar/TVAudio -> Capture
                if (crossbarFilter != null)
                    TryConnectAnyPins(tvTunerFilter, crossbarFilter, "TVTuner -> Crossbar");
                if (tvAudioFilter != null)
                {
                    TryConnectAnyPins(tvTunerFilter, tvAudioFilter, "TVTuner -> TVAudio");
                    if (crossbarFilter != null)
                        TryConnectAnyPins(tvAudioFilter, crossbarFilter, "TVAudio -> Crossbar");
                }
                if (captureFilter != null)
                {
                    if (crossbarFilter != null)
                        TryConnectAnyPins(crossbarFilter, captureFilter, "Crossbar -> Capture");
                    else
                        TryConnectAnyPins(tvTunerFilter, captureFilter, "TVTuner -> Capture");
                }

                // Insert PCM 16-bit SampleGrabber + Default DirectSound Renderer
                IBaseFilter sampleGrabberFilter = CreatePcmSampleGrabber(pcm16Bit: true);
                IBaseFilter dsoundRenderer = (IBaseFilter)TrackCom(new DSoundRender());
                int hrAddDs = _graphBuilder.AddFilter(dsoundRenderer, "Default DirectSound Device");
                Log(hrAddDs >= 0 ? LogLevel.Success : LogLevel.Error, "FM-ANALOG",
                    "Default DirectSound Device adicionado.", hrAddDs);
                if (hrAddDs < 0) return false;

                // Try rendering audio stream from Capture (or TVAudio / Crossbar / TVTuner) -> SampleGrabber -> DSoundRender
                IBaseFilter audioSource = captureFilter ?? tvAudioFilter ?? crossbarFilter ?? tvTunerFilter;
                int hrRender = _captureBuilder.RenderStream(null, MediaType.Audio, audioSource, sampleGrabberFilter, dsoundRenderer);
                Log(hrRender >= 0 ? LogLevel.Success : LogLevel.Warning, "FM-ANALOG",
                    "RenderStream(Audio, Source -> SampleGrabber(PCM16) -> DSoundRender)", hrRender);

                if (hrRender < 0)
                {
                    // Manual fallback connection
                    if (!TryConnectAnyPins(audioSource, sampleGrabberFilter, "AudioSource -> SampleGrabber") ||
                        !TryConnectAnyPins(sampleGrabberFilter, dsoundRenderer, "SampleGrabber -> DSoundRender"))
                    {
                        return false;
                    }
                }

                // Re-check Crossbar via FindInterface in case RenderStream inserted one automatically
                if (crossbarFilter == null && captureFilter != null)
                {
                    int hrFindXb = _captureBuilder.FindInterface(
                        null, null, captureFilter, typeof(IAMCrossbar).GUID, out object? foundXb);
                    if (hrFindXb >= 0 && foundXb is IBaseFilter autoXbFilter)
                    {
                        TrackCom(autoXbFilter);
                        ConfigureCrossbarAudioRouting(autoXbFilter, "AutoCrossbar");
                    }
                }

                InspectConnectedPcmFormat();
                _basicAudio = (dsoundRenderer as IBasicAudio) ?? (_graphBuilder as IBasicAudio);

                int hrRun = _mediaControl.Run();
                if (hrRun < 0)
                {
                    Log(LogLevel.Error, "FM-ANALOG", "IMediaControl.Run() falhou no grafo analógico FM.", hrRun);
                    return false;
                }
                Log(LogLevel.Success, "FM-ANALOG", "Grafo Analógico FM em execução.", hrRun);

                TopologySummary = $"{tunerDev.Name} (FM) → Crossbar → SampleGrabber (PCM16) → DirectSound";
                return true;
            }
            finally
            {
                DisposeDevices(tvTuners);
                DisposeDevices(crossbars);
                DisposeDevices(tvAudios);
                DisposeDevices(wdmCaptures);
                DisposeDevices(audioInputs);
            }
        }
        catch (Exception ex)
        {
            Log(LogLevel.Warning, "FM-ANALOG", $"Exceção no Caminho 1 (Analógico): {ex.Message}", ex.HResult);
            return false;
        }
    }

    private void ConfigureCrossbarAudioRouting(IBaseFilter crossbarFilter, string label)
    {
        if (crossbarFilter is not IAMCrossbar xbar)
        {
            Log(LogLevel.Warning, "CROSSBAR", $"{label} não implementa IAMCrossbar.");
            return;
        }

        int hrCounts = xbar.get_PinCounts(out int outCount, out int inCount);
        Log(LogLevel.Info, "CROSSBAR", $"{label}: {inCount} pino(s) de entrada, {outCount} pino(s) de saída.", hrCounts);
        if (hrCounts < 0) return;

        int audioTunerIn = -1;
        int fallbackAudioIn = -1;
        int audioDecoderOut = -1;
        int fallbackAudioOut = -1;

        for (int i = 0; i < inCount; i++)
        {
            int hr = xbar.get_CrossbarPinInfo(true, i, out int related, out PhysicalConnectorType ptype);
            Log(LogLevel.Debug, "CROSSBAR", $"  IN  [{i}]: {ptype} (rel={related})", hr);
            if (hr >= 0)
            {
                if (ptype == PhysicalConnectorType.Audio_Tuner && audioTunerIn < 0) audioTunerIn = i;
                else if (ptype >= PhysicalConnectorType.Audio_Tuner && fallbackAudioIn < 0) fallbackAudioIn = i;
            }
        }

        for (int o = 0; o < outCount; o++)
        {
            int hr = xbar.get_CrossbarPinInfo(false, o, out int related, out PhysicalConnectorType ptype);
            Log(LogLevel.Debug, "CROSSBAR", $"  OUT [{o}]: {ptype} (rel={related})", hr);
            if (hr >= 0)
            {
                if (ptype == PhysicalConnectorType.Audio_AudioDecoder && audioDecoderOut < 0) audioDecoderOut = o;
                else if (ptype >= PhysicalConnectorType.Audio_Tuner && fallbackAudioOut < 0) fallbackAudioOut = o;
            }
        }

        int srcPin = audioTunerIn >= 0 ? audioTunerIn : fallbackAudioIn;
        int dstPin = audioDecoderOut >= 0 ? audioDecoderOut : fallbackAudioOut;

        if (srcPin >= 0 && dstPin >= 0)
        {
            int hrCan = xbar.CanRoute(dstPin, srcPin);
            Log(LogLevel.Debug, "CROSSBAR", $"CanRoute(OUT={dstPin}, IN={srcPin})", hrCan);
            int hrRoute = xbar.Route(dstPin, srcPin);
            Log(hrRoute >= 0 ? LogLevel.Success : LogLevel.Warning, "CROSSBAR",
                $"IAMCrossbar.Route(Audio OUT={dstPin} ← Audio IN={srcPin})", hrRoute);
        }
        else
        {
            Log(LogLevel.Warning, "CROSSBAR",
                $"Não foram encontrados pinos Audio_Tuner / Audio_AudioDecoder em {label}.");
        }
    }

    // =========================================================================
    // PATH 2: FALLBACK BDA AUDIO (NetworkProvider -> BDA Tuner kHz -> Capture -> Demux/AudioDec -> SampleGrabber -> DSound)
    // =========================================================================

    private bool TryBuildBdaFallbackFmGraph(BdaDeviceInfo device, NetworkProviderMode mode, double freqMHz)
    {
        try
        {
            int freqKHz = (int)Math.Round(freqMHz * 1000.0);

            _graphBuilder = (IFilterGraph2)TrackCom(new FilterGraph());
            _mediaControl = (IMediaControl)_graphBuilder;

            // 1. Network Provider + TuningSpace
            bool isIsdb = mode == NetworkProviderMode.IsdbT6MHz;
            Guid npClsid = isIsdb ? BdaGuids.ClsidNetworkProvider : BdaGuids.ClsidDvbTNetworkProvider;
            Type? npType = Type.GetTypeFromCLSID(npClsid);
            if (npType == null) return false;

            var npFilter = (IBaseFilter)TrackCom(Activator.CreateInstance(npType)!);
            int hrAddNp = _graphBuilder.AddFilter(npFilter, "FM BDA Network Provider");
            Log(hrAddNp >= 0 ? LogLevel.Success : LogLevel.Error, "FM-BDA", "Network Provider adicionado.", hrAddNp);
            if (hrAddNp < 0) return false;

            _bdaNetTuner = npFilter as ITuner;
            _bdaTuningSpace = (IDVBTuningSpace2)TrackCom(new DVBTuningSpace());
            _bdaTuningSpace.put_UniqueName(isIsdb ? "ISDB-T" : "DVB-T");
            _bdaTuningSpace.put_FriendlyName(isIsdb ? "ISDB-T (FM Fallback)" : "DVB-T (FM Fallback)");
            _bdaTuningSpace.put_FrequencyMapping(string.Empty);
            _bdaTuningSpace.put_NetworkType(isIsdb ? BdaGuids.IsdbTNetworkTypeString : BdaGuids.DvbTNetworkTypeString);
            _bdaTuningSpace.put_SystemType(isIsdb ? (DVBSystemType)BdaGuids.DvbSystemTypeIsdbTerrestrial : DVBSystemType.Terrestrial);
            _bdaTuningSpace.put_NetworkID(-1);

            var defLoc = (IDVBTLocator)TrackCom(new DVBTLocator());
            defLoc.put_Bandwidth(6);
            defLoc.put_CarrierFrequency(-1);
            _bdaTuningSpace.put_DefaultLocator(defLoc);

            int hrTs = _bdaNetTuner?.put_TuningSpace(_bdaTuningSpace) ?? -1;
            Log(hrTs >= 0 ? LogLevel.Success : LogLevel.Warning, "FM-BDA", "ITuner.put_TuningSpace() para fallback FM.", hrTs);

            // 2. Add BDA Tuner Filter
            DsDevice[] bdaTuners = DsDevice.GetDevicesOfCat(FilterCategory.BDASourceFiltersCategory);
            try
            {
                DsDevice? matched = bdaTuners.FirstOrDefault(d =>
                                        string.Equals(d.DevicePath, device.DevicePath, StringComparison.OrdinalIgnoreCase))
                                    ?? bdaTuners.FirstOrDefault(d =>
                                        string.Equals(d.Name, device.Name, StringComparison.OrdinalIgnoreCase));
                if (matched == null)
                {
                    Log(LogLevel.Error, "FM-BDA", $"BDA Tuner \"{device.Name}\" não encontrado.");
                    return false;
                }

                int hrAddT = _graphBuilder.AddSourceFilterForMoniker(matched.Mon, null, matched.Name, out _bdaTunerFilter);
                if (hrAddT < 0 || _bdaTunerFilter == null)
                {
                    Log(LogLevel.Error, "FM-BDA", "AddSourceFilterForMoniker(Tuner) falhou.", hrAddT);
                    return false;
                }
                TrackCom(_bdaTunerFilter);
                LogFilterPins(_bdaTunerFilter, matched.Name);
            }
            finally
            {
                DisposeDevices(bdaTuners);
            }

            if (!TryConnectAnyPins(npFilter, _bdaTunerFilter, "FM-BDA: NP -> Tuner"))
            {
                Log(LogLevel.Error, "FM-BDA", "Não foi possível conectar NetworkProvider -> BDA Tuner.");
                return false;
            }

            // 3. Connect BDA Receiver / Capture Filter (or single-filter fallback)
            IBaseFilter captureEndpoint = ConnectBdaCaptureForFm(device);

            // 4. Audio rendering / SampleGrabber chain
            string sinkDesc = ConnectBdaAudioChain(captureEndpoint);
            if (string.IsNullOrEmpty(sinkDesc))
                return false;

            // 5. Discover BDA topology nodes (SignalStatistics + FrequencyFilter)
            DiscoverBdaNodesForFm(_bdaTunerFilter, "Tuner");
            if (_bdaCaptureFilter != null)
                DiscoverBdaNodesForFm(_bdaCaptureFilter, "Capture");

            // 6. Start graph & tune FM frequency in kHz
            int hrRun = _mediaControl.Run();
            if (hrRun < 0)
            {
                Log(LogLevel.Error, "FM-BDA", "IMediaControl.Run() falhou no fallback BDA FM.", hrRun);
                return false;
            }
            Log(LogLevel.Success, "FM-BDA", "Grafo Fallback BDA FM em execução.", hrRun);

            _ = TuneBdaFmKHz(freqKHz, verbose: true);
            TopologySummary = $"BDA({device.Name}) → {sinkDesc}";
            return true;
        }
        catch (Exception ex)
        {
            Log(LogLevel.Error, "FM-BDA", $"Exceção no Fallback BDA FM: {ex.Message}", ex.HResult);
            return false;
        }
    }

    private IBaseFilter ConnectBdaCaptureForFm(BdaDeviceInfo device)
    {
        DsDevice[] receivers = DsDevice.GetDevicesOfCat(FilterCategory.BDAReceiverComponentsCategory);
        string? vidPid = ExtractUsbVidPid(device.DevicePath);

        try
        {
            foreach (var rec in receivers.OrderByDescending(r => ScoreMatch(device, r, vidPid)))
            {
                int hrAdd = _graphBuilder!.AddSourceFilterForMoniker(rec.Mon, null, rec.Name, out IBaseFilter recFilter);
                if (hrAdd < 0 || recFilter == null) continue;

                if (TryConnectAnyPins(_bdaTunerFilter!, recFilter, $"FM-BDA: Tuner -> Capture({rec.Name})"))
                {
                    _bdaCaptureFilter = recFilter;
                    TrackCom(recFilter);
                    LogFilterPins(recFilter, rec.Name);
                    return recFilter;
                }

                _graphBuilder.RemoveFilter(recFilter);
                SafeReleaseObject(recFilter);
            }
        }
        finally
        {
            DisposeDevices(receivers);
        }

        return _bdaTunerFilter!;
    }

    private string ConnectBdaAudioChain(IBaseFilter captureEndpoint)
    {
        // Attempt A: Capture -> SampleGrabber(PCM16) -> DSoundRender (works if Capture exposes direct Audio/PCM pin)
        try
        {
            IBaseFilter sgPcm = CreatePcmSampleGrabber(pcm16Bit: true);
            IBaseFilter dsound = (IBaseFilter)TrackCom(new DSoundRender());
            _graphBuilder!.AddFilter(dsound, "Default DirectSound Device");

            if (TryConnectAnyPins(captureEndpoint, sgPcm, "FM-BDA: Capture -> SampleGrabber(PCM16)") &&
                TryConnectAnyPins(sgPcm, dsound, "FM-BDA: SampleGrabber(PCM16) -> DSoundRender"))
            {
                InspectConnectedPcmFormat();
                _basicAudio = (dsound as IBasicAudio) ?? (_graphBuilder as IBasicAudio);
                return "SampleGrabber(PCM16) → DirectSound";
            }

            // Attempt B: Capture -> MPEG-2 Demultiplexer -> MS DTV-DVD Audio Decoder -> SampleGrabber(PCM16) -> DSoundRender
            IBaseFilter demux = (IBaseFilter)TrackCom(new MPEG2Demultiplexer());
            int hrDemux = _graphBuilder.AddFilter(demux, "MPEG-2 Demultiplexer");
            if (hrDemux >= 0 && TryConnectAnyPins(captureEndpoint, demux, "FM-BDA: Capture -> MPEG2Demux"))
            {
                LogFilterPins(demux, "MPEG-2 Demultiplexer");

                Type? audioDecType = Type.GetTypeFromCLSID(BdaGuids.ClsidMsDtvDvdAudioDecoder);
                if (audioDecType != null)
                {
                    try
                    {
                        var audioDec = (IBaseFilter)TrackCom(Activator.CreateInstance(audioDecType)!);
                        _graphBuilder.AddFilter(audioDec, "Microsoft DTV-DVD Audio Decoder");

                        if (TryConnectAnyPins(demux, audioDec, "FM-BDA: Demux -> AudioDecoder") &&
                            TryConnectAnyPins(audioDec, sgPcm, "FM-BDA: AudioDecoder -> SampleGrabber(PCM16)") &&
                            TryConnectAnyPins(sgPcm, dsound, "FM-BDA: SampleGrabber(PCM16) -> DSoundRender"))
                        {
                            InspectConnectedPcmFormat();
                            _basicAudio = (dsound as IBasicAudio) ?? (_graphBuilder as IBasicAudio);
                            return "MPEG-2 Demux → AudioDec → SampleGrabber(PCM16) → DirectSound";
                        }

                        _graphBuilder.RemoveFilter(audioDec);
                    }
                    catch (Exception ex)
                    {
                        Log(LogLevel.Debug, "FM-BDA", $"Audio Decoder indisponível: {ex.Message}", ex.HResult);
                    }
                }

                _graphBuilder.RemoveFilter(demux);
            }

            // Clean up unconnected PCM grabber & DSound before raw tap fallback
            _sampleGrabber?.SetCallback(null, 1);
            _sampleGrabber = null;
            _graphBuilder.RemoveFilter(sgPcm);
            _graphBuilder.RemoveFilter(dsound);
        }
        catch (Exception ex)
        {
            Log(LogLevel.Warning, "FM-BDA", $"Cadeia PCM/DirectSound falhou: {ex.Message}", ex.HResult);
        }

        // Attempt C: Capture -> SampleGrabber (Wildcard Raw Tap) -> NullRenderer (keeps tuner active + feeds oscilloscope/RNG)
        try
        {
            SampleTap.IsPcm16Bit = false;
            IBaseFilter sgRaw = CreatePcmSampleGrabber(pcm16Bit: false);
            IBaseFilter nullSink = (IBaseFilter)TrackCom(new NullRenderer());
            _graphBuilder!.AddFilter(nullSink, "Null Renderer (FM Raw Sink)");

            if (TryConnectAnyPins(captureEndpoint, sgRaw, "FM-BDA: Capture -> SampleGrabber(Raw)") &&
                TryConnectAnyPins(sgRaw, nullSink, "FM-BDA: SampleGrabber(Raw) -> NullRenderer"))
            {
                Log(LogLevel.Warning, "FM-BDA",
                    "Driver BDA não entregou pino de áudio PCM decodificável; conectado SampleGrabber(Raw) → NullRenderer para telemetria/osciloscópio/RNG.");
                return "SampleGrabber(Raw) → NullRenderer (sem pino PCM)";
            }

            _sampleGrabber?.SetCallback(null, 1);
            _sampleGrabber = null;
            _graphBuilder.RemoveFilter(sgRaw);
            _graphBuilder.RemoveFilter(nullSink);
        }
        catch (Exception ex)
        {
            Log(LogLevel.Warning, "FM-BDA", $"Fallback SampleGrabber(Raw) falhou: {ex.Message}", ex.HResult);
        }

        // Attempt D: Capture -> MPEG-2 Demux passive sink
        try
        {
            IBaseFilter demux = (IBaseFilter)TrackCom(new MPEG2Demultiplexer());
            _graphBuilder!.AddFilter(demux, "MPEG-2 Demux (FM Passive)");
            if (TryConnectAnyPins(captureEndpoint, demux, "FM-BDA: Capture -> MPEG2Demux(Passive)"))
            {
                Log(LogLevel.Warning, "FM-BDA",
                    "Conectado apenas até MPEG-2 Demux passivo (driver não expõe saída de áudio FM via DirectShow).");
                return "MPEG-2 Demux (Passivo)";
            }
        }
        catch (Exception ex)
        {
            Log(LogLevel.Error, "FM-BDA", $"Fallback passivo FM falhou: {ex.Message}", ex.HResult);
        }

        return string.Empty;
    }

    private int TuneBdaFmKHz(int freqKHz, bool verbose)
    {
        int npHr = unchecked((int)0x80004005);

        if (_bdaNetTuner != null && _bdaTuningSpace != null)
        {
            ITuneRequest? req = null;
            IDVBTLocator? loc = null;
            try
            {
                if (_bdaTuningSpace.CreateTuneRequest(out req) >= 0 && req != null)
                {
                    if (req is IDVBTuneRequest dvbReq)
                    {
                        dvbReq.put_ONID(-1);
                        dvbReq.put_TSID(-1);
                        dvbReq.put_SID(-1);
                    }
                    loc = (IDVBTLocator)new DVBTLocator();
                    loc.put_CarrierFrequency(freqKHz);
                    loc.put_Bandwidth(6);
                    req.put_Locator(loc);
                    npHr = _bdaNetTuner.put_TuneRequest(req);
                }
            }
            finally
            {
                SafeReleaseObject(loc);
                SafeReleaseObject(req);
            }
        }

        int hwHr = unchecked((int)0x80004002);
        if (_bdaFreqFilters.Count > 0)
        {
            var ctrl = _bdaTunerFilter as IBDA_DeviceControl;
            ctrl?.StartChanges();
            foreach (var ff in _bdaFreqFilters)
            {
                _ = ff.put_FrequencyMultiplier(1000);
                hwHr = ff.put_Frequency(freqKHz);
                int bwHr = ff.put_Bandwidth(1);
                if (bwHr < 0) _ = ff.put_Bandwidth(6);
            }
            foreach (var ad in _bdaAutoDemods)
                _ = ad.put_AutoDemodulate();
            ctrl?.CheckChanges();
            int commitHr = ctrl?.CommitChanges() ?? hwHr;
            if (commitHr < 0) hwHr = commitHr;
        }

        if (verbose)
        {
            Log(hwHr >= 0 || npHr >= 0 ? LogLevel.Success : LogLevel.Warning,
                "FM-TUNE",
                $"BDA FM {freqKHz / 1000.0:F1} MHz ({freqKHz} kHz) | TuneReq=0x{npHr:X8}, FreqFilter=0x{hwHr:X8}",
                hwHr >= 0 ? hwHr : npHr);
        }

        return hwHr >= 0 ? hwHr : npHr;
    }

    private IBaseFilter CreatePcmSampleGrabber(bool pcm16Bit)
    {
        var sgObj = TrackCom(new SampleGrabber());
        var sgFilter = (IBaseFilter)sgObj;
        _sampleGrabber = (ISampleGrabber)sgObj;

        if (pcm16Bit)
        {
            var mt = new AMMediaType
            {
                majorType = MediaType.Audio,
                subType = BdaGuids.MediaSubTypePcm,
                formatType = FormatType.WaveEx
            };
            int hrMt = _sampleGrabber.SetMediaType(mt);
            DsUtils.FreeAMMediaType(mt);
            Log(LogLevel.Debug, "FM-AUDIO", "SampleGrabber.SetMediaType(Audio/PCM 16-bit)", hrMt);
            SampleTap.IsPcm16Bit = true;
        }
        else
        {
            SampleTap.IsPcm16Bit = false;
        }

        _sampleGrabber.SetBufferSamples(false);
        _sampleGrabber.SetOneShot(false);
        int hrCb = _sampleGrabber.SetCallback(SampleTap, 1); // BufferCB
        Log(LogLevel.Debug, "FM-AUDIO", "SampleGrabber.SetCallback(BufferCB)", hrCb);

        _graphBuilder!.AddFilter(sgFilter, pcm16Bit ? "Sample Grabber (PCM 16-bit)" : "Sample Grabber (Raw)");
        return sgFilter;
    }

    private void InspectConnectedPcmFormat()
    {
        if (_sampleGrabber == null) return;
        var mt = new AMMediaType();
        try
        {
            int hr = _sampleGrabber.GetConnectedMediaType(mt);
            if (hr >= 0 && mt.formatType == FormatType.WaveEx && mt.formatPtr != IntPtr.Zero)
            {
                var wfx = Marshal.PtrToStructure<WaveFormatEx>(mt.formatPtr);
                if (wfx != null)
                {
                    SampleTap.Channels = Math.Max(1, (int)wfx.nChannels);
                    SampleTap.SampleRate = Math.Max(8000, wfx.nSamplesPerSec);
                    SampleTap.IsPcm16Bit = wfx.wBitsPerSample == 16;
                    Log(LogLevel.Success, "FM-AUDIO",
                        $"Formato PCM conectado: {wfx.nSamplesPerSec} Hz, {wfx.wBitsPerSample}-bit, {wfx.nChannels} ch.", hr);
                }
            }
        }
        finally
        {
            DsUtils.FreeAMMediaType(mt);
        }
    }

    private void ApplyVolumeAndMute()
    {
        if (_basicAudio == null) return;

        int dbHundredths;
        if (_muted || _volumePercent <= 0)
        {
            dbHundredths = -10000;
        }
        else if (_volumePercent >= 100)
        {
            dbHundredths = 0;
        }
        else
        {
            dbHundredths = Math.Clamp((int)Math.Round(2000.0 * Math.Log10(_volumePercent / 100.0)), -10000, 0);
        }

        int hr = _basicAudio.put_Volume(dbHundredths);
        if (hr < 0)
            Log(LogLevel.Warning, "FM-AUDIO", $"IBasicAudio.put_Volume({dbHundredths}) retornou erro.", hr);
    }

    private void DiscoverBdaNodesForFm(IBaseFilter filter, string label)
    {
        if (filter is not IBDA_Topology topology) return;

        int[] nodeTypes = new int[32];
        if (topology.GetNodeTypes(out int count, nodeTypes.Length, nodeTypes) < 0) return;

        var pinPairs = new[] { (0, 1), (0, 0) };
        for (int i = 0; i < Math.Min(count, nodeTypes.Length); i++)
        {
            int nodeId = nodeTypes[i];
            foreach (var (inPin, outPin) in pinPairs)
            {
                if (topology.GetControlNode(inPin, outPin, nodeId, out object? ctrl) >= 0 && ctrl != null)
                {
                    bool keep = false;
                    if (ctrl is IBDA_SignalStatistics stats)
                    {
                        _bdaStatsNodes.Add((nodeId, label, stats));
                        keep = true;
                    }
                    if (ctrl is IBDA_FrequencyFilter ff)
                    {
                        _bdaFreqFilters.Add(ff);
                        keep = true;
                    }
                    if (ctrl is IBDA_AutoDemodulate ad)
                    {
                        _bdaAutoDemods.Add(ad);
                        keep = true;
                    }

                    if (keep) TrackCom(ctrl);
                    else SafeReleaseObject(ctrl);
                    break;
                }
            }
        }
    }

    private void LogFilterPins(IBaseFilter filter, string filterName)
    {
        if (filter.EnumPins(out IEnumPins? enumPins) < 0 || enumPins == null) return;
        try
        {
            IPin[] pins = new IPin[1];
            while (enumPins.Next(1, pins, IntPtr.Zero) == 0)
            {
                IPin pin = pins[0];
                try
                {
                    pin.QueryPinInfo(out PinInfo info);
                    string dir = info.dir == PinDirection.Input ? "IN " : "OUT";
                    string typesDesc = DescribePinMediaTypes(pin);
                    Log(LogLevel.Debug, "FM-PINS", $"  [{filterName}] Pino {dir} \"{info.name}\" | MediaTypes: {typesDesc}");
                    DsUtils.FreePinInfo(info);
                }
                finally
                {
                    SafeReleaseObject(pin);
                }
            }
        }
        finally
        {
            SafeReleaseObject(enumPins);
        }
    }

    private static string DescribePinMediaTypes(IPin pin)
    {
        if (pin.EnumMediaTypes(out IEnumMediaTypes? enumMt) < 0 || enumMt == null)
            return "(desconhecido)";
        var names = new List<string>();
        try
        {
            AMMediaType[] mts = new AMMediaType[1];
            while (enumMt.Next(1, mts, IntPtr.Zero) == 0 && names.Count < 4)
            {
                var mt = mts[0];
                string major = mt.majorType == MediaType.Audio ? "Audio"
                    : mt.majorType == MediaType.AnalogAudio ? "AnalogAudio"
                    : mt.majorType == MediaType.Video ? "Video"
                    : mt.majorType == MediaType.AnalogVideo ? "AnalogVideo"
                    : mt.majorType == MediaType.Stream ? "Stream"
                    : mt.majorType.ToString("B");
                string sub = mt.subType == BdaGuids.MediaSubTypePcm ? "PCM"
                    : mt.subType == MediaSubType.Mpeg2Transport ? "MPEG2_TS"
                    : mt.subType == MediaSubType.BdaMpeg2Transport ? "BDA_TS"
                    : mt.subType == MediaSubType.Mpeg2Audio ? "MPEG2_Audio"
                    : mt.subType == MediaSubType.Null ? "*"
                    : mt.subType.ToString("B")[..10];
                names.Add($"{major}/{sub}");
                DsUtils.FreeAMMediaType(mt);
            }
        }
        finally
        {
            SafeReleaseObject(enumMt);
        }

        return names.Count > 0 ? string.Join(", ", names) : "(nenhum)";
    }

    private bool TryConnectAnyPins(IBaseFilter upstream, IBaseFilter downstream, string label)
    {
        var outPins = GetUnconnectedPins(upstream, PinDirection.Output);
        var inPins = GetUnconnectedPins(downstream, PinDirection.Input);
        int lastHr = unchecked((int)0x80040217);

        try
        {
            foreach (var op in outPins)
            {
                foreach (var ip in inPins)
                {
                    int hr = _graphBuilder!.Connect(op, ip);
                    lastHr = hr;
                    if (hr >= 0)
                    {
                        Log(LogLevel.Success, "FM-CONNECT", $"{label}: conectado.", hr);
                        return true;
                    }
                }
            }

            Log(LogLevel.Debug, "FM-CONNECT", $"{label}: não conectou.", lastHr);
            return false;
        }
        finally
        {
            foreach (var p in outPins) SafeReleaseObject(p);
            foreach (var p in inPins) SafeReleaseObject(p);
        }
    }

    private static List<IPin> GetUnconnectedPins(IBaseFilter filter, PinDirection direction)
    {
        var result = new List<IPin>();
        if (filter.EnumPins(out IEnumPins? enumPins) < 0 || enumPins == null) return result;
        try
        {
            IPin[] pins = new IPin[1];
            while (enumPins.Next(1, pins, IntPtr.Zero) == 0)
            {
                IPin pin = pins[0];
                bool keep = false;
                try
                {
                    if (pin.QueryDirection(out PinDirection dir) == 0 && dir == direction)
                    {
                        int hr = pin.ConnectedTo(out IPin? conn);
                        if (conn != null) SafeReleaseObject(conn);
                        else if (hr != 0) { keep = true; result.Add(pin); }
                    }
                }
                finally
                {
                    if (!keep) SafeReleaseObject(pin);
                }
            }
        }
        finally
        {
            SafeReleaseObject(enumPins);
        }
        return result;
    }

    private DsDevice[] EnumerateAndLogCategory(Guid category, string categoryName)
    {
        try
        {
            var list = DsDevice.GetDevicesOfCat(category);
            Log(LogLevel.Debug, "FM-ENUM",
                $"{categoryName}: {list.Length} dispositivo(s){(list.Length > 0 ? $" [{string.Join(", ", list.Select(d => d.Name))}]" : "")}.");
            return list;
        }
        catch (Exception ex)
        {
            Log(LogLevel.Debug, "FM-ENUM", $"{categoryName}: erro ao enumerar ({ex.Message}).", ex.HResult);
            return [];
        }
    }

    private static DsDevice? PickBestDevice(DsDevice[] list, BdaDeviceInfo? preferred, string? vidPid, bool requireMatch = false)
    {
        if (list.Length == 0) return null;
        var ranked = list.Select(d => new { Dev = d, Score = ScoreMatch(preferred, d, vidPid) })
            .OrderByDescending(x => x.Score)
            .First();
        if (requireMatch && ranked.Score <= 0) return null;
        return ranked.Dev;
    }

    private static int ScoreMatch(BdaDeviceInfo? preferred, DsDevice candidate, string? vidPid)
    {
        int score = 0;
        if (!string.IsNullOrEmpty(vidPid) &&
            !string.IsNullOrEmpty(candidate.DevicePath) &&
            candidate.DevicePath.Contains(vidPid, StringComparison.OrdinalIgnoreCase))
            score += 100;

        if (!string.IsNullOrEmpty(candidate.Name))
        {
            if (candidate.Name.Contains("ZT-UB10", StringComparison.OrdinalIgnoreCase)) score += 80;
            if (preferred != null)
            {
                string tok = preferred.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                if (tok.Length >= 3 && candidate.Name.Contains(tok, StringComparison.OrdinalIgnoreCase))
                    score += 30;
            }
        }
        return score;
    }

    private static string? ExtractUsbVidPid(string devicePath)
    {
        if (string.IsNullOrEmpty(devicePath)) return null;
        var m = Regex.Match(devicePath, @"vid_[0-9a-f]{4}&pid_[0-9a-f]{4}", RegexOptions.IgnoreCase);
        return m.Success ? m.Value : null;
    }

    private static void DisposeDevices(DsDevice[] devices)
    {
        foreach (var d in devices) d.Dispose();
    }

    private T TrackCom<T>(T obj) where T : class
    {
        _ownedComObjects.Add(obj);
        return obj;
    }

    private static void SafeReleaseObject(object? obj)
    {
        if (obj != null && Marshal.IsComObject(obj))
        {
            try { Marshal.ReleaseComObject(obj); } catch { }
        }
    }

    private void Log(LogLevel level, string stage, string message, int? hr = null)
    {
        LogEmitted?.Invoke(new DiagnosticLogEntry
        {
            Timestamp = DateTime.Now,
            Level = level,
            Stage = stage,
            Message = message,
            HResult = hr,
            HResultName = hr.HasValue ? HResultHelper.GetName(hr.Value) : null
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Teardown(silent: true);
    }
}
