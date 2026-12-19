using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using SFS.World;
using SFS.WorldBase;

namespace VoxelCave
{
    // ---- Tunable config (edit & recompile OR use the in-game panel) ---------
    public static class CaveConfig
    {
        // ---- L-SHAPED CAVE: vertical entrance shaft + horizontal tunnel -----
        // 竖井开口于地表(EntranceDeg 中心), 地道从竖井沿 +角度 方向延伸 --
        // 地道是封闭空腔带(上下留岩), 旧代码只能做敞口沟槽, 做不了 L 形.
        // 尺寸全是绝对米(游戏单位~1m); 角度/弧长在本地表半径 H 下互转,
        // 任何星球上同样的米数挖出同样实际大小.
        public static float EntranceDeg       = 90f;   // shaft center angle (deg); 90 = planet top
        public static float CaveOpeningM      = 10f;   // shaft opening FULL width at the surface (m of arc)
        public static float CaveDepthM        = 50f;   // floor depth below the surface (m)
        public static float CaveTunnelHtM     = 5f;    // tunnel air-band height (m) (v0.11.49 default: 5m per user)
        public static float CaveTunnelLenM    = 150f;  // tunnel horizontal length (m of arc)
        // Angular floor so a tiny opening never vanishes below the mesh's
        // resolution. 0.0001f guards against a zero-width shaft while letting
        // the configured meters rule on every body (0.005f inflated a 10m
        // opening to 55m on a big body -- ratio clobbered meters).
        public static float MinShaftDeg       = 0.0001f;

        // Master switch. Set false to keep vanilla terrain.
        public static bool Enabled = true;

        // v0.11.78: 北纬30° 自生成"现实地形+洞穴"(TerrainGen/CaveSystem) 总开关.
        // 默认关闭: 用户反馈"地上都挖了", 现实地形会整圈挖空星球, 与手刻冲突.
        // 关 = InBand/HitsBand 恒 false + 高度场不加山形偏移, 视觉/碰撞全回原生.
        public static bool N30Enabled = false;

        // v0.11.56 ERASABLE-GRAPHIC: 行星是可擦图形, 笔刷=橡皮擦.
        // v0.11.57: 笔刷固定屏幕像素 (DigBrushPx), 缩放不变.
        // v0.11.63 PAINT-ERASER (用户理想模型): 笔刷 = 屏幕圆, 擦过 = 圆与星球
        // 圆盘交集区域整个消失 (视觉+碰撞). 深度由圆的几何自然决定 (圆中心深、
        // 边缘浅), 连"深度常量"都不存在 -- 画板橡皮擦没有"擦多深".
        public static float DigBrushPx = 50f;   // eraser radius on screen, in pixels

        // v0.11.34: collider friction (PhysicsMaterial2D). 15 会"焊死"火箭(推力被
        // 摩擦吃光); 1.0 像岩石, RocketStopper 负责法向止动, 摩擦只是切向辅助.
        public static float ColliderFriction = 1.0f;

        // v0.12.x DRAW-SCAN: 唯一的空腔扫描路径 (draw.html 一字移植版, 含扫描框自动扩大).
        // 概念映射: 盒子顶=地表, 笔画=挖洞, 红=自建碰撞体, 橙=原生地形.
        // 旧的 CAVITY-SCAN (ComputeCavityScan / UseCavityScan) 已彻底删除, 本路径是
        // 碰撞体需求的唯一来源.
        public static bool UseDrawScan = true;

        // v0.12 DONUT: 笔刷画圆挖成环形(annulus, 甜甜圈). 留 [r-tw,r+tw] 实心环,
        // 挖掉内腔(dist<r-tw)+外侧(dist>r+tw) 两段空气 -> 环有内壁+外壁=2 个自建
        // 碰撞体(像字母 O). 关=false 回退实心盘(隧道, 1 个自建). tw=环半厚(米).
        public static bool DigRingMode = true;
        public static double DigRingTW = 6.0;
    }

