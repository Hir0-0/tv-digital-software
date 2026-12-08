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
    private IFilterGraph2? _graphBuilder;
    private IMediaControl? _mediaControl;
    private IBaseFilter? _networkProviderFilter;
    private ITuner? _tuner;
    private IDVBTuningSpace2? _tuningSpace;
    private IBaseFilter? _tunerFilter;
    private IBaseFilter? _captureFilter;
    private IBaseFilter? _intermediateSinkFilter; // SampleGrabber if used
    private IBaseFilter? _sinkFilter;             // NullRenderer or MPEG2Demux fallback
    private readonly List<IBDA_SignalStatistics> _signalStatsNodes = [];

    private bool _disposed;
    private int? _lastStrengthErrHr;
    private int? _lastQualityErrHr;
    private int? _lastPresentErrHr;
    private int? _lastLockedErrHr;

    public bool IsRunning { get; private set; }
    public int CurrentFrequencyKHz { get; private set; }
    public BdaDeviceInfo? ActiveDevice { get; private set; }
    public NetworkProviderMode ActiveMode { get; private set; }
    public string ActiveTopologySummary { get; private set; } = "Desconectado";
    public bool HasSignalStatisticsInterface => _signalStatsNodes.Count > 0;

    public event Action<DiagnosticLogEntry>? LogEmitted;

    public bool BuildAndStart(BdaDeviceInfo device, NetworkProviderMode mode, int initialFrequencyKHz)
    {
        Teardown();
        ResetPollingErrorTracking();

        ActiveDevice = device;
        ActiveMode = mode;
        CurrentFrequencyKHz = initialFrequencyKHz;

        Log(LogLevel.Info, "GRAPH", $"=== Iniciando montagem do grafo BDA mínimo ===");
        Log(LogLevel.Info, "GRAPH", $"Tuner alvo: \"{device.Name}\" | Modo: {mode} | Freq inicial: {initialFrequencyKHz} kHz (BW=6 MHz)");

        try
        {
            // 1. Create FilterGraph
            _graphBuilder = (IFilterGraph2)new FilterGraph();
            _mediaControl = (IMediaControl)_graphBuilder;
            Log(LogLevel.Success, "GRAPH", "FilterGraph criado (IFilterGraph2 + IMediaControl).", 0);

            // 2. Create Tuning Space + Network Provider
            if (!CreateTuningSpaceAndNetworkProvider(mode, initialFrequencyKHz))
            {
                Teardown();
                return false;
            }

            // 3. Submit initial Tune Request before connecting Generic Network Provider
            int initTuneHr = SubmitTuneRequestInternal(initialFrequencyKHz, verbose: true);
            if (initTuneHr < 0)
            {
                Log(LogLevel.Warning, "TUNE",
                    "put_TuneRequest inicial retornou erro antes de conectar o tuner (alguns drivers exigem grafo conectado primeiro; continuando montagem).",
                    initTuneHr);
            }

            // 4. Add selected BDA Network Tuner Filter
            if (!AddSelectedTunerFilter(device))
            {
                Teardown();
                return false;
            }

            // 5. Inspect ITunerCap (diagnostic gold for ZT-UB10 ISDB-T vs DVB-T verification)
            LogTunerCapabilities(_tunerFilter!);

            // 6. Connect Network Provider -> Tuner Filter
            if (!TryConnectFilters(_networkProviderFilter!, _tunerFilter!, "NetworkProvider -> Tuner", out int npConnHr))
            {
                Log(LogLevel.Error, "CONNECT",
                    "Falha ao conectar Network Provider ao Tuner. Tente alternar o modo entre ISDB-T (6 MHz) e DVB-T Genérico (6 MHz).",
                    npConnHr);
                Teardown();
                return false;
            }

            // 7. Find & Connect BDA Receiver / Capture Filter (or detect single-filter integrated tuner)
            IBaseFilter captureEndpoint = ConnectCaptureFilterOrFallback(device);

            // 8. Connect Capture Endpoint -> Minimal Sink (Null Renderer / Sample Grabber discarding data)
            string sinkName = ConnectMinimalSink(captureEndpoint);
            if (string.IsNullOrEmpty(sinkName))
            {
                Log(LogLevel.Error, "SINK", "Não foi possível conectar o filtro de captura a nenhum sink mínimo.");
                Teardown();
                return false;
            }

            // 9. Discover IBDA_SignalStatistics via IBDA_Topology
            DiscoverSignalStatistics();

            // 10. Start Graph (IMediaControl.Run)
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

            // 11. Re-apply initial frequency now that graph is Running
            int postRunTuneHr = SubmitTuneRequestInternal(initialFrequencyKHz, verbose: true);
            if (postRunTuneHr < 0)
            {
                Log(LogLevel.Warning, "TUNE",
                    "Driver recusou ou retornou erro no put_TuneRequest pós-Run (verifique HRESULT acima).",
                    postRunTuneHr);
            }

            // Some drivers only expose IBDA_SignalStatistics control nodes after Run()
            if (_signalStatsNodes.Count == 0)
            {
                Log(LogLevel.Info, "STATS", "Reverificando IBDA_Topology após IMediaControl.Run()...");
                DiscoverSignalStatistics();
            }

            string capLabel = _captureFilter != null ? "Capture" : "Tuner(Integrado)";
            string npLabel = mode == NetworkProviderMode.IsdbT6MHz ? "MS NetworkProvider (ISDB-T)" : "DVBT NetworkProvider";
            ActiveTopologySummary = $"{npLabel} → {device.Name} → {capLabel} → {sinkName}";
            IsRunning = true;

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

    public int TuneToFrequency(int frequencyKHz, bool verbose = true)
    {
        CurrentFrequencyKHz = frequencyKHz;
        if (!IsRunning || _tuner == null || _tuningSpace == null)
        {
            const int wrongState = unchecked((int)0x80040227);
            Log(LogLevel.Warning, "TUNE", "Grafo BDA não está ativo — impossível sintonizar.", wrongState);
            return wrongState;
        }

        return SubmitTuneRequestInternal(frequencyKHz, verbose);
    }

    public SignalTelemetry ReadTelemetry()
    {
        int rawStrength = 0;
        int quality = 0;
        bool present = false;
        bool locked = false;

        int hrStrength = unchecked((int)0x80004002);
        int hrQuality = unchecked((int)0x80004002);
        int hrPresent = unchecked((int)0x80004002);
        int hrLocked = unchecked((int)0x80004002);

        if (_signalStatsNodes.Count > 0)
        {
            // Query across discovered IBDA_SignalStatistics nodes (some tuners split Strength on RF node & Quality/Lock on Demod node)
            foreach (var stats in _signalStatsNodes)
            {
                if (hrStrength < 0)
                {
                    int hr = stats.get_SignalStrength(out int s);
                    if (hr >= 0) { hrStrength = hr; rawStrength = s; }
                    else { hrStrength = hr; }
                }

                if (hrQuality < 0)
                {
                    int hr = stats.get_SignalQuality(out int q);
                    if (hr >= 0) { hrQuality = hr; quality = q; }
                    else { hrQuality = hr; }
                }

                if (hrPresent < 0)
                {
                    int hr = stats.get_SignalPresent(out bool p);
                    if (hr >= 0) { hrPresent = hr; present = p; }
                    else { hrPresent = hr; }
                }

                if (hrLocked < 0)
                {
                    int hr = stats.get_SignalLocked(out bool l);
                    if (hr >= 0) { hrLocked = hr; locked = l; }
                    else { hrLocked = hr; }
                }
            }
        }

        // Secondary fallback for SignalStrength via ITuner.get_SignalStrength if IBDA_SignalStatistics failed
        if (hrStrength < 0 && _tuner != null)
        {
            int fallbackHr = _tuner.get_SignalStrength(out int tunerStrength);
            if (fallbackHr >= 0)
            {
                hrStrength = fallbackHr;
                rawStrength = tunerStrength;
            }
        }

        LogPollingErrorOnce(ref _lastStrengthErrHr, hrStrength, "get_SignalStrength");
        LogPollingErrorOnce(ref _lastQualityErrHr, hrQuality, "get_SignalQuality");
        LogPollingErrorOnce(ref _lastPresentErrHr, hrPresent, "get_SignalPresent");
        LogPollingErrorOnce(ref _lastLockedErrHr, hrLocked, "get_SignalLocked");

        int clampedQuality = Math.Clamp(quality, 0, 100);
        var matchedChannel = UhfChannel.FindByFrequency(CurrentFrequencyKHz);

        return new SignalTelemetry
        {
            Timestamp = DateTime.Now,
            FrequencyKHz = CurrentFrequencyKHz,
            ChannelNumber = matchedChannel?.Number,
            RawStrength = rawStrength,
            NormalizedStrengthPercent = SignalTelemetry.NormalizeStrength(rawStrength),
            QualityPercent = clampedQuality,
            SignalPresent = present,
            SignalLocked = locked,
            StrengthHResult = hrStrength,
            QualityHResult = hrQuality,
            PresentHResult = hrPresent,
            LockedHResult = hrLocked
        };
    }

    public void Teardown()
    {
        bool wasActive = IsRunning || _graphBuilder != null;
        IsRunning = false;
        ActiveTopologySummary = "Desconectado";

        try
        {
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

        foreach (var node in _signalStatsNodes)
        {
            if (!ReferenceEquals(node, _tunerFilter) && !ReferenceEquals(node, _captureFilter))
                SafeRelease(node);
        }
        _signalStatsNodes.Clear();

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

    private bool CreateTuningSpaceAndNetworkProvider(NetworkProviderMode mode, int initialFrequencyKHz)
    {
        // Create DVBTuningSpace (used by Windows for both DVB-T and ISDB-T)
        _tuningSpace = (IDVBTuningSpace2)new DVBTuningSpace();

        if (mode == NetworkProviderMode.IsdbT6MHz)
        {
            CheckLogHr("TUNINGSPACE", "put_UniqueName(ISDB-T)", _tuningSpace.put_UniqueName("BDA Signal Radar ISDB-T"));
            CheckLogHr("TUNINGSPACE", "put_FriendlyName(ISDB-T 6 MHz)", _tuningSpace.put_FriendlyName("ISDB-T (6 MHz)"));
            CheckLogHr("TUNINGSPACE", $"put__NetworkType(ISDB-T {BdaGuids.IsdbTNetworkType:B})",
                _tuningSpace.put__NetworkType(BdaGuids.IsdbTNetworkType));
            CheckLogHr("TUNINGSPACE", "put_SystemType(ISDBTerrestrial=3)",
                _tuningSpace.put_SystemType((DVBSystemType)BdaGuids.DvbSystemTypeIsdbTerrestrial));
            CheckLogHr("TUNINGSPACE", "put_NetworkID(-1)", _tuningSpace.put_NetworkID(-1));
        }
        else
        {
            CheckLogHr("TUNINGSPACE", "put_UniqueName(DVB-T)", _tuningSpace.put_UniqueName("BDA Signal Radar DVB-T"));
            CheckLogHr("TUNINGSPACE", "put_FriendlyName(DVB-T Genérico 6 MHz)", _tuningSpace.put_FriendlyName("DVB-T Genérico (6 MHz)"));
            CheckLogHr("TUNINGSPACE", $"put__NetworkType(DVB-T {BdaGuids.ClsidDvbTNetworkProvider:B})",
                _tuningSpace.put__NetworkType(BdaGuids.ClsidDvbTNetworkProvider));
            CheckLogHr("TUNINGSPACE", "put_SystemType(DVB_Terrestrial=1)",
                _tuningSpace.put_SystemType(DVBSystemType.Terrestrial));
            CheckLogHr("TUNINGSPACE", "put_NetworkID(-1)", _tuningSpace.put_NetworkID(-1));
        }

        // Attach default 6 MHz terrestrial locator
        var defaultLocator = CreateTerrestrialLocator(initialFrequencyKHz, verbose: true);
        try
        {
            int hrLoc = _tuningSpace.put_DefaultLocator(defaultLocator);
            CheckLogHr("TUNINGSPACE", "put_DefaultLocator(DVBTLocator, BW=6 MHz)", hrLoc);
        }
        finally
        {
            SafeRelease(defaultLocator);
        }

        // Instantiate appropriate Network Provider filter
        if (mode == NetworkProviderMode.IsdbT6MHz)
        {
            if (!InstantiateNetworkProvider(BdaGuids.ClsidNetworkProvider, "Microsoft Network Provider (Generic/ISDB-T)"))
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

        int tsHr = _tuner.put_TuningSpace(_tuningSpace);
        if (tsHr < 0)
        {
            Log(LogLevel.Error, "NETPROV", "ITuner.put_TuningSpace() recusado pelo Network Provider.", tsHr);
            return false;
        }

        Log(LogLevel.Success, "NETPROV", "ITuner.put_TuningSpace() aceito.", tsHr);
        return true;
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
            // Prefer exact DevicePath match, then Name match, then index match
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

        // Order receiver candidates: matching USB VID/PID first, then matching device name tokens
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

    private string ConnectMinimalSink(IBaseFilter captureEndpoint)
    {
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
        try
        {
            var grabberObj = new SampleGrabber();
            var grabberFilter = (IBaseFilter)grabberObj;
            var sampleGrabber = (ISampleGrabber)grabberObj;
            sampleGrabber.SetBufferSamples(false);
            sampleGrabber.SetOneShot(false);

            var nullRenderer = (IBaseFilter)new NullRenderer();

            int addGrabHr = _graphBuilder!.AddFilter(grabberFilter, "Sample Grabber (Discard)");
            int addNullHr = _graphBuilder.AddFilter(nullRenderer, "Null Renderer");

            if (addGrabHr >= 0 && addNullHr >= 0 &&
                TryConnectFilters(captureEndpoint, grabberFilter, "Capture -> SampleGrabber", out int hr1) &&
                TryConnectFilters(grabberFilter, nullRenderer, "SampleGrabber -> NullRenderer", out int hr2))
            {
                _intermediateSinkFilter = grabberFilter;
                _sinkFilter = nullRenderer;
                Log(LogLevel.Success, "SINK", "Sample Grabber (modo descarte) + Null Renderer conectados.", hr2);
                return "Sample Grabber → Null Renderer";
            }

            _graphBuilder.RemoveFilter(nullRenderer);
            _graphBuilder.RemoveFilter(grabberFilter);
            SafeRelease(nullRenderer);
            SafeRelease(grabberFilter);
        }
        catch (Exception ex)
        {
            Log(LogLevel.Warning, "SINK", $"Fallback Sample Grabber falhou: {ex.Message}", ex.HResult);
        }

        // Strategy 3: Capture -> MPEG-2 Demultiplexer (no mapped PIDs, no video/audio decoders)
        // Required by certain BDA drivers whose output pin strictly enforces an MPEG-2 TS Demux allocator.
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

    private void DiscoverSignalStatistics()
    {
        foreach (var existing in _signalStatsNodes)
        {
            if (!ReferenceEquals(existing, _tunerFilter) && !ReferenceEquals(existing, _captureFilter))
                SafeRelease(existing);
        }
        _signalStatsNodes.Clear();

        InspectFilterForSignalStatistics(_tunerFilter, "Tuner");
        if (_captureFilter != null)
            InspectFilterForSignalStatistics(_captureFilter, "Capture");

        if (_signalStatsNodes.Count == 0)
        {
            Log(LogLevel.Warning, "STATS",
                "Nenhum nó IBDA_SignalStatistics encontrado via IBDA_Topology. Tentando fallback via ITuner.get_SignalStrength durante polling.");
        }
        else
        {
            Log(LogLevel.Success, "STATS",
                $"IBDA_SignalStatistics pronta ({_signalStatsNodes.Count} nó(s) de controle ativo(s)).", 0);
        }
    }

    private void InspectFilterForSignalStatistics(IBaseFilter? filter, string filterLabel)
    {
        if (filter == null) return;

        // Direct QI fallback check
        if (filter is IBDA_SignalStatistics directStats)
        {
            _signalStatsNodes.Add(directStats);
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

        // Also inspect template connections to discover exact pin pairs if (0, 1) isn't valid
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

            bool advertisesStats = hrIf >= 0 && ifaceGuids.Take(Math.Min(ifaceCount, ifaceGuids.Length))
                .Any(g => g == BdaGuids.IidBdaSignalStatistics);

            Log(LogLevel.Debug, "TOPOLOGY",
                $"{filterLabel} Nó #{nodeType}: {ifaceCount} interface(s), IBDA_SignalStatistics={(advertisesStats ? "SIM" : "não")}.",
                hrIf);

            if (!advertisesStats)
                continue;

            TryAcquireSignalStatsFromNode(topology, filterLabel, nodeType, pinPairs, logFailure: true);
        }

        // Second-pass fallback: some legacy BDA drivers omit IBDA_SignalStatistics from GetNodeInterfaces
        // even though GetControlNode exposes it on the demodulator node.
        if (_signalStatsNodes.Count == 0 && nodeCount > 0)
        {
            Log(LogLevel.Debug, "TOPOLOGY",
                $"{filterLabel}: realizando varredura direta de GetControlNode em todos os {nodeCount} nó(s)...");
            for (int i = 0; i < Math.Min(nodeCount, nodeTypes.Length); i++)
            {
                TryAcquireSignalStatsFromNode(topology, filterLabel, nodeTypes[i], pinPairs, logFailure: false);
            }
        }
    }

    private void TryAcquireSignalStatsFromNode(
        IBDA_Topology topology,
        string filterLabel,
        int nodeType,
        List<(int InPin, int OutPin)> pinPairs,
        bool logFailure)
    {
        int lastCtrlHr = unchecked((int)0x80004005);

        foreach (var (inPin, outPin) in pinPairs)
        {
            int hrCtrl = topology.GetControlNode(inPin, outPin, nodeType, out object? controlNode);
            lastCtrlHr = hrCtrl;

            if (hrCtrl >= 0 && controlNode != null)
            {
                if (controlNode is IBDA_SignalStatistics stats)
                {
                    _signalStatsNodes.Add(stats);
                    Log(LogLevel.Success, "STATS",
                        $"IBDA_SignalStatistics obtida em {filterLabel} Nó #{nodeType} (pinos {inPin}→{outPin}).",
                        hrCtrl);
                    return;
                }

                SafeRelease(controlNode);
            }
        }

        if (logFailure)
        {
            Log(LogLevel.Warning, "STATS",
                $"Nó #{nodeType} de {filterLabel} anuncia IBDA_SignalStatistics, mas GetControlNode falhou.",
                lastCtrlHr);
        }
    }

    private int SubmitTuneRequestInternal(int frequencyKHz, bool verbose)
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
                Log(LogLevel.Error, "TUNE", $"CreateTuneRequest() falhou para {frequencyKHz} kHz.", hrCreate);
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
                Log(LogLevel.Error, "TUNE", $"put_Locator({frequencyKHz} kHz, BW=6 MHz) falhou.", hrLoc);
                return hrLoc;
            }

            int hrTune = _tuner.put_TuneRequest(baseRequest);
            if (hrTune < 0)
            {
                Log(LogLevel.Error, "TUNE", $"ITuner.put_TuneRequest({frequencyKHz} kHz, 6 MHz) recusado pelo driver.", hrTune);
            }
            else if (verbose)
            {
                var ch = UhfChannel.FindByFrequency(frequencyKHz);
                string chLabel = ch != null ? $" (CH {ch.Number})" : "";
                Log(LogLevel.Success, "TUNE", $"Sintonizado em {frequencyKHz} kHz{chLabel} [BW=6 MHz].", hrTune);
            }

            return hrTune;
        }
        catch (Exception ex)
        {
            Log(LogLevel.Error, "TUNE", $"Exceção ao sintonizar {frequencyKHz} kHz: {ex.Message}", ex.HResult);
            return ex.HResult;
        }
        finally
        {
            SafeRelease(locator);
            SafeRelease(baseRequest);
        }
    }

    private IDVBTLocator CreateTerrestrialLocator(int frequencyKHz, bool verbose)
    {
        var locator = (IDVBTLocator)new DVBTLocator();

        int hrFreq = locator.put_CarrierFrequency(frequencyKHz);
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
            CheckLogHr("LOCATOR", $"put_CarrierFrequency({frequencyKHz} kHz)", hrFreq);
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
