# MBD Building Generation Notes

This document records the current behavior for Bus Driver
`Building` origins and, since 2026-12-04, the original game's generation
algorithm recovered from the shipped executable. It is intended as a handoff
note for future agents working on `src/world/BuildingSpawner.cs`,
`src/core/fs/MbdFile.cs`, `src/core/fs/BuildingDefLoader.cs`, and
`src/core/fs/BuildingMeshTemplateLoader.cs`.

Sections 1-2 describe the implementation we ship. Section 3 describes the
original algorithm and the evidence it was recovered from. Section 4 lists the
differences between the two.

## Data Sources

- MBD origin type `0x01` is parsed as `MbdFile.Building`.
- `building.def` maps each MBD `modelNum` byte to a PMD path, a default material
  look, and two optional length attributes. `modelN` has the form
  `"pmd | look | placementLength | colliderLength"`; the length attributes are
  only used by a handful of models (the city tree rows use `22 | 10`).
- PMD/PMG group names determine which building generation mode applies.
- The original editor "Buildings Edge Properties" dialog confirms several MBD
  fields:
  - `firstBuilding` -> `First Building`
  - `fbLook` -> `First Building` look
  - `seed` -> `Rnd seed`
  - `distance` -> `Distance type`
  - `flag bit0` -> `No Acc`

## MBD Building Fields

| Field | Original meaning | Current use |
|---|---|---|
| `flag bit0` | `No Acc` | **Verified 2026-12-01**: suppresses the accessory group at runtime (B3_flagonly: 5211→3805 vertices, everything else 0.0000 m). The original editor additionally rewrote `models/adds` when toggled (B3_noacc); our editor relies on the runtime flag and only the scheme generator writes 2-layer arrays |
| `distance` | Editor "Distance type" | Only gates non-adjacent chain merging in our reconstruction (see Chain Resolution); no effect on piece spacing/geometry |
| `buildingNum` | `building.def` **scheme index** (not a free-form category id) | Chain grouping |
| `index0`, `index1` | Front edge spline segment | Main curve path; `length` is this edge's chord |
| `index2`, `index3` | Back/side edge points | Used to derive lateral side and mirroring (current only) |
| `length` | Edge length | Recomputed as the **arc length of the edge Bezier** (≈300 steps) when nodes are linked; feeds the curve tangent and ratio |
| `firstBuilding` | Optional first-piece model override (composite mode only) | Used for the first composite piece when present |
| `fbLook` | Material look for `firstBuilding` | Used with the first-piece override |
| `seed` | **MT19937 seed** for scheme-driven piece generation | The editor rebuilds `models[]`/`adds[]` from it when the scheme or seed changes (see 3.8); the spawner still renders the stored arrays |
| `float1` | **Stretch ratio = edge length / Σ piece natural lengths** | Not needed by the spawner (it derives the ratio from the span); rewritten when the editor rebuilds the piece list and otherwise round-tripped byte-exactly |
| `models[]` | Per-piece 4-byte record `{modelNum, baseLook, topLook, accLook}` | Main model sequence; regenerated from scheme + seed by the editor rebuild |
| `ModelData.modelNum` | `building.def` model index | Resolves PMD path |
| `ModelData.baseLook` | Material look for the base part of this piece | Fallback when the record has no `adds[]` (unverified); with `adds[]` present the piece uses `adds[i].baseModel` for the group |
| `ModelData.topLook` | Material look for the top part | Same fallback rule |
| `ModelData.accLook` | Material look for the accessory part | Same fallback rule (still suppressed by `flag bit0`) |
| `adds[]` | Per-piece variant record `{baseModel, topModel, accModel}` | **Verified 2026-12-01**: parallel to `models[]`; piece `i` uses `base{baseModel}`, `top{topModel}`, `acc{accModel-1}` (0 = none) |

Observed in `bus1.mbd`:

- Building `flag` only uses bit0.
- `flag bit0` correlates with editor `No Acc`; do not use it for left/right
  flipping.
- `index0 -> index1` closely matches `length`.
- `index2 -> index3` is a parallel/back edge, and `index0 -> index2` gives
  lateral depth/side.

## Chain Resolution

`BuildingSpawner.ResolveBuildingChain()` merges consecutive building origins
into one generated node. The current chain rule is:

