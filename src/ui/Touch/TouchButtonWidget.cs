using System;
using Godot;

namespace BusDriver.UI.Touch;

/// <summary>
/// Reusable multi-touch button cell used by the top toolbar, the parking/door/indicator buttons and
/// the vehicle-function drawer. Draws a rounded panel with a main label and an optional state line;
/// press/hold callbacks fire immediately from the touch event (no focus round-trip).
/// </summary>
public partial class TouchButtonWidget : TouchWidgetBase {
    string _text = string.Empty;
    string _stateText = string.Empty;
    bool _highlighted;
    bool _danger;
    bool _held;

    /// <summary>Fired once per press.</summary>
    public Action? Pressed;

    /// <summary>Fired on press (true) and release/cancel (false); used by the horn.</summary>
    public Action<bool>? HeldChanged;

    /// <summary>Main label.</summary>
    public string Text {
        get => _text;
        set {
            if (_text == value) {
                return;
            }
            _text = value ?? string.Empty;
            QueueRedraw();
        }
    }

    /// <summary>Small state line under the main label (gear, level, mode...).</summary>
    public string StateText {
        get => _stateText;
        set {
            if (_stateText == value) {
                return;
            }
            _stateText = value ?? string.Empty;
            QueueRedraw();
        }
    }

    /// <summary>Primary accent fill (active gear, docking hint, warning).</summary>
    public bool Highlighted {
        get => _highlighted;
        set {
            if (_highlighted == value) {
                return;
            }
            _highlighted = value;
            QueueRedraw();
        }
    }

    /// <summary>Use the danger palette (parking brake / door interlock warning).</summary>
    public bool Danger {
        get => _danger;
        set {
            if (_danger == value) {
                return;
            }
            _danger = value;
            QueueRedraw();
        }
    }

    /// <summary>True while a finger holds the button.</summary>
    public bool Held => _held;

    protected override void OnTouchPressed(Vector2 position) {
        _held = true;
        TouchFeedback.Pulse();
        HeldChanged?.Invoke(true);
        Pressed?.Invoke();
        QueueRedraw();
    }

    protected override void OnTouchReleased(Vector2 position) {
        ReleaseHold();
    }

    protected override void OnTouchCancelled() {
        ReleaseHold();
    }

    void ReleaseHold() {
        if (!_held) {
            return;
        }
        _held = false;
        HeldChanged?.Invoke(false);
        QueueRedraw();
    }

    public override void _Draw() {
        float alpha = Mathf.Clamp(WidgetOpacity, 0.25f, 1f);
        Rect2 rect = new(Vector2.Zero, Size);
        float radius = Mathf.Max(4f, Size.Y * 0.18f);
        Color fill = _highlighted
            ? UiPalette.WithAlpha(UiPalette.Accent, 0.88f * alpha)
            : _danger
                ? UiPalette.WithAlpha(UiPalette.Danger, 0.30f * alpha)
                : UiPalette.WithAlpha(UiPalette.SurfacePanel, 0.78f * alpha);
        if (_held) {
            fill = fill.Lightened(0.18f);
        }
        Color border = _highlighted
            ? UiPalette.WithAlpha(UiPalette.AccentStrong, 0.95f * alpha)
            : UiPalette.WithAlpha(UiPalette.BorderStrong, 0.75f * alpha);
        DrawRoundRect(rect, fill, border, radius, Mathf.Max(1f, Size.Y * 0.02f));

        int mainSize = Mathf.Max(10, Mathf.RoundToInt(Size.Y * (_stateText.Length > 0 ? 0.30f : 0.38f)));
        Color textColor = _highlighted
            ? new Color(0.06f, 0.08f, 0.1f, alpha)
            : UiPalette.WithAlpha(UiPalette.TextPrimary, alpha);
        if (_stateText.Length > 0) {
            Rect2 mainRect = new(rect.Position, new Vector2(rect.Size.X, rect.Size.Y * 0.58f));
            DrawCenteredText(_text, mainRect, mainSize, textColor);
            Rect2 stateRect = new(new Vector2(0f, rect.Size.Y * 0.54f), new Vector2(rect.Size.X, rect.Size.Y * 0.46f));
            Color stateColor = _highlighted
                ? new Color(0.06f, 0.08f, 0.1f, 0.8f * alpha)
                : UiPalette.WithAlpha(UiPalette.TextSecondary, alpha);
            DrawCenteredText(_stateText, stateRect, Mathf.Max(9, Mathf.RoundToInt(Size.Y * 0.22f)), stateColor);
        } else {
            DrawCenteredText(_text, rect, mainSize, textColor);
        }
    }
}
