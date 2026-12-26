using System;
using System.Collections.Generic;
using CupheadRemoteCoop.Session;
using CupheadRemoteCoop.UI;
using HarmonyLib;
using Rewired;
using UnityEngine;

namespace CupheadRemoteCoop.Sync
{
    /// <summary>
    /// Dual-loop (Update + FixedUpdate) Rewired input bridge.
    /// Latches button Down/Up edges separately for FixedUpdate so 120Hz/144Hz monitors
    /// never drop 1-frame Jump/Dash/Parry taps inside LevelPlayerMotor.FixedUpdate().
    /// </summary>
    public static class InputBridge
    {
        public struct InputSnapshot
        {
            public uint HeldMask;
            public uint DownMask;
            public uint UpMask;
            public uint FixedDownMask;
            public uint FixedUpMask;
            public float AxisX;
            public float AxisY;
            public float MenuAxisX;
            public float MenuAxisY;
        }

        public struct MenuNavInput
        {
            public bool Up;
            public bool Down;
            public bool Left;
            public bool Right;
            public bool Confirm;
            public bool Cancel;
        }

        private static readonly int[] TrackedActionIds = new int[]
        {
            (int)CupheadButton.Jump,          // 2
            (int)CupheadButton.Shoot,         // 3
            (int)CupheadButton.Super,         // 4
            (int)CupheadButton.SwitchWeapon,  // 5
            (int)CupheadButton.Lock,          // 6
            (int)CupheadButton.Dash,          // 7
            (int)CupheadButton.Pause,         // 8
            (int)CupheadButton.NextPage,      // 11
            (int)CupheadButton.PreviousPage,  // 12
            (int)CupheadButton.Accept,        // 13
            (int)CupheadButton.Cancel,        // 14
            (int)CupheadButton.EquipMenu,     // 15
            (int)CupheadButton.MenuUp,        // 16
            (int)CupheadButton.MenuLeft,      // 18
            (int)CupheadButton.MenuDown,      // 19
            (int)CupheadButton.MenuRight,     // 20
            (int)CupheadButton.Swap           // 26
        };

        private static readonly Dictionary<string, int> ActionNameCache = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly float[] LocalPressStart = new float[32];
        private static readonly float[] RemotePressStart = new float[32];

        internal static bool BypassRewiredPatch;
        internal static bool IsInFixedUpdate;

        private static InputSnapshot _local;
        private static InputSnapshot _remote;
        private static uint _pendingSendEdgeDown;
        private static bool _localInputDirty;
        private static sbyte _lastQuantAx;
        private static sbyte _lastQuantAy;

        private static uint _pendingRemoteHeld;
        private static uint _pendingRemoteEdgeDown;
        private static float _pendingRemoteAxisX;
        private static float _pendingRemoteAxisY;
        private static bool _hasRemoteInput;

        // Raw menu repeat state (supports keyboard + gamepad D-pad/stick even while game input is blocked)
        private static int _prevNavY;
        private static int _prevNavX;
        private static float _navRepeatTimerY;
        private static float _navRepeatTimerX;
        private static bool _prevConfirmHeld;
        private static bool _prevCancelHeld;

        public static InputSnapshot LocalSnapshot { get { return _local; } }
        public static InputSnapshot RemoteSnapshot { get { return _remote; } }

        public static void ResetRemoteOnly()
        {
            _remote = default(InputSnapshot);
            _pendingRemoteHeld = 0;
            _pendingRemoteEdgeDown = 0;
            _pendingRemoteAxisX = 0f;
            _pendingRemoteAxisY = 0f;
            _hasRemoteInput = false;
            Array.Clear(RemotePressStart, 0, RemotePressStart.Length);
        }

