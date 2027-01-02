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

        // 自定义洞壁链（外部 mod 直调几何内核生成的精确形状，如撞击坑）。
        // 这些 chains 已是成品洞壁，Rebuild 时直接并入 walls，不参与 stroke 的胶囊并集。
        // 按 codeName 分桶，与 strokes 一起存档/读档。
        static readonly Dictionary<string, List<Chain>> customChains = new Dictionary<string, List<Chain>>();

        // 增高笔画：语义与挖洞 stroke 相反——抬高地表形成高原/山脊。
        // 复用 Stroke 结构（spine + HalfThickness），但存独立列表、由 P7 patch 读取。
        static readonly Dictionary<string, List<Stroke>> elevations = new Dictionary<string, List<Stroke>>();

        static readonly Dictionary<string, List<Stroke>> undone = new Dictionary<string, List<Stroke>>();
        static readonly Dictionary<string, List<Stroke>> undoneElev = new Dictionary<string, List<Stroke>>();

        public static bool suppressPan;      // brush dragging active -> eat PlayerController.OnDrag
        public static bool enabled = true;   // master switch
        // 笔刷模式：false=挖掘（默认）；true=增高。拓宽同一支笔刷，由面板切换。
        public static bool elevationMode = false;

        // 几何采样旁路标志：洞的几何基准(nativeHeight)查询原生地表时置真，
        // P7 增高 patch 见到此标志跳过抬升——保证洞永远基于"未抬高"的原生地表，
        // 增高不会把洞的位置/深度带跑。单线程(游戏主线程)，普通静态即可。
        public static bool geometrySampling = false;

        static string Key(Planet p) { return p == null ? "_" : (p.codeName ?? "_"); }

        public static List<Stroke> Strokes(Planet p)
        {
            var k = Key(p);
            if (!strokes.TryGetValue(k, out var list)) { list = new List<Stroke>(); strokes[k] = list; }
            return list;
        }

        // ---- 自定义洞壁链（供外部 mod 直调内核生成精确形状）----
        public static List<Chain> CustomChains(Planet p)
        {
            var k = Key(p);
            if (!customChains.TryGetValue(k, out var list)) { list = new List<Chain>(); customChains[k] = list; }
            return list;
        }
        // 追加一批成品洞壁链；count 参数供调用方确认已合并的链数。
        public static int AddCustomChains(Planet p, List<Chain> chains)
        {
            if (p == null || chains == null) return 0;
            var list = CustomChains(p);
            int added = 0;
            foreach (var ch in chains)
            {
                if (ch == null || ch.pts == null || ch.pts.Count < 2) continue;
                list.Add(ch);
                added++;
            }
            return added;
        }
        public static void ClearCustomChains(Planet p)
        {
            var k = Key(p);
            if (customChains.ContainsKey(k)) customChains[k].Clear();
        }
        public static void ReplaceCustomChains(Planet p, List<Chain> list)
        {
            customChains[Key(p)] = list != null ? new List<Chain>(list) : new List<Chain>();
        }
        // ---- 增高笔画 ----
        public static List<Stroke> Elevations(Planet p)
        {
            var k = Key(p);
            if (!elevations.TryGetValue(k, out var list)) { list = new List<Stroke>(); elevations[k] = list; }
            return list;
        }
        public static void ReplaceElevations(Planet p, List<Stroke> list)
        {
            elevations[Key(p)] = list != null ? new List<Stroke>(list) : new List<Stroke>();
        }
        public static void ClearElevations(Planet p)
        {
            var k = Key(p);
            if (elevations.ContainsKey(k)) elevations[k].Clear();
        }

        // 是否存在任何洞（stroke 或外部注入的成品 chains）。供各 hook 早退判定统一使用。
        // 注意：增高笔画不走这些 hook，由独立的 P7 处理，故不计入 HasAnyHole。
        public static bool HasAnyHole(Planet p)
        {
            if (p == null) return false;
            if (Strokes(p).Count > 0) return true;
            if (ImpactTerrain.Has(p)) return true;
            if (customChains.TryGetValue(Key(p), out var cc) && cc.Count > 0) return true;
            return false;
        }
        // 是否存在增高（P7 用）。只看已提交笔画。
        public static bool HasElevation(Planet p)
        {
            if (p == null) return false;
            return elevations.TryGetValue(Key(p), out var el) && el.Count > 0;
        }

        // ---- 抬高实时预览：拖动中未提交的 pending 笔也要进入增高场 ----
        // 增高笔在收笔(CommitStroke)时才写入 elevations。拖动中它只在 pending 里，
        // 若增高场/P7 只查 elevations，拖动中就看不到隆起。下面两个 API 把
        // "当前正在拖的增高笔"也算进来；挖掘模式一律不掺入（elevationMode 门控）。
        public static bool HasElevationLive(Planet p)
        {
            if (HasElevation(p)) return true;
            if (!elevationMode) return false;
            return pending.TryGetValue(Key(p), out var pend) && pend.points.Count > 0;
        }

        // 增高场输入：已提交增高笔 +（抬高模式下）拖动中的 pending 笔。
        public static List<Stroke> ElevationStrokesLive(Planet p)
        {
            var list = new List<Stroke>(Elevations(p));
            if (elevationMode && pending.TryGetValue(Key(p), out var pend) && pend.points.Count > 0)
                list.Add(pend);
            return list;
        }

        // 拖动中的增高笔（笔迹层屏蔽用）：抬高模式且有未提交点时为真。
        public static bool HasPendingElevation(Planet p)
        {
            return elevationMode && pending.TryGetValue(Key(p), out var pend) && pend.points.Count > 0;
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
            if (pending.TryGetValue(k, out var s) && s.points.Count > 1)
            {
                if (elevationMode) Elevations(p).Add(s); // 增高模式 → 增高笔画
                else Strokes(p).Add(s);                   // 挖掘模式 → 挖掘笔画
            }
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

        // 当前模式对应的笔画列表 / 撤销栈（撤销只作用于当前模式，保持直觉）
        static List<Stroke> ActiveList(Planet p) { return elevationMode ? Elevations(p) : Strokes(p); }
        static Dictionary<string, List<Stroke>> ActiveUndone { get { return elevationMode ? undoneElev : undone; } }

        // 撤销最后一笔已提交的笔画：从当前模式列表尾弹出，压入对应 undone。返回被撤销的笔（无则 null）。
        public static Stroke UndoLast(Planet p)
        {
            var list = ActiveList(p);
            if (list.Count == 0) return null;
            var s = list[list.Count - 1];
            list.RemoveAt(list.Count - 1);
            var k = Key(p); var ustack = ActiveUndone;
            if (!ustack.TryGetValue(k, out var u)) { u = new List<Stroke>(); ustack[k] = u; }
            u.Add(s);
            return s;
        }

        // 重做：从当前 undone 尾弹出，加回当前模式列表。返回恢复的笔（无可重做则 null）。
        public static Stroke RedoLast(Planet p)
        {
            var k = Key(p); var ustack = ActiveUndone;
            if (!ustack.TryGetValue(k, out var u) || u.Count == 0) return null;
            var s = u[u.Count - 1];
            u.RemoveAt(u.Count - 1);
            ActiveList(p).Add(s);
            return s;
        }

        public static int UndoCount(Planet p)
        {
            return ActiveList(p).Count;
        }
        public static int RedoCount(Planet p)
        {
            var k = Key(p); var ustack = ActiveUndone;
            return ustack.TryGetValue(k, out var u) ? u.Count : 0;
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

        // 取得最后一笔（供撤销前做填埋判定，不修改状态）。按当前模式取列表。
        public static Stroke PeekLast(Planet p)
        {
            var list = ActiveList(p);
            return list.Count == 0 ? null : list[list.Count - 1];
        }

        public static int PendingCount(Planet p)
        {
            return pending.TryGetValue(Key(p), out var s) ? s.points.Count : 0;
        }
        public static void Clear(Planet p)
        {
            Strokes(p).Clear(); pending.Remove(Key(p)); fullCustom[Key(p)] = false;
            var k = Key(p);
            if (undone.ContainsKey(k)) undone[k].Clear();
            if (undoneElev.ContainsKey(k)) undoneElev[k].Clear();
            ClearCustomChains(p);
            ClearElevations(p);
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
        // 抬高量由笔刷悬空高度直接决定，横向衰减宽度取 halfThickness（见 CaveRaiseState.ApplyRaise）。
    }
}

