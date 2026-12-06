using System;
using SFS.WorldBase;
using UnityEngine;

namespace SFSCave
{
    // 原生 Chunk 构造器的 UV 配方，逐条复刻。
    // 来源：反编译 Assembly-CSharp.dll 的 SFS.World.Terrain.Chunk / TerrainModule.GetTerrainPoints。
    //
    // 为什么必须自己复算：我们是直接改写已建好的 chunk 的 mesh，mesh.Clear() 会把
    // uv/uv2/uv3/uv4/uv5 一并清掉，不复算就是全 0。而这几张 UV 各自管一件事：
    //   uv  —— 地表贴图横向坐标
    //   uv2 —— 行星贴图裁切（每颗星球独有的那张贴图贴在哪）
    //   uv3 —— x=坡度（岩壁/沙地着色）、y=贴图索引（选哪张地表贴图）
    //   uv4/uv5 —— 水线（仅水行星）
    // 少算任何一张，那一块地形的外观就跟周围原生 chunk 对不上。
    //
    // 已修的三个 bug（都是自查出来的，不是猜的）：
    //   1) uv 漏减 num3：u 会涨到几千，float32 精度不够 → 贴图抖动/拉丝。
    //   2) uv2 减了 chunk 偏移：原生是 (本地坐标 + 偏移) = 行星本地坐标，符号搞反
    //      会让 uv2 指向一个完全不同的方向 → 行星贴图彻底错位。
    //   3) uv3 填 0：坡度恒为 0、贴图索引恒为 0 → 整块地形的岩壁着色和贴图选择全错。
    public sealed class CaveTerrainUV
    {
        readonly Planet planet;

        readonly double cd6;            // commonDenominator * 6
        readonly int uOffset;           // 原生 num3：减掉整数，压住 u 的浮点量级
        readonly float cutout;
        readonly float rotCos, rotSin;  // Matrix2x2.Angle(-planetTextureRotation)
        readonly bool dontDistort;
        readonly double radius;

        readonly float slopeDiv;        // 原生 GetTerrainPoints 里的 num3
        readonly double nativeStep;     // 原生相邻顶点的角间距（弧度）

        double[] heights;               // 长度 n+1：本 chunk 采样角 + 一个「下一原生步长」处
        double[] texSamples;            // 长度 n：贴图索引
        double[] sampleTheta;           // 长度 n：与 texSamples 一一对应的采样角（Uv3At 按角度查用）

        public readonly bool hasWater;

        public CaveTerrainUV(Planet planet, double from, double size, int lod)
        {
            this.planet = planet;
            hasWater = planet.data != null && planet.data.hasWater;
            radius = planet.Radius;

            cd6 = planet.commonDenominator * 6.0;

            // 原生：(int)((from + num2*(点數-1)*0.5) * commonDenominator * 6)，num2 = size/(點數-1)
            // 即 (int)((from + size/2) * cd6)。按 chunk 的 from/size 定，重建之间保持一致。
            uOffset = (int)((from + size * 0.5) * cd6);

            var tex = planet.data != null && planet.data.terrain != null
                ? planet.data.terrain.TERRAIN_TEXTURE_DATA : null;

            cutout = (tex != null) ? tex.planetTextureCutout : 0f;

            // Matrix2x2.Angle(a) = { x=(cos a, sin a), y=(-sin a, cos a) }
            // Vector2 * Matrix2x2 展开后 = (cos·x - sin·y, sin·x + cos·y)
            float a = (tex != null ? tex.planetTextureRotation : 0f) * (-(float)Math.PI / 180f);
            rotCos = Mathf.Cos(a);
            rotSin = Mathf.Sin(a);

            dontDistort = planet.DontDistortTextureCutout;

            // 坡度的除数必须用【原生】的顶点间距，不能用我们自己（可能更密）的间距。
            // 否则算出来的坡度值和旁边没被改写的原生 chunk 差一个系数，接缝处会出现
            // 一条明显的明暗分界。
            nativeStep = NativeAngleStep(planet, size, lod);
            slopeDiv = (float)(radius * nativeStep) * 8f;
        }

        static double NativeAngleStep(Planet planet, double size, int lod)
        {
            try
            {
                int maxLod = Math.Max(1, planet.GetMaxLOD());
                int useLod = Math.Min(Math.Max(lod, 0), maxLod);
                double vs = planet.data.terrain.GetVerticeSize(useLod, maxLod);
                if (!(vs > 0)) return size * 2.0 * Math.PI / 100.0;

                int count = Math.Max(2, planet.GetVerticeCount(size, vs));
                return size * 2.0 * Math.PI / (count - 1);
            }
            catch (Exception)
            {
                return size * 2.0 * Math.PI / 100.0;
            }
        }

        // 在采样角末尾追加一个「+ 原生步长」的角，用来算坡度 (h[k] - h[k+1])。
        public double[] ExtendAngles(double[] theta)
        {
            int n = theta.Length;
            var ext = new double[n + 1];
            Array.Copy(theta, ext, n);
            ext[n] = theta[n - 1] + nativeStep;
            return ext;
        }

        public void SetHeights(double[] hExt)
        {
            heights = hExt;
        }

