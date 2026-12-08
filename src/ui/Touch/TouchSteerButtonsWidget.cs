using System;
using Godot;

namespace BusDriver.UI.Touch;

/// <summary>
/// Left/right steering buttons with pass-by switching (docs/mobile-input-design.md §6.2.1).
///
/// <para>Both buttons live inside one widget so the same finger can slide from left to right without
/// lifting: the held side is recomputed from the finger's local x on every drag, producing a smooth
/// counter-steer. Releasing or losing the finger clears both sides (never a stuck turn). The output
/// is the keyboard-style <c>SteerLeft</c>/<c>SteerRight</c> pair, so the ETS steering model
/// (low-speed lock, high-speed cap, auto-centre) stays authoritative.</para>
/// </summary>
public partial class TouchSteerButtonsWidget : TouchWidgetBase {
    bool _leftHeld;
    bool _rightHeld;

    /// <summary>Raised whenever the held side changes (left, right).</summary>
    public Action<bool, bool>? SteerChanged;

    /// <summary>True while the left arrow is held (tests).</summary>
    public bool LeftHeld => _leftHeld;

    /// <summary>True while the right arrow is held (tests).</summary>
    public bool RightHeld => _rightHeld;

    protected override void OnTouchPressed(Vector2 position) {
        SetSide(position.X < Size.X * 0.5f);
        TouchFeedback.Pulse(8, 0.25f);
    }

    protected override void OnTouchMoved(Vector2 position, Vector2 relative) {
        SetSide(position.X < Size.X * 0.5f);
    }

    protected override void OnTouchReleased(Vector2 position) {
        Clear();
    }

    protected override void OnTouchCancelled() {
        Clear();
    }

    void SetSide(bool left) {
        bool right = !left;
        if (_leftHeld == left && _rightHeld == right) {
            return;
        }
        _leftHeld = left;
        _rightHeld = right;
        SteerChanged?.Invoke(_leftHeld, _rightHeld);
        QueueRedraw();
    }

    void Clear() {
        if (!_leftHeld && !_rightHeld) {
            return;
        }
        _leftHeld = false;
        _rightHeld = false;
        SteerChanged?.Invoke(false, false);
        QueueRedraw();
    }

    public override void _Draw() {
        float alpha = Mathf.Clamp(WidgetOpacity, 0.25f, 1f);
        float gap = Mathf.Max(3f, Size.X * 0.025f);
        float width = (Size.X - gap) * 0.5f;
        Rect2 left = new(0f, 0f, width, Size.Y);
        Rect2 right = new(width + gap, 0f, width, Size.Y);
        float radius = Mathf.Max(6f, Size.Y * 0.22f);
        DrawArrow(left, true, _leftHeld, alpha, radius);
        DrawArrow(right, false, _rightHeld, alpha, radius);
    }

    void DrawArrow(Rect2 rect, bool left, bool held, float alpha, float radius) {
        Color fill = held
            ? UiPalette.WithAlpha(UiPalette.Accent, 0.9f * alpha)
            : UiPalette.WithAlpha(UiPalette.SurfacePanel, 0.72f * alpha);
        Color border = held
            ? UiPalette.WithAlpha(UiPalette.AccentStrong, 0.95f * alpha)
            : UiPalette.WithAlpha(UiPalette.BorderStrong, 0.7f * alpha);
        DrawRoundRect(rect, fill, border, radius, Mathf.Max(1f, rect.Size.Y * 0.015f));

        float centerX = rect.Position.X + rect.Size.X * 0.5f;
        float centerY = rect.Position.Y + rect.Size.Y * 0.5f;
        float r = Mathf.Min(rect.Size.X, rect.Size.Y) * 0.22f;
        float sign = left ? -1f : 1f;
        Color glyph = held ? new Color(0.06f, 0.08f, 0.1f, alpha) : UiPalette.WithAlpha(UiPalette.TextPrimary, alpha);
        var tip = new Vector2(centerX + sign * r, centerY);
        var top = new Vector2(centerX - sign * r * 0.55f, centerY - r);
        var bottom = new Vector2(centerX - sign * r * 0.55f, centerY + r);
        DrawColoredPolygon(new[] { tip, top, bottom }, glyph);
        if (held) {
            DrawColoredPolygon(new[] {
                new Vector2(tip.X - sign * r * 0.35f, centerY),
                new Vector2(top.X - sign * r * 0.35f, top.Y + r * 0.25f),
                new Vector2(bottom.X - sign * r * 0.35f, bottom.Y - r * 0.25f),
            }, UiPalette.WithAlpha(UiPalette.AccentStrong, 0.55f));
        }
    }
}
