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
            store.Remove(Key(planet));
            seeded.Remove(Key(planet));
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

        public static bool Sample(Planet planet, double theta, double rSurf, List<Span> result)
        {
            return Sample(planet, ActiveList(planet), theta, rSurf, result);
        }

        // 热路径重载：一次重建要采样成百上千个角度，若每个角度都调一次 ActiveList，
        // 拖拽期间（有 pending）就会分配成百上千个临时 List。由调用方取一次传进来。
        public static bool Sample(Planet planet, List<Stroke> list, double theta, double rSurf, List<Span> result)
        {
            if (result == null) return false;
            result.Clear();

            if (list == null || list.Count == 0) return false;

            // 先收集所有笔画点在该角度上的径向覆盖 [r-t, r+t]
            rawSpans.Clear();

            for (int s = 0; s < list.Count; s++)
            {
                Stroke st = list[s];
                double t = st.halfThickness > 0 ? st.halfThickness : CaveConfig.tubeHalfThickness;

                // 角向包围盒快速剔除（余量 = 管半厚度换算成的角度）
                double slack = (st.refRadius > 0) ? (t / st.refRadius) : Math.PI;
                if (Math.Abs(AngleDiff(theta, st.thetaMid)) > st.thetaHalf + slack) continue;

                // 二分窗口：圆管模型下只有 |Δθ| ≤ asin(t/r) 的点才可能命中。
                // refRadius 是全笔画最小半径 → 用它算出的窗口最大（最保守），
                // 窗口外的点本来也会被 perp > t 剔除，结果与全量扫描完全一致。
                // 长笔画 × 上千采样角时，内层循环从 O(点数) 降到 O(log 点数 + 命中数)。
                double[] th = st.thetaSorted;
                double[] rr = st.radiusSorted;

                if (th == null || th.Length != st.theta.Length)
                {
                    // 兜底：没排过序的手工构造笔画，退回全量扫描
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

            if (rawSpans.Count == 0) return false;

            // 按内边界排序后合并重叠 → 得到若干个互不相交的空腔区间。
            // 这一步是「悬空岛不被削掉」的关键：闭合圈会产生 2 个区间，
            // 它们【不能】被合并，否则中间的岛就没了。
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
