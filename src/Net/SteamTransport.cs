using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using Steamworks;
using UnityEngine;

namespace CupheadRemoteCoop.Net
{
    public sealed class SteamFriendEntry
    {
        public CSteamID SteamId;
        public string Name;
        public bool IsOnline;
        public bool PlayingCuphead;
        public CSteamID LobbyId;
        public bool HasJoinableLobby { get { return LobbyId.IsValid(); } }
    }

    /// <summary>
    /// Rock-solid Steam Lobby + Steam P2P transport using Cuphead's built-in Steamworks.NET.
    /// Uses triple-redundancy lobby callbacks (CallResult + Callback + SteamUtils APICall polling)
    /// to avoid Unity 2017 Mono 2.0 CallResult marshal issues, plus built-in Steam friend discovery.
    /// </summary>
    public sealed class SteamTransport : ITransport
    {
        private const uint CupheadAppId = 268910u;
        private const int ChannelUnreliable = 0;
        private const int ChannelReliable = 1;
        private const string LobbyKeyMod = "crc_mod";
        private const string LobbyKeyVersion = "crc_ver";
        private const string ModTag = "CupheadRemoteCoop";
        private const string Base36Chars = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";

        private static readonly FieldInfo SteamMgrInstanceField;
        private static readonly FieldInfo SteamMgrInitField;
        private static readonly FieldInfo SteamMgrEverInitField;
        private static bool _fallbackSteamInitAttempted;
        private static bool _fallbackSteamInitialized;

        static SteamTransport()
        {
            Type smType = AccessTools.TypeByName("SteamManager");
            if (smType != null)
            {
                SteamMgrInstanceField = AccessTools.Field(smType, "s_instance");
                SteamMgrInitField = AccessTools.Field(smType, "m_bInitialized");
                SteamMgrEverInitField = AccessTools.Field(smType, "s_EverInialized");
            }
        }

        private bool _callbacksRegistered;
        private Callback<P2PSessionRequest_t> _cbP2PRequest;
        private Callback<P2PSessionConnectFail_t> _cbP2PFail;
        private Callback<LobbyChatUpdate_t> _cbLobbyChatUpdate;
        private Callback<GameLobbyJoinRequested_t> _cbGameLobbyJoin;
        private Callback<LobbyCreated_t> _cbLobbyCreatedGlobal;
        private Callback<LobbyEnter_t> _cbLobbyEnteredGlobal;
        private CallResult<LobbyCreated_t> _crLobbyCreated;
        private CallResult<LobbyEnter_t> _crLobbyEntered;

        private SteamAPICall_t _pendingCreateCall = SteamAPICall_t.Invalid;
        private SteamAPICall_t _pendingJoinCall = SteamAPICall_t.Invalid;
        private float _pendingCallStartTime;

        private CSteamID _lobbyId = CSteamID.Nil;
        private CSteamID _peerId = CSteamID.Nil;
        private readonly byte[] _recvBuf = new byte[65536];
        private float _lastRelayCheckTime;
        private int _lastLoggedRelayState = -1; // -1=unknown, 0=direct, 1=relay
        private string _connectionDetail = "未连接";

        public TransportMode Mode { get { return TransportMode.SteamP2P; } }
        public bool IsActive { get; private set; }
        public bool IsHost { get; private set; }
        public bool IsConnected { get; private set; }
        public bool IsUsingRelay { get { return _lastLoggedRelayState == 1; } }
        public string StatusText { get; private set; }
        public string ConnectionDetail { get { return _connectionDetail; } }
        public string RoomCode { get; private set; }
        public string PeerName { get; private set; }
        public CSteamID CurrentLobbyId { get { return _lobbyId; } }

        public event Action OnConnected;
        public event Action<string> OnDisconnected;
        public event Action<byte[], int> OnPacketReceived;
        public event Action<CSteamID> OnExternalLobbyJoinRequested;

        public SteamTransport()
        {
            StatusText = "Steam 就绪";
            RoomCode = string.Empty;
            PeerName = string.Empty;
        }

