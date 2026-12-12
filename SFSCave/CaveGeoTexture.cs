using System;
using SFS.WorldBase;
using UnityEngine;

namespace SFSCave
{
    // 地下分层贴图：地壳 / 地幔 / 地核，程序化生成。
    //
    // 为什么自己生成：原生 TerrainTexture 里只有 planetTexture（星球图）和
    // A/B/C 三张平铺地表贴图，没有任何"地下"专用图。VoxelCave 是另一个 mod 的资源，
    // 我们不该也不该依赖它。所以按行星半径现生成。
    //
    // 尺度：游戏是现实的 1/20。
    //   地球真实半径 6371km → 游戏 318.5km（实测 Earth 315km，吻合）
    // 真实分层占半径比例：地壳 0~0.55%，地幔 0.55%~45.4%，地核 45.4%~100%。
    // 小天体（月球级）基本不分异：壳相对厚得多、核很小甚至没有 —— 所以按半径插值。
    public static class CaveGeoTexture
    {
        public const int Crust = 0;
        public const int Mantle = 1;
        public const int Core = 2;

        public static readonly string[] LayerNames = { "地壳", "地幔", "地核" };

        // 供剖面视图复用分层比例（v0.5.1）
        public static void FractionsPublic(Planet planet, out double crustFrac, out double coreFrac)
            => Fractions(planet, out crustFrac, out coreFrac);

        // 由行星半径（游戏单位，米）算出分层比例。
        // Rreal：折算回真实半径（公里）
        static void Fractions(Planet planet, out double crustFrac, out double coreFrac)
        {
            double Rreal = planet.Radius * 20.0 / 1000.0;

            // 1500km 以下当作不分异小天体；6371km（地球）为分异参考点
            double t = (Rreal - 1500.0) / (6371.0 - 1500.0);
            t = Math.Min(1.0, Math.Max(0.0, t));

            // 小天体：壳占 10%、几乎无核（88% 往里才算核）
            // 类地行星：壳 0.55%、核从 45.4% 开始
            crustFrac = 0.10 - (0.10 - 0.0055) * t;
            coreFrac = 0.88 - (0.88 - 0.4536) * t;
        }

        // 按「距地表深度占半径的比例」判定层。
        // depthFrac = 1 - r/R，0 = 地表，1 = 圆心。
        public static int LayerFor(Planet planet, double radius)
        {
            if (planet == null) return Crust;
            double R = planet.Radius;
            if (!(R > 0)) return Crust;

            double depthFrac = 1.0 - radius / R;
            if (depthFrac < 0) return Crust;

            Fractions(planet, out double crustFrac, out double coreFrac);
            if (depthFrac < crustFrac) return Crust;
            if (depthFrac < coreFrac) return Mantle;
            return Core;
        }

        // 每颗行星每层缓存一张
        static readonly System.Collections.Generic.Dictionary<string, Texture2D> cache =
            new System.Collections.Generic.Dictionary<string, Texture2D>();

        public static Texture2D Get(Planet planet, int layer)
        {
            if (planet == null) return null;

            string key = planet.codeName + "#" + layer;
            if (cache.TryGetValue(key, out var t) && t != null) return t;

            int size = 256; // 移植自旧 mod CaveConfig.geoTextureSize
            if (size < 32) size = 32;

            Texture2D tex = Make(layer, size, planet.codeName.GetHashCode() ^ (layer * 7919), planet);
            tex.name = $"SFSCave.{planet.codeName}.{LayerNames[layer]}";
            tex.wrapMode = TextureWrapMode.Repeat;
            tex.filterMode = FilterMode.Bilinear;
            tex.anisoLevel = 2;
            tex.Apply(false, false);

            cache[key] = tex;
            return tex;
        }

        static Texture2D Make(int layer, int size, int seed, Planet planet)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGB24, false);
            var px = new Color32[size * size];
            var rnd = new System.Random(seed);

