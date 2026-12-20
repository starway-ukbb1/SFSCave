using System.Collections.Generic;
using SFS.World;
using SFS.WorldBase;
using UnityEngine;
using CaveGeom;

namespace SFSCave
{
    // Stroke-轨迹可视化（彩色带）：把每笔的中心线扩成一条带宽 2*hw 的实体带，
    // 压在地形之上。这是【纯视觉叠加层】——不改高度场、不改地形网格、不改碰撞。
    // 容器每帧摆到行星中心（渲染帧坐标），网格顶点直接写行星本地坐标（米），
    // 浮动原点由每帧重定位跟随，不订阅 positionOffset.OnChange。
    public static class CaveStrokeViz
    {
        const string ChildName = "CaveStrokeViz";
        const float Z = -1f;                 // 压在地形之前

        public static Color StrokeColor = new Color(0f, 0f, 0f, 1f);

        public static int SortingOrder = 20;

        static Material mat;
        static Material Material
        {
            get
            {
                if (mat != null) return mat;

                var sh = Shader.Find("Sprites/Default");
                if (sh == null) return null;
                mat = new Material(sh);
                mat.mainTexture = Texture2D.whiteTexture;
                mat.color = StrokeColor;
                return mat;
            }
        }

        static Vector3 To3(Vec2 p) { return new Vector3((float)p.x, (float)p.y, Z); }

        // 黑带用【逐笔笔迹绘制】：笔迹中心线扩 hw = 洞真实宽度，位置严格对应，
        //   纯黑 alpha=1 叠加不加深 → 2笔完全重叠视觉上仍只算一笔（幂等）。

        // 重建所有笔画的彩色带。strokes = 已提交 + pending。
        public static void Rebuild(GameObject container, Planet planet, List<Stroke> strokes)
        {
            if (container == null || planet == null) return;
            var m = Material;
            if (m == null) return;
            var vs = new List<Vector3>();
            var ts = new List<int>();
            double R = planet.Radius;

            foreach (var st in strokes)
            {
                var pts = st.points;
                if (pts.Count < 2) continue;
                float hw = (float)(st.HalfThickness > 0 ? st.HalfThickness : Config.halfThickness);
                // 笔迹完整保留，只做地表裁剪（地下段）：水带排序已降到地形之下(-1)，
                //   陆地区域不再被水覆盖，黑痕是洞的唯一视觉指示，完整保留。
                //   只有超出地表(露出地面)的部分才裁掉。
                foreach (var ugSeg in ClipUnderground(pts, hw, R))
                foreach (var seg in new List<List<Vec2>> { ugSeg })
                {
                    if (seg.Count < 2) continue;
                    int start = vs.Count;
                    for (int i = 0; i < seg.Count; i++)
                    {
                        // 斜接(miter)：相邻四边形严格共边，不再在拐角互相重叠 → alpha 不会叠加变黑
                        BandOffsets(seg, i, hw, out var L, out var Rt);
                        double thRef = System.Math.Atan2(seg[i].y, seg[i].x); // 归属中心线点角度（笔迹同源）
                        vs.Add(To3(ClampBelow(L, R, thRef)));
                        vs.Add(To3(ClampBelow(Rt, R, thRef)));
                    }
                    for (int i = 0; i + 1 < seg.Count; i++)
                    {
                        int l0 = start + i * 2, r0 = l0 + 1, l1 = l0 + 2, r1 = l0 + 3;
                        ts.Add(l0); ts.Add(l1); ts.Add(r1);
                        ts.Add(l0); ts.Add(r1); ts.Add(r0);
                    }

                    int n = seg.Count;
                    Vec2 tStart = new Vec2(seg[1].x - seg[0].x, seg[1].y - seg[0].y);
                    Vec2 tEnd = new Vec2(seg[n - 1].x - seg[n - 2].x, seg[n - 1].y - seg[n - 2].y);
                    AddEndCap(vs, ts, seg[0], tStart, hw, 12, R, start, start + 1, true);
                    AddEndCap(vs, ts, seg[n - 1], tEnd, hw, 12, R, start + (n - 1) * 2, start + (n - 1) * 2 + 1, false);
                }
            }

            ApplyMesh(container, vs, ts, m);
        }

        // 中心线点本身是否在地表以下（供端帽判断用）。
        static bool InsideSurf(Vec2 p, double R)
        {
            double rad = System.Math.Sqrt(p.x * p.x + p.y * p.y);
            double th = System.Math.Atan2(p.y, p.x);
            return rad <= CaveGeometry.Rsurf(th, R);
        }

