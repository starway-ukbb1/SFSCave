using System;
using System.Collections.Generic;
using SFS.World;
using SFS.WorldBase;
using CaveGeom;

namespace SFSCave
{
    // 角度桶场：抬高 = 每角度一个抬升高度，1048576 桶（R=315km 时约 1.9m/桶），相邻桶线性插值抹平台阶。
    //   语义：笔刷悬空高度 = 抬升高度（可负 = 下降）；落点角度就是抬升中心。
    //   横截面：每个笔点在 [ang-hwAngle, ang+hwAngle] 内全域写同一 lift（平顶）。
    //   幂等合并（并集语义）：抬高写正分量取 max、下降写负分量取 min，最终 lift=正+负。
    //     → 后笔边缘(≈0)不抹掉先笔中心；反复涂稳定；顺序无关；下降笔能压过/抹平之前抬高。
    //
    //   桶场是 elevation stroke 的【物化视图】：stroke 点存"抬起后位置"（rad = 原生地表 + 抬升），
    //   加载 / 撤销 / 重做 / 收笔时从 stroke 全量重放重建桶场（幂等，与顺序无关）。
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
            public readonly double[] pos = new double[BUCKETS]; // 抬高分量 ≥0（max 合并）
            public readonly double[] neg = new double[BUCKETS]; // 下降分量 ≤0（min 合并）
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

        // 相邻桶线性插值查询，抹平桶边界突变。最终 lift = 抬高分量 + 下降分量。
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
            double pv = f.pos[b0] * (1.0 - frac) + f.pos[b1] * frac;
            double nv = f.neg[b0] * (1.0 - frac) + f.neg[b1] * frac;
            return pv + nv;
        }

        public static bool IsActive(Planet p) { return Get(p).active; }
        public static int Version(Planet p) { return Get(p).version; }
        public static double MaxField(Planet p) { return Get(p).max; }

        // 幂等合并：抬高取 max、下降取 min（各自幂等、顺序无关）。
        //   v==0（贴地笔）直接清零两个分量 → 抹平回原生。
        static void SetBucketLift(Field f, int b, double v)
        {
            if (double.IsNaN(v)) return;
            f.active = true;
            if (v > 0)
            {
                if (v > f.pos[b]) f.pos[b] = v;
                f.neg[b] = 0; // 抬高笔同时清掉该桶的下降分量（后笔覆盖式抹平下降）
            }
            else if (v < 0)
            {
                if (v < f.neg[b]) f.neg[b] = v;
                f.pos[b] = 0; // 下降笔同时清掉该桶的抬高分量
            }
            else { f.pos[b] = 0; f.neg[b] = 0; } // lift=0：抹平回原生
            double a = Math.Abs(v);
            if (a > f.max) f.max = a;
        }

        // 兼容旧调用：只覆盖中心桶（无横向铺展，语义=笔刷中心角度的目标高度）。
        public static void ApplyRaise(Planet p, double centerAng, double lift, double hw = 0)
        {
            if (p == null || double.IsNaN(lift)) return;
            if (lift > maxLift) lift = maxLift;
            if (lift < -maxLift) lift = -maxLift;
            var f = Get(p);
            SetBucketLift(f, BucketOf(centerAng), lift);
            f.version++;
        }

        public static void Clear(Planet p)
        {
            var f = Get(p);
            Array.Clear(f.pos, 0, BUCKETS);
            Array.Clear(f.neg, 0, BUCKETS);
            f.active = false; f.max = 0; f.version++;
        }

        // 从 elevation strokes 全量重放重建桶场（存档加载 / 撤销 / 重做 / 收笔共用）。
        // 点存"抬起后位置"：lift = rad - 纯原生地表半径（旁路 P7/桶场，避免重建自污染）。
        // 平顶横铺：每个笔点在 [ang-hwAngle, ang+hwAngle] 内全域写同一 lift，
        //   相邻笔点重叠区取 max(抬高)/min(下降) → 连成连续抬升带，不塌陷。
        public static void RebuildFromStrokes(Planet p, List<Stroke> strokes)
        {
            if (p == null) return;
            CaveBuilder.PrepareSurfacePublic(p); // 确保 nativeHeight 闭包指向该星球原生地表
            var f = Get(p);
            Array.Clear(f.pos, 0, BUCKETS);
            Array.Clear(f.neg, 0, BUCKETS);
            f.active = false; f.max = 0;
            if (strokes != null)
            {
                foreach (var s in strokes)
                {
                    if (s == null || s.points == null || s.points.Count == 0) continue;
                    double strokeHw = s.HalfThickness > 0 ? s.HalfThickness : Config.halfThickness;
                    double hwAngle = strokeHw / p.Radius;            // 笔刷半宽对应的角度
                    int hwBuckets = Math.Max(1, (int)Math.Ceiling(hwAngle / TAU * BUCKETS));
                    for (int i = 0; i < s.points.Count; i++)
                    {
                        var pt = s.points[i];
                        double ang = Math.Atan2(pt.y, pt.x);
                        double rad = Math.Sqrt(pt.x * pt.x + pt.y * pt.y);
                        // 必须用纯原生地表反算 lift（Rsurf 含桶场抬升，重建中会被前面点污染）。
                        double lift = rad - CaveBuilder.NativeSurfaceRadius(p, ang);
                        if (double.IsNaN(lift)) lift = 0;
                        if (lift > maxLift) lift = maxLift;
                        if (lift < -maxLift) lift = -maxLift;

                        // 平顶横铺：笔刷覆盖角度内所有桶写同一 lift（全域同值，无横向衰减）。
                        int cb = BucketOf(ang);
                        for (int d = -hwBuckets; d <= hwBuckets; d++)
                        {
                            int bb = ((cb + d) % BUCKETS + BUCKETS) % BUCKETS;
                            SetBucketLift(f, bb, lift);
                        }
                    }
                }
            }
            f.version++;
        }
    }
}
