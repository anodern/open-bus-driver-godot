using System.Globalization;

namespace BusDriver.Core.fs;

/// <summary>
/// Small textual helpers for SII unit fields. <see cref="SiiNunit"/> keeps every value verbatim
/// (quotes, <c>&amp;hex</c> floats, tuples), so unit classes that want typed numbers decode them here
/// instead of duplicating parsing rules.
/// </summary>
public static class SiiValueText {
    /// <summary>Strips surrounding whitespace and one pair of double quotes.</summary>
    public static string Unquote(string? value) {
        if (string.IsNullOrEmpty(value)) {
            return "";
        }
        string text = value.Trim();
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"') {
            return text[1..^1];
        }
        return text;
    }

    /// <summary>Decimal float or <c>&amp;XXXXXXXX</c> IEEE-754 bit pattern.</summary>
    public static bool TryFloat(string? raw, out float value) {
        value = 0f;
        return !string.IsNullOrWhiteSpace(raw) && BusDriver.Core.Game.SiiPlacementText.TryParseFloat(raw, out value);
    }

    /// <summary>Integer scalar (decimal, optional sign).</summary>
    public static bool TryInt(string? raw, out int value) {
        value = 0;
        return !string.IsNullOrWhiteSpace(raw)
               && int.TryParse(Unquote(raw), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>
    /// SII booleans. The shipped data writes <c>true</c>/<c>false</c>; <c>1</c>/<c>0</c> are accepted
    /// too because a few editor-written files use them.
    /// </summary>
    public static bool TryBool(string? raw, out bool value) {
        value = false;
        if (string.IsNullOrWhiteSpace(raw)) {
            return false;
        }
        switch (Unquote(raw).ToLowerInvariant()) {
            case "true":
            case "t":
            case "yes":
            case "1":
                value = true;
                return true;
            case "false":
            case "f":
            case "no":
            case "0":
                value = false;
                return true;
            default:
                return false;
        }
    }

    /// <summary>Placement string <c>(x, y, z)</c> / <c>(x, y, z) (w; x, y, z)</c>; false when absent.</summary>
    public static bool TryPlacement(string? raw, out BusDriver.Core.Game.SiiPlacement placement) {
        placement = BusDriver.Core.Game.SiiPlacementText.Identity;
        return !string.IsNullOrWhiteSpace(raw)
               && BusDriver.Core.Game.SiiPlacementText.TryParse(raw, out placement);
    }
}
