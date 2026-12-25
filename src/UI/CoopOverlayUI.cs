using System;
using System.Collections.Generic;
using CupheadRemoteCoop.Net;
using CupheadRemoteCoop.Session;
using CupheadRemoteCoop.Sync;
using UnityEngine;

namespace CupheadRemoteCoop.UI
{
    /// <summary>
    /// Full Keyboard + Gamepad (and Mouse) navigable vintage Cuphead-style Co-op menu.
    /// Accessible from Main Menu ("远程联机") or anytime via F8.
    /// Zero mouse cursor required: navigate with Arrow/WASD/D-Pad/Stick, Confirm with Enter/Z/Space/A, Back with Esc/X/B.
    /// </summary>
    public sealed class CoopOverlayUI
    {
        private enum MenuPage
        {
            Main,
            Room,
            SteamJoinFriends,
            SteamInviteFriends,
            SteamCodeJoin,
            UdpJoin,
            Settings
        }

        private sealed class MenuEntry
        {
            public string Label;
            public string ValueText;
            public bool IsDanger;
            public bool IsEditable;
            public Action OnConfirm;
            public Action<int> OnAdjust; // -1 = Left, +1 = Right
        }

        public static bool IsVisible { get; private set; }
        public static bool CaptureKeyboardFocus { get; private set; }
        private static CoopOverlayUI _activeInstance;

        private readonly CoopSession _session;
        private readonly List<MenuEntry> _entries = new List<MenuEntry>(16);
        private List<SteamFriendEntry> _cachedFriends = new List<SteamFriendEntry>();

        private MenuPage _page = MenuPage.Main;
        private int _selectedIndex;
        private int _scrollOffset;
        private const int MaxVisibleRows = 7;

        // Inline keyboard text edit state (works with zero mouse!)
        private bool _editingText;
        private string _editTargetKey = string.Empty; // "roomCode", "udpHost", "udpPort"
        private string _editBuffer = string.Empty;

        private string _roomCodeInput = string.Empty;
        private string _udpHostInput;
        private string _udpPortInput;
        private bool _wasSessionActive;

        // Vintage Cuphead-inspired styles
        private bool _stylesBuilt;
        private GUIStyle _backdropStyle;
        private GUIStyle _frameStyle;
        private GUIStyle _cardStyle;
        private GUIStyle _titleStyle;
        private GUIStyle _subTitleStyle;
        private GUIStyle _statusStyle;
        private GUIStyle _mutedStyle;
        private GUIStyle _rowStyle;
        private GUIStyle _rowSelectedStyle;
        private GUIStyle _rowDangerStyle;
        private GUIStyle _rowDangerSelectedStyle;
        private GUIStyle _valueStyle;
        private GUIStyle _valueSelectedStyle;
        private GUIStyle _footerStyle;
        private GUIStyle _hudBadgeStyle;

        public CoopOverlayUI(CoopSession session)
        {
            _activeInstance = this;
            _session = session;
            _udpHostInput = Plugin.LastUdpHost.Value ?? "127.0.0.1";
            _udpPortInput = Plugin.DefaultUdpPort.Value.ToString();
        }

        public static void Open()
        {
            if (_activeInstance != null)
            {
                _activeInstance.SetVisible(true);
            }
        }

        public void Toggle()
        {
            SetVisible(!IsVisible);
        }

        private void SetVisible(bool show)
        {
            IsVisible = show;
            CaptureKeyboardFocus = show;
            _editingText = false;
            if (show)
            {
                Cursor.visible = true;
                Cursor.lockState = CursorLockMode.None;
                _page = _session.IsActive ? MenuPage.Room : MenuPage.Main;
                _selectedIndex = 0;
                _scrollOffset = 0;
                _wasSessionActive = _session.IsActive;
            }
        }

