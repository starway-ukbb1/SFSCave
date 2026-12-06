using System;
using System.Collections.Generic;
using System.Linq;
using SFS.World;
using SFS.World.Terrain;
using SFS.WorldBase;
using UnityEngine;

namespace SFSCave
{
    // 运行时登记表 + 两阶段刷新。
    //
    // 为什么需要登记表：SFS 的 DynamicTerrain 没有 UpdateTerrain，chunk 只在构造器里建一次。
    // 想让挖出来的洞立刻见效，只能把已建好的 chunk 记下来，之后自己原地改写。
    //
    // 两阶段（先渲染、再重建）：
    //   渲染   RenderVisual()      只改 mesh。便宜，拖拽笔刷时每帧调用，保证手感跟手。
    //   重建   RebuildColliders()  重算并改写碰撞体。较贵，松手/提交时调用一次。
    public static class CaveRuntime
    {
        class VisualEntry
        {
            public Chunk chunk;
            public Planet planet;
            public double from;
            public int lod;
            public double size;      // 该 chunk 的角宽（归一化）。登记时算一次，别每帧重算
            public int segments;     // 基底采样段数。lod/size 定了就不变，登记时算一次
            public bool modified;    // 网格是否被我们改写过（无洞且没改过的 chunk 可以跳过重铺）
            // v0.4.34：脏标记。记录上次按哪个笔画版本处理过这个文件；版本没变就复用上次的网格。
            // -1 = 从未处理（新登记的块必走一次）。
            public int lastAppliedVersion = -1;
        }

        class ColliderEntry
        {
            public GameObject go;
            public PolygonCollider2D collider;
            public Planet planet;
            public double from;
            public double size;
            public Vector2 position;   // 原生碰撞体的局部坐标原点（points 相对它）

            // 最近一次 ApplyCollider 的结果，给诊断面板/日志用。
            public int redPathCount;       // 该块自建碰撞体 path 数（0 = 没有顶板）
            public int sampleCount;        // 该块采样角数
            public int cavityPoints;       // 含空腔的采样点数
            public int layerCount;         // 检出实体层数（红区+悬空岛）
            public Vector2[][] lastPaths;  // 最近一次 BuildShadowPaths 发出的 path（debug 红区严格复用）
            // v0.4.50：本块漏网可疑细丝段（debug 黄色标记缓存）
            public CaveShape.SuspectSpur[] lastSuspects;
            // v0.4.34：脏标记。碰撞几何只随笔画版本变化；版本没变则不重采样、不 SetPath。
            public int lastAppliedVersion = -1;
        }

        static readonly List<VisualEntry> visuals = new List<VisualEntry>();
        static readonly List<ColliderEntry> colliders = new List<ColliderEntry>();

        // 行星中心（渲染帧世界坐标）。【每次现算，绝不缓存】。
        //
        // 推导来自地形顶点本身：
        //   worldPos(v) = terrainTransform.position + (planetLocal - offsetV)
        //               = [terrainTransform.position - offsetV] + planetLocal
        //   而 worldPos(v) 也应 = planetCenter + planetLocal
        //   ⇒ planetCenter = terrainTransform.position - terrainTransform.localPosition
        //
        // 为什么不能缓存（哪怕是投票缓存）：
        //   这个值是「渲染帧世界坐标」，而 SFS 用浮动原点 positionOffset 把镜头附近
        //   保持在小数值。飞船一传送（比如跳到星球另一端），positionOffset 整个换掉，
        //   所有 chunk 的 transform.position 跟着变 —— 缓存的中心立刻过期，
        //   而且错的是【整个传送距离】。表现就是「传送一大段距离后笔画画不出来」。
        //   投票制还会放大它：旧候选攒了成千上万票，传送后新位置的新候选只有 1 票，
        //   永远选不出正确的中心。
        //
        // 为什么仍有多个候选：登记表里混着两组 chunk ——
        //   一组 DynamicTerrain 在行星真实位置（世界视图），一组在原点（初始加载/其它场景）。
        //   现算也会同时算出两类，所以保留候选集，按「光标半径是否≈行星半径」挑。
        static readonly List<Vector2> centerCandidates = new List<Vector2>();

        static bool CollectCenters(Planet planet, List<Vector2> result)
        {
            result.Clear();
            for (int i = 0; i < visuals.Count; i++)
            {
                var e = visuals[i];
                if (e.planet != planet || e.chunk == null || e.chunk.terrainTransform == null) continue;

                Vector3 offsetV = e.chunk.terrainTransform.localPosition;
                Vector3 wp = e.chunk.terrainTransform.position;
                Vector2 c = new Vector2(wp.x - offsetV.x, wp.y - offsetV.y);

                bool dup = false;
                for (int j = 0; j < result.Count; j++)
                    if ((result[j] - c).sqrMagnitude < 1f) { dup = true; break; }   // 1m 内算同一个
                if (!dup) result.Add(c);
            }
            return result.Count > 0;
        }

        public static bool TryGetCenter(Planet planet, out Vector2 center)
        {
            center = Vector2.zero;
            return planet != null && CollectCenters(planet, centerCandidates) &&
                   (center = centerCandidates[0]) == center;
        }

        // 带光标校验的取中心：用「光标到候选中心的距离是否≈行星半径」现场挑。
        // 因为是现算的，传送之后立刻就是对的，不需要纠偏、也不会残留旧值。
        public static bool TryGetCenter(Planet planet, Vector2 worldHit, out Vector2 center)
        {
            center = Vector2.zero;
            if (planet == null || !CollectCenters(planet, centerCandidates)) return false;

            center = centerCandidates[0];
            if (centerCandidates.Count == 1) return true;

            double R = planet.Radius;
            double best = Math.Abs((worldHit - center).magnitude - R);
            if (best <= R * 0.5) return true;      // 第一个就自洽，直接用

            for (int i = 1; i < centerCandidates.Count; i++)
            {
                double err = Math.Abs((worldHit - centerCandidates[i]).magnitude - R);
                if (err < best) { best = err; center = centerCandidates[i]; }
            }
            return true;
        }

        // 该行星在 from 这一分格上是否已有活着的碰撞体块（原生或自建都算）。
        // 用它做去重，而不是记一个 HashSet：场景重载后旧 GO 会被销毁，
        // 死键留着会导致同一角度永远补不出碰撞体。
        static bool HasColliderAt(Planet planet, double from)
        {
            // 归一化后比较：原生块的 from = angularChunkSize × index，
            // 而 index 由 (int) 截断得来，可能落到 [0,1) 之外（火箭在 0° 附近时为负）。
            double target = Norm01(from);

            for (int i = 0; i < colliders.Count; i++)
            {
                var e = colliders[i];
                if (e.planet != planet || e.go == null) continue;
                if (Math.Abs(Norm01(e.from) - target) < 1e-12) return true;
            }
            return false;
        }

        // 归一化到 [0,1)
        static double Norm01(double v)
        {
            v %= 1.0;
            return v < 0 ? v + 1.0 : v;
        }

