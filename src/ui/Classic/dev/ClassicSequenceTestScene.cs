using System;
using System.Threading.Tasks;
using BusDriver.Core;
using BusDriver.Core.Ui.Classic;
using BusDriver.Game;
using BusDriver.UI.Loading;
using Godot;

namespace BusDriver.UI.Classic {
    /// <summary>
    /// Headless self-test for the two data-driven original screen animations added on top of the
    /// classic UI backend: the startup intro (<c>/ui/intro.sii</c>) and the loading screen
    /// (<c>/ui/loading.sii</c>).
    ///
    /// <para>Run with <c>--headless --fixed-fps 60</c> and
    /// <c>BUSDRIVER_CLASSIC_SEQUENCE_SELFTEST=1</c>. The views expose <c>Tick(dt)</c> so the checks
    /// are deterministic and do not depend on wall-clock frames. Output:
    /// <c>ClassicSequenceTest PASS (N checks)</c> (exit 0) or <c>FAIL</c> (exit 1); without base data
    /// it prints SKIP and exits 0.</para>
    /// </summary>
    public partial class ClassicSequenceTestScene : Control {
        public const string SelftestEnv = "BUSDRIVER_CLASSIC_SEQUENCE_SELFTEST";
        const string CaptureEnv = "BUSDRIVER_CLASSIC_SEQUENCE_CAPTURE";
        const string CaptureStageEnv = "BUSDRIVER_CLASSIC_SEQUENCE_STAGE";
        const string CaptureFramesEnv = "BUSDRIVER_CLASSIC_SEQUENCE_CAPTURE_FRAMES";

        readonly System.Collections.Generic.List<string> _failures = new();
        int _checks;
        int _introFinishedEvents;
        bool _finished;
        string? _capturePath;
        string _captureStage = "title";
        int _captureFrame = 30;

        /// <inheritdoc />
        public override void _Ready() {
            ProcessMode = ProcessModeEnum.Always;
            SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            MouseFilter = MouseFilterEnum.Ignore;
            _capturePath = Trimmed(CaptureEnv);
            _captureStage = (Trimmed(CaptureStageEnv) ?? "title").ToLowerInvariant();
            _captureFrame = ParseInt(Trimmed(CaptureFramesEnv), 30);
            GD.Print($"[classic-sequence] start selftest=" +
                     $"{System.Environment.GetEnvironmentVariable(SelftestEnv)} " +
                     $"headless={DisplayServer.GetName()}");
            if (System.Environment.GetEnvironmentVariable(SelftestEnv) != "1") {
                if (_capturePath != null) {
                    _ = CaptureAsync();
                    return;
                }

                GD.Print("[classic-sequence] preview mode: set BUSDRIVER_CLASSIC_SEQUENCE_SELFTEST=1 " +
                         "to run the checks");
                return;
            }

            _ = RunAsync();
        }

        /// <inheritdoc />
        public override void _Process(double delta) {
            if (_capturePath == null || _captured || _frames < _captureFrame) {
                _frames++;
                return;
            }

            _frames++;
            _captured = true;
            try {
                Image image = GetViewport().GetTexture().GetImage();
                Error error = image.SavePng(_capturePath);
                GD.Print(error == Error.Ok
                    ? $"[classic-sequence] capture saved: {_capturePath} " +
                      $"({image.GetWidth()}x{image.GetHeight()}, stage={_captureStage})"
                    : $"[classic-sequence] capture failed: {error}");
            } catch (Exception e) {
                GD.PushWarning($"[classic-sequence] capture failed: {e.Message}");
            }

            GetTree().Quit(0);
        }

        int _frames;
        bool _captured;