        public void UpdateNavigation()
        {
            if (!IsVisible) return;

            // Automatically switch between Main and Room pages when connection activates/drops
            if (_session.IsActive != _wasSessionActive)
            {
                _wasSessionActive = _session.IsActive;
                if (_session.IsActive && _page != MenuPage.SteamInviteFriends && _page != MenuPage.Settings)
                {
                    NavigateTo(MenuPage.Room);
                }
                else if (!_session.IsActive && (_page == MenuPage.Room || _page == MenuPage.SteamInviteFriends))
                {
                    NavigateTo(MenuPage.Main);
                }
            }

            RebuildEntries();
            ClampSelection();

            if (_editingText)
            {
                HandleTextEditInput();
                return;
            }

            InputBridge.MenuNavInput nav = InputBridge.SampleRawMenuNav(false);

            if (nav.Up && _entries.Count > 0)
            {
                _selectedIndex = (_selectedIndex - 1 + _entries.Count) % _entries.Count;
                UpdateScroll();
                PlaySfx("level_menu_move");
            }
            else if (nav.Down && _entries.Count > 0)
            {
                _selectedIndex = (_selectedIndex + 1) % _entries.Count;
                UpdateScroll();
                PlaySfx("level_menu_move");
            }

            if (nav.Left && _entries.Count > 0)
            {
                Action<int> adj = _entries[_selectedIndex].OnAdjust;
                if (adj != null)
                {
                    adj(-1);
                    PlaySfx("level_menu_move");
                }
            }
            else if (nav.Right && _entries.Count > 0)
            {
                Action<int> adj = _entries[_selectedIndex].OnAdjust;
                if (adj != null)
                {
                    adj(1);
                    PlaySfx("level_menu_move");
                }
            }

            if (nav.Confirm && _entries.Count > 0)
            {
                Action act = _entries[_selectedIndex].OnConfirm;
                if (act != null)
                {
                    PlaySfx("level_menu_select");
                    act();
                }
            }
            else if (nav.Cancel)
            {
                PlaySfx("level_menu_move");
                GoBack();
            }
        }

        private void HandleTextEditInput()
        {
            // Ctrl+V paste shortcut while editing
            if ((Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl)) && Input.GetKeyDown(KeyCode.V))
            {
                string clip = (GUIUtility.systemCopyBuffer ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(clip))
                {
                    _editBuffer = clip;
                }
                return;
            }

            string typed = Input.inputString;
            if (!string.IsNullOrEmpty(typed))
            {
                for (int i = 0; i < typed.Length; i++)
                {
                    char c = typed[i];
                    if (c == '\b')
                    {
                        if (_editBuffer.Length > 0)
                            _editBuffer = _editBuffer.Substring(0, _editBuffer.Length - 1);
                    }
                    else if (c == '\n' || c == '\r')
                    {
                        CommitTextEdit();
                        return;
                    }
                    else if (c >= 32 && c <= 126 && _editBuffer.Length < 48)
                    {
                        _editBuffer += c;
                    }
                }
            }