- origins are connected by MBD node indices, not by MBD origin order,
- previous `index1 == next.index0`,
- `buildingNum` matches,
- the first `models[0].modelNum` matches,
- `flag bit0` matches,
- directly adjacent origin indices may chain when the checks above pass,
- non-adjacent origin indices may chain only when `distance` is non-zero and
  matches on both building origins.

Only the chain head spawns geometry. Later origins in the same chain return
`null` to avoid duplicate seams.

Do not assume that connected building origins are adjacent in the origin array.
For example, in `bus1.mbd` the terrace wall around origin `4537` uses
`/model/building/terrace2.pmd` and chains geometrically as
`4538 -> 4537 -> 4540`. These origins are separated by unrelated origin types in
the MBD list, but the original game treats them as one continuous wall. If this
chain is split by origin order, every piece gets its own `start/end` caps and the
wall appears broken into multiple chunks.

The non-adjacent rule must stay narrow. For example, the miami rail near origin
`2589` uses `/model/building/misc/miami_rail.pmd` with `distance=0`.
Geometrically, origin `2591` ends at `2589`'s start node, but merging it as
`2591 -> 2589 -> 2590` removes the start piece that the original asset expects
at that joint, leaving a visible break. It should remain `2589 -> 2590`, with
`2591` generated separately.

Original rule (see section 3.4): a building continues a chain only when the
shared MBD node links it to another `Building` with the same `buildingNum`.
`models[0]`, `flag bit0` and `distance` are not part of the original test. Our
`CanChainBuildings()` now follows that rule (2026-12-04); the old first-model /
No Acc / distance conditions were removed.

## Generation Modes

### Segmented Continuous Buildings

PMD groups:

- `start`, `center`, `end`
- optional `startcol`, `centercol`, `endcol`

Examples: walls, fences, rail-like buildings, and some hotel blocks.

Current implementation uses the original curved placement path:

- `AppendBuildingSegment()` samples the building curve per vertex based on the
  vertex local Z progress.
- This intentionally bends the mesh along the MBD curve.
- Do not change this path when fixing independent building blocks.

### Center-Only Continuous Buildings

PMD group:

- `center`
- optional `centercol`

These are tiled with `TileCenterSegment()` and also use curved placement. There
is no shipped `bus1` instance.

### Legacy/Composite Independent Buildings

PMG groups:

- `base0`, `base1`, `base2`, `base3`
- `top0`, `top1`, `top2`, `top3`
- `acc0`, `acc1`, `acc2`, `acc3`
- collider group usually named `coll`

Examples: `newyork1.pmd`, `newyork2.pmd`, `newyork3.pmd`,
`newyork1_high.pmd`, and similar city facade/building models. City tree rows
(`/model/vegetation/city/sycamore*`, models 49/53/54/62/300) also use this mode:
they have `base0..3` + `coll` groups and `building.def` overrides their placement
length to 22 m, which is why a tree row is one 22 m base piece per tree.

Important behavior (updated 2026-11-30 from the B3 original capture; the earlier
"select `models[i].baseLook/topLook/accLook` and tile every 18 m" rule was wrong):

- Do not merge every non-collider group. That stacks all `base/top/acc` variants
  on top of each other.
- The building edge is split into **one rigid piece per `models[]` slot**.
  `adds[]` is parallel to `models[]` (`adds.Length == models.Length` in
  all 616 `bus1` buildings that have adds, and in B3), and piece `i` takes its
  group selection from `adds[i]`:
  - `base{adds[i].baseModel}` (0-based),
  - `top{adds[i].topModel}` (0-based),
  - `acc{adds[i].accModel - 1}` unless `No Acc`, **1-based; 0 means no accessory**.
- Buildings whose record has no `adds[]` fall back to the model slot's own
  `models[i].baseLook/topLook/accLook` (2026-11-30: unverified; 2689 `bus1`
  buildings have `adds=0`, and all of them are segmented models where the looks
  are 0).
- A piece is ONE rigid instance of the selected group set:
  - the length axis is scaled so the group set's natural Z span fills the piece
    (no tiling, no 18 m clamp, no tail gap),
  - depth (local X) and height (local Y) are 1:1, never scaled,
  - all groups of a piece share ONE frame: the Z bounds come from the union of
    the selected groups, so an accessory keeps its position inside the block.
