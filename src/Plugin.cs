using System;
using System.Collections;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using CupheadRemoteCoop.Session;
using CupheadRemoteCoop.Sync;
using CupheadRemoteCoop.UI;
using HarmonyLib;
using UnityEngine;

namespace CupheadRemoteCoop
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.cuphead.remotecoopsync";
        public const string PluginName = "CupheadRemoteCoop";
        public const string PluginVersion = "1.4.0";

        internal static ManualLogSource Log;
        internal static Plugin Instance;

        internal static ConfigEntry<KeyCode> TogglePanelKey;
        internal static ConfigEntry<bool> ShowLatencyHud;
        internal static ConfigEntry<bool> Lock60FpsInBattle;
        internal static ConfigEntry<int> DefaultUdpPort;
        internal static ConfigEntry<string> LastUdpHost;
        internal static ConfigEntry<bool> SteamFriendsOnly;

        private Harmony _harmony;
        private CoopSession _session;
        private CoopOverlayUI _ui;
        private bool _fixedCleanupRunning;

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            TogglePanelKey = Config.Bind("General", "TogglePanelKey", KeyCode.F8, "打开/关闭远程联机面板的快捷键");
            ShowLatencyHud = Config.Bind("General", "ShowLatencyHud", true, "联机时在屏幕右上角显示实时延迟 (RTT)");
            Lock60FpsInBattle = Config.Bind("General", "Lock60FpsInBattle", true, "战斗联机时双端统一锁定 60FPS，大幅降低画面不同步");
            DefaultUdpPort = Config.Bind("Network", "DefaultUdpPort", 27066, "直连 UDP 默认监听/连接端口");
            LastUdpHost = Config.Bind("Network", "LastUdpHost", "127.0.0.1", "上次使用的直连 UDP 房主 IP");
            SteamFriendsOnly = Config.Bind("Network", "SteamFriendsOnly", true, "Steam 房间默认仅好友可见");

            _session = new CoopSession();
            _ui = new CoopOverlayUI(_session);

            try
            {
                _harmony = new Harmony(PluginGuid);
                _harmony.PatchAll(typeof(Plugin).Assembly);
                Log.LogInfo(PluginName + " " + PluginVersion + " 已加载，Harmony 注入完成。主菜单选「远程联机」或按 " + TogglePanelKey.Value + " 打开面板。");
            }
            catch (Exception ex)
            {
                Log.LogError("[Plugin] Harmony 注入失败: " + ex);
            }

            StartCoroutine(EndOfFixedUpdateLoop());
        }

        private void FixedUpdate()
        {
            InputBridge.OnFixedUpdateBegin();
        }

        private IEnumerator EndOfFixedUpdateLoop()
        {
            _fixedCleanupRunning = true;
            WaitForFixedUpdate wait = new WaitForFixedUpdate();
            while (_fixedCleanupRunning)
            {
                yield return wait;
                InputBridge.OnFixedUpdateEnd();
            }
        }

        private void Update()
        {
            if (Input.GetKeyDown(TogglePanelKey.Value))
            {
                _ui.Toggle();
            }

            // 1. Poll network FIRST so incoming peer packets commit into InputBridge on this exact frame (-16.7ms!)
            if (_session != null)
            {
                _session.PollNetwork();
            }

            if (_ui != null)
            {
                _ui.Update();
            }

            // 2. Sample local inputs & commit freshly received remote inputs
            InputBridge.SampleFrame();

            // 3. Push fresh local inputs/state immediately on the same frame
            if (_session != null)
            {
                _session.TickSync();
            }
        }

        private void OnDestroy()
        {
            _fixedCleanupRunning = false;
            try
            {
                if (_ui != null) _ui.Dispose();
                if (_session != null) _session.Dispose();
                if (_harmony != null) _harmony.UnpatchSelf();
            }
            catch { }
        }
    }
}
