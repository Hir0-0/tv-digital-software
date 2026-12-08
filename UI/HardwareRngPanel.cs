using System.Diagnostics;
using System.Globalization;
using BdaSignalRadar.Bda;
using BdaSignalRadar.Models;
using BdaSignalRadar.Services;

namespace BdaSignalRadar.UI;

/// <summary>
/// Complete "Hardware RNG (Entropia RF)" Dark Mode technical panel.
/// Collects raw RF entropy from 3 simultaneous sources (IBDA_SignalStatistics Nodes #0/#1,
/// COM/USB Stopwatch latency jitter, and SampleGrabber raw/PCM bytes), applies SHA-256 whitening,
/// visualizes Shannon entropy, bit balance, and a real-time 64x64 noise bitmap, and exports
/// 256-bit Hex seeds, UInt64 seeds, and raw unconditioned binary samples.
/// </summary>
public sealed class HardwareRngPanel : Panel
{
    private const int SampleTickMs = 100;
    private const int HopIntervalMs = 500;

    private static readonly int[] DefaultUhfEmptyFreqsKHz = [479143, 515143, 587143, 647143];
    private static readonly double[] DefaultFmEmptyFreqsMHz = [87.5, 87.7, 107.7, 107.9];

    private readonly BdaGraphEngine _bdaEngine;
    private readonly FmAudioGraphEngine _fmEngine;
    private readonly HardwareRngEngine _rngEngine;

    private readonly Func<BdaDeviceInfo?> _getSelectedDevice;
    private readonly Func<NetworkProviderMode> _getSelectedProviderMode;
    private readonly Func<int, bool> _ensureBdaRunningWithTap;
    private readonly Func<double, bool> _ensureFmRunningForRng;
    private readonly Action<DiagnosticLogEntry> _logCallback;

    private readonly System.Windows.Forms.Timer _sampleTimer;
    private readonly System.Windows.Forms.Timer _hopTimer;

    private bool _isCollecting;
    private bool _useFmBand;
    private int _hopIndex;
    private bool _tapSubscribedBda;
    private bool _tapSubscribedFm;

    // Controls
    private ComboBox _cmbBand = null!;
    private NumericUpDown _numFreq = null!;
    private Label _lblFreqUnit = null!;
    private CheckBox _chkHopping = null!;
    private TextBox _txtHopFreqs = null!;
    private ComboBox _cmbPoolSize = null!;
    private Button _btnToggleCollect = null!;

    // Metrics UI
    private Label _lblRawEntropy = null!;
    private ProgressBar _barRawEntropy = null!;
    private Label _lblWhiteEntropy = null!;
    private ProgressBar _barWhiteEntropy = null!;
    private Label _lblBitDist = null!;
    private ProgressBar _barBitBalance = null!;
    private Label _lblSourceA = null!;
    private Label _lblSourceB = null!;
    private Label _lblSourceC = null!;
    private Label _lblPoolStatus = null!;
    private ProgressBar _barPool = null!;
    private EntropyCanvasControl _noiseCanvas = null!;

    // Seed outputs & buttons
    private TextBox _txtSeedHex = null!;
    private TextBox _txtSeedUInt64 = null!;
    private Button _btnCopyHex = null!;
    private Button _btnCopyUInt64 = null!;
    private Button _btnGenerateSeed = null!;
    private Button _btnExportRaw = null!;
    private Button _btnResetRng = null!;

    public bool IsCollecting => _isCollecting;

    public HardwareRngPanel(
        BdaGraphEngine bdaEngine,
        FmAudioGraphEngine fmEngine,
        HardwareRngEngine rngEngine,
        Func<BdaDeviceInfo?> getSelectedDevice,
        Func<NetworkProviderMode> getSelectedProviderMode,
        Func<int, bool> ensureBdaRunningWithTap,
        Func<double, bool> ensureFmRunningForRng,
        Action<DiagnosticLogEntry> logCallback)
    {
        _bdaEngine = bdaEngine;
        _fmEngine = fmEngine;
        _rngEngine = rngEngine;
        _getSelectedDevice = getSelectedDevice;
        _getSelectedProviderMode = getSelectedProviderMode;
        _ensureBdaRunningWithTap = ensureBdaRunningWithTap;
        _ensureFmRunningForRng = ensureFmRunningForRng;
        _logCallback = logCallback;

        Dock = DockStyle.Fill;
        BackColor = DarkTheme.BgSurface;
        Padding = new Padding(12);

        Paint += (_, e) =>
        {
            using var pen = new Pen(DarkTheme.BorderSubtle);
            e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        };

        BuildUi();

        _sampleTimer = new System.Windows.Forms.Timer { Interval = SampleTickMs };
        _sampleTimer.Tick += OnSampleTimerTick;

        _hopTimer = new System.Windows.Forms.Timer { Interval = HopIntervalMs };
        _hopTimer.Tick += OnHopTimerTick;
    }

