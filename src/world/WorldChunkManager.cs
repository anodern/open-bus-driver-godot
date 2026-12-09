using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BusDriver.Core.fs;
using BusDriver.Core.Game;
using Godot;

namespace BusDriver.World;

/// <summary>Spatial chunk loader for MBD map origins.</summary>
public partial class WorldChunkManager : Node {
    [Export] public string MapPath = "/map/bus1.mbd";
    [Export] public NodePath MapRootPath = new("../MapRoot");
    [Export] public NodePath CameraPath = new("../Camera3D");
    [Export] public int ChunkSize = 256;
    [Export] public float LoadRadius = 512f;
    [Export] public float UnloadRadius = 768f;
    [Export] public int OriginsPerFrame = 8;
    [Export] public bool SpawnPrefabs = true;
    [Export] public bool SpawnModels = true;
    [Export] public bool SpawnBuildings = true;
    [Export] public bool SpawnMovers = true;
    [Export] public bool SpawnSigns = true;
    [Export] public bool ShowMoverPaths;
    [Export] public bool ShowDebugMarkers;
    [Export] public bool SpawnAllChunksOnReady;
    [Export] public bool PreloadMetadataOnReady = true;

    /// <summary>
    /// Bus stop IDs used by the active route. The bus-stop handler shows their green "active" shelter
    /// look; every other stop keeps the map's default gray "inactive" look. This is a load-time setting:
    /// assign it before the first streaming pass (<see cref="UpdateStreaming"/>/<see cref="BeginStreaming"/>).
    /// The set is stable for a mission, so no per-frame rescan is needed; re-streamed chunks also apply it.
    /// </summary>
    public IReadOnlySet<uint>? RouteBusStopIds { get; set; }

    /// <summary>
    /// Per-stop crowd models defined by the active route (mission <c>passengers[order]</c> PMD, keyed by
    /// <see cref="MbdFile.BusStop.stopID"/>). Assigned before the first streaming pass like
    /// <see cref="RouteBusStopIds"/>; the bus-stop handler spawns the crowd inside the shelter at load.
    /// </summary>
    public IReadOnlyDictionary<uint, string>? RouteBusStopPassengerModels { get; set; }

    /// <summary>
    /// Bus stop IDs already served by the route. Stops in this set never spawn a crowd again when their
    /// chunk is re-streamed. The scene keeps the same set instance alive and updates it on departure.
    /// </summary>
    public IReadOnlySet<uint>? ServedBusStopIds { get; set; }

    /// <summary>
    /// Mission-model filter of the active route. Null (map editor, free-roam map and debug scenes)
    /// spawns every <see cref="MbdFile.MissionModel"/>; when set before the first streaming pass, only
    /// mission models whose mission list contains the route are generated. Filtering happens at load
    /// time, so re-streamed chunks apply the same rule.
    /// </summary>
    public MissionModelFilter? RouteMissionModels { get; set; }

    /// <summary>
    /// When false the per-frame camera-driven streaming pass is paused; a scene can still preload a
    /// specific area with <see cref="UpdateStreaming"/> (used to load the player's spawn chunk before
    /// spawning the vehicle). Defaults to true.
    /// </summary>
    public bool StreamingEnabled { get; set; } = true;

    MbdFile? _mbd;
    WorldChunkIndex _index = new();
    readonly Dictionary<(int cx, int cz), WorldChunk> _chunks = new();
    readonly HashSet<(int cx, int cz)> _activeChunks = [];

    /// <summary>
    /// Multi-chunk origins (Movers whose route crosses chunk borders) and how many loaded chunks currently
    /// host each. They are parented to the map root — not to a chunk — so the mover stays alive while any
    /// part of its route is loaded and is spawned exactly once.
    /// </summary>
    readonly Dictionary<uint, (Node3D Node, int Refs)> _sharedOrigins = new();

    Node3D? _mapRoot;
    Camera3D? _camera;

    public int LoadedChunkCount { get; private set; }
    public int LoadedOriginCount { get; private set; }
    public int TotalOriginCount => _mbd != null ? (int)_mbd.originCount : 0;

