using System;
using System.Globalization;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Vehicle;
using Godot;

namespace BusDriver.UI.Vehicle;

/// <summary>
/// ETS2-inspired corner vehicle gauge cluster: dark metallic tachometer dial with commercial eco-green
/// band, dynamic redline, glowing anti-aliased outer-ring pointer, recessed centre digital LCD
/// (tabular speed + gear pill + retarder indicator), and a matching Transit Cockpit bottom status deck
/// for symmetric indicators, beams, doors, parking brake, retarder, ABS, fuel/battery and air pressure.
///
/// <para>Data comes from <see cref="VehicleDashboardHud"/> in <c>DataOnly</c> mode, keeping one shared
/// snapshot implementation across gameplay, debug dashboard and tests.</para>
/// </summary>
public partial class VehicleInfoCard : CanvasLayer {
    public const int CardLayer = 9;

    public const int DesignWidth = 328;
    public const int DesignHeight = 378;
    public const float RingMaxRpm = 3000f;

    // Dial geometry in design pixels.
    const float DialCenterX = 164f;
    const float DialCenterY = 144f;
    const float DialRadius = 122f;
    const float LcdRadius = 56f;
    const float StartAngleDeg = 150f;
    const float SweepAngleDeg = 240f;

    // ETS2 / Transit Cockpit instrument colours.
    static readonly Color NeedleRed = new("e54545");
    static readonly Color NeedleCore = new("ffd6d6");
    static readonly Color EcoGreen = new("44c46c");
    static readonly Color LampGreen = new("56e068");
    static readonly Color LampBlue = new("3b9eff");
    static readonly Color LampAmber = UiPalette.Accent;
    static readonly Color LampRed = new("e54545");
    static readonly Color LampOff = new("3d4652");
    static readonly Color CyanEv = UiPalette.Info;

    readonly UiMetrics _metrics = new();

    VehicleController? _target;
    VehicleDashboardHud _source = null!;
    Control _root = null!;
    Control _cluster = null!;
    GaugeFace _face = null!;
    GaugeNeedle _needle = null!;
    GaugeStrip _strip = null!;
    Label _speed = null!;
    Label _unit = null!;
    Label _retarderBadge = null!;
    bool _mobileCompact;
    float _mobileTopInset;
    float _mobileLeftInset;

    /// <summary>
    /// Mobile layout: shrink the gauge and move it to the top-left (below the touch toolbar) so the
    /// bottom corners stay free for the thumbs (docs/mobile-input-design.md §7).
    /// </summary>
    public bool MobileCompact {
        get => _mobileCompact;
        set {
            if (_mobileCompact == value) {
                return;
            }
            _mobileCompact = value;
            Layout();
        }
    }

    /// <summary>Top inset (real pixels) reserved by the touch toolbar in mobile compact mode.</summary>
    public float MobileTopInset {
        get => _mobileTopInset;
        set {
            if (Mathf.Abs(_mobileTopInset - value) < 0.5f) {
                return;
            }
            _mobileTopInset = value;
            if (_mobileCompact) {
                Layout();
            }
        }
    }

    /// <summary>Left inset (real pixels, includes the display safe area) in mobile compact mode.</summary>
    public float MobileLeftInset {
        get => _mobileLeftInset;
        set {
            if (Mathf.Abs(_mobileLeftInset - value) < 0.5f) {
                return;
            }
            _mobileLeftInset = value;
            if (_mobileCompact) {
                Layout();
            }
        }
    }

    /// <summary>Scale applied to the dial in the mobile compact layout.</summary>
    public const float MobileCompactScale = 0.58f;

    /// <summary>Vehicle whose state is shown; can be swapped when the player changes bus.</summary>
    public VehicleController? Target {
        get => _target;
        set {
            _target = value;
            if (_source != null) {
                _source.Target = value;
                _source.Refresh();
            }
        }
    }

    /// <summary>Latest dashboard snapshot (for tests/scenes).</summary>
    public VehicleDashboardData Data => _source?.Data ?? new VehicleDashboardData();