    public void StopCollectionFromExternal()
    {
        if (!_isCollecting) return;
        StopCollection();
    }

    private void BuildUi()
    {
        // ---- ROW 1: RF Source, Empty Frequency, Frequency Hopping, Pool Size, Start/Stop ----
        var topBox = new Panel
        {
            Dock = DockStyle.Top,
            Height = 76,
            BackColor = DarkTheme.BgElevated,
            Padding = new Padding(10, 6, 10, 6)
        };
        topBox.Paint += (_, e) =>
        {
            using var pen = new Pen(DarkTheme.BorderSubtle);
            e.Graphics.DrawRectangle(pen, 0, 0, topBox.Width - 1, topBox.Height - 1);
        };

        var row1 = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 32,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.Transparent
        };

        row1.Controls.Add(MakeSmallLabel("Fonte RF:"));
        _cmbBand = DarkTheme.CreateComboBox(168);
        _cmbBand.Items.AddRange(["UHF Vazio (BDA)", "FM Vazio (Áudio PCM)"]);
        _cmbBand.SelectedIndex = 0;
        _cmbBand.Margin = new Padding(4, 1, 12, 0);
        _cmbBand.SelectedIndexChanged += OnBandChanged;
        row1.Controls.Add(_cmbBand);

        row1.Controls.Add(MakeSmallLabel("Freq:"));
        _numFreq = new NumericUpDown
        {
            Width = 96,
            Minimum = 174000,
            Maximum = 862000,
            DecimalPlaces = 0,
            Increment = 6000,
            Value = 479143,
            BackColor = DarkTheme.BgInput,
            ForeColor = DarkTheme.TextPrimary,
            Font = DarkTheme.MonoBoldFont,
            BorderStyle = BorderStyle.FixedSingle,
            Margin = new Padding(4, 2, 2, 0)
        };
        _numFreq.ValueChanged += OnManualFreqChanged;
        row1.Controls.Add(_numFreq);

        _lblFreqUnit = MakeSmallLabel("kHz");
        _lblFreqUnit.Margin = new Padding(2, 6, 12, 0);
        row1.Controls.Add(_lblFreqUnit);

        row1.Controls.Add(MakeSmallLabel("Pool SHA-256:"));
        _cmbPoolSize = DarkTheme.CreateComboBox(92);
        _cmbPoolSize.Items.AddRange(["256 B", "512 B", "1024 B", "2048 B", "4096 B"]);
        _cmbPoolSize.SelectedIndex = 2; // 1024 B default
        _cmbPoolSize.Margin = new Padding(4, 1, 14, 0);
        _cmbPoolSize.SelectedIndexChanged += (_, _) =>
        {
            int[] sizes = [256, 512, 1024, 2048, 4096];
            _rngEngine.PoolTargetBytes = sizes[Math.Clamp(_cmbPoolSize.SelectedIndex, 0, sizes.Length - 1)];
        };
        row1.Controls.Add(_cmbPoolSize);

        _btnToggleCollect = DarkTheme.CreateButton("▶ Iniciar Coleta RF", DarkTheme.AccentBlue, 158, 28);
        _btnToggleCollect.Margin = new Padding(0, 1, 0, 0);
        _btnToggleCollect.Click += OnToggleCollectClick;
        row1.Controls.Add(_btnToggleCollect);