        public static bool IsSteamAvailable()
        {
            try
            {
                // CRITICAL: NEVER invoke SteamManager.Initialized or SteamManager.Instance property!
                // Its getter auto-spawns an unparented SteamManager GameObject WITHOUT DontDestroyOnLoad;
                // when Cuphead unloads the boot scene, SteamManager.OnDestroy() calls SteamAPI.Shutdown()
                // while s_EverInialized stays true, permanently killing Steamworks for the entire session.
                if (SteamMgrInstanceField != null && SteamMgrInitField != null)
                {
                    UnityEngine.Object inst = SteamMgrInstanceField.GetValue(null) as UnityEngine.Object;
                    if (inst != null)
                    {
                        bool bInit = (bool)SteamMgrInitField.GetValue(inst);
                        if (bInit && IsNativeClientAlive())
                        {
                            return true;
                        }
                    }
                }

                if (_fallbackSteamInitialized && IsNativeClientAlive())
                {
                    return true;
                }

                return false;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsNativeClientAlive()
        {
            try
            {
                return SteamUser.GetSteamID().IsValid();
            }
            catch
            {
                return false;
            }
        }

        public bool TryEnsureSteamReady(out string failReason)
        {
            failReason = null;
            if (IsSteamAvailable()) return true;

            try
            {
                // Wait until Cuphead.Current (DontDestroyOnLoad root) exists before initializing OnlineManager
                if (Cuphead.Current != null && OnlineManager.Instance != null && OnlineManager.Instance.Interface == null)
                {
                    OnlineManager.Instance.Init();
                }

                if (IsSteamAvailable()) return true;

                // Only attempt fallback SteamAPI.Init() after Cuphead.Current exists and if SteamManager never initialized
                bool everInit = false;
                if (SteamMgrEverInitField != null)
                {
                    try { everInit = (bool)SteamMgrEverInitField.GetValue(null); } catch { }
                }

                if (Cuphead.Current != null && !everInit && !_fallbackSteamInitAttempted)
                {
                    _fallbackSteamInitAttempted = true;
                    _fallbackSteamInitialized = SteamAPI.Init();
                    Plugin.Log.LogInfo("[SteamTransport] 主动初始化 SteamAPI.Init() => " + _fallbackSteamInitialized);
                }

                if (IsSteamAvailable()) return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[SteamTransport] Steam 初始化检测异常: " + ex.Message);
            }

            if (Cuphead.Current == null)
            {
                failReason = "游戏仍在启动初始化中，请稍候进入主菜单后再创建 Steam 房间";
                return false;
            }

            bool steamProcRunning = false;
            try { steamProcRunning = Process.GetProcessesByName("steam").Length > 0; } catch { }

            if (steamProcRunning)
            {
                failReason = "检测到 Steam 进程在运行，但游戏与 Steam 握手失败（常因 Steam++ 或管理员权限不一致导致）。请彻底退出 Steam 与 Steam++，以普通权限重启 Steam 后再从库内启动茶杯头！";
            }
            else
            {
                failReason = "未检测到 Steam 运行，请先启动 Steam 并从库内启动茶杯头（或改用 IPv6/UDP 直连）";
            }
            return false;
        }

        public bool EnsureCallbacks()
        {
            if (_callbacksRegistered) return true;
            string reason;
            if (!TryEnsureSteamReady(out reason))
            {
                StatusText = reason;
                return false;
            }

            try
            {
                _cbP2PRequest = Callback<P2PSessionRequest_t>.Create(OnP2PSessionRequest);
                _cbP2PFail = Callback<P2PSessionConnectFail_t>.Create(OnP2PSessionConnectFail);
                _cbLobbyChatUpdate = Callback<LobbyChatUpdate_t>.Create(OnLobbyChatUpdate);
                _cbGameLobbyJoin = Callback<GameLobbyJoinRequested_t>.Create(OnGameLobbyJoinRequested);
                _cbLobbyCreatedGlobal = Callback<LobbyCreated_t>.Create(OnLobbyCreatedGlobal);
                _cbLobbyEnteredGlobal = Callback<LobbyEnter_t>.Create(OnLobbyEnterGlobal);
                _crLobbyCreated = CallResult<LobbyCreated_t>.Create(OnLobbyCreated);
                _crLobbyEntered = CallResult<LobbyEnter_t>.Create(OnLobbyEnter);

                SteamNetworking.AllowP2PPacketRelay(true);
                _callbacksRegistered = true;
                Plugin.Log.LogInfo("[SteamTransport] Steam 回调注册成功，当前账号: " + SteamFriends.GetPersonaName() + " (" + SteamUser.GetSteamID() + ")");
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("[SteamTransport] 注册 Steam 回调失败: " + ex);
                StatusText = "Steam 初始化异常：" + ex.Message;
                return false;
            }
        }

        public bool CreateHostLobby(bool friendsOnly)
        {
            if (!EnsureCallbacks()) return false;
            if (!IsNativeClientAlive())
            {
                StatusText = "Steam 接口已断开，请重启游戏（并确保从 Steam 库内启动）";
                Plugin.Log.LogWarning("[SteamTransport] CreateHostLobby 中止：Steamworks native client 未初始化");
                return false;
            }

            DisconnectInternal(false, null);

            ELobbyType lobbyType = friendsOnly ? ELobbyType.k_ELobbyTypeFriendsOnly : ELobbyType.k_ELobbyTypePublic;
            try
            {
                SteamAPICall_t handle = SteamMatchmaking.CreateLobby(lobbyType, 2);
                Plugin.Log.LogInfo("[SteamTransport] 调用 CreateLobby(" + lobbyType + ") -> handle=" + handle.m_SteamAPICall);

                if (handle == SteamAPICall_t.Invalid)
                {
                    StatusText = "Steam 创建房间请求被拒绝（请确认 Steam 在线且网络正常）";
                    return false;
                }

                IsActive = true;
                IsHost = true;
                IsConnected = false;
                StatusText = "正在创建 Steam 房间...";
                _connectionDetail = "向 Steam 请求创建大厅";
                _pendingCreateCall = handle;
                _pendingCallStartTime = Time.unscaledTime;
                _crLobbyCreated.Set(handle);
                return true;
            }
            catch (Exception ex)
            {
                IsActive = false;
                StatusText = "创建 Steam 房间异常：" + ex.Message;
                Plugin.Log.LogError("[SteamTransport] CreateHostLobby 异常: " + ex);
                return false;
            }
        }

        public bool JoinByRoomCode(string roomCode)
        {
            if (!EnsureCallbacks()) return false;
            ulong rawId;
            if (!TryDecodeRoomCode(roomCode, out rawId))
            {
                StatusText = "房间码格式无效，请检查后重试";
                return false;
            }
            return JoinLobby(new CSteamID(rawId));
        }

        public bool JoinLobby(CSteamID lobbyId)
        {
            if (!EnsureCallbacks()) return false;
            if (!IsNativeClientAlive())
            {
                StatusText = "Steam 接口已断开，请重启游戏后再试";
                Plugin.Log.LogWarning("[SteamTransport] JoinLobby 中止：Steamworks native client 未初始化");
                return false;
            }
            if (!lobbyId.IsValid())
            {
                StatusText = "无效的 Steam 房间 ID";
                return false;
            }

            DisconnectInternal(false, null);

            try
            {
                SteamAPICall_t handle = SteamMatchmaking.JoinLobby(lobbyId);
                Plugin.Log.LogInfo("[SteamTransport] 调用 JoinLobby(" + lobbyId + ") -> handle=" + handle.m_SteamAPICall);

                if (handle == SteamAPICall_t.Invalid)
                {
                    StatusText = "加入 Steam 房间请求失败";
                    return false;
                }

                IsActive = true;
                IsHost = false;
                IsConnected = false;
                StatusText = "正在加入 Steam 房间...";
                _connectionDetail = "连接 Steam 大厅中";
                _pendingJoinCall = handle;
                _pendingCallStartTime = Time.unscaledTime;
                _crLobbyEntered.Set(handle);
                return true;
            }
            catch (Exception ex)
            {
                IsActive = false;
                StatusText = "加入 Steam 房间异常：" + ex.Message;
                Plugin.Log.LogError("[SteamTransport] JoinLobby 异常: " + ex);
                return false;
            }
        }

        public bool InviteFriendDirect(CSteamID friendId)
        {
            if (!EnsureCallbacks() || !_lobbyId.IsValid() || !friendId.IsValid()) return false;
            try
            {
                bool sent = SteamMatchmaking.InviteUserToLobby(_lobbyId, friendId);
                string fname = SteamFriends.GetFriendPersonaName(friendId);
                Plugin.Log.LogInfo("[SteamTransport] 邀请好友 " + fname + " => " + sent);
                return sent;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[SteamTransport] 邀请好友失败: " + ex.Message);
                return false;
            }
        }

        public void OpenInviteOverlay()
        {
            if (!EnsureCallbacks() || !_lobbyId.IsValid()) return;
            try
            {
                SteamFriends.ActivateGameOverlayInviteDialog(_lobbyId);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[SteamTransport] 打开好友邀请浮层失败: " + ex.Message);
            }
        }

        public List<SteamFriendEntry> ScanSteamFriends()
        {
            List<SteamFriendEntry> list = new List<SteamFriendEntry>();
            if (!EnsureCallbacks()) return list;

            try
            {
                int count = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate);
                for (int i = 0; i < count; i++)
                {
                    CSteamID fid = SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate);
                    if (!fid.IsValid()) continue;

                    EPersonaState pstate = SteamFriends.GetFriendPersonaState(fid);
                    bool online = pstate != EPersonaState.k_EPersonaStateOffline;
                    if (!online) continue;

                    FriendGameInfo_t gameInfo;
                    bool inGame = SteamFriends.GetFriendGamePlayed(fid, out gameInfo);
                    bool playingCuphead = inGame && gameInfo.m_gameID.AppID().m_AppId == CupheadAppId;
                    CSteamID lobby = (playingCuphead && gameInfo.m_steamIDLobby.IsValid())
                        ? gameInfo.m_steamIDLobby
                        : CSteamID.Nil;

                    list.Add(new SteamFriendEntry
                    {
                        SteamId = fid,
                        Name = SteamFriends.GetFriendPersonaName(fid),
                        IsOnline = true,
                        PlayingCuphead = playingCuphead,
                        LobbyId = lobby
                    });
                }

                // Sort: 1. In joinable Cuphead lobby  2. Playing Cuphead  3. Online friends
                list.Sort(delegate(SteamFriendEntry a, SteamFriendEntry b)
                {
                    int sa = (a.HasJoinableLobby ? 4 : 0) + (a.PlayingCuphead ? 2 : 0) + (a.IsOnline ? 1 : 0);
                    int sb = (b.HasJoinableLobby ? 4 : 0) + (b.PlayingCuphead ? 2 : 0) + (b.IsOnline ? 1 : 0);
                    if (sa != sb) return sb.CompareTo(sa);
                    return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                });
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[SteamTransport] 扫描 Steam 好友失败: " + ex.Message);
            }

            return list;
        }

