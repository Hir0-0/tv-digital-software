using BdaSignalRadar.Bda;
using BdaSignalRadar.Models;
using BdaSignalRadar.Services;

namespace BdaSignalRadar.UI;

/// <summary>
/// Complete "Rádio FM (Áudio — 87.5 a 108.0 MHz)" Dark Mode technical panel.
/// </summary>
public sealed class FmRadioPanel : Panel
{
    private const double MinFreqMHz = 87.5;
    private const double MaxFreqMHz = 108.0;

    private readonly FmAudioGraphEngine _fmEngine;
    private readonly Func<BdaDeviceInfo?> _getSelectedDevice;
    private readonly Func<NetworkProviderMode> _getSelectedProviderMode;
    private readonly Action _beforeStartFmCallback;
    private readonly Action<DiagnosticLogEntry> _logCallback;

    private readonly List<FmPresetSlot> _presets;
    private readonly Button[] _presetButtons = new Button[FmPresetStore.SlotCount];
    private readonly float[] _waveScratch = new float[512];
    private readonly System.Windows.Forms.Timer _uiTimer;

    private CancellationTokenSource? _seekCts;
    private bool _isSeeking;
    private bool _isSavePresetArmed;
    private bool _suppressSliderEvent;
    private bool _muted;
    private double _currentFreqMHz = 95.5;
    private double _stepMHz = 0.1;
    private int _tickCounter;

    // UI Controls
    private Label _lblFreqDisplay = null!;
    private Label _lblPathBadge = null!;
    private Button _btnToggleFm = null!;
    private TrackBar _trackFreq = null!;
    private ComboBox _cmbStep = null!;
    private Button _btnStepDown = null!;
    private Button _btnStepUp = null!;
    private Button _btnSeekDown = null!;
    private Button _btnSeekUp = null!;
    private NumericUpDown _numSeekThreshold = null!;
    private Button _btnMute = null!;
    private TrackBar _trackVolume = null!;
    private Label _lblVolumePct = null!;
    private Button _btnArmSavePreset = null!;
    private SignalMeterCard _cardFmSignal = null!;
    private AudioOscilloscopeControl _oscilloscope = null!;

    public FmRadioPanel(
        FmAudioGraphEngine fmEngine,
        Func<BdaDeviceInfo?> getSelectedDevice,
        Func<NetworkProviderMode> getSelectedProviderMode,
        Action beforeStartFmCallback,
        Action<DiagnosticLogEntry> logCallback)
    {
        _fmEngine = fmEngine;
        _getSelectedDevice = getSelectedDevice;
        _getSelectedProviderMode = getSelectedProviderMode;
        _beforeStartFmCallback = beforeStartFmCallback;
        _logCallback = logCallback;
        _presets = FmPresetStore.Load();

        Dock = DockStyle.Fill;
        BackColor = DarkTheme.BgSurface;
        Padding = new Padding(12);

        Paint += (_, e) =>
        {
            using var pen = new Pen(DarkTheme.BorderSubtle);
            e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        };

        BuildUi();

        _uiTimer = new System.Windows.Forms.Timer { Interval = 55 };
        _uiTimer.Tick += OnUiTimerTick;
    }

    public void StopFmFromExternal()
    {
        CancelSeekIfRunning();
        _uiTimer.Stop();
        if (_fmEngine.IsRunning)
            _fmEngine.Teardown();
        UpdateRunningUi(false);
    }

    public void SyncFrequencyFromExternal(double freqMHz, bool running)
    {
        SetFrequencyUi(freqMHz);
        UpdateRunningUi(running);
        if (running && !_uiTimer.Enabled)
            _uiTimer.Start();
        else if (!running)
            _uiTimer.Stop();
    }

