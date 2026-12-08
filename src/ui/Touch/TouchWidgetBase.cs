using Godot;

namespace BusDriver.UI.Touch;

/// <summary>
/// Base class for the mobile driving controls (docs/mobile-input-design.md §4.1).
///
/// <para>Each widget captures exactly one finger by <see cref="InputEventScreenTouch.Index"/> and
/// consumes its press/drag/release events with <see cref="Control.AcceptEvent"/>. This deliberately
/// avoids <c>Button</c>/<c>TouchScreenButton</c>: the emulated single mouse pointer cannot represent
/// "left thumb steering + right thumb throttle + third finger indicator", and a Node2D
/// <c>TouchScreenButton</c> cannot participate in the Control input chain or the safe-area layout.
/// Unclaimed fingers fall through to <c>VehicleMultiViewCamera._UnhandledInput</c> for look/zoom.</para>
///
/// <para>Widgets are vector-drawn (<c>_Draw</c>) so opacity/scale come from the <c>g_touch_*</c>
/// cvars and the visuals stay crisp at any DPI. A hidden widget, console lock, pause or vehicle swap
/// must call <see cref="CancelTouch"/> so a lost release event can never leave a control held.</para>
/// </summary>
public abstract partial class TouchWidgetBase : Control {
    /// <summary>Finger index owned by this widget, or -1.</summary>
    protected int CapturedFinger { get; private set; } = -1;

    /// <summary>True while a finger is down on this widget.</summary>
    public bool IsCaptured => CapturedFinger >= 0;

    /// <summary>When false the widget ignores new touches (still renders).</summary>
    public bool TouchEnabled { get; set; } = true;

    /// <summary>Design opacity applied by the overlay.</summary>
    public float WidgetOpacity { get; set; } = 0.7f;

    /// <summary>Design size multiplier applied by the overlay.</summary>
    public float WidgetScale { get; set; } = 1f;

    protected TouchWidgetBase() {
        MouseFilter = MouseFilterEnum.Stop;
        FocusMode = FocusModeEnum.None;
        MouseDefaultCursorShape = CursorShape.PointingHand;
    }

    public override void _GuiInput(InputEvent @event) {
        if (!TouchEnabled || !IsVisibleInTree()) {
            if (@event is InputEventScreenTouch or InputEventScreenDrag) {
                CancelTouch();
            }
            return;
        }

        switch (@event) {
            case InputEventScreenTouch touch:
                HandleTouch(touch.Index, touch.Pressed, touch.Position);
                break;
            case InputEventScreenDrag drag:
                HandleDrag(drag.Index, drag.Position, drag.Relative);
                break;
            // Desktop debugging (g_touch_mode=on without emulate_touch_from_mouse): the left mouse
            // button acts as finger 0. With emulation enabled the synthetic touch events above are used.
            case InputEventMouseButton mouse when !Input.IsEmulatingTouchFromMouse():
                if (mouse.ButtonIndex == MouseButton.Left) {
                    HandleTouch(0, mouse.Pressed, mouse.Position);
                }
                break;
            case InputEventMouseMotion motion when !Input.IsEmulatingTouchFromMouse() && CapturedFinger == 0:
                HandleDrag(0, motion.Position, motion.Relative);
                break;
        }
    }

    void HandleTouch(int index, bool pressed, Vector2 position) {
        if (pressed) {
            if (CapturedFinger >= 0) {
                return;
            }
            CapturedFinger = index;
            AcceptEvent();
            OnTouchPressed(position);
            QueueRedraw();
            return;
        }

        if (index != CapturedFinger) {
            return;
        }
        CapturedFinger = -1;
        AcceptEvent();
        OnTouchReleased(position);
        QueueRedraw();
    }

    void HandleDrag(int index, Vector2 position, Vector2 relative) {
        if (index != CapturedFinger) {
            return;
        }
        AcceptEvent();
        OnTouchMoved(position, relative);
        QueueRedraw();
    }

