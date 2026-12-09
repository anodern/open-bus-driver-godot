# World Pipeline (Phase 1)

Phase 1 delivers `bus1.mbd` visualization with road collision, line markings, and spatial chunk loading. **Status (2026-10-21):** world loading, animated models, movers, signs and vegetation are implemented; `MapDriveTest` supports range-streamed driving. Junction traversal, visual parity, streaming frame times and resource cleanup still need validation. See `roadmap.md` §2 for the current verification record and next route gameplay milestone. **Reconciled against code on 2026-11-26** (see `Known limits`): material family count, vegetation prefab-slot count, mission sun/sky wiring, deprecated `JunctionTerrainAligner`, and the unbuilt `ParityCaseTest` scene were corrected.

## Architecture

```
MbdFile
  └── WorldChunkManager (256 m grid, camera-driven load/unload)
        └── WorldChunk
              └── IOriginHandler → Node3D / registry entry
```

Handlers live in `src/world/handlers/`. Registration is in `OriginHandlerRegistry` (13 MBD origin types, including MissionPoint `0x05`).

## Road mesh and markings

`RoadOriginHandler` delegates to `RoadMeshGenerator`:

- Bezier strips for pavement, center divider, sidewalks, terrain shoulders; railings are template pieces placed by column interpolation (see Road Railings below)
- Longitudinal segment count `N = ceil(tangent / step)` (15 m, 5 m with `HalfRoadStep`; terrain-only roads use 4/12/16 m Quad size); columns `0..N`
- The road surface is always **two half-width strips** (left/right of the centre line, four vertices per cross-section), with or without a raised median; each half maps U from `textureLeft` to `textureRight`
- Road texture V is per column: `i × 3` for a 15 m column and `i × 1` for a `HalfRoadStep` 5 m column (0.2 periods/m); sidewalk V stays on its own `length × 0.25` approximation
- Appearance transition: when the backward road has a different `matNum`, the first column is replaced by an 8-vertex/12-index patch drawn with `pbr_weight2` (`base` = previous asphalt, `over` = current asphalt, `mask` = `/material/road/trans0..2.tobj`); numeric material parameters are averaged. `BUSDRIVER_ROAD_TRANSITION=0` restores the hard cut, `BUSDRIVER_ROAD_TRANSITION_FLIP=1` swaps base/over, `BUSDRIVER_ROAD_TRANSITION_MASK=0|1|2` overrides the mask
- Cross-segment road width smoothing (original `desc+0x32/0x33`): when the adjacent segment has a different `roadNum` and both `roadOffset`s are positive, the first/last `transitionWidth` columns blend `roadOffset` from/to the neighbor value; the same per-column offset drives pavement, median, line decals, kerbs/sidewalks, terrain bases and railings
- Prefab terrain records are indexed by the **Node # slot** `s = (nodeIndex + k) mod nodeCount` (terrain block, PDD edge points and noise side all use `s`), while row directions use `indexs[k] / indexs[k−1]`; indexing terrain by the loop counter k shifts quad/coef/type to the wrong edge for prefabs with `nodeIndex != 0`
- Terrain row direction follows the original fanning rule: `dir = normalize_xz(far(f) − base(f))`, where the far reference curve is the centerline Bezier with all four control points shifted sideways by the endpoint normals × `(roadSize + 201)` (terrain-only: 201); local perpendiculars are wrong on curves
- Prefab terrain rows are built from PDD terrain points with the original **horizontal slerp** row direction between `dA = firstPoint − node[indexs[k]]` and `dB = lastPoint − node[indexs[k−1]]`; row noise uses adjacent road side flags (first row `node[indexs[k]]`, remaining rows `node[indexs[k−1]]`) in world space
- `RoadDefLoader` (`src/core/fs/RoadDefLoader.cs`) reads `road.def` look data (lane count, center line, etc.)
- `RoadLineUvMapper` builds markings from road_look flags following the original rules: lateral positions are hard-coded lane indices (`4.5/9/13.5 m`) plus the interpolated `roadOffset` (laneCount fields are not used); `centerLine==1` = 20 cm yellow center band, `whiteStyle` 1 = solid white / other = long white dash, the 8th field (`useWhiteHalf`) adds white lane dashes; side V = 0.1/m (5 m dash / 5 m gap), center V = 0.2/m. `lines.dds` is 128×256 with three usable bands (A solid white, B long white dash, C yellow); strips are decals lifted 2 cm to avoid z-fighting; **line surfaces have no collision**
- PDD 程序化路面（`PrefabMeshBuilder`）是移植期占位几何，默认关闭；原版路口路面由 Prefab PMD 自带（调试可设 `BUSDRIVER_PDD_ROADS=1`）
- Prefab terrain strips (PDD) use the original **row direction**: horizontal slerp between endpoint node directions `dA = firstPoint − node[indexs[k]]` and `dB = lastPoint − node[indexs[k−1]]`; per-point polyline normals are wrong at bent PDD edges (up to 31° / tens of metres at the outer rows)
- `RoadCollisionBuilder` adds `StaticBody3D` + `ConcavePolygonShape3D` for drivable surfaces
- `RoadMeshProbe` (dev) validates sidewalk widths and line UV mapping in smoke tests

