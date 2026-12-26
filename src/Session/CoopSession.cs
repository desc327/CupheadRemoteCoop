using System;
using System.Diagnostics;
using CupheadRemoteCoop.Net;
using CupheadRemoteCoop.Sync;
using Steamworks;
using UnityEngine;

namespace CupheadRemoteCoop.Session
{
    /// <summary>
    /// Central online co-op session manager coordinating transport, handshake, ping/RTT,
    /// 60FPS battle lock for determinism, and sync modules.
    /// </summary>
    public sealed class CoopSession
    {
        public static CoopSession Instance { get; private set; }

        public SteamTransport Steam { get; private set; }
        public UdpTransport Udp { get; private set; }
        public ITransport ActiveTransport { get; private set; }

        public bool IsActive { get { return ActiveTransport != null && ActiveTransport.IsActive; } }
        public bool IsConnected { get { return ActiveTransport != null && ActiveTransport.IsConnected; } }
        public bool IsHandshakeComplete { get; private set; }
        public bool IsHost { get { return ActiveTransport != null && ActiveTransport.IsHost; } }
        public bool IsGuest { get { return IsActive && !IsHost; } }

        public static bool IsOnlineReady { get { return Instance != null && Instance.IsConnected && Instance.IsHandshakeComplete; } }
        public static bool IsHostOnline { get { return IsOnlineReady && Instance.IsHost; } }
        public static bool IsGuestOnline { get { return IsOnlineReady && !Instance.IsHost; } }

        public PlayerId LocalPlayerId { get { return IsHost ? PlayerId.PlayerOne : PlayerId.PlayerTwo; } }
        public PlayerId RemotePlayerId { get { return IsHost ? PlayerId.PlayerTwo : PlayerId.PlayerOne; } }

        public string LocalDisplayName { get; private set; }
        public string PeerDisplayName { get; private set; }
        public string PeerVersion { get; private set; }
        public string LastNotice { get; private set; }
        public float LastNoticeTime { get; private set; }

        public float RttMs { get; private set; }
        public int PacketsSentPerSec { get; private set; }
        public int PacketsRecvPerSec { get; private set; }

        private readonly PacketWriter _writer = new PacketWriter(4096);
        private float _lastPingTime;
        private float _statWindowStart;
        private int _sentCounter;
        private int _recvCounter;
        private bool _previousRunInBackground;

        // 60FPS battle lock restore state
        private bool _fpsLocked;
        private int _origTargetFps = -1;
        private int _origVSync = 1;

        public CoopSession()
        {
            Instance = this;
            Steam = new SteamTransport();
            Udp = new UdpTransport();

            Steam.OnConnected += HandleTransportConnected;
            Steam.OnDisconnected += HandleTransportDisconnected;
            Steam.OnPacketReceived += HandlePacketReceived;
            Steam.OnExternalLobbyJoinRequested += HandleExternalSteamInvite;

            Udp.OnConnected += HandleTransportConnected;
            Udp.OnDisconnected += HandleTransportDisconnected;
            Udp.OnPacketReceived += HandlePacketReceived;

            PeerDisplayName = string.Empty;
            PeerVersion = string.Empty;
            LastNotice = string.Empty;
            LocalDisplayName = Environment.UserName;
        }

        public void InitializeSteamPassive()
        {
            if (SteamTransport.IsSteamAvailable() && Steam.EnsureCallbacks())
            {
                try
                {
                    string persona = SteamFriends.GetPersonaName();
                    if (!string.IsNullOrEmpty(persona)) LocalDisplayName = persona;
                }
                catch { }
            }
        }

        public bool HostSteam(bool friendsOnly)
        {
            SwitchTransport(Steam);
            PrepareBackgroundExecution(true);
            bool ok = Steam.CreateHostLobby(friendsOnly);
            if (!ok) SetNotice(Steam.StatusText);
            return ok;
        }

        public bool JoinSteamByCode(string code)
        {
            SwitchTransport(Steam);
            PrepareBackgroundExecution(true);
            bool ok = Steam.JoinByRoomCode(code);
            if (!ok) SetNotice(Steam.StatusText);
            return ok;
        }

        public bool JoinSteamLobby(CSteamID lobbyId)
        {
            SwitchTransport(Steam);
            PrepareBackgroundExecution(true);
            bool ok = Steam.JoinLobby(lobbyId);
            if (!ok) SetNotice(Steam.StatusText);
            return ok;
        }

        public bool HostUdp(int port)
        {
            SwitchTransport(Udp);
            PrepareBackgroundExecution(true);
            bool ok = Udp.StartHost(port);
            if (!ok) SetNotice(Udp.StatusText);
            return ok;
        }

        public bool JoinUdp(string hostIp, int port)
        {
            SwitchTransport(Udp);
            PrepareBackgroundExecution(true);
            bool ok = Udp.ConnectTo(hostIp, port);
            if (!ok) SetNotice(Udp.StatusText);
            return ok;
        }

