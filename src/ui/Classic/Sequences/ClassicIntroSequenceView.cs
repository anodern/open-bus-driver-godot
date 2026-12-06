using System;
using BusDriver.Core;
using BusDriver.Core.Ui.Classic;
using Godot;

namespace BusDriver.UI.Classic {
    /// <summary>
    /// Data-driven reproduction of the original startup sequence (<c>/ui/intro.sii</c>).
    ///
    /// <para>The original runtime did not play a movie here: a window handler walked a small state
    /// machine over the intro entities, tinting two full-screen fade images and sliding the title
    /// groups in (rating card → brand card → SCS splash → title assembly → main menu). This view
    /// keeps that behaviour and reads every element, image and template from the shipped script;
    /// only the timings live in this file (they are the timings measured in the original code).</para>
    ///
    /// <para>Input: any key/mouse/joypad press skips the two hold states; Escape skips the whole
    /// sequence. The host hides the view when <see cref="Finished"/> fires.</para>
    /// </summary>
    public sealed partial class ClassicIntroSequenceView : Control {
        const float FadeSeconds = 1.5f;
        const float HoldSeconds = 1.5f;
        const float SplashWaitSeconds = 2f;
        const float SplashCoverSeconds = 1.5f;
        const float BarSlideSeconds = 2f;
        const float BusSlideSeconds = 2f;
        const float TowersSlideSeconds = 2.1f;
        const float GameLogoSlideSeconds = 2.5f;
        const float MenuWaitSeconds = 2f;
        const float MenuFadeSeconds = 1.5f;
        const float MenuFadeInSeconds = 0.5f;
        const int Offscreen = 1024;
        public enum IntroPhase {
            Idle,
            RatingIn,
            RatingHold,
            RatingOut,
            BrandIn,
            BrandHold,
            BrandOut,
            SplashWhiteIn,
            SplashWhiteOut,
            SplashHold,
            SplashCover,
            TitleBar,
            TitleSlide,
            TitleWait,
            FadeToMenu,
            MenuFadeIn,
            Done,
        }

        readonly ClassicUiDocument _document;
        readonly ClassicWindowView _view;
        readonly ClassicWindowCanvas _canvas;

        readonly ClassicUiEntity? _fader;      // 100: full-screen background image (white/black tint)
        readonly ClassicUiEntity? _bcg;        // 60:  static background
        readonly ClassicUiEntity? _brand;      // 200: publisher/brand card
        readonly ClassicUiEntity? _rating;     // 210: age-rating card
        readonly ClassicUiEntity? _blackGroup; // 220: group containing the black fade image
        readonly ClassicUiEntity? _black;      // 230: black fade image
        readonly ClassicUiEntity? _splash;     // 50:  SCS splash
        readonly ClassicUiEntity? _gameLogo;   // 40:  scs_game logo
        readonly ClassicUiEntity? _towers;     // 30:  towers + title_bus
        readonly ClassicUiEntity? _bus;        // 20:  bus + title_driver
        readonly ClassicUiEntity? _bar;        // 10:  top black bar

        readonly bool _hasRating;
        readonly bool _hasBrand;
        readonly string _faderBase;
        readonly string _blackBase;

        IntroPhase _phase = IntroPhase.Idle;
        float _phaseTime;
        bool _started;
        bool _finished;

