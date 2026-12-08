using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using BdaSignalRadar.Models;
using DirectShowLib;
using DirectShowLib.BDA;

namespace BdaSignalRadar.Bda;

/// <summary>
/// Manages a minimal DirectShow BDA filter graph solely for tuning and reading
/// IBDA_SignalStatistics telemetry (no video/audio decoding).
/// All COM calls must be executed on the STA UI thread.
/// </summary>
public sealed class BdaGraphEngine : IDisposable
{
    private sealed class SignalStatsNodeEntry
    {
        public required string FilterLabel { get; init; }
        public required int NodeId { get; init; }
        public required IBDA_SignalStatistics Stats { get; init; }
        public required bool IsFilterItself { get; init; }
    }

    private sealed class ControlNodeEntry<T> where T : class
    {
        public required string FilterLabel { get; init; }
        public required int NodeId { get; init; }
        public required T Interface { get; init; }
        public required bool IsFilterItself { get; init; }
    }

    private IFilterGraph2? _graphBuilder;
    private IMediaControl? _mediaControl;
    private IBaseFilter? _networkProviderFilter;
    private ITuner? _tuner;
    private IDVBTuningSpace2? _tuningSpace;
    private IBaseFilter? _tunerFilter;
    private IBaseFilter? _captureFilter;
    private IBaseFilter? _intermediateSinkFilter; // SampleGrabber if used
    private IBaseFilter? _sinkFilter;             // NullRenderer or MPEG2Demux fallback

    private readonly List<SignalStatsNodeEntry> _signalStatsNodes = [];
    private readonly List<ControlNodeEntry<IBDA_FrequencyFilter>> _frequencyFilterNodes = [];
    private readonly List<ControlNodeEntry<IBDA_AutoDemodulate>> _autoDemodNodes = [];

    private bool _disposed;
    private int? _lastStrengthErrHr;
    private int? _lastQualityErrHr;
    private int? _lastPresentErrHr;
    private int? _lastLockedErrHr;

    // Track per-node log throttling so Nó #0 / Nó #1 appear cleanly on tune or value change
    private string _lastLoggedNodesSignature = string.Empty;
    private DateTime _lastNodesLogTime = DateTime.MinValue;
    private bool _forceNextNodesLog;
    private bool _directFrequencyFilterUnsupported;

    public bool IsRunning { get; private set; }
    public int CurrentFrequencyKHz { get; private set; }
    public BdaDeviceInfo? ActiveDevice { get; private set; }
    public NetworkProviderMode ActiveMode { get; private set; }
    public string ActiveTopologySummary { get; private set; } = "Desconectado";
    public bool HasSignalStatisticsInterface => _signalStatsNodes.Count > 0;
    public bool HasDirectFrequencyControl => _frequencyFilterNodes.Count > 0;
    public bool HasRawSampleTapActive { get; private set; }
    public AudioSampleTap RawSampleTap { get; } = new() { IsPcm16Bit = false };

    public event Action<DiagnosticLogEntry>? LogEmitted;

    public bool BuildAndStart(
        BdaDeviceInfo device,
        NetworkProviderMode mode,
        int initialFrequencyKHz,
        bool preferSampleGrabberTap = false)
    {
        Teardown();
        ResetPollingErrorTracking();
        RawSampleTap.Reset();

        ActiveDevice = device;
        ActiveMode = mode;
        CurrentFrequencyKHz = initialFrequencyKHz;

        Log(LogLevel.Info, "GRAPH", "=== Iniciando montagem do grafo BDA mínimo ===");
        Log(LogLevel.Info, "GRAPH", $"Tuner alvo: \"{device.Name}\" | Modo: {mode} | Freq inicial: {initialFrequencyKHz} kHz (BW=6 MHz){(preferSampleGrabberTap ? " | Raw SampleTap=ON" : "")}");

        try
        {
            // 1. Create FilterGraph
            _graphBuilder = (IFilterGraph2)new FilterGraph();
            _mediaControl = (IMediaControl)_graphBuilder;
            Log(LogLevel.Success, "GRAPH", "FilterGraph criado (IFilterGraph2 + IMediaControl).", 0);

            // 2. Create Tuning Space + Network Provider (with proper ISDB-T / DVB-T setup & SystemTuningSpaces fallback)
            if (!CreateTuningSpaceAndNetworkProvider(mode, initialFrequencyKHz, out bool deferredTuningSpace))
            {
                Teardown();
                return false;
            }

            // 3. Add selected BDA Network Tuner Filter
            if (!AddSelectedTunerFilter(device))
            {
                Teardown();
                return false;
            }

            // 4. Inspect ITunerCap (diagnostic gold for ZT-UB10 ISDB-T vs DVB-T verification)
            LogTunerCapabilities(_tunerFilter!);

            // 5. Connect Network Provider -> Tuner Filter
            if (!TryConnectFilters(_networkProviderFilter!, _tunerFilter!, "NetworkProvider -> Tuner", out int npConnHr))
            {
                // Some legacy DVB-T Network Providers require an initial TuneRequest before pin connection
                if (mode == NetworkProviderMode.DvbTGeneric6MHz && !deferredTuningSpace)
                {
                    Log(LogLevel.Warning, "CONNECT",
                        "Conexão direta NP -> Tuner falhou; submetendo TuneRequest inicial e tentando reconectar...",
                        npConnHr);
                    _ = SubmitNetworkProviderTuneRequest(initialFrequencyKHz, verbose: true);
                    if (!TryConnectFilters(_networkProviderFilter!, _tunerFilter!, "NetworkProvider -> Tuner (Retry)", out npConnHr))
                    {
                        Log(LogLevel.Error, "CONNECT",
                            "Falha ao conectar Network Provider ao Tuner. Tente alternar entre ISDB-T (6 MHz) e DVB-T Genérico (6 MHz).",
                            npConnHr);
                        Teardown();
                        return false;
                    }
                }
                else
                {
                    Log(LogLevel.Error, "CONNECT",
                        "Falha ao conectar Network Provider ao Tuner. Tente alternar entre ISDB-T (6 MHz) e DVB-T Genérico (6 MHz).",
                        npConnHr);
                    Teardown();
                    return false;
                }
            }

            // If put_TuningSpace was deferred until after connecting the tuner, apply it now
            if (deferredTuningSpace && _tuner != null && _tuningSpace != null)
            {
                int postConnTsHr = _tuner.put_TuningSpace(_tuningSpace);
                Log(postConnTsHr >= 0 ? LogLevel.Success : LogLevel.Warning, "NETPROV",
                    "ITuner.put_TuningSpace() pós-conexão com Tuner.", postConnTsHr);
            }

            // 6. Find & Connect BDA Receiver / Capture Filter (or detect single-filter integrated tuner)
            IBaseFilter captureEndpoint = ConnectCaptureFilterOrFallback(device);

            // 7. Connect Capture Endpoint -> Minimal Sink (Null Renderer / Sample Grabber discarding data)
            string sinkName = ConnectMinimalSink(captureEndpoint, preferSampleGrabberTap);
            if (string.IsNullOrEmpty(sinkName))
            {
                Log(LogLevel.Error, "SINK", "Não foi possível conectar o filtro de captura a nenhum sink mínimo.");
                Teardown();
                return false;
            }

            // 8. Discover ALL BDA control nodes via IBDA_Topology (SignalStatistics, FrequencyFilter, AutoDemodulate)
            DiscoverControlNodes();

            // 9. Start Graph (IMediaControl.Run)
            int runHr = _mediaControl.Run();
            if (runHr < 0)
            {
                Log(LogLevel.Error, "RUN", "IMediaControl.Run() falhou ao iniciar o grafo BDA.", runHr);
                Teardown();
                return false;
            }

            Log(LogLevel.Success, "RUN",
                runHr == 1
                    ? "IMediaControl.Run() retornou S_FALSE (transição assíncrona para Running — normal em BDA)."
                    : "IMediaControl.Run() concluído — tuner ativo.",
                runHr);

            // Some drivers only expose control nodes after IMediaControl.Run()
            if (_signalStatsNodes.Count == 0 || _frequencyFilterNodes.Count == 0)
            {
                Log(LogLevel.Info, "TOPOLOGY", "Reverificando nós IBDA_Topology após IMediaControl.Run()...");
                DiscoverControlNodes();
            }

            // 10. Tune to initial frequency (both Network Provider TuneRequest and direct IBDA_FrequencyFilter commit)
            IsRunning = true;
            _forceNextNodesLog = true;
            _ = TuneToFrequency(initialFrequencyKHz, verbose: true);

            string capLabel = _captureFilter != null ? "Capture" : "Tuner(Integrado)";
            string npLabel = mode == NetworkProviderMode.IsdbT6MHz ? "MS NetworkProvider (ISDB-T)" : "DVBT NetworkProvider";
            ActiveTopologySummary = $"{npLabel} → {device.Name} → {capLabel} → {sinkName}";

            Log(LogLevel.Success, "GRAPH", $"Grafo BDA ativo: {ActiveTopologySummary}");
            return true;
        }
        catch (Exception ex)
        {
            Log(LogLevel.Error, "GRAPH", $"Exceção inesperada na montagem do grafo BDA: {ex.Message}", ex.HResult);
            Teardown();
            return false;
        }
    }