        public void Disconnect(string reason = "已退出联机房间")
        {
            if (IsConnected)
            {
                _writer.Begin(PacketType.Disconnect);
                _writer.WriteString(reason ?? "断开连接");
                SendWriter(_writer, true);
            }

            if (ActiveTransport != null)
            {
                ActiveTransport.Disconnect(reason);
            }

            ResetSessionState(reason);
        }

        private void SwitchTransport(ITransport next)
        {
            if (ActiveTransport != null && ActiveTransport != next && ActiveTransport.IsActive)
            {
                ActiveTransport.Disconnect("切换传输模式");
            }
            ResetSessionState(null);
            ActiveTransport = next;
        }

        private void HandleExternalSteamInvite(CSteamID lobbyId)
        {
            JoinSteamLobby(lobbyId);
            SetNotice("正在响应 Steam 好友邀请...");
        }

        private void HandleTransportConnected()
        {
            IsHandshakeComplete = false;
            RttMs = 0f;
            _lastPingTime = 0f;
            PeerDisplayName = ActiveTransport == Steam && !string.IsNullOrEmpty(Steam.PeerName)
                ? Steam.PeerName
                : "好友";

            SendHello(PacketType.Hello);
            SetNotice("底层通道已连通，正在握手...");
        }

        private void HandleTransportDisconnected(string reason)
        {
            ResetSessionState(reason);
        }

        private void ResetSessionState(string notice)
        {
            bool wasGuest = IsHandshakeComplete && !IsHost;
            IsHandshakeComplete = false;
            RttMs = 0f;
            PeerDisplayName = string.Empty;
            PeerVersion = string.Empty;

            ApplyBattleFrameLock(false);
            InputBridge.Reset();
            PlayerSync.ResetSession();
            CombatSync.Reset();
            EntitySync.Reset();
            SceneSync.Reset();

            if (wasGuest)
            {
                SaveLoadoutSync.RestoreGuestBackupSave();
            }

            if (!IsActive)
            {
                PrepareBackgroundExecution(false);
            }

            if (!string.IsNullOrEmpty(notice))
            {
                SetNotice(notice);
            }
        }

        private void PrepareBackgroundExecution(bool enable)
        {
            try
            {
                if (enable)
                {
                    if (!Application.runInBackground)
                    {
                        _previousRunInBackground = false;
                        Application.runInBackground = true;
                    }
                    else
                    {
                        _previousRunInBackground = true;
                    }
                }
                else
                {
                    Application.runInBackground = _previousRunInBackground;
                }
            }
            catch { }
        }

        private void ApplyBattleFrameLock(bool shouldLock)
        {
            if (shouldLock && !_fpsLocked)
            {
                _origTargetFps = Application.targetFrameRate;
                _origVSync = QualitySettings.vSyncCount;
                QualitySettings.vSyncCount = 0;
                Application.targetFrameRate = 60;
                _fpsLocked = true;
            }
            else if (!shouldLock && _fpsLocked)
            {
                Application.targetFrameRate = _origTargetFps;
                QualitySettings.vSyncCount = _origVSync;
                _fpsLocked = false;
            }
        }

        public void SetNotice(string msg)
        {
            LastNotice = msg ?? string.Empty;
            LastNoticeTime = Time.unscaledTime;
            if (!string.IsNullOrEmpty(msg))
            {
                Plugin.Log.LogInfo("[Session] " + msg);
            }
        }

        public void SendWriter(PacketWriter writer, bool reliable)
        {
            if (ActiveTransport == null || !ActiveTransport.IsConnected) return;
            ActiveTransport.Send(writer.Buffer, writer.Length, reliable);
            _sentCounter++;
        }

        /// <summary>
        /// Phase 1 (runs BEFORE InputBridge.SampleFrame): immediately drains incoming network packets
        /// so newly arrived peer inputs are applied on the EXACT same frame (-16.7ms receive latency).
        /// </summary>
        public void PollNetwork()
        {
            InitializeSteamPassive();

            // Always poll Steam callbacks passively so external Steam friend invites work immediately
            if (ActiveTransport != Steam)
            {
                Steam.Poll();
            }
            if (ActiveTransport != null)
            {
                ActiveTransport.Poll();
            }
        }

        /// <summary>
        /// Phase 2 (runs AFTER InputBridge.SampleFrame): sends fresh local input/position immediately
        /// and ticks sync modules.
        /// </summary>
        public void TickSync()
        {
            float now = Time.unscaledTime;
            if (now - _statWindowStart >= 1.0f)
            {
                PacketsSentPerSec = _sentCounter;
                PacketsRecvPerSec = _recvCounter;
                _sentCounter = 0;
                _recvCounter = 0;
                _statWindowStart = now;
            }

            if (IsConnected)
            {
                if (now - _lastPingTime >= 0.5f)
                {
                    _lastPingTime = now;
                    _writer.Begin(PacketType.Ping);
                    _writer.WriteInt64(Stopwatch.GetTimestamp());
                    SendWriter(_writer, false);
                }
            }

            if (IsOnlineReady)
            {
                bool inBattle = Level.Current != null;
                ApplyBattleFrameLock(inBattle && Plugin.Lock60FpsInBattle.Value);

                SaveLoadoutSync.Tick();
                SceneSync.Tick();
                PlayerSync.Tick();
                CombatSync.Tick();
                EntitySync.Tick();
            }
            else
            {
                ApplyBattleFrameLock(false);
            }
        }

