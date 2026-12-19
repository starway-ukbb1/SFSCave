using System;
using System.Collections.Generic;
using System.Linq;

namespace VoxelCave
{
    // =========================================================================
    // PocketScannerPolar — 极坐标"灯泡"模型 (移植自 LetterRender/draw_polar.html)
    //
    // 几何: 画板是一个以 POLE=(0.5,0.5) 为圆心, RMAX=0.5 为半径的圆盘。
    //   - 极点(pole) = 行星核心; 向外 = 海拔升高; 外圈(r=Nr-1) = 地表/圆周壁。
    //   - 光从核心(pole)沿每个角度向外直线发射, 被笔画(墙)遮挡。
    // 分类 (与 draw_polar.html 一致):
    //   - 黑色 wall  = 笔画(玩家挖的洞/洞穴轮廓输入)
    //   - 橙色 lit   = 核心光直接照到的区域 = SFS 原生地形应保留的位置
    //   - 红色 shadow= 核心光照不到的封闭空气 = 需要自建的碰撞体
    // 计数: 红色 4-连通分块数 = 自建碰撞体数 (DisplayCount = max(1, count))
    //
    // NOTE (v0.15): 游戏行星是"实心岩石"圆盘, 与字母"空气页"极性相反. 游戏里改用
    //   ScanPlanetDualLight: 岩石=墙, 地表(开放天空)与核心(开放中心)为双向光照源,
    //   被岩石夹在中间的封闭空气(阴影)= 自建碰撞体. 见 CaveCollider.PolarScanRings.
    // =========================================================================

    public class PolarPocket
    {
        public int Id;
        public List<(int i, int j)> Cells = new List<(int, int)>();
        public int ThetaLo = int.MaxValue, ThetaHi = int.MinValue;
        public int RadLo = int.MaxValue, RadHi = int.MinValue;
        // 每个角度列 i 在口袋内的径向范围 [jlo, jhi]
        public Dictionary<int, (int lo, int hi)> ColRange = new Dictionary<int, (int, int)>();

        public void Add(int i, int j)
        {
            Cells.Add((i, j));
            if (i < ThetaLo) ThetaLo = i;
            if (i > ThetaHi) ThetaHi = i;
            if (j < RadLo) RadLo = j;
            if (j > RadHi) RadHi = j;
            if (!ColRange.TryGetValue(i, out var r)) ColRange[i] = (j, j);
            else ColRange[i] = (Math.Min(r.lo, j), Math.Max(r.hi, j));
        }
    }

    public class PocketScannerPolar
    {
        // ---- 极坐标参数 ----
        public const double POLE_X = 0.5, POLE_Y = 0.5, RMAX = 0.5;
        public int Ntheta, Nr, tC;
        public double R;          // 笔宽半厚 (content 单位) = tC / N
        public double RaMax;      // 角度半宽上限 (格)

        // ---- 结果 ----
        public bool[][] Wall;     // [Ntheta][Nr] 笔画墙 + 外圈/缝合线盒壁
        public int[] StrokeBottom;// 每角列最内侧墙格
        public int[] Occ;         // 每角列首个墙格(遮挡点); 无则为 -1
        public byte[][] Cell;     // 0=墙(黑) 1=光照(橙) 2=阴影(红)

        // ---- 极坐标辅助 ----
        public static (double th, double rr) ToPolar(double x, double y)
        {
            double dx = x - POLE_X, dy = y - POLE_Y;
            double rr = Math.Sqrt(dx * dx + dy * dy);
            double th = Math.Atan2(dy, dx);
            if (th < 0) th += 2 * Math.PI;
            return (th, rr);
        }
        public static (double x, double y) ToXY(double th, double rr)
        {
            return (POLE_X + rr * Math.Cos(th), POLE_Y + rr * Math.Sin(th));
        }

