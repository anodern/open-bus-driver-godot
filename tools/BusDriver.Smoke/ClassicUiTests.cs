using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.Ui.Classic;

namespace BusDriver.Smoke;

/// <summary>
/// Headless acceptance tests for the original UI data layer
/// (<see cref="ClassicUiDocument"/>, <see cref="ClassicUiTemplateSet"/>,
/// <see cref="ClassicUiValue"/> and <see cref="ClassicUiText"/>).
///
/// <para>The in-memory checks pin the SII shape, the <c>&amp;HEX</c> float form used by
/// <c>ghud.sii</c>, the <c>my_children</c> tree and the template <c>%N</c> substitution. The
/// real-data checks run only when the user-provided base is mounted, so the command stays usable
/// without game data.</para>
/// </summary>
internal static class ClassicUiTests {
    static int _checks;
    static int _failures;

    public static int Run() {
        _checks = 0;
        _failures = 0;

        TestEntityTreeAndLayout();
        TestUnsetAreaAndHexFloats();
        TestValueSplittingAndTemplateSubstitution();
        TestHandlersAreNotViews();
        TestMissingChildReferenceIsReported();
        TestPmlImages();
        TestPmlTextAndAlignment();
        TestFramePml();
        TestScreenCatalog();
        TestRealDocuments();

        Console.WriteLine($"ClassicUiTests: {_checks} checks, {_failures} failures");
        if (_failures == 0) {
            Console.WriteLine("ClassicUiTests PASS");
            return 0;
        }

        Console.WriteLine("ClassicUiTests FAIL");
        return 1;
    }

    static void TestEntityTreeAndLayout() {
        const string text = """
SiiNunit
{
 ui::window : .entity0
 {
  coords_l: 0
  coords_r: 1024
  coords_t: 768
  coords_b: 0
  my_children: 2
  my_children[0]: .entity1
  my_children[1]: .entity3
  name: window
  window_handler: .handler
 }
 ui::group : .entity1
 {
  coords_l: 0
  coords_r: 300
  coords_t: 676
  coords_b: 155
  my_children: 1
  my_children[0]: .entity2
  my_parent: .entity0
  name: Credits
 }
 ui::text_common : .entity2
 {
  coords_l: 16
  coords_r: 296
  coords_t: 672
  coords_b: 640
  look_template: txt.3
  value: "Hello"
  my_parent: .entity1
 }
 ui::text : .entity3
 {
  coords_l: 0
  coords_r: 300
  coords_t: 676
  coords_b: 155
  text: "<img src=/material/ui/white.mat>"
  my_parent: .entity0
 }
 main_menu : .handler
 {
  window_link: .entity0
 }
}
""";

        ClassicUiDocument doc = ClassicUiDocument.ParseText(text, "inline");
        Check(doc.Windows.Count == 1, $"one window parsed ({doc.Windows.Count})");
        Check(doc.Roots.Count == 1, $"one root parsed ({doc.Roots.Count})");
        Check(doc.Units.Count == 4, $"four view units parsed ({doc.Units.Count})");

        ClassicUiEntity? window = doc.Find(".entity0");
        Check(window != null && window.IsWindow, "root unit is a ui::window");
        Check(window != null && window.Children.Count == 2, "window has two children");
        Check(window != null && window.Get("name") == "window", "quoted name is unquoted");
        Check(window != null && window.GetInt("id", -1) == -1, "missing id falls back");

        ClassicUiEntity? group = doc.Find(".entity1");
        Check(group != null && group.Parent == window, "group parent linked");
        Check(group != null && group.Children.Count == 1, "group has one child");
        Check(group != null && group.Children[0].UnitName == ".entity2", "group child order preserved");

        ClassicUiEntity? label = doc.Find(".entity2");
        Check(label != null && label.Parent == group, "text_common parent linked");
        Check(label != null && label.Get("look_template") == "txt.3", "look_template read as text");
        Check(label != null && label.Get("value") == "Hello", "value read as text");

        if (window != null && window.TryGetCoords(out ClassicUiRect rect)) {
            Check(rect.Width == 1024f && rect.Height == 768f,
                $"coords decoded ({rect.Width}x{rect.Height})");
        } else {
            Check(false, "window coords decoded");
        }

        Check(doc.Handlers.ContainsKey(".handler"), "handler unit recorded separately");
        Check(!doc.Units.ContainsKey(".handler"), "handler unit is not a view entity");
    }