    public override void _Ready() {
        Layer = CardLayer;
        Name = "VehicleInfoCard";
        ProcessMode = ProcessModeEnum.Always;

        _source = new VehicleDashboardHud {
            Name = "DashboardData",
            DataOnly = true,
            ProcessMode = ProcessModeEnum.Disabled,
        };
        AddChild(_source);
        _source.Target = _target;
        _source.Refresh();

        _metrics.Update(GetViewport().GetVisibleRect().Size);

        _root = new Control {
            Name = "VehicleInfoRoot",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _root.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _root.Theme = UiThemeFactory.Build(_metrics);
        AddChild(_root);

        _cluster = new Control {
            Name = "GaugeCluster",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            AnchorLeft = 0f,
            AnchorTop = 1f,
            AnchorRight = 0f,
            AnchorBottom = 1f,
        };
        _root.AddChild(_cluster);

        _face = new GaugeFace { Name = "GaugeFace", OwnerCard = this, MouseFilter = Control.MouseFilterEnum.Ignore };
        _needle = new GaugeNeedle { Name = "GaugeNeedle", OwnerCard = this, MouseFilter = Control.MouseFilterEnum.Ignore };
        _strip = new GaugeStrip { Name = "GaugeStrip", OwnerCard = this, MouseFilter = Control.MouseFilterEnum.Ignore };
        foreach (Control layer in new Control[] { _face, _needle, _strip }) {
            layer.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            _cluster.AddChild(layer);
        }

        _retarderBadge = MakeLabel("RetarderBadge", HorizontalAlignment.Center, 9, UiThemeFactory.BoldTabularFont, LampAmber);
        _speed = MakeLabel("Speed", HorizontalAlignment.Center, 44, UiThemeFactory.BoldTabularFont, new Color("f4f7fa"));
        _unit = MakeLabel("Unit", HorizontalAlignment.Center, 10, UiThemeFactory.TabularFont, UiPalette.TextSecondary);
        _unit.Text = "km/h";

        GetViewport().SizeChanged += OnViewportSizeChanged;
        Layout();
        UpdateReadout();
    }

    public override void _ExitTree() {
        try {
            GetViewport().SizeChanged -= OnViewportSizeChanged;
        } catch (ObjectDisposedException) {
            // Viewport already gone (headless quit).
        }
    }

    public override void _Process(double delta) {
        if (_target == null) {
            return;
        }
        if (!GodotObject.IsInstanceValid(_target)) {
            _target = null;
            _source.Target = null;
            return;
        }

        _source.Refresh();
        UpdateReadout();
    }

    private void UpdateReadout() {
        VehicleDashboardData data = _source.Data;
        bool pureEv = data.PowertrainKind == PowertrainKind.BatteryElectric && data.MotorMaxRpm > 100f;
        float redline = data.EngineRedlineRpm > 500f ? Mathf.Clamp(data.EngineRedlineRpm, 1500f, 2800f) : 1900f;
        float maxScale = pureEv ? Mathf.Max(data.MotorMaxRpm, 3000f) : RingMaxRpm;
        float needleRpm = pureEv ? Mathf.Abs(data.MotorRpm) : data.EngineRpm;

        _face.SetScaleConfig(pureEv, redline);
        _needle.SetTelemetry(needleRpm, maxScale, redline, pureEv,
            string.IsNullOrEmpty(data.GearLabel) ? "N" : data.GearLabel,
            data.Reversing, data.RegenPowerKw > 2f);

        SetText(_speed, Mathf.RoundToInt(Mathf.Abs(data.SpeedKmh)).ToString(CultureInfo.InvariantCulture));

        if (data.RetarderActive && data.RetarderLevel > 0) {
            SetText(_retarderBadge, $"RET {data.RetarderLevel}");
            _retarderBadge.Visible = true;
        } else if (data.EngineBrakeActive) {
            SetText(_retarderBadge, "E-BRK");
            _retarderBadge.Visible = true;
        } else if (pureEv && data.RegenPowerKw > 2f) {
            SetText(_retarderBadge, "REGEN");
            _retarderBadge.AddThemeColorOverride("font_color", EcoGreen);
            _retarderBadge.Visible = true;
        } else {
            _retarderBadge.Visible = false;
            _retarderBadge.AddThemeColorOverride("font_color", LampAmber);
        }

        _strip.SetData(data);
    }

    private Label MakeLabel(string name, HorizontalAlignment alignment, int designFontSize, Font font, Color color) {
        var label = new Label {
            Name = name,
            Text = "",
            HorizontalAlignment = alignment,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        label.AddThemeFontOverride("font", font);
        label.AddThemeColorOverride("font_color", color);
        label.AddThemeFontSizeOverride("font_size", _metrics.Px(designFontSize));
        _cluster.AddChild(label);
        return label;
    }

    private static void SetText(Label label, string text) {
        if (!string.Equals(label.Text, text, StringComparison.Ordinal)) {
            label.Text = text;
        }
    }

    private void OnViewportSizeChanged() {
        _metrics.Update(GetViewport().GetVisibleRect().Size);
        Layout();
    }

    private void Layout() {
        float s = _metrics.Scale;
        if (_mobileCompact) {
            // Top-left compact strip: anchors switch from bottom-left to top-left.
            s *= MobileCompactScale;
            _cluster.AnchorTop = 0f;
            _cluster.AnchorBottom = 0f;
            _cluster.OffsetLeft = _mobileLeftInset + _metrics.Px(4f);
            _cluster.OffsetTop = _mobileTopInset + _metrics.Px(4f);
            _cluster.OffsetRight = _cluster.OffsetLeft + DesignWidth * s;
            _cluster.OffsetBottom = _cluster.OffsetTop + DesignHeight * s;
        } else {
            _cluster.AnchorTop = 1f;
            _cluster.AnchorBottom = 1f;
            _cluster.OffsetLeft = _metrics.Px(24f);
            _cluster.OffsetTop = -_metrics.Px(24f + DesignHeight);
            _cluster.OffsetRight = _metrics.Px(24f + DesignWidth);
            _cluster.OffsetBottom = -_metrics.Px(24f);
        }

        _retarderBadge.Position = new Vector2((DialCenterX - 48f) * s, (DialCenterY - 49f) * s);
        _retarderBadge.Size = new Vector2(96f * s, 14f * s);
        _retarderBadge.AddThemeFontSizeOverride("font_size", Mathf.Max(8, Mathf.RoundToInt(9f * s)));

        _speed.Position = new Vector2((DialCenterX - 52f) * s, (DialCenterY - 41f) * s);
        _speed.Size = new Vector2(104f * s, 48f * s);
        _speed.AddThemeFontSizeOverride("font_size", Mathf.Max(18, Mathf.RoundToInt(42f * s)));

        _unit.Position = new Vector2((DialCenterX - 48f) * s, (DialCenterY + 6f) * s);
        _unit.Size = new Vector2(96f * s, 14f * s);
        _unit.AddThemeFontSizeOverride("font_size", Mathf.Max(8, Mathf.RoundToInt(9.5f * s)));

        _face.QueueRedraw();
        _needle.QueueRedraw();
        _strip.QueueRedraw();
    }

    // ---------------------------------------------------------------- static dial face (ETS2 style)

    sealed partial class GaugeFace : Control {
        internal VehicleInfoCard OwnerCard = null!;

        bool _pureEv;
        float _redlineRpm = 1900f;

        static readonly Color FaceCenter = new("1a2029");
        static readonly Color FaceMid = new("11151b");
        static readonly Color FaceEdge = new("090c10");
        static readonly Color BezelDark = new("0d1015");
        static readonly Color BezelMetal = new("3b4450");
        static readonly Color BezelSpecular = new("6c7786");
        static readonly Color TickMajor = new("eef2f6");
        static readonly Color TickMinor = new("737e8c");

        public void SetScaleConfig(bool pureEv, float redlineRpm) {
            if (_pureEv == pureEv && Mathf.Abs(_redlineRpm - redlineRpm) < 10f) {
                return;
            }
            _pureEv = pureEv;
            _redlineRpm = redlineRpm;
            QueueRedraw();
        }

        public override void _Draw() {
            float s = Size.X / DesignWidth;
            if (s <= 0.001f) {
                return;
            }
            var c = new Vector2(DialCenterX * s, DialCenterY * s);
            float r = DialRadius * s;
            Font labelFont = UiThemeFactory.BoldTabularFont;
            Font microFont = UiThemeFactory.TabularFont;

            // Soft multi-ring outer drop shadow for crisp separation over bright asphalt/sky.
            DrawCircle(c + new Vector2(0f, 3f * s), r + 13f * s, new Color(0f, 0f, 0f, 0.14f));
            DrawCircle(c + new Vector2(0f, 2f * s), r + 9f * s, new Color(0f, 0f, 0f, 0.24f));

            // Deep carbon radial dial face.
            const int steps = 40;
            for (int i = steps; i > 0; i--) {
                float t = i / (float)steps;
                Color col = t < 0.55f
                    ? FaceCenter.Lerp(FaceMid, t / 0.55f)
                    : FaceMid.Lerp(FaceEdge, (t - 0.55f) / 0.45f);
                DrawCircle(c, r * t, col, filled: true, width: -1f, antialiased: i == steps);
            }

            // Subtle upper-left glass curvature highlight & lower depth shade.
            DrawArc(c, r - 6f * s, Mathf.DegToRad(195f), Mathf.DegToRad(345f), 48,
                new Color(1f, 1f, 1f, 0.045f), 14f * s, true);
            DrawArc(c, r - 3f * s, Mathf.DegToRad(25f), Mathf.DegToRad(155f), 48,
                new Color(0f, 0f, 0f, 0.30f), 8f * s, true);

            // Brushed dark titanium outer bezel + specular top edge + crisp inner chamfer.
            DrawArc(c, r + 4.5f * s, 0f, Mathf.Tau, 96, BezelDark, 8.5f * s, true);
            DrawArc(c, r + 8.5f * s, 0f, Mathf.Tau, 96, new Color("222933"), 1.2f * s, true);
            DrawArc(c, r + 8.2f * s, Mathf.DegToRad(200f), Mathf.DegToRad(340f), 48,
                UiPalette.WithAlpha(BezelSpecular, 0.55f), 1.4f * s, true);
            DrawArc(c, r + 0.5f * s, 0f, Mathf.Tau, 96, BezelMetal, 1.4f * s, true);

            // Subtle track groove behind the RPM scale.
            float startRad = Mathf.DegToRad(StartAngleDeg);
            float sweepRad = Mathf.DegToRad(SweepAngleDeg);
            DrawArc(c, r - 17f * s, startRad, startRad + sweepRad, 72,
                new Color(1f, 1f, 1f, 0.055f), 14f * s, true);

            // ETS2 signature commercial operating bands: Eco-Green (1000-1500), Amber warning, Redline.
            float bandR = r - 23.5f * s;
            if (!_pureEv) {
                float ecoStart = startRad + sweepRad * (1000f / RingMaxRpm);
                float ecoEnd = startRad + sweepRad * (1500f / RingMaxRpm);
                DrawArc(c, bandR, ecoStart, ecoEnd, 28, UiPalette.WithAlpha(EcoGreen, 0.24f), 8f * s, true);
                DrawArc(c, bandR, ecoStart, ecoEnd, 28, EcoGreen, 3.2f * s, true);

                float warnStart = startRad + sweepRad * (Mathf.Min(1700f, _redlineRpm - 150f) / RingMaxRpm);
                float redStart = startRad + sweepRad * (_redlineRpm / RingMaxRpm);
                if (redStart > warnStart) {
                    DrawArc(c, bandR, warnStart, redStart, 16, UiPalette.WithAlpha(LampAmber, 0.72f), 2.8f * s, true);
                }

                float redEnd = startRad + sweepRad;
                DrawArc(c, bandR, redStart, redEnd, 36, UiPalette.WithAlpha(NeedleRed, 0.26f), 8f * s, true);
                DrawArc(c, bandR, redStart, redEnd, 36, NeedleRed, 3.4f * s, true);
            } else {
                // Electric bus drive band: clean EV cyan sweep + high-load amber cap.
                DrawArc(c, bandR, startRad, startRad + sweepRad * 0.78f, 48,
                    UiPalette.WithAlpha(CyanEv, 0.55f), 3.0f * s, true);
                DrawArc(c, bandR, startRad + sweepRad * 0.78f, startRad + sweepRad, 20,
                    UiPalette.WithAlpha(LampAmber, 0.75f), 3.2f * s, true);
            }

            // Tick ring: 30 ticks (0..30 ×100 RPM) for diesel/hybrid, 25 ticks (0..100%) for pure EV.
            int tickCount = _pureEv ? 25 : 30;
            float redTickIndex = _pureEv ? 20f : (_redlineRpm / 100f);
            for (int i = 0; i <= tickCount; i++) {
                float frac = i / (float)tickCount;
                float angle = startRad + sweepRad * frac;
                bool major = i % 5 == 0;
                bool inRed = i >= redTickIndex;
                bool inEco = !_pureEv && i >= 10 && i <= 15;

                float outer = r - 7f * s;
                float inner = r - (major ? 22f : 15f) * s;
                var dir = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));

                Color tickColor = inRed
                    ? (major ? new Color("ff5c5c") : new Color("c94242"))
                    : inEco && !major
                        ? UiPalette.WithAlpha(EcoGreen, 0.85f)
                        : major ? TickMajor : TickMinor;

                DrawLine(c + dir * inner, c + dir * outer, tickColor, (major ? 2.4f : 1.15f) * s, true);
            }

            // Crisp automotive labels: 0..30 (×100 RPM) or 0, 20, 40, 60, 80, 100 (EV %).
            int fontSize = Mathf.Max(9, Mathf.RoundToInt(12.5f * s));
            int[] labels = _pureEv ? new[] { 0, 20, 40, 60, 80, 100 } : new[] { 0, 5, 10, 15, 20, 25, 30 };
            float maxLabel = _pureEv ? 100f : 30f;
            float redLabel = _pureEv ? 80f : (_redlineRpm / 100f);
            foreach (int value in labels) {
                float angle = startRad + sweepRad * (value / maxLabel);
                var dir = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
                Color numColor = value >= redLabel
                    ? new Color("ff6b6b")
                    : (!_pureEv && (value == 10 || value == 15))
                        ? new Color("b6f2c8")
                        : new Color("eef2f6");
                DrawCentered(labelFont, c + dir * (r - 41f * s), value.ToString(CultureInfo.InvariantCulture),
                    fontSize, numColor);
            }

            // Bottom dial scale caption in the open 6-o'clock gap.
            int unitSize = Mathf.Max(8, Mathf.RoundToInt(9.5f * s));
            string scaleCaption = _pureEv ? "EV POWER %" : "×100 RPM";
            DrawCentered(microFont, c + new Vector2(0f, r - 22f * s), scaleCaption, unitSize, UiPalette.TextMuted);
        }

        private void DrawCentered(Font font, Vector2 center, string text, int size, Color color) {
            Vector2 measured = font.GetStringSize(text, HorizontalAlignment.Left, -1f, size);
            DrawString(font, center + new Vector2(-measured.X * 0.5f, measured.Y * 0.34f), text,
                HorizontalAlignment.Left, -1f, size, color);
        }
    }

