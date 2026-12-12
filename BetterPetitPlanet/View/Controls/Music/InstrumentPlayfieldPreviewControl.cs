using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using BetterPetitPlanet.Core.Config;
using BetterPetitPlanet.GameTask.Music.Model;
using BetterPetitPlanet.GameTask.Music.Rendering;
using BetterPetitPlanet.GameTask.Music.Skins;

namespace BetterPetitPlanet.View.Controls.Music;

/// <summary>
/// Strictly isolated, reference-faithful in-app WPF playfield preview control.
/// Drives a synthetic looping demo chart with zero hardware input actuation,
/// rendering native default, built-in reference, and custom skins with real-time effects
/// (onset and hold-end hit bursts, hold particles, chord sync ribbons, lane guides, and keycaps).
/// </summary>
public sealed class InstrumentPlayfieldPreviewControl : FrameworkElement
{
    private static readonly Brush DarkBackdropBrush = CreateFrozenBrush(Color.FromRgb(22, 26, 34));

    public static readonly DependencyProperty SkinProperty = DependencyProperty.Register(
        nameof(Skin), typeof(MusicSkin), typeof(InstrumentPlayfieldPreviewControl),
        new FrameworkPropertyMetadata(MusicSkin.Default, FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty EffectsConfigProperty = DependencyProperty.Register(
        nameof(EffectsConfig), typeof(MusicOverlayEffectsConfig), typeof(InstrumentPlayfieldPreviewControl),
        new FrameworkPropertyMetadata(new MusicOverlayEffectsConfig(), FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty LayoutConfigProperty = DependencyProperty.Register(
        nameof(LayoutConfig), typeof(MusicOverlayLayoutConfig), typeof(InstrumentPlayfieldPreviewControl),
        new FrameworkPropertyMetadata(CreatePreviewLayout(), FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty FallDurationMsProperty = DependencyProperty.Register(
        nameof(FallDurationMs), typeof(int), typeof(InstrumentPlayfieldPreviewControl),
        new FrameworkPropertyMetadata(3000, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty VisualOffsetMsProperty = DependencyProperty.Register(
        nameof(VisualOffsetMs), typeof(int), typeof(InstrumentPlayfieldPreviewControl),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsPlayingProperty = DependencyProperty.Register(
        nameof(IsPlaying), typeof(bool), typeof(InstrumentPlayfieldPreviewControl),
        new FrameworkPropertyMetadata(true, OnPlaybackStateChanged));

    private readonly MusicPreviewSource _preview = new(loopDurationMs: 9000.0);
    private readonly MusicEffectTimeline _effectTimeline = new();
    private readonly HashSet<string> _activeKeysBuffer = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PerformanceEvent> _holdingNotesBuffer = new(8);
    private bool _renderingHooked;
    private TimeSpan _lastRenderingTime = TimeSpan.MinValue;
    private long _lastRenderTimestamp;
    private static readonly long MinFrameIntervalTicks = (long)(Stopwatch.Frequency / 60.0);

    public InstrumentPlayfieldPreviewControl()
    {
        ClipToBounds = true;
        _preview.Seek(2400.0);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += OnIsVisibleChanged;
    }

    public MusicSkin Skin
    {
        get => (MusicSkin)GetValue(SkinProperty);
        set => SetValue(SkinProperty, value);
    }

    public MusicOverlayEffectsConfig EffectsConfig
    {
        get => (MusicOverlayEffectsConfig)GetValue(EffectsConfigProperty);
        set => SetValue(EffectsConfigProperty, value);
    }

    public MusicOverlayLayoutConfig LayoutConfig
    {
        get => (MusicOverlayLayoutConfig)GetValue(LayoutConfigProperty);
        set => SetValue(LayoutConfigProperty, value);
    }

    public int FallDurationMs
    {
        get => (int)GetValue(FallDurationMsProperty);
        set => SetValue(FallDurationMsProperty, value);
    }

    public int VisualOffsetMs
    {
        get => (int)GetValue(VisualOffsetMsProperty);
        set => SetValue(VisualOffsetMsProperty, value);
    }

    public bool IsPlaying
    {
        get => (bool)GetValue(IsPlayingProperty);
        set => SetValue(IsPlayingProperty, value);
    }

    public void ResetDemo()
    {
        _effectTimeline.Clear();
        _preview.Seek(2400.0);
        InvalidateVisual();
    }

    private static MusicOverlayLayoutConfig CreatePreviewLayout() => new()
    {
        X = 0.0,
        Y = 0.0,
        Width = 1.0,
        Height = 1.0,
        Scale = 1.0,
        JudgementLine = 0.78
    };

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is InstrumentPlayfieldPreviewControl control)
        {
            control.InvalidateVisual();
        }
    }

    private static void OnPlaybackStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not InstrumentPlayfieldPreviewControl control)
            return;

        if ((bool)e.NewValue)
            control._preview.Start();
        else
            control._preview.Pause();

        control.UpdateRenderingHook();
        control.InvalidateVisual();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (IsPlaying)
            _preview.Start();
        else
            _preview.Pause();
        UpdateRenderingHook();
        InvalidateVisual();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachRenderingHook();
        _preview.Pause();
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        UpdateRenderingHook();
        if (IsVisible)
            InvalidateVisual();
    }

    private void UpdateRenderingHook()
    {
        bool shouldHook = IsLoaded && IsVisible && IsPlaying;
        if (shouldHook && !_renderingHooked)
        {
            CompositionTarget.Rendering += OnCompositionRendering;
            _renderingHooked = true;
        }
        else if (!shouldHook && _renderingHooked)
        {
            DetachRenderingHook();
        }
    }

    private void DetachRenderingHook()
    {
        if (!_renderingHooked)
            return;
        CompositionTarget.Rendering -= OnCompositionRendering;
        _renderingHooked = false;
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (e is RenderingEventArgs args)
        {
            if (args.RenderingTime == _lastRenderingTime)
                return;
            _lastRenderingTime = args.RenderingTime;
        }

        long now = Stopwatch.GetTimestamp();
        if (now - _lastRenderTimestamp < MinFrameIntervalTicks)
            return;
        _lastRenderTimestamp = now;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth;
        double height = ActualHeight;
        if (width < 4 || height < 4)
            return;

        var skin = Skin ?? MusicSkin.Default;
        var effects = EffectsConfig ?? new MusicOverlayEffectsConfig();
        var layout = LayoutConfig ?? CreatePreviewLayout();
        int fallMs = Math.Clamp(FallDurationMs, 500, 10000);
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // Clean dark backdrop behind transparent background opacity levels.
        dc.DrawRectangle(DarkBackdropBrush, null, new Rect(0, 0, width, height));

        // 1. Track background, lane guides, and judgement bar.
        PlayfieldTrackRenderer.DrawTracks(dc, width, height, layout, effects, dpi, skin,
            includeLabels: false, includePoints: false);

        // 2. Capture isolated synthetic preview snapshot and advance effect timeline.
        double nowMs = Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;
        var snapshot = _preview.CaptureSnapshot(nowMs);
        double displayTime = snapshot.PositionMs + VisualOffsetMs;
        double burstDuration = HitBurstEffectRenderer.Duration(skin);
        var visibleNotes = _preview.ChartIndex.GetVisibleNotes(displayTime - burstDuration, displayTime + fallMs);

        // Preview session ID starts with "preview-", so MusicEffectTimeline triggers
        // both onset hit bursts and hold-end completion hit bursts automatically.
        _effectTimeline.Update(snapshot, visibleNotes, hasChart: true, displayTime, burstDuration);

        _activeKeysBuffer.Clear();
        for (int i = 0; i < snapshot.ActiveKeys.Count; i++)
            _activeKeysBuffer.Add(snapshot.ActiveKeys[i]);

        _holdingNotesBuffer.Clear();
        for (int i = 0; i < visibleNotes.Count; i++)
        {
            var note = visibleNotes[i];
            int noteDuration = MusicChartIndex.GetNoteDuration(note);
            if (noteDuration > 0 && _activeKeysBuffer.Contains(note.Key) &&
                displayTime >= note.TimeMs && displayTime < note.TimeMs + noteDuration)
            {
                _holdingNotesBuffer.Add(note);
            }
        }

        double judgeY = MusicPlayfieldGeometry.GetJudgementY(height, layout);

        // 3. Hold beams & chord sync ribbons.
        MusicPlayfieldDrawing.DrawNotes(dc, visibleNotes, displayTime, fallMs, width, height,
            layout, effects, snapshot.ActiveKeys, skin, drawSprites: false);

        // 4. Judgement points.
        PlayfieldTrackRenderer.DrawJudgePoints(dc, width, height, layout, skin);

        // 5. Hold particles / glow beneath pinned hold head sprites.
        if (effects.HoldGlow && effects.Intensity > 0.001 && _holdingNotesBuffer.Count > 0)
        {
            for (int i = 0; i < _holdingNotesBuffer.Count; i++)
            {
                var note = _holdingNotesBuffer[i];
                HoldEffectRenderer.DrawHoldingEffectDirect(
                    dc,
                    MusicPlayfieldGeometry.GetLaneX(note.Key, width, layout),
                    judgeY,
                    displayTime - note.TimeMs,
                    width,
                    layout,
                    skin,
                    effects.Intensity,
                    MusicPlayfieldGeometry.GetLaneIndex(note.Key));
            }
        }

        // 6. Note sprites.
        MusicPlayfieldDrawing.DrawNotes(dc, visibleNotes, displayTime, fallMs, width, height,
            layout, effects, snapshot.ActiveKeys, skin, drawBeams: false, drawSync: false);

        // 7. Hit bursts (Tap onset, Hold onset, and Hold-end completion).
        if (effects.HitBursts && effects.Intensity > 0.001)
        {
            if (skin.Reference is { } reference)
            {
                double size = reference.Definition.Hit.DisplaySize * width / 1920.0 * layout.Scale * skin.HitEffectScale;
                double opacity = Math.Clamp(effects.Intensity, 0.0, 1.0);
                foreach (var hit in _effectTimeline.Hits)
                {
                    int frame = reference.Definition.Hit.FrameAt(displayTime - hit.StartMs);
                    if (frame < 0) continue;

                    double x = MusicPlayfieldGeometry.GetLaneX(hit.Key, width, layout);
                    var rect = new Rect(x - size / 2.0, judgeY - size / 2.0, size, size);

                    var normalBmp = ReferenceFrameStore.GetBitmap(reference.Definition.Hit.Url, frame);
                    if (normalBmp != null)
                    {
                        dc.PushOpacity(opacity);
                        dc.DrawImage(normalBmp, rect);
                        dc.Pop();
                    }

                    if (reference.Definition.Hit.AdditiveUrl is { } lightUrl)
                    {
                        var lightBmp = ReferenceFrameStore.GetBitmap(lightUrl, frame);
                        if (lightBmp != null)
                        {
                            dc.PushOpacity(opacity * 0.85);
                            dc.DrawImage(lightBmp, rect);
                            dc.Pop();
                        }
                    }
                }
            }
            else
            {
                foreach (var hit in _effectTimeline.Hits)
                {
                    HitBurstEffectRenderer.DrawHitBurst(
                        dc,
                        MusicPlayfieldGeometry.GetLaneX(hit.Key, width, layout),
                        judgeY,
                        displayTime - hit.StartMs,
                        width,
                        layout,
                        skin,
                        effects.Intensity);
                }
            }
        }

        // 8. Keycap labels and active lane halos.
        PlayfieldTrackRenderer.DrawLabels(dc, width, height, layout, effects, dpi, skin,
            _activeKeysBuffer, snapshot.ActiveManualKeys);
    }

    private static Brush CreateFrozenBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }
}
