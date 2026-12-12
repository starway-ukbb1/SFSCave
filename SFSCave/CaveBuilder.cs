using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using SFS.World;
using SFS.WorldBase;
using UnityEngine;
using CaveGeom;

namespace SFSCave
{
    // Builds 2D edge colliders from strokes. Two modes:
    //   local (no center blocked): hole-wall chains + suppressed-surface bridges
    //   fullCustom (center blocked, latched): whole-planet surface + hole walls
    // All geometry is computed in double precision in planet-center-local coords,
    // then offset to the chunk's floating-origin frame before SetPoints (float).
    static class CaveBuilder
    {
        // ★ 根本方案：不再自己建表插值（那是对游戏分段线性地形的二次插值，必然丢拐点/抹平窄特征，
        //   海岸线处 4096 表误差可达数百米~近2km，"给洞吃了"+"补偿弧陷入地表"的根因）。
        //   直接用游戏原生 GetTerrainHeightAtAngle(th, clamp:false)——它对任意角度返回地形折线上的
        //   精确值（内部 heightmap 分段线性 Evaluate + 海洋下压），零插值误差。
        //   clamp:false 不受 P5 hook（只 hook clamp:true），拿到的是未污染真实地表。
        //   SurfFn 是同步委托，故把当前 Planet 捕获进闭包；加小缓存摊薄重复角度开销。
        static double surfR;
        static string surfKey;
        static Func<double, double> nativeHeight; // 捕获 planet 的精确高度函数: th -> R+h(th)

        // Install the native surface as the geometry provider (direct native query, no re-interpolation).
        static void PrepareSurface(Planet p)
        {
            string key = p.codeName ?? p.Radius.ToString("R");
            if (nativeHeight != null && surfKey == key) { InstallProvider(); return; }
            surfKey = key;
            surfR = p.Radius;
            var planet = p; // 捕获进闭包
            // 原生精确函数：直接问游戏，对任意角度精确。带一个量化缓存摊薄 P5 热路径重复角。
            var cache = new System.Collections.Generic.Dictionary<long, double>();
            const double QUANT = 1e-7; // 角度量化 ~ 3cm 弧长，几何上无差
            nativeHeight = th =>
            {
                double a = th % CaveGeom.CaveGeometry.TAU; if (a < 0) a += CaveGeom.CaveGeometry.TAU;
                long q = (long)Math.Round(a / QUANT);
                if (cache.TryGetValue(q, out double v)) return v;
                double h;
                try { h = planet.GetTerrainHeightAtAngle(a, false); }
                catch { h = 0; }
                v = surfR + h;
                if (cache.Count < 200000) cache[q] = v; // 上限保护
                return v;
            };
            InstallProvider();
        }

        static void InstallProvider()
        {
            var nh = nativeHeight;
            CaveGeom.CaveGeometry.SurfFn = (th, _ignored) => nh(th);
        }

        // 公开：某角度的原生精确地表半径（clamp:false，含海洋下压，未被洞/高度场污染）。
        // 供海洋水体等视觉层使用——它们要真实海底，不能用地形高度场 h(首墙半径)。
        public static double NativeSurfaceRadius(Planet p, double th)
        {
            PrepareSurface(p);
            return nativeHeight(th);
        }

        // First-wall radius at theta for a planet (for P5 height hook). Ensures provider installed.
        public static double FirstWall(Planet p, double th, List<CaveGeom.Chain> walls)
        {
            PrepareSurface(p);
            return CaveGeom.CaveGeometry.FirstWallRadius(th, walls, surfR);
        }

        // ★ 同源判定：该角度是否真被洞压低。fw=FirstWallRadius 无洞时直接返回 Rsurf（同一
        //   SurfFn provider），差严格为0——不像 CachedHeight 的 180 点二次插值有 ~8m 误差。
        //   P5/P1 用它保护海洋/无洞区。out fw 供调用方复用，避免重复求交。
        public static bool IsHollowAngle(Planet p, double th, List<Chain> walls, double R, out double fw)
        {
            fw = CaveGeometry.FirstWallRadius(th, walls, R);
            return fw < CaveGeometry.Rsurf(th, R) - 0.5;
        }

        // 主动发现现存的 TerrainColliderManager.chunks（构造器 patch 可能漏掉 mod 加载前已建的块）。
        // 反编译：TerrainColliderManager.main (static), private Dictionary<int,Chunk> chunks；
        //         chunks[index] = new Chunk(angularChunkSize*index, angularChunkSize, ...)；
        //         Chunk 内 private GameObject gameObject。
        static int lastDiscoveredCount = -1;
        public static void DiscoverChunksPublic(Planet p) { DiscoverChunks(p); }