    public int TuneToFrequency(int frequencyKHz, bool verbose = true, bool useDirectFrequencyFilter = true)
    {
        CurrentFrequencyKHz = frequencyKHz;
        if (!IsRunning)
        {
            const int wrongState = unchecked((int)0x80040227);
            Log(LogLevel.Warning, "TUNE", "Grafo BDA não está ativo — impossível sintonizar.", wrongState);
            return wrongState;
        }

        _forceNextNodesLog = true;

        // 1. Standard BDA TuneRequest via Network Provider (ITuner)
        int npHr = SubmitNetworkProviderTuneRequest(frequencyKHz, verbose);

        // 2. Optional direct hardware commit via IBDA_FrequencyFilter.
        // Disabled during Frequency Hopping or automatically if the driver returns ERROR_SET_NOT_FOUND (0x80070492).
        if (!useDirectFrequencyFilter || _directFrequencyFilterUnsupported)
            return npHr;

        int hwHr = ApplyDirectHardwareFrequency(frequencyKHz, verbose);
        return hwHr >= 0 ? hwHr : npHr;
    }

    public SignalTelemetry ReadTelemetry(bool logNodesSnapshot = false, bool suppressAutoLog = false)
    {
        var nodeReadings = new List<NodeSignalReading>(_signalStatsNodes.Count);

        // Poll EVERY discovered IBDA_SignalStatistics node independently (e.g. Nó #0 RF Tuner AND Nó #1 Demodulator)
        foreach (var entry in _signalStatsNodes)
        {
            int hrS = entry.Stats.get_SignalStrength(out int rawS);
            int hrQ = entry.Stats.get_SignalQuality(out int rawQ);
            int hrP = entry.Stats.get_SignalPresent(out bool nodePres);
            int hrL = entry.Stats.get_SignalLocked(out bool nodeLocked);

            int clampedQ = hrQ >= 0 ? Math.Clamp(rawQ, 0, 100) : 0;
            double normS = hrS >= 0 ? SignalTelemetry.NormalizeStrength(rawS) : 0.0;

            nodeReadings.Add(new NodeSignalReading
            {
                FilterLabel = entry.FilterLabel,
                NodeId = entry.NodeId,
                RawStrength = hrS >= 0 ? rawS : 0,
                NormalizedStrengthPercent = normS,
                QualityPercent = clampedQ,
                SignalPresent = hrP >= 0 && nodePres,
                SignalLocked = hrL >= 0 && nodeLocked,
                StrengthHResult = hrS,
                QualityHResult = hrQ,
                PresentHResult = hrP,
                LockedHResult = hrL
            });
        }

        // Aggregate across nodes without letting a dummy/zero Nó #0 mask real Demodulator values on Nó #1
        int rawStrength = 0;
        double normStrength = 0.0;
        int quality = 0;
        bool present = false;
        bool locked = false;

        int hrStrength = unchecked((int)0x80004002);
        int hrQuality = unchecked((int)0x80004002);
        int hrPresent = unchecked((int)0x80004002);
        int hrLocked = unchecked((int)0x80004002);

        bool hasValidStrength = false;
        bool hasValidQuality = false;

        foreach (var nr in nodeReadings)
        {
            if (nr.StrengthHResult >= 0)
            {
                // Prefer non-zero signal strength; if multiple nodes report non-zero, prefer stronger / later (demod) node
                if (!hasValidStrength ||
                    (rawStrength == 0 && nr.RawStrength != 0) ||
                    (nr.RawStrength != 0 && nr.NormalizedStrengthPercent >= normStrength))
                {
                    hasValidStrength = true;
                    hrStrength = nr.StrengthHResult;
                    rawStrength = nr.RawStrength;
                    normStrength = nr.NormalizedStrengthPercent;
                }
            }
            else if (!hasValidStrength)
            {
                hrStrength = nr.StrengthHResult;
            }

            if (nr.QualityHResult >= 0)
            {
                // Prefer higher quality (or demodulator node on tie)
                if (!hasValidQuality || nr.QualityPercent >= quality)
                {
                    hasValidQuality = true;
                    hrQuality = nr.QualityHResult;
                    quality = nr.QualityPercent;
                }
            }
            else if (!hasValidQuality)
            {
                hrQuality = nr.QualityHResult;
            }

            if (nr.PresentHResult >= 0)
            {
                hrPresent = nr.PresentHResult;
                if (nr.SignalPresent) present = true;
            }
            else if (hrPresent < 0)
            {
                hrPresent = nr.PresentHResult;
            }

            if (nr.LockedHResult >= 0)
            {
                hrLocked = nr.LockedHResult;
                if (nr.SignalLocked) locked = true;
            }
            else if (hrLocked < 0)
            {
                hrLocked = nr.LockedHResult;
            }
        }

        // Secondary fallback for SignalStrength via ITuner.get_SignalStrength if IBDA_SignalStatistics failed on all nodes
        if (hrStrength < 0 && _tuner != null)
        {
            int fallbackHr = _tuner.get_SignalStrength(out int tunerStrength);
            if (fallbackHr >= 0)
            {
                hrStrength = fallbackHr;
                rawStrength = tunerStrength;
                normStrength = SignalTelemetry.NormalizeStrength(tunerStrength);
            }
        }

        LogPollingErrorOnce(ref _lastStrengthErrHr, hrStrength, "get_SignalStrength");
        LogPollingErrorOnce(ref _lastQualityErrHr, hrQuality, "get_SignalQuality");
        LogPollingErrorOnce(ref _lastPresentErrHr, hrPresent, "get_SignalPresent");
        LogPollingErrorOnce(ref _lastLockedErrHr, hrLocked, "get_SignalLocked");

        var matchedChannel = UhfChannel.FindByFrequency(CurrentFrequencyKHz);
        var telemetry = new SignalTelemetry
        {
            Timestamp = DateTime.Now,
            FrequencyKHz = CurrentFrequencyKHz,
            ChannelNumber = matchedChannel?.Number,
            RawStrength = rawStrength,
            NormalizedStrengthPercent = normStrength,
            QualityPercent = quality,
            SignalPresent = present,
            SignalLocked = locked,
            StrengthHResult = hrStrength,
            QualityHResult = hrQuality,
            PresentHResult = hrPresent,
            LockedHResult = hrLocked,
            NodeReadings = nodeReadings
        };

        if (nodeReadings.Count > 0 && !suppressAutoLog)
        {
            string signature = $"{CurrentFrequencyKHz}:{telemetry.FormatNodesSummary()}";
            bool changed = !string.Equals(signature, _lastLoggedNodesSignature, StringComparison.Ordinal);
            bool intervalElapsed = (DateTime.Now - _lastNodesLogTime).TotalMilliseconds >= 1000;

            if (logNodesSnapshot || _forceNextNodesLog || (changed && intervalElapsed))
            {
                _forceNextNodesLog = false;
                _lastLoggedNodesSignature = signature;
                _lastNodesLogTime = DateTime.Now;

                string chPart = matchedChannel != null ? $"CH {matchedChannel.Number:D2} " : string.Empty;
                Log(LogLevel.Debug, "NODES", $"{chPart}({CurrentFrequencyKHz} kHz) | {telemetry.FormatNodesSummary()}");
            }
        }

        return telemetry;
    }