            // 本层对应的温度范围：层上下界各取一点（真实地温曲线）
            double Rreal = planet.Radius * 20.0 / 1000.0;
            double sizeFactor = Math.Min(1.0, Rreal / 6371.0);
            Fractions(planet, out double crustFrac, out double coreFrac);

            double dLo, dHi;
            switch (layer)
            {
                case Mantle: dLo = crustFrac; dHi = coreFrac; break;
                case Core: dLo = coreFrac; dHi = 1.0; break;
                default: dLo = 0.0; dHi = crustFrac; break;
            }

            double tempLo = TemperatureAt(dLo, sizeFactor);
            double tempHi = TemperatureAt(dHi, sizeFactor);

            float contrast = layer == Crust ? 1.15f : 0.8f;

            // 值噪声：4 个八度，格点可平铺（wrap）
            float[][] oct0 = Lattice(4, rnd);
            float[][] oct1 = Lattice(8, rnd);
            float[][] oct2 = Lattice(16, rnd);
            float[][] oct3 = Lattice(32, rnd);

            for (int y = 0; y < size; y++)
            {
                float v = (float)y / size;
                for (int x = 0; x < size; x++)
                {
                    float u = (float)x / size;

                    float n = SampleLattice(oct0, u, v) * 0.5f
                            + SampleLattice(oct1, u, v) * 0.25f
                            + SampleLattice(oct2, u, v) * 0.15f
                            + SampleLattice(oct3, u, v) * 0.10f;

                    n = Mathf.Clamp01((n - 0.5f) * contrast + 0.5f);

                    // 温度在本层内随噪声起伏，做出"有些地方更热"的斑驳感
                    double temp = Mathf.Lerp((float)tempLo, (float)tempHi, n);

                    Color rock = RockColor(layer) * (0.7f + 0.6f * n);
                    Color glow = Blackbody(temp);
                    float gs = GlowStrength(temp);

                    Color c = Color.Lerp(rock, glow, gs);

                    px[y * size + x] = new Color32(
                        (byte)(Mathf.Clamp01(c.r) * 255f),
                        (byte)(Mathf.Clamp01(c.g) * 255f),
                        (byte)(Mathf.Clamp01(c.b) * 255f), 255);
                }
            }