### Road Railings

Railing meshes use `railing.def` and PMD groups such as `start5m`,
`center5m`, `end5m`, `start15m`, `center15m`, and `end15m`. The start/end role
is assigned across a connected road chain, not independently per road origin.

`RoadRailingChain` follows MBD node topology:

- previous road: current road `startIndex` node's `backOrigin`
- next road: current road `endIndex` node's `thisOrigin`
- chain only continues when the same side has matching `railNum` and
  `railOffset`, and the endpoints still connect

Do not scan all road origins by endpoint position to infer railing chains. At
intersections or overlapping endpoints that can choose the wrong branch and make
an internal segment receive `start`/`end` geometry, which appears as a broken
wall/railing.

**Piece placement (verified 2026-11-30, R8_1–R8_4, max 0.12 mm).** One template
piece covers one road segment. Within a piece the original does **not** evaluate
the Bezier curve per vertex; it linearly blends the segment's two road columns
(the same `t = i / N` columns used by the pavement strip):

```
progress = (templateZ - minZ) / lengthZ
pos      = lerp(colStartPos, colEndPos, progress)
fwd      = lerp(colStartDir, colEndDir, progress)     // NOT normalized
right    = (-fwd.z, 0, fwd.x)                         // length = |fwd| < 1 on bends
up       = normalize(fwd.normalized() × right.normalized())
world    = pos + axisX * localX + up * localY + sideSign * railOffset * right
```

Two consequences matter:

- on a bend the cross-section shrinks by `|lerp(tangent)|` (≈0.6% at 30° of turn),
  and the `railOffset` translation shrinks by the same factor; using a normalized
  right vector over-shoots by up to 12 cm at 10 m offset — the old per-vertex
  Bezier evaluation was worse (up to 42 cm),
- `up` stays unit length (world Y is not scaled), which is why the vertical
  vertices match exactly even where the lateral ones were previously off.

Pieces therefore attach exactly at the segment columns, and consecutive pieces
share those columns with the pavement/kerb/sidewalk strips. Straight roads are
unaffected (all variants coincide). `BUSDRIVER_RAIL_DEBUG=1` logs each piece
(role, scale, template length, column position, offset); `ParityCaseScene` with
`BUSDRIVER_PARITY_RAIL_TEMPLATES=<path>` dumps every railing template's local mesh
for offline fitting. Not yet covered by a capture: 5 m pieces (`segmentLength <=
7.5`), sloped roads, and terrain-only roads' right railing (R8 cases are all
`CityRoad`/normal roads, i.e. `mirrorTemplateX = true`).

### Road signs

Road origins also carry **sign objects** (the original editor's "Sign Add" tool writes them
into the road record; see `sign-generation.md`). Three sources feed the same pipeline:

- the map-authored sign list on the road record (890 records on 237 roads in `bus1`),
- the implicit road-side rows stored in each side's `modelNum / modelOffset / modelDistance`
  fields (2332 instances — mostly street lamps and bridge pillars),