    public void Teardown()
    {
        bool wasActive = IsRunning || _graphBuilder != null;
        IsRunning = false;
        HasRawSampleTapActive = false;
        ActiveTopologySummary = "Desconectado";
        _lastLoggedNodesSignature = string.Empty;
        _forceNextNodesLog = false;
        _directFrequencyFilterUnsupported = false;

        try
        {
            if (_intermediateSinkFilter is ISampleGrabber sg)
                _ = sg.SetCallback(null, 1);
            if (_mediaControl != null)
            {
                int stopHr = _mediaControl.Stop();
                if (wasActive)
                    Log(LogLevel.Info, "TEARDOWN", "IMediaControl.Stop() executado.", stopHr);
            }
        }
        catch (Exception ex)
        {
            Log(LogLevel.Warning, "TEARDOWN", $"Aviso ao parar grafo: {ex.Message}", ex.HResult);
        }

        ReleaseControlNodes();

        SafeRelease(ref _sinkFilter);
        SafeRelease(ref _intermediateSinkFilter);
        SafeRelease(ref _captureFilter);
        SafeRelease(ref _tunerFilter);
        SafeRelease(ref _tuningSpace);
        _tuner = null; // Same COM RCW as _networkProviderFilter
        SafeRelease(ref _networkProviderFilter);
        _mediaControl = null; // Same COM RCW as _graphBuilder
        SafeRelease(ref _graphBuilder);

        if (wasActive)
            Log(LogLevel.Info, "TEARDOWN", "Recursos COM do grafo BDA liberados.");
    }

    private void ReleaseControlNodes()
    {
        // Control nodes can share the same COM RCW across interfaces (e.g., FreqFilter & SignalStats on Node #0)
        var releasedObjects = new HashSet<object>(ReferenceEqualityComparer.Instance);

        void ReleaseIfOwned(object obj, bool isFilterItself)
        {
            if (isFilterItself || ReferenceEquals(obj, _tunerFilter) || ReferenceEquals(obj, _captureFilter))
                return;
            if (releasedObjects.Add(obj))
                SafeRelease(obj);
        }

        foreach (var n in _signalStatsNodes) ReleaseIfOwned(n.Stats, n.IsFilterItself);
        _signalStatsNodes.Clear();

        foreach (var n in _frequencyFilterNodes) ReleaseIfOwned(n.Interface, n.IsFilterItself);
        _frequencyFilterNodes.Clear();

        foreach (var n in _autoDemodNodes) ReleaseIfOwned(n.Interface, n.IsFilterItself);
        _autoDemodNodes.Clear();
    }

    private bool CreateTuningSpaceAndNetworkProvider(
        NetworkProviderMode mode,
        int initialFrequencyKHz,
        out bool deferredTuningSpace)
    {
        deferredTuningSpace = false;

        // 1. Build & configure TuningSpace (explicitly setting UniqueName, FriendlyName, NetworkType, SystemType, DefaultLocator)
        _tuningSpace = BuildConfiguredTuningSpace(mode, initialFrequencyKHz);
        if (_tuningSpace == null)
        {
            Log(LogLevel.Error, "TUNINGSPACE", "Falha ao instanciar DVBTuningSpace.");
            return false;
        }

        // 2. Instantiate Network Provider filter
        if (mode == NetworkProviderMode.IsdbT6MHz)
        {
            if (!InstantiateNetworkProvider(BdaGuids.ClsidNetworkProvider, "Microsoft Network Provider (ISDB-T)"))
            {
                Log(LogLevel.Error, "NETPROV",
                    "Microsoft Network Provider ({B2F3A67C-...}) indisponível. Tente o modo DVB-T Genérico (6 MHz).");
                return false;
            }
        }
        else
        {
            // Legacy drivers (e.g., ZT-UB10) often expect CLSID_DVBTNetworkProvider; fallback to Generic Network Provider if needed
            if (!InstantiateNetworkProvider(BdaGuids.ClsidDvbTNetworkProvider, "Microsoft DVBT Network Provider"))
            {
                Log(LogLevel.Warning, "NETPROV",
                    "CLSID_DVBTNetworkProvider falhou; tentando fallback para Microsoft Generic Network Provider...");
                if (!InstantiateNetworkProvider(BdaGuids.ClsidNetworkProvider, "Microsoft Network Provider (Fallback DVB-T)"))
                    return false;
            }
        }

        _tuner = _networkProviderFilter as ITuner;
        if (_tuner == null)
        {
            Log(LogLevel.Error, "NETPROV", "Network Provider não implementa interface ITuner.", unchecked((int)0x80004002));
            return false;
        }

        // 3. Apply put_TuningSpace
        int tsHr = _tuner.put_TuningSpace(_tuningSpace);
        if (tsHr >= 0)
        {
            Log(LogLevel.Success, "NETPROV", "ITuner.put_TuningSpace() aceito.", tsHr);
            return true;
        }

        Log(LogLevel.Warning, "NETPROV",
            "ITuner.put_TuningSpace() recusou o TuningSpace criado manualmente; buscando TuningSpace nativo em SystemTuningSpaces...",
            tsHr);

        // Fallback 1: Use OS-registered SystemTuningSpaces ("ISDB-T" / "DVB-T")
        Guid targetNetworkGuid = mode == NetworkProviderMode.IsdbT6MHz
            ? BdaGuids.IsdbTNetworkType
            : BdaGuids.ClsidDvbTNetworkProvider;
        string targetName = mode == NetworkProviderMode.IsdbT6MHz ? "ISDB-T" : "DVB-T";

        IDVBTuningSpace2? sysTs = TryFindSystemTuningSpace(targetNetworkGuid, targetName);
        if (sysTs != null)
        {
            SafeRelease(ref _tuningSpace);
            _tuningSpace = sysTs;
            tsHr = _tuner.put_TuningSpace(_tuningSpace);
            if (tsHr >= 0)
            {
                Log(LogLevel.Success, "NETPROV",
                    $"ITuner.put_TuningSpace() aceito usando SystemTuningSpaces[\"{targetName}\"].", tsHr);
                return true;
            }

            Log(LogLevel.Warning, "NETPROV",
                $"ITuner.put_TuningSpace() com SystemTuningSpaces[\"{targetName}\"] também retornou erro.", tsHr);
        }

        // Fallback 2: Allow connecting NetworkProvider -> Tuner first and retrying put_TuningSpace afterward
        Log(LogLevel.Warning, "NETPROV",
            "Adiando ITuner.put_TuningSpace() para após a conexão com o filtro Tuner (compatibilidade com drivers legados).",
            tsHr);
        deferredTuningSpace = true;
        return true;
    }

