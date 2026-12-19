using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using SFS.World;
using SFS.World.Terrain;
using SFS.World.PlanetModules;
using SFS.WorldBase;
using SFS.Variables;

namespace VoxelCave
{
    // SELF-OWNED COLLIDER (v0.11.4 -- the real fix).
    //
    // Every prior build (0.11.0..0.11.3) tried to CARVE the engine's native
    // PolygonCollider2D in the AddChunks hot path. That was the wrong battle:
    //   * SFS re-creates those blocks every frame -> our carve fought a storm of
    //     SetPath calls -> stutter / "no response".
    //   * The native collider chunk's own transform is ROTATED+OFFSET per angular
    //     sector, so "block local angle" != "planet angle" -> InCaveBandRad
    //     always mis-judged -> airCols stayed 0 -> the hole never opened.
    //
    // v0.11.4 does what your own SFS notes prescribe: suppress native collider
    // creation (Harmony PREFIX on AddChunks/RemoveChunks returns false) and OWN
    // the collider ourselves. We build ONE GameObject whose transform is copied
    // verbatim from a real terrain chunk, so we live in the EXACT same local
    // space as the visible mesh (origin = planet core, absolute planet angles).
    // Then we emit one solid quad per angular segment per solid radius-band,
    // routed through CaveCarver.SolidIntervals() -- the single source of truth
    // the mesh also uses. Physics unions all quads into the rock; the air bands
    // are simply not emitted, so the L-cave pocket is open. Build once (and on
    // config change) -- never on the hot path.
    public static class CaveCollider
    {
        static GameObject sColGO = null;
        static PolygonCollider2D sCol = null;
        static Rigidbody2D sRb = null;   // kinematic body so our RocketStopper RECEIVES OnCollision* callbacks
        static LineRenderer sVisLR = null;   // v0.11.78 碰撞轮廓红线可视化 ("把空气带红线画出")
        static LineRenderer sScanLR = null;  // v0.12.2 扫描框(绿色): 紧贴洞穴的边界框
        static LineRenderer sScanSweepLR = null;  // v0.12.2 扫描线(黄色): 框内随进度移动的当前扫描角
        static GameObject sRoot = null;      // v0.12.1 常驻容器: 挂 sColGO/sVisLR, SFS 重建地形不碰它

        // Frame stolen from a real terrain chunk so our local space == mesh local space.
        static Transform sFrameParent = null;   // current planet's DT root (diagnostics/fallback only)
        static Vector3 sCenter = Vector3.zero;     // planet core in collider-local space (== GO origin, i.e. zero)
        static double sSampleRadius = 1.0;          // fallback surface radius from a real chunk
        static Planet sPlanet = null;
        static Planet sActivePlanet = null;   // planet we last BUILT a collider for

        static bool sBuilt = false;
        static bool sBuiltEnabled = false;
        static int sConfigVersion = 0;
        static int sBuiltConfig = -1;
        static bool sSubscribed = false;   // positionOffset.OnChange subscription state
        // v0.12 分帧建造: 3600 列全量单帧会卡 (用户 "防游戏无响应").
        // 状态字段化, 每帧 BuildTick 推进一段角度, 右下角进度条显示 BuildProgress.
        static bool sBuildActive = false;
        static double sBuildA = 0.0;          // 当前扫描角度 (rad)
        static double sBuildSegA0 = -1.0;     // open ceiling segment
        static int sBuildSegSrc = 0;           // 当前天花板段来源 (1=自动洞穴 2=笔刷dig 3=现实地形 4=抑制范围)
        static bool[] sCavNeedsCeil = null;    // v0.12 CAVITY-SCAN: 每 fineStep 列是否需要自建碰撞体
        static int[] sCavRegionId = null;      // v0.12 CAVITY-SCAN: 每 fineStep 列的分段键 (空腔连通分量 id)
        static bool[] sCavIsDonut = null;      // v0.12 CAVITY-SCAN: 每 fineStep 列是否为"环"(annulus) -- 最低实心不触核心, 夹封闭空洞 => 内壁+外壁=2 碰撞体
        static int sBuildNNear = 0, sBuildNCeil = 0;
        static List<Vector2[]> sBuildPaths = null;
        // letterBodies 权威口袋环注入: 由驱动(Verifier/游戏刻字系统)基于极坐标"灯泡"模型
        // (PocketScannerPolar, 移植自 draw_polar.html) 计算并注入. AddBlockIV 直接发射,
        // 跳过原极坐标列面并查集 —— 即碰撞体完全由核心光模型决定.
        // 驱动既可吃干净模板 L[key], 也可吃真实抖动挖洞几何 js (RunScan 默认后者).
        public static List<Vector2[]> sInjectedPaths = null;
        public static bool sUseInjected = false;
        // v0.15: 极坐标"灯泡"模型驱动开关. 默认 ON —— 输入反转(岩石=空气/洞穴=墙),
        // 红=自建碰撞体、橙=原生高度场、黑=空气. 设环境变量 VOXELCAVE_POLAR=0
        // 回退到 v0.14.1 极坐标列面并查集.
        static bool sUsePolarModel = ReadPolarEnv();
        static bool ReadPolarEnv()
        {
            try { return System.Environment.GetEnvironmentVariable("VOXELCAVE_POLAR") != "0"; }
            catch { return true; }
        }
        static List<double> sBuildRingAng, sBuildRingLo, sBuildRingHi;
        static List<double> sBuildDiscAng, sBuildDiscHi;
        static Vector2 sBuildCenter = Vector2.zero;
        static double sBuildCaveSpanRad = 0.0, sBuildERad = 0.0;
        public static float BuildProgress = 0f;   // 0..1 (UI 进度条)
        static float sLastZeroPathLog = -10f;     // v0.12.x: "0 solid paths" 节流日志时间
        const double BUILD_FRAME_ANGLE = Math.PI / 5.0;   // 每帧 36° → ~10 帧完成一次全量
        // 原 Build() 内局部常量, 提升为类字段 (静态方法需要)
        const int N_FINE = 3600;                   // 0.1° 全局采样
        static readonly double fineStep = 2.0 * Math.PI / N_FINE;
        const double MAX_RING_DEG = 1.0;
        static readonly double maxRingRad = MAX_RING_DEG * Math.PI / 180.0;
        const double CARVED_STEP = 0.1 * Math.PI / 180.0;
        static float sLastSinkLog = -10f;  // 原生碰撞 sink 密度埋点节流
        static int sSinkChunks, sSinkPts, sSinkHits;   // 累计统计 (sink 密度诊断)
        // 窄带原生抑制 (方案 B): AddChunksPrefix 把与洞穴带相交的原生 chunk 丢弃,
        // 记录其角度范围, Build 在这些范围发完整剖面 (visual mesh == collider).
        static readonly List<(double from, double to)> sSuppressed = new List<(double, double)>();
        static bool sNarrowMode = false;   // 本次 build 是否启用窄带兜底

        static bool InSuppressedRange(double a)
        {
            a = CaveCarver.NormRad(a);
            for (int i = 0; i < sSuppressed.Count; i++)
            {
                var r = sSuppressed[i];
                if (r.from <= r.to) { if (a >= r.from && a <= r.to) return true; }
                else { if (a >= r.from || a <= r.to) return true; }   // wrap
            }
            return false;
        }

        // cached planet terrain API (resolved by reflection; gracefully falls back)
        static MethodInfo sGetH = null;
        static MemberInfo sRadM = null;

        // v0.11.33 PERF: the 3600-point surface-radius profile (Hprof) depends
        // ONLY on the planet's height field, never on cave/dig config. Cache it
        // per planet so digging / slider drags rebuild the collider WITHOUT
        // re-sampling 3600 reflection calls (~30-70ms hitch per rebuild -- the
        // old "digging freezes the game" cost).
        static Planet sHprofPlanet = null;
        static double[] sHprof = null;
        // v0.11.33 PERF: sea level = planet.Radius, read ONCE per planet instead
        // of via reflection on every SurfaceRadius() call (3601 calls per build).
        static double sSeaLevel = -1.0;

        // v0.11.39: the native collider is kept for the WHOLE planet (it now
        // SINKS inside the cave band via the GetTerrainPoints postfix). We only
        // own the tunnel-ceiling band. No suppression state needed anymore.