        public void Update()
        {
            PollNetwork();
            TickSync();
        }

        private void SendHello(PacketType packetType)
        {
            _writer.Begin(packetType);
            _writer.WriteString(Plugin.PluginVersion);
            _writer.WriteString(LocalDisplayName ?? "Player");
            _writer.WriteBool(IsHost);
            _writer.WriteBool(DLCManager.DLCEnabled());
            SendWriter(_writer, true);
        }

        private void HandlePacketReceived(byte[] data, int length)
        {
            _recvCounter++;
            PacketReader reader = new PacketReader(data, length);
            PacketType type;
            if (!reader.TryReadHeader(out type)) return;

            try
            {
                switch (type)
                {
                    case PacketType.Hello:
                        HandleHello(ref reader, true);
                        break;
                    case PacketType.HelloAck:
                        HandleHello(ref reader, false);
                        break;
                    case PacketType.Ping:
                    {
                        long ts = reader.ReadInt64();
                        _writer.Begin(PacketType.Pong);
                        _writer.WriteInt64(ts);
                        SendWriter(_writer, false);
                        break;
                    }
                    case PacketType.Pong:
                    {
                        long sentTs = reader.ReadInt64();
                        long delta = Stopwatch.GetTimestamp() - sentTs;
                        float measuredMs = (float)(delta * 1000.0 / Stopwatch.Frequency);
                        if (measuredMs >= 0f && measuredMs < 5000f)
                        {
                            RttMs = RttMs <= 0.01f ? measuredMs : Mathf.Lerp(RttMs, measuredMs, 0.40f);
                        }
                        break;
                    }
                    case PacketType.SaveSync:
                        SaveLoadoutSync.HandleSaveSync(ref reader);
                        break;
                    case PacketType.LoadoutSync:
                        SaveLoadoutSync.HandleLoadoutSync(ref reader);
                        break;
                    case PacketType.SceneLoad:
                        SceneSync.HandleSceneLoad(ref reader);
                        break;
                    case PacketType.SceneReady:
                        SceneSync.HandleSceneReady(ref reader);
                        break;
                    case PacketType.PlayerState:
                        PlayerSync.HandleRemotePlayerState(ref reader);
                        break;
                    case PacketType.PlayerDamage:
                        CombatSync.HandleRemotePlayerDamage(ref reader);
                        break;
                    case PacketType.PlayerRevive:
                        CombatSync.HandleRemotePlayerRevive(ref reader);
                        break;
                    case PacketType.GhostState:
                        CombatSync.HandleRemoteGhostState(ref reader);
                        break;
                    case PacketType.BossState:
                        CombatSync.HandleRemoteBossState(ref reader);
                        break;
                    case PacketType.EntitySnapshot:
                        EntitySync.HandleEntitySnapshot(ref reader);
                        break;
                    case PacketType.LevelOutcome:
                        CombatSync.HandleRemoteLevelOutcome(ref reader);
                        break;
                    case PacketType.PauseSync:
                        CombatSync.HandleRemotePauseSync(ref reader);
                        break;
                    case PacketType.Disconnect:
                    {
                        string reason = reader.ReadString();
                        Disconnect("对端已断开：" + reason);
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("[Session] 处理消息 " + type + " 异常: " + ex);
            }
        }

        private void HandleHello(ref PacketReader reader, bool sendAck)
        {
            string remoteVer = reader.ReadString();
            string remoteName = reader.ReadString();
            reader.ReadBool(); // remoteIsHost
            bool remoteDlc = reader.ReadBool();

            PeerVersion = remoteVer;
            if (!string.IsNullOrEmpty(remoteName)) PeerDisplayName = remoteName;

            if (sendAck)
            {
                SendHello(PacketType.HelloAck);
            }

            if (remoteVer != Plugin.PluginVersion)
            {
                SetNotice("警告：Mod 版本不一致（本地 " + Plugin.PluginVersion + " vs 对端 " + remoteVer + "）");
            }
            else if (remoteDlc != DLCManager.DLCEnabled())
            {
                SetNotice("提示：双方 DLC 状态不同，请勿进入 DLC 专属内容");
            }

            if (!IsHandshakeComplete)
            {
                IsHandshakeComplete = true;
                PlayerSlotPatches.EnsureMultiplayerActive();
                SetNotice("联机就绪！已与 " + PeerDisplayName + " 同步连接");

                if (IsHost)
                {
                    if (PlayerData.inGame && PlayerData.Initialized)
                    {
                        SaveLoadoutSync.SendFullSaveAndSceneToGuest(true);
                    }
                    else
                    {
                        SetNotice("已与 " + PeerDisplayName + " 连接！房主选择存档开始游戏后将自动同步");
                    }
                }
                else
                {
                    SetNotice("已连上房主 " + PeerDisplayName + "，等待房主进入存档/场景...");
                }
            }
        }

        public void Dispose()
        {
            try { Disconnect("游戏退出"); } catch { }
            Steam.Dispose();
            Udp.Dispose();
        }
    }
}