    private IDVBTuningSpace2? BuildConfiguredTuningSpace(NetworkProviderMode mode, int initialFrequencyKHz)
    {
        // Try cloning Windows' built-in ISDB-T/DVB-T TuningSpace first (inherits default component types),
        // falling back to a fresh DVBTuningSpace instance.
        bool isIsdb = mode == NetworkProviderMode.IsdbT6MHz;
        Guid netGuid = isIsdb ? BdaGuids.IsdbTNetworkType : BdaGuids.ClsidDvbTNetworkProvider;
        string netGuidBstr = isIsdb ? BdaGuids.IsdbTNetworkTypeString : BdaGuids.DvbTNetworkTypeString;
        string uniqueName = isIsdb ? "ISDB-T" : "DVB-T";
        string friendlyName = isIsdb ? "ISDB-T (6 MHz)" : "DVB-T Genérico (6 MHz)";
        DVBSystemType sysType = isIsdb
            ? (DVBSystemType)BdaGuids.DvbSystemTypeIsdbTerrestrial
            : DVBSystemType.Terrestrial;

        IDVBTuningSpace2? ts = TryFindSystemTuningSpace(netGuid, uniqueName, clone: true);
        if (ts != null)
        {
            Log(LogLevel.Info, "TUNINGSPACE", $"TuningSpace \"{uniqueName}\" clonado de SystemTuningSpaces.");
        }
        else
        {
            ts = (IDVBTuningSpace2)new DVBTuningSpace();
            Log(LogLevel.Info, "TUNINGSPACE", $"Instanciado novo DVBTuningSpace para {friendlyName}.");
        }

        // Explicitly apply required properties for ISDB-T / DVB-T
        CheckLogHr("TUNINGSPACE", $"put_UniqueName(\"{uniqueName}\")", ts.put_UniqueName(uniqueName));
        CheckLogHr("TUNINGSPACE", $"put_FriendlyName(\"{friendlyName}\")", ts.put_FriendlyName(friendlyName));
        CheckLogHr("TUNINGSPACE", "put_FrequencyMapping(\"\")", ts.put_FrequencyMapping(string.Empty));

        // Use BSTR put_NetworkType first (most compatible with msvidctl.dll IDispatch/Dual), fallback to put__NetworkType
        int hrNet = ts.put_NetworkType(netGuidBstr);
        if (hrNet < 0)
        {
            Log(LogLevel.Warning, "TUNINGSPACE", $"put_NetworkType(\"{netGuidBstr}\") falhou; tentando put__NetworkType(Guid).", hrNet);
            hrNet = ts.put__NetworkType(netGuid);
            CheckLogHr("TUNINGSPACE", $"put__NetworkType({netGuid:B})", hrNet);
        }
        else
        {
            CheckLogHr("TUNINGSPACE", $"put_NetworkType({netGuidBstr})", hrNet);
        }

        int hrSys = ts.put_SystemType(sysType);
        CheckLogHr("TUNINGSPACE", $"put_SystemType({(isIsdb ? "ISDBTerrestrial=3" : "DVB_Terrestrial=1")})", hrSys);

        int hrNid = ts.put_NetworkID(-1);
        if (hrNid < 0)
        {
            Log(LogLevel.Debug, "TUNINGSPACE", "put_NetworkID(-1) recusado; aplicando put_NetworkID(0).", hrNid);
            CheckLogHr("TUNINGSPACE", "put_NetworkID(0)", ts.put_NetworkID(0));
        }
        else
        {
            CheckLogHr("TUNINGSPACE", "put_NetworkID(-1)", hrNid);
        }

        // Attach default 6 MHz terrestrial locator (Frequency = -1 on DefaultLocator, actual freq goes on TuneRequest)
        IDVBTLocator defaultLocator = CreateTerrestrialLocator(carrierFrequencyKHz: -1, verbose: true);
        try
        {
            int hrLoc = ts.put_DefaultLocator(defaultLocator);
            CheckLogHr("TUNINGSPACE", $"put_DefaultLocator(DVBTLocator, BW={UhfChannel.BandwidthMHz} MHz)", hrLoc);
        }
        finally
        {
            SafeRelease(defaultLocator);
        }

        // Read-back verification logged for diagnostics
        _ = ts.get_NetworkType(out string verifiedNet);
        _ = ts.get_SystemType(out DVBSystemType verifiedSys);
        Log(LogLevel.Info, "TUNINGSPACE",
            $"Verificado: UniqueName=\"{uniqueName}\", NetworkType={verifiedNet}, SystemType={(int)verifiedSys} ({(isIsdb ? "ISDBTerrestrial" : verifiedSys.ToString())}), InitFreq={initialFrequencyKHz} kHz.");

        return ts;
    }

    private IDVBTuningSpace2? TryFindSystemTuningSpace(Guid expectedNetworkType, string expectedName, bool clone = false)
    {
        ITuningSpaceContainer? container = null;
        IEnumTuningSpaces? enumerator = null;

        try
        {
            container = (ITuningSpaceContainer)new SystemTuningSpaces();
            if (container.get_EnumTuningSpaces(out enumerator) < 0 || enumerator == null)
                return null;

            ITuningSpace[] batch = new ITuningSpace[1];
            while (enumerator.Next(1, batch, IntPtr.Zero) == 0 && batch[0] != null)
            {
                ITuningSpace candidate = batch[0];
                bool matched = false;
                try
                {
                    _ = candidate.get__NetworkType(out Guid candGuid);
                    _ = candidate.get_UniqueName(out string candName);

                    if (candGuid == expectedNetworkType ||
                        string.Equals(candName, expectedName, StringComparison.OrdinalIgnoreCase))
                    {
                        if (clone)
                        {
                            if (candidate.Clone(out ITuningSpace cloned) >= 0 && cloned is IDVBTuningSpace2 clonedDvb)
                            {
                                return clonedDvb;
                            }
                        }
                        else if (candidate is IDVBTuningSpace2 directDvb)
                        {
                            matched = true;
                            return directDvb;
                        }
                    }
                }
                finally
                {
                    if (!matched) SafeRelease(candidate);
                }
            }
        }
        catch (Exception ex)
        {
            Log(LogLevel.Debug, "TUNINGSPACE", $"SystemTuningSpaces indisponível: {ex.Message}", ex.HResult);
        }
        finally
        {
            SafeRelease(enumerator);
            SafeRelease(container);
        }

        return null;
    }

