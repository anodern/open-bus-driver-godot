using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BusDriver.Core.Ui.Classic;
using Godot;

namespace BusDriver.UI.Classic {
    /// <summary>One interactive unit of a classic window: a button, a slider or (for message boxes) an
    /// input line. The entity keeps the original class/id/name; the view owns focus/press state.
    /// </summary>
    public sealed class ClassicControl {
        internal ClassicControl(ClassicUiEntity entity, ClassicUiRect area, bool isSlider) {
            Entity = entity;
            Id = entity.GetInt("id", 0);
            Name = entity.Get("name");
            Area = area;
            IsSlider = isSlider;
            string action = Name.Length > 0 ? Name : Id.ToString(CultureInfo.InvariantCulture);
            ActionKey = action;
            Focusable = !entity.ClassName.Contains("no_focus", StringComparison.Ordinal) &&
                        (entity.ClassName.Contains("button", StringComparison.Ordinal) || isSlider ||
                         entity.ClassName.Contains("inputline", StringComparison.Ordinal));
        }

        public ClassicUiEntity Entity { get; }
        public int Id { get; }
        public string Name { get; }
        public string ActionKey { get; }
        public ClassicUiRect Area { get; set; }
        public bool IsSlider { get; }
        public bool Focusable { get; set; }

        /// <summary>
        /// Optional navigation group. Directional keys stay inside the same non-empty group so the
        /// mission list and its header buttons can keep independent focus like the original.
        /// </summary>
        public string NavigationGroup { get; set; } = string.Empty;

        /// <summary>Optional per-instance look override (mission cards select normal/not-played/gold).</summary>
        public string LookTemplateOverride { get; set; } = string.Empty;
        public ClassicButtonState State { get; set; } = ClassicButtonState.Normal;
        public float SliderFraction { get; set; }
        public bool Selected { get; set; }

        public override string ToString() => $"{Name}#{Id} ({Entity.ClassName}, {State})";
    }

    /// <summary>
    /// Generic renderer/controller for the original window scripts. It builds the original view
    /// tree into the flat draw list used by <see cref="ClassicWindowCanvas"/> and keeps a focus ring
    /// over every focusable button/slider. Screen-specific behaviour (which look a tab uses, what a
    /// value means) is supplied by the owner through <see cref="Activated"/>,
    /// <see cref="SliderDragged"/> and <see cref="ValueOverride"/>.
    ///
    /// <para>Multiple documents are rendered in order. This is how the options screen combines the
    /// shared shell (<c>options_menu.sii</c>) with one page script (<c>options/display_menu.sii</c>).
    /// </para>
    /// </summary>
    public sealed class ClassicWindowView {
        static readonly HashSet<string> AlwaysHidden = new(StringComparer.OrdinalIgnoreCase) {
            "Shadow",
        };

        readonly IReadOnlyList<ClassicUiDocument> _documents;
        readonly ClassicUiTemplateSet _templates;
        readonly ClassicUiTokens _tokens;
        readonly ClassicUiAssets _assets;
        readonly List<ClassicControl> _controls = new();
        readonly List<ClassicControl> _focusable = new();
        readonly Dictionary<string, ClassicControl> _controlsByUnit = new(StringComparer.Ordinal);
        readonly HashSet<string> _hiddenNames = new(AlwaysHidden, StringComparer.OrdinalIgnoreCase);
        readonly HashSet<ClassicUiEntity> _hiddenEntities = new();
        readonly Dictionary<ClassicUiEntity, ClassicEntityAnimation> _animations = new();
        readonly Func<ClassicUiEntity, bool>? _controlFilter;
        readonly IReadOnlyDictionary<ClassicUiEntity, ClassicUiRect>? _areaOverrides;

        public ClassicWindowView(IReadOnlyList<ClassicUiDocument> documents,
            ClassicUiTemplateSet templates, ClassicUiTokens tokens, ClassicUiAssets assets,
            Func<ClassicUiEntity, bool>? controlFilter = null,
            IReadOnlyDictionary<ClassicUiEntity, ClassicUiRect>? areaOverrides = null) {
            _documents = documents;
            _templates = templates;
            _tokens = tokens;
            _assets = assets;
            _controlFilter = controlFilter;
            _areaOverrides = areaOverrides;

            foreach (ClassicUiDocument document in documents) {
                foreach (ClassicUiEntity root in document.Roots) {
                    CollectControls(root);
                }
            }

            _controls.Sort(CompareControls);
            _focusable.Sort(CompareControls);
            FocusFirst();
            RefreshStates();
        }