        public int ThetaOf(int i) => i;
        public double AngleOf(int i) => (i + 0.5) / Ntheta * 2 * Math.PI;
        public double RadiusOf(int j) => (j + 0.5) / Nr * RMAX;

        // ---------------------------------------------------------------------
        // 主入口: 输入笔画(每条是 content 坐标系下的折线), 返回扫描器实例
        // ---------------------------------------------------------------------
        public static PocketScannerPolar Scan(List<List<(double, double)>> strokes,
                                             int N = 480, double T_NORM = 0.025)
        {
            var s = new PocketScannerPolar();
            s.Nr = Math.Min(400, Math.Max(8, (int)Math.Round(RMAX * N)));
            s.Ntheta = Math.Min(720, Math.Max(60, (int)Math.Round(2 * Math.PI * RMAX * N)));
            s.tC = Math.Max(2, (int)Math.Round(T_NORM * N));
            s.R = (double)s.tC / N;
            s.RaMax = 4 * s.R;

            int Nt = s.Ntheta, Nr = s.Nr;
            s.Wall = new bool[Nt][];
            s.StrokeBottom = new int[Nt];
            for (int i = 0; i < Nt; i++)
            {
                s.Wall[i] = new bool[Nr];
                s.StrokeBottom[i] = -1;
            }

            // 盒壁: 外圈(地表) + θ 缝合线(左右壁)
            for (int i = 0; i < Nt; i++) s.Wall[i][Nr - 1] = true;
            for (int j = 0; j < Nr; j++) { s.Wall[0][j] = true; s.Wall[Nt - 1][j] = true; }

            // 戳笔画
            foreach (var stroke in strokes)
            {
                for (int k = 0; k + 1 < stroke.Count; k++)
                    s.StampBand(stroke[k].Item1, stroke[k].Item2,
                                stroke[k + 1].Item1, stroke[k + 1].Item2);
            }

            s.Classify();
            return s;
        }

        // ---------------------------------------------------------------------
        // 行星转译入口: 直接喂入已构建的 Wall 网格 (见 CaveCollider.PolarScanRings),
        // 复用不变的 Classify 求口袋. 不做任何字母盒壁/θ 缝合线处理 —— 那些是
        // 字母专用, 行星网格自己决定墙.
        //   wall[i][j] = true 的解读沿用底层: 该格是"墙"(行星里=空气/洞穴).
        // ---------------------------------------------------------------------
        public static PocketScannerPolar ScanFromGrid(bool[][] wall, int ntheta, int nr)
        {
            var s = new PocketScannerPolar();
            s.Ntheta = ntheta;
            s.Nr = nr;
            s.Wall = wall;
            s.StrokeBottom = new int[ntheta];
            for (int i = 0; i < ntheta; i++) s.StrokeBottom[i] = -1;
            s.Classify();
            return s;
        }

        // ---------------------------------------------------------------------
        // 把一段线段(极坐标)戳成墙带; 与 draw_polar.html 的 stampBand 一致
        // ---------------------------------------------------------------------
        void StampBand(double x0, double y0, double x1, double y1)
        {
            var (th0, rr0) = ToPolar(x0, y0);
            var (th1, rr1) = ToPolar(x1, y1);
            double dth = th1 - th0, dr = rr1 - rr0;
            int steps = (int)Math.Max(1, Math.Ceiling(Math.Sqrt(dth * dth + dr * dr) / (0.5 / Nr)));
            for (int s = 0; s <= steps; s++)
            {
                double t = (double)s / steps;
                double th = th0 + dth * t, rr = rr0 + dr * t;
                int gi = (((int)Math.Floor(th / (2 * Math.PI) * Ntheta)) % Ntheta + Ntheta) % Ntheta;
                int gj = (int)Math.Min(Nr - 1, Math.Max(0, Math.Floor(rr / RMAX * Nr)));
                double rrC = rr - 0.5;
                double denom = dth * rrC;
                double ra = double.PositiveInfinity;
                if (denom != 0) ra = Math.Ceiling(R * dr / denom);
                ra = Math.Min(RaMax, Math.Max(R, ra));
                int raCells = (int)Math.Max(0, Math.Round(ra));
                for (int di = -raCells; di <= raCells; di++)
                {
                    int i = ((gi + di) % Ntheta + Ntheta) % Ntheta;
                    for (int dj = -tC; dj <= tC; dj++)
                    {
                        int j = gj + dj;
                        if (j < 0 || j >= Nr) continue;
                        Wall[i][j] = true;
                        if (StrokeBottom[i] < 0 || j < StrokeBottom[i]) StrokeBottom[i] = j;
                    }
                }
            }
        }

