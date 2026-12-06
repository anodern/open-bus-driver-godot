using System;
using System.Globalization;
using BusDriver.Core;
using BusDriver.Core.Ui.Classic;
using Godot;

namespace BusDriver.UI.Classic {
    /// <summary>
    /// Data-driven reproduction of the original loading screen (<c>/ui/loading.sii</c>).
    ///
    /// <para>Original behaviour: the full-screen splash group and the top text group slide in from
    /// opposite sides over 0.7 s; the splash image is picked randomly from <c>splash/01..04.mat</c>
    /// and the hint line from <c>@@ui_hint0..15@@</c>; while the world loads the <c>@@ui_loading@@</c>
    /// label stays up, then it changes to a blinking <c>@@ui_press_any_key@@</c>; a key press slides
    /// both groups out again and the game HUD appears. This view reproduces that state machine over
    /// the shipped window entities; the host decides when it is "ready" and when to dismiss it.</para>
    /// </summary>
    public sealed partial class ClassicLoadingSequenceView : Control {
        public const float SlideSeconds = 0.7f;
        const int Offscreen = 1024;

        public enum LoadingPhase {
            Hidden,
            SlidingIn,
            Loading,
            Ready,
            SlidingOut,
            Failed,
            Done,
        }

        readonly ClassicWindowView _view;
        readonly ClassicWindowCanvas _canvas;
        readonly ClassicUiDocument _document;
        readonly string _splashTemplate;
        readonly string _loadingText;

        readonly ClassicUiEntity? _splashGroup; // 10: full-screen splash group
        readonly ClassicUiEntity? _topGroup;    // 20: loading + hint text group
        readonly ClassicUiEntity? _splashImage; // 100: splash image inside group 10
        readonly ClassicUiEntity? _hint;        // 110
        readonly ClassicUiEntity? _title;       // 120

        LoadingPhase _phase = LoadingPhase.Hidden;
        float _phaseTime;
        float _readyTime;
        int _splashIndex = 1;
        int _hintIndex;
        Random _random;

        public ClassicLoadingSequenceView(ClassicUiDocument document, ClassicUiTemplateSet templates,
            ClassicUiTokens tokens, ClassicUiAssets assets, int? seed = null) {
            Name = "ClassicLoadingSequence";
            ProcessMode = ProcessModeEnum.Always;
            MouseFilter = MouseFilterEnum.Stop;
            SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            _random = seed.HasValue ? new Random(seed.Value) : new Random();
            _document = document;

            _view = new ClassicWindowView(new[] { document }, templates, tokens, assets);
            _canvas = new ClassicWindowCanvas {
                Name = "ClassicLoadingCanvas",
                Assets = assets,
                Background = new Color(0f, 0f, 0f, 1f),
                MouseFilter = MouseFilterEnum.Ignore,
            };
            _canvas.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            AddChild(_canvas);

            _splashGroup = ClassicSequenceSupport.FindById(document, 10);
            _topGroup = ClassicSequenceSupport.FindById(document, 20);
            _splashImage = ClassicSequenceSupport.FindById(document, 100);
            _hint = ClassicSequenceSupport.FindById(document, 110);
            _title = ClassicSequenceSupport.FindById(document, 120);

            _splashTemplate = templates.Get("txt.31")?.Get("text") ??
                              "<img src=/material/ui/splash/%0.mat xscale=stretch yscale=stretch color=%1>";
            _loadingText = _title?.Get("value") ??
                           "<color value=FFFFFFFF>@@ui_loading@@";

            Reset();
        }

        /// <summary>Raised after the slide-out finished; the host hides/removes the overlay.</summary>
        public event Action? Dismissed;

        public LoadingPhase Phase => _phase;
        public float PhaseTime => _phaseTime;
        public int SplashIndex => _splashIndex;
        public int HintIndex => _hintIndex;
        public bool IsReady => _phase is LoadingPhase.Ready or LoadingPhase.Failed;
        public bool IsDismissed => _phase == LoadingPhase.Done;
        public ClassicUiDocument Document => _document;
        public ClassicWindowView WindowView => _view;
        public ClassicWindowCanvas Canvas => _canvas;
        public bool HasContent => _splashGroup != null && _topGroup != null;

