using System;
using Godot;

namespace BusDriver.UI.Touch;

/// <summary>Gear cells drawn by <see cref="TouchGearStripWidget"/>.</summary>
public enum TouchGearButton {
    Drive = 0,
    Neutral = 1,
    Reverse = 2,
    ShiftUp = 3,
    ShiftDown = 4,
}

/// <summary>
/// Vertical gear strip to the left of the pedals (docs/mobile-input-design.md §6.2.3). Automatic /
/// electric / hybrid vehicles get D-N-R; a manual transmission switches the strip to G+ / G- with the
/// current mechanical gear shown in the middle cell. Pressing a cell raises exactly one edge.
/// </summary>
public partial class TouchGearStripWidget : TouchWidgetBase {
    TouchGearButton? _highlighted;
    string _centerLabel = "N";
    bool _manual;

    /// <summary>Raised on press with the selected cell.</summary>
    public Action<TouchGearButton>? GearPressed;

    /// <summary>True for a manual gearbox (G+ / G- cells).</summary>
    public bool ManualMode {
        get => _manual;
        set {
            if (_manual == value) {
                return;
            }
            _manual = value;
            QueueRedraw();
        }
    }

    /// <summary>Cell highlighted as the current gear.</summary>
    public TouchGearButton? Highlighted {
        get => _highlighted;
        set {
            if (_highlighted == value) {
                return;
            }
            _highlighted = value;
            QueueRedraw();
        }
    }

    /// <summary>Middle label for manual mode (current gear / "N").</summary>
    public string CenterLabel {
        get => _centerLabel;
        set {
            string text = string.IsNullOrEmpty(value) ? "N" : value;
            if (_centerLabel == text) {
                return;
            }
            _centerLabel = text;
            QueueRedraw();
        }
    }

    protected override void OnTouchPressed(Vector2 position) {
        int cell = Mathf.Clamp((int)(position.Y / Mathf.Max(Size.Y, 1f) * 3f), 0, 2);
        TouchGearButton button = cell switch {
            0 => _manual ? TouchGearButton.ShiftUp : TouchGearButton.Drive,
            1 => TouchGearButton.Neutral,
            _ => _manual ? TouchGearButton.ShiftDown : TouchGearButton.Reverse,
        };
        TouchFeedback.Pulse();
        GearPressed?.Invoke(button);
    }

    protected override void OnTouchReleased(Vector2 position) { }

    protected override void OnTouchCancelled() { }

    public override void _Draw() {
        float alpha = Mathf.Clamp(WidgetOpacity, 0.25f, 1f);
        float gap = Mathf.Max(2f, Size.Y * 0.03f);
        float height = (Size.Y - gap * 2f) / 3f;
        string[] labels = _manual
            ? new[] { "G+", _centerLabel, "G-" }
            : new[] { "D", _centerLabel, "R" };
        TouchGearButton[] cells = _manual
            ? new[] { TouchGearButton.ShiftUp, TouchGearButton.Neutral, TouchGearButton.ShiftDown }
            : new[] { TouchGearButton.Drive, TouchGearButton.Neutral, TouchGearButton.Reverse };

        float radius = Mathf.Max(4f, Size.X * 0.18f);
        for (int i = 0; i < 3; i++) {
            var rect = new Rect2(0f, i * (height + gap), Size.X, height);
            bool active = _highlighted == cells[i];
            Color fill = active
                ? UiPalette.WithAlpha(UiPalette.Accent, 0.9f * alpha)
                : UiPalette.WithAlpha(UiPalette.SurfacePanel, 0.74f * alpha);
            Color border = active
                ? UiPalette.WithAlpha(UiPalette.AccentStrong, 0.95f * alpha)
                : UiPalette.WithAlpha(UiPalette.BorderStrong, 0.7f * alpha);
            DrawRoundRect(rect, fill, border, radius, Mathf.Max(1f, Size.X * 0.02f));
            Color text = active
                ? new Color(0.06f, 0.08f, 0.1f, alpha)
                : UiPalette.WithAlpha(UiPalette.TextPrimary, alpha);
            DrawCenteredText(labels[i], rect, Mathf.Max(11, Mathf.RoundToInt(height * 0.44f)), text);
        }
    }
}
