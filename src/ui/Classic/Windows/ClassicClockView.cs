using System;
using System.Collections.Generic;
using BusDriver.Core.Ui.Classic;

namespace BusDriver.UI.Classic {
    /// <summary>
    /// Original in-game clock overlay (<c>/ui/clock_overlay.sii</c>): a dark screen overlay plus the
    /// large centered time slot the original handler filled. The data only supplies the empty slot,
    /// so this view writes the formatted time and leaves the overlay material to the data.
    /// </summary>
    public sealed class ClassicClockView {
        readonly ClassicUiDocument _document;
        readonly ClassicUiTemplateSet _templates;
        readonly ClassicUiTokens _tokens;
        readonly ClassicUiAssets _assets;
        readonly ClassicWindowView _view;
        string _time = "12:00";

        public ClassicClockView(ClassicUiTemplateSet templates, ClassicUiTokens tokens,
            ClassicUiAssets assets) {
            _templates = templates;
            _tokens = tokens;
            _assets = assets;
            _document = ClassicUiDocument.Load(ClassicUiScreens.ClockOverlay);
            _view = new ClassicWindowView(new[] { _document }, _templates, _tokens, _assets) {
                ValueOverride = entity => entity.GetInt("id", 0) == 100 ? TimePml() : null,
            };
        }

        public string Time {
            get => _time;
            set {
                _time = string.IsNullOrWhiteSpace(value) ? "12:00" : value.Trim();
                _view.Invalidate();
            }
        }

        public bool Dirty => _view.Dirty;

        public List<ClassicDrawCommand> BuildCommands() => _view.BuildCommands();

        string TimePml() =>
            "<align hstyle=center vstyle=center><font face=/font/led.font spacing=1 " +
            "xscale=2 yscale=3><color value=FFFFFFFF>" + _time + "</font></align>";
    }
}
