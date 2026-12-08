using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BusDriver.Core;
using BusDriver.Core.Game;
using BusDriver.Core.Ui.Classic;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Game;
using BusDriver.UI.Hud;
using Godot;
using SysEnv = System.Environment;

namespace BusDriver.UI.Classic {
    /// <summary>
    /// Dev scene for the classic UI build (docs/classic-ui-plan.md P2–P4). It loads the original
    /// screens through the VFS, renders them on the 1024×768 canvas and drives the menus with the
    /// keyboard and mouse.
    ///
    /// <para>Environment:</para>
    /// <list type="bullet">
    /// <item><c>BUSDRIVER_CLASSIC_SCREEN=main|missions|options|display|keyboard|controller|audio|
    /// gameplay|intro|loading|msgbox|quit</c> — screen to build/capture (default <c>main</c>).</item>
    /// <item><c>BUSDRIVER_CLASSIC_SELFTEST=1</c> — headless structural/input assertions including
    /// all 12 locales and the options cvar round-trip; exit 0/1.</item>
    /// <item><c>BUSDRIVER_CLASSIC_CAPTURE=&lt;png&gt;</c> — save the viewport after N frames (needs a
    /// real window; headless cannot render).</item>
    /// <item><c>BUSDRIVER_CLASSIC_CAPTURE_FRAMES</c> — default 10.</item>
    /// <item><c>BUSDRIVER_CLASSIC_LOCALE</c> — locale code (default <c>en_us</c> for the bitmap fonts).</item>
    /// <item><c>BUSDRIVER_CLASSIC_WIDTH</c>/<c>_HEIGHT</c> — window size, default 1024×768.</item>
    /// <item><c>BUSDRIVER_CLASSIC_SHOW_CREDITS=1</c> — open the About/Credits modal before capture.</item>
    /// <item><c>BUSDRIVER_CLASSIC_FOCUS=play|options|quit|about</c> — initial main-menu focus.</item>
    /// <item><c>BUSDRIVER_CLASSIC_HUD_EVENT=1</c> — when the HUD screen is active, feed a synthetic
    /// collision event so the LED penalty popup and scrolling description are captured.</item>
    /// </list>
    /// </summary>
    public partial class ClassicUiPreviewScene : Control {
        ClassicWindowCanvas? _canvas;
        ClassicScreenHost? _host;
        ClassicUiTokens? _tokens;
        ClassicUiAssets? _assets;
        List<ClassicDrawCommand> _commands = new();
        string _lastHostAction = string.Empty;
        string _renderLocale = string.Empty;
        GameHudSnapshot? _animatedHud;
        bool _captureQueued;
        bool _mouseLeftDown;
        int _frames;

        public override void _Ready() {
            SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            MouseFilter = MouseFilterEnum.Ignore;
            ProcessMode = ProcessModeEnum.Always;
            // The structural self-test drives many synchronous menu transitions; keep its old
            // instant behaviour. Windowed captures may show the real enter/exit slide (ticks below).
            ClassicMissionSelectView.PanelAnimationEnabled = !ReadBoolEnv("BUSDRIVER_CLASSIC_SELFTEST");

            int width = ReadIntEnv("BUSDRIVER_CLASSIC_WIDTH", ClassicWindowCanvas.CanvasWidth);
            int height = ReadIntEnv("BUSDRIVER_CLASSIC_HEIGHT", ClassicWindowCanvas.CanvasHeight);
            if (!DisplayServer.GetName().Equals("headless", StringComparison.OrdinalIgnoreCase)) {
                GetWindow().Size = new Vector2I(width, height);
            }

            string locale = SysEnv.GetEnvironmentVariable("BUSDRIVER_CLASSIC_LOCALE") ?? "en_us";
            string previousLocale = UiL10n.Locale;
            UiL10n.SetLocale(locale);
            _renderLocale = UiL10n.Locale;

            if (!GamePaths.Vfs.Exists(ClassicUiScreens.MainMenu)) {
                Console.WriteLine("ClassicUiPreview: SKIP (no /ui/main_menu.sii in the mounted base)");
                GetTree().Quit(0);
                return;
            }

            try {
                ClassicUiTemplateSet templates = ClassicUiTemplateSet.LoadDefaults();
                _tokens = new ClassicUiTokens(UiL10n.Locale);
                _assets = new ClassicUiAssets();
                _host = new ClassicScreenHost(templates, _tokens, _assets);
                ApplyScreenEnvironment(_host);
                if (ReadBoolEnv("BUSDRIVER_CLASSIC_HUD_MAP") && _host.Hud != null) {
                    _host.Hud.SetShowMap(true);
                }

                _commands = _host.BuildCommands();
            } catch (Exception e) {
                Console.WriteLine($"ClassicUiPreview: FAIL loading classic screens: {e}");
                GetTree().Quit(1);
                return;
            } finally {
                // Preview-only locale switch: restore the player's g_lang after the labels were
                // resolved so the capture does not change config.cfg.
                if (!string.IsNullOrEmpty(previousLocale) && previousLocale != UiL10n.Locale) {
                    UiL10n.SetLocale(previousLocale);
                }
            }

            _canvas = new ClassicWindowCanvas {
                Name = "ClassicWindowCanvas",
                Assets = _assets,
                Background = new Color(0.07f, 0.08f, 0.10f, 1f),
                MiniMapPainter = _host.Hud?.MiniMap,
                ScrollTextPainter = _host.Hud?.ScrollPainter,
            };
            _canvas.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            _canvas.MouseFilter = MouseFilterEnum.Ignore;
            AddChild(_canvas);
            _canvas.SetCommands(_commands);

            Console.WriteLine($"ClassicUiPreview: locale={_renderLocale} encoding={_tokens.Encoding} " +
                              $"screen={_host.ScreenName} commands={_commands.Count} " +
                              $"images={Count(ClassicDrawKind.Image)} texts={Count(ClassicDrawKind.Text)} " +
                              $"controls={(_host.Options?.View.Controls.Count ??
                                          _host.MissionSelect?.Missions.Count ??
                                          _host.Window?.Controls.Count ??
                                          _host.MainMenu?.Buttons.Count ?? 0)}");
            ReportMissingAssets();
            if (ReadBoolEnv("BUSDRIVER_CLASSIC_DUMP")) {
                DumpCommands();
            }

            if (ReadBoolEnv("BUSDRIVER_CLASSIC_SELFTEST")) {
                RunSelfTest();
                return;
            }