    private bool InstantiateNetworkProvider(Guid clsid, string friendlyName)
    {
        try
        {
            Type? comType = Type.GetTypeFromCLSID(clsid);
            if (comType == null)
            {
                Log(LogLevel.Error, "NETPROV", $"Type.GetTypeFromCLSID retornou null para {clsid:B}.");
                return false;
            }

            object? instance = Activator.CreateInstance(comType);
            if (instance is not IBaseFilter filter)
            {
                Log(LogLevel.Error, "NETPROV", $"Objeto criado para {clsid:B} não implementa IBaseFilter.");
                SafeRelease(instance);
                return false;
            }

            _networkProviderFilter = filter;
            int addHr = _graphBuilder!.AddFilter(_networkProviderFilter, friendlyName);
            if (addHr < 0)
            {
                Log(LogLevel.Error, "NETPROV", $"AddFilter(\"{friendlyName}\") falhou.", addHr);
                SafeRelease(ref _networkProviderFilter);
                return false;
            }

            Log(LogLevel.Success, "NETPROV", $"Filtro \"{friendlyName}\" ({clsid:B}) adicionado ao grafo.", addHr);
            return true;
        }
        catch (Exception ex)
        {
            Log(LogLevel.Error, "NETPROV", $"Falha ao instanciar \"{friendlyName}\" ({clsid:B}): {ex.Message}", ex.HResult);
            return false;
        }
    }

    private bool AddSelectedTunerFilter(BdaDeviceInfo target)
    {
        DsDevice[] devices = DsDevice.GetDevicesOfCat(FilterCategory.BDASourceFiltersCategory);
        DsDevice? matched = null;

        try
        {
            matched = devices.FirstOrDefault(d =>
                          !string.IsNullOrEmpty(target.DevicePath) &&
                          string.Equals(d.DevicePath, target.DevicePath, StringComparison.OrdinalIgnoreCase))
                      ?? devices.FirstOrDefault(d =>
                          string.Equals(d.Name, target.Name, StringComparison.OrdinalIgnoreCase))
                      ?? (target.Index >= 0 && target.Index < devices.Length ? devices[target.Index] : null);

            if (matched == null)
            {
                Log(LogLevel.Error, "TUNER",
                    $"Dispositivo \"{target.Name}\" não encontrado ao montar grafo (pode ter sido desconectado).",
                    unchecked((int)0x80040216));
                return false;
            }

            int hr = _graphBuilder!.AddSourceFilterForMoniker(matched.Mon, null, matched.Name, out _tunerFilter);
            if (hr < 0 || _tunerFilter == null)
            {
                Log(LogLevel.Error, "TUNER", $"AddSourceFilterForMoniker(\"{matched.Name}\") falhou.", hr);
                return false;
            }

            Log(LogLevel.Success, "TUNER", $"Filtro BDA Tuner adicionado: \"{matched.Name}\".", hr);
            return true;
        }
        finally
        {
            foreach (var d in devices)
            {
                d.Dispose();
            }
        }
    }

    private void LogTunerCapabilities(IBaseFilter tunerFilter)
    {
        if (tunerFilter is not ITunerCap tunerCap)
        {
            Log(LogLevel.Info, "TUNERCAP", "Tuner não expõe ITunerCap (comum em drivers BDA legados).");
            return;
        }

        Guid[] networkTypes = new Guid[16];
        int hr = tunerCap.get_SupportedNetworkTypes(networkTypes.Length, out int count, networkTypes);
        if (hr < 0)
        {
            Log(LogLevel.Warning, "TUNERCAP", "ITunerCap.get_SupportedNetworkTypes() retornou erro.", hr);
            return;
        }

        if (count == 0)
        {
            Log(LogLevel.Info, "TUNERCAP", "ITunerCap retornou 0 NetworkTypes declarados.", hr);
            return;
        }

        var names = new List<string>(count);
        for (int i = 0; i < Math.Min(count, networkTypes.Length); i++)
        {
            names.Add(BdaGuids.DescribeNetworkType(networkTypes[i]));
        }

        Log(LogLevel.Info, "TUNERCAP", $"NetworkTypes reportados pelo driver: {string.Join(", ", names)}", hr);
    }

    private IBaseFilter ConnectCaptureFilterOrFallback(BdaDeviceInfo tunerDevice)
    {
        DsDevice[] receivers = DsDevice.GetDevicesOfCat(FilterCategory.BDAReceiverComponentsCategory);
        Log(LogLevel.Info, "CAPTURE",
            $"Encontrados {receivers.Length} dispositivo(s) em KSCATEGORY_BDA_RECEIVER_COMPONENT.");

        string? usbVidPid = ExtractUsbVidPid(tunerDevice.DevicePath);

        var ordered = receivers
            .Select(r => new
            {
                Device = r,
                Score = ScoreReceiverMatch(tunerDevice, r, usbVidPid)
            })
            .OrderByDescending(x => x.Score)
            .ToList();

        try
        {
            foreach (var candidate in ordered)
            {
                DsDevice rec = candidate.Device;
                int addHr = _graphBuilder!.AddSourceFilterForMoniker(rec.Mon, null, rec.Name, out IBaseFilter recFilter);
                if (addHr < 0 || recFilter == null)
                {
                    Log(LogLevel.Warning, "CAPTURE", $"Não foi possível adicionar Receiver \"{rec.Name}\".", addHr);
                    continue;
                }

                if (TryConnectFilters(_tunerFilter!, recFilter, $"Tuner -> Capture(\"{rec.Name}\")", out int connHr))
                {
                    _captureFilter = recFilter;
                    Log(LogLevel.Success, "CAPTURE", $"Filtro de captura conectado: \"{rec.Name}\".", connHr);
                    return _captureFilter;
                }

                Log(LogLevel.Debug, "CAPTURE", $"Receiver \"{rec.Name}\" não conectou ao Tuner — removendo do grafo.", connHr);
                _graphBuilder.RemoveFilter(recFilter);
                SafeRelease(recFilter);
            }
        }
        finally
        {
            foreach (var r in receivers)
            {
                r.Dispose();
            }
        }

        Log(LogLevel.Info, "CAPTURE",
            "Nenhum BDA Receiver Component separado conectado; utilizando pino de saída do próprio Tuner (arquitetura single-filter).");
        return _tunerFilter!;
    }

