using System;
using System.Collections.Generic;
using UnityEngine;
using SFS.WorldBase;

namespace SFSCave
{
    // 由 CaveStore 的笔画采样出每个角度的 [rSurf, a, b]，再生成：
    //   1) 下实体 mesh   —— 圆心 -> a(θ)          玩家踩的洞底/实心体
    //   2) 红区 mesh     —— b(θ) -> rSurf(θ)      顶板岩石（背壁）
    //   3) 红区碰撞多边形 —— [b..rSurf] 的连通带    一条 path = 一个自建碰撞体
    //
    // 关键性质（决定了 L 形能出一个碰撞体）：
    //   a(θ) 与 b(θ) 都是 θ 的单值函数，其间的区域必定是简单（不自交）多边形；
    //   d(θ) 的跳变只产生径向阶梯面，不产生自交，也不产生碎片。
    //   垂直竖井 b 被 rSurf 截平 → 红区厚度 0 → 自动不出红。
    public static class CaveShape
    {
        // 自适应角向采样：均匀基底 + 在笔画的角向特征处加密顶点。
        //
        // 必要性：纯径向竖井的角宽 ≈ tubeHalfThickness / R（约 1e-5 rad），
        // 均匀采样会把整个竖井漏掉，看起来就像"竖井无法表达"。
        // 但缺口窄 ≠ 不能表达 —— 只要在竖井所在角度插上采样点，
        // a(θ) 的 V 形缺口就能被极坐标径向模型正常画出来，无需换成带洞三角化。
        // 采样角缓冲。每次重建都要 new 一个几千元素的 List 并按序插入、再排序；
        // 拖拽期间每 0.08s 触发一次、每次若干 chunk，复用同一块缓冲省掉反复扩容。
        // 单线程且不重入（一次重建跑完才会进下一次），所以安全。
        static readonly List<double> angleBuf = new List<double>(1024);

        public static double[] BuildSampleAngles(Planet planet, double from, double size, int baseSegments)
        {
            return BuildSampleAngles(planet, from, size, baseSegments, CaveStore.ActiveList(planet));
        }

        // v0.4.34：笔画级角域剔除。一个 chunk 只关心落在自己角域里的笔画点；
        // 原来每条笔画的每个点都要在本 chunk 插 5 个加密角，长笔画 × 几百 chunk
        // 就是几十万次无效 TryAddAngle —— 这是"点越多越慢"的主因。
        // 用笔画的角向包围盒(θmid±θhalf, 含管半厚角余量)与 chunk 角域比中心距，
        // 不重叠就整条跳过。跨度接近半圈时直接放行，绝不误剔真洞。
        static bool StrokeMayOverlapArc(CaveStore.Stroke st, double t, double start, double end)
        {
            double slack = st.refRadius > 0 ? Math.Asin(Math.Min(1.0, t / st.refRadius)) : Math.PI;
            double half = st.thetaHalf + slack;
            double cm = (start + end) * 0.5;
            double ch = (end - start) * 0.5;
            if (half + ch >= Math.PI) return true;   // 覆盖过半圈，保守放行
            return Math.Abs(CaveStore.AngleDiff(st.thetaMid, cm)) <= half + ch + 1e-9;
        }

        // 热路径重载：调用方已经取过 ActiveList 就传进来，别取第二次
        public static double[] BuildSampleAngles(Planet planet, double from, double size, int baseSegments,
            List<CaveStore.Stroke> strokes)
        {
            double start = from * 2.0 * Math.PI;
            double end = (from + size) * 2.0 * Math.PI;

            var list = angleBuf;
            list.Clear();
            if (list.Capacity < baseSegments + 16) list.Capacity = baseSegments + 16;

            for (int k = 0; k <= baseSegments; k++)
                list.Add(start + (end - start) * (double)k / baseSegments);

            // 每个笔画点插几个加密角 —— 按总预算分摊，笔画一长就自动降密度，
            // 否则几百个点的长笔画会把采样角堆到几万个，重建一次要几秒。
            int m = ArcSampleCount(strokes, baseSegments);

            if (strokes != null && strokes.Count > 0)
            {
                for (int s = 0; s < strokes.Count; s++)
                {
                    CaveStore.Stroke st = strokes[s];
                    double t = st.halfThickness > 0 ? st.halfThickness : CaveConfig.tubeHalfThickness;
                    // v0.4.34：整条笔画的角域与 chunk 无关 → 直接跳过，省掉所有点的加密角循环
                    if (!StrokeMayOverlapArc(st, t, start, end)) continue;
                    for (int i = 0; i < st.theta.Length; i++)
                    {
                        double r = st.radius[i];
                        // 圆管在角度上的精确半宽：sin(Δθ) = t/r ⇒ Δθ = asin(t/r)。
                        // 以前用 t/r 近似，在 t 接近 r 时会明显偏小，管口被截窄。
                        double slack = (r > 0) ? Math.Asin(Math.Min(1.0, t / r)) : Math.PI;
                        if (!(slack > 0)) continue;

                        if (m <= 1)
                        {
                            TryAddAngle(list, st.theta[i], start, end);
                            continue;
                        }

                        // 余弦分布：两头密中间疏。管口两侧圆弧曲率最大，
                        // 均匀采样会在那里留下明显的直线段。0.999 是留一点余量，
                        // 刚好落在边界上时浮点误差会把它判成管外，反而漏掉。
                        for (int j = 0; j < m; j++)
                        {
                            double f = -0.999 * Math.Cos(Math.PI * j / (m - 1));
                            TryAddAngle(list, st.theta[i] + slack * f, start, end);
                        }
                    }
                }
            }

            list.Sort();

            const double eps = 1e-9;            // 仅去掉真正重合的点，保留窄缺口
            var res = new List<double>(list.Count);
            for (int i = 0; i < list.Count; i++)
                if (res.Count == 0 || list[i] - res[res.Count - 1] > eps)
                    res.Add(list[i]);

            return res.ToArray();
        }

        static int ArcSampleCount(List<CaveStore.Stroke> strokes, int baseSegments)
        {
            // 拖拽只涂色模式下，地形 mesh 根本不重建（UpdateStroke 直接 return），
            // BuildSampleAngles 不会被调用 —— 这里的低密度分支仅作 dragLowDetail 独立开关用。
            int m = CaveConfig.dragLowDetail ? CaveConfig.dragArcSamples : CaveConfig.cavityArcSamples;
            if (m < 3) m = 3;
            if ((m & 1) == 0) m++;                  // 必须奇数，否则取不到正中点

            int pointTotal = 0;
            if (strokes != null)
                for (int s = 0; s < strokes.Count; s++)
                    if (strokes[s] != null && strokes[s].theta != null)
                        pointTotal += strokes[s].theta.Length;

            if (pointTotal <= 0) return m;

            int budget = CaveConfig.maxSampleAngles - baseSegments - 1;
            int allowed = budget / pointTotal;
            return Math.Max(1, Math.Min(m, allowed));
        }

        static void TryAddAngle(List<double> list, double ang, double start, double end)
        {
            // 折算到本 chunk 的角域（处理 ±2π 跨界）
            for (int n = -1; n <= 1; n++)
            {
                double v = ang + n * 2.0 * Math.PI;
                if (v >= start && v <= end)
                {
                    list.Add(v);
                    return;
                }
            }
        }

        // 复用的列表池：每个采样角度一个 List<Span>，避免每次重建都分配上千个 List。
        static List<Span>[] spanPool = new List<Span>[0];

        static List<Span>[] AcquireSpanLists(int n)
        {
            if (spanPool.Length < n) spanPool = new List<Span>[n];

            var result = new List<Span>[n];
            for (int i = 0; i < n; i++)
            {
                if (spanPool[i] == null) spanPool[i] = new List<Span>();
                else spanPool[i].Clear();
                result[i] = spanPool[i];
            }
            return result;
        }

        // 一套网格要用的五张 UV。uv4/uv5 只有水行星才填。
        public struct MeshUv
        {
            public Vector2[] uv;
            public Vector2[] uv2;
            public Vector2[] uv3;
            public Vector2[] uv4;       // 无水行星为 null
            public Vector2[] uv5;       // 无水行星为 null
        }

        // 只要空腔、不要 UV 的版本（碰撞体用：它只改 PolygonCollider2D，没有 mesh）。
        // 省掉一次扩展角查询和一次贴图索引查询。
        public static void SampleRange(Planet planet, double from, double size, int segments,
            out double[] theta, out double[] rSurf, out List<Span>[] cavities)
        {
            // ActiveList 只取一次：有 pending 时它会 new 一个 List，
            // 取两次（BuildSampleAngles 里一次、这里一次）就是两倍的临时分配。
            var strokes = CaveStore.ActiveList(planet);

            theta = BuildSampleAngles(planet, from, size, segments, strokes);
            int n = theta.Length;
            rSurf = new double[n];
            cavities = AcquireSpanLists(n);

            double[] heights = planet.GetTerrainHeightAtAngles(theta, false);

            double R = planet.Radius;
            for (int k = 0; k < n; k++)
            {
                double rs = R + heights[k];
                rSurf[k] = rs;
                CaveStore.Sample(planet, strokes, theta[k], rs, cavities[k]);
            }
        }

        // from/size 为归一化(0..1)，内部换算成弧度。
        // cavities[k] = 该角度上的【所有】空腔区间（由内到外排序），可能为空。
        public static void SampleRange(Planet planet, double from, double size, int segments, int lod,
            out double[] theta, out double[] rSurf, out List<Span>[] cavities, out CaveTerrainUV uv)
        {
            // 同上：ActiveList 只取一次，传给 BuildSampleAngles 再用
            var strokes = CaveStore.ActiveList(planet);

            theta = BuildSampleAngles(planet, from, size, segments, strokes);
            int n = theta.Length;

            uv = new CaveTerrainUV(planet, from, size, lod);

            // 批量查一次，不要逐点查。
            // 逐点调 GetTerrainHeightAtAngles 意味着每个 chunk 重建要做 ~1000 次调用
            // 和 ~1000 次 double[1] 分配 —— 拖笔刷时每加一个点就重建一次，直接卡死。
            // 多查一个角是为了算坡度（uv3.x = h[k] - h[k+1]）。
            double[] heights = planet.GetTerrainHeightAtAngles(uv.ExtendAngles(theta), false);
            uv.SetHeights(heights);
            uv.SetTextureSamples(theta);

            rSurf = new double[n];
            cavities = AcquireSpanLists(n);

            double R = planet.Radius;
            for (int k = 0; k < n; k++)
            {
                double rs = R + heights[k];
                rSurf[k] = rs;
                CaveStore.Sample(planet, strokes, theta[k], rs, cavities[k]);
            }
        }

        // 核心层顶面：最内层空腔的下边界；没有空腔时就是地表。
        public static double CoreTop(double rSurf, List<Span> cav)
        {
            return (cav != null && cav.Count > 0) ? cav[0].a : rSurf;
        }

        // 由 topIndex 定位「空腔之上的那层实体」。
        //   topIndex 0  → 最外层空腔之上，一直顶到地表 = 红区（地壳）
        //   topIndex ≥1 → 更深层，被空腔四面围住 = 悬空岛
        // 从【顶】往下编号，比从底往上稳定：边缘处空腔增减主要发生在内层。
        public static bool TryUpperLayer(double rSurf, List<Span> cav, int topIndex, double minThickness,
            out double inner, out double outer)
        {
            inner = 0;
            outer = 0;
            if (cav == null) return false;

            int j = cav.Count - 1 - topIndex;
            if (j < 0) return false;

            inner = cav[j].b;
            outer = (j + 1 < cav.Count) ? cav[j + 1].a : rSurf;
            return (outer - inner) > minThickness;
        }

        // ---- 核心层 mesh：圆心 -> 最内层空腔底（无空腔即地表） ----------------------------
        public static void BuildCoreMesh(Planet planet, double[] theta, double[] rSurf, List<Span>[] cavities,
            Vector3 offsetV, CaveTerrainUV uvC,
            out Vector3[] verts, out int[] tris, out MeshUv uv)
        {
            int m = theta.Length - 1;
            int n = theta.Length;
            double[] a = new double[n];
            for (int k = 0; k < n; k++) a[k] = CoreTop(rSurf[k], cavities[k]);

            verts = new Vector3[n + 1];
            uv = AllocUv(n + 1, uvC.hasWater);

            verts[0] = new Vector3(-offsetV.x, -offsetV.y, 0f); // 圆心
            uv.uv[0] = CaveTerrainUV.CenterUv;
            uv.uv2[0] = CaveTerrainUV.CenterUv2;
            uv.uv3[0] = Vector2.zero;                 // 原生的 otherData[0] 从未赋值，就是 (0,0)
            if (uv.uv4 != null) uv.uv4[0] = Vector2.zero;
            if (uv.uv5 != null) uv.uv5[0] = CaveTerrainUV.CenterUv5;

            for (int k = 0; k < n; k++)
            {
                verts[k + 1] = ToLocal(theta[k], a[k], offsetV);
                uv.uv[k + 1] = uvC.Uv(theta[k]);
                // 外缘 = 洞底，v 按【绝对半径】取，别让贴图跟着各 chunk 的洞深拉伸
                uv.uv[k + 1].y = uvC.V(a[k]);
                uv.uv2[k + 1] = uvC.Uv2(theta[k], a[k]);
                uv.uv3[k + 1] = uvC.Uv3(k);
                if (uv.uv4 != null) uv.uv4[k + 1] = uvC.Uv4(k);
                if (uv.uv5 != null) uv.uv5[k + 1] = uvC.Uv5(theta[k], k);
            }

            tris = new int[m * 3];
            int ti = 0;
            for (int k = 0; k < m; k++)
            {
                tris[ti++] = 0;
                tris[ti++] = k + 2;
                tris[ti++] = k + 1;
            }
        }

        static MeshUv AllocUv(int count, bool hasWater)
        {
            var uv = new MeshUv
            {
                uv = new Vector2[count],
                uv2 = new Vector2[count],
                uv3 = new Vector2[count]
            };
            if (hasWater)
            {
                uv.uv4 = new Vector2[count];
                uv.uv5 = new Vector2[count];
            }
            return uv;
        }

        // ---- 上覆实体层 mesh：逐【层】铺四边形 -------------------------------------------
        // 一"层" = 一个空腔上方那层实体。相邻两角的空腔按【径向重叠】配对，
        // 不能按 topIndex 下标配对：空腔合并/分裂时（数量一变）下标会跳到
        // 另一个空腔上，带子直接横跨洞体 —— 视觉上是一块拉花的错层，
        // 喂给碰撞体就是自交多边形，Box2D 分解出细丝挡洞（同一根病根）。
        public static void BuildUpperMesh(Planet planet, double[] theta, double[] rSurf, List<Span>[] cavities,
            Vector3 offsetV, CaveTerrainUV uvC,
            out Vector3[] verts, out int[] tris, out MeshUv uv)
        {
            var cv = new List<Vector3>();
            var ct = new List<int>();
            var cuv = new List<Vector2>();
            var cuv2 = new List<Vector2>();
            var cuv3 = new List<Vector2>();
            var cuv4 = uvC.hasWater ? new List<Vector2>() : null;
            var cuv5 = uvC.hasWater ? new List<Vector2>() : null;

            int n = theta.Length;
            double minT = CaveConfig.minRedThickness;

            for (int k = 1; k < n; k++)
            {
                var ca = cavities[k - 1];
                var cb = cavities[k];
                if (ca.Count == 0 || cb.Count == 0) continue;

                GetMatchBuf(Math.Max(ca.Count, cb.Count));
                int pairs = MatchSpans(ca, cb, matchL, matchR);

                for (int p = 0; p < pairs; p++)
                {
                    int ia = matchL[p], ib = matchR[p];
                    double inn0 = ca[ia].b, out0 = Above(ca, ia, rSurf[k - 1]);
                    double inn1 = cb[ib].b, out1 = Above(cb, ib, rSurf[k]);

                    if (out0 - inn0 <= minT || out1 - inn1 <= minT) continue;

                    int i0 = cv.Count; cv.Add(ToLocal(theta[k - 1], inn0, offsetV));
                    int i1 = cv.Count; cv.Add(ToLocal(theta[k], inn1, offsetV));
                    int i2 = cv.Count; cv.Add(ToLocal(theta[k], out1, offsetV));
                    int i3 = cv.Count; cv.Add(ToLocal(theta[k - 1], out0, offsetV));

                    // 正面
                    ct.Add(i0); ct.Add(i1); ct.Add(i2);
                    ct.Add(i0); ct.Add(i2); ct.Add(i3);
                    // 反面（从空腔里抬头看顶板）
                    ct.Add(i0); ct.Add(i2); ct.Add(i1);
                    ct.Add(i0); ct.Add(i3); ct.Add(i2);

                    var ua = uvC.Uv(theta[k - 1]);
                    var ub = uvC.Uv(theta[k]);
                    // v 分量按绝对半径取，别让贴图跟着扇形/洞深拉伸（见 CaveConfig.radialTerrainV）
                    ua.y = uvC.V(inn0);
                    ub.y = uvC.V(inn1);
                    var ubo = uvC.Uv(theta[k]);     ubo.y = uvC.V(out1);
                    var uao = uvC.Uv(theta[k - 1]); uao.y = uvC.V(out0);

                    cuv.Add(ua); cuv.Add(ub); cuv.Add(ubo); cuv.Add(uao);

                    cuv2.Add(uvC.Uv2(theta[k - 1], inn0));
                    cuv2.Add(uvC.Uv2(theta[k], inn1));
                    cuv2.Add(uvC.Uv2(theta[k], out1));
                    cuv2.Add(uvC.Uv2(theta[k - 1], out0));

                    // 顶板的坡度/贴图索引沿用该角度地表的取值：顶板本来就是地壳的一部分，
                    // 用同一套值才不会在洞口边缘出现材质突变。
                    var u3a = uvC.Uv3(k - 1);
                    var u3b = uvC.Uv3(k);
                    cuv3.Add(u3a); cuv3.Add(u3b); cuv3.Add(u3b); cuv3.Add(u3a);

                    if (cuv4 != null)
                    {
                        var u4a = uvC.Uv4(k - 1);
                        var u4b = uvC.Uv4(k);
                        cuv4.Add(u4a); cuv4.Add(u4b); cuv4.Add(u4b); cuv4.Add(u4a);

                        var u5a = uvC.Uv5(theta[k - 1], k - 1);
                        var u5b = uvC.Uv5(theta[k], k);
                        cuv5.Add(u5a); cuv5.Add(u5b); cuv5.Add(u5b); cuv5.Add(u5a);
                    }
                }
            }

            verts = cv.ToArray(); tris = ct.ToArray();
            uv = new MeshUv
            {
                uv = cuv.ToArray(),
                uv2 = cuv2.ToArray(),
                uv3 = cuv3.ToArray(),
                uv4 = cuv4 != null ? cuv4.ToArray() : null,
                uv5 = cuv5 != null ? cuv5.ToArray() : null
            };
        }