- the random street furniture of ordinary city roads from the `random_signs` pool
  (66 instances on 16 roads in `bus1`).

`RoadOriginHandler` builds them with `SignSpawner` and parents them to the road node, so they
stream with their road chunk. Placement is `SignPlacement` (`src/core/world/`, engine free):
Bezier curve at `posCoef`, lateral `offset`, vertical `height`, plus the record's own rotation;
boards face the traffic of their own side. Navigation boards get overlay plates attached to
named PMG locators (`sign.city1_N` / `sign.arrow_N`), and lamps get an additive ground decal.
Collision comes from the model's `.pmc` boxes (AABB fallback when the file has no box locators),
skipped for `nocollide` entries. `fall = true` entries are dynamic `RigidBody3D` objects (the bus
can knock barrels, cones and lamps over); the rest are static. Fall bodies **spawn asleep** and a
short-lived `SignSleepGuard` keeps them asleep for the first physics frames, so they keep the
authored pose (no tipping at spawn, no falling off viaducts) until a collision wakes them;
`BUSDRIVER_SIGN_SLEEP=0` disables this for A/B. Two headless regressions cover it:
`scenes/dev/SignPhysicsTest.tscn` (idle stability + projectile knock-down) and
`scenes/dev/SignIdleAudit.tscn` (whole-map idle audit: all fall bodies asleep, zero drift).

`WorldChunkManager.SpawnSigns` (default true) is the switch; dev scenes can set
`BUSDRIVER_SIGNS=0` / `BUSDRIVER_SIGN_PHYSICS=0` for an A/B render.

## Vegetation