    static void TestUnsetAreaAndHexFloats() {
        Check(ClassicUiValue.TryParseFloat("&4327fffc", out float decimalFloat),
            "&HEX float parses");
        Check(Math.Abs(decimalFloat - 167.99998f) < 0.001f,
            $"&HEX float value ({decimalFloat})");

        Check(ClassicUiValue.TryParseFloat("&7fc00000", out float nan) && float.IsNaN(nan),
            "NaN bit pattern parses as NaN");

        // The shipped ghud.sii uses this finite bit pattern for all four area corners when the
        // editor never wrote an area. It is not NaN, so the entity layer has to reject it by shape.
        Check(ClassicUiValue.TryParseFloat("&ff7d87d7", out float sentinel),
            "editor area sentinel parses as a float");
        Check(Math.Abs(sentinel) > 1e30f, $"editor area sentinel is an absurd magnitude ({sentinel})");

        const string text = """
SiiNunit
{
 ui::text : .entity0
 {
  coords_l: 0
  coords_r: 100
  coords_t: 50
  coords_b: 0
  area_l: &ff7d87d7
  area_r: &ff7d87d7
  area_t: &ff7d87d7
  area_b: &ff7d87d7
 }
 ui::text : .entity1
 {
  coords_l: 0
  coords_r: 100
  coords_t: 50
  coords_b: 0
  area_l: 0
  area_r: 0
  area_t: 0
  area_b: 0
 }
 ui::text : .entity2
 {
  coords_l: 856
  coords_r: 984
  coords_t: 354
  coords_b: 322
  area_l: 0
  area_r: 0
  area_t: -64
  area_b: -64
 }
}
""";

        ClassicUiDocument doc = ClassicUiDocument.ParseText(text);
        ClassicUiEntity? nanArea = doc.Find(".entity0");
        ClassicUiEntity? zeroArea = doc.Find(".entity1");
        ClassicUiEntity? degenerateArea = doc.Find(".entity2");
        Check(nanArea != null && nanArea.TryGetCoords(out _), "NaN area still has valid coords");
        Check(nanArea != null && !nanArea.TryGetArea(out _), "editor area sentinel is treated as unset");
        Check(zeroArea != null && !zeroArea.TryGetArea(out _), "all-zero area is treated as unset");
        Check(degenerateArea != null && !degenerateArea.TryGetArea(out _),
            "zero-width area is treated as unset");
    }

    static void TestValueSplittingAndTemplateSubstitution() {
        IReadOnlyList<string> args = ClassicUiValue.SplitArgs("0/normal_a|1|FF|0/focused_a|00|0|0");
        Check(args.Count == 7, $"seven value arguments split ({args.Count})");
        Check(args[0] == "0/normal_a" && args[6] == "0", "value argument contents");

        IReadOnlyList<string> empty = ClassicUiValue.SplitArgs("@@ui_quit@@||<ret>");
        Check(empty.Count == 3 && empty[0] == "@@ui_quit@@" && empty[1].Length == 0 && empty[2] == "<ret>",
            "empty value fields are preserved");

        Check(ClassicUiText.ApplyTemplate("a%0b%1c", new[] { "X", "Y" }) == "aXbYc",
            "single-digit placeholder substitution");
        Check(ClassicUiText.ApplyTemplate("a%0b%1c%2d", new[] { "X", "Y" }) == "aXbYcd",
            "missing argument becomes an empty string");
        Check(ClassicUiText.ApplyTemplate("100%% %s", new[] { "X" }) == "100% %s",
            "percent escape and printf-style tokens are preserved");
        Check(ClassicUiText.ApplyTemplate("%10", new string[11]) == string.Empty,
            "two-digit placeholder substitution");

        const string templates = """
SiiNunit
{
 ui::text_template : txt.0
 {
  name: "test"
  text: "<align><color value=@@menu_clr@@>%0</color></align>"
 }
 ui::button_template : btn.0
 {
  name: "test button"
  n_pml: "%0|%1"
  width: 192
  height: 64
 }
}
""";
        ClassicUiTemplateSet set = ClassicUiTemplateSet.ParseText(templates);
        Check(set.Get("txt.0") != null, "text template parsed");
        Check(set.Get("btn.0") != null && set.Get("btn.0")!.GetInt("width") == 192,
            "button template dimensions parsed");
        Check(set.Resolve("txt.0", "text", new[] { "Hello" }) ==
              "<align><color value=@@menu_clr@@>Hello</color></align>",
            "template text resolved with %0");
        Check(set.Resolve("btn.0", "n_pml", new[] { "A", "B" }) == "A|B",
            "template button state resolved with %0/%1");
        Check(set.Resolve("missing", "n_pml", Array.Empty<string>()) == null,
            "unknown template resolves to null");
    }