        public IReadOnlyList<ClassicControl> Controls => _controls;
        public IReadOnlyList<ClassicControl> FocusableControls => _focusable;
        public int FocusIndex { get; private set; } = -1;
        public int PressedIndex { get; private set; } = -1;
        public string LastAction { get; private set; } = string.Empty;
        public bool Enabled { get; private set; } = true;
        public bool Dirty { get; private set; } = true;

        /// <summary>
        /// Runtime per-entity animation state used by the original intro/loading windows: a subtree
        /// offset (the slide-ins), an alpha multiplier (fade layers), a hidden flag and a text
        /// override (the colour-tinted fade images). States are optional; an entity without an
        /// entry renders exactly as before.
        /// </summary>
        public sealed class ClassicEntityAnimation {
            public float OffsetX;
            public float OffsetY;
            public float Alpha = 1f;
            public bool Hidden;
            public string? TextOverride;
            /// <summary>Optional draw-order override for this entity and its subtree.</summary>
            public int? LayerOverride;
        }

        /// <summary>Returns (creating on first use) the animation state of <paramref name="entity"/>.</summary>
        public ClassicEntityAnimation Animate(ClassicUiEntity entity) {
            if (!_animations.TryGetValue(entity, out ClassicEntityAnimation animation)) {
                animation = new ClassicEntityAnimation();
                _animations[entity] = animation;
            }

            return animation;
        }

        /// <summary>True when <paramref name="entity"/> has runtime animation state.</summary>
        public bool TryGetAnimation(ClassicUiEntity entity, out ClassicEntityAnimation animation) =>
            _animations.TryGetValue(entity, out animation!);

        /// <summary>Drops every runtime animation state (the static window is restored).</summary>
        public void ClearAnimations() => _animations.Clear();

        /// <summary>Maps an entity to replacement label text (raw, before token expansion).</summary>
        public Func<ClassicUiEntity, string?>? ValueOverride { get; set; }

        /// <summary>Additional names to skip while rendering (for example a menu's banner shadow).</summary>
        public ISet<string> HiddenNames => _hiddenNames;

        /// <summary>Entities to skip; reference-based because composed documents reuse unit names.</summary>
        public ISet<ClassicUiEntity> HiddenEntities => _hiddenEntities;

        public ClassicControl? FocusedControl =>
            FocusIndex >= 0 && FocusIndex < _focusable.Count ? _focusable[FocusIndex] : null;

        public IReadOnlyList<ClassicControl> ControlsOf(ClassicUiDocument document) {
            // Compare entity references, not unit names: different documents in the same
            // composition reuse .entityN names, so names alone would mix shell and page controls.
            var entities = new HashSet<ClassicUiEntity>(document.Units.Values);
            return _controls.Where(control => entities.Contains(control.Entity)).ToList();
        }

        public event Action<ClassicControl>? Activated;
        public event Action<ClassicControl, float>? SliderDragged;
        public event Action? BackRequested;

        public void Invalidate() {
            Dirty = true;
        }

        public void SetEnabled(bool enabled) {
            Enabled = enabled;
            if (!enabled) {
                PressedIndex = -1;
            }

            RefreshStates();
        }

        // ---------------------------------------------------------------- building

        public List<ClassicDrawCommand> BuildCommands() {
            var commands = new List<ClassicDrawCommand>();
            foreach (ClassicUiDocument document in _documents) {
                foreach (ClassicUiEntity root in document.Roots) {
                    Walk(root, commands);
                }
            }

            Dirty = false;
            return commands;
        }

        void Walk(ClassicUiEntity entity, List<ClassicDrawCommand> commands) {
            Walk(entity, commands, 0f, 0f, 1f);
        }

