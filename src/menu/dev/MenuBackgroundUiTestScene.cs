using System.Threading.Tasks;
using BusDriver.Menu;
using BusDriver.UI;
using Godot;

namespace BusDriver.Menu.Dev;

/// <summary>
/// M4 acceptance harness: mounts the real <see cref="UiRoot"/> as the "main scene", lets it create
/// the 3D background layer, and checks that the menu scrim is translucent and the director starts
/// after the map/catalog are ready.
///
/// <para><c>BUSDRIVER_MENU_UI_SELFTEST=1</c> → headless PASS/FAIL + exit 0/1.
/// <c>BUSDRIVER_MENU_UI_CAPTURE=&lt;png&gt;</c> → non-headless screenshot of the menu over 3D.</para>
/// </summary>
public partial class MenuBackgroundUiTestScene : Control {
    int _checks;
    int _failures;

    public override void _Ready() {
        // Classic is the shipped default; this harness exercises the modern UI root.
        System.Environment.SetEnvironmentVariable(BusDriver.UI.UiStyle.Env, BusDriver.UI.UiStyle.Modern);
        if (OS.GetEnvironment("BUSDRIVER_MENU_BG") != "1") {
            // Force the layer on regardless of scene path (this dev scene is not UiRoot.tscn).
            System.Environment.SetEnvironmentVariable("BUSDRIVER_MENU_BG", "1");
        }
        UiRoot.MainUiSceneOverride = true;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        var ui = new UiRoot { Name = "UiRoot" };
        AddChild(ui);
        _ = RunAsync(ui);
    }

    async Task RunAsync(UiRoot ui) {
        bool selfTest = OS.GetEnvironment("BUSDRIVER_MENU_UI_SELFTEST") == "1";
        string capture = OS.GetEnvironment("BUSDRIVER_MENU_UI_CAPTURE");

        // Let UiRoot build its layers and the router mount the initial screen.
        for (int i = 0; i < 5; i++) {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }

        MenuBackgroundView? background = ui.MenuBackground;
        if (selfTest) {
            Check(background != null, "UiRoot 创建了 MenuBackground 层");
            if (background != null) {
                Check(background.GetParent() == ui, "背景层挂在 UiRoot 下（最底层）");
                Check(ui.GetNodeOrNull<Control>("Backdrop") is { Visible: false },
                    "UiRoot 自身不透明背板被隐藏（背景可见）");
                Check(ui.Router?.Current is not null, "主菜单屏已挂载");

                // Wait for catalog + map, then the deferred director start.
                for (int i = 0; i < 600 && background.ReadyTask is { IsCompleted: false }; i++) {
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                }
                Check(background.ReadyTask.IsCompleted, "背景地图/目录加载完成");
                for (int i = 0; i < 120 && ui.MenuBackground?.Director == null; i++) {
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                }
                Check(background.Director != null, "Director 已启动");
                Check(background.Director is { CurrentPhase: MenuSceneDirector.Phase.Playing },
                    "Director 处于 Playing");
                Check(background.Director?.Vehicle != null, "背景车已生成");
            }

            Console.WriteLine($"MenuBackgroundUiTest: {_checks} checks, {_failures} failures");
            if (_failures == 0) {
                Console.WriteLine("MenuBackgroundUiTest PASS");
                GetTree().Quit(0);
            } else {
                Console.WriteLine("MenuBackgroundUiTest FAIL");
                GetTree().Quit(1);
            }
            return;
        }

        if (!string.IsNullOrWhiteSpace(capture)) {
            for (int i = 0; i < 90; i++) {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }
            Image image = GetViewport().GetTexture().GetImage();
            Error error = image.SavePng(capture);
            Console.WriteLine(error == Error.Ok
                ? $"MenuBackgroundUiTest: 截图 {capture}"
                : $"MenuBackgroundUiTest: 截图失败 {error}");
            GetTree().Quit(error == Error.Ok ? 0 : 1);
        }
    }

    void Check(bool condition, string message) {
        _checks++;
        if (condition) {
            return;
        }
        _failures++;
        Console.WriteLine($"  FAIL: {message}");
    }
}
