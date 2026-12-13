using System;
using System.Collections.Generic;
using SFS.WorldBase;
using UnityEngine;
using CaveGeom;

namespace SFSCave
{
    // Global mod state. Strokes bucketed by planet.codeName (local planet-fixed polar coords,
    // radius in meters). Chunk registry for physics edges. fullCustom is a process-wide latch.
    static class CaveState
    {
        // per-planet strokes (radius meters). One stroke = one capsule = one cavity.
        static readonly Dictionary<string, List<Stroke>> strokes = new Dictionary<string, List<Stroke>>();
        static readonly Dictionary<string, Stroke> pending = new Dictionary<string, Stroke>();
        static readonly Dictionary<string, bool> fullCustom = new Dictionary<string, bool>();

        static readonly Dictionary<string, List<Stroke>> undone = new Dictionary<string, List<Stroke>>();

        public static bool suppressPan;      // brush dragging active -> eat PlayerController.OnDrag
        public static bool enabled = true;   // master switch

        static string Key(Planet p) { return p == null ? "_" : (p.codeName ?? "_"); }

        public static List<Stroke> Strokes(Planet p)
        {
            var k = Key(p);
            if (!strokes.TryGetValue(k, out var list)) { list = new List<Stroke>(); strokes[k] = list; }
            return list;
        }

        public static List<Stroke> AllActive(Planet p)
        {
            var all = new List<Stroke>(Strokes(p));
            if (pending.TryGetValue(Key(p), out var pend) && pend.points.Count > 1) all.Add(pend);
            return all;
        }

        public static void BeginStroke(Planet p, Vec2 pt, double halfThickness)
        {
            var s = new Stroke();
            s.HalfThickness = halfThickness > 0 ? halfThickness : Config.halfThickness;
            s.points.Add(pt);
            pending[Key(p)] = s;
        }
        public static void AppendStroke(Planet p, Vec2 pt)
        {
            if (!pending.TryGetValue(Key(p), out var s)) return;
            double hw = s.HalfThickness > 0 ? s.HalfThickness : Config.halfThickness;
            if (s.points.Count == 0) { s.points.Add(pt); return; }
            var last = s.points[s.points.Count - 1];
            double d = Math.Sqrt((pt.x - last.x) * (pt.x - last.x) + (pt.y - last.y) * (pt.y - last.y));
            if (d >= hw * 0.8) s.points.Add(pt);
        }
        // Append an interpolated point without the pixel-distance gate (used by brush interpolation).
        public static void AppendRaw(Planet p, Vec2 pt)
        {
            if (pending.TryGetValue(Key(p), out var s)) s.points.Add(pt);
        }
        public static Vec2? PendingLast(Planet p)
        {
            if (pending.TryGetValue(Key(p), out var s) && s.points.Count > 0)
                return s.points[s.points.Count - 1];
            return null;
        }
        public static void CommitStroke(Planet p)
        {
            var k = Key(p);
            if (pending.TryGetValue(k, out var s) && s.points.Count > 1) Strokes(p).Add(s);
            pending.Remove(k);
        }
        public static void CancelStroke(Planet p) { pending.Remove(Key(p)); }

        // 存档加载：整体替换该星球笔画，清空撤销栈。
        public static void ReplaceStrokes(Planet p, List<Stroke> list)
        {
            var k = Key(p);
            strokes[k] = list != null ? new List<Stroke>(list) : new List<Stroke>();
            if (undone.ContainsKey(k)) undone[k].Clear();
        }

        // 撤销最后一笔已提交的笔画：从 strokes 尾弹出，压入 undone。返回被撤销的笔（无则 null）。
        public static Stroke UndoLast(Planet p)
        {
            var list = Strokes(p);
            if (list.Count == 0) return null;
            var s = list[list.Count - 1];
            list.RemoveAt(list.Count - 1);
            var k = Key(p);
            if (!undone.TryGetValue(k, out var u)) { u = new List<Stroke>(); undone[k] = u; }
            u.Add(s);
            return s;
        }