        // ===== 0.4.1 无缝单层渲染：每角一段 [c[0].b, rSurf] 铺到地表（实测无缝）=====
        // 与逐层版 BuildShadowMesh 对照用。单层把内部空腔填成绿岩（双层视觉合并），
        // 但地表连续、零漏天。开关 shadowRenderSingleLayer 选择。
        public static void BuildShadowMeshSingle(Planet planet, double[] theta, double[] rSurf,
            List<Span>[] cavities, Vector3 offsetV, CaveTerrainUV uvC,
            out Vector3[] verts, out int[] tris, out MeshUv uv)
        {
            var cv = new List<Vector3>();
            var ct = new List<int>();
            var cuv = new List<Vector2>();
            var cuv2 = new List<Vector2>();
            var cuv3 = new List<Vector2>();
            var cuv4 = uvC.hasWater ? new List<Vector2>() : null;
            var cuv5 = uvC.hasWater ? new List<Vector2>() : null;

            int n = theta.Length;
            double minT = CaveConfig.minRedThickness;
            double eps = CaveConfig.colliderPathEpsilon;

            // 每角的背光段 [b0, rSurf]；无墙/厚度不足则 inner>outer 表示无效
            var inner = new double[n];
            var outer = new double[n];
            for (int k = 0; k < n; k++)
            {
                var c = cavities[k];
                if (c == null || c.Count == 0) { inner[k] = 1; outer[k] = 0; continue; }
                double b0 = c[0].b, rs = rSurf[k];
                if (rs - b0 < minT) { inner[k] = 1; outer[k] = 0; continue; }
                inner[k] = b0; outer[k] = rs;
            }

            for (int k = 1; k < n; k++)
            {
                bool okA = outer[k - 1] > inner[k - 1];
                bool okB = outer[k] > inner[k];
                if (!okA || !okB) continue;
                // 径向重叠判定（与 BuildShadowPaths 一致）
                if (inner[k] > outer[k - 1] + eps || inner[k - 1] > outer[k] + eps) continue;

                double inn0 = inner[k - 1], out0 = outer[k - 1];
                double inn1 = inner[k], out1 = outer[k];

                int i0 = cv.Count; cv.Add(ToLocal(theta[k - 1], inn0, offsetV));
                int i1 = cv.Count; cv.Add(ToLocal(theta[k], inn1, offsetV));
                int i2 = cv.Count; cv.Add(ToLocal(theta[k], out1, offsetV));
                int i3 = cv.Count; cv.Add(ToLocal(theta[k - 1], out0, offsetV));

                ct.Add(i0); ct.Add(i1); ct.Add(i2);
                ct.Add(i0); ct.Add(i2); ct.Add(i3);
                ct.Add(i0); ct.Add(i2); ct.Add(i1);
                ct.Add(i0); ct.Add(i3); ct.Add(i2);

                var ua = uvC.Uv(theta[k - 1]); ua.y = uvC.V(inn0);
                var ub = uvC.Uv(theta[k]);     ub.y = uvC.V(inn1);
                var ubo = uvC.Uv(theta[k]);     ubo.y = uvC.V(out1);
                var uao = uvC.Uv(theta[k - 1]); uao.y = uvC.V(out0);
                cuv.Add(ua); cuv.Add(ub); cuv.Add(ubo); cuv.Add(uao);

                cuv2.Add(uvC.Uv2(theta[k - 1], inn0));
                cuv2.Add(uvC.Uv2(theta[k], inn1));
                cuv2.Add(uvC.Uv2(theta[k], out1));
                cuv2.Add(uvC.Uv2(theta[k - 1], out0));

                var u3a = uvC.Uv3(k - 1);
                var u3b = uvC.Uv3(k);
                cuv3.Add(u3a); cuv3.Add(u3b); cuv3.Add(u3b); cuv3.Add(u3a);

                if (cuv4 != null)
                {
                    var u4a = uvC.Uv4(k - 1);
                    var u4b = uvC.Uv4(k);
                    cuv4.Add(u4a); cuv4.Add(u4b); cuv4.Add(u4b); cuv4.Add(u4a);
                    var u5a = uvC.Uv5(theta[k - 1], k - 1);
                    var u5b = uvC.Uv5(theta[k], k);
                    cuv5.Add(u5a); cuv5.Add(u5b); cuv5.Add(u5b); cuv5.Add(u5a);
                }
            }

            verts = cv.ToArray(); tris = ct.ToArray();
            uv = new MeshUv
            {
                uv = cuv.ToArray(),
                uv2 = cuv2.ToArray(),
                uv3 = cuv3.ToArray(),
                uv4 = cuv4 != null ? cuv4.ToArray() : null,
                uv5 = cuv5 != null ? cuv5.ToArray() : null
            };
        }


        // ===== 灯泡模型渲染：上覆实体层 = 背光区，与 BuildShadowPaths 碰撞完全一致 =====
        // 每个采样角 k 的背光段 = [b0, rSurf]（第一堵墙外缘到地表），厚度不足 minT 则跳过。
        // 相邻角的背光段按径向重叠配对铺 quad —— 跟碰撞的连通判定同一套规则，
        // 保证"看到的实体"就是"撞到的实体"，消除旧三层模型与碰撞对不上的漏天蓝缝。
        public static void BuildShadowMesh(Planet planet, double[] theta, double[] rSurf,
            List<Span>[] cavities, Vector3 offsetV, CaveTerrainUV uvC,
            out Vector3[] verts, out int[] tris, out MeshUv uv)
        {
            var cv = new List<Vector3>();
            var ct = new List<int>();
            var cuv = new List<Vector2>();
            var cuv2 = new List<Vector2>();
            var cuv3 = new List<Vector2>();
            var cuv4 = uvC.hasWater ? new List<Vector2>() : null;
            var cuv5 = uvC.hasWater ? new List<Vector2>() : null;

            int n = theta.Length;
            if (CaveConfig.ufModel)
            {
                // v0.4.9：与碰撞读同一份 UF 连通域，逐精确段铺 quad。
                // 段边界是采样值 c[i].b / c[i+1].a，不是格子角点 → 无方块化。
                // 洞口端帽斜向延拓到相邻无洞角地表（与碰撞 EmitUFPath 同源），洞口尖灭。
                var uf = BuildUF(theta, rSurf, cavities);
                double re = CaveConfig.renderExpand > 0 ? CaveConfig.renderExpand : 0;
                foreach (var g in uf.groups)
                foreach (var chain in ChainsForEmit(g, theta.Length))
                {
                    if (chain.Count < 2) continue;
                    int k0 = chain[0].k, km = chain[chain.Count - 1].k;
                    int span = CaveConfig.ufCapSpan < 1 ? 1 : CaveConfig.ufCapSpan;
                    int eL = -1, eR = -1;
                    for (int d = 1; d <= span; d++) { int kk = k0 - d; if (kk < 0 || cavities[kk].Count > 0) break; eL = kk; }
                    for (int d = 1; d <= span; d++) { int kk = km + d; if (kk >= n || cavities[kk].Count > 0) break; eR = kk; }
                    // v0.4.22：实体带半径同步外扩（内边界 lo 减、外边界 hi 加，夹地表内），与碰撞一致。
                    // 端帽的地表点 rSurf[eL/eR] 不扩——地表之上没有岩体。
                    var ec = new List<UFSeg>(chain.Count);
                    foreach (var s in chain)
                        ec.Add(new UFSeg { k = s.k, lo = s.lo - re,
                            hi = System.Math.Min(s.hi + re, rSurf[s.k]), root = s.root });
                    // 左端帽：地表端点 → 首段（退化成三角）
                    if (eL >= 0)
                        EmitShadowQuad(cv, ct, cuv, cuv2, cuv3, cuv4, cuv5, uvC,
                            theta[eL], theta[k0], rSurf[eL], rSurf[eL],
                            ec[0].lo, ec[0].hi, offsetV, eL, k0);
                    // 内部 quad
                    for (int i = 1; i < ec.Count; i++)
                    {
                        var a = ec[i - 1]; var b = ec[i];
                        EmitShadowQuad(cv, ct, cuv, cuv2, cuv3, cuv4, cuv5, uvC,
                            theta[a.k], theta[b.k], a.lo, a.hi, b.lo, b.hi, offsetV, a.k, b.k);
                    }
                    // 右端帽：末段 → 地表端点（退化成三角）
                    if (eR >= 0)
                        EmitShadowQuad(cv, ct, cuv, cuv2, cuv3, cuv4, cuv5, uvC,
                            theta[km], theta[eR], ec[ec.Count - 1].lo, ec[ec.Count - 1].hi,
                            rSurf[eR], rSurf[eR], offsetV, km, eR);
                }
            }
            else if (CaveConfig.componentModel)
            {
                // v0.4.7：与碰撞读同一份 CompGrid，逐 solid 格铺 quad。
                // 每格四角 (θk,rj)-(θk+1,rj+1) 直接喂 EmitShadowQuad，UV 照常。
                // 不再逐 band 铺，U 形拐角的伪细楔随之消失。
                var g = BuildCompGrid(theta, rSurf, cavities, CaveConfig.componentVisualGridRows);
                int rows = g.rows;
                for (int k = 0; k < n - 1; k++)
                {
                    double th0 = g.theta[k], th1 = g.theta[k + 1];
                    for (int j = 0; j < rows - 1; j++)
                    {
                        if (g.id[k * rows + j] < 0) continue;
                        double r0 = g.rMin + (g.rMax - g.rMin) * j / (rows - 1);
                        double r1 = g.rMin + (g.rMax - g.rMin) * (j + 1) / (rows - 1);
                        EmitShadowQuad(cv, ct, cuv, cuv2, cuv3, cuv4, cuv5, uvC,
                            th0, th1, r0, r1, r0, r1, offsetV, k, k + 1);
                    }
                }
            }
            else
            {
                // 旧：逐条带铺 quad
                var bands = BuildShadowBands(theta, rSurf, cavities);
                for (int b = 0; b < bands.Count; b++)
                {
                    var ang = bands[b].angles;
                    var sp = bands[b].spans;
                    for (int i = 1; i < ang.Count; i++)
                    {
                        int k0 = ang[i - 1], k1 = ang[i];
                        int s0 = sp[i - 1], s1 = sp[i];
                        double inn0 = cavities[k0][s0].b, out0 = Above(cavities[k0], s0, rSurf[k0]);
                        double inn1 = cavities[k1][s1].b, out1 = Above(cavities[k1], s1, rSurf[k1]);
                        EmitShadowQuad(cv, ct, cuv, cuv2, cuv3, cuv4, cuv5, uvC,
                            theta[k0], theta[k1], inn0, out0, inn1, out1, offsetV, k0, k1);
                    }
                }
            }

            verts = cv.ToArray(); tris = ct.ToArray();
            uv = new MeshUv
            {
                uv = cuv.ToArray(),
                uv2 = cuv2.ToArray(),
                uv3 = cuv3.ToArray(),
                uv4 = cuv4 != null ? cuv4.ToArray() : null,
                uv5 = cuv5 != null ? cuv5.ToArray() : null
            };
        }

        // 铺一段背光实体带的前后两面 quad（正面 + 反面，双面可见），含全部 UV 通道。
        // ===== v0.4.25：渲染与碰撞严格同源（链条带铺面，不做通用三角化）=====
        // 通用耳切三角化在真实 game path（63 顶点、端帽自交）上会漏面/吐细丝。
        // 这里直接用碰撞 EmitUFPath 的同一份 chain：相邻段铺 quad、端帽铺三角，
        // 每个面片都是按 θ–r 条带构造的，天然不会自交，也不会漏掉碰撞覆盖区。
        public static void BuildShadowMeshFromUF(double[] theta, double[] rSurf,
            List<Span>[] cavities, Vector3 offsetV, CaveTerrainUV uvC,
            out Vector3[] verts, out int[] tris, out MeshUv uv)
        {
            var cv = new List<Vector3>();
            var ct = new List<int>();
            var cuv = new List<Vector2>();
            var cuv2 = new List<Vector2>();
            var cuv3 = new List<Vector2>();
            var cuv4 = uvC.hasWater ? new List<Vector2>() : null;
            var cuv5 = uvC.hasWater ? new List<Vector2>() : null;

            int n = theta.Length;
            var uf = BuildUF(theta, rSurf, cavities);
            var offset2 = new Vector2(offsetV.x, offsetV.y);
            foreach (var g in uf.groups)
            foreach (var chain in ChainsForEmit(g, n))
            {
                int m = chain.Count;
                if (m < 3) continue;
                int k0 = chain[0].k, km = chain[m - 1].k;

                // 与 EmitUFPath 逐字相同的端帽判定
                int span = CaveConfig.ufCapSpan < 1 ? 1 : CaveConfig.ufCapSpan;
                int eL = -1, eR = -1;
                for (int d = 1; d <= span; d++)
                {
                    int kk = k0 - d;
                    if (kk < 0 || cavities[kk].Count > 0) break;
                    eL = kk;
                }
                for (int d = 1; d <= span; d++)
                {
                    int kk = km + d;
                    if (kk >= n || cavities[kk].Count > 0) break;
                    eR = kk;
                }

                // 用 path 自身的闭合轮廓面积做细条过滤（与碰撞 EmitUFPath 同一阈值）
                var loop = new List<Vector2>(m * 2 + 2);
                for (int i = 0; i < m; i++) loop.Add(ToLocalD(theta[chain[i].k], chain[i].lo, offset2));
                if (eR >= 0) loop.Add(ToLocalD(theta[eR], rSurf[eR], offset2));
                for (int i = m - 1; i >= 0; i--) loop.Add(ToLocalD(theta[chain[i].k], chain[i].hi, offset2));
                if (eL >= 0) loop.Add(ToLocalD(theta[eL], rSurf[eL], offset2));
                double area2 = 0;
                for (int i = 0; i < loop.Count; i++)
                {
                    var a = loop[i]; var b = loop[(i + 1) % loop.Count];
                    area2 += a.x * b.y - b.x * a.y;
                }
                if (System.Math.Abs(area2) * 0.5 < CaveConfig.minPathArea) continue;

                // v0.4.28：渲染也走同一份横向外扩后的轮廓（与碰撞 path 严格同源）。
                // 不用条带 quad，否则渲染不会同步外扩，会重新露出缝。
                if (CaveConfig.renderExpand > 0)
                {
                    var expanded = CaveConfig.expandHorizontalOnly
                        ? ExpandPolygonHorizontal(loop.ToArray(), CaveConfig.renderExpand)
                        : ExpandPolygon(loop.ToArray(), CaveConfig.renderExpand);
                    expanded = SimplifyLoop(expanded);
                    TriangulatePath(expanded, theta, null, offsetV, uvC, cv, ct, cuv, cuv2, cuv3);
                    continue;
                }

                // 内部条带：相邻角 lo/hi 连成 quad（和旧 BuildShadowMesh 的铺法一致）
                for (int i = 1; i < m; i++)
                {
                    var a = chain[i - 1]; var b = chain[i];
                    EmitShadowQuad(cv, ct, cuv, cuv2, cuv3, cuv4, cuv5, uvC,
                        theta[a.k], theta[b.k], a.lo, a.hi, b.lo, b.hi, offsetV, a.k, b.k);
                }
                // 左端帽：地表点（零厚度）→ 首段 lo/hi
                if (eL >= 0)
                    EmitShadowQuad(cv, ct, cuv, cuv2, cuv3, cuv4, cuv5, uvC,
                        theta[eL], theta[k0], rSurf[eL], rSurf[eL],
                        chain[0].lo, chain[0].hi, offsetV, eL, k0);
                // 右端帽：末段 lo/hi → 地表点（零厚度）
                if (eR >= 0)
                    EmitShadowQuad(cv, ct, cuv, cuv2, cuv3, cuv4, cuv5, uvC,
                        theta[km], theta[eR], chain[m - 1].lo, chain[m - 1].hi,
                        rSurf[eR], rSurf[eR], offsetV, km, eR);
            }

            verts = cv.ToArray();
            tris = ct.ToArray();
            uv.uv = cuv.ToArray();
            uv.uv2 = cuv2.ToArray();
            uv.uv3 = cuv3.ToArray();
            uv.uv4 = cuv4 != null ? cuv4.ToArray() : null;
            uv.uv5 = cuv5 != null ? cuv5.ToArray() : null;
        }