        /// <summary>Seconds the ready state waits before dismissing itself (0 = wait for a key).</summary>
        public float AutoDismissSeconds { get; set; }

        /// <summary>Loads <c>/ui/loading.sii</c>; returns <c>null</c> when the data is unavailable.</summary>
        public static ClassicLoadingSequenceView? TryCreate(int? seed = null) {
            try {
                if (!GamePaths.Vfs.Exists(ClassicUiScreens.Loading)) {
                    return null;
                }

                ClassicUiDocument document = ClassicUiDocument.Load(ClassicUiScreens.Loading);
                if (!ClassicSequenceSupport.TryCreateContext(out ClassicUiTemplateSet templates,
                        out ClassicUiTokens tokens, out ClassicUiAssets assets)) {
                    return null;
                }

                var view = new ClassicLoadingSequenceView(document, templates, tokens, assets, seed);
                return view.HasContent ? view : null;
            } catch (Exception e) {
                GD.PushWarning($"[classic-loading] could not load {ClassicUiScreens.Loading}: {e.Message}");
                return null;
            }
        }

        // ---------------------------------------------------------------- lifecycle

        /// <summary>Restores the initial (hidden, centred) state without starting the slide.</summary>
        public void Reset() {
            _phase = LoadingPhase.Hidden;
            _phaseTime = 0f;
            _readyTime = 0f;
            Visible = true;
            Modulate = Colors.White;

            if (_splashGroup != null) {
                ClassicSequenceSupport.Show(_view, _splashGroup);
                _view.Animate(_splashGroup).OffsetX = Offscreen;
                _view.Animate(_splashGroup).Alpha = 1f;
            }

            if (_topGroup != null) {
                ClassicSequenceSupport.Show(_view, _topGroup);
                _view.Animate(_topGroup).OffsetX = -Offscreen;
                _view.Animate(_topGroup).Alpha = 1f;
            }

            if (_title != null) {
                _view.Animate(_title).Alpha = 1f;
                _view.Animate(_title).TextOverride = _loadingText;
            }

            ApplyCommands();
        }

        /// <summary>
        /// Starts (or restarts) the slide-in and picks the splash/hint. Explicit indices are used by
        /// the self-test/capture hooks; <c>null</c> reproduces the original random choice.
        /// </summary>
        public void Begin(int? splashIndex = null, int? hintIndex = null) {
            _splashIndex = splashIndex is >= 1 and <= 4 ? splashIndex.Value : _random.Next(1, 5);
            _hintIndex = hintIndex is >= 0 and <= 15 ? hintIndex.Value : _random.Next(0, 16);
            _phase = LoadingPhase.SlidingIn;
            _phaseTime = 0f;
            _readyTime = 0f;
            Visible = true;
            Modulate = Colors.White;

            if (_splashImage != null) {
                _view.Animate(_splashImage).TextOverride = SplashText(_splashIndex);
            }

            if (_hint != null) {
                _view.Animate(_hint).TextOverride =
                    "<color value=FFFFFFFF>@@ui_hint" + _hintIndex.ToString(CultureInfo.InvariantCulture) + "@@";
            }

            if (_title != null) {
                _view.Animate(_title).TextOverride = _loadingText;
                _view.Animate(_title).Alpha = 1f;
            }

            if (_splashGroup != null) {
                ClassicSequenceSupport.Show(_view, _splashGroup);
                _view.Animate(_splashGroup).OffsetX = Offscreen;
            }

            if (_topGroup != null) {
                ClassicSequenceSupport.Show(_view, _topGroup);
                _view.Animate(_topGroup).OffsetX = -Offscreen;
            }

            ApplyCommands();
        }

        /// <summary>Switches to the blinking "press any key" state (loading finished).</summary>
        public void SetReady() {
            if (_phase is not (LoadingPhase.SlidingIn or LoadingPhase.Loading)) {
                return;
            }

            _phase = LoadingPhase.Ready;
            _readyTime = 0f;
            if (_title != null) {
                _view.Animate(_title).TextOverride = "<color value=FFFFFFFF>@@ui_press_any_key@@";
                _view.Animate(_title).Alpha = 1f;
            }

            ApplyCommands();
        }

