using System;
using Godot;

namespace BusDriver.UI;

/// <summary>
/// Builds the local Transit Cockpit <see cref="Theme"/> in code. Assigned only to <see cref="UiRoot"/>
/// and standalone gameplay overlays; <c>gui/theme/custom</c> is never touched so the debug console,
/// map editor and vehicle debug dashboard retain their independent styling.
///
/// <para><b>Typography.</b> Loads <c>NotoSans-Regular.ttf</c> + <c>NotoSansSC-Regular.otf</c> from
/// raw bytes (no import step) and derives <see cref="FontVariation"/> instances for semi-bold
/// emphasis and tabular numerals (<c>tnum</c>) without adding extra CJK font files.</para>
/// </summary>
public static class UiThemeFactory {
    /// <summary>Latin/Greek/Cyrillic base font (SIL OFL).</summary>
    public const string LatinFontPath = "res://assets/ui/fonts/NotoSans-Regular.ttf";

    /// <summary>CJK subset fallback font (SIL OFL).</summary>
    public const string CjkFontPath = "res://assets/ui/fonts/NotoSansSC-Regular.otf";

    static readonly string[] LatinSystemFontNames = { "Noto Sans", "Segoe UI", "Arial" };
    static readonly string[] CjkSystemFontNames =
        { "Noto Sans SC", "Microsoft YaHei UI", "Microsoft YaHei", "SimSun", "Noto Sans CJK SC" };

    // Cached raw font assets so rebuilding the theme on viewport resize is fast and zero-I/O.
    static Font? s_cachedBaseFont;
    static Font? s_cachedBoldFont;
    static Font? s_cachedTabularFont;
    static Font? s_cachedBoldTabularFont;
    static bool s_fontsInitialized;

    /// <summary>True when the previous <see cref="Build"/> loaded the Latin font from its asset file.</summary>
    public static bool LastBuildLatinFontLoaded { get; private set; }

    /// <summary>True when the previous <see cref="Build"/> loaded the CJK font from its asset file.</summary>
    public static bool LastBuildCjkFontLoaded { get; private set; }

    /// <summary>True when the previous <see cref="Build"/> had to fall back to a <see cref="SystemFont"/>.</summary>
    public static bool LastBuildUsedSystemFallback { get; private set; }

    /// <summary>Semi-bold variation of the active UI font (populated by <see cref="Build"/>).</summary>
    public static Font BoldFont => s_cachedBoldFont ?? s_cachedBaseFont ?? ThemeDB.FallbackFont;

    /// <summary>Tabular-numeral variation of the active UI font for aligned scores/timetables.</summary>
    public static Font TabularFont => s_cachedTabularFont ?? s_cachedBaseFont ?? ThemeDB.FallbackFont;

    /// <summary>Semi-bold tabular-numeral variation for hero readouts.</summary>
    public static Font BoldTabularFont => s_cachedBoldTabularFont ?? BoldFont;

    /// <summary>Builds the complete UI theme for the given metrics snapshot.</summary>
    public static Theme Build(UiMetrics metrics) {
        ArgumentNullException.ThrowIfNull(metrics);

        EnsureFontsLoaded();
        Font resolvedLatin = s_cachedBaseFont ?? ThemeDB.FallbackFont;

        var theme = new Theme {
            DefaultFont = resolvedLatin,
            DefaultFontSize = metrics.BodyFontSize,
        };

        BuildFonts(theme, metrics);
        BuildButtons(theme, metrics);
        BuildPanels(theme, metrics);
        BuildInputs(theme, metrics);
        BuildSlidersAndBars(theme, metrics);
        BuildScrollbars(theme, metrics);
        BuildVariations(theme, metrics);
        BuildContainers(theme, metrics);
        return theme;
    }

    // ---------------------------------------------------------------- fonts