        // 重做：从 undone 尾弹出，加回 strokes。返回恢复的笔（无可重做则 null）。
        public static Stroke RedoLast(Planet p)
        {
            var k = Key(p);
            if (!undone.TryGetValue(k, out var u) || u.Count == 0) return null;
            var s = u[u.Count - 1];
            u.RemoveAt(u.Count - 1);
            Strokes(p).Add(s);
            return s;
        }

        public static int UndoCount(Planet p)
        {
            return Strokes(p).Count;
        }
        public static int RedoCount(Planet p)
        {
            var k = Key(p);
            return undone.TryGetValue(k, out var u) ? u.Count : 0;
        }

        public static bool WouldBury(Vec2 pos, Stroke s)
        {
            if (s == null || s.points == null || s.points.Count == 0) return false;
            double hw = s.HalfThickness > 0 ? s.HalfThickness : Config.halfThickness;
            if (s.points.Count == 1)
                return CaveGeometry.DistPtSeg(pos.x, pos.y, s.points[0], s.points[0]) <= hw;
            for (int i = 0; i + 1 < s.points.Count; i++)
                if (CaveGeometry.DistPtSeg(pos.x, pos.y, s.points[i], s.points[i + 1]) <= hw)
                    return true;
            return false;
        }

        // 取得最后一笔（供撤销前做填埋判定，不修改状态）。
        public static Stroke PeekLast(Planet p)
        {
            var list = Strokes(p);
            return list.Count == 0 ? null : list[list.Count - 1];
        }

        public static int PendingCount(Planet p)
        {
            return pending.TryGetValue(Key(p), out var s) ? s.points.Count : 0;
        }
        public static void Clear(Planet p)
        {
            Strokes(p).Clear(); pending.Remove(Key(p)); fullCustom[Key(p)] = false;
            var k = Key(p); if (undone.ContainsKey(k)) undone[k].Clear();
        }

        // Monotonic version of the stroke set (count + total points), for viz dirty-check.
        public static int Version(Planet p)
        {
            int v = Strokes(p).Count;
            foreach (var s in Strokes(p)) v = v * 31 + s.points.Count;
            v = v * 31 + PendingCount(p);
            return v;
        }

        public static bool IsFullCustom(Planet p) { return fullCustom.TryGetValue(Key(p), out var v) && v; }
        public static bool LatchFullCustom(Planet p)
        {
            var k = Key(p);
            if (fullCustom.TryGetValue(k, out var v) && v) return false; // already latched
            fullCustom[k] = true;
            return true; // newly triggered
        }

        // ---- collider chunk registry ----
        public sealed class ChunkEntry
        {
            public GameObject go;
            public PolygonCollider2D native;
            public GameObject edgeChild;          // child holding EdgeCollider2D + kinematic RB
            public double from, size;             // angular domain [from, from+size]
            public double offX, offY;             // chunk.position 字段（浮动原点基准，权威）
            public int signature = -1;            // last applied stroke-signature for dirty check
        }
        static readonly Dictionary<string, List<ChunkEntry>> chunks = new Dictionary<string, List<ChunkEntry>>();
        public static List<ChunkEntry> Chunks(Planet p)
        {
            var k = Key(p);
            if (!chunks.TryGetValue(k, out var list)) { list = new List<ChunkEntry>(); chunks[k] = list; }
            return list;
        }

        static readonly Dictionary<string, GameObject> edgeRoots = new Dictionary<string, GameObject>();
        public static GameObject EdgeRoot(Planet p)
        {
            edgeRoots.TryGetValue(Key(p), out var go);
            return go;
        }
        public static void SetEdgeRoot(Planet p, GameObject go) { edgeRoots[Key(p)] = go; }

        // signature of the stroke set (count + total point count + version bump)
        public static int StrokeSignature(Planet p)
        {
            int sig = 0;
            foreach (var s in Strokes(p)) { sig = sig * 31 + s.points.Count; }
            return sig;
        }
    }

    static class Config
    {
        public const double halfThickness = 12.0;   // hw (meters) — brush half width
        public const int capN = 8;                  // end-cap arc segments
        public const int chunks = 64;               // collider chunk count (angular)
        public const double edgeMax = 8.0;          // union edge densify step (meters)
        public const double surfaceStep = 30.0;     // surface baseline arc step (meters)
    }
}