        async Task CaptureAsync() {
            await NextFramesAsync(2);
            if (DisplayServer.GetName().Equals("headless", StringComparison.OrdinalIgnoreCase)) {
                GD.Print("[classic-sequence] capture skipped: --headless has no viewport image");
                GetTree().Quit(0);
                return;
            }

            if (_captureStage.StartsWith("loading", StringComparison.Ordinal)) {
                ClassicLoadingSequenceView? view = ClassicLoadingSequenceView.TryCreate(seed: 1234);
                if (view == null) {
                    GD.Print("[classic-sequence] capture skipped: /ui/loading.sii unavailable");
                    GetTree().Quit(0);
                    return;
                }

                AddChild(view);
                view.ProcessMode = ProcessModeEnum.Disabled;
                view.Begin(2, 4);
                if (_captureStage == "loading-ready") {
                    view.Tick(0.75f);
                    view.SetReady();
                    view.Tick(0.2f);
                } else {
                    view.Tick(0.35f);
                }

                return;
            }

            ClassicIntroSequenceView? intro = ClassicIntroSequenceView.TryCreate();
            if (intro == null) {
                GD.Print("[classic-sequence] capture skipped: /ui/intro.sii unavailable");
                GetTree().Quit(0);
                return;
            }

            AddChild(intro);
            intro.ProcessMode = ProcessModeEnum.Disabled;
            intro.Start();
            switch (_captureStage) {
                case "rating":
                    intro.Tick(1.7f);
                    break;
                case "brand":
                    for (int i = 0; i < 12 && intro.Phase != ClassicIntroSequenceView.IntroPhase.SplashHold; i++) {
                        intro.Tick(2f);
                    }

                    break;
                case "splash":
                    for (int i = 0; i < 12 && intro.Phase != ClassicIntroSequenceView.IntroPhase.SplashHold; i++) {
                        intro.Tick(2f);
                    }

                    intro.Tick(0.2f);
                    break;
                case "splash-fade":
                    for (int i = 0; i < 12 && intro.Phase != ClassicIntroSequenceView.IntroPhase.SplashWhiteOut; i++) {
                        intro.Tick(2f);
                    }

                    intro.Tick(0.75f);
                    break;
                case "title-final":
                    for (int i = 0; i < 12 && intro.Phase != ClassicIntroSequenceView.IntroPhase.SplashHold; i++) {
                        intro.Tick(2f);
                    }

                    intro.Tick(2.1f);
                    intro.Tick(1.6f);
                    intro.Tick(2.1f);
                    intro.Tick(2.6f);
                    intro.Tick(0.3f);
                    break;
                case "menu":
                    for (int i = 0; i < 12 && intro.Phase != ClassicIntroSequenceView.IntroPhase.SplashHold; i++) {
                        intro.Tick(2f);
                    }

                    intro.Tick(2.1f);
                    intro.Tick(1.6f);
                    intro.Tick(2.1f);
                    intro.Tick(2.6f);
                    intro.Tick(2.1f);
                    intro.Tick(1.2f);
                    break;
                default:
                    // Final title assembly: splash covered, black bar in, title groups sliding.
                    for (int i = 0; i < 12 && intro.Phase != ClassicIntroSequenceView.IntroPhase.SplashHold; i++) {
                        intro.Tick(2f);
                    }

                    intro.Tick(2.1f);
                    intro.Tick(1.6f);
                    intro.Tick(2.1f);
                    intro.Tick(1.2f);
                    break;
            }
        }