    private string ConnectMinimalSink(IBaseFilter captureEndpoint, bool preferSampleGrabberTap)
    {
        HasRawSampleTapActive = false;

        if (preferSampleGrabberTap && TryConnectSampleGrabberToNull(captureEndpoint, out string sgName))
        {
            return sgName;
        }

        // Strategy 1: Capture -> Null Renderer directly (lightest possible graph)
        try
        {
            var nullRenderer = (IBaseFilter)new NullRenderer();
            int addHr = _graphBuilder!.AddFilter(nullRenderer, "Null Renderer");
            if (addHr >= 0)
            {
                if (TryConnectFilters(captureEndpoint, nullRenderer, "Capture -> NullRenderer", out int connHr))
                {
                    _sinkFilter = nullRenderer;
                    Log(LogLevel.Success, "SINK", "Null Renderer conectado diretamente ao filtro de captura (zero decodificação).", connHr);
                    return "Null Renderer";
                }

                Log(LogLevel.Warning, "SINK",
                    "Conexão direta Capture -> Null Renderer recusada; tentando Sample Grabber (descartando amostras) -> Null Renderer.",
                    connHr);
                _graphBuilder.RemoveFilter(nullRenderer);
            }
            SafeRelease(nullRenderer);
        }
        catch (Exception ex)
        {
            Log(LogLevel.Warning, "SINK", $"Null Renderer direto indisponível: {ex.Message}", ex.HResult);
        }

        // Strategy 2: Capture -> Sample Grabber (BufferSamples=false, OneShot=false) -> Null Renderer
        if (!preferSampleGrabberTap && TryConnectSampleGrabberToNull(captureEndpoint, out string sgFallbackName))
        {
            return sgFallbackName;
        }

        // Strategy 3: Capture -> MPEG-2 Demultiplexer (no mapped PIDs, no video/audio decoders)
        try
        {
            var demux = (IBaseFilter)new MPEG2Demultiplexer();
            int addHr = _graphBuilder!.AddFilter(demux, "MPEG-2 Demultiplexer (Passive Sink)");
            if (addHr >= 0 && TryConnectFilters(captureEndpoint, demux, "Capture -> MPEG2Demux(Passive)", out int connHr))
            {
                _sinkFilter = demux;
                Log(LogLevel.Success, "SINK",
                    "MPEG-2 Demultiplexer conectado como sink passivo (sem PIDs/decodificadores de vídeo ou áudio).",
                    connHr);
                return "MPEG-2 Demux (Passivo)";
            }

            _graphBuilder.RemoveFilter(demux);
            SafeRelease(demux);
        }
        catch (Exception ex)
        {
            Log(LogLevel.Error, "SINK", $"Fallback MPEG-2 Demultiplexer falhou: {ex.Message}", ex.HResult);
        }

        return string.Empty;
    }

    private bool TryConnectSampleGrabberToNull(IBaseFilter captureEndpoint, out string sinkLabel)
    {
        sinkLabel = string.Empty;
        try
        {
            var grabberObj = new SampleGrabber();
            var grabberFilter = (IBaseFilter)grabberObj;
            var sampleGrabber = (ISampleGrabber)grabberObj;
            sampleGrabber.SetBufferSamples(false);
            sampleGrabber.SetOneShot(false);
            int cbHr = sampleGrabber.SetCallback(RawSampleTap, 1); // 1 = BufferCB

            var nullRenderer = (IBaseFilter)new NullRenderer();

            int addGrabHr = _graphBuilder!.AddFilter(grabberFilter, "Sample Grabber (Raw Tap)");
            int addNullHr = _graphBuilder.AddFilter(nullRenderer, "Null Renderer");

            if (addGrabHr >= 0 && addNullHr >= 0 &&
                TryConnectFilters(captureEndpoint, grabberFilter, "Capture -> SampleGrabber", out _) &&
                TryConnectFilters(grabberFilter, nullRenderer, "SampleGrabber -> NullRenderer", out int hr2))
            {
                _intermediateSinkFilter = grabberFilter;
                _sinkFilter = nullRenderer;
                HasRawSampleTapActive = cbHr >= 0;
                Log(LogLevel.Success, "SINK",
                    $"Sample Grabber (tap bruto BufferCB HR=0x{cbHr:X8}) + Null Renderer conectados.", hr2);
                sinkLabel = "Sample Grabber → Null Renderer";
                return true;
            }

            sampleGrabber.SetCallback(null, 1);
            _graphBuilder.RemoveFilter(nullRenderer);
            _graphBuilder.RemoveFilter(grabberFilter);
            SafeRelease(nullRenderer);
            SafeRelease(grabberFilter);
        }
        catch (Exception ex)
        {
            Log(LogLevel.Warning, "SINK", $"Sample Grabber falhou: {ex.Message}", ex.HResult);
        }

        return false;
    }

    private void DiscoverControlNodes()
    {
        ReleaseControlNodes();

        InspectFilterTopology(_tunerFilter, "Tuner");
        if (_captureFilter != null)
            InspectFilterTopology(_captureFilter, "Capture");

        if (_signalStatsNodes.Count == 0)
        {
            Log(LogLevel.Warning, "STATS",
                "Nenhum nó IBDA_SignalStatistics encontrado via IBDA_Topology. Usando fallback ITuner.get_SignalStrength.");
        }
        else
        {
            string nodeList = string.Join(", ", _signalStatsNodes.Select(n => $"{n.FilterLabel} Nó #{n.NodeId}"));
            Log(LogLevel.Success, "STATS",
                $"IBDA_SignalStatistics pronta em {_signalStatsNodes.Count} nó(s): [{nodeList}].", 0);
        }

        if (_frequencyFilterNodes.Count > 0)
        {
            string ffList = string.Join(", ", _frequencyFilterNodes.Select(n => $"{n.FilterLabel} Nó #{n.NodeId}"));
            Log(LogLevel.Success, "FREQCTL",
                $"IBDA_FrequencyFilter disponível para sintonia direta em hardware: [{ffList}].", 0);
        }
    }

    private void InspectFilterTopology(IBaseFilter? filter, string filterLabel)
    {
        if (filter == null) return;

        // Direct QI fallback check on filter itself
        if (filter is IBDA_SignalStatistics directStats)
        {
            _signalStatsNodes.Add(new SignalStatsNodeEntry
            {
                FilterLabel = filterLabel,
                NodeId = -1,
                Stats = directStats,
                IsFilterItself = true
            });
            Log(LogLevel.Success, "STATS", $"IBDA_SignalStatistics obtida diretamente no filtro {filterLabel}.", 0);
        }

        if (filter is not IBDA_Topology topology)
        {
            Log(LogLevel.Info, "TOPOLOGY", $"Filtro {filterLabel} não expõe IBDA_Topology.");
            return;
        }

        int[] nodeTypes = new int[32];
        int hrNodes = topology.GetNodeTypes(out int nodeCount, nodeTypes.Length, nodeTypes);
        if (hrNodes < 0)
        {
            Log(LogLevel.Warning, "TOPOLOGY", $"{filterLabel}.IBDA_Topology.GetNodeTypes() falhou.", hrNodes);
            return;
        }

        Log(LogLevel.Info, "TOPOLOGY",
            $"{filterLabel}.IBDA_Topology: {nodeCount} nó(s) detectado(s) [{string.Join(", ", nodeTypes.Take(nodeCount))}].",
            hrNodes);

        // Build candidate pin pairs for GetControlNode
        var pinPairs = new List<(int InPin, int OutPin)> { (0, 1), (0, 0) };
        var connections = new BDATemplateConnection[32];
        int hrConn = topology.GetTemplateConnections(out int connCount, connections.Length, connections);
        if (hrConn >= 0 && connCount > 0)
        {
            for (int c = 0; c < Math.Min(connCount, connections.Length); c++)
            {
                var tc = connections[c];
                if (tc.FromNodeType == -1 || tc.ToNodeType == -1)
                {
                    int inPin = tc.FromNodeType == -1 ? tc.FromNodePinType : 0;
                    int outPin = tc.ToNodeType == -1 ? tc.ToNodePinType : 1;
                    if (!pinPairs.Contains((inPin, outPin)))
                        pinPairs.Add((inPin, outPin));
                }
            }
        }

        for (int i = 0; i < Math.Min(nodeCount, nodeTypes.Length); i++)
        {
            int nodeType = nodeTypes[i];
            Guid[] ifaceGuids = new Guid[64];
            int hrIf = topology.GetNodeInterfaces(nodeType, out int ifaceCount, ifaceGuids.Length, ifaceGuids);

            var declared = hrIf >= 0
                ? ifaceGuids.Take(Math.Min(ifaceCount, ifaceGuids.Length)).ToHashSet()
                : [];

            bool hasStats = declared.Contains(BdaGuids.IidBdaSignalStatistics);
            bool hasFreq = declared.Contains(BdaGuids.IidBdaFrequencyFilter);
            bool hasAutoDemod = declared.Contains(BdaGuids.IidBdaAutoDemodulate);

            Log(LogLevel.Debug, "TOPOLOGY",
                $"{filterLabel} Nó #{nodeType}: {ifaceCount} iface(s) | SignalStats={(hasStats ? "SIM" : "não")}, FreqFilter={(hasFreq ? "SIM" : "não")}, AutoDemod={(hasAutoDemod ? "SIM" : "não")}.",
                hrIf);

            // Probe GetControlNode for every node so we capture SignalStatistics, FrequencyFilter, and AutoDemodulate
            // even on legacy drivers that omit interfaces from GetNodeInterfaces
            AcquireInterfacesFromNode(topology, filterLabel, nodeType, pinPairs, logStatsFailure: hasStats);
        }
    }