            string capture = SysEnv.GetEnvironmentVariable("BUSDRIVER_CLASSIC_CAPTURE") ?? string.Empty;
            if (capture.Length > 0) {
                _captureQueued = true;
            }
        }

        public override void _UnhandledInput(InputEvent @event) {
            if (_host == null || DebugConsole.Instance?.IsOpen == true) {
                return;
            }

            bool handled = false;
            if (@event is InputEventKey key && key.Pressed && !key.Echo) {
                Key code = key.Keycode != Key.None ? key.Keycode : key.PhysicalKeycode;
                handled = _host.HandleKey(code, key.ShiftPressed);
            } else if (@event is InputEventMouseMotion motion) {
                if (_mouseLeftDown) {
                    handled = _host.HandleMouseDrag(ToVirtual(motion.Position));
                } else {
                    handled = _host.HandleMouseMove(ToVirtual(motion.Position));
                }
            } else if (@event is InputEventMouseButton button && button.ButtonIndex == MouseButton.Left) {
                _mouseLeftDown = button.Pressed;
                handled = _host.HandleMouseButton(button.Pressed, ToVirtual(button.Position));
            }

            if (!handled) {
                return;
            }

            RebuildAndHandleAction();
            GetViewport().SetInputAsHandled();
        }

        public override void _Process(double delta) {
            _frames++;
            if (_canvas != null && _host != null) {
                bool hudMode = _host.Mode == ClassicScreenMode.Hud;
                _canvas.MiniMapPainter = hudMode ? _host.Hud?.MiniMap : null;
                _canvas.ScrollTextPainter = hudMode ? _host.Hud?.ScrollPainter : null;
            }

            if (_host != null && _host.Tick((float)delta)) {
                _commands = _host.BuildCommands();
                _canvas?.SetCommands(_commands);
            }

            if (_animatedHud is { } animated && _host != null) {
                GameHudSnapshot next = animated;
                next.ElapsedSeconds += (float)delta;
                _animatedHud = next;
                _host.ShowHud(next);
                _commands = _host.BuildCommands();
                _canvas?.SetCommands(_commands);
            }

            if (!_captureQueued || _frames < ReadIntEnv("BUSDRIVER_CLASSIC_CAPTURE_FRAMES", 10)) {
                return;
            }

            _captureQueued = false;
            string path = SysEnv.GetEnvironmentVariable("BUSDRIVER_CLASSIC_CAPTURE") ?? string.Empty;
            CaptureAsync(path);
        }

        void ApplyScreenEnvironment(ClassicScreenHost host) {
            string screen = (SysEnv.GetEnvironmentVariable("BUSDRIVER_CLASSIC_SCREEN") ?? "main")
                .Trim().ToLowerInvariant();
            switch (screen) {
                case "missions":
                case "mission_select":
                    string captureMission = SysEnv.GetEnvironmentVariable("BUSDRIVER_CLASSIC_MISSION") ?? string.Empty;
                    if (captureMission.Trim().Length > 0) {
                        // Jumping straight to a specific mission needs the tier switch to be instant.
                        ClassicMissionSelectView.PanelAnimationEnabled = false;
                    }

                    host.ShowMissionSelect();
                    if (captureMission.Trim().Length > 0) {
                        host.MissionSelect?.SelectMission(captureMission.Trim());
                    }
                    break;
                case "hud":
                    host.ShowHud(SampleHudSnapshot());
                    string eventKind = SysEnv.GetEnvironmentVariable("BUSDRIVER_CLASSIC_HUD_EVENT") ?? string.Empty;
                    if (eventKind.Length > 0) {
                        bool bonus = string.Equals(eventKind, "bonus", StringComparison.OrdinalIgnoreCase);
                        GameHudSnapshot eventSnapshot = SampleHudSnapshot();
                        eventSnapshot.ElapsedSeconds = 63f;
                        eventSnapshot.Message = string.Empty;
                        eventSnapshot.ScoreLog = new[] {
                            new ScoreLogEntry {
                                Event = bonus ? ScoreEvent.StopArrived : ScoreEvent.Collision,
                                Points = bonus ? 100 : -100,
                                Accepted = true,
                                ElapsedSeconds = 63f,
                            },
                        };
                        eventSnapshot.ScoreLogCount = eventSnapshot.ScoreLog.Count;
                        _animatedHud = eventSnapshot;
                        host.ShowHud(eventSnapshot);
                    }
                    break;
                case "clock":
                    host.ShowClock(DateTime.Now.ToString("HH:mm"));
                    break;
                case "result":
                case "debrief":
                    host.ShowResult(SampleDebriefing(), 2379, true, 1, SampleResultRows(), "anodern");
                    break;
                case "options":
                case "display":
                    host.ShowOptions(ClassicOptionsPage.Display);
                    break;
                case "keyboard":
                    host.ShowOptions(ClassicOptionsPage.Keyboard);
                    break;
                case "controller":
                    host.ShowOptions(ClassicOptionsPage.Controller);
                    break;
                case "audio":
                    host.ShowOptions(ClassicOptionsPage.Audio);
                    break;
                case "gameplay":
                    host.ShowOptions(ClassicOptionsPage.Gameplay);
                    break;
                case "intro":
                    host.ShowIntro();
                    break;
                case "loading":
                    host.ShowLoading();
                    break;
                case "msgbox":
                    host.ShowMessageBox("Message", "This is the original message-box layout.",
                        UiL10n.Tr("ui_yes", "YES"), UiL10n.Tr("ui_no", "NO"));
                    break;
                case "quit":
                    host.ShowMainMenu();
                    host.ShowQuitConfirm();
                    break;
                default:
                    host.ShowMainMenu();
                    break;
            }

            string initialFocus = SysEnv.GetEnvironmentVariable("BUSDRIVER_CLASSIC_FOCUS") ?? string.Empty;
            if (host.Mode == ClassicScreenMode.MainMenu && initialFocus.Length > 0 &&
                Enum.TryParse(initialFocus, true, out ClassicMenuAction action)) {
                host.MainMenu?.FocusAction(action);
            }

            if (ReadBoolEnv("BUSDRIVER_CLASSIC_SHOW_CREDITS")) {
                host.MainMenu?.ShowCredits();
            }

            _lastHostAction = host.LastAction;
        }