        static bool BandInsideSurf(Vec2 p, float hw, double R)
        {
            double rad = System.Math.Sqrt(p.x * p.x + p.y * p.y);
            if (rad < 1e-9) return true;
            double inner = rad - hw; // 朝地心侧边缘半径（同一角度近似，hw << R）
            double th = System.Math.Atan2(p.y, p.x);
            return inner <= CaveGeometry.Rsurf(th, R);
        }
        // 二分求 segment a→b 上"带宽下缘与地表相交"的中心线参数（即 rad-Rsurf=hw 处）
        static Vec2 BandCross(Vec2 a, Vec2 b, float hw, double R)
        {
            double lo = 0, hi = 1;
            bool ia = BandInsideSurf(a, hw, R);
            for (int k = 0; k < 26; k++)
            {
                double m = (lo + hi) / 2;
                var p = new Vec2(a.x + (b.x - a.x) * m, a.y + (b.y - a.y) * m);
                if (BandInsideSurf(p, hw, R) == ia) lo = m; else hi = m;
            }
            double f = (lo + hi) / 2;
            return new Vec2(a.x + (b.x - a.x) * f, a.y + (b.y - a.y) * f);
        }
        // 把点链裁成"带宽仍触及地下"的若干连续段。判据=带宽下缘，不再用中心线。
        static List<List<Vec2>> ClipUnderground(List<Vec2> pts, float hw, double R)
        {
            var segs = new List<List<Vec2>>();
            var cur = new List<Vec2>();
            for (int i = 0; i < pts.Count - 1; i++)
            {
                var a = pts[i]; var b = pts[i + 1];
                bool ia = BandInsideSurf(a, hw, R), ib = BandInsideSurf(b, hw, R);
                if (ia && ib) { if (cur.Count == 0) cur.Add(a); cur.Add(b); }
                else if (ia && !ib) { var c = BandCross(a, b, hw, R); if (cur.Count == 0) cur.Add(a); cur.Add(c); if (cur.Count > 1) segs.Add(cur); cur = new List<Vec2>(); }
                else if (!ia && ib) { var c = BandCross(a, b, hw, R); cur = new List<Vec2> { c, b }; }
                else { if (cur.Count > 1) segs.Add(cur); cur = new List<Vec2>(); }
            }
        if (cur.Count > 1) segs.Add(cur);
        return segs;
    }

    // 把顶点钳制到地表以下（半径 ≤ Rsurf）：端帽/带宽越过地表的部分压回地表线，
        // 避免井口处冒出半圆。径向投影到地表半径，保持角度不变。
        // thRef = 归属中心线点的角度（笔迹同源高度）：抬高场崖壁处 Rsurf 在几米内跳变数千米，
        //   带宽边缘点因 hw 法向偏移角度跨到崖壁另一侧，若用其自身角度查 Rsurf 会被钳到崖壁底
        //   → 黑带拖尾。用中心线点角度查地表则与笔迹同源，消除拖尾。
        static Vec2 ClampBelow(Vec2 p, double R, double thRef)
        {
            double rad = System.Math.Sqrt(p.x * p.x + p.y * p.y);
            if (rad < 1e-9) return p;
            double surf = CaveGeometry.Rsurf(thRef, R);
            if (rad <= surf) return p;
            double s = surf / rad;
            return new Vec2(p.x * s, p.y * s);
        }

        // 求折线第 i 点处的左右带宽边界。用相邻两段偏移线的交点(miter)，
        // 使第 i 与 i+1 个四边形共享同一条边，彻底消除拐角处重叠导致的 alpha 累加。
        // 极端锐角时 miter 会爆长，钳制到 3*hw 并退回平均法线（bevel 近似）。
        static void BandOffsets(List<Vec2> seg, int i, float hw, out Vec2 L, out Vec2 Rt)
        {
            Vec2 p = seg[i];
            double n1x, n1y, n2x, n2y; // 前/后段的左法线（已乘 hw）
            double d1x, d1y, d2x, d2y; // 前/后段方向

            if (i == 0 || i == seg.Count - 1)
            {
                Vec2 a = i == 0 ? seg[0] : seg[i - 1];
                Vec2 b = i == 0 ? seg[1] : seg[i];
                d1x = b.x - a.x; d1y = b.y - a.y;
                double l1 = System.Math.Sqrt(d1x * d1x + d1y * d1y);
                if (l1 < 1e-9) { d1x = 0; d1y = 1; l1 = 1; }
                n1x = -d1y / l1 * hw; n1y = d1x / l1 * hw;
                L = new Vec2(p.x + n1x, p.y + n1y);
                Rt = new Vec2(p.x - n1x, p.y - n1y);
                return;
            }

            Vec2 p0 = seg[i - 1], p2 = seg[i + 1];
            d1x = p.x - p0.x; d1y = p.y - p0.y;
            d2x = p2.x - p.x; d2y = p2.y - p.y;
            double L1 = System.Math.Sqrt(d1x * d1x + d1y * d1y);
            double L2 = System.Math.Sqrt(d2x * d2x + d2y * d2y);
            if (L1 < 1e-9 || L2 < 1e-9)
            {
                n1x = 0; n1y = hw;
                L = new Vec2(p.x + n1x, p.y + n1y);
                Rt = new Vec2(p.x - n1x, p.y - n1y);
                return;
            }
            n1x = -d1y / L1 * hw; n1y = d1x / L1 * hw;
            n2x = -d2y / L2 * hw; n2y = d2x / L2 * hw;

            double den = d1x * d2y - d1y * d2x;
            if (System.Math.Abs(den) > 1e-10)
            {
                // 左偏移线: (p0+n1)+t*d1 ；(p+n2)+s*d2
                double qx = (p.x + n2x) - (p0.x + n1x);
                double qy = (p.y + n2y) - (p0.y + n1y);
                double t = (qx * d2y - qy * d2x) / den;
                var ml = new Vec2(p0.x + n1x + d1x * t, p0.y + n1y + d1y * t);
                // 右偏移线: (p0-n1)+t*d1 ；(p-n2)+s*d2
                double qx2 = (p.x - n2x) - (p0.x - n1x);
                double qy2 = (p.y - n2y) - (p0.y - n1y);
                double t2 = (qx2 * d2y - qy2 * d2x) / den;
                var mr = new Vec2(p0.x - n1x + d1x * t2, p0.y - n1y + d1y * t2);

                double dl = System.Math.Sqrt((ml.x - p.x) * (ml.x - p.x) + (ml.y - p.y) * (ml.y - p.y));
                double dr = System.Math.Sqrt((mr.x - p.x) * (mr.x - p.x) + (mr.y - p.y) * (mr.y - p.y));
                if (dl <= hw * 3.0 && dr <= hw * 3.0) { L = ml; Rt = mr; return; }
            }

            double ax = n1x + n2x, ay = n1y + n2y;
            double al = System.Math.Sqrt(ax * ax + ay * ay);
            if (al < 1e-9) { ax = n1x; ay = n1y; al = System.Math.Sqrt(ax * ax + ay * ay); }
            double sx = ax / al * hw, sy = ay / al * hw;
            L = new Vec2(p.x + sx, p.y + sy);
            Rt = new Vec2(p.x - sx, p.y - sy);
        }