    private void AcquireInterfacesFromNode(
        IBDA_Topology topology,
        string filterLabel,
        int nodeType,
        List<(int InPin, int OutPin)> pinPairs,
        bool logStatsFailure)
    {
        int lastCtrlHr = unchecked((int)0x80004005);

        foreach (var (inPin, outPin) in pinPairs)
        {
            int hrCtrl = topology.GetControlNode(inPin, outPin, nodeType, out object? controlNode);
            lastCtrlHr = hrCtrl;

            if (hrCtrl < 0 || controlNode == null)
                continue;

            bool retained = false;

            if (controlNode is IBDA_SignalStatistics stats)
            {
                _signalStatsNodes.Add(new SignalStatsNodeEntry
                {
                    FilterLabel = filterLabel,
                    NodeId = nodeType,
                    Stats = stats,
                    IsFilterItself = false
                });
                Log(LogLevel.Success, "STATS",
                    $"IBDA_SignalStatistics obtida em {filterLabel} Nó #{nodeType} (pinos {inPin}→{outPin}).",
                    hrCtrl);
                retained = true;
            }

            if (controlNode is IBDA_FrequencyFilter freqFilter)
            {
                _frequencyFilterNodes.Add(new ControlNodeEntry<IBDA_FrequencyFilter>
                {
                    FilterLabel = filterLabel,
                    NodeId = nodeType,
                    Interface = freqFilter,
                    IsFilterItself = false
                });
                Log(LogLevel.Debug, "FREQCTL",
                    $"IBDA_FrequencyFilter obtida em {filterLabel} Nó #{nodeType} (pinos {inPin}→{outPin}).",
                    hrCtrl);
                retained = true;
            }

            if (controlNode is IBDA_AutoDemodulate autoDemod)
            {
                _autoDemodNodes.Add(new ControlNodeEntry<IBDA_AutoDemodulate>
                {
                    FilterLabel = filterLabel,
                    NodeId = nodeType,
                    Interface = autoDemod,
                    IsFilterItself = false
                });
                retained = true;
            }

            if (!retained)
                SafeRelease(controlNode);

            return;
        }

        if (logStatsFailure)
        {
            Log(LogLevel.Warning, "STATS",
                $"Nó #{nodeType} de {filterLabel} anuncia IBDA_SignalStatistics, mas GetControlNode falhou.",
                lastCtrlHr);
        }
    }

    private int SubmitNetworkProviderTuneRequest(int frequencyKHz, bool verbose)
    {
        if (_tuner == null || _tuningSpace == null)
            return unchecked((int)0x80040227);

        ITuneRequest? baseRequest = null;
        IDVBTLocator? locator = null;

        try
        {
            int hrCreate = _tuningSpace.CreateTuneRequest(out baseRequest);
            if (hrCreate < 0 || baseRequest == null)
            {
                Log(LogLevel.Warning, "TUNE", $"CreateTuneRequest() falhou para {frequencyKHz} kHz.", hrCreate);
                return hrCreate;
            }

            if (baseRequest is IDVBTuneRequest dvbReq)
            {
                dvbReq.put_ONID(-1);
                dvbReq.put_TSID(-1);
                dvbReq.put_SID(-1);
            }

            locator = CreateTerrestrialLocator(frequencyKHz, verbose: false);
            int hrLoc = baseRequest.put_Locator(locator);
            if (hrLoc < 0)
            {
                Log(LogLevel.Warning, "TUNE", $"put_Locator({frequencyKHz} kHz, BW=6 MHz) falhou.", hrLoc);
                return hrLoc;
            }

            int hrTune = _tuner.put_TuneRequest(baseRequest);
            if (hrTune < 0)
            {
                Log(LogLevel.Warning, "TUNE",
                    $"ITuner.put_TuneRequest({frequencyKHz} kHz, 6 MHz) retornou erro (aplicando sintonia direta via IBDA_FrequencyFilter).",
                    hrTune);
            }
            else if (verbose)
            {
                var ch = UhfChannel.FindByFrequency(frequencyKHz);
                string chLabel = ch != null ? $" (CH {ch.Number})" : "";
                Log(LogLevel.Success, "TUNE", $"ITuner.put_TuneRequest({frequencyKHz} kHz{chLabel}, BW=6 MHz) aceito.", hrTune);
            }

            return hrTune;
        }
        catch (Exception ex)
        {
            Log(LogLevel.Warning, "TUNE", $"Exceção em put_TuneRequest({frequencyKHz} kHz): {ex.Message}", ex.HResult);
            return ex.HResult;
        }
        finally
        {
            SafeRelease(locator);
            SafeRelease(baseRequest);
        }
    }

    private int ApplyDirectHardwareFrequency(int frequencyKHz, bool verbose)
    {
        if (_frequencyFilterNodes.Count == 0)
            return unchecked((int)0x80004002);

        IBDA_DeviceControl? tunerCtrl = _tunerFilter as IBDA_DeviceControl;
        IBDA_DeviceControl? captureCtrl = _captureFilter as IBDA_DeviceControl;

        try
        {
            int hrStart = tunerCtrl?.StartChanges() ?? 0;
            _ = captureCtrl?.StartChanges();

            int lastFreqHr = unchecked((int)0x80004005);
            int lastBwHr = 0;

            foreach (var ff in _frequencyFilterNodes)
            {
                // Standard BDA multiplier = 1000 (kHz units). Ignore E_NOTIMPL on drivers with fixed kHz multiplier.
                _ = ff.Interface.put_FrequencyMultiplier(1000);
                lastFreqHr = ff.Interface.put_Frequency(frequencyKHz);
                lastBwHr = ff.Interface.put_Bandwidth(UhfChannel.BandwidthMHz);
            }

            foreach (var ad in _autoDemodNodes)
            {
                _ = ad.Interface.put_AutoDemodulate();
            }

            int hrCheck = tunerCtrl?.CheckChanges() ?? 0;
            int hrCommit = tunerCtrl?.CommitChanges() ?? lastFreqHr;
            _ = captureCtrl?.CommitChanges();

            const int hrSetNotFound = unchecked((int)0x80070492);
            const int hrNotImpl = unchecked((int)0x80004001);
            if (lastFreqHr == hrSetNotFound || hrCommit == hrSetNotFound ||
                lastFreqHr == hrNotImpl || hrCommit == hrNotImpl)
            {
                _directFrequencyFilterUnsupported = true;
                Log(LogLevel.Info, "FREQCTL",
                    "Driver não suporta commit direto em IBDA_FrequencyFilter; mantendo apenas ITuner.put_TuneRequest para evitar avisos repetidos.",
                    lastFreqHr < 0 ? lastFreqHr : hrCommit);
                return lastFreqHr < 0 ? lastFreqHr : hrCommit;
            }

            if (verbose)
            {
                var ch = UhfChannel.FindByFrequency(frequencyKHz);
                string chLabel = ch != null ? $" (CH {ch.Number:D2})" : "";
                Log(hrCommit >= 0 && lastFreqHr >= 0 ? LogLevel.Success : LogLevel.Warning,
                    "FREQCTL",
                    $"Hardware commit {frequencyKHz} kHz{chLabel} BW=6MHz | Start=0x{hrStart:X8}, Freq=0x{lastFreqHr:X8}, BW=0x{lastBwHr:X8}, Check=0x{hrCheck:X8}, Commit=0x{hrCommit:X8}",
                    hrCommit);
            }
            else if (hrCommit < 0 || lastFreqHr < 0)
            {
                Log(LogLevel.Warning, "FREQCTL",
                    $"Hardware commit falhou em {frequencyKHz} kHz (Freq=0x{lastFreqHr:X8}, Commit=0x{hrCommit:X8}).",
                    hrCommit < 0 ? hrCommit : lastFreqHr);
            }

            return hrCommit >= 0 ? lastFreqHr : hrCommit;
        }
        catch (Exception ex)
        {
            Log(LogLevel.Warning, "FREQCTL", $"Exceção em IBDA_FrequencyFilter({frequencyKHz} kHz): {ex.Message}", ex.HResult);
            return ex.HResult;
        }
    }