    public static class CaveCarver
    {
        // Patch the DynamicChunk constructor. After the game builds the solid
        // triangle-fan mesh we rebuild it with an interior cave carved out.
        public static void ApplyPatches(Harmony harmony)
        {
            Type dt = typeof(SFS.World.Terrain.DynamicTerrain);
            Type dc = dt.GetNestedType("DynamicChunk", BindingFlags.Public | BindingFlags.NonPublic);
            if (dc == null)
                throw new Exception("[VoxelCave] DynamicTerrain.DynamicChunk type not found");
            ConstructorInfo ctor = dc.GetConstructor(new[] { dt, dc, typeof(double), typeof(int) });
            if (ctor == null)
                throw new Exception("[VoxelCave] DynamicChunk constructor not found");

            harmony.Patch(
                ctor,
                postfix: new HarmonyMethod(typeof(CaveCarver).GetMethod(nameof(ChunkCtorPostfix)))
            );
            VCLog.Log("[CaveCarver] DynamicChunk patch applied");

            // Water_Rocket.FixedUpdate 只按海平面算浮力, 不知道地形: 海洋星球
            // 海底被 lowerTerrain 下陷 ~5000m, 洞里飞行器永远被判"水下" →
            // 看不见的水浮力/阻力/溅水. 进洞穴空腔时跳过整个 FixedUpdate.
            try
            {
                var wr = typeof(SFS.World.Drag.Water_Rocket);
                var wm = wr.GetMethod("FixedUpdate", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (wm != null)
                {
                    harmony.Patch(wm, prefix: new HarmonyMethod(typeof(CaveCarver).GetMethod(nameof(WaterRocketNoCavePrefix))));
                    VCLog.Log("[CaveCarver] Water_Rocket no-cave-water patch applied");
                }
                else
                    VCLog.Log("[CaveCarver] WARN Water_Rocket.FixedUpdate not found");
            }
            catch (Exception e) { VCLog.Log("[CaveCarver] Water_Rocket patch failed: " + e.Message); }

            // v0.11.60 北纬30°专属地形(山): TerrainSampler.GetTerrainSamples 是高度场
            // 唯一真源 (GetTerrainHeightAtAngle/GetTerrainPoints 全走它). Postfix 在
            // 返回数组上逐角度加 TerrainGen.OffsetAt, 山在视觉+碰撞+检测全链路一致.
            try
            {
                var ts = typeof(SFS.World.TerrainSampler);
                var tsm = ts.GetMethod("GetTerrainSamples", BindingFlags.Public | BindingFlags.Static);
                if (tsm != null)
                {
                    harmony.Patch(tsm, postfix: new HarmonyMethod(typeof(CaveCarver).GetMethod(nameof(TerrainSamplesPostfix))));
                    VCLog.Log("[CaveCarver] TerrainSampler.GetTerrainSamples patch applied");
                }
                else
                    VCLog.Log("[CaveCarver] WARN GetTerrainSamples not found");
            }
            catch (Exception e) { VCLog.Log("[CaveCarver] terrain-gen patch failed: " + e.Message); }
            // v0.12: 进世界即预热 —— 世界环境创建完成置标志, TickGeologyMode 下一帧
            // 预热当前行星洞穴带雕刻缓存 (不等贴近地表). 用 CreateEnvironments Postfix.
            try
            {
                Type we = typeof(SFS.World.WorldEnvironment);
                MethodInfo createEnv = we.GetMethod("CreateEnvironments", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (createEnv != null)
                {
                    harmony.Patch(createEnv, postfix: new HarmonyMethod(typeof(CaveCarver).GetMethod(nameof(WorldCreatedPostfix))));
                    VCLog.Log("[CaveCarver] WorldEnvironment.CreateEnvironments patch applied");
                }
                else
                    VCLog.Log("[CaveCarver] WARN WorldEnvironment.CreateEnvironments not found");
            }
            catch (Exception e) { VCLog.Log("[CaveCarver] world-created patch failed: " + e.Message); }
        }

        // 北纬30°专属地形: 高度场出口逐角度加山形偏移 (数组每次新建, 直接改安全).
        public static void TerrainSamplesPostfix(ref double[] __result, SFS.WorldBase.Planet a, double[] angles_Rad)
        {
            if (!CaveConfig.Enabled || !CaveConfig.N30Enabled || !TerrainGen.Active) return;   // v0.11.78 现实地形总开关
            try
            {
                var res = __result;
                if (res == null || angles_Rad == null) return;
                int n = Math.Min(res.Length, angles_Rad.Length);
                for (int i = 0; i < n; i++)
                {
                    double off = TerrainGen.OffsetAt(angles_Rad[i]);
                    if (off != 0.0) res[i] += off;
                }
            }
            catch { }
        }

        // Prefix on Water_Rocket.FixedUpdate: return false (skip buoyancy) while the
        // rocket is below the REAL terrain line in geology mode — that means it is
        // inside our cave air pocket (the only underground space reachable), where
        // water physics must not apply. Above the surface / inside the open sea it
        // still behaves exactly as vanilla (the sea is not "our cave").
        public static bool WaterRocketNoCavePrefix(SFS.World.Drag.Water_Rocket __instance)
        {
            try
            {
                if (!CaveConfig.Enabled || !sUnderground) return true;  // not in geology mode
                var r = __instance.rocket;
                if (r == null) return true;
                var loc = r.location.Value;
                if (loc == null) return true;
                double h = loc.GetTerrainHeight(false);   // <0 => below real terrain (incl. ocean sink)
                if (h < -1.0) return false;               // inside the cave air pocket → no water
            }
            catch { }
            return true;
        }

        // v0.12: WorldEnvironment.CreateEnvironments 完成 → 进世界即置预热标志.
        // chunk 构造 (ChunkCtorPostfix 填 sVanillaVerts) 紧随其后; TickGeologyMode
        // 检测到标志后预热当前行星洞穴带, 不等玩家贴近地表.
        static bool sPreWarmWorldLoad = false;
        static float sPreWarmWorldT = -1f;
        public static void WorldCreatedPostfix()
        {
            try { sPreWarmWorldLoad = true; sPreWarmWorldT = -1f; }
            catch { }
        }

        // Postfix on: DynamicChunk(DynamicTerrain owner, DynamicChunk parentChunk, double from, int LOD)
        public static void ChunkCtorPostfix(
            SFS.World.Terrain.DynamicTerrain owner,
            SFS.World.Terrain.DynamicTerrain.DynamicChunk parentChunk,
            double from,
            int LOD,
            SFS.World.Terrain.DynamicTerrain.DynamicChunk __instance)
        {
            if (!CaveConfig.Enabled && sDigs.Count == 0) return;
            EnsureGeologyAssets();   // build geo assets once (idempotent)
            try
            {
                SFS.World.Terrain.Chunk chunk = __instance.chunk;
                if (chunk == null) return;
                Mesh mesh = chunk.terrainMesh;
                if (mesh == null) return;
                // v0.11.45: remember this mesh's renderer (for the rock submesh
                // material) and its paired sea-plane mesh (for the ocean mask).
                if (chunk.terrainTransform != null)
                {
                    Renderer tr = chunk.terrainTransform.GetComponent<Renderer>();
                    if (tr != null) sTerrainRenderer[mesh] = tr;
                }
                if (chunk.waterMesh != null) CacheWater(mesh, chunk.waterMesh);
                // v0.11.61 FIX (生成按钮无用 / 地质模式坑全无 -- log showed
                // "RecarveMeshes meshes=0"): vanilla geometry was ONLY cached
                // inside CarveMesh, so on a never-carved planet sVanillaVerts
                // was EMPTY and RecarveMeshes iterated nothing -- generated
                // caves (CaveSystem bands) could never be applied. Cache every
                // spawned chunk UNCONDITIONALLY here; CarveMesh keeps its own
                // (idempotent) cache for late spawns.
                if (!sVanillaVerts.ContainsKey(mesh))
                {
                    sVanillaVerts[mesh] = (Vector3[])mesh.vertices.Clone();
                    sVanillaTris[mesh] = (int[])mesh.triangles.Clone();
                    sVanillaUV[mesh]  = (mesh.uv  != null) ? (Vector2[])mesh.uv.Clone()  : null;
                    sVanillaUV2[mesh] = (mesh.uv2 != null) ? (Vector2[])mesh.uv2.Clone() : null;
                    sVanillaUV3[mesh] = (mesh.uv3 != null) ? (Vector2[])mesh.uv3.Clone() : null;
                    sVanillaUV4[mesh] = (mesh.uv4 != null) ? (Vector2[])mesh.uv4.Clone() : null;
                    sVanillaUV5[mesh] = (mesh.uv5 != null) ? (Vector2[])mesh.uv5.Clone() : null;
                }
                // v0.11.48: cache the water renderer (hide/show in geology mode).
                // Chunk.cs: waterTransform = new GameObject("Water") child of
                // terrainTransform — grab by name, NOT by sharedMesh equality
                // (the mesh may be a per-chunk copy, so instance comparison
                // silently failed -> water mesh stayed visible = "海洋逻辑层还在").
                if (chunk.terrainTransform != null)
                {
                    var wt = chunk.terrainTransform.Find("Water");
                    Renderer wr = wt != null ? wt.GetComponent<Renderer>() : null;
                    if (wr != null) sWaterRenderer[mesh] = wr;
                }
                // Cache this chunk's angular span (from vanilla verts, before we
                // ever touch the mesh) so RecarveAll can filter by angle.
                CacheSpan(mesh);
                // v0.11.72: 缓存 mesh -> 星球. 反射 DynamicChunk.owner(私有)
                // -> DynamicTerrain.planet(私有, 反编译铁证). RecarveMeshesNear 的
                // spanFilter 只有角度没有星球标识 -> 35 星球缓存里所有"同角度"的
                // chunk 都被误重刻 (每次擦除 169 个 chunk 卡 37s).
                try
                {
                    var ownerF = typeof(SFS.World.Terrain.DynamicTerrain.DynamicChunk)
                        .GetField("owner", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    if (ownerF != null)
                    {
                        var dtOwner = ownerF.GetValue(__instance);
                        if (dtOwner != null)
                        {
                            var planetF = dtOwner.GetType().GetField("planet",
                                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                            if (planetF != null && planetF.GetValue(dtOwner) is SFS.WorldBase.Planet pl)
                                sMeshPlanet[mesh] = pl;
                        }
                    }
                }
                catch { }
                AngSpan sp = sSpan.ContainsKey(mesh) ? sSpan[mesh] : new AngSpan { from = 0, to = 0 };

                // P0-1 FIX: 跨星球过滤. sMeshPlanet 已在上方缓存; 仅当前活动星球的
                // chunk 参与挖刻/重刻/重采样. 否则其它天体的同角度 chunk 也会被
                // HitsDig (只看角度) 命中 -> 跨星球误挖 + sRadiusHint 被污染.
                var curP = CurrentPlanet();
                if (curP != null && sMeshPlanet.TryGetValue(mesh, out var mpl) && !ReferenceEquals(mpl, curP))
                    return;

                // P0-2 FIX: 半径走权威来源, 不再用 mesh 顶点距离 (LOD=0 崩坏).
                double H = SurfaceRadiusAt(sp);
                if (H > 1.0) sRadiusHint = H;
                // v0.11.53 FIX (橡皮擦: 挖掉的洞复活): newly spawned chunks only
                // tested the STATIC cave (sUnderground gate) -- a chunk rebuilt
                // after a dig (LOD switch / camera move / teleport) skipped the
                // dig overlay and the erased strip grew back. Dig (eraser) must
                // carve in ANY mode (v0.11.53), so test HitsDig too. The early
                // return above lets digs through even when Enabled is off, so
                // both paths agree with RecarveMeshes. v0.11.59: generated N30
                // bands behave like the static cave (need sUnderground).
                bool inCave = (CaveConfig.Enabled && sUnderground &&
                    (HitsCave(sp, H) || CaveSystem.HitsBand(sp.from, sp.to))) || HitsDig(sp);
                // v0.12: 游戏自带岩石 (GenerateRocks 生成于原生平滑表面) 在洞穴带/挖区会
                // 悬空/挡洞口. 雕刻前按单角精确判定隐藏它们 (SetActive 而非 Destroy:
                // SFS 的 rocks 列表/DisableChunk 遍历需要有效引用, 停用即可, 无假 null).
                if (chunk.terrainTransform != null)
                    HideRocksInCave(chunk.terrainTransform, H);
                bool carved = false;
                if (inCave) carved = CarveMesh(mesh);
                if (carved) { sCarved.Add(mesh); MaskWater(mesh); }
                ApplyModeToChunk(mesh);   // newly-spawned chunk adopts current mode (geo/native)

                // 只在带内 chunk 打日志 (带外静默, 出问题看 [Recarve] 诊断) -- 合并日志量
                if (inCave && VCLog.AllowChunkLog())
                    VCLog.Log($"[Ctor] spanDeg=[{NormDeg(sp.from):F1},{NormDeg(sp.to):F1}] H={H:F1} LOD={LOD} carved={carved}");
            }
            catch (Exception e)
            {
                // Never crash the game over a chunk. Keep the original mesh.
                Debug.LogException(e);
            }
        }

        // ---- Depth helpers (fraction-of-radius when <=1, else absolute) -------
        // Used by BOTH the visual mesh and the physics collider so the two stay
        // pixel-aligned. Centralizing here prevents the "collider doesn't match
        // the hole" drift we had before.
        // 尺寸全是绝对米(游戏单位~1m), 直接返回, 无半径比例.
        public static double DepthUnits(double H) => CaveConfig.CaveDepthM;
        public static double TunnelHeightUnits(double H) => CaveConfig.CaveTunnelHtM;
        public static double FloorRadius(double H)
        {
            double rF = H - DepthUnits(H);
            if (rF < 0.2 * H) rF = 0.2 * H;     // never dig into the core
            // 只防 no-op (洞底>=地表); 旧 0.98H 钳制会把 50m 深洞拖到 0.02H=6300m
            if (rF >= H) rF = H - 0.5;
            return rF;
        }
        // 海洋星球海底被下陷 ~5000m, 洞必须从海平面算, 面板深度才对得上 HUD.
        // 海洋角返回 planet.Radius, 陆地返回 0 (调用方保留真实地形半径).
        public static double OceanSeaLevelIfOcean(double angRad)
        {
            try
            {
                var p = WorldView.main.ViewLocation.planet;   // Location.planet is a direct Planet
                if (p == null || !p.data.hasWater) return 0.0;
                // clampToWater:true 把下陷海底钳到 0 -> true>false 即水下角
                double[] sea = GetHprof(true), nrm = GetHprof(false);
                if (sea != null && nrm != null)
                {
                    int idx = HprofIndex(angRad);
                    if (sea[idx] > nrm[idx]) return p.Radius;
                    return 0.0;
                }
                if (p.GetTerrainHeightAtAngle(angRad, true) > p.GetTerrainHeightAtAngle(angRad, false))
                    return p.Radius;
            }
            catch { }
            return 0.0;
        }
        // 精确地表半径 (chunk 顶点稀疏, 起伏星球上插值漂移数百米, 与检测/HUD 失配).
        // 所有 H 消费方统一走精确采样, 面板深度 == HUD 深度.
        // v0.12 S1: 改为 3600 点查表 (fallback 原逻辑).
        public static double SurfaceRadiusExact(double angRad)
        {
            try
            {
                var p = WorldView.main.ViewLocation.planet;
                if (p == null) return 0.0;
                double[] h = GetHprof(false);
                if (h != null) return p.Radius + h[HprofIndex(angRad)];
                return p.Radius + p.GetTerrainHeightAtAngle(angRad, false);
            }
            catch { return 0.0; }
        }
        // ---- S1: 视觉侧高度轮廓缓存 (3600 点, 0.1° 步长) ---------------------
        // 与 CaveCollider.sHprof 对齐; 一次性批量采样, 后续全部查表 O(1).
        static double[] GetHprof(bool sea)
        {
            var p = WorldView.main.ViewLocation.planet;
            if (p == null) return null;
            if (sVHprofPlanet != p || sVHprof == null)
            {
                sVHprofPlanet = p;
                sVHprof = null; sVHprofSea = null;
                try
                {
                    double[] angles = new double[3600];
                    for (int i = 0; i < 3600; i++) angles[i] = i * VHP_STEP_RAD;
                    sVHprof = p.GetTerrainHeightAtAngles(angles, false);
                    if (p.data.hasWater)
                        sVHprofSea = p.GetTerrainHeightAtAngles(angles, true);
                }
                catch { sVHprof = null; sVHprofSea = null; }
            }
            return sea ? sVHprofSea : sVHprof;
        }
        static int HprofIndex(double angRad)
        {
            int idx = (int)(NormRad(angRad) / VHP_STEP_RAD);
            if (idx >= 3600) idx = 3599;
            return idx;
        }
        public static double TunnelTopRadius(double H)
        {
            double rF = FloorRadius(H);
            double rT = rF + TunnelHeightUnits(H);
            // 旧 0.97H 钳制会把洞顶压到洞底之下 (区间重叠 -> 地道消失).
            // 只保证地道上方有最小覆岩, 绝不低于洞底.
            double minOver = 5.0;                          // m of rock above tunnel
            double maxRT = Math.Max(rF + 0.5, H - minOver);
            if (rT > maxRT) rT = maxRT;
            if (rT < rF + 0.5) rT = rF + 0.5;              // always a real opening
            return rT;
        }

        // ---- Live-edit support -----------------------------------------------
        static readonly Dictionary<Mesh, Vector3[]> sVanillaVerts = new Dictionary<Mesh, Vector3[]>();
        static readonly Dictionary<Mesh, int[]>     sVanillaTris  = new Dictionary<Mesh, int[]>();
        // v0.11.72: mesh -> 所属星球 (RecarveMeshesNear spanFilter 排除其他星球同角度 chunk)
        static readonly Dictionary<Mesh, SFS.WorldBase.Planet> sMeshPlanet = new Dictionary<Mesh, SFS.WorldBase.Planet>();
        // v0.11.31: vanilla UV channels, so the carved mesh can RECONSTRUCT the
        // native UV layout instead of writing garbage (uv=uv2=(angle,r), uv3=null)
        // that made cave areas recolor randomly. Layout from decompiled Chunk.cs:
        //   uv  : (angle-scroll x, 0) -- same column -> same x, y always 0
        //   uv2 : planet-texture projection, depends ONLY on direction
        //         ((point.normalized)*rot*(cutout*0.5)+(0.5,0.5)) -> interior verts
        //         on the same column reuse the surface column's uv2 EXACTLY
        //   uv3 : terrainPoints.otherData = (heightDiff/div, textureSample)
        //   uv4/uv5 : water (hasWater planets)
        static readonly Dictionary<Mesh, Vector2[]> sVanillaUV  = new Dictionary<Mesh, Vector2[]>();
        static readonly Dictionary<Mesh, Vector2[]> sVanillaUV2 = new Dictionary<Mesh, Vector2[]>();
        static readonly Dictionary<Mesh, Vector2[]> sVanillaUV3 = new Dictionary<Mesh, Vector2[]>();
        static readonly Dictionary<Mesh, Vector2[]> sVanillaUV4 = new Dictionary<Mesh, Vector2[]>();
        static readonly Dictionary<Mesh, Vector2[]> sVanillaUV5 = new Dictionary<Mesh, Vector2[]>();
        // Angular span [from,to] in radians, used to filter RecarveAll cheaply.
        static readonly Dictionary<Mesh, AngSpan>   sSpan         = new Dictionary<Mesh, AngSpan>();
        // Meshes that currently hold a carved cave (so we can reset them when
        // the window moves away or the mod is disabled).
        static readonly HashSet<Mesh>              sCarved       = new HashSet<Mesh>();
        // v0.12 提前加载: 雕刻结果缓存. 玩家贴近地表时预热(只计算不入 mesh),
        // 进入地下时 RecarveMeshes 命中缓存直接上传, 消除同步重刻卡顿.
        // dig 编辑/配置变更使版本号 ++ 失效, 上传前校验.
        class CarvedGeo
        {
            public Vector3[] verts;
            public int[] terrainTris, rockTris;
            public Vector2[] uv, uv2, uv3, uv4, uv5;
            public Vector3[] normals;   // v0.12: 预算法线/包围盒, 上传免 Recalculate
            public Bounds bounds;
            public int digVer, cfgVer;
        }
        static readonly Dictionary<Mesh, CarvedGeo> sCarvedGeo = new Dictionary<Mesh, CarvedGeo>();
        static int sDigVer = 0;    // dig 编辑 +1
        static int sCfgVer = 0;    // 配置变更 +1
        static double sLastPreWarm = -1.0;
        const double PREWARM_GAP_M = 60.0;   // 距地表 60m 内开始预热
        // v0.12: 地质 uv2 基线缓存. 顶点角度/深度只依赖位置(与 fadeT 无关),
        // 首次算一次, fade 每帧只做线性插值, 免每帧 Cos/Sin/Atan2/Sqrt.
        class GeoUVBase
        {
            public float[] cosHalf, sinHalf, depth;
        }
        static readonly Dictionary<Mesh, GeoUVBase> sGeoUVBase = new Dictionary<Mesh, GeoUVBase>();
        // per-terrain-mesh bookkeeping: renderer(材质), waterMesh(海洋遮罩), water 原样备份, 水渲染器(地质模式隐藏)
        static readonly Dictionary<Mesh, Renderer> sTerrainRenderer = new Dictionary<Mesh, Renderer>();
        static readonly Dictionary<Mesh, Mesh>     sWaterMesh       = new Dictionary<Mesh, Mesh>();
        static readonly Dictionary<Mesh, Vector3[]> sVanillaWaterV  = new Dictionary<Mesh, Vector3[]>();
        static readonly Dictionary<Mesh, int[]>     sVanillaWaterT  = new Dictionary<Mesh, int[]>();
        static readonly HashSet<Mesh>              sWaterMasked     = new HashSet<Mesh>();
        static readonly Dictionary<Mesh, Renderer>  sWaterRenderer   = new Dictionary<Mesh, Renderer>();
        // 洞穴内壁材质(子网格1): Sprites/Default + 1x1 贴图. v0.11.62 用户拍板:
        // "直接黑色, 有条件就半透明透明度的黑色盖在原本洞穴贴图" -> 纯黑 alpha 0.7
        // (半透明, 能透出洞穴结构层次); 双面由 EmitQuad 双绕序保证.
        // 别 new Material(null) -- 显式解析 shader, 兜底 InternalErrorShader.
        static Material sHoleMat = null;
        static Material GetHoleMat()
        {
            if (sHoleMat != null) return sHoleMat;
            Shader sh = Shader.Find("Sprites/Default");
            if (sh == null) sh = Shader.Find("Hidden/InternalErrorShader");
            sHoleMat = new Material(sh);
            Texture2D tex = new Texture2D(1, 1);
            tex.SetPixel(0, 0, Color.white);
            tex.Apply();
            sHoleMat.mainTexture = tex;
            sHoleMat.color = new Color(0f, 0f, 0f, 0.7f);
            return sHoleMat;
        }
        // Latest observed surface radius (any chunk) -- used by the panel to
        // convert meter widths to angular widths for digging.
        public static double sRadiusHint = 300000.0;
        // v0.12 S1: 视觉侧高度轮廓缓存 (对齐 CaveCollider.sHprof). GetTerrainHeightAtAngles
        // 批量采样 3600 点/0.1°, 之后 SurfaceRadiusExact/OceanSeaLevelIfOcean 全部 O(1) 查表,
        // 消除每次 new double[1]+Executor 重建. planet 切换时 ResetPlanetState 置空重建.
        const double VHP_STEP_RAD = Math.PI * 2.0 / 3600.0;
        static double[] sVHprof = null;      // GetTerrainHeightAtAngle(a, false)  陆地高度
        static double[] sVHprofSea = null;   // GetTerrainHeightAtAngle(a, true)   海平面钳制
        static SFS.WorldBase.Planet sVHprofPlanet = null;

        struct AngSpan { public double from, to; }

        // v0.12: 洞穴带/挖区内的游戏自带岩石隐藏 (GenerateRocks 基于原生平滑表面放置,
        // 雕刻后岩石悬空/挡洞口). 单角精确判定, 命中即 SetActive(false);
        // 用停用而非 Destroy: SFS 的 rocks 列表/EnableChunk 会遍历引用, 销毁=假 null 风险.
        static void HideRocksInCave(Transform t, double H)
        {
            try
            {
                if (t == null) return;
                for (int i = 0; i < t.childCount; i++)
                {
                    Transform rock = t.GetChild(i);
                    if (rock == null || rock.name == "Water") continue;
                    // 世界方向点 = localPosition + offset(=terrainTransform.localPosition)
                    double wx = rock.localPosition.x + t.localPosition.x;
                    double wy = rock.localPosition.y + t.localPosition.y;
                    double a = Math.Atan2(wy, wx);
                    if (a < 0) a += Math.PI * 2.0;
                    if (ColumnState(a, H) != ColState.Full || InAnyDig(a))
                        rock.gameObject.SetActive(false);
                }
            }
            catch { }
        }

        static void CacheSpan(Mesh mesh)
        {
            if (sSpan.ContainsKey(mesh)) return;
            var v = mesh.vertices;
            if (v == null || v.Length < 2) { sSpan[mesh] = new AngSpan { from = 0, to = 0 }; return; }
            Vector3 c = v[0];
            double minA = double.MaxValue, maxA = double.MinValue;
            for (int i = 1; i < v.Length; i++)
            {
                double a = Math.Atan2(v[i].y - c.y, v[i].x - c.x);
                if (a < 0) a += Math.PI * 2.0;
                if (a < minA) minA = a;
                if (a > maxA) maxA = a;
            }
            if (maxA < minA) { sSpan[mesh] = new AngSpan { from = 0, to = 0 }; return; }
            double step = (v.Length > 2) ? (maxA - minA) / (v.Length - 2) : 0.01;
            // v0.11.71 FIX (卡 12-42s 根因): 跨 0/2π 缝的 chunk (355°→5°) 顶点
            // 归一化后 minA≈5° maxA≈355°, 旧逻辑存成 350° 大跨度 -> 与任何角度
            // filter 相交 -> spanFilter 失效 -> 每次擦除全量重刻所有 chunk.
            // 跨缝 chunk 存 from>to 表示两段 [from,2π)+[0,to]; 同时 clamp to ≤2π
            // (旧 maxA+step 可溢出成 394° 病态 span).
            if (maxA - minA > Math.PI)
            {
                sSpan[mesh] = new AngSpan { from = maxA, to = Math.Min(minA + step, Math.PI * 2.0) };
            }
            else
            {
                sSpan[mesh] = new AngSpan { from = minA, to = Math.Min(maxA + step, Math.PI * 2.0) };
            }
        }

        // Re-carve ONLY the chunks that fall inside the current cave arc.
        // Cheap angle test (no mesh touching) on the rest, so dragging a slider
        // never re-uploads every chunk -- that was the "game hangs" bug.
        public static void RecarveAll()
        {
            RecarveMeshes();
            CaveCollider.RebuildColliderPaths(true);
        }

        // Mesh-only re-carve (cheap): the visual cut, driven by the dig hot path
        // so dragging stays realtime. The physics collider is rebuilt separately
        // on a throttle (DigAt) -- full collider rebuild (247 SetPath calls) is
        // the expensive part that was freezing the game while digging.
        public static void RecarveMeshes()
        {
            RecarveMeshes(false);
        }

        // v0.11.58 PERF (user: "每次进入地下模式，都要卡住1分钟"): skipAlreadyCarved
        // lets a MODE FLIP (SetUnderground) avoid re-carving chunks whose
        // geometry did not change. Dig applies in ANY mode, so dig-only chunks
        // were already carved while on the surface -- re-running CarveMesh on
        // every one of them (each up to thousands of densified columns) is what
        // froze the game for a minute on entry. With the flag, only chunks that
        // need the NEW static cave band (or are not carved yet) are rebuilt;
        // dig edits / config changes still go through the full path (default).
        // v0.12 forceCave: 预热模式 (忽略 sUnderground 强制判定静态洞穴带;
        // 只计算入 sCarvedGeo 缓存, 不提交 mesh —— 地表模式视觉不变).
        static void RecarveMeshes(bool skipAlreadyCarved, List<(double, double)> spanFilter = null, int maxVerts = 0, int maxChunks = 0, bool forceCave = false, bool preview = false)
        {
            VCLog.Log("[RecarveMeshes] START");
            // v0.11.64 PERF: spanFilter (dig 编辑热路径) 下只收集相交 chunk +
            // null 项, 不做全量 keys 快照 (编辑每 0.05s 一次, 全量快照每秒
            // 数千引用分配). null 清理在收集循环外做 (遍历 Keys 时 Remove 会炸).
            var meshes = new List<Mesh>();
            if (spanFilter == null)
            {
                meshes.AddRange(sVanillaVerts.Keys);
            }
            else
            {
                // v0.11.72: spanFilter 只有角度没有星球标识 -- 35 星球缓存里所有
                // "同角度"的 chunk 都会被命中 (每次擦除 169 chunk 卡 37s). 只保留
                // 当前活动星球的 chunk (sMeshPlanet 反射缓存).
                SFS.WorldBase.Planet cur = (WorldView.main != null && WorldView.main.ViewLocation != null)
                    ? WorldView.main.ViewLocation.planet : null;
                foreach (var kv in sVanillaVerts.Keys)
                {
                    if (kv == null) { meshes.Add(kv); continue; }
                    if (cur != null && sMeshPlanet.TryGetValue(kv, out var mp) && !ReferenceEquals(mp, cur)) continue;
                    // v0.11.73: 轻量重刻过滤 (拖拽中跳过高 LOD 大 chunk)
                    if (maxVerts > 0 && sVanillaVerts.TryGetValue(kv, out var vvL) && vvL.Length > maxVerts) continue;
                    sSpan.TryGetValue(kv, out AngSpan sp2);
                    if (SpanTouchesAny(sp2, spanFilter)) meshes.Add(kv);
                    // v0.12 forceCave 预热: 已缓存的 chunk 不再收集, 使每帧 maxChunks
                    // 批处理能推进到尚未预热的 chunk (否则集合 break 卡在前 8 个).
                    if (forceCave && sCarvedGeo.ContainsKey(kv)) { meshes.Remove(kv); continue; }
                    // v0.11.77: 实时预览只刻前 N 个 (拖拽中单 chunk 快速反馈)
                    if (maxChunks > 0 && meshes.Count >= maxChunks) break;
                }
            }
            int carves = 0;
            const int MAX_CARVES = 400; // hard safety net against any runaway

            foreach (var mesh in meshes)
            {
                if (mesh == null)
                {
                    sVanillaVerts.Remove(mesh); sVanillaTris.Remove(mesh);
                    sVanillaUV.Remove(mesh); sVanillaUV2.Remove(mesh); sVanillaUV3.Remove(mesh);
                    sVanillaUV4.Remove(mesh); sVanillaUV5.Remove(mesh);
                    sSpan.Remove(mesh); sCarved.Remove(mesh);
                    sCarvedGeo.Remove(mesh);   // v0.12 雕刻结果缓存随 mesh 清理
                    sGeoUVBase.Remove(mesh);   // v0.12 地质 uv2 基线缓存随 mesh 清理
                    // 补清其余 mesh-keyed 缓存, 否则 chunk 销毁(LOD切换)后泄漏
                    sTerrainRenderer.Remove(mesh); sWaterMesh.Remove(mesh);
                    sVanillaWaterV.Remove(mesh); sVanillaWaterT.Remove(mesh);
                    sWaterMasked.Remove(mesh); sWaterRenderer.Remove(mesh);
                    sMeshPlanet.Remove(mesh);
                    continue;
                }

                sSpan.TryGetValue(mesh, out AngSpan span);
                // (spanFilter 已在收集阶段过滤, 这里不再重复判断)
                double H = SurfaceRadiusAt(span);
                // v0.11.53 FIX (user: "检查橡皮擦问题"): the STATIC L-cave still
                // only shows underground (user: 地表模式要完全正常), but DIG
                // (eraser) carves in ANY mode -- digging on the surface must
                // work without entering the cave. Split the gate: static cave
                // needs sUnderground, dig doesn't. v0.11.59: generated N30
                // cave bands are static-cave-like (need sUnderground).
                bool inCave = (sUnderground && CaveConfig.Enabled &&
                    (HitsCave(span, H) || CaveSystem.HitsBand(span.from, span.to))) || HitsDig(span);

                if (!inCave)
                {
                    if (sCarved.Contains(mesh))
                    {
                        try
                        {
                            mesh.vertices = sVanillaVerts[mesh];
                            mesh.triangles = sVanillaTris[mesh];
                            RestoreVanillaUV(mesh);
                            RestoreTerrainMaterial(mesh);
                        }
                        catch (Exception e) { Debug.LogException(e); }
                        sCarved.Remove(mesh);
                    }
                    // unmask the sea-plane if it was masked (restores vanilla)
                    if (sWaterMasked.Contains(mesh)) MaskWater(mesh);
                    continue;
                }

                // v0.11.58: mode-flip skip -- already carved AND outside the
                // static cave band -> geometry unchanged (dig-only chunk).
                // v0.11.59: generated N30 bands are also static (need re-carve
                // on mode flip), so they are excluded from the skip.
                if (skipAlreadyCarved && sCarved.Contains(mesh) &&
                    !HitsCave(span, H) && !CaveSystem.HitsBand(span.from, span.to))
                    continue;

                if (carves >= MAX_CARVES) { Debug.LogWarning("[VoxelCave] carve cap reached"); continue; }
                // v0.11.65: 只对"真雕刻"计数/加集合 (CarveMesh 返回 false = 无洞保持
                // vanilla) -- 旧无条件 carves++/sCarved.Add 让 sCarved 混入假雕刻,
                // 计数失真且污染 skip 判定. 假雕刻但有水遮罩残留的补 unmask.
                try
                {
                    bool carved;
                    if (forceCave)
                    {
                        // v0.12 预热: 只计算入 sCarvedGeo 缓存, 不提交 mesh (地表视觉不变)
                        if (!sCarvedGeo.ContainsKey(mesh)) CarveMesh(mesh, dryRun: true);
                        carved = false;
                    }
                    else if (sCarvedGeo.TryGetValue(mesh, out CarvedGeo geo) && UploadCarvedGeo(mesh, geo))
                    {
                        // v0.12 提前加载: 缓存命中直接上传, 免重算
                        carved = true;
                    }
                    else
                    {
                        carved = CarveMesh(mesh);
                    }
                    if (carved) { carves++; sCarved.Add(mesh); MaskWater(mesh); }
                    else if (sWaterMasked.Contains(mesh)) MaskWater(mesh);
                }
                catch (Exception e) { Debug.LogException(e); }
            }

            VCLog.Log($"[RecarveMeshes] meshes={meshes.Count} carves={carves} carvedSet={sCarved.Count}");
            // v0.11.49 (备战: carves=14 on a 0.0009° cave band is impossible):
            // always log WHY each cached chunk hits the cave/dig test (throttled),
            // so we can see cross-planet cache pollution (625m/28.6km/315km
            // chunks coexisting in sVanillaVerts) or a broken ColumnState.
            if (sUnderground && Time.time - sLastDiag > 2f)
            {
                sLastDiag = Time.time;
                int shown = 0;
                foreach (var mesh in meshes)
                {
                    if (shown >= 8) break;
                    sSpan.TryGetValue(mesh, out AngSpan sp);
                    double H = 0.0;
                    if (sVanillaVerts.TryGetValue(mesh, out Vector3[] vv1) && vv1.Length > 1) H = SurfaceRadiusAt(sp);
                    double aMid = (sp.from + sp.to) * 0.5;
                    string cs = "";
                    for (int k = 0; k < 4; k++)
                    {
                        double a = sp.from + (sp.to - sp.from) * k / 3.0;
                        cs += (ColumnState(a, H) == ColState.Full ? "." : (ColumnState(a, H) == ColState.Shaft ? "S" : "T"));
                    }
                    VCLog.Log($"[Recarve] span=[{sp.from * 180.0 / Math.PI:F0},{sp.to * 180.0 / Math.PI:F0}]deg H={H:F0} states={cs} hitCave={HitsCave(sp, H)} hitDig={HitsDig(sp)}");
                    shown++;
                }
            }
            // v0.11.48: while underground, re-apply the depth-encoding uv2 so a
            // re-carve (cave window move / dig) doesn't reset it to direction-only.
            if (sUnderground) ApplyGeologyUV2All();
            VCLog.Flush();
        }

        // ---- ROCK CROSS-SECTION + OCEAN MASK helpers (v0.11.45) --------------

        // Reset a carved terrain mesh back to a single submesh with the original
        // (SFS) terrain material -- called when the cave moves away so we don't
        // leave a 2-material mesh or a rock-tinted surface behind.
        static void RestoreTerrainMaterial(Mesh mesh)
        {
            try
            {
                if (sTerrainRenderer.TryGetValue(mesh, out Renderer r) && r != null)
                {
                    Material terr = (r.materials != null && r.materials.Length > 0) ? r.materials[0] : r.material;
                    r.materials = new Material[] { terr };
                }
                mesh.subMeshCount = 1;
            }
            catch (Exception e) { Debug.LogException(e); }
        }

        // v0.11.47: restore the cached vanilla UV channels when a chunk is
        // un-carved (cave window moves away / mod disabled). Carved meshes carry
        // a RE-ORDERED, longer UV array (built for the expanded vertex layout);
        // if we only swap vertices/triangles back to vanilla we leave the old UV
        // array behind -> vanilla verts sample wrong coords -> surface texture
        // garbles. Length match is guaranteed because sVanillaUV* were cloned from
        // the same vanilla mesh we restore to.
        static void RestoreVanillaUV(Mesh mesh)
        {
            try
            {
                if (sVanillaUV.TryGetValue(mesh, out var u) && u != null) mesh.uv = u;
                if (sVanillaUV2.TryGetValue(mesh, out var u2) && u2 != null) mesh.uv2 = u2;
                if (sVanillaUV3.TryGetValue(mesh, out var u3) && u3 != null) mesh.uv3 = u3;
                if (sVanillaUV4.TryGetValue(mesh, out var u4) && u4 != null) mesh.uv4 = u4;
                if (sVanillaUV5.TryGetValue(mesh, out var u5) && u5 != null) mesh.uv5 = u5;
                mesh.RecalculateNormals();
                mesh.RecalculateBounds();
            }
            catch (Exception e) { Debug.LogException(e); }
        }

        // ===================================================================
        // v0.11.48 GEOLOGY MODE -- state-driven surface / underground
        // Player BELOW the terrain line -> 整球切到生成的地质剖面贴图 + 洞穴可见.
        // Player ABOVE -> 全原生. 全局模式标志; 几何/材质只在模式翻转时重刷.
        // ===================================================================
        static bool sUnderground = false;
        public static bool sForceGeo = false;          // panel debug override
        static bool sLastEnabled = true;
        static Material sGeoMat = null;          // geology material (native shader + geology tex)
        static Texture2D sGeoTex = null;
        static readonly Dictionary<Renderer, Material> sNativeMat = new Dictionary<Renderer, Material>();
        const double GEO_HYST_M = 8.0;           // hysteresis dead-band at the surface line (m)
        static MethodInfo sGetTerrainH = null;   // reflected Planet.GetTerrainHeightAtAngle
        static float sLastGapLog = -10f;         // throttled diagnostic logging
        static float sLastDiag = -10f;           // throttled [Recarve] span-state diag
        // 进地下时 uv2 深度从 1(地表) 渐变到真深度 ~0.4s, 星球"展开"成剖面而非硬切.
        static float sFadeT = 1f;
        static bool sFading = false;
        const float GEO_FADE_TIME = 0.4f;

        public static bool IsUnderground { get { return sUnderground; } }

        // 捕获(一次) chunk 原始地形材质, 离开地质模式时恢复. SFS 生成时赋原生材质.
        static Material GetNativeMat(Renderer r)
        {
            if (r == null) return null;
            if (sNativeMat.TryGetValue(r, out Material m) && m != null) return m;
            try
            {
                Material nat = (r.materials != null && r.materials.Length > 0) ? r.materials[0] : r.material;
                if (nat != null) sNativeMat[r] = nat;
                return nat;
            }
            catch { return null; }
        }

        // 程序化生成地质剖面贴图: 同心层(内核/外核/地幔/地壳), 贴图半径=行星深度
        // (中心=内核, 边缘=地壳), 通过重映射的 uv2 (方向*深度) 采样.
        static Texture2D MakeGeologyTexture(int size)
        {
            // v0.11.52 PERF: 上限 2048 + SetPixels 批量上传 (旧 SetPixel 单点循环 ~16.7M 次卡顿)
            size = Mathf.Clamp(size, 256, 2048);
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            // depth fraction [0,1] where each layer's outer boundary sits
            float[] bounds = { 0.19f, 0.55f, 0.97f, 1.01f }; // innerCore / outerCore / mantle / crust
            Color[] cols =
            {
                new Color(0.96f, 0.86f, 0.38f), // inner core: solid Fe-Ni, golden
                new Color(0.92f, 0.52f, 0.16f), // outer core: liquid Fe-Ni, orange
                new Color(0.52f, 0.20f, 0.11f), // mantle: dark red magma rock
                new Color(0.64f, 0.54f, 0.42f), // crust: brown-tan rock
            };
            float cx = size * 0.5f, cy = size * 0.5f;
            float half = size * 0.5f;
            var pixels = new Color[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = x - cx, dy = y - cy;
                    float d = Mathf.Sqrt(dx * dx + dy * dy) / half; // 0 center .. 1 rim
                    if (d > 1f) d = 1f;
                    int layer = cols.Length - 1;
                    for (int i = 0; i < bounds.Length; i++) { if (d <= bounds[i]) { layer = i; break; } }
                    Color col = cols[layer];
                    // visible smooth transition at each layer boundary: ~6% of
                    // radius blended with a smoothstep, so layers grade into
                    // each other instead of a hard pixel edge.
                    float band = 0.06f;
                    for (int i = 1; i < bounds.Length; i++)
                    {
                        float b = bounds[i - 1];
                        float lo = b - band * 0.5f, hi = b + band * 0.5f;
                        if (d >= lo && d <= hi)
                        {
                            float t = Mathf.Clamp01((d - lo) / (hi - lo));
                            t = t * t * (3f - 2f * t); // smoothstep
                            col = Color.Lerp(cols[i - 1], cols[i], t);
                            break;
                        }
                    }
                    // low-res grain so it looks like rock, not flat paint
                    int hx = (int)(dx * 0.08f), hy = (int)(dy * 0.08f);
                    int hsh = (hx * 374761393 + hy * 668265263);
                    hsh = (hsh ^ (hsh >> 13)) * 1274126177;
                    hsh = (hsh ^ (hsh >> 16)) & 0x7fffffff;
                    float n = (hsh % 1000) / 1000f;
                    float g = 0.90f + 0.18f * n;
                    pixels[y * size + x] = new Color(col.r * g, col.g * g, col.b * g, 1f);
                }
            }
            tex.SetPixels(pixels);
            tex.Apply();
            return tex;
        }

        // GEOLOGY UV2: 重映射 chunk 的 uv2, 使地质贴图的半径=行星深度(0 核心..1 地表).
        // 原生 uv2 只含方向(固定环), 不重映射则同心贴图显示为一条平带.
        // 位置用 verts[i]-verts[0] (fan 核心) 而非 transform.localPosition --
        // 每星球有 2 个 DynamicTerrain(世界/地图), chunk transform 偏移语义不同,
        // 用 transform 会出"花瓣"错位. 深度按本 chunk 表面半径归一化.
        static void ApplyGeologyUV2(Mesh mesh)
        {
            try
            {
                // 地质 uv2 无星球纹理旋转(texRot), 原生 shader 采样带旋转: 若未雕刻的
                // mesh 也贴了地质 uv2 再切回原生材质, 整球贴图会"右偏". 在首次污染前
                // 缓存原生 UV, 让 SetUnderground(false) 能还原每个 mesh.
                if (!sVanillaUV2.ContainsKey(mesh))
                {
                    sVanillaUV[mesh]  = (mesh.uv  != null) ? (Vector2[])mesh.uv.Clone()  : null;
                    sVanillaUV2[mesh] = (mesh.uv2 != null) ? (Vector2[])mesh.uv2.Clone() : null;
                    sVanillaUV3[mesh] = (mesh.uv3 != null) ? (Vector2[])mesh.uv3.Clone() : null;
                    sVanillaUV4[mesh] = (mesh.uv4 != null) ? (Vector2[])mesh.uv4.Clone() : null;
                    sVanillaUV5[mesh] = (mesh.uv5 != null) ? (Vector2[])mesh.uv5.Clone() : null;
                }
                if (!sTerrainRenderer.TryGetValue(mesh, out Renderer r) || r == null) return;
                Vector3[] verts = mesh.vertices;
                if (verts == null || verts.Length == 0) return;
                Vector3 core = verts[0];                                   // fan center
                AngSpan spC = sSpan.ContainsKey(mesh) ? sSpan[mesh] : new AngSpan { from = 0, to = 0 };
                double num = SurfaceRadiusAt(spC);                         // 权威地表半径 (含地形)
                if (num < 1.0) num = 300000.0;
                Vector2[] uv0 = new Vector2[verts.Length];
                Vector2[] uv2 = new Vector2[verts.Length];
                // v0.12: 地质 uv2 基线缓存 —— 顶点角度/深度只依赖位置(与 fadeT 无关),
                // 首次算一次存 sGeoUVBase, fade 期间每帧只做线性插值 (无三角函数).
                // 顶点数变化(雕刻/上传)时 Length 不匹配 → 自动重算自愈.
                if (sGeoUVBase.TryGetValue(mesh, out var gb) && gb.depth.Length == verts.Length)
                {
                    for (int i = 0; i < verts.Length; i++)
                    {
                        // v0.11.48 fade-in: depth 1 -> true depth over GEO_FADE_TIME,
                        // surface look (crust ring) smoothly unfolds into the full cross-section.
                        float de = 1f + (gb.depth[i] - 1f) * sFadeT;
                        Vector2 u = new Vector2(gb.cosHalf[i] * de + 0.5f, gb.sinHalf[i] * de + 0.5f);
                        uv0[i] = u; uv2[i] = u;
                    }
                }
                else
                {
                    gb = new GeoUVBase();
                    gb.cosHalf = new float[verts.Length];
                    gb.sinHalf = new float[verts.Length];
                    gb.depth = new float[verts.Length];
                    for (int i = 0; i < verts.Length; i++)
                    {
                        Vector3 w = verts[i] - core;                       // planet-local
                        double rr = Math.Sqrt(w.x * w.x + w.y * w.y);
                        double ang = Math.Atan2(w.y, w.x);
                        float depth = (float)(rr / num);
                        if (depth > 1f) depth = 1f;
                        if (depth < 0f) depth = 0f;
                        float de = 1f + (depth - 1f) * sFadeT;
                        Vector2 u = new Vector2((float)Math.Cos(ang) * de * 0.5f + 0.5f,
                                                (float)Math.Sin(ang) * de * 0.5f + 0.5f);
                        // uv channel 0 is what Sprites/Default samples (the geology
                        // material no longer uses the SFS terrain shader / uv2)
                        uv0[i] = u; uv2[i] = u;
                        gb.cosHalf[i] = (float)Math.Cos(ang) * 0.5f;
                        gb.sinHalf[i] = (float)Math.Sin(ang) * 0.5f;
                        gb.depth[i] = depth;
                    }
                    sGeoUVBase[mesh] = gb;
                }
                mesh.uv = uv0;
                mesh.uv2 = uv2;
            }
            catch { }
        }

        static void ApplyGeologyUV2All()
        {
            foreach (var kv in sTerrainRenderer) ApplyGeologyUV2(kv.Key);
        }

        // Clone a NATIVE terrain material (keeps SFS's terrain shader that
        // samples the planet texture via uv2) and only swap its texture to our
        // generated geology image.
        static void EnsureGeologyAssets()
        {
            if (sGeoMat != null) return;
            try
            {
                Material native = null;
                foreach (var kv in sTerrainRenderer)
                {
                    var r = kv.Value;
                    if (r != null && r.materials != null && r.materials.Length > 0) { native = r.materials[0]; break; }
                }
                // v0.11.48 FIX (petals): NO Sprites/Default fallback. If no real
                // terrain chunk has spawned yet, keep sGeoMat null and retry on
                // the next refresh — the fallback shader samples uv (channel 0,
                // angle-scroll, y=0) instead of uv2, which renders the geology
                // texture as a row of repeated slivers = the "petal flower".
                if (native == null)
                {
                    VCLog.Log("[Geo] waiting for first terrain chunk to build geology material");
                    return;
                }
                // Match the NATIVE planet texture resolution (_PlanetTexture,
                // verified in Planet.CreateTerrainMaterial) so the geology
                // cross-section has comparable pixel density. Square disc, so
                // use the native width (clamped to a sane range).
                int size = 512, ptW = 0, ptH = 0;
                try
                {
                    Texture pt = native.GetTexture("_PlanetTexture");
                    if (pt == null) pt = native.mainTexture;
                    if (pt != null) { ptW = pt.width; ptH = pt.height; size = Mathf.Clamp(pt.width, 256, 4096); }
                }
                catch { }
                sGeoTex = MakeGeologyTexture(size);
                // 地质材质必须用 Sprites/Default: SFS 地形 shader 的海洋逻辑
                // (_OceanTex + maskGradient) 无法用单色贴图中和(黑=全弃, 白=全海).
                // Sprites/Default 无海洋逻辑, 地质贴图从 uv0 采样(ApplyGeologyUV2 同映射).
                var spr = Shader.Find("Sprites/Default");
                if (spr == null) spr = Shader.Find("Hidden/InternalErrorShader");
                sGeoMat = new Material(spr);
                sGeoMat.mainTexture = sGeoTex;
                VCLog.Log($"[Geo] geology texture {size}x{size} (Sprites/Default, native _PlanetTexture {ptW}x{ptH})");
            }
            catch (Exception e) { VCLog.Log("[Geo] asset build failed: " + e.Message); }
        }

        // The single authority for chunk materials. Keeps carve/un-carve and
        // mode perfectly in sync.
        static void RefreshAllMaterials()
        {
            try
            {
                EnsureGeologyAssets();
                foreach (var kv in sTerrainRenderer)
                {
                    Renderer r = kv.Value;
                    if (r == null) continue;
                    Mesh m = kv.Key;
                    if (sUnderground && sGeoMat != null)
                    {
                        Material baseMat = sGeoMat;
                        r.materials = sCarved.Contains(m)
                            ? new Material[] { baseMat, GetHoleMat() }
                            : new Material[] { baseMat };
                    }
                    else
                    {
                        Material nat = GetNativeMat(r);
                        r.materials = (nat != null) ? new Material[] { nat } : new Material[] { sGeoMat };
                    }
                }
                // v0.11.48: hide/show water mesh in geology mode (ocean overlay)
                foreach (var kv in sWaterRenderer)
                {
                    if (kv.Value != null) kv.Value.enabled = !sUnderground;
                }
            }
            catch (Exception e) { VCLog.Log("[Geo] refresh failed: " + e.Message); }
        }

        // Apply the current mode to one freshly-spawned chunk (so chunks that
        // appear while underground immediately show geology).
        static void ApplyModeToChunk(Mesh mesh)
        {
            try
            {
                if (!sTerrainRenderer.TryGetValue(mesh, out Renderer r) || r == null) return;
                GetNativeMat(r);
                if (sUnderground && sGeoMat != null)
                    r.materials = sCarved.Contains(mesh)
                        ? new Material[] { sGeoMat, GetHoleMat() }
                        : new Material[] { sGeoMat };
                else
                {
                    Material nat = GetNativeMat(r);
                    r.materials = (nat != null) ? new Material[] { nat } : new Material[] { sGeoMat };
                }
                // v0.11.48: newly spawned chunk's water renderer follows current mode
                if (sWaterRenderer.TryGetValue(mesh, out Renderer wr) && wr != null)
                    wr.enabled = !sUnderground;
                // v0.11.48: depth-encoding uv2 for the geology texture (underground)
                if (sUnderground) ApplyGeologyUV2(mesh);
            }
            catch { }
        }

        // 还原所有缓存过的 mesh 的原生 UV (无论是否雕刻): RecarveMeshes 只还原
        // sCarved; 只贴过地质 uv2 的 mesh 若带着无旋转的 uv2 穿原生材质, 整球贴图右偏.
        static void RestoreAllVanillaUV()
        {
            foreach (var mesh in new List<Mesh>(sVanillaUV2.Keys))
                if (mesh != null) RestoreVanillaUV(mesh);
        }

        static void SetUnderground(bool below)
        {
            if (below == sUnderground) return;
            sUnderground = below;
            EnsureGeologyAssets();
            // PERF: 模式翻转跳过已雕刻的 dig-only chunk (dig 任何模式生效, 几何没变)
            RecarveMeshes(skipAlreadyCarved: true);
            RefreshAllMaterials();    // whole-planet material swap
            RefreshAtmosphereHidden();   // 地质模式隐藏大气贴图
            if (!below) RestoreAllVanillaUV();   // 离开地下: 还原原生 uv/uv2 (地质重映射无 texRot)
            // 进地下: uv2 深度从地表渐变展开到真深度 (GEO_FADE_TIME)
            if (below && sGeoMat != null)
            {
                sFadeT = 0f;
                sFading = true;
                ApplyGeologyUV2All();   // apply the t=0 (all-surface) uv2 now
            }
            else
            {
                sFadeT = 1f;
                sFading = false;
            }
            VCLog.Log("[Geo] mode -> " + (below ? "UNDERGROUND (geology + cave)" : "SURFACE (native)"));
        }

        // ---- detection (per-frame, cheap) ----
        // 地质模式禁用大气贴图 (比海洋遮罩高一级): Atmosphere 组件挂 "星球名+Atmosphere"
        // GameObject (世界/地图视图各一份). 地下整体隐藏, 回地表还原; 3s 重扫补新星球.
        static List<GameObject> sAtmosGOs = new List<GameObject>();
        static float sAtmosScan = -1f;
        static void RefreshAtmosphereHidden()
        {
            // v0.12: 大气始终保留 (用户反馈地下模式/橡皮擦时大气消失很别扭).
            // 原设计 hide=sUnderground 会在地表+挖洞(sForceGeo)时藏掉大气.
            // 保留大气: 进地下也能看到星球大气层, 不再闪断.
        }

        static double ToDouble(object o)
        {
            if (o == null) return 0;
            if (o is double d) return d;
            if (o is float f) return f;
            try { return Convert.ToDouble(o); } catch { return 0; }
        }

        static object FieldOrProp(object o, string name)
        {
            if (o == null) return null;
            var t = o.GetType();
            var f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (f != null) return f.GetValue(o);
            var p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (p != null) return p.GetValue(o);
            return null;
        }

        // Type.GetType(bareName) only searches THIS assembly + mscorlib, so SFS
        // types (Assembly-CSharp) come back null — that's why detection never
        // ran (log: pc=N wv=N). Scan every loaded assembly instead.
        static Type GetSfsType(string fullName)
        {
            var t = Type.GetType(fullName);
            if (t != null) return t;
            try
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    t = asm.GetType(fullName);
                    if (t != null) return t;
                }
            }
            catch { }
            return null;
        }

        // ViewLocation.planet may be a Variable<Planet> wrapper -> unwrap.
        static object UnwrapPlanet(object vloc)
        {
            object pl = FieldOrProp(vloc, "planet");
            if (pl != null)
            {
                if (pl.GetType().FullName != null && pl.GetType().FullName.Contains("Planet")) return pl;
                var vp = pl.GetType().GetProperty("Value", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (vp != null) { object v = vp.GetValue(pl); if (v != null && v.GetType().FullName.Contains("Planet")) return v; }
            }
            return null;
        }

        static double SurfaceRadius(object planet, double angle)
        {
            try
            {
                if (sGetTerrainH == null)
                {
                    var t = planet.GetType();
                    sGetTerrainH = t.GetMethod("GetTerrainHeightAtAngle",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null,
                        new Type[] { typeof(double), typeof(bool) }, null);
                }
                double h = 0;
                if (sGetTerrainH != null) { object hr = sGetTerrainH.Invoke(planet, new object[] { angle, false }); h = ToDouble(hr); }
                double radius = 300000.0;
                var rf = planet.GetType().GetField("Radius", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (rf != null) radius = ToDouble(rf.GetValue(planet));
                else
                {
                    var rp = planet.GetType().GetProperty("Radius", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (rp != null) radius = ToDouble(rp.GetValue(planet));
                }
                return radius + h;
            }
            catch { return double.NaN; }
        }

        // >0 = 玩家低于地形线; NaN = 检测不可用(调用方保持当前模式).
        // 直接类型引用 (TargetTrackerMod 验证于 SFS 1.5): Location.GetTerrainHeight
        // (clampToWater:FALSE) 返回含海洋 lowerTerrain 下陷的真实地形线, 与视觉
        // mesh/碰撞一致. TRUE 会把水下采样钳到海平面 -> 海底会被误判"地下".
        // 兜底: WorldView.main.ViewLocation.
        static double SurfaceGap()
        {
            try
            {
                Location loc = null;
                try
                {
                    // Player_Local 是 Obs<T>: 别比较 wrapper(obsolete-error), 直接取 .Value
                    var pc = PlayerController.main;
                    if (pc != null)
                    {
                        var p = pc.player.Value;
                        if (p != null) loc = p.location.Value;
                    }
                }
                catch { }
                if (loc == null)
                {
                    try { if (WorldView.main != null) loc = WorldView.main.ViewLocation; } catch { }
                }
                if (loc == null) return double.NaN;
                double th = loc.GetTerrainHeight(false);
                return -th;   // >0 => below the terrain surface line
            }
            catch { return double.NaN; }
        }

        // v0.11.48 FIX (面板参数不一致): the panel sliders write CaveConfig.*
        // directly and NEVER trigger a rebuild (RecarveAll was only called by
        // the Apply button / undo / clear). So dragging a slider changed the
        // numbers but the cave geometry+collider stayed stale. Poll the config
        // every frame here and rebuild (throttled 0.3s — the collider rebuild
        // is heavy) whenever anything changed.
        static float sLastCfgChecksum = float.MinValue;
        static float sLastCfgApply = -1f;
        static void CheckConfigChanged()
        {
            try
            {
                float cs = CaveConfig.EntranceDeg
                    + CaveConfig.CaveOpeningM * 1000f
                    + CaveConfig.CaveDepthM * 100f
                    + CaveConfig.CaveTunnelHtM * 10f
                    + CaveConfig.CaveTunnelLenM
                    + CaveConfig.DigBrushPx * 0.01f
                    + (CaveConfig.Enabled ? 0.5f : 0f);
                if (cs != sLastCfgChecksum)
                {
                    sLastCfgChecksum = cs;
                    if (Time.time - sLastCfgApply > 0.3f)
                    {
                        sLastCfgApply = Time.time;
                        sCfgVer++;   // v0.12 配置变更 → 雕刻结果缓存失效
                        VCLog.Log("[Panel] config changed -> rebuild");
                        RecarveAll();
                    }
                }
            }
            catch { }
        }

        // 跨星球污染: 多天体共存时 (625m/28.6km/315km chunk 全在缓存里), sPlanet 被
        // 最后 AddChunks 的星球捕获, 洞穴按错误半径建 -> "深度完全对不上".
        // 每帧检测活动星球, 切换时清空全部跨星球状态.
        static Planet sActivePlanet = null;
        static void CheckPlanetChanged()
        {
            try
            {
                var p = WorldView.main.ViewLocation.planet;
                if (p == null) return;
                if (!ReferenceEquals(sActivePlanet, p))
                {
                    string cn = "?";
                    try { object c = FieldOrProp(p, "codeName"); if (c != null) cn = c.ToString(); } catch { }
                    VCLog.Log($"[Geo] planet -> {cn} R={p.Radius:F0} (reset cross-planet caches)");
                    sActivePlanet = p;
                    ResetPlanetState();
                    SetUnderground(sUnderground);   // re-apply mode on the fresh state
                }
            }
            catch { }
        }

        static void ResetPlanetState()
        {
            try
            {
                sVanillaVerts.Clear(); sVanillaTris.Clear();
                sVanillaUV.Clear(); sVanillaUV2.Clear(); sVanillaUV3.Clear();
                sVanillaUV4.Clear(); sVanillaUV5.Clear();
                sSpan.Clear(); sCarved.Clear();
                sCarvedGeo.Clear();   // v0.12 雕刻结果缓存随星球清
                sGeoUVBase.Clear();   // v0.12 地质 uv2 基线缓存随星球清
                sTerrainRenderer.Clear(); sWaterMesh.Clear();
                sVanillaWaterV.Clear(); sVanillaWaterT.Clear();
                sWaterMasked.Clear(); sWaterRenderer.Clear();
                sNativeMat.Clear();   // Renderer-keyed, 换星球整体清
                sMeshPlanet.Clear();  // v0.11.72
                lock (sDigLock) sDigs.Clear();
                sDigRanges = new List<(double, double)>();   // COW 替换而非就地 Clear (并行 reader 安全)
                sDigRangesDirty = true;
                sRadiusHint = 300000.0;
                sVHprof = null; sVHprofSea = null; sVHprofPlanet = null;   // v0.12 S1 高度缓存随星球清
                sGeoMat = null; sGeoTex = null; sHoleMat = null;
                sAtmosGOs.Clear(); sAtmosScan = -1f;   // 换星球重扫大气 GO
                CaveCollider.ResetPlanetState();
                VCLog.Log("[Geo] cross-planet caches reset");
            }
            catch (Exception e) { VCLog.Log("[Geo] ResetPlanetState err: " + e.Message); }
        }

        // Called every frame from CavePanel.Update().
        public static void TickGeologyMode()
        {
            try
            {
                CheckPlanetChanged();   // 换星球清缓存
                // v0.11.74: 周期性清理 fake-null mesh 缓存 -- LOD 切换/相机移动
                // 频繁销毁 chunk, 字典引用悬挂 (Unity fake null), 顶点/UV 数组克隆
                // 永久泄漏 -> 长跑堆膨胀 5GB + 频繁 full GC 卡顿 (用户: "泄露?!
                // 很可能是这个干的"). 只有 RecarveMeshes 跑时才清, 静态场景不跑就累积.
                if (Time.time - sLastCacheClean > 5f)
                {
                    sLastCacheClean = Time.time;
                    CleanupCachedMeshes();
                }
                CheckConfigChanged();   // 面板滑块实时生效
                RefreshAtmosphereHidden();
                // Re-apply if Enable toggled while already in a mode.
                if (CaveConfig.Enabled != sLastEnabled)
                {
                    sLastEnabled = CaveConfig.Enabled;
                    SetUnderground(sUnderground);
                }
                // v0.12 A: 松手分批处理队列 (每帧一批, 视觉先补齐)
                if (sFlushBatchActive) { ProcessFlushBatch(); }
                // v0.12 视觉优先: 碰撞延后 debounce, 到点才重建 (慢慢挖)
                CheckColliderDebounce();
                // v0.12 分帧建造: 碰撞 Build 逐帧推进 (36°/帧), 右下角进度条显示
                CaveCollider.BuildTick();
                if (sForceGeo) { if (!sUnderground) SetUnderground(true); return; }
                double gap = SurfaceGap();
                if (double.IsNaN(gap)) return;          // hold mode on detection failure
                // v0.12 提前加载:
                //  (a) 进世界立即预热一次 (不等贴近地表) —— 世界环境创建完成即开始.
                //  (b) 之后贴近地表(未进地下)时增量预热.
                // 预热只计算入 sCarvedGeo 缓存, 不提交 mesh; 进地下时直接上传, 消除同步重刻卡顿.
                // 全量预热跨帧分批 (每帧至多 maxChunks), 避免进世界瞬间卡顿.
                if (!sUnderground && !sDigRangesDirty)   // v0.12: 挖洞拖拽期间暂停预热 (避免重复计算失效缓存)
                {
                    bool worldReady = sPreWarmWorldLoad;
                    if (worldReady && Time.unscaledTime - sLastPreWarm > 0.1f && (Time.unscaledTime - sPreWarmWorldT) > 0.0f)
                    {
                        // 首次进世界: 分 6 批预热, 每批最多 8 chunk
                        if (sPreWarmWorldT < 0f) sPreWarmWorldT = Time.unscaledTime;
                        if (Time.unscaledTime - sPreWarmWorldT < 6f)
                        {
                            sLastPreWarm = Time.unscaledTime;
                            try { RecarveMeshes(true, null, 0, 8, forceCave: true); }
                            catch (Exception e) { Debug.LogException(e); }
                        }
                        else { sPreWarmWorldLoad = false; sPreWarmWorldT = -1f; }
                    }
                    else if (gap < 0.0 && gap > -PREWARM_GAP_M && Time.unscaledTime - sLastPreWarm > 0.5)
                    {
                        sLastPreWarm = Time.unscaledTime;
                        try { RecarveMeshes(true, null, 0, 8, forceCave: true); }
                        catch (Exception e) { Debug.LogException(e); }
                    }
                }
                // 2s 节流诊断: 玩家角度 vs 洞穴带, 看洞是否建在玩家脚下
                if (Time.time - sLastGapLog > 2f)
                {
                    sLastGapLog = Time.time;
                    string posDiag = "pos=?";
                    try
                    {
                        var loc = WorldView.main.ViewLocation;
                        if (loc != null)
                        {
                            object posObj = FieldOrProp(loc, "position");
                            object posVal = (posObj != null) ? (FieldOrProp(posObj, "Value") ?? posObj) : null;
                            double px = ToDouble(FieldOrProp(posVal, "x"));
                            double py = ToDouble(FieldOrProp(posVal, "y"));
                            double playerR = Math.Sqrt(px * px + py * py);
                            double pa = Math.Atan2(py, px) * 180.0 / Math.PI;
                            if (pa < 0) pa += 360.0;
                            // gap = exactSurf - playerR; 若随星球 R 缩放则是系统基线错误
                            double exactSurf = SurfaceRadiusExact(Math.Atan2(py, px));
                            double hwRad = (CaveConfig.CaveOpeningM * 0.5) / Math.Max(sRadiusHint, 1.0);
                            double hwDeg = Math.Max(hwRad * 180.0 / Math.PI, CaveConfig.MinShaftDeg);
                            double tEnd = CaveConfig.EntranceDeg + (CaveConfig.CaveTunnelLenM / Math.Max(sRadiusHint, 1.0)) * 180.0 / Math.PI;
                            posDiag = $"playerDeg={pa:F1} playerR={playerR:F0} exactSurf={exactSurf:F0} caveDeg={CaveConfig.EntranceDeg:F1}±{hwDeg:F2} tunEnd={tEnd:F1} sRadiusHint={sRadiusHint:F0}";
                        }
                    }
                    catch { }
                    VCLog.Log($"[Geo] gap={gap:F1}m mode={(sUnderground ? "UNDER" : "SURF")} (threshold ±{GEO_HYST_M:F0}m) {posDiag}");
                }
                if (sUnderground)
                {
                    if (gap < -GEO_HYST_M) SetUnderground(false);
                }
                else
                {
                    if (gap > GEO_HYST_M) SetUnderground(true);
                }
                // v0.11.48 fade-in: advance the uv2-depth unfold while it runs
                if (sFading)
                {
                    sFadeT += Time.deltaTime / GEO_FADE_TIME;
                    if (sFadeT >= 1f) { sFadeT = 1f; sFading = false; }
                    ApplyGeologyUV2All();
                }
            }
            catch { }
        }

        // Cache the chunk's sea-plane mesh + its vanilla verts/tris once, so the
        // ocean mask can restore it when the cave moves away.
        static void CacheWater(Mesh terrainMesh, Mesh waterMesh)
        {
            if (waterMesh == null) return;
            sWaterMesh[terrainMesh] = waterMesh;
            if (!sVanillaWaterV.ContainsKey(terrainMesh))
            {
                sVanillaWaterV[terrainMesh] = (Vector3[])waterMesh.vertices.Clone();
                sVanillaWaterT[terrainMesh] = (int[])waterMesh.triangles.Clone();
            }
        }

        // Angular (deg) footprints where the sea-plane must be cut: the static L
        // (shaft + tunnel) plus every dynamic dig range. A water fan triangle
        // whose mid-angle falls inside any interval is removed.
        static List<(double, double)> WaterMaskIntervals(double H)
        {
            var iv = new List<(double, double)>();
            if (CaveConfig.Enabled)
            {
                double e = NormDeg(CaveConfig.EntranceDeg * Math.PI / 180.0);
                double hwRad = (CaveConfig.CaveOpeningM * 0.5) / Math.Max(H, 1.0);
                double hwDeg = hwRad * 180.0 / Math.PI;
                if (hwDeg < CaveConfig.MinShaftDeg) hwDeg = CaveConfig.MinShaftDeg;
                double te = NormDeg((CaveConfig.EntranceDeg + (CaveConfig.CaveTunnelLenM / Math.Max(H, 1.0))) * Math.PI / 180.0);
                double a0 = ((e - hwDeg) % 360.0 + 360.0) % 360.0;
                double a1 = ((te) % 360.0 + 360.0) % 360.0;
                iv.Add((a0, a1));
            }
            if (sDigRangesDirty) RebuildDigRanges();
            foreach (var r in sDigRanges)
            {
                iv.Add((NormDeg(r.a0), NormDeg(r.a1)));
            }
            // v0.11.59: generated N30 cave bands also cut the sea-plane
            foreach (var b in CaveSystem.Bands)
            {
                iv.Add((NormDeg(b.a0), NormDeg(b.a1)));
            }
            return iv;
        }

        static bool InsideAnyIntervalDeg(double mid, List<(double, double)> iv)
        {
            foreach (var (lo, hi) in iv)
            {
                if (lo <= hi) { if (mid >= lo && mid <= hi) return true; }
                else { if (mid >= lo || mid <= hi) return true; } // wrap past 0/360
            }
            return false;
        }

        // Ocean mask: cut the sea-plane (chunk.waterMesh) over the cave/dig
        // footprint so pits don't fill with water. Idempotent: restores the
        // vanilla sea-plane first, then drops the fan triangles inside the
        // footprint. Unmarks when this mesh isn't in any footprint.
        static void MaskWater(Mesh terrainMesh)
        {
            if (!sWaterMesh.TryGetValue(terrainMesh, out Mesh wm) || wm == null) return;
            if (!sVanillaWaterV.TryGetValue(terrainMesh, out Vector3[] vv) ||
                !sVanillaWaterT.TryGetValue(terrainMesh, out int[] tt)) return;
            try { wm.vertices = vv; wm.triangles = tt; wm.RecalculateBounds(); }
            catch (Exception e) { Debug.LogException(e); return; }

            if (!sSpan.TryGetValue(terrainMesh, out AngSpan span)) { sWaterMasked.Remove(terrainMesh); return; }
            double H = SurfaceRadiusAt(span);
            bool hit = sUnderground && ((CaveConfig.Enabled &&
                (HitsCave(span, H) || CaveSystem.HitsBand(span.from, span.to))) || HitsDig(span));
            if (!hit) { sWaterMasked.Remove(terrainMesh); return; }

            var iv = WaterMaskIntervals(H);
            if (iv.Count == 0) { sWaterMasked.Remove(terrainMesh); return; }

            var wverts = wm.vertices;
            var wtris = wm.triangles;
            if (wverts == null || wtris == null || wtris.Length < 3) { sWaterMasked.Remove(terrainMesh); return; }
            Vector3 c0 = wverts[0];
            var keep = new List<int>(wtris.Length);
            int nTri = wtris.Length / 3;
            for (int i = 0; i < nTri; i++)
            {
                int ia = wtris[3 * i + 1]; // ring vertex (i+2)
                int ib = wtris[3 * i + 2]; // ring vertex (i+1)
                double angA = Math.Atan2(wverts[ia].y - c0.y, wverts[ia].x - c0.x);
                double angB = Math.Atan2(wverts[ib].y - c0.y, wverts[ib].x - c0.x);
                double mid = NormDeg((angA + angB) * 0.5);
                if (InsideAnyIntervalDeg(mid, iv)) continue; // drop -> water hole
                keep.Add(wtris[3 * i]); keep.Add(wtris[3 * i + 1]); keep.Add(wtris[3 * i + 2]);
            }
            try
            {
                wm.triangles = keep.ToArray();
                wm.RecalculateBounds();
                sWaterMasked.Add(terrainMesh);
            }
            catch (Exception e) { Debug.LogException(e); }
        }

        // True if any angle inside the chunk's angular span is part of the cave.
        // Sampled (endpoints + interior) which is exact for a contiguous cave
        // arc and a small chunk -- no per-vertex work, so the panel stays snappy.
        static bool HitsCave(AngSpan s, double H)
        {
            if (s.from == 0.0 && s.to == 0.0) return false;   // 空/未缓存 (v0.11.71: 跨缝 span 是 from>to, 不能再用 to<=from 判空)
            // v0.11.50 FIX (user: "本该空的位置被填了"): the old 4-point sample
            // (from, 1/3, 2/3, to) MISSED the cave band entirely. On Earth a
            // 10m shaft is 0.0009 deg wide and a 150m tunnel 0.027 deg -- the
            // chunk span (e.g. 90..91.6 deg) is huge, so 4 evenly spaced points
            // never landed inside the band -> ColumnState always Full ->
            // inCave=False -> the chunk was NEVER carved -> the cave stayed
            // native solid rock ("本该空的位置被填了"). The cave is a
            // CONTIGUOUS arc, so replace sampling with an exact INTERVAL
            // OVERLAP test: cave arc = [e - 2*hw, te + 2*hw] (shaft+tunnel+
            // margin) vs the chunk's angular span. Any overlap => carve.
            double e = CaveConfig.EntranceDeg * Math.PI / 180.0;
            double hwRad = (CaveConfig.CaveOpeningM * 0.5) / Math.Max(H, 1.0);
            double te = e + (CaveConfig.CaveTunnelLenM / Math.Max(H, 1.0));
            double c0 = e - hwRad * 2.0, c1 = te + hwRad * 2.0;
            if (c1 - c0 >= Math.PI * 2.0) return true;   // cave spans the whole ring
            double c0n = NormRad(c0), c1n = NormRad(c1); // normalize to [0,2pi)
            // chunk span [s.from, s.to] in [0,2pi) (CacheSpan); 跨缝 span 是
            // from>to = [from,2π)+[0,to] 两段, 分别与 cave 弧段求交 (v0.11.71)
            bool SegOverlap(double a0, double a1, double b0, double b1)
            { return a0 <= b1 && b0 <= a1; }
            bool ChunkTouches(double b0, double b1)
            {
                if (s.from <= s.to) return SegOverlap(s.from, s.to, b0, b1);
                return SegOverlap(s.from, Math.PI * 2.0, b0, b1) || SegOverlap(0.0, s.to, b0, b1);
            }
            if (c1n >= c0n)
                return ChunkTouches(c0n, c1n);
            // cave arc wraps the 0/2pi seam: two pieces [c0n,2pi)+[0,c1n]
            return ChunkTouches(c0n, Math.PI * 2.0)
                || ChunkTouches(0.0, c1n);
        }

        public static double NormRad(double a)
        {
            a = a % (Math.PI * 2.0);
            if (a < 0) a += Math.PI * 2.0;
            return a;
        }

        // ---- DYNAMIC DIGGING (paint-eraser brush) ---------------------------
        // v0.11.63 (user's ideal model): brush = SCREEN CIRCLE; drag it over the
        // planet and the swept region is erased -- the region = circle INTERSECT
        // planet disc (surface arc band + interior projection), the whole erased
        // region disappears (visual AND collider, rocket can fly in) showing
        // near-black. No depth concept exists (a drawing eraser never asks how
        // deep). Stored as planet-local circles (center + radius), so there is
        // NO 0/360 seam problem (the old angle-range storage had it).
        public class DigEdit
        {
            public double cx, cy, r;   // planet-local circle: center + radius
            public bool ring;          // true = carve annulus (donut): keep ring solid, dig hole+shell
            public double tw = 6.0;    // annulus half-thickness (m) for ring mode
        }
        public static readonly List<DigEdit> sDigs = new List<DigEdit>();
        // v0.12.x 并发护栏: sDigs 由主线程增删, RebuildDigRanges 可能被并行 worker
        // (BuildTick Parallel.For -> DigInfoAt) 触发重建遍历 sDigs —— 同锁互斥写/遍历,
        // 配合 BuildTick 主线程预重建 + IsDigDirty 回退, 彻底消除 "Collection was modified".
        static readonly object sDigLock = new object();

        // v0.11.33 PERF: sorted, merged, non-overlapping ANGLE coverage of the
        // dig circles (conservative superset: angle range of each circle's span).
        // Used for fast "does this angle/chunk touch any dig" tests; exact radius
        // cuts come from DigCutsAt(). Lookups are O(log D) binary searches.
        // v0.11.86 COW: 不再 readonly + Clear/Add 同一 List, 改为每次重建替换
        // 引用. 并行 worker 读到的旧引用不会被修改 -> 遍历安全 (不再 "Collection
        // was modified"). 写方 (RebuildDigRanges) 总是新建 List 后原子替换.
        public static List<(double a0, double a1)> sDigRanges = new List<(double, double)>();
        static bool sDigRangesDirty = true;

        public static void RebuildDigRangesPublic() { RebuildDigRanges(); }

        static void RebuildDigRanges()
        {
            lock (sDigLock)
            {
            var nv = new List<(double a0, double a1)>();
            if (sDigs.Count == 0) { sDigRanges = nv; sDigRangesDirty = false; return; }
            var sorted = new List<(double a0, double a1)>();
            foreach (var d in sDigs)
            {
                double cc = Math.Sqrt(d.cx * d.cx + d.cy * d.cy);
                double th = Math.Atan2(d.cy, d.cx);
                if (th < 0) th += Math.PI * 2.0;
                double half = (cc <= d.r) ? Math.PI : Math.Asin(Math.Min(1.0, d.r / cc));
                double a0 = th - half, a1 = th + half;
                while (a0 < 0) { a0 += Math.PI * 2.0; a1 += Math.PI * 2.0; }
                while (a0 >= Math.PI * 2.0) { a0 -= Math.PI * 2.0; a1 -= Math.PI * 2.0; }
                if (a1 <= Math.PI * 2.0) sorted.Add((a0, a1));
                else { sorted.Add((a0, Math.PI * 2.0)); sorted.Add((0.0, a1 - Math.PI * 2.0)); }
            }
            sorted.Sort((x, y) => x.a0.CompareTo(y.a0));
            double ma0 = sorted[0].a0, ma1 = sorted[0].a1;
            for (int i = 1; i < sorted.Count; i++)
            {
                var d = sorted[i];
                if (d.a0 <= ma1 + 1e-9)
                {
                    if (d.a1 > ma1) ma1 = d.a1;
                }
                else
                {
                    nv.Add((ma0, ma1));
                    ma0 = d.a0; ma1 = d.a1;
                }
            }
            nv.Add((ma0, ma1));
            sDigRanges = nv;   // 原子替换引用 (COW) -- 并行遍历旧引用不受影响
            sDigRangesDirty = false;
            // v0.11.67 诊断 (1s 节流, 复用 sLastDigLog): 合并后角度覆盖 --
            // 覆盖接近 360° 说明擦遍全星球 (列数/性能风险信号).
            if (Time.time - sLastDigLog > 1f)
            {
                sLastDigLog = Time.time;
                double covDeg = 0;
                for (int i = 0; i < sDigRanges.Count; i++) covDeg += (sDigRanges[i].a1 - sDigRanges[i].a0) * 180.0 / Math.PI;
                VCLog.Log($"[Dig] mergedRanges={sDigRanges.Count} coverage={covDeg:F1}deg");
            }
            }   // lock (sDigLock)
        }

        // Per-angle dig info.
        public struct DigInfo
        {
            public bool any;        // angle covered by a dig edit
        }
        // Dig covering angleRad (radians). Binary search over the merged ranges.
        // 这里归一化而非信任调用方: GetTerrainPoints 的角度可超 2pi/为负, 不归一化
        // 则二分查找全 miss -> 挖了视觉却撞隐形墙 (v0.11.53).
        // NOTE: sDigRanges is a conservative ANGLE superset of the circles --
        // a hit here means "maybe", the exact radius cut is DigCutsAt().
        public static DigInfo DigInfoAt(double angleRad)
        {
            if (sDigRangesDirty) RebuildDigRanges();
            angleRad = NormRad(angleRad);
            int lo = 0, hi = sDigRanges.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                var r = sDigRanges[mid];
                if (angleRad < r.a0) hi = mid - 1;
                else if (angleRad > r.a1) lo = mid + 1;
                else return new DigInfo { any = true };
            }
            return new DigInfo { any = false };
        }
        // 该列角上所有 dig 圆擦除的半径区间 (已与 [0,H] 求交并合并). 每个圆:
        // 列射线 r*dir 与圆 (C,r) 解 |r*dir - C|^2 = r^2 -> 二次方程, 根即
        // 被擦半径带. 空 = 该列无擦. v0.11.63 圆形笔刷 (画板橡皮擦).
        // PERF (v0.11.64): 静态缓冲复用 (零分配) + DigInfoAt 角超集快速失败
        // (二分命中才扫圆, 列角不在任何圆覆盖内直接空) + 原地合并. 调用方
        // (SolidIntervals/DigCutAt) 同步消费后即弃, 无嵌套/重入, 复用安全.
        // v0.11.86 THREAD-SAFETY FIX (user: "画圆就炸"): 旧实现用 static sCutBuf
        // 共享缓冲, 而 BuildTick 并行段多 worker 同时调 SolidIntervals->DigCutsAt
        // -> 同一 static buffer 被多线程 Clear/Add -> 数据竞争崩溃. 改为每次调用
        // 用局部 List, 调用方消费后即弃, 线程安全.
        public static List<(double, double)> DigCutsAt(double angleRad, double H)
        {
            var buf = new List<(double, double)>();
            if (sDigs.Count == 0 || H <= 0) return buf;
            if (!DigInfoAt(angleRad).any) return buf;   // angle superset miss -> no cut
            double dirx = Math.Cos(angleRad), diry = Math.Sin(angleRad);
            for (int i = 0; i < sDigs.Count; i++)
            {
                var d = sDigs[i];
                double b = d.cx * dirx + d.cy * diry;                       // C . dir
                double cBase = d.cx * d.cx + d.cy * d.cy;
                if (d.ring && d.tw > 0.01)
                {
                    // DONUT: keep annulus [r-tw, r+tw] solid; carve hole (inside inner)
                    // + outside (outside outer) -> 环有内壁+外壁=2 个自建碰撞体.
                    double ri = Math.Max(0.1, d.r - d.tw);
                    double ro = d.r + d.tw;
                    double di = b * b - (cBase - ri * ri);
                    if (di > 1e-12)
                    {
                        double s = Math.Sqrt(di);
                        double lo = Math.Max(b - s, 0.0), hi = Math.Min(b + s, H);
                        if (hi - lo > 1e-6) buf.Add((lo, hi));   // hole (toward core side)
                    }
                    double dO = b * b - (cBase - ro * ro);
                    if (dO > 1e-12)
                    {
                        double s = Math.Sqrt(dO);
                        double lo = Math.Max(b - s, 0.0), hi = Math.Min(b + s, H);
                        if (lo > 1e-6) buf.Add((0.0, lo));       // core-side outside
                        if (hi < H - 1e-6) buf.Add((hi, H));     // surface-side outside
                    }
                }
                else
                {
                    double c = cBase - d.r * d.r;                  // |C|^2 - r^2
                    double disc = b * b - c;
                    if (disc <= 1e-12) continue;                  // ray misses circle
                    double sq = Math.Sqrt(disc);
                    double lo = Math.Max(b - sq, 0.0);
                    double hi = Math.Min(b + sq, H);
                    if (hi - lo > 1e-6) buf.Add((lo, hi));
                }
            }
            if (buf.Count <= 1) return buf;
            buf.Sort((x, y) => x.Item1.CompareTo(y.Item1));
            int w = 1;
            for (int i = 1; i < buf.Count; i++)
            {
                var cur = buf[i];
                var prev = buf[w - 1];
                if (cur.Item1 <= prev.Item2 + 1e-9)
                    buf[w - 1] = (prev.Item1, Math.Max(prev.Item2, cur.Item2));
                else { buf[w] = cur; w++; }
            }
            if (w < buf.Count) buf.RemoveRange(w, buf.Count - w);
            return buf;
        }
        // 擦除深度 (m below surface), 无 dig 返回 -1. v0.11.63 圆形笔刷:
        // 该列被擦到最深的区间下界 rLow (凹坑底), 深度 = H - rLow; 调用方
        // 0.2H core-protection clamp 兜底 (不挖穿核心).
        public static double DigCutAt(double angleRad, double H)
        {
            var cuts = DigCutsAt(angleRad, H);
            if (cuts.Count == 0) return -1.0;
            double deepest = double.MaxValue;
            for (int i = 0; i < cuts.Count; i++)
                deepest = Math.Min(deepest, cuts[i].Item1);
            return H - deepest;
        }
        // Angle (radians) covered by any dig edit?
        public static bool InAnyDig(double angleRad)
        {
            return DigInfoAt(angleRad).any;
        }
        // P0-3 FIX: 原生碰撞每 chunk 仅 11 采样点, 洞(0.1°)常落不进单点. 此辅助
        // 判断 [a0,a1] 这段是否跨过任一 dig 区间 —— 用于把跨越洞边界的采样点也下沉,
        // 使稀疏碰撞也能开出洞口. a0/a1 已归一化 [0,2pi) 且 chunk 内单调 (a0<=a1).
        public static bool CrossesAnyDig(double a0, double a1)
        {
            // P1 FIX: 与 DigInfoAt/DigNearAngle/HitsDig 一致, 先确保 ranges 新鲜.
            // 旧版裸读 sDigRanges, 靠调用方 `InAnyDig(a) ||` 的短路求值顺序掩盖 --
            // 一旦单独调用或调换 || 顺序就会读到过期/空快照 (洞在碰撞里开不出来).
            if (sDigRangesDirty) RebuildDigRanges();
            if (sDigRanges.Count == 0) return false;
            var ranges = sDigRanges;   // COW 引用快照, 并行读安全
            if (a0 <= a1)
            {
                for (int i = 0; i < ranges.Count; i++)
                    if (ranges[i].a1 >= a0 - 1e-6 && ranges[i].a0 <= a1 + 1e-6) return true;
                return false;
            }
            // 跨 0/2π 缝 (a0>a1): 区间 = [a0,2π)+[0,a1] 两段, 与 HitsDig 两段式约定一致.
            // 旧版 min/max 取成补集 [a1,a0] (几乎整圈) -> 任意 dig 都误命中.
            for (int i = 0; i < ranges.Count; i++)
                if (ranges[i].a1 >= a0 - 1e-6 || ranges[i].a0 <= a1 + 1e-6) return true;
            return false;
        }
        // v0.11.64 PERF: sDigRanges 二分 (O(log D)) 判断是否存在区间与
        // [a-margin, a+margin] 相交 (wrap 0/2pi 安全). 替代 CaveCollider.Build
        // 逐圆线性扫 (3600 列 x 200 圆 = 72 万次三角运算/重建).
        public static bool DigNearAngle(double a, double margin)
        {
            if (sDigRangesDirty) RebuildDigRanges();
            if (sDigRanges.Count == 0) return false;
            a = NormRad(a);
            double q0 = a - margin, q1 = a + margin;
            if (q0 < 0)
            {
                if (RangeTouches(q0 + Math.PI * 2.0, Math.PI * 2.0)) return true;
                return q1 > 0 && RangeTouches(0.0, q1);
            }
            if (q1 > Math.PI * 2.0)
            {
                if (RangeTouches(0.0, q1 - Math.PI * 2.0)) return true;
                return RangeTouches(q0, Math.PI * 2.0);
            }
            return RangeTouches(q0, q1);
        }
        static bool RangeTouches(double q0, double q1)
        {
            int lo = 0, hi = sDigRanges.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (sDigRanges[mid].a1 < q0) lo = mid + 1;
                else hi = mid - 1;
            }
            return lo < sDigRanges.Count && sDigRanges[lo].a0 <= q1;
        }
        static bool HitsDig(AngSpan s)
        {
            if (s.from == 0.0 && s.to == 0.0) return false;   // 空/未缓存
            if (sDigRangesDirty) RebuildDigRanges();
            if (sDigRanges.Count == 0) return false;
            // 跨 0/2π 缝 span 存成 from>to = [from,2π)+[0,to] 两段 (CacheSpan),
            // 与 HitsCave 一致分别判定; 旧实现 `s.to<=s.from return false` 会让
            // 缝处 chunk 永远 miss dig -> 擦掉的洞在 0° 复活.
            if (s.from > s.to)
                return HitsDigRange(s.from, Math.PI * 2.0) || HitsDigRange(0.0, s.to);
            return HitsDigRange(s.from, s.to);
        }
        static bool HitsDigRange(double q0, double q1)
        {
            // first range whose a1 >= q0
            int lo = 0, hi = sDigRanges.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (sDigRanges[mid].a1 < q0) lo = mid + 1;
                else hi = mid - 1;
            }
            return lo < sDigRanges.Count && sDigRanges[lo].a0 <= q1;
        }

        static float sLastColliderRebuild = -1f;
        static float sLastLightCarve = -1f;
        static float sLastCacheClean = -10f;   // v0.11.74 周期缓存清理节流

        // 编辑后共同路径: 标脏区间, 重刻 mesh(实时反馈), 碰撞体节流重建.
        // v0.11.64: 只重刻圆覆盖角度内的 chunk.
        // v0.11.73 PERF (用户: "还是卡, 碰撞又饿死了"): 拖拽中(dragging)只做轻量
        // 重刻 -- 高 LOD chunk 原始顶点可上万 (N=13703, 雕刻后 9.5 万顶点 mesh
        // 提交), 每次擦除重刻 33 个高 LOD chunk -> 卡 9-30s, 碰撞被饿死. 拖拽中
        // 节流 0.2s + 只刻轻量 chunk (原始顶点<=4000) 保持快速反馈; 高 LOD chunk
        // 与碰撞体全部延迟到松手 FlushDig() 一次全量处理.
        static void AfterDigEdit(double cx = 0, double cy = 0, double r = 0, bool dragging = false)
        {
            sDigRangesDirty = true;
            sDigVer++;   // v0.12 dig 变更 → 雕刻结果缓存失效
            if (r > 0)
            {
                double cc = Math.Sqrt(cx * cx + cy * cy);
                double th = Math.Atan2(cy, cx);
                double half = (cc <= r) ? Math.PI : Math.Asin(Math.Min(1.0, r / cc));
                if (dragging)
                {
                    // v0.11.75: 拖拽中不全量重刻 (33 chunk 3.8s 必卡).
                    // v0.11.77: 实时预览 -- 0.5s 节流重刻 1 个 chunk (鼠标当前
                    // chunk 快速出凹坑), 其余延迟到松手 FlushDig 全量补齐.
                    // v0.12: 节流收紧到 0.2s —— sVHprof 高度缓存 + sCarvedGeo 法线/UV
                    // 缓存使单 chunk 重刻 <50ms, 笔刷反馈更跟手.
                    if (Time.time - sLastLightCarve > 0.2f)
                    {
                        sLastLightCarve = Time.time;
                        var filt = new List<(double, double)>();
                        double x0 = NormRad(th - half), x1 = NormRad(th + half);
                        if (x0 <= x1) filt.Add((x0, x1));
                        else { filt.Add((x0, Math.PI * 2.0)); filt.Add((0.0, x1)); }
                        RecarveMeshes(false, filt, 0, 1);
                    }
                }
                else
                {
                    RecarveMeshesNear(th - half, th + half);
                }
            }
            else
            {
                RecarveMeshes();
            }
            if (!dragging && Time.time - sLastColliderRebuild > 0.3f)
            {
                sLastColliderRebuild = Time.time;
                CaveCollider.RebuildColliderPaths(true);
            }
        }

        // v0.11.74: 清理所有 fake-null mesh 的缓存条目 (LOD 切换销毁的 chunk).
        // Unity destroyed 对象与 null 比较返回 true, 但字典 key 引用仍悬挂 -> 顶点/
        // UV 数组克隆泄漏. 每 5s 由 TickGeologyMode 触发; RecarveMeshes 的 null 清理
        // 只在重刻时执行, 静态场景累积.
        static void CleanupCachedMeshes()
        {
            var dead = new List<Mesh>();
            foreach (var m in sVanillaVerts.Keys) if (m == null) dead.Add(m);
            if (dead.Count == 0) return;
            foreach (var m in dead)
            {
                sVanillaVerts.Remove(m); sVanillaTris.Remove(m);
                sVanillaUV.Remove(m); sVanillaUV2.Remove(m); sVanillaUV3.Remove(m);
                sVanillaUV4.Remove(m); sVanillaUV5.Remove(m);
                sSpan.Remove(m); sCarved.Remove(m);
                sCarvedGeo.Remove(m);   // v0.12 雕刻结果缓存清理
                sTerrainRenderer.Remove(m); sWaterMesh.Remove(m);
                sVanillaWaterV.Remove(m); sVanillaWaterT.Remove(m);
                sWaterMasked.Remove(m); sWaterRenderer.Remove(m);
                sMeshPlanet.Remove(m);
            }
            // sNativeMat 是 Renderer-keyed (非 Mesh-keyed), 单独扫悬挂 renderer
            if (sNativeMat.Count > 0)
            {
                var deadR = new List<Renderer>();
                foreach (var r in sNativeMat.Keys) if (r == null) deadR.Add(r);
                for (int i = 0; i < deadR.Count; i++) sNativeMat.Remove(deadR[i]);
            }
            VCLog.Log($"[Cache] cleaned {dead.Count} dead chunk meshes (live={sVanillaVerts.Count})");
        }

        // v0.11.73: 松手 flush -- 全量重刻 + 碰撞体立即重建.
        // v0.11.76 FIX (用户: "还是卡"): 旧 RecarveMeshes() 全量扫 946 mesh ->
        // 30s 卡. 改为只重刻 dig 覆盖角度的 chunk (sDigRanges 合并覆盖作 filter).
        // v0.12c 累计卡: 控制 sDigs 数量, 但【绝不改变挖洞轨迹形状】.
        // 修正 (用户反馈"两个圆合成更大的圆"): 只在超上限时才合并最近对,
        // 平时只删除"完全被其他圆包含"的冗余圆 (连续沟的圆彼此相邻但不被
        // 包含, 全部保留 → 轨迹仍是精确的擦除带).
        static void CompactDigs()
        {
            if (sDigs.Count <= 1) return;
            // 1. 去完全包含的冗余 (a 完全在 b 内 → 删 a; 不改变轨迹轮廓)
            for (int i = sDigs.Count - 1; i >= 0; i--)
            {
                var a = sDigs[i];
                for (int j = 0; j < sDigs.Count; j++)
                {
                    if (i == j) continue;
                    var b = sDigs[j];
                    double dx = a.cx - b.cx, dy = a.cy - b.cy;
                    if (Math.Sqrt(dx * dx + dy * dy) + a.r <= b.r + 1e-6)
                    {
                        lock (sDigLock) sDigs.RemoveAt(i);
                        break;
                    }
                }
            }
            // 2. 超上限 (48) 才合并圆心最近对 (外接圆, 保守覆盖; 极端场景兜底)
            while (sDigs.Count > 48)
            {
                int bi = 0, bj = 1; double bd = double.MaxValue;
                for (int i = 0; i < sDigs.Count; i++)
                    for (int j = i + 1; j < sDigs.Count; j++)
                    {
                        var a = sDigs[i]; var b = sDigs[j];
                        double dd = (a.cx - b.cx) * (a.cx - b.cx) + (a.cy - b.cy) * (a.cy - b.cy);
                        if (dd < bd) { bd = dd; bi = i; bj = j; }
                    }
                var ai = sDigs[bi]; var aj = sDigs[bj];
                double rd = Math.Sqrt(bd);
                double nr = (rd + ai.r + aj.r) * 0.5;
                double t = (rd > 1e-9) ? (ai.r - aj.r + rd) / (2.0 * rd) : 0.5;
                // 保留 ring/tw: 环模式下合并圆若不继承 ring, O 环会被合体成实心盘 (退化)
                lock (sDigLock)
                {
                    sDigs[bi] = new DigEdit { cx = ai.cx + (aj.cx - ai.cx) * t, cy = ai.cy + (aj.cy - ai.cy) * t, r = Math.Min(nr, ai.r + aj.r + rd), ring = ai.ring, tw = ai.tw };
                    sDigs.RemoveAt(bj);
                }
            }
        }

        // v0.12 A: 松手 FlushDig 跨帧分批. 收集命中 dig span 的 mesh 入队列,
        // 每帧 ProcessFlushBatch 处理若干, 全部完成才重建碰撞 —— 大笔刷/快速扫过
        // 大片时松手不卡 (1s 内渐进补齐). 中途再次 dig 会清空队列重排.
        static readonly List<Mesh> sFlushQueue = new List<Mesh>();
        static bool sFlushBatchActive = false;
        static readonly List<(double, double)> sFlushFilt = new List<(double, double)>();
        const int FLUSH_BATCH_SIZE = 3;   // v0.12b: preview 粗刻快, 每帧可多补几个黑坑

        public static void FlushDig()
        {
            if (sDigs.Count == 0) return;
            // v0.12c 累计卡根因: sDigs 无限增长 → DigCutsAt 每列 O(圆数) → 越画越卡.
            // 松手时合并重叠圆 (连续拖拽的重叠圆 → 外接圆, 天然连续沟), 控制数量.
            CompactDigs();
            sDigRangesDirty = true;
            sDigVer++;   // v0.12 dig 变更 → 雕刻结果缓存失效
            if (sDigRangesDirty) RebuildDigRanges();
            // v0.12 A: 收集命中 dig span 的 mesh 入分批队列 (含恢复为原型的 mesh)
            sFlushFilt.Clear();
            for (int i = 0; i < sDigRanges.Count; i++) sFlushFilt.Add((sDigRanges[i].a0, sDigRanges[i].a1));
            sFlushQueue.Clear();
            sFlushBatchActive = false;   // 先同步收集, 再开启分批 (见 CollectFlushMeshes)
            CollectFlushMeshes();
            sFlushBatchActive = true;
        }

        // 收集需重刻/恢复的 mesh (命中 dig span; 含已刻但 dig 后恢复原型的)
        static void CollectFlushMeshes()
        {
            sFlushQueue.Clear();
            foreach (var kv in sSpan.Keys)
            {
                if (kv == null) continue;
                sSpan.TryGetValue(kv, out AngSpan sp);
                if (SpanTouchesAny(sp, sFlushFilt))
                    sFlushQueue.Add(kv);
            }
            if (sFlushQueue.Count == 0) { sFlushBatchActive = false; sLastColliderRebuild = -1f; CaveCollider.RebuildColliderPaths(true); }
        }

        // 每帧一批 (TickGeologyMode 或单独钩子调用). 处理完触发碰撞重建.
        // v0.12 视觉优先: 每帧一批 (TickGeologyMode 调用). 视觉 mesh 全部补齐后,
        // 碰撞【延后 1s】再重建 (debounce) —— 玩家已停手, 全量 3600 列重建无感知.
        // 修复: null mesh 也计入 removed, 否则 RemoveRange 错位 → 队列卡住不前进.
        public static void ProcessFlushBatch()
        {
            if (!sFlushBatchActive || sFlushQueue.Count == 0) return;
            int n = 0, removed = 0;
            for (int i = 0; i < sFlushQueue.Count && n < FLUSH_BATCH_SIZE; i++)
            {
                Mesh mesh = sFlushQueue[i];
                removed++;
                if (mesh == null) continue;
                n++;
                try { RecarveSingle(mesh, sFlushFilt); }   // 单个 mesh 精确重刻/恢复
                catch (Exception e) { Debug.LogException(e); }
            }
            sFlushQueue.RemoveRange(0, removed);
            if (sFlushQueue.Count == 0)
            {
                sFlushBatchActive = false;
                ScheduleColliderRebuild(1.0f);   // 视觉完整 → 碰撞延后慢慢补
            }
        }

        // v0.12 视觉优先: 碰撞重建延后触发 (debounce), 避开视觉操作高峰.
        static float sColliderDebounce = -1f;
        public static void ScheduleColliderRebuild(float delaySec)
        {
            if (sColliderDebounce < 0f || Time.time + delaySec > sColliderDebounce)
                sColliderDebounce = Time.time + delaySec;
        }
        // 每帧由 TickGeologyMode 调用; 到点触发一次全量碰撞重建.
        public static void CheckColliderDebounce()
        {
            if (sColliderDebounce >= 0f && Time.time >= sColliderDebounce)
            {
                sColliderDebounce = -1f;
                try
                {
                    sLastColliderRebuild = -1f;
                    CaveCollider.RebuildColliderPaths(true);
                }
                catch (Exception e) { Debug.LogException(e); }
            }
        }

        // 对单个 mesh 执行 dig 重刻或恢复 (FlushDig 分批的单元).
        // v0.12b: 视觉用 preview 粗密度快刻 (300 列, <30ms/chunk) —— 松手立即补黑坑
        // 不卡 5 秒; 结果入 sCarvedGeo (进地下直接上传). 碰撞 BuildTick 独立精确.
        static void RecarveSingle(Mesh mesh, List<(double, double)> filt)
        {
            sSpan.TryGetValue(mesh, out AngSpan span);
            double H = SurfaceRadiusAt(span);
            bool inCave = (sUnderground && CaveConfig.Enabled &&
                (HitsCave(span, H) || CaveSystem.HitsBand(span.from, span.to))) || HitsDig(span);
            if (!inCave)
            {
                // 恢复原型
                if (sCarved.Contains(mesh))
                {
                    try
                    {
                        mesh.vertices = sVanillaVerts[mesh];
                        mesh.triangles = sVanillaTris[mesh];
                        RestoreVanillaUV(mesh);
                        RestoreTerrainMaterial(mesh);
                    }
                    catch (Exception e) { Debug.LogException(e); }
                    sCarved.Remove(mesh);
                }
                if (sWaterMasked.Contains(mesh)) MaskWater(mesh);
                return;
            }
            // dig 重刻 (缓存失效 → 重算并更新缓存; 命中有效缓存直接上传)
            if (sCarvedGeo.TryGetValue(mesh, out CarvedGeo geo) && UploadCarvedGeo(mesh, geo))
            {
                if (!sCarved.Contains(mesh)) sCarved.Add(mesh);
                MaskWater(mesh);
                return;
            }
            if (CarveMesh(mesh, preview: true))   // v0.12b: 松手视觉粗刻快补黑坑
            {
                if (!sCarved.Contains(mesh)) sCarved.Add(mesh);
                MaskWater(mesh);
            }
        }

        // 只重刻角度跨度 [a0,a1] (弧度, 可越界/跨 0-2pi 缝) 相交的 chunk.
        // 圆形笔刷编辑热路径用 (AfterDigEdit), 替代全量 RecarveMeshes.
        public static void RecarveMeshesNear(double a0, double a1)
        {
            var filt = new List<(double, double)>();
            double x0 = NormRad(a0), x1 = NormRad(a1);
            if (x0 <= x1) filt.Add((x0, x1));
            else { filt.Add((x0, Math.PI * 2.0)); filt.Add((0.0, x1)); }
            RecarveMeshes(false, filt);
        }

        // span 与任一 filter 区间相交? v0.11.64 过滤用.
        // v0.11.71: 支持跨缝 span (from>to = [from,2π)+[0,to], 来自 CacheSpan).
        static bool SpanTouchesAny(AngSpan s, List<(double, double)> filt)
        {
            if (s.from > s.to)
            {
                for (int i = 0; i < filt.Count; i++)
                {
                    var f = filt[i];
                    if ((s.from <= f.Item2 && Math.PI * 2.0 >= f.Item1) ||
                        (0.0 <= f.Item2 && f.Item1 <= s.to)) return true;
                }
                return false;
            }
            for (int i = 0; i < filt.Count; i++)
            {
                var f = filt[i];
                if (s.from <= f.Item2 && f.Item1 <= s.to) return true;
            }
            return false;
        }

        // 擦除: 笔刷圆 (planet-local 圆心 cx,cy + 半径 r) 与星球圆盘的交集区域
        // 整个消失 (视觉 + 碰撞). 圆存笛卡尔坐标, 无 0/360 seam 拆分问题
        // (v0.11.63 画板橡皮擦理想模型: 屏幕圆 ∩ 星球圆盘).
        // v0.11.67 诊断: 1s 节流汇总擦除动作 (每 0.05s 一次编辑, 全打刷屏).
        // v0.11.73: dragging=true 时拖拽中轻量重刻 (高 LOD chunk 延迟到 FlushDig).
        public static void DigAt(double cx, double cy, double r, bool dragging = false)
        {
            if (r <= 0) return;
            lock (sDigLock) sDigs.Add(new DigEdit { cx = cx, cy = cy, r = r, ring = CaveConfig.DigRingMode, tw = CaveConfig.DigRingTW });
            if (Time.time - sLastDigLog > 1f)
            {
                sLastDigLog = Time.time;
                VCLog.Log($"[Dig] circles={sDigs.Count} lastR={r:F0}m @ang={NormDeg(Math.Atan2(cy, cx)):F1}deg");
            }
            AfterDigEdit(cx, cy, r, dragging);
        }
        static float sLastDigLog = -10f;

        // v0.12 连续性: 一次擦除 = 插值补点 + 本次圆心 (DigFromMouse 每 0.05s 一次,
        // 快速拖动时擦除圆之间有空隙 -> 虚线边缘). 全部 DigAdd 后统一 DigCommit:
        //   - 只加 dig 记录, 不逐个触发重刻;
        //   - 拖拽中节流 0.2s 重刻, span 覆盖所有新圆 (实时预览完整, 不只本次圆心).
        // 松手仍由 FlushDig 全量 (sDigRanges 已含补点).
        static readonly List<(double cx, double cy, double r)> sPendingDigEdits = new List<(double, double, double)>();
        public static void DigAdd(double cx, double cy, double r)
        {
            if (r <= 0) return;
            lock (sDigLock) sDigs.Add(new DigEdit { cx = cx, cy = cy, r = r, ring = CaveConfig.DigRingMode, tw = CaveConfig.DigRingTW });
            sPendingDigEdits.Add((cx, cy, r));
        }
        // v0.12 C: 拖拽中碰撞缓慢跟随 (每 1s 重建) — 挖洞时火箭可实时落进新洞
        public static void DigColliderTick()
        {
            try
            {
                sLastColliderRebuild = -1f;
                CaveCollider.RebuildColliderPaths(true);
            }
            catch (Exception e) { Debug.LogException(e); }
        }

        public static void DigCommit(bool dragging)
        {
            if (sPendingDigEdits.Count == 0) return;
            sDigRangesDirty = true;
            sDigVer++;
            // v0.12 A: 拖拽期间的新 dig 使旧分批队列失效 (结果已变) → 清空,
            // 松手时 FlushDig 重新收集. 避免旧队列把已擦除区域再处理一次.
            if (dragging) { sFlushBatchActive = false; sFlushQueue.Clear(); }
            if (dragging)
            {
                // v0.12 实时性: 节流 0.1s + 每批 2 chunk —— 笔刷划过即时出坑.
                // 不再按 maxVerts 跳过大 chunk (那正是玩家视线内的高细节块,
                // 跳过=画了不显示); 靠 preview 粗密度 (maxTotalCols=300) 保证快.
                if (Time.time - sLastLightCarve > 0.1f)
                {
                    sLastLightCarve = Time.time;
                    var filt = PendingSpanFilter();
                    RecarveMeshes(false, filt, 0, 2, false, preview: true);
                }
            }
            sPendingDigEdits.Clear();
        }
        // v0.12 并行安全: 挖洞编辑期间 sDigRangesDirty=true, worker 线程读
        // sDigRanges 前必须先确认已 Rebuild 完成 (否则并行写/读冲突).
        public static bool IsDigDirty()
        {
            return sDigRangesDirty;
        }

        // 所有 pending 圆的外包角度范围 ([0,2π) 内, 跨缝拆两段)
        static List<(double, double)> PendingSpanFilter()
        {
            double lo = double.MaxValue, hi = double.MinValue;
            foreach (var (cx, cy, r) in sPendingDigEdits)
            {
                if (r <= 0) continue;
                double cc = Math.Sqrt(cx * cx + cy * cy);
                double th = Math.Atan2(cy, cx);
                double half = (cc <= r) ? Math.PI : Math.Asin(Math.Min(1.0, r / cc));
                lo = Math.Min(lo, th - half);
                hi = Math.Max(hi, th + half);
            }
            if (lo > hi) return null;
            var filt = new List<(double, double)>();
            if (hi - lo >= Math.PI)
            {
                filt.Add((NormRad(lo), Math.PI * 2.0));
                filt.Add((0.0, NormRad(hi)));
            }
            else filt.Add((NormRad(lo), NormRad(hi)));
            return filt;
        }

        public static void ClearDigs()
        {
            if (sDigs.Count == 0) return;
            lock (sDigLock) sDigs.Clear();
            sDigRangesDirty = true;
            sDigVer++;   // v0.12 dig 变更 → 雕刻结果缓存失效
            RecarveAll();
        }

        public static void UndoDig()
        {
            if (sDigs.Count == 0) return;
            lock (sDigLock) sDigs.RemoveAt(sDigs.Count - 1);
            sDigRangesDirty = true;
            sDigVer++;   // v0.12 dig 变更 → 雕刻结果缓存失效
            RecarveAll();
        }

        // ---- Cave shape (L: shaft + tunnel) ----------------------------------

        public enum ColState { Full, Shaft, Tunnel }

        // 角度属于洞穴哪部分: Shaft=竖井(地表开口, 洞底以上全空) /
        // Tunnel=地道(中间封闭空腔, 上下留岩, 把形状变成 L 的关键) / Full=原样.
        // 角度归一化 [0,360); 到 Entrance 的角距离处理 0/360 缝.
        public static ColState ColumnState(double angleRad, double H)
        {
            if (H <= 0.0) return ColState.Full;
            double deg = NormDeg(angleRad);
            double eRad = CaveConfig.EntranceDeg * Math.PI / 180.0;
            double e = NormDeg(eRad);
            // Tunnel end = entrance + tunnel length converted to angle at H.
            double tunnelEndRad = eRad + (CaveConfig.CaveTunnelLenM / Math.Max(H, 1.0));
            double te = NormDeg(tunnelEndRad);

            // Shaft FULL width is CaveOpeningM meters of surface arc; half-width
            // in radians = (opening/2) / H, angle = that * 180/π. Floored to
            // MinShaftDeg only so a zero width can never happen.
            double hwRad = (CaveConfig.CaveOpeningM * 0.5) / Math.Max(H, 1.0);
            double hwDeg = hwRad * 180.0 / Math.PI;
            if (hwDeg < CaveConfig.MinShaftDeg) hwDeg = CaveConfig.MinShaftDeg;

            // angular distance from entrance (handles the 0/360 seam)
            double d = Math.Abs(deg - e); d = Math.Min(d, 360.0 - d);
            if (d <= hwDeg) return ColState.Shaft;

            // tunnel: +角度侧超出竖井, 到 TunnelEnd.
            // 用前向角距离 dd=NormDeg(deg-e) 而非旧 `deg>=e+hwEff` 判断:
            // 隧道跨 0° 缝时旧式 start=360 -> deg>=360 永假 -> 整条隧道消失.
            double hwEff = Math.Min(hwDeg, 360.0 - e);
            double dd = deg - e; if (dd < 0) dd += 360.0;
            // v0.11.65 FIX (进地下卡 17.7s 真凶): te/e 都是度数, te-e 是度数差;
            // 旧 `NormDeg(te-e)` 把度数差又当弧度过一遍 (x57.3) -> 隧道角宽放大
            // 57 倍 (150m 该 0.027°, 算出 1.72°) -> densify 在 1.72° 带内按
            // 0.001° 插 1563 列 -> 单 chunk 3.2 万顶点/16.9 万三角形, 每个
            // 视图/LOD 实例反复重刻 -> 进地下模式卡 17.7 秒.
            double tunnelLen = te - e;
            if (tunnelLen < 0) tunnelLen += 360.0;
            if (tunnelLen > 0.0 && dd >= hwEff && dd <= tunnelLen) return ColState.Tunnel;

            return ColState.Full;
        }

        class Col
        {
            public int idx;
            public int vanillaIdx;   // v0.11.32: vanilla chunk vertex index for UV reuse (densified columns map to their left neighbour)
            public double angle;
            public Vector2 dir;
            public double H;
            public ColState state;
            public List<(double, double)> iv = new List<(double, double)>();
        }

        // 该角度柱的实心岩区间 (从核心算起): Full=[0,H] 全岩; Shaft=[0,floorR]
        // (洞底以上空); Tunnel=[0,floorR]+[rTop,H] (中间空腔=地道).
        // 视觉 mesh 与碰撞 (CaveCollider) 全走这里, 永不漂移 -- 也是未来
        // 可挖掘地形的接入缝 (per-angle 编辑覆盖).
        public static List<(double, double)> SolidIntervals(double angleRad, double H)
        {
            return SolidIntervals(angleRad, H, ColumnState(angleRad, H));
        }

        // 带预计算列状态的重载: 热调用方 (CaveCollider.Build 每细列) 不必重复
        // ColumnState() (每列 4 取模 + 2 abs).
        public static List<(double, double)> SolidIntervals(double angleRad, double H, ColState st)
        {
            var iv = new List<(double, double)>();
            if (H <= 0.0) { iv.Add((0.0, Math.Max(H, 0.0))); return iv; }
            if (st == ColState.Full)  { iv.Add((0.0, H)); }
            else if (st == ColState.Shaft) { iv.Add((0.0, FloorRadius(H))); }
            else
            {
                // Tunnel: buried air band [rFloor, rTop], rock above (overburden).
                double rT = TunnelTopRadius(H);
                iv.Add((0.0, FloorRadius(H)));
                iv.Add((rT, H));
            }

            // DIG OVERLAY (v0.11.63 paint-eraser): dig circles erase the swept
            // region -- the circle INTERSECT planet disc. Per column, subtract
            // every erased radius band (DigCutsAt) from the solid intervals.
            // No depth parameter: the amount is whatever the circle covers
            // (deep in the circle's center, shallow at its edges).
            var digCuts = DigCutsAt(angleRad, H);
            if (digCuts.Count > 0)
            {
                var nv = new List<(double, double)>();
                foreach (var s in iv)
                {
                    double cur = s.Item1;
                    foreach (var c in digCuts)
                    {
                        if (c.Item2 <= cur || c.Item1 >= s.Item2) continue;
                        double lo = Math.Max(cur, c.Item1);
                        double hi = Math.Min(s.Item2, c.Item2);
                        if (lo - cur > 1e-6) nv.Add((cur, lo));   // rock below the erased band
                        cur = Math.Max(cur, hi);
                        if (cur >= s.Item2) break;
                    }
                    if (s.Item2 - cur > 1e-6) nv.Add((cur, s.Item2));   // rock above the erased band
                }
                iv = nv;
            }

            // 北纬30°生成带: 每带从柱中间挖 [H-bottomM, H-topM] (topM=0 = 敞口峡谷/天坑).
            // 逐带集合差集叠加, 重叠带(多层喀斯特)自然成层; 带少(~20), 线性扫即可.
            for (int bi = 0; bi < CaveSystem.Bands.Count; bi++)
            {
                var b = CaveSystem.Bands[bi];
                if (angleRad < b.a0 - 1e-9 || angleRad > b.a1 + 1e-9) continue;
                double rTop = H - b.topM;
                double rBot = Math.Max(H - b.bottomM, 0.2 * H);   // never carve into the core
                if (rTop <= rBot) continue;
                var nv = new List<(double, double)>();
                foreach (var s in iv)
                {
                    if (s.Item2 <= rBot || s.Item1 >= rTop) { nv.Add(s); continue; } // fully outside band
                    if (s.Item1 < rBot) nv.Add((s.Item1, rBot));                      // rock below band
                    if (s.Item2 > rTop) nv.Add((rTop, s.Item2));                      // rock above band
                }
                iv = nv;
            }
            return iv;
        }

        static List<(double, double)> IntervalsFor(Col c)
        {
            return SolidIntervals(c.angle, c.H);
        }

        static bool SolidAt(List<(double, double)> iv, double r)
        {
            foreach (var s in iv)
                if (r >= s.Item1 - 1e-9 && r <= s.Item2 + 1e-9) return true;
            return false;
        }

        // Returns true if a cave was actually carved into this mesh.
        // v0.12 dryRun=true: 只计算并缓存结果 (sCarvedGeo), 不提交到 mesh ——
        // 用于地表模式预热: 提前把洞穴带雕刻算好, 进地下时 RecarveMeshes 直接上传.
        // v0.12 preview=true: 拖拽预览质量分级 —— 用更粗列密度快速出坑(快 5-10x),
        // 且【不入 sCarvedGeo 缓存】(避免低密度结果污染进地下上传); 松手 FlushDig
        // 用全精度重刻并更新缓存.
        static bool CarveMesh(Mesh mesh, bool dryRun = false, bool preview = false)
        {
            // Always work from the cached vanilla geometry so a live re-carve
            // starts clean instead of stacking on a previous cave.
            if (sVanillaVerts.TryGetValue(mesh, out Vector3[] vv))
            {
                if (!dryRun) { mesh.vertices = vv; mesh.triangles = sVanillaTris[mesh]; }
            }
            Vector3[] verts = mesh.vertices;
            if (verts == null || verts.Length < 3) return false;
            if (!sVanillaVerts.ContainsKey(mesh))
            {
                sVanillaVerts[mesh] = (Vector3[])verts.Clone();
                sVanillaTris[mesh] = (int[])mesh.triangles.Clone();
                // Cache vanilla UV channels too (may be null when the chunk was
                // built with useTerrainUV=false / no water).
                sVanillaUV[mesh]  = (mesh.uv  != null) ? (Vector2[])mesh.uv.Clone()  : null;
                sVanillaUV2[mesh] = (mesh.uv2 != null) ? (Vector2[])mesh.uv2.Clone() : null;
                sVanillaUV3[mesh] = (mesh.uv3 != null) ? (Vector2[])mesh.uv3.Clone() : null;
                sVanillaUV4[mesh] = (mesh.uv4 != null) ? (Vector2[])mesh.uv4.Clone() : null;
                sVanillaUV5[mesh] = (mesh.uv5 != null) ? (Vector2[])mesh.uv5.Clone() : null;
            }

            // Vertex 0 is the planet core in this chunk's local frame.
            Vector3 center = verts[0];
            int N = verts.Length - 1;

            var dirs = new Vector2[N];
            var rad  = new double[N];
            var ang  = new double[N];
            for (int i = 0; i < N; i++)
            {
                Vector3 d = verts[i + 1] - center;
                rad[i] = Math.Sqrt(d.x * d.x + d.y * d.y);
                double a = Math.Atan2(d.y, d.x);
                if (a < 0) a += Math.PI * 2.0;
                ang[i] = a;
                dirs[i] = new Vector2((float)Math.Cos(a), (float)Math.Sin(a));
                // 用精确地表半径替代稀疏 chunk 顶点半径: 起伏星球上顶点插值漂移
                // 数百米, 与检测/HUD 失配 (50m 深的洞实测 470m). 海洋角从海平面起挖.
                double hx = SurfaceRadiusExact(a);
                if (hx > 0) rad[i] = hx;
                double osl = OceanSeaLevelIfOcean(a);
                if (osl > 0) rad[i] = osl;
            }
            // unwrap across the 0/2π seam so ang[] is monotonic; keeps step and any
            // linear angle scan correct for seam-spanning chunks (else step goes negative).
            for (int i = 1; i < N; i++)
                if (ang[i] < ang[i - 1]) ang[i] += Math.PI * 2.0;
            double step = N > 1 ? (ang[N - 1] - ang[0]) / (N - 1) : 0.01;

            bool anyCarve = false;

            // 列描述符 (含两端虚拟邻列, 让切口跨 chunk 边界无缝). 状态来自
            // ColumnState(): Shaft 开向地表, Tunnel 是封闭带, 整个 L 是一个形状.
            //
            // DENSIFY: 原生 chunk 列 ~3.3° 间隔, 0.5° 竖井要么消失要么成 3-6° 大豁口
            // (mesh 与 0.1° 采样 collider 失配 -> 洞口撞隐形墙). 在触碰洞穴的跨度内
            // 插 0.1° 子列. 两个护栏: (1) densifyRad 下限 0.001° (旧值可达 0.0003°,
            // 单 chunk 膨胀到 ~11000 列, 全星球重刻卡 1 分钟); (2) 只在探测命中的
            // span 内插 (大星球 10m 洞口现在只插几百列).
            double openRad = (CaveConfig.CaveOpeningM * 0.5) / Math.Max(rad[0], 1.0);
            double densifyRad = Math.Min(0.1 * Math.PI / 180.0, openRad / 3.0);
            // v0.11.71: 下限 0.001° -> 0.0002° (圆形笔刷凹坑 0.0036° 宽在 0.001°
            // 下只有 4 列 -> 锯齿明显; 0.0002° -> 18 列平滑). 安全性靠 MAX_TOTAL_COLS
            // 单 chunk 总列硬上限兜底 (v0.11.58 的 11000 列爆炸不再可能).
            // v0.12 预览分级: 拖拽 preview 用 10x 粗列距 + 更低上限 → 单 chunk 快 5-10x,
            // 松手全精度补齐 (列距仍保证圆形笔刷边缘可辨).
            const double DENSIFY_MIN_RAD = 0.0002 * Math.PI / 180.0;
            if (preview)
            {
                if (densifyRad < 0.002 * Math.PI / 180.0) densifyRad = 0.002 * Math.PI / 180.0;
                if (densifyRad > 0.01 * Math.PI / 180.0) densifyRad = 0.01 * Math.PI / 180.0;
            }
            if (densifyRad < DENSIFY_MIN_RAD) densifyRad = DENSIFY_MIN_RAD;
            const int MAX_TOTAL_COLS = 2000;   // v0.11.71 单 chunk 总列硬上限 (防 55° 宽 chunk 爆列)
            int maxTotalCols = preview ? 300 : MAX_TOTAL_COLS;   // v0.12 预览降列
            var seedAng = new List<double>();
            var seedH   = new List<double>();
            var seedVan = new List<int>();   // vanilla vertex index (UV reuse)
            for (int i = 0; i < N; i++)
            {
                seedAng.Add(ang[i]); seedH.Add(rad[i]); seedVan.Add(i);
                if (i < N - 1 && ang[i + 1] - ang[i] > densifyRad * 1.5)
                {
                    double gap = ang[i + 1] - ang[i];
                    int probe = Math.Max(3, (int)Math.Ceiling(gap / densifyRad));
                    int first = -1, last = -1;
                    for (int p = 1; p < probe; p++)
                    {
                        double t = ang[i] + gap * p / probe;
                        double hT = SurfaceRadiusExact(t);   // v0.11.79 与碰撞同源 H
                        if (hT <= 0) hT = rad[i];
                        if (ColumnState(t, hT) != ColState.Full || InAnyDig(t))
                        {
                            if (first < 0) first = p;
                            last = p;
                        }
                    }
                    if (first > 0)
                    {
                        double t0 = ang[i] + gap * (first - 1) / probe;
                        double t1 = ang[i] + gap * (last + 1) / probe;
                        if (t1 > ang[i + 1]) t1 = ang[i + 1];
                        int steps = Math.Max(1, (int)Math.Ceiling((t1 - t0) / densifyRad));
                        // v0.11.65 防御: 单带插列硬上限 (任何单位/配置 bug 不炸列数).
                        // 修复 1 (tunnelLen 单位) 后隧道带 0.027° 只插 ~30 列, 1500 是安全垫.
                        const int MAX_DENSIFY_STEPS = 1500;
                        if (steps > MAX_DENSIFY_STEPS) steps = MAX_DENSIFY_STEPS;
                        double inv = 1.0 / gap;
                        for (int s = 1; s < steps; s++)
                        {
                            // v0.11.71: 单 chunk 总列硬上限 (55° 宽地图视图 chunk 在
                            // 病态命中下可插到 4000+ 列 -> 3 万顶点 mesh 每次擦除重刻
                            // -> 卡顿 12-42s). 上限内列距已足以平滑圆形笔刷边缘.
                            if (seedAng.Count >= maxTotalCols) break;
                            double t = t0 + (t1 - t0) * s / steps;
                            // v0.11.79 FIX (用户 "红线准确可替代视觉/错位"): 插入列 H 用
                            // 精确地表半径 (与碰撞 sHprof 同源) 替代 chunk 顶点线性插值 --
                            // 起伏地形上插值 H 漂移数百米, 视觉洞壁与碰撞路径错位.
                            double hx = SurfaceRadiusExact(t);
                            if (hx <= 0) hx = rad[i] + (rad[i + 1] - rad[i]) * (t - ang[i]) * inv;
                            double osl = OceanSeaLevelIfOcean(t);
                            if (osl > 0) hx = osl;
                            seedAng.Add(t); seedH.Add(hx); seedVan.Add(i);
                        }
                    }
                }
            }

            var cols = new List<Col>();

            double aL = ang[0] - step;
            Col left = new Col
            {
                idx = -1, vanillaIdx = 0, angle = aL,
                dir = new Vector2((float)Math.Cos(aL), (float)Math.Sin(aL)),
                H = rad[0]
            };
            left.state = ColumnState(aL, rad[0]);
            cols.Add(left);

            int seedN = seedAng.Count;
            // v0.11.73 PERF: 抽稀 -- 高 LOD chunk 原始列可上万 (N=13703), CarveMesh
            // 全量处理 + 9.5 万顶点 mesh 提交 -> 单 chunk 0.5-1s. 超 MAX_TOTAL_COLS
            // 按 stride 抽稀 (上限内列距已足够平滑圆形笔刷边缘).
            if (seedAng.Count > maxTotalCols)
            {
                int orig = seedAng.Count;
                double stride = (double)orig / maxTotalCols;
                var na = new List<double>(); var nh = new List<double>(); var nv = new List<int>();
                int lastBucket = -1;
                for (int i = 0; i < orig; i++)
                {
                    int bucket = (int)(i / stride);
                    if (i == 0 || i == orig - 1 || bucket != lastBucket)
                    {
                        na.Add(seedAng[i]); nh.Add(seedH[i]); nv.Add(seedVan[i]);
                        lastBucket = bucket;
                    }
                }
                seedAng = na; seedH = nh; seedVan = nv;
                VCLog.Log($"[Carve] downsampled cols {orig}->{seedAng.Count}");
            }
            // v0.11.74 FIX: 循环边界必须用抽稀后的 seedAng.Count, 而不是抽稀前的
            // seedN. 否则抽稀后 seedAng 被替换为缩水版, s 走到新数组末尾之外 ->
            // ArgumentOutOfRangeException, CarveMesh 中途崩溃, 洞没刻出、mesh 未提交,
            // 视觉与碰撞不对齐且异常风暴拖慢游戏.
            if (seedAng.Count < 3)
            {
                VCLog.Log($"[Carve] WARN seedAng shrunk to {seedAng.Count} < 3, skip carve");
                return false;
            }
            int digCols = 0;   // v0.11.67 诊断: 角覆盖命中 dig 的列数 (上界, InAnyDig 是超集)
            for (int s = 0; s < seedAng.Count; s++)
            {
                double a = seedAng[s], h = seedH[s];
                Col c = new Col
                {
                    idx = s, vanillaIdx = seedVan[s], angle = a,
                    dir = new Vector2((float)Math.Cos(a), (float)Math.Sin(a)),
                    H = h
                };
                c.state = ColumnState(a, h);
                if (InAnyDig(a)) digCols++;
                if (c.state != ColState.Full || InAnyDig(a)) anyCarve = true;
                cols.Add(c);
            }

            double aR = ang[N - 1] + step;
            Col right = new Col
            {
                idx = seedN, vanillaIdx = N - 1, angle = aR,
                dir = new Vector2((float)Math.Cos(aR), (float)Math.Sin(aR)),
                H = rad[N - 1]
            };
            right.state = ColumnState(aR, rad[N - 1]);
            cols.Add(right);

            if (!anyCarve) return false; // no cave here -> leave vanilla mesh

            foreach (var c in cols) c.iv = IntervalsFor(c);

            // ----- emit geometry ------------------------------------------------
            // v0.11.31: reconstruct the NATIVE UV layout per channel (decompiled
            // Chunk.cs) instead of the old (angle/2PI, r/maxR) + nulled channels
            // that made cave areas recolor randomly. Vanilla surface verts keep
            // their exact UVs; interior verts reuse the column's surface values
            // where direction-only (uv2) or angle-only (uv.x), approximate the
            // rest (steep-rock otherData, water by radius).
            Vector2 uvC0 = Vector2.zero, uv2C0 = Vector2.zero, uv3C0 = Vector2.zero, uv4C0 = Vector2.zero, uv5C0 = Vector2.zero;
            if (sVanillaUV.TryGetValue(mesh, out var vuC0)  && vuC0  != null && vuC0.Length  > 0) uvC0  = vuC0[0];
            if (sVanillaUV2.TryGetValue(mesh, out var v2C0) && v2C0  != null && v2C0.Length  > 0) uv2C0 = v2C0[0];
            if (sVanillaUV3.TryGetValue(mesh, out var v3C0) && v3C0  != null && v3C0.Length  > 0) uv3C0 = v3C0[0];
            if (sVanillaUV4.TryGetValue(mesh, out var v4C0) && v4C0  != null && v4C0.Length  > 0) uv4C0 = v4C0[0];
            if (sVanillaUV5.TryGetValue(mesh, out var v5C0) && v5C0  != null && v5C0.Length  > 0) uv5C0 = v5C0[0];
            var newVerts = new List<Vector3>() { center };
            var newUV    = new List<Vector2>() { uvC0 };
            var newUV2   = new List<Vector2>() { uv2C0 };
            var newUV3   = new List<Vector2>() { uv3C0 };
            var newUV4   = new List<Vector2>() { uv4C0 };
            var newUV5   = new List<Vector2>() { uv5C0 };
            var terrainTris = new List<int>();
            var rockTris    = new List<int>();
            var vdict    = new Dictionary<long, int>();
            Vector2 c2 = new Vector2(center.x, center.y);
            double maxR = 1.0; foreach (var r in rad) if (r > maxR) maxR = r;

            // Column -> vanilla surface-vertex index (v[0]=core, v[col+1]=surface col).
            // Densified (0.1-deg) columns map to their LEFT vanilla neighbour, so
            // uv2/uv3 reuse a real surface sample and never index out of range.
            int SurfIndex(Col col) {
                if (col.idx == -1) return 0;          // left virtual col
                if (col.idx >= seedN) return N - 1;   // right virtual col
                return col.vanillaIdx;                // vanilla or densified col
            }

            // 原生 uv2 把方向按 planetTextureRotation 旋转后再投影; 旧重建丢旋转,
            // 有纹理旋转的星球(地球!)洞壁贴图采样错角 -> 缩/扭. 从缓存的第 0 列
            // 原生地表 uv2 反推旋转量: rotate(dir0)=(vanilla_uv2[1]-0.5)/halfCut.
            float uv2HalfCut = 0.5f;
            float texRot = 0f;
            {
                Vector2 dir0 = (dirs != null && dirs.Length > 0) ? dirs[0] : Vector2.up;
                if (sVanillaUV2.TryGetValue(mesh, out var v2c0) && v2c0 != null && v2c0.Length > 1)
                {
                    Vector2 dv = v2c0[1] - new Vector2(0.5f, 0.5f);
                    float mag = dv.magnitude;
                    if (mag > 1e-3f && mag < 1f) uv2HalfCut = mag;
                    if (uv2HalfCut > 1e-4f)
                    {
                        Vector2 rd0 = dv / uv2HalfCut;   // == rotate(dir0), unit
                        float aDir = (float)Math.Atan2(dir0.y, dir0.x);
                        float aRd  = (float)Math.Atan2(rd0.y, rd0.x);
                        texRot = aRd - aDir;
                    }
                }
            }

            int V(Col c, double r)
            {
                if (r <= 1e-4) return 0; // shared core vertex
                // key 量化到 0.1mm (r*10000): 旧 (long)Math.Round(r,4) 的 long 强转
                // 截断小数, rF 与 rF+0.5 会撞同一 key -> 顶点去重成一个 -> 洞底/洞顶
                // 带状四边形塌成退化细条 (擦除边界全是这种半米对).
                long key = ((long)c.idx << 40) | (long)Math.Round(r * 10000.0);
                if (vdict.TryGetValue(key, out int ex)) return ex;
                Vector2 p = c2 + c.dir * (float)r;
                int idx = newVerts.Count;
                newVerts.Add(new Vector3(p.x, p.y, 0f));
                int surf = SurfIndex(c);
                // 仅当 r 匹配本列表面半径 H 才算地表点 (densified 列也成立)
                bool isSurface = Math.Abs(r - c.H) < 0.5;
                // 洞内壁顶点按自身方向采样星球贴图 (旧代码整列拷贝左侧原生列的 uv2,
                // densified 墙每 0.1° 重复 3.3° 的贴图 -> 海陆错位/贴图被拽进洞).
                // 地表顶点保留该列原生 uv2, 与未雕刻地形像素级对齐.
                Vector2 u2;
                if (isSurface && surf >= 0 && sVanillaUV2.TryGetValue(mesh, out var v2s) && v2s != null && surf + 1 < v2s.Length)
                    u2 = v2s[surf + 1];
                else
                {
                    // v0.11.44: apply the recovered texture rotation so the cave
                    // wall samples the SAME direction the surface texture uses.
                    float a = (float)Math.Atan2(c.dir.y, c.dir.x) + texRot;
                    Vector2 rd = new Vector2((float)Math.Cos(a), (float)Math.Sin(a));
                    u2 = rd * uv2HalfCut + new Vector2(0.5f, 0.5f);
                }
                // 内壁顶点 uv.x 必须用同列地表点的原版 uv.x (= angle - scroll),
                // 而非 angle/(2π) 归一化: 原版 shader 用 frac(uv.x) 滚动, 量纲不同
                // 会让内壁采样偏移, 贴图"缩进洞里".
                Vector2 u;
                if (surf >= 0 && sVanillaUV.TryGetValue(mesh, out var vu) && vu != null && surf + 1 < vu.Length)
                    u = new Vector2(vu[surf + 1].x, 0f);
                else
                    u = new Vector2((float)(c.angle / (Math.PI * 2)), 0f);
                // uv3 (otherData): 复用同列地表样本 (陡度x + 纹理采样y), 内壁与地形融合
                Vector2 u3 = (surf >= 0 && sVanillaUV3.TryGetValue(mesh, out var v3) && v3 != null && surf + 1 < v3.Length)
                    ? v3[surf + 1]
                    : new Vector2(0f, 0f);
                newUV.Add(u); newUV2.Add(u2); newUV3.Add(u3);
                // uv4/uv5 (water): 仅原生有才重建, 内壁复用地表列值 (旧 (r-hint,0) 是垃圾)
                if (sVanillaUV4.TryGetValue(mesh, out var v4) && v4 != null)
                    newUV4.Add((surf >= 0 && surf + 1 < v4.Length) ? v4[surf + 1] : Vector2.zero);
                if (sVanillaUV5.TryGetValue(mesh, out var v5) && v5 != null)
                    newUV5.Add((surf >= 0 && surf + 1 < v5.Length) ? v5[surf + 1] : Vector2.zero);
                vdict[key] = idx;
                return idx;
            }

            // Quad A(lowAng,lowR) B(lowAng,highR) C(highAng,highR) D(highAng,lowR).
            // 绕序对齐原生 fan (朝外). 面向洞穴空气的面进 hole 子网格; 两侧皆实的
            // 带(外表皮/深部岩)留在地形子网格. dbl=true 双绕序, 洞内看也可见.
            void EmitQuad(int A, int B, int C, int D, List<int> dst, bool dbl)
            {
                dst.Add(A); dst.Add(D); dst.Add(C);
                dst.Add(A); dst.Add(C); dst.Add(B);
                if (dbl)
                {
                    dst.Add(A); dst.Add(C); dst.Add(D);
                    dst.Add(A); dst.Add(B); dst.Add(C);
                }
            }

            // 每列边界按两侧实心界面切半径轴. 面向洞穴空气的面进 hole 子网格,
            // 其余留地形子网格. 不只竖墙(sL!=sR), 洞底/洞顶(sL&&sR 紧贴空气的
            // 薄带)也要切掉, 否则洞底还顶着星球贴图 ("贴图对应洞底").
            const double AIR_EPS = 1e-3;
            // v0.11.64 PERF: 复用缓冲, 不每 band 新建 HashSet/List (3000+ 列
            // 时每列 2 次分配 -> 每 chunk 重刻数万 GC 对象, 大面积擦除时爆炸).
            var radiiSet = new HashSet<double>();
            var radiiList = new List<double>();
            // Shaft 列实心区间是 [0,rF], 无 H 端点 -> 上段竖井空腔 [rF,H] 没
            // 区间 -> 无面 -> 看穿天空. 补 H 及 ±0.5m 边界, 覆盖整个竖井空腔.
            void AddColRadii(Col col)
            {
                if (col.state == ColState.Full) return;
                if (col.H > 1.0) radiiSet.Add(col.H);
                double rf = FloorRadius(col.H);
                double rt = TunnelTopRadius(col.H);
                if (rf > 1.0) { radiiSet.Add(rf - 0.5); radiiSet.Add(rf + 0.5); }
                if (rt > rf + 1.0) { radiiSet.Add(rt - 0.5); radiiSet.Add(rt + 0.5); }
            }
            for (int b = 0; b < cols.Count - 1; b++)
            {
                Col L = cols[b], R = cols[b + 1];
                radiiSet.Clear(); radiiList.Clear();
                radiiSet.Add(0.0);
                foreach (var s in L.iv) { radiiSet.Add(s.Item1); radiiSet.Add(s.Item2); }
                foreach (var s in R.iv) { radiiSet.Add(s.Item1); radiiSet.Add(s.Item2); }
                AddColRadii(L); AddColRadii(R);
                foreach (var x in radiiSet) radiiList.Add(x);
                radiiList.Sort();
                for (int k = 0; k < radiiList.Count - 1; k++)
                {
                    double r1 = radiiList[k], r2 = radiiList[k + 1];
                    double mid = (r1 + r2) * 0.5;
                    bool sL = SolidAt(L.iv, mid), sR = SolidAt(R.iv, mid);
                    // sL&&sR 带算"贴洞"仅当紧邻洞穴空气(非地表上方空气): r2 上就是空气
                    // = 洞底; r1 下是空气 = 洞顶. 必须有厚度护栏: 无护栏时洞底以下
                    // 整个 [0,floorR] 岩体都匹配"r2 上方空气" -> 视觉直穿地心.
                    const double CAVE_BORDER_MAX_THICK = 2.0;  // meters
                    bool caveBorder =
                        sL && sR && (r2 - r1) < CAVE_BORDER_MAX_THICK &&
                        ((r2 + AIR_EPS < L.H && !SolidAt(L.iv, r2 + AIR_EPS)) ||
                         (r2 + AIR_EPS < R.H && !SolidAt(R.iv, r2 + AIR_EPS)) ||
                         (r1 - AIR_EPS > 0  && !SolidAt(L.iv, r1 - AIR_EPS)) ||
                         (r1 - AIR_EPS > 0  && !SolidAt(R.iv, r1 - AIR_EPS)));
                    if (sL != sR || caveBorder)
                    {
                    // 洞壁(墙/底/顶)用地形材质(地质模式下=地质, 地表=原生), 双面 --
                    // 否则洞里看: 透明 hole 看穿 / 单面朝外背面剔除 -> 洞底"消失",
                    // 往下看穿到地心 (面板 50m 看起来 4000m+). 只有 air-air 内腔
                    // 带(else 分支)保持暗色半透明.
                    EmitQuad(V(L, r1), V(L, r2), V(R, r2), V(R, r1), terrainTris, true);
                    }
                    else if (sL && sR)
                    {
                        // 实体带(洞底以下/洞顶以上的岩体): 地表模式=单面朝外(现状);
                        // 地质模式=双面, 洞里往下看得到地质岩体(洞底不"消失").
                        EmitQuad(V(L, r1), V(L, r2), V(R, r2), V(R, r1), terrainTris, sUnderground && sGeoMat != null);
                    }
                    else
                    {
                        // air-air 带(竖井/地道内部)原本无面 -> 从洞口看穿到天空(蓝).
                        // 补暗色双面, 视觉上挡住背景; 碰撞体不受影响, 火箭照飞.
                        EmitQuad(V(L, r1), V(L, r2), V(R, r2), V(R, r1), rockTris, true);
                    }
                }
            }

            // 防御: 三角形索引越界会被 Unity 拒收(并拖垮 FlightInfoDrawer 等下游).
            // 跳过雕刻保留原几何, 绝不提交坏 mesh.
            int maxIdx = 0;
            for (int i = 0; i < terrainTris.Count; i++) if (terrainTris[i] > maxIdx) maxIdx = terrainTris[i];
            for (int i = 0; i < rockTris.Count; i++) if (rockTris[i] > maxIdx) maxIdx = rockTris[i];
            if (maxIdx >= newVerts.Count)
            {
                VCLog.Log($"[Carve] SKIP invalid mesh maxIdx={maxIdx} >= verts={newVerts.Count} span=[{NormDeg(ang[0]):F1},{NormDeg(ang[N-1]):F1}] (kept vanilla)");
                return false;
            }
            if (newVerts.Count < 3 || terrainTris.Count < 3) return false;

            // 先全部构建再碰 mesh: 失败保留原几何. 整段赋值被 try 包住, 单个坏
            // chunk 绝不提交坏 mesh (下游 FlightInfoDrawer 会抛异常搞垮游戏).
            if (dryRun)
            {
                // v0.12 预热: 只入缓存, 不碰 mesh —— 地表模式视觉不受影响,
                // 进地下时 RecarveMeshes 命中 sCarvedGeo 直接上传.
                // v0.12b: preview 结果也入缓存 (FlushDig 松手视觉粗刻后进地下
                // 直接上传, 不重刻; 预热/精确刻后覆盖为精确).
                try { sCarvedGeo[mesh] = MakeCarvedGeo(mesh, newVerts, newUV, newUV2, newUV3, newUV4, newUV5, terrainTris, rockTris); }
                catch { }
                return true;
            }
            try
            {
                mesh.Clear();
                mesh.vertices = newVerts.ToArray();
                mesh.uv = newUV.ToArray();
                mesh.uv2 = newUV2.ToArray();
                // 仅原生带这些通道才重建 (hasWater / useTerrainUV), 否则留 null;
                // 通道长度始终对齐新顶点数.
                mesh.uv3 = sVanillaUV3.ContainsKey(mesh) ? newUV3.ToArray() : null;
                mesh.uv4 = sVanillaUV4.ContainsKey(mesh) ? newUV4.ToArray() : null;
                mesh.uv5 = sVanillaUV5.ContainsKey(mesh) ? newUV5.ToArray() : null;
                // 双子网格: 0=地形(星球皮/地质岩), 1=全部洞穴面(暗色 hole 材质).
                // 无 hole 面则退回单子网格.
                bool hasHole = rockTris.Count > 0;
                mesh.subMeshCount = hasHole ? 2 : 1;
                mesh.SetTriangles(terrainTris.ToArray(), 0);
                if (hasHole) mesh.SetTriangles(rockTris.ToArray(), 1);
                // 子网格 1 绑 hole 材质, 子网格 0 保留 SFS 地形材质
                if (sTerrainRenderer.TryGetValue(mesh, out Renderer rnd) && rnd != null)
                {
                    Material baseMat = sUnderground ? sGeoMat : ((rnd.materials != null && rnd.materials.Length > 0) ? rnd.materials[0] : rnd.material);
                    if (baseMat == null) baseMat = rnd.material;
                    rnd.materials = hasHole ? new Material[] { baseMat, GetHoleMat() } : new Material[] { baseMat };
                }
                mesh.RecalculateNormals();
                mesh.RecalculateBounds();
            }
            catch (Exception ex)
            {
                try
                {
                    if (sVanillaVerts.TryGetValue(mesh, out Vector3[] vvanilla))
                    {
                        mesh.vertices = vvanilla;
                        mesh.triangles = sVanillaTris[mesh];
                        RestoreVanillaUV(mesh);
                    }
                    RestoreTerrainMaterial(mesh);
                }
                catch { }
                VCLog.Log($"[Carve] assignment failed, kept vanilla: {ex.Message} span=[{NormDeg(ang[0]):F1},{NormDeg(ang[N-1]):F1}]");
                return false;
            }
            // 提交成功 → 入缓存 (带版本戳; dig/配置变更后上传前校验失效)
            // v0.12 预览不入缓存: 低密度结果绝不污染进地下/松手的精确上传
            if (!preview)
            {
                try { sCarvedGeo[mesh] = MakeCarvedGeo(mesh, newVerts, newUV, newUV2, newUV3, newUV4, newUV5, terrainTris, rockTris); }
                catch { }
            }

            // ---- per-chunk summary (逐列详情并入汇总行, 减日志量) ---------------
            if (VCLog.AllowChunkLog())
            {
                double rF = FloorRadius(rad[0]);
                double rT = TunnelTopRadius(rad[0]);
                int cShaft = 0, cTun = 0;
                foreach (var c in cols) { if (c.state == ColState.Shaft) cShaft++; else if (c.state == ColState.Tunnel) cTun++; }
                VCLog.Log($"[Carve] spanDeg=[{NormDeg(ang[0]):F1},{NormDeg(ang[N-1]):F1}] H={rad[0]:F1} rFloor={rF:F1} rTop={rT:F1} N={N} Shaft={cShaft} Tunnel={cTun} digCols={digCols} verts={newVerts.Count} tTris={terrainTris.Count} rTris={rockTris.Count}");
            }
            return true;
        }

        // v0.12 提前加载: 组装雕刻结果缓存 (带版本戳)
        static CarvedGeo MakeCarvedGeo(Mesh mesh, List<Vector3> newVerts, List<Vector2> newUV, List<Vector2> newUV2, List<Vector2> newUV3, List<Vector2> newUV4, List<Vector2> newUV5, List<int> terrainTris, List<int> rockTris)
        {
            var g = new CarvedGeo();
            g.verts = newVerts.ToArray();
            g.terrainTris = terrainTris.ToArray();
            g.rockTris = (rockTris != null && rockTris.Count > 0) ? rockTris.ToArray() : null;
            g.uv = newUV.ToArray();
            g.uv2 = newUV2.ToArray();
            g.uv3 = (sVanillaUV3.ContainsKey(mesh) && newUV3 != null) ? newUV3.ToArray() : null;
            g.uv4 = (sVanillaUV4.ContainsKey(mesh) && newUV4 != null) ? newUV4.ToArray() : null;
            g.uv5 = (sVanillaUV5.ContainsKey(mesh) && newUV5 != null) ? newUV5.ToArray() : null;
            g.digVer = sDigVer;
            g.cfgVer = sCfgVer;
            // v0.12: 预算法线/包围盒 (面积加权面法线, O(N)); 上传时直接赋值免 Recalculate.
            // dryRun 预热也可用: 与 mesh 提交无关, 纯几何计算.
            try
            {
                List<int> allTris = new List<int>(g.terrainTris.Length + (g.rockTris?.Length ?? 0));
                allTris.AddRange(g.terrainTris);
                if (g.rockTris != null) allTris.AddRange(g.rockTris);
                g.normals = ComputeNormals(g.verts, allTris.ToArray());
                g.bounds = ComputeBounds(g.verts);
            }
            catch { g.normals = null; }
            return g;
        }

        // 面积加权面法线 (Unity RecalculateNormals 的廉价替代, 可离线/干燥计算)
        static Vector3[] ComputeNormals(Vector3[] verts, int[] tris)
        {
            Vector3[] n = new Vector3[verts.Length];
            for (int i = 0; i < tris.Length; i += 3)
            {
                int a = tris[i], b = tris[i + 1], c = tris[i + 2];
                Vector3 ab = verts[b] - verts[a];
                Vector3 ac = verts[c] - verts[a];
                Vector3 cr = Vector3.Cross(ab, ac);
                n[a] += cr; n[b] += cr; n[c] += cr;
            }
            for (int i = 0; i < n.Length; i++)
            {
                if (n[i].sqrMagnitude > 1e-12f) n[i].Normalize();
                else n[i] = Vector3.up;
            }
            return n;
        }

        static Bounds ComputeBounds(Vector3[] verts)
        {
            Vector3 mn = verts[0], mx = verts[0];
            for (int i = 1; i < verts.Length; i++)
            {
                mn = Vector3.Min(mn, verts[i]);
                mx = Vector3.Max(mx, verts[i]);
            }
            Vector3 c = (mn + mx) * 0.5f, s = mx - mn;
            if (s.sqrMagnitude < 1e-12f) s = Vector3.one;
            return new Bounds(c, s);
        }

        // v0.12 提前加载: 从缓存直接上传雕刻结果 (免重算). 版本失效返回 false → 走 CarveMesh.
        static bool UploadCarvedGeo(Mesh mesh, CarvedGeo g)
        {
            if (g == null || g.verts == null || g.verts.Length < 3) return false;
            if (g.digVer != sDigVer || g.cfgVer != sCfgVer) return false;
            mesh.Clear();
            mesh.vertices = g.verts;
            mesh.uv = g.uv;
            mesh.uv2 = g.uv2;
            mesh.uv3 = g.uv3;
            mesh.uv4 = g.uv4;
            mesh.uv5 = g.uv5;
            bool hasHole = g.rockTris != null && g.rockTris.Length > 0;
            mesh.subMeshCount = hasHole ? 2 : 1;
            mesh.SetTriangles(g.terrainTris, 0);
            if (hasHole) mesh.SetTriangles(g.rockTris, 1);
            if (sTerrainRenderer.TryGetValue(mesh, out Renderer rnd) && rnd != null)
            {
                Material baseMat = sUnderground ? sGeoMat : ((rnd.materials != null && rnd.materials.Length > 0) ? rnd.materials[0] : rnd.material);
                if (baseMat == null) baseMat = rnd.material;
                rnd.materials = hasHole ? new Material[] { baseMat, GetHoleMat() } : new Material[] { baseMat };
            }
            // v0.12: 用缓存法线/包围盒, 免 Recalculate (进地下上传更快)
            if (g.normals != null && g.normals.Length == g.verts.Length) mesh.normals = g.normals;
            else mesh.RecalculateNormals();
            // v0.12.x FIX: 保留原包围盒而非雕刻后的缩小包围盒. 雕刻删掉洞区顶点会让
            // bounds 变小, SFS DynamicTerrain 依据 mesh.bounds 判定 chunk 是否需要重建,
            // 变小触发它不断重新生成同一 chunk (日志 [Ctor] LOD=8..12 carved=True 刷屏 +
            // [Carve] 同 chunk 每 0.13s 重刻 = "一直重建"). 顶点/三角形仍是洞, bounds
            // 只是 culling AABB, 恢复原值视觉/碰撞不受影响, SFS 也不再因 bounds 变化重建.
            if (sVanillaVerts.TryGetValue(mesh, out Vector3[] vvan) && vvan != null && vvan.Length > 2)
                mesh.bounds = ComputeBounds(vvan);
            else
                mesh.bounds = g.bounds;
            return true;
        }

        // ---- Diagnostics: dump the intended cave shape on paper -------------
        public static void DumpConfig()
        {
            VCLog.Log($"[Config] Entrance={CaveConfig.EntranceDeg} Opening(m)={CaveConfig.CaveOpeningM} Depth(m)={CaveConfig.CaveDepthM} TunnelHt(m)={CaveConfig.CaveTunnelHtM} TunnelLen(m)={CaveConfig.CaveTunnelLenM} MinShaftDeg={CaveConfig.MinShaftDeg} Enabled={CaveConfig.Enabled}");
        }

        public static void DumpPlan()
        {
            DumpPlan(15); // concise by default (24 lines)
        }

        public static void DumpPlan(int stepDeg)
        {
            DumpConfig();
            VCLog.Log($"==== CAVE PLAN (angle -> state, step {stepDeg}deg; opening {CaveConfig.CaveOpeningM}m -> {(CaveConfig.CaveOpeningM / 2.0 / 100000.0 * 180.0 / Math.PI):F4}deg half-width at H=100000, depth {CaveConfig.CaveDepthM}m, tunnel {CaveConfig.CaveTunnelLenM}m) ====");
            for (int d = 0; d < 360; d += stepDeg)
            {
                double a = d * Math.PI / 180.0;
                var st = ColumnState(a, 100000.0); // H=100k units (~a mid-size 5%-scale body)
                VCLog.Log($"  {d,3}deg -> {st}");
            }
            VCLog.Log("==== END PLAN ====");
            VCLog.Flush();
        }

        // ---- small math helpers ---------------------------------------------
        public static double NormDeg(double rad)
        {
            double d = rad * 180.0 / Math.PI;
            d = ((d % 360.0) + 360.0) % 360.0;
            return d;
        }
        static double RadiusOf(Vector3 v, Vector3 c)
        {
            double dx = v.x - c.x, dy = v.y - c.y;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        // 当前活动星球 (ViewLocation.planet 已是 Planet 实例, 非 Variable 包装).
        static SFS.WorldBase.Planet CurrentPlanet()
        {
            if (WorldView.main != null && WorldView.main.ViewLocation != null)
                return WorldView.main.ViewLocation.planet;
            return null;
        }

        // 地表半径权威来源 —— 替代脆弱的 mesh 顶点距离推算.
        // 顶点距离在 LOD=0 远景 chunk 会崩坏到 0~120000, 污染 sRadiusHint 与所有
        // 米->弧度换算. 这里优先用 3600 点精确高度场 (含地形起伏), 否则星球纯半径兜底.
        static double SurfaceRadiusAt(AngSpan sp)
        {
            double aMid = (sp.from > sp.to)
                ? sp.from + (Math.PI * 2.0 - sp.from + sp.to) * 0.5
                : (sp.from + sp.to) * 0.5;
            double h = SurfaceRadiusExact(NormRad(aMid));
            if (h > 1.0) return h;
            var p = CurrentPlanet();
            return (p != null) ? p.Radius : 300000.0;
        }
    }
}
