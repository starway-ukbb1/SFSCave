using System;
using System.Collections.Generic;

namespace VoxelCave
{
    // v0.11.60 北纬30°专属地形数据 (山/正地形)
    // ------------------------------------
    // 洞穴系统只能"挖"(负地形), 生成不了山; 北纬30°的招牌地形(高原/山脉/盆地/
    // 沙丘/地堑)全是正负起伏, 必须注入专属地形数据:
    //   Harmony Postfix 挂 TerrainSampler.GetTerrainSamples (高度场唯一真源:
    //   GetTerrainHeightAtAngle / GetTerrainPoints / 原生碰撞全走它) ->
    //   返回的高度数组逐角度加 OffsetAt(angle). 山 = 视觉mesh + 原生碰撞 +
    //   洞穴基准全链路一致, 零漂移. 与 CaveSystem 共用同一北纬30°角度序列,
    //   正负地形叠加. 生效方式: 新 chunk 重采样自动带山; 已存在 chunk 需移动
    //   镜头或重启触发重建.
    public static class TerrainGen
    {
        public static bool Active = false;

        enum FeatType { Plateau, Ridge, Basin, Dune }

        struct Feat
        {
            public double a0, a1;      // 角度范围 (rad, 归一化 [0,2pi))
            public FeatType type;
            public double baseM;      // 平均海拔偏移 (m)
            public double ampM;       // 起伏幅度 (m)
            public double freq;       // 起伏频率 (周期数 across 2pi)
        }

        static readonly List<Feat> sFeats = new List<Feat>();

        // 平滑边缘过渡宽度 (rad ~ 1.5 deg) -- 与原生地形衔接, 避免悬崖
        const double EDGE_RAD = 1.5 * Math.PI / 180.0;

        public static void Clear()
        {
            sFeats.Clear();
            Active = false;
        }

        // 生成: 与 CaveSystem.Generate 同一角度序列 (entranceDeg 起 ~75°)
        public static void Generate(double entranceDeg)
        {
            sFeats.Clear();
            double e = entranceDeg * Math.PI / 180.0;
            double d2r = Math.PI / 180.0;

            void Add(double fromDeg, double toDeg, FeatType type, double baseM, double ampM, double freq)
            {
                double a0 = NormRad(e + fromDeg * d2r);
                double a1 = NormRad(e + toDeg * d2r);
                if (a0 <= a1)
                    sFeats.Add(new Feat { a0 = a0, a1 = a1, type = type, baseM = baseM, ampM = ampM, freq = freq });
                else
                {
                    sFeats.Add(new Feat { a0 = a0, a1 = Math.PI * 2.0, type = type, baseM = baseM, ampM = ampM, freq = freq });
                    sFeats.Add(new Feat { a0 = 0.0, a1 = a1, type = type, baseM = baseM, ampM = ampM, freq = freq });
                }
            }

            double deg = 0;
            // 1) 青藏高原/喜马拉雅: 抬升台地 + 褶皱山脉锯齿
            Add(deg, deg + 4.0, FeatType.Plateau, 2200, 150, 2.0);   // 喜马拉雅高台
            Add(deg + 4.0, deg + 9.0, FeatType.Ridge, 1800, 1400, 9.0);  // 褶皱山脉
            Add(deg + 9.0, deg + 12.0, FeatType.Plateau, 1500, 120, 2.0); // 青藏高原
            deg += 12.0;
            // 2) 四川盆地: 构造凹陷
            Add(deg, deg + 8.0, FeatType.Basin, -450, 150, 1.0);
            deg += 8.0;
            // 3) 长江中下游平原: 缓平原
            Add(deg, deg + 9.0, FeatType.Dune, 100, 60, 2.0);
            deg += 9.0;
            // 4) 恩施喀斯特: 起伏山地 (配洞穴系统)
            Add(deg, deg + 14.0, FeatType.Ridge, 700, 550, 7.0);
            deg += 14.0;
            // 5) 撒哈拉: 平缓沙丘
            Add(deg, deg + 6.0, FeatType.Dune, 120, 90, 3.0);
            deg += 6.0;
            // 6) 死海裂谷: 地堑
            Add(deg, deg + 4.0, FeatType.Basin, -380, 100, 1.0);
            // 之后过渡回原生 (OffsetAt 返回 0)

            Active = true;
        }

        // 专属地形高度偏移 (m), 带外/未激活返回 0
        public static double OffsetAt(double angleRad)
        {
            if (!Active) return 0.0;
            angleRad = NormRad(angleRad);
            for (int i = 0; i < sFeats.Count; i++)
            {
                var f = sFeats[i];
                if (angleRad < f.a0 - 1e-9 || angleRad > f.a1 + 1e-9) continue;
                // 边缘淡入淡出 (smoothstep over EDGE_RAD)
                double fade = 1.0;
                double d0 = angleRad - f.a0;
                double d1 = f.a1 - angleRad;
                if (d0 < EDGE_RAD) fade *= Smooth01(d0 / EDGE_RAD);
                if (d1 < EDGE_RAD) fade *= Smooth01(d1 / EDGE_RAD);
                if (fade <= 1e-4) continue;
                switch (f.type)
                {
                    case FeatType.Plateau:
                        return fade * (f.baseM + f.ampM * (Hash01(angleRad) - 0.5) * 2.0);
                    case FeatType.Ridge:
                        {
                            double x = angleRad * f.freq;
                            double ridge = 0.6 * Math.Abs(Math.Sin(x)) + 0.4 * Math.Abs(Math.Sin(x * 2.7 + 1.3));
                            return fade * (f.baseM + f.ampM * ridge);
                        }
                    case FeatType.Basin:
                        {
                            // 中心最深, 边缘抬回 0 (碗形) -- 盆地是"低于周边"的凹陷
                            double c = (f.a0 + f.a1) * 0.5;
                            double half = (f.a1 - f.a0) * 0.5;
                            double t = Math.Abs(angleRad - c) / Math.Max(half, 1e-6);
                            double bowl = (1.0 - t * t);              // 1 center .. 0 rim
                            return fade * (f.baseM * bowl + f.ampM * (Hash01(angleRad) - 0.5) * 2.0 * bowl);
                        }
                    default: // Dune
                        {
                            double x = angleRad * f.freq;
                            double dune = 0.5 + 0.5 * Math.Sin(x);
                            return fade * (f.baseM + f.ampM * dune);
                        }
                }
            }
            return 0.0;
        }

        static double Smooth01(double t)
        {
            t = Math.Max(0.0, Math.Min(1.0, t));
            return t * t * (3.0 - 2.0 * t);
        }

        // 确定性伪噪声 [0,1)
        static double Hash01(double a)
        {
            long bits = BitConverter.DoubleToInt64Bits(a);
            long h = (bits * 374761393 + 668265263) & 0x7fffffff;
            h = (h ^ (h >> 13)) * 1274126177 & 0x7fffffff;
            return (h % 100000) / 100000.0;
        }

        static double NormRad(double a)
        {
            a = a % (Math.PI * 2.0);
            if (a < 0) a += Math.PI * 2.0;
            return a;
        }
    }
}
