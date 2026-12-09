using System;
using System.Collections.Generic;

namespace BusDriver.Core.traffic.simulation;

/// <summary>
/// Per-junction conflict table: which junction connector lanes may be occupied at the same time.
///
/// <para><b>Why</b>: the first version of <see cref="JunctionArbiter"/> used a whole-junction mutex (one
/// vehicle per junction at a time), which made every junction behave like an all-way stop: vehicles
/// queued and stopped even when their paths never crossed. This table lets the arbiter grant several
/// <b>conflict-free</b> movements at once, while still serialising every pair whose paths physically
/// overlap or merge. Traffic lights are a separate gate: <see cref="TrafficTickInput.Signals"/> decides
/// which phase groups may enter at all, and this table then arbitrates within the green group.</para>
///
/// <para><b>Self-conflict caveat</b>: the mask is diagonal-true (a movement "conflicts" with itself) so the
/// old whole-junction mutex could use it uniformly. The arbiter must NOT treat a holder with the same
/// entry movement as a crossing conflict — that serialised every platoon and made cars stop at a green
/// light until the car ahead cleared the whole junction (fixed 2026-10-25, see
/// <see cref="JunctionArbiter"/>); same-movement following is governed by the leader/occupancy and
/// exit-room constraints instead.</para>
///
/// <para><b>Model</b>: a junction is the set of lanes with <c>LaneJunction[lane] == j</c> (all connector
/// lanes carrying that junction id). Every such lane is a possible <i>movement entry</i>; the movement
/// covers the entry lane plus every junction lane reachable through successor links inside the junction
/// (bounded to keep pathological chains finite), and the road lanes it exits into.</para>
///
/// <para><b>Conflict</b> between two movements if any reachable lane pair conflicts geometrically
/// (minimum XZ distance between the two centre lines &lt; (w_i + w_j) / 2 * <see cref="ConflictWidthFactor"/>
/// and height difference &lt; <see cref="ConflictHeight"/>) or the movements share a reachable lane /
/// exit lane (merge). Missing or degenerate geometry is treated as conflicting (conservative).</para>
///
/// The table is built once per <see cref="LaneTable"/> (one graph version): deterministic, allocation-free
/// during the tick, and symmetric.
/// </summary>
public sealed class JunctionConflicts {
    /// <summary>Fraction of the summed half-widths used as the geometric conflict threshold.</summary>
    public const float ConflictWidthFactor = 0.9f;

    /// <summary>Vertical tolerance: lanes further apart in Y than this cannot collide (bridges, ramps).</summary>
    public const float ConflictHeight = 1.5f;

    /// <summary>Extra margin added to the distance threshold to cover polyline sample gaps.</summary>
    public const float SegmentMargin = 0.5f;

    private const int MaxDepth = 8;

    private readonly LaneTable _lanes;

    // Junction lane lists (CSR over junctions).
    public int[] LaneStart = Array.Empty<int>();
    public int[] LaneList = Array.Empty<int>();

    /// <summary>Per lane: local index inside its junction, or -1 when the lane is not a junction lane.</summary>
    public int[] LaneLocal = Array.Empty<int>();

    // Movement reach / exit sets (CSR keyed by global movement id).
    public int[] MovementStart = Array.Empty<int>();
    public int[] ReachStart = Array.Empty<int>();
    public int[] ReachData = Array.Empty<int>();
    public int[] ExitStart = Array.Empty<int>();
    public int[] ExitData = Array.Empty<int>();

    // Conflict masks: n*n booleans per junction, symmetric, diagonal true.
    public int[] ConflictStart = Array.Empty<int>();
    public bool[] ConflictMask = Array.Empty<bool>();

    public int JunctionCount { get; }

    public int MovementCount => Math.Max(0, ReachStart.Length - 1);

    public int ConflictingPairs { get; private set; }

    public int NonConflictingPairs { get; private set; }

    public int MaxLanesPerJunction { get; private set; }

    public int MaxConflictDegree { get; private set; }

    /// <summary>Junctions where every movement pair conflicts (no concurrency possible).</summary>
    public int FullySerialisedJunctions { get; private set; }

    /// <summary>Junctions with at least one conflict-free movement pair.</summary>
    public int ConcurrentJunctions { get; private set; }

    /// <summary>Junctions with a single movement (nothing to compare).</summary>
    public int SingleMovementJunctions { get; private set; }

