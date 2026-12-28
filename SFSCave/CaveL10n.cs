using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEngine;

namespace SFSCave
{
    // Mod UI localization. Language is auto-detected from SFS's own language setting,
    // can be overridden from the panel, and the choice is persisted in PlayerPrefs.
    public static class CaveL10n
    {
        public const string KTitle = "title";
        public const string KUndo = "undo";
        public const string KRedo = "redo";
        public const string KClear = "clear";
        public const string KDig = "dig";
        public const string KDigOn = "digOn";
        public const string KTerrain = "terrain";
        public const string KTerrainOn = "terrainOn";
        public const string KCollidersOn = "collidersOn";
        public const string KCollidersOff = "collidersOff";
        public const string KStatus = "status";
        public const string KLanguage = "language";
        public const string KToastDigOn = "toastDigOn";
        public const string KToastTerrainOn = "toastTerrainOn";
        public const string KToastBrushOff = "toastBrushOff";
        public const string KToastDebugOn = "toastDebugOn";
        public const string KToastDebugOff = "toastDebugOff";
        public const string KToastUndoRejected = "toastUndoRejected";
        public const string KToastUndoDone = "toastUndoDone";
        public const string KToastRedoEmpty = "toastRedoEmpty";
        public const string KToastRedoDone = "toastRedoDone";
        public const string KToastClearDone = "toastClearDone";
        public const string KToastLanguage = "toastLanguage";

        static readonly string[] Codes = { "en", "zh", "es", "fr", "de", "pt", "ru", "ja" };
        static readonly string[] DisplayNames =
            { "English", "简体中文", "Español", "Français", "Deutsch", "Português", "Русский", "日本語" };
        static readonly string[] ShortLabels =
            { "EN", "中文", "ES", "FR", "DE", "PT", "RU", "JA" };
        const string PrefsKey = "SFSCave.Language";