    /// <summary>Loaded map document (null before metadata load); read-only for map/minimap layers.</summary>
    public MbdFile? Map => _mbd;
    /// <summary>Read-only access to the already-parsed MBD so traffic can reuse it instead of re-reading.</summary>
    public MbdFile? LoadedMbd => _mbd;
    /// <summary>Number of chunks described by the map metadata (loaded or not).</summary>
    public int TotalChunkCount => _chunks.Count;

    public override void _Ready() {
        if (PreloadMetadataOnReady && _mbd == null) {
            LoadMapMetadata();
        }

        if (SpawnAllChunksOnReady) {
            if (_mbd == null) {
                LoadMapMetadata();
            }
            _ = LoadAllChunksAsync();
        }
    }

    public async Task LoadAllChunksAsyncPublic() => await LoadAllChunksAsync();

    public void BeginStreaming() {
        if (_mbd == null) {
            LoadMapMetadata();
        }
        UpdateStreaming(GetCameraPosition());
    }

    /// <summary>
    /// Points the streaming pass at another camera (typical use: the scene creates the player camera
    /// after the manager, because the spawn chunk must be loaded before the vehicle is spawned).
    /// </summary>
    public void SetStreamingCamera(Camera3D camera) {
        _camera = camera;
    }

    /// <summary>True when the chunk that contains <paramref name="worldPosition"/> is fully loaded.</summary>
    public bool IsPositionLoaded(Vector3 worldPosition) {
        if (_mbd == null) {
            return false;
        }
        var coord = _index.WorldToChunk(worldPosition);
        return _chunks.TryGetValue(coord, out var chunk) && chunk.IsLoaded;
    }

    /// <summary>True when the map metadata has a chunk for this world position (loaded or not).</summary>
    public bool HasChunkAt(Vector3 worldPosition) {
        if (_mbd == null) {
            return false;
        }
        return _chunks.ContainsKey(_index.WorldToChunk(worldPosition));
    }

    public override void _Process(double delta) {
        if (!StreamingEnabled) {
            return;
        }
        if (_mbd == null || SpawnAllChunksOnReady) {
            return;
        }

        UpdateStreaming(GetCameraPosition());
    }

    public void LoadMapMetadata() {
        if (_mbd != null) {
            return;
        }

        // Defensive: a rebuilt metadata pass must not leak the movers hosted outside the chunk tree.
        foreach (var entry in _sharedOrigins.Values) {
            if (GodotObject.IsInstanceValid(entry.Node)) {
                entry.Node.Free();
            }
        }

        _sharedOrigins.Clear();

        RoadDefLoader.EnsureLoaded();
        TerrainDefLoader.EnsureLoaded();
        RailingDefLoader.EnsureLoaded();
        ModelDefLoader.EnsureLoaded();
        PrefabDefLoader.EnsureLoaded();
        BuildingDefLoader.EnsureLoaded();
        OriginHandlerRegistry.EnsureInitialized();

        MbdModelSpawner.ClearTemplateCache();
        PrefabLibrary.ClearCache();
        BuildingSpawner.ClearCache();
        BusStopSpawner.ClearTemplateCache();
        SignSpawner.ClearTemplateCache();
        WorldRegistry.Clear();

        _mapRoot = ResolveMapRoot();
        _camera = ResolveCamera();
        _mbd = new MbdFile(MapPath);
        _index = new WorldChunkIndex { ChunkSize = ChunkSize };
        _index.Build(_mbd);

        foreach (var pair in _index.Chunks) {
            var chunkNode = new WorldChunk {
                Name = $"chunk_{pair.Key.cx}_{pair.Key.cz}",
                Coord = pair.Key,
            };
            chunkNode.SetOriginIndices(pair.Value);
            _mapRoot.AddChild(chunkNode);
            _chunks[pair.Key] = chunkNode;
        }

        GD.Print($"WorldChunkManager: map={MapPath} origins={_mbd.originCount} chunks={_chunks.Count} " +
                 $"multi-chunk origins={_index.MultiChunkOrigins.Count} (shared, reference-counted)");
    }

    public Vector3 GetCameraPosition() {
        if (_camera != null && IsInstanceValid(_camera)) {
            return _camera.GlobalPosition;
        }

        var viewport = GetViewport();
        var cam = viewport?.GetCamera3D();
        return cam?.GlobalPosition ?? Vector3.Zero;
    }

