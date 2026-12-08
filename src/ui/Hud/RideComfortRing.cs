using System;
using System.Globalization;
using BusDriver.Core.Game;
using Godot;

namespace BusDriver.UI.Hud;

/// <summary>
/// Modern-HUD passenger-comfort ring: a compact, card-less joystick-style circle whose centre dot
/// follows the bus body's filtered acceleration vector (forward = up, vehicle right = right,
/// braking = down). The outer arc is the 0..100 passenger-satisfaction index; the inner red circle
/// is the original intensive-braking threshold (0.35 g), so a hard stop visibly pushes the dot
/// onto/through it. The widget paints a translucent ring face only, with no background panel, so the
/// game view stays visible behind it.
///
/// <para>All values come from <see cref="GameHudSnapshot"/> (<see cref="RideComfortSampler"/> owns
/// the filtering and satisfaction math). The widget draws only language-neutral symbols/numbers, so
/// it needs no new i18n keys.</para>
/// </summary>
public partial class RideComfortRing : Control {
    public const int DesignWidth = 150;
    public const int DesignHeight = 152;

    /// <summary>g value mapped to the outer ring radius.</summary>
    public const float FullScaleG = 1f;

    const float CenterX = 75f;
    const float CenterY = 62f;
    /// <summary>Ring radius in design pixels (test/diagnostic seam).</summary>
    public const float RingRadius = 43f;
    const float DotRadius = 4.5f;
    const float MaxDotRadius = RingRadius - 5f;
    const float SatisfactionArcRadius = RingRadius + 7f;

    /// <summary>Filtered longitudinal acceleration in g (positive = forward).</summary>
    public float LongitudinalG { get; private set; }
    /// <summary>Filtered lateral acceleration in g (positive = vehicle right).</summary>
    public float LateralG { get; private set; }
    /// <summary>Filtered longitudinal jerk in m/s³.</summary>
    public float JerkMs3 { get; private set; }
    /// <summary>Passenger satisfaction 0..100.</summary>
    public float Satisfaction { get; private set; } = 100f;
    /// <summary>Centre-dot offset from the ring centre in design pixels (right/down positive).</summary>
    public Vector2 DotOffsetDesign { get; private set; }
    /// <summary>True when the sample currently trips a comfort warning (amber) or danger (red).</summary>
    public bool Warning { get; private set; }
    /// <summary>True when the sample currently trips the red danger state.</summary>
    public bool Danger { get; private set; }

    public RideComfortRing() {
        MouseFilter = MouseFilterEnum.Ignore;
    }

    /// <summary>Updates the displayed telemetry. Values are filtered already; no smoothing here.</summary>
    public void SetSample(float longitudinalG, float lateralG, float jerkMs3, float satisfaction) {
        longitudinalG = float.IsFinite(longitudinalG) ? longitudinalG : 0f;
        lateralG = float.IsFinite(lateralG) ? lateralG : 0f;
        jerkMs3 = float.IsFinite(jerkMs3) ? jerkMs3 : 0f;
        satisfaction = float.IsFinite(satisfaction) ? Mathf.Clamp(satisfaction, 0f, 100f) : 100f;

        bool changed =
            Mathf.Abs(longitudinalG - LongitudinalG) > 0.002f ||
            Mathf.Abs(lateralG - LateralG) > 0.002f ||
            Mathf.Abs(jerkMs3 - JerkMs3) > 0.02f ||
            Mathf.Abs(satisfaction - Satisfaction) > 0.05f;

        LongitudinalG = longitudinalG;
        LateralG = lateralG;
        JerkMs3 = jerkMs3;
        Satisfaction = satisfaction;

        Vector2 offset = new(lateralG * (RingRadius / FullScaleG),
            -longitudinalG * (RingRadius / FullScaleG));
        if (offset.Length() > MaxDotRadius) {
            offset = offset.Normalized() * MaxDotRadius;
        }
        DotOffsetDesign = offset;

        float magnitudeG = Mathf.Sqrt(longitudinalG * longitudinalG + lateralG * lateralG);
        Danger = -longitudinalG >= RideComfortSampler.HarshBrakingThresholdG ||
                 magnitudeG >= RideComfortSampler.HarshBrakingThresholdG * 1.6f ||
                 Satisfaction <= 35f;
        Warning = Danger ||
                  magnitudeG >= RideComfortSampler.LateralComfortThresholdG ||
                  Mathf.Abs(jerkMs3) >= RideComfortSampler.JerkComfortThresholdMs3 ||
                  Satisfaction <= 70f;

        if (changed) {
            QueueRedraw();
        }
    }