    // ---------------------------------------------------------------- live sweep, floating needle & centre LCD

    sealed partial class GaugeNeedle : Control {
        internal VehicleInfoCard OwnerCard = null!;

        float _fraction;
        float _rpm;
        float _redlineRpm = 1900f;
        bool _pureEv;
        bool _reversing;
        bool _regen;
        string _gear = "N";

        public void SetTelemetry(float rpm, float maxScale, float redlineRpm, bool pureEv,
            string gear, bool reversing, bool regen) {
            float clamped = Mathf.Clamp(rpm, 0f, maxScale);
            float frac = maxScale > 1f ? clamped / maxScale : 0f;
            bool changed =
                Mathf.Abs(frac - _fraction) > 0.0012f ||
                Mathf.Abs(clamped - _rpm) > 0.8f ||
                Mathf.Abs(redlineRpm - _redlineRpm) > 5f ||
                _pureEv != pureEv ||
                _reversing != reversing ||
                _regen != regen ||
                !string.Equals(_gear, gear, StringComparison.Ordinal);

            _fraction = frac;
            _rpm = clamped;
            _redlineRpm = redlineRpm;
            _pureEv = pureEv;
            _reversing = reversing;
            _regen = regen;
            _gear = gear;

            if (changed) {
                QueueRedraw();
            }
        }