    private IDVBTLocator CreateTerrestrialLocator(int carrierFrequencyKHz, bool verbose)
    {
        var locator = (IDVBTLocator)new DVBTLocator();

        int hrFreq = locator.put_CarrierFrequency(carrierFrequencyKHz);
        int hrBw = locator.put_Bandwidth(UhfChannel.BandwidthMHz);
        locator.put_Modulation(ModulationType.ModNotSet);
        locator.put_InnerFEC(FECMethod.MethodNotSet);
        locator.put_InnerFECRate(BinaryConvolutionCodeRate.RateNotSet);
        locator.put_OuterFEC(FECMethod.MethodNotSet);
        locator.put_OuterFECRate(BinaryConvolutionCodeRate.RateNotSet);
        locator.put_Guard(GuardInterval.GuardNotSet);
        locator.put_Mode(TransmissionMode.ModeNotSet);
        locator.put_HAlpha(HierarchyAlpha.HAlphaNotSet);
        locator.put_OtherFrequencyInUse(false);

        if (verbose)
        {
            CheckLogHr("LOCATOR", $"put_CarrierFrequency({carrierFrequencyKHz})", hrFreq);
            CheckLogHr("LOCATOR", $"put_Bandwidth({UhfChannel.BandwidthMHz} MHz)", hrBw);
        }

        return locator;
    }

    private bool TryConnectFilters(IBaseFilter upstream, IBaseFilter downstream, string label, out int lastHr)
    {
        lastHr = unchecked((int)0x80040217); // VFW_E_CANNOT_CONNECT
        var outPins = GetUnconnectedPins(upstream, PinDirection.Output);
        var inPins = GetUnconnectedPins(downstream, PinDirection.Input);

        try
        {
            if (outPins.Count == 0 || inPins.Count == 0)
            {
                Log(LogLevel.Warning, "CONNECT",
                    $"{label}: pinos livres insuficientes (Out={outPins.Count}, In={inPins.Count}).",
                    lastHr);
                return false;
            }

            foreach (var outPin in outPins)
            {
                foreach (var inPin in inPins)
                {
                    int hr = _graphBuilder!.Connect(outPin, inPin);
                    lastHr = hr;
                    if (hr >= 0)
                    {
                        Log(LogLevel.Success, "CONNECT", $"{label}: conexão estabelecida.", hr);
                        return true;
                    }

                    Log(LogLevel.Debug, "CONNECT", $"{label}: tentativa falhou.", hr);
                }
            }

            return false;
        }
        finally
        {
            foreach (var p in outPins) SafeRelease(p);
            foreach (var p in inPins) SafeRelease(p);
        }
    }

    private static List<IPin> GetUnconnectedPins(IBaseFilter filter, PinDirection direction)
    {
        var list = new List<IPin>();
        if (filter.EnumPins(out IEnumPins? enumPins) < 0 || enumPins == null)
            return list;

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
                        int hrConn = pin.ConnectedTo(out IPin? connected);
                        if (connected != null)
                        {
                            SafeRelease(connected);
                        }
                        else if (hrConn != 0)
                        {
                            keep = true;
                            list.Add(pin);
                        }
                    }
                }
                finally
                {
                    if (!keep) SafeRelease(pin);
                }
            }
        }
        finally
        {
            SafeRelease(enumPins);
        }

        return list;
    }

    private static string? ExtractUsbVidPid(string devicePath)
    {
        if (string.IsNullOrEmpty(devicePath)) return null;
        var match = Regex.Match(devicePath, @"vid_[0-9a-f]{4}&pid_[0-9a-f]{4}", RegexOptions.IgnoreCase);
        return match.Success ? match.Value : null;
    }

    private static int ScoreReceiverMatch(BdaDeviceInfo tuner, DsDevice receiver, string? usbVidPid)
    {
        int score = 0;
        if (!string.IsNullOrEmpty(usbVidPid) &&
            !string.IsNullOrEmpty(receiver.DevicePath) &&
            receiver.DevicePath.Contains(usbVidPid, StringComparison.OrdinalIgnoreCase))
        {
            score += 100;
        }

        if (!string.IsNullOrEmpty(receiver.Name))
        {
            if (receiver.Name.Contains("ZT-UB10", StringComparison.OrdinalIgnoreCase))
                score += 80;

            string firstToken = tuner.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
            if (firstToken.Length >= 3 && receiver.Name.Contains(firstToken, StringComparison.OrdinalIgnoreCase))
                score += 30;
        }

        return score;
    }

    private void ResetPollingErrorTracking()
    {
        _lastStrengthErrHr = null;
        _lastQualityErrHr = null;
        _lastPresentErrHr = null;
        _lastLockedErrHr = null;
    }

    private void LogPollingErrorOnce(ref int? lastLoggedHr, int hr, string methodName)
    {
        if (hr >= 0)
        {
            lastLoggedHr = null;
            return;
        }

        if (lastLoggedHr != hr)
        {
            lastLoggedHr = hr;
            Log(LogLevel.Warning, "POLL", $"IBDA_SignalStatistics.{methodName}() retornou erro.", hr);
        }
    }

    private void CheckLogHr(string stage, string step, int hr)
    {
        Log(hr >= 0 ? LogLevel.Debug : LogLevel.Warning, stage, step, hr);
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

    private static void SafeRelease<T>(ref T? comObject) where T : class
    {
        if (comObject != null)
        {
            SafeRelease(comObject);
            comObject = null;
        }
    }

    private static void SafeRelease(object? comObject)
    {
        if (comObject != null && Marshal.IsComObject(comObject))
        {
            try
            {
                Marshal.ReleaseComObject(comObject);
            }
            catch
            {
                // Ignore teardown release errors
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Teardown();
    }
}
