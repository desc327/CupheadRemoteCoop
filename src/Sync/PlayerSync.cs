using System;
using System.Reflection;
using CupheadRemoteCoop.Net;
using CupheadRemoteCoop.Session;
using HarmonyLib;
using UnityEngine;

namespace CupheadRemoteCoop.Sync
{
    /// <summary>
    /// Event-driven + 60Hz player state streaming and tight smooth drift reconciliation
    /// across Level (platform/boss), Plane (shmup), and Overworld Map scenes.
    /// </summary>
    public static class PlayerSync
    {
        private const byte SyncModeLevel = 0;
        private const byte SyncModePlane = 1;
        private const byte SyncModeMap = 2;

        private const float HeartbeatInterval = 1f / 60f;
        private const float MinEventPushInterval = 1f / 120f;

        private static readonly PacketWriter Writer = new PacketWriter(128);

        private static readonly FieldInfo LevelVelMgrField = AccessTools.Field(typeof(LevelPlayerMotor), "velocityManager");
        private static readonly FieldInfo VelMoveField;
        private static readonly FieldInfo VelYField;
        private static readonly FieldInfo PlanePosField = AccessTools.Field(typeof(PlanePlayerMotor), "pos");
        private static readonly FieldInfo PlaneVelField = AccessTools.Field(typeof(PlanePlayerMotor), "_velocity");
        private static readonly FieldInfo LevelCurWeaponField = AccessTools.Field(typeof(LevelPlayerWeaponManager), "currentWeapon");
        private static readonly MethodInfo LevelSwitchWeaponMethod = AccessTools.Method(typeof(LevelPlayerWeaponManager), "SwitchWeapon", new Type[] { typeof(Weapon) });
        private static readonly FieldInfo PlaneCurWeaponField = AccessTools.Field(typeof(PlanePlayerWeaponManager), "currentWeapon");
        private static readonly MethodInfo PlaneSwitchWeaponMethod = AccessTools.Method(typeof(PlanePlayerWeaponManager), "SwitchWeapon", new Type[] { typeof(Weapon) });
        private static readonly PropertyInfo SuperMeterProp = AccessTools.Property(typeof(PlayerStatsManager), "SuperMeter");

        private static uint _sendSeq;
        private static uint _lastRecvSeq;
        private static float _lastSendTime;

        private static bool _hasRemoteState;
        private static bool _loggedSceneSend;
        private static bool _loggedSceneRecv;
        private static byte _remoteMode;
        private static Vector2 _remotePos;
        private static Vector2 _remoteVel;
        private static sbyte _remoteFacingX;
        private static float _remoteRecvTime;
        private static int _remoteWeapon;
        private static float _remoteSuperMeter;
        private static byte _remoteHp;
        private static byte _remoteFlags;