            tex.SetPixels32(px);
            return tex;
        }

        // 岩石本色（不发光时）：
        //   地壳  灰褐，玄武岩/花岗岩混合
        //   地幔  深橄榄绿（橄榄岩）—— 但会被辉光盖过
        //   地核  铁镍合金，暗金属灰 —— 同上
        public static Color RockColorPublic(int layer) => RockColor(layer);

        static Color RockColor(int layer)
        {
            switch (layer)
            {
                case Mantle: return new Color(0.20f, 0.19f, 0.14f);
                case Core: return new Color(0.28f, 0.26f, 0.24f);
                default: return new Color(0.24f, 0.21f, 0.18f);
            }
        }

        // ================= 真实地温曲线 =================
        //
        // 来源：Steven Earle《Physical Geology》9.2 "The Temperature of Earth's
        // Interior"（LibreTexts，CC BY 4.0），图 9.2.1 分层温度表：
        //
        //   层          深度 km      温度 °C
        //   岩石圈      0–100        0 – 1400
        //   软流圈      100–250      1400 – 1700
        //   地幔(上)    250–1000     1700 – 2100
        //   地幔        1000–2000    2100 – 2600
        //   地幔(下)    2000–2890    2600 – 3800
        //   外核        2890–5100    3800 – 5000
        //   内核        5100–6370    5000 – 5100
        //
        // 自变量用【深度占半径的百分比】，分层比例和上面 Fractions 同一套真实值。
        // 小天体不分异、整体冷得多，按半径比例线性折算（近似，够用不荒谬）。
        static readonly double[] GeoDepth = { 0.000, 0.016, 0.039, 0.157, 0.314, 0.454, 0.628, 0.801, 1.000 };
        static readonly double[] GeoTemp  = { 0.0, 1400.0, 1700.0, 2100.0, 2600.0, 3800.0, 4600.0, 5000.0, 5100.0 };

        public static double TemperatureAt(double depthFrac, double sizeFactor)
        {
            double d = Math.Min(1.0, Math.Max(0.0, depthFrac));
            double t = GeoTemp[GeoTemp.Length - 1];
            for (int i = 1; i < GeoDepth.Length; i++)
            {
                if (d <= GeoDepth[i])
                {
                    double f = (d - GeoDepth[i - 1]) / (GeoDepth[i] - GeoDepth[i - 1]);
                    t = GeoTemp[i - 1] + (GeoTemp[i] - GeoTemp[i - 1]) * f;
                    break;
                }
            }
            return t * sizeFactor;
        }

        // ================= 黑体发光色 =================
        //
        // 岩石本身不发光，约 500°C 以上才出现可见辉光，颜色按黑体序列推进：
        //   黑 → 红 → 橙 → 黄 → 白 → 蓝白
        // 来源：webexhibits.org "Seeing heat" / 陶瓷烧成温度表
        //   ~700°C 暗红、~1000°C 樱红、~1400°C 橙、~2000°C 黄橙、
        //   ~3000°C 黄、~4000°C 黄白、~5000°C 以上白（偏蓝）
        //
        // 由此三层配色的物理依据：
        //   地壳 0~1000°C   ：基本不发光 → 岩石本色（灰褐）【旧配色这点是对的】
        //   地幔 1400~3800°C：橙 → 黄   【旧配色是暗红褐，整体偏暗，不符】
        //   地核 3800~5100°C：黄白 → 白 【旧配色是橙黄，偏暗，不符】
        static Color Blackbody(double celsius)
        {
            float t = (float)(celsius + 273.15) / 100f;
            t = Mathf.Clamp(t, 10f, 400f);

            float r, g, b;
            if (t <= 66f) r = 255f;
            else r = 329.698727446f * Mathf.Pow(t - 60f, -0.1332047592f);

            if (t <= 66f) g = 99.4708025861f * Mathf.Log(t) - 161.1195681661f;
            else g = 288.1221695283f * Mathf.Pow(t - 60f, -0.0755148492f);

            if (t >= 66f) b = 255f;
            else if (t <= 19f) b = 0f;
            else b = 138.5177312231f * Mathf.Log(t - 10f) - 305.0447927307f;

            return new Color(
                Mathf.Clamp01(r / 255f),
                Mathf.Clamp01(g / 255f),
                Mathf.Clamp01(b / 255f));
        }

        // 发光强度：约 500°C 开始隐约可见，1200°C 完全发光。低于此就是岩石本色。
        static float GlowStrength(double celsius)
        {
            const double start = 500.0, full = 1200.0;
            if (celsius <= start) return 0f;
            if (celsius >= full) return 1f;
            return (float)((celsius - start) / (full - start));
        }

        // 可平铺的随机格点
        static float[][] Lattice(int n, System.Random rnd)
        {
            var g = new float[n][];
            for (int i = 0; i < n; i++)
            {
                g[i] = new float[n];
                for (int j = 0; j < n; j++) g[i][j] = (float)rnd.NextDouble();
            }
            return g;
        }

        static float SampleLattice(float[][] g, float u, float v)
        {
            int n = g.Length;
            float x = u * n, y = v * n;
            int xi = (int)Math.Floor(x), yi = (int)Math.Floor(y);
            float fx = x - xi, fy = y - yi;
            fx = fx * fx * (3f - 2f * fx);
            fy = fy * fy * (3f - 2f * fy);

            int x0 = ((xi % n) + n) % n, y0 = ((yi % n) + n) % n;
            int x1 = (x0 + 1) % n, y1 = (y0 + 1) % n;

            return Lerp(Lerp(g[x0][y0], g[x0][y1], fy),
                        Lerp(g[x1][y0], g[x1][y1], fy), fx);
        }

        static float Lerp(float a, float b, float t) => a + (b - a) * t;
    }
}
