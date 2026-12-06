using System;
using System.Collections.Generic;
using SFS.WorldBase;

namespace SFSCave
{
    // 一个径向区间 [a, b]（a 靠近圆心，b 靠近地表）。
    // 空腔和实体都用它表示 —— 一个角度上可以有【多个】，这才是支持闭合圈的关键。
    public struct Span
    {
        public double a;
        public double b;
    }

    // 每颗行星的「笔画」集合。笔画 = 空腔 = 玩家可活动区。
    //
    // 视觉 chunk 与碰撞体 chunk 是两套独立分块，二者都从这里按角度采样空腔的径向区间 [a,b]：
    //   下实体 = [0, a]      原生碰撞体被改写到这里，玩家落在洞底
    //   空腔   = [a, b]      空，可进入
    //   红区   = [b, rSurf]  顶板/背壁 —— 本 mod 自建碰撞体
    //
    // 垂直洞：b 被 rSurf 截平 → 红区厚度 0 → 不出红。模型自己退化，不需要特判。
    // L 形（竖井 + 横坑道）：横臂段 b < rSurf，顶板存在 → 红区是一条连通带 → 一个碰撞体。
    public static class CaveStore
    {
        public class Stroke
        {
            public double[] theta;          // 弧度
            public double[] radius;         // 米
            public double halfThickness;    // 管半厚度（米）

            // 角向包围盒（按 (中点, 半跨) 存，天然处理 ±π 跨界），用于采样时快速剔除
            public double thetaMid;
            public double thetaHalf;
            public double refRadius;        // 取最小半径，算角向余量时最保守

            // 按归一化角排序的平行数组：Sample 里做二分窗口用。
            // 一个采样角原本要线性扫全部笔画点（长笔画 × 上千角 = 几十万次三角函数），
            // 排一次序后每个角只扫窗口内的命中点。
            public double[] thetaSorted;    // 归一化 [0,2π) 升序
            public double[] radiusSorted;   // 与 thetaSorted 平行
        }

        static readonly Dictionary<string, List<Stroke>> store = new Dictionary<string, List<Stroke>>();
        static readonly HashSet<string> seeded = new HashSet<string>();

        // 正在拖拽、还没提交的笔画。参与采样（拖拽时就能实时看到），但不进持久列表。
        // 松手时才 Commit 进 store —— 这样"先渲染、再重建"才不会把半截笔画重复累加进去。
        static readonly Dictionary<string, Stroke> pending = new Dictionary<string, Stroke>();

        // 笔画集版本号。可视化据此判断"要不要重建网格"，避免每帧重算。
        static readonly Dictionary<string, int> versions = new Dictionary<string, int>();

        public static int Version(Planet planet)
        {
            if (planet == null) return 0;
            return versions.TryGetValue(Key(planet), out int v) ? v : 0;
        }

        static void Bump(Planet planet)
        {
            if (planet == null) return;
            string k = Key(planet);
            versions[k] = (versions.TryGetValue(k, out int v) ? v : 0) + 1;
        }

        static string Key(Planet planet) => planet == null ? "" : planet.codeName;

        public static void Clear(Planet planet)
        {
            if (planet == null) return;
            string k = Key(planet);
            store.Remove(k);
            seeded.Remove(k);
            // 整颗星球的笔画被清空 → 缓存基准不再成立，必须整套作废
            if (sampleCache != null && sampleCachePlanet == k) ResetCache(k, null);
        }

        public static void Add(Planet planet, Stroke s)
        {
            if (planet == null || s == null || s.theta == null || s.theta.Length == 0) return;

            ComputeSpan(s);

            string k = Key(planet);
            if (!store.TryGetValue(k, out var list))
            {
                list = new List<Stroke>();
                store[k] = list;
            }
            list.Add(s);
            Bump(planet);
        }