        static string? Trimmed(string name) {
            string? value = System.Environment.GetEnvironmentVariable(name);
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        static int ParseInt(string? value, int fallback) =>
            int.TryParse(value, out int parsed) && parsed > 0 ? parsed : fallback;

        async Task RunAsync() {
            await NextFramesAsync(2);
            try {
                if (!GamePaths.Vfs.Exists(ClassicUiScreens.Intro) ||
                    !GamePaths.Vfs.Exists(ClassicUiScreens.Loading)) {
                    GD.Print("ClassicSequenceTest SKIP (no /ui/intro.sii or /ui/loading.sii in the VFS)");
                    Finish(skipped: true);
                    return;
                }

                CheckDrawCommandTransforms();
                CheckUiStyleLocalConfig();
                CheckMissionSelectCoordinates();
                CheckMissionSelectSlide();
                CheckMissionMapOrientation();
                CheckIntroSequence();
                CheckLoadingSequence();
                await CheckUiRootIntegrationAsync();
                await CheckOverlayIntegrationAsync();
            } catch (Exception e) {
                Fail($"unexpected exception: {e.GetType().Name}: {e.Message}");
            }

            Finish(skipped: false);
        }

        // ---------------------------------------------------------------- draw primitives

        void CheckDrawCommandTransforms() {
            var command = ClassicDrawCommand.Image(new ClassicDrawRect(10f, 20f, 30f, 40f), "/x.mat",
                default, ClassicUiColor.White, tile: false);
            ClassicDrawCommand moved = command.Translated(5f, -5f).WithAlpha(0.5f);
            Check("draw command translated x", Math.Abs(moved.Rect.Left - 15f) < 0.01f,
                moved.Rect.Left.ToString("0.##"));
            Check("draw command translated y", Math.Abs(moved.Rect.Top - 15f) < 0.01f,
                moved.Rect.Top.ToString("0.##"));
            Check("draw command alpha halved", moved.Color.A == 128, moved.Color.A.ToString());
            Check("draw command keeps size", Math.Abs(moved.Rect.Width - 30f) < 0.01f &&
                                             Math.Abs(moved.Rect.Height - 40f) < 0.01f);
        }

        // ---------------------------------------------------------------- ui style

        /// <summary>Classic is the default; the modern backend is a local-file/env opt-in.</summary>
        void CheckUiStyleLocalConfig() {
            Check("ui.local.cfg accepts style=modern",
                UiStyle.ParseStyle(new[] { "style=modern" }) == UiStyle.Modern);
            Check("ui.local.cfg accepts ui=classic",
                UiStyle.ParseStyle(new[] { "# comment", "ui=classic" }) == UiStyle.Classic);
            Check("ui.local.cfg accepts a bare modern line",
                UiStyle.ParseStyle(new[] { "\"modern\"" }) == UiStyle.Modern);
        }

        // ---------------------------------------------------------------- mission select audit
        /// <summary>
        /// The mission-selection page renders its panels at the authored <c>coords_*</c> and does not
        /// use runtime offsets today, so it cannot show the intro's double-offset bug. This check
        /// locks the conversion rule for the future slide-in: the original targets are absolute, and
        /// the tier row (id 10) has a non-zero authored left, so a raw target must never be assigned
        /// to <c>OffsetX</c> verbatim.
        /// </summary>
        void CheckMissionSelectCoordinates() {
            if (!GamePaths.Vfs.Exists(ClassicUiScreens.MissionSelection)) {
                GD.Print("[classic-sequence] mission_selection.sii unavailable; coordinate audit skipped");
                return;
            }

            ClassicUiDocument document = ClassicUiDocument.Load(ClassicUiScreens.MissionSelection);
            int audited = 0;
            foreach (int id in new[] { 10, 15, 20, 25, 30 }) {
                ClassicUiEntity? entity = ClassicSequenceSupport.FindById(document, id);
                if (entity == null || !entity.TryGetCoords(out ClassicUiRect coords)) {
                    continue;
                }

                audited++;
                float atDesign = ClassicSequenceSupport.AbsoluteLeftOffset(entity, coords.Left);
                Check($"mission select id {id} rests at its authored left",
                    Math.Abs(atDesign) < 0.01f, atDesign.ToString("0.##"));
                if (Math.Abs(coords.Left) > 0.5f) {
                    float rawZero = ClassicSequenceSupport.AbsoluteLeftOffset(entity, 0f);
                    Check($"mission select id {id} raw absolute 0 is not a zero offset",
                        Math.Abs(rawZero) > 0.5f, rawZero.ToString("0.##"));
                }
            }

            Check("mission select panels were audited", audited >= 3, audited.ToString());
        }

        // ---------------------------------------------------------------- mission select slide

        /// <summary>
        /// Drives the original enter/exit slide deterministically (the host ticks it once per frame in
        /// the real screen): panels start off their authored positions and return to them, and the
        /// deferred start/back action fires only after the 0.35 s exit.
        /// </summary>
        void CheckMissionSelectSlide() {
            if (!GamePaths.Vfs.Exists(ClassicUiScreens.MissionSelection)) {
                return;
            }

            if (!ClassicSequenceSupport.TryCreateContext(out ClassicUiTemplateSet templates,
                    out ClassicUiTokens tokens, out ClassicUiAssets assets)) {
                Check("mission select slide context", false);
                return;
            }

            var view = new ClassicMissionSelectView(templates, tokens, assets);
            view.Refresh();
            Check("mission select enter transition starts", view.IsPanelAnimating);
            Check("mission column enters from the bottom",
                Math.Abs(PanelOffsetOf(view, 10, true) - 378f) < 1f,
                PanelOffsetOf(view, 10, true).ToString("0.#"));
            Check("mission details enter from the left",
                Math.Abs(PanelOffsetOf(view, 30, false) + 400f) < 1f,
                PanelOffsetOf(view, 30, false).ToString("0.#"));
            Check("mission map enters with the details",
                Math.Abs(PanelOffsetOf(view, 35, false) + 400f) < 1f,
                PanelOffsetOf(view, 35, false).ToString("0.#"));

            view.Tick(0.2f);
            Check("enter transition is mid-flight after 0.2 s",
                PanelOffsetOf(view, 10, true) is > 1f and < 378f,
                PanelOffsetOf(view, 10, true).ToString("0.#"));

            view.Tick(0.2f);
            Check("enter transition settles on the authored positions",
                !view.IsPanelAnimating &&
                Math.Abs(PanelOffsetOf(view, 10, true)) < 0.5f &&
                Math.Abs(PanelOffsetOf(view, 30, false)) < 0.5f &&
                Math.Abs(PanelOffsetOf(view, 35, false)) < 0.5f,
                $"{PanelOffsetOf(view, 10, true):0.#}/{PanelOffsetOf(view, 30, false):0.#}/{PanelOffsetOf(view, 35, false):0.#}");

            int completed = 0;
            int chosen = 0;
            view.ExitAnimationCompleted += reason => completed = reason;
            view.MissionChosen += _ => chosen++;
            view.PlayExitAnimation(2);
            Check("exit transition starts", view.IsPanelAnimating);
            view.Tick(0.4f);
            Check("exit transition defers the mission start until it ends",
                !view.IsPanelAnimating && chosen == 1 && completed == 2,
                $"chosen={chosen} completed={completed}");
            Check("mission column exits downward",
                Math.Abs(PanelOffsetOf(view, 10, true) - 378f) < 1.5f,
                PanelOffsetOf(view, 10, true).ToString("0.#"));
            Check("mission details exit to the left",
                Math.Abs(PanelOffsetOf(view, 30, false) + 400f) < 1.5f,
                PanelOffsetOf(view, 30, false).ToString("0.#"));

            int backs = 0;
            view.BackRequested += () => backs++;
            view.PlayEnterAnimation();
            view.Tick(1.6f);
            view.PlayExitAnimation(1);
            view.Tick(0.4f);
            Check("back slide returns through BackRequested",
                backs == 1 && completed == 1, $"backs={backs} completed={completed}");
        }

        static float PanelOffsetOf(ClassicMissionSelectView view, int id, bool vertical) {
            ClassicUiEntity? entity = ClassicSequenceSupport.FindById(view.Document, id);
            if (entity == null || !view.WindowView.TryGetAnimation(entity, out var animation)) {
                return float.NaN;
            }

            return vertical ? animation.OffsetY : animation.OffsetX;
        }

        // ---------------------------------------------------------------- mission map orientation

        /// <summary>
        /// Full-height mission crops must not emit the PML `top=1 bottom=0` mirror sentinel. Before
        /// this check, long1..long6/schoolbus4 (1024 overlay, offset 0) drew the base map upside-down
        /// while the overlay markers stayed upright, so the mission page looked mirrored.
        /// </summary>
        void CheckMissionMapOrientation() {
            if (!GamePaths.Vfs.Exists(ClassicUiScreens.MissionSelection)) {
                return;
            }

            if (!ClassicSequenceSupport.TryCreateContext(out ClassicUiTemplateSet templates,
                    out ClassicUiTokens tokens, out ClassicUiAssets assets)) {
                Check("mission map orientation context", false);
                return;
            }

            bool previous = ClassicMissionSelectView.PanelAnimationEnabled;
            ClassicMissionSelectView.PanelAnimationEnabled = false;
            try {
                var view = new ClassicMissionSelectView(templates, tokens, assets);
                view.Refresh();
                Check("long1 mission can be selected", view.SelectMission("long1"));
                Check("long1 full-map crop is not mirror-flipped", MissionMapFlip(view) == false,
                    MissionMapFlip(view)?.ToString() ?? "no map command");
                Check("long1 full-map crop keeps the whole texture", MissionMapIsFullHeight(view, assets));
                view.SelectMission("factory1");
                Check("cropped mission map is not mirror-flipped", MissionMapFlip(view) == false,
                    MissionMapFlip(view)?.ToString() ?? "no map command");
            } finally {
                ClassicMissionSelectView.PanelAnimationEnabled = previous;
            }
        }

        static bool? MissionMapFlip(ClassicMissionSelectView view) {
            foreach (ClassicDrawCommand command in view.BuildCommands()) {
                if (command.Kind == ClassicDrawKind.Image &&
                    command.TexturePath.EndsWith("/mission/map.mat", StringComparison.Ordinal)) {
                    return command.FlipY;
                }
            }

            return null;
        }

        static bool MissionMapIsFullHeight(ClassicMissionSelectView view, ClassicUiAssets assets) {
            if (!assets.TryGetSize("/material/ui/mission/map.mat", out _, out int textureHeight)) {
                return false;
            }

            foreach (ClassicDrawCommand command in view.BuildCommands()) {
                if (command.Kind == ClassicDrawKind.Image &&
                    command.TexturePath.EndsWith("/mission/map.mat", StringComparison.Ordinal)) {
                    return Math.Abs(command.Source.Top) < 0.5f &&
                           Math.Abs(command.Source.Height - textureHeight) < 1f;
                }
            }

            return false;
        }

        // ---------------------------------------------------------------- intro
        void CheckIntroSequence() {
            ClassicIntroSequenceView? intro = ClassicIntroSequenceView.TryCreate();
            Check("intro.sii loads", intro != null);
            if (intro == null) {
                return;
            }

            AddChild(intro);
            intro.ProcessMode = ProcessModeEnum.Disabled;
            intro.Finished += () => _introFinishedEvents++;

            Check("intro finds the shipped entities", intro.HasContent);
            Check("intro starts idle", intro.Phase == ClassicIntroSequenceView.IntroPhase.Idle);
            Check("intro starts black", TextOf(intro, 100).Contains("FF000000", StringComparison.Ordinal),
                TextOf(intro, 100));
            Check("intro hides the splash before start", IsHidden(intro, 50));

            intro.Start();
            Check("intro starts on the first available card",
                intro.Phase is ClassicIntroSequenceView.IntroPhase.RatingIn
                    or ClassicIntroSequenceView.IntroPhase.BrandIn
                    or ClassicIntroSequenceView.IntroPhase.SplashWhiteIn,
                intro.Phase.ToString());

            // Rating card: 1.5 s fade-in, 1.5 s hold, 1.5 s fade-out. The brand card repeats that.
            intro.Tick(1.6f);
            if (intro.HasRatingMaterial) {
                Check("rating fade-in completes into the hold",
                    intro.Phase == ClassicIntroSequenceView.IntroPhase.RatingHold, intro.Phase.ToString());
            }

            for (int i = 0; i < 12 && intro.Phase != ClassicIntroSequenceView.IntroPhase.SplashWhiteOut &&
                                intro.Phase != ClassicIntroSequenceView.IntroPhase.SplashHold; i++) {
                intro.Tick(2.0f);
            }

            if (intro.Phase == ClassicIntroSequenceView.IntroPhase.SplashWhiteOut) {
                intro.Tick(0.75f);
                Check("splash is revealed under the white fade", !IsHidden(intro, 50));
                Check("white fader is fading out (not opaque)", FaderAlpha(intro) is > 0 and < 255,
                    FaderAlpha(intro).ToString());
            }

            for (int i = 0; i < 12 && intro.Phase != ClassicIntroSequenceView.IntroPhase.SplashHold; i++) {
                intro.Tick(2.0f);
            }

            Check("splash hold is reached after the two cards",
                intro.Phase == ClassicIntroSequenceView.IntroPhase.SplashHold, intro.Phase.ToString());
            Check("splash becomes visible in the hold", !IsHidden(intro, 50));
            Check("background group is visible in the hold", !IsHidden(intro, 60));

            intro.PressAnyKey();
            intro.Tick(0.01f);
            Check("any key leaves the splash hold (original skip)",
                intro.Phase == ClassicIntroSequenceView.IntroPhase.SplashCover, intro.Phase.ToString());

            intro.Tick(1.6f);
            Check("splash cover advances to the title bar",
                intro.Phase == ClassicIntroSequenceView.IntroPhase.TitleBar, intro.Phase.ToString());
            intro.Tick(2.1f);
            Check("title bar slide advances to the title slide",
                intro.Phase == ClassicIntroSequenceView.IntroPhase.TitleSlide, intro.Phase.ToString());

            intro.Tick(0.2f);
            float busOffset = OffsetOf(intro, 20);
            Check("title groups are sliding in", busOffset > 258f && busOffset < 1024f,
                busOffset.ToString("0.#"));

            intro.Tick(2.5f);
            Check("title slide advances to the menu wait",
                intro.Phase == ClassicIntroSequenceView.IntroPhase.TitleWait, intro.Phase.ToString());
            Check("title groups rest on their authored positions",
                Math.Abs(OffsetOf(intro, 20)) < 2f && Math.Abs(OffsetOf(intro, 30)) < 2f &&
                Math.Abs(OffsetOf(intro, 40) + 1f) < 2f,
                $"{OffsetOf(intro, 20):0.#}/{OffsetOf(intro, 30):0.#}/{OffsetOf(intro, 40):0.#}");
            intro.PressAnyKey();
            intro.Tick(0.01f);
            Check("any key leaves the menu wait",
                intro.Phase == ClassicIntroSequenceView.IntroPhase.FadeToMenu, intro.Phase.ToString());

            intro.Tick(1.6f);
            Check("menu black fade starts the menu fade-in",
                intro.Phase == ClassicIntroSequenceView.IntroPhase.MenuFadeIn, intro.Phase.ToString());
            intro.Tick(0.6f);
            Check("intro finishes after the menu fade-in", intro.IsFinished, intro.Phase.ToString());
            Check("intro raises Finished exactly once", _introFinishedEvents == 1,
                _introFinishedEvents.ToString());
        }

        static bool IsHidden(ClassicIntroSequenceView intro, int id) {
            ClassicUiEntity? entity = ClassicSequenceSupport.FindById(intro.Document, id);
            return entity != null && intro.WindowView.TryGetAnimation(entity, out var animation) &&
                   animation.Hidden;
        }

        static float OffsetOf(ClassicIntroSequenceView intro, int id) {
            ClassicUiEntity? entity = ClassicSequenceSupport.FindById(intro.Document, id);
            return entity != null && intro.WindowView.TryGetAnimation(entity, out var animation)
                ? animation.OffsetX
                : float.NaN;
        }

        static string TextOf(ClassicIntroSequenceView intro, int id) {
            ClassicUiEntity? entity = ClassicSequenceSupport.FindById(intro.Document, id);
            return entity != null && intro.WindowView.TryGetAnimation(entity, out var animation)
                ? animation.TextOverride ?? string.Empty
                : string.Empty;
        }

        /// <summary>Alpha byte of the fader image override (<c>color=AARRGGBB</c>); -1 when absent.</summary>
        static int FaderAlpha(ClassicIntroSequenceView intro) {
            string text = TextOf(intro, 100);
            int index = text.IndexOf("color=", StringComparison.Ordinal);
            if (index < 0 || index + 8 > text.Length) {
                return -1;
            }

            return byte.TryParse(text.AsSpan(index + 6, 2), System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out byte alpha)
                ? alpha
                : -1;
        }

        // ---------------------------------------------------------------- loading

        void CheckLoadingSequence() {
            ClassicLoadingSequenceView? loading = ClassicLoadingSequenceView.TryCreate(seed: 1234);
            Check("loading.sii loads", loading != null);
            if (loading == null) {
                return;
            }

            AddChild(loading);
            loading.ProcessMode = ProcessModeEnum.Disabled;
            int dismissed = 0;
            loading.Dismissed += () => dismissed++;
            Check("loading finds the shipped entities", loading.HasContent);

            loading.Begin(2, 7);
            Check("explicit splash index honoured", loading.SplashIndex == 2,
                loading.SplashIndex.ToString());
            Check("explicit hint index honoured", loading.HintIndex == 7, loading.HintIndex.ToString());
            Check("splash image uses splash/02.mat", SplashTextOf(loading, 100)
                    .Contains("/material/ui/splash/02.mat", StringComparison.Ordinal),
                SplashTextOf(loading, 100));
            Check("hint text uses @@ui_hint7@@", HintTextOf(loading, 110)
                    .Contains("@@ui_hint7@@", StringComparison.Ordinal), HintTextOf(loading, 110));
            Check("loading groups start off-screen",
                Math.Abs(GroupOffset(loading, 10) - 1024f) < 0.01f &&
                Math.Abs(GroupOffset(loading, 20) + 1024f) < 0.01f);

            loading.Tick(0.35f);
            float midLeft = GroupOffset(loading, 10);
            float midTop = GroupOffset(loading, 20);
            Check("slide-in midpoint is between the off-screen and rest positions",
                midLeft is > 400f and < 700f && midTop is > -700f and < -400f,
                $"{midLeft:0.#}/{midTop:0.#}");

            loading.Tick(0.4f);
            Check("slide-in completes into the loading state",
                loading.Phase == ClassicLoadingSequenceView.LoadingPhase.Loading,
                loading.Phase.ToString());
            Check("loading groups are centred after the slide",
                Math.Abs(GroupOffset(loading, 10)) < 0.01f && Math.Abs(GroupOffset(loading, 20)) < 0.01f);

            loading.SetReady();
            Check("ready state shows the press-any-key prompt", loading.IsReady &&
                TitleTextOf(loading, 120).Contains("@@ui_press_any_key@@", StringComparison.Ordinal),
                TitleTextOf(loading, 120));

            loading.Tick(0.25f);
            Check("press-any-key is visible in the first half second", TitleAlpha(loading, 120) > 0.9f);
            loading.Tick(0.3f);
            Check("press-any-key blinks off in the second half second",
                TitleAlpha(loading, 120) < 0.1f, TitleAlpha(loading, 120).ToString("0.##"));
            loading.Tick(0.5f);
            Check("press-any-key blinks back on", TitleAlpha(loading, 120) > 0.9f);

            loading.PressAccept();
            Check("key press starts the slide-out",
                loading.Phase == ClassicLoadingSequenceView.LoadingPhase.SlidingOut,
                loading.Phase.ToString());
            loading.Tick(0.35f);
            Check("slide-out midpoint moves the groups off-screen again",
                Math.Abs(GroupOffset(loading, 10) - 512f) < 60f, GroupOffset(loading, 10).ToString("0.#"));
            loading.Tick(0.4f);
            Check("slide-out completes and raises Dismissed", loading.IsDismissed && dismissed == 1,
                $"{loading.Phase}/{dismissed}");
            Check("dismissed loading view hides itself", !loading.Visible);

            // Random choice (mirrors the original MT19937 sampling) and auto-dismiss path.
            ClassicLoadingSequenceView? random = ClassicLoadingSequenceView.TryCreate(seed: 99);
            if (random != null) {
                AddChild(random);
                random.ProcessMode = ProcessModeEnum.Disabled;
                random.Begin();
                Check("random splash is 01..04", random.SplashIndex is >= 1 and <= 4,
                    random.SplashIndex.ToString());
                Check("random hint is 0..15", random.HintIndex is >= 0 and <= 15,
                    random.HintIndex.ToString());
                random.AutoDismissSeconds = 0.3f;
                random.Tick(0.75f);
                random.SetReady();
                random.Tick(0.31f);
                Check("auto-dismiss leaves the ready state after the timer",
                    random.Phase == ClassicLoadingSequenceView.LoadingPhase.SlidingOut,
                    random.Phase.ToString());
            }
        }

        static string SplashTextOf(ClassicLoadingSequenceView loading, int id) => TextOfLoading(loading, id);
        static string HintTextOf(ClassicLoadingSequenceView loading, int id) => TextOfLoading(loading, id);
        static string TitleTextOf(ClassicLoadingSequenceView loading, int id) => TextOfLoading(loading, id);

        static string TextOfLoading(ClassicLoadingSequenceView loading, int id) {
            ClassicUiEntity? entity = ClassicSequenceSupport.FindById(loading.Document, id);
            return entity != null && loading.WindowView.TryGetAnimation(entity, out var animation)
                ? animation.TextOverride ?? string.Empty
                : string.Empty;
        }

        static float GroupOffset(ClassicLoadingSequenceView loading, int id) {
            ClassicUiEntity? entity = ClassicSequenceSupport.FindById(loading.Document, id);
            return entity != null && loading.WindowView.TryGetAnimation(entity, out var animation)
                ? animation.OffsetX
                : float.NaN;
        }

        static float TitleAlpha(ClassicLoadingSequenceView loading, int id) {
            ClassicUiEntity? entity = ClassicSequenceSupport.FindById(loading.Document, id);
            return entity != null && loading.WindowView.TryGetAnimation(entity, out var animation)
                ? animation.Alpha
                : float.NaN;
        }

        // ---------------------------------------------------------------- integration

        /// <summary>
        /// The real <see cref="UiRoot"/> skips the intro in dev/headless scenes by default, and plays
        /// it when forced (<c>BUSDRIVER_UI_INTRO=1</c>) — this is the wiring used by the game's main
        /// scene.
        /// </summary>
        async Task CheckUiRootIntegrationAsync() {
            string? previous = System.Environment.GetEnvironmentVariable("BUSDRIVER_UI_INTRO");
            UiMusic.Stop(fade: false);
            UiMusic.ResetCache();
            try {
                System.Environment.SetEnvironmentVariable("BUSDRIVER_UI_INTRO", "0");
                var quiet = new UiRoot { Name = "SequenceTestUiRootQuiet" };
                AddChild(quiet);
                await NextFramesAsync(2);
                Check("UiRoot does not play the intro when disabled", !quiet.IsIntroActive);
                quiet.QueueFree();
                await NextFramesAsync(1);

                System.Environment.SetEnvironmentVariable("BUSDRIVER_UI_INTRO", "1");
                var forced = new UiRoot { Name = "SequenceTestUiRootForced" };
                AddChild(forced);
                await NextFramesAsync(2);
                Check("UiRoot plays the intro when BUSDRIVER_UI_INTRO=1", forced.IsIntroActive,
                    forced.IntroSequence?.Phase.ToString() ?? "no view");
                for (int i = 0; i < 12 && forced.IntroSequence != null &&
                                    forced.IntroSequence.Phase is not (
                                        ClassicIntroSequenceView.IntroPhase.SplashWhiteOut or
                                        ClassicIntroSequenceView.IntroPhase.SplashHold); i++) {
                    forced.IntroSequence.Tick(2f);
                }

                await NextFramesAsync(1);
                Check("intro cue starts with the SCS splash",
                    UiMusic.CurrentTrack == "intro", UiMusic.CurrentTrack);
                Check("intro cue stream is loaded", UiMusic.IsIntroLoaded);
                forced.SkipIntro();
                await NextFramesAsync(1);
                Check("UiRoot releases the intro after SkipIntro", !forced.IsIntroActive);
                Check("intro cue keeps playing through the first front end",
                    UiMusic.CurrentTrack == "intro", UiMusic.CurrentTrack);

                // Mission launch stops the front-end cue; returning from the route (a reloaded
                // UiRoot.tscn) starts the menu cue instead of replaying the intro.
                UiMusic.Stop(fade: false);
                Check("mission launch clears the front-end cue", UiMusic.CurrentTrack == "",
                    UiMusic.CurrentTrack);
                bool? previousOverride = UiRoot.MainUiSceneOverride;
                UiRoot.MainUiSceneOverride = true;
                try {
                    var returning = new UiRoot { Name = "SequenceTestUiRootReturning" };
                    AddChild(returning);
                    await NextFramesAsync(2);
                    Check("returning to the menu does not replay the intro", !returning.IsIntroActive);
                    Check("startup intro completion is latched", UiRoot.StartupIntroCompleted);
                    Check("menu cue starts when returning from the route",
                        UiMusic.CurrentTrack == "menu", UiMusic.CurrentTrack);
                    Check("menu cue stream is loaded", UiMusic.IsMenuLoaded);
                    returning.QueueFree();
                    await NextFramesAsync(1);
                } finally {
                    UiRoot.MainUiSceneOverride = previousOverride;
                }
            } finally {
                System.Environment.SetEnvironmentVariable("BUSDRIVER_UI_INTRO", previous);
            }
        }

        /// <summary>
        /// <see cref="LoadingOverlay"/> routes a mission launch through the original loading window
        /// (slide-in → hub complete → press-any-key → auto-dismiss in headless) and hides after it.
        /// </summary>
        async Task CheckOverlayIntegrationAsync() {
            bool? previous = LoadingOverlay.ClassicModeOverride;
            try {
                LoadingOverlay.ClassicModeOverride = true;
                LoadingOverlay.ShowOverlay();
                LoadingOverlay? overlay = LoadingOverlay.Instance;
                Check("mission overlay uses the original loading window",
                    overlay != null && overlay.IsClassicActive && overlay.ClassicView != null,
                    overlay?.ClassicView?.Phase.ToString() ?? "no view");
                Check("original loading window starts with the slide-in",
                    overlay?.ClassicView?.Phase == ClassicLoadingSequenceView.LoadingPhase.SlidingIn,
                    overlay?.ClassicView?.Phase.ToString() ?? "no view");

                LoadingProgressHub.Report(LoadingProgressHub.Stage.Chunks, 0.5f, "3/12 chunks");
                LoadingProgressHub.Complete();
                Check("hub completion switches the original window to press-any-key",
                    overlay?.ClassicView?.IsReady == true,
                    overlay?.ClassicView?.Phase.ToString() ?? "no view");

                // Headless auto-dismiss: 0.9 s ready hold + 0.7 s slide-out.
                await WaitSecondsAsync(1.9d);
                Check("original loading window hides itself after the auto-dismiss",
                    overlay == null || !overlay.IsOverlayVisible);
            } finally {
                LoadingOverlay.HideOverlay();
                LoadingProgressHub.Reset();
                LoadingOverlay.ClassicModeOverride = previous;
            }
        }

        // ---------------------------------------------------------------- checks / exit

        void Check(string name, bool ok, string? detail = null) {
            _checks++;
            if (ok) {
                return;
            }

            string suffix = string.IsNullOrEmpty(detail) ? string.Empty : $" [{detail}]";
            _failures.Add(name + suffix);
            GD.PrintErr($"[classic-sequence] FAIL: {name}{suffix}");
        }

        void Fail(string message) {
            _checks++;
            _failures.Add(message);
            GD.PrintErr($"[classic-sequence] FAIL: {message}");
        }

        void Finish(bool skipped) {
            if (_finished) {
                return;
            }

            _finished = true;
            if (skipped) {
                GetTree().Quit(0);
                return;
            }

            if (_failures.Count == 0) {
                GD.Print($"ClassicSequenceTest PASS ({_checks} checks)");
                GetTree().Quit(0);
                return;
            }

            GD.PrintErr($"ClassicSequenceTest FAIL ({_failures.Count}/{_checks} checks)");
            foreach (string failure in _failures) {
                GD.PrintErr($"  - {failure}");
            }

            GetTree().Quit(1);
        }

        async Task NextFramesAsync(int count) {
            SceneTree tree = GetTree();
            for (int i = 0; i < count; i++) {
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }
        }

        static async Task WaitSecondsAsync(double seconds) {
            SceneTree tree = Engine.GetMainLoop() as SceneTree ??
                             throw new InvalidOperationException("no SceneTree");
            SceneTreeTimer timer = tree.CreateTimer(seconds, processAlways: true);
            await tree.ToSignal(timer, SceneTreeTimer.SignalName.Timeout);
        }
    }
}