        static readonly Dictionary<string, Dictionary<string, string>> Strings =
            new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["en"] = new Dictionary<string, string>
                {
                    [KTitle] = "SFSCave · Caves",
                    [KUndo] = "Undo", [KRedo] = "Redo", [KClear] = "Clear",
                    [KDig] = "Dig", [KDigOn] = "[Dig] ON",
                    [KTerrain] = "Terrain", [KTerrainOn] = "[Terrain] ON",
                    [KCollidersOn] = "Colliders: ON", [KCollidersOff] = "Colliders: OFF",
                    [KStatus] = "Strokes:{0}  Redo:{1}",
                    [KLanguage] = "Language: {0}",
                    [KToastDigOn] = "Digging: ON",
                    [KToastTerrainOn] = "Terrain: ON",
                    [KToastBrushOff] = "Brush: OFF",
                    [KToastDebugOn] = "Collider debug: ON",
                    [KToastDebugOff] = "Collider debug: OFF",
                    [KToastUndoRejected] = "Undo blocked: rocket is inside the cave stroke",
                    [KToastUndoDone] = "Undid one stroke",
                    [KToastRedoEmpty] = "Nothing to redo",
                    [KToastRedoDone] = "Redid one stroke",
                    [KToastClearDone] = "Cleared all strokes",
                    [KToastLanguage] = "Language: {0}",
                },
                ["zh"] = new Dictionary<string, string>
                {
                    [KTitle] = "SFSCave 洞穴",
                    [KUndo] = "撤销", [KRedo] = "重做", [KClear] = "清空",
                    [KDig] = "挖掘", [KDigOn] = "[挖] 开",
                    [KTerrain] = "地形调节", [KTerrainOn] = "[调] 开",
                    [KCollidersOn] = "碰撞线 · 开", [KCollidersOff] = "碰撞线 · 关",
                    [KStatus] = "笔画:{0}  重做:{1}",
                    [KLanguage] = "语言: {0}",
                    [KToastDigOn] = "挖掘：开",
                    [KToastTerrainOn] = "地形调节：开",
                    [KToastBrushOff] = "笔刷：关",
                    [KToastDebugOn] = "碰撞诊断：开",
                    [KToastDebugOff] = "碰撞诊断：关",
                    [KToastUndoRejected] = "拒绝撤销：火箭在该洞内，撤销会将其填埋",
                    [KToastUndoDone] = "已撤销一笔",
                    [KToastRedoEmpty] = "无可重做",
                    [KToastRedoDone] = "已重做一笔",
                    [KToastClearDone] = "已清空所有笔画",
                    [KToastLanguage] = "语言：{0}",
                },
                ["es"] = new Dictionary<string, string>
                {
                    [KTitle] = "SFSCave · Cuevas",
                    [KUndo] = "Deshacer", [KRedo] = "Rehacer", [KClear] = "Limpiar",
                    [KDig] = "Excavar", [KDigOn] = "Excavar ON",
                    [KTerrain] = "Terreno", [KTerrainOn] = "Terreno ON",
                    [KCollidersOn] = "Colisiones: ON", [KCollidersOff] = "Colisiones: OFF",
                    [KStatus] = "Trazos:{0}  Rehacer:{1}",
                    [KLanguage] = "Idioma: {0}",
                    [KToastDigOn] = "Excavación: ON",
                    [KToastTerrainOn] = "Terreno: ON",
                    [KToastBrushOff] = "Pincel: OFF",
                    [KToastDebugOn] = "Depuración: ON",
                    [KToastDebugOff] = "Depuración: OFF",
                    [KToastUndoRejected] = "Deshacer bloqueado: el cohete está dentro de la cueva",
                    [KToastUndoDone] = "Se deshizo un trazo",
                    [KToastRedoEmpty] = "Nada que rehacer",
                    [KToastRedoDone] = "Se rehízo un trazo",
                    [KToastClearDone] = "Se borraron todos los trazos",
                    [KToastLanguage] = "Idioma: {0}",
                },
                ["fr"] = new Dictionary<string, string>
                {
                    [KTitle] = "SFSCave · Grottes",
                    [KUndo] = "Annuler", [KRedo] = "Rétablir", [KClear] = "Effacer",
                    [KDig] = "Creuser", [KDigOn] = "Creuser ON",
                    [KTerrain] = "Terrain", [KTerrainOn] = "Terrain ON",
                    [KCollidersOn] = "Collisions : ON", [KCollidersOff] = "Collisions : OFF",
                    [KStatus] = "Tracés:{0}  Rétablir:{1}",
                    [KLanguage] = "Langue : {0}",
                    [KToastDigOn] = "Creusement : ON",
                    [KToastTerrainOn] = "Terrain : ON",
                    [KToastBrushOff] = "Pinceau : OFF",
                    [KToastDebugOn] = "Debug collision : ON",
                    [KToastDebugOff] = "Debug collision : OFF",
                    [KToastUndoRejected] = "Annulation refusée : la fusée est dans la grotte",
                    [KToastUndoDone] = "Un tracé annulé",
                    [KToastRedoEmpty] = "Rien à rétablir",
                    [KToastRedoDone] = "Un tracé rétabli",
                    [KToastClearDone] = "Tous les tracés effacés",
                    [KToastLanguage] = "Langue : {0}",
                },
                ["de"] = new Dictionary<string, string>
                {
                    [KTitle] = "SFSCave · Höhlen",
                    [KUndo] = "Rückgängig", [KRedo] = "Wiederholen", [KClear] = "Löschen",
                    [KDig] = "Graben", [KDigOn] = "Graben AN",
                    [KTerrain] = "Gelände", [KTerrainOn] = "Gelände AN",
                    [KCollidersOn] = "Kollision: AN", [KCollidersOff] = "Kollision: AUS",
                    [KStatus] = "Striche:{0}  Wieder:{1}",
                    [KLanguage] = "Sprache: {0}",
                    [KToastDigOn] = "Graben: AN",
                    [KToastTerrainOn] = "Gelände: AN",
                    [KToastBrushOff] = "Pinsel: AUS",
                    [KToastDebugOn] = "Kollisions-Debug: AN",
                    [KToastDebugOff] = "Kollisions-Debug: AUS",
                    [KToastUndoRejected] = "Rückgängig blockiert: Rakete befindet sich in der Höhle",
                    [KToastUndoDone] = "Ein Strich rückgängig",
                    [KToastRedoEmpty] = "Nichts zu wiederholen",
                    [KToastRedoDone] = "Ein Strich wiederholt",
                    [KToastClearDone] = "Alle Striche gelöscht",
                    [KToastLanguage] = "Sprache: {0}",
                },
                ["pt"] = new Dictionary<string, string>
                {
                    [KTitle] = "SFSCave · Cavernas",
                    [KUndo] = "Desfazer", [KRedo] = "Refazer", [KClear] = "Limpar",
                    [KDig] = "Escavar", [KDigOn] = "Escavar ON",
                    [KTerrain] = "Terreno", [KTerrainOn] = "Terreno ON",
                    [KCollidersOn] = "Colisões: ON", [KCollidersOff] = "Colisões: OFF",
                    [KStatus] = "Traços:{0}  Refazer:{1}",
                    [KLanguage] = "Idioma: {0}",
                    [KToastDigOn] = "Escavação: ON",
                    [KToastTerrainOn] = "Terreno: ON",
                    [KToastBrushOff] = "Pincel: OFF",
                    [KToastDebugOn] = "Depuração: ON",
                    [KToastDebugOff] = "Depuração: OFF",
                    [KToastUndoRejected] = "Desfazer bloqueado: foguete dentro da caverna",
                    [KToastUndoDone] = "Um traço desfeito",
                    [KToastRedoEmpty] = "Nada para refazer",
                    [KToastRedoDone] = "Um traço refeito",
                    [KToastClearDone] = "Todos os traços apagados",
                    [KToastLanguage] = "Idioma: {0}",
                },
                ["ru"] = new Dictionary<string, string>
                {
                    [KTitle] = "SFSCave · Пещеры",
                    [KUndo] = "Отмена", [KRedo] = "Повтор", [KClear] = "Очистить",
                    [KDig] = "Копать", [KDigOn] = "Копать ВКЛ",
                    [KTerrain] = "Рельеф", [KTerrainOn] = "Рельеф ВКЛ",
                    [KCollidersOn] = "Коллизии: ВКЛ", [KCollidersOff] = "Коллизии: ВЫКЛ",
                    [KStatus] = "Штрихи:{0}  Повтор:{1}",
                    [KLanguage] = "Язык: {0}",
                    [KToastDigOn] = "Копка: ВКЛ",
                    [KToastTerrainOn] = "Рельеф: ВКЛ",
                    [KToastBrushOff] = "Кисть: ВЫКЛ",
                    [KToastDebugOn] = "Отладка коллизий: ВКЛ",
                    [KToastDebugOff] = "Отладка коллизий: ВЫКЛ",
                    [KToastUndoRejected] = "Отмена заблокирована: ракета внутри пещеры",
                    [KToastUndoDone] = "Штрих отменён",
                    [KToastRedoEmpty] = "Нечего повторять",
                    [KToastRedoDone] = "Штрих повторён",
                    [KToastClearDone] = "Все штрихи очищены",
                    [KToastLanguage] = "Язык: {0}",
                },
                ["ja"] = new Dictionary<string, string>
                {
                    [KTitle] = "SFSCave · 洞窟",
                    [KUndo] = "元に戻す", [KRedo] = "やり直す", [KClear] = "クリア",
                    [KDig] = "挖掘", [KDigOn] = "挖掘 ON",
                    [KTerrain] = "地形", [KTerrainOn] = "地形 ON",
                    [KCollidersOn] = "判定: ON", [KCollidersOff] = "判定: OFF",
                    [KStatus] = "ストローク:{0}  やり直し:{1}",
                    [KLanguage] = "言語: {0}",
                    [KToastDigOn] = "挖掘: ON",
                    [KToastTerrainOn] = "地形調整: ON",
                    [KToastBrushOff] = "ブラシ: OFF",
                    [KToastDebugOn] = "判定デバッグ: ON",
                    [KToastDebugOff] = "判定デバッグ: OFF",
                    [KToastUndoRejected] = "元に戻せません：ロケットが洞窟内にあります",
                    [KToastUndoDone] = "1つ元に戻しました",
                    [KToastRedoEmpty] = "やり直しはありません",
                    [KToastRedoDone] = "1つやり直しました",
                    [KToastClearDone] = "すべてクリアしました",
                    [KToastLanguage] = "言語: {0}",
                },
            };

