using Godot;

namespace BusDriver.UI;

/// <summary>Panel flavour: primary menu surface or elevated modal dialog.</summary>
public enum UiChromeFlavor {
    Menu,
    Dialog,
}

/// <summary>
/// Shared Transit Cockpit component factory for menus, dispatch screens and overlays: dark carbon
/// slate panels with soft elevation, three-tier buttons (Primary amber / Secondary slate / Ghost),
/// underline tabs, route &amp; status badges, keycap hints and atmospheric backdrops.
///
/// <para>Preserves all public signatures used across <c>src/ui/</c> so every screen migrates cleanly
/// onto the unified visual language without breaking existing test seams or touching global
/// <c>ProjectSettings</c>.</para>
/// </summary>
public static class UiChrome {
    // Original 2007 material paths (kept for optional artwork such as brand/intro imagery).
    public const string WhiteMaterial = "/material/ui/white.mat";
    public const string FrameCornerMaterial = "/material/ui/frame/corner.mat";
    public const string BrandMaterial = "/material/ui/brand_/brand.mat";

    const int PanelPaddingDesign = 28;
    const int PanelRadiusDesign = 10;
    const int CardRadiusDesign = 8;
    const int ButtonRadiusDesign = 6;
    const int ButtonHeightDesign = 50;
    const int BannerHeightDesign = 44;

    // ---------------------------------------------------------------- backdrops