- Do not bend these models per vertex along the curve. Per-vertex sampling
  twists tall buildings and produces incorrect top/bottom deformation compared
  with the original game. The original does interpolate between consecutive
  piece frames (section 3.3), which is a much smaller effect than per-vertex
  curve sampling; the B3 residual (≤0.055 m on accessory seam vertices) is
  probably that interpolation.

Evidence (B3, `newyork2.pmd`, 4 buildings 20/40/60/80 m, capture 2026-11-30):
per-piece selection from `adds[]` reproduced the capture at 0.000 m for
`base0/base2/top0/top2/top3/acc0/acc3`; the only residual is 24 accessory seam
vertices at the piece boundaries, ≤ 0.055 m (the original's accessory end
vertices sit ~±0.05 m from the exact edge split). `base0` of the 60 m building
could not be checked because its capture draw was lost to the proxy's
missing-vertex-buffer bug.

Current implementation:

- `BuildingMeshTemplateLoader.TryLoadComposite()` extracts selected
  `base/top/acc` groups and normalises them against the whole model's Z frame
  (or the `building.def` placement length), so a variant keeps its authored
  position along the edge.
- `BuildingSpawner.AppendRigidBuildingSegment()` samples the curve once at the
  piece start and applies one transform to the whole mesh.
- Piece spans are **`ratio × naturalLen_i`** with one global ratio (updated
  2026-12-04); equal shares are gone. Mixed-model rows keep the original piece
  boundaries, e.g. `bus1` origin 309 is `31.86 / 51.39 / 31.86` rather than
  `38.37 / 38.37 / 38.37`.
- Continuous `start/center/end` models use `AppendBuildingSegment()` and follow
  the stored piece count, the start/center/end span fit rule and one global
  ratio (updated 2026-12-04), so tiling/absorb/stretch-tail heuristics are gone.
- Curve placement uses the Bezier parameter (`length/3` tangents from the 3D node
  directions), not an arc-length reparameterisation.

## Orientation And Mirroring

Do not derive mirroring from `flag bit0`; that bit is `No Acc`.

Current orientation rule:

1. Use `index0 -> index1` as forward.
2. Compute curve right from forward.
3. Compare `index0 -> index2` against curve right.
4. Flip X only when `index2` lies on the negative side.

This keeps `No Acc` from accidentally flipping buildings.

## Tail Piece Handling

Neither implementation leaves a tail gap: the run is always stretched or
compressed by `ratio = edge length / Σ natural length`. The original may drop
the last candidate piece when it would overshoot by more than 65 % of its own
length; the stored piece array already reflects that decision.

## bus1 layout census (2026-12-01)

`recon/mapprobe` can classify every `Building` origin by its PMD layout
(`buildingmodes:<map>`). For `bus1.mbd`:

| Mode | Buildings | Total edge length | Dominant models |
|---|---|---|---|
| segmented (`start`/`center`/`end` + colliders) | 2689 | 154,000 m | `terrace2` (model 4), `wall2` look 3 (45), `fence1` (9), `wall2` (8) |
| composite (`base*`/`top*`/`acc*`) | 338 | 27,900 m | `newyork*` (models 0/6/2) — covered by B3 |
| tree rows (building record whose model is a vegetation PMD) | 278 | 16,200 m | `sycamore2_b_*` (62/53/54/26) |
| center-only | 0 | 0 | — (B2 has no shipped instance) |

Three consequences:

- **B1 (segmented) is the largest unverified building path** (81 % of the total
  building edge length) and the next case to export.
- The 278 tree-row buildings are composite models (`base0..3` + `coll`) whose
  placement length is overridden to 22 m by `building.def`. They are not a
  special generation path; they render as one 22 m piece per tree once the def
  length override is honored.
- `adds[]` is present exactly on the 616 non-segmented buildings; segmented
  buildings always have `adds=0` and zero look bytes in `models[]`.

## Known Open Items

- `adds[]` is implemented as the per-piece `base/top/acc` selector (see above).
  The 1-based accessory index and the `0 = none` meaning are confirmed by the
  original group table (section 3.3) and B3.
