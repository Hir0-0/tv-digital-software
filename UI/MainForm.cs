using BdaSignalRadar.Bda;
using BdaSignalRadar.Models;
using BdaSignalRadar.Services;

namespace BdaSignalRadar.UI;

public sealed class MainForm : Form
{
    private const int PollingIntervalMs = 200;
    private const int ScanDwellMs = 1500;
    private const int ScanSampleStepMs = 190;

    private enum AppMode
    {
        Radar,
        Scan,
        FmRadio,
        HardwareRng,
        FractalArt
    }

    private readonly BdaGraphEngine _engine = new();
    private readonly FmAudioGraphEngine _fmEngine = new();
    private readonly HardwareRngEngine _rngEngine = new();
    private readonly List<DiagnosticLogEntry> _logEntries = [];
    private readonly List<ScanChannelResult> _scanResults = [];
    private readonly System.Windows.Forms.Timer _pollTimer;

    private CancellationTokenSource? _scanCts;
    private bool _isScanning;
    private bool _suppressUiEvents;
    private AppMode _currentMode = AppMode.Radar;

    // Peak hold tracking for current frequency
    private int _peakQualityPercent;
    private bool _hasPeakStrength;
    private int _peakRawStrength;
    private double _peakNormalizedStrength;

    // Top bar controls
    private ComboBox _cmbDevices = null!;
    private Button _btnRefreshDevices = null!;
    private ComboBox _cmbProvider = null!;
    private Button _btnConnect = null!;
    private Label _lblConnectionBadge = null!;

    // Telemetry strip controls
    private Panel _telemetryStrip = null!;
    private SignalMeterCard _cardStrength = null!;
    private SignalMeterCard _cardQuality = null!;
    private SignalMeterCard _cardPresent = null!;
    private SignalMeterCard _cardLocked = null!;
    private Button _btnResetPeak = null!;

    // Mode switcher & workspace panels
    private Button _btnModeRadar = null!;
    private Button _btnModeScan = null!;
    private Button _btnModeFm = null!;
    private Button _btnModeRng = null!;
    private Button _btnModeFractal = null!;
    private Panel _panelRadar = null!;
    private Panel _panelScan = null!;
    private FmRadioPanel _panelFmRadio = null!;
    private HardwareRngPanel _panelRng = null!;
    private FractalArtPanel _panelFractalArt = null!;

    // Radar mode controls
    private ComboBox _cmbUhfChannel = null!;
    private Button _btnPrevChannel = null!;
    private Button _btnNextChannel = null!;
    private NumericUpDown _numManualFreq = null!;
    private Button _btnTuneManual = null!;
    private Label _lblRadarInfo = null!;
    private SignalChartControl _signalChart = null!;

    // Quick Scan mode controls
    private Button _btnStartStopScan = null!;
    private CheckBox _chkShowAllChannels = null!;
    private ProgressBar _scanProgress = null!;
    private Label _lblScanStatus = null!;
    private DataGridView _gridScanResults = null!;

    // Bottom diagnostic log controls
    private Label _lblTopology = null!;
    private Button _btnExportJson = null!;
    private Button _btnExportCsv = null!;
    private Button _btnClearLog = null!;
    private RichTextBox _rtbLog = null!;

    public MainForm()
    {
        Text = "BDA Signal Radar — TV Digital, Rádio FM, Hardware RNG & Arte Procedural (x64)";
        Size = new Size(1280, 860);
        MinimumSize = new Size(1060, 720);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = DarkTheme.BgWindow;
        ForeColor = DarkTheme.TextPrimary;
        Font = DarkTheme.UiFont;

        _pollTimer = new System.Windows.Forms.Timer { Interval = PollingIntervalMs };
        _pollTimer.Tick += OnPollTimerTick;

        _engine.LogEmitted += OnEngineLogEmitted;
        _fmEngine.LogEmitted += OnEngineLogEmitted;

        BuildLayout();
        PopulateInitialSelectors();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        DarkTheme.EnableDarkTitleBar(this);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        AppendLog(new DiagnosticLogEntry
        {
            Level = LogLevel.Info,
            Stage = "INIT",
            Message = "BDA Signal Radar iniciado (.NET 8 WinForms x64) — Radar BDA, Varredura UHF, Rádio FM, Hardware RNG (LSB) e Arte & Fractais."
        });
        RefreshDeviceList();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _panelFractalArt?.StopHarvestingFromExternal();
        _panelRng?.StopCollectionFromExternal();
        _panelFmRadio?.StopFmFromExternal();
        StopScanIfRunning();
        _pollTimer.Stop();
        _pollTimer.Dispose();
        _fmEngine.Dispose();
        _engine.Dispose();
        base.OnFormClosing(e);
    }

    private void BuildLayout()
    {
        // Root SplitContainer: Top workspace vs Bottom diagnostic log
        var mainSplit = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Horizontal,
            SplitterWidth = 5,
            BackColor = DarkTheme.BorderSubtle,
            Panel1MinSize = 420,
            Panel2MinSize = 140
        };
        Controls.Add(mainSplit);
        Load += (_, _) =>
        {
            mainSplit.SplitterDistance = Math.Max(480, ClientSize.Height - 195);
        };