        // 贴图索引（uv3.y）。原生调 TerrainSampler.GetTextureSamples(planet.data, angles)。
        public void SetTextureSamples(double[] theta)
        {
            sampleTheta = theta;   // 记下与 texSamples 一一对应的角度，供 Uv3At 按角度反查
            texSamples = null;
            try
            {
                texSamples = SFS.World.TerrainSampler.GetTextureSamples(planet.data, theta);
            }
            catch (Exception e)
            {
                CaveLog.WarnOnce("取不到 TerrainSampler.GetTextureSamples，uv3.y 退化为 0：" + e.Message);
            }
        }

        // ---- uv：地表贴图横向坐标。圆心顶点单独用 (0,1)（原生是 Vector2.up） ----
        public Vector2 Uv(double theta)
        {
            return new Vector2((float)(theta / (2.0 * Math.PI) * cd6 - uOffset), 0f);
        }

        public static readonly Vector2 CenterUv = new Vector2(0f, 1f);

        // 地形贴图的 v 分量按【绝对半径】取：v = 1 - ρ/R。
        // 原生是从圆心(1)线性插值到外缘(0)，分母是【每个 chunk 自己的洞深】，
        // 洞深一变贴图的径向拉伸就跟着变 —— 洞壁上被拉得忽长忽短，接缝处错开。
        // 改成只跟绝对半径有关后全星球一致；地表处 ρ≈R ⇒ v≈0，与原生一致。
        public float V(double radius)
        {
            if (!CaveConfig.radialTerrainV) return 0f;
            double R = planet.Radius;
            if (R <= 0) return 0f;
            return Mathf.Clamp01((float)(1.0 - radius / R));
        }

        // ---- uv2：行星贴图裁切 ----
        // 原生： (本地坐标 + chunk偏移) 归一化 × 旋转矩阵 × (cutout/2) + 0.5
        //        而 本地坐标 = 行星本地坐标 − chunk偏移，所以括号里就是【行星本地坐标】。
        //        之前写成 行星本地坐标 − 偏移，正好差一个偏移向量，方向整个偏掉。
        public Vector2 Uv2(double theta, double r)
        {
            double px = r * Math.Cos(theta);
            double py = r * Math.Sin(theta);

            float vx, vy;
            if (dontDistort)
            {
                vx = (float)(px / radius);
                vy = (float)(py / radius);
            }
            else
            {
                double len = Math.Sqrt(px * px + py * py);
                if (len < 1e-9) { vx = 0f; vy = 0f; }         // 与 Unity 的零向量 safe-normalize 一致
                else { vx = (float)(px / len); vy = (float)(py / len); }
            }

            float rx = rotCos * vx - rotSin * vy;
            float ry = rotSin * vx + rotCos * vy;
            return new Vector2(rx * cutout * 0.5f + 0.5f, ry * cutout * 0.5f + 0.5f);
        }

        public static readonly Vector2 CenterUv2 = new Vector2(0.5f, 0.5f);

        // ---- uv3：x = 坡度，y = 贴图索引 ----
        public Vector2 Uv3(int k)
        {
            float slope = 0f;
            if (heights != null && k + 1 < heights.Length && Math.Abs(slopeDiv) > 1e-9f)
                slope = (float)((heights[k] - heights[k + 1]) / slopeDiv);

            float tex = 0f;
            if (texSamples != null && k < texSamples.Length)
                tex = (float)texSamples[k];

            return new Vector2(slope, tex);
        }

        // v0.4.53：按【顶点实际角度】取 uv3（贴图索引 + 坡度）。
        //
        // 为什么需要它：自建 path 的顶点来自碰撞采样角 cTheta（colliderSegments=64，
        // 且向两侧各多探一个 seam eps），而 uvC 是按【视觉】采样角（几百点、无 eps）
        // 构造的。两者的 heigths/texSamples 数组长度和角度基准都不一样。
        // 旧代码在 TriangulatePath 里用 NearestTheta(cTheta, th) 求出 k —— 那是
        // cTheta 的下标 —— 却拿它去索引 uvC 的视觉数组，索引整个错位：
        //   uv3.y 取到别处的贴图索引 → 本该是草地的位置采到沙滩贴图 → 地表冒出白块。
        // 这里改成按顶点真实角度在 uvC 自己的 sampleTheta 里找下标，从根上对齐。
        public Vector2 Uv3At(double th)
        {
            int k = NearestIndex(sampleTheta, th);
            return Uv3(k);
        }

        // v0.4.56：按顶点真实角度取采样角下标，供 uv4/uv5（水线）按同一套数组查。
        public int IndexAt(double th)
        {
            return NearestIndex(sampleTheta, th);
        }

        // 在单调递增的 theta 数组里找最接近 th 的下标。
        static int NearestIndex(double[] theta, double th)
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
            return Math.Abs(theta[a] - th) <= Math.Abs(theta[b] - th) ? a : b;
        }

        // ---- uv4 / uv5：水线（仅水行星需要） ----
        public Vector2 Uv4(int k)
        {
            float h = (heights != null && k < heights.Length) ? (float)heights[k] : 0f;
            return new Vector2(h, 0f);
        }

        public Vector2 Uv5(double theta, int k)
        {
            double h = (heights != null && k < heights.Length) ? heights[k] : 0.0;
            double denom = radius - h;
            double v = (Math.Abs(denom) > 1e-9) ? (radius / denom) : 1.0;
            return new Vector2((float)(theta / (2.0 * Math.PI) * 6.0), 1f - (float)v);
        }

        public static readonly Vector2 CenterUv5 = new Vector2(0f, 1f);
    }
}