- `seed` drives the original deterministic piece generation (MT19937); the generator is implemented
  (3.8) and the editor rebuilds the arrays when scheme/seed change. The spawner still renders the
  stored arrays. Note that the shipped `bus1` arrays were baked before the current `seed` fields were
  written, so they are not reproducible from the stored seed (B3 is).
- `float1` is the stretch ratio, not a scale/height factor. `bus1` checks:
  origin 309 (`newyork3+newyork2+newyork3` = 31+50+31 = 112 m, length 115.12,
  ratio 1.0278), origin 545 (`terrace2` 26.4 + 5×20 = 126.4 m, length 134.93,
  ratio 1.0675), origin 417 (tree, 18.84/22 = 0.8564).
- `building.def` placement length is used for tree-row spacing and for any model
  whose natural Z span differs from its intended row length. The fourth
  (`colliderLength`) attribute is used as the collider's frame length, so a short
  collider is not stretched across the whole piece; models without it keep the
  visual model frame.
- Accessory seam vertices at piece boundaries are up to 0.055 m off in B3. The
  spawner now blends composite vertices between the two piece frames, but on a
  straight edge that is identical to the previous rigid placement, so the
  residual is unchanged (non-straight cases cannot be checked without a capture).
- Our chain rule follows the original rule since 2026-12-04; see Chain
  Resolution.

## Verification

Use these checks after changing building generation:

```powershell
dotnet build
dotnet run --project tools/BusDriver.Smoke
dotnet run --project tools/BusDriver.Smoke -- --building-scheme-tests
```

`--building-scheme-tests` runs the scheme generator checks (58 checks: synthetic rules, the four
editor-authored B3 records, and the `bus1` aggregate). The map-editor self-test also exercises the
dialog rebuild path (`BUSDRIVER_EDITOR_SELFTEST=1`, `scenes/dev/MapEditorTest.tscn`).

Then visually inspect:

- newyork-style independent building rows: no vertical twisting, no stacked
  `base/top/acc` variants, no crushed tail slivers.
- wall/fence/hotel continuous rows: still bend along the path and keep
  start/center/end caps.
- `No Acc` examples: accessories disappear, but orientation does not flip.

Numeric checks that separate the original span model from equal shares:

- origin 309 (`bus1`): piece boundaries must be 31.86 / 83.25 m, not 38.37 /
  76.75 m.
- origin 545 (`bus1`): 1 start + 5 centers, no end cap, all scaled by 1.0675 —
  not start + 4 centers + a stretched tail.
- origin 417 (tree row): one piece of 22 m × 0.8564, not one piece sized to the
  PMD's 8.5 m canopy depth.

## Original-Case Parity (Phase 1.5, 2026-11-11)

The checks above only prove that the generator follows the rules written in this
note; they do not prove those rules match the original game. From 2026-11-11,
original parity for buildings is verified with exported test cases, following
[original-map-parity-plan.md](original-map-parity-plan.md):

| Case | Covers |
|------|--------|
| B1 | Segmented continuous rows (`start`/`center`/`end(+col)` groups), bending, caps, piece spacing |
| B2 | Center-only tiled rows, stretch/tail logic |
| B3 | Legacy composite rigid buildings (`base*`/`top*`/`acc*`/`coll`), per-piece selection, no per-vertex bending | **PASS 2026-11-30, extended 2026-12-01** (3 variants; see below) |
| B4 | Chain-merge boundaries (adjacent/non-adjacent, `distance`, `buildingNum`, first model, `flag bit0`) |
| B5 | Tail remainder (obsolete for composite after 2026-11-30; only segmented/center paths have tails) |
| B6 | Field semantics (`seed`, `float1`, `building.def` placement/collider lengths) and the `adds=0` fallback via original A/B |
| B7 | `No Acc`: **verified 2026-12-01** (bit0 suppresses accessories; the editor also rewrites the record). Remaining: orientation/mirroring cases |

Each case: build a minimal map in the original editor, save the `.mbd`, capture a d3d9 frame
(or screenshots as a sanity check), load the same map in Godot
(`ParityCaseTest.tscn`, built 2026-11-29: `BUSDRIVER_PARITY_MAP` + `BUSDRIVER_PARITY_DUMP`,
per-origin mesh dump), then judge against the plan's tolerances (chain endpoints/footprint
corners ≤ 0.05 m; mode/group/orientation/mirroring must be exact).

