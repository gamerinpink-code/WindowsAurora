using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using NAudio.Dsp;
using NAudio.Wave;
using SkiaSharp;
using SkiaSharp.Views.Desktop;

namespace WindowsAurora;

public partial class MainWindow : Window
{
    // --- Audio & FFT Configuration ---
    private const int FftLength = 4096;
    private const int BandCount = 96;
    private WasapiLoopbackCapture? _capture;
    private readonly Complex[] _fftBuffer = new Complex[FftLength];
    private readonly float[] _window = new float[FftLength];
    private int _fftPos;

    private readonly float[] _bands = new float[BandCount];
    private readonly float[] _peaks = new float[BandCount];
    private readonly float[] _leftWave = new float[256];
    private readonly float[] _rightWave = new float[256];
    private readonly object _audioLock = new();

    // Reusable render-thread buffers (zero per-frame heap allocations)
    private readonly float[] _bandsRender = new float[BandCount];
    private readonly float[] _peaksRender = new float[BandCount];
    private readonly float[] _leftRender = new float[256];
    private readonly float[] _rightRender = new float[256];
    private readonly SKPoint[] _bottomPts = new SKPoint[BandCount];
    private readonly SKPoint[] _topPts = new SKPoint[BandCount];

    // --- Reusable SkiaSharp Objects ---
    private readonly SKPaint _bgPaint = new();
    private readonly SKPaint _starPaint = new() { IsAntialias = true };
    private readonly SKPaint _auroraFillPaint = new() { IsAntialias = true, BlendMode = SKBlendMode.Plus };
    private readonly SKPaint _auroraGlowEdgePaint = new() { IsAntialias = true, Style = SKPaintStyle.Stroke, BlendMode = SKBlendMode.Plus };
    private readonly SKPaint _auroraCoreEdgePaint = new() { IsAntialias = true, Style = SKPaintStyle.Stroke, BlendMode = SKBlendMode.Plus };
    private readonly SKPaint _glowPaint = new() { BlendMode = SKBlendMode.Plus };
    private readonly SKPaint _spikePaint = new() { IsAntialias = true, StrokeCap = SKStrokeCap.Round, StrokeWidth = 3.5f, BlendMode = SKBlendMode.Plus };
    private readonly SKPaint _streakPaint = new() { IsAntialias = true, StrokeCap = SKStrokeCap.Round, BlendMode = SKBlendMode.Plus };
    private readonly SKPaint _waveGlowPaint = new() { IsAntialias = true, Style = SKPaintStyle.Stroke, BlendMode = SKBlendMode.Plus };
    private readonly SKPaint _waveCorePaint = new() { IsAntialias = true, Style = SKPaintStyle.Stroke, BlendMode = SKBlendMode.Plus };
    private readonly SKPaint _barPaint = new() { IsAntialias = true };
    private readonly SKPaint _reflectPaint = new() { IsAntialias = true };
    private readonly SKPaint _peakPaint = new() { IsAntialias = true, Color = new SKColor(240, 253, 250, 230) };

    private readonly SKPath _reusablePath = new();
    private readonly SKPath _reusableEdgePath = new();

    private int _cachedW;
    private int _cachedH;

    // --- Render & Starfield State ---
    private readonly DispatcherTimer _hudHideTimer;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastFrameTime;
    private float _phase;
    private float _bassEnergy;
    private float _midEnergy;
    private float _highEnergy;
    private bool _hudVisible = true;

    private struct Star { public float X, Y, Z, Hue; }
    private readonly Star[] _stars = new Star[240];
    private readonly Random _rng = new();

    // --- Fullscreen & Modes ---
    private bool _isFullscreen;
    private WindowState _prevState;
    private WindowStyle _prevStyle;
    private ResizeMode _prevResize;
    private int _currentMode;

    private readonly string[] _modeNames =
    {
        "1. Northern Lights (Aurora Ribbons)",
        "2. Radial Cyber-Halo",
        "3. Hyperdrive Starfield",
        "4. Liquid Silk Oscilloscope",
        "5. Neon Spectrum + Peak Hold"
    };

    public MainWindow()
    {
        InitializeComponent();

        for (int i = 0; i < FftLength; i++)
            _window[i] = 0.5f * (1f - MathF.Cos(2f * MathF.PI * i / (FftLength - 1)));

        for (int i = 0; i < _stars.Length; i++)
            ResetStar(ref _stars[i], randomZ: true);

        StartAudioCapture();

        // Sync directly to DWM VSync instead of DispatcherTimer
        CompositionTarget.Rendering += OnCompositionRendering;

        _hudHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _hudHideTimer.Tick += (_, _) => HideHud();
        _hudHideTimer.Start();
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        SkiaCanvas.InvalidateVisual();
    }

