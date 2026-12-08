using System;
using System.Collections.Generic;
using Godot;

namespace BusDriver.UI.Touch;

/// <summary>Vehicle-function buttons inside the touch action drawer.</summary>
public enum TouchAction {
    Lights = 0,
    Hazard = 1,
    Wipers = 2,
    RetarderDown = 3,
    RetarderUp = 4,
    EngineBrake = 5,
    Horn = 6,
    EngineStart = 7,
}

/// <summary>
/// Collapsible vehicle-function drawer (docs/mobile-input-design.md §6.2.5): lights, hazard, wipers,
/// retarder ±, engine brake, horn and engine start. It does not pause the physics; tapping the scrim
/// outside the panel (or the toolbar button again) closes it. Each cell is an independent
/// <see cref="TouchButtonWidget"/>, so several fingers can operate drawer functions while the other
/// thumb keeps driving.
/// </summary>
public partial class TouchActionDrawerWidget : TouchWidgetBase {
    static readonly (TouchAction Action, string Key, string Fallback)[] Cells = {
        (TouchAction.Lights, "ui_touch_lights", "LIGHTS"),
        (TouchAction.Hazard, "ui_touch_hazard", "HAZARD"),
        (TouchAction.Wipers, "ui_touch_wipers", "WIPERS"),
        (TouchAction.RetarderDown, "ui_touch_retarder_down", "RET -"),
        (TouchAction.RetarderUp, "ui_touch_retarder_up", "RET +"),
        (TouchAction.EngineBrake, "ui_touch_engine_brake", "ENG BRAKE"),
        (TouchAction.Horn, "ui_touch_horn", "HORN"),
        (TouchAction.EngineStart, "ui_touch_engine_start", "START"),
    };

    readonly Dictionary<TouchAction, TouchButtonWidget> _buttons = new();

    /// <summary>Raised with the action and held state (held is only true for the horn).</summary>
    public Action<TouchAction, bool>? ActionTriggered;

    /// <summary>Raised when the drawer closes (toolbar button state reset).</summary>
    public Action? Closed;

    /// <summary>Panel rectangle in this widget's local space.</summary>
    public Rect2 PanelRect { get; private set; }

    /// <summary>True while the drawer is open.</summary>
    public bool Open { get; private set; }

    /// <summary>Update a cell's state line (lights mode, retarder level, wiper mode...).</summary>
    public void SetState(TouchAction action, string state, bool highlighted) {
        if (!_buttons.TryGetValue(action, out TouchButtonWidget? button)) {
            return;
        }
        button.StateText = state ?? string.Empty;
        button.Highlighted = highlighted;
    }

    /// <summary>Propagates the g_touch_opacity value to the drawer's child cells.</summary>
    public void SetOpacity(float opacity) {
        WidgetOpacity = opacity;
        foreach (TouchButtonWidget button in _buttons.Values) {
            button.WidgetOpacity = opacity;
        }
        QueueRedraw();
    }

    /// <summary>Opens or closes the drawer.</summary>
    public void SetOpen(bool open) {
        if (Open == open) {
            return;
        }
        Open = open;
        Visible = open;
        if (!open) {
            foreach (TouchButtonWidget button in _buttons.Values) {
                button.CancelTouch();
            }
            Closed?.Invoke();
        }
        QueueRedraw();
    }

    public override void _Ready() {
        Visible = false;
        BuildCells();
    }

    /// <summary>Recomputes the panel rectangle for the current viewport/safe area.</summary>
    public void Layout(Rect2 panelRect) {
        PanelRect = panelRect;
        BuildCells();
        LayoutCells();
        QueueRedraw();
    }

    void BuildCells() {
        if (_buttons.Count > 0) {
            return;
        }
        foreach ((TouchAction action, string key, string fallback) in Cells) {
            var button = new TouchButtonWidget {
                Name = "TouchAction" + action,
                Text = UiL10n.Tr(key, fallback),
                WidgetOpacity = WidgetOpacity,
            };
            TouchAction captured = action;
            if (action == TouchAction.Horn) {
                button.HeldChanged += held => ActionTriggered?.Invoke(captured, held);
            } else {
                button.Pressed += () => {
                    TouchFeedback.Pulse();
                    ActionTriggered?.Invoke(captured, false);
                };
            }
            AddChild(button);
            _buttons[action] = button;
        }
    }

    void LayoutCells() {
        if (_buttons.Count == 0 || PanelRect.Size.X <= 1f) {
            return;
        }
        const int columns = 3;
        float pad = Mathf.Max(4f, PanelRect.Size.X * 0.025f);
        float gap = Mathf.Max(3f, PanelRect.Size.X * 0.02f);
        int rows = (Cells.Length + columns - 1) / columns;
        float cellWidth = (PanelRect.Size.X - pad * 2f - gap * (columns - 1)) / columns;
        float cellHeight = (PanelRect.Size.Y - pad * 2f - gap * (rows - 1)) / rows;
        for (int i = 0; i < Cells.Length; i++) {
            TouchButtonWidget button = _buttons[Cells[i].Action];
            int column = i % columns;
            int row = i / columns;
            button.Position = PanelRect.Position + new Vector2(
                pad + column * (cellWidth + gap),
                pad + row * (cellHeight + gap));
            button.Size = new Vector2(cellWidth, cellHeight);
        }
    }

    public override void _Draw() {
        float alpha = Mathf.Clamp(WidgetOpacity, 0.25f, 1f);
        DrawRect(new Rect2(Vector2.Zero, Size), new Color(0f, 0f, 0f, 0.18f * alpha));
        if (PanelRect.Size.X <= 1f) {
            return;
        }
        DrawRoundRect(PanelRect, UiPalette.WithAlpha(UiPalette.SurfacePanel, 0.94f * alpha),
            UiPalette.WithAlpha(UiPalette.Accent, 0.55f * alpha),
            Mathf.Max(6f, PanelRect.Size.X * 0.02f), Mathf.Max(1f, PanelRect.Size.X * 0.004f));
        DrawLeftText(UiL10n.Tr("ui_touch_functions", "VEHICLE FUNCTIONS"),
            new Rect2(PanelRect.Position.X + PanelRect.Size.X * 0.03f, PanelRect.Position.Y + 2f,
                PanelRect.Size.X * 0.9f, 16f),
            12, UiPalette.WithAlpha(UiPalette.Accent, alpha), 0f);
    }

    protected override void OnTouchPressed(Vector2 position) {
        if (!Open) {
            return;
        }
        if (!PanelRect.HasPoint(position)) {
            SetOpen(false);
        }
    }
}