        // ===== v0.4.24 旧通用三角化（保留给 debug 红区；主渲染已不再使用）=====
        // 碰撞用 CaveRuntime.ApplyCollider → BuildShadowPaths 得到 Vector2[][] path；
        // 渲染不再另铺 quad，而是把【同一份 path】三角化成 mesh。
        // 这样“看得见的红区”与“撞得到的红区”逐顶点一致。
        public static void BuildShadowMeshFromPaths(double[] theta, double[] rSurfArr, List<Vector2[]> paths,
            Vector3 offsetV, CaveTerrainUV uvC,
            out Vector3[] verts, out int[] tris, out MeshUv uv)
        {
            var cv = new List<Vector3>();
            var ct = new List<int>();
            var cuv = new List<Vector2>();
            var cuv2 = new List<Vector2>();
            var cuv3 = new List<Vector2>();
            // v0.4.56：水行星上 SFS/Terrain shader 还要 uv4/uv5（水线），
            // 缺失会被当默认值 → 沙滩白。core mesh 用 AllocUv(hasWater) 分了这两张，
            // 这里必须同样补上，才能真正与原生地表共用一套纹理数据。
            var cuv4 = uvC != null && uvC.hasWater ? new List<Vector2>() : null;
            var cuv5 = uvC != null && uvC.hasWater ? new List<Vector2>() : null;
            if (paths != null)
                foreach (var path in paths)
                    TriangulatePath(path, theta, rSurfArr, offsetV, uvC, cv, ct, cuv, cuv2, cuv3, cuv4, cuv5);
            verts = cv.ToArray();
            tris = ct.ToArray();
            uv.uv = cuv.ToArray();
            uv.uv2 = cuv2.ToArray();
            uv.uv3 = cuv3.ToArray();
            uv.uv4 = cuv4 != null ? cuv4.ToArray() : null;
            uv.uv5 = cuv5 != null ? cuv5.ToArray() : null;
        }

        // 给 debug 红区按钮用：只需要顶点/三角，不需要 UV。
        public static void BuildMeshFromPaths(List<Vector2[]> paths, Vector3 offsetV, float z,
            out Vector3[] verts, out int[] tris)
        {
            var cv = new List<Vector3>();
            var ct = new List<int>();
            if (paths != null)
                foreach (var path in paths)
                    TriangulatePath(path, null, null, offsetV, null, cv, ct, null, null, null);
            verts = cv.ToArray();
            tris = ct.ToArray();
            // 调试层统一抬到指定 z，避免和实体红区 z-fighting；顶点本身已在 mesh 局部坐标。
            if (z != 0f && verts != null)
                for (int i = 0; i < verts.Length; i++) verts[i].z = z;
        }

        static void TriangulatePath(Vector2[] p, double[] theta, double[] rSurfArr, Vector3 offsetV, CaveTerrainUV uvC,
            List<Vector3> cv, List<int> ct, List<Vector2> cuv, List<Vector2> cuv2, List<Vector2> cuv3,
            List<Vector2> cuv4 = null, List<Vector2> cuv5 = null)
        {
            int n = p != null ? p.Length : 0;
            if (n < 3) return;

            // 统一成 CCW，耳切判据才是“左转凸角”。
            float area2 = 0f;
            for (int i = 0; i < n; i++)
            {
                var a = p[i]; var b = p[(i + 1) % n];
                area2 += a.x * b.y - b.x * a.y;
            }
            var ord = new int[n];
            for (int i = 0; i < n; i++) ord[i] = i;
            if (area2 < 0f) System.Array.Reverse(ord);

            int baseIndex = cv.Count;
            for (int i = 0; i < n; i++)
            {
                var q = p[i];
                cv.Add(new Vector3(q.x, q.y, 0f));
                if (uvC == null) continue;
                // path 顶点是减去 offset 后的局部坐标，加回去才是行星坐标。
                double px = q.x + offsetV.x, py = q.y + offsetV.y;
                double th = System.Math.Atan2(py, px);
                double r = System.Math.Sqrt(px * px + py * py);
                // v0.4.53：贴图索引/坡度必须按顶点真实角度在 uvC 自己的采样数组里查。
                // 旧代码用 NearestTheta(theta, th) 的 k —— theta 是碰撞采样角 cTheta（64 点
                // + seam eps），而 uvC 是按视觉采样角（几百点）构造的，两套 heigths/texSamples
                // 长度与基准都不同，拿 cTheta 的下标去索引视觉数组 → uv3.y 贴图索引错位，
                // 本该草地的位置采到沙滩贴图，表现为地表上冒出沙滩白的块。
                var u = uvC.Uv(th);
                // v0.4.57：洞壁 uv.y 用【相对洞深】。旧的 1-r/R 在月球(R≈86500m)上
                // 几十米洞深只对应 v≈1e-4，被压成一条线 → SFS/Terrain 采样退化成
                // 径向 1D 条纹。用 (rSurf-r)/depth 把 [地表-200m, 地表] 铺满 v∈[0,1]。
                // rSurfArr 是碰撞采样角 cR 的地表半径，与 theta=cTheta 一一对应。
                if (CaveConfig.caveWallRadialUv && rSurfArr != null && rSurfArr.Length > 0)
                {
                    int kk = NearestTheta(theta, th);
                    double rs = rSurfArr[System.Math.Min(kk, rSurfArr.Length - 1)];
                    u.y = Mathf.Clamp01((float)((rs - r) / CaveConfig.caveWallUvDepth));
                }
                else
                    u.y = uvC.V(r);
                cuv.Add(u);
                cuv2.Add(uvC.Uv2(th, r));
                cuv3.Add(uvC.Uv3At(th));
                // v0.4.56：水线 uv4/uv5 按同一角度/索引查，与 core mesh 一致。
                if (cuv4 != null) cuv4.Add(uvC.Uv4(uvC.IndexAt(th)));
                if (cuv5 != null) cuv5.Add(uvC.Uv5(th, uvC.IndexAt(th)));
            }

            // v0.4.47：耳切 O(n³)→O(n²)。双向链表维护剩余顶点、预计算凸性、
            // 只重算被删点的两个邻居。ord 的 slot 编号固定，出耳顺序从最小存活 slot 扫起，
            // 与旧版 idx=List 压缩后的“从 i=0 重扫”完全等价 —— headless 1000 组（凸/自交/
            // 退化/细丝）tris 逐字节一致。几何与碰撞零改动。
            var prev = new int[n]; var next = new int[n];
            for (int k = 0; k < n; k++)
            {
                prev[k] = (k - 1 + n) % n;
                next[k] = (k + 1) % n;
            }
            var convex = new bool[n];
            for (int k = 0; k < n; k++)
            {
                int ia = prev[k], ic = next[k];
                var a = p[ord[ia]]; var b = p[ord[k]]; var c = p[ord[ic]];
                float cr = (b.x - a.x) * (c.y - a.y) - (b.y - a.y) * (c.x - a.x);
                convex[k] = cr > 0f;
            }

            int count = n;
            int head = 0;
            int guard = 0;
            while (count > 3 && guard++ < n * n)
            {
                int pick = -1;
                int k = head;
                for (int step = 0; step < count; step++)
                {
                    if (convex[k])
                    {
                        int ia = prev[k], ic = next[k];
                        var a = p[ord[ia]]; var b = p[ord[k]]; var c = p[ord[ic]];
                        bool occupied = false;
                        int t = head;
                        for (int ts = 0; ts < count; ts++)
                        {
                            int ijSlot = t;
                            if (ijSlot != ia && ijSlot != k && ijSlot != ic &&
                                PointInTriangle(p[ord[ijSlot]], a, b, c)) { occupied = true; break; }
                            t = next[t];
                        }
                        if (!occupied) { pick = k; break; }
                    }
                    k = next[k];
                }
                if (pick < 0) break;   // 自交/退化：放弃剩余耳朵，保住已生成的三角

                int pa = prev[pick], pn = next[pick];
                ct.Add(baseIndex + ord[pa]); ct.Add(baseIndex + ord[pick]); ct.Add(baseIndex + ord[pn]);
                next[pa] = pn; prev[pn] = pa;
                count--;
                if (pick == head) head = pn;
                // 只有被删点的两个邻居凸性可能变化
                {
                    var a = p[ord[prev[pa]]]; var b = p[ord[pa]]; var c = p[ord[next[pa]]];
                    float cr = (b.x - a.x) * (c.y - a.y) - (b.y - a.y) * (c.x - a.x);
                    convex[pa] = cr > 0f;
                }
                {
                    var a = p[ord[prev[pn]]]; var b = p[ord[pn]]; var c = p[ord[next[pn]]];
                    float cr = (b.x - a.x) * (c.y - a.y) - (b.y - a.y) * (c.x - a.x);
                    convex[pn] = cr > 0f;
                }
            }
            if (count == 3)
            {
                int a = head, b = next[a], c = next[b];
                ct.Add(baseIndex + ord[a]); ct.Add(baseIndex + ord[b]); ct.Add(baseIndex + ord[c]);
            }
        }

        static bool PointInTriangle(Vector2 p, Vector2 a, Vector2 b, Vector2 c)
        {
            float d1 = (b.x - a.x) * (p.y - a.y) - (b.y - a.y) * (p.x - a.x);
            float d2 = (c.x - b.x) * (p.y - b.y) - (c.y - b.y) * (p.x - b.x);
            float d3 = (a.x - c.x) * (p.y - c.y) - (a.y - c.y) * (p.x - c.x);
            bool neg = d1 < 0f || d2 < 0f || d3 < 0f;
            bool pos = d1 > 0f || d2 > 0f || d3 > 0f;
            return !(neg && pos);
        }

        static int NearestTheta(double[] theta, double th)
        {
            if (theta == null || theta.Length == 0) return 0;
            int lo = 0, hi = theta.Length - 1;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (theta[mid] < th) lo = mid + 1; else hi = mid;
            }
            int a = lo > 0 ? lo - 1 : 0;
            int b = lo < theta.Length - 1 ? lo : theta.Length - 1;
            return System.Math.Abs(theta[a] - th) <= System.Math.Abs(theta[b] - th) ? a : b;
        }

        static void EmitShadowQuad(List<Vector3> cv, List<int> ct,
            List<Vector2> cuv, List<Vector2> cuv2, List<Vector2> cuv3,
            List<Vector2> cuv4, List<Vector2> cuv5, CaveTerrainUV uvC,
            double th0, double th1, double inn0, double out0, double inn1, double out1,
            Vector3 offsetV, int k0, int k1)
        {
            int i0 = cv.Count; cv.Add(ToLocal(th0, inn0, offsetV));
            int i1 = cv.Count; cv.Add(ToLocal(th1, inn1, offsetV));
            int i2 = cv.Count; cv.Add(ToLocal(th1, out1, offsetV));
            int i3 = cv.Count; cv.Add(ToLocal(th0, out0, offsetV));

            ct.Add(i0); ct.Add(i1); ct.Add(i2);
            ct.Add(i0); ct.Add(i2); ct.Add(i3);
            ct.Add(i0); ct.Add(i2); ct.Add(i1);
            ct.Add(i0); ct.Add(i3); ct.Add(i2);

            var ua = uvC.Uv(th0); ua.y = uvC.V(inn0);
            var ub = uvC.Uv(th1); ub.y = uvC.V(inn1);
            var ubo = uvC.Uv(th1); ubo.y = uvC.V(out1);
            var uao = uvC.Uv(th0); uao.y = uvC.V(out0);
            cuv.Add(ua); cuv.Add(ub); cuv.Add(ubo); cuv.Add(uao);

            cuv2.Add(uvC.Uv2(th0, inn0));
            cuv2.Add(uvC.Uv2(th1, inn1));
            cuv2.Add(uvC.Uv2(th1, out1));
            cuv2.Add(uvC.Uv2(th0, out0));

            var u3a = uvC.Uv3(k0);
            var u3b = uvC.Uv3(k1);
            cuv3.Add(u3a); cuv3.Add(u3b); cuv3.Add(u3b); cuv3.Add(u3a);

            if (cuv4 != null)
            {
                var u4a = uvC.Uv4(k0);
                var u4b = uvC.Uv4(k1);
                cuv4.Add(u4a); cuv4.Add(u4b); cuv4.Add(u4b); cuv4.Add(u4a);
                var u5a = uvC.Uv5(th0, k0);
                var u5b = uvC.Uv5(th1, k1);
                cuv5.Add(u5a); cuv5.Add(u5b); cuv5.Add(u5b); cuv5.Add(u5a);
            }
        }

        // ---------- 空腔配对 / 层厚辅助 ----------------------------------------------------
        // 空腔 i 上方那层实体的外边界：更外面的空腔的内沿，或地表。
        public static double Above(List<Span> cav, int i, double rSurf)
        {
            return (i + 1 < cav.Count) ? cav[i + 1].a : rSurf;
        }

        // 空腔 i 上方那层实体的厚度（碰撞体/网格的最小厚度过滤用）
        public static double LayerThickness(List<Span> cav, int i, double rSurf)
        {
            return Above(cav, i, rSurf) - cav[i].b;
        }

        static int[] matchL = new int[8];
        static int[] matchR = new int[8];

        static void GetMatchBuf(int c)
        {
            if (matchL.Length < c)
            {
                matchL = new int[c];
                matchR = new int[c];
            }
        }

        // 相邻两角的空腔按径向重叠配对（双指针，两侧列表都按内到外有序且互不重叠）。
        // 与 BuildCavityFillMesh 的配对是同一套逻辑：合并/分裂时配对自然跟随径向位置，
        // 不会像下标配对那样跳到别的空腔上。
        static int MatchSpans(List<Span> ca, List<Span> cb, int[] left, int[] right)
        {
            int ia = 0, ib = 0, m = 0;
            while (ia < ca.Count && ib < cb.Count)
            {
                Span sa = ca[ia], sb = cb[ib];

                if (sa.a <= sb.b + 1e-6 && sb.a <= sa.b + 1e-6)
                {
                    left[m] = ia; right[m] = ib; m++;
                    ia++; ib++;
                }
                else if (sa.b < sb.a) ia++;
                else ib++;
            }
            return m;
        }

        // ---- 红区碰撞多边形：每条连通带 = 一个 path ---------------------------------------
        // offset：目标局部坐标系的原点（视觉 chunk 用 offsetV；碰撞体 chunk 用其 position）。
        // 返回的路径可直接喂给 PolygonCollider2D（多条 path 共一个碰撞体组件）。
        // ---- 上覆实体层的碰撞多边形（红区地壳 + 各层悬空岛） --------------------------------
        // 一条"带" = 一个空腔上方那层实体，跨若干连续角度，闭合成一个简单多边形 = 一个 path。
        // 相邻角的空腔按【径向重叠】配对（MatchSpans），空腔合并/分裂时带子平滑过渡，
        // 不再像旧版按 topIndex 下标配对那样跳腔 —— 那会产生跨洞的自交多边形，
        // Box2D 分解后就是横在洞里的细丝。
        public static List<Vector2[]> BuildUpperPaths(double[] theta, double[] rSurf, List<Span>[] cavities,
            Vector2 offset)
        {
            var paths = new List<Vector2[]>();
            int n = theta.Length;
            if (n == 0) return paths;
            double minT = CaveConfig.minRedThickness;

            // 活动带列表：runAngles[r] / runSpans[r] 平行记录
            // 第 r 条带经过的（角下标, 该角上的空腔下标）序列。
            var runAngles = new List<List<int>>();
            var runSpans = new List<List<int>>();

            // 角 0：把所有成层空腔各开一条带
            for (int i = 0; i < cavities[0].Count; i++)
            {
                if (LayerThickness(cavities[0], i, rSurf[0]) > minT)
                {
                    runAngles.Add(new List<int> { 0 });
                    runSpans.Add(new List<int> { i });
                }
            }

            for (int k = 1; k < n; k++)
            {
                var ca = cavities[k - 1];
                var cb = cavities[k];

                int pairs = 0;
                GetMatchBuf(Math.Max(1, Math.Max(ca.Count, cb.Count)));
                if (ca.Count > 0 && cb.Count > 0)
                    pairs = MatchSpans(ca, cb, matchL, matchR);

                // 1) 推进或关闭现有带。claimed 记录本条边上被推进的 k-1 侧空腔下标。
                if (ca.Count > 0)
                {
                    var claimed = new bool[ca.Count];

                    for (int r = runSpans.Count - 1; r >= 0; r--)
                    {
                        var sa = runSpans[r];
                        int s = sa[sa.Count - 1];       // 该带在角 k-1 上的空腔
                        int adv = -1;
                        for (int p = 0; p < pairs; p++)
                            if (matchL[p] == s) { adv = matchR[p]; break; }

                        if (adv >= 0 && LayerThickness(cb, adv, rSurf[k]) > minT)
                        {
                            runAngles[r].Add(k);
                            sa.Add(adv);
                            claimed[s] = true;
                        }
                        else
                        {
                            EmitUpperQuads(paths, runAngles, runSpans, r, theta, rSurf, cavities, offset);
                            runAngles.RemoveAt(r);
                            runSpans.RemoveAt(r);
                        }
                    }

                    // 2) 未被认领的配对 → 新开一条带（从 k-1 起步）。
                    //    典型来源：分裂出的新空腔、上一条边厚度不足被打断的带。
                    for (int p = 0; p < pairs; p++)
                    {
                        int li = matchL[p];
                        if (claimed[li]) continue;
                        if (LayerThickness(ca, li, rSurf[k - 1]) <= minT) continue;
                        if (LayerThickness(cb, matchR[p], rSurf[k]) <= minT) continue;

                        runAngles.Add(new List<int> { k - 1, k });
                        runSpans.Add(new List<int> { li, matchR[p] });
                    }
                }
            }

            // 收尾：还开着的带到最后一个角闭合
            for (int r = runSpans.Count - 1; r >= 0; r--)
                EmitUpperQuads(paths, runAngles, runSpans, r, theta, rSurf, cavities, offset);

            return paths;
        }

