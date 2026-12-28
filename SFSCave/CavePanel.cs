using System;
using SFS.WorldBase;
using UnityEngine;

namespace SFSCave
{

    public static class CavePanel
    {
        // 紧贴内容裁掉留白：3列按钮(128*3 + 8*2) + 左右各12 = 424；标题22 + 两排30 + 间隙/边距 = 104
        static Rect win = new Rect(12f, 120f, 424f, 136f);
        static bool visible = true;
        static string toast = "";
        static float toastUntil;

        public static Planet currentPlanet;
        public static bool brushActive;
        public static bool debugActive;

        // 自绘资源
        static Texture2D texBg, texTitle, texBtn, texBtnHover, texBtnDis;
        static Texture2D texUndo, texRedo, texClear;
        static GUIStyle labelStyle, toastStyle;
        static bool dragging;
        static Vector2 dragOff;

        // 配色（冷灰蓝，半透明）
        static readonly Color C_BG = new Color(0.10f, 0.13f, 0.18f, 0.88f);
        static readonly Color C_TITLE = new Color(0.16f, 0.21f, 0.28f, 0.96f);
        static readonly Color C_BTN = new Color(0.20f, 0.26f, 0.34f, 0.92f);
        static readonly Color C_BTN_H = new Color(0.28f, 0.36f, 0.46f, 0.96f);
        static readonly Color C_BTN_D = new Color(0.14f, 0.17f, 0.22f, 0.80f);
        static readonly Color C_INK = new Color(0.90f, 0.93f, 0.98f, 1f);
        static readonly Color C_WARN = new Color(1f, 0.76f, 0.36f, 1f);

        public static void Toggle() { visible = !visible; }
        public static void Toast(string msg, float seconds = 3f)
        {
            toast = msg; toastUntil = Time.unscaledTime + seconds;
        }

        // ---- 纹理生成（最简几何：实心矩形 / 线段 / 三角）----
        static Texture2D Solid(Color c)
        {
            var t = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            t.SetPixel(0, 0, c); t.Apply(); return t;
        }

        static Texture2D LoadIcon(string name)
        {
            try
            {
                var asm = typeof(CavePanel).Assembly;
                string res = "SFSCave.Icons." + name + ".png";
                using (var st = asm.GetManifestResourceStream(res))
                {
                    if (st == null) return null;
                    var buf = new byte[st.Length];
                    st.Read(buf, 0, buf.Length);
                    var t = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                    if (!ImageConversion.LoadImage(t, buf)) return null;
                    t.filterMode = FilterMode.Bilinear;
                    t.Apply();
                    return t;
                }
            }
            catch { return null; }
        }

