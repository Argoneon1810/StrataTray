using System;
using System.Drawing;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace StrataTray.UI
{
    sealed class ThemePalette
    {
        public readonly bool IsDark;
        public readonly Color Bg;
        public readonly Color Surface;
        public readonly Color Surface2;
        public readonly Color Line;
        public readonly Color Ink;
        public readonly Color Muted;
        public readonly Color Accent;
        public readonly Color Info;
        public readonly Color Warn;
        public readonly Color Danger;
        public readonly Color Unloaded;
        public readonly Color ControlHover;
        public readonly Color SelectionBg;

        ThemePalette(
            bool isDark,
            string bg, string surface, string surface2, string line,
            string ink, string muted,
            string accent, string info, string warn, string danger, string unloaded,
            string controlHover, string selectionBg)
        {
            IsDark = isDark;
            Bg = ColorTranslator.FromHtml(bg);
            Surface = ColorTranslator.FromHtml(surface);
            Surface2 = ColorTranslator.FromHtml(surface2);
            Line = ColorTranslator.FromHtml(line);
            Ink = ColorTranslator.FromHtml(ink);
            Muted = ColorTranslator.FromHtml(muted);
            Accent = ColorTranslator.FromHtml(accent);
            Info = ColorTranslator.FromHtml(info);
            Warn = ColorTranslator.FromHtml(warn);
            Danger = ColorTranslator.FromHtml(danger);
            Unloaded = ColorTranslator.FromHtml(unloaded);
            ControlHover = ColorTranslator.FromHtml(controlHover);
            SelectionBg = ColorTranslator.FromHtml(selectionBg);
        }

        // Strata Web dark tokens (serve/web/tokens.css).
        public static readonly ThemePalette Dark = new ThemePalette(
            true,
            "#0e1113", "#161a1d", "#1d2226", "#2a3036",
            "#eef1f3", "#8e979f",
            "#34d399", "#3aa9ff", "#f5b53d", "#ff5a6e", "#50575e",
            "#252b30", "#182d27");

        // High-contrast light counterpart for Windows Light Mode.
        public static readonly ThemePalette Light = new ThemePalette(
            false,
            "#f4f6f8", "#ffffff", "#eaedf1", "#cfd7df",
            "#11161b", "#5c6670",
            "#047857", "#0284c7", "#d97706", "#dc2626", "#8c96a0",
            "#dde3ea", "#d9f3e7");

        public Color ForState(string state)
        {
            switch (state)
            {
                case "reading": return Info;
                case "generating": return Accent;
                case "queued": return Warn;
                case "error": return Danger;
                case "unloaded": return Unloaded;
                default: return Muted;
            }
        }
    }

    static class SystemTheme
    {
        const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        const int DwmwaUseImmersiveDarkMode = 20;
        const int DwmwaUseImmersiveDarkModeLegacy = 19;

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        public static bool ReadAppsUseDark()
        {
            return ReadRegistryDark("AppsUseLightTheme", true);
        }

        public static bool ReadSystemUseDark()
        {
            return ReadRegistryDark("SystemUsesLightTheme", ReadAppsUseDark());
        }

        static bool ReadRegistryDark(string valueName, bool fallbackDark)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey))
                {
                    if (key == null) return fallbackDark;
                    object raw = key.GetValue(valueName);
                    if (raw is int) return ((int)raw) == 0;
                }
            }
            catch { }
            return fallbackDark;
        }

        public static void ApplyTitleBar(IntPtr handle, bool isDark)
        {
            if (handle == IntPtr.Zero) return;
            try
            {
                int val = isDark ? 1 : 0;
                if (DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref val, sizeof(int)) != 0)
                    DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkModeLegacy, ref val, sizeof(int));
            }
            catch { }
        }
    }

    // Active UI palette following Windows system theme (AppsUseLightTheme / SystemUsesLightTheme).
    static class Palette
    {
        static ThemePalette current;
        static ThemePalette trayCurrent;

        static Palette()
        {
            RefreshFromSystem();
        }

        public static ThemePalette Current { get { return current; } }
        public static ThemePalette TrayCurrent { get { return trayCurrent; } }
        public static bool IsDark { get { return current.IsDark; } }

        public static Color Bg { get { return current.Bg; } }
        public static Color Surface { get { return current.Surface; } }
        public static Color Surface2 { get { return current.Surface2; } }
        public static Color Line { get { return current.Line; } }
        public static Color Ink { get { return current.Ink; } }
        public static Color Muted { get { return current.Muted; } }
        public static Color Accent { get { return current.Accent; } }
        public static Color Info { get { return current.Info; } }
        public static Color Warn { get { return current.Warn; } }
        public static Color Danger { get { return current.Danger; } }
        public static Color Unloaded { get { return current.Unloaded; } }
        public static Color ControlHover { get { return current.ControlHover; } }
        public static Color SelectionBg { get { return current.SelectionBg; } }

        public static Color ForState(string state) { return current.ForState(state); }

        public static bool RefreshFromSystem()
        {
            var nextApp = SystemTheme.ReadAppsUseDark() ? ThemePalette.Dark : ThemePalette.Light;
            var nextTray = SystemTheme.ReadSystemUseDark() ? ThemePalette.Dark : ThemePalette.Light;
            bool changed = current != nextApp || trayCurrent != nextTray;
            current = nextApp;
            trayCurrent = nextTray;
            return changed;
        }

        public static void SetThemeForTest(bool appDark, bool trayDark)
        {
            current = appDark ? ThemePalette.Dark : ThemePalette.Light;
            trayCurrent = trayDark ? ThemePalette.Dark : ThemePalette.Light;
        }
    }
}
