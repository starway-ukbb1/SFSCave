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
    // 文件格式（每行一笔）：hw,x1,y1,x2,y2,...   —— 坐标为行星本地绝对坐标(米)，double 精度(R格式)。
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

        static string FileFor(Planet p)
        {
            string name = (p != null ? p.codeName : null) ?? "unknown";
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return Path.Combine(Dir, "strokes_" + name + ".txt");
        }

        // 从磁盘加载该星球的笔画，替换内存 strokes。返回加载的笔数（文件不存在返回 -1）。
        public static int Load(Planet p)
        {
            if (p == null) return -1;
            string f = FileFor(p);
            if (!File.Exists(f)) return -1;
            try
            {
                var list = new List<Stroke>();
                foreach (var raw in File.ReadAllLines(f))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    var parts = line.Split(',');
                    if (parts.Length < 3) continue; // 至少要 hw + 1 点
                    double hw;
                    if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out hw)) continue;
                    var s = new Stroke { HalfThickness = hw };
                    for (int i = 1; i + 1 < parts.Length; i += 2)
                    {
                        double x, y;
                        if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out x)) continue;
                        if (!double.TryParse(parts[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out y)) continue;
                        s.points.Add(new Vec2(x, y));
                    }
                    if (s.points.Count >= 2) list.Add(s);
                }
                CaveState.ReplaceStrokes(p, list);
                Debug.Log($"[SFSCave][SAVE] loaded {list.Count} strokes from {f}");
                return list.Count;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SFSCave][SAVE] load failed: " + e.Message);
                return -1;
            }
        }

        // 把该星球当前所有笔画写盘。返回是否成功。
        public static bool Save(Planet p)
        {
            if (p == null) return false;
            try
            {
                var strokes = CaveState.Strokes(p);
                var sb = new StringBuilder();
                sb.Append("# SFSCave strokes ").Append(p.codeName).Append('\n');
                foreach (var s in strokes)
                {
                    if (s.points == null || s.points.Count < 2) continue;
                    sb.Append(s.HalfThickness.ToString("R", CultureInfo.InvariantCulture));
                    foreach (var pt in s.points)
                        sb.Append(',').Append(pt.x.ToString("R", CultureInfo.InvariantCulture))
                          .Append(',').Append(pt.y.ToString("R", CultureInfo.InvariantCulture));
                    sb.Append('\n');
                }
                File.WriteAllText(FileFor(p), sb.ToString(), Encoding.UTF8);
                Debug.Log($"[SFSCave][SAVE] saved {strokes.Count} strokes to {FileFor(p)}");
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