        // 求笔画的角向跨度：排序后找最大空隙，剩下的那段圆弧即包围盒（可跨越 ±π）。
        // 拖拽中的 pending 笔画也必须算 —— 不算子包围盒就是 (0,0)，
        // Sample 里的快速剔除会退化成"永不剔除"，拖拽时每个采样角都要遍历全部笔画点。
        public static void ComputeSpan(Stroke s)
        {
            int n = s.theta.Length;
            var arr = new double[n];
            double rMin = double.MaxValue;
            for (int i = 0; i < n; i++)
            {
                double t = s.theta[i] % (2.0 * Math.PI);
                if (t < 0) t += 2.0 * Math.PI;
                arr[i] = t;
                if (s.radius[i] < rMin) rMin = s.radius[i];
            }
            s.refRadius = (rMin < double.MaxValue) ? rMin : 1.0;

            // 归一化角排序 + 平行半径数组（Sample 的二分窗口用）。
            // Array.Sort(keys, items) 按 keys 升序重排 items。
            var order = new int[n];
            for (int i = 0; i < n; i++) order[i] = i;
            Array.Sort(arr, order);
            s.thetaSorted = arr;            // arr 本来就是新分配的副本，直接留着
            s.radiusSorted = new double[n];
            for (int i = 0; i < n; i++) s.radiusSorted[i] = s.radius[order[i]];
            double maxGap = 0;
            int gapIdx = 0;
            for (int i = 0; i < n; i++)
            {
                double a = arr[i];
                double b = (i + 1 < n) ? arr[i + 1] : arr[0] + 2.0 * Math.PI;
                double g = b - a;
                if (g > maxGap) { maxGap = g; gapIdx = i; }
            }

            double start = arr[(gapIdx + 1) % n];
            double span = 2.0 * Math.PI - maxGap;
            double mid = start + span * 0.5;
            mid %= 2.0 * Math.PI;
            if (mid > Math.PI) mid -= 2.0 * Math.PI;

            s.thetaMid = mid;
            s.thetaHalf = Math.Min(Math.PI, span * 0.5 + 1e-6);
        }

        public static List<Stroke> Get(Planet planet)
        {
            if (planet == null) return null;
            store.TryGetValue(Key(planet), out var list);
            return list;
        }

        public static int Count(Planet planet) => Get(planet)?.Count ?? 0;

        // 含待提交笔画（拖拽中也要能出效果）
        public static int ActiveCount(Planet planet) => ActiveList(planet)?.Count ?? 0;

        public static bool IsSeeded(Planet planet) => planet != null && seeded.Contains(Key(planet));

        public static void MarkSeeded(Planet planet)
        {
            if (planet != null) seeded.Add(Key(planet));
        }

        public static void SetPending(Planet planet, Stroke s)
        {
            if (planet == null) return;
            if (s == null) pending.Remove(Key(planet));
            else
            {
                ComputeSpan(s);
                pending[Key(planet)] = s;
            }
            Bump(planet);
        }

        public static Stroke GetPending(Planet planet)
        {
            if (planet == null) return null;
            pending.TryGetValue(Key(planet), out var s);
            return s;
        }

        public static void ClearPending(Planet planet)
        {
            if (planet == null) return;
            pending.Remove(Key(planet));
            Bump(planet);
        }

        // 持久笔画 + 待提交笔画（待提交的放最后）。无 pending 时直接返回持久列表，不额外分配。
        public static List<Stroke> ActiveList(Planet planet)
        {
            var list = Get(planet);
            var p = GetPending(planet);
            if (p == null) return list;
            if (list == null || list.Count == 0) return new List<Stroke> { p };

            var merged = new List<Stroke>(list.Count + 1);
            merged.AddRange(list);
            merged.Add(p);
            return merged;
        }

        public static double AngleDiff(double x, double y)
        {
            double d = x - y;
            while (d > Math.PI) d -= 2.0 * Math.PI;
            while (d < -Math.PI) d += 2.0 * Math.PI;
            return d;
        }

        // 采样 θ 方向的空腔径向区间【集合】。无空腔返回 false。
        //
        // 必须是多个：画闭合圈时，O 射出的射线会穿过管壁两次（进 + 出），
        // 得到两个独立区间。若像早先那样取 min/max 合并成一个，
        // 夹在中间的悬空岛就会被当成空腔一起挖掉。
        static readonly List<Span> rawSpans = new List<Span>();