        static GameHudSnapshot SampleHudSnapshot() => new() {
            HasSession = true,
            MissionId = "factory1",
            StopCount = 4,
            ElapsedSeconds = 62f,
            TimeLimit = 250,
            NextStopIndex = 1,
            NextStopLabel = "Grove Park",
            DistanceToNextStop = 120f,
            PassengersOnBoard = 7,
            PassengerCapacity = 30,
            PassengersTransported = 3,
            DisplayedScorePercent = 25,
            ScorePoints = 1234,
            TotalScore = 56789,
            SpeedMs = 8.33f,
            EngineRpm = 1850f,
            Gear = 5,
            GearLabel = "5",
            BrakeFraction = 0.25f,
            LongitudinalG = -0.10f,
            LateralG = 0.04f,
            JerkMs3 = 0.6f,
            RideSatisfaction = 94f,
            Message = "Stop in the marked zone",
        };

        /// <summary>Observed retail debriefing shape (20 passengers / 97% / 409 bonus / 2379 total).</summary>
        static BusDriver.Core.Game.RouteDebriefing SampleDebriefing() => new() {
            MissionId = "schoolbus2",
            ControllerKind = BusDriver.Core.Game.MissionControllerKind.BusLane,
            TimetableAvailable = true,
            PassengersTransported = 20,
            PassengersPoints = 1000,
            PunctualityScore = 97,
            PunctualityPoints = 970,
            DrivingBonusCount = 7,
            DrivingBonusPoints = 409,
            DrivingPenaltyCount = 0,
            DrivingPenaltyPoints = 0,
            TotalScore = 2379,
            MissionTimeSeconds = 642f,
        };

        static string[] SampleResultRows() => new[] {
            "1|anodern|2420",
            "2|NoName|2379",
            "3|NoName|0",
            "4|NoName|0",
            "5|NoName|0",
            "6|NoName|0",
        };

        static HighScoreTable HighScoreTableForTest() {
            HighScoreTable table = HighScoreTable.CreateEmpty();
            table.Insert(new HighScoreEntry("anodern", "", 2420));
            return table;
        }

        void RebuildAndHandleAction() {
            if (_host == null || _canvas == null) {
                return;
            }

            _commands = _host.BuildCommands();
            _canvas.SetCommands(_commands);
            if (_host.LastAction == _lastHostAction) {
                return;
            }

            _lastHostAction = _host.LastAction;
            Console.WriteLine($"ClassicUiPreview: action={_lastHostAction}");
            if (_lastHostAction == "quit") {
                GetTree().Quit(0);
            }
        }

        Vector2 ToVirtual(Vector2 position) {
            Vector2 viewport = GetViewportRect().Size;
            if (viewport.X <= 0 || viewport.Y <= 0) {
                return Vector2.Zero;
            }

            return new Vector2(
                position.X / viewport.X * ClassicWindowCanvas.CanvasWidth,
                position.Y / viewport.Y * ClassicWindowCanvas.CanvasHeight);
        }

        async void CaptureAsync(string path) {
            await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
            try {
                Image image = GetViewport().GetTexture().GetImage();
                Error error = image.SavePng(path);
                Console.WriteLine(error == Error.Ok
                    ? $"ClassicUiPreview: captured {path} ({image.GetWidth()}x{image.GetHeight()})"
                    : $"ClassicUiPreview: capture failed: {error}");
                GetTree().Quit(error == Error.Ok ? 0 : 1);
            } catch (Exception e) {
                Console.WriteLine($"ClassicUiPreview: capture exception: {e}");
                GetTree().Quit(1);
            }
        }