    static void EnsureFontsLoaded() {
        if (s_fontsInitialized && s_cachedBaseFont != null) {
            return;
        }

        LastBuildLatinFontLoaded = false;
        LastBuildCjkFontLoaded = false;
        LastBuildUsedSystemFallback = false;

        Font? latin = LoadFontAsset(LatinFontPath, "Latin/Greek/Cyrillic", out bool latinLoaded);
        LastBuildLatinFontLoaded = latinLoaded;
        Font? cjk = LoadFontAsset(CjkFontPath, "CJK", out bool cjkLoaded);
        LastBuildCjkFontLoaded = cjkLoaded;

        if (latin == null) {
            latin = CreateSystemFont(LatinSystemFontNames) ?? ThemeDB.FallbackFont;
            LastBuildUsedSystemFallback = true;
            GD.PushWarning($"[ui] '{LatinFontPath}' unavailable; using a system font for the UI. " +
                           "Rendering will differ between machines.");
        }

        Font resolvedLatin = latin ?? new SystemFont { AllowSystemFallback = true };
        if (cjk != null && !ReferenceEquals(cjk, resolvedLatin)) {
            resolvedLatin.Fallbacks = new Godot.Collections.Array<Font> { cjk };
        }

        s_cachedBaseFont = resolvedLatin;
        s_cachedBoldFont = MakeVariation(resolvedLatin, embolden: 0.28f, tabular: false);
        s_cachedTabularFont = MakeVariation(resolvedLatin, embolden: 0f, tabular: true);
        s_cachedBoldTabularFont = MakeVariation(resolvedLatin, embolden: 0.28f, tabular: true);
        s_fontsInitialized = true;
    }

    static Font MakeVariation(Font baseFont, float embolden, bool tabular) {
        try {
            var variation = new FontVariation {
                BaseFont = baseFont,
                VariationEmbolden = embolden,
            };
            if (tabular) {
                var features = new Godot.Collections.Dictionary {
                    ["tnum"] = 1,
                };
                variation.OpentypeFeatures = features;
            }
            return variation;
        } catch (Exception) {
            return baseFont;
        }
    }

    static Font? LoadFontAsset(string resPath, string role, out bool loaded) {
        loaded = false;
        // In an exported build, imported assets keep only their imported form: the raw .ttf/.otf is
        // not packed, so FileAccess.FileExists() is false while ResourceLoader.Exists() is true (the
        // import remap still resolves the path). Check both before giving up.
        bool rawExists = Godot.FileAccess.FileExists(resPath);
        bool importedExists = ResourceLoader.Exists(resPath);
        if (!rawExists && !importedExists) {
            GD.PushWarning($"[ui] Font asset '{resPath}' ({role}) not found; the UI will use a system " +
                           "font fallback for that role.");
            return null;
        }

        if (rawExists) {
            try {
                byte[]? bytes = Godot.FileAccess.GetFileAsBytes(resPath);
                if (bytes is { Length: > 0 }) {
                    var font = new FontFile {
                        Data = bytes,
                        AllowSystemFallback = true,
                    };
                    loaded = true;
                    return font;
                }
            } catch (Exception e) {
                GD.PushWarning($"[ui] Font '{resPath}' raw-byte load failed ({e.Message}); trying GD.Load.");
            }
        }

        if (importedExists) {
            try {
                FontFile? imported = ResourceLoader.Load<FontFile>(resPath);
                if (imported != null) {
                    imported.AllowSystemFallback = true;
                    loaded = true;
                    return imported;
                }
            } catch (Exception e) {
                GD.PushWarning($"[ui] Font '{resPath}' GD.Load failed ({e.Message}).");
            }
        }

        GD.PushWarning($"[ui] Font '{resPath}' ({role}) could not be loaded; falling back to a system font.");
        return null;
    }

    static Font? CreateSystemFont(string[] names) {
        try {
            return new SystemFont {
                FontNames = names,
                AllowSystemFallback = true,
            };
        } catch (Exception e) {
            GD.PushWarning($"[ui] SystemFont creation failed ({e.Message}).");
            return null;
        }
    }

    // ---------------------------------------------------------------- theme sections