        // ---- TOP WORKSPACE CONTAINER ----
        var topRoot = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = DarkTheme.BgWindow,
            Padding = new Padding(12, 10, 12, 6)
        };
        mainSplit.Panel1.Controls.Add(topRoot);

        // Mode content container (fills remaining space below toolbar + telemetry + mode tabs)
        var modeHost = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = DarkTheme.BgWindow,
            Padding = new Padding(0, 6, 0, 0)
        };

        _panelRadar = BuildRadarPanel();
        _panelScan = BuildScanPanel();
        _panelFmRadio = new FmRadioPanel(
            _fmEngine,
            () => _cmbDevices.SelectedItem as BdaDeviceInfo,
            () => (_cmbProvider.SelectedItem as NetworkProviderOption)?.Mode ?? NetworkProviderMode.IsdbT6MHz,
            BeforeStartFmGraph,
            OnEngineLogEmitted);
        _panelRng = new HardwareRngPanel(
            _engine,
            _fmEngine,
            _rngEngine,
            () => _cmbDevices.SelectedItem as BdaDeviceInfo,
            () => (_cmbProvider.SelectedItem as NetworkProviderOption)?.Mode ?? NetworkProviderMode.IsdbT6MHz,
            EnsureBdaRunningForRng,
            EnsureFmRunningForRng,
            OnEngineLogEmitted);
        _panelFractalArt = new FractalArtPanel(
            _engine,
            _rngEngine,
            () => _cmbDevices.SelectedItem as BdaDeviceInfo,
            EnsureBdaRunningForRng,
            OnEngineLogEmitted);

        _panelScan.Visible = false;
        _panelFmRadio.Visible = false;
        _panelRng.Visible = false;
        _panelFractalArt.Visible = false;

        modeHost.Controls.Add(_panelRadar);
        modeHost.Controls.Add(_panelScan);
        modeHost.Controls.Add(_panelFmRadio);
        modeHost.Controls.Add(_panelRng);
        modeHost.Controls.Add(_panelFractalArt);

        var modeTabBar = BuildModeTabBar();
        _telemetryStrip = BuildTelemetryStrip();
        var topToolbar = BuildTopToolbar();

        // Add in reverse dock order so Dock=Top stacks cleanly from top down
        topRoot.Controls.Add(modeHost);
        topRoot.Controls.Add(modeTabBar);
        topRoot.Controls.Add(_telemetryStrip);
        topRoot.Controls.Add(topToolbar);

        // ---- BOTTOM LOG PANEL ----
        var logPanel = BuildLogPanel();
        mainSplit.Panel2.Controls.Add(logPanel);
    }

    private Panel BuildTopToolbar()
    {
        var bar = new Panel
        {
            Dock = DockStyle.Top,
            Height = 52,
            BackColor = DarkTheme.BgSurface,
            Padding = new Padding(12, 10, 12, 10)
        };
        bar.Paint += (_, e) =>
        {
            using var pen = new Pen(DarkTheme.BorderSubtle);
            e.Graphics.DrawRectangle(pen, 0, 0, bar.Width - 1, bar.Height - 1);
        };

        var flow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.Transparent
        };
        bar.Controls.Add(flow);

        var lblTitle = new Label
        {
            Text = "📡 BDA SIGNAL RADAR",
            AutoSize = true,
            Font = DarkTheme.HeaderFont,
            ForeColor = DarkTheme.AccentCyan,
            Margin = new Padding(0, 6, 12, 0)
        };
        flow.Controls.Add(lblTitle);

        flow.Controls.Add(MakeInlineLabel("Tuner:"));
        _cmbDevices = DarkTheme.CreateComboBox(215);
        _cmbDevices.Margin = new Padding(4, 2, 4, 0);
        _cmbDevices.SelectedIndexChanged += OnDeviceOrProviderChanged;
        flow.Controls.Add(_cmbDevices);

        _btnRefreshDevices = DarkTheme.CreateButton("↻", DarkTheme.BgElevated, 32, 28);
        _btnRefreshDevices.Margin = new Padding(0, 2, 10, 0);
        _btnRefreshDevices.Click += (_, _) => RefreshDeviceList();
        flow.Controls.Add(_btnRefreshDevices);

        flow.Controls.Add(MakeInlineLabel("Provider:"));
        _cmbProvider = DarkTheme.CreateComboBox(178);
        _cmbProvider.Margin = new Padding(4, 2, 10, 0);
        _cmbProvider.SelectedIndexChanged += OnDeviceOrProviderChanged;
        flow.Controls.Add(_cmbProvider);

        _btnConnect = DarkTheme.CreateButton("▶ Conectar Tuner", DarkTheme.AccentBlue, 138, 29);
        _btnConnect.Margin = new Padding(0, 1, 8, 0);
        _btnConnect.Click += OnConnectToggleClick;
        flow.Controls.Add(_btnConnect);

        _lblConnectionBadge = new Label
        {
            Text = "● DESCONECTADO",
            AutoSize = true,
            Dock = DockStyle.Right,
            TextAlign = ContentAlignment.MiddleRight,
            Font = DarkTheme.MonoBoldFont,
            ForeColor = DarkTheme.TextMuted,
            Padding = new Padding(8, 0, 4, 0)
        };
        bar.Controls.Add(_lblConnectionBadge);
        flow.BringToFront();

        return bar;
    }

    private Panel BuildTelemetryStrip()
    {
        var outer = new Panel
        {
            Dock = DockStyle.Top,
            Height = 104,
            BackColor = DarkTheme.BgWindow,
            Padding = new Padding(0, 8, 0, 6)
        };

        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 5,
            RowCount = 1,
            BackColor = DarkTheme.BgWindow
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 26f));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 26f));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 19f));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 19f));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 10f));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        _cardStrength = new SignalMeterCard
        {
            Dock = DockStyle.Fill,
            Title = "Força (SignalStrength)",
            MainValueText = "--",
            SubValueText = "raw --",
            PeakText = "PICO --",
            AccentColor = DarkTheme.AccentCyan,
            Margin = new Padding(0, 0, 8, 0)
        };

        _cardQuality = new SignalMeterCard
        {
            Dock = DockStyle.Fill,
            Title = "Qualidade (SignalQuality)",
            MainValueText = "-- %",
            SubValueText = "0–100%",
            PeakText = "PICO --%",
            AccentColor = DarkTheme.AccentEmerald,
            Margin = new Padding(0, 0, 8, 0)
        };

        _cardPresent = new SignalMeterCard
        {
            Dock = DockStyle.Fill,
            Title = "Portadora (SignalPresent)",
            MainValueText = "AUSENTE",
            SubValueText = "HR: --",
            AccentColor = DarkTheme.AccentAmber,
            IsLedMode = true,
            LedActive = false,
            Margin = new Padding(0, 0, 8, 0)
        };

        _cardLocked = new SignalMeterCard
        {
            Dock = DockStyle.Fill,
            Title = "Sincronia (SignalLocked)",
            MainValueText = "UNLOCKED",
            SubValueText = "HR: --",
            AccentColor = DarkTheme.AccentEmerald,
            IsLedMode = true,
            LedActive = false,
            Margin = new Padding(0, 0, 8, 0)
        };

        var peakPanel = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = DarkTheme.BgSurface,
            Padding = new Padding(8)
        };
        peakPanel.Paint += (_, e) =>
        {
            using var pen = new Pen(DarkTheme.BorderSubtle);
            e.Graphics.DrawRectangle(pen, 0, 0, peakPanel.Width - 1, peakPanel.Height - 1);
        };

        _btnResetPeak = DarkTheme.CreateButton("↺ Zerar\nPico", DarkTheme.BgElevated, 90, 68);
        _btnResetPeak.Dock = DockStyle.Fill;
        _btnResetPeak.Click += (_, _) =>
        {
            ResetPeakHold();
            AppendLog(new DiagnosticLogEntry
            {
                Level = LogLevel.Info,
                Stage = "PEAK",
                Message = $"Pico máximo zerado manualmente em {_engine.CurrentFrequencyKHz} kHz."
            });
        };
        peakPanel.Controls.Add(_btnResetPeak);

        grid.Controls.Add(_cardStrength, 0, 0);
        grid.Controls.Add(_cardQuality, 1, 0);
        grid.Controls.Add(_cardPresent, 2, 0);
        grid.Controls.Add(_cardLocked, 3, 0);
        grid.Controls.Add(peakPanel, 4, 0);

        outer.Controls.Add(grid);
        return outer;
    }

    private Panel BuildModeTabBar()
    {
        var bar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 38,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = DarkTheme.BgWindow,
            Padding = new Padding(0, 4, 0, 0)
        };

        _btnModeRadar = DarkTheme.CreateButton("📈 Modo Radar", DarkTheme.BgSurface, 142, 32);
        _btnModeRadar.Margin = new Padding(0, 0, 5, 0);
        _btnModeRadar.Click += (_, _) => SwitchMode(AppMode.Radar);

        _btnModeScan = DarkTheme.CreateButton("🔎 Varredura Rápida", DarkTheme.BgWindow, 174, 32);
        _btnModeScan.Margin = new Padding(0, 0, 5, 0);
        _btnModeScan.Click += (_, _) => SwitchMode(AppMode.Scan);

        _btnModeFm = DarkTheme.CreateButton("📻 Rádio FM (Áudio)", DarkTheme.BgWindow, 170, 32);
        _btnModeFm.Margin = new Padding(0, 0, 5, 0);
        _btnModeFm.Click += (_, _) => SwitchMode(AppMode.FmRadio);

        _btnModeRng = DarkTheme.CreateButton("🎲 Hardware RNG", DarkTheme.BgWindow, 155, 32);
        _btnModeRng.Margin = new Padding(0, 0, 5, 0);
        _btnModeRng.Click += (_, _) => SwitchMode(AppMode.HardwareRng);

        _btnModeFractal = DarkTheme.CreateButton("🎨 Arte & Fractais (Jitter RNG)", DarkTheme.BgWindow, 236, 32);
        _btnModeFractal.Margin = new Padding(0);
        _btnModeFractal.Click += (_, _) => SwitchMode(AppMode.FractalArt);

        bar.Controls.Add(_btnModeRadar);
        bar.Controls.Add(_btnModeScan);
        bar.Controls.Add(_btnModeFm);
        bar.Controls.Add(_btnModeRng);
        bar.Controls.Add(_btnModeFractal);

        UpdateModeTabAppearance(AppMode.Radar);
        return bar;
    }

    private Panel BuildRadarPanel()
    {
        var panel = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = DarkTheme.BgSurface,
            Padding = new Padding(12)
        };
        panel.Paint += (_, e) =>
        {
            using var pen = new Pen(DarkTheme.BorderSubtle);
            e.Graphics.DrawRectangle(pen, 0, 0, panel.Width - 1, panel.Height - 1);
        };

        // Top tuning bar inside Radar panel
        var controlsBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 42,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.Transparent
        };

        controlsBar.Controls.Add(MakeInlineLabel("Canal UHF (BR):"));

        _btnPrevChannel = DarkTheme.CreateButton("◀", DarkTheme.BgElevated, 32, 28);
        _btnPrevChannel.Margin = new Padding(4, 2, 2, 0);
        _btnPrevChannel.Click += (_, _) => StepUhfChannel(-1);
        controlsBar.Controls.Add(_btnPrevChannel);

        _cmbUhfChannel = DarkTheme.CreateComboBox(265);
        _cmbUhfChannel.Margin = new Padding(2, 2, 2, 0);
        _cmbUhfChannel.SelectedIndexChanged += OnUhfChannelChanged;
        controlsBar.Controls.Add(_cmbUhfChannel);

        _btnNextChannel = DarkTheme.CreateButton("▶", DarkTheme.BgElevated, 32, 28);
        _btnNextChannel.Margin = new Padding(2, 2, 18, 0);
        _btnNextChannel.Click += (_, _) => StepUhfChannel(+1);
        controlsBar.Controls.Add(_btnNextChannel);

        controlsBar.Controls.Add(MakeInlineLabel("Freq Manual (kHz):"));
        _numManualFreq = new NumericUpDown
        {
            Width = 105,
            Minimum = 174000,
            Maximum = 862000,
            Increment = 1000,
            Value = UhfChannel.BaseFrequencyKHz,
            BackColor = DarkTheme.BgInput,
            ForeColor = DarkTheme.TextPrimary,
            Font = DarkTheme.MonoBoldFont,
            BorderStyle = BorderStyle.FixedSingle,
            Margin = new Padding(4, 3, 6, 0)
        };
        _numManualFreq.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                TuneManualFrequency();
            }
        };
        controlsBar.Controls.Add(_numManualFreq);

        _btnTuneManual = DarkTheme.CreateButton("Sintonizar", DarkTheme.AccentBlue, 96, 28);
        _btnTuneManual.Margin = new Padding(0, 2, 14, 0);
        _btnTuneManual.Click += (_, _) => TuneManualFrequency();
        controlsBar.Controls.Add(_btnTuneManual);

        _lblRadarInfo = new Label
        {
            Text = "BW: 6 MHz · Polling: 200 ms",
            AutoSize = true,
            Font = DarkTheme.MonoFont,
            ForeColor = DarkTheme.TextSecondary,
            Margin = new Padding(4, 7, 0, 0)
        };
        controlsBar.Controls.Add(_lblRadarInfo);

        // Real-time 30s oscilloscope chart
        _signalChart = new SignalChartControl
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 8, 0, 0)
        };

        var chartHost = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(0, 6, 0, 0),
            BackColor = Color.Transparent
        };
        chartHost.Controls.Add(_signalChart);

        panel.Controls.Add(chartHost);
        panel.Controls.Add(controlsBar);
        return panel;
    }

    private Panel BuildScanPanel()
    {
        var panel = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = DarkTheme.BgSurface,
            Padding = new Padding(12)
        };
        panel.Paint += (_, e) =>
        {
            using var pen = new Pen(DarkTheme.BorderSubtle);
            e.Graphics.DrawRectangle(pen, 0, 0, panel.Width - 1, panel.Height - 1);
        };

        // Top controls bar
        var topRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 40,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.Transparent
        };

        _btnStartStopScan = DarkTheme.CreateButton("▶ Iniciar Varredura (CH 14 → 51)", DarkTheme.AccentBlue, 240, 30);
        _btnStartStopScan.Margin = new Padding(0, 2, 16, 0);
        _btnStartStopScan.Click += OnStartStopScanClick;
        topRow.Controls.Add(_btnStartStopScan);

        _chkShowAllChannels = new CheckBox
        {
            Text = "Exibir também canais sem sinal",
            AutoSize = true,
            Checked = false,
            ForeColor = DarkTheme.TextSecondary,
            Font = DarkTheme.UiFont,
            Margin = new Padding(0, 7, 16, 0)
        };
        _chkShowAllChannels.CheckedChanged += (_, _) => RebuildScanGridRows();
        topRow.Controls.Add(_chkShowAllChannels);

        _lblScanStatus = new Label
        {
            Text = "Pronto · Dwell ~1,5s por canal (UHF 14–51) · Clique em uma linha para abrir no Modo Radar.",
            AutoSize = true,
            Font = DarkTheme.MonoFont,
            ForeColor = DarkTheme.TextSecondary,
            Margin = new Padding(0, 8, 0, 0)
        };
        topRow.Controls.Add(_lblScanStatus);

        // Progress bar row
        var progPanel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 16,
            Padding = new Padding(0, 2, 0, 6),
            BackColor = Color.Transparent
        };
        _scanProgress = new ProgressBar
        {
            Dock = DockStyle.Fill,
            Minimum = 0,
            Maximum = UhfChannel.AllChannels.Count,
            Value = 0,
            Style = ProgressBarStyle.Continuous
        };
        progPanel.Controls.Add(_scanProgress);

        // Results DataGridView
        _gridScanResults = new DataGridView
        {
            Dock = DockStyle.Fill
        };
        DarkTheme.StyleDataGridView(_gridScanResults);

        _gridScanResults.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "ColChannel",
            HeaderText = "Canal",
            FillWeight = 11
        });
        _gridScanResults.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "ColFreq",
            HeaderText = "Frequência (kHz)",
            FillWeight = 16
        });
        _gridScanResults.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "ColPeakQuality",
            HeaderText = "Pico Qualidade",
            FillWeight = 15
        });
        _gridScanResults.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "ColPeakStrength",
            HeaderText = "Pico Força",
            FillWeight = 19
        });
        _gridScanResults.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "ColPresent",
            HeaderText = "Present",
            FillWeight = 10
        });
        _gridScanResults.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "ColLocked",
            HeaderText = "Lock",
            FillWeight = 10
        });
        _gridScanResults.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "ColStatus",
            HeaderText = "Status",
            FillWeight = 19
        });

        _gridScanResults.CellClick += OnScanGridCellClick;

        panel.Controls.Add(_gridScanResults);
        panel.Controls.Add(progPanel);
        panel.Controls.Add(topRow);
        return panel;
    }

    private Panel BuildLogPanel()
    {
        var panel = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = DarkTheme.BgWindow,
            Padding = new Padding(12, 4, 12, 10)
        };

        var header = new Panel
        {
            Dock = DockStyle.Top,
            Height = 34,
            BackColor = DarkTheme.BgSurface,
            Padding = new Padding(10, 4, 8, 4)
        };
        header.Paint += (_, e) =>
        {
            using var pen = new Pen(DarkTheme.BorderSubtle);
            e.Graphics.DrawRectangle(pen, 0, 0, header.Width - 1, header.Height - 1);
        };

        var lblLogTitle = new Label
        {
            Text = "LOG DE DIAGNÓSTICO BDA & HRESULT",
            AutoSize = true,
            Dock = DockStyle.Left,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = DarkTheme.UiBoldFont,
            ForeColor = DarkTheme.TextSecondary,
            Padding = new Padding(0, 0, 14, 0)
        };

        _lblTopology = new Label
        {
            Text = "Grafo: Desconectado",
            Dock = DockStyle.Fill,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = DarkTheme.MonoFont,
            ForeColor = DarkTheme.TextMuted
        };

        var btnFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.Transparent
        };

        _btnExportJson = DarkTheme.CreateButton("Exportar JSON", DarkTheme.BgElevated, 110, 24);
        _btnExportJson.Font = DarkTheme.SmallFont;
        _btnExportJson.Margin = new Padding(0, 1, 6, 0);
        _btnExportJson.Click += (_, _) => ExportReport(asJson: true);

        _btnExportCsv = DarkTheme.CreateButton("Exportar CSV", DarkTheme.BgElevated, 104, 24);
        _btnExportCsv.Font = DarkTheme.SmallFont;
        _btnExportCsv.Margin = new Padding(0, 1, 6, 0);
        _btnExportCsv.Click += (_, _) => ExportReport(asJson: false);

        _btnClearLog = DarkTheme.CreateButton("Limpar", DarkTheme.BgElevated, 70, 24);
        _btnClearLog.Font = DarkTheme.SmallFont;
        _btnClearLog.Margin = new Padding(0, 1, 0, 0);
        _btnClearLog.Click += (_, _) => ClearLog();

        btnFlow.Controls.Add(_btnExportJson);
        btnFlow.Controls.Add(_btnExportCsv);
        btnFlow.Controls.Add(_btnClearLog);

        // Add Fill first, then Left and Right so WinForms dock layout reserves side edges properly
        header.Controls.Add(_lblTopology);
        header.Controls.Add(lblLogTitle);
        header.Controls.Add(btnFlow);

        _rtbLog = new RichTextBox
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            BackColor = DarkTheme.BgConsole,
            ForeColor = DarkTheme.TextPrimary,
            Font = DarkTheme.MonoFont,
            BorderStyle = BorderStyle.FixedSingle,
            WordWrap = false,
            ScrollBars = RichTextBoxScrollBars.Both
        };

        panel.Controls.Add(_rtbLog);
        panel.Controls.Add(header);
        return panel;
    }

    private void PopulateInitialSelectors()
    {
        _suppressUiEvents = true;
        try
        {
            _cmbProvider.Items.Clear();
            foreach (var opt in NetworkProviderOption.All)
                _cmbProvider.Items.Add(opt);
            _cmbProvider.SelectedIndex = 0; // ISDB-T (6 MHz) default

            _cmbUhfChannel.Items.Clear();
            foreach (var ch in UhfChannel.AllChannels)
                _cmbUhfChannel.Items.Add(ch);
            _cmbUhfChannel.SelectedIndex = 0; // CH 14 (473143 kHz)
            _numManualFreq.Value = UhfChannel.BaseFrequencyKHz;
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void RefreshDeviceList()
    {
        var devices = BdaDeviceEnumerator.EnumerateTuners((lvl, stage, msg, hr) =>
        {
            AppendLog(new DiagnosticLogEntry
            {
                Level = lvl,
                Stage = stage,
                Message = msg,
                HResult = hr,
                HResultName = hr.HasValue ? HResultHelper.GetName(hr.Value) : null
            });
        });

        _suppressUiEvents = true;
        try
        {
            _cmbDevices.Items.Clear();
            foreach (var dev in devices)
                _cmbDevices.Items.Add(dev);

            if (devices.Count > 0)
            {
                int preferredIndex = -1;
                for (int i = 0; i < devices.Count; i++)
                {
                    if (devices[i].IsPreferredTarget)
                    {
                        preferredIndex = i;
                        break;
                    }
                }

                _cmbDevices.SelectedIndex = preferredIndex >= 0 ? preferredIndex : 0;
                if (preferredIndex >= 0)
                {
                    AppendLog(new DiagnosticLogEntry
                    {
                        Level = LogLevel.Success,
                        Stage = "ENUM",
                        Message = $"Selecionado automaticamente: \"{devices[preferredIndex].Name}\"."
                    });
                }
            }
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void OnConnectToggleClick(object? sender, EventArgs e)
    {
        if (_engine.IsRunning)
        {
            DisconnectTuner();
        }
        else
        {
            ConnectTuner();
        }
    }

    private void OnDeviceOrProviderChanged(object? sender, EventArgs e)
    {
        if (_suppressUiEvents) return;
        if (_isScanning) return;

        // If already connected, rebuild graph immediately with new device / Network Provider
        if (_engine.IsRunning)
        {
            ConnectTuner();
        }
    }

    private bool ConnectTuner(bool preferSampleGrabberTap = false, int? overrideFrequencyKHz = null)
    {
        if (_cmbDevices.SelectedItem is not BdaDeviceInfo device)
        {
            AppendLog(new DiagnosticLogEntry
            {
                Level = LogLevel.Warning,
                Stage = "CONNECT",
                Message = "Nenhum dispositivo BDA selecionado. Conecte o ZT-UB10 Tuner e clique em ↻."
            });
            return false;
        }

        // Release FM audio graph if active so ZT-UB10 is free for BDA TV/Radar/RNG
        if (_fmEngine.IsRunning)
            _panelFmRadio.StopFmFromExternal();

        var providerOption = _cmbProvider.SelectedItem as NetworkProviderOption ?? NetworkProviderOption.All[0];
        int initialFreq = overrideFrequencyKHz ?? (int)_numManualFreq.Value;

        _pollTimer.Stop();
        ResetPeakHold();
        _signalChart.ClearSamples();

        bool ok = _engine.BuildAndStart(device, providerOption.Mode, initialFreq, preferSampleGrabberTap);
        UpdateConnectionUi(ok);

        if (ok)
        {
            UpdateRadarHeader(initialFreq);
            _pollTimer.Start();
            // Immediate first sample
            PollAndDisplayTelemetry();
        }

        return ok;
    }

    private void DisconnectTuner()
    {
        _panelFractalArt.StopHarvestingFromExternal();
        _panelRng.StopCollectionFromExternal();
        StopScanIfRunning();
        _pollTimer.Stop();
        _engine.Teardown();
        UpdateConnectionUi(connected: false);
        ResetTelemetryCardsToIdle();
    }

    private void BeforeStartFmGraph()
    {
        _panelFractalArt.StopHarvestingFromExternal();
        _panelRng.StopCollectionFromExternal();
        StopScanIfRunning();
        if (_engine.IsRunning)
        {
            _pollTimer.Stop();
            _engine.Teardown();
            UpdateConnectionUi(connected: false);
            ResetTelemetryCardsToIdle();
        }
    }

    private bool EnsureBdaRunningForRng(int uhfFrequencyKHz)
    {
        StopScanIfRunning();
        if (_fmEngine.IsRunning)
            _panelFmRadio.StopFmFromExternal();

        // If already running with raw SampleGrabber tap, just tune to requested empty UHF freq (ITuner only)
        if (_engine.IsRunning && _engine.HasRawSampleTapActive)
        {
            _engine.TuneToFrequency(uhfFrequencyKHz, verbose: false, useDirectFrequencyFilter: false);
            return true;
        }

        return ConnectTuner(preferSampleGrabberTap: true, overrideFrequencyKHz: uhfFrequencyKHz);
    }

    private bool EnsureFmRunningForRng(double fmFrequencyMHz)
    {
        StopScanIfRunning();
        if (_engine.IsRunning)
        {
            _pollTimer.Stop();
            _engine.Teardown();
            UpdateConnectionUi(connected: false);
            ResetTelemetryCardsToIdle();
        }

        if (_fmEngine.IsRunning)
        {
            _fmEngine.TuneFrequency(fmFrequencyMHz, verbose: true);
            _panelFmRadio.SyncFrequencyFromExternal(fmFrequencyMHz, running: true);
            return true;
        }

        BdaDeviceInfo? dev = _cmbDevices.SelectedItem as BdaDeviceInfo;
        NetworkProviderMode mode = (_cmbProvider.SelectedItem as NetworkProviderOption)?.Mode ?? NetworkProviderMode.IsdbT6MHz;
        bool ok = _fmEngine.Start(dev, mode, fmFrequencyMHz);
        _panelFmRadio.SyncFrequencyFromExternal(fmFrequencyMHz, running: ok);
        if (ok)
        {
            _lblTopology.Text = $"Grafo FM: {_fmEngine.TopologySummary}";
            _lblTopology.ForeColor = DarkTheme.AccentCyan;
        }
        return ok;
    }

    private void UpdateConnectionUi(bool connected)
    {
        if (connected)
        {
            _btnConnect.Text = "■ Desconectar";
            _btnConnect.BackColor = Color.FromArgb(170, 44, 44);
            _btnConnect.FlatAppearance.BorderColor = DarkTheme.AccentRed;
            _lblConnectionBadge.Text = "● ATIVO (200 ms)";
            _lblConnectionBadge.ForeColor = DarkTheme.AccentEmerald;
            _lblTopology.Text = $"Grafo: {_engine.ActiveTopologySummary}";
            _lblTopology.ForeColor = DarkTheme.AccentCyan;
        }
        else
        {
            _btnConnect.Text = "▶ Conectar Tuner";
            _btnConnect.BackColor = DarkTheme.AccentBlue;
            _btnConnect.FlatAppearance.BorderColor = ControlPaint.Light(DarkTheme.AccentBlue, 0.25f);
            _lblConnectionBadge.Text = "● DESCONECTADO";
            _lblConnectionBadge.ForeColor = DarkTheme.TextMuted;
            _lblTopology.Text = _fmEngine.IsRunning ? $"Grafo FM: {_fmEngine.TopologySummary}" : "Grafo: Desconectado";
            _lblTopology.ForeColor = _fmEngine.IsRunning ? DarkTheme.AccentCyan : DarkTheme.TextMuted;
            _signalChart.HeaderContextText = "Tuner desconectado — clique em Conectar Tuner para iniciar o radar";
            _signalChart.Invalidate();
        }
    }

    private void SwitchMode(AppMode mode)
    {
        _currentMode = mode;
        _panelRadar.Visible = mode == AppMode.Radar;
        _panelScan.Visible = mode == AppMode.Scan;
        _panelFmRadio.Visible = mode == AppMode.FmRadio;
        _panelRng.Visible = mode == AppMode.HardwareRng;
        _panelFractalArt.Visible = mode == AppMode.FractalArt;

        // Keep TV telemetry strip visible for Radar & Quick Scan; give full vertical room to FM, RNG & Fractal Art
        _telemetryStrip.Visible = mode is AppMode.Radar or AppMode.Scan;
        UpdateModeTabAppearance(mode);
    }

    private void UpdateModeTabAppearance(AppMode active)
    {
        StyleTabButton(_btnModeRadar, active == AppMode.Radar);
        StyleTabButton(_btnModeScan, active == AppMode.Scan);
        StyleTabButton(_btnModeFm, active == AppMode.FmRadio);
        StyleTabButton(_btnModeRng, active == AppMode.HardwareRng);
        StyleTabButton(_btnModeFractal, active == AppMode.FractalArt);
    }

    private static void StyleTabButton(Button btn, bool active)
    {
        btn.BackColor = active ? DarkTheme.BgSurface : DarkTheme.BgWindow;
        btn.ForeColor = active ? DarkTheme.AccentCyan : DarkTheme.TextMuted;
        btn.FlatAppearance.BorderColor = active ? DarkTheme.AccentCyan : DarkTheme.BorderSubtle;
    }

    private void StepUhfChannel(int delta)
    {
        if (_isScanning || _cmbUhfChannel.Items.Count == 0) return;
        int next = Math.Clamp(_cmbUhfChannel.SelectedIndex + delta, 0, _cmbUhfChannel.Items.Count - 1);
        if (next != _cmbUhfChannel.SelectedIndex)
            _cmbUhfChannel.SelectedIndex = next;
    }

    private void OnUhfChannelChanged(object? sender, EventArgs e)
    {
        if (_suppressUiEvents || _isScanning) return;
        if (_cmbUhfChannel.SelectedItem is not UhfChannel ch) return;

        _suppressUiEvents = true;
        try
        {
            _numManualFreq.Value = Math.Clamp(ch.FrequencyKHz, (int)_numManualFreq.Minimum, (int)_numManualFreq.Maximum);
        }
        finally
        {
            _suppressUiEvents = false;
        }

        ApplyRadarFrequency(ch.FrequencyKHz);
    }

    private void TuneManualFrequency()
    {
        if (_isScanning) return;
        int freqKHz = (int)_numManualFreq.Value;

        // Sync UHF channel combo if exact/near match
        var matched = UhfChannel.FindByFrequency(freqKHz);
        if (matched != null)
        {
            _suppressUiEvents = true;
            try
            {
                _cmbUhfChannel.SelectedIndex = matched.Number - UhfChannel.MinChannel;
            }
            finally
            {
                _suppressUiEvents = false;
            }
        }

        ApplyRadarFrequency(freqKHz);
    }

    private void ApplyRadarFrequency(int frequencyKHz)
    {
        ResetPeakHold();
        _signalChart.ClearSamples();
        UpdateRadarHeader(frequencyKHz);

        if (_engine.IsRunning)
        {
            _engine.TuneToFrequency(frequencyKHz, verbose: true);
            PollAndDisplayTelemetry();
        }
        else
        {
            AppendLog(new DiagnosticLogEntry
            {
                Level = LogLevel.Info,
                Stage = "RADAR",
                Message = $"Frequência selecionada: {frequencyKHz} kHz (conecte o tuner para sintonizar)."
            });
        }
    }

    private void UpdateRadarHeader(int frequencyKHz)
    {
        var ch = UhfChannel.FindByFrequency(frequencyKHz);
        string chPart = ch != null ? $"CH {ch.Number:D2} · " : "Manual · ";
        string providerPart = (_cmbProvider.SelectedItem as NetworkProviderOption)?.DisplayName ?? "";
        _signalChart.HeaderContextText = $"{chPart}{frequencyKHz:N0} kHz ({frequencyKHz / 1000.0:F3} MHz) · {providerPart}";
        _signalChart.Invalidate();
    }

    private void OnPollTimerTick(object? sender, EventArgs e)
    {
        if (!_engine.IsRunning || _isScanning || _panelRng.IsCollecting || _panelFractalArt.IsHarvesting) return;
        if (_currentMode is AppMode.Radar or AppMode.Scan)
            PollAndDisplayTelemetry();
    }

    private SignalTelemetry PollAndDisplayTelemetry()
    {
        SignalTelemetry sample = _engine.ReadTelemetry();
        UpdatePeakHold(sample);
        UpdateTelemetryCards(sample);
        _signalChart.PeakQualityPercent = _peakQualityPercent;
        _signalChart.PeakStrengthNormalized = _peakNormalizedStrength;
        _signalChart.AddSample(sample);
        return sample;
    }

    private void UpdatePeakHold(SignalTelemetry sample)
    {
        if (sample.QualityPercent > _peakQualityPercent)
            _peakQualityPercent = sample.QualityPercent;

        if (!_hasPeakStrength || sample.NormalizedStrengthPercent > _peakNormalizedStrength ||
            (Math.Abs(sample.NormalizedStrengthPercent - _peakNormalizedStrength) < 0.01 && sample.RawStrength > _peakRawStrength))
        {
            _hasPeakStrength = true;
            _peakRawStrength = sample.RawStrength;
            _peakNormalizedStrength = sample.NormalizedStrengthPercent;
        }
    }

    private void ResetPeakHold()
    {
        _peakQualityPercent = 0;
        _hasPeakStrength = false;
        _peakRawStrength = 0;
        _peakNormalizedStrength = 0;
        _signalChart.PeakQualityPercent = 0;
        _signalChart.PeakStrengthNormalized = 0;
        _signalChart.Invalidate();

        _cardStrength.PeakText = "PICO --";
        _cardStrength.PeakBarPercent = 0;
        _cardStrength.Invalidate();

        _cardQuality.PeakText = "PICO 0%";
        _cardQuality.PeakBarPercent = 0;
        _cardQuality.Invalidate();
    }

    private void UpdateTelemetryCards(SignalTelemetry s)
    {
        _cardStrength.MainValueText = $"{s.NormalizedStrengthPercent:F0} %";
        _cardStrength.SubValueText = SignalTelemetry.FormatRawStrength(s.RawStrength);
        _cardStrength.PeakText = _hasPeakStrength
            ? $"PICO {_peakNormalizedStrength:F0}% ({_peakRawStrength})"
            : "PICO --";
        _cardStrength.BarPercent = s.NormalizedStrengthPercent;
        _cardStrength.PeakBarPercent = _peakNormalizedStrength;
        _cardStrength.Invalidate();

        _cardQuality.MainValueText = $"{s.QualityPercent} %";
        _cardQuality.SubValueText = s.QualityHResult >= 0 ? "HR: S_OK" : $"HR: 0x{s.QualityHResult:X8}";
        _cardQuality.PeakText = $"PICO {_peakQualityPercent}%";
        _cardQuality.BarPercent = s.QualityPercent;
        _cardQuality.PeakBarPercent = _peakQualityPercent;
        _cardQuality.AccentColor = s.QualityPercent >= 60
            ? DarkTheme.AccentEmerald
            : s.QualityPercent >= 25
                ? DarkTheme.AccentAmber
                : DarkTheme.AccentRed;
        _cardQuality.Invalidate();

        _cardPresent.LedActive = s.SignalPresent;
        _cardPresent.MainValueText = s.SignalPresent ? "PRESENTE" : "AUSENTE";
        _cardPresent.SubValueText = s.PresentHResult >= 0 ? "HR: S_OK" : $"HR: 0x{s.PresentHResult:X8}";
        _cardPresent.Invalidate();

        _cardLocked.LedActive = s.SignalLocked;
        _cardLocked.MainValueText = s.SignalLocked ? "LOCKED" : "UNLOCKED";
        _cardLocked.SubValueText = s.LockedHResult >= 0 ? "HR: S_OK" : $"HR: 0x{s.LockedHResult:X8}";
        _cardLocked.Invalidate();
    }

    private void ResetTelemetryCardsToIdle()
    {
        _cardStrength.MainValueText = "--";
        _cardStrength.SubValueText = "raw --";
        _cardStrength.PeakText = "PICO --";
        _cardStrength.BarPercent = 0;
        _cardStrength.PeakBarPercent = 0;
        _cardStrength.Invalidate();

        _cardQuality.MainValueText = "-- %";
        _cardQuality.SubValueText = "0–100%";
        _cardQuality.PeakText = "PICO --%";
        _cardQuality.BarPercent = 0;
        _cardQuality.PeakBarPercent = 0;
        _cardQuality.AccentColor = DarkTheme.AccentEmerald;
        _cardQuality.Invalidate();

        _cardPresent.LedActive = false;
        _cardPresent.MainValueText = "AUSENTE";
        _cardPresent.SubValueText = "HR: --";
        _cardPresent.Invalidate();

        _cardLocked.LedActive = false;
        _cardLocked.MainValueText = "UNLOCKED";
        _cardLocked.SubValueText = "HR: --";
        _cardLocked.Invalidate();
    }

    // =========================================================================
    // QUICK SCAN (UHF Channels 14 - 51, ~1.5s per channel)
    // =========================================================================

    private async void OnStartStopScanClick(object? sender, EventArgs e)
    {
        if (_isScanning)
        {
            StopScanIfRunning();
            return;
        }

        if (!_engine.IsRunning && !ConnectTuner())
        {
            return;
        }

        await RunQuickScanAsync();
    }

    private async Task RunQuickScanAsync()
    {
        _isScanning = true;
        _pollTimer.Stop();
        _scanCts = new CancellationTokenSource();
        CancellationToken ct = _scanCts.Token;

        _scanResults.Clear();
        _gridScanResults.Rows.Clear();
        _scanProgress.Value = 0;
        _scanProgress.Maximum = UhfChannel.AllChannels.Count;

        _btnStartStopScan.Text = "■ Parar Varredura";
        _btnStartStopScan.BackColor = Color.FromArgb(170, 44, 44);
        _cmbDevices.Enabled = false;
        _cmbProvider.Enabled = false;
        _btnRefreshDevices.Enabled = false;

        AppendLog(new DiagnosticLogEntry
        {
            Level = LogLevel.Info,
            Stage = "SCAN",
            Message = $"=== Iniciando Varredura Rápida UHF CH {UhfChannel.MinChannel}→{UhfChannel.MaxChannel} (~{ScanDwellMs / 1000.0:F1}s/canal) ==="
        });

        int detectedCount = 0;
        int scannedIndex = 0;

        try
        {
            foreach (var ch in UhfChannel.AllChannels)
            {
                ct.ThrowIfCancellationRequested();
                scannedIndex++;

                ResetPeakHold();
                int tuneHr = _engine.TuneToFrequency(ch.FrequencyKHz, verbose: false);
                _lblScanStatus.Text =
                    $"Varrendo CH {ch.Number:D2} ({ch.FrequencyKHz:N0} kHz) · [{scannedIndex}/{UhfChannel.AllChannels.Count}] · Detectados: {detectedCount}";

                int peakQuality = 0;
                int peakRawStr = int.MinValue;
                double peakNormStr = 0;
                bool anyPresent = false;
                bool anyLocked = false;
                int samples = 0;
                SignalTelemetry? bestSample = null;

                int elapsed = 0;
                while (elapsed < ScanDwellMs)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(ScanSampleStepMs, ct);
                    elapsed += ScanSampleStepMs;

                    SignalTelemetry sample = _engine.ReadTelemetry(suppressAutoLog: true);
                    samples++;

                    if (bestSample == null ||
                        sample.SignalLocked && !bestSample.SignalLocked ||
                        sample.QualityPercent > bestSample.QualityPercent ||
                        (sample.QualityPercent == bestSample.QualityPercent && sample.NormalizedStrengthPercent >= bestSample.NormalizedStrengthPercent))
                    {
                        bestSample = sample;
                    }

                    if (sample.QualityPercent > peakQuality)
                        peakQuality = sample.QualityPercent;

                    if (peakRawStr == int.MinValue ||
                        sample.NormalizedStrengthPercent > peakNormStr ||
                        (Math.Abs(sample.NormalizedStrengthPercent - peakNormStr) < 0.01 && sample.RawStrength > peakRawStr))
                    {
                        peakRawStr = sample.RawStrength;
                        peakNormStr = sample.NormalizedStrengthPercent;
                    }

                    if (sample.SignalPresent) anyPresent = true;
                    if (sample.SignalLocked) anyLocked = true;

                    UpdatePeakHold(sample);
                    UpdateTelemetryCards(sample);
                }

                var result = new ScanChannelResult
                {
                    Channel = ch.Number,
                    FrequencyKHz = ch.FrequencyKHz,
                    PeakQualityPercent = peakQuality,
                    PeakRawStrength = peakRawStr == int.MinValue ? 0 : peakRawStr,
                    PeakStrengthNormalized = peakNormStr,
                    AnySignalPresent = anyPresent,
                    AnySignalLocked = anyLocked,
                    SamplesCollected = samples,
                    TuneHResult = tuneHr,
                    ScannedAt = DateTime.Now
                };

                _scanResults.Add(result);
                string nodesDetail = bestSample != null && bestSample.NodeReadings.Count > 0
                    ? $" || {bestSample.FormatNodesSummary()}"
                    : string.Empty;

                if (result.IsDetected)
                {
                    detectedCount++;
                    AppendLog(new DiagnosticLogEntry
                    {
                        Level = LogLevel.Success,
                        Stage = "SCAN",
                        Message = $"CH {result.Channel:D2} ({result.FrequencyKHz} kHz): Qualidade Pico={result.PeakQualityPercent}% | Força={SignalTelemetry.FormatRawStrength(result.PeakRawStrength)} | Present={result.AnySignalPresent} | Lock={result.AnySignalLocked}{nodesDetail}",
                        HResult = tuneHr,
                        HResultName = HResultHelper.GetName(tuneHr)
                    });
                }
                else if (!string.IsNullOrEmpty(nodesDetail))
                {
                    AppendLog(new DiagnosticLogEntry
                    {
                        Level = LogLevel.Debug,
                        Stage = "NODES",
                        Message = $"CH {result.Channel:D2} ({result.FrequencyKHz} kHz) | {bestSample!.FormatNodesSummary()}"
                    });
                }

                if (result.IsDetected || _chkShowAllChannels.Checked)
                {
                    AddScanRowToGrid(result);
                }

                _scanProgress.Value = scannedIndex;
            }

            _lblScanStatus.Text =
                $"Varredura concluída: {detectedCount} canal(is) detectado(s) em {UhfChannel.AllChannels.Count} varridos. Clique em uma linha para abrir no Radar.";
            AppendLog(new DiagnosticLogEntry
            {
                Level = LogLevel.Success,
                Stage = "SCAN",
                Message = $"=== Varredura concluída: {detectedCount} canal(is) com Qualidade > 0% ou Lock ==="
            });
        }
        catch (OperationCanceledException)
        {
            _lblScanStatus.Text =
                $"Varredura interrompida ({scannedIndex}/{UhfChannel.AllChannels.Count}). {detectedCount} canal(is) encontrado(s).";
            AppendLog(new DiagnosticLogEntry
            {
                Level = LogLevel.Warning,
                Stage = "SCAN",
                Message = $"Varredura cancelada pelo usuário após {scannedIndex} canal(is)."
            });
        }
        finally
        {
            _isScanning = false;
            _scanCts?.Dispose();
            _scanCts = null;

            _btnStartStopScan.Text = "▶ Iniciar Varredura (CH 14 → 51)";
            _btnStartStopScan.BackColor = DarkTheme.AccentBlue;
            _cmbDevices.Enabled = true;
            _cmbProvider.Enabled = true;
            _btnRefreshDevices.Enabled = true;

            if (_engine.IsRunning)
            {
                _pollTimer.Start();
            }
        }
    }

    private void StopScanIfRunning()
    {
        if (_scanCts != null && !_scanCts.IsCancellationRequested)
        {
            _scanCts.Cancel();
        }
    }

    private void RebuildScanGridRows()
    {
        _gridScanResults.Rows.Clear();
        foreach (var r in _scanResults)
        {
            if (r.IsDetected || _chkShowAllChannels.Checked)
                AddScanRowToGrid(r);
        }
    }

    private void AddScanRowToGrid(ScanChannelResult r)
    {
        int rowIndex = _gridScanResults.Rows.Add(
            $"CH {r.Channel:D2}",
            $"{r.FrequencyKHz:N0}",
            $"{r.PeakQualityPercent} %",
            $"{r.PeakStrengthNormalized:F0}% ({SignalTelemetry.FormatRawStrength(r.PeakRawStrength)})",
            r.AnySignalPresent ? "SIM" : "NÃO",
            r.AnySignalLocked ? "LOCK" : "—",
            $"{r.StatusText}  →");

        DataGridViewRow row = _gridScanResults.Rows[rowIndex];
        row.Tag = r;

        if (r.AnySignalLocked)
        {
            row.Cells["ColLocked"].Style.ForeColor = DarkTheme.AccentEmerald;
            row.Cells["ColStatus"].Style.ForeColor = DarkTheme.AccentEmerald;
        }
        else if (r.PeakQualityPercent > 0)
        {
            row.Cells["ColPeakQuality"].Style.ForeColor = DarkTheme.AccentAmber;
            row.Cells["ColStatus"].Style.ForeColor = DarkTheme.AccentAmber;
        }
        else
        {
            row.DefaultCellStyle.ForeColor = DarkTheme.TextMuted;
        }
    }

    private void OnScanGridCellClick(object? sender, DataGridViewCellEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _gridScanResults.Rows.Count) return;
        if (_gridScanResults.Rows[e.RowIndex].Tag is not ScanChannelResult result) return;

        if (_isScanning)
            StopScanIfRunning();

        SwitchMode(AppMode.Radar);

        _suppressUiEvents = true;
        try
        {
            int idx = result.Channel - UhfChannel.MinChannel;
            if (idx >= 0 && idx < _cmbUhfChannel.Items.Count)
                _cmbUhfChannel.SelectedIndex = idx;

            _numManualFreq.Value = Math.Clamp(result.FrequencyKHz, (int)_numManualFreq.Minimum, (int)_numManualFreq.Maximum);
        }
        finally
        {
            _suppressUiEvents = false;
        }

        AppendLog(new DiagnosticLogEntry
        {
            Level = LogLevel.Info,
            Stage = "RADAR",
            Message = $"Abrindo CH {result.Channel:D2} ({result.FrequencyKHz} kHz) no Modo Radar a partir da varredura."
        });

        ApplyRadarFrequency(result.FrequencyKHz);
    }

    // =========================================================================
    // DIAGNOSTIC LOG & EXPORT (JSON / CSV)
    // =========================================================================

    private void OnEngineLogEmitted(DiagnosticLogEntry entry)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => AppendLog(entry));
            return;
        }

        AppendLog(entry);
    }

    private void AppendLog(DiagnosticLogEntry entry)
    {
        _logEntries.Add(entry);

        Color lineColor = entry.Level switch
        {
            LogLevel.Success => DarkTheme.AccentEmerald,
            LogLevel.Warning => DarkTheme.AccentAmber,
            LogLevel.Error => DarkTheme.AccentRed,
            LogLevel.Debug => DarkTheme.TextMuted,
            _ => DarkTheme.TextPrimary
        };

        _rtbLog.SelectionStart = _rtbLog.TextLength;
        _rtbLog.SelectionLength = 0;
        _rtbLog.SelectionColor = lineColor;
        _rtbLog.AppendText(entry.FormattedLine + Environment.NewLine);
        _rtbLog.SelectionColor = _rtbLog.ForeColor;
        _rtbLog.ScrollToCaret();
    }

    private void ClearLog()
    {
        _logEntries.Clear();
        _rtbLog.Clear();
    }

    private void ExportReport(bool asJson)
    {
        using var dialog = new SaveFileDialog
        {
            Title = asJson ? "Exportar Relatório e Log em JSON" : "Exportar Relatório e Log em CSV",
            Filter = asJson ? "Arquivo JSON (*.json)|*.json" : "Arquivo CSV (*.csv)|*.csv",
            DefaultExt = asJson ? "json" : "csv",
            FileName = $"bda-signal-radar-{DateTime.Now:yyyyMMdd-HHmmss}.{(asJson ? "json" : "csv")}"
        };

        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        var report = new ExportReport
        {
            ExportedAt = DateTime.Now,
            SelectedDevice = (_cmbDevices.SelectedItem as BdaDeviceInfo)?.Name ?? "(nenhum)",
            NetworkProviderMode = (_cmbProvider.SelectedItem as NetworkProviderOption)?.DisplayName ?? string.Empty,
            LastFrequencyKHz = _engine.CurrentFrequencyKHz > 0 ? _engine.CurrentFrequencyKHz : (int)_numManualFreq.Value,
            PeakQualityPercent = _peakQualityPercent,
            PeakRawStrength = _peakRawStrength,
            ScanResults = _scanResults.ToList(),
            DiagnosticLogs = _logEntries.ToList()
        };

        try
        {
            if (asJson)
                ReportExporter.ExportJson(dialog.FileName, report);
            else
                ReportExporter.ExportCsv(dialog.FileName, report);

            AppendLog(new DiagnosticLogEntry
            {
                Level = LogLevel.Success,
                Stage = "EXPORT",
                Message = $"Relatório exportado ({_scanResults.Count} canais varridos, {_logEntries.Count} linhas de log): {dialog.FileName}"
            });
        }
        catch (Exception ex)
        {
            AppendLog(new DiagnosticLogEntry
            {
                Level = LogLevel.Error,
                Stage = "EXPORT",
                Message = $"Erro ao exportar relatório: {ex.Message}",
                HResult = ex.HResult,
                HResultName = HResultHelper.GetName(ex.HResult)
            });
        }
    }

    private static Label MakeInlineLabel(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Font = DarkTheme.UiFont,
        ForeColor = DarkTheme.TextSecondary,
        Margin = new Padding(0, 7, 2, 0)
    };
}