### B3 result (2026-11-30, extended 2026-12-01)

Map: 4 adjacent `Building` origins on `newyork2.pmd`, lengths 20/40/60/80 m, seeds 1–4, each
record carrying one `models[]` slot (the 80 m one two slots) plus matching `adds[]`.
Three captures of the same row, all clean (`.dbg` footer `missdraws=0`):

| Variant | Our vertices | Capture map vertices | capture → ours | ours → capture |
|---|---|---|---|---|
| `B3.mbd` (adds with acc, bit0=0) | 5211 | 4879 (332-vertex base draw lost to the old proxy) | 4855/4879 ≤ 0.01 m | all meshes 0.0000 except that base and 24 `acc1` seam vertices (≤ 0.055 m) |
| `B3_flagonly.mbd` (same record, only `flag |= 1`) | 3805 | 3805 | **0.0000** | **0.0000** |
| `B3_noacc.mbd` (editor No Acc rewrote the record) | 3964 | 3966 | **0.0000** | 3965/3966 ≤ 0.01 m (one `(0,84,0)` editor marker vertex) |

- Recovered rule: piece selection comes from `adds[]` (base/top 0-based, accessory 1-based,
  0 = none), one stretched rigid instance per model slot, index0→index1 forward, X flip because
  index2 lies on the negative side.
- `flag bit0` **does** suppress accessories at runtime: with everything else byte-identical,
  `B3_flagonly` loses exactly the 1406 accessory vertices and the remaining 3805 match to
  0.0000 m. The editor's `No Acc` checkbox additionally rewrites `models[]`/`adds[]` (user
  confirmed 2026-12-01), which is why `B3_noacc` is a third, different-but-legitimate
  configuration — our generator reproduces it from its record.
- Remaining residual: 24 `acc1` vertices on the piece seams, ≤ 0.055 m. The deviation grows with
  the accessory's lateral distance (≈ a 1.2° yaw), so the original probably places accessories
  along a slightly different chain direction than the rigid piece frame. Not yet explained.

Before a case passes, treat "implemented according to the original" in this
note as a claim, not evidence; after passing, record the case ID and date here
and in `parity-checklist.md` M1-30.

## 3. Original algorithm (IDA export, 2026-12-04)

Recovered from the full Hex-Rays export in `recon/ida-pseudo` of
`busdriver.exe` (3,193,344 B, SHA-256 `13B44147B27394B2A7D5FEEA202C5352E223BD69BC7256871EA55E3666DEBFCB`).
Addresses below refer to that build. Key offsets were cross-checked with local
capstone disassembly and, where noted, with `bus1.mbd` numbers.

### 3.1 Item layout and persisted fields

The building item is 0xA4 bytes. Fields used by the generator/placement
(offsets inside the item):

| Offset | Field |
|---|---|
| +0x48 | `buildingNum` (scheme index) |
| +0x4C, +0x50 | node0 / node1 pointers (start/end of the edge) |
| +0x5C | edge length (f32) |
| +0x60 | `firstBuilding` (0xFFFFFFFF = none) |
| +0x64 | `fbLook` |
| +0x68 | `seed` (MT19937 seed) |
| +0x6C | piece array object (vtable); +0x70 data, +0x74 count |
| +0x7C | variant array object (vtable); +0x80 data, +0x84 count |
| +0x8C | stretch ratio = edge length / Σ piece natural lengths |

The MBD record reader (`0x4B1290`, item vtable `+0x34`) reads, in order:
`buildingNum` (as raw 4-byte bits), four node indices, four floats
(`length`, `firstBuilding`, `fbLook`, `seed`), then the two u32 arrays; the fifth
float (`ratio`) is read into +0x8C after the node records. So the MBD field we
called `float1` is the persisted ratio, and the u32 arrays are the per-piece
model list and the per-piece variant list. Matching `bus1` data:

| origin | model natural lengths | `length` | formula | stored `float1` |
|---|---|---|---|---|
| 308 | newyork2 ×2 = 100 | 115.44 | 115.44/100 | 1.1544 |
| 309 | 31+50+31 = 112 | 115.12 | 115.12/112 | 1.0278 |
| 417 | def override 22 | 18.84 | 18.84/22 | 0.8564 |
| 545 | 26.4 + 5×20 = 126.4 (no end cap) | 134.93 | 134.93/126.4 | 1.0675 |
| 601 | 26.4 + 8×20 + 26.4 = 212.8 | 195.99 | 195.99/212.8 | 0.9210 |
| 602 | 26.4 + 11×20 + 26.4 = 272.8 | 261.20 | 261.20/272.8 | 0.9575 |

`0x4B1790` (item vtable `+0x54`) stores the two node pointers, recomputes
`length` from the node positions and always regenerates with `0x4B2010`.
`0x4B19C0` regenerates only when the node distance changed by more than 0.01 m.

### 3.2 Piece generation (`0x4B2010`)

When the edge is linked or its length changes, the item rebuilds its piece list and ratio:

1. `buildingNum` selects `schemeN` from `/def/world/building.def`
   (`scheme_count:65`, `model_count:201`). The scheme row is
   `"<name> | <model>-<model>…"`: the second field is a **dash/space separated list of model
   indices**, not a range — `2-6` means models 2 and 6 (the def's model table has empty entries for 3
   and 5, and the shipped scheme-2 buildings only contain models 2 and 6). Model metadata is cached
   per index (`BuildingModelCatalog`).
2. The scheme's **first** model decides the mode: its prepared `building_model_t` byte `+0x25` (set
   when the model resource type is 6) selects continuous (`start`/`center`/`end`) placement; otherwise
   the model is composite. The look/variant layer count is 3 for a normal composite model, 1 when the
   model's byte `+0x24` is set (resource type 5: models without `top*` groups — city vegetation and
   single-variant façades such as `miami1`), and `No Acc` (`flag bit0`) reduces 3 to 2.
3. The RNG is MT19937 (`0x56F480` seed / `0x56F6B0` next, constants `0x1DCFF5` then the item `seed`).
   The constant init is immediately overwritten by the seed init on the same state, so the effective
   stream is `MT19937(seed)`. Every range draw uses the **high 32 bits of `next * range`** (uniform
   over `0..range-1`), not a modulo of the low bits.
4. Every piece's model index is `scheme.models[high32(rand * count)]`. When `firstBuilding != -1` and
   that model is not continuous, piece 0 uses `firstBuilding` instead of drawing.
5. Piece lengths:
   - composite: the model's natural Z span (`building_model_t` `+0x18`, overridable by the third
     `building.def` attribute — the tree rows' 22 m);
   - continuous: the first piece of a run uses the `start` span (`+0x18`); a piece that continues a
     same-scheme run at its first node, or an interior piece, uses the `center` span (`+0x1C`); the
     last piece uses the center span when the remaining edge reaches `max(start, center) +
     accumulated`, otherwise it keeps the start span and ends the run;
   - pieces are accumulated until the sum is at least the edge length. If the last piece overshoots by
     more than **65 %** of its own length it is discarded, leaving a run shorter than the edge (the
     ratio then exceeds 1);
   - `ratio = edge length / Σ kept lengths` is stored at +0x8C.
6. Composite look bytes: for each layer (3/2/1), for each piece, the look is the model's fixed look from
   `building.def` (`+0x26` flag, `+0x08` value) when declared, otherwise `high32(rand * pmdLookCount)`.
   When `firstBuilding` is set, piece 0 uses `fbLook` for **every** layer, even if its model fell back
   to a random draw.
7. Composite variant bytes (`adds[]`): for each layer, for each piece, `rand` with ranges `{4,4,5}`
   (base 0..3, top 0..3, acc 1-based with 0 = none). Draw order matters: model draws first, then all
   looks layer by layer over the pieces, then all variants layer by layer.

Piece lengths are accumulated in float order (`accum += natural`, then `length / accum`), which
reproduces a fresh generation's stored `float1` bit-exactly.

### 3.3 Placement (`0x508E60` → `0x5063A0`)

- Caps: the placement object has `hasStart`/`hasEnd` flags (offset +0x4C/+0x4D).
  They default to 1 and are cleared only in continuous mode when the shared node
  links to another building with the same `buildingNum`
  (`node0`'s back item / `node1`'s next item).