        // ---------- 实验 A：按角度缓存「未截断的合并区间」 ----------
        // 同一角度的采样只取决于笔画集；rSurf 只在最后一步截断，所以缓存里存
        // 【未截断】的合并区间，地形/高度变化不会让它失效。
        // 区间并集满足交换律+结合律：merge(旧笔画并集 ∪ 新笔画raw)
        // 与 merge(全部raw) 逐段相同，所以增量路径与全量路径等价（cacheVerify 实测）。
        sealed class SampleCacheEntry
        {
            public int baseCount;   // spans 覆盖当前持久笔画的前 baseCount 条
            public Span[] spans;    // 已合并、未截断；空数组 = 该角无空腔
        }

        static readonly Span[] noSpans = new Span[0];
        static Dictionary<double, SampleCacheEntry> sampleCache;
        static string sampleCachePlanet;
        static Stroke[] sampleTrail = new Stroke[0];   // 缓存基准笔画快照（只追加）
        static bool cachedSmoothTube;
        static double cachedTubeHalf;

        // 供实测观察命中情况
        public static int CacheHits;
        public static int CacheMisses;
        public static int CacheResets;

        static void ResetCache(string planetKey, List<Stroke> persistent)
        {
            sampleCache = new Dictionary<double, SampleCacheEntry>();
            sampleCachePlanet = planetKey;
            int n = persistent == null ? 0 : persistent.Count;
            var trail = new Stroke[n];
            if (persistent != null) for (int i = 0; i < n; i++) trail[i] = persistent[i];
            sampleTrail = trail;
            cachedSmoothTube = CaveConfig.smoothTube;
            cachedTubeHalf = CaveConfig.tubeHalfThickness;
            CacheResets++;
        }

        // 缓存只在「无 pending + 笔画集纯追加」时启用。pending 每帧会被替换，
        // 混进基准会让老结果指向新笔画对象；干脆让带 pending 的调用走全量。
        static bool TryCache(Planet planet, List<Stroke> list,
            out Dictionary<double, SampleCacheEntry> cache, out int persistentCount)
        {
            cache = null;
            persistentCount = 0;
            if (!CaveConfig.sampleCacheEnabled || planet == null || list == null) return false;

            var persistent = Get(planet);
            int pc = persistent == null ? 0 : persistent.Count;
            if (list.Count != pc) return false;
            for (int i = 0; i < pc; i++)
                if (!ReferenceEquals(list[i], persistent[i])) return false;

            string pk = Key(planet);
            bool configSame = cachedSmoothTube == CaveConfig.smoothTube
                           && cachedTubeHalf == CaveConfig.tubeHalfThickness;
            if (sampleCache == null || sampleCachePlanet != pk || !configSame)
                ResetCache(pk, persistent);
            else
            {
                if (sampleTrail.Length > pc) ResetCache(pk, persistent);
                else
                {
                    for (int i = 0; i < sampleTrail.Length; i++)
                        if (!ReferenceEquals(sampleTrail[i], persistent[i])) { ResetCache(pk, persistent); break; }
                }
            }

            // 新提交笔画追加进 trail；老条目的 baseCount 仍是 trail 的前缀，照常有效。
            if (sampleTrail.Length < pc)
            {
                var trail = new Stroke[pc];
                Array.Copy(sampleTrail, trail, sampleTrail.Length);
                for (int i = sampleTrail.Length; i < pc; i++) trail[i] = persistent[i];
                sampleTrail = trail;
            }

            cache = sampleCache;
            persistentCount = pc;
            return true;
        }

        public static bool Sample(Planet planet, double theta, double rSurf, List<Span> result)
        {
            return Sample(planet, ActiveList(planet), theta, rSurf, result);
        }

        static readonly List<Span> verifyBuf = new List<Span>();
        static int verifyWarned;

