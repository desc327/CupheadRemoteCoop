using System;
using CupheadRemoteCoop.Net;
using CupheadRemoteCoop.Session;
using HarmonyLib;
using UnityEngine;

namespace CupheadRemoteCoop.Sync
{
    /// <summary>
    /// Synchronizes Host-authoritative scene/level transitions (with GZip-compressed save sync),
    /// shared RNG seed, and level-start ready barrier.
    /// </summary>
    public static class SceneSync
    {
        private const byte LoadKindScene = 0;
        private const byte LoadKindLevel = 1;
        private const byte LoadKindDicePalace = 2;

        private const float BarrierTimeoutSeconds = 6.0f;

        private static readonly PacketWriter Writer = new PacketWriter(8192);

        public static int CurrentLevelSeed { get; private set; }
        public static bool IsApplyingRemoteScene { get; private set; }
        public static bool IsWaitingForPeerLoad { get { return _waitingForPeerReady && _localReadySent && !_remoteReadyReceived; } }
        internal static bool SuppressNextLoadSceneBroadcast;

        private static bool _waitingForPeerReady;
        private static bool _localReadySent;
        private static bool _remoteReadyReceived;
        private static string _barrierSceneName = string.Empty;
        private static float _barrierStartTime;

        public static void Reset()
        {
            ReleaseBarrierIfHeld();
            CurrentLevelSeed = 0;
            IsApplyingRemoteScene = false;
            SuppressNextLoadSceneBroadcast = false;
            _waitingForPeerReady = false;
            _localReadySent = false;
            _remoteReadyReceived = false;
            _barrierSceneName = string.Empty;
        }

        public static int GenerateSeed()
        {
            int seed = Environment.TickCount ^ UnityEngine.Random.Range(1, int.MaxValue);
            if (seed == 0) seed = 1337;
            return seed;
        }

        public static void BroadcastLoadLevel(Levels level, SceneLoader.Transition transitionStart, SceneLoader.Icon icon)
        {
            if (!CoopSession.IsHostOnline || IsApplyingRemoteScene) return;

            CurrentLevelSeed = GenerateSeed();
            UnityEngine.Random.InitState(CurrentLevelSeed);
            string targetScene = LevelProperties.GetLevelScene(level);
            PrepareBarrier(targetScene);
            PlayerSync.ResetForSceneChange();
            InputBridge.ResetRemoteOnly();

            Writer.Begin(PacketType.SceneLoad);
            Writer.WriteByte(LoadKindLevel);
            Writer.WriteInt32((int)level);
            Writer.WriteInt32((int)Level.CurrentMode);
            Writer.WriteInt32((int)transitionStart);
            Writer.WriteInt32((int)transitionStart);
            Writer.WriteInt32((int)icon);
            Writer.WriteInt32(CurrentLevelSeed);
            Writer.WriteCompressedString(string.Empty);
            CoopSession.Instance.SendWriter(Writer, true);

            SaveLoadoutSync.SendLoadout(PlayerId.PlayerOne);
            Plugin.Log.LogInfo("[SceneSync] 房主广播进关: " + level + " (" + Level.CurrentMode + ") seed=" + CurrentLevelSeed);
        }

        public static void BroadcastLoadDicePalace(DicePalaceLevels diceLevel)
        {
            if (!CoopSession.IsHostOnline || IsApplyingRemoteScene) return;

            CurrentLevelSeed = GenerateSeed();
            UnityEngine.Random.InitState(CurrentLevelSeed);
            PrepareBarrier(diceLevel.ToString());
            PlayerSync.ResetForSceneChange();
            InputBridge.ResetRemoteOnly();

            Writer.Begin(PacketType.SceneLoad);
            Writer.WriteByte(LoadKindDicePalace);
            Writer.WriteInt32((int)diceLevel);
            Writer.WriteInt32((int)Level.CurrentMode);
            Writer.WriteInt32((int)SceneLoader.Transition.Iris);
            Writer.WriteInt32((int)SceneLoader.Transition.Iris);
            Writer.WriteInt32((int)SceneLoader.Icon.Hourglass);
            Writer.WriteInt32(CurrentLevelSeed);
            Writer.WriteCompressedString(string.Empty);
            CoopSession.Instance.SendWriter(Writer, true);
            Plugin.Log.LogInfo("[SceneSync] 房主广播骰子王小关: " + diceLevel);
        }

