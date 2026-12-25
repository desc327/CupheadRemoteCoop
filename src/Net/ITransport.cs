using System;

namespace CupheadRemoteCoop.Net
{
    public enum TransportMode
    {
        SteamP2P = 0,
        DirectUdp = 1
    }

    public enum PacketType : byte
    {
        Hello = 1,
        HelloAck = 2,
        Ping = 3,
        Pong = 4,
        SaveSync = 10,
        LoadoutSync = 11,
        SceneLoad = 12,
        SceneReady = 13,
        PlayerState = 20,
        PlayerDamage = 21,
        PlayerRevive = 22,
        GhostState = 23,
        BossState = 30,
        EntitySnapshot = 31,
        LevelOutcome = 32,
        PauseSync = 33,
        Disconnect = 99
    }

    public enum LevelOutcomeType : byte
    {
        Win = 1,
        Lose = 2,
        Reload = 3,
        ReturnToMap = 4
    }

    public interface ITransport : IDisposable
    {
        TransportMode Mode { get; }
        bool IsActive { get; }
        bool IsHost { get; }
        bool IsConnected { get; }
        string StatusText { get; }
        string ConnectionDetail { get; }
        string RoomCode { get; }

        event Action OnConnected;
        event Action<string> OnDisconnected;
        event Action<byte[], int> OnPacketReceived;

        void Poll();
        void Send(byte[] data, int length, bool reliable);
        void Disconnect(string reason = null);
    }
}
