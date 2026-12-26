using System;
using System.Collections.Generic;
using System.Reflection;
using CupheadRemoteCoop.Net;
using CupheadRemoteCoop.Session;
using HarmonyLib;
using UnityEngine;

namespace CupheadRemoteCoop.Sync
{
    /// <summary>
    /// Handles fair local-authority hit detection, ghost floating & parry revive sync,
    /// generic authoritative Boss HP/phase/pattern alignment across ALL bosses & DLC,
    /// and Win/Lose/Pause synchronization.
    /// </summary>
    public static class CombatSync
    {
        private const float BossSyncInterval = 0.05f;     // 20Hz authoritative Boss HP, phase & pattern cursor
        private const float GhostSyncInterval = 1f / 60f; // 60Hz dead ghost position for crisp parry-revive alignment

        private static readonly PacketWriter Writer = new PacketWriter(128);

        // Active Boss AbstractLevelProperties reflection cache
        private static object _bossProps;
        private static PropertyInfo _bossCurrentHpProp;
        private static PropertyInfo _bossCurrentStateProp;
        private static FieldInfo _bossTotalHpField;
        private static FieldInfo _bossStateIndexField;
        private static MethodInfo _bossDealDamageMethod;
        private static MethodInfo _bossWinInstantlyMethod;
        private static FieldInfo _statePatternIndexField;

        private static readonly Dictionary<PlayerId, PlayerDeathEffect> ActiveGhosts = new Dictionary<PlayerId, PlayerDeathEffect>();
        private static readonly FieldInfo GhostPlayerIdField = AccessTools.Field(typeof(PlayerDeathEffect), "playerId");
        private static readonly MethodInfo GhostOnParrySwitchMethod = AccessTools.Method(typeof(PlayerDeathEffect), "OnParrySwitch");
        private static readonly MethodInfo StatsTakeDamageMethod = AccessTools.Method(typeof(PlayerStatsManager), "TakeDamage");
        private static readonly MethodInfo StatsOnPlayerDeathMethod = AccessTools.Method(typeof(PlayerStatsManager), "OnStatsDeath");
        private static readonly PropertyInfo StatsHealthProp = AccessTools.Property(typeof(PlayerStatsManager), "Health");
        private static readonly MethodInfo LevelOnLoseMethod = AccessTools.Method(typeof(Level), "_OnLose");
        private static readonly MethodInfo LevelOnWinMethod = AccessTools.Method(typeof(Level), "zHack_OnWin");

        internal static bool IsApplyingRemoteDamage;
        internal static bool IsApplyingRemoteRevive;
        internal static bool IsApplyingRemoteOutcome;
        internal static bool IsApplyingRemotePause;

        private static float _lastBossSyncTime;
        private static float _lastGhostSyncTime;
        private static bool _hasAuthoritativeBossHp;
        private static float _authBossHp;
        private static int _authBossStateIndex;
        private static int _authPatternIndex;
        private static bool _remoteWinApplied;

        public static void Reset()
        {
            _bossProps = null;
            _bossCurrentHpProp = null;
            _bossCurrentStateProp = null;
            _bossTotalHpField = null;
            _bossStateIndexField = null;
            _bossDealDamageMethod = null;
            _bossWinInstantlyMethod = null;
            _statePatternIndexField = null;
            ActiveGhosts.Clear();
            IsApplyingRemoteDamage = false;
            IsApplyingRemoteRevive = false;
            IsApplyingRemoteOutcome = false;
            IsApplyingRemotePause = false;
            _hasAuthoritativeBossHp = false;
            _remoteWinApplied = false;
            _lastBossSyncTime = 0f;
            _lastGhostSyncTime = 0f;
        }

        public static void OnLevelStarted(Level level)
        {
            Reset();
            if (level == null) return;
            TryBindBossProperties(level);
        }