        static int index = -1;
        static Font uiFont;

        public static string Code { get { Init(); return Codes[index]; } }
        public static string DisplayName { get { Init(); return DisplayNames[index]; } }
        public static string ShortLabel { get { Init(); return ShortLabels[index]; } }
        public static Font UiFont { get { Init(); return uiFont; } }

        public static void Init()
        {
            if (index >= 0) return;
            string saved = null;
            try { saved = PlayerPrefs.GetString(PrefsKey, ""); } catch { }
            index = Find(saved) ?? DetectFromGame();
            ApplyFont();
        }

        // Called by the panel's language button. Cycles through all supported languages.
        public static void Cycle()
        {
            Init();
            index = (index + 1) % Codes.Length;
            try { PlayerPrefs.SetString(PrefsKey, Codes[index]); PlayerPrefs.Save(); } catch { }
            ApplyFont();
        }

        public static string T(string key, params object[] args)
        {
            Init();
            Dictionary<string, string> table;
            string value;
            if (Strings.TryGetValue(Codes[index], out table) && table.TryGetValue(key, out value))
            {
                if (args == null || args.Length == 0) return value;
                try { return string.Format(CultureInfo.InvariantCulture, value, args); }
                catch { return value; }
            }
            // English fallback for any missing key.
            if (Strings["en"].TryGetValue(key, out value))
            {
                if (args == null || args.Length == 0) return value;
                try { return string.Format(CultureInfo.InvariantCulture, value, args); }
                catch { return value; }
            }
            return key;
        }

