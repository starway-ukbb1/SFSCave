using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using SFS.WorldBase;
using UnityEngine;
using CaveGeom;

namespace SFSCave
{
    // 笔画存档：按 planet.codeName 分桶，纯文本文件，收笔自动写、启动/换星球自动加载。
    // 三类数据分文件：
    //   strokes_<name>.txt   挖掘笔画     每行 hw,x1,y1,x2,y2,...   坐标=行星本地绝对坐标(米)
    //   elev_<name>.txt      增高笔画     同格式
    //   chains_<name>.txt    外部注入成品洞壁链 每行 n,x1,y1,x2,y2,...,xN,yN
    // 不用 Unity JsonUtility：CaveGeom.Vec2 是 struct(double x,y)，自定义文本更可控、可读、无依赖。
    public static class CaveSave
    {
        static string Dir
        {
            get
            {
                string d = Path.Combine(Application.persistentDataPath, "SFSCave");
                if (!Directory.Exists(d)) Directory.CreateDirectory(d);
                return d;
            }
        }

        static string SafeName(Planet p)
        {
            string name = (p != null ? p.codeName : null) ?? "unknown";
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return name;
        }
        static string FileFor(Planet p) { return Path.Combine(Dir, "strokes_" + SafeName(p) + ".txt"); }
        static string ElevFileFor(Planet p) { return Path.Combine(Dir, "elev_" + SafeName(p) + ".txt"); }
        static string ChainFileFor(Planet p) { return Path.Combine(Dir, "chains_" + SafeName(p) + ".txt"); }

        // ---- Stroke 列表序列化（挖掘 / 增高共用）----
        // 格式：hw,x1,y1,x2,y2,...   坐标=行星本地绝对坐标(米)
        // 兼容：旧存档 hw,water,x1,y1,...（偶数段）里的 water 字段直接跳过。
        static List<Stroke> ReadStrokes(string f)
        {
            var list = new List<Stroke>();
            if (!File.Exists(f)) return list;
            foreach (var raw in File.ReadAllLines(f))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                var parts = line.Split(',');
                if (parts.Length < 5) continue; // hw + 至少 2 点
                double hw;
                if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out hw)) continue;
                // 旧格式 hw,water,x1,...（偶数段）跳过 water 字段；新格式 hw,x1,... 从 1 起。
                int p0 = parts.Length % 2 == 0 ? 2 : 1;
                var s = new Stroke { HalfThickness = hw };
                for (int i = p0; i + 1 < parts.Length; i += 2)
                {
                    double x, y;
                    if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out x)) continue;
                    if (!double.TryParse(parts[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out y)) continue;
                    s.points.Add(new Vec2(x, y));
                }
                if (s.points.Count >= 2) list.Add(s);
            }
            return list;
        }

        static void WriteStrokes(string f, string header, List<Stroke> strokes)
        {
            var sb = new StringBuilder();
            sb.Append(header).Append('\n');
            foreach (var s in strokes)
            {
                if (s.points == null || s.points.Count < 2) continue;
                sb.Append(s.HalfThickness.ToString("R", CultureInfo.InvariantCulture));
                foreach (var pt in s.points)
                    sb.Append(',').Append(pt.x.ToString("R", CultureInfo.InvariantCulture))
                      .Append(',').Append(pt.y.ToString("R", CultureInfo.InvariantCulture));
                sb.Append('\n');
            }
            File.WriteAllText(f, sb.ToString(), Encoding.UTF8);
        }

        // ---- 成品洞壁链序列化（外部 mod 直调内核生成的精确形状）----
        static List<Chain> ReadChains(string f)
        {
            var list = new List<Chain>();
            if (!File.Exists(f)) return list;
            foreach (var raw in File.ReadAllLines(f))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                var parts = line.Split(',');
                if (parts.Length < 5) continue;
                int n;
                if (!int.TryParse(parts[0], out n) || n < 2) continue;
                var ch = new Chain();
                for (int i = 0; i < n && (1 + i * 2 + 1) < parts.Length; i++)
                {
                    double x, y;
                    if (!double.TryParse(parts[1 + i * 2], NumberStyles.Float, CultureInfo.InvariantCulture, out x)) continue;
                    if (!double.TryParse(parts[2 + i * 2], NumberStyles.Float, CultureInfo.InvariantCulture, out y)) continue;
                    ch.pts.Add(new Vec2(x, y));
                }
                if (ch.pts.Count >= 2) list.Add(ch);
            }
            return list;
        }

        static void WriteChains(string f, string header, List<Chain> chains)
        {
            var sb = new StringBuilder();
            sb.Append(header).Append('\n');
            foreach (var ch in chains)
            {
                if (ch == null || ch.pts == null || ch.pts.Count < 2) continue;
                sb.Append(ch.pts.Count);
                foreach (var pt in ch.pts)
                    sb.Append(',').Append(pt.x.ToString("R", CultureInfo.InvariantCulture))
                      .Append(',').Append(pt.y.ToString("R", CultureInfo.InvariantCulture));
                sb.Append('\n');
            }
            File.WriteAllText(f, sb.ToString(), Encoding.UTF8);
        }

        // 从磁盘加载该星球的三类数据，替换内存。返回挖掘笔数（strokes 文件不存在返回 -1）。
        public static int Load(Planet p)
        {
            if (p == null) return -1;
            try
            {
                var strokes = ReadStrokes(FileFor(p));
                CaveState.ReplaceStrokes(p, strokes);
                CaveState.ReplaceElevations(p, ReadStrokes(ElevFileFor(p)));
                CaveState.ReplaceCustomChains(p, ReadChains(ChainFileFor(p)));
                Debug.Log($"[SFSCave][SAVE] loaded {strokes.Count} strokes, " +
                          $"{CaveState.Elevations(p).Count} elevations, " +
                          $"{CaveState.CustomChains(p).Count} chains from {SafeName(p)}");
                return File.Exists(FileFor(p)) ? strokes.Count : -1;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SFSCave][SAVE] load failed: " + e.Message);
                return -1;
            }
        }

        // 把该星球当前所有数据写盘。返回是否成功。
        public static bool Save(Planet p)
        {
            if (p == null) return false;
            try
            {
                var strokes = CaveState.Strokes(p);
                WriteStrokes(FileFor(p), "# SFSCave strokes " + p.codeName, strokes);
                WriteStrokes(ElevFileFor(p), "# SFSCave elevations " + p.codeName, CaveState.Elevations(p));
                WriteChains(ChainFileFor(p), "# SFSCave chains " + p.codeName, CaveState.CustomChains(p));
                Debug.Log($"[SFSCave][SAVE] saved {strokes.Count} strokes, " +
                          $"{CaveState.Elevations(p).Count} elevations, " +
                          $"{CaveState.CustomChains(p).Count} chains to {SafeName(p)}");
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SFSCave][SAVE] save failed: " + e.Message);
                return false;
            }
        }
    }
}