        void RunSelfTest() {
            int checks = 0;
            int failures = 0;
            void Check(bool condition, string description) {
                checks++;
                if (!condition) {
                    failures++;
                    Console.WriteLine($"  FAIL: {description}");
                }
            }

            string previousLocale = UiL10n.Locale;
            var settings = new ClassicOptionsSettings();
            Dictionary<string, string> snapshot = settings.Snapshot();
            try {
                IReadOnlyList<string> locales = UiL10n.SupportedLocales.Count > 0
                    ? UiL10n.SupportedLocales
                    : new[] { "en_us", "zh_cn" };
                var templates = ClassicUiTemplateSet.LoadDefaults();
                var assets = new ClassicUiAssets();
                foreach (string locale in locales) {
                    UiL10n.SetLocale(locale);
                    var tokens = new ClassicUiTokens(locale);
                    var host = new ClassicScreenHost(templates, tokens, assets);

                    List<ClassicDrawCommand> main = host.BuildCommands();
                    Check(main.Count > 40 && Count(main, ClassicDrawKind.Image) > 20,
                        $"{locale}: main menu draws ({main.Count})");
                    Check(host.MainMenu != null && host.MainMenu.Buttons.Count == 4,
                        $"{locale}: main menu has four actions");

                    host.ShowOptions(ClassicOptionsPage.Display);
                    Check(Build(host) > 60, $"{locale}: display options draws");
                    Check(host.Options != null && host.Options.View.Controls.Count >= 20,
                        $"{locale}: display options has controls ({host.Options?.View.Controls.Count})");

                    foreach (ClassicOptionsPage page in Enum.GetValues<ClassicOptionsPage>()) {
                        host.ShowOptions(page);
                        int commands = Build(host);
                        Check(commands > 20, $"{locale}: options page {page} draws ({commands})");
                        Check(host.Options != null && host.Options.View.Controls.Count > 0,
                            $"{locale}: options page {page} has controls");
                    }

                    host.ShowIntro();
                    Check(Build(host) > 5, $"{locale}: intro draws");
                    host.ShowLoading();
                    Check(Build(host) >= 2, $"{locale}: loading draws");
                    host.ShowMainMenu();
                    host.ShowQuitConfirm();
                    Check(Build(host) > 20, $"{locale}: quit confirmation draws");
                    host.CloseModal();
                    host.ShowMessageBox("Message", "Body text",
                        UiL10n.Tr("ui_yes", "YES"), UiL10n.Tr("ui_no", "NO"));
                    Check(Build(host) > 8, $"{locale}: message box draws");
                }

                UiL10n.SetLocale("en_us");
                var englishTokens = new ClassicUiTokens("en_us");
                var englishHost = new ClassicScreenHost(templates, englishTokens, assets);
                ClassicMainMenuView menu = englishHost.MainMenu!;
                Check(menu.FocusedButton?.Action == ClassicMenuAction.Play,
                    "main menu starts with Play focused");
                Check(menu.FocusedButton?.State == ClassicButtonState.Focused,
                    "Play button reports the focused state");
                List<ClassicDrawCommand> focusedDraw = englishHost.BuildCommands();
                bool selectedTint = englishTokens.TryGetColor("menu_but_clr_s", out ClassicUiColor selection) &&
                    focusedDraw.Any(c => c.Kind == ClassicDrawKind.Image &&
                        c.Color.R == selection.R && c.Color.G == selection.G && c.Color.B == selection.B);
                Check(selectedTint, "focused main-menu button uses the selection-colour background");

                int before = menu.FocusIndex;
                Check(menu.HandleKey(Key.Tab, false) && menu.FocusIndex != before, "Tab moves main-menu focus");
                Check(menu.HandleKey(Key.Enter, false) && menu.LastAction.Length > 0,
                    "Enter activates a main-menu button");
                menu.ShowCredits();
                Check(menu.CreditsVisible && menu.Buttons.All(b => b.State == ClassicButtonState.Disabled),
                    "Credits modal disables the main buttons");
                Check(menu.HandleKey(Key.Escape, false) && !menu.CreditsVisible,
                    "Escape closes the Credits modal");

                // Left/Right join the top/bottom pairs, Up/Down join the left/right pairs, and the
                // edges don't wrap. Hovering a button also moves focus there.
                menu.FocusAction(ClassicMenuAction.Play);
                Check(menu.HandleKey(Key.Left, false) && menu.FocusedButton?.Action == ClassicMenuAction.Quit,
                    "Left moves Play to Quit");
                Check(menu.HandleKey(Key.Right, false) && menu.FocusedButton?.Action == ClassicMenuAction.Play,
                    "Right moves Quit to Play");
                Check(menu.HandleKey(Key.Down, false) && menu.FocusedButton?.Action == ClassicMenuAction.Options,
                    "Down moves Play to Options");
                Check(menu.HandleKey(Key.Up, false) && menu.FocusedButton?.Action == ClassicMenuAction.Play,
                    "Up moves Options to Play");
                menu.FocusAction(ClassicMenuAction.Quit);
                Check(menu.HandleKey(Key.Down, false) && menu.FocusedButton?.Action == ClassicMenuAction.About,
                    "Down moves Quit to About");
                Check(menu.HandleKey(Key.Up, false) && menu.FocusedButton?.Action == ClassicMenuAction.Quit,
                    "Up moves About to Quit");
                menu.FocusAction(ClassicMenuAction.Quit);
                ClassicMenuButton playButton = menu.Buttons.First(b => b.Action == ClassicMenuAction.Play);
                var playCenter = new Vector2(
                    playButton.Area.Left + playButton.Area.Width / 2f,
                    ClassicWindowCanvas.CanvasHeight - playButton.Area.Top + playButton.Area.Height / 2f);
                Check(menu.HandleMouseMove(playCenter) &&
                      menu.FocusedButton?.Action == ClassicMenuAction.Play,
                    "mouse hover moves main-menu focus to Play");
                englishHost.ShowMainMenu();
                Check(englishHost.MainMenu?.FocusedButton?.Action == ClassicMenuAction.Play,
                    "re-entering the main menu resets focus to Play");

                // Options cvar round-trip: starting from the persisted values, adjust a display row
                // through the original arrow id and read the cvar back. Snapshot/restore keeps the
                // test from changing the player's config.cfg.
                englishHost.ShowOptions(ClassicOptionsPage.Display);
                ClassicOptionsView options = englishHost.Options!;
                ClassicControl? resolution = options.View.Controls.FirstOrDefault(
                    c => c.Id == 130 && c.Entity.ClassName == "ui_kbd_button");
                Check(resolution != null, "display options exposes the resolution row");
                string modeBefore = UiSettings.GetString("r_mode");
                if (resolution != null) {
                    options.Settings.Activate(resolution.Id, 1);
                    Check(UiSettings.GetString("r_mode") != modeBefore, "resolution arrow writes r_mode");
                    Check(options.Settings.TextFor(resolution.Entity)?.Contains('x') == true,
                        "resolution label follows the cvar");
                    options.Settings.Activate(resolution.Id, -1);
                }

                ClassicControl? resolutionArrow = options.View.Controls.FirstOrDefault(
                    c => c.Id == 120 && c.Entity.ClassName == "ui_no_focus_button");
                Check(resolutionArrow != null, "display options exposes the resolution right arrow");
                if (resolutionArrow != null) {
                    var center = new Vector2(
                        resolutionArrow.Area.Left + resolutionArrow.Area.Width / 2f,
                        ClassicWindowCanvas.CanvasHeight - resolutionArrow.Area.Top +
                        resolutionArrow.Area.Height / 2f);
                    string beforeClick = UiSettings.GetString("r_mode");
                    options.HandleMouseButton(true, center);
                    options.HandleMouseButton(false, center);
                    Check(options.Page == ClassicOptionsPage.Display,
                        "clicking a page arrow does not switch tabs");
                    Check(UiSettings.GetString("r_mode") != beforeClick,
                        "clicking the resolution arrow writes r_mode");
                }

                ClassicControl? audioTab = options.View.Controls.FirstOrDefault(
                    c => c.Name == "Audio" && c.Entity.ClassName == "ui_blinking_button");
                Check(audioTab != null, "options shell exposes the Audio tab");
                if (audioTab != null) {
                    var center = new Vector2(
                        audioTab.Area.Left + audioTab.Area.Width / 2f,
                        ClassicWindowCanvas.CanvasHeight - audioTab.Area.Top + audioTab.Area.Height / 2f);
                    options.HandleMouseButton(true, center);
                    options.HandleMouseButton(false, center);
                    Check(options.Page == ClassicOptionsPage.Audio, "clicking the Audio tab switches pages");
                }

                options.SetPage(ClassicOptionsPage.Audio);
                ClassicControl? musicVolume = options.View.Controls.FirstOrDefault(
                    c => c.Id == 230 && c.Entity.ClassName == "ui_kbd_button");
                Check(musicVolume != null, "audio options exposes the music-volume row");
                float volumeBefore = UiSettings.GetFloat("s_music_volume", 0.8f);
                if (musicVolume != null && volumeBefore < 1f) {
                    options.Settings.Activate(musicVolume.Id, 1);
                    Check(UiSettings.GetFloat("s_music_volume") > volumeBefore,
                        "music-volume arrow writes s_music_volume");
                }

                options.SetPage(ClassicOptionsPage.Gameplay);
                ClassicUiEntity? unitsRow = options.FindPageEntity(330, "ui::text_common");
                Check(unitsRow != null, "gameplay options exposes the speed-unit row");
                int mphBefore = UiSettings.GetInt("g_mph", 1);
                if (unitsRow != null) {
                    options.Settings.Activate(unitsRow.GetInt("id"), 1);
                    Check(UiSettings.GetInt("g_mph") != mphBefore, "speed-unit arrow writes g_mph");
                }

                Check(englishHost.BuildCommands().Count > 0, "screen host rebuilds after navigation");

                string? previousSaveDirectory =
                    SysEnv.GetEnvironmentVariable(MissionResultStore.SaveDirectoryEnv);
                string selftestSaveDirectory = Path.Combine(Path.GetTempPath(),
                    "busdriver-classic-ui-selftest-" + SysEnv.ProcessId);
                Directory.CreateDirectory(selftestSaveDirectory);
                SysEnv.SetEnvironmentVariable(MissionResultStore.SaveDirectoryEnv,
                    selftestSaveDirectory);

                englishHost.ShowMissionSelect();
                ClassicMissionSelectView mission = englishHost.MissionSelect!;
                Check(englishHost.Mode == ClassicScreenMode.MissionSelect, "mission-select screen entered");
                Check(mission.Missions.Count > 0, "mission-select tier has missions");
                Check(Build(englishHost) > 100, "mission-select screen draws");
                Check(mission.SelectedMission != null, "mission-select starts with a preview selection");
                Check(mission.FocusedControl != null && Math.Abs(mission.FocusedControl.Area.Width - 108f) < 1f,
                    "focused mission card keeps its authored width");
                List<ClassicDrawCommand> missionDraw = englishHost.BuildCommands();
                bool missionFocusTint = englishTokens.TryGetColor("menu_but_clr_s",
                        out ClassicUiColor missionSelection) &&
                    missionDraw.Any(c => c.Kind == ClassicDrawKind.Image &&
                        c.Color.R == missionSelection.R && c.Color.G == missionSelection.G &&
                        c.Color.B == missionSelection.B);
                Check(missionFocusTint, "focused mission card uses the selection-colour background");
                List<ClassicControl> missionCards = mission.Controls
                    .Where(control => control.Id > 1000).ToList();
                Check(missionCards.Count == 6, "mission column keeps six card rows");
                Check(missionCards.All(control => control.LookTemplateOverride.Length > 0),
                    "mission cards select a played-state look");
                Check(missionDraw.All(command =>
                        !command.TexturePath.EndsWith("/star.mat", StringComparison.OrdinalIgnoreCase) &&
                        !command.TexturePath.EndsWith("/star_gold.mat", StringComparison.OrdinalIgnoreCase)),
                    "unplayed mission cards show no star");
                Check(missionDraw.Any(command => command.TexturePath.StartsWith(
                        "/material/ui/icon/", StringComparison.OrdinalIgnoreCase)),
                    "mission icons are drawn below the map");

                var selftestStore = new MissionSaveStore(selftestSaveDirectory);
                selftestStore.RecordScore("factory1", "Tester", "00:00", 1500);
                mission.SelectTier(2, focusFirst: true);
                mission.SelectTier(1, focusFirst: true);
                ClassicControl? playedCard = mission.Controls.FirstOrDefault(control => control.Id == 1101);
                Check(playedCard != null &&
                      string.Equals(playedCard.LookTemplateOverride, "btn.15", StringComparison.Ordinal),
                    "played mission card uses the gold-score look");
                Check(mission.BuildCommands().Any(command =>
                        command.TexturePath.EndsWith("/star_gold.mat", StringComparison.OrdinalIgnoreCase)),
                    "played mission card shows the gold star");
                selftestStore.RecordScore("factory5", "Tester", "00:00", 500);
                mission.SelectTier(2, focusFirst: true);
                mission.SelectTier(1, focusFirst: true);
                ClassicControl? normalCard = mission.Controls.FirstOrDefault(control => control.Id == 1102);
                Check(normalCard != null &&
                      string.Equals(normalCard.LookTemplateOverride, "btn.2", StringComparison.Ordinal),
                    "normal-score mission card uses the grey-star look");
                Check(mission.BuildCommands().Any(command =>
                        command.TexturePath.EndsWith("/star.mat", StringComparison.OrdinalIgnoreCase)),
                    "normal-score mission card shows the grey star");

                ClassicDrawCommand? mapCommand = missionDraw.FirstOrDefault(command =>
                    command.TexturePath.EndsWith("/material/ui/mission/map.mat", StringComparison.OrdinalIgnoreCase));
                string overlayPath = "/material/ui/mission/" + mission.SelectedMission?.MissionId + ".mat";
                ClassicDrawCommand? overlayCommand = missionDraw.FirstOrDefault(command =>
                    string.Equals(command.TexturePath, overlayPath, StringComparison.OrdinalIgnoreCase));
                bool mapCropped = mapCommand is { } map &&
                    map.Kind == ClassicDrawKind.Image &&
                    map.Source.Width < 1024f && map.Source.Height < 1024f;
                Check(mapCropped, "mission map crops the 1024 base map to the mission region");
                bool overlayInside = overlayCommand is { } route && mapCommand is { } mapRect &&
                    route.Kind == ClassicDrawKind.Image &&
                    route.Rect.Left >= mapRect.Rect.Left - 1f &&
                    route.Rect.Bottom <= mapRect.Rect.Bottom + 1f;
                Check(overlayInside, "mission route overlay is scaled inside the map panel");
                ClassicControl? firstMissionCard = mission.FocusedControl;
                Check(firstMissionCard != null && firstMissionCard.Id > 1000,
                    "mission list owns the initial focus");
                float firstCardTop = firstMissionCard?.Area.Top ?? 0f;
                englishHost.HandleKey(Key.Down, false);
                Check(mission.FocusedControl != null && mission.FocusedControl.Id > 1000 &&
                      mission.FocusedControl.Area.Top <= firstCardTop + 0.5f,
                    "Down moves to the lower mission card");
                englishHost.HandleKey(Key.Up, false);
                Check(mission.FocusedControl != null && mission.FocusedControl.Id > 1000 &&
                      mission.FocusedControl.Area.Top >= firstCardTop - 0.5f,
                    "Up moves back to the upper mission card");
                englishHost.HandleKey(Key.Enter, false);
                Check(englishHost.LastAction.StartsWith("mission:", StringComparison.Ordinal),
                    "Enter on a mission card launches it without moving focus to Start");
                Check(mission.FocusedControl != null && mission.FocusedControl.Id > 1000,
                    "mission-list focus survives launching");

                ClassicControl? startControl = mission.Controls.FirstOrDefault(c => c.Id == 100);
                if (startControl != null) {
                    Check(mission.FocusUnit(startControl.Entity.UnitName) &&
                          mission.FocusedControl?.Id == 100 &&
                          mission.FocusedControl?.State == ClassicButtonState.Focused,
                        "mission start button takes visible focus");
                    float startTop = ClassicWindowCanvas.CanvasHeight - startControl.Area.Top;
                    List<ClassicDrawCommand> startDraw = englishHost.BuildCommands();
                    bool startTint = startDraw.Any(c => c.Kind == ClassicDrawKind.Image &&
                        c.Color.R == missionSelection.R && c.Color.G == missionSelection.G &&
                        c.Color.B == missionSelection.B &&
                        c.Rect.Left >= startControl.Area.Left - 2f &&
                        c.Rect.Right <= startControl.Area.Right + 2f &&
                        c.Rect.Top >= startTop - 2f &&
                        c.Rect.Bottom <= startTop + startControl.Area.Height + 2f);
                    Check(startTint, "mission start button paints the selection-colour bands");
                    englishHost.HandleKey(Key.Enter, false);
                    Check(englishHost.LastAction.StartsWith("mission:", StringComparison.Ordinal),
                        "Enter on Start launches the selected mission");
                }
                int tierBefore = mission.Tier;
                for (int tier = 0; tier < mission.TierCountValue; tier++) {
                    mission.SelectTier(tier, focusFirst: true);
                    int cardCount = mission.Controls.Count(control => control.Id > 1000);
                    Check(cardCount == 6, $"tier {tier} keeps six mission rows");
                    Check(mission.Controls.Where(control => control.Id > 1000)
                        .All(control => control.Area.Width >= 80f && control.Area.Width <= 110f),
                        $"tier {tier} keeps authored card widths");
                }

                mission.SelectTier(2, focusFirst: true);
                mission.SelectTier(1, focusFirst: true);
                mission.Tick(0.4f);
                float settledTop = mission.Controls.First(control => control.Id == 1101).Area.Top;
                mission.SelectTier(2, focusFirst: true);
                mission.SelectTier(1, focusFirst: true);
                mission.Tick(0.1f);
                float slidingTop = mission.Controls.First(control => control.Id == 1101).Area.Top;
                Check(slidingTop < settledTop - 10f, "mission column slides in from the bottom");
                mission.Tick(0.4f);
                Check(Math.Abs(mission.Controls.First(control => control.Id == 1101).Area.Top - settledTop) < 1f,
                    "mission column settles at its authored y");

                mission.SelectTier(tierBefore, focusFirst: true);
                englishHost.HandleKey(Key.Pagedown, false);
                Check(mission.Tier != tierBefore, "PageDown switches mission tier");
                Check(mission.FocusedControl != null &&
                      Math.Abs(mission.FocusedControl.Area.Width - 108f) < 1f,
                    "new mission tier keeps the authored card width");
                englishHost.HandleKey(Key.Left, false);
                Check(mission.Tier == tierBefore, "Left switches back to the previous mission tier");
                Check(englishHost.MissionSelect?.ChooseSelected() == true &&
                      englishHost.LastAction.StartsWith("mission:"),
                    "Start emits the selected mission");
                englishHost.ShowMissionSelect();
                Check(englishHost.HandleKey(Key.Escape, false) &&
                      englishHost.Mode == ClassicScreenMode.MainMenu,
                    "Escape returns from mission select");
                SysEnv.SetEnvironmentVariable(MissionResultStore.SaveDirectoryEnv,
                    previousSaveDirectory);

                // Electrified vehicles have no diesel gearbox: the classic gear slot must mirror the
                // driver's D/N/R selector instead of reporting a permanent N.
                Check(GameHudView.ResolveGear(null, true, DriveSelector.Drive) == (1, "D") &&
                      GameHudView.ResolveGear(null, true, DriveSelector.Reverse) == (-1, "R") &&
                      GameHudView.ResolveGear(null, true, DriveSelector.Neutral) == (0, "N"),
                    "electrified gear slot follows the D/N/R selector");
                Check(GameHudView.ResolveGear(null, false, DriveSelector.Drive) == (0, "N"),
                    "a vehicle without a powertrain keeps the neutral gear slot");

                englishHost.ShowHud(SampleHudSnapshot());
                Check(englishHost.Mode == ClassicScreenMode.Hud, "classic HUD screen entered");
                Check(Build(englishHost) > 100, "classic HUD draws");
                Check(englishHost.Hud?.TextFor("Speed10") == "3", "HUD speed tens follow the snapshot");
                var faster = SampleHudSnapshot();
                faster.SpeedMs = 13.9f;
                englishHost.ShowHud(faster);
                Check(englishHost.Hud?.TextFor("Speed10") == "5", "HUD speed updates when the snapshot changes");
                Check(englishHost.Hud?.TextFor("NumSit") == "7", "HUD passenger count follows the snapshot");
                Check(englishHost.Hud?.TextForId(2150) == "0", "driver face starts grey");

                // Top-left points / top-right total score use the original barrel slots.
                var hud = englishHost.Hud!;
                Check(hud.TextForId(2130) == "0" && hud.TextForId(2120) == "0" &&
                      hud.TextForId(2110) == "0" && hud.TextForId(2100) == "0",
                    "HUD points barrel starts at zero");
                Check(hud.TextForId(2240) == "5" && hud.TextForId(2230) == "6" &&
                      hud.TextForId(2220) == "7" && hud.TextForId(2210) == "8" &&
                      hud.TextForId(2200) == "9", "HUD total-score barrel follows the snapshot");
                Check(hud.TextForId(250) == "5", "HUD gear slot follows the engaged gear");

                List<ClassicDrawCommand> hudCommands = englishHost.BuildCommands();
                ClassicDrawCommand? rpmNeedle = hudCommands.FirstOrDefault(command =>
                    command.Kind == ClassicDrawKind.Image &&
                    command.TexturePath.EndsWith("/hud/arrow.mat", StringComparison.OrdinalIgnoreCase) &&
                    Math.Abs(command.AngleDegrees) > 0.01f);
                Check(rpmNeedle.HasValue && Math.Abs(rpmNeedle.Value.AngleDegrees - (-3.075f)) < 0.5f,
                    "HUD tachometer needle angle follows engine RPM");
                Check(rpmNeedle is { } rpmNeedleCommand &&
                      Math.Abs(rpmNeedleCommand.PivotX - 960f) < 0.1f &&
                      Math.Abs(rpmNeedleCommand.PivotY - 756f) < 0.1f &&
                      rpmNeedleCommand.Rect.Width < 12f && rpmNeedleCommand.Rect.Height <= 34f &&
                      rpmNeedleCommand.Clip is { } rpmClip &&
                      Math.Abs(rpmClip.Left - 900f) < 0.1f && Math.Abs(rpmClip.Top - 696f) < 0.1f &&
                      Math.Abs(rpmClip.Width - 120f) < 0.1f && Math.Abs(rpmClip.Height - 64f) < 0.1f,
                    "HUD tachometer needle sits inside the dial and clips to its face");
                ClassicDrawCommand? brakeNeedle = hudCommands.FirstOrDefault(command =>
                    command.Kind == ClassicDrawKind.Image &&
                    command.TexturePath.EndsWith("/hud/arrow.mat", StringComparison.OrdinalIgnoreCase) &&
                    Math.Abs(command.AngleDegrees) < 0.01f);
                Check(brakeNeedle.HasValue && Math.Abs(brakeNeedle.Value.Rect.Left - 804f) < 1f,
                    "HUD brake needle follows measured longitudinal G");
                Check(brakeNeedle is { } brakeNeedleCommand && brakeNeedleCommand.Clip is { } brakeClip &&
                      Math.Abs(brakeClip.Top - 704f) < 0.1f &&
                      Math.Abs(brakeClip.Bottom - 752f) < 0.1f,
                    $"HUD brake needle clips to the brake panel " +
                    (brakeNeedle is { } dbg && dbg.Clip is { } dc
                        ? $"({dc.Left:0.#},{dc.Top:0.#},{dc.Width:0.#},{dc.Height:0.#})"
                        : "(no clip)"));
                // LED message strip: authored light background/grid/frame plus the original
                // penalty popup (txt.16) and scrolling description (scroll.sii portal).
                var eventSnapshot = SampleHudSnapshot();
                eventSnapshot.ElapsedSeconds = 63f;
                eventSnapshot.Message = string.Empty;
                eventSnapshot.ScoreLog = new[] {
                    new ScoreLogEntry {
                        Event = ScoreEvent.Collision,
                        Points = -100,
                        Accepted = true,
                        ElapsedSeconds = 63f,
                    },
                };
                eventSnapshot.ScoreLogCount = eventSnapshot.ScoreLog.Count;
                englishHost.ShowHud(eventSnapshot);
                Check(englishHost.Hud?.TextFor("ScaledMessage") == "1|FFFFFFFF|PENALTY -100",
                    "penalty popup starts at scale 1");
                Check(englishHost.Hud?.TextForId(2150) == "2" &&
                      englishHost.BuildCommands().Any(command =>
                          command.TexturePath.EndsWith("/emo_ride2.mat",
                              StringComparison.OrdinalIgnoreCase)),
                    "penalty turns the driver face red");
                Check(englishHost.Hud?.TextForId(2130) == "-" &&
                      englishHost.Hud?.TextForId(2120) == "1" &&
                      englishHost.Hud?.TextForId(2110) == "0" &&
                      englishHost.Hud?.TextForId(2100) == "0",
                    "penalty event fills the points barrel with -100");
                Check(englishHost.Hud?.ScrollPainter.Text ==
                      "OVERBRAKING - DISTRESSED PASSENGERS -100",
                    "penalty event queues the original scrolling description");
                float scrollStart = englishHost.Hud?.ScrollPainter.OffsetX ?? 0f;
                List<ClassicDrawCommand> ledCommands = englishHost.BuildCommands();
                Check(ledCommands.Any(command => command.Kind == ClassicDrawKind.ScrollText),
                    "HUD emits the scroll.sii LED text layer");
                Check(ledCommands.Any(command => command.Kind == ClassicDrawKind.Image &&
                      command.TexturePath.EndsWith("/light_field.mat", StringComparison.OrdinalIgnoreCase) &&
                      command.Rect.Left >= 210f && command.Rect.Right <= 812f &&
                      command.Rect.Top <= 20f && command.Rect.Bottom <= 90f),
                    "HUD slides the message LED background to the top of the screen");

                var eventLater = eventSnapshot;
                eventLater.ElapsedSeconds = 63.5f;
                englishHost.ShowHud(eventLater);
                Check((englishHost.Hud?.TextFor("ScaledMessage") ?? string.Empty).StartsWith("1.4|"),
                    "penalty popup grows over its one-second lifetime");
                Check((englishHost.Hud?.ScrollPainter.OffsetX ?? 0f) > scrollStart,
                    "scrolling description advances");

                var eventExpired = eventLater;
                eventExpired.ElapsedSeconds = 64.2f;
                englishHost.ShowHud(eventExpired);
                Check(englishHost.Hud?.TextFor("ScaledMessage") == null,
                    "penalty popup ends after one second");

                var faceGrey = eventExpired;
                faceGrey.ElapsedSeconds = 66.2f;
                englishHost.ShowHud(faceGrey);
                Check(englishHost.Hud?.TextForId(2150) == "0" &&
                      englishHost.BuildCommands().Any(command =>
                          command.TexturePath.EndsWith("/emo_ride0.mat",
                              StringComparison.OrdinalIgnoreCase)),
                    "driver face returns grey after three seconds");
                Check(englishHost.Hud?.TextForId(2130) == "0" &&
                      englishHost.Hud?.TextForId(2120) == "0" &&
                      englishHost.Hud?.TextForId(2110) == "0" &&
                      englishHost.Hud?.TextForId(2100) == "0",
                    "points barrel returns to zero with the grey face");

                var bonus = faceGrey;
                bonus.ElapsedSeconds = 67f;
                bonus.ScoreLog = new[] {
                    eventSnapshot.ScoreLog[0],
                    new ScoreLogEntry {
                        Event = ScoreEvent.StopArrived,
                        Points = 100,
                        Accepted = true,
                        ElapsedSeconds = 67f,
                    },
                };
                bonus.ScoreLogCount = bonus.ScoreLog.Count;
                englishHost.ShowHud(bonus);
                Check(englishHost.Hud?.TextForId(2150) == "1" &&
                      englishHost.BuildCommands().Any(command =>
                          command.TexturePath.EndsWith("/emo_ride1.mat",
                              StringComparison.OrdinalIgnoreCase)),
                    "bonus turns the driver face green");
                Check(englishHost.Hud?.TextForId(2130) == "0" &&
                      englishHost.Hud?.TextForId(2120) == "1" &&
                      englishHost.Hud?.TextForId(2110) == "0" &&
                      englishHost.Hud?.TextForId(2100) == "0",
                    "bonus event fills the points barrel with +100");

                // Original bottom-left navigation map (g_show_map_classic). The authored map group adds the
                // frame/light grid/labels and one live MiniMap layer; the distance readout is the
                // three barrel digit slots 2020/2010/2000.
                var hudView = englishHost.Hud!;
                int hiddenMapCommands = Build(englishHost);
                Check(hudView.SetShowMap(true), "HUD map group can be enabled");
                int visibleMapCommands = Build(englishHost);
                Check(visibleMapCommands > hiddenMapCommands + 40, "HUD map group adds the original frame and grid");
                Check(englishHost.BuildCommands().Any(command => command.Kind == ClassicDrawKind.MiniMap),
                    "HUD map group emits the live minimap layer");
                Check(hudView.TextForId(2020) == "0" && hudView.TextForId(2010) == "1" &&
                      hudView.TextForId(2000) == "2", "HUD map distance digits follow the snapshot");
                Check(hudView.SetShowMap(false), "HUD map group can be hidden again");

                englishHost.ShowResult(SampleDebriefing(), 2379, true, 1, SampleResultRows(), "anodern");
                Check(englishHost.Mode == ClassicScreenMode.Result && Build(englishHost) > 80,
                    "classic result screen draws the MissionEnd panel");
                Check(englishHost.Result?.TextFor(ClassicResultView.TotalId) == "2379",
                    "result grand total follows the debriefing");
                Check(englishHost.Result?.TextFor(3002) == "20", "result passengers counter");
                Check(englishHost.Result?.TextFor(3012) == "97%", "result punctuality percent");
                Check(englishHost.Result?.TextFor(3034) == "0", "result penalty points");
                Check(englishHost.Result?.TextFor(3101) == "2|NoName|2379",
                    "result high-score rows use the txt.20 arguments");
                Check(englishHost.Result?.TextFor(3203) == "anodern_",
                    "result name input is rendered in the pending high-score row");
                Check(englishHost.Result?.Append('x') == true && englishHost.Result?.TextFor(3203) == "anodernx_",
                    "result name input accepts typed characters");
                Check(englishHost.Result?.Backspace() == true && englishHost.Result?.TextFor(3203) == "anodern_",
                    "result name input backspace");
                Check(ClassicResultView.PendingRank(HighScoreTableForTest(), 2379) == 1,
                    "result pending rank follows the insertion rule");

                englishHost.ShowClock("09:41");
                Check(englishHost.Mode == ClassicScreenMode.Clock && Build(englishHost) > 0,
                    "classic clock overlay draws");

                englishHost.ShowOptions(ClassicOptionsPage.Display);
                Check(englishHost.Mode == ClassicScreenMode.Options, "options screen entered");
                Check(englishHost.HandleKey(Key.Escape, false) &&
                      englishHost.Mode == ClassicScreenMode.MainMenu, "Escape returns from options");

                int mainCommands = englishHost.BuildCommands().Count;
                englishHost.ShowQuitConfirm();
                Check(englishHost.BuildCommands().Count > mainCommands, "quit confirmation overlays the menu");
                Check(englishHost.HandleKey(Key.Enter, false) && englishHost.LastAction == "quit",
                    "Enter on the focused Yes button emits quit");

                englishHost.ShowMessageBox("Title", "Body", "Yes", "No");
                Check(englishHost.HandleKey(Key.Enter, false) && englishHost.LastAction.StartsWith("msgbox:"),
                    "message-box button emits its id");
            } finally {
                settings.Restore(snapshot);
                UiSettings.Save();
                if (!string.IsNullOrEmpty(previousLocale)) {
                    UiL10n.SetLocale(previousLocale);
                }
            }

            Console.WriteLine(failures == 0
                ? $"ClassicUiPreview PASS ({checks} checks, {_commands.Count} commands, screen={_host?.ScreenName})"
                : $"ClassicUiPreview FAIL ({failures}/{checks} checks, screen={_host?.ScreenName})");
            GetTree().Quit(failures == 0 ? 0 : 1);
        }