        /// <summary>Shows a failure message instead of the loading hint; any key then dismisses it.</summary>
        public void SetFailed(string message) {
            _phase = LoadingPhase.Failed;
            _readyTime = 0f;
            if (_hint != null) {
                _view.Animate(_hint).TextOverride = "<color value=FFFFFFFF>" + message;
            }

            if (_title != null) {
                _view.Animate(_title).TextOverride = "<color value=FFFFFFFF>@@ui_press_any_key@@";
                _view.Animate(_title).Alpha = 1f;
            }

            ApplyCommands();
        }

        /// <summary>Dismisses the screen (key press, failure acknowledgement or auto-dismiss).</summary>
        public void PressAccept() {
            if (_phase is not (LoadingPhase.Ready or LoadingPhase.Failed)) {
                return;
            }

            _phase = LoadingPhase.SlidingOut;
            _phaseTime = 0f;
            if (_title != null) {
                _view.Animate(_title).Alpha = 1f;
            }

            ApplyCommands();
        }

        /// <summary>Advances the animation by <paramref name="delta"/> seconds (deterministic self-test hook).</summary>
        public void Tick(float delta) {
            if (_phase is LoadingPhase.Hidden or LoadingPhase.Done || delta <= 0f) {
                return;
            }

            _phaseTime += delta;
            switch (_phase) {
                case LoadingPhase.SlidingIn: {
                    float t = ClassicSequenceSupport.Smooth(_phaseTime / SlideSeconds);
                    if (_splashGroup != null) {
                        _view.Animate(_splashGroup).OffsetX = Offscreen * (1f - t);
                    }

                    if (_topGroup != null) {
                        _view.Animate(_topGroup).OffsetX = -Offscreen * (1f - t);
                    }

                    if (_phaseTime >= SlideSeconds) {
                        _phase = LoadingPhase.Loading;
                        _phaseTime = 0f;
                        if (_splashGroup != null) {
                            _view.Animate(_splashGroup).OffsetX = 0f;
                        }

                        if (_topGroup != null) {
                            _view.Animate(_topGroup).OffsetX = 0f;
                        }
                    }

                    break;
                }
                case LoadingPhase.Ready:
                case LoadingPhase.Failed: {
                    _readyTime += delta;
                    bool visible = _readyTime % 1f < 0.5f;
                    if (_title != null) {
                        _view.Animate(_title).Alpha = visible ? 1f : 0f;
                    }

                    if (AutoDismissSeconds > 0f && _readyTime >= AutoDismissSeconds) {
                        PressAccept();
                    }

                    break;
                }
                case LoadingPhase.SlidingOut: {
                    float t = ClassicSequenceSupport.Smooth(_phaseTime / SlideSeconds);
                    if (_splashGroup != null) {
                        _view.Animate(_splashGroup).OffsetX = Offscreen * t;
                    }

                    if (_topGroup != null) {
                        _view.Animate(_topGroup).OffsetX = -Offscreen * t;
                    }

                    if (_phaseTime >= SlideSeconds) {
                        _phase = LoadingPhase.Done;
                        Visible = false;
                        Dismissed?.Invoke();
                    }

                    break;
                }
            }

            ApplyCommands();
        }

        string SplashText(int index) {
            string number = index.ToString("00", CultureInfo.InvariantCulture);
            return ClassicUiText.ApplyTemplate(_splashTemplate, new[] { number, "FFFFFFFF" });
        }

        void ApplyCommands() => _canvas.SetCommands(_view.BuildCommands());

        // ---------------------------------------------------------------- input / frames

        public override void _Process(double delta) {
            if (!Visible || _phase is LoadingPhase.Hidden or LoadingPhase.Done) {
                return;
            }

            Tick((float)delta);
        }

        public override void _Input(InputEvent @event) {
            if (!Visible || !IsReady) {
                return;
            }

            bool pressed = @event switch {
                InputEventKey { Pressed: true, Echo: false } => true,
                InputEventMouseButton { Pressed: true } => true,
                InputEventJoypadButton { Pressed: true } => true,
                _ => false,
            };
            if (!pressed) {
                return;
            }

            GetViewport().SetInputAsHandled();
            PressAccept();
        }
    }
}