        public override void _Draw() {
            float s = Size.X / DesignWidth;
            if (s <= 0.001f) {
                return;
            }
            var c = new Vector2(DialCenterX * s, DialCenterY * s);
            float r = DialRadius * s;
            float lcdR = LcdRadius * s;
            float startRad = Mathf.DegToRad(StartAngleDeg);
            float sweepRad = Mathf.DegToRad(SweepAngleDeg);
            float angle = startRad + sweepRad * _fraction;

            // Dynamic illuminated sweep trail from 0 to current RPM (modern ETS2 digital cluster touch).
            if (_fraction > 0.004f) {
                Color trailColor = ResolveTrailColor();
                int segs = Mathf.Clamp(Mathf.RoundToInt(48 * _fraction), 6, 48);
                DrawArc(c, r - 14.5f * s, startRad, angle, segs,
                    UiPalette.WithAlpha(trailColor, 0.20f), 11f * s, true);
                DrawArc(c, r - 9f * s, startRad, angle, segs,
                    UiPalette.WithAlpha(trailColor, 0.55f), 2.0f * s, true);
            }

            // Smooth anti-aliased outer-ring floating pointer riding along the tick track
            // (never overlaps either the scale digits at r-41 or the centre digital LCD).
            var dir = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
            Vector2 root = c + dir * (r - 30f * s);
            Vector2 mid = c + dir * (r - 18f * s);
            Vector2 tip = c + dir * (r - 6.5f * s);
            Color needleGlow = _pureEv ? (_regen ? EcoGreen : CyanEv) : NeedleRed;

            // Soft backlit glow halo + crisp tapered anti-aliased blade + luminous index anchor.
            DrawLine(root, tip, UiPalette.WithAlpha(needleGlow, 0.24f), 8.5f * s, true);
            DrawLine(root, tip, UiPalette.WithAlpha(needleGlow, 0.48f), 4.8f * s, true);
            DrawLine(root, mid, needleGlow, 3.2f * s, true);
            DrawLine(mid, tip, needleGlow, 2.2f * s, true);
            DrawLine(root + dir * (2f * s), tip - dir * (1f * s),
                _pureEv ? new Color("e8f8ff") : NeedleCore, 1.1f * s, true);
            DrawCircle(root, 2.4f * s, needleGlow, filled: true, width: -1f, antialiased: true);

            // Recessed central LCD disc (clean digital cockpit core).
            DrawCircle(c, lcdR + 2.5f * s, new Color(0f, 0f, 0f, 0.45f));
            DrawCircle(c, lcdR, new Color("0b0f15"), filled: true, width: -1f, antialiased: true);
            // Subtle inner LCD rim bevel & upper glass glint.
            DrawArc(c, lcdR, 0f, Mathf.Tau, 64, new Color("303a47"), 1.5f * s, true);
            DrawArc(c, lcdR - 1.5f * s, Mathf.DegToRad(205f), Mathf.DegToRad(335f), 32,
                new Color(1f, 1f, 1f, 0.09f), 1.6f * s, true);

            // ETS2 recessed gear badge pill cleanly spaced below km/h.
            DrawGearPill(c + new Vector2(0f, 34f * s), s);
        }