        int Build(ClassicScreenHost host) {
            List<ClassicDrawCommand> commands = host.BuildCommands();
            return commands.Count;
        }

        static int Count(List<ClassicDrawCommand> commands, ClassicDrawKind kind) =>
            commands.Count(c => c.Kind == kind);

        void ReportMissingAssets() {
            if (_assets == null) {
                return;
            }

            int missingTextures = 0;
            string firstMissing = string.Empty;
            int missingFonts = 0;
            foreach (ClassicDrawCommand command in _commands) {
                if (command.Kind == ClassicDrawKind.Image && _assets.GetTexture(command.TexturePath) == null) {
                    if (missingTextures == 0) {
                        firstMissing = command.TexturePath;
                    }

                    missingTextures++;
                } else if (command.Kind == ClassicDrawKind.Text &&
                           _assets.GetFace(command.FontPath ?? string.Empty) == null) {
                    missingFonts++;
                }
            }

            Console.WriteLine($"ClassicUiPreview: missingTextures={missingTextures}" +
                              $"{(firstMissing.Length > 0 ? " first=" + firstMissing : string.Empty)}" +
                              $" missingFonts={missingFonts}");
        }

        void DumpCommands() {
            for (int i = 0; i < _commands.Count; i++) {
                ClassicDrawCommand c = _commands[i];
                if (c.Kind == ClassicDrawKind.Image) {
                    Console.WriteLine($"CMD {i:D3} IMG {c.TexturePath} dst=({c.Rect.Left:0.#},{c.Rect.Top:0.#}) " +
                                      $"{c.Rect.Width:0.#}x{c.Rect.Height:0.#} src=({c.Source.Left:0.#},{c.Source.Top:0.#}) " +
                                      $"{c.Source.Width:0.#}x{c.Source.Height:0.#} color={c.Color} tile={c.Tile}");
                } else {
                    Console.WriteLine($"CMD {i:D3} TXT '{c.Text}' font={c.FontPath} " +
                                      $"at=({c.Rect.Left:0.#},{c.Rect.Top:0.#}) color={c.Color}");
                }
            }
        }

        int Count(ClassicDrawKind kind) => Count(_commands, kind);

        static int ReadIntEnv(string name, int fallback) {
            string? raw = SysEnv.GetEnvironmentVariable(name);
            return int.TryParse(raw, out int value) && value > 0 ? value : fallback;
        }

        static bool ReadBoolEnv(string name) {
            string? raw = SysEnv.GetEnvironmentVariable(name);
            return raw != null && (raw == "1" || raw.Equals("true", StringComparison.OrdinalIgnoreCase));
        }
    }
}
