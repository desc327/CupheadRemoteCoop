using System;
using System.Collections.Generic;
using System.Reflection;
using CupheadRemoteCoop.UI;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace CupheadRemoteCoop.Sync
{
    /// <summary>
    /// 1. Keeps mouse cursor visible while our F8 Co-op menu is open (Cuphead.Update hides it in fullscreen).
    /// 2. Injects a native "远程联机" item directly into Cuphead's Main Menu (SlotSelectScreen)
    ///    so keyboard & gamepad users can open Co-op straight from the title menu just like START/OPTIONS.
    /// </summary>
    internal static class MainMenuIntegration
    {
        internal const int CustomMenuItemId = 99;

        internal static readonly FieldInfo MainMenuItemsField = AccessTools.Field(typeof(SlotSelectScreen), "mainMenuItems");
        internal static readonly FieldInfo AvailableItemsField = AccessTools.Field(typeof(SlotSelectScreen), "_availableMainMenuItems");
        internal static readonly FieldInfo SelectionField = AccessTools.Field(typeof(SlotSelectScreen), "_mainMenuSelection");
        internal static readonly MethodInfo GetButtonDownMethod = AccessTools.Method(typeof(SlotSelectScreen), "GetButtonDown", new Type[] { typeof(CupheadButton) });
        internal static readonly FieldInfo TimeSinceStartField = AccessTools.Field(typeof(SlotSelectScreen), "timeSinceStart");
        internal static readonly FieldInfo SelectedColorField = AccessTools.Field(typeof(SlotSelectScreen), "mainMenuSelectedColor");
        internal static readonly FieldInfo UnselectedColorField = AccessTools.Field(typeof(SlotSelectScreen), "mainMenuUnselectedColor");
        internal static readonly Type MainMenuItemEnumType = typeof(SlotSelectScreen).GetNestedType("MainMenuItem", BindingFlags.Public | BindingFlags.NonPublic);

        internal static Font CapturedMenuFont;
        internal static Color CapturedSelectedColor = new Color(1f, 0.985f, 0.94f, 1f);
        internal static Color CapturedUnselectedColor = new Color(0.62f, 0.57f, 0.50f, 1f);
        internal static bool HasCapturedColors;

        internal static void InjectMainMenuItem(SlotSelectScreen screen)
        {
            if (screen == null || MainMenuItemsField == null || AvailableItemsField == null || MainMenuItemEnumType == null) return;

            try
            {
                Text[] items = MainMenuItemsField.GetValue(screen) as Text[];
                Array avail = AvailableItemsField.GetValue(screen) as Array;
                if (items == null || avail == null || items.Length == 0 || items.Length != avail.Length) return;

                // Prevent double injection
                for (int i = 0; i < avail.Length; i++)
                {
                    if (Convert.ToInt32(avail.GetValue(i)) == CustomMenuItemId) return;
                }

                Text template = items[0];
                if (template == null || template.transform.parent == null) return;

                // Capture Cuphead's real official menu font & highlight colors so our uGUI Co-op screen matches 1:1
                if (template.font != null)
                {
                    CapturedMenuFont = template.font;
                    Plugin.Log.LogInfo("[MainMenu] 已捕获主菜单字体: " + template.font.name + " (style=" + template.fontStyle + ", size=" + template.fontSize + ")");
                }
                if (SelectedColorField != null && UnselectedColorField != null)
                {
                    try
                    {
                        CapturedSelectedColor = (Color)SelectedColorField.GetValue(screen);
                        CapturedUnselectedColor = (Color)UnselectedColorField.GetValue(screen);
                        HasCapturedColors = true;
                    }
                    catch { }
                }
                CoopOverlayUI.RefreshNativeFont();

                GameObject cloneObj = UnityEngine.Object.Instantiate(template.gameObject, template.transform.parent);
                cloneObj.name = "OnlineCoopMenuItem";
                cloneObj.SetActive(true);

                // Remove localization helper on clone so game localization doesn't overwrite our label
                Component[] comps = cloneObj.GetComponents<Component>();
                for (int i = 0; i < comps.Length; i++)
                {
                    if (comps[i] != null && comps[i].GetType().Name.IndexOf("Localiz", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        UnityEngine.Object.Destroy(comps[i]);
                    }
                }

                Text coopText = cloneObj.GetComponent<Text>();
                if (coopText == null) return;
                coopText.text = "远程联机";

                int insertIdx = Math.Min(1, items.Length);
                cloneObj.transform.SetSiblingIndex(template.transform.GetSiblingIndex() + 1);

                List<Text> newItems = new List<Text>(items);
                newItems.Insert(insertIdx, coopText);

                Array newAvail = Array.CreateInstance(MainMenuItemEnumType, avail.Length + 1);
                for (int i = 0; i < insertIdx; i++) newAvail.SetValue(avail.GetValue(i), i);
                newAvail.SetValue(Enum.ToObject(MainMenuItemEnumType, CustomMenuItemId), insertIdx);
                for (int i = insertIdx; i < avail.Length; i++) newAvail.SetValue(avail.GetValue(i), i + 1);

                MainMenuItemsField.SetValue(screen, newItems.ToArray());
                AvailableItemsField.SetValue(screen, newAvail);

                // If parent doesn't use a VerticalLayoutGroup, evenly distribute vertical positions cleanly
                if (template.transform.parent.GetComponent<VerticalLayoutGroup>() == null && items.Length >= 2)
                {
                    RectTransform firstRt = items[0].rectTransform;
                    RectTransform lastRt = items[items.Length - 1].rectTransform;
                    float topY = firstRt.anchoredPosition.y;
                    float bottomY = lastRt.anchoredPosition.y;
                    float totalSpan = topY - bottomY;
                    float step = newItems.Count > 1 ? totalSpan / (newItems.Count - 1) : 48f;
                    // Slightly expand span if too cramped
                    if (Mathf.Abs(step) < 38f)
                    {
                        step = 42f;
                        topY += 16f;
                    }
                    for (int i = 0; i < newItems.Count; i++)
                    {
                        Vector2 p = newItems[i].rectTransform.anchoredPosition;
                        p.y = topY - step * i;
                        newItems[i].rectTransform.anchoredPosition = p;
                    }
                }

                Plugin.Log.LogInfo("[MainMenu] 已在主菜单注入「远程联机」选项（支持键盘与手柄直接选择）");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[MainMenu] 主菜单注入失败（仍可按 F8 打开）: " + ex.Message);
            }
        }
    }

    [HarmonyPatch(typeof(Cuphead), "Update")]
    internal static class Patch_Cuphead_Update_Cursor
    {
        private static void Postfix()
        {
            if (CoopOverlayUI.IsVisible)
            {
                Cursor.visible = true;
                Cursor.lockState = CursorLockMode.None;
            }
        }
    }

    [HarmonyPatch(typeof(SlotSelectScreen), "Awake")]
    internal static class Patch_SlotSelectScreen_Awake
    {
        private static void Postfix(SlotSelectScreen __instance)
        {
            MainMenuIntegration.InjectMainMenuItem(__instance);
        }
    }

    [HarmonyPatch(typeof(SlotSelectScreen), "Update")]
    internal static class Patch_SlotSelectScreen_Update
    {
        private static bool Prefix()
        {
            // Pause underlying main menu / slot select input while Co-op overlay is open or just closed
            return !CoopOverlayUI.IsVisible && Time.frameCount > CoopOverlayUI.SuppressGameMenuUntilFrame;
        }
    }

    [HarmonyPatch(typeof(SlotSelectScreen), "UpdateMainMenu")]
    internal static class Patch_SlotSelectScreen_UpdateMainMenu
    {
        private static bool Prefix(SlotSelectScreen __instance)
        {
            if (CoopOverlayUI.IsVisible) return false;
            if (MainMenuIntegration.AvailableItemsField == null
                || MainMenuIntegration.SelectionField == null
                || MainMenuIntegration.GetButtonDownMethod == null)
            {
                return true;
            }

            try
            {
                if (MainMenuIntegration.TimeSinceStartField != null)
                {
                    float t = (float)MainMenuIntegration.TimeSinceStartField.GetValue(__instance);
                    if (t < 0.75f) return true;
                }

                bool acceptDown = (bool)MainMenuIntegration.GetButtonDownMethod.Invoke(__instance, new object[] { CupheadButton.Accept });
                if (!acceptDown) return true;

                int sel = (int)MainMenuIntegration.SelectionField.GetValue(__instance);
                Array avail = MainMenuIntegration.AvailableItemsField.GetValue(__instance) as Array;
                if (avail != null && sel >= 0 && sel < avail.Length)
                {
                    if (Convert.ToInt32(avail.GetValue(sel)) == MainMenuIntegration.CustomMenuItemId)
                    {
                        try { AudioManager.Play("level_menu_select"); } catch { }
                        CoopOverlayUI.Open();
                        return false;
                    }
                }
            }
            catch { }

            return true;
        }
    }
}