Road sides and prefab terrain slots carry a `tree` u16 (`0xFFFF` = none) = `vegetation.def` scheme index.
A scheme selects a billboard model list, a lateral band (`road_off_min..road_off_max`) and a `wrap_size`
pattern period. Vegetation is generated per **terrain band**, not by along-road spacing: the original
projects each band into a fixed 25×25 jittered point pattern tiled every `wrap_size` metres (density
`625 / wrap_size²`), keeps the points inside the band, resolves their height on the band triangle, and
picks a random model from the scheme with a deterministic per-road RNG. Positions/tint are world-anchored
and deterministic; the only random quantity is the model index. When `shadows` is set, a fake ground-shadow
overlay is added for the band (the original darkens the band's terrain vertex colours by 0.86).
`bus1` generates 14,575 billboard instances (2,166 per-model batches, 8,478 shadow bands) from 545 built road
side strips + 14 prefab slots. The map data has 17 prefab `tree` slots; 3 are skipped by the planner
(invalid scheme / no terrain rows), so the build-side counter `VegetationBuildStats.PrefabSlots` reports 14 —
confirmed by `VegetationAudit` (`prefabSlots=14`).

Billboard orientation follows the original: quads face the **camera position** (yaw from tree→camera
horizontal vector), not the camera orientation — rotating the view leaves trees unchanged, translating the
camera re-orients them (author-confirmed original behaviour, reproduced by the billboard shader).
Material `tint` from the vegetation `.mat` files (0.7 for bush/leaf/desert/snow families) is folded into the
billboard albedo. For positional parity the recreated 25×25 pattern can be replaced by the exact original
625-point table at startup via `BUSDRIVER_VEG_PATTERN_FILE=<txt>` (local-only calibration file; total count
14,496 with the exact table vs 14,575 with the recreated one).

Implementation: `src/core/fs/VegetationDefLoader.cs` (def), `src/core/world/VegetationPlanner.cs`
(band/pattern/RNG), `src/world/VegetationRenderer.cs` + `shaders/vegetation_billboard.gdshader`
(MultiMesh billboards, alpha scissor, fake shadows), `src/world/VegetationPatternCalibration.cs` (optional
exact-table override). Full spec and known deviations:
[vegetation-generation.md](vegetation-generation.md). Regressions:
`dotnet run --project tools/BusDriver.Smoke -- --vegetation-tests` and
`scenes/dev/VegetationAudit.tscn` (whole-map count, headless) / `scenes/dev/VegetationRenderTest.tscn`
(billboard render self-test; `BUSDRIVER_VEG_CAMERA_YAW` rotates the camera in place to check the
rotation-vs-translation billboard rule).

## Physics layers

| Layer | Bit | Name | Usage |
|-------|-----|------|--------|
| 1 | `road` | Road, center, sidewalk, rail |
| 2 | `terrain` | Road shoulder terrain strips |
| 3 | `vehicle` | Vehicle rigid bodies |
| 4 | `trigger` | Bus stop `Area3D` |

Vehicle wheels use `WorldPhysicsLayers.VehicleGroundMask` (`road | terrain`).

Road meshes get `StaticBody3D` + `ConcavePolygonShape3D` via `RoadCollisionBuilder`.

## Chunk streaming

| Parameter | Default | Description |
|-----------|---------|-------------|
| `ChunkSize` | 256 | World units per chunk axis |
| `LoadRadius` | 512 | Load chunks within this distance of camera |
| `UnloadRadius` | 768 | Unload chunks beyond this distance |
| `OriginsPerFrame` | 8 | Yield interval while spawning a chunk |

Set `SpawnAllChunksOnReady = true` to load the entire map (benchmarks / full-map checks), or call
`UpdateStreaming(position)` manually before the player camera exists. `MapDriveTest` now streams by
range by default: it preloads the spawn chunk (so the bus has road collision on its first frame),
then follows the player camera; `BUSDRIVER_MAP_LOAD_ALL=1` restores the whole-map mode. Long-lived
origins (movers crossing chunk borders) are registered in every chunk along their route and
reference-counted.

After a chunk finishes spawning, `WorldChunkManager` calls `TerrainNormalStitcher.Stitch`
(`src/world/TerrainNormalStitcher.cs`, call site `WorldChunkManager.cs:325`): it averages the
normals of terrain vertices that share the same world position across meshes (road shoulders and
prefab terrain), so specular/reflection is continuous across strip and junction seams instead of
jumping per mesh.

## Origin handlers

| Type | Handler | Output |
|------|---------|--------|
| Road | `RoadOriginHandler` | Bezier road mesh + collision + road signs (`SignSpawner`) |
| Model | `ModelOriginHandler` | PMD instance |
| Prefab | `PrefabOriginHandler` | PMD from `prefab.def` + PDD offset; PDD lane debug overlay when `ShowDebugMarkers` |
| Building | `BuildingOriginHandler` | MBD building edge generation; see `docs/building-generation.md` |
| BusStop | `BusStopOriginHandler` | `BusStopZone` trigger |
| MissionModel | `MissionModelOriginHandler` | Model + mission metadata |
| AnimatedModel | `AnimatedModelOriginHandler` | PMG skin binding + CPU linear blend skinning + `.pma` bone tracks |
| City / QuestPoint / NoWeather | marker handlers | `WorldRegistry` only |
| MissionPoint (`0x05`) | `MissionPointOriginHandler` | `WorldRegistry.MissionPoints`, no geometry |
| CutPlane | `CutPlaneOriginHandler` | Optional debug visuals; runtime region-cutter consumers remain unimplemented |
| Mover | `MoverOriginHandler` | Model + `.pma` animation + node-path movement, multi-chunk ownership and reference counting |

### Models

`Model` / `MissionModel` / `AnimatedModel` origins resolve `modelNum` through
`/def/world/model.def`. The leading `use` column is **not** a spawn switch: the shipped map
places origins that reference entries marked `false`, and the original renders them
(checked at origin 2438 → model 26 `/model/plaza/corner2_parking.pmd`). Only an empty PMD
path (or an out-of-range index) makes an origin unbuildable; `--origin-info <index>|all-models`
reports the mapping.

### Mission models

`MissionModel` (`0x10`) records are route-scoped props: `missionName[]` holds base-38 mission
tokens (e.g. `schoolbus2`) and a record may belong to several missions. `RouteDriveTest` installs
`MissionModelFilter.ForRoute(route)` on `WorldChunkManager.RouteMissionModels` before the first
streaming pass, so only records whose mission list names the active route spawn; the rule also
applies to chunks re-streamed later. The map editor, `MapDriveTest` (free roam) and the debug
scenes leave the filter unset and keep spawning every mission model. `--origin-info
mission-models` dumps the records with their decoded mission lists.

## Buildings

Building origins use `building.def` plus PMD/PMG group names. Continuous
`start/center/end` models are bent along the edge curve. Legacy/composite
`baseN/topN/accN` models, such as New York facade blocks, are placed as rigid
pieces and only moved/rotated/scaled as a whole. `flag bit0` is `No Acc`, not a
mirror flag. More field notes and pitfalls are in `docs/building-generation.md`.

## Prefabs

Prefabs are **PMD meshes** from `prefab.def`, positioned using Unity-compatible logic in `PrefabSpawner` (PDD node offset, not procedural PDD mesh).

When `WorldChunkManager.ShowDebugMarkers` is enabled, `PrefabLaneDebugBuilder` draws PDD lane curves (green strips) and connection nodes (colored markers + direction stubs) on top of the prefab mesh for junction debugging.

## Materials

`MatMaterialFactory` uses `GraphicsSettings.Profile`:

- **Modern** (default): effect-family shaders in `shaders/materials/` (15 `MaterialFamily` values = 14 effective families + `Unknown`, `src/core/fs/MaterialSpec.cs`; 20 `.gdshader` files); `world_pbr.gdshader` has no active references
- **Classic**: heuristic `StandardMaterial3D` branch, selected with `BUSDRIVER_GRAPHICS_PROFILE=classic`; no Options UI yet

## SDFGI and moving objects (2026-11-15)

The maps use Godot's SDFGI. SDFGI supports dynamic lights but **not dynamic occluders**: a moving
object left on the default `GIMode.Static` is rasterised into the cascade SDF, and after it moves the
old silhouette stays behind as a ghost occluder. The ambient light around the vehicle then gets
blotchy/dark — the reported symptom was "fine right after loading, dark patches appear after driving a
short distance".

- `DynamicGi.MarkDisabled(root)` (`src/loaders/DynamicGi.cs`) sets every `MeshInstance3D` below a root
  to `GIMode.Disabled` — it still receives indirect light/reflections but no longer enters the SDF.
  Applied to the player/bus loader (`VehicleLoader`), ETS2 coaches (`Ets2BusVehicleLoader`), AI traffic
  (`TrafficRenderPool.SetTier`) and movers (`MoverOriginHandler`). World geometry/prefabs/buildings stay
  `Static`.
- SDFGI's occlusion pass is off by default (`SdfgiUseOcclusion = false`) in
  `OutdoorSceneLighting.CreateWorldEnvironment`: the Godot docs warn it "may introduce dark blotches …
  undesired in mostly outdoor scenes"; SSAO still provides contact AO. `BUSDRIVER_SDFGI_OCCLUSION=1`
  restores it for A/B, `BUSDRIVER_NO_SDFGI=1` disables SDFGI entirely.
- Repro/triage knobs for the depot spot are listed in [material-shader-contract.md §4.8](material-shader-contract.md#48-环境立方图3-段式柱面环境的识别与重建2026-11-14)
  plus `BUSDRIVER_MAP_AUTODRIVE=1` / `BUSDRIVER_MAP_VEHICLE_GI_DISABLED=1` in `MapDriveTest`.

## Dev scenes

| Scene | Purpose |
|-------|---------|
| `scenes/dev/WorldLoadTest.tscn` | Free camera + chunk HUD |
| `scenes/dev/MapDriveTest.tscn` | Range-streamed bus1 + drivable SII bus (`VehicleLoader`) on road collision (`BUSDRIVER_MAP_LOAD_ALL=1` for the whole map) |
| `scenes/dev/VehicleLoadTest.tscn` | Flat test pad + SII vehicle |
| `scenes/dev/FsSmokeTest.tscn` | VFS + MBD load smoke (buildings off by default) |
| ~~`scenes/MapTest.tscn`~~ | 已删除（2026-11-10 M0：旧 `ui.tscn` 原型清理时连带移除，仓库内无其它引用） |

## Headless smoke

```powershell
dotnet run --project tools/BusDriver.Smoke
```

Prints MBD origin type distribution, `prefab.def` entry count, `road.def` look verification (`city 2_no_lines`, `city 9_s4.5`, `hw 9_s4.5`) and the sign regressions (`SignTests`: 890 map signs / 237 roads, placement/overlay/road-side rows, 96 B record round-trip). `--sign-tests` runs them alone; `--sign-probe <mode>` dumps sign data.

## Original-generation parity (Phase 1.5, 2026-11-11)

The validators and smoke checks in this note only prove that the current data
interpretation is self-consistent; they are not evidence that road, railing,
terrain or building generation matches the original game. Original parity is
now a separate workstream, documented in
[original-map-parity-plan.md](original-map-parity-plan.md):

1. Export a **minimal map** from the original editor (one element type per map),
   saving the `.mbd` including its 40-byte tail (Run Map start / editor camera
   are reproducible).
2. Capture original reference views: editor top camera and Run Map start
   perspective, plus optional Ninja Ripper OBJ for vertex-level checks.
3. Load the same map in Godot (`ParityCaseTest.tscn`, built 2026-11-29: physical `.mbd` via
   `BUSDRIVER_PARITY_MAP`, per-origin handler spawn without chunk streaming, world-space per-mesh
   vertex dump via `BUSDRIVER_PARITY_DUMP`), and compare it with an original d3d9 capture using the
   local comparator (`recon/parity/compare_capture.py`); the noise table can be pinned with
   `BUSDRIVER_TERRAIN_NOISE_TABLE`.
4. Classify differences (topology/count → position/shape → orientation/selection
   → presentation), recover the original rule with REA/data A/B when a case
   fails, then rerun the case and add a synthetic regression test.

Case matrix R1–R9 (roads/railings), T1–T5 (terrain), B1–B7 (buildings), C1
(combined). Original `.mbd`/screenshots/OBJ stay in `recon/parity/` (not
committed); the repo holds manifests, tooling and synthetic fixtures. Passing
all required metrics is a prerequisite for checking the corresponding
`parity-checklist.md` M1 rows.

## Known limits (Phase 1)

- **Buildings off by default in smoke**: no geometry when `building.def` is missing (avoids bad `model.def` indices)
- Building: one Bezier segment `index0→index1` per chain; `BuildingSpawner` has no per-segment instance cap (the old "max 16 instances" note is obsolete); see `building-generation.md`
- AnimatedModel / Mover animation playback is implemented; mover audio is not connected
- Prefab road surface/collision uses the authored PMD; an optional 7 m PDD debug strip exists (`BUSDRIVER_PDD_ROADS=1`, off by default), while full lane/profile geometry and AI/navigation topology remain incomplete
- Prefab–road junctions may have small visual gaps; shared terrain profile checks do not replace vehicle collision traversal tests
- Signs: `fall` objects are dynamic rigid bodies that spawn asleep (collision wakes them); `short` culling and the `random_signs` street-furniture pool are implemented; lamp ground decals are approximate. See `sign-generation.md` §9
- No mesh LOD or static merging
- Lighting: sky modes and day/night presets exist; `RouteDriveTestScene` applies the mission's `sun_idx`/`sky_idx` (first entry) at load time (`RouteDriveTestScene.cs:517`), but per-stop sun/sky switching and runtime re-lighting of already-spawned lamps/decals are not implemented
- `JunctionTerrainAligner` / `RoadTerrainBoundaryCache` are **deprecated with no callers** (verified 2026-11-26): prefab endpoint profile blending was removed from `PrefabTerrainMeshBuilder` as a self-invented rule (see `terrain-exe-recon.md`), so the two classes are kept only for reference and must not be cited as M1-21 evidence
- The 2026-10-21 headless MapStreamTest passed load/unload assertions (9→12 chunks, original spawn chunk unloaded, exit 0), but reported PagedAllocator / RID / ObjectDB resource use at exit; lifecycle validation remains open
- Original-generation parity is unproven: road/railing/terrain/building rules are inferred from data and disassembly, and no exported original case has been compared yet (Phase 1.5 started 2026-11-11, see plan)