    static void BuildFonts(Theme theme, UiMetrics metrics) {
        theme.SetColor("font_color", "Label", UiPalette.TextPrimary);
        theme.SetFontSize("font_size", "Label", metrics.BodyFontSize);
        theme.SetColor("font_shadow_color", "Label", Colors.Transparent);
        theme.SetConstant("line_spacing", "Label", metrics.Px(3));

        theme.SetColor("default_color", "RichTextLabel", UiPalette.TextPrimary);
        theme.SetFontSize("normal_font_size", "RichTextLabel", metrics.BodyFontSize);
        theme.SetFontSize("bold_font_size", "RichTextLabel", metrics.BodyFontSize);
        theme.SetFontSize("italics_font_size", "RichTextLabel", metrics.BodyFontSize);
        theme.SetFontSize("mono_font_size", "RichTextLabel", metrics.BodyFontSize);
        theme.SetFont("bold_font", "RichTextLabel", BoldFont);
        theme.SetConstant("line_separation", "RichTextLabel", metrics.Px(4));
    }

    static void BuildButtons(Theme theme, UiMetrics metrics) {
        int radius = metrics.Px(6);
        int border = Mathf.Max(1, metrics.Px(1));
        int padX = metrics.Px(18);
        int padY = metrics.Px(10);

        theme.SetFontSize("font_size", "Button", metrics.BodyFontSize);
        theme.SetColor("font_color", "Button", UiPalette.TextPrimary);
        theme.SetColor("font_hover_color", "Button", UiPalette.TextPrimary);
        theme.SetColor("font_pressed_color", "Button", UiPalette.TextOnAccent);
        theme.SetColor("font_hover_pressed_color", "Button", UiPalette.TextOnAccent);
        theme.SetColor("font_focus_color", "Button", UiPalette.TextPrimary);
        theme.SetColor("font_disabled_color", "Button", UiPalette.TextDisabled);
        theme.SetConstant("outline_size", "Button", 0);

        StyleBoxFlat normal = Box(UiPalette.ButtonNormal, UiPalette.BorderStrong, border, radius, padX, padY);
        StyleBoxFlat hover = Box(UiPalette.ButtonHover, UiPalette.AccentBorder, border, radius, padX, padY);
        StyleBoxFlat pressed = Box(UiPalette.Accent, UiPalette.AccentStrong, border, radius, padX, padY);
        StyleBoxFlat disabled = Box(UiPalette.ButtonDisabled, UiPalette.BorderSubtle, border, radius, padX, padY);

        var focus = new StyleBoxFlat {
            BgColor = Colors.Transparent,
            DrawCenter = false,
            BorderColor = UiPalette.AccentStrong,
        };
        focus.SetBorderWidthAll(Mathf.Max(2, metrics.Px(2)));
        focus.SetCornerRadiusAll(radius);

        theme.SetStylebox("normal", "Button", normal);
        theme.SetStylebox("hover", "Button", hover);
        theme.SetStylebox("pressed", "Button", pressed);
        theme.SetStylebox("hover_pressed", "Button",
            Box(UiPalette.AccentStrong, UiPalette.AccentStrong, border, radius, padX, padY));
        theme.SetStylebox("disabled", "Button", disabled);
        theme.SetStylebox("focus", "Button", focus);

        // OptionButton inherits Button visually with slightly tighter padding and dropdown arrow tint.
        theme.SetFontSize("font_size", "OptionButton", metrics.BodyFontSize);
        theme.SetColor("font_color", "OptionButton", UiPalette.TextPrimary);
        theme.SetColor("font_hover_color", "OptionButton", UiPalette.TextPrimary);
        theme.SetColor("font_pressed_color", "OptionButton", UiPalette.TextPrimary);
        theme.SetColor("font_focus_color", "OptionButton", UiPalette.TextPrimary);
        theme.SetColor("font_disabled_color", "OptionButton", UiPalette.TextDisabled);
        theme.SetStylebox("normal", "OptionButton",
            Box(UiPalette.SurfaceInset, UiPalette.BorderStrong, border, radius, metrics.Px(14), metrics.Px(8)));
        theme.SetStylebox("hover", "OptionButton",
            Box(UiPalette.SurfaceCard, UiPalette.AccentBorder, border, radius, metrics.Px(14), metrics.Px(8)));
        theme.SetStylebox("pressed", "OptionButton",
            Box(UiPalette.SurfaceElevated, UiPalette.Accent, border, radius, metrics.Px(14), metrics.Px(8)));
        theme.SetStylebox("focus", "OptionButton", focus);
        theme.SetStylebox("disabled", "OptionButton", disabled);

        // PopupMenu (dropdown list for OptionButton).
        StyleBoxFlat popupBox = Box(UiPalette.SurfacePanelSolid, UiPalette.BorderStrong, border,
            metrics.Px(8), metrics.Px(6), metrics.Px(6));
        popupBox.ShadowColor = UiPalette.Shadow;
        popupBox.ShadowSize = metrics.Px(12);
        theme.SetStylebox("panel", "PopupMenu", popupBox);
        theme.SetStylebox("hover", "PopupMenu",
            Box(UiPalette.AccentWash, UiPalette.AccentBorder, border, metrics.Px(4), metrics.Px(10), metrics.Px(6)));
        theme.SetFontSize("font_size", "PopupMenu", metrics.BodyFontSize);
        theme.SetColor("font_color", "PopupMenu", UiPalette.TextPrimary);
        theme.SetColor("font_hover_color", "PopupMenu", UiPalette.AccentStrong);
        theme.SetColor("font_disabled_color", "PopupMenu", UiPalette.TextDisabled);
        theme.SetColor("font_separator_color", "PopupMenu", UiPalette.TextMuted);
    }