    public override void _Draw() {
        float s = Size.X / DesignWidth;
        if (s <= 0.001f) {
            return;
        }

        var center = new Vector2(CenterX * s, CenterY * s);
        float radius = RingRadius * s;
        Color accent = ResolveAccentColor();

        // Transparent widget: only a faint gauge tint (no card/panel background).
        DrawCircle(center, radius + 4f * s, new Color(0f, 0f, 0f, 0.10f));
        DrawCircle(center, radius, new Color(0.03f, 0.04f, 0.06f, 0.14f), filled: true, width: -1f,
            antialiased: true);
        DrawArc(center, radius, 0f, Mathf.Tau, 72, UiPalette.WithAlpha(UiPalette.BorderSubtle, 0.55f),
            Mathf.Max(1f, 1.2f * s), true);

        // G axes (forward up / right right) and the intensive-braking threshold circle.
        Color axis = UiPalette.WithAlpha(UiPalette.TextMuted, 0.30f);
        DrawLine(center - new Vector2(0f, radius - 7f * s), center + new Vector2(0f, radius - 7f * s),
            axis, Mathf.Max(1f, s), true);
        DrawLine(center - new Vector2(radius - 7f * s, 0f), center + new Vector2(radius - 7f * s, 0f),
            axis, Mathf.Max(1f, s), true);

        float thresholdRadius = radius *
            (RideComfortSampler.HarshBrakingThresholdG / FullScaleG);
        DrawArc(center, thresholdRadius, 0f, Mathf.Tau, 48,
            UiPalette.WithAlpha(UiPalette.Danger, 0.55f), Mathf.Max(1f, 1.1f * s), true);

        // Outer tick marks every 45°.
        for (int i = 0; i < 8; i++) {
            float angle = Mathf.DegToRad(i * 45f);
            var direction = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
            DrawLine(center + direction * (radius + 1.5f * s),
                center + direction * (radius + (i % 2 == 0 ? 6f : 3.5f) * s),
                UiPalette.WithAlpha(accent, 0.55f), Mathf.Max(1f, s), true);
        }

        // Forward notch (12 o'clock) so the direction convention is readable at a glance.
        DrawColoredPolygon(new[] {
            center + new Vector2(0f, -radius - 11f * s),
            center + new Vector2(-3.2f * s, -radius - 4.5f * s),
            center + new Vector2(3.2f * s, -radius - 4.5f * s),
        }, UiPalette.WithAlpha(UiPalette.TextSecondary, 0.75f));

        // Passenger-satisfaction arc: full circle = 100 %, shrinking clockwise from the top.
        DrawArc(center, SatisfactionArcRadius * s, Mathf.DegToRad(-90f), Mathf.DegToRad(270f), 64,
            UiPalette.WithAlpha(UiPalette.Track, 0.75f), Mathf.Max(1f, 3f * s), true);
        float sweep = Mathf.Tau * Mathf.Clamp(Satisfaction, 0f, 100f) / 100f;
        if (sweep > 0.001f) {
            Color satisfactionColor = Satisfaction > 70f
                ? UiPalette.Success
                : Satisfaction > 35f ? UiPalette.Accent : UiPalette.Danger;
            DrawArc(center, SatisfactionArcRadius * s, Mathf.DegToRad(-90f),
                Mathf.DegToRad(-90f) + sweep, 64, satisfactionColor,
                Mathf.Max(1f, 3f * s), true);
        }

        // Acceleration vector: faint trail + glowing centre dot.
        Vector2 dot = center + DotOffsetDesign * s;
        if (DotOffsetDesign.Length() > 0.5f) {
            DrawLine(center, dot, UiPalette.WithAlpha(accent, 0.45f), Mathf.Max(1f, 1.2f * s), true);
        }
        DrawCircle(dot, DotRadius * 2.1f * s, UiPalette.WithAlpha(accent, 0.16f));
        DrawCircle(dot, DotRadius * 1.4f * s, UiPalette.WithAlpha(accent, 0.40f));
        DrawCircle(dot, DotRadius * s, accent, filled: true, width: -1f, antialiased: true);
        DrawCircle(dot, DotRadius * 0.40f * s, UiPalette.WithAlpha(UiPalette.TextPrimary, 0.92f));

        // Language-neutral readout: G / J / satisfaction %.
        Font bold = UiThemeFactory.BoldTabularFont;
        Font tabular = UiThemeFactory.TabularFont;
        int valueSize = Mathf.Max(12, Mathf.RoundToInt(16f * s));
        int smallSize = Mathf.Max(9, Mathf.RoundToInt(10f * s));

        string gText = "G " + Signed(LongitudinalG);
        DrawShadowed(bold, new Vector2(10f * s, 128f * s), gText, valueSize, accent, s);

        string jText = "J " + Fixed(Mathf.Abs(JerkMs3), 1);
        DrawShadowed(tabular, new Vector2(10f * s, 146f * s), jText, smallSize,
            UiPalette.TextSecondary, s);

        string satisfactionText = Integer(Satisfaction) + "%";
        Vector2 measured = tabular.GetStringSize(satisfactionText, HorizontalAlignment.Left, -1f, smallSize);
        DrawShadowed(tabular, new Vector2((DesignWidth - 10f) * s - measured.X, 146f * s),
            satisfactionText, smallSize, ResolveSatisfactionColor(), s);
    }

    void DrawShadowed(Font font, Vector2 position, string text, int size, Color color, float s) {
        Color shadow = new(0f, 0f, 0f, 0.85f);
        float offset = Mathf.Max(1f, s);
        DrawString(font, position + new Vector2(offset, offset), text, HorizontalAlignment.Left, -1f,
            size, shadow);
        DrawString(font, position, text, HorizontalAlignment.Left, -1f, size, color);
    }

    Color ResolveAccentColor() => Danger
        ? UiPalette.Danger
        : Warning ? UiPalette.Accent : UiPalette.Success;

    Color ResolveSatisfactionColor() {
        if (Satisfaction > 70f) {
            return UiPalette.Success;
        }
        if (Satisfaction > 35f) {
            return UiPalette.Accent;
        }
        return UiPalette.Danger;
    }

    static string Signed(float value) {
        string text = Fixed(value, 2);
        return value > 0f ? "+" + text : text;
    }

    static string Fixed(float value, int decimals) =>
        value.ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    static string Integer(float value) =>
        Mathf.RoundToInt(value).ToString(CultureInfo.InvariantCulture);
}