            if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter))
            {
                CommitTextEdit();
            }
            else if (Input.GetKeyDown(KeyCode.Escape))
            {
                _editingText = false;
                PlaySfx("level_menu_move");
            }
        }

        private void StartTextEdit(string key, string currentVal)
        {
            _editingText = true;
            _editTargetKey = key;
            _editBuffer = currentVal ?? string.Empty;
        }

        private void CommitTextEdit()
        {
            string val = (_editBuffer ?? string.Empty).Trim();
            if (_editTargetKey == "roomCode")
            {
                _roomCodeInput = val;
            }
            else if (_editTargetKey == "udpHost")
            {
                _udpHostInput = val;
                if (!string.IsNullOrEmpty(val)) Plugin.LastUdpHost.Value = val;
            }
            else if (_editTargetKey == "udpPort")
            {
                _udpPortInput = val;
                int p = ParsePort();
                Plugin.DefaultUdpPort.Value = p;
            }

            _editingText = false;
            PlaySfx("level_menu_select");
        }

        private void NavigateTo(MenuPage page)
        {
            _page = page;
            _selectedIndex = 0;
            _scrollOffset = 0;
            _editingText = false;

            if (page == MenuPage.SteamJoinFriends || page == MenuPage.SteamInviteFriends)
            {
                _cachedFriends = _session.Steam.ScanSteamFriends();
            }
        }

        private void GoBack()
        {
            if (_page == MenuPage.Main || _page == MenuPage.Room)
            {
                SetVisible(false);
                return;
            }
            NavigateTo(_session.IsActive ? MenuPage.Room : MenuPage.Main);
        }

        private void RebuildEntries()
        {
            _entries.Clear();

            switch (_page)
            {
                case MenuPage.Main:
                    AddEntry("Steam 联机 · 创建房间 (房主 1P)", "", false, false, delegate
                    {
                        if (_session.HostSteam(Plugin.SteamFriendsOnly.Value))
                        {
                            NavigateTo(MenuPage.Room);
                        }
                    });
                    AddEntry("Steam 联机 · 加入好友房间 (自动扫描)", "", false, false, delegate
                    {
                        NavigateTo(MenuPage.SteamJoinFriends);
                    });
                    AddEntry("Steam 联机 · 通过房间码加入", "", false, false, delegate
                    {
                        NavigateTo(MenuPage.SteamCodeJoin);
                    });
                    AddEntry("UDP 直连 · 创建房间 (房主 1P)", "端口 " + ParsePort(), false, false, delegate
                    {
                        if (_session.HostUdp(ParsePort()))
                        {
                            NavigateTo(MenuPage.Room);
                        }
                    });
                    AddEntry("UDP 直连 · 加入房间 (客机 2P)", _udpHostInput, false, false, delegate
                    {
                        NavigateTo(MenuPage.UdpJoin);
                    });
                    AddEntry("联机设置", "", false, false, delegate { NavigateTo(MenuPage.Settings); });
                    AddEntry("关闭菜单", Plugin.TogglePanelKey.Value.ToString(), false, false, delegate { SetVisible(false); });
                    break;

                case MenuPage.Room:
                    if (_session.IsHost && _session.ActiveTransport == _session.Steam)
                    {
                        AddEntry("邀请 Steam 好友 (内置好友列表)", "", false, false, delegate
                        {
                            NavigateTo(MenuPage.SteamInviteFriends);
                        });
                        AddEntry("打开 Steam 官方邀请浮层", "", false, false, delegate
                        {
                            _session.Steam.OpenInviteOverlay();
                        });
                    }

                    if (_session.ActiveTransport != null && !string.IsNullOrEmpty(_session.ActiveTransport.RoomCode))
                    {
                        bool isSteam = _session.ActiveTransport.Mode == TransportMode.SteamP2P;
                        bool hasV6 = !isSteam && _session.IsHost && !string.IsNullOrEmpty(_session.Udp.DetectedPublicIPv6);
                        string lbl = isSteam
                            ? "复制 Steam 房间码"
                            : (hasV6 ? "复制公网 IPv6 直连地址 (免蓝盾)" : "复制 UDP 地址/端口");
                        AddEntry(lbl, _session.ActiveTransport.RoomCode, false, false, delegate
                        {
                            GUIUtility.systemCopyBuffer = _session.ActiveTransport.RoomCode;
                            _session.SetNotice("已复制到剪贴板：" + _session.ActiveTransport.RoomCode);
                        });
                    }

                    if (CoopSession.IsHostOnline && PlayerData.inGame)
                    {
                        AddEntry("手动同步房主存档与当前场景", "", false, false, delegate
                        {
                            SaveLoadoutSync.SendFullSaveAndSceneToGuest(true);
                            _session.SetNotice("已向好友重新推送存档与场景");
                        });
                    }

                    AddEntry("联机设置", "", false, false, delegate { NavigateTo(MenuPage.Settings); });
                    AddEntry("断开联机", "", true, false, delegate
                    {
                        _session.Disconnect("已手动断开联机");
                        NavigateTo(MenuPage.Main);
                    });
                    AddEntry("返回游戏", Plugin.TogglePanelKey.Value.ToString(), false, false, delegate { SetVisible(false); });
                    break;

                case MenuPage.SteamJoinFriends:
                {
                    int joinable = 0;
                    for (int i = 0; i < _cachedFriends.Count; i++)
                    {
                        SteamFriendEntry f = _cachedFriends[i];
                        if (!f.HasJoinableLobby) continue;
                        joinable++;
                        SteamFriendEntry captured = f;
                        AddEntry("加入 " + captured.Name, "茶杯头房间", false, false, delegate
                        {
                            if (_session.JoinSteamLobby(captured.LobbyId))
                            {
                                NavigateTo(MenuPage.Room);
                            }
                        });
                    }

                    if (joinable == 0)
                    {
                        AddEntry("暂无可加入的好友茶杯头房间", "请确认房主已建房", false, false, delegate
                        {
                            _cachedFriends = _session.Steam.ScanSteamFriends();
                        });
                    }

                    AddEntry("刷新好友房间列表", "", false, false, delegate
                    {
                        _cachedFriends = _session.Steam.ScanSteamFriends();
                        _session.SetNotice("已刷新 Steam 好友房间列表");
                    });
                    AddEntry("改用房间码加入", "", false, false, delegate { NavigateTo(MenuPage.SteamCodeJoin); });
                    AddEntry("返回上一级", "B / Esc", false, false, GoBack);
                    break;
                }

                case MenuPage.SteamInviteFriends:
                {
                    for (int i = 0; i < _cachedFriends.Count; i++)
                    {
                        SteamFriendEntry f = _cachedFriends[i];
                        SteamFriendEntry captured = f;
                        string tag = captured.PlayingCuphead ? "正在玩茶杯头" : "Steam 在线";
                        AddEntry("邀请 " + captured.Name, tag, false, false, delegate
                        {
                            if (_session.Steam.InviteFriendDirect(captured.SteamId))
                            {
                                _session.SetNotice("已向 " + captured.Name + " 发送房间邀请！");
                            }
                            else
                            {
                                _session.SetNotice("邀请发送失败，请稍后重试或复制房间码");
                            }
                        });
                    }

                    if (_cachedFriends.Count == 0)
                    {
                        AddEntry("未发现 Steam 在线好友", "可返回复制房间码", false, false, delegate
                        {
                            _cachedFriends = _session.Steam.ScanSteamFriends();
                        });
                    }

                    AddEntry("刷新在线好友列表", "", false, false, delegate
                    {
                        _cachedFriends = _session.Steam.ScanSteamFriends();
                    });
                    AddEntry("返回房间", "B / Esc", false, false, GoBack);
                    break;
                }

                case MenuPage.SteamCodeJoin:
                {
                    string displayCode = (_editingText && _editTargetKey == "roomCode")
                        ? (_editBuffer + "_")
                        : (string.IsNullOrEmpty(_roomCodeInput) ? "（空 · 按确认输入或下方粘贴）" : _roomCodeInput);

                    AddEntry("房间码", displayCode, false, true, delegate { StartTextEdit("roomCode", _roomCodeInput); });
                    AddEntry("从剪贴板粘贴房间码", "", false, false, delegate
                    {
                        string clip = (GUIUtility.systemCopyBuffer ?? string.Empty).Trim();
                        if (!string.IsNullOrEmpty(clip))
                        {
                            _roomCodeInput = clip;
                            _session.SetNotice("已粘贴房间码：" + clip);
                        }
                        else
                        {
                            _session.SetNotice("剪贴板为空");
                        }
                    });
                    AddEntry("立即加入 Steam 房间", "", false, false, delegate
                    {
                        if (_session.JoinSteamByCode(_roomCodeInput))
                        {
                            NavigateTo(MenuPage.Room);
                        }
                    });
                    AddEntry("返回上一级", "B / Esc", false, false, GoBack);
                    break;
                }

                case MenuPage.UdpJoin:
                {
                    string displayIp = (_editingText && _editTargetKey == "udpHost")
                        ? (_editBuffer + "_")
                        : (string.IsNullOrEmpty(_udpHostInput) ? "127.0.0.1" : _udpHostInput);
                    string displayPort = (_editingText && _editTargetKey == "udpPort")
                        ? (_editBuffer + "_")
                        : _udpPortInput;

                    AddEntry("房主 IPv6 / IPv4 地址", displayIp, false, true, delegate { StartTextEdit("udpHost", _udpHostInput); });
                    AddEntry("端口", displayPort, false, true, delegate { StartTextEdit("udpPort", _udpPortInput); }, delegate(int dir)
                    {
                        int p = Mathf.Clamp(ParsePort() + dir, 1024, 65535);
                        _udpPortInput = p.ToString();
                        Plugin.DefaultUdpPort.Value = p;
                    });
                    AddEntry("从剪贴板粘贴 IP 地址", "", false, false, delegate
                    {
                        string clip = (GUIUtility.systemCopyBuffer ?? string.Empty).Trim();
                        if (!string.IsNullOrEmpty(clip))
                        {
                            _udpHostInput = clip;
                            Plugin.LastUdpHost.Value = clip;
                            _session.SetNotice("已粘贴 IP：" + clip);
                        }
                        else
                        {
                            _session.SetNotice("剪贴板为空");
                        }
                    });
                    AddEntry("立即直连加入 (2P)", "", false, false, delegate
                    {
                        int port = ParsePort();
                        Plugin.DefaultUdpPort.Value = port;
                        Plugin.LastUdpHost.Value = (_udpHostInput ?? string.Empty).Trim();
                        if (_session.JoinUdp(_udpHostInput, port))
                        {
                            NavigateTo(MenuPage.Room);
                        }
                    });
                    AddEntry("返回上一级", "B / Esc", false, false, GoBack);
                    break;
                }

                case MenuPage.Settings:
                {
                    AddEntry("右上角实时延迟角标", Plugin.ShowLatencyHud.Value ? "开" : "关", false, false,
                        delegate { Plugin.ShowLatencyHud.Value = !Plugin.ShowLatencyHud.Value; },
                        delegate(int d) { Plugin.ShowLatencyHud.Value = !Plugin.ShowLatencyHud.Value; });

                    AddEntry("战斗锁定 60FPS (防画面不同步)", Plugin.Lock60FpsInBattle.Value ? "开" : "关", false, false,
                        delegate { Plugin.Lock60FpsInBattle.Value = !Plugin.Lock60FpsInBattle.Value; },
                        delegate(int d) { Plugin.Lock60FpsInBattle.Value = !Plugin.Lock60FpsInBattle.Value; });

                    AddEntry("Steam 房间可见性", Plugin.SteamFriendsOnly.Value ? "仅好友可见" : "公开", false, false,
                        delegate { Plugin.SteamFriendsOnly.Value = !Plugin.SteamFriendsOnly.Value; },
                        delegate(int d) { Plugin.SteamFriendsOnly.Value = !Plugin.SteamFriendsOnly.Value; });

                    string displayPort = (_editingText && _editTargetKey == "udpPort") ? (_editBuffer + "_") : _udpPortInput;
                    AddEntry("UDP 默认端口", displayPort, false, true,
                        delegate { StartTextEdit("udpPort", _udpPortInput); },
                        delegate(int d)
                        {
                            int p = Mathf.Clamp(ParsePort() + d, 1024, 65535);
                            _udpPortInput = p.ToString();
                            Plugin.DefaultUdpPort.Value = p;
                        });

                    AddEntry("返回上一级", "B / Esc", false, false, GoBack);
                    break;
                }
            }
        }

        private void AddEntry(string label, string valueText, bool isDanger, bool isEditable, Action onConfirm, Action<int> onAdjust = null)
        {
            _entries.Add(new MenuEntry
            {
                Label = label,
                ValueText = valueText ?? string.Empty,
                IsDanger = isDanger,
                IsEditable = isEditable,
                OnConfirm = onConfirm,
                OnAdjust = onAdjust
            });
        }

        private void ClampSelection()
        {
            if (_entries.Count == 0)
            {
                _selectedIndex = 0;
                _scrollOffset = 0;
                return;
            }
            _selectedIndex = Mathf.Clamp(_selectedIndex, 0, _entries.Count - 1);
            UpdateScroll();
        }

        private void UpdateScroll()
        {
            if (_selectedIndex < _scrollOffset) _scrollOffset = _selectedIndex;
            if (_selectedIndex >= _scrollOffset + MaxVisibleRows) _scrollOffset = _selectedIndex - MaxVisibleRows + 1;
            int maxOffset = Mathf.Max(0, _entries.Count - MaxVisibleRows);
            _scrollOffset = Mathf.Clamp(_scrollOffset, 0, maxOffset);
        }

        public void Draw()
        {
            EnsureStyles();
            DrawCornerBadge();

            if (!IsVisible)
            {
                CaptureKeyboardFocus = false;
                return;
            }

            CaptureKeyboardFocus = true;
            RebuildEntries();
            ClampSelection();

            // Dim fullscreen backdrop
            GUI.Box(new Rect(0, 0, Screen.width, Screen.height), GUIContent.none, _backdropStyle);

            float w = Mathf.Min(560f, Screen.width - 40f);
            float h = Mathf.Min(470f, Screen.height - 40f);
            Rect box = new Rect((Screen.width - w) * 0.5f, (Screen.height - h) * 0.5f, w, h);

            GUILayout.BeginArea(box, _frameStyle);
            GUILayout.BeginVertical();

            // Header
            GUILayout.BeginHorizontal();
            GUILayout.Label("茶杯头远程联机", _titleStyle);
            GUILayout.FlexibleSpace();
            GUILayout.Label(GetPageTitle() + "  ·  v" + Plugin.PluginVersion, _subTitleStyle);
            GUILayout.EndHorizontal();

            GUILayout.Space(8f);

            // Status summary strip
            GUILayout.BeginVertical(_cardStyle);
            if (CoopSession.IsOnlineReady)
            {
                string role = _session.IsHost ? "房主 (1P)" : "客机 (2P)";
                string detail = _session.ActiveTransport != null ? _session.ActiveTransport.ConnectionDetail : string.Empty;
                GUILayout.BeginHorizontal();
                GUILayout.Label("已联机 · " + role + " · 好友：" + _session.PeerDisplayName, _statusStyle);
                GUILayout.FlexibleSpace();
                GUILayout.Label(Mathf.RoundToInt(_session.RttMs) + " ms", _titleStyle);
                GUILayout.EndHorizontal();
                GUILayout.Label(detail + string.Format("   |   发 {0}/s · 收 {1}/s", _session.PacketsSentPerSec, _session.PacketsRecvPerSec), _mutedStyle);
            }
            else if (_session.IsActive && _session.ActiveTransport != null)
            {
                GUILayout.Label(_session.ActiveTransport.StatusText, _statusStyle);
                GUILayout.Label(_session.ActiveTransport.ConnectionDetail, _mutedStyle);
            }
            else
            {
                string steamState = SteamTransport.IsSteamAvailable() ? "Steam 已就绪" : "Steam 未连通（若开了 Steam++ 请重启 Steam / 或用 IPv6 直连）";
                GUILayout.Label("未联机 · " + steamState, _statusStyle);
            }
            GUILayout.EndVertical();

            GUILayout.Space(10f);

            // Scrollable menu list
            int endIdx = Mathf.Min(_entries.Count, _scrollOffset + MaxVisibleRows);
            for (int i = _scrollOffset; i < endIdx; i++)
            {
                MenuEntry entry = _entries[i];
                bool selected = (i == _selectedIndex);

                GUIStyle rowSt = entry.IsDanger
                    ? (selected ? _rowDangerSelectedStyle : _rowDangerStyle)
                    : (selected ? _rowSelectedStyle : _rowStyle);

                Rect rowRect = GUILayoutUtility.GetRect(w - 36f, 36f);
                if (Event.current.type == EventType.MouseMove && rowRect.Contains(Event.current.mousePosition) && !_editingText)
                {
                    _selectedIndex = i;
                }

                string prefix = selected ? "▶  " : "    ";
                if (GUI.Button(rowRect, prefix + entry.Label, rowSt))
                {
                    _selectedIndex = i;
                    if (entry.OnConfirm != null)
                    {
                        PlaySfx("level_menu_select");
                        entry.OnConfirm();
                    }
                }

                if (!string.IsNullOrEmpty(entry.ValueText))
                {
                    Rect valRect = new Rect(rowRect.x + rowRect.width * 0.45f, rowRect.y, rowRect.width * 0.55f - 12f, rowRect.height);
                    GUI.Label(valRect, entry.ValueText, selected ? _valueSelectedStyle : _valueStyle);
                }

                GUILayout.Space(4f);
            }

            if (_entries.Count > MaxVisibleRows)
            {
                GUILayout.Label(string.Format("第 {0}/{1} 项（上下键翻页）", _selectedIndex + 1, _entries.Count), _mutedStyle);
            }

            GUILayout.FlexibleSpace();

            // Live notice toast
            if (!string.IsNullOrEmpty(_session.LastNotice) && Time.unscaledTime - _session.LastNoticeTime < 14f)
            {
                GUILayout.Label("提示：" + _session.LastNotice, _statusStyle);
                GUILayout.Space(4f);
            }

            // Control legend footer
            string controls = _editingText
                ? "直接键入内容  ·  Ctrl+V 粘贴  ·  Enter 确认  ·  Esc 取消"
                : "方向键 / 手柄十字键选择  ·  Enter / A 确认  ·  Esc / B 返回  ·  F8 呼出/收起";
            GUILayout.Label(controls, _footerStyle);

            GUILayout.EndVertical();
            GUILayout.EndArea();
        }

        private string GetPageTitle()
        {
            switch (_page)
            {
                case MenuPage.Room: return "房间状态";
                case MenuPage.SteamJoinFriends: return "加入 Steam 好友";
                case MenuPage.SteamInviteFriends: return "邀请 Steam 好友";
                case MenuPage.SteamCodeJoin: return "Steam 房间码";
                case MenuPage.UdpJoin: return "UDP 直连加入";
                case MenuPage.Settings: return "联机设置";
                default: return "联机大厅";
            }
        }

        private void DrawCornerBadge()
        {
            if (SceneSync.IsWaitingForPeerLoad)
            {
                DrawBadgeRect("正在等待好友加载关卡...", new Color(0.98f, 0.84f, 0.36f));
                return;
            }

            if (CoopSession.IsOnlineReady)
            {
                if (!Plugin.ShowLatencyHud.Value) return;
                string role = _session.IsHost ? "1P 房主" : "2P 客机";
                string modeTag = _session.ActiveTransport != null && _session.ActiveTransport.Mode == TransportMode.DirectUdp
                    ? "UDP"
                    : "Steam";
                int rtt = Mathf.RoundToInt(_session.RttMs);
                string text = string.Format("{0} · {1} {2}ms · {3}", role, modeTag, rtt, Plugin.TogglePanelKey.Value);
                Color c = rtt < 50 ? new Color(0.38f, 0.94f, 0.56f) : (rtt < 100 ? new Color(0.98f, 0.80f, 0.28f) : new Color(0.96f, 0.42f, 0.42f));
                DrawBadgeRect(text, c);
                return;
            }

            if (!IsVisible && Level.Current == null)
            {
                string hint = _session.IsActive
                    ? "联机等待中 · " + Plugin.TogglePanelKey.Value
                    : "远程联机 · " + Plugin.TogglePanelKey.Value;
                DrawBadgeRect(hint, new Color(0.96f, 0.87f, 0.58f));
            }
        }

        private void DrawBadgeRect(string text, Color textColor)
        {
            GUIContent content = new GUIContent(text);
            Vector2 size = _hudBadgeStyle.CalcSize(content);
            float w = size.x + 20f;
            float h = size.y + 8f;
            Rect r = new Rect(Screen.width - w - 14f, 12f, w, h);

            Color old = GUI.contentColor;
            GUI.contentColor = textColor;
            if (GUI.Button(r, content, _hudBadgeStyle))
            {
                Toggle();
            }
            GUI.contentColor = old;
        }

        private int ParsePort()
        {
            int p;
            if (!int.TryParse(_udpPortInput, out p) || p < 1024 || p > 65535)
            {
                p = 27066;
                _udpPortInput = p.ToString();
            }
            return p;
        }

        private static void PlaySfx(string clip)
        {
            try { AudioManager.Play(clip); } catch { }
        }

        private void EnsureStyles()
        {
            if (_stylesBuilt) return;
            _stylesBuilt = true;

            Texture2D texBackdrop = MakeTex(new Color(0.03f, 0.03f, 0.04f, 0.62f));
            Texture2D texFrame = MakeTex(new Color(0.11f, 0.10f, 0.12f, 0.97f));
            Texture2D texCard = MakeTex(new Color(0.17f, 0.15f, 0.18f, 0.96f));
            Texture2D texRow = MakeTex(new Color(0.16f, 0.15f, 0.18f, 0.92f));
            Texture2D texRowSel = MakeTex(new Color(0.90f, 0.72f, 0.24f, 1.0f));
            Texture2D texDanger = MakeTex(new Color(0.36f, 0.13f, 0.14f, 0.95f));
            Texture2D texDangerSel = MakeTex(new Color(0.76f, 0.22f, 0.22f, 1.0f));
            Texture2D texBadge = MakeTex(new Color(0.09f, 0.08f, 0.10f, 0.85f));

            _backdropStyle = new GUIStyle();
            _backdropStyle.normal.background = texBackdrop;

            _frameStyle = new GUIStyle(GUI.skin.box);
            _frameStyle.normal.background = texFrame;
            _frameStyle.padding = new RectOffset(18, 18, 16, 14);

            _cardStyle = new GUIStyle(GUI.skin.box);
            _cardStyle.normal.background = texCard;
            _cardStyle.padding = new RectOffset(12, 12, 8, 8);

            _titleStyle = new GUIStyle(GUI.skin.label);
            _titleStyle.fontSize = 19;
            _titleStyle.fontStyle = FontStyle.Bold;
            _titleStyle.normal.textColor = new Color(0.98f, 0.86f, 0.44f);

            _subTitleStyle = new GUIStyle(GUI.skin.label);
            _subTitleStyle.fontSize = 13;
            _subTitleStyle.alignment = TextAnchor.MiddleRight;
            _subTitleStyle.normal.textColor = new Color(0.76f, 0.72f, 0.64f);

            _statusStyle = new GUIStyle(GUI.skin.label);
            _statusStyle.fontSize = 14;
            _statusStyle.fontStyle = FontStyle.Bold;
            _statusStyle.normal.textColor = new Color(0.96f, 0.94f, 0.88f);

            _mutedStyle = new GUIStyle(GUI.skin.label);
            _mutedStyle.fontSize = 12;
            _mutedStyle.wordWrap = true;
            _mutedStyle.normal.textColor = new Color(0.74f, 0.72f, 0.68f);

            _rowStyle = new GUIStyle(GUI.skin.button);
            _rowStyle.fontSize = 15;
            _rowStyle.alignment = TextAnchor.MiddleLeft;
            _rowStyle.padding = new RectOffset(12, 12, 0, 0);
            _rowStyle.normal.background = texRow;
            _rowStyle.hover.background = texRow;
            _rowStyle.active.background = texRowSel;
            _rowStyle.normal.textColor = new Color(0.94f, 0.92f, 0.86f);
            _rowStyle.hover.textColor = Color.white;

            _rowSelectedStyle = new GUIStyle(_rowStyle);
            _rowSelectedStyle.fontStyle = FontStyle.Bold;
            _rowSelectedStyle.normal.background = texRowSel;
            _rowSelectedStyle.hover.background = texRowSel;
            _rowSelectedStyle.normal.textColor = new Color(0.10f, 0.08f, 0.06f);
            _rowSelectedStyle.hover.textColor = new Color(0.10f, 0.08f, 0.06f);

            _rowDangerStyle = new GUIStyle(_rowStyle);
            _rowDangerStyle.normal.background = texDanger;
            _rowDangerStyle.normal.textColor = new Color(1f, 0.84f, 0.84f);

            _rowDangerSelectedStyle = new GUIStyle(_rowSelectedStyle);
            _rowDangerSelectedStyle.normal.background = texDangerSel;
            _rowDangerSelectedStyle.hover.background = texDangerSel;
            _rowDangerSelectedStyle.normal.textColor = Color.white;
            _rowDangerSelectedStyle.hover.textColor = Color.white;

            _valueStyle = new GUIStyle(GUI.skin.label);
            _valueStyle.fontSize = 13;
            _valueStyle.alignment = TextAnchor.MiddleRight;
            _valueStyle.normal.textColor = new Color(0.84f, 0.80f, 0.70f);

            _valueSelectedStyle = new GUIStyle(_valueStyle);
            _valueSelectedStyle.fontStyle = FontStyle.Bold;
            _valueSelectedStyle.normal.textColor = new Color(0.12f, 0.10f, 0.06f);

            _footerStyle = new GUIStyle(GUI.skin.label);
            _footerStyle.fontSize = 12;
            _footerStyle.alignment = TextAnchor.MiddleCenter;
            _footerStyle.normal.textColor = new Color(0.72f, 0.68f, 0.60f);

            _hudBadgeStyle = new GUIStyle(GUI.skin.box);
            _hudBadgeStyle.normal.background = texBadge;
            _hudBadgeStyle.fontSize = 12;
            _hudBadgeStyle.fontStyle = FontStyle.Bold;
            _hudBadgeStyle.alignment = TextAnchor.MiddleCenter;
            _hudBadgeStyle.normal.textColor = Color.white;
        }

        private static Texture2D MakeTex(Color col)
        {
            Texture2D tex = new Texture2D(1, 1);
            tex.SetPixel(0, 0, col);
            tex.Apply();
            return tex;
        }
    }
}