        public static void Reset()
        {
            _local = default(InputSnapshot);
            _remote = default(InputSnapshot);
            _pendingSendEdgeDown = 0;
            _localInputDirty = false;
            _lastQuantAx = 0;
            _lastQuantAy = 0;
            _pendingRemoteHeld = 0;
            _pendingRemoteEdgeDown = 0;
            _pendingRemoteAxisX = 0f;
            _pendingRemoteAxisY = 0f;
            _hasRemoteInput = false;
            IsInFixedUpdate = false;
            Array.Clear(LocalPressStart, 0, LocalPressStart.Length);
            Array.Clear(RemotePressStart, 0, RemotePressStart.Length);
        }

        public static void OnFixedUpdateBegin()
        {
            IsInFixedUpdate = true;
        }

        public static void OnFixedUpdateEnd()
        {
            // Clear FixedUpdate edge latches ONLY after all FixedUpdate motors have consumed them
            _local.FixedDownMask = 0;
            _local.FixedUpMask = 0;
            _remote.FixedDownMask = 0;
            _remote.FixedUpMask = 0;
            IsInFixedUpdate = false;
        }

        public static void SampleFrame()
        {
            IsInFixedUpdate = false;
            if (!ReInput.isReady || ReInput.players == null) return;

            bool blockLocalGameInput = CoopOverlayUI.IsVisible;

            uint prevLocalHeld = _local.HeldMask;
            uint currLocalHeld = 0;
            float ax = 0f;
            float ay = 0f;
            float max = 0f;
            float may = 0f;

            if (!blockLocalGameInput)
            {
                BypassRewiredPatch = true;
                try
                {
                    Player physical = ReInput.players.GetPlayer(0);
                    if (physical != null)
                    {
                        ax = physical.GetAxis((int)CupheadButton.MoveHorizontal);
                        ay = physical.GetAxis((int)CupheadButton.MoveVertical);
                        max = physical.GetAxis((int)CupheadButton.MenuHorizontal);
                        may = physical.GetAxis((int)CupheadButton.MenuVertical);

                        for (int i = 0; i < TrackedActionIds.Length; i++)
                        {
                            int aid = TrackedActionIds[i];
                            if (physical.GetButton(aid))
                            {
                                currLocalHeld |= (1u << aid);
                            }
                        }

                        // Synthesize MenuLeft/Right/Up/Down from analog stick & keyboard axes so 2P MapEquipUI works on BOTH gamepad & keyboard!
                        if (ax < -0.55f || max < -0.55f) currLocalHeld |= (1u << (int)CupheadButton.MenuLeft);
                        if (ax > 0.55f || max > 0.55f) currLocalHeld |= (1u << (int)CupheadButton.MenuRight);
                        if (ay > 0.55f || may > 0.55f) currLocalHeld |= (1u << (int)CupheadButton.MenuUp);
                        if (ay < -0.55f || may < -0.55f) currLocalHeld |= (1u << (int)CupheadButton.MenuDown);
                    }
                }
                finally
                {
                    BypassRewiredPatch = false;
                }
            }

            uint localDown = currLocalHeld & ~prevLocalHeld;
            uint localUp = prevLocalHeld & ~currLocalHeld;

            // On Guest, suppress local Pause from freezing simulation independently
            if (CoopSession.IsGuestOnline && Level.Current != null)
            {
                uint pauseBit = 1u << (int)CupheadButton.Pause;
                currLocalHeld &= ~pauseBit;
                localDown &= ~pauseBit;
            }

            _local.HeldMask = currLocalHeld;
            _local.DownMask = localDown;
            _local.UpMask = localUp;
            _local.FixedDownMask |= localDown;
            _local.FixedUpMask |= localUp;
            _local.AxisX = ax;
            _local.AxisY = ay;
            _local.MenuAxisX = max;
            _local.MenuAxisY = may;

            sbyte qAx = (sbyte)Mathf.Clamp(Mathf.RoundToInt(ax * 4f), -4, 4);
            sbyte qAy = (sbyte)Mathf.Clamp(Mathf.RoundToInt(ay * 4f), -4, 4);
            if (localDown != 0 || localUp != 0 || qAx != _lastQuantAx || qAy != _lastQuantAy)
            {
                _localInputDirty = true;
                _lastQuantAx = qAx;
                _lastQuantAy = qAy;
            }

            _pendingSendEdgeDown |= localDown;

            float now = Time.unscaledTime;
            for (int bit = 0; bit < 32; bit++)
            {
                uint mask = 1u << bit;
                if ((localDown & mask) != 0) LocalPressStart[bit] = now;
                else if ((currLocalHeld & mask) == 0) LocalPressStart[bit] = 0f;
            }

            // Advance remote input state
            if (_hasRemoteInput)
            {
                uint prevRemHeld = _remote.HeldMask;
                uint currRemHeld = _pendingRemoteHeld | _pendingRemoteEdgeDown;
                uint remDown = (currRemHeld & ~prevRemHeld) | _pendingRemoteEdgeDown;
                uint remUp = prevRemHeld & ~currRemHeld;

                _remote.HeldMask = currRemHeld;
                _remote.DownMask = remDown;
                _remote.UpMask = remUp;
                _remote.FixedDownMask |= remDown;
                _remote.FixedUpMask |= remUp;
                _remote.AxisX = _pendingRemoteAxisX;
                _remote.AxisY = _pendingRemoteAxisY;
                _remote.MenuAxisX = _pendingRemoteAxisX;
                _remote.MenuAxisY = _pendingRemoteAxisY;

                _pendingRemoteEdgeDown = 0;

                for (int bit = 0; bit < 32; bit++)
                {
                    uint mask = 1u << bit;
                    if ((remDown & mask) != 0) RemotePressStart[bit] = now;
                    else if ((currRemHeld & mask) == 0) RemotePressStart[bit] = 0f;
                }
            }
        }