    /// <summary>Conflict-degree histogram: index = number of movements a lane conflicts with.</summary>
    public int[] DegreeHistogram { get; private set; } = Array.Empty<int>();

    /// <summary>Distance threshold used for the geometric test (metres, diagnostic).</summary>
    public float Clearance { get; private set; }

    /// <summary>True when the old lane-width-based threshold was used instead of a fixed clearance.</summary>
    public bool UsesLaneWidths { get; private set; }

    public double BuildMs { get; private set; }

    private JunctionConflicts(LaneTable lanes) {
        _lanes = lanes;
        JunctionCount = Math.Max(0, lanes.JunctionCount);
    }

    public static JunctionConflicts Build(LaneTable lanes, float clearance = 2f, bool useLaneWidths = false) {
        if (lanes is null) {
            throw new ArgumentNullException(nameof(lanes));
        }
        clearance = float.IsFinite(clearance) ? MathF.Max(0.2f, clearance) : 2f;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        JunctionConflicts conflicts = new(lanes) {
            Clearance = clearance,
            UsesLaneWidths = useLaneWidths,
        };
        conflicts.BuildTable();
        watch.Stop();
        conflicts.BuildMs = watch.Elapsed.TotalMilliseconds;
        conflicts.DegreeHistogram = conflicts.BuildDegreeHistogram();
        return conflicts;
    }

    public int LanesInJunction(int junction) =>
        junction >= 0 && junction < JunctionCount ? LaneStart[junction + 1] - LaneStart[junction] : 0;

    public int LaneAt(int junction, int local) => LaneList[LaneStart[junction] + local];

    public int MovementOf(int lane) {
        if ((uint)lane >= (uint)LaneLocal.Length) {
            return -1;
        }
        int local = LaneLocal[lane];
        if (local < 0) {
            return -1;
        }
        int junction = _lanes.LaneJunction[lane];
        return junction >= 0 ? MovementStart[junction] + local : -1;
    }

    /// <summary>
    /// True when two movements of <paramref name="junction"/> (given as local lane indices, i.e. the
    /// value returned by <see cref="LaneLocal"/>) conflict and must not be held at the same time.
    /// </summary>
    public bool Conflicts(int junction, int localA, int localB) {
        if (junction < 0 || junction >= JunctionCount) {
            return true;
        }
        int n = LaneStart[junction + 1] - LaneStart[junction];
        if ((uint)localA >= (uint)n || (uint)localB >= (uint)n) {
            return true;
        }
        return ConflictMask[ConflictStart[junction] + localA * n + localB];
    }

    /// <summary>Number of movements a junction entry lane conflicts with (diagnostics).</summary>
    public int ConflictDegreeOf(int lane) {
        if ((uint)lane >= (uint)LaneLocal.Length || LaneLocal[lane] < 0) {
            return 0;
        }
        int junction = _lanes.LaneJunction[lane];
        int n = LaneStart[junction + 1] - LaneStart[junction];
        int row = ConflictStart[junction] + LaneLocal[lane] * n;
        int degree = 0;
        for (int k = 0; k < n; k++) {
            if (ConflictMask[row + k]) {
                degree++;
            }
        }
        return degree;
    }

    // ------------------------------------------------------------------ build

