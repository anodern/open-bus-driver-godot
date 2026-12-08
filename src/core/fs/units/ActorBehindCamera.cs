using System.Collections.Generic;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.Core.fs.units;

public class ActorBehindCamera : Unit {
    public override string ClassName => "actor_behind_camera";

    public string positionClose;
    public string directionClose;
    public string positionFar;
    public string directionFar;
    public string interpolationSpeed;
    public string speedRange;

    /// <summary>Parsed <c>interpolation_speed</c> (0 when absent/unparsable).</summary>
    public float InterpolationSpeedValue;

    /// <summary>Parsed <c>speed_range</c> in m/s (0 when absent/unparsable).</summary>
    public float SpeedRangeValue;

    public SiiPlacement? ClosePlacement;
    public SiiPlacement? FarPlacement;
    public Vector3 DirectionClose = Vector3.Back;
    public Vector3 DirectionFar = Vector3.Back;
    public bool HasDirectionClose;
    public bool HasDirectionFar;

    public override void Init(Dictionary<string, Unit> unit) {
        if (rawData == null) {
            return;
        }

        positionClose = ReadKey("position_close", "positionClose");
        if (!string.IsNullOrWhiteSpace(positionClose) && SiiPlacementParser.TryParse(positionClose, out SiiPlacement close)) {
            ClosePlacement = close;
        }

        positionFar = ReadKey("position_far", "positionFar");
        if (!string.IsNullOrWhiteSpace(positionFar) && SiiPlacementParser.TryParse(positionFar, out SiiPlacement far)) {
            FarPlacement = far;
        }

        directionClose = ReadKey("direction_close", "directionClose");
        HasDirectionClose = SiiPlacementParser.TryParseDirection(directionClose, out DirectionClose);

        directionFar = ReadKey("direction_far", "directionFar");
        HasDirectionFar = SiiPlacementParser.TryParseDirection(directionFar, out DirectionFar);

        interpolationSpeed = ReadKey("interpolation_speed", "interpolationSpeed");
        speedRange = ReadKey("speed_range", "speedRange");
        InterpolationSpeedValue = ParseFloat(interpolationSpeed);
        SpeedRangeValue = ParseFloat(speedRange);
    }

    static float ParseFloat(string raw) {
        return float.TryParse(raw, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out float value) && float.IsFinite(value)
            ? value
            : 0f;
    }

    string ReadKey(string snake, string camel) {
        if (rawData.HasKey(snake)) {
            return rawData[snake];
        }

        return rawData.HasKey(camel) ? rawData[camel] : string.Empty;
    }
}