        /// <summary>
        /// Marks Confirm/Cancel as held when opening or switching menu overlays so the key press
        /// that opened the Co-op panel from Cuphead's Main Menu never bleeds through and auto-clicks item 0.
        /// </summary>
        public static void AbsorbMenuOpenInput()
        {
            _prevConfirmHeld = true;
            _prevCancelHeld = true;
            _navRepeatTimerY = 0.34f;
            _navRepeatTimerX = 0.34f;
        }

        /// <summary>
        /// Reads raw physical Keyboard + Gamepad navigation for our F8 / Main Menu Co-op overlay.
        /// Works even when game input is suppressed and when text typing is NOT active.
        /// </summary>
        public static MenuNavInput SampleRawMenuNav(bool textEditActive)
        {
            MenuNavInput nav = default(MenuNavInput);

            int dirY = 0;
            int dirX = 0;
            bool confirmHeld = false;
            bool cancelHeld = false;

            if (!textEditActive)
            {
                if (Input.GetKey(KeyCode.UpArrow) || Input.GetKey(KeyCode.W)) dirY = -1;
                else if (Input.GetKey(KeyCode.DownArrow) || Input.GetKey(KeyCode.S)) dirY = 1;

                if (Input.GetKey(KeyCode.LeftArrow) || Input.GetKey(KeyCode.A)) dirX = -1;
                else if (Input.GetKey(KeyCode.RightArrow) || Input.GetKey(KeyCode.D)) dirX = 1;

                if (Input.GetKey(KeyCode.Return) || Input.GetKey(KeyCode.KeypadEnter) || Input.GetKey(KeyCode.Space) || Input.GetKey(KeyCode.Z))
                    confirmHeld = true;

                if (Input.GetKey(KeyCode.Escape) || Input.GetKey(KeyCode.X) || Input.GetKey(KeyCode.Backspace))
                    cancelHeld = true;
            }
            else
            {
                if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter)) nav.Confirm = true;
                if (Input.GetKeyDown(KeyCode.Escape)) nav.Cancel = true;
                _prevNavY = 0;
                _prevNavX = 0;
                _prevConfirmHeld = false;
                _prevCancelHeld = false;
                return nav;
            }

