using System;

namespace BusDriver.Core.traffic.simulation;

/// <summary>
/// Projects read-only obstacle snapshots (player bus, incident bodies) into blocked intervals on the
/// lane centre lines. The projection is deliberately conservative: the obstacle footprint is expanded
/// to its axis-aligned extent, the interval is widened by the predicted sweep and by a lateral
/// padding, so the car-following layer brakes early instead of discovering the obstacle too late.
///
/// Obstacles never clip geometry backwards; they only become virtual stationary leaders (see
/// <see cref="LaneOccupancy"/>), and an overlap that already happened is counted, not undone.
/// </summary>
public sealed class ObstacleProjector {
    private readonly LaneTable _lanes;
    private readonly TrafficSimSettings _settings;

    private int[] _candidateLanes = Array.Empty<int>();

    private int[] _intervalLane = Array.Empty<int>();
    private float[] _intervalFront = Array.Empty<float>();
    private float[] _intervalTail = Array.Empty<float>();
    private float[] _intervalSpeed = Array.Empty<float>();
    private TrafficId[] _intervalOwner = Array.Empty<TrafficId>();
    private int _intervalCount;

    public int IntervalCount => _intervalCount;

    /// <summary>Lane of one projected interval.</summary>
    public int IntervalLane(int index) => _intervalLane[index];

    /// <summary>Far edge of the interval along the lane (direction of travel).</summary>
    public float IntervalFront(int index) => _intervalFront[index];

    /// <summary>Near edge of the interval along the lane (the side traffic approaches).</summary>
    public float IntervalTail(int index) => _intervalTail[index];

    /// <summary>Traffic entity that owns the obstacle projection (invalid for player / trailer / test bodies).</summary>
    public TrafficId IntervalOwner(int index) => _intervalOwner[index];

    public int ObstacleCount { get; private set; }

    public int ProjectedObstacleCount { get; private set; }

    public ObstacleProjector(LaneTable lanes, TrafficSimSettings settings) {
        _lanes = lanes;
        _settings = settings;
        _candidateLanes = new int[lanes.LaneCount];
        _intervalLane = new int[256];
        _intervalFront = new float[256];
        _intervalTail = new float[256];
        _intervalSpeed = new float[256];
        _intervalOwner = new TrafficId[256];
        Array.Fill(_intervalOwner, TrafficId.None);
    }

    /// <summary>
    /// Projects every provided obstacle. When <paramref name="store"/> is supplied, an obstacle owned by a
    /// traffic entity is only projected while that entity is still <see cref="TrafficEntityState.Incident"/>:
    /// the same tick a rejected/ accepted rejoin turns the wreck back into an Active vehicle its body span
    /// takes over the occupancy and the projection must disappear (no double barrier, no ghost wreck).
    /// </summary>
    public void Collect(in TrafficTickInput input, float dt, VehicleStore? store = null) {
        _intervalCount = 0;
        ObstacleCount = 0;
        ProjectedObstacleCount = 0;
        if (!_settings.EnableObstacles || input.Obstacles is null || input.ObstacleCount <= 0) {
            return;
        }
        int count = Math.Min(input.ObstacleCount, input.Obstacles.Length);
        float prediction = Math.Max(0, _settings.ObstaclePredictionTicks) * Math.Max(dt, 0f);
        for (int o = 0; o < count; o++) {
            ref readonly ObstacleSnapshot obstacle = ref input.Obstacles[o];
            if (store is not null && obstacle.Owner.IsOwner
                && (!store.TryFind(obstacle.Owner, out int ownerSlot)
                    || store.State[ownerSlot] != TrafficEntityState.Incident)) {
                continue;
            }
            Project(in obstacle, prediction);
            ObstacleCount++;
        }
    }