    public void UpdateStreaming(Vector3 cameraPos) {
        var desired = new HashSet<(int cx, int cz)>();
        int chunkRadius = Mathf.CeilToInt(LoadRadius / ChunkSize) + 1;
        var cameraChunk = _index.WorldToChunk(cameraPos);

        for (int dz = -chunkRadius; dz <= chunkRadius; dz++) {
            for (int dx = -chunkRadius; dx <= chunkRadius; dx++) {
                var coord = (cameraChunk.cx + dx, cameraChunk.cz + dz);
                if (!_chunks.ContainsKey(coord)) {
                    continue;
                }

                if (_index.ChunkDistance(coord, cameraPos) <= LoadRadius) {
                    desired.Add(coord);
                }
            }
        }

        // AI traffic physics retention: chunks held by an AcquirePhysicsRegion lease stay desired, so they
        // load even with the camera far away and only unload after the last lease is released.
        AddRetainedChunksTo(desired);

        foreach (var coord in desired) {
            if (!_activeChunks.Contains(coord) && _chunks.TryGetValue(coord, out var chunk) && !chunk.IsLoaded && !chunk.IsLoading) {
                _ = LoadChunkAsync(chunk);
            }
        }

        var toUnload = new List<(int cx, int cz)>();
        foreach (var coord in _activeChunks) {
            if (!desired.Contains(coord) && _index.ChunkDistance(coord, cameraPos) > UnloadRadius) {
                toUnload.Add(coord);
            }
        }

        foreach (var coord in toUnload) {
            UnloadChunk(coord);
        }
    }

    async Task LoadAllChunksAsync() {
        foreach (var chunk in _chunks.Values) {
            while (chunk.IsLoading) {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }
            if (!chunk.IsLoaded) {
                await LoadChunkAsync(chunk);
            }
        }
    }

    async Task LoadChunkAsync(WorldChunk chunk) {
        if (_mbd == null || _mapRoot == null || chunk.IsLoaded || chunk.IsLoading) {
            return;
        }

        chunk.MarkLoading();
        ClearChunkChildren(chunk);
        int spawned = 0;

        foreach (uint originIndex in chunk.OriginIndices) {
            if (originIndex >= _mbd.originCount) {
                continue;
            }

            if (chunk.HasSpawned(originIndex)) {
                continue;
            }

            var origin = _mbd.origins[originIndex];
            if (origin == null) {
                continue;
            }

            if (!ShouldSpawn(origin.nodeType)) {
                continue;
            }

            // Route scenes limit mission models to the active mission before spawning. An empty filter
            // (no resolvable mission token) falls back to spawning everything, as in the editor/free-roam.
            if (origin is MbdFile.MissionModel missionModel &&
                RouteMissionModels is { IsEmpty: false } missionFilter &&
                !missionFilter.IsVisible(missionModel)) {
                chunk.TrackSpawned(originIndex);
                continue;
            }

            var handler = OriginHandlerRegistry.Get(origin.nodeType);
            if (handler == null) {
                continue;
            }

            bool shared = _index.MultiChunkOrigins.Contains(originIndex);
            if (shared && _sharedOrigins.TryGetValue(originIndex, out var alive)) {
                // Another chunk along the same route already spawned it: take a reference, don't duplicate.
                _sharedOrigins[originIndex] = (alive.Node, alive.Refs + 1);
                chunk.TrackSpawned(originIndex);
                continue;
            }

            var ctx = new OriginSpawnContext {
                Mbd = _mbd,
                Parent = shared ? _mapRoot! : chunk,
                OriginIndex = originIndex,
                ShowDebugMarkers = ShowDebugMarkers,
                SpawnMovers = SpawnMovers,
                ShowMoverPaths = ShowMoverPaths,
                SpawnSigns = SpawnSigns,
                RouteBusStopIds = RouteBusStopIds,
                RouteBusStopPassengerModels = RouteBusStopPassengerModels,
                ServedBusStopIds = ServedBusStopIds,
            };

            var node = handler.Spawn(ctx, origin);
            if (node != null) {
                if (shared) {
                    _mapRoot!.AddChild(node);
                    _sharedOrigins[originIndex] = (node, 1);
                } else {
                    chunk.AddChild(node);
                }

                spawned++;
                LoadedOriginCount++;
            }

            chunk.TrackSpawned(originIndex);

            if (spawned % OriginsPerFrame == 0) {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }
        }

        // 相邻地形条带通常是不同 origin 的独立 Mesh；区块加载完后统一世界坐标相同的顶点法线，
        // 让跨网格接缝的高光/反射连续。
        if (_mapRoot != null) {
            try {
                TerrainNormalStitcher.Stitch(_mapRoot);
            } catch (Exception e) {
                GD.PushWarning($"Terrain normal stitching failed: {e.Message}");
            }
        }

        chunk.MarkLoaded();
        _activeChunks.Add(chunk.Coord);
        LoadedChunkCount = _activeChunks.Count;

        // Collision for this chunk is complete: traffic anchors may bind here.
        NotifyChunkReady(chunk);
    }

