using System;

namespace BusDriver.UI.Classic {
    /// <summary>Visual state of a classic button; selects the look template field.</summary>
    public enum ClassicButtonState {
        Normal,
        Focused,
        Pressed,
        Disabled,
    }

    /// <summary>Semantic action of a main-menu button (id/name from the original script).</summary>
    public enum ClassicMenuAction {
        None,
        Play,
        Options,
        Quit,
        About,
    }

    /// <summary>
    /// One clickable button from the original window tree. The controller owns focus/press state;
    /// the renderer asks for the look field that matches <see cref="State"/>.
    /// </summary>
    public sealed class ClassicMenuButton {
        public ClassicMenuButton(string name, int id, BusDriver.Core.Ui.Classic.ClassicUiRect area,
            ClassicMenuAction action) {
            Name = name;
            Id = id;
            Area = area;
            Action = action;
        }

        public string Name { get; }
        public int Id { get; }
        public BusDriver.Core.Ui.Classic.ClassicUiRect Area { get; }
        public ClassicMenuAction Action { get; }
        public ClassicButtonState State { get; set; } = ClassicButtonState.Normal;

        /// <summary>Look field used for this state; the caller falls back to <c>n_pml</c> when empty.</summary>
        public string LookField => State switch {
            ClassicButtonState.Focused => "s_pml",
            ClassicButtonState.Pressed => "p_pml",
            ClassicButtonState.Disabled => "d_pml",
            _ => "n_pml",
        };

        public override string ToString() => $"{Name}#{Id} ({Action}, {State})";
    }
}