    static void BuildPanels(Theme theme, UiMetrics metrics) {
        int radius = metrics.Px(10);
        int border = Mathf.Max(1, metrics.Px(1));

        StyleBoxFlat panel = Box(UiPalette.SurfacePanel, UiPalette.BorderSubtle, border, radius,
            metrics.Px(24), metrics.Px(20));
        panel.ShadowColor = UiPalette.Shadow;
        panel.ShadowSize = metrics.Px(18);
        panel.ShadowOffset = new Vector2(0, metrics.Px(6));
        theme.SetStylebox("panel", "Panel", panel);
        theme.SetStylebox("panel", "PanelContainer", panel);

        StyleBoxFlat popup = Box(UiPalette.SurfacePanelSolid, UiPalette.BorderStrong, border,
            metrics.Px(8), metrics.Px(14), metrics.Px(12));
        popup.ShadowColor = UiPalette.Shadow;
        popup.ShadowSize = metrics.Px(14);
        theme.SetStylebox("panel", "PopupPanel", popup);

        int line = Mathf.Max(1, metrics.Px(1));
        theme.SetStylebox("separator", "HSeparator", Line(UiPalette.BorderDivider, line, horizontal: true));
        theme.SetStylebox("separator", "VSeparator", Line(UiPalette.BorderDivider, line, horizontal: false));
        theme.SetConstant("separation", "HSeparator", metrics.Px(8));
        theme.SetConstant("separation", "VSeparator", metrics.Px(8));
    }

    static void BuildInputs(Theme theme, UiMetrics metrics) {
        int radius = metrics.Px(6);
        int border = Mathf.Max(1, metrics.Px(1));
        int padX = metrics.Px(14);
        int padY = metrics.Px(9);

        theme.SetFontSize("font_size", "LineEdit", metrics.BodyFontSize);
        theme.SetColor("font_color", "LineEdit", UiPalette.TextPrimary);
        theme.SetColor("font_placeholder_color", "LineEdit", UiPalette.TextMuted);
        theme.SetColor("font_uneditable_color", "LineEdit", UiPalette.TextDisabled);
        theme.SetColor("caret_color", "LineEdit", UiPalette.Accent);
        theme.SetColor("selection_color", "LineEdit", UiPalette.AccentWash);
        theme.SetColor("clear_button_color", "LineEdit", UiPalette.TextSecondary);
        theme.SetColor("clear_button_color_pressed", "LineEdit", UiPalette.Accent);

        theme.SetStylebox("normal", "LineEdit",
            Box(UiPalette.SurfaceInset, UiPalette.BorderStrong, border, radius, padX, padY));
        theme.SetStylebox("focus", "LineEdit",
            Box(UiPalette.SurfaceInset, UiPalette.Accent, Mathf.Max(2, metrics.Px(2)), radius, padX, padY));
        theme.SetStylebox("read_only", "LineEdit",
            Box(UiPalette.ButtonDisabled, UiPalette.BorderSubtle, border, radius, padX, padY));
    }

