using System;
using BusDriver.Core.Vehicle.Input;
using BusDriver.Vehicle;
using Godot;

namespace BusDriver.UI.Touch;

/// <summary>
/// One pedal column (throttle or brake) for the right thumb. In slider mode the vertical finger
/// position is the requested travel; in button mode the whole cell is a hold-to-ramp button. The
/// current travel is fed back every frame by the overlay so the fill bar always matches the physics.
/// </summary>
public partial class TouchPedalWidget : TouchWidgetBase {
    readonly TouchPedalAxis _axis;
    string _label = string.Empty;
    bool _sliderMode;
    bool _held;
    float _raw;
    float _value;

    /// <summary>Creates a pedal for one axis.</summary>
    public TouchPedalWidget(TouchPedalAxis axis) {
        _axis = axis;
    }

    /// <summary>Callback: axis, raw slider position (0..1), held.</summary>
    public Action<TouchPedalAxis, float, bool>? PedalChanged;

    /// <summary>Throttle or brake.</summary>
    public TouchPedalAxis Axis => _axis;

    /// <summary>True for slider input, false for the progressive hold button.</summary>
    public bool SliderMode {
        get => _sliderMode;
        set {
            if (_sliderMode == value) {
                return;
            }
            _sliderMode = value;
            if (!_sliderMode) {
                _raw = 0f;
            }
            QueueRedraw();
        }
    }

    /// <summary>Pedal label drawn inside the cell.</summary>
    public string Label {
        get => _label;
        set {
            _label = value ?? string.Empty;
            QueueRedraw();
        }
    }

    /// <summary>Current travel shown by the fill bar (0 = rest, 1 = full).</summary>
    public float Value {
        get => _value;
        set {
            float clamped = Mathf.Clamp(value, 0f, 1f);
            if (Mathf.Abs(clamped - _value) < 0.002f) {
                return;
            }
            _value = clamped;
            QueueRedraw();
        }
    }

    /// <summary>True while held (tests).</summary>
    public bool Held => _held;

    protected override void OnTouchPressed(Vector2 position) {
        _held = true;
        _raw = _sliderMode ? Normalized(position) : 0f;
        PedalChanged?.Invoke(_axis, _raw, true);
        TouchFeedback.Pulse(8, 0.25f);
        QueueRedraw();
    }

    protected override void OnTouchMoved(Vector2 position, Vector2 relative) {
        if (!_held || !_sliderMode) {
            return;
        }
        _raw = Normalized(position);
        PedalChanged?.Invoke(_axis, _raw, true);
    }

    protected override void OnTouchReleased(Vector2 position) {
        Release();
    }

    protected override void OnTouchCancelled() {
        Release();
    }

    void Release() {
        if (!_held) {
            return;
        }
        _held = false;
        _raw = 0f;
        PedalChanged?.Invoke(_axis, 0f, false);
        QueueRedraw();
    }

    float Normalized(Vector2 position) {
        // The label strip at the bottom is not part of the travel track.
        float labelHeight = Mathf.Max(14f, Size.Y * 0.16f);
        float top = 0f;
        float bottom = Mathf.Max(Size.Y - labelHeight, 1f);
        return TouchPedalSliderMath.PositionFromScreen(position.Y, top, bottom);
    }

    public override void _Draw() {
        float alpha = Mathf.Clamp(WidgetOpacity, 0.25f, 1f);
        Rect2 rect = new(Vector2.Zero, Size);
        float radius = Mathf.Max(5f, Size.X * 0.16f);
        float labelHeight = Mathf.Max(14f, Size.Y * 0.16f);
        Rect2 track = new(0f, 0f, Size.X, Size.Y - labelHeight);

        Color fill = _held
            ? UiPalette.WithAlpha(UiPalette.SurfaceInset, 0.92f * alpha)
            : UiPalette.WithAlpha(UiPalette.SurfacePanel, 0.76f * alpha);
        Color border = _held
            ? UiPalette.WithAlpha(UiPalette.AccentStrong, 0.95f * alpha)
            : UiPalette.WithAlpha(UiPalette.BorderStrong, 0.7f * alpha);
        DrawRoundRect(rect, fill, border, radius, Mathf.Max(1f, Size.X * 0.015f));

        DrawRoundRect(track, UiPalette.WithAlpha(UiPalette.Track, 0.55f * alpha),
            new Color(0f, 0f, 0f, 0f), radius * 0.6f, 0f);

        float travel = Mathf.Clamp(_value, 0f, 1f);
        if (travel > 0.002f) {
            float height = Mathf.Max(2f, track.Size.Y * travel);
            Rect2 fillRect = new(2f, track.Size.Y - height, Mathf.Max(1f, track.Size.X - 4f), height);
            Color bar = _axis == TouchPedalAxis.Brake
                ? UiPalette.WithAlpha(UiPalette.Danger, 0.82f * alpha)
                : UiPalette.WithAlpha(UiPalette.Accent, 0.82f * alpha);
            DrawRoundRect(fillRect, bar, new Color(0f, 0f, 0f, 0f), radius * 0.45f, 0f);
        }

        // Slider mode uses a position track; button mode is a hold-to-ramp pedal like W/S.
        if (_sliderMode) {
            for (int i = 1; i < 4; i++) {
                float y = track.Size.Y * (i / 4f);
                DrawLine(new Vector2(Size.X * 0.14f, y), new Vector2(Size.X * 0.86f, y),
                    UiPalette.WithAlpha(UiPalette.BorderDivider, 0.7f * alpha), Mathf.Max(1f, Size.X * 0.01f));
            }
        } else {
            float centerY = track.Size.Y * 0.45f;
            float halfWidth = Size.X * 0.16f;
            var tip = new Vector2(Size.X * 0.5f, centerY - Size.X * 0.12f);
            var left = new Vector2(Size.X * 0.5f - halfWidth, centerY + Size.X * 0.02f);
            var right = new Vector2(Size.X * 0.5f + halfWidth, centerY + Size.X * 0.02f);
            DrawColoredPolygon(new[] { tip, left, right },
                UiPalette.WithAlpha(_held ? UiPalette.AccentStrong : UiPalette.TextMuted, 0.8f * alpha));
            DrawCenteredText("HOLD", new Rect2(0f, centerY + Size.X * 0.08f, Size.X, labelHeight),
                Mathf.Max(9, Mathf.RoundToInt(labelHeight * 0.5f)),
                UiPalette.WithAlpha(UiPalette.TextSecondary, alpha));
        }

        Rect2 labelRect = new(0f, Size.Y - labelHeight, Size.X, labelHeight);
        Color labelColor = _axis == TouchPedalAxis.Brake
            ? UiPalette.WithAlpha(UiPalette.Danger.Lightened(0.25f), alpha)
            : UiPalette.WithAlpha(UiPalette.Accent, alpha);
        DrawCenteredText(_label, labelRect, Mathf.Max(10, Mathf.RoundToInt(labelHeight * 0.66f)), labelColor);
        if (_sliderMode && _held) {
            string percent = $"{Mathf.RoundToInt(_value * 100f)}%";
            DrawCenteredText(percent, new Rect2(0f, 2f, Size.X, labelHeight),
                Mathf.Max(9, Mathf.RoundToInt(labelHeight * 0.52f)), UiPalette.WithAlpha(UiPalette.TextPrimary, alpha));
        }
    }
}