        // ===== v0.4.7 连通域模型：首墙阴影 + 2D flood fill + 边界追踪 =====
        // 灯泡语义：光从核心径向射，只第一堵墙挡光；阴影 = [c[0].b, rSurf] 扣掉
        // 所有后续笔画空腔 c[1..]。逐角扫描是 1D 的，会把 U 形拐角的岩芯切出伪细楔；
        // 这里在 (θ,r) 网格上做 4-邻接 flood fill，按真实 2D 连通性分块。
        // 碰撞与渲染共用本模块输出（一条连通域 = 一条 path = 一块自建碰撞体）。

        // 一条连通域：θ 角下标序列 + 每格所属连通域 id 网格由调用方持有。
        // 边界多边形在导出时算，避免在这层就绑定 offset（碰撞/渲染坐标系不同）。
        public struct ShadowComponent
        {
            public List<int> cells;   // k*rows + j 的格子下标
            public ShadowComponent(List<int> c) { cells = c; }
        }

        // grid[k,j] = 该格属于哪个连通域（-1=空）。返回所有连通域的格子集合。
        // 半径范围取 [minFirstB, maxR]：minFirstB 是所有角上第一堵墙外缘的最小值，
        // maxR 是最大地表。这样网格只覆盖可能成为阴影的径向区间，不浪费格子。
        // ===== v0.4.8：无格子连通域（精确实体段 + Union-Find）=====
        // 与 HTML bulb_scan_lab 的 unionFindComponents 一比一对应。
        // 每个采样角 k 的精确实体段 = [c[i].b, c[i+1].a]（最后一段到 rSurf），
        // 薄段(<=2m)过滤；相邻角段径向重叠即 Union-Find 合并；段数<3 的孤立域丢弃。
        // 边界是精确采样值而非格子角点 → 无方块化。碰撞与渲染共用同一份结果。
        sealed class UFSeg
        {
            public int k;
            public double lo, hi;
            public int root;
        }

        sealed class UFResult
        {
            // 每个连通域 = 一组按角度索引的"包络段"（同角多段取 [min lo, max hi] 合并，填实拐角伪细缝）
            public List<List<UFSeg>> groups = new List<List<UFSeg>>();
            public int Count => groups.Count;
        }

        // 【临时诊断 v0.4.22】BuildUF 全链路计数，供 ApplyCollider 打印，定位"横笔挖不出洞"。
        public static int diagCavAngles;   // 有洞的采样角数
        public static int diagSegsRaw;     // 薄段过滤前
        public static int diagSegsKept;    // 薄段过滤后
        public static int diagGroupsRaw;   // UF 连通域（过滤前）
        public static int diagGroupsKept;  // 段数>=3 后

        static UFResult BuildUF(double[] theta, double[] rSurf, List<Span>[] cavities)
        {
            int n = theta.Length;
            diagCavAngles = diagSegsRaw = diagSegsKept = diagGroupsRaw = diagGroupsKept = 0;
            // v0.4.22 修复：薄段阈值改相对值，粗笔（半厚>chunk宽）不再误杀薄岩层。
            double minSeg = CaveConfig.minRedThickness;
            if (CaveConfig.minSolidSegRatio > 0)
                minSeg = Math.Max(minSeg, CaveConfig.tubeHalfThickness * CaveConfig.minSolidSegRatio);
            var segs = new List<UFSeg>();
            for (int k = 0; k < n; k++)
            {
                var cav = cavities[k];
                if (cav.Count == 0) continue;
                diagCavAngles++;
                for (int i = 0; i < cav.Count; i++)
                {
                    diagSegsRaw++;
                    double lo = cav[i].b;
                    double hi = (i + 1 < cav.Count) ? cav[i + 1].a : rSurf[k];
                    if (hi - lo <= minSeg) continue;   // minT：过滤圆管边缘角的薄切片残片（相对阈值）
                    diagSegsKept++;
                    segs.Add(new UFSeg { k = k, lo = lo, hi = hi, root = segs.Count });
                }
            }
            var res = new UFResult();
            if (segs.Count == 0) return res;

            // Union-Find（路径压缩）
            int Find(int x)
            {
                while (segs[x].root != x) { segs[x].root = segs[segs[x].root].root; x = segs[x].root; }
                return x;
            }
            void Union(int a, int b)
            {
                a = Find(a); b = Find(b);
                if (a != b) segs[b].root = a;
            }

            // 按角度分桶，相邻角段两两判径向重叠
            var buckets = new List<int>[n];
            for (int i = 0; i < segs.Count; i++)
            {
                int k = segs[i].k;
                if (buckets[k] == null) buckets[k] = new List<int>();
                buckets[k].Add(i);
            }
            for (int k = 1; k < n; k++)
            {
                var A = buckets[k - 1]; var B = buckets[k];
                if (A == null || B == null) continue;
                for (int a = 0; a < A.Count; a++)
                for (int b = 0; b < B.Count; b++)
                {
                    var sa = segs[A[a]]; var sb = segs[B[b]];
                    if (sa.lo <= sb.hi + 1e-6 && sb.lo <= sa.hi + 1e-6)
                        Union(A[a], B[b]);
                }
            }

            // 按 root 分组，过滤段数<3 的孤立残片
            var byRoot = new Dictionary<int, List<UFSeg>>();
            for (int i = 0; i < segs.Count; i++)
            {
                int r = Find(i);
                if (!byRoot.TryGetValue(r, out var g)) { g = new List<UFSeg>(); byRoot[r] = g; }
                g.Add(segs[i]);
            }
            foreach (var kv in byRoot)
            {
                diagGroupsRaw++;
                if (kv.Value.Count < 3) continue;
                diagGroupsKept++;
                // v0.4.11：包络只在【窄缝】时合并。同角多段按 lo 排序，
                // 间隙 < 管半厚 = 圆管自交的伪细缝 → 合并填实；
                // 间隙 >= 管半厚 = 真笔画（如在悬空岛内部挖的洞）→ 保留分段，不许填实。
                var byAngle = new Dictionary<int, List<UFSeg>>();
                foreach (var s in kv.Value)
                {
                    if (!byAngle.TryGetValue(s.k, out var arr)) { arr = new List<UFSeg>(); byAngle[s.k] = arr; }
                    arr.Add(s);
                }
                var list = new List<UFSeg>();
                foreach (var kv2 in byAngle)
                {
                    var arr = kv2.Value;
                    arr.Sort((a, b) => a.lo.CompareTo(b.lo));
                    var cur = new UFSeg { k = kv2.Key, lo = arr[0].lo, hi = arr[0].hi };
                    for (int i = 1; i < arr.Count; i++)
                    {
                        var s = arr[i];
                        // v0.4.23：伪细缝是圆管自交产生的 1~3m 间隙，必须用独立小阈值。
                        // 原来用全局 tubeHalfThickness=25m，会把真洞收口处的薄截面
                        // （实测 6m）当成伪缝合并 → 洞被实体段吃掉。
                        if (s.lo - cur.hi < CaveConfig.pseudoGapMax)
                        {
                            if (s.hi > cur.hi) cur.hi = s.hi;   // 伪细缝：合并
                        }
                        else
                        {
                            list.Add(cur);                       // 真洞：断开保留
                            cur = new UFSeg { k = kv2.Key, lo = s.lo, hi = s.hi };
                        }
                    }
                    list.Add(cur);
                }
                list.Sort((a, b) => a.k.CompareTo(b.k) != 0 ? a.k.CompareTo(b.k) : a.lo.CompareTo(b.lo));
                res.groups.Add(list);
            }
            return res;
        }

        // 把一个连通域的段按【层】分成多条连续角链。
        // 同一角度可能有多段（悬空岛内部挖洞 → 被真洞隔开），第 j 段归第 j 层；
        // 每层内按角度连续串链，角度跳变处断开。一个连通域可出多条链（=多条 path，
        // 同一个 PolygonCollider2D 的多 path，物理上仍是一块）。
        static List<List<UFSeg>> SplitUFLayers(List<UFSeg> g)
        {
            var byAngle = new Dictionary<int, List<UFSeg>>();
            foreach (var s in g)
            {
                if (!byAngle.TryGetValue(s.k, out var arr)) { arr = new List<UFSeg>(); byAngle[s.k] = arr; }
                arr.Add(s);
            }
            foreach (var arr in byAngle.Values) arr.Sort((a, b) => a.lo.CompareTo(b.lo));
            var keys = new List<int>(byAngle.Keys); keys.Sort();
            int maxLayers = 0;
            foreach (var arr in byAngle.Values) if (arr.Count > maxLayers) maxLayers = arr.Count;
            var result = new List<List<UFSeg>>();
            for (int layer = 0; layer < maxLayers; layer++)
            {
                var chain = new List<UFSeg>();
                foreach (int k in keys)
                {
                    var arr = byAngle[k];
                    if (layer >= arr.Count)
                    {
                        if (chain.Count >= 3) result.Add(chain);
                        chain = new List<UFSeg>();
                        continue;
                    }
                    // 角度跳变 >1 且已有链 → 断开
                    if (chain.Count > 0 && k != chain[chain.Count - 1].k + 1)
                    {
                        if (chain.Count >= 3) result.Add(chain);
                        chain = new List<UFSeg>();
                    }
                    chain.Add(arr[layer]);
                }
                if (chain.Count >= 3) result.Add(chain);
            }
            return result;
        }

        // ===== v0.4.14：局部包络补段（修"拆3段就会裂"，不吃洞）=====
        // v0.4.11 分层导出在层 j>0 的链断开处留悬空弧 → 玩家从缝挤过去。
        // 断链端点相邻角 k±1 该层"不存在"，是因为小洞收口后该层与层0【合并成整段】——
        // 那个整段本身是真实实体。补段取 [整段 ∩ 本层段 lo/hi]，hi 被整段外缘截住，
        // 正好停在真洞之前 → 既补上无缝衔接，又不越过整段边界吃洞。
        // ⚠️ 绝不用整段包络 [min lo,max hi]（跨真洞）、也别只复制本层段（压到相邻角空腔），
        //    两种都在 v0.4.12/13 踩过。输出全是简单多边形，无内孔 path。
        static List<List<UFSeg>> SplitUFLayersLocalEnvelope(List<UFSeg> g, int n)
        {
            var raw = SplitUFLayers(g);
            if (raw.Count == 0) return raw;

            var byAngle = new Dictionary<int, List<UFSeg>>();
            foreach (var s in g)
            {
                if (!byAngle.TryGetValue(s.k, out var arr)) { arr = new List<UFSeg>(); byAngle[s.k] = arr; }
                arr.Add(s);
            }
            foreach (var arr in byAngle.Values) arr.Sort((a, b) => a.lo.CompareTo(b.lo));

            var result = new List<List<UFSeg>>(raw.Count);
            foreach (var chain in raw)
            {
                var c = new List<UFSeg>(chain);
                if (c.Count >= 3)
                {
                    int k0 = c[0].k, km = c[c.Count - 1].k;
                    int layer = byAngle[k0].IndexOf(c[0]);   // 链首段就是 byAngle[k0][layer] 那个对象
                    if (layer > 0)
                    {
                        System.Action<int, UFSeg, bool> cap = (kk, src, atLeft) =>
                        {
                            if (!byAngle.TryGetValue(kk, out var arr) || arr.Count == 0 || arr.Count > layer) return;
                            // 收口角的整段包络（该角所有段合并后的真实实体）
                            double envLo = double.MaxValue, envHi = double.MinValue;
                            foreach (var s in arr) { if (s.lo < envLo) envLo = s.lo; if (s.hi > envHi) envHi = s.hi; }
                            // 局部包络 = 整段 ∩ 本层段
                            double lo = System.Math.Max(envLo, src.lo), hi = System.Math.Min(envHi, src.hi);
                            if (hi - lo <= 1e-6) return;
                            var seg = new UFSeg { k = kk, lo = lo, hi = hi, root = src.root };
                            if (atLeft) c.Insert(0, seg); else c.Add(seg);
                        };
                        if (k0 > 0) cap(k0 - 1, c[0], true);
                        if (km + 1 < n) cap(km + 1, c[c.Count - 1], false);
                    }
                }
                result.Add(c);
            }
            return result;
        }

        // 链导出统一入口：碰撞/视觉/调试三处共用。
        static List<List<UFSeg>> ChainsForEmit(List<UFSeg> g, int n)
        {
            return CaveConfig.ufLocalEnvelope ? SplitUFLayersLocalEnvelope(g, n) : SplitUFLayers(g);
        }

        // 闭合多边形沿外法线整体外扩 amount 米（v0.4.22 堵 Box2D 剖分细丝）。
        // 绕序无关：先用有符号面积判 CCW/CW，再对每个顶点取相邻两边外法线的
        // 角平分线方向外移；凹角/尖角限幅，避免自交。amount<=0 时原样返回。
        static Vector2[] ExpandPolygon(Vector2[] poly, double amount)
        {
            int n = poly.Length;
            if (n < 3 || amount <= 0) return poly;
            double area2 = 0;
            for (int i = 0; i < n; i++)
            {
                var a = poly[i]; var b = poly[(i + 1) % n];
                area2 += a.x * b.y - b.x * a.y;
            }
            // 有符号面积 >0 = CCW（y 向上）。CCW 时外法线在行进方向右侧 (dy,-dx)；
            // CW 时反向。sign=+1 CCW / -1 CW。
            float sign = area2 >= 0 ? 1f : -1f;
            var res = new Vector2[n];
            for (int i = 0; i < n; i++)
            {
                var prev = poly[(i - 1 + n) % n];
                var cur = poly[i];
                var next = poly[(i + 1) % n];
                Vector2 e1 = cur - prev;
                Vector2 e2 = next - cur;
                if (e1.sqrMagnitude < 1e-9f) e1 = e2;
                if (e2.sqrMagnitude < 1e-9f) e2 = e1;
                e1.Normalize(); e2.Normalize();
                // 行进方向右侧法线
                Vector2 n1 = new Vector2(e1.y, -e1.x) * sign;
                Vector2 n2 = new Vector2(e2.y, -e2.x) * sign;
                Vector2 bis = n1 + n2;
                if (bis.sqrMagnitude < 1e-9f) { res[i] = cur; continue; }
                bis.Normalize();
                // 沿角平分线外移 amount / cos(半角)，使到两条边的外扩距离都=amount；
                // cos 过小（尖角）时限幅避免步长爆炸。
                float cosHalf = Vector2.Dot(bis, n1);
                if (cosHalf < 0.25f) cosHalf = 0.25f;
                res[i] = cur + bis * ((float)amount / cosHalf);
            }
            return res;
        }

        // 只沿切向 x（横向）外移：堵竖直分界缝，不动径向 y，洞的上下边界不被吃掉。
        // 位移量 = amount / cosHalf * bis.x；法线竖直时 bis.x≈0，自然不动。
        // v0.4.44：amountAt(i) 可给每个顶点不同外扩量（端部渐变用）；null=统一 amount。
        static Vector2[] ExpandPolygonHorizontal(Vector2[] poly, double amount,
            System.Func<int, double> amountAt = null)
        {
            int n = poly.Length;
            if (n < 3 || amount <= 0) return poly;
            double area2 = 0;
            for (int i = 0; i < n; i++)
            {
                var a = poly[i]; var b = poly[(i + 1) % n];
                area2 += a.x * b.y - b.x * a.y;
            }
            float sign = area2 >= 0 ? 1f : -1f;
            var res = new Vector2[n];
            for (int i = 0; i < n; i++)
            {
                double amt = amountAt != null ? amountAt(i) : amount;
                var prev = poly[(i - 1 + n) % n];
                var cur = poly[i];
                var next = poly[(i + 1) % n];
                Vector2 e1 = cur - prev, e2 = next - cur;
                if (e1.sqrMagnitude < 1e-9f) e1 = e2;
                if (e2.sqrMagnitude < 1e-9f) e2 = e1;
                e1.Normalize(); e2.Normalize();
                Vector2 n1 = new Vector2(e1.y, -e1.x) * sign;
                Vector2 n2 = new Vector2(e2.y, -e2.x) * sign;
                Vector2 bis = n1 + n2;
                if (bis.sqrMagnitude < 1e-9f) { res[i] = cur; continue; }
                bis.Normalize();
                float cosHalf = Vector2.Dot(bis, n1);
                if (cosHalf < 0.25f) cosHalf = 0.25f;
                res[i] = cur + new Vector2((float)(amt / cosHalf * bis.x), 0f);
            }
            return res;
        }