        public void Poll()
        {
            if (!_callbacksRegistered) return;
            if (!IsNativeClientAlive())
            {
                if (IsActive)
                {
                    DisconnectInternal(true, "Steam 连接已中断，请重启游戏");
                }
                return;
            }

            // Always ensure Steam callbacks pump (safe even if SteamManager also calls it)
            try { SteamAPI.RunCallbacks(); } catch { }

            if (!IsActive) return;

            try
            {
                PollPendingApiCalls();
                DrainChannel(ChannelReliable);
                DrainChannel(ChannelUnreliable);

                if (IsConnected && _peerId.IsValid() && Time.unscaledTime - _lastRelayCheckTime > 1.5f)
                {
                    _lastRelayCheckTime = Time.unscaledTime;
                    P2PSessionState_t state;
                    if (SteamNetworking.GetP2PSessionState(_peerId, out state))
                    {
                        if (state.m_bConnectionActive != 0)
                        {
                            int relayState = state.m_bUsingRelay != 0 ? 1 : 0;
                            _connectionDetail = relayState == 1
                                ? "Steam 中继 (建议关闭代理或改用 UDP)"
                                : "Steam P2P 直连";
                            if (relayState != _lastLoggedRelayState)
                            {
                                _lastLoggedRelayState = relayState;
                                Plugin.Log.LogInfo("[SteamTransport] P2P 通道状态: " + (relayState == 1 ? "海外中继 Relay（延迟较高）" : "点对点直连 Direct P2P") + " remotePort=" + state.m_nRemotePort);
                            }
                        }
                        else if (state.m_bConnecting != 0)
                        {
                            _connectionDetail = "Steam P2P 握手中";
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("[SteamTransport] Poll 异常: " + ex.Message);
                DisconnectInternal(true, "Steam 通信异常：" + ex.Message);
            }
        }

        /// <summary>
        /// Explicit APICall polling fallback in case Unity 2017 Mono 2.0 CallResult dispatch misses.
        /// </summary>
        private void PollPendingApiCalls()
        {
            if (_pendingCreateCall != SteamAPICall_t.Invalid)
            {
                bool failed;
                if (SteamUtils.IsAPICallCompleted(_pendingCreateCall, out failed))
                {
                    SteamAPICall_t handle = _pendingCreateCall;
                    _pendingCreateCall = SteamAPICall_t.Invalid;
                    if (failed)
                    {
                        OnLobbyCreated(default(LobbyCreated_t), true);
                    }
                    else
                    {
                        int sz = Marshal.SizeOf(typeof(LobbyCreated_t));
                        IntPtr ptr = Marshal.AllocHGlobal(sz);
                        try
                        {
                            bool ioFail;
                            if (SteamUtils.GetAPICallResult(handle, ptr, sz, LobbyCreated_t.k_iCallback, out ioFail))
                            {
                                LobbyCreated_t data = (LobbyCreated_t)Marshal.PtrToStructure(ptr, typeof(LobbyCreated_t));
                                OnLobbyCreated(data, ioFail);
                            }
                        }
                        finally
                        {
                            Marshal.FreeHGlobal(ptr);
                        }
                    }
                }
                else if (Time.unscaledTime - _pendingCallStartTime > 10.0f)
                {
                    _pendingCreateCall = SteamAPICall_t.Invalid;
                    StatusText = "创建 Steam 房间超时，请检查 Steam 网络或改用 UDP";
                    IsActive = false;
                }
            }

            if (_pendingJoinCall != SteamAPICall_t.Invalid)
            {
                bool failed;
                if (SteamUtils.IsAPICallCompleted(_pendingJoinCall, out failed))
                {
                    SteamAPICall_t handle = _pendingJoinCall;
                    _pendingJoinCall = SteamAPICall_t.Invalid;
                    if (failed)
                    {
                        OnLobbyEnter(default(LobbyEnter_t), true);
                    }
                    else
                    {
                        int sz = Marshal.SizeOf(typeof(LobbyEnter_t));
                        IntPtr ptr = Marshal.AllocHGlobal(sz);
                        try
                        {
                            bool ioFail;
                            if (SteamUtils.GetAPICallResult(handle, ptr, sz, LobbyEnter_t.k_iCallback, out ioFail))
                            {
                                LobbyEnter_t data = (LobbyEnter_t)Marshal.PtrToStructure(ptr, typeof(LobbyEnter_t));
                                OnLobbyEnter(data, ioFail);
                            }
                        }
                        finally
                        {
                            Marshal.FreeHGlobal(ptr);
                        }
                    }
                }
                else if (Time.unscaledTime - _pendingCallStartTime > 10.0f)
                {
                    _pendingJoinCall = SteamAPICall_t.Invalid;
                    StatusText = "加入 Steam 房间超时，请确认房间码或房主在线";
                    IsActive = false;
                }
            }
        }

        private void DrainChannel(int channel)
        {
            uint msgSize;
            int guard = 0;
            while (guard++ < 128 && SteamNetworking.IsP2PPacketAvailable(out msgSize, channel))
            {
                if (msgSize == 0 || msgSize > (uint)_recvBuf.Length)
                {
                    byte[] tmp = new byte[Math.Max(1, (int)msgSize)];
                    uint discarded;
                    CSteamID dummy;
                    SteamNetworking.ReadP2PPacket(tmp, (uint)tmp.Length, out discarded, out dummy, channel);
                    continue;
                }

                uint bytesRead;
                CSteamID sender;
                if (!SteamNetworking.ReadP2PPacket(_recvBuf, (uint)_recvBuf.Length, out bytesRead, out sender, channel))
                {
                    break;
                }

                if (!_peerId.IsValid())
                {
                    AttachPeer(sender);
                }
                else if (sender != _peerId)
                {
                    continue;
                }

                if (OnPacketReceived != null)
                {
                    OnPacketReceived(_recvBuf, (int)bytesRead);
                }
            }
        }

        public void Send(byte[] data, int length, bool reliable)
        {
            if (!IsActive || !_peerId.IsValid() || length <= 0) return;

            EP2PSend sendType = reliable
                ? EP2PSend.k_EP2PSendReliable
                : EP2PSend.k_EP2PSendUnreliableNoDelay;
            int channel = reliable ? ChannelReliable : ChannelUnreliable;

            SteamNetworking.SendP2PPacket(_peerId, data, (uint)length, sendType, channel);
        }

        public void Disconnect(string reason = null)
        {
            DisconnectInternal(true, reason ?? "已断开 Steam 联机");
        }

        private void DisconnectInternal(bool notify, string reason)
        {
            bool wasConnected = IsConnected || IsActive;
            _pendingCreateCall = SteamAPICall_t.Invalid;
            _pendingJoinCall = SteamAPICall_t.Invalid;

            if (_peerId.IsValid())
            {
                try { SteamNetworking.CloseP2PSessionWithUser(_peerId); } catch { }
                _peerId = CSteamID.Nil;
            }

            if (_lobbyId.IsValid())
            {
                try { SteamMatchmaking.LeaveLobby(_lobbyId); } catch { }
                _lobbyId = CSteamID.Nil;
            }

            IsActive = false;
            IsConnected = false;
            _lastLoggedRelayState = -1;
            RoomCode = string.Empty;
            PeerName = string.Empty;
            _connectionDetail = "未连接";
            StatusText = string.IsNullOrEmpty(reason) ? "Steam 就绪" : reason;

            if (notify && wasConnected && OnDisconnected != null)
            {
                OnDisconnected(StatusText);
            }
        }

        private void AttachPeer(CSteamID peer)
        {
            if (!peer.IsValid() || peer == SteamUser.GetSteamID()) return;
            if (_peerId == peer && IsConnected) return;

            _peerId = peer;
            SteamNetworking.AcceptP2PSessionWithUser(_peerId);
            PeerName = SteamFriends.GetFriendPersonaName(_peerId);
            IsConnected = true;
            StatusText = "已连接：" + PeerName;
            _connectionDetail = "Steam P2P 已建立";
            _lastRelayCheckTime = 0f;

            Plugin.Log.LogInfo("[SteamTransport] P2P 已建立，对端: " + PeerName + " (" + _peerId + ")");
            if (OnConnected != null)
            {
                OnConnected();
            }
        }

        private void OnLobbyCreatedGlobal(LobbyCreated_t result)
        {
            if (IsActive && IsHost && !_lobbyId.IsValid())
            {
                OnLobbyCreated(result, false);
            }
        }

        private void OnLobbyEnterGlobal(LobbyEnter_t result)
        {
            if (IsActive && !IsHost && !_lobbyId.IsValid())
            {
                OnLobbyEnter(result, false);
            }
        }

        private void OnLobbyCreated(LobbyCreated_t result, bool ioFailure)
        {
            if (!IsActive || !IsHost) return;
            if (_lobbyId.IsValid()) return; // Idempotent guard
            _pendingCreateCall = SteamAPICall_t.Invalid;

            if (ioFailure || result.m_eResult != EResult.k_EResultOK)
            {
                StatusText = "创建 Steam 房间失败：" + (ioFailure ? "IO错误" : result.m_eResult.ToString());
                Plugin.Log.LogWarning("[SteamTransport] " + StatusText);
                IsActive = false;
                return;
            }

            _lobbyId = new CSteamID(result.m_ulSteamIDLobby);
            SteamMatchmaking.SetLobbyData(_lobbyId, LobbyKeyMod, ModTag);
            SteamMatchmaking.SetLobbyData(_lobbyId, LobbyKeyVersion, Plugin.PluginVersion);
            RoomCode = EncodeRoomCode(_lobbyId.m_SteamID);
            StatusText = "Steam 房间已创建，等待好友加入";
            _connectionDetail = "房间码：" + RoomCode;
            Plugin.Log.LogInfo("[SteamTransport] 大厅创建成功，房间码: " + RoomCode + " (LobbyID=" + _lobbyId + ")");
        }

        private void OnLobbyEnter(LobbyEnter_t result, bool ioFailure)
        {
            if (!IsActive) return;
            if (!IsHost && _lobbyId.IsValid() && _lobbyId.m_SteamID == result.m_ulSteamIDLobby && IsConnected) return;
            _pendingJoinCall = SteamAPICall_t.Invalid;

            if (ioFailure || result.m_EChatRoomEnterResponse != 1)
            {
                StatusText = "加入 Steam 房间失败 (code=" + result.m_EChatRoomEnterResponse + ")";
                Plugin.Log.LogWarning("[SteamTransport] " + StatusText);
                IsActive = false;
                return;
            }

            _lobbyId = new CSteamID(result.m_ulSteamIDLobby);
            RoomCode = EncodeRoomCode(_lobbyId.m_SteamID);
            Plugin.Log.LogInfo("[SteamTransport] 已进入大厅: " + _lobbyId + " (房间码=" + RoomCode + ")");

            if (!IsHost)
            {
                CSteamID owner = SteamMatchmaking.GetLobbyOwner(_lobbyId);
                if (owner.IsValid() && owner != SteamUser.GetSteamID())
                {
                    AttachPeer(owner);
                }
                else
                {
                    // Fallback: scan members
                    int n = SteamMatchmaking.GetNumLobbyMembers(_lobbyId);
                    CSteamID me = SteamUser.GetSteamID();
                    for (int i = 0; i < n; i++)
                    {
                        CSteamID m = SteamMatchmaking.GetLobbyMemberByIndex(_lobbyId, i);
                        if (m.IsValid() && m != me)
                        {
                            AttachPeer(m);
                            break;
                        }
                    }
                    if (!IsConnected) StatusText = "房间内未找到房主";
                }
            }
        }

        private void OnLobbyChatUpdate(LobbyChatUpdate_t callback)
        {
            if (!IsActive || !_lobbyId.IsValid() || callback.m_ulSteamIDLobby != _lobbyId.m_SteamID) return;

            CSteamID changedUser = new CSteamID(callback.m_ulSteamIDUserChanged);
            if (changedUser == SteamUser.GetSteamID()) return;

            uint stateChange = callback.m_rgfChatMemberStateChange;
            if ((stateChange & (uint)EChatMemberStateChange.k_EChatMemberStateChangeEntered) != 0)
            {
                if (IsHost && !_peerId.IsValid())
                {
                    AttachPeer(changedUser);
                }
            }
            else if ((stateChange & ((uint)EChatMemberStateChange.k_EChatMemberStateChangeLeft
                | (uint)EChatMemberStateChange.k_EChatMemberStateChangeDisconnected
                | (uint)EChatMemberStateChange.k_EChatMemberStateChangeKicked
                | (uint)EChatMemberStateChange.k_EChatMemberStateChangeBanned)) != 0)
            {
                if (changedUser == _peerId)
                {
                    if (IsHost)
                    {
                        try { SteamNetworking.CloseP2PSessionWithUser(_peerId); } catch { }
                        _peerId = CSteamID.Nil;
                        IsConnected = false;
                        PeerName = string.Empty;
                        StatusText = "好友已离开，大厅继续等待重连";
                        _connectionDetail = "房间码：" + RoomCode;
                        if (OnDisconnected != null) OnDisconnected("好友已离开房间");
                    }
                    else
                    {
                        DisconnectInternal(true, "房主已关闭房间");
                    }
                }
            }
        }

        private void OnGameLobbyJoinRequested(GameLobbyJoinRequested_t callback)
        {
            Plugin.Log.LogInfo("[SteamTransport] 收到 Steam 好友邀请加入请求: " + callback.m_steamIDLobby);
            if (OnExternalLobbyJoinRequested != null)
            {
                OnExternalLobbyJoinRequested(callback.m_steamIDLobby);
            }
            else
            {
                JoinLobby(callback.m_steamIDLobby);
            }
        }

        private void OnP2PSessionRequest(P2PSessionRequest_t request)
        {
            if (!IsActive) return;
            if (_peerId.IsValid() && request.m_steamIDRemote == _peerId)
            {
                SteamNetworking.AcceptP2PSessionWithUser(request.m_steamIDRemote);
                return;
            }

            if (_lobbyId.IsValid())
            {
                int count = SteamMatchmaking.GetNumLobbyMembers(_lobbyId);
                for (int i = 0; i < count; i++)
                {
                    if (SteamMatchmaking.GetLobbyMemberByIndex(_lobbyId, i) == request.m_steamIDRemote)
                    {
                        AttachPeer(request.m_steamIDRemote);
                        return;
                    }
                }
            }
        }

        private void OnP2PSessionConnectFail(P2PSessionConnectFail_t fail)
        {
            if (!IsActive || fail.m_steamIDRemote != _peerId) return;
            Plugin.Log.LogWarning("[SteamTransport] P2P 连接失败，错误码: " + fail.m_eP2PSessionError);
            _connectionDetail = "P2P 切换中(" + fail.m_eP2PSessionError + ")";
            SteamNetworking.AcceptP2PSessionWithUser(_peerId);
        }

        public static string EncodeRoomCode(ulong lobbyId)
        {
            if (lobbyId == 0) return string.Empty;
            char[] buf = new char[16];
            int idx = buf.Length;
            ulong val = lobbyId;
            while (val > 0)
            {
                buf[--idx] = Base36Chars[(int)(val % 36UL)];
                val /= 36UL;
            }
            return new string(buf, idx, buf.Length - idx);
        }

        public static bool TryDecodeRoomCode(string code, out ulong lobbyId)
        {
            lobbyId = 0;
            if (string.IsNullOrEmpty(code)) return false;
            string clean = code.Trim().Replace("-", "").Replace(" ", "").ToUpperInvariant();
            if (clean.Length < 4 || clean.Length > 20) return false;

            ulong numeric;
            if (ulong.TryParse(clean, out numeric) && numeric > 100000000UL)
            {
                lobbyId = numeric;
                return true;
            }

            ulong acc = 0;
            for (int i = 0; i < clean.Length; i++)
            {
                int digit = Base36Chars.IndexOf(clean[i]);
                if (digit < 0) return false;
                acc = acc * 36UL + (ulong)digit;
            }
            lobbyId = acc;
            return acc > 0;
        }

        public void Dispose()
        {
            DisconnectInternal(false, null);
        }
    }
}
