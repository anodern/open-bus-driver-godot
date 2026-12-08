using System;
using System.Globalization;
using BusDriver.Core;

namespace BusDriver.Core.Game;

/// <summary>
/// Engine-independent decoding of a Prism3D SII placement string, e.g.
/// <c>(&amp;4484ca84, &amp;3ef3fff1, &amp;4407a632) (&amp;3e96e800; &amp;3c70eb07, &amp;3f73ceeb, &amp;bd9d3606)</c>.
/// Position is (x, y, z); rotation is (w; x, y, z). Floats are either decimal or
/// <c>&amp;XXXXXXXX</c> where the 8 hex digits are the IEEE-754 bit pattern (big-endian textual form,
/// verified against the airport1 stop cameras: residual 46.6 vs 2.5e30 for little-endian).
/// </summary>
public struct SiiPlacement {
    public Vec3 Position;
    /// <summary>Quaternion in SII component order w,x,y,z stored as x,y,z,w.</summary>
    public Vec4 Rotation;
    public bool HasRotation;
}

public static class SiiPlacementText {
    /// <summary>Origin position with an identity rotation; used as the default for absent fields.</summary>
    public static SiiPlacement Identity => new() {
        Position = new Vec3(0f, 0f, 0f),
        Rotation = new Vec4(0f, 0f, 0f, 1f),
        HasRotation = true,
    };

    public static bool TryParse(string raw, out SiiPlacement placement) {
        placement = default;
        if (string.IsNullOrWhiteSpace(raw)) {
            return false;
        }

        string text = raw.Trim();
        int posOpen = text.IndexOf('(');
        if (posOpen < 0) {
            return false;
        }
        int posClose = text.IndexOf(')', posOpen + 1);
        if (posClose < 0) {
            return false;
        }
        int rotOpen = text.IndexOf('(', posClose + 1);
        if (rotOpen < 0) {
            return false;
        }
        int rotClose = text.IndexOf(')', rotOpen + 1);
        if (rotClose < 0) {
            return false;
        }

        string[] posTokens = Split(text[(posOpen + 1)..posClose], ',');
        string[] rotTokens = Split(text[(rotOpen + 1)..rotClose], ';', ',');
        if (posTokens.Length != 3 || rotTokens.Length != 4) {
            return false;
        }

        if (!TryParseFloat(posTokens[0], out float px) || !TryParseFloat(posTokens[1], out float py)
            || !TryParseFloat(posTokens[2], out float pz)) {
            return false;
        }
        if (!TryParseFloat(rotTokens[0], out float qw) || !TryParseFloat(rotTokens[1], out float qx)
            || !TryParseFloat(rotTokens[2], out float qy) || !TryParseFloat(rotTokens[3], out float qz)) {
            return false;
        }

        if (!float.IsFinite(px) || !float.IsFinite(py) || !float.IsFinite(pz)
            || !float.IsFinite(qw) || !float.IsFinite(qx) || !float.IsFinite(qy) || !float.IsFinite(qz)) {
            return false;
        }

        placement.Position = new Vec3(px, py, pz);
        placement.Rotation = new Vec4(qx, qy, qz, qw);
        placement.HasRotation = true;
        return true;
    }

    static string[] Split(string text, params char[] separators) {
        return text.Split(separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>Parses either a decimal float or an <c>&amp;</c>-prefixed IEEE-754 bit pattern.</summary>
    public static bool TryParseFloat(string token, out float value) {
        value = 0f;
        if (string.IsNullOrWhiteSpace(token)) {
            return false;
        }
        string text = token.Trim();
        if (text[0] == '&') {
            string hex = text[1..].Trim();
            if (hex.Length != 8 || !uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint bits)) {
                return false;
            }
            value = BitConverter.Int32BitsToSingle(unchecked((int)bits));
            return true;
        }
        return float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }
}