    void UnloadChunk((int cx, int cz) coord) {
        if (!_chunks.TryGetValue(coord, out var chunk)) {
            return;
        }

        // A physics-region lease (AI traffic body/incident needing this ground) keeps the chunk loaded.
        if (IsChunkRetained(coord)) {
            return;
        }

        // Node is still alive here: traffic anchors detach before the children are freed.
        NotifyChunkBeforeUnload(chunk);

        // Release this chunk's reference on every multi-chunk origin it hosts; a mover is freed only when the
        // last chunk along its route unloads (it lives under the map root, not under any chunk).
        foreach (uint originIndex in chunk.OriginIndices) {
            if (!_index.MultiChunkOrigins.Contains(originIndex) || !chunk.HasSpawned(originIndex)) {
                continue;
            }

            if (!_sharedOrigins.TryGetValue(originIndex, out var entry)) {
                continue;
            }

            int refs = entry.Refs - 1;
            if (refs > 0) {
                _sharedOrigins[originIndex] = (entry.Node, refs);
                continue;
            }

            _sharedOrigins.Remove(originIndex);
            if (GodotObject.IsInstanceValid(entry.Node)) {
                entry.Node.Free();
            }

            LoadedOriginCount = Math.Max(0, LoadedOriginCount - 1);
        }

        ClearChunkChildren(chunk);
        chunk.MarkUnloaded();
        _activeChunks.Remove(coord);
        LoadedChunkCount = _activeChunks.Count;
        RecountLoadedOrigins();
    }

    static void ClearChunkChildren(WorldChunk chunk) {
        foreach (Node child in chunk.GetChildren()) {
            chunk.RemoveChild(child);
            child.Free();
        }
    }

    void RecountLoadedOrigins() {
        LoadedOriginCount = _sharedOrigins.Count;
        foreach (var coord in _activeChunks) {
            if (_chunks.TryGetValue(coord, out var chunk)) {
                LoadedOriginCount += chunk.GetChildCount();
            }
        }
    }

    bool ShouldSpawn(OriginType type) {
        return type switch {
            OriginType.Model => SpawnModels,
            OriginType.MissionModel => SpawnModels,
            OriginType.AnimatedModel => SpawnModels,
            OriginType.Prefab => SpawnPrefabs,
            OriginType.Building => SpawnBuildings,
            // Movers are still worth dispatching when only their path is wanted (SpawnMovers=false,
            // ShowMoverPaths/ShowDebugMarkers=true) — the handler decides model vs marker.
            OriginType.Mover => SpawnMovers || ShowMoverPaths || ShowDebugMarkers,
            _ => true,
        };
    }

    Node3D ResolveMapRoot() {
        if (!MapRootPath.IsEmpty && HasNode(MapRootPath)) {
            return GetNode<Node3D>(MapRootPath);
        }

        var scene = GetTree().CurrentScene;
        if (scene != null) {
            var existing = scene.GetNodeOrNull<Node3D>("MapRoot");
            if (existing != null) {
                return existing;
            }

            var created = new Node3D { Name = "MapRoot" };
            scene.AddChild(created);
            return created;
        }

        var fallback = new Node3D { Name = "MapRoot" };
        AddChild(fallback);
        return fallback;
    }

    Camera3D? ResolveCamera() {
        if (!CameraPath.IsEmpty && HasNode(CameraPath)) {
            return GetNode<Camera3D>(CameraPath);
        }
        return GetViewport()?.GetCamera3D();
    }
}