    private void BuildTable() {
        int laneCount = _lanes.LaneCount;
        LaneLocal = new int[laneCount];
        Array.Fill(LaneLocal, -1);
        if (JunctionCount == 0) {
            LaneStart = new int[1];
            MovementStart = new int[1];
            ReachStart = new int[1];
            ExitStart = new int[1];
            ConflictStart = new int[1];
            return;
        }

        // 1. Group junction lanes by junction (CSR, lane ids ascending -> deterministic movement ids).
        LaneStart = new int[JunctionCount + 1];
        for (int lane = 0; lane < laneCount; lane++) {
            int junction = _lanes.LaneJunction[lane];
            if (junction >= 0 && junction < JunctionCount) {
                LaneStart[junction + 1]++;
            }
        }
        for (int j = 0; j < JunctionCount; j++) {
            LaneStart[j + 1] += LaneStart[j];
        }
        LaneList = new int[LaneStart[JunctionCount]];
        int[] cursor = new int[JunctionCount];
        Array.Copy(LaneStart, cursor, JunctionCount);
        for (int lane = 0; lane < laneCount; lane++) {
            int junction = _lanes.LaneJunction[lane];
            if (junction < 0 || junction >= JunctionCount) {
                continue;
            }
            int local = cursor[junction] - LaneStart[junction];
            LaneLocal[lane] = local;
            LaneList[cursor[junction]++] = lane;
        }

        // 2. Movement ids are (junction, local lane) flattened.
        MovementStart = new int[JunctionCount + 1];
        for (int j = 0; j < JunctionCount; j++) {
            MovementStart[j + 1] = MovementStart[j] + LanesInJunction(j);
            int n = LanesInJunction(j);
            if (n > MaxLanesPerJunction) {
                MaxLanesPerJunction = n;
            }
        }
        int movementCount = MovementStart[JunctionCount];

        // 3. Reachable / exit lane sets per movement (successor closure inside the junction).
        var reachLists = new List<int>[movementCount];
        var exitLists = new List<int>[movementCount];
        int[] seen = new int[laneCount];
        int[] exitSeen = new int[laneCount];
        int stamp = 0;
        var stack = new List<int>(16);
        for (int j = 0; j < JunctionCount; j++) {
            int n = LanesInJunction(j);
            for (int local = 0; local < n; local++) {
                int movement = MovementStart[j] + local;
                int entry = LaneAt(j, local);
                var reach = new List<int>(4);
                var exits = new List<int>(2);
                stamp++;
                stack.Clear();
                stack.Add(entry);
                seen[entry] = stamp;
                while (stack.Count > 0 && reach.Count < 64) {
                    int lane = stack[^1];
                    stack.RemoveAt(stack.Count - 1);
                    reach.Add(lane);
                    int succCount = _lanes.SuccCount[lane];
                    for (int k = 0; k < succCount; k++) {
                        int next = _lanes.Succ(lane, k);
                        if (next < 0 || next >= laneCount) {
                            continue;
                        }
                        if (_lanes.LaneJunction[next] == j) {
                            if (seen[next] != stamp) {
                                seen[next] = stamp;
                                stack.Add(next);
                            }
                        } else if (exitSeen[next] != stamp) {
                            exitSeen[next] = stamp;
                            exits.Add(next);
                        }
                    }
                }
                reachLists[movement] = reach;
                exitLists[movement] = exits;
            }
        }

        // 4. Flatten reach / exit sets.
        ReachStart = new int[movementCount + 1];
        ExitStart = new int[movementCount + 1];
        int reachTotal = 0;
        int exitTotal = 0;
        for (int m = 0; m < movementCount; m++) {
            ReachStart[m] = reachTotal;
            ExitStart[m] = exitTotal;
            reachTotal += reachLists[m].Count;
            exitTotal += exitLists[m].Count;
        }
        ReachStart[movementCount] = reachTotal;
        ExitStart[movementCount] = exitTotal;
        ReachData = new int[reachTotal];
        ExitData = new int[exitTotal];
        for (int m = 0; m < movementCount; m++) {
            List<int> reach = reachLists[m];
            reach.CopyTo(ReachData, ReachStart[m]);
            List<int> exits = exitLists[m];
            exits.CopyTo(ExitData, ExitStart[m]);
        }

        // 5. Pairwise movement conflict masks.
        ConflictStart = new int[JunctionCount + 1];
        int maskTotal = 0;
        for (int j = 0; j < JunctionCount; j++) {
            ConflictStart[j] = maskTotal;
            int n = LanesInJunction(j);
            maskTotal += n * n;
        }
        ConflictStart[JunctionCount] = maskTotal;
        ConflictMask = new bool[maskTotal];

        int[] markReach = new int[laneCount];
        int[] markExit = new int[laneCount];
        int pairStamp = 0;
        for (int j = 0; j < JunctionCount; j++) {
            int n = LanesInJunction(j);
            int rowBase = ConflictStart[j];
            if (n == 0) {
                continue;
            }
            if (n == 1) {
                SingleMovementJunctions++;
                ConflictMask[rowBase] = true;
                continue;
            }
            int conflictingInJunction = 0;
            for (int a = 0; a < n; a++) {
                int movementA = MovementStart[j] + a;
                // Diagonal: a movement always conflicts with itself (one vehicle per movement).
                ConflictMask[rowBase + a * n + a] = true;
                int degree = 1;
                for (int b = a + 1; b < n; b++) {
                    int movementB = MovementStart[j] + b;
                    pairStamp++;
                    bool conflict = MovementsConflict(j, movementA, movementB, pairStamp, markReach, markExit);
                    if (conflict) {
                        ConflictingPairs++;
                        conflictingInJunction++;
                        degree++;
                        ConflictMask[rowBase + a * n + b] = true;
                        ConflictMask[rowBase + b * n + a] = true;
                    } else {
                        NonConflictingPairs++;
                    }
                }
                if (degree > MaxConflictDegree) {
                    MaxConflictDegree = degree;
                }
            }
            if (conflictingInJunction == n * (n - 1) / 2) {
                FullySerialisedJunctions++;
            } else {
                ConcurrentJunctions++;
            }
        }
    }