        public static void BroadcastLoadScene(Scenes scene, SceneLoader.Transition tStart, SceneLoader.Transition tEnd, SceneLoader.Icon icon)
        {
            if (!CoopSession.IsHostOnline || IsApplyingRemoteScene) return;
            if (IsIgnoredScene(scene)) return;

            CurrentLevelSeed = GenerateSeed();
            UnityEngine.Random.InitState(CurrentLevelSeed);

            string sceneName = scene.ToString();
            bool isMap = sceneName.StartsWith("scene_map_");
            if (sceneName.StartsWith("scene_level_"))
            {
                PrepareBarrier(sceneName);
            }
            PlayerSync.ResetForSceneChange();
            InputBridge.ResetRemoteOnly();

            Writer.Begin(PacketType.SceneLoad);
            Writer.WriteByte(LoadKindScene);
            Writer.WriteInt32((int)scene);
            Writer.WriteInt32((int)Level.CurrentMode);
            Writer.WriteInt32((int)tStart);
            Writer.WriteInt32((int)tEnd);
            Writer.WriteInt32((int)icon);
            Writer.WriteInt32(CurrentLevelSeed);
            Writer.WriteCompressedString(isMap ? SaveLoadoutSync.CaptureCurrentSaveJson() : string.Empty);
            CoopSession.Instance.SendWriter(Writer, true);

            Plugin.Log.LogInfo("[SceneSync] 房主广播切图: " + sceneName + " (" + Writer.Length + " B)");
        }

        public static void HandleSceneLoad(ref PacketReader reader)
        {
            if (!CoopSession.IsGuestOnline) return;

            byte kind = reader.ReadByte();
            int targetId = reader.ReadInt32();
            Level.Mode mode = (Level.Mode)reader.ReadInt32();
            SceneLoader.Transition tStart = (SceneLoader.Transition)reader.ReadInt32();
            SceneLoader.Transition tEnd = (SceneLoader.Transition)reader.ReadInt32();
            SceneLoader.Icon icon = (SceneLoader.Icon)reader.ReadInt32();
            int seed = reader.ReadInt32();
            string saveJson = reader.ReadCompressedString();

            if (!string.IsNullOrEmpty(saveJson))
            {
                SaveLoadoutSync.ApplyHostSaveJson(saveJson, PlayerManager.player1IsMugman);
            }

            CurrentLevelSeed = seed;
            UnityEngine.Random.InitState(seed);
            Level.SetCurrentMode(mode);
            PlayerSlotPatches.EnsureMultiplayerActive();
            PlayerSync.ResetForSceneChange();
            InputBridge.ResetRemoteOnly();
            CombatSync.Reset();
            EntitySync.Reset();

            IsApplyingRemoteScene = true;
            try
            {
                if (kind == LoadKindLevel)
                {
                    Levels level = (Levels)targetId;
                    Plugin.Log.LogInfo("[SceneSync] 客机同步进关: " + level + " (" + mode + ") seed=" + seed);
                    PrepareBarrier(LevelProperties.GetLevelScene(level));
                    SceneLoader.LoadLevel(level, tStart, icon, null);
                }
                else if (kind == LoadKindDicePalace)
                {
                    DicePalaceLevels dLevel = (DicePalaceLevels)targetId;
                    Plugin.Log.LogInfo("[SceneSync] 客机同步骰子王小关: " + dLevel);
                    PrepareBarrier(dLevel.ToString());
                    SceneLoader.LoadDicePalaceLevel(dLevel);
                }
                else
                {
                    Scenes scene = (Scenes)targetId;
                    Plugin.Log.LogInfo("[SceneSync] 客机同步切图: " + scene);
                    if (scene.ToString().StartsWith("scene_level_"))
                    {
                        PrepareBarrier(scene.ToString());
                    }
                    else
                    {
                        ReleaseBarrierIfHeld();
                    }
                    SceneLoader.LoadScene(scene, tStart, tEnd, icon, null);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("[SceneSync] 客机执行远程场景跳转失败: " + ex);
            }
            finally
            {
                IsApplyingRemoteScene = false;
            }
        }

        public static void LoadRemoteSceneByName(string sceneName, Level.Mode mode, Levels currentLevel, int seed)
        {
            if (string.IsNullOrEmpty(sceneName)) return;
            Scenes parsed;
            if (!EnumUtils.TryParse<Scenes>(sceneName, out parsed)) return;
            if (IsIgnoredScene(parsed)) return;

            CurrentLevelSeed = seed;
            UnityEngine.Random.InitState(seed);
            Level.SetCurrentMode(mode);
            PlayerSlotPatches.EnsureMultiplayerActive();

            IsApplyingRemoteScene = true;
            try
            {
                Plugin.Log.LogInfo("[SceneSync] 客机按房主当前场景跳转: " + sceneName);
                if (sceneName.StartsWith("scene_level_"))
                {
                    PrepareBarrier(sceneName);
                    SceneLoader.LoadLevel(currentLevel, SceneLoader.Transition.Iris, SceneLoader.Icon.Hourglass, null);
                }
                else
                {
                    SceneLoader.LoadScene(parsed, SceneLoader.Transition.Iris, SceneLoader.Transition.Iris, SceneLoader.Icon.Hourglass, null);
                }
            }
            finally
            {
                IsApplyingRemoteScene = false;
            }
        }

        public static void OnLocalLevelLoaded(string sceneName)
        {
            if (!CoopSession.IsOnlineReady) return;
            if (CurrentLevelSeed != 0)
            {
                UnityEngine.Random.InitState(CurrentLevelSeed);
            }

            if (!_waitingForPeerReady)
            {
                PrepareBarrier(sceneName);
            }

            if (!_localReadySent)
            {
                _localReadySent = true;
                _barrierStartTime = Time.unscaledTime;

                Writer.Begin(PacketType.SceneReady);
                Writer.WriteString(sceneName ?? string.Empty);
                CoopSession.Instance.SendWriter(Writer, true);

                if (!_remoteReadyReceived)
                {
                    CupheadTime.SetAll(0f);
                }
                else
                {
                    CompleteBarrier();
                }
            }
        }

        public static void HandleSceneReady(ref PacketReader reader)
        {
            reader.ReadString();
            _remoteReadyReceived = true;
            if (_localReadySent)
            {
                CompleteBarrier();
            }
        }

        public static void Tick()
        {
            if (!_waitingForPeerReady) return;

            if (_localReadySent && _remoteReadyReceived)
            {
                CompleteBarrier();
                return;
            }

            if (_localReadySent && Time.unscaledTime - _barrierStartTime > BarrierTimeoutSeconds)
            {
                Plugin.Log.LogWarning("[SceneSync] 等待对端加载超时，自动继续开始关卡");
                CompleteBarrier();
            }
        }

        private static void PrepareBarrier(string sceneName)
        {
            _waitingForPeerReady = true;
            _localReadySent = false;
            _remoteReadyReceived = false;
            _barrierSceneName = sceneName ?? string.Empty;
            _barrierStartTime = Time.unscaledTime;
        }

        private static void CompleteBarrier()
        {
            if (CurrentLevelSeed != 0)
            {
                UnityEngine.Random.InitState(CurrentLevelSeed);
            }
            ReleaseBarrierIfHeld();
            _waitingForPeerReady = false;
            _localReadySent = false;
            _remoteReadyReceived = false;
            Plugin.Log.LogInfo("[SceneSync] 双方加载就绪屏障释放，同步开局: " + _barrierSceneName);
        }

        private static void ReleaseBarrierIfHeld()
        {
            if (_waitingForPeerReady && _localReadySent)
            {
                try { CupheadTime.SetAll(1f); } catch { }
            }
        }

        private static bool IsIgnoredScene(Scenes scene)
        {
            string name = scene.ToString();
            return name == "scene_load_helper"
                || name == "scene_title"
                || name == "scene_slot_select"
                || name == "scene_startup";
        }
    }