        private Color ResolveTrailColor() {
            if (_pureEv) {
                return _regen ? EcoGreen : CyanEv;
            }
            if (_rpm >= _redlineRpm) {
                return NeedleRed;
            }
            if (_rpm >= 1000f && _rpm <= 1500f) {
                return EcoGreen;
            }
            if (_rpm > 1500f) {
                return LampAmber;
            }
            return new Color("a8c4e0");
        }

        private void DrawGearPill(Vector2 center, float s) {
            bool isNeutral = string.Equals(_gear, "N", StringComparison.OrdinalIgnoreCase);
            bool isReverse = _reversing || _gear.StartsWith("R", StringComparison.OrdinalIgnoreCase);
            Color accent = isReverse ? LampRed : isNeutral ? UiPalette.TextSecondary : LampAmber;

            float w = 48f * s;
            float h = 20f * s;
            var rect = new Rect2(center.X - w * 0.5f, center.Y - h * 0.5f, w, h);
            var box = new StyleBoxFlat {
                BgColor = UiPalette.WithAlpha(accent, isNeutral ? 0.10f : 0.18f),
                BorderColor = UiPalette.WithAlpha(accent, isNeutral ? 0.45f : 0.78f),
            };
            box.SetBorderWidthAll(Mathf.Max(1, Mathf.RoundToInt(1.2f * s)));
            box.SetCornerRadiusAll(Mathf.RoundToInt(4f * s));
            DrawStyleBox(box, rect);

            Font font = UiThemeFactory.BoldTabularFont;
            int size = Mathf.Max(9, Mathf.RoundToInt(12f * s));
            Vector2 measured = font.GetStringSize(_gear, HorizontalAlignment.Left, -1f, size);
            DrawString(font, new Vector2(center.X - measured.X * 0.5f, center.Y + measured.Y * 0.34f),
                _gear, HorizontalAlignment.Left, -1f, size, isNeutral ? UiPalette.TextPrimary : accent);
        }
    }

    // ---------------------------------------------------------------- bottom ETS2 status deck

    sealed partial class GaugeStrip : Control {
        internal VehicleInfoCard OwnerCard = null!;