        // 按原生 TerrainColliderManager.Chunk 的构造流程，把笔画扫过的碰撞体分格补齐。
        //
        // 为什么要造：原生只在 |火箭位置| < Radius + maxTerrainHeight + 火箭半径 时
        // 才生成碰撞体块（TerrainColliderModule:33），超出就 Clear() 掉整颗星球的。
        //
        // 为什么必须造【每一块】而不是只造中点那块：
        // 分格角宽是固定值（约 20m 弧长）。凑近时屏幕横跨几百米，一条笔画能扫过
        // 5~25 块，只造中间那块 = 其余部分没有物理，表现就是"凑近了不好创建"；
        // 缩远时原生碰撞体被清空，笔画需要的那块恰好就是唯一要紧的，反而丝滑。
        // 返回实际新建的块数。
        public static int TryMakeColliderFor(Planet planet, CaveStore.Stroke stroke)
        {
            if (!CaveConfig.autoCreateCollider) return 0;
            if (planet == null || stroke == null) return 0;
            if (TerrainColliderManager.main == null) return 0;
            if (!HasTerrain(planet) || !planet.data.terrain.collider) return 0;

            double step;
            try { step = TerrainColliderManager.GetAngularChunkSize(planet); }
            catch (Exception e) { CaveLog.Ex(e, "GetAngularChunkSize"); return 0; }
            if (!(step > 0) || step > 0.5) return 0;

            // 笔画角向范围折算成分格 index。与原生对齐：from 取 step 的整数倍，
            // 造出来的块和原生块共用同一套分格，不会错位、不会重复。
            //
            // 【单位陷阱，改过一次】step 是【归一化】角宽（0..1）——
            // 原生是 new Chunk(angularChunkSize * index, angularChunkSize, ...)，
            // 而 NormTau() 返回的是【弧度】0..2π。直接 NormTau/step 会大出 2π 倍，
            // index 能到 60 多万；GetTerrainPoints 里又做 (from+1)%1 归一化，
            // 于是块被甩到完全不相干的角度 —— 表现就是"原生碰撞和自建碰撞接不上、有缝"。
            // 必须先把弧度折回归一化。
            int i0 = (int)Math.Floor(NormTau(stroke.thetaMid - stroke.thetaHalf) / TAU / step);
            int i1 = (int)Math.Floor(NormTau(stroke.thetaMid + stroke.thetaHalf) / TAU / step);
            if (i1 < i0) i1 += (int)Math.Ceiling(1.0 / step);        // 跨 0°

            int count = i1 - i0 + 1;
            int span = count;          // 笔画实际扫过的分格数（给日志用，下面会被收窄）
            int made = 0;

            // 超上限就往中点收，别一口气造几千块
            if (count > CaveConfig.maxAutoColliders)
            {
                int center = (int)Math.Floor(NormTau(stroke.thetaMid) / TAU / step);
                int half = CaveConfig.maxAutoColliders / 2;
                i0 = center - half;
                i1 = center + half;
                count = CaveConfig.maxAutoColliders;
            }

            for (int index = i0; index <= i1; index++)
            {
                double from = step * index;
                if (HasColliderAt(planet, from)) continue;

                try
                {
                    var pts = planet.data.terrain.GetTerrainPoints(from, step, 11, true, true, planet,
                        out Double2 position, out var angles, out var heights);

                    var go = new GameObject("CaveCollider");
                    go.transform.SetParent(TerrainColliderManager.main.transform, false);
                    go.layer = TerrainColliderManager.main.gameObject.layer;

                    // 必须跟随浮动原点，否则飞船飞远触发 positionOffset 平移后，
                    // 这块碰撞体会留在原地 —— 洞的碰撞整体错位。
                    var follow = go.AddComponent<CaveColliderFollow>();
                    follow.position = position;
                    follow.Apply();

                    var pc = go.AddComponent<PolygonCollider2D>();
                    int n = pts.points.Length;
                    var p2 = new Vector2[n];
                    for (int i = 0; i < n; i++)
                        p2[i] = new Vector2(pts.points[i].x, pts.points[i].y);
                    pc.points = p2;

                    RegisterCollider(go, pc, planet, from, step, ColliderOffset(go));
                    made++;
                }
                catch (Exception e)
                {
                    CaveLog.Ex(e, "TryMakeColliderFor");
                }
            }

            if (made > 0)
                CaveLog.Info($"自建碰撞体 [{planet.codeName}]：笔画扫过 {span} 块分格，新建 {made} 块" +
                             (span > CaveConfig.maxAutoColliders
                                 ? $"（超上限 {CaveConfig.maxAutoColliders}，只造中点附近；其余等飞过去时原生补）"
                                 : ""));
            return made;
        }

        // ---------------- 地下模式 ----------------
        // 玩家高度 < 0（0 米基准面以下）即视为地下。由 CaveBrush 每帧喂进来。
        // Location.Height = |position| − planet.Radius，正是「0 米以上的高度」。
        public static bool Underground { get; private set; }
        public static int GeoLayer { get; private set; } = -1;

        static Planet geoPlanet;

        public static void UpdateUnderground(bool underground, Planet planet, double radius)
        {
            int layer = (underground && planet != null) ? CaveGeoTexture.LayerFor(planet, radius) : -1;

            if (underground == Underground && layer == GeoLayer && planet == geoPlanet) return;

            Underground = underground;
            GeoLayer = layer;
            geoPlanet = planet;

            ApplyWaterVisibility();
            ApplyPlanetTexture();

            if (underground)
                CaveLog.Info($"地下模式 [{planet.codeName}]：深度占半径 " +
                             $"{(1.0 - radius / planet.Radius) * 100.0:F2}% → {CaveGeoTexture.LayerNames[layer]}层");
            else
                CaveLog.Info($"地下模式关闭 [{planet.codeName}]：贴图恢复为星球图");
        }

        // 水面网格跟着地下状态开关（边沿触发，只在状态翻转时扫一遍 chunk）。
        // 之前是无条件隐藏 —— 海面上也不画水了，跟"0 米以下才禁用水"不符。
        static void ApplyWaterVisibility()
        {
            if (!CaveConfig.disableWater) return;

            for (int i = 0; i < visuals.Count; i++)
            {
                var e = visuals[i];
                var wt = e.chunk != null ? e.chunk.waterTransform : null;
                if (wt != null) wt.gameObject.SetActive(!Underground);
            }
        }

        // 星球贴图 ↔ 地下分层图（地壳/地幔/地核，按深度选）。
        // terrainMaterial 是 public 字段，_PlanetTexture 就是 uv2 采的那张星球图。
        // planet.planetTexture 存着原始贴图，用于回到地表时恢复。
        static void ApplyPlanetTexture()
        {
            Planet planet = geoPlanet;
            if (planet == null || !HasTerrain(planet)) return;
            var mat = planet.terrainMaterial;
            if (mat == null) return;

            if (GeoLayer < 0)
            {
                if (planet.planetTexture != null)
                    mat.SetTexture("_PlanetTexture", planet.planetTexture);
                return;
            }

            var tex = CaveGeoTexture.Get(planet, GeoLayer);
            if (tex != null) mat.SetTexture("_PlanetTexture", tex);
        }

        // 最近一次耗时统计（给屏幕叠加显示用）
        public static double lastVisualMs;
        public static double lastColliderMs;
        public static int lastVisualChunks;
        public static int lastColliderChunks;

        // v0.4.15 诊断：拖拽渲染时「匹配到 N 个 chunk，其中几个真有洞、几个真重铺」。
        // 用来判断瓶颈是过滤太松（白重建无洞 chunk）还是单 chunk 重建太慢。
        public static int statVisCavityChunks;    // 本次渲染中 cavities 非空腔的 chunk 数
        public static int statVisRebuiltChunks;   // 本次渲染中真正 Clear+重铺 mesh 的 chunk 数
        public static double statVisSampleMs;     // SampleRange 累计耗时
        public static double statVisMeshMs;       // 三套 mesh 重建累计耗时
        // v0.4.47：mesh 内部四段细分（诊断耳切优化收益，默认汇总在 statVisMeshMs 里）
        public static double statMeshCoreMs;      // 核心层 BuildCoreMesh + 上传
        public static double statMeshUfMs;        // 上覆层 BuildUFPaths（采样+分层+切除）
        public static double statMeshTriMs;       // BuildShadowMeshFromPaths 三角化 + UV
        public static double statMeshUploadMs;    // 两套 mesh 的 Clear/vertices/triangles/normals

        // 自建碰撞体汇总统计（给诊断面板用）。
        // RebuildColliders() 跑完后刷新，反映"当前扫描到的全局状态"而非单块。
        public static int statRegisteredChunks;    // 已登记的碰撞块总数
        public static int statChunksWithRed;       // 其中含自建 path 的块数
        public static int statTotalRedPaths;       // 自建 path 总数（= 实际碰撞体个数）
        public static int statMaxPathsPerChunk;    // 单块最多 path 数（U 形接缝诊断关键）
        public static int statSamplePoints;        // 参与采样的角度总数
        public static int statCavityPoints;        // 命中空腔的采样点数
        public static int statRedLayers;           // 检出的实体层（红区+悬空岛）总数

