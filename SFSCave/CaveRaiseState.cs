using System;
using System.Collections.Generic;
using SFS.World;
using SFS.WorldBase;
using CaveGeom;

namespace SFSCave
{
    // 角度桶场：抬高 = 每角度一个抬升高度，1048576 桶（R=315km 时约 1.9m/桶），相邻桶线性插值抹平台阶。
    //   语义：笔刷悬空高度 = 抬升高度（可负 = 下降）；落点角度就是抬升中心；
    //   覆盖式：桶场一直写为笔刷当前值，后笔覆盖先笔（含 0 覆盖 = 抹平回原生）。
    //     反复涂同一位置稳定；下降笔能压过之前的抬高笔。
    //
    //   桶场是 elevation stroke 的【物化视图】：stroke 点存"抬起后位置"（rad = 原生地表 + 抬升），
    //   加载 / 撤销 / 重做 / 收笔时从 stroke 全量重放重建桶场（后笔覆盖先笔，按 stroke 顺序）。
    //   存档是 elev_<name>.txt stroke 格式，字节不变、旧存档兼容。
    //
    //   按 planet.codeName 分桶：多星球互不干扰。
    //   fieldVersion 供 CaveElevationMesh 做 O(1) 脏检查——场没变就跳过整块 mesh 遍历。
    static class CaveRaiseState
    {
        public const int BUCKETS = 1048576;          // 2^20
        public const double TAU = Math.PI * 2.0;
        public const double maxLift = 3000.0;        // 悬空高度上限（米）

        sealed class Field
        {
            public readonly double[] buckets = new double[BUCKETS];
            public bool active;
            public int version;
            public double max;
        }

        static readonly Dictionary<string, Field> fields = new Dictionary<string, Field>();
        static string Key(Planet p) { return p == null ? "_" : (p.codeName ?? p.Radius.ToString("R")); }
        static Field Get(Planet p)
        {
            var k = Key(p);
            if (!fields.TryGetValue(k, out var f)) { f = new Field(); fields[k] = f; }
            return f;
        }

        public static double MetersPerBucket(Planet p)
        {
            double r = p != null ? p.Radius : 315000.0;
            return TAU * r / BUCKETS;
        }

        static int BucketOf(double ang)
        {
            double a = ang % TAU; if (a < 0) a += TAU;
            int b = (int)(a / TAU * BUCKETS);
            if (b < 0) b = 0; if (b >= BUCKETS) b = BUCKETS - 1;
            return b;
        }

        // 相邻桶线性插值查询，抹平桶边界突变。
        public static double SampleField(Planet p, double ang)
        {
            var f = Get(p);
            if (!f.active) return 0;
            double a = ang % TAU; if (a < 0) a += TAU;
            double pos = a / TAU * BUCKETS;
            int i0 = (int)pos;
            double frac = pos - i0;
            int b0 = i0 % BUCKETS;
            int b1 = (i0 + 1) % BUCKETS;
            return f.buckets[b0] * (1.0 - frac) + f.buckets[b1] * frac;
        }

        public static bool IsActive(Planet p) { return Get(p).active; }
        public static int Version(Planet p) { return Get(p).version; }
        public static double MaxField(Planet p) { return Get(p).max; }

        // 覆盖式语义：桶场一直写为笔刷当前值（笔刷放哪地表就到哪）。
        //   连续扫掠保证轨迹连续，无需高斯横向扩散；覆盖式与高斯不兼容
        //   （后笔的高斯边缘≈0 会把先笔中心值抹掉）。
        static void SetBucket(Field f, int b, double v)
        {
            if (double.IsNaN(v)) return;
            f.buckets[b] = v; // 直接覆盖：0 也写（下降笔可把之前抬高抹平回原生）
            f.active = true;
            double a = Math.Abs(v);
            if (a > f.max) f.max = a;
        }

        // 兼容旧调用：只覆盖中心桶（不用高斯，语义=笔刷中心角度的目标高度）。
        public static void ApplyRaise(Planet p, double centerAng, double lift, double hw = 0)
        {
            if (p == null || double.IsNaN(lift)) return;
            if (lift > maxLift) lift = maxLift;
            if (lift < -maxLift) lift = -maxLift;
            var f = Get(p);
            SetBucket(f, BucketOf(centerAng), lift);
            f.version++;
        }

        public static void Clear(Planet p)
        {
            var f = Get(p);
            Array.Clear(f.buckets, 0, BUCKETS);
            f.active = false; f.max = 0; f.version++;
        }

        // 从 elevation strokes 全量重放重建桶场（存档加载 / 撤销 / 重做 / 收笔共用）。
        // 点存"抬起后位置"：lift = rad - 纯原生地表半径（旁路 P7/桶场，避免重建自污染）。
        // 沿相邻笔点横向铺开保证轨迹连续，避免大笔刷下笔点间距过疏导致峰间塌陷成尖刺。
        public static void RebuildFromStrokes(Planet p, List<Stroke> strokes)
        {
            if (p == null) return;
            CaveBuilder.PrepareSurfacePublic(p); // 确保 nativeHeight 闭包指向该星球原生地表
            var f = Get(p);
            Array.Clear(f.buckets, 0, BUCKETS);
            f.active = false; f.max = 0;
            if (strokes != null)
            {
                foreach (var s in strokes)
                {
                    if (s == null || s.points == null || s.points.Count == 0) continue;
                    double strokeHw = s.HalfThickness > 0 ? s.HalfThickness : Config.halfThickness;

                    // 覆盖式：笔刷扫过的角度桶直接写为笔刷目标高度（lift），
                    //   后笔覆盖先笔，反复涂同一位置结果稳定；下降笔能压过之前的抬高笔。
                    //   每个笔点沿角度横向铺开 hw/R 弧度（笔刷有宽度，拖出一条带），
                    //   相邻笔点带重叠自然连成连续脊，不依赖补点密度。
                    double hwAngle = strokeHw / p.Radius;            // 笔刷半宽对应的角度
                    int hwBuckets = Math.Max(1, (int)Math.Ceiling(hwAngle / TAU * BUCKETS));
                    for (int i = 0; i < s.points.Count; i++)
                    {
                        var pt = s.points[i];
                        double ang = Math.Atan2(pt.y, pt.x);
                        double rad = Math.Sqrt(pt.x * pt.x + pt.y * pt.y);
                        // 必须用纯原生地表反算 lift：Rsurf 含桶场抬升，重建中会被前面点污染（递归）。
                        //   NativeSurfaceRadius 走 nativeHeight 闭包（旁路 P7/桶场），恒为原生。
                        double lift = rad - CaveBuilder.NativeSurfaceRadius(p, ang);
                        if (double.IsNaN(lift)) lift = 0;
                        if (lift > maxLift) lift = maxLift;
                        if (lift < -maxLift) lift = -maxLift;
                        // 覆盖式：lift=0 也照写（抹平回原生）。不能 continue——否则贴地笔
                        //   无法把之前的抬高抹平，"下降/抹平"体验会卡住。

                        // 平顶横铺 [ang-hwAngle, ang+hwAngle]：笔刷圆盘覆盖的角度全写该笔目标高度。
                        int cb = BucketOf(ang);
                        for (int d = -hwBuckets; d <= hwBuckets; d++)
                        {
                            int bb = ((cb + d) % BUCKETS + BUCKETS) % BUCKETS;
                            SetBucket(f, bb, lift);
                        }
                    }
                }
            }
            f.version++;
        }
    }
}