        bool _indicatorLeft;
        bool _indicatorRight;
        bool _hazard;
        bool _blink;
        HeadlightMode _headlights;
        DoorState _doors;
        bool _parkingBrake;
        bool _retarderActive;
        bool _engineBrakeActive;
        bool _abs;
        bool _electric;
        float _soc;
        float _range;
        float _air;
        float _airNominal = 8f;
        bool _lowAir;

        StyleBoxFlat _style = null!;

        public override void _Ready() {
            _style = new StyleBoxFlat {
                BgColor = UiPalette.SurfacePanel,
                BorderColor = UiPalette.BorderSubtle,
                ShadowColor = UiPalette.Shadow,
                ShadowSize = 12,
                ShadowOffset = new Vector2(0, 4),
            };
            _style.SetCornerRadiusAll(8);
            _style.SetBorderWidthAll(1);
        }

        public void SetData(VehicleDashboardData data) {
            bool changed =
                _indicatorLeft != data.IndicatorLeft ||
                _indicatorRight != data.IndicatorRight ||
                _hazard != data.Hazard ||
                _blink != data.IndicatorBlinkOn ||
                _headlights != data.Headlights ||
                _doors != data.Doors ||
                _parkingBrake != data.ParkingBrake ||
                _retarderActive != data.RetarderActive ||
                _engineBrakeActive != data.EngineBrakeActive ||
                _abs != data.AbsActive ||
                _electric != data.Electrified ||
                Mathf.Abs(_soc - data.Soc) > 0.002f ||
                Mathf.Abs(_range - data.RangeKmEstimate) > 0.5f ||
                Mathf.Abs(_air - data.ReservoirPressureBar) > 0.02f ||
                Mathf.Abs(_airNominal - data.AirNominalBar) > 0.02f ||
                _lowAir != data.LowPressureWarning;

            _indicatorLeft = data.IndicatorLeft;
            _indicatorRight = data.IndicatorRight;
            _hazard = data.Hazard;
            _blink = data.IndicatorBlinkOn;
            _headlights = data.Headlights;
            _doors = data.Doors;
            _parkingBrake = data.ParkingBrake;
            _retarderActive = data.RetarderActive;
            _engineBrakeActive = data.EngineBrakeActive;
            _abs = data.AbsActive;
            _electric = data.Electrified;
            _soc = data.Soc;
            _range = data.RangeKmEstimate;
            _air = data.ReservoirPressureBar;
            _airNominal = Mathf.Max(data.AirNominalBar, 0.1f);
            _lowAir = data.LowPressureWarning;

            if (changed) {
                QueueRedraw();
            }
        }

        public override void _Draw() {
            float s = Size.X / DesignWidth;
            if (s <= 0.001f || _style == null) {
                return;
            }
            var rect = new Rect2(10f * s, 282f * s, 308f * s, 86f * s);
            DrawStyleBox(_style, rect);

            Font font = UiThemeFactory.TabularFont;
            Font boldFont = UiThemeFactory.BoldTabularFont;
            int textSize = Mathf.Max(9, Mathf.RoundToInt(10.5f * s));
            int tinySize = Mathf.Max(8, Mathf.RoundToInt(8.5f * s));
            float lampY = 301f * s;

            // Symmetric ETS2 indicator lamp strip: Left Turn | Beam | Doors | (P) | Retarder | ABS | Right Turn.
            bool leftOn = _indicatorLeft && (!_hazard || _blink);
            bool rightOn = _indicatorRight && (!_hazard || _blink);
            bool beamOn = _headlights != HeadlightMode.Off;
            bool highBeam = _headlights == HeadlightMode.HighBeam;
            bool doorOpen = _doors != DoorState.Closed;
            bool auxBrake = _retarderActive || _engineBrakeActive;

            DrawTurnLamp(32f * s, lampY, 6.5f * s, leftOn, left: true);
            DrawBeamLamp(77f * s, lampY, 6.6f * s, beamOn, highBeam);
            DrawDoorLamp(122f * s, lampY, 6.4f * s, doorOpen);
            DrawParkingLamp(boldFont, 164f * s, lampY, 7.2f * s, _parkingBrake, tinySize);
            DrawRetarderLamp(206f * s, lampY, 6.4f * s, auxBrake);
            DrawAbsLamp(boldFont, 250f * s, lampY, _abs, tinySize, s);
            DrawTurnLamp(296f * s, lampY, 6.5f * s, rightOn, left: false);

            // Subtle hairline divider between lamps and bar gauges.
            DrawLine(new Vector2(22f * s, 317f * s), new Vector2(306f * s, 317f * s),
                UiPalette.BorderDivider, Mathf.Max(1f, s));

            // Row 2: Fuel / Battery.
            float fuelY = 335f * s;
            DrawFuelOrBatteryIcon(27f * s, fuelY - 3.5f * s, 5.2f * s, _electric);
            string fuelLabel = _electric
                ? UiL10n.Tr("ui_hud_battery", "Battery")
                : UiL10n.Tr("ui_hud_fuel", "Fuel");
            DrawString(font, new Vector2(39f * s, fuelY), fuelLabel, HorizontalAlignment.Left,
                -1f, textSize, UiPalette.TextSecondary);

            int fuelSegments = 12;
            int fuelFilled = _electric ? Mathf.RoundToInt(_soc * fuelSegments) : 0;
            Color fuelColor = !_electric
                ? new Color("dce4ec")
                : _soc < 0.18f ? LampRed : _soc < 0.30f ? LampAmber : CyanEv;
            DrawSegments(78f * s, fuelY - 7.5f * s, 126f * s, fuelSegments, fuelFilled, 7f * s,
                fuelColor, s, warningPrefixCount: _electric ? 2 : 0);

            string fuelValue = _electric
                ? $"{Mathf.RoundToInt(_soc * 100f)}% · {Mathf.RoundToInt(_range)} km"
                : "—";
            DrawRight(boldFont, 306f * s, fuelY, fuelValue, textSize,
                _electric ? fuelColor : UiPalette.TextMuted);

            // Row 3: Air Brake Reservoir Pressure.
            float airY = 355f * s;
            DrawAirIcon(27f * s, airY - 3.5f * s, 5.2f * s, _lowAir);
            DrawString(font, new Vector2(39f * s, airY), UiL10n.Tr("ui_hud_air", "Air"), HorizontalAlignment.Left,
                -1f, textSize, UiPalette.TextSecondary);

            float airFraction = Mathf.Clamp(_air / _airNominal, 0f, 1f);
            Color airColor = _lowAir ? LampRed : new Color("dce4ec");
            DrawSegments(78f * s, airY - 7.5f * s, 126f * s, 10, Mathf.RoundToInt(airFraction * 10f), 7f * s,
                airColor, s, warningPrefixCount: 4);
            DrawRight(boldFont, 306f * s, airY, $"{_air:0.0} bar", textSize,
                _lowAir ? LampRed : UiPalette.TextPrimary);
        }

