using System;
using System.Collections.Generic;

namespace BusDriver.Core.Ui.Classic {
    /// <summary>Options page ids as ordered by the original <c>options_menu</c> tab row.</summary>
    public enum ClassicOptionsPage {
        Display,
        Keyboard,
        Controller,
        Audio,
        Gameplay,
    }

    /// <summary>
    /// Original UI script paths and the options-page table. Keeping the paths in the engine-neutral
    /// layer lets the smoke tests verify that every player-facing screen the classic backend needs
    /// is present in the mounted base without pulling in Godot.
    /// </summary>
    public static class ClassicUiScreens {
        public const string MainMenu = "/ui/main_menu.sii";
        public const string Intro = "/ui/intro.sii";
        public const string Loading = "/ui/loading.sii";
        public const string OptionsShell = "/ui/options_menu.sii";
        public const string SharedMenu = "/ui/shared_menu.sii";
        public const string MessageBox = "/ui/dialog/msgbox.sii";
        public const string MissionSelection = "/ui/mission_selection.sii";
        public const string ClockOverlay = "/ui/clock_overlay.sii";
        public const string GameHud = "/ui/ghud.sii";

        static readonly (ClassicOptionsPage Page, string TabName, string Path)[] OptionsPages = {
            (ClassicOptionsPage.Display, "Display", "/ui/options/display_menu.sii"),
            (ClassicOptionsPage.Keyboard, "Keyboard", "/ui/options/controls_kbd_menu.sii"),
            (ClassicOptionsPage.Controller, "Controller", "/ui/options/controls_joy_menu.sii"),
            (ClassicOptionsPage.Audio, "Audio", "/ui/options/audio_menu.sii"),
            (ClassicOptionsPage.Gameplay, "Gameplay", "/ui/options/gameplay_menu.sii"),
        };

        public static IReadOnlyList<(ClassicOptionsPage Page, string TabName, string Path)> AllOptionsPages =>
            OptionsPages;

        public static string PathOf(ClassicOptionsPage page) {
            foreach ((ClassicOptionsPage candidate, _, string path) in OptionsPages) {
                if (candidate == page) {
                    return path;
                }
            }

            return "/ui/options/display_menu.sii";
        }

        /// <summary>Maps the tab button's original <c>name</c> to a page. Case-insensitive.</summary>
        public static bool TryParsePage(string? name, out ClassicOptionsPage page) {
            page = ClassicOptionsPage.Display;
            if (string.IsNullOrWhiteSpace(name)) {
                return false;
            }

            string value = name.Trim();
            foreach ((ClassicOptionsPage candidate, string tabName, _) in OptionsPages) {
                if (string.Equals(candidate.ToString(), value, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(tabName, value, StringComparison.OrdinalIgnoreCase)) {
                    page = candidate;
                    return true;
                }
            }

            return false;
        }

        public static ClassicOptionsPage NextPage(ClassicOptionsPage page, int delta) {
            int count = OptionsPages.Length;
            int index = 0;
            for (int i = 0; i < count; i++) {
                if (OptionsPages[i].Page == page) {
                    index = i;
                    break;
                }
            }

            index = (index + delta) % count;
            if (index < 0) {
                index += count;
            }

            return OptionsPages[index].Page;
        }
    }
}