        static void DiscoverChunks(Planet p)
        {
            try
            {
                var t = Type.GetType("SFS.World.Terrain.TerrainColliderManager, Assembly-CSharp");
                if (t == null) return;
                var mainF = t.GetField("main", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                var mgr = mainF == null ? null : mainF.GetValue(null);
                if (mgr == null) return;
                var chunksF = t.GetField("chunks", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                var dict = chunksF == null ? null : chunksF.GetValue(mgr) as IDictionary;
                if (dict == null) return;
                // 角域从原生 collider 的真实 points 反推（唯一可靠来源）。
                // 反编译 GetTerrainPoints: points[1..11] 是地表点，对应 angles[0..10]；
                //   points[i] = CosSin(angles[i-1], R+h) - position，故绝对点 = points[i] + position。
                // from = angle(points[1])；相邻地表点角距 gap → size = gap × 11（pointCount 段）。
                var known = CaveState.Chunks(p);
                known.Clear(); // 每次从 manager 字典全量重建，避免使用旧的错误角域条目
                int added = 0;
                foreach (DictionaryEntry de in dict)
                {
                    var chunkObj = de.Value;
                    if (chunkObj == null) continue;
                    var ct = chunkObj.GetType();
                    var goF = ct.GetField("gameObject", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    var go = goF == null ? null : goF.GetValue(chunkObj) as GameObject;
                    if (go == null) continue;
                    bool dup = false;
                    foreach (var e in known) if (e.go == go) { dup = true; break; }
                    if (dup) continue;
                    var native = go.GetComponent<PolygonCollider2D>();
                    if (native == null || native.points == null || native.points.Length < 12) continue;
                    var posF = ct.GetField("position", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    var pos = posF == null ? null : posF.GetValue(chunkObj);
                    if (pos == null || !TryReadDouble2(pos, out double px, out double py)) continue;
                    var pts = native.points;
                    // points[1] 第一个地表点、points[11] 第 11 个地表点（绝对 = pt + position）
                    double a1 = Math.Atan2(pts[1].y + py, pts[1].x + px);
                    double a11 = Math.Atan2(pts[11].y + py, pts[11].x + px);
                    double arc1 = Norm(a1), arc11 = Norm(a11);
                    double gap = arc11 - arc1;
                    if (gap < 0) gap += CaveGeometry.TAU; // 跨 0 环绕
                    double size = gap / 10.0 * 11.0;      // 11 段 = pointCount
                    double from = arc1;
                    if (size <= 0 || size > 0.5) { Debug.LogWarning($"[SFSCave] chunk 角域可疑 size={size:F6} key={de.Key}"); continue; }
                    known.Add(new CaveState.ChunkEntry { go = go, native = native, from = from, size = size, offX = px, offY = py });
                    added++;
                }
                if (added > 0 && known.Count != lastDiscoveredCount)
                {
                    Debug.Log($"[SFSCave] DiscoverChunks: 块数={known.Count} 样例size={(known.Count>0?known[0].size.ToString("F6"):"n/a")}rad");
                    lastDiscoveredCount = known.Count;
                }
            }
            catch (Exception e) { Debug.LogWarning("[SFSCave] DiscoverChunks: " + e.Message); }
        }

        static double Norm(double a) { a %= CaveGeometry.TAU; return a < 0 ? a + CaveGeometry.TAU : a; }

        public static bool TryReadDouble2(object o, out double x, out double y)
        {
            x = y = 0;
            if (o == null) return false;
            var t = o.GetType();
            var fx = t.GetField("x", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            var fy = t.GetField("y", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (fx == null || fy == null) return false;
            x = Convert.ToDouble(fx.GetValue(o)); y = Convert.ToDouble(fy.GetValue(o));
            return true;
        }

        // Cached wall chains per planet (rebuilt by Rebuild() on stroke commit).
        static readonly Dictionary<string, List<Chain>> wallCache = new Dictionary<string, List<Chain>>();
        static string CacheKey(Planet p) { return p == null ? "_" : (p.codeName ?? p.Radius.ToString("R")); }

        // 全周高度场：Rebuild 算一次，P1/P5 hook 共用。
        // ★ 关键：存【稀疏精确采样点】+ 二分插值，不重采样到均匀表。
        //   均匀表(7200点/0.05°)会把窄洞的深谷抹平（实机 U 形洞底 90.137° 落在格点间，
        //   直接 FirstWallRadius=314985.6，查表却是 315018）——稀疏点保留顶点角度±EPS，
        //   二分插值能精确保留任意窄的洞底。
        sealed class HeightField
        {
            public double[] th; // 升序角度 [0,2π)
            public double[] h;  // 对应首墙半径
        }
        static readonly Dictionary<string, HeightField> fieldCache = new Dictionary<string, HeightField>();

        public static void CacheWalls(Planet p, List<Chain> walls) { wallCache[CacheKey(p)] = walls; }

        public static bool HasField(Planet p) { return fieldCache.ContainsKey(CacheKey(p)); }

        // 采样角度 = 均匀基底 + 洞壁顶点角度 ±EPS，直接存精确 FirstWallRadius 值。
        static void BuildFieldCache(Planet p, List<Chain> walls, double R)
        {
            var raw = new List<double>();
            const int BASE = 180;
            for (int k = 0; k < BASE; k++) raw.Add(CaveGeometry.TAU * k / BASE);
            const double EPS = 1e-4;
            foreach (var ch in walls) foreach (var pt in ch.pts)
            {
                double a = Norm(Math.Atan2(pt.y, pt.x));
                raw.Add(a - EPS); raw.Add(a); raw.Add(a + EPS);
            }
            // ★ 必须先 Norm 到 [0,2π) 再排序：否则 a−EPS<0 的负角排最前，Norm 后变 ≈2π，
            //   后续所有基底点(0,2°,4°…)被误判倒退而丢弃 → 采样点塌缩 → 全星球高度场被洞底污染。
            var normed = new List<double>(raw.Count);
            foreach (var a0 in raw) normed.Add(((a0 % CaveGeometry.TAU) + CaveGeometry.TAU) % CaveGeometry.TAU);
            normed.Sort();
            var uniq = new List<double>();
            foreach (var a in normed)
                if (uniq.Count == 0 || a - uniq[uniq.Count - 1] > 1e-9) uniq.Add(a);
            var field = new HeightField { th = uniq.ToArray(), h = new double[uniq.Count] };
            for (int i = 0; i < uniq.Count; i++) field.h[i] = CaveGeometry.FirstWallRadius(uniq[i], walls, R);
            fieldCache[CacheKey(p)] = field;
        }

        // 二分查稀疏采样点 + 线性插值。O(log n)。跨 0 环绕用端点值（0 与 2π 处高度应一致）。
        public static double CachedHeight(Planet p, double th, double R)
        {
            if (!fieldCache.TryGetValue(CacheKey(p), out var field)) return CaveGeometry.Rsurf(th, R);
            double a = th % CaveGeometry.TAU; if (a < 0) a += CaveGeometry.TAU;
            var ta = field.th; var ha = field.h;
            int n = ta.Length;
            if (n == 0) return CaveGeometry.Rsurf(th, R);
            if (a <= ta[0]) return ha[0];
            if (a >= ta[n - 1]) return ha[n - 1];
            int lo = 0, hi = n - 1;
            while (hi - lo > 1) { int mid = (lo + hi) >> 1; if (ta[mid] <= a) lo = mid; else hi = mid; }
            double span = ta[hi] - ta[lo];
            if (span < 1e-12) return ha[lo];
            double f = (a - ta[lo]) / span;
            return ha[lo] * (1 - f) + ha[hi] * f;
        }

        // Cached walls for height-field hook (empty if never built).
        public static List<Chain> CachedWalls(Planet p)
        {
            return wallCache.TryGetValue(CacheKey(p), out var w) ? w : new List<Chain>();
        }

        // Rebuild physics edges for a planet after strokes changed.
        public static void Rebuild(Planet p)
        {
            if (!CaveState.enabled) return;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            DiscoverChunks(p); // 主动发现现存 collider chunk（P1 构造器 patch 可能漏掉已建块）
            PrepareSurface(p);
            long tSurf = sw.ElapsedMilliseconds;
            var strokes = CaveState.AllActive(p);
            var R = surfR;

            // union + densify + surface-clip (one pass for whole planet; chunks just select by angle)
            var walls = CaveGeometry.UnionByClipping(strokes, Config.halfThickness, Config.capN, R, Config.edgeMax);
            long tUnion = sw.ElapsedMilliseconds;
            CacheWalls(p, walls.chains); // for P5 height hook
            // dump 洞壁链：首末点的角度(度)/半径
            int ci = 0;
            foreach (var ch in walls.chains)
            {
                if (++ci > 8 || ch.pts.Count < 2) continue;
                var f = ch.pts[0]; var l = ch.pts[ch.pts.Count - 1];
                Debug.Log($"[SFSCave] DBG墙链#{ci} n={ch.pts.Count} 首θ={Math.Atan2(f.y,f.x)*180/Math.PI:F3}° r={Math.Sqrt(f.x*f.x+f.y*f.y):F0} 末θ={Math.Atan2(l.y,l.x)*180/Math.PI:F3}° r={Math.Sqrt(l.x*l.x+l.y*l.y):F0}");
            }
            BuildFieldCache(p, walls.chains, R); // 全周高度场算一次，各 chunk 复用
            long tField = sw.ElapsedMilliseconds;
            // 诊断：U形洞底在所有笔迹点里，不在收笔端点。打印最深点 + 该角度高度场值。
            {
                double minR = double.MaxValue, minTh = 0;
                foreach (var s in strokes) foreach (var pt in s.points)
                {
                    double r = Math.Sqrt(pt.x * pt.x + pt.y * pt.y);
                    if (r < minR) { minR = r; minTh = Math.Atan2(pt.y, pt.x); }
                }
                if (minR < double.MaxValue)
                {
                    double fw = CachedHeight(p, minTh, R);
                    Debug.Log($"[SFSCave] 洞底诊断: 最深点 r={minR:F1} θ={minTh*180/Math.PI:F4}° " +
                              $"笔迹深度={R-minR:F1}m 首墙半径={fw:F1} 高度场深度={R-fw:F1}m");
                }
            }
            bool centerBlocked = CaveGeometry.CenterBlocked(strokes, Config.halfThickness);
            bool full = CaveState.IsFullCustom(p);
            if (centerBlocked && CaveState.LatchFullCustom(p)) full = true; // one-way latch

            // 地表基线只服务全自建模式；局部模式完全不需要，跳过 (20000点 naive 是卡顿主因之一)
            List<Chain> surface = full ? BuildSurfaceBaseline(R, walls.chains) : new List<Chain>();
            long tBaseline = sw.ElapsedMilliseconds;
            // bridges (local mode): suppressed surface that is solid soil
            var bridges = full ? new List<Chain>() : BuildBridges(p, walls.chains, strokes, R);
            long tBridges = sw.ElapsedMilliseconds;

            // 原生多边形按 chunk 维护高度场（游戏自己管加载，我们按首墙半径改写 points）。
            // ★ 自建描边不再逐 chunk 构建：原生 chunk 按需加载（玩家附近 ±半径+5m），火箭
            //   高速冲过未加载区那里两块 collider 都没有。洞壁几何是固定的，改挂到【全周常驻
            //   容器】，与 chunk 生命周期解耦（定稿 D2：自建描边绕开按需加载）。
            int totalCore = 0;
            foreach (var ck in CaveState.Chunks(p))
            {
                if (ck.go == null) continue;
                if (full)
                {
                    if (ck.native != null) ck.native.enabled = false; // 穿心后关原生
                }
                else
                {
                    if (ck.native != null) { RefreshNativePoints(p, ck, R); ck.native.enabled = true; totalCore++; }
                }
                // 清理旧版挂在 chunk 下的自建边（若有），避免与常驻容器重复碰撞
                if (ck.edgeChild != null) { UnityEngine.Object.Destroy(ck.edgeChild); ck.edgeChild = null; }
            }

            // 全周描边链：洞壁 U 形 + （局部模式）补偿弧；穿心则整圈地表 + 洞壁。
            // 不再 SelectByAngle 按 chunk 角域裁剪——常驻容器整条挂，跨界缝也消失。
            var edgeChains = new List<Chain>();
            if (full) { edgeChains.AddRange(surface); edgeChains.AddRange(walls.chains); }
            else { edgeChains.AddRange(walls.chains); edgeChains.AddRange(bridges); }
            var edgeRoot = EnsureEdgeRoot(p);
            // cavities=洞腔边界(walls.chains)，用于裁剪实体段扩张、防止侵入相邻洞腔。
            // F9 三色：洞壁=青，补偿弧/地表=黄，原生高度场=品红。
            CacheDebugAux(p, walls.chains, full ? surface : bridges);
            ApplyEdgesGlobal(edgeRoot, edgeChains, walls.chains);
            int totalAux = CountPts(edgeChains);
            Debug.Log($"[SFSCave] Rebuild {strokes.Count}笔 {walls.chains.Count}链 " +
                      $"{(full ? "全自建" : "高度场主+自建辅")}: core块={totalCore} 辅助边点={totalAux} " +
                      $"surf={tSurf} union={tUnion - tSurf} baseline={tBaseline - tUnion} " +
                      $"bridges={tBridges - tBaseline} apply={sw.ElapsedMilliseconds - tBridges} total={sw.ElapsedMilliseconds}ms");
            CollectColliderGeometry(p, out _, out var dbgLines, out _);
            int li = 0;
            foreach (var line in dbgLines)
            {
                if (++li > 24 || line.Count < 2) continue;
                var sb = new System.Text.StringBuilder();
                for (int k = 0; k < Math.Min(40, line.Count); k++) sb.Append($"({line[k].x:F0},{line[k].y:F0}) ");
                Debug.Log($"[SFSCave] DBG线#{li} n={line.Count}: {sb}");
            }
        }

        // Sample the surface baseline at arc-length step, cut gaps where a wall crosses it.
        static List<Chain> BuildSurfaceBaseline(double R, List<Chain> walls)
        {
            var result = new List<Chain>();
            int step = Math.Max(3, (int)Math.Ceiling(Config.surfaceStep / R * 1000)); // rough density
            step = Math.Max(720, (int)(CaveGeometry.TAU * R / Config.surfaceStep));
            if (step > 20000) step = 20000;
            // collect wall segments for crossing test
            var wsegs = new List<KeyValuePair<Vec2, Vec2>>();
            foreach (var ch in walls)
            {
                int n = ch.closed ? ch.pts.Count : ch.pts.Count - 1;
                for (int i = 0; i < n; i++) wsegs.Add(new KeyValuePair<Vec2, Vec2>(ch.pts[i], ch.pts[(i + 1) % ch.pts.Count]));
            }
            var pts = new List<Vec2>(step + 1);
            for (int i = 0; i <= step; i++)
            {
                double th = CaveGeometry.TAU * i / step;
                double rad = CaveGeometry.Rsurf(th, R);
                pts.Add(new Vec2(rad * Math.Cos(th), rad * Math.Sin(th)));
            }
            bool inHole = false;
            var cur = new List<Vec2>();
            for (int i = 0; i < pts.Count - 1; i++)
            {
                var a = pts[i]; var b = pts[i + 1];
                double cut = double.NaN; Vec2 cutPt = default(Vec2);
                foreach (var seg in wsegs)
                {
                    double t = SegHitParam(a, b, seg.Key, seg.Value);
                    if (!double.IsNaN(t) && (double.IsNaN(cut) || t < cut)) { cut = t; cutPt = new Vec2(a.x + (b.x - a.x) * t, a.y + (b.y - a.y) * t); }
                }
                if (!double.IsNaN(cut))
                {
                    if (!inHole) { cur.Add(cutPt); if (cur.Count > 1) result.Add(new Chain(cur, false)); inHole = true; }
                    else { cur = new List<Vec2> { cutPt }; inHole = false; }
                }
                else if (!inHole) { if (cur.Count == 0) cur.Add(a); cur.Add(b); }
            }
            if (!inHole && cur.Count > 1) result.Add(new Chain(cur, false));
            return result;
        }

        // 补偿弧 = 规格 §3.3 逐角判据：高度场被压(fw<Rsurf−tol) 且 地表实心土(非井口空腔)
        //   的角度段，沿 Rsurf 连成折线。一端自然接井口壁端、一端接高度场恢复 Rsurf 的角度点。
        // ★ 之前用"相邻井口壁端配对+中点判据"是错的：径向竖井中点落空腔→整根不补（脊丢失）；
        //   U 形只补两臂之间、外侧漏。必须回到逐角判据。
        // 性能：不做全周网格。采样角 = 洞壁顶点极角 ± EPS(EPS=0.05m/R, 米级)，只在洞附近；
        //   FirstWallRadius 仅对这些点算一次；IsMouth(贵)只对"已确认被压"的点算。
        static List<Chain> BuildBridges(Planet p, List<Chain> walls, List<Stroke> strokes, double R)
        {
            const double tol = 0.5;
            const double maxStepArc = 8.0;
            double eps = 0.05 / R; // 5cm 角分辨率——米级缝也接得上，远小于 hw

            // 1) 采样角：洞壁顶点极角 ± EPS（捕捉井口壁端 / 高度场恢复点这两个跳变边界）
            var angles = new List<double>();
            foreach (var ch in walls)
                foreach (var pt in ch.pts)
                {
                    double a = Norm(Math.Atan2(pt.y, pt.x));
                    angles.Add(a - eps); angles.Add(a); angles.Add(a + eps);
                }
            // 同 BuildFieldCache：先 Norm 再排序（负角排最前 Norm 成 2π 会丢失后续点）。
            var normed = new List<double>(angles.Count);
            foreach (var a0 in angles) normed.Add(Norm(a0));
            normed.Sort();
            var uniq = new List<double>();
            foreach (var a in normed)
                if (uniq.Count == 0 || a - uniq[uniq.Count - 1] > eps * 0.5) uniq.Add(a);
            int n = uniq.Count;
            if (n == 0) return new List<Chain>();

            // 2) 逐角判据：被压 AND 实心土。环形数组，need[0]/need[n-1] 可能同属一段（跨 0）。
            var need = new bool[n];
            for (int i = 0; i < n; i++)
            {
                double th = uniq[i];
                double rs = CaveGeometry.Rsurf(th, R);
                if (CaveGeometry.FirstWallRadius(th, walls, R) >= rs - tol) continue; // 没被压：跳过贵判定
                if (IsMouth(th, rs, strokes)) continue;                                // 真井口：不补
                need[i] = true;
            }

            // 3) 连续 need 段（跨 0 合并）
            var runs = new List<List<int>>();
            var cur = new List<int>();
            for (int i = 0; i < n; i++) { if (need[i]) cur.Add(i); else { if (cur.Count > 0) { runs.Add(cur); cur = new List<int>(); } } }
            if (cur.Count > 0) runs.Add(cur);
            if (runs.Count > 1 && need[0] && need[n - 1])
            {
                var f = runs[0]; var l = runs[runs.Count - 1];
                runs.RemoveAt(0); runs.RemoveAt(runs.Count - 1);
                var merged = new List<int>(l); merged.AddRange(f); runs.Add(merged);
            }

            // 4) 每段沿 Rsurf 按弧长加密成折线；展开跨 0 角度，端点落在井口壁端 / 恢复点
            var outChains = new List<Chain>();
            foreach (var run in runs)
            {
                if (run.Count < 2) continue;
                var angs = new List<double>(run.Count);
                double prev = uniq[run[0]];
                foreach (var idx in run)
                {
                    double a = uniq[idx];
                    while (a < prev - Math.PI) a += CaveGeometry.TAU; // 跨 0 回绕
                    angs.Add(a); prev = a;
                }
                double a0 = angs[0], a1 = angs[angs.Count - 1];
                if (a1 - a0 < 1e-9) continue;
                int sub = Math.Max(1, (int)Math.Ceiling((a1 - a0) * R / maxStepArc));
                var pts = new List<Vec2>(sub + 1);
                for (int s = 0; s <= sub; s++)
                {
                    double th = a0 + (a1 - a0) * s / sub;
                    double rad = CaveGeometry.Rsurf(th, R);
                    pts.Add(new Vec2(rad * Math.Cos(th), rad * Math.Sin(th)));
                }
                outChains.Add(new Chain(pts, false));
            }
            return outChains;
        }

        static bool IsMouth(double th, double rs, List<Stroke> strokes)
        {
            double px = rs * Math.Cos(th), py = rs * Math.Sin(th);
            foreach (var sp in strokes)
            {
                double hw = sp.HalfThickness > 0 ? sp.HalfThickness : Config.halfThickness;
                for (int i = 0; i < sp.points.Count - 1; i++)
                    if (CaveGeometry.DistPtSeg(px, py, sp.points[i], sp.points[i + 1]) < hw) return true;
            }
            return false;
        }

        // Select chains whose any point falls in [lo,hi] angular domain (with wrap handling).
        // 按角域【逐段裁剪】链：每条链只保留落在 [lo,hi] 的连续点段，长链切成多块各画各的，
        // 不再整条重复挂到每个覆盖 chunk（否则每个 chunk 画完整链 → 反复重叠的横条）。
        static List<Chain> SelectByAngle(List<Chain> src, double lo, double hi)
        {
            var outList = new List<Chain>();
            foreach (var ch in src)
            {
                var pts = ch.pts;
                int n = ch.closed ? pts.Count : pts.Count - 1;
                var cur = new List<Vec2>();
                for (int i = 0; i < n; i++)
                {
                    var a = pts[i]; var b = pts[(i + 1) % pts.Count];
                    double aa = Norm(Math.Atan2(a.y, a.x)), ab = Norm(Math.Atan2(b.y, b.x));
                    bool ia = aa >= lo && aa <= hi, ib = ab >= lo && ab <= hi;
                    if (ia && ib)
                    {
                        if (cur.Count == 0) cur.Add(a);
                        cur.Add(b);
                    }
                    else if (ia != ib)
                    {
                        // ★ 跨界段：按 chunk 角边界求交截断，保留域内那一截（不再双侧丢弃）。
                        //   旧逻辑丢弃跨界段 → 每 chunk 边界丢一小截（实测 0.73% 洞壁长）→ 补偿弧/洞壁端点接不上 → 漏缝。
                        double edge = ib ? lo : hi; // ia&&!ib → 出界于hi；!ia&&ib → 入界于lo
                        Vec2 inside = ib ? b : a, outside = ib ? a : b;
                        var cut = RayAngleHit(inside, outside, edge);
                        if (cut.HasValue)
                        {
                            if (ib) { // 从域外进入：先补交点，再补域内端点
                                if (cur.Count > 1) { outList.Add(new Chain(cur, false)); cur = new List<Vec2>(); }
                                cur.Add(cut.Value); cur.Add(inside);
                            }
                            else { // 从域内出去：补域内端点 + 交点，然后收链
                                if (cur.Count == 0) cur.Add(inside);
                                cur.Add(cut.Value);
                                if (cur.Count > 1) outList.Add(new Chain(cur, false));
                                cur = new List<Vec2>();
                            }
                        }
                        else { if (cur.Count > 1) outList.Add(new Chain(cur, false)); cur = new List<Vec2>(); }
                    }
                    else { if (cur.Count > 1) outList.Add(new Chain(cur, false)); cur = new List<Vec2>(); }
                }
                if (cur.Count > 1) outList.Add(new Chain(cur, false));
            }
            return outList;
        }

        // 线段 p(in域)→q(out域) 与角度 θ 射线的交点（θ 在两端角度之间）。
        static Vec2? RayAngleHit(Vec2 p, Vec2 q, double theta)
        {
            double dx = Math.Cos(theta), dy = Math.Sin(theta);
            double rx = q.x - p.x, ry = q.y - p.y;
            double den = dx * ry - dy * rx;
            if (Math.Abs(den) < 1e-12) return null;
            double t = (p.x * ry - p.y * rx) / den; // 射线参数（=交点半径）
            double u = (p.x * dy - p.y * dx) / den; // 线段参数
            if (t <= 0 || u < -1e-6 || u > 1 + 1e-6) return null;
            return new Vec2(dx * t, dy * t);
        }

        static double SegHitParam(Vec2 p, Vec2 q, Vec2 a, Vec2 b)
        {
            double rx = q.x - p.x, ry = q.y - p.y, sx = b.x - a.x, sy = b.y - a.y, den = rx * sy - ry * sx;
            if (Math.Abs(den) < 1e-9) return double.NaN;
            double t = ((a.x - p.x) * sy - (a.y - p.y) * sx) / den;
            double u = ((a.x - p.x) * ry - (a.y - p.y) * rx) / den;
            return (t > 1e-7 && t < 1 - 1e-7 && u >= -1e-7 && u <= 1 + 1e-7) ? t : double.NaN;
        }

        // ★ 全周常驻描边容器：洞壁几何固定，不能挂在按需加载的 chunk 子物体下
        //   （火箭高速冲到未加载区时 chunk 不存在 → 描边一起消失 → 两层碰撞体全空）。
        //   容器 DontDestroyOnLoad，每帧 Follow 到行星中心渲染坐标，顶点用绝对行星坐标。
        static GameObject EnsureEdgeRoot(Planet p)
        {
            var go = CaveState.EdgeRoot(p);
            if (go == null)
            {
                go = new GameObject("SFSCave.WallEdges.Global");
                UnityEngine.Object.DontDestroyOnLoad(go);
                // 必须与游戏地形同 layer，否则火箭碰撞判定（检查 "Celestial Body"）不认。
                int celestial = LayerMask.NameToLayer("Celestial Body");
                if (celestial >= 0) go.layer = celestial;
                else if (CaveState.Chunks(p).Count > 0 && CaveState.Chunks(p)[0].go != null)
                    go.layer = CaveState.Chunks(p)[0].go.layer; // 退路：从现存 chunk 取
                var rb = go.AddComponent<Rigidbody2D>();
                rb.bodyType = RigidbodyType2D.Kinematic;
                CaveState.SetEdgeRoot(p, go);
                Debug.Log($"[SFSCave] 全周常驻描边容器已建 layer={go.layer}");
            }
            return go;
        }

        // 每帧把常驻容器摆到当前行星中心的渲染帧坐标（与 CaveStrokeViz.Follow 同一换算）。
        // 顶点存绝对行星坐标 → 世界坐标 = (-positionOffset) + 绝对点 = 正确渲染帧位置。
        public static void FollowEdgeRoot(Planet p)
        {
            var go = CaveState.EdgeRoot(p);
            if (go == null || WorldView.main == null) return;
            var c = WorldView.ToLocalPosition(default(Double2));
            go.transform.position = new Vector3(c.x, c.y, 0f);
        }

        // 点是否在闭合环内（射线法），用于判断扩张终点是否侵入别的洞腔。
        static bool PointInRing(double px, double py, List<Vec2> ring)
        {
            bool inside = false;
            int n = ring.Count;
            for (int i = 0, j = n - 1; i < n; j = i++)
            {
                var a = ring[i]; var b = ring[j];
                if (((a.y > py) != (b.y > py)) &&
                    (px < (b.x - a.x) * (py - a.y) / (b.y - a.y) + a.x))
                    inside = !inside;
            }
            return inside;
        }

        static double SignedArea(List<Vec2> pts)
        {
            double a = 0; int n = pts.Count;
            for (int i = 0, j = n - 1; i < n; j = i++) a += pts[j].x * pts[i].y - pts[i].x * pts[j].y;
            return a / 2;
        }

        // 洞腔环的包围盒缓存：点内测试前先做 O(1) AABB 筛选，避免每段全场扫描(性能关键)。
        struct CavityBox
        {
            public double minX, minY, maxX, maxY;
            public bool solid;          // 外环(area>0)内=洞腔(true)；内环(area<0)内=岩石岛(false)
            public List<Vec2> pts;
        }

        static List<CavityBox> BuildCavityBoxes(List<Chain> cavities)
        {
            var boxes = new List<CavityBox>();
            if (cavities == null) return boxes;
            foreach (var ch in cavities)
            {
                if (!ch.closed || ch.pts.Count < 3) continue;
                var b = new CavityBox {
                    minX = double.MaxValue, minY = double.MaxValue,
                    maxX = double.MinValue, maxY = double.MinValue,
                    solid = SignedArea(ch.pts) > 0, pts = ch.pts
                };
                foreach (var p in ch.pts)
                {
                    if (p.x < b.minX) b.minX = p.x;
                    if (p.x > b.maxX) b.maxX = p.x;
                    if (p.y < b.minY) b.minY = p.y;
                    if (p.y > b.maxY) b.maxY = p.y;
                }
                boxes.Add(b);
            }
            return boxes;
        }

        // 点是否落在任一洞腔内部。洞腔 = 外环(面积>0)内 ∩ 内环(面积<0)外。
        static bool PointInAnyCavity(double px, double py, List<CavityBox> boxes)
        {
            bool inside = false;
            foreach (var b in boxes)
            {
                if (px < b.minX || px > b.maxX || py < b.minY || py > b.maxY) continue; // AABB 预筛
                if (PointInRing(px, py, b.pts)) inside = b.solid;
            }
            return inside;
        }

        // 从 q 沿岩石法线 (rnx,rny) 的安全扩张量：若 maxExt 终点侵入别的洞腔，
        // 二分缩短到刚好不侵入(留 15% 余量)。解决两洞间隔<maxExt 时互相压洞。
        static double SafeExtend(Vec2 q, double rnx, double rny, double maxExt, List<CavityBox> boxes)
        {
            if (boxes.Count == 0) return maxExt;
            if (!PointInAnyCavity(q.x + rnx * maxExt, q.y + rny * maxExt, boxes)) return maxExt;
            double lo = 0.0, hi = maxExt;
            for (int it = 0; it < 14; it++)
            {
                double mid = (lo + hi) * 0.5;
                if (PointInAnyCavity(q.x + rnx * mid, q.y + rny * mid, boxes)) hi = mid;
                else lo = mid;
            }
            return lo * 0.85;
        }

        // 高速"插入线中动不了"根治：零厚度 EdgeCollider 法线会翻转。改用【单向岩石侧实体段】——
        // 每段一个矩形：洞腔侧边 A→B 保持原洞壁线(不压洞)，岩石侧边朝空腔反方向外扩 rockD。
        // 每段独立 → 规避连续 offset 带在内凹处的自交死结；全部 usedByComposite 合并成一个
        // CompositeCollider2D(实心、法线恒朝洞腔)，运行时开销比一堆 EdgeCollider 更低。
        // 岩石侧方向(验证 --rockside)：闭合环面积>0 → 洞腔在左法线侧 → 岩石=右法线(+dy,-dx)；
        // 面积<0 反之；开链(补偿弧)空腔在径向外侧 → 岩石朝地心。
        static void ApplyEdgesGlobal(GameObject root, List<Chain> chains, List<Chain> cavities)
        {
            foreach (var old in root.GetComponents<EdgeCollider2D>()) UnityEngine.Object.Destroy(old);
            foreach (var old in root.GetComponents<PolygonCollider2D>()) UnityEngine.Object.Destroy(old);
            var oldComp = root.GetComponent<CompositeCollider2D>();
            if (oldComp != null) UnityEngine.Object.Destroy(oldComp);

            const double rockD = 2.0; // 朝岩石单向加厚(米)。洞腔侧不动,不影响洞宽。

            var cavityBoxes = BuildCavityBoxes(cavities); // 一次预计算，供各段裁剪复用

            // ★ 不用 CompositeCollider2D：它接管子 collider 后会清空 PolygonCollider2D.points，
            //   且合并几何在 chunk 增删触发物理重建时丢失 → 青线/物理随 chunk 切换时有时无。
            //   改用独立实心矩形 PolygonCollider2D：每段自带 rockD 厚度，法线恒朝洞腔，
            //   高速穿越时从体外进入体内被推回，不翻转、不卡墙，也不依赖任何重建时机。
            foreach (var ch in chains)
            {
                if (ch.pts.Count < 2) continue;
                var pts = ch.pts;
                int n = ch.closed ? pts.Count : pts.Count - 1;
                if (n < 1) continue;

                int sign = 1; // 闭合环: +1 岩石在右法线, -1 岩石在左法线
                if (ch.closed)
                {
                    double a2 = 0;
                    for (int i = 0, j = n - 1; i < n; j = i++)
                        a2 += pts[j].x * pts[i].y - pts[i].x * pts[j].y;
                    sign = a2 > 0 ? 1 : -1;
                }

                for (int i = 0; i < n; i++)
                {
                    var a = pts[i];
                    var b = pts[(i + 1) % pts.Count];
                    double dx = b.x - a.x, dy = b.y - a.y;
                    double len = Math.Sqrt(dx * dx + dy * dy);
                    if (len < 1e-6) continue;

                    double rnx, rny; // 岩石侧单位法线
                    if (ch.closed)
                    {
                        rnx = sign * dy / len;
                        rny = -sign * dx / len;
                    }
                    else
                    {
                        double mx = (a.x + b.x) * 0.5, my = (a.y + b.y) * 0.5;
                        double ml = Math.Sqrt(mx * mx + my * my);
                        if (ml < 1e-6) continue;
                        rnx = -mx / ml; rny = -my / ml;
                    }

                    // 两端各算安全扩张量并取最小：任一端的岩石侧若逼近另一个洞腔就收缩，
                    // 避免两洞间隔<rockD 时 A 的墙压进 B 洞腔（薄壁处合成完整薄墙）。
                    double ext = Math.Min(SafeExtend(a, rnx, rny, rockD, cavityBoxes),
                                          SafeExtend(b, rnx, rny, rockD, cavityBoxes));
                    if (ext < 0.05) continue;

                    var pc = root.AddComponent<PolygonCollider2D>();
                    pc.points = new[] {
                        new Vector2((float)a.x, (float)a.y),
                        new Vector2((float)b.x, (float)b.y),
                        new Vector2((float)(b.x + rnx*ext), (float)(b.y + rny*ext)),
                        new Vector2((float)(a.x + rnx*ext), (float)(a.y + rny*ext))
                    };
                    pc.isTrigger = false; // 独立实心碰撞体（非 composite、非 trigger）
                }
            }
        }

        // 高度场为主：把原生 PolygonCollider2D 的 path 改成"圆心 → 首墙半径(绿线)"核心层。
        // 照旧 mod BuildCorePath（实机验证）：path[0]=圆心(-offset)，之后每角 CosSin(θ,h(θ))-offset，
        // PolygonCollider2D 自动闭合末点回圆心。火箭在核心层外(洞腔)飞 = 进洞。
        static void ApplyCorePath(Planet p, CaveState.ChunkEntry ck, List<Chain> walls, double R, double lo, double hi)
        {
            var pc = ck.native;
            if (pc == null) return;
            Vector2 offset = new Vector2((float)ck.offX, (float)ck.offY);

            // 采样角度：均匀基底(按弧长) ∪ 洞壁顶点角(±EPS 捕捉 U 形拐点)，与沙盒 recalc 同策略。
            var angles = new List<double>();
            double arc = Math.Max(hi - lo, 1e-4) * R;
            int baseN = Math.Max(8, Math.Min(512, (int)Math.Ceiling(arc / Config.surfaceStep)));
            for (int k = 0; k <= baseN; k++) angles.Add(lo + (hi - lo) * k / baseN);
            const double EPS = 1e-4;
            var wallPts = new List<Vec2>();
            foreach (var ch in walls) foreach (var pt in ch.pts) wallPts.Add(pt);
            foreach (var pt in wallPts)
            {
                double a = Math.Atan2(pt.y, pt.x);
                // 归一化到 [lo,hi]（含跨 2π 环绕）
                double[] cand = { a, a + CaveGeometry.TAU, a - CaveGeometry.TAU };
                foreach (var c in cand)
                    if (c >= lo - EPS && c <= hi + EPS) { angles.Add(c - EPS); angles.Add(c); angles.Add(c + EPS); }
            }
            angles.Sort();
            var uniq = new List<double>();
            foreach (var a in angles)
            {
                double v = Math.Max(lo, Math.Min(hi, a));
                if (uniq.Count == 0 || v - uniq[uniq.Count - 1] > 1e-7) uniq.Add(v);
            }

            // path[0] = 圆心（相对 chunk offset）
            var path = new List<Vector2> { new Vector2(-offset.x, -offset.y) };
            foreach (var th in uniq)
            {
                double h = CachedHeight(p, th, R); // 绿线高度场（查全周缓存，O(1)）
                double rad = h;
                path.Add(new Vector2(
                    (float)(rad * Math.Cos(th) - offset.x),
                    (float)(rad * Math.Sin(th) - offset.y)));
            }
            pc.pathCount = 1;
            pc.SetPath(0, path.ToArray());
        }

        // Debug: 收集当前所有 collider 的真实几何（还原成行星本地坐标，与笔迹同系）。
        //   core → 原生 PolygonCollider2D 地表段（高度场碰撞边界）→ 品红
        //   aux  → 自建 EdgeCollider2D（洞壁+补偿弧）→ 青线
        // F9 青线专用纯几何缓存：直接来自描边链，不读 usedByComposite 子 collider 的 points。
        // 原因：composite GenerateGeometry 后会接管/重置子 PolygonCollider2D 的 path，
        // 使其在 chunk 增删触发 debug 重建时"时有时无"（青线随 chunk 切换消失）。
        // 洞壁段的 A→B 正是矩形实体段的洞腔侧边，几何等价且连续。
        static Planet debugAuxOwner;
        static List<List<Vec2>> debugAuxCache = new List<List<Vec2>>();  // 洞壁（青）
        static List<List<Vec2>> debugBridgeCache = new List<List<Vec2>>(); // 补偿弧（黄）

        // wallChains/auxChains 分开缓存，便于 F9 三色区分洞壁与补偿弧。
        static void CacheDebugAux(Planet p, List<Chain> wallChains, List<Chain> auxChains)
        {
            debugAuxOwner = p;
            debugAuxCache = new List<List<Vec2>>();
            foreach (var ch in wallChains)
                if (ch.pts != null && ch.pts.Count >= 2) debugAuxCache.Add(new List<Vec2>(ch.pts));
            debugBridgeCache = new List<List<Vec2>>();
            foreach (var ch in auxChains)
                if (ch.pts != null && ch.pts.Count >= 2) debugBridgeCache.Add(new List<Vec2>(ch.pts));
        }

        public static void CollectColliderGeometry(Planet p, out List<List<Vec2>> core, out List<List<Vec2>> aux, out List<List<Vec2>> bridges)
        {
            core = new List<List<Vec2>>();
            aux = new List<List<Vec2>>();
            bridges = new List<List<Vec2>>();
            foreach (var ck in CaveState.Chunks(p))
            {
                if (ck.go == null) continue;
                Vector2 off = new Vector2((float)ck.offX, (float)ck.offY);
                // 原生高度场碰撞边界：只取地表点 points[1..11]；
                // points[0]/[12] 是地下 1000m 深埋点，画出会成两条长竖线，非地表边界。
                if (ck.native != null && ck.native.enabled)
                {
                    var np = ck.native.points;
                    if (np != null && np.Length >= 12)
                    {
                        var line = new List<Vec2>();
                        for (int i = 1; i <= 11; i++) line.Add(new Vec2(np[i].x + off.x, np[i].y + off.y));
                        core.Add(line);
                    }
                }
            }
            // F9 青线走纯几何缓存（描边链），不读 composite 子 collider 的 points：
            // composite GenerateGeometry 后会清空/改写子 path，导致青线随 chunk 切换时有时无。
            // 缓存即完整洞壁链，比逐段 A→B 更连续。
            if (p == debugAuxOwner)
            {
                foreach (var line in debugAuxCache) aux.Add(new List<Vec2>(line));
                foreach (var line in debugBridgeCache) bridges.Add(new List<Vec2>(line));
            }
        }

        // ===== 原生 PolygonCollider2D 地表点改写（真正的"碰撞高度场"落地）=====
        // 反编译 GetTerrainPoints: points[0]=起点深埋, points[1..11]=地表, points[12]=终点深埋。
        // ★ 只在【真被洞压低】的地表点改写；无洞点保留游戏原始精确地形（含深埋点），
        //   否则 180 基底插值会把海洋/无洞海底碰撞点改错最多 ~84m（"海底碰撞被改变"根因）。
        // 调用方须提供 offset（chunk.position，行星本地绝对系下的浮动原点）。
        public static bool RewriteNativeSurface(PolygonCollider2D pc, Planet p, double R, double offX, double offY)
        {
            if (pc == null || !HasField(p)) return false;
            var pts = pc.points;
            if (pts == null || pts.Length < 13) return false;
            var walls = CachedWalls(p);
            // 地表点 points[1..11]：仅被洞压低的点改写（同源判据），无洞点原样保留
            for (int i = 1; i <= 11; i++)
            {
                double px = pts[i].x + offX, py = pts[i].y + offY; // 绝对(行星本地)
                double th = Math.Atan2(py, px);
                if (!IsHollowAngle(p, th, walls, R, out double fw)) continue; // 无洞：保留原始点
                pts[i] = new Vector2((float)(fw * Math.Cos(th) - offX), (float)(fw * Math.Sin(th) - offY));
            }
            // 深埋点 points[0]/[12]：按对应端点(1/11)的最终半径下移 1000m。
            // 端点无洞时其半径就是原始地形，深埋点重算后与原值一致（无害）；端点被压则随之下移。
            for (int k = 0; k < 2; k++)
            {
                int idx = k == 0 ? 0 : 12;
                int srcIdx = k == 0 ? 1 : 11;
                double px = pts[srcIdx].x + offX, py = pts[srcIdx].y + offY;
                double th = Math.Atan2(py, px);
                double baseRad = Math.Sqrt(px * px + py * py); // 端点最终半径（原始或被压后）
                double rad = Math.Max(1.0, baseRad - 1000.0);
                pts[idx] = new Vector2((float)(rad * Math.Cos(th) - offX), (float)(rad * Math.Sin(th) - offY));
            }
            // 诊断：每块打一行角度范围 + 最小半径，看洞所在 chunk 是否被覆盖/压低
            {
                double minRad = double.MaxValue, minTh = 0, maxTh = 0;
                for (int i = 1; i <= 11; i++)
                {
                    double ax = pts[i].x + offX, ay = pts[i].y + offY;
                    double rad = Math.Sqrt(ax * ax + ay * ay);
                    double th = Math.Atan2(ay, ax) * 180 / Math.PI;
                    if (rad < minRad) { minRad = rad; minTh = th; }
                    if (i == 1) maxTh = th;
                }
                Debug.Log($"[SFSCave] 改写诊断 off=({offX:F0},{offY:F0}) 角度~{maxTh:F4}° 最小半径={minRad:F1}@{minTh:F4}°");
            }
            pc.points = pts;
            return true;
        }

        // Rebuild 后刷新已存在 chunk 的原生 collider points（画洞后已建块不会重构造）。
        static void RefreshNativePoints(Planet p, CaveState.ChunkEntry ck, double R)
        {
            if (ck.native == null) return;
            RewriteNativeSurface(ck.native, p, R, ck.offX, ck.offY);
        }

        static int CountPts(List<Chain> chains) { int n = 0; foreach (var c in chains) n += c.pts.Count; return n; }

        // position = G - ToLocalPosition(default). See old mod derivation.
        public static Vector2 ColliderOffset(GameObject go)
        {
            var g3 = go.transform.position;
            var g = new Vector2(g3.x, g3.y);
            var negOffset = WorldView.ToLocalPosition(default(Double2));
            return g - negOffset;
        }
    }
}