        // ---------------------------------------------------------------------
        // 分类: occ + 光照(橙) + 阴影(红) 4-连通分块
        // ---------------------------------------------------------------------
        public List<PolarPocket> Pockets { get; private set; }
        public int PocketCount => Pockets.Count;
        public int DisplayCount => Math.Max(1, PocketCount);

        void Classify()
        {
            int Nt = Ntheta, nr = Nr;
            Occ = new int[Nt];
            for (int i = 0; i < Nt; i++)
            {
                Occ[i] = -1;
                for (int j = 0; j < Nr; j++)
                {
                    if (Wall[i][j]) { Occ[i] = j; break; }
                }
            }

            bool[][] shadow = new bool[Nt][];
            Cell = new byte[Nt][];
            for (int i = 0; i < Nt; i++)
            {
                shadow[i] = new bool[Nr];
                Cell[i] = new byte[Nr];
                int lim = (Occ[i] >= 0) ? Occ[i] : (Nr - 2);
                for (int j = 0; j < Nr; j++)
                {
                    if (Wall[i][j]) { Cell[i][j] = 0; continue; }
                    bool isLit = j <= lim;
                    bool isShadow = (j > 0 && j < Nr - 1 && Occ[i] >= 0 && j > Occ[i]);
                    Cell[i][j] = isShadow ? (byte)2 : (isLit ? (byte)1 : (byte)0);
                    if (isShadow) shadow[i][j] = true;
                }
            }

            // 4-连通分块 (θ 不环绕: 缝合线列本就是墙)
            Pockets = new List<PolarPocket>();
            bool[][] visited = new bool[Nt][];
            for (int i = 0; i < Nt; i++) visited[i] = new bool[Nr];
            int id = 0;
            for (int i = 0; i < Nt; i++)
            {
                for (int j = 0; j < Nr; j++)
                {
                    if (!shadow[i][j] || visited[i][j]) continue;
                    var p = new PolarPocket { Id = id++ };
                    var q = new Queue<(int, int)>();
                    q.Enqueue((i, j));
                    visited[i][j] = true;
                    while (q.Count > 0)
                    {
                        var (ci, cj) = q.Dequeue();
                        p.Add(ci, cj);
                        foreach (var (ni, nj) in new[] { (ci + 1, cj), (ci - 1, cj), (ci, cj + 1), (ci, cj - 1) })
                        {
                            if (ni < 0 || ni >= Nt || nj < 0 || nj >= Nr) continue;
                            if (visited[ni][nj] || !shadow[ni][nj]) continue;
                            visited[ni][nj] = true;
                            q.Enqueue((ni, nj));
                        }
                    }
                    Pockets.Add(p);
                }
            }
        }

        // ---------------------------------------------------------------------
        // ASCII 小图 (用于快速核对)
        // ---------------------------------------------------------------------
        public string Ascii(int w = 72, int h = 36)
        {
            var sb = new System.Text.StringBuilder();
            for (int yi = 0; yi < h; yi++)
            {
                double y = 1.0 - (yi + 0.5) / h;
                for (int xi = 0; xi < w; xi++)
                {
                    double x = (xi + 0.5) / w;
                    var (th, rr) = ToPolar(x, y);
                    int i = (int)Math.Floor(th / (2 * Math.PI) * Ntheta) % Ntheta;
                    int j = (int)Math.Floor(rr / RMAX * Nr);
                    if (j < 0 || j >= Nr) { sb.Append(' '); continue; }
                    char c = Cell[i][j] == 0 ? '#' : (Cell[i][j] == 1 ? '.' : (Cell[i][j] == 2 ? '@' : ' '));
                    sb.Append(c);
                }
                sb.Append('\n');
            }
            return sb.ToString();
        }