    /// <summary>
    /// Adds a subtle radial-lit dark carbon backdrop to a full-screen page so empty margins have
    /// quiet depth instead of flat solid fill.
    /// </summary>
    public static void AddBackdrop(Control parent, UiTextureCache? textures = null, string? artworkMaterial = null,
        float artworkOpacity = 0.24f, float opacity = 1f) {
        float backdropAlpha = Mathf.Clamp(opacity, 0f, 1f);
        var baseRect = new ColorRect {
            Name = "Backdrop",
            Color = ScaleAlpha(UiPalette.SurfaceBase, backdropAlpha),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        baseRect.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        parent.AddChild(baseRect);

        var radial = new Gradient {
            Colors = [
                ScaleAlpha(UiPalette.SurfaceBackdropGlow, backdropAlpha),
                ScaleAlpha(UiPalette.FromArgb(0xFF0E131A), backdropAlpha),
                ScaleAlpha(UiPalette.SurfaceBase, backdropAlpha),
            ],
            Offsets = [0f, 0.55f, 1f],
        };
        var glow = new TextureRect {
            Name = "Gradient",
            Texture = new GradientTexture2D {
                Gradient = radial,
                Width = 256,
                Height = 256,
                Fill = GradientTexture2D.FillEnum.Radial,
                FillFrom = new Vector2(0.72f, 0.28f),
                FillTo = new Vector2(0.05f, 0.95f),
            },
            StretchMode = TextureRect.StretchModeEnum.Scale,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        glow.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        parent.AddChild(glow);

        if (!string.IsNullOrEmpty(artworkMaterial)) {
            Texture2D? art = textures?.LoadMaterialTexture(artworkMaterial);
            if (art != null) {
                var artRect = new TextureRect {
                    Name = "BackdropArt",
                    Texture = art,
                    ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                    StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered,
                    Modulate = new Color(1f, 1f, 1f, artworkOpacity * backdropAlpha),
                    MouseFilter = Control.MouseFilterEnum.Ignore,
                };
                artRect.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
                parent.AddChild(artRect);

                // Left-to-right readability scrim over artwork.
                var scrimGrad = new Gradient {
                    Colors = [
                        ScaleAlpha(UiPalette.SurfaceBase, 0.94f * backdropAlpha),
                        ScaleAlpha(UiPalette.SurfaceBase, 0.68f * backdropAlpha),
                        ScaleAlpha(UiPalette.SurfaceBase, 0.28f * backdropAlpha),
                    ],
                    Offsets = [0f, 0.42f, 1f],
                };
                var scrim = new TextureRect {
                    Name = "BackdropScrim",
                    Texture = new GradientTexture2D {
                        Gradient = scrimGrad,
                        Width = 256,
                        Height = 16,
                        FillFrom = new Vector2(0f, 0.5f),
                        FillTo = new Vector2(1f, 0.5f),
                    },
                    StretchMode = TextureRect.StretchModeEnum.Scale,
                    ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                    MouseFilter = Control.MouseFilterEnum.Ignore,
                };
                scrim.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
                parent.AddChild(scrim);
            }
        }
    }

    static Color ScaleAlpha(Color color, float alpha) {
        return new Color(color.R, color.G, color.B, color.A * Mathf.Clamp(alpha, 0f, 1f));
    }

    // ---------------------------------------------------------------- panels

    /// <summary>
    /// Builds a dark slate Transit Cockpit panel with subtle hairline border, soft outer shadow and
    /// an optional slim amber accent line along the top edge.
    /// </summary>
    public static Panel MakePanel(UiTextureCache? textures, UiMetrics metrics,
        UiChromeFlavor flavor = UiChromeFlavor.Menu, bool accentTop = true) {
        _ = textures;
        Color fill = flavor == UiChromeFlavor.Dialog ? UiPalette.SurfacePanelSolid : UiPalette.SurfacePanel;
        Color border = flavor == UiChromeFlavor.Dialog ? UiPalette.BorderStrong : UiPalette.BorderSubtle;
        var panel = new Panel {
            MouseFilter = Control.MouseFilterEnum.Stop,
            ClipContents = false,
        };
        panel.AddThemeStyleboxOverride("panel", MakePanelBox(metrics, fill, border, accentTop));
        return panel;
    }

    /// <summary>Builds a secondary grouped card container (<see cref="UiPalette.SurfaceCard"/>).</summary>
    public static PanelContainer MakeCard(UiMetrics metrics, int padX = 18, int padY = 14, bool inset = false) {
        var card = new PanelContainer {
            MouseFilter = Control.MouseFilterEnum.Pass,
        };
        var box = new StyleBoxFlat {
            BgColor = inset ? UiPalette.SurfaceInset : UiPalette.SurfaceCard,
            BorderColor = UiPalette.BorderSubtle,
            ContentMarginLeft = metrics.Px(padX),
            ContentMarginRight = metrics.Px(padX),
            ContentMarginTop = metrics.Px(padY),
            ContentMarginBottom = metrics.Px(padY),
        };
        box.SetBorderWidthAll(Mathf.Max(1, metrics.Px(1)));
        box.SetCornerRadiusAll(metrics.Px(CardRadiusDesign));
        card.AddThemeStyleboxOverride("panel", box);
        return card;
    }

    /// <summary>Vertical content column filling the panel with standard design padding.</summary>
    public static VBoxContainer MakePanelBody(UiMetrics metrics, int paddingPx = PanelPaddingDesign,
        int separationPx = 14) {
        var body = new VBoxContainer {
            MouseFilter = Control.MouseFilterEnum.Pass,
        };
        body.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        int pad = metrics.Px(paddingPx);
        body.OffsetLeft = pad;
        body.OffsetTop = pad;
        body.OffsetRight = -pad;
        body.OffsetBottom = -pad;
        body.AddThemeConstantOverride("separation", metrics.Px(separationPx));
        return body;
    }

    /// <summary>
    /// Section / panel header banner: clean dark surface with a crisp amber left accent bar (or
    /// subtle bottom rule) and bold high-contrast typography. Keeps the <see cref="Label"/> as child 0
    /// for compatibility with screens that inspect <c>GetChild(0)</c>.
    /// </summary>
    public static PanelContainer MakeBanner(UiMetrics metrics, string text,
        HorizontalAlignment alignment = HorizontalAlignment.Left, bool primary = false) {
        var banner = new PanelContainer {
            CustomMinimumSize = new Vector2(0, metrics.Px(BannerHeightDesign)),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        var box = new StyleBoxFlat {
            BgColor = primary
                ? UiPalette.WithAlpha(UiPalette.Accent, 0.14f)
                : UiPalette.WithAlpha(UiPalette.SurfaceCard, 0.75f),
            BorderColor = primary ? UiPalette.Accent : UiPalette.BorderDivider,
            BorderWidthLeft = primary || alignment == HorizontalAlignment.Left ? Mathf.Max(3, metrics.Px(3)) : 0,
            BorderWidthBottom = Mathf.Max(1, metrics.Px(1)),
            BorderWidthTop = 0,
            BorderWidthRight = 0,
            ContentMarginLeft = metrics.Px(14),
            ContentMarginRight = metrics.Px(14),
            ContentMarginTop = metrics.Px(6),
            ContentMarginBottom = metrics.Px(6),
        };
        box.SetCornerRadiusAll(metrics.Px(4));
        banner.AddThemeStyleboxOverride("panel", box);

        var label = new Label {
            Text = text,
            HorizontalAlignment = alignment,
            VerticalAlignment = VerticalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.Word,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        label.AddThemeFontOverride("font", UiThemeFactory.BoldFont);
        label.AddThemeColorOverride("font_color", primary ? UiPalette.AccentStrong : UiPalette.TextPrimary);
        label.AddThemeFontSizeOverride("font_size", metrics.TitleFontSize);
        banner.AddChild(label);
        return banner;
    }

    // ---------------------------------------------------------------- buttons

    /// <summary>
    /// Standard action button: Primary (solid amber signal, dark text) or Secondary (dark slate with
    /// hairline border and amber left accent bar on hover).
    /// </summary>
    public static Button MakeButton(UiTextureCache? textures, UiMetrics metrics, string text, bool primary = false) {
        var button = new Button {
            Text = text,
            CustomMinimumSize = new Vector2(0, metrics.Px(ButtonHeightDesign)),
            FocusMode = Control.FocusModeEnum.All,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
            Alignment = HorizontalAlignment.Center,
        };
        ApplyButtonSkin(button, textures, metrics, primary);
        return button;
    }

    /// <summary>Subtle ghost button for Back / Close / secondary actions.</summary>
    public static Button MakeGhostButton(UiMetrics metrics, string text, HorizontalAlignment alignment = HorizontalAlignment.Center) {
        var button = new Button {
            Text = text,
            CustomMinimumSize = new Vector2(0, metrics.Px(42)),
            FocusMode = Control.FocusModeEnum.All,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
            Alignment = alignment,
        };
        ApplyGhostButtonSkin(button, metrics);
        return button;
    }

    /// <summary>Left-aligned main-menu / drawer navigation button with a strong active accent rail.</summary>
    public static Button MakeNavButton(UiMetrics metrics, string text, bool primary = false) {
        var button = new Button {
            Text = text,
            CustomMinimumSize = new Vector2(0, metrics.Px(primary ? 58 : 50)),
            FocusMode = Control.FocusModeEnum.All,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
            Alignment = HorizontalAlignment.Left,
        };
        ApplyNavButtonSkin(button, metrics, primary);
        return button;
    }

    /// <summary>Underline-style tab button for Options / Vehicle Detail tabs.</summary>
    public static Button MakeTabButton(UiMetrics metrics, string text, ButtonGroup? group = null) {
        var button = new Button {
            Text = text,
            ToggleMode = true,
            ButtonGroup = group,
            CustomMinimumSize = new Vector2(0, metrics.Px(44)),
            FocusMode = Control.FocusModeEnum.All,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
            Alignment = HorizontalAlignment.Center,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        ApplyTabSkin(button, metrics);
        return button;
    }

    /// <summary>Applies Primary (amber) or Secondary (slate) button styles.</summary>
    public static void ApplyButtonSkin(Button button, UiTextureCache? textures, UiMetrics metrics, bool primary) {
        _ = textures;
        int radius = metrics.Px(ButtonRadiusDesign);
        int border = Mathf.Max(1, metrics.Px(1));

        StyleBoxFlat normal;
        StyleBoxFlat hover;
        StyleBoxFlat pressed;
        Color fontNormal;
        Color fontHover;
        Color fontPressed;

        if (primary) {
            normal = MakeFlatButtonBox(metrics, UiPalette.Accent, UiPalette.Accent, border, radius);
            hover = MakeFlatButtonBox(metrics, UiPalette.AccentStrong, UiPalette.AccentStrong, border, radius);
            pressed = MakeFlatButtonBox(metrics, UiPalette.AccentPressed, UiPalette.AccentPressed, border, radius);
            fontNormal = UiPalette.TextOnAccent;
            fontHover = UiPalette.TextOnAccent;
            fontPressed = UiPalette.TextOnAccent;
            button.AddThemeFontOverride("font", UiThemeFactory.BoldFont);
        } else {
            normal = MakeFlatButtonBox(metrics, UiPalette.ButtonNormal, UiPalette.BorderStrong, border, radius);
            hover = MakeFlatButtonBox(metrics, UiPalette.ButtonHover, UiPalette.AccentBorder, border, radius);
            hover.BorderWidthLeft = Mathf.Max(3, metrics.Px(3));
            hover.BorderColor = UiPalette.Accent;
            pressed = MakeFlatButtonBox(metrics, UiPalette.Accent, UiPalette.AccentStrong, border, radius);
            fontNormal = UiPalette.TextPrimary;
            fontHover = UiPalette.TextPrimary;
            fontPressed = UiPalette.TextOnAccent;
        }

        StyleBoxFlat disabled = MakeFlatButtonBox(metrics, UiPalette.ButtonDisabled, UiPalette.BorderSubtle, border, radius);
        StyleBoxFlat focus = MakeFocusBox(metrics, radius);

        button.AddThemeStyleboxOverride("normal", normal);
        button.AddThemeStyleboxOverride("hover", hover);
        button.AddThemeStyleboxOverride("pressed", pressed);
        button.AddThemeStyleboxOverride("hover_pressed",
            MakeFlatButtonBox(metrics, UiPalette.AccentStrong, UiPalette.AccentStrong, border, radius));
        button.AddThemeStyleboxOverride("focus", focus);
        button.AddThemeStyleboxOverride("disabled", disabled);

        button.AddThemeColorOverride("font_color", fontNormal);
        button.AddThemeColorOverride("font_hover_color", fontHover);
        button.AddThemeColorOverride("font_pressed_color", fontPressed);
        button.AddThemeColorOverride("font_hover_pressed_color", UiPalette.TextOnAccent);
        button.AddThemeColorOverride("font_focus_color", fontNormal);
        button.AddThemeColorOverride("font_disabled_color", UiPalette.TextDisabled);
        button.AddThemeFontSizeOverride("font_size", metrics.BodyFontSize);
    }

    /// <summary>Applies Ghost button styling (transparent idle, slate hover).</summary>
    public static void ApplyGhostButtonSkin(Button button, UiMetrics metrics) {
        int radius = metrics.Px(ButtonRadiusDesign);
        int border = Mathf.Max(1, metrics.Px(1));

        var normal = MakeFlatButtonBox(metrics, Colors.Transparent, Colors.Transparent, 0, radius, padX: 14, padY: 8);
        var hover = MakeFlatButtonBox(metrics, UiPalette.SurfaceCardHover, UiPalette.BorderSubtle, border, radius, padX: 14, padY: 8);
        var pressed = MakeFlatButtonBox(metrics, UiPalette.SurfaceElevated, UiPalette.BorderStrong, border, radius, padX: 14, padY: 8);
        var disabled = MakeFlatButtonBox(metrics, Colors.Transparent, Colors.Transparent, 0, radius, padX: 14, padY: 8);

        button.AddThemeStyleboxOverride("normal", normal);
        button.AddThemeStyleboxOverride("hover", hover);
        button.AddThemeStyleboxOverride("pressed", pressed);
        button.AddThemeStyleboxOverride("focus", MakeFocusBox(metrics, radius));
        button.AddThemeStyleboxOverride("disabled", disabled);

        button.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        button.AddThemeColorOverride("font_hover_color", UiPalette.TextPrimary);
        button.AddThemeColorOverride("font_pressed_color", UiPalette.AccentStrong);
        button.AddThemeColorOverride("font_focus_color", UiPalette.TextPrimary);
        button.AddThemeColorOverride("font_disabled_color", UiPalette.TextDisabled);
        button.AddThemeFontSizeOverride("font_size", metrics.BodyFontSize);
    }

    /// <summary>Applies left-rail navigation styling for the main menu and pause drawer.</summary>
    public static void ApplyNavButtonSkin(Button button, UiMetrics metrics, bool primary) {
        int radius = metrics.Px(ButtonRadiusDesign);
        int padX = metrics.Px(20);
        int padY = metrics.Px(10);

        if (primary) {
            ApplyButtonSkin(button, null, metrics, primary: true);
            button.Alignment = HorizontalAlignment.Left;
            button.AddThemeFontSizeOverride("font_size", metrics.TitleFontSize);
            return;
        }

        var normal = new StyleBoxFlat {
            BgColor = UiPalette.WithAlpha(UiPalette.SurfaceCard, 0.72f),
            BorderColor = UiPalette.BorderSubtle,
            BorderWidthLeft = Mathf.Max(3, metrics.Px(3)),
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            ContentMarginLeft = padX,
            ContentMarginRight = padX,
            ContentMarginTop = padY,
            ContentMarginBottom = padY,
        };
        normal.SetCornerRadiusAll(radius);

        var hover = new StyleBoxFlat {
            BgColor = UiPalette.SurfaceCardHover,
            BorderColor = UiPalette.Accent,
            BorderWidthLeft = Mathf.Max(4, metrics.Px(4)),
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            ContentMarginLeft = padX + metrics.Px(4),
            ContentMarginRight = padX,
            ContentMarginTop = padY,
            ContentMarginBottom = padY,
        };
        hover.SetCornerRadiusAll(radius);

        var pressed = new StyleBoxFlat {
            BgColor = UiPalette.AccentWash,
            BorderColor = UiPalette.AccentStrong,
            BorderWidthLeft = Mathf.Max(4, metrics.Px(4)),
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            ContentMarginLeft = padX + metrics.Px(4),
            ContentMarginRight = padX,
            ContentMarginTop = padY,
            ContentMarginBottom = padY,
        };
        pressed.SetCornerRadiusAll(radius);

        button.AddThemeStyleboxOverride("normal", normal);
        button.AddThemeStyleboxOverride("hover", hover);
        button.AddThemeStyleboxOverride("pressed", pressed);
        button.AddThemeStyleboxOverride("focus", MakeFocusBox(metrics, radius));
        button.AddThemeStyleboxOverride("disabled",
            MakeFlatButtonBox(metrics, UiPalette.ButtonDisabled, UiPalette.BorderSubtle, 1, radius));

        button.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        button.AddThemeColorOverride("font_hover_color", UiPalette.AccentStrong);
        button.AddThemeColorOverride("font_pressed_color", UiPalette.AccentStrong);
        button.AddThemeColorOverride("font_focus_color", UiPalette.AccentStrong);
        button.AddThemeColorOverride("font_disabled_color", UiPalette.TextDisabled);
        button.AddThemeFontSizeOverride("font_size", metrics.BodyFontSize);
    }

    /// <summary>Applies clean underline-tab styling (bottom 3px amber bar when active).</summary>
    public static void ApplyTabSkin(Button button, UiMetrics metrics) {
        int padX = metrics.Px(16);
        int padY = metrics.Px(8);
        int bar = Mathf.Max(3, metrics.Px(3));
        int thin = Mathf.Max(1, metrics.Px(1));

        var normal = new StyleBoxFlat {
            BgColor = Colors.Transparent,
            BorderColor = UiPalette.BorderDivider,
            BorderWidthBottom = thin,
            ContentMarginLeft = padX,
            ContentMarginRight = padX,
            ContentMarginTop = padY,
            ContentMarginBottom = padY,
        };

        var hover = new StyleBoxFlat {
            BgColor = UiPalette.WithAlpha(UiPalette.SurfaceCard, 0.7f),
            BorderColor = UiPalette.BorderStrong,
            BorderWidthBottom = bar,
            ContentMarginLeft = padX,
            ContentMarginRight = padX,
            ContentMarginTop = padY,
            ContentMarginBottom = padY,
        };

        var active = new StyleBoxFlat {
            BgColor = UiPalette.AccentWash,
            BorderColor = UiPalette.Accent,
            BorderWidthBottom = bar,
            ContentMarginLeft = padX,
            ContentMarginRight = padX,
            ContentMarginTop = padY,
            ContentMarginBottom = padY,
        };
        active.CornerRadiusTopLeft = metrics.Px(4);
        active.CornerRadiusTopRight = metrics.Px(4);

        button.AddThemeStyleboxOverride("normal", normal);
        button.AddThemeStyleboxOverride("hover", hover);
        button.AddThemeStyleboxOverride("pressed", active);
        button.AddThemeStyleboxOverride("hover_pressed", active);
        button.AddThemeStyleboxOverride("focus", MakeFocusBox(metrics, metrics.Px(4)));
        button.AddThemeFontOverride("font", UiThemeFactory.BoldFont);
        button.AddThemeFontSizeOverride("font_size", metrics.BodyFontSize);
        button.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        button.AddThemeColorOverride("font_hover_color", UiPalette.TextPrimary);
        button.AddThemeColorOverride("font_pressed_color", UiPalette.AccentStrong);
        button.AddThemeColorOverride("font_hover_pressed_color", UiPalette.AccentStrong);
        button.AddThemeColorOverride("font_focus_color", UiPalette.TextPrimary);
    }

    // ---------------------------------------------------------------- badges, keycaps & captions

    /// <summary>Small caption label for panel footers and hints.</summary>
    public static Label MakeCaption(UiMetrics metrics, string text, bool strong = false) {
        var label = new Label {
            Text = text,
            AutowrapMode = TextServer.AutowrapMode.Word,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        label.AddThemeFontSizeOverride("font_size", metrics.SmallFontSize);
        label.AddThemeColorOverride("font_color", strong ? UiPalette.Accent : UiPalette.TextSecondary);
        if (strong) {
            label.AddThemeFontOverride("font", UiThemeFactory.BoldFont);
        }
        return label;
    }

    /// <summary>Compact tinted pill badge (route number, powertrain type, restart tag, rank).</summary>
    public static PanelContainer MakeBadge(UiMetrics metrics, string text, Color accent, bool filled = false) {
        var pill = new PanelContainer {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        var box = new StyleBoxFlat {
            BgColor = filled ? accent : UiPalette.WithAlpha(accent, 0.16f),
            BorderColor = filled ? accent : UiPalette.WithAlpha(accent, 0.55f),
            ContentMarginLeft = metrics.Px(8),
            ContentMarginRight = metrics.Px(8),
            ContentMarginTop = metrics.Px(2),
            ContentMarginBottom = metrics.Px(2),
        };
        box.SetBorderWidthAll(Mathf.Max(1, metrics.Px(1)));
        box.SetCornerRadiusAll(metrics.Px(4));
        pill.AddThemeStyleboxOverride("panel", box);

        var label = new Label {
            Text = text,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.Off,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        label.AddThemeFontOverride("font", UiThemeFactory.BoldTabularFont);
        label.AddThemeFontSizeOverride("font_size", metrics.MicroFontSize);
        label.AddThemeColorOverride("font_color", filled ? UiPalette.TextOnAccent : accent);
        pill.AddChild(label);
        return pill;
    }

    /// <summary>Keycap badge + caption pair (e.g. <c>[ESC] Back</c>).</summary>
    public static HBoxContainer MakeKeycapHint(UiMetrics metrics, string keyText, string captionText,
        out Label captionLabel) {
        var row = new HBoxContainer {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        row.AddThemeConstantOverride("separation", metrics.Px(8));

        var cap = new PanelContainer {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        var box = new StyleBoxFlat {
            BgColor = UiPalette.SurfaceCard,
            BorderColor = UiPalette.BorderStrong,
            BorderWidthLeft = 1,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = Mathf.Max(2, metrics.Px(2)),
            ContentMarginLeft = metrics.Px(7),
            ContentMarginRight = metrics.Px(7),
            ContentMarginTop = metrics.Px(2),
            ContentMarginBottom = metrics.Px(2),
        };
        box.SetCornerRadiusAll(metrics.Px(4));
        cap.AddThemeStyleboxOverride("panel", box);

        var keyLabel = new Label {
            Text = keyText,
            AutowrapMode = TextServer.AutowrapMode.Off,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        keyLabel.AddThemeFontOverride("font", UiThemeFactory.BoldTabularFont);
        keyLabel.AddThemeFontSizeOverride("font_size", metrics.MicroFontSize);
        keyLabel.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        cap.AddChild(keyLabel);
        row.AddChild(cap);

        captionLabel = new Label {
            Text = captionText,
            AutowrapMode = TextServer.AutowrapMode.Off,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        captionLabel.AddThemeFontSizeOverride("font_size", metrics.SmallFontSize);
        captionLabel.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        row.AddChild(captionLabel);
        return row;
    }

    /// <summary>
    /// Brand image (original <c>/material/ui/brand_/brand.mat</c>) shown when available; returns
    /// <c>null</c> otherwise.
    /// </summary>
    public static TextureRect? TryMakeBrand(UiTextureCache? textures, UiMetrics metrics, float heightDesign) {
        Texture2D? texture = textures?.LoadMaterialTexture(BrandMaterial);
        if (texture == null) {
            return null;
        }
        return new TextureRect {
            Texture = texture,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            CustomMinimumSize = new Vector2(0, metrics.Px(heightDesign)),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
    }

    /// <summary>
    /// Plays a subtle 0.16s fade-in transition on windowed runs; skipped in headless mode so
    /// automated tests observe settled state immediately.
    /// </summary>
    public static void AnimateFadeIn(Control target, float duration = 0.16f) {
        if (target == null || !target.IsInsideTree() || DisplayServer.GetName() == "headless") {
            return;
        }
        target.Modulate = new Color(1f, 1f, 1f, 0f);
        Tween tween = target.CreateTween();
        tween.SetTrans(Tween.TransitionType.Cubic).SetEase(Tween.EaseType.Out);
        tween.TweenProperty(target, "modulate:a", 1f, duration);
    }

    // ---------------------------------------------------------------- internals

    static StyleBoxFlat MakePanelBox(UiMetrics metrics, Color fill, Color border, bool accentTop) {
        int borderPx = Mathf.Max(1, metrics.Px(1));
        var flat = new StyleBoxFlat {
            BgColor = fill,
            BorderColor = border,
            BorderWidthLeft = borderPx,
            BorderWidthRight = borderPx,
            BorderWidthBottom = borderPx,
            BorderWidthTop = accentTop ? Mathf.Max(2, metrics.Px(2)) : borderPx,
            ShadowColor = UiPalette.Shadow,
            ShadowSize = metrics.Px(22),
            ShadowOffset = new Vector2(0, metrics.Px(8)),
        };
        if (accentTop) {
            // Subtle crisp top highlight border; full perimeter uses BorderColor in StyleBoxFlat,
            // so keep perimeter subtle and draw a dedicated hairline bar only if needed.
            flat.BorderWidthTop = borderPx;
        }
        flat.SetCornerRadiusAll(metrics.Px(PanelRadiusDesign));
        int pad = metrics.Px(PanelPaddingDesign);
        flat.ContentMarginLeft = pad;
        flat.ContentMarginRight = pad;
        flat.ContentMarginTop = pad;
        flat.ContentMarginBottom = pad;
        return flat;
    }

    static StyleBoxFlat MakeFocusBox(UiMetrics metrics, int radius) {
        var focus = new StyleBoxFlat {
            BgColor = Colors.Transparent,
            DrawCenter = false,
            BorderColor = UiPalette.AccentStrong,
        };
        focus.SetBorderWidthAll(Mathf.Max(2, metrics.Px(2)));
        focus.SetCornerRadiusAll(radius);
        return focus;
    }

    static StyleBoxFlat MakeFlatButtonBox(UiMetrics metrics, Color fill, Color border, int borderWidth, int radius,
        int padX = 18, int padY = 8) {
        var box = new StyleBoxFlat {
            BgColor = fill,
            BorderColor = border,
            ContentMarginLeft = metrics.Px(padX),
            ContentMarginRight = metrics.Px(padX),
            ContentMarginTop = metrics.Px(padY),
            ContentMarginBottom = metrics.Px(padY),
        };
        if (borderWidth > 0) {
            box.SetBorderWidthAll(borderWidth);
        }
        if (radius > 0) {
            box.SetCornerRadiusAll(radius);
        }
        return box;
    }
}

