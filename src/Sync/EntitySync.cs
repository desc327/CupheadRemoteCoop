using CupheadRemoteCoop.Net;

namespace CupheadRemoteCoop.Sync
{
    /// <summary>
    /// Disabled unsafe generic enemy transform hijacking:
    /// In Run & Gun and minion-spawning Boss levels, cloned enemies share identical hierarchy paths
    /// and animator-driven positions, so forcing Transform.position teleports live creatures off-screen.
    /// Enemy/Boss alignment is handled safely via shared RNG seed, 60FPS lock, accurate 2P input/pos sync,
    /// and CombatSync authoritative Boss HP / phase / pattern cursor.
    /// </summary>
    public static class EntitySync
    {
        public static void Reset() { }
        public static void Tick() { }
        public static void HandleEntitySnapshot(ref PacketReader reader) { }
    }
}