- Curve: cubic Bezier with
  `P0 = node0 position`, `P3 = node1 position`,
  `P1 = P0 + node0.direction × (length/3)`,
  `P2 = P3 − node1.direction × (length/3)`.
  Directions are 3D (sloped edges keep their slope). `length` is itself the
  **arc length of this Bezier** (the game measures it with ~300 samples), which
  is why a stored `length` is slightly larger than the node-to-node chord on a
  curved edge (e.g. terrace origin 4538: chord 56.47 m, length 56.72 m).
- Piece boundaries: `t_i = Σ_{j<i}(ratio × naturalLen_j) / length`, evaluated as
  the **Bezier parameter** (not an arc-length reparameterisation).
- Vertices: each vertex is mapped linearly between the piece's two boundary
  frames (position and orientation) by its local Z parameter. Continuous models
  also effectively follow the curve through that per-vertex parameter; composite
  models use the same two-frame interpolation rather than a pure rigid
  transform (see 3.7 for the B3 result).
- Groups: continuous pieces look up `start` / `center` / `end` (and
  `startcol` / `centercol` / `endcol` for collision) by piece position and cap
  flags. Composite pieces look up group names through a 14-entry table
  `base0..3, top0..3, "", acc0..3` using the variant byte; the variant ranges are
  `{4,4,5}` (accessory 1-based, 0 = none).

### 3.4 Chain rule (original)

The only chain test is the shared MBD node plus `buildingNum` equality (and item
type `Building`). `models[0]`, `flag bit0` and `distance` are not consulted.
`distance` only appears in the editor property page.

### 3.5 Differences vs the current implementation

| # | Aspect | Original | Current (2026-12-04) |
|---|---|---|---|
| 1 | Piece span | `ratio × naturalLen_i` | same (both modes) |
| 2 | `float1` | persisted ratio, used for all spans | spawner derives the ratio from the span; the editor rewrites the persisted ratio on rebuild, otherwise it is round-tripped |
| 3 | Piece count | stored array length; ratio absorbs the remainder | same |
| 4 | Generation source | recomputed from scheme + seed on link/length change | spawner still consumes stored arrays; the editor now regenerates them from scheme + seed on OK (3.8) |
| 5 | `firstBuilding` | composite only, per building item's first piece | composite only; applies to every origin item's first piece |
| 6 | Chain test | shared node + same `buildingNum` | same |
| 7 | Curve | 3D directions, arc-length `length/3`, Bezier parameter | same |
| 8 | Vertex placement | two-frame blend for every mode | continuous: Bezier-parameter lerp per vertex; composite: two-frame blend (updated 2026-12-04) |
| 9 | `building.def` lengths | placement/collider overrides (tree rows 22/10) | placement length drives normalisation and spans; collider length drives the collider frame (updated 2026-12-04) |
| 10 | `No Acc` | layer count 3→2 at generation and at render | generator writes 2 layers; the spawner suppresses accessories at render |

### 3.6 Fix plan and order

Status: all items are implemented, including the MT19937 scheme generator (3.8).

1. Read the persisted ratio and use `ratio × per-piece natural length` for both
   modes (largest visible gain: 338 composite buildings / 27.9 km). **Done.**
2. Segmented: use the stored piece count and per-piece start/center/end spans and
   the global ratio; drop tile/absorb/stretch-tail heuristics. **Done.**
3. Curve: 3D node directions, arc-length `length/3` tangents, Bezier-parameter
   boundaries. **Done.**
4. Chain test: shared node + `buildingNum` only; cap suppression follows it.
   **Done.**
5. Composite two-frame vertex interpolation. **Done** (straight edges reduce to
   the previous rigid placement, so B3 stays at 0.0000).
6. Honor `building.def` placement and collider lengths. **Done.**
7. MT19937 scheme generator for the editor's OK/rebuild path. **Done 2026-12-05**, see 3.8.

### 3.7 Implementation status (2026-12-04)

- `MbdFile.Building.float1` is documented as the stretch ratio (round-tripped).
- `BuildingDefEntry` exposes `PlacementLength` / `ColliderLength`.
- Composite pieces: `span_i = ratio × naturalLen_i`, global `ratio = edge /
  Σ natural`; mixed-model row 309 verified at `31.86 / 51.39 / 31.86`.