        /// <summary>
        /// Walks the view tree, accumulating the runtime animation of each ancestor: a group's
        /// <see cref="ClassicEntityAnimation.OffsetX"/>/<see cref="ClassicEntityAnimation.OffsetY"/>
        /// shifts the whole subtree and its <see cref="ClassicEntityAnimation.Alpha"/> multiplies the
        /// subtree alpha (the original intro/loading slide-ins and fade layers work exactly this way).
        /// </summary>
        void Walk(ClassicUiEntity entity, List<ClassicDrawCommand> commands, float offsetX, float offsetY,
            float alpha) {
            if (_hiddenEntities.Contains(entity) || _hiddenNames.Contains(entity.Get("name")) ||
                _hiddenNames.Contains(entity.UnitName)) {
                return;
            }

            _animations.TryGetValue(entity, out ClassicEntityAnimation? animation);
            if (animation?.Hidden == true) {
                return;
            }

            float subtreeAlpha = alpha * (animation?.Alpha ?? 1f);
            if (subtreeAlpha <= 0.001f) {
                return;
            }

            float subtreeX = offsetX + (animation?.OffsetX ?? 0f);
            float subtreeY = offsetY + (animation?.OffsetY ?? 0f);

            string className = entity.ClassName;
            if (className == "ui::window" || className == "ui::group") {
                foreach (ClassicUiEntity child in SortByLayer(entity.Children)) {
                    Walk(child, commands, subtreeX, subtreeY, subtreeAlpha);
                }

                return;
            }

            if (className == "ui::portal") {
                // The HUD message strip portals to /ui/scroll.sii. The rendered text lives in the
                // painter (the portal itself has no static children), but the authored rectangle
                // still fixes the clipping window and draw layer.
                ClassicUiRect portalArea = ResolveArea(entity);
                commands.Add(ClassicDrawCommand.ScrollText(new ClassicDrawRect(
                    portalArea.Left + offsetX,
                    ClassicWindowCanvas.CanvasHeight - portalArea.Top + offsetY,
                    portalArea.Width, portalArea.Height)));
                return;
            }

            if (className == "ui_map_overlay") {
                // The original HUD's live minimap layer. Only the authored rectangle is stored in
                // the draw list; the canvas paints the current route/bus marker from its data
                // source, so the map can follow the bus without rebuilding the window.
                ClassicUiRect mapArea = ResolveArea(entity);
                commands.Add(ClassicDrawCommand.MiniMap(new ClassicDrawRect(mapArea.Left,
                    ClassicWindowCanvas.CanvasHeight - mapArea.Top, mapArea.Width, mapArea.Height)));
                return;
            }

            if (className == "ui_gauge") {
                AddGauge(commands, entity, subtreeX, subtreeY);
                return;
            }

            ClassicUiRect area = ResolveArea(entity);
            if (className == "ui::frame_common") {
                AddFrame(commands, entity, area, subtreeX, subtreeY, subtreeAlpha);
                return;
            }

            if (className == "ui::text") {
                string pml = _tokens.Resolve(RawText(entity, "text"));
                if (pml.Length > 0) {
                    // The brake/Jerk needle is a ui::text image whose arrow atlas is taller than
                    // its 16x48 marker; clip it so it cannot paint over the panel's outer frame.
                    bool clip = entity.GetInt("id", 0) == 210;
                    AddLayout(commands, pml, area, subtreeX, subtreeY, subtreeAlpha,
                        clip ? area : null);
                }

                return;
            }

            if (className == "ui::slider_common" || className == "ui::slider") {
                AddSlider(commands, entity, area, subtreeX, subtreeY, subtreeAlpha);
                return;
            }

            if (className.Contains("button", StringComparison.Ordinal)) {
                AddButton(commands, entity, area, subtreeX, subtreeY, subtreeAlpha);
                return;
            }

            if (className == "ui::text_common") {
                AddTextCommon(commands, entity, area, subtreeX, subtreeY, subtreeAlpha);
                return;
            }

            if (className == "ui::inputline_common") {
                AddInputLine(commands, entity, area, subtreeX, subtreeY, subtreeAlpha);
            }
        }

        /// <summary>Raw text of a text entity, honouring a runtime animation override.</summary>
        string RawText(ClassicUiEntity entity, string field) {
            if (_animations.TryGetValue(entity, out ClassicEntityAnimation? animation) &&
                animation.TextOverride != null) {
                return animation.TextOverride;
            }

            return ValueOverride?.Invoke(entity) ?? entity.Get(field);
        }

        void AddFrame(List<ClassicDrawCommand> commands, ClassicUiEntity entity, ClassicUiRect area,
            float offsetX = 0f, float offsetY = 0f, float alpha = 1f) {
            ClassicUiTemplate? template = _templates.Get(entity.Get("look_template"));
            string pml = ClassicUiFramePml.Build(template, area.Width, area.Height);
            if (pml.Length > 0) {
                AddLayout(commands, pml, area, offsetX, offsetY, alpha);
            }
        }

