namespace BusDriver.World;

/// <summary>Named 3D physics layers for world geometry and vehicles.</summary>
public static class WorldPhysicsLayers {
    public const uint Road = 1;
    public const uint Terrain = 2;
    /// <summary>Player/trailer bodies. AI traffic uses <see cref="Traffic"/> so a player body does not start
    /// colliding with its own trailer when the traffic layer is added to the player's mask.</summary>
    public const uint Vehicle = 4;
    public const uint Trigger = 8;
    /// <summary>Ambient AI traffic collision shells. Kept off <see cref="Vehicle"/> so the player can opt into
    /// "hit traffic" (mask += Traffic) without also colliding with its own articulated trailer.</summary>
    public const uint Traffic = 16;
    /// <summary>
    /// Buildings, bus stops/shelters and road signs. These used to sit on <see cref="Road"/>/<see cref="Terrain"/>,
    /// which made the traffic bridge's "ground only" filters ignore them. Keeping them separate keeps
    /// <see cref="KinematicGroundContactLayers"/> and <see cref="VehicleGroundMask"/> pure road/terrain while
    /// vehicles and traffic shells still collide with them.
    /// </summary>
    public const uint StaticProp = 32;
    public const uint VehicleGroundMask = Road | Terrain;
}
