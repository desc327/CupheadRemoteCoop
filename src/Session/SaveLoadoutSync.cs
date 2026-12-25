using System;
using System.Reflection;
using CupheadRemoteCoop.Net;
using CupheadRemoteCoop.Sync;
using HarmonyLib;
using UnityEngine;

namespace CupheadRemoteCoop.Session
{
    /// <summary>
    /// Synchronizes Host's save progress (GZip-compressed for VPN MTU reliability)
    /// and both players' independent loadouts while protecting Guest's personal save.
    /// </summary>
    public static class SaveLoadoutSync
    {
        private static readonly FieldInfo SaveFilesField = AccessTools.Field(typeof(PlayerData), "_saveFiles");
        private static readonly PacketWriter Writer = new PacketWriter(8192);

        private static PlayerData _guestBackupData;
        private static int _guestBackupSlot = -1;
        private static bool _hasGuestBackup;

        private static int _lastLocalLoadoutHash;
        private static float _lastPollTime;

        public static void BackupGuestSaveIfNeeded()
        {
            if (_hasGuestBackup || !PlayerData.Initialized || SaveFilesField == null) return;
            try
            {
                PlayerData[] files = SaveFilesField.GetValue(null) as PlayerData[];
                int slot = PlayerData.CurrentSaveFileIndex;
                if (files != null && slot >= 0 && slot < files.Length && files[slot] != null)
                {
                    string json = JsonUtility.ToJson(files[slot]);
                    _guestBackupData = JsonUtility.FromJson<PlayerData>(json);
                    _guestBackupSlot = slot;
                    _hasGuestBackup = true;
                    Plugin.Log.LogInfo("[SaveSync] 已备份客机槽位 " + slot + " 存档，联机期间禁止覆盖客机本地存档");
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[SaveSync] 客机存档备份失败: " + ex.Message);
            }
        }

        public static void RestoreGuestBackupSave()
        {
            if (!_hasGuestBackup || SaveFilesField == null) return;
            try
            {
                PlayerData[] files = SaveFilesField.GetValue(null) as PlayerData[];
                if (files != null && _guestBackupSlot >= 0 && _guestBackupSlot < files.Length && _guestBackupData != null)
                {
                    files[_guestBackupSlot] = _guestBackupData;
                    Plugin.Log.LogInfo("[SaveSync] 已还原客机原始存档槽位 " + _guestBackupSlot);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[SaveSync] 还原客机存档失败: " + ex.Message);
            }
            finally
            {
                _guestBackupData = null;
                _guestBackupSlot = -1;
                _hasGuestBackup = false;
            }
        }

        public static string CaptureCurrentSaveJson()
        {
            if (!PlayerData.Initialized || PlayerData.Data == null) return string.Empty;
            try
            {
                try { PlayerData.Data.dialoguerState = Dialoguer.GetGlobalVariablesState(); } catch { }
                return JsonUtility.ToJson(PlayerData.Data);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[SaveSync] 序列化存档失败: " + ex.Message);
                return string.Empty;
            }
        }

        public static void ApplyHostSaveJson(string json, bool player1IsMugman)
        {
            if (string.IsNullOrEmpty(json) || !PlayerData.Initialized || SaveFilesField == null) return;
            try
            {
                BackupGuestSaveIfNeeded();
                PlayerData parsed = JsonUtility.FromJson<PlayerData>(json);
                if (parsed == null) return;

                PlayerData[] files = SaveFilesField.GetValue(null) as PlayerData[];
                int slot = PlayerData.CurrentSaveFileIndex;
                if (files != null && slot >= 0 && slot < files.Length)
                {
                    files[slot] = parsed;
                    PlayerData.inGame = true;
                    PlayerManager.player1IsMugman = player1IsMugman;
                    MirrorUnlocksToPlayerTwo(parsed);
                    if (!string.IsNullOrEmpty(parsed.dialoguerState))
                    {
                        try { Dialoguer.SetGlobalVariablesState(parsed.dialoguerState); } catch { }
                    }
                    _lastLocalLoadoutHash = ComputeLoadoutHash(PlayerId.PlayerTwo);
                    Plugin.Log.LogInfo("[SaveSync] 客机已同步房主存档（解压长度=" + json.Length + " chars）");
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("[SaveSync] 应用房主存档失败: " + ex);
            }
        }

        /// <summary>
        /// Ensures PlayerTwo has every weapon/super/charm unlocked that PlayerOne owns so 2P can always equip freely.
        /// </summary>
        public static void MirrorUnlocksToPlayerTwo(PlayerData data)
        {
            if (data == null) return;
            try
            {
                foreach (Weapon w in Enum.GetValues(typeof(Weapon)))
                {
                    if (w != Weapon.None && data.IsUnlocked(PlayerId.PlayerOne, w) && !data.IsUnlocked(PlayerId.PlayerTwo, w))
                    {
                        data.Gift(PlayerId.PlayerTwo, w);
                    }
                }
                foreach (Super s in Enum.GetValues(typeof(Super)))
                {
                    if (s != Super.None && data.IsUnlocked(PlayerId.PlayerOne, s) && !data.IsUnlocked(PlayerId.PlayerTwo, s))
                    {
                        data.Gift(PlayerId.PlayerTwo, s);
                    }
                }
                foreach (Charm c in Enum.GetValues(typeof(Charm)))
                {
                    if (c != Charm.None && data.IsUnlocked(PlayerId.PlayerOne, c) && !data.IsUnlocked(PlayerId.PlayerTwo, c))
                    {
                        data.Gift(PlayerId.PlayerTwo, c);
                    }
                }
            }
            catch { }
        }

        public static void SendFullSaveAndSceneToGuest(bool triggerSceneLoad)
        {
            if (!CoopSession.IsHostOnline || !PlayerData.Initialized || PlayerData.Data == null) return;

            string json = CaptureCurrentSaveJson();
            if (string.IsNullOrEmpty(json)) return;

            string currentScene = SceneLoader.SceneName ?? string.Empty;
            int seed = SceneSync.CurrentLevelSeed != 0 ? SceneSync.CurrentLevelSeed : SceneSync.GenerateSeed();

            Writer.Begin(PacketType.SaveSync);
            Writer.WriteCompressedString(json);
            Writer.WriteBool(PlayerManager.player1IsMugman);
            Writer.WriteBool(triggerSceneLoad);
            Writer.WriteString(currentScene);
            Writer.WriteInt32((int)Level.CurrentMode);
            Writer.WriteInt32((int)SceneLoader.CurrentLevel);
            Writer.WriteInt32(seed);
            CoopSession.Instance.SendWriter(Writer, true);

            Plugin.Log.LogInfo("[SaveSync] 已向客机推送压缩存档 (" + Writer.Length + " B) 与场景 " + currentScene);
        }

        public static void HandleSaveSync(ref PacketReader reader)
        {
            if (!CoopSession.IsGuestOnline) return;

            string json = reader.ReadCompressedString();
            bool p1IsMugman = reader.ReadBool();
            bool triggerSceneLoad = reader.ReadBool();
            string sceneName = reader.ReadString();
            Level.Mode mode = (Level.Mode)reader.ReadInt32();
            Levels currentLevel = (Levels)reader.ReadInt32();
            int seed = reader.ReadInt32();

            ApplyHostSaveJson(json, p1IsMugman);
            PlayerSlotPatches.EnsureMultiplayerActive();

            if (triggerSceneLoad && !string.IsNullOrEmpty(sceneName))
            {
                SceneSync.LoadRemoteSceneByName(sceneName, mode, currentLevel, seed);
            }
        }

        public static void Tick()
        {
            if (!CoopSession.IsOnlineReady || !PlayerData.Initialized || PlayerData.Data == null) return;
            if (Time.unscaledTime - _lastPollTime < 0.25f) return;
            _lastPollTime = Time.unscaledTime;

            PlayerId localId = CoopSession.Instance.LocalPlayerId;
            int hash = ComputeLoadoutHash(localId);
            if (hash != _lastLocalLoadoutHash)
            {
                _lastLocalLoadoutHash = hash;
                SendLoadout(localId);
            }
        }

        public static void SendLoadout(PlayerId id)
        {
            if (!CoopSession.IsOnlineReady || !PlayerData.Initialized || PlayerData.Data == null) return;
            PlayerData.PlayerLoadouts.PlayerLoadout loadout = PlayerData.Data.Loadouts.GetPlayerLoadout(id);
            if (loadout == null) return;

            Writer.Begin(PacketType.LoadoutSync);
            Writer.WriteByte((byte)id);
            Writer.WriteInt32((int)loadout.primaryWeapon);
            Writer.WriteInt32((int)loadout.secondaryWeapon);
            Writer.WriteInt32((int)loadout.super);
            Writer.WriteInt32((int)loadout.charm);
            Writer.WriteBool(PlayerManager.player1IsMugman);
            CoopSession.Instance.SendWriter(Writer, true);
        }

        public static void HandleLoadoutSync(ref PacketReader reader)
        {
            if (!CoopSession.IsOnlineReady || !PlayerData.Initialized || PlayerData.Data == null) return;

            PlayerId id = (PlayerId)reader.ReadByte();
            Weapon primary = (Weapon)reader.ReadInt32();
            Weapon secondary = (Weapon)reader.ReadInt32();
            Super super = (Super)reader.ReadInt32();
            Charm charm = (Charm)reader.ReadInt32();
            bool p1IsMugman = reader.ReadBool();

            PlayerData.PlayerLoadouts.PlayerLoadout loadout = PlayerData.Data.Loadouts.GetPlayerLoadout(id);
            if (loadout != null)
            {
                loadout.primaryWeapon = primary;
                loadout.secondaryWeapon = secondary;
                loadout.super = super;
                loadout.charm = charm;
            }

            if (CoopSession.IsGuestOnline)
            {
                PlayerManager.player1IsMugman = p1IsMugman;
            }
        }

        private static int ComputeLoadoutHash(PlayerId id)
        {
            try
            {
                PlayerData.PlayerLoadouts.PlayerLoadout l = PlayerData.Data.Loadouts.GetPlayerLoadout(id);
                if (l == null) return 0;
                unchecked
                {
                    int h = 17;
                    h = h * 31 + (int)l.primaryWeapon;
                    h = h * 31 + (int)l.secondaryWeapon;
                    h = h * 31 + (int)l.super;
                    h = h * 31 + (int)l.charm;
                    h = h * 31 + (PlayerManager.player1IsMugman ? 1 : 0);
                    return h;
                }
            }
            catch
            {
                return 0;
            }
        }
    }

    [HarmonyPatch(typeof(PlayerData), "Save", new Type[] { typeof(int) })]
    internal static class Patch_PlayerData_Save
    {
        private static bool Prefix()
        {
            return !CoopSession.IsGuestOnline;
        }
    }

    [HarmonyPatch(typeof(PlayerData), "SaveAll")]
    internal static class Patch_PlayerData_SaveAll
    {
        private static bool Prefix()
        {
            return !CoopSession.IsGuestOnline;
        }
    }

    /// <summary>
    /// Independent online Equip Menu support:
    /// - Host edits P1 card freely, Guest edits P2 card freely (remote card input disabled so peer never interferes).
    /// - Closing Equip Menu NEVER softlocks waiting for the other player's ReadyAndWaiting!
    /// - Loadout changes immediately sync over the network upon closing.
    /// </summary>
    internal static class EquipMenuOnlineHelper
    {
        internal static readonly FieldInfo PlayerOneCardField = AccessTools.Field(typeof(AbstractEquipUI), "playerOne");
        internal static readonly FieldInfo PlayerTwoCardField = AccessTools.Field(typeof(AbstractEquipUI), "playerTwo");
        internal static readonly FieldInfo CardInputEnabledField = AccessTools.Field(typeof(MapEquipUICard), "inputEnabled");
        internal static readonly FieldInfo CardPlayerInputField = AccessTools.Field(typeof(MapEquipUICard), "playerInput");
        internal static readonly PropertyInfo CardReadyProp = AccessTools.Property(typeof(MapEquipUICard), "ReadyAndWaiting");

        internal static void ConfigureOnlineCards(AbstractEquipUI ui)
        {
            if (!CoopSession.IsOnlineReady || ui == null) return;
            try
            {
                if (PlayerData.Initialized && PlayerData.Data != null)
                {
                    SaveLoadoutSync.MirrorUnlocksToPlayerTwo(PlayerData.Data);
                }

                MapEquipUICard c1 = PlayerOneCardField != null ? PlayerOneCardField.GetValue(ui) as MapEquipUICard : null;
                MapEquipUICard c2 = PlayerTwoCardField != null ? PlayerTwoCardField.GetValue(ui) as MapEquipUICard : null;

                bool isHost = CoopSession.IsHostOnline;
                MapEquipUICard localCard = isHost ? c1 : c2;
                MapEquipUICard remoteCard = isHost ? c2 : c1;
                PlayerId localId = CoopSession.Instance.LocalPlayerId;

                if (remoteCard != null && CardInputEnabledField != null)
                {
                    CardInputEnabledField.SetValue(remoteCard, false);
                }
                if (localCard != null)
                {
                    if (CardInputEnabledField != null) CardInputEnabledField.SetValue(localCard, true);
                    if (CardPlayerInputField != null)
                    {
                        CardPlayerInputField.SetValue(localCard, PlayerManager.GetPlayerInput(localId));
                    }
                    localCard.CanRotate = true;
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[EquipUI] 配置联机装备卡失败: " + ex.Message);
            }
        }

        internal static void AllowInstantClose(AbstractEquipUI ui)
        {
            if (!CoopSession.IsOnlineReady || ui == null || CardReadyProp == null) return;
            try
            {
                MapEquipUICard c1 = PlayerOneCardField != null ? PlayerOneCardField.GetValue(ui) as MapEquipUICard : null;
                MapEquipUICard c2 = PlayerTwoCardField != null ? PlayerTwoCardField.GetValue(ui) as MapEquipUICard : null;
                if (c1 != null) CardReadyProp.SetValue(c1, true, null);
                if (c2 != null) CardReadyProp.SetValue(c2, true, null);
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(AbstractEquipUI), "OnPause")]
    internal static class Patch_AbstractEquipUI_OnPause
    {
        private static void Postfix(AbstractEquipUI __instance)
        {
            EquipMenuOnlineHelper.ConfigureOnlineCards(__instance);
        }
    }

    [HarmonyPatch(typeof(AbstractEquipUI), "OnPauseComplete")]
    internal static class Patch_AbstractEquipUI_OnPauseComplete
    {
        private static void Postfix(AbstractEquipUI __instance)
        {
            EquipMenuOnlineHelper.ConfigureOnlineCards(__instance);
        }
    }

    [HarmonyPatch(typeof(AbstractEquipUI), "Close")]
    internal static class Patch_AbstractEquipUI_Close
    {
        private static void Prefix(AbstractEquipUI __instance)
        {
            // Prevent multiplayer "waiting for other player" softlock so 1P & 2P can close their equip menu anytime!
            EquipMenuOnlineHelper.AllowInstantClose(__instance);
        }
    }

    [HarmonyPatch(typeof(AbstractEquipUI), "OnUnpause")]
    internal static class Patch_AbstractEquipUI_OnUnpause
    {
        private static void Postfix()
        {
            if (CoopSession.IsOnlineReady)
            {
                SaveLoadoutSync.SendLoadout(CoopSession.Instance.LocalPlayerId);
                Plugin.Log.LogInfo("[EquipUI] 关闭装备栏，已立即同步 " + CoopSession.Instance.LocalPlayerId + " 配装");
            }
        }
    }
}
