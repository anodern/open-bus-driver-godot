using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Suspension spring state. Length is measured from fully extended (length == maxLength)
/// to fully compressed (length == 0). Force is produced from a normalized compression curve.
/// Ported from NWH WheelController3D Spring.
/// </summary>
public sealed class Spring {
    public enum ExtensionState {
        Normal,
        OverExtended,
        BottomedOut,
    }

    /// <summary>Maximum travel of the suspension in metres.</summary>
    public float MaxLength = 0.3f;

    /// <summary>Maximum force the spring can exert at full compression, in Newtons.</summary>
    public float MaxForce = 40000f;

    /// <summary>
    /// Optional non-linear force curve mapping compression [0..1] to a force multiplier [0..1+].
    /// When null a linear response is used.
    /// </summary>
    public Curve ForceCurve;

    /// <summary>Current spring length [0..MaxLength].</summary>
    public float Length;

    /// <summary>Length from the previous physics step.</summary>
    public float PrevLength;

    /// <summary>Normalized compression [0..1] where 1 is fully compressed.</summary>
    public float Compression;

    /// <summary>Rate of compression in m/s (positive while compressing).</summary>
    public float CompressionVelocity;

    /// <summary>Compression velocity from the previous physics step.</summary>
    public float PrevVelocity;

    /// <summary>Current spring force magnitude in Newtons.</summary>
    public float Force;

    public ExtensionState State;

    public float EvaluateForceFactor(float compression) {
        float c = Mathf.Clamp(compression, 0f, 1f);
        if (ForceCurve != null) {
            return ForceCurve.Sample(c);
        }
        // Strictly convex progressive spring + bump-stop:
        // f(0)=0, f(0.35)=0.359 (matches RestCompression), f'(c) = 0.85 + c rises monotonically
        // from 0.85 at droop to 1.35 at mid-travel and 1.85 at full bump-stop (never flattening
        // to zero near bump-stop like smoothstep).
        return 0.85f * c + 0.50f * c * c;
    }
}