        public static void ApplyToStyle(GUIStyle style, int size)
        {
            Init();
            if (style == null) return;
            style.fontSize = size;
            Font target = uiFont ?? GUI.skin.label.font;
            if (!ReferenceEquals(style.font, target)) style.font = target;
        }

        static int? Find(string code)
        {
            if (string.IsNullOrEmpty(code)) return null;
            for (int i = 0; i < Codes.Length; i++)
                if (Codes[i].Equals(code.Trim(), StringComparison.OrdinalIgnoreCase)) return i;
            return null;
        }

        // Read the in-game language (SFS.Translations.LanguageSettings.main.settings.codeName).
        // Falls back to UI culture, then English.
        static int DetectFromGame()
        {
            try
            {
                var t = Type.GetType("SFS.Translations.LanguageSettings, Assembly-CSharp");
                var main = t != null ? t.GetField("main", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) : null;
                var settings = main != null ? t.GetField("settings", BindingFlags.Public | BindingFlags.Instance)?.GetValue(main) : null;
                var code = settings != null
                    ? settings.GetType().GetField("codeName", BindingFlags.Public | BindingFlags.Instance)?.GetValue(settings) as string
                    : null;
                var matched = MatchGameName(code);
                if (matched.HasValue) return matched.Value;
            }
            catch { }
            try
            {
                var two = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
                var matched = Find(two);
                if (matched.HasValue) return matched.Value;
            }
            catch { }
            return 0;
        }

        static int? MatchGameName(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            string s = name.ToLowerInvariant();
            if (s.Contains("chinese") || s.Contains("中文") || s == "zh") return 1;
            if (s.Contains("spanish") || s.Contains("espa") || s == "es") return 2;
            if (s.Contains("french") || s.Contains("fran") || s == "fr") return 3;
            if (s.Contains("german") || s.Contains("deutsch") || s == "de") return 4;
            if (s.Contains("brazilian") || s.Contains("portu") || s == "pt") return 5;
            if (s.Contains("russian") || s.Contains("рус") || s == "ru") return 6;
            if (s.Contains("japanese") || s.Contains("日本") || s == "ja") return 7;
            if (s.Contains("english") || s == "en") return 0;
            return null;
        }

        // Unity's built-in IMGUI Arial has no CJK glyphs; load a dynamic OS font for zh/ja.
        static void ApplyFont()
        {
            uiFont = null;
            string code = Codes[Math.Max(0, index)];
            if (code == "zh" || code == "ja")
            {
                try
                {
                    uiFont = Font.CreateDynamicFontFromOSFont(
                        new[] { "Microsoft YaHei", "微软雅黑", "PingFang SC", "Hiragino Sans GB",
                                "Noto Sans CJK SC", "Yu Gothic", "Meiryo", "SimHei", "Arial Unicode MS" }, 12);
                }
                catch { uiFont = null; }
            }
            if (uiFont == null)
            {
                // Use the game's active font when available (covers its official languages).
                try
                {
                    var tm = Type.GetType("SFS.Translations.TranslationManager, Assembly-CSharp");
                    var main = tm != null ? tm.GetField("main", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) : null;
                    var m = tm != null ? tm.GetMethod("GetFont", new[] { typeof(int) }) : null;
                    if (m == null && tm != null)
                        foreach (var mi in tm.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance))
                            if (mi.Name == "GetFont" && mi.GetParameters().Length == 1) { m = mi; break; }
                    if (main != null && m != null)
                    {
                        var pt = m.GetParameters()[0].ParameterType;
                        uiFont = m.Invoke(m.IsStatic ? null : main,
                            new object[] { Enum.ToObject(pt, 1) }) as Font;
                    }
                }
                catch { uiFont = null; }
            }
        }
    }
}