        // v0.4.44：横向跨度两端的渐变外扩权重。path 顶点按局部 x（横向）分布，
        // 最左/最右端顶点权重=1（用 endcapExpand），中间=0（用 colliderExpand），线性渐变。
        // 只在“端部窗口”内渐变，窗口宽度 = endcapWindow（米），避免整条隧道被压窄。
        static System.Func<int, double> EndcapAmountAt(Vector2[] poly, double amountMid,
            double amountEnd, double window)
        {
            int n = poly.Length;
            double xmin = double.MaxValue, xmax = double.MinValue;
            for (int i = 0; i < n; i++)
            {
                if (poly[i].x < xmin) xmin = poly[i].x;
                if (poly[i].x > xmax) xmax = poly[i].x;
            }
            double span = xmax - xmin;
            if (span <= 1e-6 || window <= 0)
                return (i) => amountMid;
            // 端部窗口不超过全宽的一半，避免两端渐变区重叠把中段也撑大
            double w = System.Math.Min(window, span * 0.5);
            return (i) =>
            {
                double dLeft = poly[i].x - xmin;     // 到最左端的横向距离
                double dRight = xmax - poly[i].x;    // 到最右端
                double d = System.Math.Min(dLeft, dRight);
                double t = 1.0 - System.Math.Min(1.0, d / w);  // 端点=1，窗口外=0
                return amountMid + (amountEnd - amountMid) * t;
            };
        }

        // 一条连续角度链 → 闭合多边形 path（内边界正走，外边界倒走）。
        // v0.4.9 洞口适配：若链端点相邻角【完全无洞】，核心层顶面在那里=rSurf，
        // 红区端帽就斜向延拓到该地表点，与核心层 CoreTop 斜线汇合 → 洞口尖灭无缝。
        // 若相邻角有洞（闭合圈内外层断开），不延拓，保持径向端帽。
        static void EmitUFPath(List<Vector2[]> paths, List<UFSeg> chain,
            double[] theta, double[] rSurf, List<Span>[] cavities, Vector2 offset)
        {
            int m = chain.Count;
            // 链长<3（<3 个采样角）是圆管边缘角的薄切片残片，不是真实碰撞体。
            if (m < 3) return;
            var pe = ufPathPerfDiag ? System.Diagnostics.Stopwatch.StartNew() : null;
            int k0 = chain[0].k, km = chain[m - 1].k;
            int span = CaveConfig.ufCapSpan < 1 ? 1 : CaveConfig.ufCapSpan;
            // 端帽终点：从洞口往外数 span 个角，要求中间全无洞（否则被别的笔画挡住）
            int eL = -1;
            for (int d = 1; d <= span; d++)
            {
                int kk = k0 - d;
                if (kk < 0 || cavities[kk].Count > 0) break;
                eL = kk;
            }
            int eR = -1;
            for (int d = 1; d <= span; d++)
            {
                int kk = km + d;
                if (kk >= theta.Length || cavities[kk].Count > 0) break;
                eR = kk;
            }
            var loop = new List<Vector2>(m * 2 + 2);
            // 内边界正走
            for (int i = 0; i < m; i++) loop.Add(ToLocalD(theta[chain[i].k], chain[i].lo, offset));
            // 右端帽：从内边界末端斜到地表端点
            if (eR >= 0) loop.Add(ToLocalD(theta[eR], rSurf[eR], offset));
            // 外边界倒走
            for (int i = m - 1; i >= 0; i--) loop.Add(ToLocalD(theta[chain[i].k], chain[i].hi, offset));
            // 左端帽：从外边界末端斜到地表端点（闭合回内边界起点）
            if (eL >= 0) loop.Add(ToLocalD(theta[eL], rSurf[eL], offset));
            if (pe != null)
            {
                perfEmitCalls++;
                perfEmitVerts += loop.Count;
                perfEmitLoopMs += pe.Elapsed.TotalMilliseconds; pe.Restart();
            }
            var path = SimplifyLoop(loop.ToArray());
            if (pe != null) { perfEmitSimplifyMs += pe.Elapsed.TotalMilliseconds; pe.Restart(); }
            // 顶点数保护：PolygonCollider2D 上限余量
            if (path.Length > 128) path = DecimateLoop(path, 128);
            if (pe != null) { perfEmitDecimateMs += pe.Elapsed.TotalMilliseconds; pe.Restart(); }
            // v0.4.22：整体外扩堵细丝。外扩沿角平分线外移会产生新的近共线顶点，
            // Box2D 剖分这些点又会吐出细丝 —— 所以【外扩之后必须再 SimplifyLoop 一次】。
            // （早期版本细丝就是靠 SimplifyLoop 去近共线治好的，顺序错了会复发。）
            if (CaveConfig.colliderExpand > 0)
            {
                if (CaveConfig.expandHorizontalOnly && CaveConfig.endcapExpand > CaveConfig.colliderExpand)
                {
                    // v0.4.44：横向跨度最左/最右端扩到 endcapExpand(1.5m)，中段保持 colliderExpand(0.5m)
                    var ends = EndcapAmountAt(path, CaveConfig.colliderExpand,
                        CaveConfig.endcapExpand, CaveConfig.endcapWindow);
                    path = ExpandPolygonHorizontal(path, CaveConfig.colliderExpand, ends);
                }
                else
                    path = CaveConfig.expandHorizontalOnly
                        ? ExpandPolygonHorizontal(path, CaveConfig.colliderExpand)
                        : ExpandPolygon(path, CaveConfig.colliderExpand);
                if (pe != null) { perfEmitEndcapMs += pe.Elapsed.TotalMilliseconds; pe.Restart(); }
                path = SimplifyLoop(path);
            }
            if (pe != null) { perfEmitExpandMs += pe.Elapsed.TotalMilliseconds; pe.Restart(); }
            if (path.Length >= 3)
            {
                // v0.4.25：细条 path 过滤。放在 Simplify/Decimate/Expand 全部之后，
                // 保证碰撞与渲染拿到的都是同一份、且没有细丝的轮廓。
                double area2 = 0;
                for (int i = 0; i < path.Length; i++)
                {
                    var a = path[i]; var b = path[(i + 1) % path.Length];
                    area2 += a.x * b.y - b.x * a.y;
                }
                if (System.Math.Abs(area2) * 0.5 >= CaveConfig.minPathArea)
                    paths.Add(path);
            }
            if (pe != null) perfEmitAreaMs += pe.Elapsed.TotalMilliseconds;
        }

        static double DistPointToSegment(Vector2 p, Vector2 a, Vector2 b)
        {
            double vx = b.x - a.x, vy = b.y - a.y;
            double wx = p.x - a.x, wy = p.y - a.y;
            double len2 = vx * vx + vy * vy;
            double t = len2 <= 1e-12 ? 0.0 : System.Math.Max(0.0, System.Math.Min(1.0, (wx * vx + wy * vy) / len2));
            double dx = p.x - (a.x + t * vx), dy = p.y - (a.y + t * vy);
            return System.Math.Sqrt(dx * dx + dy * dy);
        }

        static double DistPointToPath(Vector2 p, Vector2[] path)
        {
            if (path == null || path.Length == 0) return double.MaxValue;
            double best = double.MaxValue;
            for (int t = 0; t < path.Length; t++)
            {
                double d = DistPointToSegment(p, path[t], path[(t + 1) % path.Length]);
                if (d < best) best = d;
            }
            return best;
        }

        // v0.4.50：debug 可疑段收集（形态像细丝但宽度超标未切的段）。
        // 每项 = 细刺段多边形（chunk 局部坐标，已加 offset）+ 判据值，供黄色标记绘制。
        public sealed class SuspectSpur
        {
            public Vector2[] poly;
            public double width, neck, area, arc;
            public int pathVerts;
        }
        public static readonly List<SuspectSpur> SuspectSpurs = new List<SuspectSpur>();

        // ===== v0.4.37：内部细刺切除 =====
        // 细丝是正常 path 内部的细长凸起（不是独立 path），不能整条删。
        // 做法：找“细颈”——边界上两个顶点空间很近、但沿边界绕了很远的一对。
        // 细颈把一个闭合 path 分成两段弧：一段面积很小(细刺)，一段是主体。
        // 丢掉细刺段，用短弦连回主体。判据来自 v0.4.36 实测，宁可漏切不误切。
        static void CutInternalSpurs(List<Vector2[]> paths, Vector2 offset)
        {
            if (!CaveConfig.spurCutEnabled || paths == null || paths.Count == 0) return;
            double widthThr = CaveConfig.spurNeckWidth;
            double widthMin = CaveConfig.spurNeckMin;   // v0.4.38：排除距离≈0 的重合退化边
            double ratioThr = CaveConfig.spurAreaRatio;
            int minVerts = CaveConfig.spurMinVerts;
            int minBody = CaveConfig.spurMinBodyVerts;
            int totalCut = 0;

            for (int idx = 0; idx < paths.Count; idx++)
            {
                var p = paths[idx];
                if (p == null || p.Length < minVerts + minBody) continue;
                int n = p.Length;

                // v0.4.46：用户纠正——判据是【面积 ÷ 长度 = 宽度】，不是面积÷周长、也不是弧长/颈宽。
                // 矩形细丝：面积≈长×宽，细段弧长≈2×长(去+回两条长边)，故 2×面积/弧长 = 宽度。
                // 这是量纲正确的绝对宽度，与主体大小无关。宽度<=阈值即细丝。
                double bestWidth = double.MaxValue;   // 越小越像细丝
                int bi = -1, bj = -1;
                double bestSmall = 0, bestLarge = 0, bestD = 0, bestArc = 0;
                bool bestFwdSpur = false;
                double minArea = CaveConfig.spurMinArea;
                double widthThrSpur = CaveConfig.spurWidthFromArea;
                int candShown = 0;
                // v0.4.50：追踪本 path 里"形态合格但宽度超标（未切）"的最小宽度候选，标黄用
                double suspectW = double.MaxValue;
                int si = -1, sj = -1; bool sFwd = false;
                double sArea = 0, sNeck = 0, sArc = 0;
                for (int i = 0; i < n; i++)
                {
                    for (int j = i + minVerts - 1; j < n; j++)
                    {
                        int sep = j - i;
                        if (sep < minVerts - 1 || n - sep < minBody - 1) continue;
                        double dx = p[i].x - p[j].x, dy = p[i].y - p[j].y;
                        double d = System.Math.Sqrt(dx * dx + dy * dy);
                        if (d < widthMin || d > widthThr) continue;  // 颈宽必须在 [下限,上限]

                        double areaFwd = ChainAreaWithChord(p, i, j);
                        double areaBack = ChainAreaWithChord(p, j, i);
                        double small = System.Math.Min(areaFwd, areaBack);
                        double large = System.Math.Max(areaFwd, areaBack);
                        bool fwdSpur = areaFwd < areaBack;
                        double spurArc = fwdSpur ? ChainArcLength(p, i, j) : ChainArcLength(p, j, i);
                        // 面积÷长度×2 = 细丝宽度（量纲正确）
                        double widthFromArea = spurArc > 1e-6 ? (2.0 * small / spurArc) : double.MaxValue;

                        if (CaveConfig.spurCandidateLog && candShown++ < 12)
                            CaveLog.Info($"[SFSCave][细刺候选] path#{idx} ({i},{j}) n={n} 颈宽={d:F2}m " +
                                $"面积={small:F0}㎡ 弧长={spurArc:F0}m 宽(2A/L)={widthFromArea:F2}m fwdSpur={fwdSpur}");

                        if (small < minArea) continue;
                        // v0.4.50：宽度超标但形态合格、且未超可疑上限 → 记为待标黄的可疑段
                        if (CaveConfig.markSuspectSpurs && widthFromArea > widthThrSpur &&
                            widthFromArea <= CaveConfig.suspectSpurMaxWidth && widthFromArea < suspectW)
                        {
                            int sv = fwdSpur ? (j - i + 1) : (n - (j - i) + 1);
                            int bv = fwdSpur ? (n - (j - i) + 1) : (j - i + 1);
                            if (sv >= minVerts && bv >= minBody)
                            {
                                suspectW = widthFromArea; si = i; sj = j; sFwd = fwdSpur;
                                sArea = small; sNeck = d; sArc = spurArc;
                            }
                        }
                        if (widthFromArea > widthThrSpur) continue;  // 宽度超标=不是细丝
                        if (widthFromArea < bestWidth)
                        {
                            bestWidth = widthFromArea; bi = i; bj = j;
                            bestSmall = small; bestLarge = large; bestD = d; bestArc = spurArc;
                            bestFwdSpur = fwdSpur;
                        }
                    }
                }
                // v0.4.50：本 path 没切（bi<0）但有可疑段 → 收集它那段细刺多边形标黄
                // 坐标保持 path 的局部坐标（mesh 挂在碰撞块 GameObject 下，不能加 world offset）
                if (CaveConfig.markSuspectSpurs && si >= 0)
                {
                    var sp = new List<Vector2>();
                    if (sFwd) { for (int k = si; k <= sj; k++) sp.Add(p[k]); }
                    else { for (int k = sj; ; k = (k + 1) % n) { sp.Add(p[k]); if (k == si) break; } }
                    if (sp.Count >= 3)
                    {
                        SuspectSpurs.Add(new SuspectSpur {
                            poly = sp.ToArray(), width = suspectW, neck = sNeck,
                            area = sArea, arc = sArc, pathVerts = n });
                        if (CaveConfig.spurCutLog)
                            CaveLog.Info($"[可疑丝标黄] path#{idx} ({si},{sj}) n={n} " +
                                $"宽(2A/L)={suspectW:F2}m 颈宽={sNeck:F2}m 面积={sArea:F0}㎡ 弧长={sArc:F0}m " +
                                $"段顶点={sp.Count}");
                    }
                }
                if (bi < 0) continue;
                bool fwdIsSpur = bestFwdSpur;
                int spurVerts = fwdIsSpur ? (bj - bi + 1) : (n - (bj - bi) + 1);
                int bodyVerts = fwdIsSpur ? (n - (bj - bi) + 1) : (bj - bi + 1);
                if (spurVerts < minVerts || bodyVerts < minBody) continue;

                var kept = new List<Vector2>(bodyVerts);
                if (fwdIsSpur)
                {
                    // 细段是 bi→bj（顺向），主体是 bj→bi（绕回）
                    for (int k = bj; ; k = (k + 1) % n) { kept.Add(p[k]); if (k == bi) break; }
                }
                else
                {
                    // 细段是绕回，主体是 bi→bj（顺向）
                    for (int k = bi; k <= bj; k++) kept.Add(p[k]);
                }
                if (kept.Count < 3) continue;
                var np = kept.ToArray();
                // 切完面积必须仍达最小 path 面积，否则不切（保护小结构）
                double area2 = 0;
                for (int t = 0; t < np.Length; t++)
                {
                    var a = np[t]; var b = np[(t + 1) % np.Length];
                    area2 += a.x * b.y - b.x * a.y;
                }
                if (System.Math.Abs(area2) * 0.5 < CaveConfig.minPathArea) continue;

                paths[idx] = np;
                totalCut++;
                if (CaveConfig.spurCutLog)
                    CaveLog.Info($"[SFSCave][细刺切除] path#{idx}: 颈宽={bestD:F2}m 推算宽(2A/L)={bestWidth:F2}m " +
                        $"面积={bestSmall:F0}㎡ 弧长={bestArc:F0}m 顶点 {n}→{np.Length}");
            }
            if (totalCut > 0 && CaveConfig.spurCutLog)
                CaveLog.Info($"[SFSCave][细刺切除] 本次共切 {totalCut} 条内部细刺");
        }