            // Also read Rewired Player 0 (supports Xbox / PlayStation / Switch / Generic gamepads!)
            if (ReInput.isReady && ReInput.players != null)
            {
                BypassRewiredPatch = true;
                try
                {
                    Player p0 = ReInput.players.GetPlayer(0);
                    if (p0 != null)
                    {
                        float mvY = p0.GetAxis((int)CupheadButton.MoveVertical);
                        float mnY = p0.GetAxis((int)CupheadButton.MenuVertical);
                        float mvX = p0.GetAxis((int)CupheadButton.MoveHorizontal);
                        float mnX = p0.GetAxis((int)CupheadButton.MenuHorizontal);

                        if (p0.GetButton((int)CupheadButton.MenuUp) || mvY > 0.55f || mnY > 0.55f) dirY = -1;
                        else if (p0.GetButton((int)CupheadButton.MenuDown) || mvY < -0.55f || mnY < -0.55f) dirY = 1;

                        if (p0.GetButton((int)CupheadButton.MenuLeft) || mvX < -0.55f || mnX < -0.55f) dirX = -1;
                        else if (p0.GetButton((int)CupheadButton.MenuRight) || mvX > 0.55f || mnX > 0.55f) dirX = 1;

                        if (p0.GetButton((int)CupheadButton.Accept) || p0.GetButton((int)CupheadButton.Jump))
                            confirmHeld = true;
                        if (p0.GetButton((int)CupheadButton.Cancel))
                            cancelHeld = true;
                    }
                }
                finally
                {
                    BypassRewiredPatch = false;
                }
            }

            float dt = Time.unscaledDeltaTime;

            if (dirY != 0)
            {
                if (dirY != _prevNavY)
                {
                    if (dirY < 0) nav.Up = true; else nav.Down = true;
                    _navRepeatTimerY = 0.34f;
                }
                else
                {
                    _navRepeatTimerY -= dt;
                    if (_navRepeatTimerY <= 0f)
                    {
                        if (dirY < 0) nav.Up = true; else nav.Down = true;
                        _navRepeatTimerY = 0.11f;
                    }
                }
            }
            else
            {
                _navRepeatTimerY = 0f;
            }
            _prevNavY = dirY;

            if (dirX != 0)
            {
                if (dirX != _prevNavX)
                {
                    if (dirX < 0) nav.Left = true; else nav.Right = true;
                    _navRepeatTimerX = 0.34f;
                }
                else
                {
                    _navRepeatTimerX -= dt;
                    if (_navRepeatTimerX <= 0f)
                    {
                        if (dirX < 0) nav.Left = true; else nav.Right = true;
                        _navRepeatTimerX = 0.11f;
                    }
                }
            }
            else
            {
                _navRepeatTimerX = 0f;
            }
            _prevNavX = dirX;

            nav.Confirm = confirmHeld && !_prevConfirmHeld;
            nav.Cancel = cancelHeld && !_prevCancelHeld;
            _prevConfirmHeld = confirmHeld;
            _prevCancelHeld = cancelHeld;