    /// <summary>Force-releases the captured finger and clears the widget's held state.</summary>
    public void CancelTouch() {
        bool wasCaptured = CapturedFinger >= 0;
        CapturedFinger = -1;
        OnTouchCancelled();
        if (wasCaptured) {
            QueueRedraw();
        }
    }

    /// <summary>
    /// Test/preview hook: drives the widget's touch state machine without a real GUI event (used by
    /// the headless touch-controls self-test scene).
    /// </summary>
    public void SimulateTouch(bool pressed, Vector2 localPosition, Vector2 relative = default, int index = 7) {
        if (pressed) {
            if (CapturedFinger < 0) {
                CapturedFinger = index;
                OnTouchPressed(localPosition);
            }
        } else if (CapturedFinger == index) {
            CapturedFinger = -1;
            OnTouchReleased(localPosition);
        }
        if (pressed && CapturedFinger == index) {
            OnTouchMoved(localPosition, relative);
        }
        QueueRedraw();
    }

    public override void _Notification(int what) {
        if (what == NotificationVisibilityChanged && !Visible) {
            CancelTouch();
        } else if (what == NotificationExitTree) {
            CancelTouch();
        } else if (what == 1002) {
            // MainLoop WM window focus out (notification constant differs between Godot versions).
            CancelTouch();
        }
    }

    /// <summary>Local-space press.</summary>
    protected virtual void OnTouchPressed(Vector2 position) { }

    /// <summary>Local-space drag (position + relative motion in parent/screen pixels).</summary>
    protected virtual void OnTouchMoved(Vector2 position, Vector2 relative) { }

    /// <summary>Local-space release.</summary>
    protected virtual void OnTouchReleased(Vector2 position) { }

    /// <summary>Finger lost (hide, tree exit, focus out) — clear held state here.</summary>
    protected virtual void OnTouchCancelled() { }

    // ---------------------------------------------------------------- drawing helpers

    /// <summary>Draws an antialiased rounded rectangle panel.</summary>
    protected void DrawRoundRect(Rect2 rect, Color fill, Color border, float radius, float borderWidth) {
        var style = new StyleBoxFlat {
            BgColor = fill,
            BorderColor = border,
            DrawCenter = true,
        };
        style.SetCornerRadiusAll((int)Mathf.Max(1f, radius));
        style.SetBorderWidthAll((int)Mathf.Max(0f, borderWidth));
        DrawStyleBox(style, rect);
    }

    /// <summary>Draws a centered label using the project's default theme font.</summary>
    protected void DrawCenteredText(string text, Rect2 rect, int size, Color color) {
        if (string.IsNullOrEmpty(text)) {
            return;
        }
        Font font = GetThemeDefaultFont() ?? ThemeDB.FallbackFont;
        Vector2 measured = font.GetStringSize(text, HorizontalAlignment.Left, -1f, size);
        var position = new Vector2(
            rect.Position.X + (rect.Size.X - measured.X) * 0.5f,
            rect.Position.Y + (rect.Size.Y + measured.Y * 0.72f) * 0.5f);
        DrawString(font, position, text, HorizontalAlignment.Left, -1f, size, color);
    }

    /// <summary>Draws a label aligned to the left of a rect (vertically centred).</summary>
    protected void DrawLeftText(string text, Rect2 rect, int size, Color color, float leftPad = 0f) {
        if (string.IsNullOrEmpty(text)) {
            return;
        }
        Font font = GetThemeDefaultFont() ?? ThemeDB.FallbackFont;
        Vector2 measured = font.GetStringSize(text, HorizontalAlignment.Left, -1f, size);
        var position = new Vector2(
            rect.Position.X + leftPad,
            rect.Position.Y + (rect.Size.Y + measured.Y * 0.72f) * 0.5f);
        DrawString(font, position, text, HorizontalAlignment.Left, -1f, size, color);
    }

    /// <summary>Text size scaled for the overlay's design scale (with a readable floor).</summary>
    protected int TextSize(float designSize) => Mathf.Max(9, Mathf.RoundToInt(designSize * Mathf.Max(WidgetScale, 0.5f)));
}