    static void TestPmlImages() {
        var assets = new FakeAssets();
        // 100x50 view whose bottom-left is (10, 20) on a 768-high virtual screen.
        var area = new ClassicUiRect(10f, 110f, 70f, 20f);

        List<ClassicDrawCommand> commands = ClassicPmlLayout.Build(new ClassicPmlRequest {
            Pml = "<img src=/t/white.mat width=10 height=20>",
            Area = area,
            Textures = assets,
            Fonts = assets,
        });
        Check(commands.Count == 1, $"single image command ({commands.Count})");
        if (commands.Count == 1) {
            ClassicDrawCommand cmd = commands[0];
            Check(cmd.Kind == ClassicDrawKind.Image, "image command kind");
            Check(cmd.Rect.Left == 10f && cmd.Rect.Top == 698f,
                $"image origin (l={cmd.Rect.Left}, t={cmd.Rect.Top})");
            Check(cmd.Rect.Width == 10f && cmd.Rect.Height == 20f,
                $"image size ({cmd.Rect.Width}x{cmd.Rect.Height})");
        }

        commands = ClassicPmlLayout.Build(new ClassicPmlRequest {
            Pml = "<img src=/t/white.mat xscale=stretch yscale=stretch>",
            Area = area,
            Textures = assets,
            Fonts = assets,
        });
        Check(commands.Count == 1 && commands[0].Rect.Width == 100f && commands[0].Rect.Height == 50f,
            "stretch image fills the view");

        commands = ClassicPmlLayout.Build(new ClassicPmlRequest {
            Pml = "<img src=/t/corner.mat left=0.5 top=0.5>",
            Area = area,
            Textures = assets,
            Fonts = assets,
        });
        Check(commands.Count == 1 && commands[0].Source.Left == 4f && commands[0].Source.Width == 4f &&
              commands[0].Source.Top == 0f && commands[0].Source.Height == 4f,
            "single-edge crop is an inset (left=0.5 keeps the right half)");

        commands = ClassicPmlLayout.Build(new ClassicPmlRequest {
            Pml = "<img src=/t/corner.mat left=1 right=0 top=1 bottom=0>",
            Area = area,
            Textures = assets,
            Fonts = assets,
        });
        Check(commands.Count == 1 && commands[0].FlipX && commands[0].FlipY &&
              commands[0].Source.Left == 0f && commands[0].Source.Width == 8f,
            "extreme edge pair is treated as mirroring, not an empty crop");

        commands = ClassicPmlLayout.Build(new ClassicPmlRequest {
            Pml = "<img src=/t/corner.mat top=0 bottom=1>",
            Area = area,
            Textures = assets,
            Fonts = assets,
        });
        Check(commands.Count == 1 && commands[0].Source.Top == 0f && commands[0].Source.Height == 8f,
            "two-edge crop with top=0 bottom=1 keeps the whole axis");

        commands = ClassicPmlLayout.Build(new ClassicPmlRequest {
            Pml = "<img src=/t/corner.mat top=1 bottom=1>",
            Area = area,
            Textures = assets,
            Fonts = assets,
        });
        Check(commands.Count == 0, "empty two-edge crop is skipped");

        commands = ClassicPmlLayout.Build(new ClassicPmlRequest {
            Pml = "<img src=/t/white.mat width=4 height=4 color=FF0000FF>",
            Area = area,
            Textures = assets,
            Fonts = assets,
        });
        Check(commands.Count == 1 && commands[0].Color.A == 0xFF && commands[0].Color.R == 0 &&
              commands[0].Color.B == 0xFF, "per-image colour attribute overrides the current colour");

        commands = ClassicPmlLayout.Build(new ClassicPmlRequest {
            Pml = "<img src=/t/white.mat width=10 height=10><ret><offset hshift=20 vshift=30><img src=/t/white.mat width=5 height=5>",
            Area = area,
            Textures = assets,
            Fonts = assets,
        });
        Check(commands.Count == 2 && commands[1].Rect.Left == 30f && commands[1].Rect.Top == 728f,
            "offset sets the cursor absolutely");

        commands = ClassicPmlLayout.Build(new ClassicPmlRequest {
            Pml = "<img src=/t/white.mat width=10 height=10><ret><img src=/t/white.mat width=5 height=5>",
            Area = area,
            Textures = assets,
            Fonts = assets,
        });
        Check(commands.Count == 2 && commands[1].Rect.Left == 10f && commands[1].Rect.Top == 698f,
            "ret returns to the view origin (absolute image layout)");

        commands = ClassicPmlLayout.Build(new ClassicPmlRequest {
            Pml = "<align hstyle=center vstyle=center><img src=/t/corner.mat></align>",
            Area = new ClassicUiRect(0f, 100f, 50f, 0f),
            Textures = assets,
            Fonts = assets,
        });
        Check(commands.Count == 1 && commands[0].Rect.Left == 46f && commands[0].Rect.Top == 739f,
            "centered images use the view centre on both axes");
    }