            return nav;
        }

        public static bool HasLocalInputDirty { get { return _localInputDirty; } }
        public static bool HasPendingSendEdgeDown { get { return _pendingSendEdgeDown != 0; } }

        public static bool ConsumeLocalInputDirty()
        {
            bool d = _localInputDirty;
            _localInputDirty = false;
            return d;
        }

        public static uint ConsumePendingSendEdgeDown()
        {
            uint v = _pendingSendEdgeDown;
            _pendingSendEdgeDown = 0;
            return v;
        }

        public static void ApplyRemoteInput(uint heldMask, uint edgeDownMask, float axisX, float axisY)
        {
            // Never let remote player's Pause or EquipMenu buttons locally interrupt our own screen!
            uint localOnlyBits = (1u << (int)CupheadButton.Pause) | (1u << (int)CupheadButton.EquipMenu);
            _pendingRemoteHeld = heldMask & ~localOnlyBits;
            _pendingRemoteEdgeDown |= (edgeDownMask & ~localOnlyBits);
            _pendingRemoteAxisX = axisX;
            _pendingRemoteAxisY = axisY;
            _hasRemoteInput = true;
        }

        internal static bool ShouldIntercept(Player player, out bool useLocal, out bool suppress)
        {
            useLocal = false;
            suppress = false;

            if (BypassRewiredPatch || player == null) return false;

            // Whenever our F8 / Co-op Menu is open, consume all Rewired input so the underlying game doesn't react
            if (CoopOverlayUI.IsVisible)
            {
                suppress = true;
                return true;
            }

            if (!CoopSession.IsOnlineReady) return false;

            if (!PlayerData.inGame && Map.Current == null && Level.Current == null) return false;

            int pid = player.id;
            if (pid != 0 && pid != 1) return false;

            if (CoopSession.IsHostOnline)
            {
                if (pid == 0) return false;
                useLocal = false;
                return true;
            }
            else
            {
                useLocal = (pid == 1);
                return true;
            }
        }

        internal static int ResolveActionId(string actionName)
        {
            if (string.IsNullOrEmpty(actionName)) return -1;
            int cached;
            if (ActionNameCache.TryGetValue(actionName, out cached)) return cached;

            int id = -1;
            try
            {
                if (ReInput.isReady && ReInput.mapping != null)
                {
                    id = ReInput.mapping.GetActionId(actionName);
                }
            }
            catch { }

            ActionNameCache[actionName] = id;
            return id;
        }

        internal static bool EvalButton(bool useLocal, int actionId)
        {
            InputSnapshot snap = useLocal ? _local : _remote;
            if (actionId == (int)CupheadButton.MoveHorizontal) return Mathf.Abs(snap.AxisX) > 0.35f;
            if (actionId == (int)CupheadButton.MoveVertical) return Mathf.Abs(snap.AxisY) > 0.35f;
            if (actionId == (int)CupheadButton.MenuHorizontal) return Mathf.Abs(snap.MenuAxisX) > 0.35f;
            if (actionId == (int)CupheadButton.MenuVertical) return Mathf.Abs(snap.MenuAxisY) > 0.35f;
            if (actionId < 0 || actionId >= 32) return false;
            return (snap.HeldMask & (1u << actionId)) != 0;
        }

        internal static bool EvalButtonDown(bool useLocal, int actionId)
        {
            if (actionId < 0 || actionId >= 32) return false;
            InputSnapshot snap = useLocal ? _local : _remote;
            uint mask = IsInFixedUpdate ? (snap.FixedDownMask | snap.DownMask) : snap.DownMask;
            return (mask & (1u << actionId)) != 0;
        }

        internal static bool EvalButtonUp(bool useLocal, int actionId)
        {
            if (actionId < 0 || actionId >= 32) return false;
            InputSnapshot snap = useLocal ? _local : _remote;
            uint mask = IsInFixedUpdate ? (snap.FixedUpMask | snap.UpMask) : snap.UpMask;
            return (mask & (1u << actionId)) != 0;
        }

        internal static float EvalAxis(bool useLocal, int actionId)
        {
            InputSnapshot snap = useLocal ? _local : _remote;
            if (actionId == (int)CupheadButton.MoveHorizontal) return snap.AxisX;
            if (actionId == (int)CupheadButton.MoveVertical) return snap.AxisY;
            if (actionId == (int)CupheadButton.MenuHorizontal) return snap.MenuAxisX;
            if (actionId == (int)CupheadButton.MenuVertical) return snap.MenuAxisY;
            return EvalButton(useLocal, actionId) ? 1f : 0f;
        }

        internal static bool EvalNegativeButtonDown(bool useLocal, int actionId)
        {
            InputSnapshot snap = useLocal ? _local : _remote;
            uint mask = IsInFixedUpdate ? (snap.FixedDownMask | snap.DownMask) : snap.DownMask;
            if (actionId == (int)CupheadButton.MoveHorizontal || actionId == (int)CupheadButton.MenuHorizontal)
            {
                return (mask & (1u << (int)CupheadButton.MenuLeft)) != 0;
            }
            if (actionId == (int)CupheadButton.MoveVertical || actionId == (int)CupheadButton.MenuVertical)
            {
                return (mask & (1u << (int)CupheadButton.MenuDown)) != 0;
            }
            return false;
        }

        internal static float EvalButtonTimePressed(bool useLocal, int actionId)
        {
            if (actionId < 0 || actionId >= 32) return 0f;
            if (!EvalButton(useLocal, actionId)) return 0f;
            float[] arr = useLocal ? LocalPressStart : RemotePressStart;
            float start = arr[actionId];
            return start > 0f ? Mathf.Max(0f, Time.unscaledTime - start) : 0f;
        }

        internal static bool EvalAnyButtonDown(bool useLocal)
        {
            InputSnapshot snap = useLocal ? _local : _remote;
            uint mask = IsInFixedUpdate ? (snap.FixedDownMask | snap.DownMask) : snap.DownMask;
            return mask != 0;
        }
    }

    [HarmonyPatch(typeof(Player), "GetButton", new Type[] { typeof(int) })]
    internal static class Patch_Rewired_GetButton_Int
    {
        private static bool Prefix(Player __instance, int actionId, ref bool __result)
        {
            bool useLocal, suppress;
            if (!InputBridge.ShouldIntercept(__instance, out useLocal, out suppress)) return true;
            __result = !suppress && InputBridge.EvalButton(useLocal, actionId);
            return false;
        }
    }

    [HarmonyPatch(typeof(Player), "GetButton", new Type[] { typeof(string) })]
    internal static class Patch_Rewired_GetButton_Str
    {
        private static bool Prefix(Player __instance, string actionName, ref bool __result)
        {
            bool useLocal, suppress;
            if (!InputBridge.ShouldIntercept(__instance, out useLocal, out suppress)) return true;
            __result = !suppress && InputBridge.EvalButton(useLocal, InputBridge.ResolveActionId(actionName));
            return false;
        }
    }

    [HarmonyPatch(typeof(Player), "GetButtonDown", new Type[] { typeof(int) })]
    internal static class Patch_Rewired_GetButtonDown_Int
    {
        private static bool Prefix(Player __instance, int actionId, ref bool __result)
        {
            bool useLocal, suppress;
            if (!InputBridge.ShouldIntercept(__instance, out useLocal, out suppress)) return true;
            __result = !suppress && InputBridge.EvalButtonDown(useLocal, actionId);
            return false;
        }
    }

    [HarmonyPatch(typeof(Player), "GetButtonDown", new Type[] { typeof(string) })]
    internal static class Patch_Rewired_GetButtonDown_Str
    {
        private static bool Prefix(Player __instance, string actionName, ref bool __result)
        {
            bool useLocal, suppress;
            if (!InputBridge.ShouldIntercept(__instance, out useLocal, out suppress)) return true;
            __result = !suppress && InputBridge.EvalButtonDown(useLocal, InputBridge.ResolveActionId(actionName));
            return false;
        }
    }

    [HarmonyPatch(typeof(Player), "GetButtonUp", new Type[] { typeof(int) })]
    internal static class Patch_Rewired_GetButtonUp_Int
    {
        private static bool Prefix(Player __instance, int actionId, ref bool __result)
        {
            bool useLocal, suppress;
            if (!InputBridge.ShouldIntercept(__instance, out useLocal, out suppress)) return true;
            __result = !suppress && InputBridge.EvalButtonUp(useLocal, actionId);
            return false;
        }
    }

    [HarmonyPatch(typeof(Player), "GetButtonUp", new Type[] { typeof(string) })]
    internal static class Patch_Rewired_GetButtonUp_Str
    {
        private static bool Prefix(Player __instance, string actionName, ref bool __result)
        {
            bool useLocal, suppress;
            if (!InputBridge.ShouldIntercept(__instance, out useLocal, out suppress)) return true;
            __result = !suppress && InputBridge.EvalButtonUp(useLocal, InputBridge.ResolveActionId(actionName));
            return false;
        }
    }

    [HarmonyPatch(typeof(Player), "GetAxis", new Type[] { typeof(int) })]
    internal static class Patch_Rewired_GetAxis_Int
    {
        private static bool Prefix(Player __instance, int actionId, ref float __result)
        {
            bool useLocal, suppress;
            if (!InputBridge.ShouldIntercept(__instance, out useLocal, out suppress)) return true;
            __result = suppress ? 0f : InputBridge.EvalAxis(useLocal, actionId);
            return false;
        }
    }

    [HarmonyPatch(typeof(Player), "GetAxis", new Type[] { typeof(string) })]
    internal static class Patch_Rewired_GetAxis_Str
    {
        private static bool Prefix(Player __instance, string actionName, ref float __result)
        {
            bool useLocal, suppress;
            if (!InputBridge.ShouldIntercept(__instance, out useLocal, out suppress)) return true;
            __result = suppress ? 0f : InputBridge.EvalAxis(useLocal, InputBridge.ResolveActionId(actionName));
            return false;
        }
    }

    [HarmonyPatch(typeof(Player), "GetAxisRaw", new Type[] { typeof(int) })]
    internal static class Patch_Rewired_GetAxisRaw_Int
    {
        private static bool Prefix(Player __instance, int actionId, ref float __result)
        {
            bool useLocal, suppress;
            if (!InputBridge.ShouldIntercept(__instance, out useLocal, out suppress)) return true;
            __result = suppress ? 0f : InputBridge.EvalAxis(useLocal, actionId);
            return false;
        }
    }

    [HarmonyPatch(typeof(Player), "GetAxisRaw", new Type[] { typeof(string) })]
    internal static class Patch_Rewired_GetAxisRaw_Str
    {
        private static bool Prefix(Player __instance, string actionName, ref float __result)
        {
            bool useLocal, suppress;
            if (!InputBridge.ShouldIntercept(__instance, out useLocal, out suppress)) return true;
            __result = suppress ? 0f : InputBridge.EvalAxis(useLocal, InputBridge.ResolveActionId(actionName));
            return false;
        }
    }

    [HarmonyPatch(typeof(Player), "GetNegativeButtonDown", new Type[] { typeof(string) })]
    internal static class Patch_Rewired_GetNegButtonDown_Str
    {
        private static bool Prefix(Player __instance, string actionName, ref bool __result)
        {
            bool useLocal, suppress;
            if (!InputBridge.ShouldIntercept(__instance, out useLocal, out suppress)) return true;
            __result = !suppress && InputBridge.EvalNegativeButtonDown(useLocal, InputBridge.ResolveActionId(actionName));
            return false;
        }
    }

    [HarmonyPatch(typeof(Player), "GetButtonTimePressed", new Type[] { typeof(int) })]
    internal static class Patch_Rewired_GetButtonTimePressed_Int
    {
        private static bool Prefix(Player __instance, int actionId, ref float __result)
        {
            bool useLocal, suppress;
            if (!InputBridge.ShouldIntercept(__instance, out useLocal, out suppress)) return true;
            __result = suppress ? 0f : InputBridge.EvalButtonTimePressed(useLocal, actionId);
            return false;
        }
    }

    [HarmonyPatch(typeof(Player), "GetAnyButtonDown")]
    internal static class Patch_Rewired_GetAnyButtonDown
    {
        private static bool Prefix(Player __instance, ref bool __result)
        {
            bool useLocal, suppress;
            if (!InputBridge.ShouldIntercept(__instance, out useLocal, out suppress)) return true;
            __result = !suppress && InputBridge.EvalAnyButtonDown(useLocal);
            return false;
        }
    }
}