        /// <summary>
        /// Draws a <c>ui_gauge</c> needle. The authored <c>min</c>/<c>max</c> are the needle angle
        /// limits (degrees around the vertical), <c>range</c> is the full-scale value and the live
        /// value comes from the owner (or the authored default). The face itself is a separate
        /// <c>ui::text</c> unit; this only emits the rotated needle texture.
        ///
        /// <para>The 16x128 arrow atlas is drawn at half the authored face height, with its
        /// <c>xref_pos</c>/<c>yref_pos</c> pixel placed on the dial's lower-left reference point.
        /// Only the bright 15%..60% band of the atlas is the actual needle; the transparent tail
        /// below <c>yref_pos</c> is left out so the needle cannot paint over the dial's outer
        /// frame. The whole command is clipped to the face rectangle as a final guard.</para>
        /// </summary>
        void AddGauge(List<ClassicDrawCommand> commands, ClassicUiEntity entity, float offsetX, float offsetY) {
            string material = entity.Get("material");
            if (material.Length == 0 || !_assets.TryGetSize(material, out int texW, out int texH) ||
                texW <= 0 || texH <= 0) {
                return;
            }

            float range = entity.GetFloat("range", 0f);
            float value = entity.GetFloat("value", 0f);
            string? live = ValueOverride?.Invoke(entity);
            if (!string.IsNullOrWhiteSpace(live) &&
                float.TryParse(live, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)) {
                value = parsed;
            }

            float ratio = range > 0f ? Math.Clamp(value / range, 0f, 1f) : 0f;
            float minAngle = entity.GetFloat("min", 0f);
            float maxAngle = entity.GetFloat("max", 0f);
            float angle = minAngle + (maxAngle - minAngle) * ratio;

            ClassicUiRect area = ResolveArea(entity);
            float screenTop = ClassicWindowCanvas.CanvasHeight - area.Top;
            // Only the upper 45% of the atlas is the needle; the rest is the transparent tail.
            float sourceTop = texH * 0.15f;
            float sourceHeight = texH * 0.45f;
            float sourceBottom = sourceTop + sourceHeight;
            float needleHeight = area.Height * 0.5f;
            float scale = needleHeight / sourceHeight;
            float referenceY = entity.GetFloat("yref_pos", sourceBottom);

            float pivotX = area.Left + area.Width * 0.5f + offsetX;
            float pivotY = screenTop + area.Height - (referenceY - sourceBottom) * scale + offsetY;
            var destination = new ClassicDrawRect(pivotX - texW * scale * 0.5f,
                pivotY - needleHeight, texW * scale, needleHeight);
            var source = new ClassicDrawRect(0f, sourceTop, texW, sourceHeight);
            ClassicDrawCommand command = ClassicDrawCommand.RotatedImage(
                destination, material, source, new ClassicUiColor(255, 255, 255, 255),
                pivotX, pivotY, angle);
            commands.Add(command.WithClip(new ClassicDrawRect(area.Left + offsetX, screenTop + offsetY,
                area.Width, area.Height)));
        }

        void AddTextCommon(List<ClassicDrawCommand> commands, ClassicUiEntity entity, ClassicUiRect area,
            float offsetX = 0f, float offsetY = 0f, float alpha = 1f) {
            // The original barrel readouts are single-digit slots cropped from a vertical digit
            // strip. The ported HUD renders the digit with the bitmap number font inside the
            // authored cell; the score/total cells already have their own dark background painted
            // by the surrounding TextOverlay, so only the digit is added there.
            int barrelId = entity.GetInt("id", 0);
            if (entity.Get("look_template") == "txt.6") {
                bool scoreSlot = barrelId is >= 2100 and <= 2130 && (barrelId - 2100) % 10 == 0;
                bool totalSlot = barrelId is >= 2200 and <= 2240 && (barrelId - 2200) % 10 == 0;
                bool distanceSlot = barrelId is 2000 or 2010 or 2020 && IsInsideNamedGroup(entity, "map");
                if (scoreSlot || totalSlot || distanceSlot) {
                    string digit = RawText(entity, "value") ?? string.Empty;
                    if (digit.Length > 0) {
                        if (distanceSlot) {
                            AddLayout(commands,
                                $"<img src=/material/ui/white.mat width={area.Width:0.###} height={area.Height:0.###} color=FFFFFFFF>",
                                area, offsetX, offsetY, alpha);
                        }

                        AddLayout(commands,
                            _tokens.Resolve(
                                "<align hstyle=center vstyle=center><font face=/font/number.font spacing=1>" +
                                "<color value=@@hud_barrel_font_clr@@>" + digit +
                                "</font></align>"), area, offsetX, offsetY, alpha);
                    }

                    return;
                }
            }

            string look = entity.Get("look_template");
            ClassicUiTemplate? template = ResolveTextTemplate(look);
            string value = _tokens.Resolve(RawText(entity, "value"));
            IReadOnlyList<string> args = ClassicUiValue.SplitArgs(value);
            string pml = template != null
                ? _tokens.Resolve(ClassicUiText.ApplyTemplate(template.Get("text"), args))
                : string.Empty;
            if (pml.Length == 0) {
                pml = value;
            }

            if (pml.Length > 0) {
                bool clip = string.Equals(entity.Get("name"), "ScaledMessage", StringComparison.Ordinal);
                AddLayout(commands, pml, area, offsetX, offsetY, alpha, clip ? area : null);
            }
        }