        static PlayerSync()
        {
            Type vmType = typeof(LevelPlayerMotor).GetNestedType("VelocityManager", BindingFlags.Public | BindingFlags.NonPublic);
            if (vmType != null)
            {
                VelMoveField = vmType.GetField("move", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                VelYField = vmType.GetField("_y", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
        }

        /// <summary>
        /// Full session reset (ONLY called when connecting/disconnecting a session).
        /// </summary>
        public static void ResetSession()
        {
            _sendSeq = 0;
            _lastRecvSeq = 0;
            _lastSendTime = 0f;
            _hasRemoteState = false;
            _loggedSceneSend = false;
            _loggedSceneRecv = false;
        }

        /// <summary>
        /// Scene transition reset: clears stale remote position from previous scene
        /// WITHOUT resetting _sendSeq / _lastRecvSeq so packets are NEVER dropped after scene loads!
        /// </summary>
        public static void ResetForSceneChange()
        {
            _hasRemoteState = false;
            _loggedSceneSend = false;
            _loggedSceneRecv = false;
        }

        public static void Tick()
        {
            if (!CoopSession.IsOnlineReady) return;

            float now = Time.unscaledTime;
            float elapsed = now - _lastSendTime;
            bool hasEdgeDown = InputBridge.HasPendingSendEdgeDown;
            bool hasDirty = InputBridge.HasLocalInputDirty;

            // 1. Button press edges (Jump/Parry/Dash/Super/Shoot): 0ms immediate push with ZERO throttle!
            // 2. Other input changes (release/axis): push after MinEventPushInterval without losing dirty flag.
            // 3. Baseline heartbeat: 60Hz steady state stream.
            if (hasEdgeDown || (hasDirty && elapsed >= MinEventPushInterval) || elapsed >= HeartbeatInterval)
            {
                InputBridge.ConsumeLocalInputDirty();
                _lastSendTime = now;
                SendLocalPlayerState();
            }

            if (_hasRemoteState)
            {
                ReconcileRemotePlayer();
            }
        }

        private static void SendLocalPlayerState()
        {
            PlayerId localId = CoopSession.Instance.LocalPlayerId;
            InputBridge.InputSnapshot snap = InputBridge.LocalSnapshot;
            uint edgeDown = InputBridge.ConsumePendingSendEdgeDown();

            byte mode;
            Vector2 pos = Vector2.zero;
            Vector2 vel = Vector2.zero;
            sbyte facingX = 1;
            int weapon = -1;
            float superMeter = 0f;
            byte hp = 3;
            byte flags = 0;

            if (Map.Current != null && Map.Current.players != null)
            {
                int idx = localId == PlayerId.PlayerOne ? 0 : 1;
                if (idx >= Map.Current.players.Length || Map.Current.players[idx] == null) return;
                MapPlayerController mp = Map.Current.players[idx];
                mode = SyncModeMap;
                pos = mp.transform.position;
                vel = mp.Velocity;
                facingX = mp.transform.localScale.x < 0f ? (sbyte)-1 : (sbyte)1;
            }
            else if (Level.Current != null)
            {
                AbstractPlayerController apc = PlayerManager.GetPlayer(localId);
                if (apc == null) return;

                pos = apc.transform.position;
                facingX = apc.transform.localScale.x < 0f ? (sbyte)-1 : (sbyte)1;

                if (apc.stats != null)
                {
                    superMeter = apc.stats.SuperMeter;
                    hp = (byte)Mathf.Clamp(apc.stats.Health, 0, 255);
                }
                if (apc.IsDead) flags |= 1;

                LevelPlayerController lpc = apc as LevelPlayerController;
                PlanePlayerController ppc = apc as PlanePlayerController;

                if (lpc != null)
                {
                    mode = SyncModeLevel;
                    if (lpc.motor != null)
                    {
                        vel = ReadLevelVelocity(lpc.motor);
                        if (lpc.motor.Ducking) flags |= 2;
                        if (lpc.motor.Dashing) flags |= 4;
                        if (lpc.motor.Parrying) flags |= 8;
                        if (lpc.motor.GravityReversed) flags |= 16;
                    }
                    if (lpc.weaponManager != null && LevelCurWeaponField != null)
                    {
                        weapon = (int)(Weapon)LevelCurWeaponField.GetValue(lpc.weaponManager);
                    }
                }
                else if (ppc != null)
                {
                    mode = SyncModePlane;
                    if (ppc.motor != null && PlaneVelField != null)
                    {
                        vel = (Vector2)PlaneVelField.GetValue(ppc.motor);
                    }
                    if (ppc.Shrunk) flags |= 2;
                    if (ppc.Parrying) flags |= 8;
                    if (ppc.weaponManager != null && PlaneCurWeaponField != null)
                    {
                        weapon = (int)(Weapon)PlaneCurWeaponField.GetValue(ppc.weaponManager);
                    }
                }
                else
                {
                    mode = SyncModeLevel;
                }
            }
            else
            {
                return;
            }

            sbyte qAx = (sbyte)Mathf.Clamp(Mathf.RoundToInt(snap.AxisX * 127f), -127, 127);
            sbyte qAy = (sbyte)Mathf.Clamp(Mathf.RoundToInt(snap.AxisY * 127f), -127, 127);

            Writer.Begin(PacketType.PlayerState);
            Writer.WriteUInt32(++_sendSeq);
            Writer.WriteByte((byte)localId);
            Writer.WriteByte(mode);
            Writer.WriteSingle(pos.x);
            Writer.WriteSingle(pos.y);
            Writer.WriteSingle(vel.x);
            Writer.WriteSingle(vel.y);
            Writer.WriteSByte(facingX);
            Writer.WriteSByte(qAx);
            Writer.WriteSByte(qAy);
            Writer.WriteUInt32(snap.HeldMask);
            Writer.WriteUInt32(edgeDown);
            Writer.WriteInt32(weapon);
            Writer.WriteSingle(superMeter);
            Writer.WriteByte(hp);
            Writer.WriteByte(flags);
            CoopSession.Instance.SendWriter(Writer, false);

            if (!_loggedSceneSend)
            {
                _loggedSceneSend = true;
                Plugin.Log.LogInfo("[PlayerSync] 开始发送本机状态流: pid=" + localId + " mode=" + mode + " seq=" + _sendSeq);
            }
        }

        public static void HandleRemotePlayerState(ref PacketReader reader)
        {
            uint seq = reader.ReadUInt32();
            bool peerSeqReset = (seq <= 10u && _lastRecvSeq > 20u);
            if (!peerSeqReset && seq <= _lastRecvSeq && (_lastRecvSeq - seq) < 100000u)
            {
                return;
            }
            _lastRecvSeq = seq;

            byte pid = reader.ReadByte();
            _remoteMode = reader.ReadByte();
            float x = reader.ReadSingle();
            float y = reader.ReadSingle();
            float vx = reader.ReadSingle();
            float vy = reader.ReadSingle();
            _remoteFacingX = reader.ReadSByte();
            float ax = reader.ReadSByte() / 127f;
            float ay = reader.ReadSByte() / 127f;
            uint heldMask = reader.ReadUInt32();
            uint edgeDownMask = reader.ReadUInt32();
            _remoteWeapon = reader.ReadInt32();
            _remoteSuperMeter = reader.ReadSingle();
            _remoteHp = reader.ReadByte();
            _remoteFlags = reader.ReadByte();

            _remotePos = new Vector2(x, y);
            _remoteVel = new Vector2(vx, vy);
            _remoteRecvTime = Time.unscaledTime;
            _hasRemoteState = true;

            if (!_loggedSceneRecv)
            {
                _loggedSceneRecv = true;
                Plugin.Log.LogInfo("[PlayerSync] 已收到对端状态流: pid=" + (PlayerId)pid + " mode=" + _remoteMode + " seq=" + seq + " pos=(" + x.ToString("F1") + "," + y.ToString("F1") + ")");
            }

            InputBridge.ApplyRemoteInput(heldMask, edgeDownMask, ax, ay);
        }

        private static void ReconcileRemotePlayer()
        {
            PlayerId remoteId = CoopSession.Instance.RemotePlayerId;
            float age = Mathf.Clamp(Time.unscaledTime - _remoteRecvTime, 0f, 0.05f);
            float dt = Time.unscaledDeltaTime;

            if (_remoteMode == SyncModeMap && Map.Current != null && Map.Current.players != null)
            {
                int idx = remoteId == PlayerId.PlayerOne ? 0 : 1;
                if (idx >= Map.Current.players.Length || Map.Current.players[idx] == null) return;
                MapPlayerController mp = Map.Current.players[idx];
                Vector3 cur = mp.transform.position;
                Vector2 predicted = _remotePos + _remoteVel * Mathf.Min(age, 0.025f);
                Vector3 target = new Vector3(predicted.x, predicted.y, cur.z);
                float dist = Vector2.Distance(new Vector2(cur.x, cur.y), predicted);

                if (dist > 1.8f)
                {
                    mp.transform.position = target;
                }
                else if (dist > 0.04f)
                {
                    float t = 1f - Mathf.Exp(-22f * dt);
                    mp.transform.position = Vector3.Lerp(cur, target, t);
                }
                return;
            }

            if (Level.Current == null) return;
            AbstractPlayerController apc = PlayerManager.GetPlayer(remoteId);
            if (apc == null || apc.IsDead) return;

            if (apc.stats != null && SuperMeterProp != null)
            {
                if (Mathf.Abs(apc.stats.SuperMeter - _remoteSuperMeter) > 2f)
                {
                    try { SuperMeterProp.SetValue(apc.stats, _remoteSuperMeter, null); } catch { }
                }
            }

            float lead = Mathf.Min(age + (CoopSession.Instance.RttMs * 0.00035f), 0.045f);
            Vector2 target2D = _remotePos + _remoteVel * lead;
            bool isCrispAction = (_remoteFlags & (4 | 8)) != 0; // Dashing or Parrying

            LevelPlayerController lpc = apc as LevelPlayerController;
            PlanePlayerController ppc = apc as PlanePlayerController;

            if (lpc != null && _remoteMode == SyncModeLevel)
            {
                Vector3 cur = lpc.transform.position;
                float dist = Vector2.Distance(new Vector2(cur.x, cur.y), target2D);

                if (dist > 220f)
                {
                    lpc.transform.position = new Vector3(target2D.x, target2D.y, cur.z);
                }
                else if (dist > 3f)
                {
                    float pull = isCrispAction ? 36f : ((dist > 60f) ? 30f : 22f);
                    float t = 1f - Mathf.Exp(-pull * dt);
                    lpc.transform.position = new Vector3(
                        Mathf.Lerp(cur.x, target2D.x, t),
                        Mathf.Lerp(cur.y, target2D.y, t),
                        cur.z);
                }

                // Reconcile facing direction cleanly
                if (_remoteFacingX != 0)
                {
                    Vector3 sc = lpc.transform.localScale;
                    if (Mathf.Sign(sc.x) != Mathf.Sign(_remoteFacingX))
                    {
                        sc.x = Mathf.Abs(sc.x) * (_remoteFacingX < 0 ? -1f : 1f);
                        lpc.transform.localScale = sc;
                    }
                }

                if (_remoteWeapon >= 0 && lpc.weaponManager != null && LevelCurWeaponField != null && LevelSwitchWeaponMethod != null)
                {
                    Weapon curW = (Weapon)LevelCurWeaponField.GetValue(lpc.weaponManager);
                    Weapon remW = (Weapon)_remoteWeapon;
                    if (curW != remW)
                    {
                        try { LevelSwitchWeaponMethod.Invoke(lpc.weaponManager, new object[] { remW }); } catch { }
                    }
                }
            }
            else if (ppc != null && _remoteMode == SyncModePlane)
            {
                Vector3 cur = ppc.transform.position;
                float dist = Vector2.Distance(new Vector2(cur.x, cur.y), target2D);
                Vector2 nextPos = new Vector2(cur.x, cur.y);

                if (dist > 200f)
                {
                    nextPos = target2D;
                }
                else if (dist > 4f)
                {
                    float t = 1f - Mathf.Exp(-24f * dt);
                    nextPos = Vector2.Lerp(nextPos, target2D, t);
                }

                if (dist > 4f)
                {
                    ppc.transform.position = new Vector3(nextPos.x, nextPos.y, cur.z);
                    if (ppc.motor != null && PlanePosField != null)
                    {
                        PlanePosField.SetValue(ppc.motor, nextPos);
                    }
                }

                if (_remoteWeapon >= 0 && ppc.weaponManager != null && PlaneCurWeaponField != null && PlaneSwitchWeaponMethod != null)
                {
                    Weapon curW = (Weapon)PlaneCurWeaponField.GetValue(ppc.weaponManager);
                    Weapon remW = (Weapon)_remoteWeapon;
                    if (curW != remW)
                    {
                        try { PlaneSwitchWeaponMethod.Invoke(ppc.weaponManager, new object[] { remW }); } catch { }
                    }
                }
            }
        }

        private static Vector2 ReadLevelVelocity(LevelPlayerMotor motor)
        {
            if (motor == null || LevelVelMgrField == null || VelMoveField == null || VelYField == null)
            {
                return Vector2.zero;
            }
            try
            {
                object vm = LevelVelMgrField.GetValue(motor);
                if (vm == null) return Vector2.zero;
                float vx = (float)VelMoveField.GetValue(vm);
                float vy = (float)VelYField.GetValue(vm);
                return new Vector2(vx, vy);
            }
            catch
            {
                return Vector2.zero;
            }
        }
    }
}