        public ClassicIntroSequenceView(ClassicUiDocument document, ClassicUiTemplateSet templates,
            ClassicUiTokens tokens, ClassicUiAssets assets) {
            Name = "ClassicIntroSequence";
            ProcessMode = ProcessModeEnum.Always;
            MouseFilter = MouseFilterEnum.Stop;
            SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            _document = document;

            _view = new ClassicWindowView(new[] { document }, templates, tokens, assets);
            _canvas = new ClassicWindowCanvas {
                Name = "ClassicIntroCanvas",
                Assets = assets,
                Background = Colors.Black,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            _canvas.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            AddChild(_canvas);

            _fader = ClassicSequenceSupport.FindById(document, 100);
            _bcg = ClassicSequenceSupport.FindById(document, 60);
            _brand = ClassicSequenceSupport.FindById(document, 200);
            _rating = ClassicSequenceSupport.FindById(document, 210);
            _blackGroup = ClassicSequenceSupport.FindById(document, 220);
            _black = ClassicSequenceSupport.FindById(document, 230);
            _splash = ClassicSequenceSupport.FindById(document, 50);
            _gameLogo = ClassicSequenceSupport.FindById(document, 40);
            _towers = ClassicSequenceSupport.FindById(document, 30);
            _bus = ClassicSequenceSupport.FindById(document, 20);
            _bar = ClassicSequenceSupport.FindById(document, 10);

            _faderBase = _fader?.Get("text") ?? string.Empty;
            _blackBase = _black?.Get("text") ?? string.Empty;
            _hasRating = HasMaterial("/material/ui/rating/rating.mat");
            _hasBrand = HasMaterial("/material/ui/brand/brand.mat");

            Reset();
        }

        /// <summary>Raised once the sequence has faded to the menu (or was skipped).</summary>
        public event Action? Finished;

        public IntroPhase Phase => _phase;
        public float PhaseTime => _phaseTime;
        public bool IsFinished => _finished;
        public bool IsStarted => _started;
        public bool HasRatingMaterial => _hasRating;
        public bool HasBrandMaterial => _hasBrand;
        public ClassicUiDocument Document => _document;
        public ClassicWindowView WindowView => _view;
        public ClassicWindowCanvas Canvas => _canvas;

        /// <summary>True when the shipped data actually contains the intro window.</summary>
        public bool HasContent => _fader != null || _splash != null;

        /// <summary>Loads <c>/ui/intro.sii</c>; returns <c>null</c> when the data is unavailable.</summary>
        public static ClassicIntroSequenceView? TryCreate() {
            try {
                if (!GamePaths.Vfs.Exists(ClassicUiScreens.Intro)) {
                    return null;
                }

                ClassicUiDocument document = ClassicUiDocument.Load(ClassicUiScreens.Intro);
                if (!ClassicSequenceSupport.TryCreateContext(out ClassicUiTemplateSet templates,
                        out ClassicUiTokens tokens, out ClassicUiAssets assets)) {
                    return null;
                }

                var view = new ClassicIntroSequenceView(document, templates, tokens, assets);
                return view.HasContent ? view : null;
            } catch (Exception e) {
                GD.PushWarning($"[classic-intro] could not load {ClassicUiScreens.Intro}: {e.Message}");
                return null;
            }
        }

        // ---------------------------------------------------------------- lifecycle

        /// <summary>Puts the window back to its initial (black) state without starting the timeline.</summary>
        public void Reset() {
            _phase = IntroPhase.Idle;
            _phaseTime = 0f;
            _started = false;
            _finished = false;
            Visible = true;
            Modulate = Colors.White;

            ClassicSequenceSupport.Hide(_view, _rating, _brand, _blackGroup, _bcg, _splash, _gameLogo,
                _towers, _bus, _bar);
            if (_fader != null) {
                _view.Animate(_fader).Alpha = 1f;
                _view.Animate(_fader).TextOverride =
                    ClassicSequenceSupport.TintImage(_faderBase, 1f, "000000");
            }

            ApplyCommands();
        }

        /// <summary>Starts the timeline (idempotent).</summary>
        public void Start() {
            if (_started) {
                return;
            }

            _started = true;
            _phaseTime = 0f;
            if (_hasRating) {
                Begin(IntroPhase.RatingIn);
            } else if (_hasBrand) {
                Begin(IntroPhase.BrandIn);
            } else {
                Begin(IntroPhase.SplashWhiteIn);
            }
        }

        /// <summary>Jumps straight to the finished state (Escape / host skip).</summary>
        public void Skip() {
            if (!_finished) {
                Finish();
            }
        }

        /// <summary>
        /// Advances the timeline by <paramref name="delta"/> seconds. Public so the headless
        /// self-test can drive the sequence deterministically without a real frame clock.
        /// </summary>
        public void Tick(float delta) {
            if (!_started || _finished || delta <= 0f) {
                return;
            }

            _phaseTime += delta;
            UpdateVisuals();
            if (IsPhaseComplete()) {
                Advance();
            }

            ApplyCommands();
        }

        // ---------------------------------------------------------------- state machine

        void Begin(IntroPhase phase) {
            _phase = phase;
            _phaseTime = 0f;
            switch (phase) {
                case IntroPhase.RatingIn:
                    ClassicSequenceSupport.Show(_view, _rating, _blackGroup);
                    break;
                case IntroPhase.BrandIn:
                    ClassicSequenceSupport.Show(_view, _brand, _blackGroup);
                    break;
                case IntroPhase.SplashWhiteIn:
                    ClassicSequenceSupport.Show(_view, _fader);
                    break;
                case IntroPhase.SplashWhiteOut:
                    // Original state 13: the static background and the SCS splash are revealed
                    // *under* the white fade, so the fade-out uncovers them instead of a blank
                    // background (which would pop when the splash appeared afterwards). The intro
                    // music starts here as well (rating/brand cards are silent in the original).
                    ClassicSequenceSupport.Show(_view, _bcg, _splash);
                    UiMusic.PlayIntro();
                    break;
                case IntroPhase.SplashHold:
                    ClassicSequenceSupport.Show(_view, _bcg, _splash);
                    break;
                case IntroPhase.TitleBar:
                    ClassicSequenceSupport.Show(_view, _bar);
                    SetAbsoluteLeft(_bar, -Offscreen);
                    break;
                case IntroPhase.TitleSlide:
                    ClassicSequenceSupport.Show(_view, _bus, _towers, _gameLogo);
                    break;
                case IntroPhase.MenuFadeIn:
                    Modulate = Colors.White;
                    break;
            }

            UpdateVisuals();
            ApplyCommands();
        }

        void Advance() {
            switch (_phase) {
                case IntroPhase.RatingIn:
                    Begin(IntroPhase.RatingHold);
                    break;
                case IntroPhase.RatingHold:
                    Begin(IntroPhase.RatingOut);
                    break;
                case IntroPhase.RatingOut:
                    ClassicSequenceSupport.Hide(_view, _rating, _blackGroup);
                    if (_hasBrand) {
                        Begin(IntroPhase.BrandIn);
                    } else {
                        Begin(IntroPhase.SplashWhiteIn);
                    }

                    break;
                case IntroPhase.BrandIn:
                    Begin(IntroPhase.BrandHold);
                    break;
                case IntroPhase.BrandHold:
                    Begin(IntroPhase.BrandOut);
                    break;
                case IntroPhase.BrandOut:
                    ClassicSequenceSupport.Hide(_view, _brand, _blackGroup);
                    Begin(IntroPhase.SplashWhiteIn);
                    break;
                case IntroPhase.SplashWhiteIn:
                    Begin(IntroPhase.SplashWhiteOut);
                    break;
                case IntroPhase.SplashWhiteOut:
                    Begin(IntroPhase.SplashHold);
                    break;
                case IntroPhase.SplashHold:
                    Begin(IntroPhase.SplashCover);
                    break;
                case IntroPhase.SplashCover:
                    ClassicSequenceSupport.Hide(_view, _splash);
                    if (_fader != null) {
                        _view.Animate(_fader).Alpha = 0f;
                    }

                    Begin(IntroPhase.TitleBar);
                    break;
                case IntroPhase.TitleBar:
                    Begin(IntroPhase.TitleSlide);
                    break;
                case IntroPhase.TitleSlide:
                    Begin(IntroPhase.TitleWait);
                    break;
                case IntroPhase.TitleWait:
                    Begin(IntroPhase.FadeToMenu);
                    break;
                case IntroPhase.FadeToMenu:
                    Begin(IntroPhase.MenuFadeIn);
                    break;
                case IntroPhase.MenuFadeIn:
                    Finish();
                    break;
            }
        }
        bool IsPhaseComplete() => _phaseTime >= DurationOf(_phase);

        static float DurationOf(IntroPhase phase) => phase switch {
            IntroPhase.RatingIn or IntroPhase.RatingOut or IntroPhase.BrandIn or IntroPhase.BrandOut
                or IntroPhase.SplashWhiteIn or IntroPhase.SplashWhiteOut or IntroPhase.FadeToMenu => FadeSeconds,
            IntroPhase.MenuFadeIn => MenuFadeInSeconds,
            IntroPhase.RatingHold or IntroPhase.BrandHold => HoldSeconds,
            IntroPhase.SplashHold => SplashWaitSeconds,
            IntroPhase.SplashCover => SplashCoverSeconds,
            IntroPhase.TitleBar => BarSlideSeconds,
            IntroPhase.TitleSlide => GameLogoSlideSeconds,
            IntroPhase.TitleWait => MenuWaitSeconds,
            _ => 0f,
        };

        void UpdateVisuals() {
            switch (_phase) {
                case IntroPhase.RatingIn:
                case IntroPhase.BrandIn:
                    SetBlackAlpha(1f - _phaseTime / FadeSeconds);
                    break;
                case IntroPhase.RatingHold:
                case IntroPhase.BrandHold:
                    SetBlackAlpha(0f);
                    break;
                case IntroPhase.RatingOut:
                case IntroPhase.BrandOut:
                    SetBlackAlpha(_phaseTime / FadeSeconds);
                    break;
                case IntroPhase.SplashWhiteIn:
                    SetBlackAlpha(0f);
                    SetFader(_phaseTime / FadeSeconds, white: true);
                    break;
                case IntroPhase.SplashWhiteOut:
                    SetFader(1f - _phaseTime / FadeSeconds, white: true);
                    break;
                case IntroPhase.SplashHold:
                    SetFader(0f, white: true);
                    break;
                case IntroPhase.SplashCover:
                    SetFader(_phaseTime / FadeSeconds, white: true);
                    break;
                case IntroPhase.TitleBar:
                    if (_bar != null) {
                        float t = ClassicSequenceSupport.Smooth(_phaseTime / BarSlideSeconds);
                        SetAbsoluteLeft(_bar, -Offscreen * (1f - t));
                    }

                    SetFader(0f, white: true);
                    break;
                case IntroPhase.TitleSlide:
                    SetFader(0f, white: true);
                    SlideTitleGroups();
                    break;
                case IntroPhase.TitleWait:
                    SetFader(0f, white: true);
                    break;
                case IntroPhase.FadeToMenu:
                    SetFader(_phaseTime / MenuFadeSeconds, white: false);
                    break;
                case IntroPhase.MenuFadeIn:
                    // The menu is already under this overlay; fade the whole (fully black) layer out
                    // so the menu appears through it, matching the controller's scene fade-in.
                    SetFader(1f, white: false);
                    Modulate = new Color(1f, 1f, 1f, 1f - _phaseTime / MenuFadeInSeconds);
                    break;
                case IntroPhase.Done:
                    SetFader(0f, white: false);
                    break;
            }
        }

        void SlideTitleGroups() {
            float bus = ClassicSequenceSupport.Smooth(_phaseTime / BusSlideSeconds);
            float towers = ClassicSequenceSupport.Smooth(_phaseTime / TowersSlideSeconds);
            float logo = ClassicSequenceSupport.Smooth(_phaseTime / GameLogoSlideSeconds);
            if (_bus != null) {
                SetAbsoluteLeft(_bus, 1024f + (258f - 1024f) * bus);
            }

            if (_towers != null) {
                SetAbsoluteLeft(_towers, -256f + (382f - -256f) * towers);
            }

            if (_gameLogo != null) {
                SetAbsoluteLeft(_gameLogo, 1424f + (720f - 1424f) * logo);
            }
        }

        /// <summary>
        /// Sets an entity's parent-space left edge to an absolute 1024-space coordinate. The original
        /// moving groups animated to absolute coordinates; the view applies <c>OffsetX</c> relative to
        /// the authored <c>coords_l</c>, so the design position must be subtracted here.
        /// </summary>
        void SetAbsoluteLeft(ClassicUiEntity? entity, float absoluteLeft) {
            if (entity == null) {
                return;
            }

            _view.Animate(entity).OffsetX = ClassicSequenceSupport.AbsoluteLeftOffset(entity, absoluteLeft);
        }

        void SetBlackAlpha(float alpha) {
            if (_black != null && _blackGroup != null) {
                _view.Animate(_black).TextOverride =
                    ClassicSequenceSupport.TintImage(_blackBase, alpha, "000000");
            }
        }

        void SetFader(float alpha, bool white) {
            if (_fader == null) {
                return;
            }

            _view.Animate(_fader).TextOverride =
                ClassicSequenceSupport.TintImage(_faderBase, alpha, white ? "FFFFFF" : "000000");
        }

        void Finish() {
            if (_finished) {
                return;
            }

            _phase = IntroPhase.Done;
            _finished = true;
            Visible = false;
            ApplyCommands();
            Finished?.Invoke();
        }

        void ApplyCommands() => _canvas.SetCommands(_view.BuildCommands());

        // ---------------------------------------------------------------- input / frames

        public override void _Process(double delta) {
            if (!Visible || _finished) {
                return;
            }

            Tick((float)delta);
        }

        public override void _Input(InputEvent @event) {
            if (!Visible || _finished || !_started) {
                return;
            }

            if (@event is InputEventKey key) {
                // The menu is already built under the intro: consume every key while the sequence
                // owns the screen so focus/activation cannot leak through the overlay.
                GetViewport().SetInputAsHandled();
                if (!key.Pressed || key.Echo) {
                    return;
                }

                if (key.Keycode == Key.Escape || key.PhysicalKeycode == Key.Escape) {
                    Skip();
                    return;
                }

                if (IsWaitingPhase()) {
                    _phaseTime = DurationOf(_phase);
                }

                return;
            }

            if (@event is InputEventMouseButton { Pressed: true } or InputEventJoypadButton { Pressed: true }) {
                GetViewport().SetInputAsHandled();
                if (IsWaitingPhase()) {
                    _phaseTime = DurationOf(_phase);
                }
            }
        }

        bool IsWaitingPhase() => _phase is IntroPhase.SplashHold or IntroPhase.TitleWait;

        /// <summary>
        /// Same effect as a key/mouse press in a hold state (used by <see cref="_Input"/> and the
        /// deterministic self-test): the current hold finishes on the next tick.
        /// </summary>
        public void PressAnyKey() {
            if (IsWaitingPhase()) {
                _phaseTime = DurationOf(_phase);
            }
        }

        // ---------------------------------------------------------------- data probes

        static bool HasMaterial(string path) {
            try {
                return GamePaths.Vfs.Exists(path);
            } catch (Exception) {
                return false;
            }
        }
    }
}