    static void BuildSlidersAndBars(Theme theme, UiMetrics metrics) {
        int trackH = Mathf.Max(3, metrics.Px(4));
        int radius = Mathf.Max(2, metrics.Px(3));

        var track = new StyleBoxFlat {
            BgColor = UiPalette.Track,
            ContentMarginTop = trackH,
            ContentMarginBottom = trackH,
        };
        track.SetCornerRadiusAll(radius);

        var fill = new StyleBoxFlat {
            BgColor = UiPalette.Accent,
            ContentMarginTop = trackH,
            ContentMarginBottom = trackH,
        };
        fill.SetCornerRadiusAll(radius);

        var fillHover = new StyleBoxFlat {
            BgColor = UiPalette.AccentStrong,
            ContentMarginTop = trackH,
            ContentMarginBottom = trackH,
        };
        fillHover.SetCornerRadiusAll(radius);

        theme.SetStylebox("slider", "HSlider", track);
        theme.SetStylebox("grabber_area", "HSlider", fill);
        theme.SetStylebox("grabber_area_highlight", "HSlider", fillHover);

        // ProgressBar
        var pbBg = new StyleBoxFlat {
            BgColor = UiPalette.Track,
            BorderColor = UiPalette.BorderSubtle,
        };
        pbBg.SetCornerRadiusAll(radius);
        var pbFill = new StyleBoxFlat {
            BgColor = UiPalette.Accent,
        };
        pbFill.SetCornerRadiusAll(radius);
        theme.SetStylebox("background", "ProgressBar", pbBg);
        theme.SetStylebox("fill", "ProgressBar", pbFill);
        theme.SetColor("font_color", "ProgressBar", UiPalette.TextPrimary);
        theme.SetFontSize("font_size", "ProgressBar", metrics.SmallFontSize);
    }

    static void BuildScrollbars(Theme theme, UiMetrics metrics) {
        int radius = Mathf.Max(2, metrics.Px(4));
        int pad = Mathf.Max(2, metrics.Px(3));

        var rail = new StyleBoxFlat {
            BgColor = UiPalette.WithAlpha(UiPalette.SurfaceInset, 0.55f),
            ContentMarginLeft = pad,
            ContentMarginRight = pad,
            ContentMarginTop = pad,
            ContentMarginBottom = pad,
        };
        rail.SetCornerRadiusAll(radius);

        var grabber = new StyleBoxFlat { BgColor = UiPalette.BorderStrong };
        grabber.SetCornerRadiusAll(radius);
        var grabberHover = new StyleBoxFlat { BgColor = UiPalette.TextMuted };
        grabberHover.SetCornerRadiusAll(radius);
        var grabberPressed = new StyleBoxFlat { BgColor = UiPalette.Accent };
        grabberPressed.SetCornerRadiusAll(radius);

        foreach (string barType in new[] { "VScrollBar", "HScrollBar" }) {
            theme.SetStylebox("scroll", barType, rail);
            theme.SetStylebox("scroll_focus", barType, rail);
            theme.SetStylebox("grabber", barType, grabber);
            theme.SetStylebox("grabber_highlight", barType, grabberHover);
            theme.SetStylebox("grabber_pressed", barType, grabberPressed);
        }
    }