        // ---------- 登记（由 CavePatch 在两次注入里调用） ----------
        public static void RegisterVisual(Chunk chunk, Planet planet, double from, int lod)
        {
            if (chunk == null || planet == null) return;

            // 角宽在登记时算一次。ChunkOverlapsStroke 每个笔画点都要过一遍全部 chunk
            // （实测 418 个），原来在这里调 GetChunkSize_Angular 就是几百次额外调用/点。
            double size = planet.data != null && planet.data.terrain != null
                ? planet.data.terrain.GetChunkSize_Angular(8, lod) : 0.0;

            visuals.Add(new VisualEntry
            {
                chunk = chunk, planet = planet, from = from, lod = lod, size = size,
                segments = size > 0 ? SegmentsFor(planet, size, lod) : 0
            });

            if (chunk.terrainTransform == null) return;

            // 记下地形根节点，供笔画轨迹可视化挂载（锁定用）。
            // 只存 Transform 引用，位置是现读的，传送后不会过期。
            if (chunk.terrainTransform.parent != null)
                planetRoots[planet.codeName] = chunk.terrainTransform.parent;

            // 地下模式下新登记的 chunk 也要立刻把水面藏掉。
            // 之前只在"进出地下"那一瞬扫一遍已登记的块，
            // 之后再生成的块（飞过去时 LOD 变了就会新建）会带着水面冒出来，
            // 表现为"地下模式里海洋遮罩没去掉"。
            if (CaveConfig.disableWater && chunk.waterTransform != null)
                chunk.waterTransform.gameObject.SetActive(!Underground);

            if (centersLogged.Add(planet.codeName))
                CaveLog.Info($"地形已登记 [{planet.codeName}]，半径={planet.Radius:F0}m（中心为现算值，不再缓存）");
        }

        static readonly HashSet<string> centersLogged = new HashSet<string>();

        public static void RegisterCollider(GameObject go, PolygonCollider2D pc, Planet planet,
            double from, double size, Vector2 position)
        {
            if (go == null || pc == null || planet == null) return;
            colliders.Add(new ColliderEntry
            {
                go = go,
                collider = pc,
                planet = planet,
                from = from,
                size = size,
                position = position
            });
        }

        // ---------- 阶段一：只渲染 ----------
        public static void RenderVisual(Planet planet)
        {
            RenderVisualFiltered(planet, null);
        }

        // only != null 时，只重建与这条笔画角向范围重叠的 chunk。
        //
        // 两道过滤缺一不可：
        //   1) LOD：登记表里躺着该行星所有层级的 chunk（实测 418 个），
        //      低 LOD 那些登记进来只是为了取行星中心，不该参与渲染。
        //   2) 角向重叠：一条笔画只覆盖极窄的角度，没必要惊动其余 chunk。
        // 没这两道过滤时，每采一个点要 ~9.9 秒，拖拽直接被饿死。
        static void RenderVisualFiltered(Planet planet, CaveStore.Stroke only)
        {
            if (planet == null) return;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            int count = 0;
            statVisCavityChunks = 0;
            statVisRebuiltChunks = 0;
            statVisSampleMs = 0;
            statVisMeshMs = 0;
            // v0.4.47：四段细分计时清零
            statMeshCoreMs = 0;
            statMeshUfMs = 0;
            statMeshTriMs = 0;
            statMeshUploadMs = 0;
            CaveShape.perfBuildUfMs = 0;
            CaveShape.perfEmitMs = 0;
            CaveShape.perfFilterMs = 0;
            CaveShape.perfSpurMs = 0;
            CaveShape.perfEmitCalls = 0;
            CaveShape.perfEmitVerts = 0;
            CaveShape.perfEmitLoopMs = 0;
            CaveShape.perfEmitSimplifyMs = 0;
            CaveShape.perfEmitDecimateMs = 0;
            CaveShape.perfEmitEndcapMs = 0;
            CaveShape.perfEmitExpandMs = 0;
            CaveShape.perfEmitAreaMs = 0;

            for (int i = visuals.Count - 1; i >= 0; i--)
            {
                var e = visuals[i];
                if (e.planet != planet || !VisualAlive(e)) continue;
                if (e.lod < CaveConfig.minLod) continue;
                if (only != null && !ChunkOverlapsStroke(e, planet, only)) continue;

                try { ApplyVisual(e); count++; }
                catch (Exception ex) { Debug.LogException(ex); }
            }
            PruneVisuals();

            sw.Stop();
            lastVisualMs = sw.Elapsed.TotalMilliseconds;
            lastVisualChunks = count;
            if (count > 0)
            {
                CaveLog.Timing($"渲染 {planet.codeName} × {count} chunk（有洞 {statVisCavityChunks} 重铺 {statVisRebuiltChunks}）" +
                    $" 采样 {statVisSampleMs:F0}ms + 建网格 {statVisMeshMs:F0}ms", lastVisualMs);
                // v0.4.47：建网格四段细分，定位耳切优化收益
                CaveLog.Info($"[网格细分] 核心={statMeshCoreMs:F0}ms UF+切除={statMeshUfMs:F0}ms " +
                    $"三角化={statMeshTriMs:F0}ms 上传={statMeshUploadMs:F0}ms");
                if (CaveShape.ufPathPerfDiag)
                {
                    CaveLog.Info($"[UF细分] BuildUF={CaveShape.perfBuildUfMs:F0}ms Emit={CaveShape.perfEmitMs:F0}ms " +
                        $"过滤全程={CaveShape.perfFilterMs:F0}ms 其中细刺切除={CaveShape.perfSpurMs:F0}ms");
                    CaveLog.Info($"[Emit细分] 调用={CaveShape.perfEmitCalls}次 顶点={CaveShape.perfEmitVerts} " +
                        $"建环={CaveShape.perfEmitLoopMs:F0} 简化1={CaveShape.perfEmitSimplifyMs:F0} " +
                        $"抽稀={CaveShape.perfEmitDecimateMs:F0} 外扩={CaveShape.perfEmitEndcapMs:F0} " +
                        $"简化2={CaveShape.perfEmitExpandMs:F0} 面积={CaveShape.perfEmitAreaMs:F0}ms");
                }
                // v0.4.42：缓存命中统计（累计值），确认采样缓存是否在生效
                CaveLog.Info($"[缓存] 采样命中={CaveStore.CacheHits} 未命中={CaveStore.CacheMisses} 重建={CaveStore.CacheResets} " +
                    $"(启用={CaveConfig.sampleCacheEnabled})");
            }
        }

        // 求碰撞体 chunk 的局部坐标原点 position。
        //
        // 不能再用反射按字段名读（Traverse 取出来的 object 上找 "x"/"y"）：
        // 一旦 Double2 的字段名不是 x/y，会【静默返回 0】，于是碰撞体整体被平移
        // 整整一个 position —— 表现就是"视觉正确、碰撞偏移"。
        //
        // 改由两个可靠量反推：
        //   G = go.transform.position         = ToLocalPosition(position) = position - positionOffset
        //   ToLocalPosition(default(Double2)) = -positionOffset
        //   ⇒ position = G - ToLocalPosition(default)
        public static Vector2 ColliderOffset(GameObject go)
        {
            Vector3 g3 = go.transform.position;
            Vector2 g = new Vector2(g3.x, g3.y);
            Vector2 negOffset = WorldView.ToLocalPosition(default(Double2));
            return g - negOffset;
        }

        // 行星地形根节点（DynamicTerrain 的 transform）：
        // 挂到它下面就用行星本地坐标，浮动原点由 SFS 自己的 transform 链跟随。
        static readonly Dictionary<string, Transform> planetRoots = new Dictionary<string, Transform>();

        public static bool TryGetPlanetRoot(Planet planet, out Transform root)
        {
            root = null;
            return planet != null && planetRoots.TryGetValue(planet.codeName, out root) && root != null;
        }

        const double TAU = 2.0 * Math.PI;

        // 归一化到 [0, 2π)。必须做：碰撞体 chunk 的 from = angularChunkSize × index，
        // 而 index 是 (int) 截断来的（TerrainColliderModule:44），火箭在 0° 附近时
        // (num − num2) 为负，截断后 index 能取到 −1 甚至更小 —— from 就跑到 [0,1) 之外，
        // start/end 也随之跑到 [0, 2π) 之外。旧的 ±2π 窗口够不着，
        // 表现就是"笔画明明在火箭正下方，却报不在覆盖范围内"。
        static double NormTau(double a)
        {
            a %= TAU;
            return a < 0 ? a + TAU : a;
        }