        // ---- lamp icons (with subtle radial glow when active) ----

        private void DrawLampGlow(float x, float y, float r, Color color) {
            DrawCircle(new Vector2(x, y), r * 1.9f, UiPalette.WithAlpha(color, 0.14f));
            DrawCircle(new Vector2(x, y), r * 1.25f, UiPalette.WithAlpha(color, 0.18f));
        }

        private void DrawTurnLamp(float x, float y, float r, bool active, bool left) {
            Color color = active ? LampGreen : LampOff;
            if (active) {
                DrawLampGlow(x, y, r, LampGreen);
            }
            float dir = left ? -1f : 1f;
            DrawLine(new Vector2(x - r * 0.85f * dir, y), new Vector2(x + r * 0.35f * dir, y), color, 2.0f, true);
            DrawColoredPolygon(new[] {
                new Vector2(x + r * dir, y),
                new Vector2(x - r * 0.25f * dir, y - r * 0.72f),
                new Vector2(x - r * 0.25f * dir, y + r * 0.72f),
            }, color);
        }

        private void DrawBeamLamp(float x, float y, float r, bool active, bool highBeam) {
            Color color = !active ? LampOff : highBeam ? LampBlue : LampGreen;
            if (active) {
                DrawLampGlow(x, y, r, color);
            }
            // Lamp housing D-shell.
            DrawArc(new Vector2(x + r * 0.1f, y), r * 0.78f, Mathf.DegToRad(95f), Mathf.DegToRad(265f),
                20, color, 1.5f, true);
            DrawLine(new Vector2(x + r * 0.1f, y - r * 0.78f), new Vector2(x + r * 0.1f, y + r * 0.78f),
                color, 1.4f, true);
            // Rays: horizontal for high beam, dipped down for low beam (authentic ETS2 ISO icon).
            float dip = highBeam ? 0f : r * 0.30f;
            for (int i = -1; i <= 1; i++) {
                float ry = y + i * r * 0.48f;
                DrawLine(new Vector2(x + r * 0.35f, ry), new Vector2(x + r * 1.15f, ry + dip),
                    color, 1.3f, true);
            }
        }

        private void DrawDoorLamp(float x, float y, float r, bool open) {
            Color color = open ? LampAmber : LampOff;
            if (open) {
                DrawLampGlow(x, y, r, LampAmber);
            }
            // Minimalist bus double-leaf door frame icon.
            var frame = new Rect2(x - r * 0.85f, y - r * 0.85f, r * 1.7f, r * 1.7f);
            DrawRect(frame, color, filled: false, width: 1.3f);
            if (open) {
                DrawLine(new Vector2(x - r * 0.35f, y - r * 0.85f), new Vector2(x - r * 0.35f, y + r * 0.85f), color, 1.2f, true);
                DrawLine(new Vector2(x + r * 0.35f, y - r * 0.85f), new Vector2(x + r * 0.35f, y + r * 0.85f), color, 1.2f, true);
            } else {
                DrawLine(new Vector2(x, y - r * 0.85f), new Vector2(x, y + r * 0.85f), color, 1.2f, true);
            }
        }

        private void DrawParkingLamp(Font font, float x, float y, float r, bool active, int size) {
            Color color = active ? LampRed : LampOff;
            if (active) {
                DrawLampGlow(x, y, r, LampRed);
            }
            DrawArc(new Vector2(x, y), r * 0.85f, 0f, Mathf.Tau, 24, color, 1.4f, true);
            // Outer brake shoes parentheses (ISO parking brake symbol).
            DrawArc(new Vector2(x, y), r * 1.15f, Mathf.DegToRad(-40f), Mathf.DegToRad(40f), 10, color, 1.3f, true);
            DrawArc(new Vector2(x, y), r * 1.15f, Mathf.DegToRad(140f), Mathf.DegToRad(220f), 10, color, 1.3f, true);
            Vector2 measured = font.GetStringSize("P", HorizontalAlignment.Left, -1f, size);
            DrawString(font, new Vector2(x - measured.X * 0.5f, y + measured.Y * 0.34f), "P",
                HorizontalAlignment.Left, -1f, size, color);
        }