        // 热路径重载：一次重建要采样成百上千个角度，若每个角度都调一次 ActiveList，
        // 拖拽期间（有 pending）就会分配成百上千个临时 List。由调用方取一次传进来。
        public static bool Sample(Planet planet, List<Stroke> list, double theta, double rSurf, List<Span> result)
        {
            if (result == null) return false;

            bool verify = CaveConfig.cacheVerify;
            if (verify) SampleFull(list, theta, rSurf, verifyBuf);

            bool ok;
            if (TryCache(planet, list, out var cache, out int persistentCount))
            {
                if (cache.TryGetValue(theta, out var entry))
                    ok = SampleHit(list, theta, rSurf, result, entry, persistentCount);
                else
                    ok = SampleMiss(list, theta, rSurf, result, cache, persistentCount);
            }
            else
            {
                ok = SampleFull(list, theta, rSurf, result);
            }

            if (verify && !SameSpans(result, verifyBuf))
            {
                WarnMismatch(theta, result, verifyBuf);
                // 校验期以全量结果为准，宁可慢也不让实验代码改坏洞穴
                result.Clear();
                result.AddRange(verifyBuf);
                ok = verifyBuf.Count > 0;
            }
            return ok;
        }

        // 原始全量路径（回退开关 + cacheVerify 参照）。逻辑与实验前逐字一致。
        // 多区间合并顺序保持不变，闭合圈的悬空岛不会被并成一个区间。
        static bool SampleFull(List<Stroke> list, double theta, double rSurf, List<Span> result)
        {
            result.Clear();
            if (list == null || list.Count == 0) return false;

            rawSpans.Clear();
            CollectRaw(list, 0, theta);
            if (rawSpans.Count == 0) return false;

            rawSpans.Sort(CompareByA);

            double ca = rawSpans[0].a, cb = rawSpans[0].b;
            for (int i = 1; i < rawSpans.Count; i++)
            {
                if (rawSpans[i].a <= cb)
                {
                    if (rawSpans[i].b > cb) cb = rawSpans[i].b;
                }
                else
                {
                    AddClamped(result, ca, cb, rSurf);
                    ca = rawSpans[i].a;
                    cb = rawSpans[i].b;
                }
            }
            AddClamped(result, ca, cb, rSurf);

            return result.Count > 0;
        }

        // 收集 [startIndex..] 内所有笔画在该角度的径向覆盖 —— 原 Sample 内层循环原样搬出。
        static void CollectRaw(List<Stroke> list, int startIndex, double theta)
        {
            for (int s = startIndex; s < list.Count; s++)
            {
                Stroke st = list[s];
                if (st == null || st.theta == null || st.theta.Length == 0) continue;
                double t = st.halfThickness > 0 ? st.halfThickness : CaveConfig.tubeHalfThickness;

                // 角向包围盒快速剔除（余量 = 管半厚度换算成的角度）
                double slack = (st.refRadius > 0) ? (t / st.refRadius) : Math.PI;
                if (Math.Abs(AngleDiff(theta, st.thetaMid)) > st.thetaHalf + slack) continue;

                // 二分窗口：圆管模型下只有 |Δθ| ≤ asin(t/r) 的点才可能命中。
                // refRadius 是全笔画最小半径 → 窗口最保守，结果与全量扫描完全一致。
                double[] th = st.thetaSorted;
                double[] rr = st.radiusSorted;

                if (th == null || th.Length != st.theta.Length)
                {
                    th = st.theta; rr = st.radius;
                    for (int i = 0; i < th.Length; i++) EmitSpan(rr[i], th[i], t, theta);
                    continue;
                }

                double dMax = (st.refRadius > 0)
                    ? Math.Asin(Math.Min(1.0, t / st.refRadius))
                    : Math.PI;

                if (dMax >= Math.PI)
                {
                    for (int i = 0; i < th.Length; i++) EmitSpan(rr[i], th[i], t, theta);
                    continue;
                }

                double tn = theta % TAU;
                if (tn < 0) tn += TAU;
                double lo = tn - dMax, hi = tn + dMax;

                if (lo < 0)
                {
                    EmitRange(st, lo + TAU, TAU, t, theta);
                    EmitRange(st, 0.0, hi, t, theta);
                }
                else if (hi >= TAU)
                {
                    EmitRange(st, lo, TAU, t, theta);
                    EmitRange(st, 0.0, hi - TAU, t, theta);
                }
                else
                {
                    EmitRange(st, lo, hi, t, theta);
                }
            }
        }

