using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Aligns SCS PMG model orientation with vehicle physics (+Z forward, -X right, +Y up).
/// Legacy Godot loader only applied a Y π rotation on the model root — do not combine with vertex flipZ.
/// </summary>
public static class VehicleCoordinateFix {
    public const float ModelYawCorrection = Mathf.Pi;

    public static void ApplyModelYawCorrection(Node3D model) {
        model.RotateY(ModelYawCorrection);
    }

    /// <summary>Maps a point from un-corrected model local space to vehicle body local space.</summary>
    public static Vector3 ModelPointToVehicle(Vector3 modelLocal) =>
        SiiVehicleCoordinates.PointToVehicle(modelLocal);

    /// <summary>Maps PMC box data (model space) to vehicle body local space after Y correction (Euler angles in radians).</summary>
    public static void MapBoxToVehicle(Vec3 center, Vec3 size, Vec4 rotationQuat,
        out Vector3 vehicleCenter, out Vector3 vehicleSize, out Vector3 vehicleRotationRadians) {
        vehicleCenter = ModelPointToVehicle(new Vector3(center.x, center.y, center.z));
        vehicleSize = new Vector3(size.x, size.y, size.z);

        var quat = new Quaternion(rotationQuat.x, rotationQuat.y, rotationQuat.z, rotationQuat.w);
        var flip = new Basis(Vector3.Up, ModelYawCorrection);
        var combined = flip * new Basis(quat);
        vehicleRotationRadians = combined.GetEuler();
    }
}