        /// <summary>
        /// Input lines use the <c>inp.N</c> template's <c>style</c> field with a <c>%s</c> value
        /// placeholder (the text templates use <c>%0..N</c>; the inputline template does not carry a
        /// <c>text</c> field). The result screen uses these for the editable high-score name.
        /// </summary>
        void AddInputLine(List<ClassicDrawCommand> commands, ClassicUiEntity entity, ClassicUiRect area,
            float offsetX = 0f, float offsetY = 0f, float alpha = 1f) {
            ClassicUiTemplate? template = _templates.Get(entity.Get("look_template"));
            string style = template?.Get("style") ?? string.Empty;
            if (style.Length == 0) {
                AddTextCommon(commands, entity, area, offsetX, offsetY, alpha);
                return;
            }

            string value = RawText(entity, "value");
            string pml = _tokens.Resolve(style.Replace("%s", value, StringComparison.Ordinal));
            if (pml.Length > 0) {
                AddLayout(commands, pml, area, offsetX, offsetY, alpha);
            }
        }

        void AddButton(List<ClassicDrawCommand> commands, ClassicUiEntity entity, ClassicUiRect area,
            float offsetX = 0f, float offsetY = 0f, float alpha = 1f) {
            _controlsByUnit.TryGetValue(entity.UnitName, out ClassicControl? control);
            if (control == null) {
                return;
            }

            string field = control.State switch {
                ClassicButtonState.Focused => FocusField(entity, control),
                ClassicButtonState.Pressed => "p_pml",
                ClassicButtonState.Disabled => "d_pml",
                _ => "n_pml",
            };

            // A few original buttons carry their own state PML instead of a look template (the
            // mission tier labels are the common case). Prefer that data before the template.
            string pmlTemplate = entity.Get(field);
            if (pmlTemplate.Length == 0) {
                pmlTemplate = entity.Get("n_pml");
            }

            if (pmlTemplate.Length == 0) {
                ClassicUiTemplate? template = ResolveButtonTemplate(entity, control);
                if (template == null) {
                    return;
                }

                pmlTemplate = template.Get(FirstNonEmpty(template, field, "n_pml", "s_pml", "p_pml"));
            }

            if (pmlTemplate.Length == 0) {
                return;
            }

            if (control.Selected || control.State is ClassicButtonState.Focused or ClassicButtonState.Pressed) {
                // The handler paints the first background fill with the selection colour and keeps
                // the white highlight bands; selected tabs/cards and keyboard focus share it.
                pmlTemplate = _tokens.ApplySelectedBackground(pmlTemplate);
            }

            string rawValue = ValueOverride?.Invoke(entity) ?? entity.Get("value");
            bool leftArrow = entity.Get("name").Contains("Left", StringComparison.OrdinalIgnoreCase);
            if (leftArrow && (rawValue == "<" || IsArrow(entity, rawValue))) {
                // A literal "<" substituted into PML would be read as a tag. VERBATIM keeps the
                // left-arrow glyph as text while the surrounding template still renders normally.
                rawValue = "<VERBATIM><</VERBATIM>";
            } else if (IsArrow(entity, rawValue)) {
                rawValue = ">";
            }

            string value = _tokens.Resolve(rawValue);
            IReadOnlyList<string> args = ClassicUiValue.SplitArgs(value);
            string pml = _tokens.Resolve(ClassicUiText.ApplyTemplate(pmlTemplate, args));
            if (pml.Length > 0) {
                AddLayout(commands, pml, area, offsetX, offsetY, alpha);
            }
        }

        static string FocusField(ClassicUiEntity entity, ClassicControl control) {
            // Mission cards use s_pml as a compact icon-only pressed look; the focused card keeps
            // the title/white bands from s2_pml.
            string look = control.LookTemplateOverride.Length > 0
                ? control.LookTemplateOverride
                : entity.Get("look_template");
            if (control.Selected || IsMissionCardLook(look)) {
                return "s2_pml";
            }

            return "s_pml";
        }