    static void TestFramePml() {
        const string templates = """
SiiNunit
{
 ui::frame_template : frm.9 {
  name: "test frame"
  corner: "/material/ui/frame/c01.mat"
  hline: "/material/ui/frame/h01.mat"
  vline: "/material/ui/frame/v01.mat"
  color: 0xFF82604C
 }
}
""";
        ClassicUiTemplateSet set = ClassicUiTemplateSet.ParseText(templates);
        ClassicUiTemplate? frame = set.Get("frm.9");
        Check(frame != null, "frame template parsed");
        string pml = ClassicUiFramePml.Build(frame, 100f, 50f);
        Check(pml.Length > 0, "frame PML built");
        Check(CountOccurrences(pml, "/material/ui/frame/c01.mat") == 4, "frame has four corners");
        Check(CountOccurrences(pml, "/material/ui/frame/h01.mat") == 2, "frame has two horizontal edges");
        Check(CountOccurrences(pml, "/material/ui/frame/v01.mat") == 2, "frame has two vertical edges");
        Check(pml.Contains("left=0.5 top=0.5", StringComparison.Ordinal),
            "top-left corner keeps the quadrant that touches the corner");
        Check(pml.Contains("left=0.5 bottom=0.5", StringComparison.Ordinal),
            "bottom-left corner keeps the quadrant that touches the corner");
        Check(pml.Contains("right=0.5 bottom=0.5", StringComparison.Ordinal),
            "bottom-right corner keeps the quadrant that touches the corner");
        Check(pml.Contains("right=0.5 top=0.5", StringComparison.Ordinal),
            "top-right corner keeps the quadrant that touches the corner");
        Check(!pml.Contains("left=1 right=0", StringComparison.Ordinal) &&
              !pml.Contains("top=1 bottom=0", StringComparison.Ordinal),
            "frame corners use half crops, not whole-texture mirrors");
        Check(pml.Contains("color value=FF4C6082", StringComparison.Ordinal),
            "frame template colour is swapped from AABBGGRR");
        Check(ClassicUiFramePml.Build(frame, 8f, 8f).Length > 0, "tiny frame still emits corners");
        Check(ClassicUiFramePml.Build(null, 100f, 50f).Length == 0, "missing template yields no frame");
    }

    static void TestScreenCatalog() {
        Check(ClassicUiScreens.MainMenu == "/ui/main_menu.sii", "main-menu path");
        Check(ClassicUiScreens.PathOf(ClassicOptionsPage.Audio).EndsWith("audio_menu.sii"),
            "audio page path");
        Check(ClassicUiScreens.TryParsePage("Display", out ClassicOptionsPage display) &&
              display == ClassicOptionsPage.Display, "display tab name maps to the page");
        Check(ClassicUiScreens.TryParsePage("Gameplay", out ClassicOptionsPage gameplay) &&
              gameplay == ClassicOptionsPage.Gameplay, "gameplay tab name maps to the page");
        Check(ClassicUiScreens.NextPage(ClassicOptionsPage.Display, 1) == ClassicOptionsPage.Keyboard,
            "tab order advances from display to keyboard");
        Check(ClassicUiScreens.NextPage(ClassicOptionsPage.Display, -1) == ClassicOptionsPage.Gameplay,
            "tab order wraps backwards to gameplay");
    }

    static int CountOccurrences(string text, string value) {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0) {
            count++;
            index += value.Length;
        }

