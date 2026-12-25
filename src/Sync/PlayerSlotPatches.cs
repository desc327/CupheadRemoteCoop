using System;
using System.Reflection;
using CupheadRemoteCoop.Session;
using HarmonyLib;

namespace CupheadRemoteCoop.Sync
{
    /// <summary>
    /// Keeps Cuphead's native 2-player local co-op system active over the network
    /// without requiring a second physical controller or triggering disconnect prompts.
    /// </summary>
    public static class PlayerSlotPatches
    {
        private static readonly FieldInfo PlayerSlotsField = AccessTools.Field(typeof(PlayerManager), "playerSlots");
        private static readonly FieldInfo JoinStateField;
        private static readonly FieldInfo ControllerStateField;
        private static readonly FieldInfo CanJoinField;
        private static readonly MethodInfo MapOnPlayerJoinedMethod = AccessTools.Method(typeof(Map), "OnPlayerJoined", new Type[] { typeof(PlayerId) });
        private static readonly MethodInfo LevelOnPlayerJoinedMethod = AccessTools.Method(typeof(Level), "OnPlayerJoined", new Type[] { typeof(PlayerId) });

        static PlayerSlotPatches()
        {
            Type slotType = typeof(PlayerManager).GetNestedType("PlayerSlot", BindingFlags.Public | BindingFlags.NonPublic);
            if (slotType != null)
            {
                JoinStateField = slotType.GetField("joinState", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                ControllerStateField = slotType.GetField("controllerState", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                CanJoinField = slotType.GetField("canJoin", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
        }

        public static void EnsureMultiplayerActive()
        {
            if (!CoopSession.IsOnlineReady) return;

            bool wasMultiplayer = PlayerManager.Multiplayer;
            PlayerManager.Multiplayer = true;

            try
            {
                Array slots = PlayerSlotsField != null ? PlayerSlotsField.GetValue(null) as Array : null;
                if (slots != null && slots.Length >= 2)
                {
                    object slot2 = slots.GetValue(1);
                    if (slot2 != null)
                    {
                        if (JoinStateField != null)
                        {
                            // PlayerSlot.JoinState.Joined = 3
                            JoinStateField.SetValue(slot2, Enum.ToObject(JoinStateField.FieldType, 3));
                        }
                        if (ControllerStateField != null)
                        {
                            // PlayerSlot.ControllerState.NoController = 0 (keyboard active on PC, never disconnected)
                            ControllerStateField.SetValue(slot2, Enum.ToObject(ControllerStateField.FieldType, 0));
                        }
                        if (CanJoinField != null)
                        {
                            CanJoinField.SetValue(slot2, true);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[PlayerSlots] 设置 PlayerSlot 失败: " + ex.Message);
            }

            // If we just enabled multiplayer while already on Map or inside Level, spawn Player 2 natively!
            try
            {
                if (Map.Current != null && Map.Current.players != null && Map.Current.players.Length > 1 && Map.Current.players[1] == null)
                {
                    if (MapOnPlayerJoinedMethod != null)
                    {
                        MapOnPlayerJoinedMethod.Invoke(Map.Current, new object[] { PlayerId.PlayerTwo });
                        Plugin.Log.LogInfo("[PlayerSlots] 已在大地图即时生成 2P 角色");
                    }
                }
                else if (Level.Current != null && Level.Current.PlayersCreated && !PlayerManager.DoesPlayerExist(PlayerId.PlayerTwo))
                {
                    if (LevelOnPlayerJoinedMethod != null && !wasMultiplayer)
                    {
                        LevelOnPlayerJoinedMethod.Invoke(Level.Current, new object[] { PlayerId.PlayerTwo });
                        Plugin.Log.LogInfo("[PlayerSlots] 已在关卡内即时生成 2P 角色");
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[PlayerSlots] 动态生成 2P 失败: " + ex.Message);
            }
        }
    }

    [HarmonyPatch(typeof(PlayerManager), "IsControllerDisconnected")]
    internal static class Patch_PlayerManager_IsControllerDisconnected
    {
        private static bool Prefix(ref bool __result)
        {
            if (CoopSession.IsOnlineReady)
            {
                __result = false;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(ControllerDisconnectedPrompt), "Show")]
    internal static class Patch_ControllerDisconnectedPrompt_Show
    {
        private static bool Prefix()
        {
            return !CoopSession.IsOnlineReady;
        }
    }

    [HarmonyPatch(typeof(PlayerManager), "PlayerLeave")]
    internal static class Patch_PlayerManager_PlayerLeave
    {
        private static bool Prefix(PlayerId player)
        {
            // Keep P2 locked in while online co-op session is active
            if (CoopSession.IsOnlineReady && player == PlayerId.PlayerTwo)
            {
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(PlayerManager), "ResetPlayers")]
    internal static class Patch_PlayerManager_ResetPlayers
    {
        private static void Postfix()
        {
            if (CoopSession.IsOnlineReady)
            {
                PlayerSlotPatches.EnsureMultiplayerActive();
            }
        }
    }

    [HarmonyPatch(typeof(Map), "Awake")]
    internal static class Patch_Map_Awake
    {
        private static void Prefix()
        {
            if (CoopSession.IsOnlineReady)
            {
                PlayerSlotPatches.EnsureMultiplayerActive();
            }
        }
    }

    [HarmonyPatch(typeof(Level), "Awake")]
    internal static class Patch_Level_Awake
    {
        private static void Prefix()
        {
            if (CoopSession.IsOnlineReady)
            {
                PlayerSlotPatches.EnsureMultiplayerActive();
                if (SceneSync.CurrentLevelSeed != 0)
                {
                    UnityEngine.Random.InitState(SceneSync.CurrentLevelSeed);
                }
            }
        }
    }
}
