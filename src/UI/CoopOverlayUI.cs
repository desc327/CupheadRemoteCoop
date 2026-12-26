using System;
using System.Collections.Generic;
using CupheadRemoteCoop.Net;
using CupheadRemoteCoop.Session;
using CupheadRemoteCoop.Sync;
using UnityEngine;
using UnityEngine.UI;

namespace CupheadRemoteCoop.UI
{
    /// <summary>
    /// Native Scheme A: Authentic Cuphead Main Menu (SlotSelectScreen) pure-typography UI built on Unity uGUI Canvas.
    /// Reuses Cuphead's real in-game display font, warm sepia celluloid vignette backdrop, frameless centered
    /// lettering with luminous warm-white selection + golden vintage diamonds, and classic bottom glyph prompts.
    /// 100% Keyboard + Gamepad + Mouse navigable; zero IMGUI overhead or boxy borders.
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
            public Action OnConfirm;
            public Action<int> OnAdjust;
        }

        private sealed class RowVisual
        {
            public GameObject Root;
            public RectTransform Rect;
            public Text LabelText;
            public RectTransform LeftDiamond;
            public RectTransform RightDiamond;
            public Shadow DropShadow;
            public float CurrentScale;
        }

        public static bool IsVisible { get; private set; }
        public static bool CaptureKeyboardFocus { get; private set; }
        public static int SuppressGameMenuUntilFrame { get; private set; }
        private static CoopOverlayUI _activeInstance;

        private const int MaxVisibleRows = 7;
        private const float TitleLetterSpacing = 24.0f;
        private const float RowLetterSpacing = 10.0f;
        private const float SmallLetterSpacing = 8.0f;

        private readonly CoopSession _session;
        private readonly List<MenuEntry> _entries = new List<MenuEntry>(16);
        private List<SteamFriendEntry> _cachedFriends = new List<SteamFriendEntry>();

        private MenuPage _page = MenuPage.Main;
        private int _selectedIndex;
        private int _scrollOffset;

        // Inline keyboard editing
        private bool _editingText;
        private string _editTargetKey = string.Empty;
        private string _editBuffer = string.Empty;
        private string _roomCodeInput = string.Empty;
        private string _udpHostInput;
        private string _udpPortInput;
        private bool _wasSessionActive;

        // Native uGUI hierarchy
        private GameObject _canvasObj;
        private GameObject _panelRoot;
        private RawImage _backdropImage;
        private RawImage _grainImage;
        private Text _titleText;
        private Text _metaText;
        private Text _scrollHintText;
        private Text _noticeText;
        private Text _promptLeftText;
        private Text _promptRightText;
        private readonly RowVisual[] _rowVisuals = new RowVisual[MaxVisibleRows];

        // Corner minimalist badge
        private GameObject _badgeRoot;
        private RectTransform _badgeRect;
        private Text _badgeText;
        private Image _badgeBg;

        private Font _activeFont;
        private Vector3 _lastMousePos;
        private float _grainAnimTimer;
        private int _openedFrame;

        // Vintage Cuphead Main Menu palette
        private static readonly Color ColTitleCream = new Color(0.953f, 0.906f, 0.788f, 1f);
        private static readonly Color ColMetaTaupe = new Color(0.796f, 0.741f, 0.624f, 0.96f);
        private static readonly Color ColMetaError = new Color(0.95f, 0.49f, 0.46f, 1f);
        private static readonly Color ColUnselected = new Color(0.58f, 0.533f, 0.467f, 0.94f);
        private static readonly Color ColSelected = new Color(1.0f, 0.984f, 0.941f, 1f);
        private static readonly Color ColDangerUnselected = new Color(0.76f, 0.44f, 0.42f, 0.92f);
        private static readonly Color ColDangerSelected = new Color(1.0f, 0.44f, 0.40f, 1f);
        private static readonly Color ColPrompt = new Color(0.87f, 0.82f, 0.72f, 0.78f);
        private static readonly Color ColNotice = new Color(0.95f, 0.82f, 0.48f, 0.96f);
        private static readonly Color ColShadow = new Color(0.06f, 0.04f, 0.03f, 0.92f);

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

        public static void RefreshNativeFont()
        {
            if (_activeInstance != null)
            {
                _activeInstance.ApplyFontToAllTexts();
            }
        }

        public void Toggle()
        {
            SetVisible(!IsVisible);
        }

        private void SetVisible(bool show)
        {
            EnsureCanvas();
            IsVisible = show;
            CaptureKeyboardFocus = show;
            _editingText = false;

            if (_panelRoot != null)
            {
                _panelRoot.SetActive(show);
            }

            if (show)
            {
                Cursor.visible = true;
                Cursor.lockState = CursorLockMode.None;
                _page = _session.IsActive ? MenuPage.Room : MenuPage.Main;
                _selectedIndex = 0;
                _scrollOffset = 0;
                _wasSessionActive = _session.IsActive;
                _lastMousePos = Input.mousePosition;
                _openedFrame = Time.frameCount;
                InputBridge.AbsorbMenuOpenInput();
                ApplyFontToAllTexts();
                RebuildEntries();
                RefreshVisuals();
            }
            else
            {
                SuppressGameMenuUntilFrame = Time.frameCount + 2;
            }
        }

        public void Update()
        {
            EnsureCanvas();
            UpdateCornerBadge();

            if (!IsVisible)
            {
                CaptureKeyboardFocus = false;
                return;
            }

            CaptureKeyboardFocus = true;

            // Animate subtle vintage film-grain shift at ~12fps
            if (_grainImage != null)
            {
                _grainAnimTimer += Time.unscaledDeltaTime;
                if (_grainAnimTimer >= 0.085f)
                {
                    _grainAnimTimer = 0f;
                    _grainImage.uvRect = new Rect(UnityEngine.Random.value, UnityEngine.Random.value, 4.5f, 2.6f);
                }
            }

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
            }
            else if (Time.frameCount <= _openedFrame + 1)
            {
                // Absorb opening keypress from Main Menu / F8 so item 0 is never auto-confirmed
                InputBridge.SampleRawMenuNav(false);
                _lastMousePos = Input.mousePosition;
            }
            else
            {
                HandleMenuNavigation();
                HandleMouseInteraction();
            }

            RefreshVisuals();
        }

        private void HandleMenuNavigation()
        {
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

        private void HandleMouseInteraction()
        {
            Vector3 mPos = Input.mousePosition;
            bool mouseMoved = (mPos - _lastMousePos).sqrMagnitude > 4f;
            bool clicked = Input.GetMouseButtonDown(0);
            _lastMousePos = mPos;

            if (!mouseMoved && !clicked) return;

            int visibleCount = Math.Min(MaxVisibleRows, _entries.Count - _scrollOffset);
            for (int slot = 0; slot < visibleCount; slot++)
            {
                RowVisual rv = _rowVisuals[slot];
                if (rv == null || rv.Rect == null || !rv.Root.activeSelf) continue;

                if (RectTransformUtility.RectangleContainsScreenPoint(rv.Rect, mPos, null))
                {
                    int entryIdx = _scrollOffset + slot;
                    if (entryIdx >= 0 && entryIdx < _entries.Count)
                    {
                        if (mouseMoved && _selectedIndex != entryIdx)
                        {
                            _selectedIndex = entryIdx;
                            PlaySfx("level_menu_move");
                        }
                        if (clicked)
                        {
                            _selectedIndex = entryIdx;
                            Action act = _entries[entryIdx].OnConfirm;
                            if (act != null)
                            {
                                PlaySfx("level_menu_select");
                                act();
                            }
                        }
                    }
                    break;
                }
            }
        }

        private void HandleTextEditInput()
        {
            if ((Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl)) && Input.GetKeyDown(KeyCode.V))
            {
                string clip = (GUIUtility.systemCopyBuffer ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(clip)) _editBuffer = clip;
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
                Plugin.DefaultUdpPort.Value = ParsePort();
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
                    AddEntry("创建 Steam 房间", "房主 1P", false, delegate
                    {
                        if (_session.HostSteam(Plugin.SteamFriendsOnly.Value)) NavigateTo(MenuPage.Room);
                    });
                    AddEntry("加入 Steam 好友房间", "自动扫描", false, delegate { NavigateTo(MenuPage.SteamJoinFriends); });
                    AddEntry("通过房间码加入", "Steam", false, delegate { NavigateTo(MenuPage.SteamCodeJoin); });
                    AddEntry("UDP 直连建房", "端口 " + ParsePort(), false, delegate
                    {
                        if (_session.HostUdp(ParsePort())) NavigateTo(MenuPage.Room);
                    });
                    AddEntry("UDP 直连加入", _udpHostInput, false, delegate { NavigateTo(MenuPage.UdpJoin); });
                    AddEntry("联机设置", "", false, delegate { NavigateTo(MenuPage.Settings); });
                    AddEntry("返回", "", false, delegate { SetVisible(false); });
                    break;

                case MenuPage.Room:
                    if (_session.IsHost && _session.ActiveTransport == _session.Steam)
                    {
                        AddEntry("邀请 Steam 好友", "好友列表", false, delegate { NavigateTo(MenuPage.SteamInviteFriends); });
                        AddEntry("打开 Steam 邀请浮层", "", false, delegate { _session.Steam.OpenInviteOverlay(); });
                    }

                    if (_session.ActiveTransport != null && !string.IsNullOrEmpty(_session.ActiveTransport.RoomCode))
                    {
                        bool isSteam = _session.ActiveTransport.Mode == TransportMode.SteamP2P;
                        bool hasV6 = !isSteam && _session.IsHost && !string.IsNullOrEmpty(_session.Udp.DetectedPublicIPv6);
                        string lbl = isSteam ? "复制房间码" : (hasV6 ? "复制公网 IPv6 直连地址" : "复制 UDP 地址");
                        AddEntry(lbl, _session.ActiveTransport.RoomCode, false, delegate
                        {
                            GUIUtility.systemCopyBuffer = _session.ActiveTransport.RoomCode;
                            _session.SetNotice("已复制到剪贴板：" + _session.ActiveTransport.RoomCode);
                        });
                    }

                    if (CoopSession.IsHostOnline && PlayerData.inGame)
                    {
                        AddEntry("同步房主存档与场景", "", false, delegate
                        {
                            SaveLoadoutSync.SendFullSaveAndSceneToGuest(true);
                            _session.SetNotice("已重新推送存档与当前场景");
                        });
                    }

                    AddEntry("联机设置", "", false, delegate { NavigateTo(MenuPage.Settings); });
                    AddEntry("断开联机", "返回主页", true, delegate
                    {
                        _session.Disconnect("已手动断开联机");
                        NavigateTo(MenuPage.Main);
                    });
                    AddEntry("返回游戏", "", false, delegate { SetVisible(false); });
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
                        AddEntry("加入 " + captured.Name, "可加入", false, delegate
                        {
                            if (_session.JoinSteamLobby(captured.LobbyId)) NavigateTo(MenuPage.Room);
                        });
                    }

                    if (joinable == 0)
                    {
                        AddEntry("暂无可加入的好友房间", "点此刷新", false, delegate
                        {
                            _cachedFriends = _session.Steam.ScanSteamFriends();
                            _session.SetNotice("已刷新 Steam 好友房间列表");
                        });
                    }
                    else
                    {
                        AddEntry("刷新好友列表", "", false, delegate
                        {
                            _cachedFriends = _session.Steam.ScanSteamFriends();
                            _session.SetNotice("已刷新好友列表");
                        });
                    }

                    AddEntry("改用房间码加入", "", false, delegate { NavigateTo(MenuPage.SteamCodeJoin); });
                    AddEntry("返回", "", false, GoBack);
                    break;
                }

                case MenuPage.SteamInviteFriends:
                {
                    for (int i = 0; i < _cachedFriends.Count; i++)
                    {
                        SteamFriendEntry f = _cachedFriends[i];
                        SteamFriendEntry captured = f;
                        string tag = captured.PlayingCuphead ? "茶杯头中" : "在线";
                        AddEntry("邀请 " + captured.Name, tag, false, delegate
                        {
                            if (_session.Steam.InviteFriendDirect(captured.SteamId))
                                _session.SetNotice("已向 " + captured.Name + " 发送邀请");
                            else
                                _session.SetNotice("发送邀请失败，请稍后重试或复制房间码");
                        });
                    }

                    if (_cachedFriends.Count == 0)
                    {
                        AddEntry("未发现 Steam 在线好友", "点此刷新", false, delegate
                        {
                            _cachedFriends = _session.Steam.ScanSteamFriends();
                        });
                    }
                    else
                    {
                        AddEntry("刷新好友列表", "", false, delegate
                        {
                            _cachedFriends = _session.Steam.ScanSteamFriends();
                        });
                    }

                    AddEntry("返回", "", false, GoBack);
                    break;
                }

                case MenuPage.SteamCodeJoin:
                {
                    string blink = (Mathf.FloorToInt(Time.unscaledTime * 2f) % 2 == 0) ? "_" : " ";
                    string disp = (_editingText && _editTargetKey == "roomCode")
                        ? (_editBuffer + blink)
                        : (string.IsNullOrEmpty(_roomCodeInput) ? "按确认输入" : _roomCodeInput);

                    AddEntry("房间码", disp, false, delegate { StartTextEdit("roomCode", _roomCodeInput); });
                    AddEntry("从剪贴板粘贴房间码", "", false, delegate
                    {
                        string clip = (GUIUtility.systemCopyBuffer ?? string.Empty).Trim();
                        if (!string.IsNullOrEmpty(clip))
                        {
                            _roomCodeInput = clip;
                            _session.SetNotice("已粘贴：" + clip);
                        }
                        else _session.SetNotice("剪贴板为空");
                    });
                    AddEntry("立即加入房间", "", false, delegate
                    {
                        if (_session.JoinSteamByCode(_roomCodeInput)) NavigateTo(MenuPage.Room);
                    });
                    AddEntry("返回", "", false, GoBack);
                    break;
                }

                case MenuPage.UdpJoin:
                {
                    string blink = (Mathf.FloorToInt(Time.unscaledTime * 2f) % 2 == 0) ? "_" : " ";
                    string dispIp = (_editingText && _editTargetKey == "udpHost")
                        ? (_editBuffer + blink)
                        : (string.IsNullOrEmpty(_udpHostInput) ? "127.0.0.1" : _udpHostInput);
                    string dispPort = (_editingText && _editTargetKey == "udpPort")
                        ? (_editBuffer + blink)
                        : _udpPortInput;

                    AddEntry("房主地址", dispIp, false, delegate { StartTextEdit("udpHost", _udpHostInput); });
                    AddEntry("端口", dispPort, false, delegate { StartTextEdit("udpPort", _udpPortInput); }, delegate(int dir)
                    {
                        int p = Mathf.Clamp(ParsePort() + dir, 1024, 65535);
                        _udpPortInput = p.ToString();
                        Plugin.DefaultUdpPort.Value = p;
                    });
                    AddEntry("从剪贴板粘贴地址", "", false, delegate
                    {
                        string clip = (GUIUtility.systemCopyBuffer ?? string.Empty).Trim();
                        if (!string.IsNullOrEmpty(clip))
                        {
                            _udpHostInput = clip;
                            Plugin.LastUdpHost.Value = clip;
                            _session.SetNotice("已粘贴：" + clip);
                        }
                        else _session.SetNotice("剪贴板为空");
                    });
                    AddEntry("立即直连加入", "客机 2P", false, delegate
                    {
                        int port = ParsePort();
                        Plugin.DefaultUdpPort.Value = port;
                        Plugin.LastUdpHost.Value = (_udpHostInput ?? string.Empty).Trim();
                        if (_session.JoinUdp(_udpHostInput, port)) NavigateTo(MenuPage.Room);
                    });
                    AddEntry("返回", "", false, GoBack);
                    break;
                }

                case MenuPage.Settings:
                {
                    string blink = (Mathf.FloorToInt(Time.unscaledTime * 2f) % 2 == 0) ? "_" : " ";
                    AddEntry("右上角延迟角标", Plugin.ShowLatencyHud.Value ? "开" : "关", false,
                        delegate { Plugin.ShowLatencyHud.Value = !Plugin.ShowLatencyHud.Value; },
                        delegate(int d) { Plugin.ShowLatencyHud.Value = !Plugin.ShowLatencyHud.Value; });

                    AddEntry("战斗锁定 60FPS", Plugin.Lock60FpsInBattle.Value ? "开" : "关", false,
                        delegate { Plugin.Lock60FpsInBattle.Value = !Plugin.Lock60FpsInBattle.Value; },
                        delegate(int d) { Plugin.Lock60FpsInBattle.Value = !Plugin.Lock60FpsInBattle.Value; });

                    AddEntry("Steam 房间可见性", Plugin.SteamFriendsOnly.Value ? "仅好友" : "公开", false,
                        delegate { Plugin.SteamFriendsOnly.Value = !Plugin.SteamFriendsOnly.Value; },
                        delegate(int d) { Plugin.SteamFriendsOnly.Value = !Plugin.SteamFriendsOnly.Value; });

                    string dispPort = (_editingText && _editTargetKey == "udpPort") ? (_editBuffer + blink) : _udpPortInput;
                    AddEntry("UDP 默认端口", dispPort, false,
                        delegate { StartTextEdit("udpPort", _udpPortInput); },
                        delegate(int d)
                        {
                            int p = Mathf.Clamp(ParsePort() + d, 1024, 65535);
                            _udpPortInput = p.ToString();
                            Plugin.DefaultUdpPort.Value = p;
                        });

                    AddEntry("返回", "", false, GoBack);
                    break;
                }
            }
        }

        private void AddEntry(string label, string valueText, bool isDanger, Action onConfirm, Action<int> onAdjust = null)
        {
            _entries.Add(new MenuEntry
            {
                Label = label,
                ValueText = valueText ?? string.Empty,
                IsDanger = isDanger,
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

        private void RefreshVisuals()
        {
            if (_titleText == null) return;

            _titleText.text = GetPageHeaderTitle();

            // Status metadata line
            bool isErr = false;
            if (CoopSession.IsOnlineReady)
            {
                string role = _session.IsHost ? "房主 1P" : "客机 2P";
                string detail = _session.ActiveTransport != null ? _session.ActiveTransport.ConnectionDetail : string.Empty;
                _metaText.text = string.Format("{0}  ·  {1}  ·  {2}  ·  {3} ms", role, _session.PeerDisplayName, detail, Mathf.RoundToInt(_session.RttMs));
            }
            else if (_session.IsActive && _session.ActiveTransport != null)
            {
                _metaText.text = _session.ActiveTransport.StatusText + "  ·  " + _session.ActiveTransport.ConnectionDetail;
            }
            else
            {
                if (SteamTransport.IsSteamAvailable())
                {
                    _metaText.text = "STEAM 已就绪  ·  " + _session.LocalDisplayName + "  ·  v" + Plugin.PluginVersion;
                }
                else
                {
                    isErr = true;
                    _metaText.text = "STEAM 未连通（重启 Steam 可恢复 / 可用 UDP 直连）  ·  v" + Plugin.PluginVersion;
                }
            }
            _metaText.color = isErr ? ColMetaError : ColMetaTaupe;

            // Frameless pure-typography rows (uniform spacing, zero inline rich-text baseline shift)
            int visibleCount = Math.Min(MaxVisibleRows, _entries.Count - _scrollOffset);
            float rowSpacing = 56f;
            float totalHeight = (visibleCount - 1) * rowSpacing;
            float topY = 10f + totalHeight * 0.5f;
            float lerpStep = 1f - Mathf.Exp(-18f * Time.unscaledDeltaTime);

            Color selColor = MainMenuIntegration.HasCapturedColors ? MainMenuIntegration.CapturedSelectedColor : ColSelected;
            Color unselColor = MainMenuIntegration.HasCapturedColors ? MainMenuIntegration.CapturedUnselectedColor : ColUnselected;
            if (unselColor.r < 0.35f && unselColor.g < 0.35f && unselColor.b < 0.35f)
            {
                unselColor = ColUnselected;
            }

            for (int slot = 0; slot < MaxVisibleRows; slot++)
            {
                RowVisual rv = _rowVisuals[slot];
                if (slot >= visibleCount)
                {
                    rv.Root.SetActive(false);
                    continue;
                }

                rv.Root.SetActive(true);
                int idx = _scrollOffset + slot;
                MenuEntry entry = _entries[idx];
                bool selected = (idx == _selectedIndex);

                rv.Rect.anchoredPosition = new Vector2(0f, topY - slot * rowSpacing);

                string fullLabel = string.IsNullOrEmpty(entry.ValueText)
                    ? entry.Label
                    : (entry.Label + "  ·  " + entry.ValueText);

                rv.LabelText.text = fullLabel;
                if (selected)
                {
                    rv.LabelText.color = entry.IsDanger ? ColDangerSelected : selColor;
                }
                else
                {
                    rv.LabelText.color = entry.IsDanger ? ColDangerUnselected : unselColor;
                }

                // Position crisp geometric golden diamonds symmetrically around the selected row
                // Account for LetterSpacing.ModifyVertices: letterOffset = spacing * fontSize / 100f
                if (rv.LeftDiamond != null && rv.RightDiamond != null)
                {
                    rv.LeftDiamond.gameObject.SetActive(selected);
                    rv.RightDiamond.gameObject.SetActive(selected);
                    if (selected)
                    {
                        float extraSpacingW = Mathf.Max(0, fullLabel.Length - 1) * (RowLetterSpacing * 28f / 100f);
                        float halfW = Mathf.Clamp((rv.LabelText.preferredWidth + extraSpacingW) * 0.5f + 30f, 95f, 480f);
                        rv.LeftDiamond.anchoredPosition = new Vector2(-halfW, 0f);
                        rv.RightDiamond.anchoredPosition = new Vector2(halfW, 0f);
                    }
                }

                float targetScale = selected ? 1.06f : 1.0f;
                rv.CurrentScale = Mathf.Lerp(rv.CurrentScale, targetScale, lerpStep);
                rv.Rect.localScale = new Vector3(rv.CurrentScale, rv.CurrentScale, 1f);
            }

            // Scroll hint when list exceeds 7 entries
            if (_entries.Count > MaxVisibleRows)
            {
                _scrollHintText.gameObject.SetActive(true);
                _scrollHintText.text = string.Format("—  {0} / {1}  —", _selectedIndex + 1, _entries.Count);
            }
            else
            {
                _scrollHintText.gameObject.SetActive(false);
            }

            // Toast notice
            bool showNotice = !string.IsNullOrEmpty(_session.LastNotice) && (Time.unscaledTime - _session.LastNoticeTime < 10f);
            _noticeText.gameObject.SetActive(showNotice);
            if (showNotice)
            {
                _noticeText.text = _session.LastNotice;
            }

            // Bottom Cuphead glyph prompts
            if (_editingText)
            {
                _promptLeftText.text = "直接键盘输入  ·  Ctrl+V 粘贴";
                _promptRightText.text = "Enter 确认    Esc 取消";
            }
            else
            {
                _promptLeftText.text = "↑↓ / 十字键 选择";
                _promptRightText.text = "A / Enter 确认     B / Esc 返回     " + Plugin.TogglePanelKey.Value + " 收起";
            }
        }

        private void UpdateCornerBadge()
        {
            if (_badgeRoot == null) return;

            bool show = false;
            string text = string.Empty;
            Color textCol = ColTitleCream;

            if (SceneSync.IsWaitingForPeerLoad)
            {
                show = true;
                text = "●  正在等待好友加载关卡...";
                textCol = new Color(0.96f, 0.82f, 0.36f, 1f);
            }
            else if (CoopSession.IsOnlineReady && !IsVisible)
            {
                if (Plugin.ShowLatencyHud.Value)
                {
                    show = true;
                    string role = _session.IsHost ? "1P 房主" : "2P 客机";
                    string modeTag = "Steam";
                    if (_session.ActiveTransport != null)
                    {
                        if (_session.ActiveTransport.Mode == TransportMode.DirectUdp)
                        {
                            modeTag = "UDP";
                        }
                        else if (_session.ActiveTransport == _session.Steam)
                        {
                            modeTag = _session.Steam.IsUsingRelay ? "Steam中继" : "Steam直连";
                        }
                    }
                    int rtt = Mathf.RoundToInt(_session.RttMs);
                    text = string.Format("●  {0} · {1} {2}ms · {3}", role, modeTag, rtt, Plugin.TogglePanelKey.Value);
                    textCol = rtt < 50
                        ? new Color(0.42f, 0.92f, 0.58f, 1f)
                        : (rtt < 100 ? new Color(0.96f, 0.80f, 0.32f, 1f) : new Color(0.95f, 0.44f, 0.42f, 1f));
                }
            }
            else if (!IsVisible && Level.Current == null)
            {
                show = true;
                text = _session.IsActive
                    ? ("●  联机等待中 · " + Plugin.TogglePanelKey.Value)
                    : ("远程联机 · " + Plugin.TogglePanelKey.Value);
                textCol = new Color(0.94f, 0.87f, 0.72f, 0.88f);
            }

            _badgeRoot.SetActive(show);
            if (show)
            {
                _badgeText.text = text;
                _badgeText.color = textCol;
                float extraBadgeW = Mathf.Max(0, text.Length - 1) * (SmallLetterSpacing * 15f / 100f);
                float w = Mathf.Clamp(_badgeText.preferredWidth + extraBadgeW + 30f, 130f, 430f);
                _badgeRect.sizeDelta = new Vector2(w, 30f);

                if (Input.GetMouseButtonDown(0) && Cursor.visible && RectTransformUtility.RectangleContainsScreenPoint(_badgeRect, Input.mousePosition, null))
                {
                    Toggle();
                }
            }
        }

        private string GetPageHeaderTitle()
        {
            switch (_page)
            {
                case MenuPage.Room: return "联机房间";
                case MenuPage.SteamJoinFriends: return "加入好友";
                case MenuPage.SteamInviteFriends: return "邀请好友";
                case MenuPage.SteamCodeJoin: return "房间码加入";
                case MenuPage.UdpJoin: return "UDP 极速直连";
                case MenuPage.Settings: return "联机设置";
                default: return "远程联机";
            }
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

        // ============================================================
        // Unity Native uGUI Construction (1280x720 scaled Canvas)
        // ============================================================

        private void EnsureCanvas()
        {
            if (_canvasObj != null) return;

            _activeFont = ResolveBestFont();

            _canvasObj = new GameObject("CupheadRemoteCoop_NativeUI");
            UnityEngine.Object.DontDestroyOnLoad(_canvasObj);

            Canvas canvas = _canvasObj.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 32000;

            CanvasScaler scaler = _canvasObj.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1280f, 720f);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 0.5f;

            // 1. Minimalist top-right corner badge
            _badgeRoot = new GameObject("CornerBadge");
            _badgeRoot.transform.SetParent(_canvasObj.transform, false);
            _badgeRect = _badgeRoot.AddComponent<RectTransform>();
            _badgeRect.anchorMin = new Vector2(1f, 1f);
            _badgeRect.anchorMax = new Vector2(1f, 1f);
            _badgeRect.pivot = new Vector2(1f, 1f);
            _badgeRect.anchoredPosition = new Vector2(-18f, -14f);
            _badgeRect.sizeDelta = new Vector2(180f, 30f);

            _badgeBg = _badgeRoot.AddComponent<Image>();
            _badgeBg.color = new Color(0.08f, 0.06f, 0.05f, 0.72f);

            _badgeText = CreateText(_badgeRoot.transform, "BadgeText", "", 15, FontStyle.Normal, TextAnchor.MiddleCenter, ColTitleCream, SmallLetterSpacing);
            StretchFull(_badgeText.rectTransform);

            // 2. Fullscreen Native Main Menu Style Panel Root
            _panelRoot = new GameObject("NativeMenuPanel");
            _panelRoot.transform.SetParent(_canvasObj.transform, false);
            RectTransform panelRt = _panelRoot.AddComponent<RectTransform>();
            StretchFull(panelRt);

            // Sepia radial vignette backdrop (high opacity so underlying SlotSelectScreen text never bleeds through)
            GameObject bgObj = new GameObject("SepiaVignetteBackdrop");
            bgObj.transform.SetParent(_panelRoot.transform, false);
            _backdropImage = bgObj.AddComponent<RawImage>();
            _backdropImage.texture = BuildSepiaVignetteTexture();
            StretchFull(_backdropImage.rectTransform);

            // Subtle celluloid film grain overlay
            GameObject grainObj = new GameObject("FilmGrainOverlay");
            grainObj.transform.SetParent(_panelRoot.transform, false);
            _grainImage = grainObj.AddComponent<RawImage>();
            _grainImage.texture = BuildFilmGrainTexture();
            _grainImage.color = new Color(1f, 0.96f, 0.88f, 0.055f);
            _grainImage.uvRect = new Rect(0f, 0f, 4.5f, 2.6f);
            StretchFull(_grainImage.rectTransform);

            // Header Title (LetterSpacing unit = spacing * fontSize / 100f; 24 @ 46px = ~11px clean poster spacing)
            _titleText = CreateText(_panelRoot.transform, "TitleText", "远程联机", 46, FontStyle.Normal, TextAnchor.MiddleCenter, ColTitleCream, TitleLetterSpacing);
            _titleText.rectTransform.anchorMin = new Vector2(0.5f, 1f);
            _titleText.rectTransform.anchorMax = new Vector2(0.5f, 1f);
            _titleText.rectTransform.pivot = new Vector2(0.5f, 1f);
            _titleText.rectTransform.anchoredPosition = new Vector2(0f, -58f);
            _titleText.rectTransform.sizeDelta = new Vector2(760f, 64f);
            AddDropShadow(_titleText.gameObject, new Vector2(0f, -3f));

            // Refined tapered vintage rule line
            GameObject ruleObj = new GameObject("VintageRule");
            ruleObj.transform.SetParent(_panelRoot.transform, false);
            RawImage ruleImg = ruleObj.AddComponent<RawImage>();
            ruleImg.texture = BuildTaperedRuleTexture();
            ruleImg.rectTransform.anchorMin = new Vector2(0.5f, 1f);
            ruleImg.rectTransform.anchorMax = new Vector2(0.5f, 1f);
            ruleImg.rectTransform.pivot = new Vector2(0.5f, 0.5f);
            ruleImg.rectTransform.anchoredPosition = new Vector2(0f, -132f);
            ruleImg.rectTransform.sizeDelta = new Vector2(460f, 2f);

            // Status meta line right below rule
            _metaText = CreateText(_panelRoot.transform, "MetaText", "", 18, FontStyle.Normal, TextAnchor.MiddleCenter, ColMetaTaupe, SmallLetterSpacing);
            _metaText.rectTransform.anchorMin = new Vector2(0.5f, 1f);
            _metaText.rectTransform.anchorMax = new Vector2(0.5f, 1f);
            _metaText.rectTransform.pivot = new Vector2(0.5f, 0.5f);
            _metaText.rectTransform.anchoredPosition = new Vector2(0f, -162f);
            _metaText.rectTransform.sizeDelta = new Vector2(1060f, 34f);
            AddDropShadow(_metaText.gameObject, new Vector2(0f, -2f));

            // Center frameless typography menu rows
            GameObject listRoot = new GameObject("MenuListRoot");
            listRoot.transform.SetParent(_panelRoot.transform, false);
            RectTransform listRt = listRoot.AddComponent<RectTransform>();
            listRt.anchorMin = new Vector2(0.5f, 0.5f);
            listRt.anchorMax = new Vector2(0.5f, 0.5f);
            listRt.pivot = new Vector2(0.5f, 0.5f);
            listRt.anchoredPosition = new Vector2(0f, -32f);
            listRt.sizeDelta = new Vector2(960f, 410f);

            for (int i = 0; i < MaxVisibleRows; i++)
            {
                GameObject rowObj = new GameObject("MenuRow_" + i);
                rowObj.transform.SetParent(listRoot.transform, false);
                RectTransform rt = rowObj.AddComponent<RectTransform>();
                rt.anchorMin = new Vector2(0.5f, 0.5f);
                rt.anchorMax = new Vector2(0.5f, 0.5f);
                rt.pivot = new Vector2(0.5f, 0.5f);
                rt.sizeDelta = new Vector2(900f, 48f);

                Text txt = CreateText(rowObj.transform, "Label", "", 28, FontStyle.Normal, TextAnchor.MiddleCenter, ColUnselected, RowLetterSpacing);
                StretchFull(txt.rectTransform);
                Shadow sh = AddDropShadow(txt.gameObject, new Vector2(0f, -2.5f));

                RectTransform leftD = CreateDiamondMarker(rowObj.transform, "LeftDiamond");
                RectTransform rightD = CreateDiamondMarker(rowObj.transform, "RightDiamond");

                _rowVisuals[i] = new RowVisual
                {
                    Root = rowObj,
                    Rect = rt,
                    LabelText = txt,
                    LeftDiamond = leftD,
                    RightDiamond = rightD,
                    DropShadow = sh,
                    CurrentScale = 1f
                };
            }

            // Scroll indicator
            _scrollHintText = CreateText(_panelRoot.transform, "ScrollHint", "", 15, FontStyle.Normal, TextAnchor.MiddleCenter, ColMetaTaupe, SmallLetterSpacing);
            _scrollHintText.rectTransform.anchorMin = new Vector2(0.5f, 0f);
            _scrollHintText.rectTransform.anchorMax = new Vector2(0.5f, 0f);
            _scrollHintText.rectTransform.pivot = new Vector2(0.5f, 0.5f);
            _scrollHintText.rectTransform.anchoredPosition = new Vector2(0f, 94f);
            _scrollHintText.rectTransform.sizeDelta = new Vector2(360f, 26f);

            // Live notice line
            _noticeText = CreateText(_panelRoot.transform, "NoticeText", "", 17, FontStyle.Normal, TextAnchor.MiddleCenter, ColNotice, SmallLetterSpacing);
            _noticeText.rectTransform.anchorMin = new Vector2(0.5f, 0f);
            _noticeText.rectTransform.anchorMax = new Vector2(0.5f, 0f);
            _noticeText.rectTransform.pivot = new Vector2(0.5f, 0.5f);
            _noticeText.rectTransform.anchoredPosition = new Vector2(0f, 64f);
            _noticeText.rectTransform.sizeDelta = new Vector2(1040f, 30f);
            AddDropShadow(_noticeText.gameObject, new Vector2(0f, -2f));

            // Bottom-left & Bottom-right Cuphead prompts
            _promptLeftText = CreateText(_panelRoot.transform, "PromptLeft", "", 16, FontStyle.Normal, TextAnchor.MiddleLeft, ColPrompt, SmallLetterSpacing);
            _promptLeftText.rectTransform.anchorMin = new Vector2(0f, 0f);
            _promptLeftText.rectTransform.anchorMax = new Vector2(0f, 0f);
            _promptLeftText.rectTransform.pivot = new Vector2(0f, 0f);
            _promptLeftText.rectTransform.anchoredPosition = new Vector2(32f, 22f);
            _promptLeftText.rectTransform.sizeDelta = new Vector2(460f, 28f);
            AddDropShadow(_promptLeftText.gameObject, new Vector2(0f, -1.5f));

            _promptRightText = CreateText(_panelRoot.transform, "PromptRight", "", 16, FontStyle.Normal, TextAnchor.MiddleRight, ColPrompt, SmallLetterSpacing);
            _promptRightText.rectTransform.anchorMin = new Vector2(1f, 0f);
            _promptRightText.rectTransform.anchorMax = new Vector2(1f, 0f);
            _promptRightText.rectTransform.pivot = new Vector2(1f, 0f);
            _promptRightText.rectTransform.anchoredPosition = new Vector2(-32f, 22f);
            _promptRightText.rectTransform.sizeDelta = new Vector2(680f, 28f);
            AddDropShadow(_promptRightText.gameObject, new Vector2(0f, -1.5f));

            _panelRoot.SetActive(false);
        }

        private Font ResolveBestFont()
        {
            if (MainMenuIntegration.CapturedMenuFont != null)
            {
                return MainMenuIntegration.CapturedMenuFont;
            }
            try
            {
                Font osFont = Font.CreateDynamicFontFromOSFont(new string[] { "Microsoft YaHei", "SimHei", "Arial" }, 30);
                if (osFont != null) return osFont;
            }
            catch { }
            return Resources.GetBuiltinResource<Font>("Arial.ttf");
        }

        private void ApplyFontToAllTexts()
        {
            Font best = ResolveBestFont();
            if (best == null || best == _activeFont) return;
            _activeFont = best;

            if (_titleText != null) _titleText.font = best;
            if (_metaText != null) _metaText.font = best;
            if (_scrollHintText != null) _scrollHintText.font = best;
            if (_noticeText != null) _noticeText.font = best;
            if (_promptLeftText != null) _promptLeftText.font = best;
            if (_promptRightText != null) _promptRightText.font = best;
            if (_badgeText != null) _badgeText.font = best;

            for (int i = 0; i < _rowVisuals.Length; i++)
            {
                if (_rowVisuals[i] != null && _rowVisuals[i].LabelText != null)
                {
                    _rowVisuals[i].LabelText.font = best;
                }
            }
        }

        private Text CreateText(Transform parent, string name, string content, int fontSize, FontStyle style, TextAnchor align, Color color, float letterSpacing)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(parent, false);
            Text t = go.AddComponent<Text>();
            t.font = _activeFont;
            t.text = content;
            t.fontSize = fontSize;
            t.fontStyle = style;
            t.alignment = align;
            t.color = color;
            t.supportRichText = false;
            t.horizontalOverflow = HorizontalWrapMode.Overflow;
            t.verticalOverflow = VerticalWrapMode.Overflow;

            if (letterSpacing > 0.01f)
            {
                LetterSpacing ls = go.AddComponent<LetterSpacing>();
                ls.spacing = letterSpacing;
            }
            return t;
        }

        private static RectTransform CreateDiamondMarker(Transform parent, string name)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(parent, false);
            RectTransform rt = go.AddComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.sizeDelta = new Vector2(11f, 11f);
            rt.localRotation = Quaternion.Euler(0f, 0f, 45f);

            Image img = go.AddComponent<Image>();
            img.color = new Color(0.91f, 0.745f, 0.337f, 1f);
            AddDropShadow(go, new Vector2(0f, -2f));
            go.SetActive(false);
            return rt;
        }

        private static Shadow AddDropShadow(GameObject go, Vector2 dist)
        {
            Shadow s = go.AddComponent<Shadow>();
            s.effectColor = ColShadow;
            s.effectDistance = dist;
            return s;
        }

        private static void StretchFull(RectTransform rt)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
        }

        /// <summary>
        /// Procedurally builds a smooth 1930s warm sepia-charcoal theater vignette backdrop
        /// with subtle corner theater-curtain framing, zero external image assets required.
        /// </summary>
        private static Texture2D BuildSepiaVignetteTexture()
        {
            const int w = 256;
            const int h = 144;
            Texture2D tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Clamp;

            Color centerCol = new Color(0.145f, 0.110f, 0.088f, 0.96f);
            Color edgeCol = new Color(0.040f, 0.030f, 0.025f, 0.985f);

            for (int y = 0; y < h; y++)
            {
                float ny = (y / (float)(h - 1)) * 2f - 1f;
                for (int x = 0; x < w; x++)
                {
                    float nx = (x / (float)(w - 1)) * 2f - 1f;
                    float r = Mathf.Sqrt(nx * nx * 0.85f + ny * ny * 1.15f);
                    float t = Mathf.Clamp01(r * 0.88f);
                    t = t * t * (3f - 2f * t);

                    // Subtle side curtain fold shadow at far left/right edges
                    float side = Mathf.Clamp01((Mathf.Abs(nx) - 0.68f) / 0.32f);
                    float fold = side * (0.5f + 0.5f * Mathf.Sin(nx * 26f + ny * 3f)) * 0.14f;

                    Color c = Color.Lerp(centerCol, edgeCol, t);
                    c.r = Mathf.Clamp01(c.r + fold * 0.18f);
                    c.g = Mathf.Clamp01(c.g + fold * 0.08f);
                    c.b = Mathf.Clamp01(c.b + fold * 0.05f);
                    tex.SetPixel(x, y, c);
                }
            }
            tex.Apply();
            return tex;
        }

        private static Texture2D BuildFilmGrainTexture()
        {
            const int sz = 128;
            Texture2D tex = new Texture2D(sz, sz, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Repeat;
            System.Random rng = new System.Random(1930);
            for (int y = 0; y < sz; y++)
            {
                for (int x = 0; x < sz; x++)
                {
                    float v = (float)rng.NextDouble();
                    float a = v > 0.965f ? 0.85f : (v * 0.45f);
                    tex.SetPixel(x, y, new Color(v, v, v, a));
                }
            }
            tex.Apply();
            return tex;
        }

        private static Texture2D BuildTaperedRuleTexture()
        {
            const int w = 128;
            Texture2D tex = new Texture2D(w, 1, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            for (int x = 0; x < w; x++)
            {
                float nx = (x / (float)(w - 1)) * 2f - 1f;
                float a = Mathf.Clamp01(1f - nx * nx) * 0.65f;
                tex.SetPixel(x, 0, new Color(0.95f, 0.89f, 0.75f, a));
            }
            tex.Apply();
            return tex;
        }

        public void Dispose()
        {
            if (_canvasObj != null)
            {
                UnityEngine.Object.Destroy(_canvasObj);
                _canvasObj = null;
            }
        }
    }
}