        // 角 a 是否落在 [start, start + span] 这段圆弧里（含 margin 余量，自动跨界）。
        static bool InArc(double a, double start, double span, double margin)
        {
            double d = a - start;
            d -= Math.Floor(d / TAU) * TAU;          // → [0, TAU)
            return d <= span + margin || d >= TAU - margin;
        }

        // 笔画是否被任何已登记的【碰撞体】chunk 覆盖；顺带给出可打印的诊断。
        static bool ColliderCoversStroke(Planet planet, CaveStore.Stroke stroke, out string detail)
        {
            detail = "";
            if (stroke == null || stroke.theta == null || stroke.theta.Length == 0) return true;

            double t = stroke.halfThickness > 0 ? stroke.halfThickness : CaveConfig.tubeHalfThickness;

            int live = 0, hits = 0;
            double sMin = double.MaxValue, sMax = double.MinValue;   // 笔画自身的角向范围
            double bestGap = double.MaxValue;
            var ranges = new System.Text.StringBuilder();

            for (int i = 0; i < colliders.Count; i++)
            {
                var e = colliders[i];
                if (e.planet != planet || e.go == null) continue;
                live++;

                double start = NormTau(e.from * TAU);
                double span = e.size * TAU;
                bool hit = false;

                for (int j = 0; j < stroke.theta.Length; j++)
                {
                    double r = stroke.radius[j];
                    double margin = (r > 0) ? (t / r) : 0.0;
                    double a = NormTau(stroke.theta[j]);
                    if (InArc(a, start, span, margin)) { hit = true; break; }

                    // 差多远：把 a 相对 start 的偏移折到 [0, TAU)，再减去 span 就是空隙
                    double d = a - start;
                    d -= Math.Floor(d / TAU) * TAU;
                    double gap = Math.Min(Math.Abs(d - 0.0), Math.Abs(d - span));
                    if (gap < bestGap) bestGap = gap;
                }

                if (hit) hits++;
                else if (ranges.Length < 240)
                    ranges.Append($"[{Deg(start)}°~{Deg(start + span)}°] ");
            }

            for (int j = 0; j < stroke.theta.Length; j++)
            {
                double a = NormTau(stroke.theta[j]);
                if (a < sMin) sMin = a;
                if (a > sMax) sMax = a;
            }

            detail = $"笔画角向 {Deg(sMin)}°~{Deg(sMax)}°，本行星已登记碰撞体 {live} 块，" +
                     $"覆盖到 {hits} 块" +
                     (hits == 0 && ranges.Length > 0 ? $"；未覆盖的块：{ranges}" : "") +
                     (hits == 0 && bestGap < double.MaxValue ? $"；最近一块差 {Deg(bestGap):F4}°" : "");

            return hits > 0;
        }

        static double Deg(double rad) => rad * 180.0 / Math.PI;

        // 判断某个视觉 chunk 的角域是否与笔画相交（含管半厚度的角向余量）
        static bool ChunkOverlapsStroke(VisualEntry e, Planet planet, CaveStore.Stroke stroke)
        {
            if (stroke == null || stroke.theta == null) return true;

            double start = NormTau(e.from * TAU);
            double span = e.size * TAU;
            double t = stroke.halfThickness > 0 ? stroke.halfThickness : CaveConfig.tubeHalfThickness;

            for (int i = 0; i < stroke.theta.Length; i++)
            {
                double r = stroke.radius[i];
                double margin = (r > 0) ? (t / r) : 0.0;
                if (InArc(NormTau(stroke.theta[i]), start, span, margin)) return true;
            }
            return false;
        }

        // chunk 构造期专用：只刷新刚登记的那一个，避免每建一个 chunk 就全量重刷（O(n²)）。
        public static void RenderVisualLast(Planet planet)
        {
            if (planet == null || visuals.Count == 0) return;
            var e = visuals[visuals.Count - 1];
            if (e.planet != planet || !VisualAlive(e)) return;
            try { ApplyVisual(e); }
            catch (Exception ex) { Debug.LogException(ex); }
        }

        // ---------- 阶段二：重建碰撞体 ----------
        public static void RebuildColliders(Planet planet)
        {
            if (planet == null) return;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            int count = 0;

            for (int i = colliders.Count - 1; i >= 0; i--)
            {
                var e = colliders[i];
                if (e.planet != planet || e.go == null || e.collider == null) continue;
                try { ApplyCollider(e); count++; }
                catch (Exception ex) { Debug.LogException(ex); }
            }
            PruneColliders();

            sw.Stop();
            lastColliderMs = sw.Elapsed.TotalMilliseconds;
            lastColliderChunks = count;
            if (count > 0)
                CaveLog.Timing($"重建碰撞体 {planet.codeName} × {count}", lastColliderMs);
            RefreshStats(planet);
        }

        public static void RebuildCollidersLast(Planet planet)
        {
            if (planet == null || colliders.Count == 0) return;
            var e = colliders[colliders.Count - 1];
            if (e.planet != planet || e.go == null || e.collider == null) return;
            try { ApplyCollider(e); }
            catch (Exception ex) { Debug.LogException(ex); }
            RefreshStats(planet);
        }

        // 汇总所有已登记碰撞块的诊断数据，给面板和日志用。
        // 注意：只统计当前行星的块 —— 面板显示的是"你正在看的这颗星"。
        public static void RefreshStats(Planet planet)
        {
            int registered = 0, withRed = 0, totalPaths = 0, maxPaths = 0;
            int samples = 0, cavityPts = 0, layers = 0;
            for (int i = 0; i < colliders.Count; i++)
            {
                var e = colliders[i];
                if (e.planet != planet || e.go == null) continue;
                registered++;
                if (e.redPathCount > 0) withRed++;
                totalPaths += e.redPathCount;
                if (e.redPathCount > maxPaths) maxPaths = e.redPathCount;
                samples += e.sampleCount;
                cavityPts += e.cavityPoints;
                layers += e.layerCount;
            }
            statRegisteredChunks = registered;
            statChunksWithRed = withRed;
            statTotalRedPaths = totalPaths;
            statMaxPathsPerChunk = maxPaths;
            statSamplePoints = samples;
            statCavityPoints = cavityPts;
            statRedLayers = layers;

            if (CaveConfig.logColliderDetail)
            {
                CaveLog.Info($"[碰撞汇总] {planet.codeName}：登记块 {registered} | 含顶板 {withRed} | " +
                    $"自建 path 总数 {totalPaths} | 单块最多 {maxPaths} | " +
                    $"采样点 {samples}（空腔 {cavityPts}）| 实体层 {layers}");
            }
        }