    private void Project(in ObstacleSnapshot obstacle, float predictionTime) {
        if (!TrafficVec.IsFinite(obstacle.Center) || !TrafficVec.IsFinite(obstacle.Velocity)) {
            return;
        }
        Vec3 forward = TrafficVec.IsFinite(obstacle.Forward) && TrafficVec.LengthSq(obstacle.Forward) > 1e-8f
            ? TrafficVec.Normalize(obstacle.Forward)
            : new Vec3(0f, 0f, 1f);
        Vec3 right = TrafficVec.IsFinite(obstacle.Right) && TrafficVec.LengthSq(obstacle.Right) > 1e-8f
            ? TrafficVec.Normalize(obstacle.Right)
            : TrafficVec.RightFromForward(forward, TrafficVec.WorldUp);

        float halfLength = Math.Max(obstacle.HalfLength, 0.1f);
        float halfWidth = Math.Max(obstacle.HalfWidth, 0.1f);
        float padding = Math.Max(0f, _settings.ObstacleLateralPadding);

        float speed = TrafficVec.Length(obstacle.Velocity);
        float sweep = speed * predictionTime;
        if (!float.IsFinite(sweep)) {
            sweep = 0f;
        }

        float extentX = MathF.Abs(forward.x) * halfLength + MathF.Abs(right.x) * halfWidth + sweep + padding;
        float extentZ = MathF.Abs(forward.z) * halfLength + MathF.Abs(right.z) * halfWidth + sweep + padding;

        int laneCount = _lanes.CollectLanes(
            obstacle.Center.x - extentX,
            obstacle.Center.z - extentZ,
            obstacle.Center.x + extentX,
            obstacle.Center.z + extentZ,
            _candidateLanes);

        bool projectedAny = false;
        Vec3 predictedCenter = TrafficVec.Add(obstacle.Center,
            TrafficVec.Mul(obstacle.Velocity, predictionTime));
        for (int i = 0; i < laneCount; i++) {
            int lane = _candidateLanes[i];
            if (!_lanes.LaneUsable[lane]) {
                continue;
            }
            float laneLength = _lanes.LaneLength[lane];
            float intervalFront = float.NegativeInfinity;
            float intervalTail = float.PositiveInfinity;
            float intervalSpeed = 0f;
            // Narrow phase at the current pose and at the predicted pose (lateral cut-in prediction).
            for (int phase = 0; phase < 2; phase++) {
                Vec3 center = phase == 0 ? obstacle.Center : predictedCenter;
                if (!_lanes.TryProject(lane, center, out float s, out float lateral, out _)) {
                    continue;
                }
                if (!_lanes.TryGetFrame(lane, s, out Vec3 projectedPoint, out Vec3 laneForward)) {
                    continue;
                }
                // Vertical isolation: an overpass body must not brake the lane underneath (and vice versa).
                float verticalTolerance = MathF.Max(obstacle.HalfHeight, 0.5f) + 2.2f;
                if (MathF.Abs(center.y - (projectedPoint.y + 1.0f)) > verticalTolerance) {
                    continue;
                }
                float laneHalfWidth = _lanes.LaneWidth[lane] * 0.5f;
                Vec3 laneRight = TrafficVec.RightFromForward(laneForward, TrafficVec.WorldUp);
                float lateralExtent = MathF.Abs(TrafficVec.Dot(right, laneRight)) * halfWidth
                                      + MathF.Abs(TrafficVec.Dot(forward, laneRight)) * halfLength;
                if (MathF.Abs(lateral) > laneHalfWidth + lateralExtent + padding) {
                    continue;
                }
                // Along-lane extent of the OBB footprint plus the predicted sweep in the driving direction.
                float alongExtent = MathF.Abs(TrafficVec.Dot(forward, laneForward)) * halfLength
                                    + MathF.Abs(TrafficVec.Dot(right, laneForward)) * halfWidth;
                // Reject lanes that only look close laterally: the projection clamps to the lane ends, so a
                // body parked past the end of this lane (e.g. in the next segment) would otherwise be
                // attributed to this lane. Only bodies whose footprint actually reaches the lane count.
                float overshoot = TrafficVec.Dot(TrafficVec.Sub(center, projectedPoint), laneForward);
                if (MathF.Abs(overshoot) > alongExtent + padding) {
                    continue;
                }
                float velocityAlong = TrafficVec.Dot(obstacle.Velocity, laneForward);
                float forwardSweep = phase == 0 ? Math.Max(0f, velocityAlong) * predictionTime : 0f;
                float backwardSweep = phase == 0 ? Math.Max(0f, -velocityAlong) * predictionTime : 0f;
                float front = s + alongExtent + forwardSweep;
                float tail = s - alongExtent - backwardSweep;
                if (front <= 0f || tail >= laneLength) {
                    continue;
                }
                front = MathF.Min(front, laneLength);
                tail = MathF.Max(tail, 0f);
                if (front <= tail) {
                    continue;
                }
                intervalFront = MathF.Max(intervalFront, front);
                intervalTail = MathF.Min(intervalTail, tail);
                intervalSpeed = MathF.Max(intervalSpeed, MathF.Max(0f, velocityAlong));
            }
            if (float.IsNegativeInfinity(intervalFront) || float.IsPositiveInfinity(intervalTail)) {
                continue;
            }
            AddInterval(lane, intervalFront, intervalTail, intervalSpeed, obstacle.Owner);
            projectedAny = true;
        }
        if (projectedAny) {
            ProjectedObstacleCount++;
        }
    }

    private Vec3 GetLaneForward(int lane, float s) {
        return _lanes.TryGetFrame(lane, s, out _, out Vec3 forward) ? forward : new Vec3(0f, 0f, 1f);
    }

    private void AddInterval(int lane, float front, float tail, float speed, TrafficId owner) {
        if (_intervalCount >= _intervalLane.Length) {
            int size = _intervalLane.Length * 2;
            Array.Resize(ref _intervalLane, size);
            Array.Resize(ref _intervalFront, size);
            Array.Resize(ref _intervalTail, size);
            Array.Resize(ref _intervalSpeed, size);
            Array.Resize(ref _intervalOwner, size);
        }
        _intervalLane[_intervalCount] = lane;
        _intervalFront[_intervalCount] = front;
        _intervalTail[_intervalCount] = tail;
        _intervalSpeed[_intervalCount] = speed;
        _intervalOwner[_intervalCount] = owner;
        _intervalCount++;
    }

    public void CountInto(LaneOccupancy occupancy) {
        for (int i = 0; i < _intervalCount; i++) {
            occupancy.CountInterval(_intervalLane[i], _intervalFront[i], _intervalTail[i]);
        }
    }

    public void EmitInto(LaneOccupancy occupancy) {
        for (int i = 0; i < _intervalCount; i++) {
            occupancy.EmitInterval(_intervalLane[i], _intervalFront[i], _intervalTail[i], _intervalSpeed[i],
                OccupancyKind.Obstacle, -1 - i, _intervalOwner[i]);
        }
    }
}