        public static void TryBindBossProperties(Level level)
        {
            if (level == null || _bossProps != null) return;

            Type t = level.GetType();
            while (t != null && t != typeof(MonoBehaviour))
            {
                FieldInfo[] fields = t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                for (int i = 0; i < fields.Length; i++)
                {
                    Type ft = fields[i].FieldType;
                    if (InheritsFromGeneric(ft, "AbstractLevelProperties`3"))
                    {
                        object val = fields[i].GetValue(level);
                        if (val != null)
                        {
                            BindBossPropertiesObject(val);
                            return;
                        }
                    }
                }
                t = t.BaseType;
            }
        }

        private static void BindBossPropertiesObject(object propsObj)
        {
            Type pt = propsObj.GetType();
            _bossProps = propsObj;
            _bossCurrentHpProp = pt.GetProperty("CurrentHealth", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            _bossCurrentStateProp = pt.GetProperty("CurrentState", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            _bossTotalHpField = pt.GetField("TotalHealth", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            _bossStateIndexField = AccessTools.Field(pt, "stateIndex");
            _bossDealDamageMethod = pt.GetMethod("DealDamage", BindingFlags.Public | BindingFlags.Instance, null, new Type[] { typeof(float) }, null);
            _bossWinInstantlyMethod = pt.GetMethod("WinInstantly", BindingFlags.Public | BindingFlags.Instance);

            if (_bossCurrentStateProp != null)
            {
                _statePatternIndexField = AccessTools.Field(_bossCurrentStateProp.PropertyType, "patternIndex");
            }

            Plugin.Log.LogInfo("[CombatSync] 已自动挂载 Boss 权威同步组件: " + pt.FullName);
        }

        private static bool InheritsFromGeneric(Type type, string genericBaseName)
        {
            Type cur = type;
            while (cur != null && cur != typeof(object))
            {
                if (cur.IsGenericType && cur.GetGenericTypeDefinition().Name == genericBaseName)
                {
                    return true;
                }
                cur = cur.BaseType;
            }
            return false;
        }

        public static void Tick()
        {
            if (!CoopSession.IsOnlineReady || Level.Current == null) return;

            if (_bossProps == null)
            {
                TryBindBossProperties(Level.Current);
            }

            float now = Time.unscaledTime;

            if (CoopSession.IsHostOnline && _bossProps != null && now - _lastBossSyncTime >= BossSyncInterval)
            {
                _lastBossSyncTime = now;
                SendBossState();
            }

            if (CoopSession.IsGuestOnline && _bossProps != null && _hasAuthoritativeBossHp)
            {
                ReconcileGuestBossHp();
            }

            PlayerId localId = CoopSession.Instance.LocalPlayerId;
            PlayerDeathEffect localGhost;
            if (ActiveGhosts.TryGetValue(localId, out localGhost) && localGhost != null)
            {
                if (now - _lastGhostSyncTime >= GhostSyncInterval)
                {
                    _lastGhostSyncTime = now;
                    Vector3 gp = localGhost.transform.position;
                    Writer.Begin(PacketType.GhostState);
                    Writer.WriteByte((byte)localId);
                    Writer.WriteSingle(gp.x);
                    Writer.WriteSingle(gp.y);
                    CoopSession.Instance.SendWriter(Writer, false);
                }
            }
        }

        private static void SendBossState()
        {
            if (_bossProps == null || _bossCurrentHpProp == null || _bossTotalHpField == null) return;
            try
            {
                float curHp = (float)_bossCurrentHpProp.GetValue(_bossProps, null);
                float totalHp = (float)_bossTotalHpField.GetValue(_bossProps);
                int stateIdx = _bossStateIndexField != null ? (int)_bossStateIndexField.GetValue(_bossProps) : 0;
                int patternIdx = 0;

                if (_bossCurrentStateProp != null && _statePatternIndexField != null)
                {
                    object curState = _bossCurrentStateProp.GetValue(_bossProps, null);
                    if (curState != null) patternIdx = (int)_statePatternIndexField.GetValue(curState);
                }

                Writer.Begin(PacketType.BossState);
                Writer.WriteSingle(curHp);
                Writer.WriteSingle(totalHp);
                Writer.WriteInt32(stateIdx);
                Writer.WriteInt32(patternIdx);
                Writer.WriteSingle(Level.Current != null ? Level.Current.LevelTime : 0f);
                CoopSession.Instance.SendWriter(Writer, false);
            }
            catch { }
        }

        public static void HandleRemoteBossState(ref PacketReader reader)
        {
            if (!CoopSession.IsGuestOnline) return;
            _authBossHp = reader.ReadSingle();
            reader.ReadSingle(); // totalHp
            _authBossStateIndex = reader.ReadInt32();
            _authPatternIndex = reader.ReadInt32();
            reader.ReadSingle(); // levelTime
            _hasAuthoritativeBossHp = true;
            ReconcileGuestBossHp();
        }

        private static void ReconcileGuestBossHp()
        {
            if (_bossProps == null || _bossCurrentHpProp == null || _bossDealDamageMethod == null) return;
            if (Level.Current == null || Level.Current.Ending) return;

            try
            {
                float localHp = (float)_bossCurrentHpProp.GetValue(_bossProps, null);
                if (_authBossHp <= 0f)
                {
                    if (!_remoteWinApplied && _bossWinInstantlyMethod != null)
                    {
                        _remoteWinApplied = true;
                        IsApplyingRemoteOutcome = true;
                        try { _bossWinInstantlyMethod.Invoke(_bossProps, null); }
                        finally { IsApplyingRemoteOutcome = false; }
                    }
                    return;
                }

                float desiredHp = Mathf.Max(1f, _authBossHp);
                float diff = localHp - desiredHp;

                if (diff > 1.0f)
                {
                    _bossDealDamageMethod.Invoke(_bossProps, new object[] { diff });
                }
                else if (diff < -1.0f)
                {
                    _bossCurrentHpProp.SetValue(_bossProps, desiredHp, null);
                }

                // Keep pattern cursor aligned within same Boss phase so Guest picks identical next attacks
                if (_bossStateIndexField != null && _bossCurrentStateProp != null && _statePatternIndexField != null)
                {
                    int localStateIdx = (int)_bossStateIndexField.GetValue(_bossProps);
                    if (localStateIdx == _authBossStateIndex)
                    {
                        object curState = _bossCurrentStateProp.GetValue(_bossProps, null);
                        if (curState != null)
                        {
                            int localPatIdx = (int)_statePatternIndexField.GetValue(curState);
                            if (localPatIdx != _authPatternIndex)
                            {
                                _statePatternIndexField.SetValue(curState, _authPatternIndex);
                            }
                        }
                    }
                }
            }
            catch { }
        }

        public static void SendLocalPlayerDamage(PlayerStatsManager stats)
        {
            if (!CoopSession.IsOnlineReady || stats == null || stats.basePlayer == null) return;
            if (stats.basePlayer.id != CoopSession.Instance.LocalPlayerId) return;

            Vector3 pos = stats.basePlayer.transform.position;
            Writer.Begin(PacketType.PlayerDamage);
            Writer.WriteByte((byte)stats.basePlayer.id);
            Writer.WriteByte((byte)Mathf.Clamp(stats.Health, 0, 255));
            Writer.WriteByte((byte)Mathf.Clamp(stats.HealthMax, 1, 255));
            Writer.WriteBool(stats.Health <= 0);
            Writer.WriteSingle(pos.x);
            Writer.WriteSingle(pos.y);
            CoopSession.Instance.SendWriter(Writer, true);
        }

        public static void HandleRemotePlayerDamage(ref PacketReader reader)
        {
            if (!CoopSession.IsOnlineReady || Level.Current == null) return;

            PlayerId targetId = (PlayerId)reader.ReadByte();
            int newHealth = reader.ReadByte();
            reader.ReadByte(); // maxHealth
            bool killed = reader.ReadBool();
            float x = reader.ReadSingle();
            float y = reader.ReadSingle();

            if (targetId == CoopSession.Instance.LocalPlayerId) return;

            AbstractPlayerController apc = PlayerManager.GetPlayer(targetId);
            if (apc == null || apc.stats == null) return;

            IsApplyingRemoteDamage = true;
            try
            {
                Vector3 cur = apc.transform.position;
                apc.transform.position = new Vector3(x, y, cur.z);

                if (killed && !apc.IsDead)
                {
                    if (StatsHealthProp != null) StatsHealthProp.SetValue(apc.stats, 1, null);
                    if (StatsTakeDamageMethod != null) StatsTakeDamageMethod.Invoke(apc.stats, null);
                    if (!apc.IsDead && StatsOnPlayerDeathMethod != null)
                    {
                        if (StatsHealthProp != null) StatsHealthProp.SetValue(apc.stats, 0, null);
                        StatsOnPlayerDeathMethod.Invoke(apc.stats, null);
                    }
                }
                else if (!killed)
                {
                    if (apc.stats.Health > newHealth)
                    {
                        if (StatsHealthProp != null) StatsHealthProp.SetValue(apc.stats, newHealth + 1, null);
                        if (StatsTakeDamageMethod != null) StatsTakeDamageMethod.Invoke(apc.stats, null);
                    }
                    if (apc.stats.Health != newHealth)
                    {
                        apc.stats.SetHealth(newHealth);
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[CombatSync] 同步远端受击异常: " + ex.Message);
            }
            finally
            {
                IsApplyingRemoteDamage = false;
            }
        }

        public static void RegisterGhost(PlayerDeathEffect ghost)
        {
            if (ghost == null || GhostPlayerIdField == null) return;
            PlayerId pid = (PlayerId)GhostPlayerIdField.GetValue(ghost);
            ActiveGhosts[pid] = ghost;
        }

        public static void UnregisterGhost(PlayerDeathEffect ghost)
        {
            if (ghost == null || GhostPlayerIdField == null) return;
            PlayerId pid = (PlayerId)GhostPlayerIdField.GetValue(ghost);
            PlayerDeathEffect current;
            if (ActiveGhosts.TryGetValue(pid, out current) && current == ghost)
            {
                ActiveGhosts.Remove(pid);
            }
        }

        public static void HandleRemoteGhostState(ref PacketReader reader)
        {
            PlayerId pid = (PlayerId)reader.ReadByte();
            float x = reader.ReadSingle();
            float y = reader.ReadSingle();
            if (pid == CoopSession.Instance.LocalPlayerId) return;

            PlayerDeathEffect ghost;
            if (ActiveGhosts.TryGetValue(pid, out ghost) && ghost != null)
            {
                Vector3 cur = ghost.transform.position;
                Vector3 target = new Vector3(x, y, cur.z);
                float dist = Vector2.Distance(new Vector2(cur.x, cur.y), new Vector2(x, y));
                ghost.transform.position = dist > 60f ? target : Vector3.Lerp(cur, target, 0.78f);
            }
        }

        public static void SendPlayerRevive(PlayerDeathEffect ghost)
        {
            if (!CoopSession.IsOnlineReady || ghost == null || GhostPlayerIdField == null) return;
            PlayerId pid = (PlayerId)GhostPlayerIdField.GetValue(ghost);
            Vector3 gp = ghost.transform.position;

            Writer.Begin(PacketType.PlayerRevive);
            Writer.WriteByte((byte)pid);
            Writer.WriteSingle(gp.x);
            Writer.WriteSingle(gp.y);
            CoopSession.Instance.SendWriter(Writer, true);
        }

        public static void HandleRemotePlayerRevive(ref PacketReader reader)
        {
            if (!CoopSession.IsOnlineReady) return;
            PlayerId pid = (PlayerId)reader.ReadByte();
            float x = reader.ReadSingle();
            float y = reader.ReadSingle();

            PlayerDeathEffect ghost;
            if (ActiveGhosts.TryGetValue(pid, out ghost) && ghost != null && GhostOnParrySwitchMethod != null)
            {
                IsApplyingRemoteRevive = true;
                try
                {
                    Vector3 cur = ghost.transform.position;
                    ghost.transform.position = new Vector3(x, y, cur.z);
                    GhostOnParrySwitchMethod.Invoke(ghost, null);
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning("[CombatSync] 同步幽灵复活失败: " + ex.Message);
                }
                finally
                {
                    IsApplyingRemoteRevive = false;
                }
            }
        }

        public static void BroadcastLevelOutcome(LevelOutcomeType outcome)
        {
            if (!CoopSession.IsHostOnline) return;
            Writer.Begin(PacketType.LevelOutcome);
            Writer.WriteByte((byte)outcome);
            CoopSession.Instance.SendWriter(Writer, true);
        }

        public static void HandleRemoteLevelOutcome(ref PacketReader reader)
        {
            if (!CoopSession.IsGuestOnline || Level.Current == null) return;
            LevelOutcomeType outcome = (LevelOutcomeType)reader.ReadByte();

            IsApplyingRemoteOutcome = true;
            try
            {
                if (outcome == LevelOutcomeType.Win && !_remoteWinApplied && !Level.Current.Ending)
                {
                    _remoteWinApplied = true;
                    if (_bossProps != null && _bossWinInstantlyMethod != null)
                    {
                        _bossWinInstantlyMethod.Invoke(_bossProps, null);
                    }
                    else if (LevelOnWinMethod != null)
                    {
                        LevelOnWinMethod.Invoke(Level.Current, null);
                    }
                }
                else if (outcome == LevelOutcomeType.Lose && !Level.Current.Ending)
                {
                    if (LevelOnLoseMethod != null)
                    {
                        LevelOnLoseMethod.Invoke(Level.Current, null);
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[CombatSync] 同步关卡结局异常: " + ex.Message);
            }
            finally
            {
                IsApplyingRemoteOutcome = false;
            }
        }

        public static void BroadcastPause(bool paused)
        {
            // Only sync Pause inside actual battle levels; NEVER freeze peer when opening MapEquipUI on Overworld Map!
            if (!CoopSession.IsHostOnline || IsApplyingRemotePause || Level.Current == null) return;
            Writer.Begin(PacketType.PauseSync);
            Writer.WriteBool(paused);
            CoopSession.Instance.SendWriter(Writer, true);
        }

        public static void HandleRemotePauseSync(ref PacketReader reader)
        {
            bool paused = reader.ReadBool();
            if (!CoopSession.IsGuestOnline || Level.Current == null) return;

            IsApplyingRemotePause = true;
            try
            {
                if (paused && PauseManager.state != PauseManager.State.Paused)
                {
                    PauseManager.Pause();
                }
                else if (!paused && PauseManager.state == PauseManager.State.Paused)
                {
                    PauseManager.Unpause();
                }
            }
            catch { }
            finally
            {
                IsApplyingRemotePause = false;
            }
        }
    }

    [HarmonyPatch(typeof(PlayerDamageReceiver), "TakeDamage")]
    internal static class Patch_PlayerDamageReceiver_TakeDamage
    {
        private static readonly FieldInfo PlayerField = AccessTools.Field(typeof(PlayerDamageReceiver), "player");

        private static bool Prefix(PlayerDamageReceiver __instance)
        {
            if (!CoopSession.IsOnlineReady || CombatSync.IsApplyingRemoteDamage) return true;
            if (PlayerField == null) return true;

            AbstractPlayerController apc = PlayerField.GetValue(__instance) as AbstractPlayerController;
            if (apc != null && apc.id == CoopSession.Instance.RemotePlayerId)
            {
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(PlayerStatsManager), "TakeDamage")]
    internal static class Patch_PlayerStatsManager_TakeDamage
    {
        private static void Prefix(PlayerStatsManager __instance, out int __state)
        {
            __state = __instance != null ? __instance.Health : -1;
        }

        private static void Postfix(PlayerStatsManager __instance, int __state)
        {
            if (!CoopSession.IsOnlineReady || CombatSync.IsApplyingRemoteDamage) return;
            if (__instance == null || __instance.basePlayer == null) return;
            if (__instance.basePlayer.id != CoopSession.Instance.LocalPlayerId) return;

            if (__instance.Health != __state)
            {
                CombatSync.SendLocalPlayerDamage(__instance);
            }
        }
    }

    [HarmonyPatch(typeof(PlayerDeathEffect), "Init")]
    internal static class Patch_PlayerDeathEffect_Init
    {
        private static void Postfix(PlayerDeathEffect __instance)
        {
            if (CoopSession.IsOnlineReady)
            {
                CombatSync.RegisterGhost(__instance);
            }
        }
    }

    [HarmonyPatch(typeof(PlayerDeathEffect), "OnDestroy")]
    internal static class Patch_PlayerDeathEffect_OnDestroy
    {
        private static void Prefix(PlayerDeathEffect __instance)
        {
            CombatSync.UnregisterGhost(__instance);
        }
    }

    [HarmonyPatch(typeof(PlayerDeathEffect), "OnParrySwitch")]
    internal static class Patch_PlayerDeathEffect_OnParrySwitch
    {
        private static void Prefix(PlayerDeathEffect __instance)
        {
            if (!CoopSession.IsOnlineReady || CombatSync.IsApplyingRemoteRevive) return;
            CombatSync.SendPlayerRevive(__instance);
        }
    }

    [HarmonyPatch(typeof(Level), "PartialInit")]
    internal static class Patch_Level_PartialInit
    {
        private static void Postfix(Level __instance)
        {
            if (CoopSession.IsOnlineReady)
            {
                CombatSync.TryBindBossProperties(__instance);
            }
        }
    }

    [HarmonyPatch(typeof(Level), "zHack_OnWin")]
    internal static class Patch_Level_OnWin
    {
        private static bool Prefix()
        {
            if (!CoopSession.IsOnlineReady || CombatSync.IsApplyingRemoteOutcome) return true;
            if (CoopSession.IsGuestOnline) return false;

            CombatSync.BroadcastLevelOutcome(LevelOutcomeType.Win);
            return true;
        }
    }

    [HarmonyPatch(typeof(Level), "_OnLose")]
    internal static class Patch_Level_OnLose
    {
        private static void Prefix()
        {
            if (CoopSession.IsHostOnline && !CombatSync.IsApplyingRemoteOutcome)
            {
                CombatSync.BroadcastLevelOutcome(LevelOutcomeType.Lose);
            }
        }
    }

    /// <summary>
    /// ONLY sync real Pause Menu open/close (AbstractPauseGUI.PauseGameplay / UnpauseGameplay),
    /// NEVER hook PauseManager.Pause/Unpause globally!
    /// Cuphead's Parry hitstop (AbstractParryEffect.hit_cr) and Supers call PauseManager.Pause/Unpause
    /// internally for 0.185s; broadcasting PauseSync on those caused double hitstop freezes and
    /// severe parry lag whenever either or both players parried.
    /// </summary>
    [HarmonyPatch(typeof(AbstractPauseGUI), "PauseGameplay")]
    internal static class Patch_AbstractPauseGUI_PauseGameplay
    {
        private static void Postfix(AbstractPauseGUI __instance)
        {
            if (CoopSession.IsHostOnline && !CombatSync.IsApplyingRemotePause && Level.Current != null && !(__instance is AbstractEquipUI))
            {
                CombatSync.BroadcastPause(true);
            }
        }
    }

    [HarmonyPatch(typeof(AbstractPauseGUI), "UnpauseGameplay")]
    internal static class Patch_AbstractPauseGUI_UnpauseGameplay
    {
        private static void Postfix(AbstractPauseGUI __instance)
        {
            if (CoopSession.IsHostOnline && !CombatSync.IsApplyingRemotePause && Level.Current != null && !(__instance is AbstractEquipUI))
            {
                CombatSync.BroadcastPause(false);
            }
        }
    }
}