    [HarmonyPatch(typeof(SceneLoader), "LoadLevel")]
    internal static class Patch_SceneLoader_LoadLevel
    {
        private static bool Prefix(Levels level, SceneLoader.Transition transitionStart, SceneLoader.Icon icon)
        {
            if (!CoopSession.IsOnlineReady || SceneSync.IsApplyingRemoteScene) return true;
            if (CoopSession.IsGuestOnline) return false;

            SceneSync.BroadcastLoadLevel(level, transitionStart, icon);
            SceneSync.SuppressNextLoadSceneBroadcast = true;
            return true;
        }

        private static void Postfix()
        {
            SceneSync.SuppressNextLoadSceneBroadcast = false;
        }
    }

    [HarmonyPatch(typeof(SceneLoader), "LoadDicePalaceLevel")]
    internal static class Patch_SceneLoader_LoadDicePalace
    {
        private static bool Prefix(DicePalaceLevels dicePalaceLevel)
        {
            if (!CoopSession.IsOnlineReady || SceneSync.IsApplyingRemoteScene) return true;
            if (CoopSession.IsGuestOnline) return false;

            SceneSync.BroadcastLoadDicePalace(dicePalaceLevel);
            SceneSync.SuppressNextLoadSceneBroadcast = true;
            return true;
        }

        private static void Postfix()
        {
            SceneSync.SuppressNextLoadSceneBroadcast = false;
        }
    }

    [HarmonyPatch(typeof(SceneLoader), "LoadScene", new Type[] { typeof(Scenes), typeof(SceneLoader.Transition), typeof(SceneLoader.Transition), typeof(SceneLoader.Icon), typeof(SceneLoader.Context) })]
    internal static class Patch_SceneLoader_LoadScene
    {
        private static bool Prefix(Scenes scene, SceneLoader.Transition transitionStart, SceneLoader.Transition transitionEnd, SceneLoader.Icon icon)
        {
            if (!CoopSession.IsOnlineReady || SceneSync.IsApplyingRemoteScene) return true;
            if (SceneSync.SuppressNextLoadSceneBroadcast) return true;

            string sceneName = scene.ToString();
            if (sceneName == "scene_load_helper") return true;

            if (CoopSession.IsGuestOnline)
            {
                if (sceneName == "scene_title" || sceneName == "scene_slot_select")
                {
                    CoopSession.Instance.Disconnect("返回主菜单");
                    return true;
                }
                return false;
            }

            SceneSync.BroadcastLoadScene(scene, transitionStart, transitionEnd, icon);
            return true;
        }
    }

    [HarmonyPatch(typeof(Level), "Start")]
    internal static class Patch_Level_Start
    {
        private static void Postfix(Level __instance)
        {
            if (!CoopSession.IsOnlineReady) return;
            SceneSync.OnLocalLevelLoaded(SceneLoader.SceneName);
            CombatSync.OnLevelStarted(__instance);
        }
    }
}