        // ===== v0.4.36：细颈诊断（只报不切）=====
        // 细丝现在是正常 path 内部的“细长凸起”——多边形边界的一段对折。
        // 细颈 = 边界上两个顶点空间很近、但沿边界绕了很远的一对点。
        // 找到它才能设计“内部切除”：把绕远的那段细长凸起切掉，用短弦连回。
        static void DiagnoseNecks(List<Vector2[]> paths)
        {
            if (!CaveConfig.neckDiag || paths == null || paths.Count == 0) return;
            double dThr = CaveConfig.neckDistThr;
            int minSep = CaveConfig.neckMinSep;
            if (minSep < 3) minSep = 3;

            for (int idx = 0; idx < paths.Count; idx++)
            {
                var p = paths[idx];
                if (p == null || p.Length < minSep * 2 + 2) continue;
                int n = p.Length;
                // 找空间最近的一对顶点（沿边界间隔 >= minSep，且两侧都留够主体）
                double bestD = double.MaxValue; int bi = -1, bj = -1;
                for (int i = 0; i < n; i++)
                {
                    for (int j = i + minSep; j < n; j++)
                    {
                        if (n - (j - i) < minSep) continue;   // 另一侧也要留够，避免绕回相邻
                        double dx = p[i].x - p[j].x, dy = p[i].y - p[j].y;
                        double d = System.Math.Sqrt(dx * dx + dy * dy);
                        if (d < bestD) { bestD = d; bi = i; bj = j; }
                    }
                }
                if (bi < 0 || bestD > dThr) continue;

                // 两条边界弧：i→j（长度 sep）与 j→i（绕回，长度 n-sep）
                // 分别把每条弧与弦(i,j)闭合成多边形，算面积：细长凸起 = 面积小但弧长长的那条。
                int sep = bj - bi;
                double areaFwd = ChainAreaWithChord(p, bi, bj);   // 短弧（顺向）
                double areaBack = ChainAreaWithChord(p, bj, bi);   // 长弧（绕回）
                CaveLog.Info($"[SFSCave][细颈] path#{idx} verts={n} 颈对=({bi},{bj}) 间距={sep}/{n - sep} " +
                    $"颈宽={bestD:F2}m 短弧面积={areaFwd:F0} 长弧面积={areaBack:F0}");
            }
        }

        // 沿边界从 from 顺向走到 to（含绕回），再把 to→from 用直线闭合，返回有向面积绝对值。
        static double ChainAreaWithChord(Vector2[] p, int from, int to)
        {
            int n = p.Length;
            double a2 = 0;
            int cur = from;
            int guard = 0;
            while (guard++ <= n)
            {
                int next = (cur + 1) % n;
                var q = p[cur]; var r = p[next];
                a2 += q.x * r.y - r.x * q.y;
                if (next == to) break;
                cur = next;
            }
            // 闭合弦 to → from
            var a = p[to]; var b = p[from];
            a2 += a.x * b.y - b.x * a.y;
            return System.Math.Abs(a2) * 0.5;
        }

        // v0.4.45：沿边界从 from 顺向走到 to 的弧长（不含闭合弦）。
        static double ChainArcLength(Vector2[] p, int from, int to)
        {
            int n = p.Length;
            double len = 0;
            int cur = from;
            int guard = 0;
            while (guard++ <= n)
            {
                int next = (cur + 1) % n;
                var q = p[cur]; var r = p[next];
                double dx = q.x - r.x, dy = q.y - r.y;
                len += System.Math.Sqrt(dx * dx + dy * dy);
                if (next == to) break;
                cur = next;
            }
            return len;
        }

        // ===== v0.4.34：细丝过滤（判据由 v0.4.33 端点诊断实测验证）=====
        // 细丝 = 长宽比极高 + 短边很细 + 上下端点都贴着别的 path。
        // 这类 path 就是"4m 宽挡路大粗条 / 渲染细丝"的来源：它是两条独立顶板之间
        // 被 UF 误连出来的一条窄带，物理上不存在。过滤放在 BuildUFPaths 出口，
        // 碰撞与渲染共用同一份结果，保证严格同源（v0.4.24 教训）。
        //
        // 为了省开销：只对"高长宽比"的少数候选算端点距离（O(候选 × path × 边)）。
        // 诊断日志默认关，只有 thinPathDiag=true 才打印。
        static void FilterThinPaths(List<Vector2[]> paths, Vector2 offset)
        {
            if (paths == null || paths.Count == 0) return;
            DiagnoseNecks(paths);   // v0.4.36：对原始 path 查内部细颈（只报不切）
            bool doFilter = CaveConfig.thinPathFilter;
            bool doDiag = CaveConfig.thinPathDiag;
            if (!doFilter && !doDiag) return;

            int n = paths.Count;
            var minX = new double[n]; var maxX = new double[n];
            var minY = new double[n]; var maxY = new double[n];
            var aspect = new double[n];
            var topI = new int[n]; var botI = new int[n];
            var order = new List<int>(n);

            for (int i = 0; i < n; i++)
            {
                var p = paths[i];
                topI[i] = -1; botI[i] = -1;
                if (p == null || p.Length < 3) { order.Add(i); continue; }
                double a = p[0].x, b = p[0].x, c = p[0].y, d = p[0].y;
                topI[i] = 0; botI[i] = 0;
                for (int t = 0; t < p.Length; t++)
                {
                    var q = p[t];
                    if (q.x < a) a = q.x; if (q.x > b) b = q.x;
                    if (q.y < c) c = q.y; if (q.y > d) d = q.y;
                    if (q.y > p[topI[i]].y) topI[i] = t;
                    if (q.y < p[botI[i]].y) botI[i] = t;
                }
                minX[i] = a; maxX[i] = b; minY[i] = c; maxY[i] = d;
                double w = b - a, h = d - c;
                aspect[i] = System.Math.Max(w, h) / System.Math.Max(System.Math.Min(w, h), 1e-6);
                order.Add(i);
            }

            double thr = CaveConfig.thinPathAspect;
            double widthThr = CaveConfig.thinFilterWidth;
            double eps = CaveConfig.thinDiagContactEps;

            // 要删的候选：高长宽比 + 短边细。先筛一遍，只对它们算端点距离。
            var remove = new bool[n];
            int removedCount = 0;
            int candidates = 0;
            for (int i = 0; i < n; i++)
            {
                var p = paths[i];
                if (p == null || p.Length < 3) continue;
                if (aspect[i] < thr) continue;
                double w = maxX[i] - minX[i], h = maxY[i] - minY[i];
                if (System.Math.Min(w, h) > widthThr) continue;
                candidates++;
                if (!doFilter) continue;

                // 候选：算上端点/下端点分别到其他 path 的最近距离。
                // 必须【上、下端点都贴着别的 path】才删 —— 单一端贴着的是正常端帽邻接，
                // 不能误删。实测细丝两端距离都在 0.01~0.51m。
                double topD = double.MaxValue, botD = double.MaxValue;
                for (int j = 0; j < n; j++)
                {
                    if (i == j || paths[j] == null || paths[j].Length < 3) continue;
                    double dt = DistPointToPath(p[topI[i]], paths[j]);
                    double db = DistPointToPath(p[botI[i]], paths[j]);
                    if (dt < topD) topD = dt;
                    if (db < botD) botD = db;
                }
                // v0.4.52：两判据 OR —— 原"两端贴邻居" 或 新"极窄+极少顶点"形态判据。
                // 后者补上端点距 0.5~1.45m 漏网的细丝（实测 aspect22~27/verts7~8，正常path verts18+）。
                bool byContact = topD <= eps && botD <= eps;
                bool byShape = CaveConfig.thinFilterByShape &&
                               aspect[i] >= CaveConfig.thinFilterShapeAspect &&
                               p.Length <= CaveConfig.thinFilterShapeMaxVerts;
                if (byContact || byShape)
                {
                    remove[i] = true;
                    removedCount++;
                    if (CaveConfig.thinFilterLog)
                        CaveLog.Info($"[SFSCave][细丝过滤] 删除 #{i}: box={w:F1}x{h:F1} " +
                            $"aspect={aspect[i]:F1} verts={p.Length} 上端距={topD:F2}m 下端距={botD:F2}m" +
                            (byShape && !byContact ? " ←形态判据" : ""));
                }
            }

            if (doDiag)
            {
                CaveLog.Info($"[SFSCave][细丝诊断] path={n} 高长宽比(>={thr:F1})={candidates} 已删={removedCount}");
                order.Sort((x, y) => aspect[y].CompareTo(aspect[x]));
                double looseAsp = CaveConfig.thinDiagLooseAspect;
                double looseW = CaveConfig.thinDiagLooseWidth;
                int shown = 0;
                foreach (int i in order)
                {
                    if (shown++ >= CaveConfig.thinPathDiagTop) break;
                    var p = paths[i];
                    if (p == null || p.Length < 3) continue;
                    double w = maxX[i] - minX[i], h = maxY[i] - minY[i];
                    // 宽口径：比过滤判据更松的 path 也算端点距离，看漏网那条差在哪一项
                    string tag = remove[i] ? "删" : "留";
                    string dist = "";
                    if (aspect[i] >= looseAsp && System.Math.Min(w, h) <= looseW)
                    {
                        double topD = double.MaxValue, botD = double.MaxValue;
                        for (int j = 0; j < n; j++)
                        {
                            if (i == j || paths[j] == null || paths[j].Length < 3) continue;
                            double dt = DistPointToPath(p[topI[i]], paths[j]);
                            double db = DistPointToPath(p[botI[i]], paths[j]);
                            if (dt < topD) topD = dt;
                            if (db < botD) botD = db;
                        }
                        dist = $" 上端距={(topD == double.MaxValue ? "-" : topD.ToString("F2"))}m " +
                               $"下端距={(botD == double.MaxValue ? "-" : botD.ToString("F2"))}m";
                    }
                    CaveLog.Info($"[SFSCave][细丝诊断] #{i} {tag} box={w:F1}x{h:F1} aspect={aspect[i]:F1} " +
                        $"verts={p.Length}{dist}");
                }
            }

            if (removedCount > 0)
            {
                var kept = new List<Vector2[]>(n - removedCount);
                for (int i = 0; i < n; i++) if (!remove[i]) kept.Add(paths[i]);
                paths.Clear();
                paths.AddRange(kept);
            }

            // v0.4.37：内部细刺切除。整条细丝删完后，再处理“正常 path 内部的细长凸起”。
            // 只改顶点序列、不删 path，碰撞与渲染共用本函数的同一份结果，仍严格同源。
            var swSpur = ufPathPerfDiag ? System.Diagnostics.Stopwatch.StartNew() : null;
            CutInternalSpurs(paths, offset);
            if (swSpur != null) perfSpurMs += swSpur.Elapsed.TotalMilliseconds;
        }

        // v0.4.48：BuildUFPaths 内部细分计时（诊断 1.7s 花在哪）。抓完数据后改回 false。
        public static bool ufPathPerfDiag = true;
        public static double perfBuildUfMs, perfEmitMs, perfFilterMs, perfSpurMs;
        // v0.4.49：EmitUFPath 单步细分 + 调用量（诊断 646ms 是"量多"还是"单步慢"）
        public static int perfEmitCalls, perfEmitVerts;
        public static double perfEmitLoopMs, perfEmitSimplifyMs, perfEmitDecimateMs,
                             perfEmitEndcapMs, perfEmitExpandMs, perfEmitAreaMs;

        public static List<Vector2[]> BuildUFPaths(double[] theta, double[] rSurf,
            List<Span>[] cavities, Vector2 offset)
        {
            if (CaveConfig.markSuspectSpurs) SuspectSpurs.Clear();
            var sw0 = ufPathPerfDiag ? System.Diagnostics.Stopwatch.StartNew() : null;
            var res = BuildUF(theta, rSurf, cavities);
            if (sw0 != null) { perfBuildUfMs += sw0.Elapsed.TotalMilliseconds; sw0.Restart(); }
            var paths = new List<Vector2[]>();
            foreach (var g in res.groups)
            foreach (var chain in ChainsForEmit(g, theta.Length))
                EmitUFPath(paths, chain, theta, rSurf, cavities, offset);
            if (sw0 != null) { perfEmitMs += sw0.Elapsed.TotalMilliseconds; sw0.Restart(); }
            FilterThinPaths(paths, offset);
            if (sw0 != null) { perfFilterMs += sw0.Elapsed.TotalMilliseconds; sw0.Restart(); }
            // 诊断显示连通域数（一个连通域可出多条 path，物理上仍是一块）
            ComponentCountHolder = res.Count;
            return paths;
        }

        sealed class CompGrid
        {
            public int n, rows;
            public double rMin, rMax;
            public int[] id;          // n*rows，-1 空，否则连通域编号
            public double[] theta;
            public double[] rSurf;
            public int ComponentCount;
        }

        static CompGrid BuildCompGrid(double[] theta, double[] rSurf, List<Span>[] cavities, int forcedRows = 0)
        {
            int n = theta.Length, rows = forcedRows > 0 ? forcedRows : CaveConfig.componentGridRows;
            if (rows < 8) rows = 8;
            // 固定径向范围：rMin 取所有笔画点最小半径（含厚度余量），rMax 取最大地表。
            // 不能用「各角 c[0].b 的最小值」——边缘角的低 b 会把 rMin 拉下，
            // 别处就冒出只有几格的孤立可连通块（实测竖井会碎成 5 块）。
            double rMin = double.MaxValue, rMax = double.MinValue;
            for (int k = 0; k < n; k++)
            {
                if (rSurf[k] > rMax) rMax = rSurf[k];
                var cav = cavities[k];
                if (cav.Count > 0 && cav[0].a < rMin) rMin = cav[0].a;
            }
            if (rMin > rMax) rMin = rMax - 1;
            rMin -= CaveConfig.tubeHalfThickness;   // 留一格余量，别让实体贴网格下沿

            var g = new CompGrid
            {
                n = n, rows = rows, rMin = rMin, rMax = rMax,
                theta = theta, rSurf = rSurf, id = new int[n * rows]
            };
            for (int i = 0; i < g.id.Length; i++) g.id[i] = -1;

            // 1) 标记阴影实体格：首墙外缘 c[0].b 到地表，扣掉所有 c[1..] 空腔
            for (int k = 0; k < n; k++)
            {
                var cav = cavities[k];
                if (cav.Count == 0) continue;
                double lo = cav[0].b, hi = rSurf[k];
                if (hi <= lo) continue;
                for (int j = 0; j < rows; j++)
                {
                    double r = rMin + (rMax - rMin) * j / (rows - 1);
                    if (r < lo || r > hi) continue;
                    bool inCav = false;
                    for (int c = 1; c < cav.Count; c++)
                        if (r >= cav[c].a && r <= cav[c].b) { inCav = true; break; }
                    if (!inCav) g.id[k * rows + j] = -2;   // -2 = 待分配连通域的实体格
                }
            }

            // 2) 4-邻接 flood fill（角度方向不环形：这是局部 chunk 窗口）
            int cid = 0;
            var stack = new List<int>(256);
            for (int s = 0; s < g.id.Length; s++)
            {
                if (g.id[s] != -2) continue;
                stack.Clear(); stack.Add(s); g.id[s] = cid;
                while (stack.Count > 0)
                {
                    int cur = stack[stack.Count - 1]; stack.RemoveAt(stack.Count - 1);
                    int ck = cur / rows, cj = cur % rows;
                    // 上下（角度相邻）
                    for (int dk = -1; dk <= 1; dk += 2)
                    {
                        int nk = ck + dk;
                        if (nk < 0 || nk >= n) continue;
                        int v = nk * rows + cj;
                        if (g.id[v] == -2) { g.id[v] = cid; stack.Add(v); }
                    }
                    // 左右（半径相邻）
                    if (cj > 0 && g.id[cur - 1] == -2) { g.id[cur - 1] = cid; stack.Add(cur - 1); }
                    if (cj < rows - 1 && g.id[cur + 1] == -2) { g.id[cur + 1] = cid; stack.Add(cur + 1); }
                }
                cid++;
            }
            g.ComponentCount = cid;
            return g;
        }

        static int ComponentCountHolder;

        // 用边界追踪把某个连通域的格子集合提成闭合多边形（格子角点连线）。
        // 顶点是 (θ_k, r_j) 角点，再转笛卡尔；SimplifyLoop 会去掉格子锯齿的共线点。
        static List<Vector2> TraceComponentOutline(CompGrid g, int cid, Vector2 offset)
        {
            int n = g.n, rows = g.rows;
            bool Solid(int k, int j) => k >= 0 && k < n && j >= 0 && j < rows && g.id[k * rows + j] == cid;

            // 收集该连通域所有边界"角点"，按出现顺序连成环。
            // 采用简洁做法：每条边界边（solid 格与非 solid 格之间）贡献一条有向边，
            // 角点坐标用 theta[k],r_j 网格点，最后串起来。
            var edges = new List<Vector2[]>();
            for (int k = 0; k < n; k++)
            for (int j = 0; j < rows; j++)
            {
                if (!Solid(k, j)) continue;
                double th0 = g.theta[k];
                double th1 = (k + 1 < n) ? g.theta[k + 1] : g.theta[k] + 1e-7;
                double r0 = g.rMin + (g.rMax - g.rMin) * j / (rows - 1);
                double r1 = g.rMin + (g.rMax - g.rMin) * (j + 1) / (rows - 1);
                Vector2 p00 = ToLocalD(th0, r0, offset);
                Vector2 p10 = ToLocalD(th1, r0, offset);
                Vector2 p11 = ToLocalD(th1, r1, offset);
                Vector2 p01 = ToLocalD(th0, r1, offset);
                // 内(θ-)：solid 在右，边沿 r 增大方向
                if (!Solid(k - 1, j)) edges.Add(new[] { p01, p00 });
                // 外(θ+)：solid 在左，边沿 r 减小方向
                if (!Solid(k + 1, j)) edges.Add(new[] { p10, p11 });
                // 低(r-)：solid 在上，边沿 θ 减小方向
                if (!Solid(k, j - 1)) edges.Add(new[] { p00, p10 });
                // 高(r+)：solid 在下，边沿 θ 增大方向
                if (!Solid(k, j + 1)) edges.Add(new[] { p11, p01 });
            }
            if (edges.Count == 0) return new List<Vector2>();

            // 串边成环：用坐标量化做 key
            var key = new System.Func<Vector2, long>(p =>
                ((long)Math.Round(p.x * 1000)) << 32 ^ (uint)Math.Round(p.y * 1000));
            var from = new Dictionary<long, List<int>>();
            for (int i = 0; i < edges.Count; i++)
            {
                long kk = key(edges[i][0]);
                if (!from.TryGetValue(kk, out var l)) { l = new List<int>(); from[kk] = l; }
                l.Add(i);
            }
            var loop = new List<Vector2>();
            var used = new bool[edges.Count];
            used[0] = true;
            loop.Add(edges[0][0]); loop.Add(edges[0][1]);
            long target = key(edges[0][1]);
            for (int step = 0; step < edges.Count; step++)
            {
                if (!from.TryGetValue(target, out var cand)) break;
                int next = -1;
                for (int t = 0; t < cand.Count; t++) if (!used[cand[t]]) { next = cand[t]; break; }
                if (next < 0) break;
                used[next] = true;
                loop.Add(edges[next][1]);
                target = key(edges[next][1]);
                if (target == key(loop[0])) break;
            }
            return loop;
        }