        // 合并缓冲：rawSpans → 未截断区间集合，复用数组避免每角分配。
        static Span[] mergeBuf = new Span[16];

        static Span[] MergeRaw(out int count)
        {
            count = 0;
            if (rawSpans.Count == 0) return mergeBuf;
            if (mergeBuf.Length < rawSpans.Count)
                mergeBuf = new Span[Math.Max(rawSpans.Count, mergeBuf.Length * 2)];

            rawSpans.Sort(CompareByA);
            double ca = rawSpans[0].a, cb = rawSpans[0].b;
            for (int i = 1; i < rawSpans.Count; i++)
            {
                if (rawSpans[i].a <= cb)
                {
                    if (rawSpans[i].b > cb) cb = rawSpans[i].b;
                }
                else
                {
                    mergeBuf[count++] = new Span { a = ca, b = cb };
                    ca = rawSpans[i].a;
                    cb = rawSpans[i].b;
                }
            }
            mergeBuf[count++] = new Span { a = ca, b = cb };
            return mergeBuf;
        }

        static bool ClampMerged(List<Span> result, Span[] merged, int count, double rSurf)
        {
            result.Clear();
            for (int i = 0; i < count; i++) AddClamped(result, merged[i].a, merged[i].b, rSurf);
            return result.Count > 0;
        }

        static Span[] CopySpans(Span[] src, int count)
        {
            if (count == 0) return noSpans;
            var dst = new Span[count];
            Array.Copy(src, dst, count);
            return dst;
        }

        // 命中：只重算新增笔画，其余区间从缓存取；顺手把该角升级到最新笔画集。
        static bool SampleHit(List<Stroke> list, double theta, double rSurf, List<Span> result,
            SampleCacheEntry entry, int persistentCount)
        {
            rawSpans.Clear();
            CollectRaw(list, entry.baseCount, theta);
            var cached = entry.spans;
            if (cached != null)
                for (int i = 0; i < cached.Length; i++) rawSpans.Add(cached[i]);
            CacheHits++;

            if (rawSpans.Count == 0) { result.Clear(); return false; }
            var merged = MergeRaw(out int count);
            bool ok = ClampMerged(result, merged, count, rSurf);

            if (persistentCount > entry.baseCount)
            {
                entry.spans = CopySpans(merged, count);
                entry.baseCount = persistentCount;
            }
            return ok;
        }

        // 未命中：全量算一次并把该角按当前笔画集存进缓存。
        static bool SampleMiss(List<Stroke> list, double theta, double rSurf, List<Span> result,
            Dictionary<double, SampleCacheEntry> cache, int persistentCount)
        {
            rawSpans.Clear();
            CollectRaw(list, 0, theta);
            CacheMisses++;

            var merged = MergeRaw(out int count);
            bool ok = ClampMerged(result, merged, count, rSurf);

            if (cache.Count >= CaveConfig.sampleCacheMaxEntries)
            {
                cache.Clear();
                CacheResets++;
            }
            cache[theta] = new SampleCacheEntry
            {
                baseCount = persistentCount,
                spans = CopySpans(merged, count)
            };
            return ok;
        }

        // ---------- cacheVerify 对照 ----------
        static bool SameSpans(List<Span> a, List<Span> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
                if (Math.Abs(a[i].a - b[i].a) > 1e-6 || Math.Abs(a[i].b - b[i].b) > 1e-6)
                    return false;
            return true;
        }