    // =========================================================================
    // AUDIO CAPTURE & EXPONENTIAL FFT PIPELINE
    // =========================================================================
    private void StartAudioCapture()
    {
        try
        {
            _capture = new WasapiLoopbackCapture();
            _capture.DataAvailable += OnAudioDataAvailable;
            _capture.StartRecording();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Could not start Windows audio loopback:\n{ex.Message}",
                "AuroraVisualiser", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnAudioDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (_capture == null || e.BytesRecorded == 0) return;

        int bytesPerSample = _capture.WaveFormat.BitsPerSample / 8;
        int channels = _capture.WaveFormat.Channels;
        int frameBytes = bytesPerSample * channels;
        int frames = e.BytesRecorded / frameBytes;

        lock (_audioLock)
        {
            for (int f = 0; f < frames; f++)
            {
                int offset = f * frameBytes;
                float left = BitConverter.ToSingle(e.Buffer, offset);
                float right = channels > 1 ? BitConverter.ToSingle(e.Buffer, offset + 4) : left;
                float mono = (left + right) * 0.5f;

                int waveIdx = (_fftPos + f) % _leftWave.Length;
                _leftWave[waveIdx] = left;
                _rightWave[waveIdx] = right;

                _fftBuffer[_fftPos].X = mono * _window[_fftPos];
                _fftBuffer[_fftPos].Y = 0;
                _fftPos++;

                if (_fftPos >= FftLength)
                {
                    _fftPos = 0;
                    ProcessFftFrame(_capture.WaveFormat.SampleRate);
                }
            }
        }
    }

    private void ProcessFftFrame(int sampleRate)
    {
        FastFourierTransform.FFT(true, (int)Math.Log2(FftLength), _fftBuffer);

        int halfFft = FftLength / 2;
        float minFreq = 28f;
        float maxFreq = MathF.Min(16000f, sampleRate * 0.45f);
        float logMin = MathF.Log10(minFreq);
        float logMax = MathF.Log10(maxFreq);

        for (int b = 0; b < BandCount; b++)
        {
            float t0 = (float)b / BandCount;
            float t1 = (float)(b + 1) / BandCount;
            int binStart = Math.Clamp((int)(MathF.Pow(10f, logMin + (logMax - logMin) * t0) * FftLength / sampleRate), 1, halfFft - 1);
            int binEnd = Math.Clamp((int)(MathF.Pow(10f, logMin + (logMax - logMin) * t1) * FftLength / sampleRate), binStart + 1, halfFft);

            float sum = 0f;
            for (int k = binStart; k < binEnd; k++)
            {
                float mag = MathF.Sqrt(_fftBuffer[k].X * _fftBuffer[k].X + _fftBuffer[k].Y * _fftBuffer[k].Y);
                sum += mag;
            }

            float avg = sum / (binEnd - binStart);
            float tilt = 1f + (b / (float)BandCount) * 2.6f;
            float target = Math.Clamp(MathF.Sqrt(avg * 18f) * tilt, 0f, 1.35f);

            float coeff = target > _bands[b] ? 0.62f : 0.14f;
            _bands[b] += (target - _bands[b]) * coeff;

            if (_bands[b] > _peaks[b])
                _peaks[b] = _bands[b];
            else
                _peaks[b] = MathF.Max(0f, _peaks[b] - 0.012f);
        }
    }

    // =========================================================================
    // HIGH-SPEED SKIASHARP RENDERING DISPATCHER
    // =========================================================================
    private void SkiaCanvas_PaintSurface(object? sender, SKPaintSurfaceEventArgs e)
    {
        SKCanvas canvas = e.Surface.Canvas;
        int w = e.Info.Width;
        int h = e.Info.Height;
        if (w <= 0 || h <= 0) return;

        // Delta-time normalization so animation speed stays identical at 60Hz, 120Hz, or 240Hz
        double now = _clock.Elapsed.TotalSeconds;
        float dt = _lastFrameTime == 0 ? 0.016f : Math.Clamp((float)(now - _lastFrameTime), 0.001f, 0.05f);
        _lastFrameTime = now;
        float timeScale = dt * 60f;

        lock (_audioLock)
        {
            Array.Copy(_bands, _bandsRender, BandCount);
            Array.Copy(_peaks, _peaksRender, BandCount);
            Array.Copy(_leftWave, _leftRender, _leftRender.Length);
            Array.Copy(_rightWave, _rightRender, _rightRender.Length);
        }

        _bassEnergy = AverageRange(_bandsRender, 0, 14);
        _midEnergy = AverageRange(_bandsRender, 14, 52);
        _highEnergy = AverageRange(_bandsRender, 52, BandCount);
        _phase += (0.012f + _midEnergy * 0.045f) * timeScale;

        // Rebuild resolution-dependent shaders ONLY when window size changes
        if (w != _cachedW || h != _cachedH)
        {
            _cachedW = w;
            _cachedH = h;

            _bgPaint.Shader?.Dispose();
            _bgPaint.Shader = SKShader.CreateLinearGradient(
                new SKPoint(0, 0), new SKPoint(0, h),
                new[] { new SKColor(4, 7, 16), new SKColor(8, 15, 32), new SKColor(5, 9, 19) },
                SKShaderTileMode.Clamp);

            float floorY = h * 0.72f;
            float maxBarH = h * 0.56f;
            _barPaint.Shader?.Dispose();
            _barPaint.Shader = SKShader.CreateLinearGradient(
                new SKPoint(0, floorY), new SKPoint(0, floorY - maxBarH),
                new[] { new SKColor(16, 185, 129), new SKColor(56, 189, 248), new SKColor(168, 85, 247) },
                SKShaderTileMode.Clamp);

            _reflectPaint.Shader?.Dispose();
            _reflectPaint.Shader = SKShader.CreateLinearGradient(
                new SKPoint(0, floorY + 3f), new SKPoint(0, floorY + maxBarH * 0.35f),
                new[] { new SKColor(52, 211, 153, 75), SKColors.Transparent },
                SKShaderTileMode.Clamp);
        }

        canvas.DrawRect(0, 0, w, h, _bgPaint);

        switch (_currentMode)
        {
            case 0: DrawNorthernLights(canvas, w, h, _bandsRender); break;
            case 1: DrawRadialCyberHalo(canvas, w, h, _bandsRender); break;
            case 2: DrawHyperdriveStarfield(canvas, w, h, timeScale); break;
            case 3: DrawLiquidOscilloscope(canvas, w, h, _leftRender, _rightRender); break;
            case 4: DrawNeonSpectrum(canvas, w, h, _bandsRender, _peaksRender); break;
        }
    }

    // =========================================================================
    // MODE 1: NORTHERN LIGHTS (MULTI-LAYER AURORA SILK RIBBONS)
    // =========================================================================
    private void DrawNorthernLights(SKCanvas canvas, int w, int h, float[] bands)
    {
        for (int i = 0; i < 90; i++)
        {
            float sx = ((i * 7919) % 1000) / 1000f * w;
            float sy = ((i * 6271) % 1000) / 1000f * (h * 0.65f);
            byte alpha = (byte)(60 + 110 * MathF.Sin(_phase * 1.4f + i));
            _starPaint.Color = new SKColor(210, 235, 255, alpha);
            canvas.DrawCircle(sx, sy, (i % 3 == 0) ? 1.6f : 1.0f, _starPaint);
        }

        DrawAuroraCurtain(canvas, w, h, bands, 0.44f, 0.42f, 1.8f, 0.0f,
            new SKColor(16, 185, 129, 175), new SKColor(139, 92, 246, 110), glowWidth: 16f);

        DrawAuroraCurtain(canvas, w, h, bands, 0.54f, 0.48f, 2.5f, 2.1f,
            new SKColor(52, 211, 153, 195), new SKColor(56, 189, 248, 125), glowWidth: 12f);

        DrawAuroraCurtain(canvas, w, h, bands, 0.64f, 0.52f, 3.2f, 4.3f,
            new SKColor(110, 231, 183, 215), new SKColor(168, 85, 247, 135), glowWidth: 8f);
    }

    private void DrawAuroraCurtain(
        SKCanvas canvas, int w, int h, float[] bands,
        float baseYRatio, float heightScale, float freqMult, float phaseOffset,
        SKColor bottomColor, SKColor midColor, float glowWidth)
    {
        int segments = BandCount;
        float stepX = (float)w / (segments - 1);
        float baseY = h * baseYRatio;

        for (int i = 0; i < segments; i++)
        {
            float nx = (float)i / (segments - 1);
            float energy = bands[i];

            float wave = MathF.Sin(nx * MathF.PI * freqMult + _phase + phaseOffset) * (35f + _bassEnergy * 55f)
                       + MathF.Cos(nx * MathF.PI * (freqMult * 1.7f) - _phase * 0.7f) * 22f;

            float curtainHeight = (60f + energy * h * heightScale) * (0.65f + 0.35f * MathF.Sin(nx * MathF.PI));
            float by = baseY + wave;
            float ty = by - curtainHeight;

            _bottomPts[i] = new SKPoint(i * stepX, by);
            _topPts[i] = new SKPoint(i * stepX, ty);
        }

        _reusablePath.Reset();
        _reusablePath.MoveTo(_bottomPts[0]);
        for (int i = 1; i < segments; i++)
        {
            var mid = new SKPoint((_bottomPts[i - 1].X + _bottomPts[i].X) * 0.5f, (_bottomPts[i - 1].Y + _bottomPts[i].Y) * 0.5f);
            _reusablePath.QuadTo(_bottomPts[i - 1], mid);
        }
        _reusablePath.LineTo(_bottomPts[^1]);

        for (int i = segments - 1; i >= 1; i--)
        {
            var mid = new SKPoint((_topPts[i].X + _topPts[i - 1].X) * 0.5f, (_topPts[i].Y + _topPts[i - 1].Y) * 0.5f);
            _reusablePath.QuadTo(_topPts[i], mid);
        }
        _reusablePath.LineTo(_topPts[0]);
        _reusablePath.Close();

        // Smooth vertical gradient fade replaces expensive fullscreen Gaussian blur
        using var gradient = SKShader.CreateLinearGradient(
            new SKPoint(0, baseY + 35),
            new SKPoint(0, baseY - h * heightScale),
            new[] { SKColors.Transparent, bottomColor, midColor, SKColors.Transparent },
            new[] { 0.0f, 0.12f, 0.52f, 1.0f },
            SKShaderTileMode.Clamp);

        _auroraFillPaint.Shader = gradient;
        canvas.DrawPath(_reusablePath, _auroraFillPaint);
        _auroraFillPaint.Shader = null;

        _reusableEdgePath.Reset();
        _reusableEdgePath.MoveTo(_bottomPts[0]);
        for (int i = 1; i < segments; i++)
            _reusableEdgePath.LineTo(_bottomPts[i]);

        // Two-pass additive stroke (wide soft halo + bright core) instead of software MaskFilter blur
        _auroraGlowEdgePaint.StrokeWidth = glowWidth + _highEnergy * 5f;
        _auroraGlowEdgePaint.Color = bottomColor.WithAlpha(55);
        canvas.DrawPath(_reusableEdgePath, _auroraGlowEdgePaint);

        _auroraCoreEdgePaint.StrokeWidth = 2.2f + _highEnergy * 2.5f;
        _auroraCoreEdgePaint.Color = bottomColor.WithAlpha(220);
        canvas.DrawPath(_reusableEdgePath, _auroraCoreEdgePaint);
    }

    // =========================================================================
    // MODE 2: RADIAL CYBER-HALO
    // =========================================================================
    private void DrawRadialCyberHalo(SKCanvas canvas, int w, int h, float[] bands)
    {
        float cx = w * 0.5f;
        float cy = h * 0.5f;
        float baseRadius = MathF.Min(w, h) * 0.22f + _bassEnergy * 42f;

        using var radial = SKShader.CreateRadialGradient(
            new SKPoint(cx, cy), baseRadius * 2.2f,
            new[] { new SKColor(52, 211, 153, 95), new SKColor(139, 92, 246, 40), SKColors.Transparent },
            SKShaderTileMode.Clamp);

        _glowPaint.Shader = radial;
        canvas.DrawCircle(cx, cy, baseRadius * 2.2f, _glowPaint);
        _glowPaint.Shader = null;

        int totalSpikes = BandCount * 2;
        for (int i = 0; i < totalSpikes; i++)
        {
            int bandIdx = i < BandCount ? i : (totalSpikes - 1 - i);
            float angle = (i / (float)totalSpikes) * MathF.PI * 2f - MathF.PI * 0.5f + _phase * 0.15f;
            float len = 12f + bands[bandIdx] * MathF.Min(w, h) * 0.24f;

            float cos = MathF.Cos(angle);
            float sin = MathF.Sin(angle);

            float hue = (155f + (bandIdx / (float)BandCount) * 135f + _phase * 25f) % 360f;
            _spikePaint.Color = SKColor.FromHsl(hue, 88f, 62f);

            canvas.DrawLine(
                cx + cos * baseRadius,
                cy + sin * baseRadius,
                cx + cos * (baseRadius + len),
                cy + sin * (baseRadius + len),
                _spikePaint);
        }
    }

    // =========================================================================
    // MODE 3: HYPERDRIVE STARFIELD
    // =========================================================================
    private void DrawHyperdriveStarfield(SKCanvas canvas, int w, int h, float timeScale)
    {
        float cx = w * 0.5f;
        float cy = h * 0.5f;
        float speed = (0.008f + _bassEnergy * 0.045f + _midEnergy * 0.02f) * timeScale;

        for (int i = 0; i < _stars.Length; i++)
        {
            ref var s = ref _stars[i];
            float prevZ = s.Z;
            s.Z -= speed;
            if (s.Z <= 0.02f)
            {
                ResetStar(ref s, randomZ: false);
                prevZ = s.Z;
            }

            float sx = cx + (s.X / s.Z) * cx;
            float sy = cy + (s.Y / s.Z) * cy;
            float px = cx + (s.X / prevZ) * cx;
            float py = cy + (s.Y / prevZ) * cy;

            if (sx < -50 || sx > w + 50 || sy < -50 || sy > h + 50)
            {
                ResetStar(ref s, randomZ: false);
                continue;
            }

            float depth = 1f - s.Z;
            _streakPaint.StrokeWidth = 1f + depth * (3.5f + _bassEnergy * 3f);
            _streakPaint.Color = SKColor.FromHsl((s.Hue + _phase * 30f) % 360f, 85f, 55f + depth * 35f);
            canvas.DrawLine(px, py, sx, sy, _streakPaint);
        }
    }

    private void ResetStar(ref Star s, bool randomZ)
    {
        s.X = (float)(_rng.NextDouble() * 2.0 - 1.0);
        s.Y = (float)(_rng.NextDouble() * 2.0 - 1.0);
        s.Z = randomZ ? (float)_rng.NextDouble() * 0.95f + 0.05f : 1.0f;
        s.Hue = 150f + (float)_rng.NextDouble() * 140f;
    }

    // =========================================================================
    // MODE 4: LIQUID SILK OSCILLOSCOPE
    // =========================================================================
    private void DrawLiquidOscilloscope(SKCanvas canvas, int w, int h, float[] left, float[] right)
    {
        float cy = h * 0.5f;
        float amp = h * (0.28f + _bassEnergy * 0.22f);

        DrawWaveStrand(canvas, w, cy, amp, left, right, -6f, new SKColor(236, 72, 153, 210));
        DrawWaveStrand(canvas, w, cy, amp, left, right, 0f, new SKColor(52, 211, 153, 240));
        DrawWaveStrand(canvas, w, cy, amp, left, right, +6f, new SKColor(56, 189, 248, 210));
    }

    private void DrawWaveStrand(SKCanvas canvas, int w, float cy, float amp, float[] left, float[] right, float yOffset, SKColor color)
    {
        _reusablePath.Reset();
        float stepX = (float)w / (left.Length - 1);

        for (int i = 0; i < left.Length; i++)
        {
            float sample = (left[i] + right[(i + 16) % right.Length]) * 0.5f;
            float x = i * stepX;
            float y = cy + yOffset + sample * amp;
            if (i == 0) _reusablePath.MoveTo(x, y);
            else _reusablePath.LineTo(x, y);
        }

        // Two-pass additive glow (soft wide aura + crisp inner wave)
        _waveGlowPaint.StrokeWidth = 9f + _bassEnergy * 6f;
        _waveGlowPaint.Color = color.WithAlpha(55);
        canvas.DrawPath(_reusablePath, _waveGlowPaint);

        _waveCorePaint.StrokeWidth = 2.8f + _bassEnergy * 2.5f;
        _waveCorePaint.Color = color;
        canvas.DrawPath(_reusablePath, _waveCorePaint);
    }

    // =========================================================================
    // MODE 5: NEON SPECTRUM + PEAK HOLD + FLOOR REFLECTION
    // =========================================================================
    private void DrawNeonSpectrum(SKCanvas canvas, int w, int h, float[] bands, float[] peaks)
    {
        float floorY = h * 0.72f;
        float maxBarH = h * 0.56f;
        float totalSlot = (w * 0.88f) / BandCount;
        float barW = MathF.Max(3f, totalSlot * 0.72f);
        float startX = w * 0.06f;

        for (int i = 0; i < BandCount; i++)
        {
            float x = startX + i * totalSlot;
            float barH = MathF.Max(4f, bands[i] * maxBarH);
            float peakY = floorY - peaks[i] * maxBarH - 5f;

            // Uses pre-cached resolution-wide gradient shaders (0 allocations per frame)
            canvas.DrawRoundRect(x, floorY - barH, barW, barH, 3f, 3f, _barPaint);
            canvas.DrawRoundRect(x, floorY + 3f, barW, barH * 0.35f, 3f, 3f, _reflectPaint);
            canvas.DrawRoundRect(x, peakY, barW, 3f, 1.5f, 1.5f, _peakPaint);
        }
    }

    private static float AverageRange(float[] arr, int start, int end)
    {
        float sum = 0f;
        for (int i = start; i < end; i++) sum += arr[i];
        return sum / Math.Max(1, end - start);
    }

    // =========================================================================
    // TRUE BORDERLESS FULLSCREEN & AUTO-HIDING HUD
    // =========================================================================
    public void ToggleFullscreen()
    {
        if (!_isFullscreen)
        {
            _prevState = WindowState;
            _prevStyle = WindowStyle;
            _prevResize = ResizeMode;

            if (WindowState == WindowState.Maximized)
                WindowState = WindowState.Normal;

            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
            Topmost = true;
            _isFullscreen = true;
            FullscreenBtn.Content = "❐ Windowed (F11)";
        }
        else
        {
            Topmost = false;
            WindowStyle = _prevStyle;
            ResizeMode = _prevResize;
            WindowState = _prevState;
            _isFullscreen = false;
            FullscreenBtn.Content = "⛶ Fullscreen (F11)";
        }
    }

    private void SwitchMode(int delta)
    {
        _currentMode = (_currentMode + delta + _modeNames.Length) % _modeNames.Length;
        ModeTitleText.Text = _modeNames[_currentMode];
        ShowHud();
    }

    private void ShowHud()
    {
        if (!_hudVisible)
        {
            _hudVisible = true;
            Mouse.OverrideCursor = null;
            HudBar.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(180)));
        }

