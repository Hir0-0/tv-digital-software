using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using BdaSignalRadar.Bda;
using BdaSignalRadar.Models;
using BdaSignalRadar.Services;

namespace BdaSignalRadar.UI;

/// <summary>
/// Complete "Gerador de Arte & Fractais (Jitter RNG)" Dark Mode tab.
/// Includes:
///  - USB Jitter LSB / UHF Hopping seeding & deterministic Seed-to-Art controls
///  - Live Jitter continuous animation (smooth Lerp/EMA orbit of C, color cycling, breathing distortion)
///    with dynamic preview resolution + automatic crisp re-render on pause
///  - Dedicated async PNG export (Current Canvas / Full HD 1920x1080 / 2K 2560x1440) with optional HUD footer
///  - Session Gallery capture & 100% self-contained single-file Offline HTML Gallery exporter
/// </summary>
public sealed class FractalArtPanel : Panel
{
    private const int JitterPollMs = 80;
    private const int HopIntervalMs = 500;
    private const int LiveAnimIntervalMs = 42;
    private static readonly int[] DefaultHopFreqsKHz = [479143, 515143, 587143, 647143];

    private readonly BdaGraphEngine _bdaEngine;
    private readonly HardwareRngEngine _rngEngine;
    private readonly Func<BdaDeviceInfo?> _getSelectedDevice;
    private readonly Func<int, bool> _ensureBdaRunning;
    private readonly Action<DiagnosticLogEntry> _logCallback;

    private readonly System.Windows.Forms.Timer _jitterTimer;
    private readonly System.Windows.Forms.Timer _hopTimer;
    private readonly System.Windows.Forms.Timer _renderDebounceTimer;
    private readonly System.Windows.Forms.Timer _liveAnimTimer;

    private readonly List<CapturedArtItem> _gallery = new();

    private CancellationTokenSource? _renderCts;
    private FractalParameters _params;
    private double _baseCReal;
    private double _baseCImag;

    private bool _suppressControlEvents;
    private bool _isHarvesting;
    private bool _isLiveAnimating;
    private bool _liveRenderInFlight;
    private bool _isExportingPng;
    private int _hopIndex;
    private long _lastRenderMs;
    private bool _logNextRenderAsSeedInjection;
    private bool _autoCaptureNextSeedRender;

    // Smooth Lerp / EMA state for continuous Live Jitter modulation
    private double _emaX;
    private double _emaY;
    private double _emaMag = 0.3;
    private double _orbitAngle;
    private double _breathPhase;

    // Left column: Seeding & Live Animation controls
    private ComboBox _cmbSource = null!;
    private TextBox _txtSeedHex = null!;
    private Button _btnCopySeed = null!;
    private TextBox _txtSeedUInt64 = null!;
    private Label _lblJitterTelemetry = null!;
    private CheckBox _chkAutoEvolve = null!;

    private Button _btnToggleLiveAnim = null!;
    private Button _btnRenderSharp = null!;
    private TrackBar _trkJitterSensitivity = null!;
    private Label _lblJitterSensitivityVal = null!;
    private CheckBox _chkAutoCaptureGallery = null!;
    private NumericUpDown _numMaxGalleryItems = null!;

    // Left column: Procedural Seed-to-Art controls
    private ComboBox _cmbAlgorithm = null!;
    private ComboBox _cmbColorPalette = null!;
    private readonly Panel[] _swatchPanels = new Panel[5];
    private readonly Label[] _swatchLabels = new Label[5];

    private TrackBar _trkIterations = null!;
    private Label _lblIterationsVal = null!;
    private TrackBar _trkChaos = null!;
    private Label _lblChaosVal = null!;
    private TrackBar _trkZoom = null!;
    private Label _lblZoomVal = null!;
    private TrackBar _trkDistortion = null!;
    private Label _lblDistortionVal = null!;

    // Left column: Pinned bottom actions (Generate + Dedicated PNG Export + JSON)
    private Button _btnGenerateArt = null!;
    private ComboBox _cmbExportRes = null!;
    private CheckBox _chkIncludeHud = null!;
    private Button _btnSavePng = null!;
    private Button _btnExportJson = null!;

    // Right column: Interactive canvas + compact Session Gallery bar
    private FractalCanvasControl _canvas = null!;
    private Button _btnCaptureFrame = null!;
    private Label _lblGalleryCount = null!;
    private Button _btnClearGallery = null!;
    private Button _btnExportGalleryHtml = null!;
    private Label _lblFooterStatus = null!;

    public bool IsHarvesting => _isHarvesting || _isLiveAnimating;

    public FractalArtPanel(
        BdaGraphEngine bdaEngine,
        HardwareRngEngine rngEngine,
        Func<BdaDeviceInfo?> getSelectedDevice,
        Func<int, bool> ensureBdaRunning,
        Action<DiagnosticLogEntry> logCallback)
    {
        _bdaEngine = bdaEngine;
        _rngEngine = rngEngine;
        _getSelectedDevice = getSelectedDevice;
        _ensureBdaRunning = ensureBdaRunning;
        _logCallback = logCallback;

        Dock = DockStyle.Fill;
        BackColor = DarkTheme.BgSurface;
        Padding = new Padding(10);

        Paint += (_, e) =>
        {
            using var pen = new Pen(DarkTheme.BorderSubtle);
            e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        };

        byte[] initialSeed = _rngEngine.HasSeed
            ? _rngEngine.LatestSeedBytes
            : System.Security.Cryptography.SHA256.HashData(BitConverter.GetBytes(Stopwatch.GetTimestamp()));

        _params = FractalArtRenderer.DeriveFromSeed(
            initialSeed,
            FractalAlgorithm.ChaoticJulia,
            FractalColorPalette.DerivedFromSeed,
            _rngEngine.CurrentJitterMicros,
            _rngEngine.PeakJitterMicros,
            _rngEngine.RawShannonEntropy);
        CaptureBaseConstantC();

        BuildUi();
        SyncUiFromParameters();

        _jitterTimer = new System.Windows.Forms.Timer { Interval = JitterPollMs };
        _jitterTimer.Tick += OnJitterTimerTick;

        _hopTimer = new System.Windows.Forms.Timer { Interval = HopIntervalMs };
        _hopTimer.Tick += OnHopTimerTick;

        _renderDebounceTimer = new System.Windows.Forms.Timer { Interval = 45 };
        _renderDebounceTimer.Tick += (_, _) =>
        {
            _renderDebounceTimer.Stop();
            TriggerAsyncRender(fastPreview: false);
        };

        _liveAnimTimer = new System.Windows.Forms.Timer { Interval = LiveAnimIntervalMs };
        _liveAnimTimer.Tick += OnLiveAnimTimerTick;

        _rngEngine.SeedGenerated += OnHardwareSeedGenerated;
    }

    public void StopHarvestingFromExternal()
    {
        _isHarvesting = false;
        _jitterTimer.Stop();
        _hopTimer.Stop();

        if (_isLiveAnimating)
        {
            SetLiveAnimationState(enabled: false, renderSharpOnStop: false);
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible && _canvas.Width > 64 && _canvas.Height > 64 && !_isLiveAnimating)
        {
            ScheduleRender();
        }
    }

    // =========================================================================
    // UI CONSTRUCTION
    // =========================================================================

    private void BuildUi()
    {
        // ---- LEFT COLUMN (~336px): Scrollable Controls + Pinned Export/Generate Actions ----
        var leftContainer = new Panel
        {
            Dock = DockStyle.Left,
            Width = 336,
            BackColor = DarkTheme.BgElevated,
            Padding = new Padding(8)
        };
        leftContainer.Paint += (_, e) =>
        {
            using var pen = new Pen(DarkTheme.BorderSubtle);
            e.Graphics.DrawRectangle(pen, 0, 0, leftContainer.Width - 1, leftContainer.Height - 1);
        };

        var bottomActions = BuildBottomActionsPanel();

        var scrollHost = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            BackColor = Color.Transparent,
            Padding = new Padding(0, 0, 4, 6)
        };

