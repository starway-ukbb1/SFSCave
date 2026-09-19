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
            int m = CaveConfig.cavityArcSamples;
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
                int i1 = i0 + 1;
                // 贪心延长：只要 [i0, i1+1] 闭合后还是凸的就并进去，凹了就在此断开。
                // 最坏退化成逐角凸四边形（段长=1），每个必定凸。
                while (i1 + 1 < m && StripConvex(inner, outer, i0, i1 + 1))
                    i1++;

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