        _hudHideTimer.Stop();
        _hudHideTimer.Start();
    }

    private void HideHud()
    {
        _hudVisible = false;
        if (_isFullscreen)
            Mouse.OverrideCursor = Cursors.None;
        HudBar.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(450)));
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.F11: ToggleFullscreen(); break;
            case Key.Escape when _isFullscreen: ToggleFullscreen(); break;
            case Key.Right: SwitchMode(1); break;
            case Key.Left: SwitchMode(-1); break;
            case Key.D1: _currentMode = 0; SwitchMode(0); break;
            case Key.D2: _currentMode = 1; SwitchMode(0); break;
            case Key.D3: _currentMode = 2; SwitchMode(0); break;
            case Key.D4: _currentMode = 3; SwitchMode(0); break;
            case Key.D5: _currentMode = 4; SwitchMode(0); break;
        }
    }

    private void Window_MouseMove(object sender, MouseEventArgs e) => ShowHud();
    private void Window_MouseDoubleClick(object sender, MouseButtonEventArgs e) => ToggleFullscreen();
    private void PrevMode_Click(object sender, RoutedEventArgs e) => SwitchMode(-1);
    private void NextMode_Click(object sender, RoutedEventArgs e) => SwitchMode(1);
    private void Fullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        CompositionTarget.Rendering -= OnCompositionRendering;
        _hudHideTimer.Stop();
        _capture?.StopRecording();
        _capture?.Dispose();

        _bgPaint.Dispose();
        _starPaint.Dispose();
        _auroraFillPaint.Dispose();
        _auroraGlowEdgePaint.Dispose();
        _auroraCoreEdgePaint.Dispose();
        _glowPaint.Dispose();
        _spikePaint.Dispose();
        _streakPaint.Dispose();
        _waveGlowPaint.Dispose();
        _waveCorePaint.Dispose();
        _barPaint.Dispose();
        _reflectPaint.Dispose();
        _peakPaint.Dispose();
        _reusablePath.Dispose();
        _reusableEdgePath.Dispose();
    }
}