        return count;
    }

    static void TestPmlTextAndAlignment() {
        var assets = new FakeAssets();
        var area = new ClassicUiRect(0f, 100f, 50f, 0f);

        List<ClassicDrawCommand> commands = ClassicPmlLayout.Build(new ClassicPmlRequest {
            Pml = "<font face=/font/test.font><align hstyle=center vstyle=center>AB</align>",
            Area = area,
            Textures = assets,
            Fonts = assets,
        });
        Check(commands.Count == 1, $"single text command ({commands.Count})");
        if (commands.Count == 1) {
            ClassicDrawCommand cmd = commands[0];
            Check(cmd.Kind == ClassicDrawKind.Text && cmd.Text == "AB", "text command content");
            Check(cmd.Rect.Left == 42f, $"centered text x ({cmd.Rect.Left})");
            Check(cmd.Rect.Top == 738.5f, $"v-centered text top ({cmd.Rect.Top})");
        }

        commands = ClassicPmlLayout.Build(new ClassicPmlRequest {
            Pml = "<font face=/font/test.font><align hstyle=right>A</align>",
            Area = area,
            Textures = assets,
            Fonts = assets,
        });
        Check(commands.Count == 1 && commands[0].Rect.Left == 92f,
            "right-aligned text x");

        Check(ClassicUiColor.TryParse("FF82604C", out ClassicUiColor argb) &&
              argb.A == 0xFF && argb.R == 0x82 && argb.G == 0x60 && argb.B == 0x4C,
            "8-digit ARGB colour");
        Check(ClassicUiColor.TryParse("FFFFFF", out ClassicUiColor rgb) && rgb.A == 0xFF,
            "6-digit RGB colour gets opaque alpha");
    }

    static void TestHandlersAreNotViews() {        Check(ClassicUiDocument.IsViewClass("ui::window"), "ui::window is a view class");
        Check(ClassicUiDocument.IsViewClass("ui_blinking_button"), "ui_blinking_button is a view class");
        Check(!ClassicUiDocument.IsViewClass("main_menu"), "named handler is not a view class");
        Check(!ClassicUiDocument.IsViewClass("ui.handler.game.hud"), "ui.handler.* is not a view class");
    }

    static void TestMissingChildReferenceIsReported() {
        const string text = """
SiiNunit
{
 ui::window : .entity0
 {
  coords_l: 0
  coords_r: 10
  coords_t: 10
  coords_b: 0
  my_children: 1
  my_children[0]: .missing
 }
}
""";
        ClassicUiDocument doc = ClassicUiDocument.ParseText(text);
        Check(doc.MissingReferences.Count == 1, "missing child reference counted");
        Check(doc.MissingReferences[0].Contains(".missing"), "missing child reference named");
    }

    static void TestRealDocuments() {
        GamePaths.MountGameData();
        if (!GamePaths.ValidateBase(out _)) {
            Console.WriteLine("ClassicUiTests: real UI scripts skipped (base data not available)");
            return;
        }

        ClassicUiDocument? mainMenu = TryLoad("/ui/main_menu.sii", out string? error);
        if (mainMenu == null) {
            Check(false, $"main_menu.sii parses ({error})");
            return;
        }

        Check(mainMenu.Windows.Count == 1, $"main_menu has one window ({mainMenu.Windows.Count})");
        Check(mainMenu.Units.Count > 20, $"main_menu has >20 view units ({mainMenu.Units.Count})");
        Check(mainMenu.MissingReferences.Count == 0,
            $"main_menu references all resolve ({mainMenu.MissingReferences.Count} missing)");

        ClassicUiDocument? ghud = TryLoad("/ui/ghud.sii", out error);
        if (ghud == null) {
            Check(false, $"ghud.sii parses ({error})");
            return;
        }

        Check(ghud.Windows.Count == 1, $"ghud has one window ({ghud.Windows.Count})");
        Check(ghud.Units.Count > 100, $"ghud has >100 view units ({ghud.Units.Count})");
        Check(ghud.MissingReferences.Count == 0,
            $"ghud references all resolve ({ghud.MissingReferences.Count} missing: " +
            $"{(ghud.MissingReferences.Count > 0 ? ghud.MissingReferences[0] : "-")})");

        ClassicUiTemplateSet? templates = TryLoadTemplates(out error);
        if (templates == null) {
            Check(false, $"template scripts parse ({error})");
            return;
        }

        Check(templates.Templates.Count >= 40,
            $"template scripts contain >=40 templates ({templates.Templates.Count})");
        Check(templates.Get("txt.0") != null && templates.Get("btn.0") != null,
            "baseline txt.0/btn.0 templates exist");

        int missingLooks = 0;
        foreach (ClassicUiEntity entity in mainMenu.Units.Values) {
            if (entity.Has("look_template") && templates.Get(entity.Get("look_template")) == null) {
                missingLooks++;
            }
        }

        foreach (ClassicUiEntity entity in ghud.Units.Values) {
            if (entity.Has("look_template") && templates.Get(entity.Get("look_template")) == null) {
                missingLooks++;
            }
        }

        Check(missingLooks == 0, $"every look_template resolves ({missingLooks} missing)");

        string[] playerScreens = {
            ClassicUiScreens.OptionsShell,
            ClassicUiScreens.Intro,
            ClassicUiScreens.Loading,
            ClassicUiScreens.SharedMenu,
            ClassicUiScreens.MessageBox,
        };
        foreach (string path in playerScreens) {
            ClassicUiDocument? screen = TryLoad(path, out error);
            Check(screen != null, $"{path} parses ({error})");
            if (screen == null) {
                continue;
            }

            Check(screen.Windows.Count == 1, $"{path} has one window ({screen.Windows.Count})");
            Check(screen.MissingReferences.Count == 0,
                $"{path} references resolve ({screen.MissingReferences.Count} missing)");
        }

        foreach (var (page, tabName, path) in ClassicUiScreens.AllOptionsPages) {
            ClassicUiDocument? screen = TryLoad(path, out error);
            Check(screen != null, $"options page {page} parses ({error})");
            if (screen == null) {
                continue;
            }

            Check(screen.Windows.Count == 1, $"options page {page} has one window");
            Check(screen.MissingReferences.Count == 0, $"options page {page} references resolve");
            Check(screen.Handlers.Count > 0, $"options page {page} has a window handler ({tabName})");
            int unresolved = 0;
            foreach (ClassicUiEntity entity in screen.Units.Values) {
                string look = entity.Get("look_template");
                if (look.Length > 0 && !int.TryParse(look, out _) && templates.Get(look) == null) {
                    unresolved++;
                }
            }

            Check(unresolved == 0, $"options page {page} look templates resolve ({unresolved} missing)");
        }

        ClassicUiDocument? optionsShell = TryLoad(ClassicUiScreens.OptionsShell, out error);
        if (optionsShell != null) {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ClassicUiEntity entity in optionsShell.Units.Values) {
                names.Add(entity.Get("name"));
            }

            Check(names.Contains("Display") && names.Contains("Keyboard") &&
                  names.Contains("Controller") && names.Contains("Audio"),
                "options shell exposes the four tab buttons");
        }
    }

    static ClassicUiDocument? TryLoad(string path, out string? error) {
        try {
            ClassicUiDocument doc = ClassicUiDocument.Load(path);
            error = null;
            return doc;
        } catch (Exception e) {
            error = e.Message;
            return null;
        }
    }

    static ClassicUiTemplateSet? TryLoadTemplates(out string? error) {
        try {
            ClassicUiTemplateSet set = ClassicUiTemplateSet.LoadDefaults();
            error = null;
            return set;
        } catch (Exception e) {
            error = e.GetType().Name + ": " + e.Message;
            return null;
        }
    }

    sealed class FakeAssets : IClassicTextureSizeProvider, IClassicFontProvider {
        public bool TryGetSize(string materialPath, out int width, out int height) {
            switch (materialPath) {
                case "/t/white.mat":
                    width = 1;
                    height = 1;
                    return true;
                case "/t/corner.mat":
                    width = 8;
                    height = 8;
                    return true;
                default:
                    width = 0;
                    height = 0;
                    return false;
            }
        }

        public bool TryGetFont(string fontPath, out ClassicFontInfo font) {
            var glyphs = new Dictionary<int, ClassicGlyph> {
                ['A'] = new ClassicGlyph(0, 0, 8, 9, 0, 0, 8),
                ['B'] = new ClassicGlyph(8, 0, 8, 9, 0, 0, 8),
            };
            font = new ClassicFontInfo(9, 0, glyphs);
            return fontPath == "/font/test.font";
        }
    }

    static void Check(bool condition, string description) {
        _checks++;
        if (!condition) {
            _failures++;
            Console.WriteLine($"  FAIL: {description}");
        }
    }
}