        private void DrawRetarderLamp(float x, float y, float r, bool active) {
            Color color = active ? LampAmber : LampOff;
            if (active) {
                DrawLampGlow(x, y, r, LampAmber);
            }
            // ETS2 retarder / auxiliary brake symbol: circle flanked by curved braking arcs + diagonal slash.
            DrawArc(new Vector2(x, y), r * 0.72f, 0f, Mathf.Tau, 20, color, 1.4f, true);
            DrawArc(new Vector2(x, y), r * 1.08f, Mathf.DegToRad(-45f), Mathf.DegToRad(45f), 10, color, 1.3f, true);
            DrawArc(new Vector2(x, y), r * 1.08f, Mathf.DegToRad(135f), Mathf.DegToRad(225f), 10, color, 1.3f, true);
            DrawLine(new Vector2(x - r * 0.38f, y + r * 0.32f), new Vector2(x + r * 0.38f, y - r * 0.32f), color, 1.5f, true);
        }

        private void DrawAbsLamp(Font font, float x, float y, bool active, int size, float s) {
            Color color = active ? LampAmber : LampOff;
            if (active) {
                DrawLampGlow(x, y, 7f * s, LampAmber);
            }
            var pill = new Rect2(x - 14f * s, y - 6.5f * s, 28f * s, 13f * s);
            DrawRect(pill, UiPalette.WithAlpha(color, active ? 0.22f : 0.08f), filled: true);
            DrawRect(pill, color, filled: false, width: 1.1f);
            Vector2 measured = font.GetStringSize("ABS", HorizontalAlignment.Left, -1f, size);
            DrawString(font, new Vector2(x - measured.X * 0.5f, y + measured.Y * 0.32f), "ABS",
                HorizontalAlignment.Left, -1f, size, color);
        }

        // ---- row icons & rounded segmented bars ----

        private void DrawFuelOrBatteryIcon(float x, float y, float r, bool electric) {
            Color color = electric ? CyanEv : UiPalette.TextSecondary;
            if (electric) {
                // Crisp lightning bolt.
                DrawLine(new Vector2(x + r * 0.15f, y - r), new Vector2(x - r * 0.45f, y + r * 0.05f), color, 1.5f, true);
                DrawLine(new Vector2(x - r * 0.45f, y + r * 0.05f), new Vector2(x + r * 0.35f, y + r * 0.05f), color, 1.5f, true);
                DrawLine(new Vector2(x + r * 0.35f, y + r * 0.05f), new Vector2(x - r * 0.15f, y + r), color, 1.5f, true);
            } else {
                // Minimal fuel dispenser body + nozzle.
                DrawRect(new Rect2(x - r * 0.65f, y - r * 0.85f, r * 1.05f, r * 1.7f), color, filled: false, width: 1.2f);
                DrawRect(new Rect2(x - r * 0.40f, y - r * 0.55f, r * 0.55f, r * 0.48f), color, filled: true);
                DrawLine(new Vector2(x + r * 0.45f, y - r * 0.45f), new Vector2(x + r * 0.85f, y - r * 0.05f), color, 1.2f, true);
                DrawLine(new Vector2(x + r * 0.85f, y - r * 0.05f), new Vector2(x + r * 0.85f, y + r * 0.65f), color, 1.2f, true);
            }
        }

        private void DrawAirIcon(float x, float y, float r, bool lowAir) {
            Color color = lowAir ? LampRed : UiPalette.TextSecondary;
            DrawArc(new Vector2(x, y), r * 0.88f, 0f, Mathf.Tau, 20, color, 1.2f, true);
            DrawLine(new Vector2(x, y + r * 0.1f), new Vector2(x + r * 0.48f, y - r * 0.42f), color, 1.4f, true);
        }

        private void DrawSegments(float x, float y, float width, int count, int filled, float height,
            Color color, float s, int warningPrefixCount) {
            float gap = 2.2f * s;
            float segment = (width - gap * (count - 1)) / count;
            int radius = Mathf.Max(1, Mathf.RoundToInt(1.5f * s));
            var segBox = new StyleBoxFlat();
            segBox.SetCornerRadiusAll(radius);
            for (int i = 0; i < count; i++) {
                bool isOn = i < filled;
                segBox.BgColor = isOn
                    ? color
                    : (i < warningPrefixCount ? new Color(0.28f, 0.15f, 0.16f) : new Color("232a34"));
                DrawStyleBox(segBox, new Rect2(x + i * (segment + gap), y, segment, height));
            }
        }

        private void DrawRight(Font font, float x, float y, string text, int size, Color color) {
            Vector2 measured = font.GetStringSize(text, HorizontalAlignment.Left, -1f, size);
            DrawString(font, new Vector2(x - measured.X, y), text, HorizontalAlignment.Left,
                -1f, size, color);
        }
    }
}