        // 只重建与这条笔画角域重叠的碰撞块。
        //
        // 提交一笔时原来把该行星【所有】已登记碰撞块全部重算一遍（ApplyCollider 里
        // 有采样 + 多边形构建 + SetPath，每块都不便宜），离洞十万八千里的块算出来的
        // 结果和原来一字不差 —— 纯白烧。碰撞几何只由笔画决定，笔画没碰到的块
        // 几何不会变（笔画只增不删），按角域过滤是安全的。
        public static void RebuildCollidersFiltered(Planet planet, CaveStore.Stroke stroke)
        {
            if (planet == null) return;
            if (stroke == null || stroke.theta == null || stroke.theta.Length == 0)
            {
                RebuildColliders(planet);
                return;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            int count = 0;

            double t = stroke.halfThickness > 0 ? stroke.halfThickness : CaveConfig.tubeHalfThickness;
            double slack = (stroke.refRadius > 0) ? (t / stroke.refRadius) : Math.PI;
            double mid = NormTau(stroke.thetaMid);
            double half = stroke.thetaHalf + slack;

            // 【临时诊断 v0.4.22】打印笔画角向范围 + 每个碰撞块是否重建，定位"中途 chunk 没通知"的吃洞。
            // 每个 chunk 都在 collider 上标 modified 过；这里只看本次过滤判定。
            CaveLog.Info($"【重建诊断】笔画 mid={mid * 180.0 / Math.PI:F2}° half={half * 180.0 / Math.PI:F2}° " +
                         $"原始 thetaHalf={stroke.thetaHalf * 180.0 / Math.PI:F2}° slack={slack * 180.0 / Math.PI:F2}° " +
                         $"点数={stroke.theta.Length} rMin={stroke.refRadius:F1}");

            for (int i = colliders.Count - 1; i >= 0; i--)
            {
                var e = colliders[i];
                if (e.planet != planet || e.go == null || e.collider == null) continue;

                double start = NormTau(e.from * TAU);
                double span = e.size * TAU;
                bool hit = InArc(mid, start, span, half);
                CaveLog.Info($"  块[{i}] 角域[{start * 180.0 / Math.PI:F2}°..{(start + span) * 180.0 / Math.PI:F2}°] " +
                             $"size={span * 180.0 / Math.PI:F2}° → {(hit ? "重建" : "跳过")}");
                if (!hit) continue;

                try { ApplyCollider(e); count++; }
                catch (Exception ex) { Debug.LogException(ex); }
            }
            PruneColliders();

            sw.Stop();
            lastColliderMs = sw.Elapsed.TotalMilliseconds;
            lastColliderChunks = count;
            if (count > 0)
                CaveLog.Timing($"重建碰撞体 {planet.codeName} × {count}", lastColliderMs);
            RefreshStats(planet);
        }

        // ---------- 笔刷三阶段 ----------

        // 拖拽中：只把笔画挂成 pending 并渲染，不进持久列表、不重建碰撞体。
        // 若每帧都 Add 进持久列表，同一条笔画会被累加成上百份，采样直接爆掉。
        static float lastVisualRender = -999f;

        public static void UpdateStroke(Planet planet, CaveStore.Stroke stroke)
        {
            if (planet == null) return;

            // 数据每帧都更新（保证采样/碰撞体算的是最新笔画）
            CaveStore.SetPending(planet, stroke);

            // v0.4.17：拖拽只更新轻量笔画带（由 CaveStrokeViz 跟随 CaveStore.Version），
            // 不重建地形 mesh —— 那是 500ms 的卡顿源，且拖拽期间飞船本来也下不去。
            // 松手 CommitStroke 会一次性做全 mesh + collider。
            if (CaveConfig.dragPreviewOnly) return;

            // 网格重建要节流：每加一个点就全量重建一次，拖快了会直接卡死。
            // （把 brushRenderInterval 调大即可变相关闭拖拽实时预览）
            float now = Time.realtimeSinceStartup;
            if (now - lastVisualRender < CaveConfig.brushRenderInterval) return;
            lastVisualRender = now;

            // 只重建被这条笔画覆盖到的 chunk
            RenderVisualFiltered(planet, stroke);
        }

        // 松手提交：进持久列表 + 清 pending + 渲染 + 重建碰撞体。
        public static void CommitStroke(Planet planet, CaveStore.Stroke stroke)
        {
            if (planet == null) return;
            if (stroke != null)
            {
                CaveStore.Add(planet, stroke);
                CaveLog.Info($"提交笔画：{stroke.theta.Length} 点，管半厚 {stroke.halfThickness:F1}m" +
                             $" → 该行星现有 {CaveStore.Count(planet)} 条");
            }
            CaveStore.ClearPending(planet);

            // 同样只重建被这条笔画覆盖到的 chunk
            RenderVisualFiltered(planet, stroke);

            // 先查覆盖，不覆盖就自己补一块 —— 别去提示用户"飞近点"，
            // 原生是靠火箭【高度】决定要不要生成碰撞体的，让用户飞近根本不对症。
            if (stroke != null && !ColliderCoversStroke(planet, stroke, out _))
                TryMakeColliderFor(planet, stroke);

            // 只重建被这条笔画覆盖到的碰撞块（全量重算是白烧）
            RebuildCollidersFiltered(planet, stroke);

            // 重建之后再判一次。还不覆盖就报出可核对的数字，而不是主观猜测。
            if (stroke != null && !ColliderCoversStroke(planet, stroke, out string detail))
                CaveLog.Warn($"这条笔画仍无碰撞体覆盖 —— {detail}");
        }

        // 一次性挖完整条笔画（无拖拽预览）。
        public static void Dig(Planet planet, CaveStore.Stroke stroke, bool commit)
        {
            if (planet == null || stroke == null) return;
            CaveStore.Add(planet, stroke);
            RenderVisual(planet);
            if (commit) RebuildColliders(planet);
        }

        // ---------- 视觉：下实体 + 红区顶板 ----------
        static void ApplyVisual(VisualEntry e)
        {
            Planet planet = e.planet;
            Chunk chunk = e.chunk;
            if (!HasTerrain(planet)) return;

            // 水面网格状态：与笔画版本无关，任何情况下都要维护（地下模式切换也靠这里）。
            if (CaveConfig.disableWater && chunk.waterTransform != null)
                chunk.waterTransform.gameObject.SetActive(!Underground);

            // v0.4.34 脏标记：笔画集版本没变 → 这块网格和上次一模一样，整块跳过，
            // 省掉采样 + 建网格（收笔后重复全量刷新、拖拽节流重复触发都吃这个）。
            // 新块 lastAppliedVersion=-1，必走一次；提交/拖拽都会 Bump version，
            // 覆盖块不会误跳过。关掉开关可回退到"每次全算"。
            int curVer = CaveStore.Version(planet);
            if (CaveConfig.chunkDirtyEnabled && e.lastAppliedVersion == curVer) return;

            // 角宽/段数都用登记时缓存的值：每次重建再调 GetChunkSize_Angular /
            // SegmentsFor（内含 GetMaxLOD + GetVerticeCount）纯属白烧。
            double size = e.size;
            if (!(size > 0)) return;

            int segments = e.segments > 0 ? e.segments : SegmentsFor(planet, size, e.lod);
            var sampleSw = System.Diagnostics.Stopwatch.StartNew();
            CaveShape.SampleRange(planet, e.from, size, segments, e.lod,
                out var theta, out var rSurf, out var cavities, out var uvC);
            statVisSampleMs += sampleSw.Elapsed.TotalMilliseconds;

            CaveLog.Verbose($"视觉重算 LOD{e.lod}：{segments} 基底段 → 实际 {theta.Length} 采样点");

            // 无洞且从未改写过 → 原生网格本来就是对的，跳过整块重铺。
            // 一条笔画的角向包围盒常波及相邻几个 chunk，真正被挖到的往往只有一两个，
            // 其余的原来也会被白白 Clear+重铺一遍（几千顶点 × 5 张 UV 的分配和上传）。
            bool anyCavity = false;
            for (int i = 0; i < cavities.Length; i++)
                if (cavities[i] != null && cavities[i].Count > 0) { anyCavity = true; break; }
            if (anyCavity) statVisCavityChunks++;
            if (!anyCavity && !e.modified) { e.lastAppliedVersion = curVer; return; }
            statVisRebuiltChunks++;
            e.modified = true;
            var meshSw = System.Diagnostics.Stopwatch.StartNew();
            var segSw = System.Diagnostics.Stopwatch.StartNew();

            Vector3 offsetV = chunk.terrainTransform.localPosition;

            // 核心层：圆心 -> 最内层空腔底（无洞穴处即原生地表）
            CaveShape.BuildCoreMesh(planet, theta, rSurf, cavities, offsetV, uvC,
                out var lv, out var lt, out var lmuv);

            Mesh mesh = chunk.terrainMesh;
            mesh.Clear();
            mesh.vertices = lv;
            mesh.triangles = lt;
            ApplyUv(mesh, lmuv);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            statMeshCoreMs += segSw.Elapsed.TotalMilliseconds; segSw.Restart();

            // 上覆实体层：灯泡模型的背光区（与碰撞一致）或旧的三层空腔上方实体
            Vector3[] rv; int[] rt; CaveShape.MeshUv rmuv;
            if (CaveConfig.renderMatchesCollider)
            {
                // v0.4.34：渲染直接吃 BuildUFPaths 出口的同一份 path —— 看得见=撞得到。
                // 采样角也必须用碰撞那套（colliderSegments + seam eps），保证逐顶点同源。
                // BuildUFPaths 内含 v0.4.34 细丝过滤：碰撞删掉的细丝，渲染同步消失，
                // 不会再出现"红区没了但渲染还在"的不同源问题（v0.4.24 教训）。
                double ce = CaveConfig.colliderSeamEpsilon;
                CaveShape.SampleRange(planet, e.from - ce, e.size + 2.0 * ce,
                    CaveConfig.colliderSegments, out var cTheta, out var cR, out var cCav);
                var rpaths = CaveShape.BuildUFPaths(cTheta, cR, cCav,
                    new Vector2(offsetV.x, offsetV.y));
                statMeshUfMs += segSw.Elapsed.TotalMilliseconds; segSw.Restart();
                CaveShape.BuildShadowMeshFromPaths(cTheta, cR, rpaths, offsetV, uvC,
                    out rv, out rt, out rmuv);
                statMeshTriMs += segSw.Elapsed.TotalMilliseconds; segSw.Restart();
            }
            else if (CaveConfig.bulbRenderModel)
            {
                // 旧行为：单层=无缝(0.4.1验证)、逐层=保双层但洞口可能漏缝。碰撞始终逐层。
                if (CaveConfig.shadowRenderSingleLayer)
                    CaveShape.BuildShadowMeshSingle(planet, theta, rSurf, cavities, offsetV, uvC,
                        out rv, out rt, out rmuv);
                else
                    CaveShape.BuildShadowMesh(planet, theta, rSurf, cavities, offsetV, uvC,
                        out rv, out rt, out rmuv);
            }
            else
                CaveShape.BuildUpperMesh(planet, theta, rSurf, cavities, offsetV, uvC,
                    out rv, out rt, out rmuv);

            Transform redTf = GetOrCreateChild(chunk.terrainTransform, "CaveRed");
            var mf = redTf.GetComponent<MeshFilter>();
            var redMesh = mf.sharedMesh;
            if (redMesh == null) { redMesh = new Mesh(); mf.sharedMesh = redMesh; }
            redMesh.Clear();
            redMesh.vertices = rv;
            redMesh.triangles = rt;
            ApplyUv(redMesh, rmuv);
            redMesh.RecalculateNormals();
            redMesh.RecalculateBounds();
            // 洞穴内壁换成地下模式材质（纯黑 0.7）
            if (CaveConfig.useCaveWallMaterial)
            {
                var wall = CaveDebugViz.CaveWallMaterial;
                var r = redTf.GetComponent<MeshRenderer>();
                if (wall != null && r != null && r.sharedMaterial != wall)
                    r.sharedMaterial = wall;
            }

            // v0.4.55：SFS 地形把"该 chunk 用哪张地表贴图/biome 色"放在
            // MaterialPropertyBlock（per-renderer）里，sharedMaterial 本身 mainTexture 为空
            // （诊断已证实）。CaveRed 只继承 sharedMaterial，没拿到 PropertyBlock，
            // shader 于是用默认贴图 → 沙滩白。复制地形 renderer 的 block 给 CaveRed，
            // 才真正与附近原生高度场"共用同一套 2D 纹理"。
            var srcMrPB = chunk.terrainTransform.GetComponent<MeshRenderer>();
            var redMrPB = redTf.GetComponent<MeshRenderer>();
            if (srcMrPB != null && redMrPB != null)
            {
                var block = new MaterialPropertyBlock();
                srcMrPB.GetPropertyBlock(block);
                redMrPB.SetPropertyBlock(block);
                if (CaveConfig.uvColorDiag)
                {
                    try
                    {
                        CaveLog.Info($"[颜色诊断] PropertyBlock: MainTex={block.GetTexture("_MainTex")?.name ?? "-"} " +
                                     $"PlanetTex={block.GetTexture("_PlanetTexture")?.name ?? "-"} " +
                                     $"Color={block.GetColor("_Color")}");
                    }
                    catch (System.Exception exPb) { CaveLog.Info($"[颜色诊断] PropertyBlock读取失败: {exPb.Message}"); }
                }
            }

            // v0.4.54 临时诊断：定位 CaveRed "沙滩白"。
            // core（地表）与 CaveRed（红区）共用同一个 uvC，若同角度 uv 一致但颜色不同，
            // 根因就是材质/shader/贴图，不是 UV。
            if (CaveConfig.uvColorDiag && rv.Length > 0)
            {
                var redMr = redTf.GetComponent<MeshRenderer>();
                var terrainMr = chunk.terrainTransform.GetComponent<MeshRenderer>();
                string MatDesc(Material m) => m == null ? "NULL"
                    : $"{m.name}/shader={m.shader?.name}/tex={m.mainTexture?.name}";
                CaveLog.Info($"[颜色诊断] 地形材质={MatDesc(terrainMr != null ? terrainMr.sharedMaterial : null)}");
                CaveLog.Info($"[颜色诊断] CaveRed材质={MatDesc(redMr != null ? redMr.sharedMaterial : null)} " +
                             $"useCaveWall={CaveConfig.useCaveWallMaterial} " +
                             $"CaveRed uv4={(rmuv.uv4 != null ? rmuv.uv4.Length.ToString() : "NULL")} " +
                             $"uv5={(rmuv.uv5 != null ? rmuv.uv5.Length.ToString() : "NULL")} " +
                             $"core uv4={(lmuv.uv4 != null ? lmuv.uv4.Length.ToString() : "NULL")}");
                // 取 CaveRed 前 3 个顶点，反推角度/半径，打印它实际拿到的 uv/uv2/uv3
                int lim = System.Math.Min(3, rv.Length);
                for (int di = 0; di < lim; di++)
                {
                    double px = rv[di].x + offsetV.x, py = rv[di].y + offsetV.y;
                    double th = System.Math.Atan2(py, px);
                    double rr = System.Math.Sqrt(px * px + py * py);
                    CaveLog.Info($"[颜色诊断] CaveRed[{di}] θ={th * 180.0 / System.Math.PI:F3}° " +
                                 $"r-R={rr - planet.Radius:F1}m " +
                                 $"uv=({rmuv.uv[di].x:F3},{rmuv.uv[di].y:F4}) " +
                                 $"uv2=({rmuv.uv2[di].x:F3},{rmuv.uv2[di].y:F3}) " +
                                 $"uv3=({rmuv.uv3[di].x:F3},{rmuv.uv3[di].y:F3})");
                }
                // core 地表顶点（k+1 对应 theta[k]）的 uv 作对照：同 chunk、同 uvC
                if (lmuv.uv != null && lmuv.uv.Length > 1)
                {
                    int ci = lmuv.uv.Length - 1;   // 最外圈顶点
                    CaveLog.Info($"[颜色诊断] Core[{ci}] uv=({lmuv.uv[ci].x:F3},{lmuv.uv[ci].y:F4}) " +
                                 $"uv2=({lmuv.uv2[ci].x:F3},{lmuv.uv2[ci].y:F3}) " +
                                 $"uv3=({lmuv.uv3[ci].x:F3},{lmuv.uv3[ci].y:F3})");
                }
            }

            redTf.gameObject.SetActive(rv.Length > 0);

            // 洞穴内部黑底：把空腔铺成黑色，挖过的地方自己就是黑的。
            // 关掉后空腔就是透的，岩石（红区/地壳）照常显示地形贴图。
            Transform fillTf = null;
            if (CaveConfig.caveFillEnabled)
            {
                fillTf = GetOrCreateChild(chunk.terrainTransform, "CaveFill");
                var ff = fillTf.GetComponent<MeshFilter>();
                var fillMesh = ff.sharedMesh;
                if (fillMesh == null) { fillMesh = new Mesh(); ff.sharedMesh = fillMesh; }

                CaveShape.BuildCavityFillMesh(theta, rSurf, cavities, offsetV, CaveConfig.cavityFillZOffset,
                    CaveConfig.cavityFillScale, out var fvv, out var ftt);

                fillMesh.Clear();
                fillMesh.vertices = fvv;
                fillMesh.triangles = ftt;
                // v0.4.47：黑底是纯平面 quad + unlit 材质，法线不参与渲染，跳过可省 5~15%。
                if (!CaveConfig.skipFillNormals) fillMesh.RecalculateNormals();
                fillMesh.RecalculateBounds();

                var fillMr = fillTf.GetComponent<MeshRenderer>();
                // 按本 chunk 洞底半径判深度层，取对应岩体贴图暗色材质（v0.4.18）
                double minCavR = double.MaxValue;
                for (int ci = 0; ci < cavities.Length; ci++)
                    if (cavities[ci] != null && cavities[ci].Count > 0 && cavities[ci][0].a < minCavR)
                        minCavR = cavities[ci][0].a;
                int wallLayer = minCavR < double.MaxValue
                    ? CaveGeoTexture.LayerFor(planet, minCavR) : CaveGeoTexture.Crust;
                var wallMat = CaveDebugViz.CaveWallMaterialFor(planet, wallLayer);
                if (fillMr != null && wallMat != null && fillMr.sharedMaterial != wallMat)
                    fillMr.sharedMaterial = wallMat;
                if (fillMr != null) fillMr.sortingOrder = CaveConfig.terrainSortingOrder - 1;

                fillTf.gameObject.SetActive(fvv.Length > 0);
            }
            else
            {
                fillTf = chunk.terrainTransform.Find("CaveFill");
                if (fillTf != null) UnityEngine.Object.Destroy(fillTf.gameObject);
            }
            statMeshUploadMs += segSw.Elapsed.TotalMilliseconds;
            statVisMeshMs += meshSw.Elapsed.TotalMilliseconds;
            e.lastAppliedVersion = curVer;
        }

        // mesh.Clear() 会把 uv~uv5 全清掉，必须逐张写回。
        // 漏写 uv4/uv5 的话水行星上被改写的 chunk 会缺水线数据。
        static void ApplyUv(Mesh mesh, CaveShape.MeshUv u)
        {
            mesh.uv = u.uv;
            mesh.uv2 = u.uv2;
            mesh.uv3 = u.uv3;
            if (u.uv4 != null) mesh.uv4 = u.uv4;
            if (u.uv5 != null) mesh.uv5 = u.uv5;
        }

        // v0.4.58：强制重建视觉（清脏标记），用于运行时切换 uv.y 模式后立刻看效果。
        public static void ForceRebuildVisual(Planet planet)
        {
            foreach (var e in visuals)
            {
                if (e.planet != planet) continue;
                e.lastAppliedVersion = -1;
                e.modified = true;
            }
            RenderVisual(planet);
        }

        // debug 红区按钮：不重算碰撞，直接用缓存的 lastPaths 刷新可视化。
        // v0.4.50：强制重建所有碰撞体（清脏标记），用于 debug 切换后重新收集可疑段。
        public static void ForceRebuildColliders(Planet planet)
        {
            foreach (var e in colliders)
            {
                if (e.planet != planet) continue;
                e.lastAppliedVersion = -1;
                ApplyCollider(e);
            }
        }

        public static void RefreshRedViz(Planet planet)
        {
            foreach (var e in colliders)
            {
                if (e.go == null || e.planet != planet || e.lastPaths == null) continue;
                CaveDebugViz.UpdateRedViz(e.go, new List<Vector2[]>(e.lastPaths), e.position);
                // v0.4.50：切换 debug 时同步恢复黄色可疑段标记
                CaveDebugViz.UpdateSuspectViz(e.go,
                    e.lastSuspects != null ? new List<CaveShape.SuspectSpur>(e.lastSuspects) : null,
                    (float)CaveConfig.debugColliderZOffset + 0.01f);
            }
        }

        // ---------- 物理：原生碰撞体改写成下实体 + 红区自建碰撞体 ----------
        static void ApplyCollider(ColliderEntry e)
        {
            Planet planet = e.planet;
            if (!HasTerrain(planet)) return;

            // v0.4.34 脏标记：碰撞几何只随笔画版本变化，版本没变就不重采样/不 SetPath。
            // debug 红区按钮走 RefreshRedViz 用 lastPaths 缓存，不受这里跳过影响。
            int curVer = CaveStore.Version(planet);
            if (CaveConfig.chunkDirtyEnabled && e.lastAppliedVersion == curVer) return;

            // 局部坐标原点【现算】，不能用登记时缓存的 e.position：
            // 原生 Chunk.Position() 会随浮动原点 positionOffset 重摆 transform.position，
            // 飞船一传送 positionOffset 整个换掉，缓存值就差出整个传送距离，
            // 碰撞路径会被平移到完全错误的地方 —— 和「中心缓存过期」是同一个病根。
            Vector2 position = ColliderOffset(e.go);

            // 采样时向两侧各多探一个 eps：相邻块的边界顶点因局部原点不同而
            // 有微小差异，留一点重叠把缝堵上。多出来的一截在地形内部，看不见。
            double eps = CaveConfig.colliderSeamEpsilon;

            CaveShape.SampleRange(planet, e.from - eps, e.size + 2.0 * eps, CaveConfig.colliderSegments,
                out var theta, out var rSurf, out var cavities);

            // 1) 原生「整块实心圆盘」→ 核心层：让开所有空腔，玩家才飞得进去。
            //    瘦身去掉重复/近共线顶点 —— 竖井 V 形缺口、阶梯状洞壁里这类顶点很多，
            //    Box2D 分解凹多边形时它们会变成细长碎片（洞里的"细丝"）。
            var core = CaveShape.BuildCorePath(theta, rSurf, cavities, position);
            e.collider.pathCount = 1;
            e.collider.SetPath(0, CaveShape.SimplifyLoop(core));

            // 2) 上覆实体层：红区地壳（topIndex 0）+ 各层悬空岛。
            //    二者都是被空腔隔开的实体，原生碰撞体够不着，必须自建。
            //    挂在原生 Collider 之下 → 自动跟随 positionOffset 浮动原点，无需自己订阅。
            var paths = CaveConfig.bulbColliderModel
                ? CaveShape.BuildShadowPaths(theta, rSurf, cavities, position)
                : CaveShape.BuildUpperPaths(theta, rSurf, cavities, position);

            // 缓存本块实际发出的 path：debug 红区按钮切换时不重算物理，直接复用同一份几何。
            e.lastPaths = paths.ToArray();

            // 【临时诊断】BuildUF 全链路：cav 命中角 → 薄段过滤 → UF 域 → path
            if (CaveConfig.logColliderDetail)
                CaveLog.Info($"    【UF链】cav角={CaveShape.diagCavAngles}/{theta.Length} " +
                             $"段={CaveShape.diagSegsRaw}→{CaveShape.diagSegsKept}(薄段滤{CaveShape.diagSegsRaw - CaveShape.diagSegsKept}) " +
                             $"域={CaveShape.diagGroupsRaw}→{CaveShape.diagGroupsKept}(<3滤) " +
                             $"path={paths.Count}");

            // 可视化：把红区画成实体色块，肉眼确认生成了几块、连不连通
            CaveDebugViz.UpdateRedViz(e.go, paths, position);
            // v0.4.50：形态像细丝但宽度超标未切的可疑段 → 黄色标记（按块缓存，切换 debug 时复用）
            if (CaveConfig.markSuspectSpurs)
                e.lastSuspects = CaveShape.SuspectSpurs.ToArray();
            else
                e.lastSuspects = null;
            if (CaveConfig.debugDrawColliders)
                CaveDebugViz.UpdateSuspectViz(e.go,
                    e.lastSuspects != null ? new List<CaveShape.SuspectSpur>(e.lastSuspects) : null,
                    (float)CaveConfig.debugColliderZOffset + 0.01f);

            // 诊断：区分「这块没洞」「有洞但通地表」「有洞且有悬空实体」
            int cavityPts = 0, layerPts = 0, maxLayers = 0;
            double minT = CaveConfig.minRedThickness;
            for (int i = 0; i < theta.Length; i++)
            {
                var c = cavities[i];
                if (c.Count > 0) cavityPts++;
                if (c.Count > maxLayers) maxLayers = c.Count;
                for (int ti = 0; ti < c.Count; ti++)
                    if (CaveShape.TryUpperLayer(rSurf[i], c, ti, minT, out _, out _)) layerPts++;
            }

            // 写入本块诊断数据，供面板汇总读取（不受日志开关影响）
            e.redPathCount = paths.Count;
            e.sampleCount = theta.Length;
            e.cavityPoints = cavityPts;
            e.layerCount = layerPts;

            // 逐块重建日志：默认 Verbose 不刷屏；logColliderDetail 打开后逐块打全量。
            // 角度范围 + path 数是诊断 U 形中心接缝的关键 —— 一眼看出哪块被切了几段。
            double fromDeg = e.from * 360.0;
            double sizeDeg = e.size * 360.0;
            if (CaveConfig.logColliderDetail)
            {
                CaveLog.Info($"[碰撞块] {planet.codeName} 角域[{fromDeg:F3}°..{(fromDeg + sizeDeg):F3}°] " +
                    $"宽 {sizeDeg:F3}° | 采样 {theta.Length} | 空腔点 {cavityPts}/{theta.Length} | " +
                    $"最多 {maxLayers} 层 | 实体层 {layerPts} | 自建 path {paths.Count}" +
                    (paths.Count > 1 ? "  ← 多块：U 形/闭合圈在此角域被切断" : "") +
                    (cavityPts > 0 && layerPts == 0 ? "  ← 洞通地表，无顶板" : "") +
                    (cavityPts == 0 ? "  ← 本块无洞" : ""));
                // 每条 path 的顶点数也打出来：细长 path（顶点少但跨角大）是接缝可疑点
                for (int pi = 0; pi < paths.Count; pi++)
                    CaveLog.Info($"    path[{pi}]: {paths[pi].Length} 顶点");
            }
            else
            {
                CaveLog.Verbose($"碰撞体重建 [{planet.codeName}]：{theta.Length} 采样，" +
                             $"含空腔 {cavityPts} 点，最多 {maxLayers} 层空腔，实体层 {layerPts} 个 → 自建碰撞体 {paths.Count} 块" +
                             (cavityPts > 0 && layerPts == 0 ? "  ← 有洞但上方无实体：洞通到地表，符合预期" : "") +
                             (cavityPts == 0 ? "  ← 这块碰撞体覆盖的角域里没有洞" : ""));
            }

            Transform redTf = e.go.transform.Find("CaveRedCollider");

            if (paths.Count == 0)
            {
                if (redTf != null) UnityEngine.Object.Destroy(redTf.gameObject);
                e.lastAppliedVersion = curVer;
                return;
            }

            if (redTf == null)
            {
                var redGo = new GameObject("CaveRedCollider");
                redGo.transform.SetParent(e.go.transform, worldPositionStays: false);
                redGo.layer = e.go.layer;
                redTf = redGo.transform;
            }

            var rpc = redTf.GetComponent<PolygonCollider2D>();
            if (rpc == null) rpc = redTf.gameObject.AddComponent<PolygonCollider2D>();
            rpc.pathCount = paths.Count;
            for (int i = 0; i < paths.Count; i++) rpc.SetPath(i, paths[i]);

            // 反编译笔记已验证：裸 static 碰撞体收不到 OnCollision*，挂 kinematic RB 只为收回调
            if (redTf.GetComponent<Rigidbody2D>() == null)
            {
                var rb = redTf.gameObject.AddComponent<Rigidbody2D>();
                rb.bodyType = RigidbodyType2D.Kinematic;
            }
            e.lastAppliedVersion = curVer;
        }

        // ---------- 工具 ----------
        public static bool HasTerrain(Planet planet)
        {
            return planet != null && planet.data != null && planet.data.hasTerrain && planet.data.terrain != null;
        }

        // 段数 = 原生该 LOD 的顶点数 × 倍率。
        //
        // 不能写死米数：原生是「近处密、远处疏」（GetVerticeSize = 2.55^(LOD_Max−LOD)·verticeSize）。
        // 实测写死 120m 时，远处低 LOD 只要 ~10 个顶点我们却铺了 500+（白烧性能），
        // 而近处高 LOD（正是挖洞的位置）原生要上百个、我们被卡在十几个 —— 洞口一圈直棱。
        public static int SegmentsFor(Planet planet, double size, int lod)
        {
            int m;

            if (CaveConfig.matchNativeVertexDensity)
            {
                double vs = NativeVerticeSize(planet, lod);
                if (vs > 0)
                {
                    int nativeCount = planet.GetVerticeCount(size, vs);
                    m = (int)Math.Round(nativeCount * CaveConfig.vertexDensityMultiplier);
                }
                else
                {
                    m = FallbackSegments(planet, size);
                }
            }
            else
            {
                m = FallbackSegments(planet, size);
            }

            return Math.Max(CaveConfig.minSegments, Math.Min(CaveConfig.maxSegments, m));
        }

        static int FallbackSegments(Planet planet, double size)
        {
            double arcLen = planet.Radius * size * 2.0 * Math.PI;
            return (int)Math.Round(arcLen / CaveConfig.surfaceStep);
        }

        // 原生 DynamicChunk: planet.data.terrain.GetVerticeSize(LOD, planet.GetMaxLOD())
        public static double NativeVerticeSize(Planet planet, int lod)
        {
            try
            {
                int maxLod = Math.Max(1, planet.GetMaxLOD());
                int useLod = Math.Min(Math.Max(lod, 0), maxLod);
                double vs = planet.data.terrain.GetVerticeSize(useLod, maxLod);
                return vs > 0 ? vs : 0.0;
            }
            catch (System.Exception)
            {
                return 0.0;
            }
        }

        static bool VisualAlive(VisualEntry e)
        {
            // Chunk 是普通类，靠里面的 Mesh（UnityEngine.Object）判活
            return e.chunk != null && e.chunk.terrainMesh != null && e.chunk.terrainTransform != null;
        }

        static void PruneVisuals()
        {
            visuals.RemoveAll(e => !VisualAlive(e));
        }

        static void PruneColliders()
        {
            colliders.RemoveAll(e => e.go == null || e.collider == null);
        }

        public static Transform GetOrCreateChild(Transform parent, string name)
        {
            Transform tf = parent.Find(name);
            if (tf != null) return tf;

            var go = new GameObject(name);
            go.transform.SetParent(parent, worldPositionStays: false);
            go.transform.localPosition = Vector3.zero;
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;
            go.AddComponent<MeshFilter>();
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = parent.GetComponent<MeshRenderer>()?.sharedMaterial;
            // 与原生 chunk 同一排序层/序（Chunk.CreateMesh 用的是 "Default", 10）。
            // 新建的 Renderer 默认 order=0，会比地形先画，排序上一眼就不对。
            mr.sortingLayerName = "Default";
            mr.sortingOrder = 10;
            return go.transform;
        }
    }