        // 按 flood fill 的 solid 格子铺面（调试红区用，无 UV）。
        // 每格一个 quad，与碰撞读同一份 CompGrid → 看到的就是撞到的。
        public static void BuildComponentGridMesh(double[] theta, double[] rSurf, List<Span>[] cavities,
            Vector2 offset, float z, out Vector3[] verts, out int[] tris)
        {
            var vs = new List<Vector3>();
            var ts = new List<int>();
            var g = BuildCompGrid(theta, rSurf, cavities);
            int n = g.n, rows = g.rows;
            for (int k = 0; k < n - 1; k++)
            {
                double th0 = g.theta[k], th1 = g.theta[k + 1];
                for (int j = 0; j < rows - 1; j++)
                {
                    if (g.id[k * rows + j] < 0) continue;
                    double r0 = g.rMin + (g.rMax - g.rMin) * j / (rows - 1);
                    double r1 = g.rMin + (g.rMax - g.rMin) * (j + 1) / (rows - 1);
                    int a = vs.Count; vs.Add(BandVert(th0, r0, offset, z));
                    int b = vs.Count; vs.Add(BandVert(th1, r0, offset, z));
                    int c = vs.Count; vs.Add(BandVert(th1, r1, offset, z));
                    int d = vs.Count; vs.Add(BandVert(th0, r1, offset, z));
                    ts.Add(a); ts.Add(b); ts.Add(c);
                    ts.Add(a); ts.Add(c); ts.Add(d);
                }
            }
            verts = vs.ToArray(); tris = ts.ToArray();
        }

        // 等距抽稀闭合轮廓到 max 顶点以内（保形：取均匀间隔的顶点）
        static Vector2[] DecimateLoop(Vector2[] loop, int max)
        {
            int n = loop.Length;
            if (n <= max) return loop;
            var res = new Vector2[max];
            for (int i = 0; i < max; i++)
            {
                double src = (double)i * n / max;
                int idx = (int)Math.Round(src) % n;
                res[i] = loop[idx];
            }
            return res;
        }

        // 主入口：生成所有连通域的碰撞 path（一个连通域一条 path）
        public static List<Vector2[]> BuildComponentPaths(double[] theta, double[] rSurf,
            List<Span>[] cavities, Vector2 offset)
        {
            var result = new List<Vector2[]>();
            var g = BuildCompGrid(theta, rSurf, cavities);
            ComponentCountHolder = g.ComponentCount;
            for (int cid = 0; cid < g.ComponentCount; cid++)
            {
                // 过滤微小块：浅埋截断会在网格边缘留几个孤立单格，
                // 边界追踪出来是 4 顶点的退化小方块，不是真实碰撞体。
                int cells = 0;
                for (int t = 0; t < g.id.Length; t++) if (g.id[t] == cid) cells++;
                if (cells < 4) continue;
                var loop = TraceComponentOutline(g, cid, offset);
                if (loop.Count < 8) continue;
                var simplified = SimplifyLoop(loop.ToArray());
                // 格子锯齿全是转角，SimplifyLoop 去不掉；等距抽稀到 PolygonCollider2D 上限。
                if (simplified.Length > 128) simplified = DecimateLoop(simplified, 128);
                if (simplified.Length >= 3) result.Add(simplified);
            }
            return result;
        }

        // ===== 灯泡模型：自建碰撞体 =====
        // 规则（docs/BulbModel_Design.md，多种形状验证通过）：
        //   灯泡空间里除笔画外一切都是空气，笔画=墙；光从核心沿径向射；
        //   只第一堵墙挡光，之后的空气全是背光；一个背光连通块=一个自建碰撞体。
        //
        // 每个采样角 k 上，cavities[k][0] 就是第一堵墙（最内侧空腔区间 [a0,b0]）。
        // 背光段 = [b0, rSurf]（墙外侧到地表，整片不分；墙间空气也不另算——只第一堵挡）。
        // 相邻角按径向重叠把背光段连成连通块；一块 = 一个闭合多边形 path。
        //
        // 竖井之所以出 2 块：笔刷圆管角宽 asin(t/r) 近核心侧更大 → 井口两侧各留一片
        // 墙够宽能挡光、但浅处墙收窄盖不到的背光细楔。U 形同理出 3（岩芯+两臂细楔）。
        // [共享扫描结果] 一条连续的同层实体带 = 一串 (角下标 k, 空腔层下标 sp)。
        // 碰撞与渲染都消费同一份 bands, 保证看到的实体与撞到的实体逐点同源。
        public struct ShadowBand
        {
            public List<int> angles;
            public List<int> spans;
            public ShadowBand(List<int> a, List<int> sp) { angles = a; spans = sp; }
        }

        // 灯泡模型"阴影区扣掉笔画"的连通带扫描 -- 碰撞与渲染共用的唯一入口。
        // 每角每层空腔上方实体 [c[i].b, Above(c,i)] 是一段; 相邻角用 MatchSpans 配对,
        // 连续的同层段连成一条带。竖井两侧细楔2条、U形岩芯+两臂3条、双层2条。
        public static List<ShadowBand> BuildShadowBands(double[] theta, double[] rSurf, List<Span>[] cavities)
        {
            var bands = new List<ShadowBand>();
            int n = theta.Length;
            if (n == 0) return bands;
            double minT = CaveConfig.minRedThickness;

            var runAngles = new List<List<int>>();
            var runSpans = new List<List<int>>();

            for (int i = 0; i < cavities[0].Count; i++)
                if (LayerThickness(cavities[0], i, rSurf[0]) > minT)
                {
                    runAngles.Add(new List<int> { 0 });
                    runSpans.Add(new List<int> { i });
                }

            for (int k = 1; k < n; k++)
            {
                var ca = cavities[k - 1];
                var cb = cavities[k];
                int pairs = 0;
                if (ca.Count > 0 && cb.Count > 0)
                {
                    GetMatchBuf(System.Math.Max(ca.Count, cb.Count));
                    pairs = MatchSpans(ca, cb, matchL, matchR);
                }

                var claimed = new bool[ca.Count];
                for (int r = runSpans.Count - 1; r >= 0; r--)
                {
                    var sa = runSpans[r];
                    int last = sa[sa.Count - 1];
                    int adv = -1;
                    for (int p = 0; p < pairs; p++)
                        if (matchL[p] == last) { adv = matchR[p]; break; }

                    if (adv >= 0 && LayerThickness(cb, adv, rSurf[k]) > minT)
                    {
                        runAngles[r].Add(k); sa.Add(adv); claimed[last] = true;
                    }
                    else
                    {
                        bands.Add(new ShadowBand(runAngles[r], runSpans[r]));
                        runAngles.RemoveAt(r); runSpans.RemoveAt(r);
                    }
                }

                for (int p = 0; p < pairs; p++)
                {
                    int li = matchL[p];
                    if (claimed[li]) continue;
                    if (LayerThickness(ca, li, rSurf[k - 1]) <= minT) continue;
                    if (LayerThickness(cb, matchR[p], rSurf[k]) <= minT) continue;
                    runAngles.Add(new List<int> { k - 1, k });
                    runSpans.Add(new List<int> { li, matchR[p] });
                }
            }

            for (int r = runSpans.Count - 1; r >= 0; r--)
                bands.Add(new ShadowBand(runAngles[r], runSpans[r]));
            return bands;
        }

        public static List<Vector2[]> BuildShadowPaths(double[] theta, double[] rSurf,
            List<Span>[] cavities, Vector2 offset)
        {
            // v0.4.8：无格子 UF 连通域优先（精确边界，无方块化）
            if (CaveConfig.ufModel)
            {
                var ufPaths = BuildUFPaths(theta, rSurf, cavities, offset);
                if (ufPaths.Count > 0) return ufPaths;
            }
            // v0.4.7：格子连通域回退
            if (CaveConfig.componentModel)
            {
                var compPaths = BuildComponentPaths(theta, rSurf, cavities, offset);
                if (compPaths.Count > 0) return compPaths;
            }
            var paths = new List<Vector2[]>();
            if (theta.Length == 0) return paths;
            // 与渲染共用同一份扫描结果; 唯一差别是顶点偏移(碰撞用行星局部 position)。
            var bands = BuildShadowBands(theta, rSurf, cavities);
            for (int b = 0; b < bands.Count; b++)
                EmitShadowPath(paths, bands[b].angles, bands[b].spans, theta, rSurf, cavities, offset);
            return paths;
        }

        // 一条连续的同层实体带 → 一个闭合多边形 path（整条带闭合，不切凸块）。
        static void EmitShadowPath(List<Vector2[]> paths, List<int> angles, List<int> spans,
            double[] theta, double[] rSurf, List<Span>[] cavities, Vector2 offset)
        {
            int m = angles.Count;
            if (m < 2) return;
            const int maxCorners = 128;   // PolygonCollider2D 的 path 顶点上限余量
            for (int s = 0; s < m; s += maxCorners)
            {
                int e = System.Math.Min(s + maxCorners - 1, m - 1);
                int len = e - s + 1;
                if (len < 2) continue;
                var loop = new Vector2[len * 2];
                int w = 0;
                for (int i = s; i <= e; i++)
                {
                    int k = angles[i], sp = spans[i];
                    loop[w++] = ToLocalD(theta[k], cavities[k][sp].b, offset);          // 内边界
                }
                for (int i = e; i >= s; i--)
                {
                    int k = angles[i], sp = spans[i];
                    loop[w++] = ToLocalD(theta[k], Above(cavities[k], sp, rSurf[k]), offset);  // 外边界
                }
                paths.Add(SimplifyLoop(loop));
            }
        }

        // 把一条带切成若干【凸】多边形，作为碰撞体的多个 path。
        //
        // 关键：绝不给 Box2D 喂凹 ribbon。原来整条带闭合成一个凹多边形，Unity 内部
        // 用 Box2D 把它凸分解，在带子拐弯/合并的凹顶点处切出细长退化薄片 ——
        // 这些薄片正好戳进洞里，就是玩家看到的"细丝"。
        //
        // 现在逐段切：每个连续角段只要"闭合后仍是凸多边形"就并成一个凸块（贪心延长，
        // 一凹就在此断开）。凸块的顶点数 = 2×段长，Box2D 直接收下、不再分解，
        // 天然不会产生细丝。这些凸块把岩石严丝合缝拼满 → 覆盖率不丢（"先天筛掉"且"补齐"）。
        // 尖角处厚度不足时用压深兜底，保证不是针状。
        //
        // 凸性判定用【真·几何】（所有相邻边叉积同号），不再用"单调同方向"这种会漏判的
        // 启发式——半径变化较大的带子即使单调也可能非凸，只有叉积同号才保险。
        static void EmitUpperQuads(List<Vector2[]> paths, List<List<int>> runAngles, List<List<int>> runSpans,
            int r, double[] theta, double[] rSurf, List<Span>[] cavities, Vector2 offset)
        {
            var angles = runAngles[r];
            var spans = runSpans[r];
            int m = angles.Count;
            if (m < 2) return;
            double minT = CaveConfig.minRedThickness;

            // 预算每个角的内/外边界笛卡尔点（带压深兜底），供凸性判定与发射复用。
            var inner = new Vector2[m];
            var outer = new Vector2[m];
            for (int i = 0; i < m; i++)
            {
                int k = angles[i], s = spans[i];
                double ri = cavities[k][s].b;
                double ro = Above(cavities[k], s, rSurf[k]);
                if (ro - ri < minT) ri = ro - minT;   // 兜底压深，杜绝针状
                inner[i] = ToLocalD(theta[k], ri, offset);
                outer[i] = ToLocalD(theta[k], ro, offset);
            }

            int i0 = 0;
            while (i0 + 1 < m)
            {
                int i1;
                if (CaveConfig.convexSplitEnabled)
                {
                    i1 = i0 + 1;
                    // 贪心延长：只要 [i0, i1+1] 闭合后还是凸的就并进去，凹了就在此断开。
                    // 月牙带 n≥2 必非凸 → 实际退化成逐角凸四边形。
                    while (i1 + 1 < m && StripConvex(inner, outer, i0, i1 + 1))
                        i1++;
                }
                else
                {
                    // 实测胜出：不判凸，按 PolygonCollider2D 的 256 顶点上限切大块。
                    const int maxCorners = 128;
                    i1 = System.Math.Min(i0 + maxCorners - 1, m - 1);
                }

                var loop = new Vector2[(i1 - i0 + 1) * 2];
                int w = 0;
                for (int i = i0; i <= i1; i++) loop[w++] = inner[i];
                for (int i = i1; i >= i0; i--) loop[w++] = outer[i];
                paths.Add(loop);

                i0 = i1;
            }
        }

        // [i0, i1] 闭合成 strip 后是否凸：顶点序 inner[i0..i1] 正向 + outer[i1..i0] 反向。
        // 因 inner<outer 处处成立，strip 必简单（不自交）；简单多边形凸 ⇔ 所有转向
        // （连续两邻边叉积的 z 分量）同号。任一反向即出现 reflex 顶点 → 非凸，断开。
        static bool StripConvex(Vector2[] inner, Vector2[] outer, int i0, int i1)
        {
            int m = i1 - i0 + 1;
            if (m < 2) return true;
            int total = 2 * m;

            System.Func<int, Vector2> at = (idx) =>
                (idx < m) ? inner[i0 + idx] : outer[i1 - (idx - m)];

            int sign = 0;
            for (int t = 0; t < total; t++)
            {
                Vector2 a = at((t - 1 + total) % total);
                Vector2 b = at(t);
                Vector2 c = at((t + 1) % total);
                double cross = (b.x - a.x) * (c.y - b.y) - (b.y - a.y) * (c.x - b.x);
                if (System.Math.Abs(cross) < 1e-9) continue;   // 共线，忽略
                int s = cross > 0 ? 1 : -1;
                if (sign == 0) sign = s;
                else if (s != sign) return false;
            }
            return true;
        }

        // ---- 碰撞路径瘦身 -------------------------------------------------------------------
        // Box2D 把凹多边形分解成凸多边形时，重复点/近共线点会产生细长的退化多边形，
        // 表现就是洞里横着几根看不见的"细丝"挡路。这里把两类顶点剔掉：
        //   1) 距上一点 < eps 的重复点
        //   2) 到前后两点连线的垂距 < eps 的近共线点（对几何的改动不超过 eps 米）
        public static Vector2[] SimplifyLoop(Vector2[] loop)
        {
            double eps = CaveConfig.colliderPathEpsilon;
            int n = loop != null ? loop.Length : 0;
            if (n < 3) return loop ?? new Vector2[0];

            // 1) 去重（含首尾相接）
            var pts = new List<Vector2>(n);
            for (int i = 0; i < n; i++)
            {
                Vector2 p = loop[i];
                if (pts.Count == 0 || (p - pts[pts.Count - 1]).magnitude > eps) pts.Add(p);
            }
            if (pts.Count >= 2 && (pts[0] - pts[pts.Count - 1]).magnitude <= eps)
                pts.RemoveAt(pts.Count - 1);
            if (pts.Count < 3) return pts.ToArray();

            // 2) 去近共线
            var res = new List<Vector2>(pts.Count);
            int m = pts.Count;
            for (int i = 0; i < m; i++)
            {
                Vector2 a = pts[(i + m - 1) % m];
                Vector2 b = pts[i];
                Vector2 c = pts[(i + 1) % m];

                Vector2 ac = c - a;
                float len = ac.magnitude;
                if (len < 1e-6f) continue;      // a≈c，b 是重复点

                float dist = Mathf.Abs(ac.x * (b.y - a.y) - ac.y * (b.x - a.x)) / len;
                if (dist <= eps) continue;
                res.Add(b);
            }

            return res.Count >= 3 ? res.ToArray() : pts.ToArray();
        }