        // ---------------------------------------------------------------------
        // 预置形状 (与 draw_polar.html 的 POLAR 菜单一致)
        // ---------------------------------------------------------------------
        static List<(double, double)> RingPts(double cx, double cy, double w, double t, double a0 = 0, double a1 = 2 * Math.PI)
        {
            var pts = new List<(double, double)>();
            int N = 48;
            for (int k = 0; k <= N; k++)
            {
                double a = a0 + (a1 - a0) * k / N;
                double rad = w + t / 2;
                pts.Add((cx + Math.Cos(a) * rad, cy + Math.Sin(a) * rad));
            }
            return pts;
        }
        public static List<List<(double, double)>> Ring(double cx, double cy, double w, double t)
            => new List<List<(double, double)>> { RingPts(cx, cy, w, t) };
        public static List<List<(double, double)>> GapRing(double cx, double cy, double w, double t)
        {
            double a0 = -Math.PI / 2, span = 2 * Math.PI * 0.78;
            return new List<List<(double, double)>> { RingPts(cx, cy, w, t, a0, a0 + span) };
        }

        public static Dictionary<string, List<List<(double, double)>>> Presets()
        {
            return new Dictionary<string, List<List<(double, double)>>>
            {
                { "◎ 双环(2)", Concat(Ring(0.5,0.5,0.40,0.05), Ring(0.5,0.5,0.26,0.05)) },
                { "◐ 缺口环(1)", GapRing(0.5,0.5,0.34,0.05) },
                { "⊃ 实心L(1)", new List<List<(double,double)>>{ Poly((0.3,0.7),(0.3,0.3),(0.7,0.3)) } },
                { "⊓ 凹形(2)", new List<List<(double,double)>>{ Poly((0.3,0.25),(0.3,0.75),(0.7,0.75),(0.7,0.25)) } },
                { "◣ 角块(1)", new List<List<(double,double)>>{ Poly((0.3,0.7),(0.7,0.7),(0.3,0.3)) } },
                { "◇ 菱形(1)", new List<List<(double,double)>>{ Poly((0.5,0.2),(0.8,0.5),(0.5,0.8),(0.2,0.5)) } },
                { "十 一竖一横(1)", new List<List<(double,double)>>{ Poly((0.5,0.1),(0.5,0.9)), Poly((0.1,0.5),(0.9,0.5)) } },
                { "丨 单竖(1)", new List<List<(double,double)>>{ Poly((0.5,0.05),(0.5,0.95)) } },
            };
        }
        static List<(double, double)> Poly(params (double, double)[] p) => p.ToList();
        static List<List<(double, double)>> Concat(List<List<(double, double)>> a, List<List<(double, double)>> b)
        {
            var r = new List<List<(double, double)>>(a); r.AddRange(b); return r;
        }

        // ---------------------------------------------------------------------
        // 自测: 打印各预置的口袋数与小图
        // ---------------------------------------------------------------------
        public static void SelfTest()
        {
            Console.WriteLine("=== PocketScannerPolar 自测 (draw_polar 极坐标灯泡模型) ===");
            foreach (var kv in Presets())
            {
                var res = Scan(kv.Value);
                Console.WriteLine($"\n[{kv.Key}]  Nθ={res.Ntheta} Nr={res.Nr}  红色口袋={res.PocketCount}  DisplayCount={res.DisplayCount}");
                Console.WriteLine(res.Ascii(64, 28));
            }
        }
    }
}