    private void BuildUi()
    {
        // ---- ROW 1: Digital Frequency Display + Power + FM Signal Meter ----
        var topStrip = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 98,
            ColumnCount = 3,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        topStrip.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 40f));
        topStrip.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 32f));
        topStrip.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 28f));
        topStrip.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        // Left: Large Digital Frequency Readout
        var displayBox = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = DarkTheme.BgConsole,
            Padding = new Padding(14, 8, 14, 6),
            Margin = new Padding(0, 0, 10, 6)
        };
        displayBox.Paint += (_, e) =>
        {
            using var pen = new Pen(DarkTheme.BorderStrong);
            e.Graphics.DrawRectangle(pen, 0, 0, displayBox.Width - 1, displayBox.Height - 1);
        };

        _lblFreqDisplay = new Label
        {
            Text = "95.5 MHz",
            Dock = DockStyle.Top,
            Height = 52,
            Font = new Font("Consolas", 30f, FontStyle.Bold),
            ForeColor = DarkTheme.AccentCyan,
            TextAlign = ContentAlignment.MiddleLeft
        };

        _lblPathBadge = new Label
        {
            Text = "FM DESLIGADO · Faixa 87.5 – 108.0 MHz",
            Dock = DockStyle.Fill,
            Font = DarkTheme.MonoFont,
            ForeColor = DarkTheme.TextMuted,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft
        };

        displayBox.Controls.Add(_lblPathBadge);
        displayBox.Controls.Add(_lblFreqDisplay);

        // Middle: Power + Volume + Mute
        var audioCtrlBox = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = DarkTheme.BgElevated,
            Padding = new Padding(10, 8, 10, 8),
            Margin = new Padding(0, 0, 10, 6)
        };
        audioCtrlBox.Paint += (_, e) =>
        {
            using var pen = new Pen(DarkTheme.BorderSubtle);
            e.Graphics.DrawRectangle(pen, 0, 0, audioCtrlBox.Width - 1, audioCtrlBox.Height - 1);
        };

        var powerRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 36,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.Transparent
        };

        _btnToggleFm = DarkTheme.CreateButton("▶ Ligar Rádio FM", DarkTheme.AccentBlue, 155, 30);
        _btnToggleFm.Margin = new Padding(0, 0, 8, 0);
        _btnToggleFm.Click += OnToggleFmClick;

        _btnMute = DarkTheme.CreateButton("🔊 Mudo", DarkTheme.BgSurface, 94, 30);
        _btnMute.Margin = new Padding(0);
        _btnMute.Click += OnMuteToggleClick;

        powerRow.Controls.Add(_btnToggleFm);
        powerRow.Controls.Add(_btnMute);

        var volRow = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(0, 4, 0, 0),
            BackColor = Color.Transparent
        };

        var lblVolTitle = new Label
        {
            Text = "Volume:",
            Dock = DockStyle.Left,
            Width = 56,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = DarkTheme.TextSecondary,
            Font = DarkTheme.SmallFont
        };

        _lblVolumePct = new Label
        {
            Text = "85%",
            Dock = DockStyle.Right,
            Width = 42,
            TextAlign = ContentAlignment.MiddleRight,
            ForeColor = DarkTheme.AccentCyan,
            Font = DarkTheme.MonoBoldFont
        };

        _trackVolume = new TrackBar
        {
            Dock = DockStyle.Fill,
            Minimum = 0,
            Maximum = 100,
            Value = 85,
            TickStyle = TickStyle.None,
            BackColor = DarkTheme.BgElevated
        };
        _trackVolume.ValueChanged += OnVolumeChanged;

        volRow.Controls.Add(_trackVolume);
        volRow.Controls.Add(lblVolTitle);
        volRow.Controls.Add(_lblVolumePct);

        audioCtrlBox.Controls.Add(volRow);
        audioCtrlBox.Controls.Add(powerRow);

        // Right: FM Signal Strength Meter Card
        _cardFmSignal = new SignalMeterCard
        {
            Dock = DockStyle.Fill,
            Title = "Sinal FM (Strength / Qual)",
            MainValueText = "-- %",
            SubValueText = "Aguardando",
            PeakText = "FM",
            AccentColor = DarkTheme.AccentEmerald,
            Margin = new Padding(0, 0, 0, 6)
        };

        topStrip.Controls.Add(displayBox, 0, 0);
        topStrip.Controls.Add(audioCtrlBox, 1, 0);
        topStrip.Controls.Add(_cardFmSignal, 2, 0);

        // ---- ROW 2: Tuning Slider + Step + Seek Controls ----
        var tuneBox = new Panel
        {
            Dock = DockStyle.Top,
            Height = 76,
            BackColor = DarkTheme.BgElevated,
            Padding = new Padding(10, 6, 10, 6),
            Margin = new Padding(0, 0, 0, 6)
        };
        tuneBox.Paint += (_, e) =>
        {
            using var pen = new Pen(DarkTheme.BorderSubtle);
            e.Graphics.DrawRectangle(pen, 0, 0, tuneBox.Width - 1, tuneBox.Height - 1);
        };

        var sliderRow = new Panel
        {
            Dock = DockStyle.Top,
            Height = 30,
            BackColor = Color.Transparent
        };

        var lblMin = new Label
        {
            Text = "87.5",
            Dock = DockStyle.Left,
            Width = 40,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = DarkTheme.MonoFont,
            ForeColor = DarkTheme.TextMuted
        };
        var lblMax = new Label
        {
            Text = "108.0",
            Dock = DockStyle.Right,
            Width = 44,
            TextAlign = ContentAlignment.MiddleRight,
            Font = DarkTheme.MonoFont,
            ForeColor = DarkTheme.TextMuted
        };

        _trackFreq = new TrackBar
        {
            Dock = DockStyle.Fill,
            Minimum = 875,
            Maximum = 1080,
            Value = 955,
            SmallChange = 1,
            LargeChange = 2,
            TickFrequency = 5,
            TickStyle = TickStyle.BottomRight,
            BackColor = DarkTheme.BgElevated
        };
        _trackFreq.ValueChanged += OnTrackFreqValueChanged;

        sliderRow.Controls.Add(_trackFreq);
        sliderRow.Controls.Add(lblMin);
        sliderRow.Controls.Add(lblMax);

        var seekFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Padding = new Padding(0, 3, 0, 0),
            BackColor = Color.Transparent
        };

        _btnSeekDown = DarkTheme.CreateButton("◄ Seek", DarkTheme.AccentBlue, 84, 28);
        _btnSeekDown.Margin = new Padding(0, 0, 6, 0);
        _btnSeekDown.Click += async (_, _) => await RunSeekAsync(direction: -1);

        _btnStepDown = DarkTheme.CreateButton("−", DarkTheme.BgSurface, 34, 28);
        _btnStepDown.Margin = new Padding(0, 0, 4, 0);
        _btnStepDown.Click += (_, _) => StepFrequency(-_stepMHz);

        _btnStepUp = DarkTheme.CreateButton("+", DarkTheme.BgSurface, 34, 28);
        _btnStepUp.Margin = new Padding(0, 0, 6, 0);
        _btnStepUp.Click += (_, _) => StepFrequency(+_stepMHz);

        _btnSeekUp = DarkTheme.CreateButton("Seek ►", DarkTheme.AccentBlue, 84, 28);
        _btnSeekUp.Margin = new Padding(0, 0, 16, 0);
        _btnSeekUp.Click += async (_, _) => await RunSeekAsync(direction: +1);

        seekFlow.Controls.Add(_btnSeekDown);
        seekFlow.Controls.Add(_btnStepDown);
        seekFlow.Controls.Add(_btnStepUp);
        seekFlow.Controls.Add(_btnSeekUp);

        seekFlow.Controls.Add(MakeSmallLabel("Passo:"));
        _cmbStep = DarkTheme.CreateComboBox(90);
        _cmbStep.Items.AddRange(["0.1 MHz", "0.2 MHz"]);
        _cmbStep.SelectedIndex = 0;
        _cmbStep.Margin = new Padding(4, 1, 16, 0);
        _cmbStep.SelectedIndexChanged += (_, _) =>
        {
            _stepMHz = _cmbStep.SelectedIndex == 1 ? 0.2 : 0.1;
            _trackFreq.SmallChange = _cmbStep.SelectedIndex == 1 ? 2 : 1;
        };
        seekFlow.Controls.Add(_cmbStep);

        seekFlow.Controls.Add(MakeSmallLabel("Limiar Seek (%):"));
        _numSeekThreshold = new NumericUpDown
        {
            Width = 58,
            Minimum = 5,
            Maximum = 95,
            Value = 30,
            BackColor = DarkTheme.BgInput,
            ForeColor = DarkTheme.TextPrimary,
            Font = DarkTheme.MonoBoldFont,
            BorderStyle = BorderStyle.FixedSingle,
            Margin = new Padding(4, 2, 0, 0)
        };
        seekFlow.Controls.Add(_numSeekThreshold);

        tuneBox.Controls.Add(seekFlow);
        tuneBox.Controls.Add(sliderRow);

        // ---- ROW 3: 6 Saved Presets Bar (fm_presets.json) ----
        var presetsBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 40,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Padding = new Padding(0, 6, 0, 4),
            BackColor = Color.Transparent
        };

        presetsBar.Controls.Add(MakeSmallLabel("Presets (fm_presets.json):"));

        for (int i = 0; i < FmPresetStore.SlotCount; i++)
        {
            int idx = i;
            var btn = DarkTheme.CreateButton(FormatPresetText(_presets[idx]), DarkTheme.BgElevated, 114, 28);
            btn.Font = DarkTheme.MonoFont;
            btn.Margin = new Padding(4, 0, 2, 0);
            btn.Click += (_, _) => OnPresetButtonClick(idx);
            btn.MouseUp += (_, me) =>
            {
                if (me.Button == MouseButtons.Right)
                    SaveCurrentToPreset(idx);
            };
            _presetButtons[idx] = btn;
            presetsBar.Controls.Add(btn);
        }

        _btnArmSavePreset = DarkTheme.CreateButton("💾 Gravar", DarkTheme.BgSurface, 94, 28);
        _btnArmSavePreset.Font = DarkTheme.SmallFont;
        _btnArmSavePreset.Margin = new Padding(8, 0, 0, 0);
        _btnArmSavePreset.Click += (_, _) =>
        {
            _isSavePresetArmed = !_isSavePresetArmed;
            _btnArmSavePreset.BackColor = _isSavePresetArmed ? DarkTheme.AccentAmber : DarkTheme.BgSurface;
            _btnArmSavePreset.ForeColor = _isSavePresetArmed ? Color.Black : DarkTheme.TextPrimary;
            _btnArmSavePreset.Text = _isSavePresetArmed ? "Clique P1..P6" : "💾 Gravar";
        };
        presetsBar.Controls.Add(_btnArmSavePreset);

        // ---- ROW 4: Real-Time Audio Oscilloscope + Stereo VU Meter ----
        var scopeHost = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(0, 6, 0, 0),
            BackColor = Color.Transparent
        };

        _oscilloscope = new AudioOscilloscopeControl { Dock = DockStyle.Fill };
        scopeHost.Controls.Add(_oscilloscope);

        // Add in reverse dock order
        Controls.Add(scopeHost);
        Controls.Add(presetsBar);
        Controls.Add(tuneBox);
        Controls.Add(topStrip);
    }

    private void OnToggleFmClick(object? sender, EventArgs e)
    {
        if (_fmEngine.IsRunning)
        {
            CancelSeekIfRunning();
            _uiTimer.Stop();
            _fmEngine.Teardown();
            UpdateRunningUi(false);
            return;
        }

        StartFm();
    }

    public bool StartFm()
    {
        // Disconnect TV/Radar graph so ZT-UB10 hardware is completely free for FM
        _beforeStartFmCallback();

        BdaDeviceInfo? dev = _getSelectedDevice();
        NetworkProviderMode mode = _getSelectedProviderMode();

        bool ok = _fmEngine.Start(dev, mode, _currentFreqMHz);
        _fmEngine.SetVolume(_trackVolume.Value, _muted);
        UpdateRunningUi(ok);

        if (ok)
        {
            _uiTimer.Start();
        }
        return ok;
    }

    private void UpdateRunningUi(bool running)
    {
        if (running)
        {
            _btnToggleFm.Text = "■ Desligar FM";
            _btnToggleFm.BackColor = Color.FromArgb(170, 44, 44);
            string pathTag = _fmEngine.ActivePath == FmGraphPathKind.AnalogCrossbarFm
                ? "ANALÓGICO / CROSSBAR"
                : "FALLBACK BDA ÁUDIO";
            _lblPathBadge.Text = $"● {pathTag} · {_fmEngine.TopologySummary}";
            _lblPathBadge.ForeColor = DarkTheme.AccentEmerald;
        }
        else
        {
            _btnToggleFm.Text = "▶ Ligar Rádio FM";
            _btnToggleFm.BackColor = DarkTheme.AccentBlue;
            _lblPathBadge.Text = "FM DESLIGADO · Faixa 87.5 – 108.0 MHz";
            _lblPathBadge.ForeColor = DarkTheme.TextMuted;
            _oscilloscope.Clear();
            _cardFmSignal.MainValueText = "-- %";
            _cardFmSignal.SubValueText = "Desligado";
            _cardFmSignal.BarPercent = 0;
            _cardFmSignal.Invalidate();
        }
    }

    private void OnTrackFreqValueChanged(object? sender, EventArgs e)
    {
        if (_suppressSliderEvent) return;
        double mhz = _trackFreq.Value / 10.0;
        ApplyFrequency(mhz, verbose: true);
    }

    private void StepFrequency(double deltaMHz)
    {
        CancelSeekIfRunning();
        double next = Math.Round(_currentFreqMHz + deltaMHz, 1);
        if (next < MinFreqMHz) next = MaxFreqMHz;
        if (next > MaxFreqMHz) next = MinFreqMHz;
        ApplyFrequency(next, verbose: true);
    }

    private void ApplyFrequency(double freqMHz, bool verbose)
    {
        SetFrequencyUi(freqMHz);
        if (_fmEngine.IsRunning)
            _ = _fmEngine.TuneFrequency(_currentFreqMHz, verbose);
    }

    private void SetFrequencyUi(double freqMHz)
    {
        _currentFreqMHz = Math.Clamp(Math.Round(freqMHz, 1), MinFreqMHz, MaxFreqMHz);
        _lblFreqDisplay.Text = $"{_currentFreqMHz:F1} MHz";

        _suppressSliderEvent = true;
        try
        {
            int sliderVal = Math.Clamp((int)Math.Round(_currentFreqMHz * 10.0), _trackFreq.Minimum, _trackFreq.Maximum);
            _trackFreq.Value = sliderVal;
        }
        finally
        {
            _suppressSliderEvent = false;
        }
    }

    private async Task RunSeekAsync(int direction)
    {
        if (_isSeeking)
        {
            CancelSeekIfRunning();
            return;
        }

        if (!_fmEngine.IsRunning && !StartFm())
            return;

        _isSeeking = true;
        _seekCts = new CancellationTokenSource();
        CancellationToken ct = _seekCts.Token;

        int threshold = (int)_numSeekThreshold.Value;
        double startFreq = _currentFreqMHz;
        _btnSeekDown.Text = "■ Parar";
        _btnSeekUp.Text = "■ Parar";

        _logCallback(new DiagnosticLogEntry
        {
            Level = LogLevel.Info,
            Stage = "FM-SEEK",
            Message = $"Iniciando Seek {(direction > 0 ? "►" : "◄")} a partir de {startFreq:F1} MHz (passo {_stepMHz:F1} MHz, limiar >= {threshold}%)..."
        });

        try
        {
            int maxSteps = (int)Math.Ceiling((MaxFreqMHz - MinFreqMHz) / _stepMHz) + 1;
            double freq = startFreq;

            for (int step = 0; step < maxSteps; step++)
            {
                ct.ThrowIfCancellationRequested();

                freq = Math.Round(freq + direction * _stepMHz, 1);
                if (freq > MaxFreqMHz) freq = MinFreqMHz;
                if (freq < MinFreqMHz) freq = MaxFreqMHz;

                ApplyFrequency(freq, verbose: false);
                await Task.Delay(320, ct);

                FmSignalStatus sig = _fmEngine.ReadSignalStatus();
                UpdateFmSignalCard(sig);

                double metric = Math.Max(sig.StrengthNormalizedPercent, sig.QualityPercent);
                if (metric >= threshold || sig.SignalLocked)
                {
                    _logCallback(new DiagnosticLogEntry
                    {
                        Level = LogLevel.Success,
                        Stage = "FM-SEEK",
                        Message = $"Estação encontrada em {freq:F1} MHz (Força={sig.StrengthNormalizedPercent:F0}%, Qual={sig.QualityPercent}%, Lock={sig.SignalLocked})."
                    });
                    return;
                }
            }

            _logCallback(new DiagnosticLogEntry
            {
                Level = LogLevel.Warning,
                Stage = "FM-SEEK",
                Message = $"Seek concluiu volta completa sem ultrapassar limiar de {threshold}%."
            });
        }
        catch (OperationCanceledException)
        {
            _logCallback(new DiagnosticLogEntry
            {
                Level = LogLevel.Info,
                Stage = "FM-SEEK",
                Message = $"Seek interrompido em {_currentFreqMHz:F1} MHz."
            });
        }
        finally
        {
            _isSeeking = false;
            _seekCts?.Dispose();
            _seekCts = null;
            _btnSeekDown.Text = "◄ Seek";
            _btnSeekUp.Text = "Seek ►";
        }
    }

    private void CancelSeekIfRunning()
    {
        if (_seekCts != null && !_seekCts.IsCancellationRequested)
            _seekCts.Cancel();
    }

    private void OnMuteToggleClick(object? sender, EventArgs e)
    {
        _muted = !_muted;
        _btnMute.Text = _muted ? "🔇 Mudo" : "🔊 Mudo";
        _btnMute.BackColor = _muted ? Color.FromArgb(145, 50, 50) : DarkTheme.BgSurface;
        _fmEngine.SetVolume(_trackVolume.Value, _muted);
    }

    private void OnVolumeChanged(object? sender, EventArgs e)
    {
        _lblVolumePct.Text = $"{_trackVolume.Value}%";
        _fmEngine.SetVolume(_trackVolume.Value, _muted);
    }

    private void OnPresetButtonClick(int slotIndex)
    {
        if (_isSavePresetArmed)
        {
            SaveCurrentToPreset(slotIndex);
            _isSavePresetArmed = false;
            _btnArmSavePreset.BackColor = DarkTheme.BgSurface;
            _btnArmSavePreset.ForeColor = DarkTheme.TextPrimary;
            _btnArmSavePreset.Text = "💾 Gravar";
            return;
        }

        CancelSeekIfRunning();
        ApplyFrequency(_presets[slotIndex].FrequencyMHz, verbose: true);
    }

    private void SaveCurrentToPreset(int slotIndex)
    {
        _presets[slotIndex].FrequencyMHz = _currentFreqMHz;
        _presetButtons[slotIndex].Text = FormatPresetText(_presets[slotIndex]);

        try
        {
            FmPresetStore.Save(_presets);
            _logCallback(new DiagnosticLogEntry
            {
                Level = LogLevel.Success,
                Stage = "FM-PRESET",
                Message = $"Preset P{slotIndex + 1} salvo em {_currentFreqMHz:F1} MHz ({FmPresetStore.FilePath})."
            });
        }
        catch (Exception ex)
        {
            _logCallback(new DiagnosticLogEntry
            {
                Level = LogLevel.Error,
                Stage = "FM-PRESET",
                Message = $"Erro ao salvar fm_presets.json: {ex.Message}",
                HResult = ex.HResult
            });
        }
    }

    private void OnUiTimerTick(object? sender, EventArgs e)
    {
        if (!_fmEngine.IsRunning) return;

        _fmEngine.SampleTap.CopySnapshot(_waveScratch, out float rmsL, out float rmsR, out float peakL, out float peakR);
        double bps = _fmEngine.SampleTap.BytesPerSecond;
        string fmt = _fmEngine.SampleTap.IsPcm16Bit
            ? $"PCM 16-bit {_fmEngine.SampleTap.SampleRate} Hz {_fmEngine.SampleTap.Channels}ch · {bps / 1024.0:F1} kB/s"
            : $"Fluxo Bruto · {bps / 1024.0:F1} kB/s";
        _oscilloscope.UpdateAudio(_waveScratch, rmsL, rmsR, peakL, peakR, fmt);

        _tickCounter++;
        if (_tickCounter % 4 == 0 && !_isSeeking)
        {
            FmSignalStatus sig = _fmEngine.ReadSignalStatus();
            UpdateFmSignalCard(sig);
        }
    }

    private void UpdateFmSignalCard(FmSignalStatus sig)
    {
        _cardFmSignal.MainValueText = $"{sig.StrengthNormalizedPercent:F0} %";
        _cardFmSignal.SubValueText = $"Qual {sig.QualityPercent}% · {(sig.SignalLocked ? "LOCK" : sig.SignalPresent ? "SINAL" : "RUÍDO")}";
        _cardFmSignal.PeakText = $"{sig.FrequencyMHz:F1} MHz";
        _cardFmSignal.BarPercent = sig.StrengthNormalizedPercent;
        _cardFmSignal.PeakBarPercent = sig.QualityPercent;
        _cardFmSignal.AccentColor = sig.SignalLocked || sig.StrengthNormalizedPercent >= 50
            ? DarkTheme.AccentEmerald
            : sig.StrengthNormalizedPercent >= 25
                ? DarkTheme.AccentAmber
                : DarkTheme.AccentCyan;
        _cardFmSignal.Invalidate();
    }

    private static string FormatPresetText(FmPresetSlot slot) => $"P{slot.Slot} · {slot.FrequencyMHz:F1}";

    private static Label MakeSmallLabel(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Font = DarkTheme.SmallFont,
        ForeColor = DarkTheme.TextSecondary,
        Margin = new Padding(0, 6, 2, 0)
    };

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            CancelSeekIfRunning();
            _uiTimer.Stop();
            _uiTimer.Dispose();
        }
        base.Dispose(disposing);
    }
}