- Segmented pieces: stored count, group by position, length by the cap/center
  fit rule, global ratio; verified against the persisted `float1` on origins
  545 (1.0675), 601 (0.9210), 602 (0.9575), 4538 (0.8542), 4537 (1.0610),
  4540 (0.8681), 309 (1.0278).
- Chain test reduced to shared node + same `buildingNum`.
- Curve: cubic Bezier from the two node positions, `P1/P2` offset by
  `edgeLength/3` along the 3D node directions, sampled by Bezier parameter.
  `edgeLength` is measured as the arc length of the edge Bezier (~300 steps), so
  stored lengths like 4538 (56.72 m vs 56.47 m chord) reproduce exactly.
- Composite vertices are blended between the piece's two boundary frames
  (position and orientation); a straight edge gives the same result as the old
  rigid placement, which is why B3 keeps its 0.0000 m match.
- `building.def` placement length is used for composite normalisation and piece
  spans (tree row: 22 m × 0.8564). The collider length is used as the collider
  frame length; models without it keep the visual model frame. The original also
  uses this value as an internal first/last frame offset, which our direct-frame
  formulation does not need (B3 parity is exact without it).
- `BUSDRIVER_BUILDING_DEBUG=1` prints the piece spans;
  `BUSDRIVER_PARITY_ONLY_ORIGINS` spawns a single chain for cheap verification.
- `BuildingDefEntry.HasFixedLook` distinguishes "look attribute declared" from "look 0" (a declared
  look pins the model; without it the generator draws a random look). `BuildingDefLoader` treats the
  scheme model field as a dash-separated index list (`2-6` = models 2 and 6).

### 3.8 Scheme generator implementation (2026-12-05)

`src/core/fs/BuildingSchemeGenerator.cs` implements §3.2 as a pure function:

- `BuildingModelInfo` — per model: continuous flag, `top*` group presence (layer count 3 vs 1), PMD look
  count, fixed look from `building.def`, composite natural span (placement override) and the
  `start`/`center` group spans.
- `BuildingSchemeGenerator.TryGenerate(scheme, seed, edgeLength, firstBuilding, firstLook, noAcc,
  startCap, endCap, resolveModel, out result, out error)` — the MT19937 model/look/variant sequence, the
  65 % overshoot drop and continuous cap spans. Draw order is models → looks (layer-major) → variants
  (layer-major); every range draw is `high32(next * range)`.
- `BuildingModelCatalog` — resolves `BuildingModelInfo` from `building.def` + PMD/PMG, cached per model.
- `BuildingSchemeBuilder` — resolves the scheme and the run caps from the MBD node links
  (`node0.backOrigin` / `node1.thisOrigin`, same scheme + `Building` type), then converts the result to
  `MbdFile.Building.ModelData[]` / `AddData[]`.

Editor wiring (`BuildingPropertyEditor`): **OK regenerates `models[]`, `adds[]` and `float1` when the
scheme or the Rnd seed changed** (the piece list is derived from scheme + seed + stored edge length).
Changing First Building / Look / No Acc / Distance does not regenerate — those fields are consumed by
the spawner directly, so the stored sequence stays untouched. A failed regeneration (unknown scheme,
missing PMD, zero-length edge) keeps the dialog open and leaves the document unchanged.

**Verification (2026-12-05)**

- B3 parity map (authored in the original editor): all four building records reproduce byte-exactly,
  including model looks and base/top/acc variants — embedded as fixed cases in
  `tools/BusDriver.Smoke` (`BuildingSchemeTests`, 58 checks incl. synthetic rule cases).
- `bus1.mbd`: every one of the 3,305 stored building records generates; the 3,300 single-model schemes
  reproduce the stored piece count except 15 records, and every continuous piece list carries no
  looks/adds.
- The shipped `bus1` arrays do **not** follow the stored `seed` field: e.g. origins 304/310/313
  (scheme 3, seed 1235, three pieces) hold identical arrays, but that seed's MT19937 stream yields
  `[0,3,3,0]/[0,1,0,3]/[0,3,2,1]` instead of the stored `[0,1,2,2]/[0,1,2,0]/[0,2,3,0]`. The pieces were
  baked with an earlier seed (the seed fields look like a later sequential stamp), which is why the
  editor only rebuilds on an explicit scheme/seed change and why B3 (a fresh editor authoring) is the
  authoritative generator test.