    // 自建碰撞体块的浮动原点跟随。
    //
    // 原生 TerrainColliderManager.Chunk 也是这么做的（ctor 里订阅、Position() 里重摆）：
    //   WorldView.main.positionOffset.OnChange += new Action(Position);
    //   transform.position = WorldView.ToLocalPosition(position);
    // 不订阅的话，飞船飞远触发 positionOffset 平移后，这块碰撞体会留在原地，
    // 洞的碰撞整体错位 —— 和之前"视觉正确、碰撞偏移"是同一个病根。
    public class CaveColliderFollow : MonoBehaviour
    {
        public Double2 position;

        bool hooked;

        void OnEnable()
        {
            Hook();
            Apply();
        }

        void OnDisable()
        {
            if (hooked && WorldView.main != null)
            {
                WorldView.main.positionOffset.OnChange -= new Action(Apply);
                hooked = false;
            }
        }

        void OnDestroy()
        {
            if (hooked && WorldView.main != null)
                WorldView.main.positionOffset.OnChange -= new Action(Apply);
        }

        void Update()
        {
            // WorldView 初始化晚于我们创建时，OnEnable 里 hook 不上，这里补挂
            if (!hooked)
            {
                Hook();
                Apply();
            }
        }

        void Hook()
        {
            if (hooked || WorldView.main == null) return;
            WorldView.main.positionOffset.OnChange += new Action(Apply);
            hooked = true;
        }

        public void Apply()
        {
            transform.position = WorldView.ToLocalPosition(position);
        }
    }
}