        // 半圆端帽：复用带面端边的两个顶点(leftIdx/rightIdx)，只在带面【外侧】补扇形。
        // 与带面零面积重叠 → 端点不会出现 alpha 叠加；圆头仍是几何本身的一部分。
        static void AddEndCap(List<Vector3> vs, List<int> ts, Vec2 center, Vec2 dir,
                              float radius, int sides, double R, int leftIdx, int rightIdx, bool atStart)
        {
            double dx = dir.x, dy = dir.y;
            double len = System.Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-9) { dx = 0; dy = 1; len = 1; }
            double ux = dx / len, uy = dy / len;
            double nx = -uy * radius, ny = ux * radius;      // 左侧法线方向（起点端边的左点）
            double theta = System.Math.Atan2(ny, nx);
            double a0 = atStart ? theta : theta + System.Math.PI;

            // 端帽半径=hw，扇形点角度会跨崖壁；钳制统一用中心线端点角度（笔迹同源）。
            double thRef = System.Math.Atan2(center.y, center.x);
            int c = vs.Count;
            vs.Add(To3(ClampBelow(center, R, thRef)));
            int firstRim = vs.Count;
            for (int k = 1; k < sides; k++)
            {
                double ang = a0 + System.Math.PI * k / sides;
                var p = new Vec2(center.x + System.Math.Cos(ang) * radius,
                                 center.y + System.Math.Sin(ang) * radius);
                vs.Add(To3(ClampBelow(p, R, thRef)));
            }

            int prev = atStart ? leftIdx : rightIdx;
            for (int k = 1; k < sides; k++)
            {
                ts.Add(c); ts.Add(prev); ts.Add(firstRim + k - 1);
                prev = firstRim + k - 1;
            }
            ts.Add(c); ts.Add(prev); ts.Add(atStart ? rightIdx : leftIdx);
        }

        static void ApplyMesh(GameObject container, List<Vector3> vs, List<int> ts, Material m)
        {
            Transform tf = container.transform.Find(ChildName);
            if (vs.Count == 0) { if (tf != null) Object.Destroy(tf.gameObject); return; }
            if (tf == null)
            {
                var child = new GameObject(ChildName);
                child.transform.SetParent(container.transform, false);
                child.AddComponent<MeshFilter>();
                var mr = child.AddComponent<MeshRenderer>();
                mr.sharedMaterial = m;
                mr.sortingLayerName = "Default";
                mr.sortingOrder = SortingOrder;
                tf = child.transform;
            }
            var renderer = tf.GetComponent<MeshRenderer>();
            if (renderer != null) { renderer.sortingLayerName = "Default"; renderer.sortingOrder = SortingOrder; }
            var mesh = tf.GetComponent<MeshFilter>().sharedMesh;
            if (mesh == null) { mesh = new Mesh(); tf.GetComponent<MeshFilter>().sharedMesh = mesh; }
            mesh.Clear();
            mesh.vertices = vs.ToArray();
            mesh.triangles = ts.ToArray();
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
        }

        public static bool Follow(GameObject container, Planet planet)
        {
            if (container == null || planet == null) return false;
            // 与笔刷同一换算：当前行星中心 = ToLocalPosition(default) = -positionOffset。
            try
            {
                if (WorldView.main == null) return false;
                var c = WorldView.ToLocalPosition(default(Double2));
                container.transform.position = new Vector3(c.x, c.y, 0f);
                return true;
            }
            catch { return false; }
        }
    }
}
