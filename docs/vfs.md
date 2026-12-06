# Virtual File System (VFS)

**Status: Phase 0 complete.** Godot-free virtual file system under `src/core/vfs/`. All game data reads go through `GamePaths.Vfs`.

## Mount order

`GameDataMount.Resolve()` builds a `CompositeFs` with these layers (highest priority first):

1. **Mods** — every enabled entry of a `mods/` folder: loose directories plus `.scs`/`.zip` archives
   (ZIP, HashFS v1 and HashFS v2 containers). Deterministic order — sorted alphabetically by name, later
   names win over earlier ones. See [Mods](#mods).
2. **Base** — resolved from the first *location* that contains data. A location contributes up to three
   layers: its `base/` directory (highest), the sibling `def.scs` definition archive when present
   (Scania TDS and other SCS titles), and its `base.scs` archive (lowest), so an extracted or patched
   tree wins while the archives fill in everything the tree is missing.
   The location comes from:
   - CLI / `GameBootstrap.BasePathOverride`, if set;
   - otherwise `BUS_DRIVER_BASE`, if set;
   - otherwise the first of `{executable}/`, `{executable}/../`, `{executable}/../../`, `{cwd}/` that
     has a `base/` directory and/or `base.scs` file.

   Override/environment paths are interpreted as: a `.scs` file → that archive only; an install root
   that contains `base/` or `base.scs` → both from that root; an extracted base directory → the
   directory plus its sibling `<dir>.scs` when present. Unreadable archives are skipped and reported
   through `MountResult.Warnings` instead of failing the mount.

   The legacy Bus Driver (2007) install ships an **incomplete** `base/` next to its ZIP-based
   `base.scs`; both are mounted, so files missing from the extracted tree (4,309 of 10,897 in the
   shipped copy) still resolve from the archive.

   **Euro Truck Simulator 2 (1.50+) installs** are detected before that resolution: a directory that
   ships `base.scs` and `def.scs` is mounted as a whole install instead of a single base location.
   Its layers, highest priority first, are every enabled `dlc_*.scs` (sorted by the
   `relative_priority` in `<stem>.manifest.sii`, so the coaches DLC at 107 wins), then
   `def.scs`, `base_vehicle.scs`, `base_share.scs`, `base_map.scs`, `base.scs`, `effect.scs`,
   `locale.scs`, `core.scs`, `version.scs`, `base_cfg.scs`. Mods stay above all of them and `config/`
   stays below. `BUS_DRIVER_ETS2_DLC` narrows the DLC set (`all` by default; `none`; or a
   comma/semicolon list of stems such as `bus`). See [scs-hashfs-v2.md](scs-hashfs-v2.md#mounting).

   **Additive ETS2 mounting** (`BUS_DRIVER_ETS2_EXTRA=<install>`, or `BUS_DRIVER_ETS2_MODE=extra` to
   reinterpret `BUS_DRIVER_ETS2`) keeps the Bus Driver base layers and appends the whole ETS2 stack
   *below* them:

   ```
   mods/                                  (highest)
   base/  →  base.scs  (+ def.scs)        Bus Driver map, prefab.def, vehicles
   ETS2 dlc_*.scs (relative_priority)     coach definitions/models, automat, materials
   ETS2 def.scs → base_vehicle → base_share → base_map → base → effect → locale → core → version → base_cfg
   config/                                (lowest)
   ```

   That is how a coach DLC vehicle is loaded into a Bus Driver map: `prefab.def` and `bus1.mbd` still
   come from the Bus Driver data while `def/vehicle/bus_desktop/*.sii` and `vehicle/bus/...` resolve
   from ETS2. If both `BUS_DRIVER_ETS2` and `BUS_DRIVER_ETS2_EXTRA` are set, replace mode wins and a
   warning explains how to switch (`BUS_DRIVER_ETS2_MODE=extra`). `MountResult.Ets2Additive` /
   `MountResult.Ets2InstallRoot` report the resulting mode.

   **Running a scene from the editor (F6) or an exported build.** The Godot editor process does not
   inherit the shell environment, so the variables above never reach an F6 run and every ETS2 scene
   would skip itself. `GameBootstrap` therefore falls back to `ets2.local.cfg` (git-ignored,
   machine-specific): `extra = <install>` (additive, implies `mode=extra`), `install = <install>`,
   `mode = replace|extra`, `dlc = all|none|bus,...`, `base = <path>`. The file is looked up in the
   project root (`res://`), the executable directory, the current working directory, and the Godot
   user-data directory — so an exported build is configured by dropping it next to `Bus Driver.exe`.
   Precedence is process environment variable &gt; `GameBootstrap` inspector export &gt;
   `ets2.local.cfg`, so the file can never override an explicit run. A successful read logs
   `[bootstrap] ETS2 mount from <path>: install=- extra=… mode=extra dlc=bus`.
   The DLC archives stay in the ETS2 installation — nothing needs to be copied into `mods/`.

If nothing is found, a fallback empty `DirectoryFs` under `{executable}/base` is used and `ValidateBase()` fails with a clear message.
ETS2 installs intentionally report `Missing prefab.def` from `ValidateBase()` — ETS2 uses `prefab2`
data, not Bus Driver's `prefab.def`.

## Mods

Any number of mods may be dropped into a `mods/` folder; each becomes a high-priority layer above the
base data. Discovery roots are `{executable}/mods/`, `{executable}/../mods/` and `{cwd}/mods/` (all
matches are combined); `BUS_DRIVER_MODS=<dir>` or `GamePaths.MountGameData(base, modsDir)` replaces
discovery with one directory. `GameDataMount.EnumerateMods()` exposes the scan result
(`ModLocation.Path` / `ModLocation.Kind`) and `MountResult.Mods` / `MountResult.Warnings` report what
was actually mounted.

Accepted entries:

| Entry | Handling |
|-------|----------|
| Folder with a data root (`def/`, `model/`, …) | Mounted as-is |
| Folder packaged like an install (only `base/…`) | The nested `base/` becomes the mount root |
| Folder with a single wrapper folder (`myinstall/def/…`) | The wrapper folder becomes the mount root |
| `.scs` / `.zip` archive already aligned (`def/…` at top) | Mounted as-is |
| `.scs` / `.zip` archive with a wrapper folder (`mymod/def/…`) | The wrapper is stripped when its only top-level folder contains a known data root |
| Name starting with `.`, or ending in `.disabled` / `.off` | Ignored (mod can be switched off by renaming) |
| `.rar`, `.7z`, `.tar`, … | Not mounted; reported in `MountResult.Warnings` |

Load order is deterministic: entries are compared by name (ordinal, case-insensitive) and the
alphabetically-later entry wins, matching the historical "last mod loaded wins" convention while
staying reproducible. Container support covers what the era SCS titles accepted for mods: HashFS v1
`.scs` (18 Wheels of Steel, Euro Truck Simulator 1 and later, unpacked by `HashFsV1Archive` including
subtree archives without a root listing) and legacy ZIP `.scs`/`.zip`.

## API

```csharp
GamePaths.MountGameData(optionalOverridePath);
GamePaths.Vfs.Exists("def/world/prefab.def");
using var stream = GamePaths.Vfs.OpenRead("map/bus1.mbd");
foreach (var path in GamePaths.Vfs.EnumerateFiles("def/camera", "*.sii")) { ... }
```

Parsers in `src/core/fs/` use the internal `FsIO` helper, which delegates to `GamePaths.Vfs`.

## `.scs` support

`ScsArchiveFs` sniffs the container magic and dispatches; see [scs-hashfs.md](scs-hashfs.md) for the
format, verification evidence and CLI tools.

| Format | Support |
|--------|---------|
| ZIP-based `.scs` (`PK`) | Yes (`ScsZipArchiveFs` via `System.IO.Compression`): Bus Driver (2007) legacy `base.scs` and pre-HashFS mods. Verified on the shipped archive (11,446 entries → 10,897 files, 549 dirs; store + deflate, CRC-valid) |
| HashFS v1 (`SCS#` v1 + `CITY`) | Yes (`HashFsV1Archive`): Scania Truck Driving Simulator / pre-1.50 ETS2. Verified byte-exactly against `scs_extractor` (19,166 base files) |
| HashFS v2 (`SCS#` v2, ETS2 ≥ 1.50) | Yes (`HashFsV2Archive`): all 114 ETS2 archives (650,369 entries) mount, names resolve for 650,362 of them. Payloads support stored, zlib and GDeflate compression, and texture objects (`.tobj`) decode to DDS via `TobjTexture` — see [scs-hashfs-v2.md](scs-hashfs-v2.md) |

## Overrides

| Mechanism | Use |
|-----------|-----|
| Copy `base/` next to executable | Default zero-config workflow (M0) |
| `BUS_DRIVER_BASE=E:\path\to\base` | Point at extracted data, a `.scs` file, or a whole ETS2 install |
| `BUS_DRIVER_ETS2=<install>` | Mount a Euro Truck Simulator 2 install (all `base_*.scs`, `def.scs`, enabled DLC) — replaces the Bus Driver base layers |
| `BUS_DRIVER_ETS2_DLC=bus` | Narrow which `dlc_*.scs` archives mount (`all` by default, `none`, or a stem list) |
| `BUS_DRIVER_ETS2_EXTRA=<install>` | Mount the ETS2 stack **below** the Bus Driver base layers (drivable-coach mod) |
| `BUS_DRIVER_ETS2_MODE=replace\|extra` | How `BUS_DRIVER_ETS2` is interpreted (`replace` default) |
| `GameBootstrap.BasePathOverride` | Godot inspector override |
| `GameBootstrap.Ets2InstallOverride` / `Ets2DlcOverride` / `Ets2ExtraOverride` / `Ets2ModeOverride` | Godot inspector equivalents of the ETS2 variables above |
| `ets2.local.cfg` (project root, git-ignored) | Editor `F6` fallback: `extra`/`install`/`mode`/`dlc`/`base` for runs that inherit no shell environment |
| `mods/` folder | Mod overlays: folders, `.scs` (ZIP / HashFS v1 / v2), `.zip` |
| `BUS_DRIVER_MODS=E:\path\to\mods` | Replace mod discovery roots |

## Smoke tests

**Headless (no Godot):**

```powershell
cd D:\Code\Godot\bus-driver
dotnet run --project tools/BusDriver.Smoke
# or with explicit base:
dotnet run --project tools/BusDriver.Smoke -- "E:\path\to\base"

# mod / mount diagnostics
dotnet run --project tools/BusDriver.Smoke -- --mods-tests
dotnet run --project tools/BusDriver.Smoke -- --mods-info [modsDir]
dotnet run --project tools/BusDriver.Smoke -- --base-info [installRoot]
dotnet run --project tools/BusDriver.Smoke -- --vfs-mount-tests

# HashFS v2 / ETS2 archives
dotnet run --project tools/BusDriver.Smoke -- --scs-info "<ETS2>/dlc_bus.scs"
dotnet run --project tools/BusDriver.Smoke -- --scs-v2-tests
dotnet run --project tools/BusDriver.Smoke -- --ets2-extra-tests
dotnet run --project tools/BusDriver.Smoke -- --ets2-def-tests
dotnet run --project tools/BusDriver.Smoke -- --ets2-model-tests
dotnet run --project tools/BusDriver.Smoke -- --gdeflate-tests
```

The ETS2 suites run against the retail install (env `BUS_DRIVER_ETS2`, else
`D:\Users\SteamLibrary\steamapps\common\Euro Truck Simulator 2`); they print `SKIP` and exit 0
when it is absent. `--scs-tests`/`--vfs-mount-tests`/`--mods-tests` expect a Bus Driver base and
an ETS2-less environment: with `BUS_DRIVER_ETS2` exported, `GameDataMount` legitimately resolves the
ETS2 install instead, so unset it (`env -u BUS_DRIVER_ETS2`) for those three.

**Godot:** run `scenes/dev/FsSmokeTest.tscn`. `GameBootstrap` autoload mounts VFS on startup.

Expected output includes `FsSmokeRunner OK` or Godot prints `DefReader OK` / MBD load success / `RoadDef` look verification.

## Write path

VFS 仍为只读。`MbdFile` 的字节出口是 `ToBytes()`（含 40 B 编辑器尾块）；`SaveToFile(path)` 只作为宿主路径的裸字节写（开发/工具用）。编辑器保存走 `src/core/editor/MapFileWriter.cs`：内存往返校验 → `<target>.tmp` → 读回逐字节比对 → `.bak` 备份 → 原子 `Move`，默认写入用户目录（`BUSDRIVER_EDITOR_HOME` 可覆盖），不会静默覆盖 `base/`。见 `docs/map-editor-impl.md`。