        public static void ApplyPatches(Harmony h)
        {
            // v0.11.39 HYBRID v2 ("native sinks, self owns the ceiling"):
            //  - GetTerrainPoints postfix: for the COLLIDER output (forCollider:
            //    true) we sink every surface point inside the cave band down to
            //    the cave floor (FloorRadius). The native collider chunks are
            //    built from these points, so the cave band becomes an open
            //    sinkhole in the NATIVE collider -- the entrance shaft is open
            //    (nothing to block the rocket), the tunnel floor is native.
            //  - TerrainColliderManager.Chunk ctor postfix: enable
            //    useDelaunayMesh so the sunk concave outline is triangulated
            //    instead of silently convex-hulled (Unity 6), preserving the
            //    cave mouth. (v0.11.28's convex-hull trap -- the whole reason
            //    we avoided concave native paths -- no longer applies.)
            //  - Our self-owned collider now ONLY covers the CEILING band
            //    [rTop, H] above the tunnel (native sank the floor away; that
            //    rock overburden has no collider any more), plus any dig
            //    overhangs. Floor and walls are native. This is the "改高度场把
            //    洞穴区域的原生碰撞压到洞底，自建碰撞充当洞顶" idea.
            Type tm = typeof(TerrainModule);
            MethodInfo gtp = tm.GetMethod("GetTerrainPoints",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (gtp != null)
            {
                h.Patch(gtp, postfix: new HarmonyMethod(
                    AccessTools.Method(typeof(CaveCollider), nameof(GetTerrainPointsPostfix))));
                VCLog.Log("[CaveCollider] GetTerrainPoints sink postfix applied");
            }
            else
                VCLog.Log("[CaveCollider] FATAL: TerrainModule.GetTerrainPoints not found");

            Type tcm = typeof(TerrainColliderManager);
            ConstructorInfo chunkCtor = tcm.GetNestedType("Chunk",
                BindingFlags.Public | BindingFlags.NonPublic).GetConstructor(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null,
                    new[] { typeof(double), typeof(double), typeof(Planet), typeof(Transform) }, null);
            if (chunkCtor != null)
            {
                h.Patch(chunkCtor, postfix: new HarmonyMethod(
                    AccessTools.Method(typeof(CaveCollider), nameof(ChunkCtorPostfix))));
                VCLog.Log("[CaveCollider] native Chunk ctor postfix applied (useDelaunayMesh)");
            }
            else
                VCLog.Log("[CaveCollider] FATAL: TerrainColliderManager.Chunk ctor not found");

            MethodInfo add = tcm.GetMethod("AddChunks",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
            if (add != null)
            {
                // v0.11.39: native chunks are KEPT (they sink instead). This
                // prefix only resolves the active planet for our own build.
                h.Patch(add, prefix: new HarmonyMethod(
                    AccessTools.Method(typeof(CaveCollider), nameof(AddChunksPrefix))));
                VCLog.Log("[CaveCollider] AddChunks prefix applied (planet capture)");
            }
            else
                VCLog.Log("[CaveCollider] FATAL: AddChunks method not found");
        }

        // v0.11.39: native chunks are KEPT (they sink via GetTerrainPoints
        // postfix). This prefix only resolves the active planet for our own
        // ceiling collider.
        // 方案 B 窄带抑制: 原生 collider chunk 固定 11 点 (点距 ~chunkSize/10 ~0.3°),
        // 带宽 < 点距时 sink 一个点都落不进 -> 窄带 (大星球 10m 竖井) 在原生碰撞上
        // 100% 漏. 此时丢弃与洞穴带相交的原生 chunk (记录角度范围), 由自建 Build
        // 发完整剖面兜底. 宽带 (小星球) 不抑制, 走原生 sink + 自建 ceiling.
        static bool AddChunksPrefix(object __instance, object __0, object __1)
        {
            try
            {
                var owner = __1 as TerrainColliderModule;
                if (owner != null)
                {
                    var p = PlanetFromOwner(owner);
                    if (p != null) sPlanet = p;
                }
                if (sPlanet != null && sSampleRadius > 1.0)
                {
                    double caveSpan = (CaveConfig.CaveOpeningM * 0.5 + CaveConfig.CaveTunnelLenM)
                                      / Math.Max(sSampleRadius, 1.0);
                    double chunkSize = AngularChunkSizeOf(sPlanet);
                    // v0.11.77: dig 存在时也进窄带抑制 -- 圆形笔刷凹坑带极窄
                    // (0.0036°), 高 LOD 区 chunkSize 小导致 caveSpan < chunkSize/2
                    // 恒不成立, 凹坑带原生碰撞从不被抑制 + 自建剖面不接管 ->
                    // 碰撞没同步 (视觉擦了碰撞实心). 有 dig 一律抑制相交原生 chunk.
                    sNarrowMode = (caveSpan > 0.0 && caveSpan < chunkSize * 0.5) || CaveCarver.sDigs.Count > 0;
                    if (sNarrowMode)
                    {
                        var indexes = __0 as System.Collections.Generic.List<int>;
                        if (indexes != null && indexes.Count > 0 && chunkSize > 0.0)
                        {
                            sSuppressed.Clear();
                            var keep = new System.Collections.Generic.List<int>(indexes.Count);
                            foreach (int idx in indexes)
                            {
                                double from = chunkSize * idx;
                                double to = from + chunkSize;
                                if (CaveArcOverlapsChunk(from, to))
                                {
                                    sSuppressed.Add((CaveCarver.NormRad(from), CaveCarver.NormRad(to)));
                                    continue;   // 丢弃: 原生 chunk 由自建完整剖面替代
                                }
                                keep.Add(idx);
                            }
                            if (sSuppressed.Count > 0)
                            {
                                VCLog.Log($"[CaveCollider] NARROW mode: suppressed {sSuppressed.Count} native chunks (chunkSize={chunkSize * 180.0 / Math.PI:F2}deg caveSpan={caveSpan * 180.0 / Math.PI:F4}deg)");
                                indexes.Clear();
                                indexes.AddRange(keep);
                            }
                        }
                    }
                    else sSuppressed.Clear();
                }
                BuildIfNeeded();
            }
            catch (Exception e) { VCLog.Log("[CaveCollider] AddChunksPrefix err: " + e.Message); }
            return true; // let native chunk creation proceed -- they sink instead
        }

        // 原生 collider chunk 角度粒度 (反射 GetAngularChunkSize, 该方法是 static)
        static double AngularChunkSizeOf(Planet p)
        {
            try
            {
                if (sChunkSizeMethod == null)
                    sChunkSizeMethod = typeof(TerrainColliderManager).GetMethod("GetAngularChunkSize",
                        BindingFlags.Public | BindingFlags.Static);
                if (sChunkSizeMethod != null)
                {
                    object r = sChunkSizeMethod.Invoke(null, new object[] { p });
                    if (r != null) return Convert.ToDouble(r);
                }
            }
            catch { }
            return 0.0;
        }
        static MethodInfo sChunkSizeMethod = null;

        // chunk 角度范围 [from,to] 是否与任何洞穴带相交 (静态 L 洞 + N30 带 + dig)
        static bool CaveArcOverlapsChunk(double from, double to)
        {
            try
            {
                // 静态 L 洞弧 [e-2hw, te+2hw]
                double e = CaveConfig.EntranceDeg * Math.PI / 180.0;
                double hwRad = (CaveConfig.CaveOpeningM * 0.5) / Math.Max(sSampleRadius, 1.0);
                double te = e + (CaveConfig.CaveTunnelLenM / Math.Max(sSampleRadius, 1.0));
                double c0 = e - hwRad * 2.0, c1 = te + hwRad * 2.0;
                if (c1 - c0 >= Math.PI * 2.0) return true;
                double c0n = CaveCarver.NormRad(c0), c1n = CaveCarver.NormRad(c1);
                bool Seg(double a0, double a1, double b0, double b1) { return a0 <= b1 && b0 <= a1; }
                if (Seg(from, to, c0n, c1n)) return true;
                if (c1n < c0n && (Seg(from, to, c0n, Math.PI * 2.0) || Seg(from, to, 0.0, c1n))) return true;
                // N30 带
                for (int i = 0; i < CaveSystem.Bands.Count; i++)
                {
                    var b = CaveSystem.Bands[i];
                    if (b.a0 <= b.a1) { if (Seg(from, to, b.a0, b.a1)) return true; }
                    else if (Seg(from, to, b.a0, Math.PI * 2.0) || Seg(from, to, 0.0, b.a1)) return true;
                }
                // dig (合并区间)
                CaveCarver.RebuildDigRangesPublic();
                foreach (var d in CaveCarver.sDigRanges)
                    if (Seg(from, to, d.a0, d.a1)) return true;
            }
            catch { }
            return false;
        }

        // v0.11.39 HYBRID v2 -- "native sinks, self owns the ceiling".
        // TerrainModule.GetTerrainPoints(from_Angle_01, size_Angle_01,
        // pointCount, offset, forCollider, planet, out offsetAmount, out angles,
        // out height) returns Chunk.TerrainPoints whose .points[j+1] are the
        // surface points (Vector3, radius = planet.Radius + height[j], angle =
        // angles[j]) and .points[0]/[^1] are the chunk's end caps. The native
        // COLLIDER chunks (TerrainColliderManager.Chunk) call this with
        // forCollider:true; the visual mesh calls it with forCollider:false.
        // We sink every surface point whose angle is inside the cave band down
        // to the cave floor (FloorRadius) -- ONLY for the collider path, so the
        // visual terrain keeps its real height while the native collider opens
        // an entrance shaft / tunnel floor. Requires useDelaunayMesh (ChunkCtor
        // postfix) so the concave mouth survives; without it PolygonCollider2D
        // convex-hulls the sunk outline back to the original surface.
        static bool sSinkPointsWarned = false;   // 反射 points 字段缺失只告警一次
        static void GetTerrainPointsPostfix(TerrainModule __instance,
            object __result, double from_Angle_01, double size_Angle_01,
            int pointCount, bool offset, bool forCollider,
            SFS.WorldBase.Planet planet,
            object offsetAmount, double[] angles, double[] height)
        {
            try
            {
                if (!forCollider) return;                 // visual mesh untouched
                if (!CaveConfig.Enabled) return;
                if (__result == null || angles == null || height == null) return;
                // offsetAmount is a Double2 struct (out param); read x/y by
                // reflection to avoid hard-coding its namespace.
                double ox = 0.0, oy = 0.0;
                try
                {
                    var o = offsetAmount;
                    if (o != null)
                    {
                        var oyf = o.GetType().GetField("y", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        var oxf = o.GetType().GetField("x", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        if (oxf != null && oyf != null)
                        {
                            ox = Convert.ToDouble(oxf.GetValue(o));
                            oy = Convert.ToDouble(oyf.GetValue(o));
                        }
                    }
                }
                catch { }
                // Access the points array through reflection: Chunk.TerrainPoints
                // is a public nested class but its field layout differs across
                // game versions; grab "points" defensively.
                var pi = __result.GetType().GetField("points",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (pi == null)
                {
                    if (!sSinkPointsWarned)
                    {
                        VCLog.Log("[Sink] WARN: TerrainPoints.points field not found via reflection -- sink INACTIVE, dug holes won't open in collision (game version may have renamed the field).");
                        sSinkPointsWarned = true;
                    }
                    return;
                }
                var pts = pi.GetValue(__result) as Array;
                if (pts == null || pts.Length < 3) return;

                // Sink every interior surface point inside the band.
                // points[0] and points[^1] are the chunk end caps (offset by
                // 1000 units inward) -- leave them, they anchor the seam.
                int n = pts.Length;
                int nSink = 0;
                for (int j = 0; j < angles.Length && j + 1 < n; j++)
                {
                    double a = CaveCarver.NormRad(angles[j]);   // 归一化: 角度可超 2pi/为负 (band/ColumnState 裸比较会 miss)
                    double aNext = CaveCarver.NormRad(angles[j + 1]);
                    double H = planet.Radius + height[j];
                    // 精确地表半径替代稀疏 chunk 顶点半径 (起伏星球插值漂移数百米,
                    // 与检测/HUD 失配); 海洋角从海平面起. 与视觉 mesh 同基准.
                    double hx = CaveCarver.SurfaceRadiusExact(a);
                    if (hx > 0) H = hx;
                    double osl = CaveCarver.OceanSeaLevelIfOcean(a);
                    if (osl > 0) H = osl;
                    // P0-3 FIX: 原生碰撞每 chunk 仅 11 采样点, 洞(0.1°)常落不进单点.
                    // 扩展命中: 该点本身在 dig 内, 或其与相邻采样点跨过 dig 区间 ->
                    // 下沉, 使稀疏碰撞也能开出洞口 (台阶状, 比洞略宽, 但能进入).
                    bool inDig = CaveCarver.InAnyDig(a) || CaveCarver.CrossesAnyDig(a, aNext);
                    var st = CaveCarver.ColumnState(a, H);
                    if (st == CaveCarver.ColState.Full && !inDig && !CaveSystem.InBand(a)) continue;
                    nSink++;
                    double sinkR;
                    double dDep = DigDepthAt(a, H);
                    // P0-3 FIX (续): inDig 由"跨 dig 边界"触发时, 采样点 a 本身不在洞内
                    // -> DigDepthAt(a) 为 0/负 -> 点不下沉, 洞开不出. 取 a..aNext 段中点
                    // (含 0/2π 缝修正) 的最深挖深兜底, 让 11 点稀疏碰撞也真能开出洞口.
                    if (dDep <= 0.0 && inDig)
                    {
                        double spanM = (aNext >= a) ? (aNext - a) : (aNext + 2.0 * Math.PI - a);
                        double dMid = DigDepthAt(CaveCarver.NormRad(a + spanM * 0.5), H);
                        if (dMid > dDep) dDep = dMid;
                    }
                    if (st == CaveCarver.ColState.Full)
                    {
                        // v0.11.63 paint-eraser: dig 列沉到该列被擦区间的最深下界
                        // (圆形笔刷凹坑底). 0.2H 只兜底极小星球不挖穿核心.
                        sinkR = Math.Max(H - dDep, 0.2 * H);
                    }
                    else
                    {
                        // 静态洞沉到洞底; 上方若有擦除则取更深, 保证沟在这里也开
                        sinkR = CaveCarver.FloorRadius(H);
                        if (dDep > 0.0) sinkR = Math.Min(sinkR, Math.Max(H - dDep, 0.2 * H));
                    }
                    // N30 带沉到本角最深带底 (多层洞共底)
                    for (int bi = 0; bi < CaveSystem.Bands.Count; bi++)
                    {
                        var b = CaveSystem.Bands[bi];
                        if (a >= b.a0 - 1e-9 && a <= b.a1 + 1e-9)
                            sinkR = Math.Min(sinkR, Math.Max(H - b.bottomM, 0.2 * H));
                    }
                    // rebuild the point at the same angle, sunk radius, minus offset
                    double px = Math.Cos(a) * sinkR - ox;
                    double py = Math.Sin(a) * sinkR - oy;
                    pts.SetValue(new Vector3((float)px, (float)py, 0f), j + 1);
                }
                // SINK DENSITY 埋点 (5s 节流): 原生碰撞 chunk 的点密度 vs 带内命中数.
                // 视觉 densify 0.001° 下限, 若原生采样 >0.1° 则窄带(大星球小洞口)
                // 一个点都落不进带 -> 视觉开口/碰撞实心 -> 撞隐形墙. 此日志实锤密度.
                sSinkChunks++; sSinkPts += angles.Length; sSinkHits += nSink;
                if (Time.time - sLastSinkLog > 5f)
                {
                    sLastSinkLog = Time.time;
                    VCLog.Log($"[Sink] chunks={sSinkChunks} avgPts={sSinkPts / Math.Max(sSinkChunks, 1)} avgSunk={sSinkHits / Math.Max(sSinkChunks, 1)} lastPts={angles.Length} lastSunk={nSink}");
                }
            }
            catch (Exception e) { VCLog.Log("[CaveCollider] GetTerrainPointsPostfix err: " + e.Message); }
        }

        // Erase depth (m below surface) covering angle a at radius H, or 0 if
        // none (no cut). v0.11.63 paint-eraser: the erased band floor of the
        // circle dig at this column (deepest cut), NOT a fixed depth constant.
        // v0.11.53 FIX (橡皮擦碰撞失效): delegate to CaveCarver.DigCutAt --
        // public, O(log D) over the merged ranges, and it NORMALIZES the angle
        // internally. The old O(D) scan over raw sDigs with the UN-normalized
        // `a` from GetTerrainPoints (which can exceed 2pi / go negative near
        // the seam) missed every dig -> dug columns were never sunk in the
        // native collider -> the eraser cut the mesh but the invisible native
        // rock still blocked the rocket.
        static double DigDepthAt(double a, double H)
        {
            double dep = CaveCarver.DigCutAt(a, H);
            return (dep > 0.0) ? dep : 0.0;
        }

        // v0.11.39: enable useDelaunayMesh on EVERY native collider chunk so the
        // sunk (concave) cave outline is triangulated, not convex-hulled.
        // Without it, Unity 6 PolygonCollider2D hulls the concave mouth back to
        // the original surface and the cave stays blocked. We reach into the
        // chunk's private gameObject (reflection) -- its PolygonCollider2D was
        // just added in the ctor.
        static void ChunkCtorPostfix(object __instance)
        {
            try
            {
                if (__instance == null) return;
                var t = __instance.GetType();
                var f = t.GetField("gameObject",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f == null) return;
                var go = f.GetValue(__instance) as GameObject;
                if (go == null) return;
                var col = go.GetComponent<PolygonCollider2D>();
                if (col != null) col.useDelaunayMesh = true;
            }
            catch (Exception e) { VCLog.Log("[CaveCollider] ChunkCtorPostfix err: " + e.Message); }
        }

        // v0.11.39: ChunkHitsCave (v0.11.38 selective-suppression helper) was
        // removed -- native chunks are never suppressed anymore, they sink.


        // Called by CaveCarver.RecarceAll whenever the cave shape/panel changes.
        public static void RebuildColliderPaths(bool verbose)
        {
            sConfigVersion++;
            BuildIfNeeded();
        }

        // 跨星球切换: CaveCarver.ResetPlanetState 调用, 强制下一轮全量重建.
        // 重建必须立即主动触发 -- 若目标星球原生 collider chunk 已存在
        // (快速旅行/已有 chunk), AddChunks 不再触发, AddChunksPrefix 收不到
        // -> sPlanet 永久 null -> Build 永不跑 -> 新星球自建 ceiling 缺失
        // -> 原生 sink 沉掉隧道段后顶上无碰撞 -> 洞口拉长成隧道全长 (实测).
        public static void ResetPlanetState()
        {
            try
            {
                DestroyCollider();
                sBuilt = false;
                sActivePlanet = null;
                sPlanet = null;
                sHprof = null;
                sHprofPlanet = null;
                sCavNeedsCeil = null;
                sCavRegionId = null;
                sSeaLevel = -1.0;
                sSampleRadius = 1.0;
                sSamplePlanet = null;
                sSuppressed.Clear();
                sNarrowMode = false;
                // 立即从 WorldView 重捕当前星球并主动重建 (不等 AddChunks)
                try
                {
                    var p = WorldView.main.ViewLocation.planet;
                    if (p != null) sPlanet = p;
                }
                catch { }
                BuildIfNeeded();
            }
            catch (Exception e) { VCLog.Log("[CaveCollider] ResetPlanetState err: " + e.Message); }
        }

        // v0.11.34: lightweight -- refresh ONLY the physics material (friction
        // slider). No path rebuild, no 3600-point sampling: material tweaks must
        // not cost a full collider rebuild.
        public static void ApplyMaterialOnly()
        {
            try
            {
                if (sCol == null) return;
                var pm = sCol.sharedMaterial;
                if (pm == null) { pm = new PhysicsMaterial2D("VoxelCaveRock"); sCol.sharedMaterial = pm; }
                float want = CaveConfig.ColliderFriction;
                if (Math.Abs(pm.friction - want) > 0.001f || pm.bounciness != 0f)
                {
                    pm.friction = want;
                    pm.bounciness = 0f;
                    VCLog.Log($"[CaveCollider] material only: friction={want:F2} bounce=0");
                }
            }
            catch (Exception e) { VCLog.Log("[CaveCollider] physmat err: " + e.Message); }
        }

        static void BuildIfNeeded()
        {
            if (!CaveConfig.Enabled)
            {
                DestroyCollider();
                sBuilt = false; sBuiltEnabled = false;
                sActivePlanet = null;
                return;
            }
            // Rebuild when our GO was destroyed (terrain torn down on teleport /
            // scene reload) or the active planet CHANGED (teleport to another body).
            bool needReset = sColGO == null
                || (sPlanet != null && sActivePlanet != sPlanet);
            if (needReset)
            {
                if (sPlanet != null && sActivePlanet != sPlanet)
                    VCLog.Log("[CaveCollider] reset: planet changed to " + sPlanet.name);
                DestroyCollider();
                sBuilt = false;
                sActivePlanet = sPlanet;
                // v0.11.33: planet changed -> the height-field profile and sea
                // level are stale; force re-sample on the next Build().
                sHprof = null;
                sHprofPlanet = null;
                sCavNeedsCeil = null;
                sCavRegionId = null;
                sSeaLevel = -1.0;
            }
            if (sPlanet != null && (sGetH == null || sRadM == null)) InitPlanetApi();
            EnsureSampleRadius();
            if (sSampleRadius <= 1.0) TryCaptureSampleRadius();   // best-effort mesh extent
            // v0.12 分帧建造: 正在分帧时不打断 (否则每帧重复 Build() 重置 sBuildA=0
            // → 进度条永远卡 10% + 闪烁). 进度由 BuildTick 持续推进.
            if (sBuildActive) return;
            if (sBuilt && sBuiltConfig == sConfigVersion && sBuiltEnabled) return;
            Build();
        }

        // sSampleRadius fallback: read planet.Radius directly (SurfaceRadius uses
        // it anyway when sPlanet is resolved, but we also want the log to show a
        // sane R and the collider to work even if the height API reflection fails).
        // 按星球缓存: 旧 `sSampleRadius > 1.0` 早退在跨星球时会残留上一颗星球的
        // 半径 (地球 314970 切到 Deimos 后永远不更新 -> BUILT R 错乱).
        static Planet sSamplePlanet = null;
        static void EnsureSampleRadius()
        {
            if (sPlanet == null) return;
            if (sSamplePlanet == sPlanet && sSampleRadius > 1.0) return;
            try
            {
                if (sRadM == null) InitPlanetApi();
                object v = (sRadM is FieldInfo fi) ? fi.GetValue(sPlanet)
                            : (sRadM is PropertyInfo pi) ? pi.GetValue(sPlanet) : null;
                if (v != null)
                {
                    double r = Convert.ToDouble(v);
                    if (r > 1.0)
                    {
                        sSampleRadius = r;
                        sSamplePlanet = sPlanet;
                        VCLog.Log($"[CaveCollider] sample radius from planet.Radius: R={sSampleRadius:F1}");
                    }
                }
            }
            catch { }
        }

        // Best-effort: grab a chunk mesh under the CURRENT planet's DynamicTerrain
        // to sanity-check the surface radius. Filtered by sPlanet.name so we can
        // never pick up another body's terrain (all planets' DTs exist in the
        // scene; the map-view DT of the SAME planet would also match by name --
        // but both derive from the same mesh data, so the radius is identical).
        static void TryCaptureSampleRadius()
        {
            try
            {
                string pn = (sPlanet != null) ? sPlanet.name : "";
                // sPlanet 未解析时绝不盲扫: 多星球 DT 共存, 空名会匹配到第一个
                // (地球) chunk -> 捕获错误半径 (跨星球污染)
                if (pn.Length == 0) return;
                var dts = UnityEngine.Resources.FindObjectsOfTypeAll<DynamicTerrain>();
                foreach (var dt in dts)
                {
                    if (dt == null || dt.transform == null) continue;
                    if (pn.Length > 0 && dt.name.IndexOf(pn, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    foreach (var mf in dt.GetComponentsInChildren<MeshFilter>(true))
                    {
                        if (mf == null || mf.sharedMesh == null || mf.sharedMesh.vertexCount < 50) continue;
                        var verts = mf.sharedMesh.vertices;
                        if (verts == null || verts.Length < 2) continue;
                        double maxr = 0;
                        for (int i = 1; i < verts.Length; i++)
                        {
                            double dx = verts[i].x - verts[0].x, dy = verts[i].y - verts[0].y;
                            double r = Math.Sqrt(dx * dx + dy * dy);
                            if (r > maxr) maxr = r;
                        }
                        if (maxr > 1.0)
                        {
                            sSampleRadius = maxr;
                            sFrameParent = dt.transform;
                            VCLog.Log($"[CaveCollider] sample radius from {dt.name} chunk: R={sSampleRadius:F1}");
                            return;
                        }
                    }
                }
            }
            catch (Exception e) { VCLog.Log("[CaveCollider] TryCaptureSampleRadius err: " + e.Message); }
        }

        static void InitPlanetApi()
        {
            if (sPlanet == null) return;
            var t = sPlanet.GetType();
            sGetH = t.GetMethod("GetTerrainHeightAtAngle",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            sRadM = (MemberInfo)t.GetField("Radius", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (sRadM == null)
                sRadM = t.GetProperty("Radius", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        }

        // Sea level = planet.Radius (nominal radius), read once per planet and
        // cached -- the reflection read used to run on EVERY SurfaceRadius()
        // call (3601 reflection calls per collider build). Invalidate by setting
        // sSeaLevel=-1 on planet change.
        static double SeaLevel()
        {
            if (sSeaLevel > 0.0) return sSeaLevel;
            if (sPlanet != null && sRadM != null)
            {
                try
                {
                    object v = (sRadM is FieldInfo fi) ? fi.GetValue(sPlanet)
                                : (sRadM is PropertyInfo pi) ? pi.GetValue(sPlanet) : null;
                    if (v != null)
                    {
                        double r = Convert.ToDouble(v);
                        if (r > 1.0) { sSeaLevel = r; return r; }
                    }
                }
                catch { }
            }
            return (sSampleRadius > 1.0) ? sSampleRadius : 314970.0;
        }

        // Surface radius at a planet angle (radians). Uses the real terrain when
        // the API is available, else the captured sample radius.
        static double SurfaceRadius(double angRad)
        {
            double baseR = SeaLevel();
            if (sPlanet != null && sGetH != null)
            {
                try
                {
                    object h = sGetH.Invoke(sPlanet, new object[] { angRad, false });
                    if (h != null) return baseR + Convert.ToDouble(h);
                }
                catch { }
            }
            return baseR;
        }

        // The ONE layer SFS rockets will physically collide with. Native terrain
        // colliders live here (TerrainColliderManager.Chunk copies the holder's
        // layer, which is "Celestial Body"); Rocket.IsOnSurface / OnCollisionEnter2D
        // both gate on this exact layer. Default-layer (0) colliders are silently
        // ignored -- that was the v0.11.6/v0.11.7 "collider built but rocket
        // passes through" bug.
        static int ResolveColliderLayer()
        {
            try
            {
                int cb = LayerMask.NameToLayer("Celestial Body");
                if (cb >= 0) return cb;
            }
            catch { }
            try
            {
                if (TerrainColliderManager.main != null)
                    return TerrainColliderManager.main.gameObject.layer;
            }
            catch { }
            return 0;
        }

        // SFS physics uses a FLOATING ORIGIN anchored on the PLAYER: the physics
        // frame is "planet-local coords minus positionOffset", where
        // positionOffset is the player's offset from the planet center (e.g.
        // (0,-315000) = 315km below Earth's center). The player sits at (0,0)
        // and everything nearby stays within ~1e6 units -- the Box2D-safe range.
        // Planet center in physics coords = ToLocalPosition(planet-local (0,0))
        //                                = (0,0) - positionOffset = -positionOffset.
        // Using solar coords (GetSolarSystemPosition ~4.8e9) is WRONG -- that
        // throws the collider back into the 4-billion range where Box2D fails
        // (v0.11.11/0.11.12 bug). This also auto-follows planet rotation and
        // player motion, since everything is relative to the player.
        static bool sFirstSync = true;
        static void SyncPos()
        {
            if (sColGO == null || sRb == null || WorldView.main == null) return;
            try
            {
                var off = WorldView.main.positionOffset.Value; // SFS Double2 (double x,y)
                // Move the collider by TELEPORTING transform.position -- NOT
                // rb2d.MovePosition. A kinematic Rigidbody2D driven by MovePosition
                // is assigned an internal velocity = (target-current)/dt; when the
                // floating-origin offset jumps (teleport / scene recenter / view
                // re-anchor) that delta is enormous, so the body's velocity spikes
                // and Box2D injects that HUGE velocity into the Dynamic rocket on
                // contact -> "rocket spontaneously gains massive speed" (v0.11.25-26
                // bug). Teleporting via transform.position gives the body ZERO
                // velocity, exactly like the native terrain collider (decompiled
                // TerrainColliderManager.Chunk moves its bare static collider with
                // transform.position) -> no velocity injection, and the kinematic
                // body STILL reports OnCollision* on our RocketStopper script.
                Vector3 wp = new Vector3((float)-off.x, (float)-off.y, 0f);
                sColGO.transform.position = wp;
                sRb.linearVelocity = Vector2.zero; // belt-and-suspenders: never carry velocity
                if (sFirstSync)
                {
                    VCLog.Log($"[CaveCollider] SyncPos offset=({off.x:F0},{off.y:F0}) worldPos=({wp.x:F0},{wp.y:F0})");
                    sFirstSync = false;
                }
            }
            catch (Exception e) { VCLog.Log("[CaveCollider] SyncPos err: " + e.Message); }
        }

        static void Build()
        {
            if (sBuildActive) return;   // v0.12 幂等: 分帧建造中不重复初始化 (防 sBuildA 重置)
            if (sPlanet == null && sSampleRadius <= 1.0) return; // nothing usable yet
            // v0.11.39: build ALWAYS. Our body now only carries the tunnel
            // ceiling band (the native collider sinks the cave floor); with
            // nothing to ceiling (no tunnel/dig), paths will be empty and we
            // destroy the body below. Native covers the rest regardless.

            if (sColGO == null)
            {
                sColGO = new GameObject("VoxelCaveCollider");
                // v0.12.1 FIX (用户: "火箭一开火重复构建碰撞体"): 不再挂到
                // TerrainColliderManager.main 之下 —— SFS 在火箭发射/飞行中重建原生
                // 地形碰撞块时会销毁 TCM 的子级, 连带把 sColGO/sVisLR 一起销毁,
                // 于是每帧 sColGO==null -> needReset=true -> 整轮重建 (风暴), 且
                // DrawColliderPaths 只在 Build 完整结束时调用, 重建被打断就永远不画
                // 红线. 改挂到我们自己常驻、SFS 不碰的 sRoot 下; 位置仍由 SyncPos
                // 用 (-positionOffset) 直接设到世界原点附近, 与原地形碰撞体对齐.
                if (sRoot == null) sRoot = new GameObject("VoxelCaveRoot");
                sColGO.transform.SetParent(sRoot.transform, false);
                sCol = sColGO.AddComponent<PolygonCollider2D>();
                // v0.11.40: our ceiling paths are CONCAVE annuli (inner rTop
                // arc + outer H arc); useDelaunayMesh makes Unity 6 triangulate
                // them instead of convex-hulling the hole shut.
                sCol.useDelaunayMesh = true;
                // KINEMATIC Rigidbody2D -- REQUIRED so our RocketStopper script
                // actually receives OnCollisionEnter2D/Stay2D. A bare static
                // collider (v0.11.24) silently never fires those callbacks on its
                // own script (only the rocket's ColliderModule gets them), so the
                // rocket just passed straight through -- that was the v0.11.24
                // "doesn't work" regression. The native TerrainColliderManager.Chunk
                // is bare-static, but it doesn't NEED callbacks (native terrain
                // stopping is done by the rocket's own physics + ColliderModule).
                // WE need the callback to manually resolve the rocket, so we keep a
                // kinematic body. Moved via transform.position (TELEPORT, NOT
                // rb2d.MovePosition): a kinematic body moved by transform keeps a
                // ZERO internal velocity, so it never injects velocity into the
                // Dynamic rocket on contact (v0.11.25-26 used MovePosition and that
                // assigned a huge velocity when the floating-origin offset jumped
                // -> "rocket gained massive speed" bug). Mirrors the native terrain
                // collider, which is a bare static collider also moved by transform.
                // We keep a kinematic RB ONLY so our RocketStopper script receives
                // OnCollisionEnter2D/Stay2D (a static collider has no RB and wouldn't
                // fire our own callback, though the rocket's ColliderModule would).
                sRb = sColGO.AddComponent<Rigidbody2D>();
                sRb.simulated = true;
                sRb.bodyType = RigidbodyType2D.Kinematic;
                sColGO.AddComponent<RocketStopper>();
            }
            sColGO.layer = ResolveColliderLayer(); // MUST be "Celestial Body" or rockets ignore it
            // Rock-like physics material: zero bounciness + tunable friction.
            // SFS parts carry no own PhysicsMaterial2D (verified by decompile),
            // so ours is final.
            // v0.11.34: friction comes from CaveConfig.ColliderFriction (panel-
            // tunable). The old hard-coded 15 welded rockets to the surface --
            // firing a rocket pinned against rock just sat there ("firing =
            // frozen", STAY logs showed playerR frozen at 315021.3 for seconds).
            // The REAL stopper is RocketStopper's per-contact normal projection;
            // friction only needs to feel like rock, not like superglue.
            try
            {
                var pm = sCol.sharedMaterial;
                if (pm == null) { pm = new PhysicsMaterial2D("VoxelCaveRock"); sCol.sharedMaterial = pm; }
                float want = CaveConfig.ColliderFriction;
                if (Math.Abs(pm.friction - want) > 0.001f || pm.bounciness != 0f)
                {
                    pm.friction = want;
                    pm.bounciness = 0f;
                    VCLog.Log($"[CaveCollider] rock physics material set (friction={want:F2} bounce=0)");
                }
            }
            catch (Exception e) { VCLog.Log("[CaveCollider] physmat err: " + e.Message); }
            if (!sSubscribed && WorldView.main != null)
            {
                try
                {
                    WorldView.main.positionOffset.OnChange += new Action(SyncPos);
                    sSubscribed = true;
                }
                catch (Exception e) { VCLog.Log("[CaveCollider] subscribe err: " + e.Message); }
            }
            sFirstSync = true;
            SyncPos(); // place at planet center in physics coords
            sColGO.SetActive(true);

            Vector2 c = new Vector2(sCenter.x, sCenter.y);

            // ====================================================================
            // PRECISION UPGRADE (v0.11.26): follow the REAL terrain height field
            // at native-like density instead of a coarse 1.5-degree polygon.
            //
            // Decompiled TerrainColliderManager.Chunk proves the native collider
            // is built from planet.data.terrain.GetTerrainPoints(..., forCollider:
            // true) -- i.e. the ACTUAL surface points (radius + height bumps), not
            // a fixed low-res fan. Our old 240-seg (1.5 deg) coarse shell let the
            // contact normal drift up to ~0.75 deg from the true radial, so a
            // rocket skimming a facet edge slid instead of stopping crisply.
            //
            // Fix: pre-sample SurfaceRadius (= Radius + GetTerrainHeightAtAngle)
            // on a uniform 0.1-deg grid ONCE, then emit the outline from that
            // profile. The full hillside is emitted as CONVEX fan paths of at
            // most 10 deg each (v0.11.28 split -- Unity PolygonCollider2D hulls
            // non-convex or >256-vertex paths, which lifted the whole-planet
            // single fan ~100 m above the terrain in v0.11.26-27; see loop), so
            // it hugs the real bumpy surface and its facet normals track the
            // true radial within 0.05 deg. Carved columns (shaft / tunnel / dig)
            // are emitted as before, but now at the same 0.1-deg step so their
            // walls are equally crisp.
            // ====================================================================
            const int N_FINE = 3600;                    // 0.1 deg global sampling
            double fineStep = 2.0 * Math.PI / N_FINE;
            // v0.11.33 PERF: re-use the per-planet cached profile. Re-sampling
            // here was 3601 reflection calls (GetTerrainHeightAtAngle) per
            // collider rebuild -- every dig throttle / slider drag paid it.
            // 采样改用精确 SurfaceRadiusExact (与视觉 mesh / 原生 sink 同源,
            // 直接类型引用), 反射版仅兜底 -- 否则山形陡处 ceiling 与视觉
            // 洞顶差几十米 (插值 H 重建的 rT = H-depth 整个偏移).
            double[] Hprof;
            if (sHprofPlanet == sPlanet && sHprof != null)
            {
                Hprof = sHprof;
            }
            else
            {
                Hprof = new double[N_FINE + 1];
                for (int i = 0; i <= N_FINE; i++)
                {
                    double a = i * fineStep;
                    Hprof[i] = CaveCarver.SurfaceRadiusExact(a);
                    if (Hprof[i] <= 0.0) Hprof[i] = SurfaceRadius(a);   // 反射兜底
                    // 海洋角从海平面起 (与视觉洞穴同基准)
                    double osl = CaveCarver.OceanSeaLevelIfOcean(a);
                    if (osl > 0) Hprof[i] = osl;
                }
                sHprof = Hprof;
                sHprofPlanet = sPlanet;
            }

            ComputeCavityScanDraw();   // v0.12.x 唯一扫描路径 (旧 ComputeCavityScan 已删除)

            var paths = new List<Vector2[]>();

            // v0.11.39: only the ceiling band is ours; the native collider
            // (sunk by the GetTerrainPoints postfix) covers floor and walls.

            // v0.11.40: ceiling as SMOOTH ANNULUS paths instead of per-column
            // quads. A tunnel ceiling is a ring: inner arc at rTop (ceiling
            // bottom), outer arc at H (the real surface). Merging the columns
            // into ONE concave ring path and letting useDelaunayMesh triangulate
            // it yields a seamless ceiling -- the old per-column quads left a
            // visible facet at every 0.1-deg seam ("自建精度不行"). Each ring
            // is capped at MAX_RING_DEG so the path stays < 256 vertices.
            // v0.12 分帧建造: paths/ring/disc 状态字段化 (类字段), 主循环移到
            // BuildTick() 每帧推进一段角度 (36°/帧 ~ 10 帧完成), 防全量 3600 列
            // 单帧卡死 (用户 "防游戏无响应"). 一次性准备/常量已在上面完成.
            sBuildPaths = new List<Vector2[]>();
            sBuildRingAng = new List<double>(); sBuildRingLo = new List<double>(); sBuildRingHi = new List<double>();
            sBuildDiscAng = new List<double>(); sBuildDiscHi = new List<double>();
            sBuildCenter = new Vector2(sCenter.x, sCenter.y);
            sBuildCaveSpanRad = (CaveConfig.CaveOpeningM * 0.5 + CaveConfig.CaveTunnelLenM) / Math.Max(CaveCarver.sRadiusHint, 1.0);
            sBuildERad = CaveConfig.EntranceDeg * Math.PI / 180.0;
            sBuildSegA0 = -1.0;
            sBuildA = 0.0;
            sBuildNNear = 0; sBuildNCeil = 0;
            sBuildActive = true;
            BuildProgress = 0f;
        }   // ← Build() 收口: 主循环改由 BuildTick() 分帧执行

        // v0.12: 每帧推进一段角度 (36°/帧 → ~10 帧完成全量); 由 CaveCarver 钩子调用.
        // v0.12 并行: 单列扫描步长 (纯函数, 主线程收集列时用)
        static double ComputeScanStep(double a)
        {
            double step = fineStep;
            double dist = Math.Abs(a - sBuildERad);
            dist = Math.Min(dist, 2.0 * Math.PI - dist);
            bool near = dist < sBuildCaveSpanRad + fineStep;
            if (!near) { if (CaveCarver.DigNearAngle(a, fineStep)) near = true; }
            if (!near && CaveSystem.InBand(a)) near = true;
            if (!near && InSuppressedRange(a)) near = true;
            if (near)
            {
                sBuildNNear++;
                step = Math.Min(fineStep, sBuildCaveSpanRad / 20.0);
                // v0.11.79 FIX (用户 "视觉与红线错位/采样精度问题"): dig 附近加密
                // 步长与视觉 CarveMesh 的 DENSIFY_MIN_RAD (0.0002°) 对齐. 旧值
                // sBuildCaveSpanRad/20 ≈ 0.00141° 比视觉粗 7 倍 -> 碰撞洞壁只有
                // ~30 列锯齿折线, 视觉 215 列圆滑 -> 红线(碰撞)与视觉洞壁错位,
                // 车被比视觉浅的碰撞面托住.
                if (CaveCarver.DigNearAngle(a, fineStep))
                {
                    const double DIG_DENSIFY_RAD = 0.0002 * Math.PI / 180.0;   // == CarveMesh.DENSIFY_MIN_RAD
                    step = Math.Min(step, DIG_DENSIFY_RAD);
                }
            }
            if (a + step > 2.0 * Math.PI) step = 2.0 * Math.PI - a;
            return step;
        }

        // v0.12 并行: 单列计算结果 (纯数据)
        struct ColResult
        {
            public double a, aMid, H;
            public CaveCarver.ColState st;
            public bool needsCeiling;
            public int idx;                      // 映射到的 fineStep 列 bin
            public int segTag;                   // 分段键 (空腔连通分量 id)
            public List<(double, double)> ivs;   // SolidIntervals (needsCeiling 时非 null)
        }

        public static void BuildTick()
        {
            if (!sBuildActive) return;
            double target = Math.Min(sBuildA + BUILD_FRAME_ANGLE, 2.0 * Math.PI - 1e-9);
            double sweepA0 = sBuildA;   // v0.12.2 本帧扫描扇区起点 (扫描框用)

            // v0.11.86: 进入并行前先强制重建 sDigRanges 快照 (主线程). 配合 COW
            // (RebuildDigRanges 替换引用) -> 并行 worker 读到的旧引用永不被修改,
            // 即便途中再次 dirty 也只多重建一次, 不会 "Collection was modified".
            CaveCarver.RebuildDigRangesPublic();

            // 1. 主线程收集本帧列 (步长动态加密, 纯函数)
            // v0.12.x FIX: 加密列上限. dig 在核心附近时角域宽 (asin(r/cc) 大, 如 1m 洞在
            // 75m 处 0.76°), 0.0002° 加密会爆到单块 7000-9750 列 -> 单路径 1.4-2 万点、
            // 每次重建都重发. 超限回退 0.1° 细步长 (宽 dig 本就该用细步长解析).
            const int MAX_DENSIFIED_COLS = 2048;
            int densCols = 0;
            var cols = new List<ColResult>();
            for (double a = sBuildA; a < target; )
            {
                double step = ComputeScanStep(a);
                if (step < fineStep * 0.5)
                {
                    densCols++;
                    if (densCols > MAX_DENSIFIED_COLS) step = fineStep;   // 超限回退细步长
                }
                double aMid = a + step * 0.5;
                int idx = (int)Math.Round(aMid / fineStep);
                idx = Math.Max(0, Math.Min(idx, N_FINE - 1));
                double H = (sHprof[idx] + sHprof[idx + 1]) * 0.5;
                cols.Add(new ColResult { a = a, aMid = aMid, H = H, st = CaveCarver.ColState.Full });
                a += step;
            }
            sBuildA = target;
            DrawScanFrame(sweepA0, target);   // v0.12.2 每帧更新扫描框(当前扫描扇区)

            // 2. 并行计算每列 (ColumnState + dig/band 判定 + SolidIntervals) —— 纯函数.
            //    护栏: dig 编辑中 (sDigRangesDirty) 回退主线程, 避免 worker 读 sDigRanges 时
            //    主线程 RebuildDigRanges 写冲突. 并行粒度 = 列 (互不依赖).
            //    异常兜底: Unity 环境下 Parallel.For 若因线程环境抛异常, 回退主线程重算.
            var sw = System.Diagnostics.Stopwatch.StartNew();
            if (!CaveCarver.IsDigDirty() && cols.Count >= 16)
            {
                try
                {
                    System.Threading.Tasks.Parallel.For(0, cols.Count, i =>
                    {
                        var c = cols[i];
                        EvalColumn(ref c);
                        cols[i] = c;
                    });
                }
                catch (System.Exception e)
                {
                    VCLog.Log("[BuildTick] parallel failed, fallback main-thread: " + e.Message);
                    for (int i = 0; i < cols.Count; i++)
                    {
                        var c = cols[i];
                        EvalColumn(ref c);
                        cols[i] = c;
                    }
                }
            }
            else
            {
                for (int i = 0; i < cols.Count; i++)
                {
                    var c = cols[i];
                    EvalColumn(ref c);
                    cols[i] = c;
                }
            }
            sw.Stop();
            long tParallel = sw.ElapsedMilliseconds;
            sw.Restart();

            // 3. 主线程顺序组装 (segA0 段累积 + 段内用主循环列组装, 列比原段内
            //    加密更密 → 结果不劣化; flush 分段保持 maxRingRad 顶点安全)
            // v0.12: 分段键由预计算扫描(ComputeCavityScanDraw)的空腔连通性决定
            // (sCavRegionId). 同空腔(洪水填充连通分量)的相邻角列并入同一碰撞体,
            // 断开处强制分段; 力建列(抑制/dig)按自身连续段分段, 不与空腔混并.
            var segCols = new List<ColResult>();
            for (int i = 0; i < cols.Count; i++)
            {
                var c = cols[i];
                if (c.needsCeiling)
                {
                    int s = c.segTag;
                    if (sBuildSegA0 >= 0.0 && s != sBuildSegSrc)
                    {
                        FlushCeilingSegmentIV(segCols);
                        segCols.Clear();
                        sBuildSegA0 = -1.0;
                    }
                    if (sBuildSegA0 < 0.0) { sBuildSegSrc = s; sBuildSegA0 = c.a; }
                    sBuildNCeil++;
                    segCols.Add(c);
                }
                else if (sBuildSegA0 >= 0.0)
                {
                    FlushCeilingSegmentIV(segCols);
                    segCols.Clear();
                    sBuildSegA0 = -1.0;
                }
            }
            if (sBuildSegA0 >= 0.0) { FlushCeilingSegmentIV(segCols); segCols.Clear(); sBuildSegA0 = -1.0; }

            sw.Stop();
            // v0.12 DIAG: 1s 节流阶段耗时 (collect/parallel/assemble), 定位"视觉转碰撞卡 5 秒"
            if (Time.time - sBuildDiagT > 1f)
            {
                sBuildDiagT = Time.time;
                VCLog.Log($"[BuildTick] cols={cols.Count} collect+parallel={tParallel}ms assemble={sw.ElapsedMilliseconds}ms");
            }

            BuildProgress = (float)(Math.Min(sBuildA, 2.0 * Math.PI) / (2.0 * Math.PI));
            if (sBuildA >= 2.0 * Math.PI - 1e-9) FinishBuild();
        }
        static float sBuildDiagT = -10f;   // v0.12 DIAG





        // Per-stroke adaptive-box donut scan. For each dig stroke (笔画) we build a box
        // whose angular width is the stroke's x-advance (its angular footprint) and whose
        // radial height runs from the core (0) to the surface (H). Inside that box we read
        // the true solid intervals; a column is a RING (donut) when its solid splits into
        // >=2 interior rock walls AND the lowest wall floats above the core AND the top wall
        // stays below the surface -- i.e. the dug annulus is enclosed between an inner
        // pillar and an outer wall. The emitter emits one self-owned collider per interior
        // wall, so a buried ring yields exactly 2 (inner wall + outer wall). A normal
        // eraser pit keeps its floor on the core (lowest wall touches 0) => 1 ceiling.
        static void DetectDigStrokeDonuts(List<(double, double)>[] solid, bool[] force)
        {
            if (CaveCarver.sDigs == null || CaveCarver.sDigs.Count == 0) return;
            for (int k = 0; k < CaveCarver.sDigs.Count; k++)
            {
                var d = CaveCarver.sDigs[k];
                double cc = Math.Sqrt(d.cx * d.cx + d.cy * d.cy);
                if (cc < 1e-3) continue;
                double th = Math.Atan2(d.cy, d.cx); if (th < 0) th += Math.PI * 2.0;
                double maxR = d.ring ? (d.r + d.tw) : d.r;
                double fineStep = 2.0 * Math.PI / N_FINE;
                // adaptive box: width = this stroke's angular x-advance (+1 fine col margin)
                double half = Math.Asin(Math.Min(0.999, maxR / cc)) + 0.5 * fineStep;
                int i0 = (int)Math.Floor((th - half) / fineStep);
                int i1 = (int)Math.Ceiling((th + half) / fineStep);
                for (int i = i0; i <= i1; i++)
                {
                    int idx = ((i % N_FINE) + N_FINE) % N_FINE;
                    if (idx < 0 || idx >= N_FINE || !force[idx]) continue;
                    var ivs = solid[idx];
                    if (ivs == null || ivs.Count < 2) continue;
                    double lo = ivs[0].Item1;
                    double hi = ivs[ivs.Count - 1].Item2;
                    double H = (sHprof[idx] + sHprof[idx + 1]) * 0.5;
                    // ring: lowest wall floats above the core, top wall stays below surface
                    if (lo > 1e-4 && hi < H - 1e-4) sCavIsDonut[idx] = true;
                }
            }
        }

        // ===================================================================
        // v0.12.x DRAW-SCAN —— draw.html 一字移植 + 扫描框自动扩大
        // 概念映射(用户指定):
        //   盒子最高处 = 地表(surface)   -> 外框顶墙(开天空, 原生接管)
        //   盒子最低处 = 星球核心(core)  -> ground(底墙)
        //   笔画痕迹   = 挖的洞(ink=air; 与 draw 相反: draw 里 ink=实心墙)
        //   橙色高度场 = 原生地形位置(整柱岩石=solid, 即 draw 的 orange)
        //   红色口袋   = 自建碰撞体
        // 故: 实心网格=原生岩石(core..surface 全实=橙); 空气=挖洞+原先存在的洞;
        // 洪水填充空气, 不碰 顶墙(地表)/左墙/右墙(框边)/底(core 接触按 HasSuspendedAir 的 0 界)
        // 的连通分量=红=自建. donut(多墙)沿用 DetectDigStrokeDonuts.
        // 新增: 扫描框内若发现"其他原先存在的洞"(非本 dig/抑制列的悬空空气), 自动向外扩大框,
        // 直到框内(含边界)不再有这类洞 —— 原先存在的洞被整体推出框外(外部), 不与本 dig 重复建体.
        static int WrapIdx(int i) { return ((i % N_FINE) + N_FINE) % N_FINE; }

        static void ComputeDrawScanBox(out int i0, out int i1)
        {
            int N = N_FINE;
            double fineStep = 2.0 * Math.PI / N;
            if (CaveCarver.sDigs == null || CaveCarver.sDigs.Count == 0) { i0 = 0; i1 = N - 1; return; }
            double minA = double.MaxValue, maxA = double.MinValue;
            foreach (var d in CaveCarver.sDigs)
            {
                double th = Math.Atan2(d.cy, d.cx); if (th < 0) th += 2.0 * Math.PI;
                if (th < minA) minA = th;
                if (th > maxA) maxA = th;
            }
            int margin = (int)Math.Ceiling((5.0 * Math.PI / 180.0) / fineStep); // 5° 余量
            i0 = (int)Math.Floor(minA / fineStep) - margin;
            i1 = (int)Math.Ceiling(maxA / fineStep) + margin;
        }

        static void ComputeCavityScanDraw()
        {
            int N = N_FINE;
            if (sHprof == null || sHprof.Length <= N) return;
            if (sCavNeedsCeil == null || sCavNeedsCeil.Length != N) sCavNeedsCeil = new bool[N];
            if (sCavRegionId == null || sCavRegionId.Length != N) sCavRegionId = new int[N];
            if (sCavIsDonut  == null || sCavIsDonut.Length  != N) sCavIsDonut  = new bool[N];
            System.Array.Clear(sCavNeedsCeil, 0, N);
            System.Array.Clear(sCavRegionId, 0, N);
            System.Array.Clear(sCavIsDonut, 0, N);
            double fineStep = 2.0 * Math.PI / N;

            // 1) 初始扫描框: 覆盖所有 dig 中心角向范围 + 5° 余量; 无 dig 则整圈(退化为全局, 同旧行为)
            int i0, i1; ComputeDrawScanBox(out i0, out i1);

            // 2) 自动扩大(严格): 框内(含边界)若发现"其他原先存在的洞"则向外扩一列, 直到框内(含边界)不再有
            // P2 FIX (v0.12.6): 改增量扫描. 旧版每轮重扫整个(递增的)框, 一旦框内存在
            // 任何"原先存在的洞"(如 N30 地质封闭带, 不在 dig/抑制排除内), 会一路扩到整圈
            // -> 最多 ~1800 轮 x 平均 ~1800 列 SolidIntervals = 千万级调用/次重建 (秒级卡死).
            // 语义不变: found 一旦为真就持续外扩到整圈(与旧版一致), 只是每轮只查新增的
            // 2 个边界列, 总开销 O(N) (~3600 次, 与一次全圈扫描同级).
            int MAX_EXPAND = N;
            int expandSteps = 0;
            bool HasPreexistingAir(int i)
            {
                int idx = WrapIdx(i);
                double a = idx * fineStep;
                if (CaveCarver.DigNearAngle(a, fineStep) || InSuppressedRange(a)) return false; // 本 dig/抑制列不算"原先存在"
                double Hx = (sHprof[idx] + sHprof[idx + 1]) * 0.5;
                var airX = Complement(CaveCarver.SolidIntervals(a, Hx), Hx);
                return HasSuspendedAir(airX, Hx);
            }
            bool found = false;
            for (int i = i0; i <= i1; i++)   // 含边界: 严格判定(否则边界列会泄漏被本 dig 误建)
            {
                if (HasPreexistingAir(i)) { found = true; break; }
            }
            while (found && expandSteps < MAX_EXPAND)
            {
                i0 -= 1; i1 += 1; expandSteps++;
                if (i1 - i0 >= N) { i0 = 0; i1 = N - 1; break; } // 扩满整圈则停
                found = HasPreexistingAir(i0) || HasPreexistingAir(i1);   // 增量: 只查新增边界列
            }

            // 框内标记(用于连通性截断: 跨出框的列视为外部, 不连通)
            bool[] inBox = new bool[N];
            for (int i = i0; i <= i1; i++) inBox[WrapIdx(i)] = true;

            // 3) 框内逐列判定 needs (force || 悬空空气); 框外=外部, 不建
            bool[] needs = new bool[N], force = new bool[N];
            var airAll = new List<(double, double)>[N];
            var solidAll = new List<(double, double)>[N];
            for (int i = i0; i <= i1; i++)
            {
                int idx = WrapIdx(i);
                double a = idx * fineStep;
                double H = (sHprof[idx] + sHprof[idx + 1]) * 0.5;
                var ivs = CaveCarver.SolidIntervals(a, H);
                airAll[idx] = Complement(ivs, H);
                solidAll[idx] = ivs;
                force[idx] = InSuppressedRange(a) || CaveCarver.DigNearAngle(a, fineStep);
                needs[idx] = force[idx] || HasSuspendedAir(airAll[idx], H);
                sCavNeedsCeil[idx] = needs[idx];
            }

            // 4) donut 检测(保留原逻辑)
            DetectDigStrokeDonuts(solidAll, force);

            // 5) 连通性合并: 空腔(非 force)按空气重叠连通; 力建列按自身连续段; 均在框内, 框边截断
            bool[] seen = new bool[N];
            int id = 1;
            for (int i = i0; i <= i1; i++)
            {
                int idx = WrapIdx(i);
                if (seen[idx] || !needs[idx] || force[idx]) continue;
                var q = new Queue<int>(); q.Enqueue(idx); seen[idx] = true; sCavRegionId[idx] = id;
                while (q.Count > 0)
                {
                    int u = q.Dequeue();
                    foreach (int v in new int[] { WrapIdx(u - 1), WrapIdx(u + 1) })
                        if (inBox[v] && !seen[v] && needs[v] && !force[v] && Overlap(airAll[u], airAll[v]))
                        { seen[v] = true; sCavRegionId[v] = id; q.Enqueue(v); }
                }
                id++;
            }
            bool[] fseen = new bool[N];
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = i0; i <= i1; i++)
                {
                    int idx = WrapIdx(i);
                    if (fseen[idx] || !force[idx]) continue;
                    bool isDig = CaveCarver.DigNearAngle(idx * fineStep, fineStep);
                    if (pass == 0 && !isDig) continue;   // pass0: dig 连续段
                    if (pass == 1 && isDig) continue;    // pass1: 抑制连续段
                    var q = new Queue<int>(); q.Enqueue(idx); fseen[idx] = true; sCavRegionId[idx] = id;
                    while (q.Count > 0)
                    {
                        int u = q.Dequeue();
                        foreach (int v in new int[] { WrapIdx(u - 1), WrapIdx(u + 1) })
                            if (inBox[v] && !fseen[v] && force[v] && (CaveCarver.DigNearAngle(v * fineStep, fineStep) == isDig))
                            { fseen[v] = true; sCavRegionId[v] = id; q.Enqueue(v); }
                    }
                    id++;
                }
            }
            int nNeed = 0, nForce = 0;
            for (int i = 0; i < N; i++) { if (needs[i]) nNeed++; if (force[i]) nForce++; }
            int colliderGroups = 0;
            for (int r = 1; r < id; r++)
            {
                int walls = 1;
                for (int i = 0; i < N; i++)
                {
                    if (sCavRegionId[i] != r) continue;
                    if (sCavIsDonut[i] && solidAll[i] != null) walls = Math.Max(walls, solidAll[i].Count);
                }
                colliderGroups += walls;
            }
            VCLog.Log($"[CaveCollider] DRAW-SCAN box=[{i0},{i1}] expand={expandSteps} needs={nNeed} force={nForce} regions={id - 1} colliderGroups={colliderGroups}");
            VCLog.Flush();
        }

        // 该列是否"有顶盖": 存在实心区间顶到 H (上界==H) 且下方留岩(lo>0, 即非整柱实心).
        // 等价于 AddBlockIV 会发出的洞顶 ring —— 有顶盖才需自建碰撞.
        static bool HasCap(List<(double, double)> ivs, double H)
        {
            if (ivs == null) return false;
            foreach (var iv in ivs)
                if (iv.Item2 >= H - 1.0 && iv.Item1 > 1e-4 && iv.Item2 - iv.Item1 > 1e-4) return true;
            return false;
        }

        // v0.12.x POCKET-SCANNER 移植(对应 LetterRender.AirPocket.PocketScanner.IsSuspended):
        // 该列是否存在"悬空口袋"空气(红) —— 即某个空气区间既不贴地表(H)也不贴核心(0).
        // 这种空气被岩石从两侧包住, 必须自建碰撞体; 贴地表(坑口/外区)或贴核心(地面)的
        // 空气交给原生地形(橙). 这正是用户定的映射: 红=自建, 橙=原生.
        // 旧 HasCap(顶区间到地表)只是代理, 会把埋在地下的封闭空腔漏掉.
        static bool HasSuspendedAir(List<(double, double)> air, double H)
        {
            if (air == null) return false;
            const double eps = 1.0; // 1m: 距地表/核心 <1m 视为开口(原生接管)
            foreach (var iv in air)
                if (iv.Item1 > eps && iv.Item2 < H - eps) return true;
            return false;
        }

        // SolidIntervals 的补集 = 该列空气区间 (全在 [0,H] 内).
        static List<(double, double)> Complement(List<(double, double)> ivs, double H)
        {
            var a = new List<(double, double)>();
            double cur = 0.0;
            foreach (var s in ivs)
            {
                if (s.Item1 - cur > 1e-9) a.Add((cur, s.Item1));
                cur = Math.Max(cur, s.Item2);
            }
            if (H - cur > 1e-9) a.Add((cur, H));
            return a;
        }

        static bool Overlap(List<(double, double)> A, List<(double, double)> B)
        {
            if (A == null || B == null) return false;
            foreach (var x in A) foreach (var y in B)
                if (Math.Min(x.Item2, y.Item2) - Math.Max(x.Item1, y.Item1) > 1e-9) return true;
            return false;
        }

        // 单列评估 (needsCeiling 判定 + 分段键). 直接读预计算的环带空腔分类
        // (ComputeCavityScanDraw 写入 sCavNeedsCeil / sCavRegionId); 旧 UseCavityScan
        // 回退分支已随 ComputeCavityScan 一并删除.
        static void EvalColumn(ref ColResult c)
        {
            c.st = CaveCarver.ColumnState(c.aMid, c.H);
            int idx = (int)Math.Round(c.aMid / fineStep);
            idx = Math.Max(0, Math.Min(idx, N_FINE - 1));
            c.idx = idx;
            if (sCavNeedsCeil != null && sCavRegionId != null)
            {
                c.needsCeiling = sCavNeedsCeil[idx];
                c.segTag = sCavRegionId[idx];
            }
            else
            {
                // 兜底: 扫描结果尚未就绪 (不应在正常建造路径触发)
                // 与主路径对齐: dig 用 DigNearAngle(fineStep 余量) 而非 InAnyDig(无余量)
                c.needsCeiling = InSuppressedRange(c.aMid) || c.st == CaveCarver.ColState.Tunnel
                                 || CaveCarver.DigNearAngle(c.aMid, fineStep) || CaveSystem.InBand(c.aMid);
                c.segTag = 0;
            }
            if (c.needsCeiling) c.ivs = CaveCarver.SolidIntervals(c.aMid, c.H, c.st);
        }

        // v0.12: 段内列组装 (主循环列已含 ivs, 无需再加密重算). 段宽超 maxRingRad
        // 分块 flush, 顶点数安全. 与原 FlushCeilingSegmentInner 语义一致:
        //   anyProfile(抑制/dig) → 整段完整剖面; 否则 ceiling ring.
        static void FlushCeilingSegmentIV(List<ColResult> segCols)
        {
            if (segCols == null || segCols.Count == 0) return;
            // Donut/annulus segment: every column carries >=2 interior rock walls
            // (none reaching the surface). Emit as ONE grouped block so the per-wall
            // colliders are produced without being chopped by maxRingRad -- a donut
            // is always exactly 2 colliders (inner wall + outer wall), any size.
            // Donut bypass removed: always apply maxRingRad angular splitting.
            // The old bypass created 2000-column mega-blocks → massive polygon
            // interpolation errors → invisible walls + path count explosion.
            double segStart = segCols[0].a, segEnd = segCols[segCols.Count - 1].a;
            if (segEnd - segStart > maxRingRad)
            {
                var block = new List<ColResult>();
                double blockStart = segStart;
                foreach (var c in segCols)
                {
                    block.Add(c);
                    if (c.a - blockStart >= maxRingRad) { AddBlockIV(block); block.Clear(); blockStart = c.a; }
                }
                if (block.Count > 0) AddBlockIV(block);
            }
            else AddBlockIV(segCols);
        }

        static void AddBlockIV(List<ColResult> block)
        {
            if (block == null || block.Count == 0) return;
            // letterBodies 注入模式: 权威口袋环已由驱动算好, 直接发射, 不跑极坐标并查集
            if (sUseInjected)
            {
                if (sInjectedPaths != null)
                {
                    foreach (var p in sInjectedPaths) if (p != null && p.Length >= 4) sBuildPaths.Add(p);
                    sInjectedPaths = null;
                }
                return;
            }
            // v0.15 回归修复: 原生高度场(橙色)被祭天. sDigs.Count>0 时 sNarrowMode 强制
            // true -> 与洞弧相交的原生 chunk 被丢弃(AddChunksPrefix L234), 而 v0.15 的
            // AddBlockIV 只发红顶环、丢了 AddProfileColumn 的完整剖面 -> 橙(地板/洞壁)
            // 整层缺失. 修复: 受抑制/dig 列在此补发完整剖面(橙+红), 其余列走下方
            // 极坐标/并查集红顶路径 (原生仍覆盖橙, 只补红顶).
            var sNormal = new List<ColResult>();
            bool sHasDisc = false, sHasRing = false;
            foreach (var c in block)
            {
                if (InSuppressedRange(c.aMid) || CaveCarver.InAnyDig(c.aMid))
                    AddProfileColumnFull(c.aMid - fineStep * 0.5, c.aMid + fineStep * 0.5, c.H, c.st, ref sHasDisc, ref sHasRing);
                else
                    sNormal.Add(c);
            }
            if (sHasDisc) FlushDisc();
            if (sHasRing) FlushRing();
            block = sNormal;
            if (block.Count == 0) return;
            // v0.15: 极坐标"灯泡"模型驱动 (底层 PocketScannerPolar 不变). 输入反转:
            // 岩石→模型空气(开放), 洞穴→模型墙(笔画). 输出: 红=自建碰撞体环;
            // 橙/黑→原生/空气, 不额外建. 设 VOXELCAVE_POLAR=0 回退到并查集.
            if (sUsePolarModel)
            {
                var rings = PolarScanRings(block);
                foreach (var r in rings) if (r != null && r.Length >= 6) sBuildPaths.Add(r);
                VCLog.Log($"[AddBlockIV] POLAR block a0={block[0].aMid:F4} nCols={block.Count} rings={rings.Count}");
                return;
            }
            // v0.12.2: 去掉 !anyProfile 分支, AddBlockIV 不再分叉 — 纯洞顶段与 dig/抑制段
            // 统一走墙槽分组 (maxWalls=1 时 s=0 取的即最外区间, 与旧 legacy 分支等价;
            // 多墙段自然出多条). 旧 legacy non-profile 单区间分支注释保留以备回滚:
            // bool anyProfile = false;
            // for (int i = 0; i < block.Count; i++)
            //     if (InSuppressedRange(block[i].aMid) || CaveCarver.InAnyDig(block[i].aMid)) { anyProfile = true; break; }
            // if (!anyProfile)
            // {
            //     for (int i = 0; i < block.Count; i++)
            //     {
            //         var c = block[i];
            //         if (c.ivs == null) continue;
            //         foreach (var iv in c.ivs)
            //         {
            //             if (iv.Item2 < c.H - 1.0) continue;
            //             double rLo = iv.Item1, rHi = iv.Item2;
            //             if (rHi - rLo < 1e-4) continue;
            //             double rLo2 = Math.Max(rLo - 0.5, 0.0);
            //             double rHi2 = Math.Min(rHi + 0.5, c.H);
            //             sBuildRingAng.Add(c.aMid); sBuildRingLo.Add(rLo2); sBuildRingHi.Add(rHi2);
            //             break;
            //         }
            //     }
            //     FlushRing();
            //     return;
            // }

            // 统一墙槽分组 (dig / suppressed / 纯洞顶 都走这里):
            // 任何列只要带 >=2 个实心区间, 就说明有内部岩墙 (环形 O: 内墙+外墙 -> 2
            // 个碰撞体; 字母 E: 3 墙 -> 3). 每个墙槽发 1 条路径, 这样每个封闭空腔都被
            // 封住. 关键: 不再用 sCavIsDonut 判定 — 当扫描漏标 donut 时,
            // 多墙列仍须把全部墙建出来, 否则只取最外半径 -> 内侧墙丢失,
            // 退化为 1 个碰撞体 (用户实测: "只能接受一个 y, 有 2 个 y 取绝对值最大的").
            // v0.13.3 层匹配发射: slot 编号在列 interval 数不同时跨层错配 (rHi 从 H 跳变
            // 到中间层, 弦方向角误差数百米). 改为按 (lo,hi) 径向连续性逐列贪心分组.
            // v0.13.2 碎片: Jitter 弯曲笔画使 dig 球体在列面分离, 产生薄实心 interval
            // (16-700m, 球体间隙; 真实洞穴壁 ≥1009m). 真值表(letterBodies 亚笔刷微腔过滤)
            // 视碎片为伪影. 跳过薄于 THIN_SOLID_MIN 的实心层, 使 I 竖井归为 1 层 (1 ring).
            // 中间碎片层过滤: Jitter 球体间隙 (薄实心 16-1500m) 在竖井内部 (洞穴上下界之间),
            // 真值表 letterBodies 视其连通为 1 腔. 顶层(含 H)和宽中间层(真实洞穴壁/环中心柱
            // ≥16946m)必须保留; 仅跳过非顶层且宽度 < MID_SOLID_MIN 的碎片层.
            // v0.14.1 2D 网格连通发射 (letterBodies 语义移植到极坐标):
            //   每列空气间隔(洞穴)为节点, 跨列 Ovl(径向重叠) -> 并查集连通分量.
            //   每连通分量 = 1 个悬空空气腔 -> 发射 1 条 ring = 该腔的顶壁
            //   (每列空气间隔上方的实心层). 下半(深部)实心 [0,caveBottom] 由原生
            //   高度场覆盖 (GetTerrainPointsPostfix InAnyDig→sink), 顶壁 rLo<=1e-4 跳过.
            //   Jitter 碎片(中间实心 <MID_SOLID_MIN)先剔除, 竖井边缘分裂空气经
            //   中心列大间隔 Ovl 连通 -> I=1; O 环隧道上下半被环中心柱隔开 -> 2.
            const double MID_SOLID_MIN = 3000.0;
            var airs = new List<(int col, double a, double lo, double hi, double topLo, double topHi, double H)>();
            for (int i = 0; i < block.Count; i++)
            {
                var c = block[i];
                if (c.ivs == null) continue;
                var ivsM = c.ivs.Where(iv => iv.Item2 >= c.H - 1e-4 || iv.Item2 - iv.Item1 >= MID_SOLID_MIN).ToList();
                if (ivsM.Count == 1 && ivsM[0].Item1 <= 1e-4 && ivsM[0].Item2 >= c.H - 1e-4) continue;
                double cur = 0;
                for (int k = 0; k < ivsM.Count; k++)
                {
                    double ivLo = ivsM[k].Item1, ivHi = ivsM[k].Item2;
                    if (ivLo - cur > 0.5)   // 空气间隔 [cur, ivLo], 顶壁 = 上方实心 [ivLo, ivHi]
                        airs.Add((i, c.aMid, cur, ivLo, ivLo, ivHi, c.H));
                    cur = Math.Max(cur, ivHi);
                }
            }
            int groups = 0;
            if (airs.Count >= 2)
            {
                int nAir = airs.Count;
                var par = new int[nAir];
                for (int i = 0; i < nAir; i++) par[i] = i;
                System.Func<int, int> find = null;
                find = x => { while (par[x] != x) { par[x] = par[par[x]]; x = par[x]; } return x; };
                System.Action<int, int> unionF = (a, b) => { int ra = find(a), rb = find(b); if (ra != rb) par[ra] = rb; };
                // 按列分组, 仅相邻列 Ovl 合并
                var byCol = new Dictionary<int, List<int>>();
                for (int i = 0; i < nAir; i++)
                { if (!byCol.ContainsKey(airs[i].col)) byCol[airs[i].col] = new List<int>(); byCol[airs[i].col].Add(i); }
                var cols = byCol.Keys.OrderBy(x => x).ToList();
                // 同列碎片合并: Jitter 使竖井/笔画在列面分裂出深度分离的碎片空气间隔,
                // 间隙 < SAME_COL_GAP 视为同一腔 (I 竖井边缘碎片->1). O 环隧道上下半被
                // 环中心柱(16946m)隔开 -> 不合并 (O=2). A 横杠/腿在不同列 -> 不受影响.
                const double SAME_COL_GAP = 8000.0;
                foreach (var kv in byCol)
                {
                    var lst = kv.Value;
                    lst.Sort((x, y) => airs[x].lo.CompareTo(airs[y].lo));
                    for (int k = 0; k + 1 < lst.Count; k++)
                    {
                        double gap = airs[lst[k + 1]].lo - airs[lst[k]].hi;
                        if (gap < SAME_COL_GAP) unionF(lst[k], lst[k + 1]);
                    }
                }
                for (int ci = 0; ci + 1 < cols.Count; ci++)
                {
                    int c1 = cols[ci], c2 = cols[ci + 1];
                    if (c2 != c1 + 1) continue;
                    foreach (var i in byCol[c1])
                        foreach (var j in byCol[c2])
                            if (Math.Max(airs[i].lo, airs[j].lo) < Math.Min(airs[i].hi, airs[j].hi) - 1e-6)
                                unionF(i, j);
                }
                var comps = new Dictionary<int, List<int>>();
                for (int i = 0; i < nAir; i++)
                { int r = find(i); if (!comps.ContainsKey(r)) comps[r] = new List<int>(); comps[r].Add(i); }
                foreach (var kv in comps)
                {
                    var ly = kv.Value;
                    if (ly.Count < 2) continue;   // 悬空腔需 ≥2 列
                    ly.Sort((x, y) => airs[x].a.CompareTo(airs[y].a));
                    var tAng = new List<double>(); var tLo = new List<double>(); var tHi = new List<double>();
                    for (int j = 0; j < ly.Count; j++)
                    {
                        double rLo = Math.Max(airs[ly[j]].topLo - 0.5, 0.0);
                        if (rLo <= 1e-4) continue; // 顶壁本体从核心开始 -> 原生高度场覆盖
                        tAng.Add(airs[ly[j]].a); tLo.Add(rLo); tHi.Add(Math.Min(airs[ly[j]].topHi + 0.5, airs[ly[j]].H));
                    }
                    if (tAng.Count >= 2)
                    {
                        sBuildRingAng.Clear(); sBuildRingLo.Clear(); sBuildRingHi.Clear();
                        sBuildRingAng.AddRange(tAng); sBuildRingLo.AddRange(tLo); sBuildRingHi.AddRange(tHi);
                        FlushRing();
                        groups++;
                    }
                }
            }
            VCLog.Log($"[AddBlockIV] donut block a0={block[0].aMid:F4} nCols={block.Count} groups={groups}");
        }

        // ---------------------------------------------------------------------
        // v0.15: 行星 → 极坐标"灯泡"模型 转译 + 取红区为碰撞环.
        //   输入反转 (用户指定): 行星岩石 → 模型空气(开放), 洞穴 → 模型墙(笔画).
        //   底层 PocketScannerPolar.ScanFromGrid/Classify 一字不改.
        //   输出三类区 (用户指定映射):
        //     红(阴影) = 封闭空气腔外侧的岩石(洞顶/壳) → 自建碰撞体环
        //     橙(光照) = 连到核心的岩石 → 原生高度场 (不建)
        //     黑(墙)   = 洞穴本身           → 空气       (不建)
        //   对每列: 取该角 solid 区间, 岩石=开放(非墙), 空气/天空=墙, 喂网格;
        //   跑底层后, 每个红色口袋即一段"洞顶岩石带", 输出为 annulus 环
        //   (内弧=洞顶底 rTop, 外弧=地表 H), 交给 useDelaunayMesh 三角化.
        // ---------------------------------------------------------------------
        //   对每列: 取该角 solid 区间, 岩石=开放(非墙), 空气/天空=墙, 喂网格.
        //   径向用 RadialT 非线性压缩 —— 把格点密集堆在地表附近, 否则满半径 31 万
        //   单位只有薄壳(~50u)贴地表, 线性映射全浪费在实心岩芯上, 洞挤进 1 格导致
        //   无阴影空间 (rings=0). P=3 时外 100u 占 ~18~36 格, 足够分离洞与洞顶岩石.
        //   跑底层后, 每个红色口袋即一段"洞顶岩石带", 输出为 annulus 环
        //   (内弧=洞顶底 rTop, 外弧=地表 H), 交给 useDelaunayMesh 三角化.
        // ---------------------------------------------------------------------
        // v0.15.1: 极坐标"灯泡"模型驱动. 输入反转: 行星空气=模型墙, 岩石=模型开放.
        // 模型"阴影(红)" = 封闭空气腔(洞)外侧的岩石(洞顶壳) -> 自建碰撞体环.
        // 诊断: 统计 per-列 是否有洞顶岩石壳(capCols); 0 即敞口腔(挖笔减法必然敞口).
        static List<Vector2[]> PolarScanRings(List<ColResult> block)
        {
            var rings = new List<Vector2[]>();
            if (block == null || block.Count < 2) return rings;
            double a0 = block[0].aMid, a1 = block[block.Count - 1].aMid;
            double span = a1 - a0;
            if (span <= 1e-9) span = fineStep;
            int Nr = 512;
            double P = 3.0;   // 地表附近压缩指数
            int Nt = Math.Min(512, Math.Max(60, (int)Math.Round(span / fineStep * 4)));
            double[] Ha = new double[Nt];
            bool[][] wall = new bool[Nt][];
            for (int i = 0; i < Nt; i++) wall[i] = new bool[Nr];
            int airCols = 0, capCols = 0;
            for (int i = 0; i < Nt; i++)
            {
                double a = a0 + (i + 0.5) / Nt * span;
                int idx = (int)Math.Round(a / fineStep);
                idx = Math.Max(0, Math.Min(idx, N_FINE - 1));
                double H = (sHprof[idx] + sHprof[idx + 1]) * 0.5;
                Ha[i] = H;
                if (H <= 0) continue;
                var ivs = CaveCarver.SolidIntervals(a, H);
                bool hasAir = false;
                for (int j = 0; j < Nr; j++)
                {
                    double t0 = j / (double)Nr, t1 = (j + 1) / (double)Nr;
                    double rin = H * RadialT(t0, P), rout = H * RadialT(t1, P);
                    bool isAir = rin > H ? true : !FullySolid(ivs, rin, rout);   // 转译: 模型墙 = 行星空气
                    wall[i][j] = isAir;
                    if (isAir) hasAir = true;
                }
                if (hasAir) airCols++;
                // 洞顶岩石壳 = 存在延伸到地表的实心区间 (SolidIntervals 上界==H)
                foreach (var iv in ivs) if (iv.Item2 >= H - 1.0) { capCols++; break; }
            }
            var sc = PocketScannerPolar.ScanFromGrid(wall, Nt, Nr);
            foreach (var p in sc.Pockets)
            {
                var cols = p.ColRange.Keys.OrderBy(k => k).ToList();
                if (cols.Count < 2) continue;
                var ang = new List<double>();
                var rLo = new List<double>();
                var rHi = new List<double>();
                foreach (var i in cols)
                {
                    var (lo, hi) = p.ColRange[i];
                    double H = Ha[i];
                    double ra = a0 + (i + 0.5) / Nt * span;
                    ang.Add(ra);
                    rLo.Add(H * RadialT(lo / (double)Nr, P));
                    rHi.Add(H * RadialT((hi + 1) / (double)Nr, P));
                }
                var band = new List<Vector2>();
                for (int k = 0; k < ang.Count; k++)
                    band.Add(sBuildCenter + new Vector2((float)Math.Cos(ang[k]), (float)Math.Sin(ang[k])) * (float)rLo[k]);
                for (int k = ang.Count - 1; k >= 0; k--)
                    band.Add(sBuildCenter + new Vector2((float)Math.Cos(ang[k]), (float)Math.Sin(ang[k])) * (float)rHi[k]);
                if (band.Count >= 6) rings.Add(band.ToArray());
            }
            // v0.15.1 诊断: 面板可视化 + 文件日志
            PublishPolarDebug(sc, Nt, Nr);
            if (capCols > 0)
            {
                VCLog.Log("[PolarScan] a0=" + a0.ToString("F1") + " nCols=" + block.Count
                    + " Nt=" + Nt + " airCols=" + airCols + " capCols=" + capCols
                    + " pockets=" + sc.Pockets.Count + " rings=" + rings.Count);
                for (int pi = 0; pi < sc.Pockets.Count; pi++)
                {
                    var pk = sc.Pockets[pi];
                    int jLo = int.MaxValue, jHi = int.MinValue;
                    foreach (var kv in pk.ColRange) { if (kv.Value.Item1 < jLo) jLo = kv.Value.Item1; if (kv.Value.Item2 > jHi) jHi = kv.Value.Item2; }
                    VCLog.Log("   pocket#" + pi + " cols=" + pk.ColRange.Count + " jRange=[" + jLo + "," + jHi + "]");
                }
                VCLog.Log(sc.Ascii(100, 40));
            }
            else
            {
                VCLog.Log("[PolarScan] a0=" + a0.ToString("F1") + " nCols=" + block.Count
                    + " airCols=" + airCols + " capCols=0 (敞口腔, 无洞顶壳 -> rings=" + rings.Count + " 属正常)");
            }
            return rings;
        }

        // v0.15.1 诊断可视化: 把最近一次极坐标网格 Cell 染成纹理 (红=洞顶待建/橙=保留岩/黑=洞穴),
        // 供面板开关 sPolarVizEnabled 直接肉眼核对极性. 仅 ~120x48, 开销可忽略.
        public static bool sPolarVizEnabled = false;
        public static Texture2D sPolarTex = null;
        public static string sPolarAscii = "";
        static void PublishPolarDebug(PocketScannerPolar sc, int Nt, int Nr)
        {
            try
            {
                const int W = 120, Hh = 48;
                if (sPolarTex == null)
                {
                    sPolarTex = new Texture2D(W, Hh, TextureFormat.RGBA32, false);
                    sPolarTex.filterMode = FilterMode.Point;
                }
                var px = sPolarTex.GetPixels();
                if (px.Length != W * Hh) px = new Color[W * Hh];
                for (int y = 0; y < Hh; y++)
                {
                    int j = (Hh - 1 - y) * (Nr - 1) / (Hh - 1);   // 顶=地表(外)
                    for (int x = 0; x < W; x++)
                    {
                        int i = x * (Nt - 1) / (W - 1);
                        int c = sc.Cell[i][j];
                        px[y * W + x] = c == 2 ? new Color(1f, 0.25f, 0.25f)   // 红=洞顶待建
                                      : c == 1 ? new Color(0.95f, 0.6f, 0.12f)  // 橙=保留岩
                                      : new Color(0.07f, 0.07f, 0.07f);          // 黑=洞穴空气
                    }
                }
                sPolarTex.SetPixels(px); sPolarTex.Apply();
                sPolarAscii = sc.Ascii(100, 40);
            }
            catch (Exception ex) { try { VCLog.Log("[PolarScan] viz err: " + ex.Message); } catch { } }
        }

        // t∈[0,1] → 半径比例; t=0 核心, t=1 地表. 导数在 t=1 处→0, 格点密集于地表.
        static double RadialT(double t, double P) { t = t < 0 ? 0 : (t > 1 ? 1 : t); return 1.0 - Math.Pow(1.0 - t, P); }

        static bool FullySolid(List<(double, double)> ivs, double ra, double rb)
        {
            if (ivs == null || rb <= ra) return false;
            foreach (var s in ivs) if (ra >= s.Item1 - 1e-6 && rb <= s.Item2 + 1e-6) return true;
            return false;
        }

        // ---- v0.12 局部函数提升为静态方法 (操作分批字段) ----
        static void FlushRing()
        {
            if (sBuildRingAng.Count < 2) return;
            // inner arc (rLo) from start -> end, then outer arc (rHi) end -> start.
            // Winding: inner first, outer reversed -> simple (concave) ring,
            // triangulated by useDelaunayMesh on our own collider.
            var band = new List<Vector2>();
            Vector2 c = sBuildCenter;
            for (int k = 0; k < sBuildRingAng.Count; k++)
            {
                double a = sBuildRingAng[k];
                band.Add(c + new Vector2((float)Math.Cos(a), (float)Math.Sin(a)) * (float)sBuildRingLo[k]);
            }
            for (int k = sBuildRingAng.Count - 1; k >= 0; k--)
            {
                double a = sBuildRingAng[k];
                band.Add(c + new Vector2((float)Math.Cos(a), (float)Math.Sin(a)) * (float)sBuildRingHi[k]);
            }
            if (band.Count >= 6) sBuildPaths.Add(band.ToArray());
            sBuildRingAng.Clear(); sBuildRingLo.Clear(); sBuildRingHi.Clear();
        }

        // 实心盘 (从核心到外弧): 单核心点 + 外弧, Delaunay 三角化成实心扇形.
        static void FlushDisc()
        {
            if (sBuildDiscAng.Count < 2) return;
            var band = new List<Vector2> { sBuildCenter };
            for (int k = 0; k < sBuildDiscAng.Count; k++)
            {
                double a = sBuildDiscAng[k];
                band.Add(sBuildCenter + new Vector2((float)Math.Cos(a), (float)Math.Sin(a)) * (float)sBuildDiscHi[k]);
            }
            if (band.Count >= 4) sBuildPaths.Add(band.ToArray());
            sBuildDiscAng.Clear(); sBuildDiscHi.Clear();
        }

        // v0.11.86: profile 段也只建洞顶/坑壁 ring (不再建核心→洞底实心盘).
        static void FlushProfile() { FlushRing(); }

        // 完整剖面列 (窄带原生被抑制时的兜底): 按 SolidIntervals 每个区间发
        // 盘(下界≈0)或环(内部区间). 视觉 mesh == collider 的最终兑现.
        static void AddProfileColumn(double a0, double a1, double H, CaveCarver.ColState st)
        {
            double aMid = (a0 + a1) * 0.5;
            var ivs = CaveCarver.SolidIntervals(aMid, H, st);
            foreach (var iv in ivs)
            {
                if (iv.Item2 - iv.Item1 < 1e-4) continue;
                double rLo = Math.Max(iv.Item1 - 0.5, 0.0);
                double rHi = Math.Min(iv.Item2 + 0.5, H);
                // v0.11.86 FIX (user: "自建碰撞实际处于下面洞底"): 核心→洞底实心
                // 岩石交给 native, 不自建 (否则红线落底). 只建洞顶/坑壁 ring.
                if (rLo <= 1e-4) continue;   // 核心→洞底: 不自建
                sBuildRingAng.Add(aMid);
                sBuildRingLo.Add(rLo);
                sBuildRingHi.Add(rHi);
            }
        }

        // 完整剖面(原生被抑制时的兜底): 发全部实心区间. 与 AddProfileColumn 不同,
        // rLo<=1e-4 的核心→洞底实心岩也自建(原生 chunk 已被丢弃, 否则火箭穿底) ——
        // 这部分以实心盘(FlushDisc)发出; rLo>0 的洞壁/洞顶仍按环(FlushRing)发.
        // 这正是 v0.15 重构丢掉的、被祭天的"橙色高度场"恢复点.
        static void AddProfileColumnFull(double a0, double a1, double H, CaveCarver.ColState st, ref bool hasDisc, ref bool hasRing)
        {
            double aMid = (a0 + a1) * 0.5;
            var ivs = CaveCarver.SolidIntervals(aMid, H, st);
            if (ivs == null) return;
            foreach (var iv in ivs)
            {
                if (iv.Item2 - iv.Item1 < 1e-4) continue;
                double rLo = Math.Max(iv.Item1 - 0.5, 0.0);
                double rHi = Math.Min(iv.Item2 + 0.5, H);
                if (rLo <= 1e-4)
                {
                    sBuildDiscAng.Add(aMid);
                    sBuildDiscHi.Add(rHi);
                    hasDisc = true;
                }
                else
                {
                    sBuildRingAng.Add(aMid);
                    sBuildRingLo.Add(rLo);
                    sBuildRingHi.Add(rHi);
                    hasRing = true;
                }
            }
        }

        // Collect one fine column's ceiling band into the open ring.
        static void AddCeilingColumn(double a0, double a1, double H, CaveCarver.ColState st)
        {
            double aMid = (a0 + a1) * 0.5;
            var ivs = CaveCarver.SolidIntervals(aMid, H, st);
            foreach (var iv in ivs)
            {
                // 洞顶 = 岩体一直延伸到地表 (上界==H) 的区间: Tunnel [rT,H] /
                // N30 封闭带 [H-topM,H]. dig 列 [0,0.2H] 与敞口带上界 != H, 自然不建.
                // 旧 `Item1 < 0.5*H` 阈值在深洞 (depth>0.5H, rT<0.5H) 时漏建洞顶
                // -> 原生已 sink 到底, 碰撞无顶 -> 火箭穿出.
                if (iv.Item2 < H - 1.0) continue;
                double rLo = iv.Item1, rHi = iv.Item2;
                if (rHi - rLo < 1e-4) continue;
                // v0.11.30: absolute 0.5m overlap (never ratio).
                double rLo2 = Math.Max(rLo - 0.5, 0.0);
                double rHi2 = Math.Min(rHi + 0.5, H);
                sBuildRingAng.Add((a0 + a1) * 0.5);
                sBuildRingLo.Add(rLo2);
                sBuildRingHi.Add(rHi2);
                return; // one ceiling interval per column suffices
            }
        }

        // Emit the ceiling band between segA0..segA1 as ring sub-segments.
        static void FlushCeilingSegment(double segA0, double segA1)
        {
            if (segA1 - segA0 > maxRingRad)
            {
                // split into MAX_RING_DEG chunks so vertex count stays safe
                for (double a = segA0; a < segA1 - 1e-9; a += maxRingRad)
                {
                    double sa1 = Math.Min(a + maxRingRad, segA1);
                    FlushCeilingSegmentInner(a, sa1);
                    FlushRing();
                }
            }
            else
            {
                FlushCeilingSegmentInner(segA0, segA1);
                FlushRing();
            }
        }

        static void FlushCeilingSegmentInner(double segA0, double segA1)
        {
            // v0.11.50 FIX: step was the fixed CARVED_STEP (0.1 deg), which
            // on a narrow band (150m tunnel = 0.027 deg on Earth) sampled
            // only ONE column -> FlushRing dropped it (ringAng.Count<2) and
            // the ceiling never existed. Densify within the segment too.
            double step = Math.Min(CARVED_STEP, (segA1 - segA0) / 20.0);
            bool anyProfile = false;
            for (double a = segA0; a < segA1 - 1e-9; a += step)
            {
                double sa0 = a, sa1 = Math.Min(a + step, segA1);
                double mid = (sa0 + sa1) * 0.5;
                int idx = (int)Math.Round(mid / fineStep);
                idx = Math.Max(0, Math.Min(idx, N_FINE - 1));
                double H = (sHprof[idx] + sHprof[idx + 1]) * 0.5;
                var st = CaveCarver.ColumnState(mid, H);
                // 方案 B: 原生被抑制的窄带范围 -> 完整剖面 (盘+环), 否则只补洞顶
                // v0.11.77: dig 列 (圆形笔刷凹坑) 也走完整剖面 -- AddCeilingColumn
                // 只处理上界==H 的区间 (凹坑在竖井区无上段 -> 永不生成 -> 碰撞没同步).
                if (InSuppressedRange(mid) || CaveCarver.InAnyDig(mid))
                { AddProfileColumn(sa0, sa1, H, st); anyProfile = true; }
                else AddCeilingColumn(sa0, sa1, H, st);
            }
            if (anyProfile) FlushProfile();
            else FlushRing();
        }

            // v0.11.39 HYBRID v2 ("native sinks, self owns the ceiling"):
            // walk all columns at 0.1 deg. The native collider covers the FULL
            // planet (it now sinks inside the cave band). We emit ceiling rock
            // ONLY where the sink removed the overburden: tunnel columns and
            // dug (non-Full) columns. Shaft columns are open sky (native floor
            // is the entrance floor) -- nothing to ceiling. Full untouched
            // columns: native.
            //
            // v0.11.50 FIX (user: "自建碰撞体失效了，没撞上"): the fixed 0.1-deg
            // scan MISSED the cave band entirely. On Earth a 150m tunnel is
            // only 0.027 deg wide and a 10m shaft 0.0009 deg -- both NARROWER
            // than the 0.1-deg fineStep grid, so no sample ever landed inside
            // the band: needsCeiling stayed false everywhere, paths.Count was
            // 0, the self-owned ceiling collider never existed, and rockets
            // flew straight out through the roof ("没撞上"). Same for digs
            // (DigHalfWidthM=100 -> 0.018 deg). Densify the scan inside every
            // cave/dig band (>=20 samples per band), aligned with CarveMesh's
            // densify, so the tunnel/dig ceiling is actually built.
        // v0.12: 全角度扫描完 → flush 剩余段 + SetPath + 日志 (原 Build 收尾).
        static void FinishBuild()
        {
            sBuildActive = false;
            // v0.12.2 建完保留绿色扫描框(便于观察是否贴合洞穴, 否则 10 帧一闪而过看不见),
            // 仅隐藏黄色扫描线(扫描过程已结束)
            if (sScanSweepLR != null) sScanSweepLR.enabled = false;
            BuildProgress = 1f;
            if (sBuildSegA0 >= 0.0) FlushCeilingSegment(sBuildSegA0, 2.0 * Math.PI);
            if (sBuildPaths.Count == 0)
            {
                // v0.12.x FIX: 扫描已完整结束, 0 路径 = 无自建碰撞体需求 (无洞/无隧道),
                // 是正常终态. 旧实现 Destroy + sBuilt=false 每帧重试 -> "碰撞体一直处于
                // 建造状态"死循环 (日志里每几秒一条 "will retry"). 后续 dig/配置变更会经
                // RebuildColliderPaths 触发重建, 不会漏.
                if (sBuildNNear > 0 && Time.time - sLastZeroPathLog > 5f)
                {
                    sLastZeroPathLog = Time.time;
                    VCLog.Log($"[CaveCollider] 0 solid paths (near={sBuildNNear} ceil={sBuildNCeil} caveSpan={sBuildCaveSpanRad * 180.0 / Math.PI:F4}deg) -- empty collider (stable, no retry)");
                }
                // v0.12.1 FIX2: 必须保留 sColGO (空碰撞体) 而非 DestroyCollider().
                // Destroy 置 sColGO=null -> BuildIfNeeded 的 needReset(sColGO==null)
                // 每次 AddChunks 都判真 -> sBuilt=false -> Build() 每 0.3s 重建一次
                // (日志: rock mat set + SyncPos + DRAW-SCAN 每 0.3s 刷屏 = "一直重建").
                // 保留 GO 且 sBuilt=true 后, 门控 hold, 后续 dig 走 RebuildColliderPaths 正常触发.
                if (sCol != null) { try { sCol.pathCount = 0; } catch { } }
                sBuilt = true;
                sBuiltConfig = sConfigVersion;
                sBuiltEnabled = true;
                return;
            }
            if (sCol == null)   // Unity fake-null (GO 被外部销毁): 视为空碰撞体, 等下次重建触发
            {
                VCLog.Log("[CaveCollider] SetPath skipped: sCol null (destroyed)");
                sBuilt = true;
                sBuiltConfig = sConfigVersion;
                sBuiltEnabled = true;
                return;
            }
            try
            {
                sCol.pathCount = sBuildPaths.Count;
                int setP = 0;
                for (int i = 0; i < sBuildPaths.Count; i++)
                {
                    var p = sBuildPaths[i];
                    if (p == null || p.Length < 2) continue;   // 跳过坏路径, 不炸
                    sCol.SetPath(i, p);
                    setP++;
                }
                if (setP < sBuildPaths.Count)
                    VCLog.Log($"[CaveCollider] SetPath skipped {sBuildPaths.Count - setP} bad path(s)");
            }
            catch (Exception ex)
            {
                VCLog.Log("[CaveCollider] SetPath err: " + ex.Message);
                // 设置失败也定案为已建(空), 避免重试死循环; 后续 dig 会再触发重建
                sBuilt = true;
                sBuiltConfig = sConfigVersion;
                sBuiltEnabled = true;
                return;
            }
            sBuilt = true;
            sBuiltConfig = sConfigVersion;
            sBuiltEnabled = true;
            // v0.11.78 可视化: 用红线把碰撞轮廓画出来 (空气带/洞 = 红线围出的空洞).
            DrawColliderPaths();
            string parentName = (sFrameParent != null) ? sFrameParent.name : "none";
            string reflStatus = (sGetH != null ? "H-OK" : "H-NULL") + "/" + (sRadM != null ? "R-OK" : "R-NULL");
            string pathInfo = "";
            try
            {
                for (int i = 0; i < sBuildPaths.Count && i < 4; i++)
                {
                    var p = sBuildPaths[i];
                    if (p == null || p.Length < 2) continue;
                    double a0 = Math.Atan2(p[0].y, p[0].x) * 180.0 / Math.PI;
                    double a1 = Math.Atan2(p[p.Length - 1].y, p[p.Length - 1].x) * 180.0 / Math.PI;
                    double rMin = double.MaxValue, rMax = 0;
                    foreach (var v in p) { double rr = v.magnitude; if (rr < rMin) rMin = rr; if (rr > rMax) rMax = rr; }
                    pathInfo += $" [p{i}:{p.Length}pts a={NormDeg2(a0 * Math.PI / 180.0):F2}..{NormDeg2(a1 * Math.PI / 180.0):F2} r={rMin:F0}..{rMax:F0}]";
                }
            }
            catch { }
            string surfSamples = "";
            try
            {
                var diagAngles = new double[] { 0.0, Math.PI * 0.25, Math.PI * 0.5, Math.PI * 0.75, Math.PI, Math.PI * 1.25, Math.PI * 1.5, Math.PI * 1.75 };
                foreach (var da in diagAngles)
                    surfSamples += $" [{NormDeg2(da):F0}d:{SurfaceRadius(da):F0}]";
            }
            catch { surfSamples = " (diag err)"; }
            VCLog.Log($"[CaveCollider] BUILT paths={sBuildPaths.Count}{pathInfo} R={sSampleRadius:F0} refl={reflStatus} layer={sColGO.layer} parent={parentName} worldPos={sColGO.transform.position} lossyScale={sColGO.transform.lossyScale}");
            VCLog.Log($"[CaveCollider] DIAG surface radii (should match terrain H ~ {CaveCarver.sRadiusHint:F0}):{surfSamples}");
            VCLog.Flush();
        }

        // v0.11.78: 把碰撞轮廓路径画成红线 (挂在碰撞体子节点, 局部坐标 = 星球核心原点).
        // 红线围出的空隙 = 空气带/洞; 若某处视觉是洞而红线是实心盘 -> 碰撞不一致.
        static void DrawColliderPaths()
        {
            try
            {
                if (sColGO == null) return;
                if (sVisLR == null)
                {
                    var go = new GameObject("VoxelCaveColliderVis");
                    // v0.11.85 FIX (用户 "红线随火箭乱飞"): 红线必须锁定在星球洞的
                    // 世界位置, 不能像碰撞体那样每帧跟随玩家的 positionOffset.
                    // 故用世界坐标 (sColGO.TransformPoint) 绘制点, 且挂到常驻 sRoot
                    // (v0.12.1: 不再挂 TCM, 否则 SFS 重建地形时随 TCM 子级一起被销毁
                    // -> 红线不显示). useWorldSpace=true.
                    if (sRoot == null) sRoot = new GameObject("VoxelCaveRoot");
                    go.transform.SetParent(sRoot.transform, false);
                    var lr = go.AddComponent<LineRenderer>();
                    // v0.12.2 FIX (用户 "看不到红线/图层最高"): Sprites/Default 不含 _ZTest
                    // 属性, 旧 mat.SetInt("_ZTest",0) 是空操作 -> 红线被地形深度挡掉.
                    // 改用 Hidden/Internal-Colored (GL/LineRenderer 内置材质, 打包游戏必定
                    // 存在, 且确实带 _ZTest/_ZWrite 属性), 设 ZTest=Always 让它永远画在
                    // 最上层, 不被任何地形遮挡.
                    var mat = new Material(Shader.Find("Hidden/Internal-Colored"));
                    if (mat != null)
                    {
                        mat.SetInt("_ZTest", 0);          // CompareFunction.Always: 无视深度, 永远可见
                        mat.SetInt("_ZWrite", 0);         // 不写深度, 不污染其他透明物体
                        mat.SetInt("_Cull", 0);           // 双面
                        mat.renderQueue = 5000;           // 远高于地形(3000) -> 最后绘制盖住一切
                        mat.SetColor("_Color", Color.white);
                        lr.material = mat;
                    }
                    lr.startColor = new Color(1f, 0.15f, 0.15f, 1f);
                    lr.endColor = new Color(1f, 0.15f, 0.15f, 1f);
                    // 线宽必须随几何体尺度自适应: 碰撞路径半径是星球尺度(几十万~数百万单位),
                    // 固定 3 世界单位的线细到根本看不见. 取所有点的模长最大值, 取 0.15% 作线宽.
                    float visW = 4f;
                    try
                    {
                        // v0.12.4 FIX "成一坨": 线宽按"洞特征尺度"而非星球半径缩放.
                        // 旧逻辑用 maxPtR(=星球半径~315000)*0.0015 => 472 世界单位, 远超
                        // 12~150m 的洞, 红线变巨坨. 改取所有点的包围盒边长 feat 作尺度,
                        // 线宽=feat*0.02 夹在[2,12]世界单位, 近看是细线不糊.
                        float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
                        int nPts = 0;
                        foreach (var pp in sBuildPaths) if (pp != null) foreach (var v in pp)
                        {
                            if (v.x < minX) minX = v.x; if (v.x > maxX) maxX = v.x;
                            if (v.y < minY) minY = v.y; if (v.y > maxY) maxY = v.y;
                            nPts++;
                        }
                        double fw = (maxX - minX), fh = (maxY - minY);
                        double feat = nPts >= 2 ? Math.Sqrt(fw * fw + fh * fh) : 1.0;
                        visW = (float)Math.Max(2.0, Math.Min(12.0, feat * 0.02));
                        VCLog.Log($"[CaveCollider] VIS line width={visW:F1} (feat={feat:F0}, nPts={nPts}, sampleR={sSampleRadius:F0})");
                    }
                    catch { }
                    lr.startWidth = visW;
                    lr.endWidth = visW;
                    lr.useWorldSpace = true;              // v0.11.85: 世界坐标, 点 = sColGO 世界变换后的世界点
                    lr.sortingOrder = 32767;              // 最高渲染排序
                    lr.positionCount = 0;
                    sVisLR = lr;
                }
                int total = 0;
                for (int i = 0; i < sBuildPaths.Count; i++)
                    if (sBuildPaths[i] != null && sBuildPaths[i].Length >= 2)
                        total += sBuildPaths[i].Length + 1;   // +1: Infinity 断点分隔各条 path
                if (total == 0) { sVisLR.positionCount = 0; return; }
                sVisLR.positionCount = total;
                int w = 0;
                for (int i = 0; i < sBuildPaths.Count; i++)
                {
                    var p = sBuildPaths[i];
                    if (p == null || p.Length < 2) continue;
                    for (int k = 0; k < p.Length; k++, w++)
                    {
                        // 局部点 (sColGO 局部空间) -> 世界坐标. sColGO 每帧跟随玩家,
                        // 但其 TransformPoint 把局部点映射到恒定的星球世界位置,
                        // 所以红线锚定在洞上而非随火箭飞.
                        var wp = (sColGO != null)
                            ? sColGO.transform.TransformPoint(new Vector3(p[k].x, p[k].y, 0f))
                            : new Vector3(p[k].x, p[k].y, 0f);
                        sVisLR.SetPosition(w, wp);
                    }
                    // Infinity 断点: Unity LineRenderer 用无穷远点断开线段
                    sVisLR.SetPosition(w, new Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity));
                    w++;
                }
            }
            catch { }
        }

        // v0.12.2 扫描框: 紧贴洞穴的矩形框 (用户要求: 左右边贴洞穴左右壁, 上边到地表,
        // 下边贴洞底). 左右 = 入口角 ± 角半宽; 上 = 地表(sSampleRadius); 下 = 地表 - 隧道深.
        // 另叠加一条黄色扫描线, 在框内随当前扫描角移动, 直观显示扫描进度; 建完即隐藏.
        static void DrawScanFrame(double a0, double a1)
        {
            try
            {
                if (sColGO == null || sSampleRadius <= 1.0)
                {
                    if (sScanLR != null) sScanLR.enabled = false;
                    if (sScanSweepLR != null) sScanSweepLR.enabled = false;
                    return;
                }
                double R = sSampleRadius;
                // v0.12.4 FIX: 扫描框跟随实际 dig 区域(ComputeDrawScanBox), 不再钉在
                // EntranceDeg(=sBuildERad, 90°). 旧逻辑让绿框永远画在 L 洞入口角, 与玩家落笔脱节.
                double aL, aR;
                if (CaveCarver.sDigs != null && CaveCarver.sDigs.Count > 0)
                {
                    int bi0, bi1; ComputeDrawScanBox(out bi0, out bi1);
                    double fstep = 2.0 * Math.PI / N_FINE;
                    aL = bi0 * fstep;
                    aR = (bi1 + 1) * fstep;
                    if (!(aR > aL)) aR = aL + 2.0 * Math.PI;
                }
                else { aL = sBuildERad - sBuildCaveSpanRad; aR = sBuildERad + sBuildCaveSpanRad; }
                double rTop = R;                           // 上边缘直达地表
                double rBot = R - CaveConfig.CaveTunnelLenM; // 下边缘贴合洞底
                if (!(rBot < R - 1.0)) rBot = R * 0.95;    // 兜底: 深度未知时取近地表薄带
                // 线宽按框尺寸自适应(取较小边的一部分), 避免星球尺度下粗成团
                double boxH = rTop - rBot, boxW = (aR - aL) * R;
                float w = (float)Math.Max(4.0, Math.Min(boxH, boxW) * 0.08);
                Vector2 cen = sBuildCenter;

                // 1) 洞穴边界框(绿色闭合环): 左径向 -> 上弧 -> 右径向 -> 下弧
                var boxLR = EnsureScanLR(ref sScanLR, 4990, new Color(0.2f, 1f, 0.5f, 0.9f));
                if (boxLR != null)
                {
                    boxLR.enabled = true;
                    boxLR.startWidth = w; boxLR.endWidth = w;
                    var pts = new List<Vector3>();
                    int M = Math.Max(8, (int)((aR - aL) / (2.0 * Math.PI) * 160.0));
                    pts.Add(ScanToWorld(cen.x + Math.Cos(aL) * rBot, cen.y + Math.Sin(aL) * rBot));
                    pts.Add(ScanToWorld(cen.x + Math.Cos(aL) * rTop, cen.y + Math.Sin(aL) * rTop));
                    for (int k = 1; k <= M; k++) { double a = aL + (aR - aL) * (k / (double)M); pts.Add(ScanToWorld(cen.x + Math.Cos(a) * rTop, cen.y + Math.Sin(a) * rTop)); }
                    pts.Add(ScanToWorld(cen.x + Math.Cos(aR) * rBot, cen.y + Math.Sin(aR) * rBot));
                    for (int k = 1; k <= M; k++) { double a = aR + (aL - aR) * (k / (double)M); pts.Add(ScanToWorld(cen.x + Math.Cos(a) * rBot, cen.y + Math.Sin(a) * rBot)); }
                    pts.Add(ScanToWorld(cen.x + Math.Cos(aL) * rBot, cen.y + Math.Sin(aL) * rBot));
                    boxLR.positionCount = pts.Count;
                    for (int i = 0; i < pts.Count; i++) boxLR.SetPosition(i, pts[i]);
                }

                // 2) 扫描线(黄色): 随整体进度在框内 左->右 扫动(不依赖全局扫描角是否落入洞穴窗口,
                //    否则 10 帧里仅 1 帧能显示). 建完( FinishBuild)即隐藏.
                if (sBuildActive)
                {
                    double aScan = (a0 + a1) * 0.5;   // v0.12.4: 当前扫描扇区中点(实际扫描位置), 不再用全局进度
                    var sweepLR = EnsureScanLR(ref sScanSweepLR, 4995, new Color(1f, 0.9f, 0.2f, 1f));
                    if (sweepLR != null)
                    {
                        sweepLR.enabled = true;
                        sweepLR.startWidth = w * 0.8f; sweepLR.endWidth = w * 0.8f;
                        var pts = new List<Vector3>();
                        pts.Add(ScanToWorld(cen.x + Math.Cos(aScan) * rBot, cen.y + Math.Sin(aScan) * rBot));
                        pts.Add(ScanToWorld(cen.x + Math.Cos(aScan) * rTop, cen.y + Math.Sin(aScan) * rTop));
                        sweepLR.positionCount = pts.Count;
                        for (int i = 0; i < pts.Count; i++) sweepLR.SetPosition(i, pts[i]);
                    }
                }
                else if (sScanSweepLR != null) sScanSweepLR.enabled = false;
            }
            catch { }
        }

        static LineRenderer EnsureScanLR(ref LineRenderer lr, int rq, Color col)
        {
            if (lr == null)
            {
                if (sRoot == null) sRoot = new GameObject("VoxelCaveRoot");
                var go = new GameObject("VoxelCaveScan" + rq);
                go.transform.parent = sRoot.transform;
                var l = go.AddComponent<LineRenderer>();
                var mat = new Material(Shader.Find("Hidden/Internal-Colored"));
                if (mat != null)
                {
                    mat.SetInt("_ZTest", 0); mat.SetInt("_ZWrite", 0); mat.SetInt("_Cull", 0);
                    mat.renderQueue = rq; mat.SetColor("_Color", Color.white);
                    l.material = mat;
                }
                l.startColor = col; l.endColor = col;
                l.useWorldSpace = true;
                l.sortingOrder = 32766;
                l.positionCount = 0;
                lr = l;
            }
            return lr;
        }

        static Vector3 ScanToWorld(double lx, double ly)
        {
            return (sColGO != null)
                ? sColGO.transform.TransformPoint(new Vector3((float)lx, (float)ly, 0f))
                : new Vector3((float)lx, (float)ly, 0f);
        }

        static double NormDeg2(double rad)
        {
            double d = rad * 180.0 / Math.PI;
            d = ((d % 360.0) + 360.0) % 360.0;
            return d;
        }

        static void DestroyCollider()
        {
            if (sSubscribed && WorldView.main != null)
            {
                try { WorldView.main.positionOffset.OnChange -= new Action(SyncPos); } catch { }
                sSubscribed = false;
            }
            if (sColGO != null) { try { UnityEngine.Object.Destroy(sColGO); } catch { } sColGO = null; sCol = null; sRb = null; }
            if (sVisLR != null) { try { UnityEngine.Object.Destroy(sVisLR.gameObject); } catch { } sVisLR = null; }   // v0.11.78 可视红线随碰撞体销毁 (必须 Destroy, 仅置 null 会泄漏 GO)
            if (sScanLR != null) { try { UnityEngine.Object.Destroy(sScanLR.gameObject); } catch { } sScanLR = null; }   // v0.12.2 扫描框随碰撞体销毁
            if (sScanSweepLR != null) { try { UnityEngine.Object.Destroy(sScanSweepLR.gameObject); } catch { } sScanSweepLR = null; }   // v0.12.2 扫描线随碰撞体销毁
        }

        // ---- planet resolution (field-first, WorldView fallback) ----
        static Planet PlanetFromOwner(TerrainColliderModule owner)
        {
            try
            {
                var t = owner.GetType();
                var pf = t.GetField("player", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                object player = pf != null ? pf.GetValue(owner) : null;
                if (player == null)
                {
                    var pp = t.GetProperty("player", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    player = pp != null ? pp.GetValue(owner) : null;
                }
                if (player != null)
                {
                    var lf = player.GetType().GetField("location", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    object loc = lf != null ? lf.GetValue(player) : null;
                    if (loc == null)
                    {
                        var lp = player.GetType().GetProperty("location", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        loc = lp != null ? lp.GetValue(player) : null;
                    }
                    if (loc != null)
                    {
                        var plf = loc.GetType().GetField("planet", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        object pl = plf != null ? plf.GetValue(loc) : null;
                        if (pl == null)
                        {
                            var plp = loc.GetType().GetProperty("planet", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                            pl = plp != null ? plp.GetValue(loc) : null;
                        }
                        // location.planet is SFS.Variables.Variable<Planet> (decompiled
                        // TerrainColliderManager.AddChunks: owner.player.location.planet.Value).
                        // Unwrap .Value before the type test -- previously we compared
                        // the Variable wrapper with `is Planet` -> null -> sPlanet stayed
                        // null -> needReset true every frame -> rebuild storm (4234/session).
                        if (pl != null && !(pl is Planet))
                        {
                            var vp = pl.GetType().GetProperty("Value", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                            if (vp != null) { object v = vp.GetValue(pl); if (v is Planet) return (Planet)v; }
                        }
                        if (pl is Planet) return (Planet)pl;
                    }
                }
            }
            catch { }
            try
            {
                var wv = Type.GetType("SFS.WorldBase.WorldView");
                if (wv != null)
                {
                    var main = wv.GetProperty("main", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    object wvi = main != null ? main.GetValue(null) : null;
                    if (wvi != null)
                    {
                        var vl = wvi.GetType().GetProperty("ViewLocation", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        object vloc = vl != null ? vl.GetValue(wvi) : null;
                        if (vloc != null)
                        {
                            var plf = vloc.GetType().GetField("planet", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                            object pl = plf != null ? plf.GetValue(vloc) : null;
                            if (pl is Planet) return (Planet)pl;
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        // ===================================================================
        // CONTACT RESOLVER (v0.11.25) -- ACTIVELY stops the rocket WITHOUT welding it
        // ===================================================================
        // Why we must do this by hand: decompiled Physics.cs shows SFS re-reads
        // rb2d.linearVelocity back into location.velocity every fixed step, and
        // Rocket.OnFixedUpdate integrates the rocket from that velocity. Unity's
        // own non-penetration pushback on rb2d gets OVERWRITTEN / re-diluted by
        // this pipeline on the next frame, so "just let the engine stop it"
        // (v0.11.23-24) cannot hold a fast rocket -> it tunnels through. The
        // collision is still DETECTED (that's why OnCollisionStay2D fires), but
        // the response must be applied to the rocket's real velocity carrier.
        //
        // Correct fix (NOT the v0.11.19-22 "zero the whole velocity" weld): remove
        // ONLY the component of the rocket's velocity that points INTO the wall
        // (the normal component), keeping the tangential component (slide/push
        // along the wall) and ALL angular velocity (player can still turn). We
        // write ONLY rocket.rb2d.linearVelocity (the live local-frame carrier);
        // SFS mirrors it into location.velocity itself each fixed step, so the
        // hand-written global mirror was removed in v0.11.27.
        //
        // We resolve EVERY frame we're in contact (Stay): SFS re-integrates each
        // frame, so a one-shot fix is wiped by the next step.
        public class RocketStopper : MonoBehaviour
        {
            // v0.11.30: split budgets -- ENTER spam used to consume the shared
            // counter and silence STAY (the line carrying altitude/gap evidence),
            // so a "150 m phantom collision" could go unlogged.
            int sEnterBudget = 0;
            int sStayBudget = 0;
            // v0.11.31: cache the rocket during a contact bout. GetComponentInParent
            // allocates + walks the hierarchy EVERY physics frame; a multi-part
            // rocket shoving the cave wall while firing was paying that per part
            // per frame (a real hot path -> "stutter when firing inside a cave").
            // Unity's fake-null covers the destroyed-rocket case: a dead rocket
            // compares == null and we re-lookup.
            Rocket sCachedRocket = null;
            // v0.11.33 PERF: Collision2D.contacts allocates a NEW ContactPoint2D[]
            // every physics frame while in contact. GetContacts() writes into a
            // reused buffer instead (grow once if a pathological contact ever
            // exceeds it). Removes a steady per-frame GC source during wall
            // grinding / firing inside a cave.
            ContactPoint2D[] sContactBuffer = new ContactPoint2D[32];

            void OnCollisionEnter2D(Collision2D c)
            {
                if (c.collider == null) return;
                var rocket = c.collider.GetComponentInParent<Rocket>();
                if (rocket == null) return;
                sCachedRocket = rocket;
                if (sEnterBudget < 5)
                {
                    sEnterBudget++;
                    VCLog.Log("[RocketStopper] ENTER rocket<->VoxelCaveCollider -- resolving velocity each frame while in contact");
                }
            }

            // Nominal planet radius = sea level (Location.cs: Height => Radius - planet.Radius).
            // v0.11.33: use the outer CACHED SeaLevel() (reflection read once
            // per planet) instead of re-reflecting every logged STAY frame.
            static double SeaLevel() => CaveCollider.SeaLevel();

            void OnCollisionStay2D(Collision2D c)
            {
                if (c.collider == null) return;
                var rocket = sCachedRocket;
                if (rocket == null || rocket.rb2d == null)
                {
                    rocket = c.collider.GetComponentInParent<Rocket>();
                    if (rocket == null || rocket.rb2d == null) return;
                    sCachedRocket = rocket;
                }
                // v0.11.33: no per-frame contact array allocation.
                int nContact = c.GetContacts(sContactBuffer);
                if (nContact <= 0) return;
                if (nContact > sContactBuffer.Length)
                {
                    // pathological (should never happen); grow once and retry
                    sContactBuffer = new ContactPoint2D[nContact];
                    nContact = c.GetContacts(sContactBuffer);
                    if (nContact <= 0) return;
                }

                // PRECISION (v0.11.26): resolve AGAINST EVERY contact point, not
                // just contacts[0]. A polygon collider reports one contact per
                // facet the rocket touches; near a corner / seam (where two fan
                // arcs meet, or a wall meets the surface) there are 2+ contacts
                // with different normals. Projecting out only the first normal
                // leaves a residual into-wall component along the other facet ->
                // the rocket slides / fails to stop cleanly. Sequentially
                // projecting out each contact's into-wall component wedges the
                // rocket cleanly out of the wedge between facets.
                Vector2 rocketPos = rocket.rb2d.transform.position;
                Vector2 v = rocket.rb2d.linearVelocity;
                // v0.11.78 FIX (用户: "车在被挖处卡着穿模不能下落"): 车停在将被挖的
                // 位置 -> 挖开后车悬在洞腔里, 与洞壁/洞沿的接触法向含向上分量,
                // 旧逻辑把下落速度的朝墙分量全清掉 -> 车被"托"在半空穿模不下落.
                // 在挖空腔体内区分洞壁(侧向, n·radialIn>0)与洞底(下方, <0):
                // 洞壁只清切向朝墙分量, 保留径向向内下落; 洞底正常清(车停洞底).
                bool inHollow = false;
                Vector2 radialIn = Vector2.zero;
                try
                {
                    Vector2 ctr = sColGO != null ? (Vector2)sColGO.transform.position : Vector2.zero;
                    Vector2 rel = rocketPos - ctr;
                    double rr = rel.magnitude;
                    if (rr > 1.0)
                    {
                        double ang = Math.Atan2(rel.y, rel.x);
                        if (ang < 0) ang += Math.PI * 2.0;
                        double H = SurfaceRadius(ang);
                        if (CaveCarver.InAnyDig(ang) && rr < H - 1.0)
                        {
                            inHollow = true;
                            radialIn = rel / (float)rr;
                        }
                    }
                }
                catch { }
                bool resolvedAny = false;
                float worstVn = 0f;
                for (int k = 0; k < nContact; k++)
                {
                    ContactPoint2D cp = sContactBuffer[k];
                    Vector2 n = cp.normal;
                    // Force normal to point wall -> rocket (outward); Unity's sign
                    // is ambiguous, so derive from geometry.
                    if (Vector2.Dot(rocketPos - cp.point, n) < 0f) n = -n;
                    float nIn = inHollow ? Vector2.Dot(n, radialIn) : -1f;
                    if (inHollow && nIn > 0.3f)
                    {
                        // 洞壁 (侧向/斜向): 保留径向向内下落, 只清切向朝墙分量
                        Vector2 vRad = radialIn * Vector2.Dot(v, radialIn);
                        Vector2 vTan = v - vRad;
                        float vnT = Vector2.Dot(vTan, n);
                        if (vnT < 0f)
                        {
                            vTan = vTan - n * vnT;
                            v = vTan + vRad;        // 下落分量不丢 -> 车如期落进洞底
                            resolvedAny = true;
                            if (vnT < worstVn) worstVn = vnT;
                        }
                    }
                    else
                    {
                        float vn = Vector2.Dot(v, n);   // <0 => into the wall
                        if (vn < 0f)
                        {
                            v = v - n * vn;             // keep tangential + rotation
                            resolvedAny = true;
                            if (vn < worstVn) worstVn = vn;
                        }
                    }
                }
                if (resolvedAny)
                {
                    // Write the live LOCAL-frame carrier only. SFS mirrors it into
                    // location.velocity itself each fixed step (Physics.cs:
                    // location.velocity = ToGlobalVelocity(PhysicsObject.LocalVelocity),
                    // and LocalVelocity reads rb2d.linearVelocity). Hand-writing
                    // location.velocity is redundant and risks a one-frame mismatch
                    // (ToGlobalVelocity is just an additive offset anyway), so we don't.
                    rocket.rb2d.linearVelocity = v;
                    if (sStayBudget < 40)
                    {
                        sStayBudget++;
                        // v0.11.30 DIAG (sea-level frame, matches the in-game HUD):
                        // game altitude = rocket distance from core - planet.Radius
                        // (Location.cs: Height => Radius - planet.Radius). playerAlt /
                        // groundAlt are HEIGHT ABOVE SEA LEVEL so they line up 1:1 with
                        // the HUD. If playerAlt ~150 while groundAlt is thousands lower
                        // (ocean floor), the rocket is stopped high above TRUE terrain.
                        string gap = "";
                        try
                        {
                            Vector2 center = sColGO.transform.position;
                            double playerR = (rocketPos - center).magnitude;
                            double ang = Math.Atan2(rocketPos.y - center.y, rocketPos.x - center.x);
                            if (ang < 0) ang += Math.PI * 2.0;
                            double groundR = SurfaceRadius(ang);
                            double sl = (sPlanet != null && sRadM != null) ? SeaLevel() : ((sSampleRadius > 1.0) ? sSampleRadius : 314970.0); // sea level = nominal planet.Radius
                            double playerAlt = playerR - sl;
                            double groundAlt = groundR - sl;
                            double deg = ang * 180.0 / Math.PI;
                            // v0.11.78 DIAG (用户: "有不可视的坑"): 打印该角视觉洞底半径
                            // (DigCutAt 深度) 对比车实际半径. vFloor < playerR 且车未下落
                            // -> 车悬在视觉洞底之上, 被不可视碰撞盘托住 (视觉碰撞不一致).
                            double vFloor = groundR;
                            try { double dDep = CaveCarver.DigCutAt(ang, groundR); if (dDep > 0) vFloor = groundR - dDep; } catch { }
                            gap = $" ang={deg:F1} playerAlt={playerAlt:F1} groundAlt={groundAlt:F1} gap={(playerR - groundR):F1} (playerR={playerR:F1} groundR={groundR:F1} vFloor={vFloor:F1} floatM={(playerR - vFloor):F1})";
                        }
                        catch { }
                        VCLog.Log($"[RocketStopper] STAY {nContact} contact(s) resolved (worstVn={worstVn:F1} -> tangential kept){gap}");
                    }
                }
            }
        }
    }
}