        var controlsStack = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 1,
            BackColor = Color.Transparent
        };
        controlsStack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        BuildSeedingSection(controlsStack);
        BuildLiveAnimationSection(controlsStack);
        BuildProceduralMappingSection(controlsStack);

        scrollHost.Controls.Add(controlsStack);
        leftContainer.Controls.Add(scrollHost);
        leftContainer.Controls.Add(bottomActions);

        // ---- RIGHT COLUMN: Interactive Canvas + Compact Session Gallery Bar ----
        var rightHost = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(10, 0, 0, 0),
            BackColor = Color.Transparent
        };

        var galleryBar = BuildGalleryBar();

        _canvas = new FractalCanvasControl { Dock = DockStyle.Fill };
        _canvas.PanCompleted += OnCanvasPanCompleted;
        _canvas.ZoomRequested += OnCanvasZoomRequested;
        _canvas.ViewResetRequested += OnCanvasViewReset;
        _canvas.Resize += (_, _) =>
        {
            if (Visible && _canvas.Width > 64 && _canvas.Height > 64 && !_isLiveAnimating)
                ScheduleRender();
        };

        rightHost.Controls.Add(_canvas);
        rightHost.Controls.Add(galleryBar);

        Controls.Add(rightHost);
        Controls.Add(leftContainer);
    }

    private void BuildSeedingSection(TableLayoutPanel parent)
    {
        parent.Controls.Add(MakeSectionHeader("FONTE & SEEDING (USB JITTER)"));

        _cmbSource = DarkTheme.CreateComboBox(296);
        _cmbSource.Dock = DockStyle.Top;
        _cmbSource.Items.AddRange(["Latência USB Jitter LSB", "Hopping UHF"]);
        _cmbSource.SelectedIndex = 0;
        _cmbSource.Margin = new Padding(0, 2, 0, 6);
        _cmbSource.SelectedIndexChanged += (_, _) =>
        {
            if (_isHarvesting || _isLiveAnimating)
            {
                if (_cmbSource.SelectedIndex == 1 && _bdaEngine.IsRunning) _hopTimer.Start();
                else _hopTimer.Stop();
            }
        };
        parent.Controls.Add(_cmbSource);

        parent.Controls.Add(MakeFieldLabel("Semente Hex (256-bit):"));
        var hexRow = new Panel { Dock = DockStyle.Top, Height = 26, Margin = new Padding(0, 0, 0, 5) };
        _btnCopySeed = DarkTheme.CreateButton("Copiar", DarkTheme.BgSurface, 64, 24);
        _btnCopySeed.Dock = DockStyle.Right;
        _btnCopySeed.Font = DarkTheme.SmallFont;
        _btnCopySeed.Click += (_, _) => CopySeedToClipboard();

        _txtSeedHex = new TextBox
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            BackColor = DarkTheme.BgConsole,
            ForeColor = DarkTheme.AccentEmerald,
            Font = new Font("Consolas", 8.2f, FontStyle.Bold),
            BorderStyle = BorderStyle.FixedSingle
        };
        hexRow.Controls.Add(_txtSeedHex);
        hexRow.Controls.Add(_btnCopySeed);
        parent.Controls.Add(hexRow);

        parent.Controls.Add(MakeFieldLabel("Semente UInt64:"));
        _txtSeedUInt64 = new TextBox
        {
            Dock = DockStyle.Top,
            ReadOnly = true,
            BackColor = DarkTheme.BgConsole,
            ForeColor = DarkTheme.AccentCyan,
            Font = new Font("Consolas", 8.5f, FontStyle.Bold),
            BorderStyle = BorderStyle.FixedSingle,
            Margin = new Padding(0, 0, 0, 5)
        };
        parent.Controls.Add(_txtSeedUInt64);

        _lblJitterTelemetry = new Label
        {
            Text = "Jitter: -- µs | Pico: -- µs | H: -- b/B",
            AutoSize = true,
            Font = new Font("Consolas", 8.0f),
            ForeColor = DarkTheme.TextSecondary,
            Margin = new Padding(0, 0, 0, 5)
        };
        parent.Controls.Add(_lblJitterTelemetry);

        _chkAutoEvolve = new CheckBox
        {
            Text = "Auto-evoluir a cada nova semente",
            AutoSize = true,
            ForeColor = DarkTheme.AccentCyan,
            Font = DarkTheme.UiBoldFont,
            Margin = new Padding(0, 0, 0, 6)
        };
        _chkAutoEvolve.CheckedChanged += OnAutoEvolveChanged;
        parent.Controls.Add(_chkAutoEvolve);
    }

    private void BuildLiveAnimationSection(TableLayoutPanel parent)
    {
        parent.Controls.Add(MakeSectionHeader("ANIMAÇÃO CONTÍNUA (LIVE JITTER)"));

        _btnToggleLiveAnim = DarkTheme.CreateButton("▶ Animação Contínua (Live Jitter)", DarkTheme.BgSurface, 296, 30);
        _btnToggleLiveAnim.Dock = DockStyle.Top;
        _btnToggleLiveAnim.FlatAppearance.BorderColor = DarkTheme.AccentEmerald;
        _btnToggleLiveAnim.ForeColor = DarkTheme.AccentEmerald;
        _btnToggleLiveAnim.Margin = new Padding(0, 1, 0, 4);
        _btnToggleLiveAnim.Click += (_, _) => SetLiveAnimationState(!_isLiveAnimating, renderSharpOnStop: true);
        parent.Controls.Add(_btnToggleLiveAnim);

        _btnRenderSharp = DarkTheme.CreateButton("✨ Renderizar Nítido (Resolução do Canvas)", DarkTheme.BgSurface, 296, 26);
        _btnRenderSharp.Dock = DockStyle.Top;
        _btnRenderSharp.Font = DarkTheme.SmallFont;
        _btnRenderSharp.Margin = new Padding(0, 0, 0, 4);
        _btnRenderSharp.Click += OnRenderSharpClick;
        parent.Controls.Add(_btnRenderSharp);

        (_trkJitterSensitivity, _lblJitterSensitivityVal) = AddSliderRow(
            parent,
            "Sensibilidade ao Jitter:",
            1,
            30,
            10,
            (_, _) => _lblJitterSensitivityVal.Text = $"{GetJitterSensitivity():F1}×");
        _lblJitterSensitivityVal.Text = "1.0×";

        // Optional Auto-Capture to Session Gallery + configurable max items
        var autoCapRow = new Panel { Dock = DockStyle.Top, Height = 26, Margin = new Padding(0, 2, 0, 8) };

        _numMaxGalleryItems = new NumericUpDown
        {
            Dock = DockStyle.Right,
            Width = 52,
            Minimum = 5,
            Maximum = 200,
            Value = 50,
            BackColor = DarkTheme.BgConsole,
            ForeColor = DarkTheme.AccentCyan,
            Font = new Font("Consolas", 8.2f, FontStyle.Bold),
            BorderStyle = BorderStyle.FixedSingle
        };

        var lblMax = new Label
        {
            Text = "Máx:",
            Dock = DockStyle.Right,
            Width = 32,
            TextAlign = ContentAlignment.MiddleRight,
            Font = DarkTheme.SmallFont,
            ForeColor = DarkTheme.TextMuted
        };

        _chkAutoCaptureGallery = new CheckBox
        {
            Text = "Auto-capturar p/ galeria (seed)",
            Dock = DockStyle.Fill,
            ForeColor = DarkTheme.TextSecondary,
            Font = DarkTheme.SmallFont
        };

        autoCapRow.Controls.Add(_chkAutoCaptureGallery);
        autoCapRow.Controls.Add(lblMax);
        autoCapRow.Controls.Add(_numMaxGalleryItems);
        parent.Controls.Add(autoCapRow);
    }

    private void BuildProceduralMappingSection(TableLayoutPanel parent)
    {
        parent.Controls.Add(MakeSectionHeader("MAPEAMENTO PROCEDURAL (Seed-to-Art)"));

        parent.Controls.Add(MakeFieldLabel("Algoritmo:"));
        _cmbAlgorithm = DarkTheme.CreateComboBox(296);
        _cmbAlgorithm.Dock = DockStyle.Top;
        _cmbAlgorithm.Items.AddRange([
            FractalParameters.GetAlgorithmDisplayName(FractalAlgorithm.ChaoticJulia),
            FractalParameters.GetAlgorithmDisplayName(FractalAlgorithm.PerturbedBurningShip),
            FractalParameters.GetAlgorithmDisplayName(FractalAlgorithm.GenerativeRfSpirals),
            FractalParameters.GetAlgorithmDisplayName(FractalAlgorithm.FlowFieldNebula)
        ]);
        _cmbAlgorithm.SelectedIndex = 0;
        _cmbAlgorithm.Margin = new Padding(0, 1, 0, 6);
        _cmbAlgorithm.SelectedIndexChanged += OnAlgorithmChanged;
        parent.Controls.Add(_cmbAlgorithm);

        parent.Controls.Add(MakeFieldLabel("Mapeamento de Cores:"));
        _cmbColorPalette = DarkTheme.CreateComboBox(296);
        _cmbColorPalette.Dock = DockStyle.Top;
        _cmbColorPalette.Items.AddRange([
            FractalParameters.GetPaletteDisplayName(FractalColorPalette.DerivedFromSeed),
            FractalParameters.GetPaletteDisplayName(FractalColorPalette.RfJitterPalette),
            FractalParameters.GetPaletteDisplayName(FractalColorPalette.NeonCyber),
            FractalParameters.GetPaletteDisplayName(FractalColorPalette.ThermalSpectrum)
        ]);
        _cmbColorPalette.SelectedIndex = 0;
        _cmbColorPalette.Margin = new Padding(0, 1, 0, 6);
        _cmbColorPalette.SelectedIndexChanged += OnPaletteChanged;
        parent.Controls.Add(_cmbColorPalette);

        parent.Controls.Add(MakeFieldLabel("Paleta Ativa (5 blocos extraídos da seed):"));
        var swatchGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 36,
            ColumnCount = 5,
            RowCount = 1,
            BackColor = DarkTheme.BgConsole,
            Margin = new Padding(0, 1, 0, 8),
            Padding = new Padding(2)
        };
        swatchGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        for (int i = 0; i < 5; i++)
        {
            swatchGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20f));
            var p = new Panel { Dock = DockStyle.Fill, Margin = new Padding(1) };
            var lbl = new Label
            {
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Consolas", 6.8f, FontStyle.Bold),
                BackColor = Color.Transparent
            };
            p.Controls.Add(lbl);
            _swatchPanels[i] = p;
            _swatchLabels[i] = lbl;
            swatchGrid.Controls.Add(p, i, 0);
        }
        parent.Controls.Add(swatchGrid);

        (_trkIterations, _lblIterationsVal) = AddSliderRow(parent, "Iterações Máximas:", 50, 600, 220, OnSliderChanged);
        (_trkChaos, _lblChaosVal) = AddSliderRow(parent, "Fator de Caos (C):", 0, 100, 50, OnSliderChanged);
        (_trkZoom, _lblZoomVal) = AddSliderRow(parent, "Escala / Zoom:", 10, 500, 100, OnZoomSliderChanged);
        (_trkDistortion, _lblDistortionVal) = AddSliderRow(parent, "Distorção / Ruído:", 0, 100, 25, OnSliderChanged);
    }

    private Panel BuildBottomActionsPanel()
    {
        var panel = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 140,
            BackColor = DarkTheme.BgElevated,
            Padding = new Padding(0, 6, 0, 0)
        };

        _btnGenerateArt = DarkTheme.CreateButton("▶ Iniciar / Gerar Nova Arte", DarkTheme.AccentBlue, 310, 30);
        _btnGenerateArt.Dock = DockStyle.Top;
        _btnGenerateArt.Click += OnGenerateNewArtClick;

        var hudCheckRow = new Panel { Dock = DockStyle.Top, Height = 24, Padding = new Padding(2, 4, 0, 0) };
        _chkIncludeHud = new CheckBox
        {
            Text = "Incluir rodapé HUD (Seed/Jitter) no PNG",
            Dock = DockStyle.Fill,
            Checked = true,
            ForeColor = DarkTheme.TextSecondary,
            Font = DarkTheme.SmallFont
        };
        hudCheckRow.Controls.Add(_chkIncludeHud);

        var pngRow = new Panel { Dock = DockStyle.Top, Height = 36, Padding = new Padding(0, 4, 0, 0) };
        _cmbExportRes = DarkTheme.CreateComboBox(146);
        _cmbExportRes.Dock = DockStyle.Left;
        _cmbExportRes.Items.AddRange([
            "Canvas Atual",
            "Full HD 1920x1080",
            "2K 2560x1440"
        ]);
        _cmbExportRes.SelectedIndex = 1;

        _btnSavePng = DarkTheme.CreateButton("💾 Exportar PNG", DarkTheme.BgSurface, 160, 28);
        _btnSavePng.Dock = DockStyle.Fill;
        _btnSavePng.FlatAppearance.BorderColor = DarkTheme.AccentCyan;
        _btnSavePng.Click += OnExportPngClick;

        pngRow.Controls.Add(_btnSavePng);
        pngRow.Controls.Add(new Panel { Dock = DockStyle.Left, Width = 6 });
        pngRow.Controls.Add(_cmbExportRes);

        var jsonRow = new Panel { Dock = DockStyle.Top, Height = 34, Padding = new Padding(0, 5, 0, 0) };
        _btnExportJson = DarkTheme.CreateButton("📄 Exportar Parâmetros (.json)", DarkTheme.BgSurface, 310, 27);
        _btnExportJson.Dock = DockStyle.Fill;
        _btnExportJson.Font = DarkTheme.SmallFont;
        _btnExportJson.Click += OnExportJsonClick;
        jsonRow.Controls.Add(_btnExportJson);

        // Reverse add order for Dock=Top stacking
        panel.Controls.Add(jsonRow);
        panel.Controls.Add(pngRow);
        panel.Controls.Add(hudCheckRow);
        panel.Controls.Add(_btnGenerateArt);
        return panel;
    }

    private Panel BuildGalleryBar()
    {
        var bar = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 46,
            BackColor = DarkTheme.BgElevated,
            Padding = new Padding(8, 8, 8, 8)
        };
        bar.Paint += (_, e) =>
        {
            using var pen = new Pen(DarkTheme.BorderSubtle);
            e.Graphics.DrawRectangle(pen, 0, 0, bar.Width - 1, bar.Height - 1);
        };

        var leftFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Left,
            AutoSize = true,
            WrapContents = false,
            BackColor = Color.Transparent,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };

        _btnCaptureFrame = DarkTheme.CreateButton("+ Capturar Frame", DarkTheme.AccentBlue, 132, 28);
        _btnCaptureFrame.Font = DarkTheme.UiBoldFont;
        _btnCaptureFrame.Margin = new Padding(0, 0, 8, 0);
        _btnCaptureFrame.Click += OnCaptureFrameClick;

        _lblGalleryCount = new Label
        {
            Text = "Galeria: 0 frames",
            AutoSize = true,
            Font = new Font("Consolas", 8.8f, FontStyle.Bold),
            ForeColor = DarkTheme.AccentCyan,
            Margin = new Padding(2, 6, 10, 0)
        };

        _btnClearGallery = DarkTheme.CreateButton("Limpar Galeria", DarkTheme.BgSurface, 108, 28);
        _btnClearGallery.Font = DarkTheme.SmallFont;
        _btnClearGallery.Margin = new Padding(0, 0, 8, 0);
        _btnClearGallery.Click += OnClearGalleryClick;

        _btnExportGalleryHtml = DarkTheme.CreateButton("🌐 Exportar Galeria HTML Offline (.html)", DarkTheme.BgSurface, 248, 28);
        _btnExportGalleryHtml.Font = DarkTheme.UiBoldFont;
        _btnExportGalleryHtml.FlatAppearance.BorderColor = DarkTheme.AccentEmerald;
        _btnExportGalleryHtml.ForeColor = DarkTheme.AccentEmerald;
        _btnExportGalleryHtml.Margin = new Padding(0);
        _btnExportGalleryHtml.Click += OnExportOfflineGalleryClick;

        leftFlow.Controls.AddRange([_btnCaptureFrame, _lblGalleryCount, _btnClearGallery, _btnExportGalleryHtml]);

        _lblFooterStatus = new Label
        {
            Text = "Pronto",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleRight,
            Font = new Font("Consolas", 8.2f),
            ForeColor = DarkTheme.TextMuted,
            AutoEllipsis = true
        };

        bar.Controls.Add(_lblFooterStatus);
        bar.Controls.Add(leftFlow);
        return bar;
    }

    private static (TrackBar Bar, Label ValueLabel) AddSliderRow(
        TableLayoutPanel parent,
        string caption,
        int min,
        int max,
        int initial,
        EventHandler onChanged)
    {
        var hdr = new Panel { Dock = DockStyle.Top, Height = 17, Margin = new Padding(0, 2, 0, 0) };
        var lblName = new Label
        {
            Text = caption,
            Dock = DockStyle.Left,
            AutoSize = true,
            Font = DarkTheme.SmallFont,
            ForeColor = DarkTheme.TextSecondary
        };
        var lblVal = new Label
        {
            Text = initial.ToString(CultureInfo.InvariantCulture),
            Dock = DockStyle.Right,
            AutoSize = true,
            Font = new Font("Consolas", 8.3f, FontStyle.Bold),
            ForeColor = DarkTheme.AccentCyan
        };
        hdr.Controls.Add(lblName);
        hdr.Controls.Add(lblVal);
        parent.Controls.Add(hdr);

        var bar = new TrackBar
        {
            Dock = DockStyle.Top,
            Height = 25,
            AutoSize = false,
            Minimum = min,
            Maximum = max,
            Value = Math.Clamp(initial, min, max),
            TickStyle = TickStyle.None,
            BackColor = DarkTheme.BgElevated,
            Margin = new Padding(0, 0, 0, 2)
        };
        bar.ValueChanged += onChanged;
        parent.Controls.Add(bar);

        return (bar, lblVal);
    }

    // =========================================================================
    // LIVE JITTER CONTINUOUS ANIMATION (SMOOTH LERP / EMA)
    // =========================================================================

    private double GetJitterSensitivity() => _trkJitterSensitivity != null ? _trkJitterSensitivity.Value / 10.0 : 1.0;

    private void SetLiveAnimationState(bool enabled, bool renderSharpOnStop)
    {
        if (_isLiveAnimating == enabled) return;
        _isLiveAnimating = enabled;

        if (_isLiveAnimating)
        {
            EnsureJitterSourceReady(startContinuous: false);
            if (_bdaEngine.IsRunning && _cmbSource.SelectedIndex == 1)
                _hopTimer.Start();

            _btnToggleLiveAnim.Text = "⏸ Pausar Animação (Live Jitter)";
            _btnToggleLiveAnim.BackColor = Color.FromArgb(62, 46, 16);
            _btnToggleLiveAnim.FlatAppearance.BorderColor = DarkTheme.AccentAmber;
            _btnToggleLiveAnim.ForeColor = DarkTheme.AccentAmber;

            _canvas.SetStatusBadge("● LIVE JITTER", DarkTheme.AccentEmerald);
            SetFooterStatus("Animação Live Jitter ativa (preview dinâmico)", DarkTheme.AccentEmerald);
            _liveAnimTimer.Start();

            _logCallback(new DiagnosticLogEntry
            {
                Level = LogLevel.Info,
                Stage = "ART-LIVE",
                Message = $"Animação contínua Live Jitter iniciada (sensibilidade={GetJitterSensitivity():F1}×, fonte={(_bdaEngine.IsRunning ? "ZT-UB10 USB LSB" : "Stopwatch LSB")})."
            });
        }
        else
        {
            _liveAnimTimer.Stop();
            if (!_isHarvesting) _hopTimer.Stop();

            _btnToggleLiveAnim.Text = "▶ Animação Contínua (Live Jitter)";
            _btnToggleLiveAnim.BackColor = DarkTheme.BgSurface;
            _btnToggleLiveAnim.FlatAppearance.BorderColor = DarkTheme.AccentEmerald;
            _btnToggleLiveAnim.ForeColor = DarkTheme.AccentEmerald;

            _canvas.SetStatusBadge(null);

            if (renderSharpOnStop && !IsDisposed)
            {
                SetFooterStatus("Pausado — renderizando frame nítido...", DarkTheme.AccentCyan);
                TriggerAsyncRender(fastPreview: false);
            }
        }
    }

    private void OnRenderSharpClick(object? sender, EventArgs e)
    {
        if (_isLiveAnimating)
        {
            SetLiveAnimationState(enabled: false, renderSharpOnStop: true);
        }
        else
        {
            SetFooterStatus("Renderizando frame nítido...", DarkTheme.AccentCyan);
            TriggerAsyncRender(fastPreview: false);
        }
    }

    private void OnLiveAnimTimerTick(object? sender, EventArgs e)
    {
        if (!_isLiveAnimating || IsDisposed || _canvas.Width < 64 || _canvas.Height < 64) return;

        // 1. Sample fresh LSB jitter delta from ZT-UB10 COM/USB latency (or Stopwatch LSB fallback)
        JitterModulationSample sample;
        if (_bdaEngine.IsRunning)
        {
            long t0 = Stopwatch.GetTimestamp();
            SignalTelemetry tel = _bdaEngine.ReadTelemetry(suppressAutoLog: true);
            long dt = Stopwatch.GetTimestamp() - t0;
            _rngEngine.IngestDriverSample(tel.NodeReadings, tel.RawStrength, tel.QualityPercent, dt);
            sample = _rngEngine.LatestJitterModulation;
        }
        else
        {
            sample = _rngEngine.SampleLocalTimerJitter();
        }

        double sens = GetJitterSensitivity();

        // 2. Smooth EMA filter over raw Stopwatch LSB jitter deltas
        _emaX += 0.14 * (sample.LsbSignedX - _emaX);
        _emaY += 0.14 * (sample.LsbSignedY - _emaY);
        _emaMag += 0.12 * (sample.LsbMagnitude - _emaMag);

        // 3. Smoothly orbit complex constant C around base seed point via Lerp
        _orbitAngle += (0.042 + _emaMag * 0.068) * sens;
        double orbitRadius = (0.010 + _emaMag * 0.022) * sens;
        double targetOrbitX = Math.Cos(_orbitAngle) * orbitRadius + _emaX * 0.012 * sens;
        double targetOrbitY = Math.Sin(_orbitAngle * 1.13) * orbitRadius + _emaY * 0.012 * sens;

        _params.OrbitOffsetX += 0.18 * (targetOrbitX - _params.OrbitOffsetX);
        _params.OrbitOffsetY += 0.18 * (targetOrbitY - _params.OrbitOffsetY);
        _params.ConstantCReal = Math.Round(_baseCReal + _params.OrbitOffsetX, 5);
        _params.ConstantCImag = Math.Round(_baseCImag + _params.OrbitOffsetY, 5);

        // 4. Continuous smooth palette color cycling phase
        _params.ColorPhase = (_params.ColorPhase + (0.0045 + _emaMag * 0.0095) * sens) % 2.0;

        // 5. Micro-breathing modulation for Flow Field / Spirals / Burning Ship distortion
        _breathPhase += (0.055 + _emaMag * 0.04) * sens;
        double targetBreath = Math.Sin(_breathPhase) * 0.16 * sens + _emaX * 0.07 * sens;
        _params.BreathOffset += 0.16 * (targetBreath - _params.BreathOffset);

        // Update lightweight UI readouts without triggering slider events
        _lblChaosVal.Text = $"{_params.ChaosFactor:F2} (C={_params.ConstantCReal:F3}{(_params.ConstantCImag >= 0 ? "+" : "")}{_params.ConstantCImag:F3}i)";
        UpdateJitterLabel();

        // 6. Non-overlapping async preview render (512x288 or 640x360) so UI stays 100% responsive
        if (!_liveRenderInFlight && !_isExportingPng)
        {
            TriggerLivePreviewRender();
        }
    }

    private async void TriggerLivePreviewRender()
    {
        if (IsDisposed || _canvas.Width < 64 || _canvas.Height < 64) return;

        _liveRenderInFlight = true;
        FractalParameters snapshot = _params.Clone();
        snapshot.JitterMicros = _bdaEngine.IsRunning ? _rngEngine.CurrentJitterMicros : _rngEngine.LatestJitterModulation.JitterMicros;
        snapshot.PeakJitterMicros = _rngEngine.PeakJitterMicros;
        snapshot.RawShannonEntropy = _rngEngine.RawShannonEntropy;

        (int previewW, int previewH) = ComputeDynamicPreviewSize(snapshot.Algorithm, _canvas.Width, _canvas.Height);

        try
        {
            FractalRenderResult result = await Task.Run(() =>
                FractalArtRenderer.Render(snapshot, previewW, previewH, CancellationToken.None, fastPreview: true));

            if (IsDisposed || !_isLiveAnimating)
            {
                result.Bitmap.Dispose();
                return;
            }

            _lastRenderMs = result.ElapsedMs;
            string hud = BuildHudText(snapshot, result.ElapsedMs, isLivePreview: true, previewW, previewH);
            _canvas.SetRenderedImage(result.Bitmap, hud);
        }
        catch
        {
            // Keep animation resilient to transient cancellation/disposal
        }
        finally
        {
            _liveRenderInFlight = false;
        }
    }

    private static (int Width, int Height) ComputeDynamicPreviewSize(FractalAlgorithm alg, int canvasW, int canvasH)
    {
        // Use 512x288 budget for heavier FBM/BurningShip and 640x360 for Julia/Spirals, preserving aspect ratio
        int maxW = alg is FractalAlgorithm.FlowFieldNebula or FractalAlgorithm.PerturbedBurningShip ? 512 : 640;
        int maxH = alg is FractalAlgorithm.FlowFieldNebula or FractalAlgorithm.PerturbedBurningShip ? 288 : 360;

        double aspect = canvasW / (double)Math.Max(1, canvasH);
        int w = Math.Min(canvasW, maxW);
        int h = (int)Math.Round(w / aspect);
        if (h > maxH)
        {
            h = Math.Min(canvasH, maxH);
            w = (int)Math.Round(h * aspect);
        }

        return (Math.Max(192, w), Math.Max(128, h));
    }

    // =========================================================================
    // USB JITTER SEEDING & AUTO-EVOLUTION
    // =========================================================================

    private void OnGenerateNewArtClick(object? sender, EventArgs e)
    {
        EnsureJitterSourceReady(startContinuous: _chkAutoEvolve.Checked);

        if (_bdaEngine.IsRunning)
        {
            for (int i = 0; i < 8; i++)
            {
                long t0 = Stopwatch.GetTimestamp();
                SignalTelemetry tel = _bdaEngine.ReadTelemetry(suppressAutoLog: true);
                long dt = Stopwatch.GetTimestamp() - t0;
                _rngEngine.IngestDriverSample(tel.NodeReadings, tel.RawStrength, tel.QualityPercent, dt);
            }
        }

        RngSeedEventArgs seedArgs = _rngEngine.ForceGenerateSeed();
        if (!string.Equals(_params.SeedHex, seedArgs.SeedHex, StringComparison.Ordinal))
        {
            ApplySeedAndRender(seedArgs, logSeedInjection: true, autoCaptureGallery: _chkAutoCaptureGallery.Checked);
        }
    }

    private void OnAutoEvolveChanged(object? sender, EventArgs e)
    {
        if (_chkAutoEvolve.Checked)
        {
            EnsureJitterSourceReady(startContinuous: true);
        }
        else
        {
            _isHarvesting = false;
            _jitterTimer.Stop();
            if (!_isLiveAnimating) _hopTimer.Stop();
        }
    }

    private void EnsureJitterSourceReady(bool startContinuous)
    {
        if (!_bdaEngine.IsRunning && _getSelectedDevice() != null)
        {
            _ = _ensureBdaRunning(DefaultHopFreqsKHz[0]);
        }

        if (startContinuous && _bdaEngine.IsRunning)
        {
            _isHarvesting = true;
            _jitterTimer.Start();
            if (_cmbSource.SelectedIndex == 1)
                _hopTimer.Start();
        }
    }

    private void OnJitterTimerTick(object? sender, EventArgs e)
    {
        if (!_isHarvesting || !_bdaEngine.IsRunning) return;

        // Avoid double-polling when Live Animation is already polling ZT-UB10 on its own fast tick
        if (_isLiveAnimating) return;

        long t0 = Stopwatch.GetTimestamp();
        SignalTelemetry tel = _bdaEngine.ReadTelemetry(suppressAutoLog: true);
        long dt = Stopwatch.GetTimestamp() - t0;
        _rngEngine.IngestDriverSample(tel.NodeReadings, tel.RawStrength, tel.QualityPercent, dt);

        UpdateJitterLabel();
    }

    private void OnHopTimerTick(object? sender, EventArgs e)
    {
        if ((!_isHarvesting && !_isLiveAnimating) || !_bdaEngine.IsRunning || _cmbSource.SelectedIndex != 1) return;

        int nextFreq = DefaultHopFreqsKHz[_hopIndex % DefaultHopFreqsKHz.Length];
        _hopIndex++;
        _ = _bdaEngine.TuneToFrequency(nextFreq, verbose: false, useDirectFrequencyFilter: false);
    }

    private void OnHardwareSeedGenerated(RngSeedEventArgs args)
    {
        if (IsDisposed) return;

        if (InvokeRequired)
        {
            BeginInvoke(() => HandleIncomingSeedOnUi(args));
            return;
        }

        HandleIncomingSeedOnUi(args);
    }

    private void HandleIncomingSeedOnUi(RngSeedEventArgs args)
    {
        UpdateJitterLabel();

        if (_chkAutoEvolve.Checked)
        {
            ApplySeedAndRender(args, logSeedInjection: true, autoCaptureGallery: _chkAutoCaptureGallery.Checked);
        }
        else if (_chkAutoCaptureGallery.Checked && Visible)
        {
            // Capture current animated/active artwork on each fresh SHA-256 seed if requested
            CaptureCurrentFrameToGallery(isAutoCapture: true);
        }
    }

    private void ApplySeedAndRender(RngSeedEventArgs args, bool logSeedInjection, bool autoCaptureGallery)
    {
        FractalAlgorithm alg = (FractalAlgorithm)Math.Clamp(_cmbAlgorithm.SelectedIndex, 0, 3);
        FractalColorPalette pal = (FractalColorPalette)Math.Clamp(_cmbColorPalette.SelectedIndex, 0, 3);

        double prevColorPhase = _isLiveAnimating ? _params.ColorPhase : 0.0;
        _params = FractalArtRenderer.DeriveFromSeed(
            args.SeedBytes,
            alg,
            pal,
            args.CurrentJitterMicros,
            args.PeakJitterMicros,
            args.RawShannonEntropy);
        _params.ColorPhase = prevColorPhase;
        CaptureBaseConstantC();

        SyncUiFromParameters();
        _logNextRenderAsSeedInjection = logSeedInjection;
        _autoCaptureNextSeedRender = autoCaptureGallery;
        TriggerAsyncRender(fastPreview: _isLiveAnimating);
    }

    private void CaptureBaseConstantC()
    {
        _baseCReal = _params.ConstantCReal;
        _baseCImag = _params.ConstantCImag;
        _params.OrbitOffsetX = 0.0;
        _params.OrbitOffsetY = 0.0;
        _params.BreathOffset = 0.0;
    }

    // =========================================================================
    // UI PARAMETER INTERACTION & INTERACTIVE CANVAS ZOOM / PAN
    // =========================================================================

    private void OnAlgorithmChanged(object? sender, EventArgs e)
    {
        if (_suppressControlEvents) return;
        FractalAlgorithm alg = (FractalAlgorithm)Math.Clamp(_cmbAlgorithm.SelectedIndex, 0, 3);
        FractalColorPalette pal = (FractalColorPalette)Math.Clamp(_cmbColorPalette.SelectedIndex, 0, 3);

        _params = FractalArtRenderer.DeriveFromSeed(
            _params.SeedBytes,
            alg,
            pal,
            _rngEngine.CurrentJitterMicros,
            _rngEngine.PeakJitterMicros,
            _rngEngine.RawShannonEntropy);
        CaptureBaseConstantC();

        SyncUiFromParameters();
        if (!_isLiveAnimating) ScheduleRender();
    }

    private void OnPaletteChanged(object? sender, EventArgs e)
    {
        if (_suppressControlEvents) return;
        _params.ColorPalette = (FractalColorPalette)Math.Clamp(_cmbColorPalette.SelectedIndex, 0, 3);
        _params.Swatches = FractalArtRenderer.ResolveSwatches(_params.SeedBytes, _params.ColorPalette);
        UpdateSwatchBar(_params.Swatches);
        if (!_isLiveAnimating) ScheduleRender();
    }

    private void OnSliderChanged(object? sender, EventArgs e)
    {
        if (_suppressControlEvents) return;
        _params.MaxIterations = _trkIterations.Value;
        _params.ChaosFactor = _trkChaos.Value / 100.0;
        _params.Distortion = _trkDistortion.Value / 100.0;
        FractalArtRenderer.RecomputeConstantCForChaos(_params);
        _baseCReal = _params.ConstantCReal;
        _baseCImag = _params.ConstantCImag;
        _params.ConstantCReal = Math.Round(_baseCReal + _params.OrbitOffsetX, 5);
        _params.ConstantCImag = Math.Round(_baseCImag + _params.OrbitOffsetY, 5);

        _lblIterationsVal.Text = _params.MaxIterations.ToString(CultureInfo.InvariantCulture);
        _lblChaosVal.Text = $"{_params.ChaosFactor:F2} (C={_params.ConstantCReal:F3}{(_params.ConstantCImag >= 0 ? "+" : "")}{_params.ConstantCImag:F3}i)";
        _lblDistortionVal.Text = $"{_params.Distortion:F2}";
        if (!_isLiveAnimating) ScheduleRender();
    }

    private void OnZoomSliderChanged(object? sender, EventArgs e)
    {
        if (_suppressControlEvents) return;
        double norm = (_trkZoom.Value - 10) / 490.0;
        _params.Zoom = Math.Pow(2.0, -2.0 + norm * 8.0);
        _lblZoomVal.Text = $"{_params.Zoom:F2}×";
        if (!_isLiveAnimating) ScheduleRender();
    }

    private void OnCanvasPanCompleted(double dxPixels, double dyPixels)
    {
        int minSide = Math.Max(64, Math.Min(_canvas.Width, _canvas.Height));
        double worldSpan = _params.Algorithm == FractalAlgorithm.GenerativeRfSpirals
            ? 1.0 / (0.215 * Math.Max(0.1, _params.Zoom))
            : 3.1 / Math.Max(0.1, _params.Zoom);

        _params.CenterX -= (dxPixels / minSide) * worldSpan;
        _params.CenterY -= (dyPixels / minSide) * worldSpan;
        if (!_isLiveAnimating) TriggerAsyncRender(fastPreview: false);
    }

    private void OnCanvasZoomRequested(double factor, double normOffsetX, double normOffsetY)
    {
        double oldZoom = _params.Zoom;
        double newZoom = Math.Clamp(oldZoom * factor, 0.2, 5000.0);

        double oldSpan = _params.Algorithm == FractalAlgorithm.GenerativeRfSpirals
            ? 1.0 / (0.215 * oldZoom)
            : 3.1 / oldZoom;
        double newSpan = _params.Algorithm == FractalAlgorithm.GenerativeRfSpirals
            ? 1.0 / (0.215 * newZoom)
            : 3.1 / newZoom;

        _params.CenterX += normOffsetX * (oldSpan - newSpan);
        _params.CenterY += normOffsetY * (oldSpan - newSpan);
        _params.Zoom = newZoom;

        SyncZoomSliderFromValue(newZoom);
        if (!_isLiveAnimating) TriggerAsyncRender(fastPreview: false);
    }

    private void OnCanvasViewReset()
    {
        _params = FractalArtRenderer.DeriveFromSeed(
            _params.SeedBytes,
            _params.Algorithm,
            _params.ColorPalette,
            _rngEngine.CurrentJitterMicros,
            _rngEngine.PeakJitterMicros,
            _rngEngine.RawShannonEntropy);
        CaptureBaseConstantC();
        SyncUiFromParameters();
        if (!_isLiveAnimating) TriggerAsyncRender(fastPreview: false);
    }

    // =========================================================================
    // ASYNC RENDERING (Task.Run + Parallel.For + LockBits)
    // =========================================================================

    private void ScheduleRender()
    {
        _renderDebounceTimer.Stop();
        _renderDebounceTimer.Start();
    }

    private async void TriggerAsyncRender(bool fastPreview)
    {
        if (IsDisposed || _canvas.Width < 64 || _canvas.Height < 64) return;

        _renderCts?.Cancel();
        _renderCts?.Dispose();
        _renderCts = new CancellationTokenSource();
        CancellationToken ct = _renderCts.Token;

        FractalParameters snapshot = _params.Clone();
        snapshot.JitterMicros = _rngEngine.CurrentJitterMicros;
        snapshot.PeakJitterMicros = _rngEngine.PeakJitterMicros;
        snapshot.RawShannonEntropy = _rngEngine.RawShannonEntropy;

        (int renderW, int renderH) = fastPreview
            ? ComputeDynamicPreviewSize(snapshot.Algorithm, _canvas.Width, _canvas.Height)
            : (_canvas.Width, _canvas.Height);

        bool shouldLogInjection = _logNextRenderAsSeedInjection;
        bool shouldAutoCapture = _autoCaptureNextSeedRender;
        _logNextRenderAsSeedInjection = false;
        _autoCaptureNextSeedRender = false;

        if (!_isLiveAnimating)
            _canvas.IsRendering = true;

        try
        {
            FractalRenderResult result = await Task.Run(() =>
                FractalArtRenderer.Render(snapshot, renderW, renderH, ct, fastPreview), ct);

            if (ct.IsCancellationRequested || IsDisposed)
            {
                result.Bitmap.Dispose();
                return;
            }

            _lastRenderMs = result.ElapsedMs;
            string hud = BuildHudText(snapshot, result.ElapsedMs, isLivePreview: fastPreview, renderW, renderH);
            _canvas.SetRenderedImage(result.Bitmap, hud);

            if (!fastPreview && !_isLiveAnimating)
                SetFooterStatus($"Nítido ({renderW}×{renderH}) em {result.ElapsedMs} ms", DarkTheme.TextMuted);

            if (shouldLogInjection)
            {
                string algName = FractalParameters.GetAlgorithmDisplayName(snapshot.Algorithm);
                string seedPrefix = snapshot.SeedHex.Length >= 16 ? snapshot.SeedHex[..16] : snapshot.SeedHex;
                _logCallback(new DiagnosticLogEntry
                {
                    Level = LogLevel.Success,
                    Stage = "ART",
                    Message = $"Nova semente SHA-256 injetada (seed={seedPrefix}... | UInt64={snapshot.SeedUInt64} | Jitter={snapshot.JitterMicros:F1} µs) → \"{algName}\" renderizado em {result.ElapsedMs} ms ({result.Width}×{result.Height})."
                });
            }

            if (shouldAutoCapture)
            {
                CaptureBitmapToGallery(result.Bitmap, snapshot, isAutoCapture: true);
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer slider/zoom/seed event
        }
        catch (Exception ex)
        {
            _logCallback(new DiagnosticLogEntry
            {
                Level = LogLevel.Error,
                Stage = "ART",
                Message = $"Erro ao renderizar fractal: {ex.Message}",
                HResult = ex.HResult
            });
        }
        finally
        {
            if (!IsDisposed && !ct.IsCancellationRequested)
                _canvas.IsRendering = false;
        }
    }

    // =========================================================================
    // DEDICATED PNG EXPORT (CANVAS / FULL HD / 2K + OPTIONAL HUD)
    // =========================================================================

    private async void OnExportPngClick(object? sender, EventArgs e)
    {
        if (_isExportingPng) return;

        (int targetW, int targetH, string resLabel) = _cmbExportRes.SelectedIndex switch
        {
            0 => (Math.Max(640, _canvas.Width), Math.Max(480, _canvas.Height), "Canvas Atual"),
            2 => (2560, 1440, "2K 2560x1440"),
            _ => (1920, 1080, "Full HD 1920x1080")
        };

        // Snapshot exact current state (including live animation C orbit, color phase, breath, zoom, pan)
        FractalParameters snap = _params.Clone();
        snap.JitterMicros = _bdaEngine.IsRunning ? _rngEngine.CurrentJitterMicros : _rngEngine.LatestJitterModulation.JitterMicros;
        snap.PeakJitterMicros = _rngEngine.PeakJitterMicros;
        snap.RawShannonEntropy = _rngEngine.RawShannonEntropy;
        bool includeHud = _chkIncludeHud.Checked;

        DateTime now = DateTime.Now;
        string defaultName = OfflineGalleryExporter.BuildStandardPngFilename(now, snap.SeedHex);

        using var dlg = new SaveFileDialog
        {
            Title = $"Exportar PNG — {resLabel} ({targetW}×{targetH})",
            Filter = "Imagem PNG (*.png)|*.png",
            DefaultExt = "png",
            FileName = defaultName
        };

        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        _isExportingPng = true;
        _btnSavePng.Enabled = false;
        _btnSavePng.Text = "⏳ Exportando...";
        _canvas.SetStatusBadge($"⏳ Exportando PNG {targetW}×{targetH}...", DarkTheme.AccentAmber);
        SetFooterStatus($"⏳ Renderizando PNG {targetW}×{targetH} em segundo plano...", DarkTheme.AccentAmber);

        try
        {
            FractalRenderResult result = await Task.Run(() =>
            {
                FractalRenderResult r = FractalArtRenderer.Render(snap, targetW, targetH, CancellationToken.None, fastPreview: false);
                if (includeHud)
                {
                    string hud = BuildHudText(snap, r.ElapsedMs, isLivePreview: false, targetW, targetH);
                    FractalArtRenderer.DrawHudFooter(r.Bitmap, hud);
                }
                r.Bitmap.Save(dlg.FileName, System.Drawing.Imaging.ImageFormat.Png);
                return r;
            });

            result.Bitmap.Dispose();

            SetFooterStatus($"✓ PNG salvo ({targetW}×{targetH}, {result.ElapsedMs} ms)", DarkTheme.AccentEmerald);
            _logCallback(new DiagnosticLogEntry
            {
                Level = LogLevel.Success,
                Stage = "ART-EXPORT",
                Message = $"PNG exportado ({targetW}×{targetH}, HUD={(includeHud ? "Sim" : "Não")}, {result.ElapsedMs} ms): {dlg.FileName}"
            });
        }
        catch (Exception ex)
        {
            SetFooterStatus("Erro ao exportar PNG", DarkTheme.AccentRed);
            _logCallback(new DiagnosticLogEntry
            {
                Level = LogLevel.Error,
                Stage = "ART-EXPORT",
                Message = $"Falha ao exportar PNG: {ex.Message}",
                HResult = ex.HResult
            });
        }
        finally
        {
            _isExportingPng = false;
            if (!IsDisposed)
            {
                _btnSavePng.Enabled = true;
                _btnSavePng.Text = "💾 Exportar PNG";
                _canvas.SetStatusBadge(_isLiveAnimating ? "● LIVE JITTER" : null, DarkTheme.AccentEmerald);
            }
        }
    }

    // =========================================================================
    // SESSION GALLERY & SINGLE-FILE OFFLINE HTML GALLERY EXPORT
    // =========================================================================

    private void OnCaptureFrameClick(object? sender, EventArgs e)
    {
        CaptureCurrentFrameToGallery(isAutoCapture: false);
    }

    private void CaptureCurrentFrameToGallery(bool isAutoCapture)
    {
        FractalParameters snap = _params.Clone();
        snap.JitterMicros = _bdaEngine.IsRunning ? _rngEngine.CurrentJitterMicros : _rngEngine.LatestJitterModulation.JitterMicros;
        snap.PeakJitterMicros = _rngEngine.PeakJitterMicros;
        snap.RawShannonEntropy = _rngEngine.RawShannonEntropy;

        using Bitmap? cloned = _canvas.CloneCurrentBitmap();
        if (cloned != null)
        {
            CaptureBitmapToGallery(cloned, snap, isAutoCapture);
            return;
        }

        // If canvas hasn't rendered yet, render a clean snapshot synchronously for capture
        int w = Math.Max(640, _canvas.Width);
        int h = Math.Max(360, _canvas.Height);
        FractalRenderResult rendered = FractalArtRenderer.Render(snap, w, h, CancellationToken.None, fastPreview: false);
        using (rendered.Bitmap)
        {
            CaptureBitmapToGallery(rendered.Bitmap, snap, isAutoCapture);
        }
    }

    private void CaptureBitmapToGallery(Bitmap bmp, FractalParameters snap, bool isAutoCapture)
    {
        int maxItems = (int)_numMaxGalleryItems.Value;
        while (_gallery.Count >= maxItems)
        {
            _gallery.RemoveAt(0);
        }

        string base64Png = OfflineGalleryExporter.EncodeBitmapToPngBase64(bmp);
        var item = new CapturedArtItem
        {
            Id = $"{DateTime.Now:yyyyMMddHHmmssfff}_{Guid.NewGuid().ToString("N")[..6]}",
            ImagePngBase64 = base64Png,
            Timestamp = DateTime.Now,
            SeedHex = snap.SeedHex,
            SeedUInt64 = snap.SeedUInt64,
            JitterMicros = Math.Round(snap.JitterMicros, 3),
            PeakJitterMicros = Math.Round(snap.PeakJitterMicros, 3),
            RawShannonEntropy = Math.Round(snap.RawShannonEntropy, 4),
            Algorithm = FractalParameters.GetAlgorithmDisplayName(snap.Algorithm),
            AlgorithmId = snap.Algorithm.ToString(),
            ColorPalette = FractalParameters.GetPaletteDisplayName(snap.ColorPalette),
            ConstantCReal = snap.ConstantCReal,
            ConstantCImag = snap.ConstantCImag,
            MaxIterations = snap.MaxIterations,
            ChaosFactor = Math.Round(snap.ChaosFactor, 4),
            Zoom = Math.Round(snap.Zoom, 4),
            Distortion = Math.Round(snap.Distortion, 4),
            ColorPhase = Math.Round(snap.ColorPhase, 4),
            CenterX = snap.CenterX,
            CenterY = snap.CenterY,
            Width = bmp.Width,
            Height = bmp.Height,
            PaletteHex = snap.Swatches.Select(FractalArtRenderer.ToHex).ToArray()
        };

        _gallery.Add(item);
        UpdateGalleryCounterLabel();

        string seedPref = item.SeedHex.Length >= 8 ? item.SeedHex[..8] : item.SeedHex;
        SetFooterStatus($"✓ Frame #{_gallery.Count} capturado ({seedPref}…)", DarkTheme.AccentEmerald);

        if (!isAutoCapture)
        {
            _logCallback(new DiagnosticLogEntry
            {
                Level = LogLevel.Info,
                Stage = "ART-GALLERY",
                Message = $"Frame #{_gallery.Count} adicionado à galeria ({item.Algorithm} | seed={seedPref}... | {item.Width}×{item.Height})."
            });
        }
    }

    private void OnClearGalleryClick(object? sender, EventArgs e)
    {
        if (_gallery.Count == 0) return;
        int cleared = _gallery.Count;
        _gallery.Clear();
        UpdateGalleryCounterLabel();
        SetFooterStatus($"Galeria limpa ({cleared} frames removidos)", DarkTheme.TextMuted);
        _logCallback(new DiagnosticLogEntry
        {
            Level = LogLevel.Info,
            Stage = "ART-GALLERY",
            Message = $"Galeria da sessão limpa ({cleared} frames removidos)."
        });
    }

    private async void OnExportOfflineGalleryClick(object? sender, EventArgs e)
    {
        // If user clicks Export with an empty gallery, capture the active frame automatically for convenience
        if (_gallery.Count == 0)
        {
            CaptureCurrentFrameToGallery(isAutoCapture: false);
        }

        using var dlg = new SaveFileDialog
        {
            Title = $"Exportar Galeria HTML Offline ({_gallery.Count} frames)",
            Filter = "Galeria HTML Offline (*.html)|*.html",
            DefaultExt = "html",
            FileName = $"galeria_jitter_{DateTime.Now:yyyyMMdd_HHmmss}.html"
        };

        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        List<CapturedArtItem> snapshotList = _gallery.ToList();
        _btnExportGalleryHtml.Enabled = false;
        SetFooterStatus($"⏳ Gerando Galeria HTML Offline ({snapshotList.Count} frames)...", DarkTheme.AccentAmber);

        try
        {
            await Task.Run(() => OfflineGalleryExporter.ExportHtml(dlg.FileName, snapshotList));

            long bytes = new FileInfo(dlg.FileName).Length;
            string sizeStr = bytes >= 1024 * 1024
                ? $"{bytes / (1024.0 * 1024.0):F2} MB"
                : $"{bytes / 1024.0:F1} KB";

            SetFooterStatus($"✓ Galeria HTML salva ({snapshotList.Count} frames, {sizeStr})", DarkTheme.AccentEmerald);
            _logCallback(new DiagnosticLogEntry
            {
                Level = LogLevel.Success,
                Stage = "ART-GALLERY",
                Message = $"Galeria HTML Offline exportada ({snapshotList.Count} frames, {sizeStr}): {dlg.FileName}"
            });

            DialogResult openNow = MessageBox.Show(
                this,
                $"Galeria HTML Offline salva com sucesso ({snapshotList.Count} frames, {sizeStr}).\n\nDeseja abrir agora no navegador padrão?",
                "Galeria HTML Offline",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Information);

            if (openNow == DialogResult.Yes)
            {
                Process.Start(new ProcessStartInfo(dlg.FileName) { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            SetFooterStatus("Erro ao exportar Galeria HTML", DarkTheme.AccentRed);
            _logCallback(new DiagnosticLogEntry
            {
                Level = LogLevel.Error,
                Stage = "ART-GALLERY",
                Message = $"Falha ao exportar Galeria HTML Offline: {ex.Message}",
                HResult = ex.HResult
            });
        }
        finally
        {
            if (!IsDisposed)
                _btnExportGalleryHtml.Enabled = true;
        }
    }

    private void UpdateGalleryCounterLabel()
    {
        int count = _gallery.Count;
        _lblGalleryCount.Text = count == 1 ? "Galeria: 1 frame" : $"Galeria: {count} frames";
        _lblGalleryCount.ForeColor = count > 0 ? DarkTheme.AccentEmerald : DarkTheme.AccentCyan;
    }

    private void OnExportJsonClick(object? sender, EventArgs e)
    {
        using var dlg = new SaveFileDialog
        {
            Title = "Exportar Parâmetros da Arte Procedural (.json)",
            Filter = "Arquivo JSON (*.json)|*.json",
            DefaultExt = "json",
            FileName = $"fractal-params-{DateTime.Now:yyyyMMdd-HHmmss}.json"
        };

        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            var payload = new
            {
                ExportedAt = DateTime.Now,
                Source = _cmbSource.SelectedItem?.ToString() ?? "Latência USB Jitter LSB",
                SeedHex256 = _params.SeedHex,
                SeedUInt64 = _params.SeedUInt64,
                JitterMicros = Math.Round(_rngEngine.CurrentJitterMicros, 3),
                PeakJitterMicros = Math.Round(_rngEngine.PeakJitterMicros, 3),
                RawShannonEntropyBitsPerByte = Math.Round(_rngEngine.RawShannonEntropy, 4),
                Algorithm = FractalParameters.GetAlgorithmDisplayName(_params.Algorithm),
                ColorMapping = FractalParameters.GetPaletteDisplayName(_params.ColorPalette),
                PaletteSwatchesHex = _params.Swatches.Select(FractalArtRenderer.ToHex).ToArray(),
                ConstantC = new { Real = _params.ConstantCReal, Imag = _params.ConstantCImag },
                LiveModulation = new
                {
                    Active = _isLiveAnimating,
                    Sensitivity = GetJitterSensitivity(),
                    OrbitOffsetX = Math.Round(_params.OrbitOffsetX, 6),
                    OrbitOffsetY = Math.Round(_params.OrbitOffsetY, 6),
                    ColorPhase = Math.Round(_params.ColorPhase, 4),
                    BreathOffset = Math.Round(_params.BreathOffset, 4)
                },
                Sliders = new
                {
                    MaxIterations = _params.MaxIterations,
                    ChaosFactor = Math.Round(_params.ChaosFactor, 4),
                    Zoom = Math.Round(_params.Zoom, 4),
                    Distortion = Math.Round(_params.Distortion, 4)
                },
                Viewport = new
                {
                    CenterX = _params.CenterX,
                    CenterY = _params.CenterY,
                    LastRenderMs = _lastRenderMs
                }
            };

            string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(dlg.FileName, json);

            SetFooterStatus("✓ Parâmetros JSON exportados", DarkTheme.AccentEmerald);
            _logCallback(new DiagnosticLogEntry
            {
                Level = LogLevel.Success,
                Stage = "ART-EXPORT",
                Message = $"Parâmetros JSON exportados: {dlg.FileName}"
            });
        }
        catch (Exception ex)
        {
            _logCallback(new DiagnosticLogEntry
            {
                Level = LogLevel.Error,
                Stage = "ART-EXPORT",
                Message = $"Falha ao exportar parâmetros JSON: {ex.Message}",
                HResult = ex.HResult
            });
        }
    }

    // =========================================================================
    // UI SYNC HELPERS
    // =========================================================================

    private void SyncUiFromParameters()
    {
        _suppressControlEvents = true;
        try
        {
            _txtSeedHex.Text = _params.SeedHex;
            _txtSeedUInt64.Text = _params.SeedUInt64.ToString(CultureInfo.InvariantCulture);

            _trkIterations.Value = Math.Clamp(_params.MaxIterations, _trkIterations.Minimum, _trkIterations.Maximum);
            _lblIterationsVal.Text = _params.MaxIterations.ToString(CultureInfo.InvariantCulture);

            _trkChaos.Value = Math.Clamp((int)Math.Round(_params.ChaosFactor * 100.0), 0, 100);
            _lblChaosVal.Text = $"{_params.ChaosFactor:F2} (C={_params.ConstantCReal:F3}{(_params.ConstantCImag >= 0 ? "+" : "")}{_params.ConstantCImag:F3}i)";

            SyncZoomSliderFromValue(_params.Zoom);

            _trkDistortion.Value = Math.Clamp((int)Math.Round(_params.Distortion * 100.0), 0, 100);
            _lblDistortionVal.Text = $"{_params.Distortion:F2}";

            UpdateSwatchBar(_params.Swatches);
            UpdateJitterLabel();
        }
        finally
        {
            _suppressControlEvents = false;
        }
    }

    private void SyncZoomSliderFromValue(double zoom)
    {
        bool prev = _suppressControlEvents;
        _suppressControlEvents = true;
        try
        {
            double log2 = Math.Log2(Math.Clamp(zoom, 0.25, 64.0));
            double norm = (log2 + 2.0) / 8.0;
            _trkZoom.Value = Math.Clamp((int)Math.Round(10 + norm * 490.0), _trkZoom.Minimum, _trkZoom.Maximum);
            _lblZoomVal.Text = $"{zoom:F2}×";
        }
        finally
        {
            _suppressControlEvents = prev;
        }
    }

    private void UpdateSwatchBar(Color[] swatches)
    {
        for (int i = 0; i < Math.Min(5, swatches.Length); i++)
        {
            Color c = swatches[i];
            _swatchPanels[i].BackColor = c;
            _swatchLabels[i].Text = FractalArtRenderer.ToHex(c);
            double luma = 0.299 * c.R + 0.587 * c.G + 0.114 * c.B;
            _swatchLabels[i].ForeColor = luma > 135 ? Color.Black : Color.White;
        }
    }

    private void UpdateJitterLabel()
    {
        double jitterUs = _bdaEngine.IsRunning
            ? _rngEngine.CurrentJitterMicros
            : _rngEngine.LatestJitterModulation.JitterMicros;
        _lblJitterTelemetry.Text =
            $"Jitter: {jitterUs:F1} µs | Pico: {_rngEngine.PeakJitterMicros:F1} µs | H: {_rngEngine.RawShannonEntropy:F2} b/B";
    }

    private void SetFooterStatus(string text, Color color)
    {
        if (IsDisposed || _lblFooterStatus == null) return;
        _lblFooterStatus.Text = text;
        _lblFooterStatus.ForeColor = color;
    }

    private static string BuildHudText(FractalParameters p, long elapsedMs, bool isLivePreview, int w, int h)
    {
        string algShort = p.Algorithm switch
        {
            FractalAlgorithm.ChaoticJulia => "Julia Caótico",
            FractalAlgorithm.PerturbedBurningShip => "Burning Ship",
            FractalAlgorithm.GenerativeRfSpirals => "Espirais RF",
            FractalAlgorithm.FlowFieldNebula => "Nebulosa FBM",
            _ => p.Algorithm.ToString()
        };
        string seedPref = p.SeedHex.Length >= 12 ? p.SeedHex[..12] : p.SeedHex;
        string sign = p.ConstantCImag >= 0 ? "+" : "";
        string palShort = p.ColorPalette switch
        {
            FractalColorPalette.DerivedFromSeed => "Seed Auto",
            FractalColorPalette.RfJitterPalette => "Jitter RF",
            FractalColorPalette.NeonCyber => "Neon Cyber",
            FractalColorPalette.ThermalSpectrum => "Térmico",
            _ => p.ColorPalette.ToString()
        };
        string liveTag = isLivePreview ? $" [LIVE {w}×{h}]" : "";

        return $"{algShort}{liveTag}  |  Seed: {seedPref}…  |  C = {p.ConstantCReal:F4} {sign}{p.ConstantCImag:F4}i  |  Iter: {p.MaxIterations}  |  Zoom: {p.Zoom:F2}×  |  Jitter: {p.JitterMicros:F1} µs  |  Paleta: {palShort}  |  {elapsedMs} ms";
    }

    private void CopySeedToClipboard()
    {
        if (string.IsNullOrWhiteSpace(_txtSeedHex.Text)) return;
        try
        {
            Clipboard.SetText(_txtSeedHex.Text);
            SetFooterStatus("✓ Seed Hex copiada", DarkTheme.AccentEmerald);
            _logCallback(new DiagnosticLogEntry
            {
                Level = LogLevel.Info,
                Stage = "ART",
                Message = $"Seed Hex 256-bit copiada ({_txtSeedHex.Text[..16]}...)."
            });
        }
        catch (Exception ex)
        {
            _logCallback(new DiagnosticLogEntry
            {
                Level = LogLevel.Warning,
                Stage = "ART",
                Message = $"Falha ao copiar seed: {ex.Message}"
            });
        }
    }

    private static Label MakeSectionHeader(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
        ForeColor = DarkTheme.AccentCyan,
        Margin = new Padding(0, 4, 0, 4)
    };

    private static Label MakeFieldLabel(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Font = DarkTheme.SmallFont,
        ForeColor = DarkTheme.TextSecondary,
        Margin = new Padding(0, 2, 0, 1)
    };

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _rngEngine.SeedGenerated -= OnHardwareSeedGenerated;
            _renderCts?.Cancel();
            _renderCts?.Dispose();
            _liveAnimTimer.Stop();
            _liveAnimTimer.Dispose();
            _jitterTimer.Stop();
            _jitterTimer.Dispose();
            _hopTimer.Stop();
            _hopTimer.Dispose();
            _renderDebounceTimer.Stop();
            _renderDebounceTimer.Dispose();
        }
        base.Dispose(disposing);
    }
}