        static void WarnMismatch(double theta, List<Span> opt, List<Span> full)
        {
            if (verifyWarned >= 20)
            {
                if (verifyWarned == 20)
                    CaveLog.Warn("[cacheVerify] 差异过多，后续详情省略（已采用全量结果保证正确）");
                verifyWarned++;
                return;
            }
            verifyWarned++;

            var sb = new System.Text.StringBuilder();
            int n = Math.Min(opt.Count, full.Count);
            int shown = 0;
            for (int i = 0; i < n && shown < 3; i++)
            {
                if (Math.Abs(opt[i].a - full[i].a) > 1e-6 || Math.Abs(opt[i].b - full[i].b) > 1e-6)
                {
                    sb.Append($" #{i}: 缓存[{opt[i].a:F6},{opt[i].b:F6}] 全量[{full[i].a:F6},{full[i].b:F6}]");
                    shown++;
                }
            }
            for (int i = n; i < opt.Count && shown < 3; i++)
            { sb.Append($" #{i}: 缓存[{opt[i].a:F6},{opt[i].b:F6}] 全量[无]"); shown++; }
            for (int i = n; i < full.Count && shown < 3; i++)
            { sb.Append($" #{i}: 缓存[无] 全量[{full[i].a:F6},{full[i].b:F6}]"); shown++; }

            CaveLog.Warn($"[cacheVerify] θ={theta:F9} 区间数 缓存={opt.Count} 全量={full.Count}{sb}");
        }

        static int CompareByA(Span x, Span y)
        {
            return x.a.CompareTo(y.a);
        }

        const double TAU = 2.0 * Math.PI;

        // 单个笔画点在该角度上的径向覆盖（方框模型 / 圆管模型共用）。
        // 逻辑与拆出来之前逐字一致 —— 窗口只是筛点，不改几何。
        static void EmitSpan(double r, double th, double t, double theta)
        {
            if (!CaveConfig.smoothTube)
            {
                // 旧模型：(弧长, 半径) 平面里的方框 —— 管壁呈楼梯状，仅作对照保留
                double arc = Math.Abs(AngleDiff(th, theta)) * r;
                if (arc > t) return;
                rawSpans.Add(new Span { a = r - t, b = r + t });
                return;
            }

            // 圆管模型：笔画点是球心、t 是半径的圆盘，与 O 射出的射线求交。
            //   点到射线的垂距   perp = r_i·|sin Δθ|
            //   点在射线上的投影 proj = r_i·cos Δθ
            //   交线半宽         w     = √(t² − perp²)
            //   ⇒ 空腔区间 [proj − w, proj + w]
            double dth = AngleDiff(th, theta);
            double perp = Math.Abs(r * Math.Sin(dth));
            if (perp > t) return;

            double proj = r * Math.Cos(dth);
            double q = t * t - perp * perp;
            double w = (q > 0) ? Math.Sqrt(q) : 0.0;
            rawSpans.Add(new Span { a = proj - w, b = proj + w });
        }

        // 把排序数组里落在 [lo, hi]（角度，可能越界 [0,2π)）内的点逐个喂给 EmitSpan
        static void EmitRange(Stroke st, double lo, double hi, double t, double theta)
        {
            if (hi < lo) return;
            var th = st.thetaSorted;
            var rr = st.radiusSorted;
            int a = LowerBound(th, lo);
            int b = UpperBound(th, hi);
            for (int i = a; i < b; i++)
                EmitSpan(rr[i], th[i], t, theta);
        }

        static int LowerBound(double[] arr, double v)
        {
            int lo = 0, hi = arr.Length;
            while (lo < hi) { int mid = (lo + hi) >> 1; if (arr[mid] < v) lo = mid + 1; else hi = mid; }
            return lo;
        }

        static int UpperBound(double[] arr, double v)
        {
            int lo = 0, hi = arr.Length;
            while (lo < hi) { int mid = (lo + hi) >> 1; if (arr[mid] <= v) lo = mid + 1; else hi = mid; }
            return lo;
        }

        // 截断到 [floor, rSurf] 后才入列。
        // 直通地表的竖井顶会顶到 rSurf，于是它上方不再有顶板（红区）—— 与模型一致。
        static void AddClamped(List<Span> result, double a, double b, double rSurf)
        {
            const double floor = 1.0;              // 别挖穿到圆心
            double lo = Math.Max(a, floor);
            double hi = Math.Min(b, rSurf);
            if (hi > lo) result.Add(new Span { a = lo, b = hi });
        }
    }
}