        var row2 = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Padding = new Padding(0, 4, 0, 0),
            BackColor = Color.Transparent
        };

        _chkHopping = new CheckBox
        {
            Text = "Frequency Hopping (alternar 4 frequências vazias a cada 500 ms):",
            AutoSize = true,
            ForeColor = DarkTheme.AccentCyan,
            Font = DarkTheme.UiBoldFont,
            Margin = new Padding(0, 4, 8, 0)
        };
        _chkHopping.CheckedChanged += (_, _) =>
        {
            if (_isCollecting)
            {
                if (_chkHopping.Checked) _hopTimer.Start();
                else _hopTimer.Stop();
            }
        };
        row2.Controls.Add(_chkHopping);

        _txtHopFreqs = new TextBox
        {
            Width = 310,
            Text = string.Join(", ", DefaultUhfEmptyFreqsKHz),
            BackColor = DarkTheme.BgInput,
            ForeColor = DarkTheme.TextPrimary,
            Font = DarkTheme.MonoFont,
            BorderStyle = BorderStyle.FixedSingle,
            Margin = new Padding(0, 2, 0, 0)
        };
        row2.Controls.Add(_txtHopFreqs);

        topBox.Controls.Add(row2);
        topBox.Controls.Add(row1);

        // ---- ROW 3 (Bottom): Seed Outputs (Hex 256-bit, UInt64) + Action Buttons ----
        var seedBox = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 104,
            BackColor = DarkTheme.BgElevated,
            Padding = new Padding(10, 8, 10, 8)
        };
        seedBox.Paint += (_, e) =>
        {
            using var pen = new Pen(DarkTheme.BorderSubtle);
            e.Graphics.DrawRectangle(pen, 0, 0, seedBox.Width - 1, seedBox.Height - 1);
        };

        var seedTable = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 3,
            BackColor = Color.Transparent
        };
        seedTable.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 148));
        seedTable.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        seedTable.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 104));
        seedTable.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        seedTable.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        seedTable.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        seedTable.Controls.Add(MakeRowHeaderLabel("Seed Hex (256-bit):"), 0, 0);
        _txtSeedHex = new TextBox
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            BackColor = DarkTheme.BgConsole,
            ForeColor = DarkTheme.AccentEmerald,
            Font = DarkTheme.MonoBoldFont,
            BorderStyle = BorderStyle.FixedSingle,
            Text = "(aguardando coleta de entropia RF...)"
        };
        seedTable.Controls.Add(_txtSeedHex, 1, 0);

        _btnCopyHex = DarkTheme.CreateButton("Copiar Hex", DarkTheme.BgSurface, 94, 24);
        _btnCopyHex.Font = DarkTheme.SmallFont;
        _btnCopyHex.Dock = DockStyle.Fill;
        _btnCopyHex.Click += (_, _) => CopyTextToClipboard(_txtSeedHex.Text, "Seed Hex 256-bit");
        seedTable.Controls.Add(_btnCopyHex, 2, 0);

        seedTable.Controls.Add(MakeRowHeaderLabel("Seed Inteira (UInt64):"), 0, 1);
        _txtSeedUInt64 = new TextBox
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            BackColor = DarkTheme.BgConsole,
            ForeColor = DarkTheme.AccentCyan,
            Font = DarkTheme.MonoBoldFont,
            BorderStyle = BorderStyle.FixedSingle,
            Text = "0"
        };
        seedTable.Controls.Add(_txtSeedUInt64, 1, 1);

        _btnCopyUInt64 = DarkTheme.CreateButton("Copiar UInt64", DarkTheme.BgSurface, 94, 24);
        _btnCopyUInt64.Font = DarkTheme.SmallFont;
        _btnCopyUInt64.Dock = DockStyle.Fill;
        _btnCopyUInt64.Click += (_, _) => CopyTextToClipboard(_txtSeedUInt64.Text, "Seed UInt64");
        seedTable.Controls.Add(_btnCopyUInt64, 2, 1);

        var actionsFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Padding = new Padding(0, 4, 0, 0),
            BackColor = Color.Transparent
        };
        seedTable.SetColumnSpan(actionsFlow, 3);

        _btnGenerateSeed = DarkTheme.CreateButton("🎲 Gerar Nova Semente", DarkTheme.AccentBlue, 180, 27);
        _btnGenerateSeed.Margin = new Padding(0, 0, 8, 0);
        _btnGenerateSeed.Click += OnForceGenerateSeedClick;

        _btnExportRaw = DarkTheme.CreateButton("💾 Exportar Amostra Bruta (.bin / .hex)", DarkTheme.BgSurface, 248, 27);
        _btnExportRaw.Margin = new Padding(0, 0, 8, 0);
        _btnExportRaw.Click += OnExportRawClick;

        _btnResetRng = DarkTheme.CreateButton("↺ Zerar Pool", DarkTheme.BgSurface, 108, 27);
        _btnResetRng.Margin = new Padding(0);
        _btnResetRng.Click += (_, _) =>
        {
            _rngEngine.Reset();
            _noiseCanvas.Clear();
            RefreshMetricsUi();
        };

        actionsFlow.Controls.Add(_btnGenerateSeed);
        actionsFlow.Controls.Add(_btnExportRaw);
        actionsFlow.Controls.Add(_btnResetRng);
        seedTable.Controls.Add(actionsFlow, 0, 2);

        seedBox.Controls.Add(seedTable);

        // ---- ROW 2 (Middle Fill): Left = Metrics & 3 Sources | Right = 64x64 Noise Canvas ----
        var middleSplit = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            Padding = new Padding(0, 8, 0, 8),
            BackColor = Color.Transparent
        };
        middleSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 68f));
        middleSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 32f));
        middleSplit.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        var metricsPanel = BuildMetricsPanel();
        _noiseCanvas = new EntropyCanvasControl
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(10, 0, 0, 0)
        };

        middleSplit.Controls.Add(metricsPanel, 0, 0);
        middleSplit.Controls.Add(_noiseCanvas, 1, 0);

        Controls.Add(middleSplit);
        Controls.Add(seedBox);
        Controls.Add(topBox);
    }

    private Panel BuildMetricsPanel()
    {
        var panel = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = DarkTheme.BgConsole,
            Padding = new Padding(12, 10, 12, 10)
        };
        panel.Paint += (_, e) =>
        {
            using var pen = new Pen(DarkTheme.BorderSubtle);
            e.Graphics.DrawRectangle(pen, 0, 0, panel.Width - 1, panel.Height - 1);
        };

        var stack = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 11,
            BackColor = Color.Transparent
        };
        for (int i = 0; i < 11; i++)
            stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _lblRawEntropy = new Label
        {
            Text = "Entropia de Shannon (Dados Brutos):  0.000 / 8.000 bits/byte",
            AutoSize = true,
            Font = DarkTheme.MonoBoldFont,
            ForeColor = DarkTheme.AccentAmber,
            Margin = new Padding(0, 0, 0, 2)
        };
        _barRawEntropy = new ProgressBar { Dock = DockStyle.Top, Height = 12, Minimum = 0, Maximum = 800, Style = ProgressBarStyle.Continuous, Margin = new Padding(0, 0, 0, 8) };

        _lblWhiteEntropy = new Label
        {
            Text = "Entropia de Shannon (Pós-SHA-256):   0.000 / 8.000 bits/byte",
            AutoSize = true,
            Font = DarkTheme.MonoBoldFont,
            ForeColor = DarkTheme.AccentEmerald,
            Margin = new Padding(0, 0, 0, 2)
        };
        _barWhiteEntropy = new ProgressBar { Dock = DockStyle.Top, Height = 12, Minimum = 0, Maximum = 800, Style = ProgressBarStyle.Continuous, Margin = new Padding(0, 0, 0, 8) };

        _lblBitDist = new Label
        {
            Text = "Distribuição de Bits (Pós-SHA-256):  0s = 50.00%  |  1s = 50.00%   (Bruto: 0s=50.0% / 1s=50.0%)",
            AutoSize = true,
            Font = DarkTheme.MonoFont,
            ForeColor = DarkTheme.TextPrimary,
            Margin = new Padding(0, 0, 0, 2)
        };
        _barBitBalance = new ProgressBar { Dock = DockStyle.Top, Height = 10, Minimum = 0, Maximum = 1000, Value = 500, Style = ProgressBarStyle.Continuous, Margin = new Padding(0, 0, 0, 10) };

        _lblSourceA = new Label
        {
            Text = "Fonte (a) IBDA_SignalStatistics (Nós #0/#1): aguardando...",
            AutoSize = true,
            Font = DarkTheme.MonoFont,
            ForeColor = DarkTheme.TextSecondary,
            Margin = new Padding(0, 0, 0, 3)
        };

        _lblSourceB = new Label
        {
            Text = "Fonte (b) Jitter COM/USB (Stopwatch): -- ticks (-- µs)",
            AutoSize = true,
            Font = DarkTheme.MonoFont,
            ForeColor = DarkTheme.TextSecondary,
            Margin = new Padding(0, 0, 0, 3)
        };

        _lblSourceC = new Label
        {
            Text = "Fonte (c) Sample Grabber (PCM/Captura): 0 bytes/s (total 0 B)",
            AutoSize = true,
            Font = DarkTheme.MonoFont,
            ForeColor = DarkTheme.AccentCyan,
            Margin = new Padding(0, 0, 0, 8)
        };

        _lblPoolStatus = new Label
        {
            Text = "Pool SHA-256: 0 / 1024 B  ·  Brutos Coletados: 0 B  ·  Sementes Geradas: 0",
            AutoSize = true,
            Font = DarkTheme.MonoBoldFont,
            ForeColor = DarkTheme.TextPrimary,
            Margin = new Padding(0, 0, 0, 3)
        };
        _barPool = new ProgressBar { Dock = DockStyle.Top, Height = 10, Minimum = 0, Maximum = 1024, Style = ProgressBarStyle.Continuous };

        stack.Controls.Add(_lblRawEntropy);
        stack.Controls.Add(_barRawEntropy);
        stack.Controls.Add(_lblWhiteEntropy);
        stack.Controls.Add(_barWhiteEntropy);
        stack.Controls.Add(_lblBitDist);
        stack.Controls.Add(_barBitBalance);
        stack.Controls.Add(_lblSourceA);
        stack.Controls.Add(_lblSourceB);
        stack.Controls.Add(_lblSourceC);
        stack.Controls.Add(_lblPoolStatus);
        stack.Controls.Add(_barPool);

        panel.Controls.Add(stack);
        return panel;
    }

    private void OnBandChanged(object? sender, EventArgs e)
    {
        bool wasCollecting = _isCollecting;
        if (wasCollecting) StopCollection();

        _useFmBand = _cmbBand.SelectedIndex == 1;
        if (_useFmBand)
        {
            _numFreq.DecimalPlaces = 1;
            _numFreq.Minimum = 87.5m;
            _numFreq.Maximum = 108.0m;
            _numFreq.Increment = 0.2m;
            _numFreq.Value = 87.7m;
            _lblFreqUnit.Text = "MHz";
            _txtHopFreqs.Text = string.Join(", ", DefaultFmEmptyFreqsMHz.Select(f => f.ToString("F1", CultureInfo.InvariantCulture)));
        }
        else
        {
            _numFreq.DecimalPlaces = 0;
            _numFreq.Minimum = 174000;
            _numFreq.Maximum = 862000;
            _numFreq.Increment = 6000;
            _numFreq.Value = 479143;
            _lblFreqUnit.Text = "kHz";
            _txtHopFreqs.Text = string.Join(", ", DefaultUhfEmptyFreqsKHz);
        }

        if (wasCollecting) StartCollection();
    }

    private void OnManualFreqChanged(object? sender, EventArgs e)
    {
        if (!_isCollecting || _chkHopping.Checked) return;
        TuneCurrentRngFrequency(verbose: true);
    }

    private void OnToggleCollectClick(object? sender, EventArgs e)
    {
        if (_isCollecting) StopCollection();
        else StartCollection();
    }

    private void StartCollection()
    {
        if (_getSelectedDevice() == null)
        {
            _logCallback(new DiagnosticLogEntry
            {
                Level = LogLevel.Warning,
                Stage = "RNG",
                Message = "Nenhum dispositivo BDA selecionado para coletar entropia RF."
            });
            return;
        }

        bool started;
        if (_useFmBand)
        {
            double fmMhz = (double)_numFreq.Value;
            started = _ensureFmRunningForRng(fmMhz);
            if (started)
            {
                SubscribeSampleTap(useFm: true);
                _logCallback(new DiagnosticLogEntry
                {
                    Level = LogLevel.Success,
                    Stage = "RNG",
                    Message = $"Coleta Hardware RNG iniciada na faixa FM ({fmMhz:F1} MHz, SampleGrabber PCM + Jitter + Sinal)."
                });
            }
        }
        else
        {
            int uhfKHz = (int)_numFreq.Value;
            started = _ensureBdaRunningWithTap(uhfKHz);
            if (started)
            {
                SubscribeSampleTap(useFm: false);
                _logCallback(new DiagnosticLogEntry
                {
                    Level = LogLevel.Success,
                    Stage = "RNG",
                    Message = $"Coleta Hardware RNG iniciada na faixa UHF ({uhfKHz} kHz, IBDA_SignalStatistics Nós #0/#1 + Jitter + Raw SampleTap={_bdaEngine.HasRawSampleTapActive})."
                });
            }
        }

        if (!started) return;

        _isCollecting = true;
        _hopIndex = 0;
        _btnToggleCollect.Text = "■ Parar Coleta";
        _btnToggleCollect.BackColor = Color.FromArgb(170, 44, 44);
        _cmbBand.Enabled = false;

        _sampleTimer.Start();
        if (_chkHopping.Checked)
            _hopTimer.Start();
    }

    private void StopCollection()
    {
        _isCollecting = false;
        _sampleTimer.Stop();
        _hopTimer.Stop();
        UnsubscribeSampleTaps();

        _btnToggleCollect.Text = "▶ Iniciar Coleta RF";
        _btnToggleCollect.BackColor = DarkTheme.AccentBlue;
        _cmbBand.Enabled = true;

        _logCallback(new DiagnosticLogEntry
        {
            Level = LogLevel.Info,
            Stage = "RNG",
            Message = "Coleta de entropia RF pausada."
        });
    }

    private void SubscribeSampleTap(bool useFm)
    {
        UnsubscribeSampleTaps();
        if (useFm)
        {
            _fmEngine.SampleTap.RawBytesReceived += OnSampleGrabberBytes;
            _tapSubscribedFm = true;
        }
        else
        {
            _bdaEngine.RawSampleTap.RawBytesReceived += OnSampleGrabberBytes;
            _tapSubscribedBda = true;
        }
    }

    private void UnsubscribeSampleTaps()
    {
        if (_tapSubscribedBda)
        {
            _bdaEngine.RawSampleTap.RawBytesReceived -= OnSampleGrabberBytes;
            _tapSubscribedBda = false;
        }
        if (_tapSubscribedFm)
        {
            _fmEngine.SampleTap.RawBytesReceived -= OnSampleGrabberBytes;
            _tapSubscribedFm = false;
        }
    }

    private void OnSampleGrabberBytes(byte[] rawBytes)
    {
        if (_isCollecting)
            _rngEngine.IngestSampleGrabberBytes(rawBytes);
    }

    private void OnSampleTimerTick(object? sender, EventArgs e)
    {
        if (!_isCollecting) return;

        if (_useFmBand && _fmEngine.IsRunning)
        {
            FmSignalStatus status = _fmEngine.ReadSignalStatus();
            _rngEngine.IngestDriverSample(
                status.NodeReadings,
                status.RawStrength,
                status.QualityPercent,
                status.DriverCallTicks);

            _lblSourceA.Text = status.NodeReadings.Count > 0
                ? $"Fonte (a) BDA FM Nós: {string.Join(" | ", status.NodeReadings.Select(n => n.FormatCompact()))}"
                : $"Fonte (a) FM Signal: raw={status.RawStrength}, norm={status.StrengthNormalizedPercent:F0}%, qual={status.QualityPercent}%";
        }
        else if (!_useFmBand && _bdaEngine.IsRunning)
        {
            long t0 = Stopwatch.GetTimestamp();
            SignalTelemetry tel = _bdaEngine.ReadTelemetry(suppressAutoLog: true);
            long dt = Stopwatch.GetTimestamp() - t0;

            _rngEngine.IngestDriverSample(
                tel.NodeReadings,
                tel.RawStrength,
                tel.QualityPercent,
                dt);

            _lblSourceA.Text = tel.NodeReadings.Count > 0
                ? $"Fonte (a) IBDA_SignalStatistics: {tel.FormatNodesSummary()}"
                : $"Fonte (a) IBDA_SignalStatistics: Str={tel.RawStrength}, Qual={tel.QualityPercent}%";
        }

        RefreshMetricsUi();
    }

    private void OnHopTimerTick(object? sender, EventArgs e)
    {
        if (!_isCollecting || !_chkHopping.Checked) return;

        if (_useFmBand && _fmEngine.IsRunning)
        {
            double[] freqs = ParseFmHopFrequencies();
            if (freqs.Length == 0) return;
            double next = freqs[_hopIndex % freqs.Length];
            _hopIndex++;
            _numFreq.Value = (decimal)Math.Clamp(next, 87.5, 108.0);
            _ = _fmEngine.TuneFrequency(next, verbose: false);
        }
        else if (!_useFmBand && _bdaEngine.IsRunning)
        {
            int[] freqs = ParseUhfHopFrequencies();
            if (freqs.Length == 0) return;
            int next = freqs[_hopIndex % freqs.Length];
            _hopIndex++;
            _numFreq.Value = Math.Clamp(next, 174000, 862000);
            _ = _bdaEngine.TuneToFrequency(next, verbose: false, useDirectFrequencyFilter: false);
        }
    }

    private void TuneCurrentRngFrequency(bool verbose)
    {
        if (_useFmBand && _fmEngine.IsRunning)
            _ = _fmEngine.TuneFrequency((double)_numFreq.Value, verbose);
        else if (!_useFmBand && _bdaEngine.IsRunning)
            _ = _bdaEngine.TuneToFrequency((int)_numFreq.Value, verbose, useDirectFrequencyFilter: false);
    }

    private void RefreshMetricsUi()
    {
        RngMetricsSnapshot snap = _rngEngine.GetSnapshot();

        _lblRawEntropy.Text = $"Entropia de Shannon (Dados Brutos):  {snap.RawShannonEntropy:F3} / 8.000 bits/byte";
        _barRawEntropy.Value = Math.Clamp((int)Math.Round(snap.RawShannonEntropy * 100.0), 0, 800);

        _lblWhiteEntropy.Text = $"Entropia de Shannon (Pós-SHA-256):   {snap.WhitenedShannonEntropy:F3} / 8.000 bits/byte";
        _barWhiteEntropy.Value = Math.Clamp((int)Math.Round(snap.WhitenedShannonEntropy * 100.0), 0, 800);

        _lblBitDist.Text =
            $"Distribuição de Bits (Pós-SHA-256):  0s = {snap.WhitenedZeroBitPercent:F2}%  |  1s = {snap.WhitenedOneBitPercent:F2}%   (Bruto: 0s={snap.RawZeroBitPercent:F1}% / 1s={snap.RawOneBitPercent:F1}%)";
        _barBitBalance.Value = Math.Clamp((int)Math.Round(snap.WhitenedOneBitPercent * 10.0), 0, 1000);

        _lblSourceB.Text =
            $"Fonte (b) Jitter COM/USB (LSB): {snap.LastDriverJitterTicks:N0} ticks ({snap.LastDriverJitterMicros:F1} µs · Pico {snap.PeakDriverJitterMicros:F1} µs)";

        string rateText = snap.SampleGrabberBytesPerSec >= 1024.0
            ? $"{snap.SampleGrabberBytesPerSec / 1024.0:F1} kB/s ({snap.SampleGrabberBytesPerSec:F0} bytes/s)"
            : $"{snap.SampleGrabberBytesPerSec:F0} bytes/s";
        _lblSourceC.Text =
            $"Fonte (c) Sample Grabber ({(_useFmBand ? "PCM FM" : "Captura BDA")}): {rateText}  ·  Total: {snap.TotalSampleGrabberBytes:N0} B";

        _lblPoolStatus.Text =
            $"Pool SHA-256: {snap.PoolFillBytes} / {snap.PoolTargetBytes} B  ·  Brutos Coletados: {snap.TotalRawBytesCollected:N0} B  ·  Sementes: {snap.SeedsGeneratedCount:N0}";
        _barPool.Maximum = Math.Max(1, snap.PoolTargetBytes);
        _barPool.Value = Math.Clamp(snap.PoolFillBytes, 0, _barPool.Maximum);

        if (!string.IsNullOrEmpty(snap.LatestSeedHex))
        {
            _txtSeedHex.Text = snap.LatestSeedHex;
            _txtSeedUInt64.Text = snap.LatestSeedUInt64.ToString(CultureInfo.InvariantCulture);
        }

        _noiseCanvas.UpdatePixels(snap.NoiseCanvas4096);
    }

    private void OnForceGenerateSeedClick(object? sender, EventArgs e)
    {
        // Take a fresh hardware jitter/stats reading if tuner is active before hashing
        if (_useFmBand && _fmEngine.IsRunning)
        {
            FmSignalStatus status = _fmEngine.ReadSignalStatus();
            _rngEngine.IngestDriverSample(status.NodeReadings, status.RawStrength, status.QualityPercent, status.DriverCallTicks);
        }
        else if (!_useFmBand && _bdaEngine.IsRunning)
        {
            long t0 = Stopwatch.GetTimestamp();
            SignalTelemetry tel = _bdaEngine.ReadTelemetry(suppressAutoLog: true);
            long dt = Stopwatch.GetTimestamp() - t0;
            _rngEngine.IngestDriverSample(tel.NodeReadings, tel.RawStrength, tel.QualityPercent, dt);
        }

        RngSeedEventArgs seed = _rngEngine.ForceGenerateSeed();
        _txtSeedHex.Text = seed.SeedHex;
        _txtSeedUInt64.Text = seed.SeedUInt64.ToString(CultureInfo.InvariantCulture);
        RefreshMetricsUi();

        _logCallback(new DiagnosticLogEntry
        {
            Level = LogLevel.Success,
            Stage = "RNG",
            Message = $"Nova semente SHA-256 gerada | UInt64={seed.SeedUInt64} | Hex={seed.SeedHex[..16]}... | Jitter={seed.CurrentJitterMicros:F1} µs"
        });
    }

    private void OnExportRawClick(object? sender, EventArgs e)
    {
        byte[] raw = _rngEngine.GetRawSampleCopyForExport();
        if (raw.Length == 0)
        {
            _logCallback(new DiagnosticLogEntry
            {
                Level = LogLevel.Warning,
                Stage = "RNG",
                Message = "Nenhuma amostra bruta coletada ainda. Inicie a coleta RF antes de exportar."
            });
            return;
        }

        using var dlg = new SaveFileDialog
        {
            Title = "Exportar Amostra Bruta de Entropia RF",
            Filter = "Binário Bruto (*.bin)|*.bin|Hexadecimal (*.hex)|*.hex",
            DefaultExt = "bin",
            FileName = $"rf-entropy-raw-{DateTime.Now:yyyyMMdd-HHmmss}.bin"
        };

        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            if (Path.GetExtension(dlg.FileName).Equals(".hex", StringComparison.OrdinalIgnoreCase))
                File.WriteAllText(dlg.FileName, Convert.ToHexString(raw));
            else
                File.WriteAllBytes(dlg.FileName, raw);

            _logCallback(new DiagnosticLogEntry
            {
                Level = LogLevel.Success,
                Stage = "RNG",
                Message = $"Amostra bruta exportada ({raw.Length:N0} bytes): {dlg.FileName}"
            });
        }
        catch (Exception ex)
        {
            _logCallback(new DiagnosticLogEntry
            {
                Level = LogLevel.Error,
                Stage = "RNG",
                Message = $"Erro ao exportar amostra bruta: {ex.Message}",
                HResult = ex.HResult
            });
        }
    }

    private void CopyTextToClipboard(string text, string label)
    {
        if (string.IsNullOrWhiteSpace(text) || text.StartsWith('(')) return;
        try
        {
            Clipboard.SetText(text);
            _logCallback(new DiagnosticLogEntry
            {
                Level = LogLevel.Info,
                Stage = "RNG",
                Message = $"{label} copiada para a área de transferência."
            });
        }
        catch (Exception ex)
        {
            _logCallback(new DiagnosticLogEntry
            {
                Level = LogLevel.Warning,
                Stage = "RNG",
                Message = $"Falha ao copiar {label}: {ex.Message}"
            });
        }
    }

    private int[] ParseUhfHopFrequencies()
    {
        var list = new List<int>(4);
        foreach (string part in _txtHopFreqs.Text.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(part.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int kHz) &&
                kHz >= 174000 && kHz <= 862000)
                list.Add(kHz);
        }
        return list.Count > 0 ? list.ToArray() : DefaultUhfEmptyFreqsKHz;
    }

    private double[] ParseFmHopFrequencies()
    {
        var list = new List<double>(4);
        foreach (string part in _txtHopFreqs.Text.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            string normalized = part.Trim().Replace(',', '.');
            if (double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out double mHz) &&
                mHz >= 87.5 && mHz <= 108.0)
                list.Add(Math.Round(mHz, 1));
        }
        return list.Count > 0 ? list.ToArray() : DefaultFmEmptyFreqsMHz;
    }

    private static Label MakeSmallLabel(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Font = DarkTheme.SmallFont,
        ForeColor = DarkTheme.TextSecondary,
        Margin = new Padding(0, 6, 2, 0)
    };

    private static Label MakeRowHeaderLabel(string text) => new()
    {
        Text = text,
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleLeft,
        Font = DarkTheme.UiBoldFont,
        ForeColor = DarkTheme.TextSecondary
    };

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            StopCollection();
            _sampleTimer.Stop();
            _sampleTimer.Dispose();
            _hopTimer.Stop();
            _hopTimer.Dispose();
        }
        base.Dispose(disposing);
    }
}