    private int[] BuildDegreeHistogram() {
        int max = 1;
        for (int lane = 0; lane < _lanes.LaneCount; lane++) {
            if (LaneLocal[lane] < 0) {
                continue;
            }
            int degree = ConflictDegreeOf(lane);
            if (degree > max) {
                max = degree;
            }
        }
        var histogram = new int[max + 1];
        for (int lane = 0; lane < _lanes.LaneCount; lane++) {
            if (LaneLocal[lane] < 0) {
                continue;
            }
            histogram[ConflictDegreeOf(lane)]++;
        }
        return histogram;
    }

    private bool MovementsConflict(int junction, int movementA, int movementB, int stamp,
        int[] markReach, int[] markExit) {
        int reachA0 = ReachStart[movementA];
        int reachA1 = ReachStart[movementA + 1];
        int reachB0 = ReachStart[movementB];
        int reachB1 = ReachStart[movementB + 1];
        // Shared reachable lane: one movement flows into the other, or both merge into the same segment.
        for (int i = reachA0; i < reachA1; i++) {
            markReach[ReachData[i]] = stamp;
        }
        for (int i = reachB0; i < reachB1; i++) {
            if (markReach[ReachData[i]] == stamp) {
                return true;
            }
        }
        // Shared exit road lane: both movements merge right after the junction.
        int exitA0 = ExitStart[movementA];
        int exitA1 = ExitStart[movementA + 1];
        for (int i = exitA0; i < exitA1; i++) {
            markExit[ExitData[i]] = stamp;
        }
        for (int i = ExitStart[movementB]; i < ExitStart[movementB + 1]; i++) {
            if (markExit[ExitData[i]] == stamp) {
                return true;
            }
        }
        // Geometric overlap of any reachable lane pair.
        for (int i = reachA0; i < reachA1; i++) {
            int laneA = ReachData[i];
            for (int k = reachB0; k < reachB1; k++) {
                if (LanesConflict(laneA, ReachData[k])) {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// True when the two centre lines come closer than the lateral clearance (and are at the same height).
    /// The test is symmetric: it computes the true 3D segment-to-segment distance in XZ (with a 2D
    /// proper-intersection fast path), so an X-crossing whose sample endpoints do not line up is still
    /// detected. Both argument orders produce the same answer — the old point-to-segment scan was
    /// asymmetric and could miss sparse-sample crossings.
    /// </summary>
    private bool LanesConflict(int laneA, int laneB) {
        if (laneA == laneB) {
            return true;
        }
        int samplesA = _lanes.LaneSampleCount[laneA];
        int samplesB = _lanes.LaneSampleCount[laneB];
        float lengthA = _lanes.LaneLength[laneA];
        float lengthB = _lanes.LaneLength[laneB];
        if (samplesA < 2 || samplesB < 2 || !(lengthA > 0.05f) || !(lengthB > 0.05f)) {
            // Missing / degenerate geometry: conservative.
            return true;
        }
        float widthA = _lanes.LaneWidth[laneA];
        float widthB = _lanes.LaneWidth[laneB];
        float threshold;
        if (UsesLaneWidths) {
            if (!(widthA > 0.05f) || !(widthB > 0.05f)) {
                return true;
            }
            threshold = (widthA + widthB) * 0.5f * ConflictWidthFactor + SegmentMargin;
        } else {
            threshold = Clearance + SegmentMargin;
        }
        float thresholdSq = threshold * threshold;
        int startA = _lanes.LaneSampleStart[laneA];
        int startB = _lanes.LaneSampleStart[laneB];
        for (int i = 0; i + 1 < samplesA; i++) {
            Vec3 a0 = _lanes.SamplePosition[startA + i];
            Vec3 a1 = _lanes.SamplePosition[startA + i + 1];
            for (int k = 0; k + 1 < samplesB; k++) {
                Vec3 b0 = _lanes.SamplePosition[startB + k];
                Vec3 b1 = _lanes.SamplePosition[startB + k + 1];
                SegmentDistanceXZ(a0, a1, b0, b1,
                    out float distanceSq, out float yA, out float yB, out bool intersects);
                if (intersects) {
                    if (MathF.Abs(yA - yB) < ConflictHeight) {
                        return true;
                    }
                    continue;
                }
                if (distanceSq < thresholdSq && MathF.Abs(yA - yB) < ConflictHeight) {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Squared minimum XZ distance between segments a0→a1 and b0→b1, plus the Y of the closest points.
    /// <paramref name="intersects"/> is true for a proper 2D crossing (distance 0).
    /// <para>Internal for the headless regression: the degenerate/parallel branches must stay finite,
    /// symmetric and free of NaN.</para>
    /// </summary>
    internal static void SegmentDistanceXZ(in Vec3 a0, in Vec3 a1, in Vec3 b0, in Vec3 b1,
        out float distanceSq, out float yA, out float yB, out bool intersects) {
        intersects = false;
        float d1x = a1.x - a0.x;
        float d1z = a1.z - a0.z;
        float d2x = b1.x - b0.x;
        float d2z = b1.z - b0.z;
        float rx = a0.x - b0.x;
        float rz = a0.z - b0.z;
        float a = d1x * d1x + d1z * d1z;
        float e = d2x * d2x + d2z * d2z;
        float f = d2x * rx + d2z * rz;
        float c = d1x * rx + d1z * rz;
        float b = d1x * d2x + d1z * d2z;
        float denom = a * e - b * b;

        // Proper 2D intersection (strictly inside both segments, with a small epsilon).
        float cross = d1x * d2z - d1z * d2x;
        if (MathF.Abs(cross) > 1e-7f) {
            float t = (rz * d2x - rx * d2z) / cross;
            float u = (rz * d1x - rx * d1z) / cross;
            if (t >= -1e-5f && t <= 1f + 1e-5f && u >= -1e-5f && u <= 1f + 1e-5f) {
                float ct = Math.Clamp(t, 0f, 1f);
                float cu = Math.Clamp(u, 0f, 1f);
                yA = a0.y + (a1.y - a0.y) * ct;
                yB = b0.y + (b1.y - b0.y) * cu;
                distanceSq = 0f;
                intersects = true;
                return;
            }
        }

        float s;
        float uu;
        if (a <= 1e-9f && e <= 1e-9f) {
            // Both segments are points: the only pair is (a0, b0).
            s = 0f;
            uu = 0f;
        } else if (a <= 1e-9f) {
            s = 0f;
            uu = Math.Clamp(f / e, 0f, 1f);
        } else if (e <= 1e-9f) {
            // Degenerate second segment: uu stays 0 and s projects b0 onto A. Dividing by e here used to
            // produce 0/0 = NaN for a point lying exactly on the line extension.
            uu = 0f;
            s = Math.Clamp(-c / a, 0f, 1f);
        } else {
            if (denom <= 1e-9f) {
                // Parallel segments: the closed-form s divides by ~0. Anchor on a0, solve uu, then let the
                // usual endpoint correction reject uu outside [0,1]. This keeps the result symmetric and
                // finite instead of clamping an enormous quotient.
                s = 0f;
            } else {
                s = Math.Clamp((b * f - c * e) / denom, 0f, 1f);
            }
            uu = (b * s + f) / e;
            if (uu < 0f) {
                uu = 0f;
                s = Math.Clamp(-c / a, 0f, 1f);
            } else if (uu > 1f) {
                uu = 1f;
                s = Math.Clamp((b - c) / a, 0f, 1f);
            }
        }

        float pax = a0.x + d1x * s;
        float paz = a0.z + d1z * s;
        float pbx = b0.x + d2x * uu;
        float pbz = b0.z + d2z * uu;
        float dx = pax - pbx;
        float dz = paz - pbz;
        distanceSq = dx * dx + dz * dz;
        yA = a0.y + (a1.y - a0.y) * s;
        yB = b0.y + (b1.y - b0.y) * uu;
    }
}