        static void Init()
        {
            if (texBg != null) return;
            texBg = Solid(C_BG); texTitle = Solid(C_TITLE);
            texBtn = Solid(C_BTN); texBtnHover = Solid(C_BTN_H); texBtnDis = Solid(C_BTN_D);
            texUndo = LoadIcon("undo"); texRedo = LoadIcon("redo"); texClear = LoadIcon("clear");
            labelStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 12, normal = { textColor = C_INK },
                alignment = TextAnchor.MiddleLeft
            };
            toastStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11, normal = { textColor = C_INK },
                alignment = TextAnchor.MiddleLeft, wordWrap = true
            };
        }

        public static void OnGUI()
        {
            if (!visible) return;
            Init();
            CaveL10n.ApplyToStyle(labelStyle, 12);
            CaveL10n.ApplyToStyle(toastStyle, 11);
            var ev = Event.current;

            // 标题栏拖动（自绘，不用 GUI.Window）
            var titleRect = new Rect(win.x, win.y, win.width, 22);
            if (ev.type == EventType.MouseDown && titleRect.Contains(ev.mousePosition))
            { dragging = true; dragOff = ev.mousePosition - new Vector2(win.x, win.y); ev.Use(); }
            if (ev.type == EventType.MouseDrag && dragging)
            { win.x = ev.mousePosition.x - dragOff.x; win.y = ev.mousePosition.y - dragOff.y; ev.Use(); }
            if (ev.type == EventType.MouseUp && dragging) { dragging = false; ev.Use(); }

            // 自绘面板背景
            GUI.DrawTexture(win, texBg);
            GUI.DrawTexture(titleRect, texTitle);
            GUI.Label(new Rect(win.x + 10, win.y + 1, win.width - 20, 20),
                CaveL10n.T(CaveL10n.KTitle), labelStyle);

            var p = currentPlanet;
            int strokes = p != null ? CaveState.UndoCount(p) : 0;
            int redo = p != null ? CaveState.RedoCount(p) : 0;

            const float bw = 128f, gap = 8f;
            float x0 = win.x + 12f;
            float step = bw + gap;
            DrawBtn(new Rect(x0,            win.y + 26, bw, 30), CaveL10n.T(CaveL10n.KUndo), texUndo, strokes > 0, () => CaveBrush.RequestUndo());
            DrawBtn(new Rect(x0 + step,     win.y + 26, bw, 30), CaveL10n.T(CaveL10n.KRedo), texRedo, redo > 0, () => CaveBrush.RequestRedo());
            DrawBtn(new Rect(x0 + step * 2, win.y + 26, bw, 30), CaveL10n.T(CaveL10n.KClear), texClear, strokes > 0, () => CaveBrush.RequestClear());

            // 挖掘 / 抬高 互斥：同一时刻最多一个"开"（由 CaveBrush.CurrentMode 统一判定）
            int mode = CaveBrush.CurrentMode; // 0=关 1=挖掘 2=抬高
            DrawBtn(new Rect(x0,        win.y + 62, bw, 30), mode == 1 ? CaveL10n.T(CaveL10n.KDigOn) : CaveL10n.T(CaveL10n.KDig), null, true, () => CaveBrush.RequestToggleBrush());
            DrawBtn(new Rect(x0 + step, win.y + 62, bw, 30), debugActive ? CaveL10n.T(CaveL10n.KCollidersOn) : CaveL10n.T(CaveL10n.KCollidersOff), null, true, () => CaveBrush.RequestToggleDebug());
            DrawBtn(new Rect(x0 + step * 2, win.y + 62, bw, 30),
                CaveL10n.T(CaveL10n.KLanguage, CaveL10n.ShortLabel), null, true, () =>
                {
                    CaveL10n.Cycle();
                    Toast(CaveL10n.T(CaveL10n.KToastLanguage, CaveL10n.DisplayName));
                });

            // 第三行：地形调节（原“抬高”，职责=改高度场到笔刷位置；与挖掘互斥）
            DrawBtn(new Rect(x0, win.y + 98, bw, 30), mode == 2 ? CaveL10n.T(CaveL10n.KTerrainOn) : CaveL10n.T(CaveL10n.KTerrain), null, true, () => CaveBrush.RequestToggleElevation());

            var c = GUI.color;
            bool showToast = Time.unscaledTime < toastUntil;
            c = showToast ? C_WARN : C_INK;
            GUI.color = c;
            GUI.Label(new Rect(x0 + step, win.y + 98, step + bw, 30),
                showToast ? toast : CaveL10n.T(CaveL10n.KStatus, strokes, redo),
                showToast ? toastStyle : labelStyle);
            GUI.color = Color.white;
        }

        static void DrawBtn(Rect r, string text, Texture2D icon, bool enabled, Action onClick)
        {
            var ev = Event.current;
            bool hover = r.Contains(ev.mousePosition);
            GUI.DrawTexture(r, !enabled ? texBtnDis : (hover ? texBtnHover : texBtn));
            if (icon != null) GUI.DrawTexture(new Rect(r.x + 5, r.y + (r.height - 24) / 2, 24, 24), icon);
            var c = GUI.color;
            GUI.color = enabled ? Color.white : new Color(1, 1, 1, 0.45f);
            GUI.Label(new Rect(r.x + (icon == null ? 10 : 32), r.y, r.width - (icon == null ? 14 : 36), r.height), text, labelStyle);
            GUI.color = c;
            if (enabled && ev.type == EventType.MouseDown && r.Contains(ev.mousePosition) && ev.button == 0)
            { onClick(); ev.Use(); }
        }
    }
}