    static void BuildVariations(Theme theme, UiMetrics metrics) {
        // HeroNumber: prominent display scores & hero titles.
        theme.SetTypeVariation("HeroNumber", "Label");
        theme.SetFont("font", "HeroNumber", BoldTabularFont);
        theme.SetFontSize("font_size", "HeroNumber", metrics.HeroFontSize);
        theme.SetColor("font_color", "HeroNumber", UiPalette.Accent);

        // MenuTitle: screen headings.
        theme.SetTypeVariation("MenuTitle", "Label");
        theme.SetFont("font", "MenuTitle", BoldFont);
        theme.SetFontSize("font_size", "MenuTitle", metrics.HeadingFontSize);
        theme.SetColor("font_color", "MenuTitle", UiPalette.TextPrimary);

        // MenuSubtitle: secondary section heading.
        theme.SetTypeVariation("MenuSubtitle", "Label");
        theme.SetFont("font", "MenuSubtitle", BoldFont);
        theme.SetFontSize("font_size", "MenuSubtitle", metrics.TitleFontSize);
        theme.SetColor("font_color", "MenuSubtitle", UiPalette.TextPrimary);

        // SmallLabel: captions / metadata / hints.
        theme.SetTypeVariation("SmallLabel", "Label");
        theme.SetFontSize("font_size", "SmallLabel", metrics.SmallFontSize);
        theme.SetColor("font_color", "SmallLabel", UiPalette.TextSecondary);

        // MicroLabel: compact pills / keycaps.
        theme.SetTypeVariation("MicroLabel", "Label");
        theme.SetFont("font", "MicroLabel", TabularFont);
        theme.SetFontSize("font_size", "MicroLabel", metrics.MicroFontSize);
        theme.SetColor("font_color", "MicroLabel", UiPalette.TextMuted);

        // HudLabel: in-game HUD text.
        theme.SetTypeVariation("HudLabel", "Label");
        theme.SetFontSize("font_size", "HudLabel", metrics.BodyFontSize);
        theme.SetColor("font_color", "HudLabel", UiPalette.TextPrimary);
        theme.SetColor("font_outline_color", "HudLabel", UiPalette.SurfaceInset);

        // HudNumber: numeric readouts (tabular figures).
        theme.SetTypeVariation("HudNumber", "Label");
        theme.SetFont("font", "HudNumber", BoldTabularFont);
        theme.SetFontSize("font_size", "HudNumber", metrics.TitleFontSize);
        theme.SetColor("font_color", "HudNumber", UiPalette.TextPrimary);

        // Semantic text variations.
        theme.SetTypeVariation("DangerText", "Label");
        theme.SetFontSize("font_size", "DangerText", metrics.BodyFontSize);
        theme.SetColor("font_color", "DangerText", UiPalette.Danger);

        theme.SetTypeVariation("SuccessText", "Label");
        theme.SetFontSize("font_size", "SuccessText", metrics.BodyFontSize);
        theme.SetColor("font_color", "SuccessText", UiPalette.Success);

        theme.SetTypeVariation("AccentText", "Label");
        theme.SetFont("font", "AccentText", BoldFont);
        theme.SetFontSize("font_size", "AccentText", metrics.BodyFontSize);
        theme.SetColor("font_color", "AccentText", UiPalette.Accent);
    }

    static void BuildContainers(Theme theme, UiMetrics metrics) {
        theme.SetConstant("separation", "VBoxContainer", metrics.Px(14));
        theme.SetConstant("separation", "HBoxContainer", metrics.Px(12));
        theme.SetConstant("separation", "GridContainer", metrics.Px(10));
        theme.SetConstant("h_separation", "GridContainer", metrics.Px(12));
        theme.SetConstant("v_separation", "GridContainer", metrics.Px(10));

        int margin = metrics.Px(20);
        theme.SetConstant("margin_left", "MarginContainer", margin);
        theme.SetConstant("margin_right", "MarginContainer", margin);
        theme.SetConstant("margin_top", "MarginContainer", margin);
        theme.SetConstant("margin_bottom", "MarginContainer", margin);
    }

    // ---------------------------------------------------------------- stylebox helpers

    internal static StyleBoxFlat Box(Color background, Color borderColor, int borderWidth, int radius, int padX,
        int padY) {
        var box = new StyleBoxFlat {
            BgColor = background,
            BorderColor = borderColor,
            ContentMarginLeft = padX,
            ContentMarginRight = padX,
            ContentMarginTop = padY,
            ContentMarginBottom = padY,
        };
        if (borderWidth > 0) {
            box.SetBorderWidthAll(borderWidth);
        }
        if (radius > 0) {
            box.SetCornerRadiusAll(radius);
        }
        return box;
    }

    static StyleBoxLine Line(Color color, int thickness, bool horizontal) => new() {
        Color = color,
        Thickness = thickness,
        Vertical = !horizontal,
    };
}