        // ---- 核心层多边形（给原生碰撞体改写用）：圆心 + 各角度核心顶面 ----------------------
        // 行星本地坐标 → 减去块偏移，【全程用 double 算，最后才转 float】。
        //
        // 原来写成 Polar(θ,r) - offset：Polar 先把 r·cos 转成 float（r≈315km 时
        // 精度约 0.03m），再减一个同样量级的偏移 —— float32 下的相减消去了有效位，
        // 误差全留在结果里。相邻块的边界顶点于是差出几厘米，
        // 表现就是"原生碰撞与自建碰撞接不上、有缝"。
        // 先在 double 里做减法、只转一次 float，误差降到 1e-5m 量级。
        public static Vector2 ToLocalD(double theta, double radius, Vector2 offset)
        {
            return new Vector2(
                (float)(radius * Math.Cos(theta) - offset.x),
                (float)(radius * Math.Sin(theta) - offset.y));
        }

        public static Vector2[] BuildCorePath(double[] theta, double[] rSurf, List<Span>[] cavities, Vector2 offset)
        {
            int n = theta.Length;
            var loop = new List<Vector2>(n + 1) { -offset };   // 圆心
            for (int k = 0; k < n; k++)
                loop.Add(ToLocalD(theta[k], CoreTop(rSurf[k], cavities[k]), offset));
            return loop.ToArray();
        }

        // ---- 演示：播撒确定性 L 形笔画（竖井 + 横坑道） ------------------------------------
        public static void SeedDemoStrokes(Planet planet)
        {
            if (!CaveConfig.seedDemoStrokes) return;
            if (CaveStore.IsSeeded(planet)) return;
            CaveStore.MarkSeeded(planet);

            double R = planet.Radius;
            int count = CaveConfig.demoStrokeCount;
            double t = CaveConfig.tubeHalfThickness;
            var rnd = new System.Random(planet.codeName.GetHashCode());

            // 集中布在 center±spread/2，默认中心 90°，方便进游戏就找到
            double center = CaveConfig.demoCenterAngleDeg * Math.PI / 180.0;
            double spread = CaveConfig.demoSpreadDeg * Math.PI / 180.0;
            double spacing = (count > 1) ? (spread / (count - 1)) : spread;
            int seeded = 0;

            for (int s = 0; s < count; s++)
            {
                double posFrac = (count == 1) ? 0.5 : (double)s / (count - 1);
                double th0 = center + (posFrac - 0.5) * spread;
                double rs = R + planet.GetTerrainHeightAtAngles(new double[] { th0 }, false)[0];

                double depth = CaveConfig.demoDepthMin + rnd.NextDouble() * (CaveConfig.demoDepthMax - CaveConfig.demoDepthMin);
                if (depth > (rs - R) * 0.6) depth = (rs - R) * 0.6;
                // 只要求顶板撑得住即可。之前用 t*6(=150m) 当门槛，会把低地形全滤掉，
                // 结果一条演示洞都出不来。
                if (depth < CaveConfig.minRedThickness * 4.0) continue;
                seeded++;

                double rBottom = rs - depth;        // 拐角：竖井底 = 横臂起点
                // 横臂按实际间距取，别按整圈均分——否则集中布置时相邻洞会互相重叠
                double dTheta = CaveConfig.demoTunnelFrac * spacing * (0.5 + rnd.NextDouble() * 0.5);

                var ths = new List<double>();
                var rad = new List<double>();

                // 竖井：真正的垂直井（角宽 ≈ t/R，靠 BuildSampleAngles 的加密采样才画得出来）
                //
                // 红区连通性：红区是径向带 {(θ,r) : r ∈ [b, rSurf]}，连通 ⇔
                // b(θ) < rSurf(θ) 的 θ 集合是连续区间。井口处 b = rSurf（破口）会切断顶板 ——
                // 竖井落在横臂的一端，破口在区间端点而非中段，顶板才是一整条 → 1 个碰撞体。
                int shaftN = Math.Max(2, (int)Math.Ceiling(depth / (t * 0.5)));
                for (int i = 0; i <= shaftN; i++)
                {
                    double f = (double)i / shaftN;          // 0 = 井底(拐角), 1 = 地表(井口)
                    ths.Add(th0);
                    rad.Add(rBottom + depth * f);
                }

                // 横臂（切向）：拐角 -> 前方，深度不变 → 上方有顶板 → 出红
                double arc = Math.Abs(dTheta) * rBottom;
                int tunN = Math.Max(2, (int)Math.Ceiling(arc / (t * 0.5)));
                for (int i = 1; i <= tunN; i++)
                {
                    ths.Add(th0 + dTheta * (double)i / tunN);
                    rad.Add(rBottom);
                }

                CaveStore.Add(planet, new CaveStore.Stroke
                {
                    theta = ths.ToArray(),
                    radius = rad.ToArray(),
                    halfThickness = t
                });
            }

            CaveLog.Info($"演示 L 洞 [{planet.codeName}]：播撒 {seeded}/{count} 条，" +
                         $"中心 {CaveConfig.demoCenterAngleDeg}°，扩散 ±{CaveConfig.demoSpreadDeg * 0.5}°" +
                         (seeded == 0 ? "  ← 一条都没成，多半是这颗行星地形太矮" : ""));
        }

        // ---- 可视化带：inner..outer 之间铺四边形（给碰撞体调试着色用，不带 UV） --------------
        // 可视化用：把【所有】上覆实体层铺成一张网格（不带 UV）。
        // 全部算红区 —— 按灯泡模型，被笔画围住的都是阴影，悬空岛只是红区的一种形态。
        public static void BuildAllBandsMesh(double[] theta, double[] rSurf, List<Span>[] cavities,
            Vector2 offset, float z, double minThickness, out Vector3[] verts, out int[] tris)
        {
            // v0.4.8：无格子 UF 连通域铺面（精确边界），与碰撞同源。
            if (CaveConfig.ufModel)
            {
                var uf = BuildUF(theta, rSurf, cavities);
                var vsU = new List<Vector3>(); var tsU = new List<int>();
                int nn = theta.Length;
                foreach (var g in uf.groups)
                foreach (var chain in ChainsForEmit(g, theta.Length))
                {
                    if (chain.Count < 2) continue;
                    int k0 = chain[0].k, km = chain[chain.Count - 1].k;
                    int span = CaveConfig.ufCapSpan < 1 ? 1 : CaveConfig.ufCapSpan;
                    int eL = -1, eR = -1;
                    for (int d = 1; d <= span; d++) { int kk = k0 - d; if (kk < 0 || cavities[kk].Count > 0) break; eL = kk; }
                    for (int d = 1; d <= span; d++) { int kk = km + d; if (kk >= nn || cavities[kk].Count > 0) break; eR = kk; }
                    // 左端帽三角：地表端点（退化）→ 首段
                    if (eL >= 0) AddBandQuad(vsU, tsU, theta, offset, z,
                        eL, rSurf[eL], rSurf[eL], k0, chain[0].lo, chain[0].hi);
                    for (int i = 1; i < chain.Count; i++)
                    {
                        var a = chain[i - 1]; var b = chain[i];
                        AddBandQuad(vsU, tsU, theta, offset, z, a.k, a.lo, a.hi, b.k, b.lo, b.hi);
                    }
                    // 右端帽三角：末段 → 地表端点（退化）
                    if (eR >= 0) AddBandQuad(vsU, tsU, theta, offset, z,
                        km, chain[chain.Count - 1].lo, chain[chain.Count - 1].hi, eR, rSurf[eR], rSurf[eR]);
                }
                if (tsU.Count > 0) { verts = vsU.ToArray(); tris = tsU.ToArray(); return; }
            }
            // v0.4.7：格子连通域回退
            if (CaveConfig.componentModel)
            {
                BuildComponentGridMesh(theta, rSurf, cavities, offset, z, out verts, out tris);
                if (tris.Length > 0) return;
            }
            var vs = new List<Vector3>();
            var ts = new List<int>();

            int maxLayers = 0;
            for (int k = 0; k < theta.Length; k++)
                maxLayers = Math.Max(maxLayers, cavities[k].Count);

            for (int ti = 0; ti < maxLayers; ti++)
            {
                BuildBandMesh(theta, rSurf, cavities, ti, offset, z, minThickness, out var v, out var t);
                int baseIdx = vs.Count;
                vs.AddRange(v);
                for (int i = 0; i < t.Length; i++) ts.Add(baseIdx + t[i]);
            }

            verts = vs.ToArray();
            tris = ts.ToArray();
        }

        // 可视化用：把指定 topIndex 那一层实体铺成网格（不带 UV）
        public static void BuildBandMesh(double[] theta, double[] rSurf, List<Span>[] cavities, int topIndex,
            Vector2 offset, float z, double minThickness, out Vector3[] verts, out int[] tris)
        {
            var vs = new List<Vector3>();
            var ts = new List<int>();
            int n = theta.Length;

            for (int k = 1; k < n; k++)
            {
                if (!TryUpperLayer(rSurf[k - 1], cavities[k - 1], topIndex, minThickness, out double i0r, out double o0r))
                    continue;
                if (!TryUpperLayer(rSurf[k], cavities[k], topIndex, minThickness, out double i1r, out double o1r))
                    continue;

                int a = vs.Count; vs.Add(BandVert(theta[k - 1], i0r, offset, z));
                int b = vs.Count; vs.Add(BandVert(theta[k], i1r, offset, z));
                int c = vs.Count; vs.Add(BandVert(theta[k], o1r, offset, z));
                int d = vs.Count; vs.Add(BandVert(theta[k - 1], o0r, offset, z));

                ts.Add(a); ts.Add(b); ts.Add(c);
                ts.Add(a); ts.Add(c); ts.Add(d);
            }

            verts = vs.ToArray();
            tris = ts.ToArray();
        }

        // 同 ToLocalD：全程 double，最后才转 float，避免相减消去有效位。
        static Vector3 BandVert(double theta, double radius, Vector2 offset, float z)
        {
            return new Vector3(
                (float)(radius * Math.Cos(theta) - offset.x),
                (float)(radius * Math.Sin(theta) - offset.y),
                z);
        }

        // 无 UV 的实体带 quad：两角 (k0,lo0..hi0)-(k1,lo1..hi1)。端帽退化时 lo==hi 成三角。
        static void AddBandQuad(List<Vector3> vs, List<int> ts, double[] theta, Vector2 offset, float z,
            int k0, double lo0, double hi0, int k1, double lo1, double hi1)
        {
            int v0 = vs.Count; vs.Add(BandVert(theta[k0], lo0, offset, z));
            int v1 = vs.Count; vs.Add(BandVert(theta[k1], lo1, offset, z));
            int v2 = vs.Count; vs.Add(BandVert(theta[k1], hi1, offset, z));
            int v3 = vs.Count; vs.Add(BandVert(theta[k0], hi0, offset, z));
            ts.Add(v0); ts.Add(v1); ts.Add(v2);
            ts.Add(v0); ts.Add(v2); ts.Add(v3);
        }

        // ---- 洞穴内部填充：把每个空腔区间 [a,b] 铺成黑底 --------------------------------
        // 空腔在几何上是空的，什么都不画的话，洞里透出的是后面的东西，
        // 挖过的区域看不出"这里被挖过"。铺一层黑底，洞自己就是黑的 ——
        // 不再需要画笔的黑色痕迹来标示挖过哪里。
        //
        // scale：黑底相对空腔的放大倍数（默认 1.25）。1:1 时黑底边缘恰好压在
        // 洞壁轮廓上，抗锯齿会啃出一条没包裹住的缝；放大后黑底伸进岩石后面
        // （黑底画在地形后面，z 更靠后），被岩石盖住，只有洞里的部分露出来。
        // 放大受两个夹制：不超出地表（上方没有岩石遮挡，会露出黑边）、不挖穿圆心。
        public static void BuildCavityFillMesh(double[] theta, double[] rSurf, List<Span>[] cavities,
            Vector3 offsetV, float z, double scale, out Vector3[] verts, out int[] tris)
        {
            var vs = new List<Vector3>();
            var ts = new List<int>();
            int n = theta.Length;

            for (int k = 1; k < n; k++)
            {
                var ca = cavities[k - 1];
                var cb = cavities[k];

                // 【按径向重叠配对，而不是按下标】
                // 下标配对在"某个空腔到这个角度结束了"时会整体错位：
                //   k-1 有 [A,B]，k 只剩 [B] → 按下标会把 A 和 B 配在一起，
                //   A 在 k 侧的填充凭空消失、B 在 k-1 侧没被填 → 就是那些漏洞。
                // 大批量挖掘时空腔频繁合并/分裂，按下标几乎处处错位。
                // 两个 span 列表都是"由内到外、互不重叠"的，双指针顺序匹配即可。
                int ia = 0, ib = 0;
                while (ia < ca.Count && ib < cb.Count)
                {
                    Span sa = ExpandSpan(ca[ia], scale, rSurf[k - 1]);
                    Span sb = ExpandSpan(cb[ib], scale, rSurf[k]);

                    // 径向有交叠（留容差，应对刚好首尾相接）
                    if (sa.a <= sb.b + 1e-6 && sb.a <= sa.b + 1e-6)
                    {
                        Quad(vs, ts, theta, k, offsetV, z, sa, sb);
                        ia++; ib++;
                    }
                    else if (sa.a < sb.a)
                    {
                        Wedge(vs, ts, theta, k, offsetV, z, sa, true);
                        ia++;
                    }
                    else
                    {
                        Wedge(vs, ts, theta, k, offsetV, z, sb, false);
                        ib++;
                    }
                }

                // 单侧剩下的空腔全部封口，否则末端会露出缺口
                while (ia < ca.Count) { Wedge(vs, ts, theta, k, offsetV, z, ExpandSpan(ca[ia], scale, rSurf[k - 1]), true); ia++; }
                while (ib < cb.Count) { Wedge(vs, ts, theta, k, offsetV, z, ExpandSpan(cb[ib], scale, rSurf[k]), false); ib++; }
            }

            verts = vs.ToArray();
            tris = ts.ToArray();
        }

        // 黑底放大：绕空腔中点向外扩 scale 倍，夹住 [1, rSurf]。
        static Span ExpandSpan(Span s, double scale, double rSurf)
        {
            if (!(scale > 1.0)) return s;
            double mid = (s.a + s.b) * 0.5;
            double half = (s.b - s.a) * 0.5 * scale;
            double a = Math.Max(1.0, mid - half);
            double b = Math.Min(rSurf, mid + half);
            return b > a ? new Span { a = a, b = b } : s;
        }

        // 相邻两角的空腔配对成功 → 一个四边形
        static void Quad(List<Vector3> vs, List<int> ts, double[] theta, int k,
            Vector3 offsetV, float z, Span sa, Span sb)
        {
            int a = vs.Count; vs.Add(ToLocalZ(theta[k - 1], sa.a, offsetV, z));
            int b = vs.Count; vs.Add(ToLocalZ(theta[k],     sb.a, offsetV, z));
            int c = vs.Count; vs.Add(ToLocalZ(theta[k],     sb.b, offsetV, z));
            int d = vs.Count; vs.Add(ToLocalZ(theta[k - 1], sa.b, offsetV, z));

            ts.Add(a); ts.Add(b); ts.Add(c);
            ts.Add(a); ts.Add(c); ts.Add(d);
        }

        // 单侧空腔（对侧已经没有了）→ 收到两角中点，形成尖灭封口。
        // 不做封口的话，空腔消失的那一段会露出一道缝。
        static void Wedge(List<Vector3> vs, List<int> ts, double[] theta, int k,
            Vector3 offsetV, float z, Span s, bool leftSide)
        {
            double thNear = leftSide ? theta[k - 1] : theta[k];
            double thTip = (theta[k - 1] + theta[k]) * 0.5;
            double rTip = (s.a + s.b) * 0.5;

            int a = vs.Count; vs.Add(ToLocalZ(thNear, s.a, offsetV, z));
            int b = vs.Count; vs.Add(ToLocalZ(thTip, rTip, offsetV, z));
            int c = vs.Count; vs.Add(ToLocalZ(thNear, s.b, offsetV, z));

            if (leftSide) { ts.Add(a); ts.Add(b); ts.Add(c); }
            else { ts.Add(a); ts.Add(c); ts.Add(b); }
        }

        static Vector3 ToLocalZ(double theta, double radius, Vector3 offsetV, float z)
        {
            return new Vector3(
                (float)(radius * Math.Cos(theta)) - offsetV.x,
                (float)(radius * Math.Sin(theta)) - offsetV.y,
                z);
        }

        // ---- 工具 -----------------------------------------------------------------------
        public static Vector2 Polar(double theta, double radius)
        {
            return new Vector2((float)(radius * Math.Cos(theta)), (float)(radius * Math.Sin(theta)));
        }

        static Vector3 ToLocal(double theta, double radius, Vector3 offsetV)
        {
            return new Vector3(
                (float)(radius * Math.Cos(theta)) - offsetV.x,
                (float)(radius * Math.Sin(theta)) - offsetV.y,
                0f);
        }

        // 注：旧版这里的 ComputeUV2 减掉了 chunk 偏移，与原生差一个偏移向量，
        // uv2 方向整个偏掉。已由 CaveTerrainUV.Uv2 取代（按反编译出来的原生公式重写）。
    }
}
