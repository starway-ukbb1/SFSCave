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

        static double surfR;
        static string surfKey;
        static Func<double, double> nativeHeight; // 捕获 planet 的精确高度函数: th -> R+h(th)

        // Install the native surface as the geometry provider (direct native query, no re-interpolation).
        static void PrepareSurface(Planet p)
        {
            string key = p.codeName ?? p.Radius.ToString("R");
            if (nativeHeight != null && surfKey == key) { InstallProvider(p); return; }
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
                // 洞几何基准必须取"未抬高"的原生地表：置旁路标志让 P7 跳过抬升。
                // 用 finally 保证标志一定恢复（否则 P7 永久失效）。
                double h;
                bool prev = CaveState.geometrySampling;
                CaveState.geometrySampling = true;
                try { h = planet.GetTerrainHeightAtAngle(a, false); }
                catch { h = 0; }
                finally { CaveState.geometrySampling = prev; }
                v = surfR + h;
                if (cache.Count < 200000) cache[q] = v; // 上限保护（只存未抬高的原生值）
                return v;
            };
            InstallProvider(p);
        }

        // 洞几何的地表基准 = 原生地表 + 当前桶场抬升。
        //   玩家在抬高后的地表上画洞，笔迹点 rad≈Rsurf+lift；基准必须含 lift，
        //   否则 InsideSurf 把笔迹判为"地表外"裁掉 → 洞壁链空 → 挖不出洞。
        //   注意：抬高笔反算 lift 走 NativeSurfaceRadius(纯原生，旁路桶场)，不经过这里，避免递归。
        static void InstallProvider(Planet p)
        {
            var nh = nativeHeight;
            CaveGeom.CaveGeometry.SurfFn = (th, _ignored) => nh(th) + CaveRaiseState.SampleField(p, th);
        }

        // 给 CaveRaiseState.RebuildFromStrokes 用的公开入口，
        //   确保 SurfFn 指向"未抬高"的原生地表（旁路 P7），用它反算 lift = rad - native。
        public static void PrepareSurfacePublic(Planet p) { PrepareSurface(p); }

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

        // 判据用【精确射线求交】：无洞区 FirstWallRadius == Rsurf，差严格为 0，绝不误判；
        // 洞区高度 rad 返回 CachedHeight（与描边同源）。
        // 判据管"是不是洞"（必须精确），高度管"洞多深"（同源即可）。
        public static bool IsHollowField(Planet p, double th, double R, out double rad)
        {
            double fw = CaveGeometry.FirstWallRadius(th, CachedWalls(p), R);
            if (fw >= CaveGeometry.Rsurf(th, R) - 0.5) { rad = fw; return false; }
            rad = CachedHeight(p, th, R);
            return true;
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
                    // 反侵入：points 可能已被 RewriteNativeSurface 变长（洞口插入采样点）。
                    //   地表点=1..Length-2，末位是深埋点。首尾地表角度始终不变，角域推导照旧。
                    int lastSurf = pts.Length - 2;
                    double a1 = Math.Atan2(pts[1].y + py, pts[1].x + px);
                    double a11 = Math.Atan2(pts[lastSurf].y + py, pts[lastSurf].x + px);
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

        // 增量登记单个新建 chunk。地形碰撞块在飞行中频繁构造，绝不能为此跑全量 Rebuild。
        // 角域推导与 DiscoverChunks 同源：points[1..11] 是 11 个地表点，gap×11 = 块角宽。
        public static void RegisterChunk(Planet p, GameObject go, PolygonCollider2D native, double px, double py)
        {
            if (p == null || go == null || native == null || native.points == null || native.points.Length < 12) return;
            var known = CaveState.Chunks(p);
            foreach (var e in known) if (e.go == go) return;
            var pts = native.points;
            // 反侵入：地表点=1..Length-2（末位深埋点），兼容变长 points。
            int lastSurf = pts.Length - 2;
            double a1 = Math.Atan2(pts[1].y + py, pts[1].x + px);
            double a11 = Math.Atan2(pts[lastSurf].y + py, pts[lastSurf].x + px);
            double gap = Norm(a11) - Norm(a1);
            if (gap < 0) gap += CaveGeometry.TAU;
            double size = gap / 10.0 * 11.0;
            if (size <= 0 || size > 0.5) return;
            known.Add(new CaveState.ChunkEntry { go = go, native = native, from = Norm(a1), size = size, offX = px, offY = py });
        }

        // 按 Type 缓存 x/y FieldInfo：命中即 O(1) 字典查，查不到也缓存 null 避免重扫。
        static readonly Dictionary<System.Type, FieldInfo[]> double2Fields = new Dictionary<System.Type, FieldInfo[]>();
        public static bool TryReadDouble2(object o, out double x, out double y)
        {
            x = y = 0;
            if (o == null) return false;
            var t = o.GetType();
            if (!double2Fields.TryGetValue(t, out var fs))
            {
                fs = new FieldInfo[] {
                    t.GetField("x", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic),
                    t.GetField("y", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                };
                double2Fields[t] = fs;
            }
            if (fs[0] == null || fs[1] == null) return false;
            x = Convert.ToDouble(fs[0].GetValue(o)); y = Convert.ToDouble(fs[1].GetValue(o));
            return true;
        }

        // Cached wall chains per planet (rebuilt by Rebuild() on stroke commit).
        static readonly Dictionary<string, List<Chain>> wallCache = new Dictionary<string, List<Chain>>();
        // CacheKey 在 CachedHeight/CachedWalls 等逐角度热路径被调用：
        //   codeName 为 null 时按 Planet 实例缓存（ConditionalWeakTable 弱引用，不阻止 GC，场景切换新对象自动新 key）。
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Planet, string> keyCache
            = new System.Runtime.CompilerServices.ConditionalWeakTable<Planet, string>();
        static string CacheKey(Planet p)
        {
            if (p == null) return "_";
            if (p.codeName != null) return p.codeName;
            return keyCache.GetValue(p, _ => p.Radius.ToString("R"));
        }

        sealed class HeightField
        {
            public double[] th;   // 升序角度 [0,2π)
            public double[] h;    // 对应首墙半径（洞场）
        }
        static readonly Dictionary<string, HeightField> fieldCache = new Dictionary<string, HeightField>();

        // 反侵入：洞壁链顶点角度缓存（Norm 升序）。Rebuild 时随 fieldCache 一起建。
        //   RewriteNativeSurface 用它在本 chunk 角域内插入洞口边界采样点，
        //   让原生 collider 折线在洞口精确转折，而不是"地表点→洞壁点"一条斜线切进洞腔。
        static readonly Dictionary<string, double[]> mouthAngleCache = new Dictionary<string, double[]>();
        static void BuildMouthAngles(Planet p, List<Chain> walls)
        {
            var set = new List<double>();
            foreach (var ch in walls)
                foreach (var pt in ch.pts)
                    set.Add(Norm(Math.Atan2(pt.y, pt.x)));
            set.Sort();
            var uniq = new List<double>();
            foreach (var a in set)
                if (uniq.Count == 0 || a - uniq[uniq.Count - 1] > 1e-9) uniq.Add(a);
            mouthAngleCache[CacheKey(p)] = uniq.ToArray();
        }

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

        // ---- 增高场（高原/山脊）----
        // 抬高源是角度桶场。语义：抬高笔点存"抬起后位置"(rad = 原生地表 + lift)；重建时 lift = rad - 原生地表。
        //   笔刷悬空高度 = 抬升高度；后笔覆盖先笔；1048576 桶 + 相邻线性插值抹平台阶。
        //   下面三个 API 保留原名做代理，供 P7 / BuildingTilt / CaveElevationMesh / 存档链路调用。

        // 全量重放抬高笔 → 重建桶场（纳入拖动中的 pending 笔，实现实时预览）。
        public static void BuildElevationCache(Planet p)
        {
            PrepareSurface(p); // 让 SurfFn 指向原生地表（旁路 P7），供 RebuildFromStrokes 反算 lift
            CaveRaiseState.RebuildFromStrokes(p, CaveState.ElevationStrokesLive(p));
        }

        // 查某角度抬升量(米)：桶场相邻桶线性插值。无抬高返回 0。
        public static double CachedElevation(Planet p, double th) { return CaveRaiseState.SampleField(p, th); }

        // P7 门控：拖动中的增高笔也要让 P7 生效（抬高实时预览）。挖掘模式 HasElevationLive 为假。
        public static bool HasElevationField(Planet p) { return CaveState.HasElevationLive(p) && CaveRaiseState.IsActive(p); }

        // ---- 抬高实时预览：拖动中按 125ms 节流重建增高场 + 可见地形网格 ----
        // 只做增高场缓存重建与视觉网格重建，不动物理 collider（收笔时 Rebuild 会做完整重建）。
        // CaveBrush 在抬高模式拖动中每帧调用，内部节流；挖掘模式根本不会走到这里。
        // 原地改顶点：不销毁重建 DynamicTerrain，避免海岸线持续刷新。
        const float LiveRefreshInterval = 0.125f;
        static float lastLiveRefresh = -1f;
        public static void LiveElevationRefresh(Planet p)
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (lastLiveRefresh >= 0f && now - lastLiveRefresh < LiveRefreshInterval) return;
            lastLiveRefresh = now;
            BuildElevationCache(p);
            CaveElevationMesh.Refresh(p);   // 原地改顶点（原为 CaveTerrainRefresh.Refresh 销毁重建）
        }
        // ---- 挖掘实时并集预览（L1）：拖动中 125ms 节流重算并集 + 高度场，不碰 collider ----
        // 与抬高实时预览对称：只更新视觉/采样同源缓存（CachedWalls + fieldCache + mouthAngleCache），
        // PolygonCollider2D 仍收笔 Rebuild 时刷新（物理不实时）。
        // 三套缓存必须同时更新：黑带读 CachedWalls，P5/地形高度 hook 读 fieldCache(CachedHeight)，
        // 反侵入读 mouthAngleCache——只更新其中一个会重新制造视觉/碰撞错位刀片。
        // 全量 UnionByClipping（无增量）：单笔<=64 插值点，扫描线布尔只与相邻段求交，稳态规模小；
        // 若实测成瓶颈，再考虑"复用上次未密化并集结果"的简单增量档。
        static float lastLiveUnion = -1f;
        public static void LiveUnionRefresh(Planet p)
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (lastLiveUnion >= 0f && now - lastLiveUnion < LiveRefreshInterval) return;
            lastLiveUnion = now;
            if (!CaveState.enabled || p == null) return;
            PrepareSurface(p); // 确保 SurfFn 指向当前行星真实地表（ClipChainToSurface 裁剪基准）
            var strokes = CaveState.AllActive(p); // 含拖动中的 pending 笔
            double R = surfR;
            var walls = CaveGeometry.UnionByClipping(strokes, Config.halfThickness, Config.capN, R, Config.edgeMax);
            var custom = CaveState.CustomChains(p);
            if (custom.Count > 0)
                foreach (var ch in custom)
                    if (ch != null && ch.pts != null && ch.pts.Count >= 2)
                        walls.chains.Add(ch);
            CacheWalls(p, walls.chains);
            BuildFieldCache(p, walls.chains, R);
            BuildMouthAngles(p, walls.chains);
        }

        // 收笔/切模式时重置节流计时，保证下一次拖动立刻刷一帧。
        public static void ResetLiveRefreshTimer() { lastLiveRefresh = -1f; lastLiveUnion = -1f; }

        // ---- 建筑贴合 API：给 SpaceCenter 用 ----
        // 某角度抬高后的地表绝对半径（原生地表 + 增高场）。用 Game 的原生高度查询取基准。
        public static double ElevatedRadius(Planet p, double th)
        {
            double nativeH;
            try { nativeH = p.GetTerrainHeightAtAngle(th, false); } catch { nativeH = 0; }
            return p.Radius + nativeH + CachedElevation(p, th);
        }
        // 抬高后地表在某角度的切向倾角(度)：法线相对径向的偏角。
        // 径向 r(th)，切向 dr/ds = (dr/dth)/r，倾角 = atan(dr/ds)。正=沿角度增大方向抬升。
        public static double ElevationTiltDeg(Planet p, double th)
        {
            if (!HasElevationField(p)) return 0;
            double R = p.Radius;
            double eps = 0.008; // ~0.46°，足够平滑又能反映坡度
            double r1 = ElevatedRadius(p, th - eps);
            double r2 = ElevatedRadius(p, th + eps);
            double r0 = ElevatedRadius(p, th);
            if (r0 < 1) r0 = R;
            double dRdTh = (r2 - r1) / (2 * eps);
            double slope = dRdTh / r0;           // dr/ds
            return Math.Atan(slope) * 180.0 / Math.PI;
        }

        // ---- 外部 mod API：解析多边形撞击坑（直调通用布尔内核，非 stroke 近似）----
        // 调用方（如 SMB 撞击联动）给出撞击点(planet-local 米)、坑半径/深度，
        // 这里构造解析抛物线碗剖面 → PolygonClipping.Union（通用多边形并集）→ 密化 → 地表裁剪，
        // 生成成品洞壁链注入 customChains。返回注入的链数。后续由调用方触发 Rebuild+Save。
        // 一次喂一个精确多边形，不用多笔等宽 stroke 近似——这正是"直调内核"相对 stroke 方案的价值。
        public static int AddCrater(Planet p, double cx, double cy, double radius, double depth)
        {
            if (p == null || radius < 1 || depth < 1) return 0;
            PrepareSurface(p); // 确保 SurfFn 指向该星球的真实地表（裁剪用）
            double R = surfR;
            double rCenter = Math.Sqrt(cx * cx + cy * cy);
            if (rCenter < 1) return 0;
            double ux = cx / rCenter, uy = cy / rCenter;   // 径向向外单位向量
            double tx = -uy, ty = ux;                       // 切向单位向量

            // 解析碗剖面：沿切向 s∈[-radius, radius]，沿径向内陷 d(s)=depth·(1-(s/radius)²)。
            // 构造闭合多边形：上半支（坑壁，从坑口左→坑底→坑口右）+ 下半支（坑口外侧连线，略高于地表）。
            const int SEG = 48;
            var ring = new List<Vec2>();
            for (int i = 0; i <= SEG; i++)
            {
                double s = -radius + 2 * radius * i / SEG;
                double f = s / radius;
                double d = depth * (1 - f * f);             // 该切向位置的坑深（向内）
                ring.Add(new Vec2(cx + tx * s - ux * d, cy + ty * s - uy * d));
            }
            // 坑口封口线：沿地表外侧略有隆起（回到起点），形成一个闭合的下凹多边形
            // 用高于地表的包络点，保证 Union 后裁剪得到的是"开口朝地表"的碗形洞壁
            double lipLift = depth * 0.05;
            for (int i = SEG; i >= 0; i--)
            {
                double s = -radius + 2 * radius * i / SEG;
                ring.Add(new Vec2(cx + tx * s + ux * lipLift, cy + ty * s + uy * lipLift));
            }

            // 直调通用多边形并集内核：MultiPolygon = [ Polygon = [ Ring = [Pt...] ] ]
            var geom = new List<List<List<Pt>>>();
            var poly = new List<List<Pt>>();
            var pring = new List<Pt>();
            foreach (var v in ring) pring.Add(new Pt(v.x, v.y));
            poly.Add(pring); geom.Add(poly);
            var merged = PolygonClipping.Union(geom);

            int added = 0;
            foreach (var pgon in merged)
                foreach (var rg in pgon)
                {
                    var raw = new List<Vec2>();
                    for (int i = 0; i < rg.Count; i++) raw.Add(new Vec2(rg[i].x, rg[i].y));
                    if (raw.Count > 1 && Hypot(raw[0].x - raw[raw.Count - 1].x, raw[0].y - raw[raw.Count - 1].y) < 1e-6)
                        raw.RemoveAt(raw.Count - 1);
                    // 密化到 <= edgeMax
                    var pts = new List<Vec2>();
                    int n = raw.Count;
                    for (int i = 0; i < n; i++)
                    {
                        var a = raw[i]; var b = raw[(i + 1) % n];
                        double len = Hypot(b.x - a.x, b.y - a.y);
                        int steps = Math.Max(1, (int)Math.Ceiling(len / Config.edgeMax));
                        for (int k = 0; k < steps; k++)
                            pts.Add(new Vec2(a.x + (b.x - a.x) * k / steps, a.y + (b.y - a.y) * k / steps));
                    }
                    pts.Add(new Vec2(pts[0].x, pts[0].y));
                    foreach (var seg in CaveGeometry.ClipChainToSurface(pts, false, R))
                        if (seg.pts.Count > 1 && CaveState.AddCustomChains(p, new List<Chain> { seg }) > 0) added++;
                }
            return added;
        }

        static double Hypot(double a, double b) { return Math.Sqrt(a * a + b * b); }

        // Rebuild 诊断日志门控：DBG墙链/洞底诊断/DBG线/CollectColliderGeometry 仅在排查时有用，
        //   默认关，省下每次 Rebuild 的这部分开销；需要时置 true。
        public static bool VerboseDiagnostics = false;

        // Rebuild physics edges for a planet after strokes changed.
        public static void Rebuild(Planet p)
        {
            if (!CaveState.enabled) return;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            DiscoverChunks(p); // 主动发现现存 collider chunk（P1 构造器 patch 可能漏掉已建块）
            PrepareSurface(p);
            // 增高场（桶场）：有增高笔画则全量重放重建，否则清空（让 CachedElevation 返回 0）
            bool hasElevation = CaveState.HasElevation(p);
            bool hadElevation = CaveRaiseState.IsActive(p);
            if (hasElevation) BuildElevationCache(p);
            else CaveRaiseState.Clear(p);
            long tSurf = sw.ElapsedMilliseconds;
            var strokes = CaveState.AllActive(p);
            var R = surfR;

            // union + densify + surface-clip (one pass for whole planet; chunks just select by angle)
            var walls = CaveGeometry.UnionByClipping(strokes, Config.halfThickness, Config.capN, R, Config.edgeMax);
            // 并入外部 mod（如 SMB 撞击坑）直调内核生成的成品洞壁链。
            // 这些 chains 已经是 planet-local 坐标、已裁剪到地表，直接作为洞壁参与高度场与边壁。
            var custom = CaveState.CustomChains(p);
            if (custom.Count > 0)
            {
                foreach (var ch in custom)
                    if (ch != null && ch.pts != null && ch.pts.Count >= 2)
                        walls.chains.Add(ch);
            }
            long tUnion = sw.ElapsedMilliseconds;
            CacheWalls(p, walls.chains); // for P5 height hook
            if (VerboseDiagnostics)
            {
                // dump 洞壁链：首末点的角度(度)/半径
                int ci = 0;
                foreach (var ch in walls.chains)
                {
                    if (++ci > 8 || ch.pts.Count < 2) continue;
                    var f = ch.pts[0]; var l = ch.pts[ch.pts.Count - 1];
                    Debug.Log($"[SFSCave] DBG墙链#{ci} n={ch.pts.Count} 首θ={Math.Atan2(f.y,f.x)*180/Math.PI:F3}° r={Math.Sqrt(f.x*f.x+f.y*f.y):F0} 末θ={Math.Atan2(l.y,l.x)*180/Math.PI:F3}° r={Math.Sqrt(l.x*l.x+l.y*l.y):F0}");
                }
            }
            BuildFieldCache(p, walls.chains, R); // 全周高度场算一次，各 chunk 复用
            BuildMouthAngles(p, walls.chains);   // 反侵入：洞口边界角度缓存，供 collider 精确转折
            long tField = sw.ElapsedMilliseconds;
            if (VerboseDiagnostics)
            {
                // 诊断：U形洞底在所有笔迹点里，不在收笔端点。打印最深点 + 该角度高度场值。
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

            bool full = centerBlocked;

            List<Chain> surface = full ? BuildSurfaceBaseline(R, walls.chains, strokes) : new List<Chain>();
            long tBaseline = sw.ElapsedMilliseconds;
            // bridges (local mode): suppressed surface that is solid soil
            var bridges = full ? new List<Chain>() : BuildBridges(p, walls.chains, strokes, R);
            long tBridges = sw.ElapsedMilliseconds;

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
            ApplyEdgesGlobal(edgeRoot, edgeChains, walls.chains, strokes, R);
            if (VerboseDiagnostics)
            {
                int totalAux = CountPts(edgeChains);
                Debug.Log($"[SFSCave] Rebuild {strokes.Count}笔 {walls.chains.Count}链 " +
                          $"{(full ? "全自建" : "高度场主+自建辅")}: core块={totalCore} 辅助边点={totalAux} " +
                          $"surf={tSurf} union={tUnion - tSurf} baseline={tBaseline - tUnion} " +
                          $"bridges={tBridges - tBaseline} apply={sw.ElapsedMilliseconds - tBridges} total={sw.ElapsedMilliseconds}ms");
                CollectColliderGeometry(p, out _, out var dbgLines, out _, out _);
                int li = 0;
                foreach (var line in dbgLines)
                {
                    if (++li > 24 || line.Count < 2) continue;
                    var sb = new System.Text.StringBuilder();
                    for (int k = 0; k < Math.Min(40, line.Count); k++) sb.Append($"({line[k].x:F0},{line[k].y:F0}) ");
                    Debug.Log($"[SFSCave] DBG线#{li} n={line.Count}: {sb}");
                }
            }
            // 可见网格在 Chunk 构造时就烘好了高度；上面的碰撞刷新不会改 Mesh。
            // 有增高或刚撤销了最后一笔增高时才需要同步顶点；纯挖洞继续复用原网格。
            // 原地改顶点替代销毁重建。桶场已在本方法前半段重建，
            //   CachedElevation 返回新场；base 在进抬高模式时已捕获，直接重建即可。
            //   最后一笔增高被撤销时 CachedElevation=0 -> 顶点还原到 base（原生）。
            //   注意 base 可能尚未捕获（如外部直接改了 elevations 而没走 CaveBrush），
            //   此时首次 Refresh 会懒捕获——前提是该 mesh 顶点处于"当前桶场已应用"状态；
            //   常规交互路径（面板/笔刷）保证 SyncBase 先行，不受影响。
            // 抬高顶点同步：收笔/撤销/清空/重做都经由 Rebuild，在这里统一触发。
            // 最后一笔增高被撤销（hadElevation 但 !hasElevation）时也要还原到原生。
            if (hasElevation || hadElevation) CaveElevationMesh.Refresh(p);
        }

        static List<Chain> BuildSurfaceBaseline(double R, List<Chain> walls, List<Stroke> strokes)
        {
            const double maxStepArc = 8.0;
            double eps = 0.05 / R; // 5cm 角分辨率，洞口边界够锐
            var angles = new List<double>();
            foreach (var ch in walls)
                foreach (var pt in ch.pts)
                {
                    double a = Norm(Math.Atan2(pt.y, pt.x));
                    angles.Add(a - eps); angles.Add(a); angles.Add(a + eps);
                }
            if (angles.Count == 0)
            {
                // 无洞壁：整圈实心地表（保险路径）
                int nn = Math.Min(20000, Math.Max(720, (int)(CaveGeometry.TAU * R / maxStepArc)));
                var ring = new List<Vec2>(nn);
                for (int i = 0; i < nn; i++)
                {
                    double th = CaveGeometry.TAU * i / nn, rad = CaveGeometry.Rsurf(th, R);
                    ring.Add(new Vec2(rad * Math.Cos(th), rad * Math.Sin(th)));
                }
                return new List<Chain> { new Chain(ring, true) };
            }

            var normed = new List<double>(angles.Count);
            foreach (var a0 in angles) normed.Add(Norm(a0));
            normed.Sort();
            var uniq = new List<double>();
            foreach (var a in normed)
                if (uniq.Count == 0 || a - uniq[uniq.Count - 1] > eps * 0.5) uniq.Add(a);
            int n = uniq.Count;
            var solid = new bool[n];
            for (int i = 0; i < n; i++)
            {
                double th = uniq[i];
                solid[i] = !IsMouth(th, CaveGeometry.Rsurf(th, R), strokes);
            }

            var runs = new List<List<int>>();
            var cur = new List<int>();
            for (int i = 0; i < n; i++) { if (solid[i]) cur.Add(i); else { if (cur.Count > 0) { runs.Add(cur); cur = new List<int>(); } } }
            if (cur.Count > 0) runs.Add(cur);
            if (runs.Count > 1 && solid[0] && solid[n - 1])
            {
                var f = runs[0]; var l = runs[runs.Count - 1];
                runs.RemoveAt(0); runs.RemoveAt(runs.Count - 1);
                var merged = new List<int>(l); merged.AddRange(f); runs.Add(merged);
            }
            // 全圈实心：合并后唯一 run 覆盖首尾，角度展开接近 TAU
            var result = new List<Chain>();
            foreach (var run in runs)
            {
                if (run.Count < 2) continue;
                var angs = new List<double>(run.Count);
                double prev = uniq[run[0]];
                foreach (int idx in run)
                {
                    double a = uniq[idx];
                    while (a < prev - Math.PI) a += CaveGeometry.TAU;
                    angs.Add(a); prev = a;
                }
                double a0 = angs[0], a1 = angs[angs.Count - 1];
                if (a1 - a0 < 1e-9) continue;
                bool closed = a1 - a0 >= CaveGeometry.TAU - 1e-6;
                int sub = Math.Max(1, (int)Math.Ceiling((a1 - a0) * R / maxStepArc));
                var pts = new List<Vec2>(sub + 1);
                for (int s = 0; s <= sub; s++)
                {
                    double th = a0 + (a1 - a0) * s / sub, rad = CaveGeometry.Rsurf(th, R);
                    pts.Add(new Vec2(rad * Math.Cos(th), rad * Math.Sin(th)));
                }
                if (closed) pts.RemoveAt(pts.Count - 1);
                result.Add(new Chain(pts, closed));
            }
            return result;
        }

        static List<Chain> BuildBridges(Planet p, List<Chain> walls, List<Stroke> strokes, double R)
        {
            const double tol = 0.5;
            const double maxStepArc = 8.0;
            double eps = 0.05 / R; // 5cm 角分辨率——米级缝也接得上，远小于 hw

            // 洞壁链端点（补偿弧两端必须精确吸附到它们的实际坐标）。
            // 抬高场崖壁处 Rsurf 在几米内跳变数千米：若用 Rsurf(th±eps) 重算端点半径，
            // 5cm 的角偏移就足以让端点落到崖壁另一侧 → 补偿弧与洞壁链接不上 → 漏洞。
            var wallEndPts = new List<Vec2>();
            foreach (var wc in walls)
            {
                if (wc.pts.Count < 2) continue;
                wallEndPts.Add(wc.pts[0]);
                wallEndPts.Add(wc.pts[wc.pts.Count - 1]);
            }
            // 环绕角差（对任意角度——含展开后的 a0/a1——都正确）。
            Func<double, double, double> angDist = (a, b) =>
            {
                double d = (a - b) % CaveGeometry.TAU;
                if (d < 0) d += CaveGeometry.TAU;
                if (d > Math.PI) d = CaveGeometry.TAU - d;
                return d;
            };
            Func<double, Vec2, Vec2> snapEnd = (ang, fallback) =>
            {
                // 半径优先：只吸附到"位于正常地表 Rsurf 上"的洞壁链端点。
                // 抬高场崖壁顶(R+lift)与崖壁底(R)角度极近但半径差数千米，
                // 纯角度最近会误选崖壁底端点 → 补偿弧缩到崖壁底、接不上高原顶原生地表。
                double rsTarget = CaveGeometry.Rsurf(ang, R);
                Vec2 best = fallback;
                double bestScore = double.MaxValue;
                foreach (var we in wallEndPts)
                {
                    double d = angDist(Math.Atan2(we.y, we.x), ang);
                    if (d > 4 * eps) continue; // 采样角取自洞壁顶点 ±eps，端点角距 ≤ eps
                    double weRad = Math.Sqrt(we.x * we.x + we.y * we.y);
                    double score = Math.Abs(weRad - rsTarget) + d * R; // 半径差为主，角度差折算弧长为次
                    if (score < bestScore) { bestScore = score; best = we; }
                }
                return best;
            };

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

            // 4) 逐【相邻采样点区间】生成折线（关键修复：侧面内联通洞的 0°顶面线 + 90°侧面线）。
            //    旧算法用整段 run 的总角跨度算 sub，再在 [a0,a1] 上均匀采样 Rsurf(th)。
            //    抬高场崖壁只有 1 桶宽（≈1.9m 弧长），远小于按总跨度算出的采样步长（8m+），
            //    采样点直接跨过崖壁：顶面 R+lift 的点斜连到崖壁底 R 的点 → 一条 45° 斜线，
            //    既不在顶面水平走、也不沿崖壁径向走。
            //    新算法对每个区间独立加密并线性插值端点半径：
            //      · 平台段 ra==rb → 半径不变、角度变 → 沿圆弧切向 = 0° 顶面线
            //      · 崖壁段 ra→rb 骤变、角度几乎不变 → 径向 = 90° 侧面线
            //    两段在崖壁拐角自然成直角，不再有斜线。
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
                var pts = new List<Vec2>();
                for (int j = 0; j < angs.Count - 1; j++)
                {
                    double ta = angs[j], tb = angs[j + 1];
                    double ra = CaveGeometry.Rsurf(ta, R), rb = CaveGeometry.Rsurf(tb, R);
                    double arc = Math.Abs(tb - ta) * R;          // 切向弧长
                    double radial = Math.Abs(rb - ra);           // 径向落差（崖壁段可达数千米）
                    // 按【实际线段长度】加密：平台段=切向弧长，崖壁段=径向落差。
                    // 若只用 arc，崖壁段 arc≈0 → na=1 → 整根几千米径向线只有 2 点，
                    // 进碰撞构建变成 2m 厚×几千米长的细长"刀片"实体矩形，易穿墙。
                    double segLen = Math.Max(arc, radial);
                    int na = Math.Max(1, (int)Math.Ceiling(segLen / maxStepArc));
                    for (int k = 0; k <= na; k++)
                    {
                        double f = (double)k / na;
                        double t = ta + (tb - ta) * f;
                        double r = ra + (rb - ra) * f;
                        pts.Add(new Vec2(r * Math.Cos(t), r * Math.Sin(t)));
                    }
                }
                // 去掉区间接缝处的重复点（上一段 k==na 与下一段 k==0 同坐标）
                var clean = new List<Vec2>(pts.Count);
                foreach (var cp in pts)
                {
                    if (clean.Count > 0)
                    {
                        double dx = cp.x - clean[clean.Count - 1].x, dy = cp.y - clean[clean.Count - 1].y;
                        if (dx * dx + dy * dy < 1e-6) continue;
                    }
                    clean.Add(cp);
                }
                if (clean.Count < 2) continue;
                // 端点吸附：补偿弧两端必须精确落在洞壁链端点上，闭合碰撞边界。
                // 普通地形下 Rsurf 连续，吸附量 < 5cm 无副作用；抬高场崖壁处则消除
                // "补偿弧端点按 Rsurf(θ±eps) 重算 → 落到崖壁另一侧 → 接不上"的漏洞。
                double a0 = angs[0], a1 = angs[angs.Count - 1];
                clean[0] = snapEnd(a0, clean[0]);
                clean[clean.Count - 1] = snapEnd(a1, clean[clean.Count - 1]);
                // 碰撞体必须有厚度：ApplyEdgesGlobal.SafeExtendToSurface 要求点严格在
                // 地表以下(rad <= Rsurf-0.05) 才肯朝岩石侧外扩；补偿链点正好落在 Rsurf 上
                // → ok(0)=false → ext=0 → continue → 零厚度"刀片"碰撞体，火箭穿墙。
                // 统一径向内缩 0.2m，保证 ok(0)=true、外扩 2m 实体段成立。
                for (int q = 0; q < clean.Count; q++)
                {
                    double qr = Math.Sqrt(clean[q].x * clean[q].x + clean[q].y * clean[q].y);
                    if (qr < 0.2) continue;
                    double s = (qr - 0.2) / qr;
                    clean[q] = new Vec2(clean[q].x * s, clean[q].y * s);
                }
                outChains.Add(new Chain(clean, false));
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
            // 端点也算命中：洞壁经 ClipChainToSurface 后端点正好落在地表基线上，
            // 排除 t≈0/1 会漏掉洞口交点（全自建补偿弧堵洞口的另一半原因）。
            // 相邻基线段的重复计数由调用方的角度去重兜住。
            return (t >= -1e-7 && t <= 1 + 1e-7 && u >= -1e-7 && u <= 1 + 1e-7) ? t : double.NaN;
        }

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

        static bool PointInAnyCavity(double px, double py, List<CavityBox> boxes)
        {
            bool inCavity = false, inRock = false;
            foreach (var b in boxes)
            {
                if (px < b.minX || px > b.maxX || py < b.minY || py > b.maxY) continue; // AABB 预筛
                if (!PointInRing(px, py, b.pts)) continue;
                if (b.solid) inCavity = true;
                else inRock = true;
            }
            return inCavity && !inRock;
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

        static bool InAnyStrokeCavity(double px, double py, List<Stroke> strokes)
        {
            if (strokes == null) return false;
            foreach (var st in strokes)
            {
                double hw = st.HalfThickness > 0 ? st.HalfThickness : Config.halfThickness;
                if (st.points.Count == 1)
                {
                    if (CaveGeometry.DistPtSeg(px, py, st.points[0], st.points[0]) <= hw) return true;
                    continue;
                }
                for (int i = 0; i + 1 < st.points.Count; i++)
                    if (CaveGeometry.DistPtSeg(px, py, st.points[i], st.points[i + 1]) <= hw) return true;
            }
            return false;
        }

        // 高速"插入线中动不了"根治：零厚度 EdgeCollider 法线会翻转。改用【单向岩石侧实体段】——
        // 每段一个矩形：洞腔侧边 A→B 保持原洞壁线(不压洞)，岩石侧边朝空腔反方向外扩 rockD。
        // 每段独立 → 规避连续 offset 带在内凹处的自交死结；全部 usedByComposite 合并成一个
        // CompositeCollider2D(实心、法线恒朝洞腔)，运行时开销比一堆 EdgeCollider 更低。
        // 岩石侧方向(验证 --rockside)：闭合环面积>0 → 洞腔在左法线侧 → 岩石=右法线(+dy,-dx)；
        // 面积<0 反之；开链(补偿弧)空腔在径向外侧 → 岩石朝地心。
        // 岩石侧外扩的地表裁剪：悬空岛很薄时，2m 外扩可能顶出原生地表形成突起。
        // 沿法线二分，取仍完全位于地表以下的最大外扩量。
        static double SafeExtendToSurface(Vec2 q, double rnx, double rny, double maxExt, double R)
        {
            Func<double, bool> ok = t =>
            {
                double x = q.x + rnx * t, y = q.y + rny * t;
                double rad = Math.Sqrt(x * x + y * y);
                if (rad < 1e-9) return true;
                double th = Math.Atan2(y, x);
                return rad <= CaveGeometry.Rsurf(th, R) - 0.05;
            };
            if (ok(maxExt)) return maxExt;
            if (!ok(0)) return 0;
            double lo = 0, hi = maxExt;
            for (int i = 0; i < 18; i++)
            {
                double mid = (lo + hi) * 0.5;
                if (ok(mid)) lo = mid; else hi = mid;
            }
            return lo * 0.95;
        }

        static void ApplyEdgesGlobal(GameObject root, List<Chain> chains, List<Chain> cavities, List<Stroke> strokes, double R)
        {

            foreach (var old in root.GetComponents<EdgeCollider2D>()) UnityEngine.Object.DestroyImmediate(old);
            foreach (var old in root.GetComponents<PolygonCollider2D>()) UnityEngine.Object.DestroyImmediate(old);
            var oldComp = root.GetComponent<CompositeCollider2D>();
            if (oldComp != null) UnityEngine.Object.DestroyImmediate(oldComp);
            debugExpandCache.Clear(); // 与本次重建的 collider 一一对应

            const double rockD = 2.0; // 朝岩石单向加厚(米)。洞腔侧不动,不影响洞宽。

            var cavityBoxes = BuildCavityBoxes(cavities); // 一次预计算，供各段裁剪复用

            foreach (var ch in chains)
            {
                if (ch.pts.Count < 2) continue;
                var pts = ch.pts;
                int n = ch.closed ? pts.Count : pts.Count - 1;
                if (n < 1) continue;

                for (int i = 0; i < n; i++)
                {
                    var a = pts[i];
                    var b = pts[(i + 1) % pts.Count];
                    double dx = b.x - a.x, dy = b.y - a.y;
                    double len = Math.Sqrt(dx * dx + dy * dy);
                    if (len < 1e-6) continue;

                    double nx = dy / len, ny = -dx / len; // 右法线，恒垂直于墙段
                    double rnx, rny;
                    if (ch.closed)
                    {
                        rnx = nx; rny = ny;
                    }
                    else
                    {
                        double mx = (a.x + b.x) * 0.5, my = (a.y + b.y) * 0.5;
                        double probe = Math.Min(0.5, len * 0.2);
                        bool rightCavity = InAnyStrokeCavity(mx + nx * probe, my + ny * probe, strokes);
                        bool leftCavity = InAnyStrokeCavity(mx - nx * probe, my - ny * probe, strokes);
                        if (rightCavity && !leftCavity) { rnx = -nx; rny = -ny; }
                        else if (leftCavity && !rightCavity) { rnx = nx; rny = ny; }
                        else
                        {

                            double ml = Math.Sqrt(mx * mx + my * my);
                            if (ml < 1e-6) continue;
                            double dot = (-mx / ml) * nx + (-my / ml) * ny;
                            if (dot >= 0) { rnx = nx; rny = ny; }
                            else { rnx = -nx; rny = -ny; }
                        }
                    }

                // 两端各算安全扩张量并取最小：任一端的岩石侧若逼近另一个洞腔就收缩，
                    // 避免两洞间隔<rockD 时 A 的墙压进 B 洞腔（薄壁处合成完整薄墙）。
                    double ext = Math.Min(SafeExtend(a, rnx, rny, rockD, cavityBoxes),
                                          SafeExtend(b, rnx, rny, rockD, cavityBoxes));

                    ext = Math.Min(ext, Math.Min(
                        SafeExtendToSurface(a, rnx, rny, ext, R),
                        SafeExtendToSurface(b, rnx, rny, ext, R)));
                    if (ext < 0.05) continue;

                    var p0 = new Vector2((float)a.x, (float)a.y);
                    var p1 = new Vector2((float)b.x, (float)b.y);
                    var p2 = new Vector2((float)(b.x + rnx*ext), (float)(b.y + rny*ext));
                    var p3 = new Vector2((float)(a.x + rnx*ext), (float)(a.y + rny*ext));
                    var pc = root.AddComponent<PolygonCollider2D>();
                    pc.points = new[] { p0, p1, p2, p3 };
                    pc.isTrigger = false; // 独立实心碰撞体（非 composite、非 trigger）
                    // F9 第四色：把真实碰撞矩形（含岩石侧外扩）画出来。空气碰撞要看的是
                    // 这条实体带有没有侵入本该是空气的洞腔；只画 A→B 洞壁线不够。
                    debugExpandCache.Add(new List<Vec2> {
                        new Vec2(p0.x, p0.y), new Vec2(p1.x, p1.y),
                        new Vec2(p2.x, p2.y), new Vec2(p3.x, p3.y), new Vec2(p0.x, p0.y)
                    });
                }
            }
        }

        static void ApplyCorePath(Planet p, CaveState.ChunkEntry ck, List<Chain> walls, double R, double lo, double hi)
        {
            var pc = ck.native;
            if (pc == null) return;
            Vector2 offset = new Vector2((float)ck.offX, (float)ck.offY);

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
        static List<List<Vec2>> debugExpandCache = new List<List<Vec2>>(); // 岩石侧外扩实体矩形（橙）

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

        public static void CollectColliderGeometry(Planet p, out List<List<Vec2>> core, out List<List<Vec2>> aux, out List<List<Vec2>> bridges, out List<List<Vec2>> expand)
        {
            core = new List<List<Vec2>>();
            aux = new List<List<Vec2>>();
            bridges = new List<List<Vec2>>();
            expand = new List<List<Vec2>>();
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
                        // 反侵入：地表点=1..Length-2（末位深埋点），兼容插入洞口点后的变长 points。
                        var line = new List<Vec2>();
                        for (int i = 1; i <= np.Length - 2; i++) line.Add(new Vec2(np[i].x + off.x, np[i].y + off.y));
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
                foreach (var line in debugExpandCache) expand.Add(new List<Vec2>(line));
            }
        }

        public static bool RewriteNativeSurface(PolygonCollider2D pc, Planet p, double R, double offX, double offY)
        {
            if (pc == null || !HasField(p)) return false;
            var src = pc.points;
            if (src == null || src.Length < 13) return false;

            // 反侵入：原生 collider 是"地表折线 + 首尾深埋点"围成的实体岩石多边形。
            //   若洞口边界落在两个固定地表采样点之间，一条"地表点→洞壁点"的斜线会横切
            //   洞腔、侵入本该是空气的内部（火箭在洞里撞到隐形墙）。
            //   修法：在洞壁链顶点角度 ±EPS 处插入采样点，让折线在洞口精确转折——
            //   沿地表走到洞口 → 垂直下到洞壁 → 沿洞壁走 → 洞口再回到地表。
            //   无洞 chunk 无洞口角度可插 → 仍是原 13 点，零额外成本。
            int lastSurf = src.Length - 2;                 // 末位是深埋点；地表点=1..lastSurf
            double a1 = Math.Atan2(src[1].y + offY, src[1].x + offX);
            double span = Norm(Math.Atan2(src[lastSurf].y + offY, src[lastSurf].x + offX) - a1);
            if (span <= 1e-9) return false;

            // 候选角（相对 a1 的 [0,2π)）：原地表点 + 落在本角域内的洞壁顶点 ±EPS
            var cand = new List<double>();
            for (int i = 1; i <= lastSurf; i++)
                cand.Add(Norm(Math.Atan2(src[i].y + offY, src[i].x + offX) - a1));
            const double EPS = 1e-4; // 与 BuildFieldCache 同源；field.h 在这些角上是精确采样
            if (mouthAngleCache.TryGetValue(CacheKey(p), out var ma) && ma.Length > 0)
            {
                foreach (var av in ma)
                {
                    double rel = Norm(av - a1);
                    if (rel > 1e-9 && rel < span - 1e-9)
                        foreach (double d in new double[] { -EPS, 0, EPS })
                        {
                            double r = rel + d;
                            if (r > 1e-9 && r < span - 1e-9) cand.Add(r);
                        }
                }
            }
            cand.Sort();
            var uniq = new List<double>();
            foreach (var r in cand)
                if (uniq.Count == 0 || r - uniq[uniq.Count - 1] > 1e-8) uniq.Add(r);

            var outPts = new List<Vector2>(uniq.Count + 2);
            var rads = new double[uniq.Count];
            for (int i = 0; i < uniq.Count; i++)
            {
                double th = a1 + uniq[i];
                double rad;
                // 统一采样（反刀片）：洞区取 CachedHeight（描边高度场同源），无洞取原生真实地表。
                if (IsHollowField(p, th, R, out double hf)) rad = hf;
                else
                {
                    double h;
                    try { h = p.GetTerrainHeightAtAngle(th, false); } catch { h = 0; }
                    rad = R + h;
                }
                rads[i] = rad;
                outPts.Add(new Vector2((float)(rad * Math.Cos(th) - offX), (float)(rad * Math.Sin(th) - offY)));
            }
            if (outPts.Count < 2) return false;
            // 首尾深埋点：按首尾地表点最终半径下移 1000m，与端点同角度。
            double th0 = a1 + uniq[0], thN = a1 + uniq[uniq.Count - 1];
            double d0 = Math.Max(1.0, rads[0] - 1000.0);
            double dN = Math.Max(1.0, rads[rads.Length - 1] - 1000.0);
            outPts.Insert(0, new Vector2((float)(d0 * Math.Cos(th0) - offX), (float)(d0 * Math.Sin(th0) - offY)));
            outPts.Add(new Vector2((float)(dN * Math.Cos(thN) - offX), (float)(dN * Math.Sin(thN) - offY)));
            pc.points = outPts.ToArray();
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