        static bool IsMissionCardLook(string look) =>
            string.Equals(look, "btn.2", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(look, "btn.10", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(look, "btn.11", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(look, "btn.14", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(look, "btn.15", StringComparison.OrdinalIgnoreCase);

        void AddSlider(List<ClassicDrawCommand> commands, ClassicUiEntity entity, ClassicUiRect area,
            float offsetX = 0f, float offsetY = 0f, float alpha = 1f) {
            _controlsByUnit.TryGetValue(entity.UnitName, out ClassicControl? control);
            ClassicUiTemplate? template = _templates.Get(entity.Get("look_template"));
            if (template == null) {
                template = _templates.Get("sld.0");
            }

            if (template == null || control == null) {
                return;
            }

            float margin = template.GetInt("margin_horiz", 1);
            float track = Math.Max(0f, area.Width - margin * 2f);
            string background = template.Get("n_background_horiz");
            if (background.Length > 0) {
                string pml = _tokens.Resolve(ClassicUiText.ApplyTemplate(background,
                    new[] { track.ToString("0.###", CultureInfo.InvariantCulture) }));
                AddLayout(commands, "<align vstyle=center>" + pml + "</align>", area, offsetX, offsetY, alpha);
            }

            string knobField = control.State switch {
                ClassicButtonState.Pressed => "p_pml_horiz",
                ClassicButtonState.Focused => "s_pml_horiz",
                _ => "n_pml_horiz",
            };
            string knob = template.Get(FirstNonEmpty(template, knobField, "n_pml_horiz", "s_pml_horiz",
                "p_pml_horiz"));
            if (knob.Length == 0) {
                return;
            }

            string src = FirstImageSource(knob);
            float knobWidth = 16f;
            if (src.Length > 0 && _assets.TryGetSize(src, out int textureWidth, out _)) {
                knobWidth = textureWidth;
            }

            float fraction = Math.Clamp(control.SliderFraction, 0f, 1f);
            float x = margin + fraction * Math.Max(0f, area.Width - knobWidth - margin * 2f);
            string offset = "<align vstyle=center><offset hshift=" +
                            x.ToString("0.###", CultureInfo.InvariantCulture) + ">";
            AddLayout(commands, offset + knob + "</align>", area, offsetX, offsetY, alpha);
        }

        void AddLayout(List<ClassicDrawCommand> commands, string pml, ClassicUiRect area,
            float offsetX = 0f, float offsetY = 0f, float alpha = 1f, ClassicUiRect? clipArea = null) {
            List<ClassicDrawCommand> block = ClassicPmlLayout.Build(new ClassicPmlRequest {
                Pml = pml,
                Area = area,
                DefaultFontPath = $"/font/{_tokens.Encoding}/middle.font",
                Textures = _assets,
                Fonts = _assets,
            });
            ClassicDrawRect? clip = clipArea is { } clipRect
                ? new ClassicDrawRect(clipRect.Left + offsetX,
                    ClassicWindowCanvas.CanvasHeight - clipRect.Top + offsetY,
                    clipRect.Width, clipRect.Height)
                : null;

            foreach (ClassicDrawCommand command in block) {
                if (command.Kind == ClassicDrawKind.Image &&
                    command.TexturePath.EndsWith("/ban_edge.mat", StringComparison.OrdinalIgnoreCase)) {
                    continue;
                }

                ClassicDrawCommand output = alpha >= 0.999f &&
                                            Math.Abs(offsetX) < 0.01f && Math.Abs(offsetY) < 0.01f
                    ? command
                    : command.Translated(offsetX, offsetY).WithAlpha(alpha);
                if (clip is { } screenClip) {
                    output = output.WithClip(screenClip);
                }

                commands.Add(output);
            }
        }

        ClassicUiTemplate? ResolveTextTemplate(string look) {
            ClassicUiTemplate? template = _templates.Get(look);
            if (template == null && int.TryParse(look, NumberStyles.Integer, CultureInfo.InvariantCulture,
                    out int numeric)) {
                template = _templates.Get("txt." + numeric.ToString(CultureInfo.InvariantCulture));
            }

            return template ?? _templates.Get("txt.0");
        }

        ClassicUiTemplate? ResolveButtonTemplate(ClassicUiEntity entity, ClassicControl? control) {
            string look = control != null && control.LookTemplateOverride.Length > 0
                ? control.LookTemplateOverride
                : entity.Get("look_template");
            ClassicUiTemplate? template = _templates.Get(look);
            if (template != null) {
                return template;
            }

            if (entity.ClassName.Contains("no_focus", StringComparison.Ordinal)) {
                return _templates.Get("btn.6");
            }

            if (control != null && IsArrow(entity, entity.Get("value"))) {
                return _templates.Get("btn.6");
            }

            if (entity.ClassName == "ui::button_common") {
                return _templates.Get("btn.7");
            }

            return _templates.Get("btn.0");
        }

        static bool IsArrow(ClassicUiEntity entity, string value) =>
            entity.Get("name").Contains("Arrow", StringComparison.OrdinalIgnoreCase) &&
            value.Contains('|', StringComparison.Ordinal);

        // ---------------------------------------------------------------- input

        public bool HandleKey(Key key, bool shift) {
            switch (key) {
                case Key.Tab:
                    MoveFocusLinear(shift ? -1 : 1);
                    return true;
                case Key.Up:
                    MoveFocusDirectional(0, -1);
                    return true;
                case Key.Down:
                    MoveFocusDirectional(0, 1);
                    return true;
                case Key.Left:
                    MoveFocusDirectional(-1, 0);
                    return true;
                case Key.Right:
                    MoveFocusDirectional(1, 0);
                    return true;
                case Key.Enter:
                case Key.KpEnter:
                case Key.Space:
                    ActivateFocused();
                    return true;
                case Key.Escape:
                    BackRequested?.Invoke();
                    return true;
                default:
                    return false;
            }
        }

        public bool HandleMouseMove(Vector2 virtualPosition) {
            int hit = HitTest(virtualPosition);
            if (hit < 0) {
                return false;
            }

            ClassicControl control = _controls[hit];
            if (!control.Focusable) {
                return false;
            }

            int focus = _focusable.IndexOf(control);
            if (focus < 0 || focus == FocusIndex) {
                return false;
            }

            FocusIndex = focus;
            RefreshStates();
            return true;
        }

        public bool HandleMouseButton(bool down, Vector2 virtualPosition) {
            int hit = HitTest(virtualPosition);
            if (down) {
                if (hit < 0) {
                    return false;
                }

                ClassicControl control = _controls[hit];
                PressedIndex = hit;
                if (control.Focusable) {
                    FocusIndex = _focusable.IndexOf(control);
                }

                if (control.IsSlider) {
                    SliderDragged?.Invoke(control, HitFraction(control, virtualPosition));
                }

                RefreshStates();
                return true;
            }

            if (PressedIndex < 0) {
                return false;
            }

            int pressed = PressedIndex;
            PressedIndex = -1;
            ClassicControl pressedControl = _controls[pressed];
            if (hit == pressed) {
                Activate(pressedControl);
            } else {
                RefreshStates();
            }

            return true;
        }

        public bool HandleMouseDrag(Vector2 virtualPosition) {
            if (PressedIndex < 0) {
                return false;
            }

            ClassicControl control = _controls[PressedIndex];
            if (!control.IsSlider) {
                return false;
            }

            SliderDragged?.Invoke(control, HitFraction(control, virtualPosition));
            return true;
        }

        public void ActivateFocused() {
            if (FocusedControl != null) {
                Activate(FocusedControl);
            }
        }

        public bool ActivateControl(string unitName) {
            if (!_controlsByUnit.TryGetValue(unitName, out ClassicControl? control)) {
                return false;
            }

            Activate(control);
            return true;
        }

        public bool FocusUnit(string unitName) {
            if (!_controlsByUnit.TryGetValue(unitName, out ClassicControl? control) || !control.Focusable) {
                return false;
            }

            int index = _focusable.IndexOf(control);
            if (index < 0) {
                return false;
            }

            FocusIndex = index;
            RefreshStates();
            return true;
        }

        void FocusFirst() {
            FocusIndex = _focusable.Count > 0 ? 0 : -1;
        }

        void Activate(ClassicControl control) {
            if (!Enabled || control.State == ClassicButtonState.Disabled) {
                RefreshStates();
                return;
            }

            LastAction = control.ActionKey;
            Activated?.Invoke(control);
            RefreshStates();
        }

        void MoveFocusLinear(int delta) {
            if (_focusable.Count == 0) {
                return;
            }

            int index = FocusIndex < 0 ? 0 : (FocusIndex + delta + _focusable.Count) % _focusable.Count;
            FocusIndex = index;
            RefreshStates();
        }

        void MoveFocusDirectional(int dx, int dy) {
            if (_focusable.Count == 0) {
                return;
            }

            if (FocusIndex < 0) {
                FocusIndex = 0;
                RefreshStates();
                return;
            }

            string group = _focusable[FocusIndex].NavigationGroup;
            Vector2 origin = Center(_focusable[FocusIndex]);
            int best = -1;
            float bestScore = float.MaxValue;
            for (int i = 0; i < _focusable.Count; i++) {
                if (i == FocusIndex) {
                    continue;
                }

                if (group.Length > 0 &&
                    !string.Equals(_focusable[i].NavigationGroup, group, StringComparison.Ordinal)) {
                    continue;
                }

                Vector2 center = Center(_focusable[i]);
                float primary = (center.X - origin.X) * dx + (center.Y - origin.Y) * dy;
                if (primary <= 0.5f) {
                    continue;
                }

                float secondary = Math.Abs((center.X - origin.X) * dy) +
                                  Math.Abs((center.Y - origin.Y) * dx);
                float score = primary + secondary * 0.75f;
                if (score < bestScore) {
                    bestScore = score;
                    best = i;
                }
            }

            if (best < 0) {
                if (group.Length == 0) {
                    MoveFocusLinear(dx + dy > 0 ? 1 : -1);
                }

                return;
            }

            FocusIndex = best;
            RefreshStates();
        }

        void RefreshStates() {
            for (int i = 0; i < _controls.Count; i++) {
                ClassicControl control = _controls[i];
                int focus = _focusable.IndexOf(control);
                control.State = !Enabled
                    ? ClassicButtonState.Disabled
                    : i == PressedIndex
                        ? ClassicButtonState.Pressed
                        : focus >= 0 && focus == FocusIndex
                            ? ClassicButtonState.Focused
                            : ClassicButtonState.Normal;
            }

            Dirty = true;
        }

        int HitTest(Vector2 point) {
            for (int i = _controls.Count - 1; i >= 0; i--) {
                ClassicControl control = _controls[i];
                float top = ClassicWindowCanvas.CanvasHeight - control.Area.Top;
                if (point.X >= control.Area.Left && point.X <= control.Area.Right &&
                    point.Y >= top && point.Y <= top + control.Area.Height) {
                    return i;
                }
            }

            return -1;
        }

        static float HitFraction(ClassicControl control, Vector2 point) {
            float width = Math.Max(1f, control.Area.Width);
            return Math.Clamp((point.X - control.Area.Left) / width, 0f, 1f);
        }

        static Vector2 Center(ClassicControl control) {
            float top = ClassicWindowCanvas.CanvasHeight - control.Area.Top;
            return new Vector2(control.Area.Left + control.Area.Width / 2f, top + control.Area.Height / 2f);
        }

        // ---------------------------------------------------------------- collection

        void CollectControls(ClassicUiEntity entity) {
            string className = entity.ClassName;
            bool isButton = className.Contains("button", StringComparison.Ordinal);
            bool isSlider = className == "ui::slider_common" || className == "ui::slider";
            if ((isButton || isSlider) && (_controlFilter == null || _controlFilter(entity)) &&
                TryGetControlArea(entity, out ClassicUiRect area)) {
                var control = new ClassicControl(entity, area, isSlider);
                _controls.Add(control);
                _controlsByUnit[entity.UnitName] = control;
                if (control.Focusable) {
                    _focusable.Add(control);
                }
            }

            foreach (ClassicUiEntity child in entity.Children) {
                CollectControls(child);
            }
        }

        static int CompareControls(ClassicControl a, ClassicControl b) {
            int id = a.Id.CompareTo(b.Id);
            return id != 0 ? id : string.CompareOrdinal(a.Name, b.Name);
        }

        ClassicUiRect ResolveArea(ClassicUiEntity entity) {
            if (_areaOverrides != null && _areaOverrides.TryGetValue(entity, out ClassicUiRect overridden)) {
                return overridden;
            }

            if (entity.TryGetArea(out ClassicUiRect area)) {
                return area;
            }

            if (entity.TryGetCoords(out ClassicUiRect coords)) {
                return coords;
            }

            return new ClassicUiRect(0, 1024, 768, 0);
        }

        bool TryGetControlArea(ClassicUiEntity entity, out ClassicUiRect area) {
            if (_areaOverrides != null && _areaOverrides.TryGetValue(entity, out area)) {
                return true;
            }

            return entity.TryGetCoords(out area);
        }

        IEnumerable<ClassicUiEntity> SortByLayer(IReadOnlyList<ClassicUiEntity> children) =>
            children.OrderBy(EffectiveLayer);

        int EffectiveLayer(ClassicUiEntity entity) {
            // A group's draw order must follow the highest layer in its subtree, not just its own
            // layer: several option pages give a container layer 0 while its buttons are layer 1,
            // and the page background (a later sibling with layer 0) would otherwise paint over
            // them.
            int best = entity.GetInt("layer", -1);
            if (_animations.TryGetValue(entity, out ClassicEntityAnimation? animation) &&
                animation.LayerOverride.HasValue) {
                best = animation.LayerOverride.Value;
            }

            if (entity.ClassName == "ui::window" || entity.ClassName == "ui::group") {
                foreach (ClassicUiEntity child in entity.Children) {
                    best = Math.Max(best, EffectiveLayer(child));
                }
            }

            return best;
        }

        static bool IsInsideNamedGroup(ClassicUiEntity entity, string name) {
            for (ClassicUiEntity? current = entity; current != null; current = current.Parent) {
                if (string.Equals(current.Get("name"), name, StringComparison.Ordinal)) {
                    return true;
                }
            }

            return false;
        }

        static string FirstNonEmpty(ClassicUiTemplate template, params string[] fields) {
            foreach (string field in fields) {
                string value = template.Get(field);
                if (!string.IsNullOrWhiteSpace(value)) {
                    return field;
                }
            }

            return string.Empty;
        }

        static string FirstImageSource(string pml) {
            int index = pml.IndexOf("src=", StringComparison.OrdinalIgnoreCase);
            if (index < 0) {
                return string.Empty;
            }

            int start = index + 4;
            int end = start;
            while (end < pml.Length && !char.IsWhiteSpace(pml[end]) && pml[end] != '>') {
                end++;
            }

            return pml[start..end];
        }
    }
}
