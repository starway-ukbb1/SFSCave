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
        public static Color StrokeColor = new Color(0f, 0f, 0f, 0.45f); // 半透明黑（旧 mod 语义）
        public static int SortingOrder = 11; // 地形默认 10，压其上

        static Material mat;
        static Material Material
        {
            get
            {
                if (mat != null) return mat;
                // 深度去重：全部笔迹三角形都在同一 Z 平面，用 ZTest=Less + ZWrite=On，
                // 同一像素只有第一个写深度的三角形通过，后续重叠三角形被剔除 → alpha 不累积，
                // 交叉/锐角处不再越叠越黑。Sprites/Default 的 ZWrite 在 shader 内写死 Off，
                // 无法运行时覆盖，故改用 Standard（暴露 _ZWrite/_ZTest/Blend 属性）；
                // baseColor.rgb=0（黑）+ alpha=0.45，Standard 在该色下无漫反射/高光，输出即半透明黑。
                var sh = Shader.Find("Standard");
                if (sh == null) sh = Shader.Find("Sprites/Default");
                if (sh == null) return null;
                mat = new Material(sh);
                mat.color = StrokeColor;
                if (sh.name == "Standard")
                {
                    mat.SetFloat("_Mode", 3); // Transparent
                    mat.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
                    mat.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                    mat.SetInt("_ZWrite", 1);
                    mat.SetFloat("_ZTest", (float)UnityEngine.Rendering.CompareFunction.Less);
                mat.SetFloat("_SpecularHighlights", 0f);
                mat.SetFloat("_Glossiness", 0f);
                // ★ 关闭背面剔除：带宽带与端帽 AddDisk 的三角绕序相反，Cull Back 会把
                //   竖井下端帽整片剔除 → "下端帽缺失"。Cull Off 让两端帽都可见。
                mat.SetInt("_Cull", 0);
                    mat.EnableKeyword("_ALPHABLEND_ON");
                    mat.DisableKeyword("_ALPHATEST_ON");
                    mat.DisableKeyword("_ALPHAPREMULTIPLY_ON");
                    mat.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
                }
                return mat;
            }
        }

        static Vector3 To3(Vec2 p) { return new Vector3((float)p.x, (float)p.y, Z); }
        static Vector3 To3Cap(Vec2 p) { return new Vector3((float)p.x, (float)p.y, Z - 0.02f); } // 端帽略靠前，压住带末端

        // ★ 收笔后把预览刷新为【底层并集结果】（用户主张：痕迹由并集产生）。
        //   用 CaveBuilder 缓存的并集链(UnionByClipping)填充多边形；端帽是轮廓的一部分，天然完整。
        //   拖笔刷时仍走逐笔扩带 Rebuild(实时 0.24ms)，收笔才切到这里。
        public static void RebuildFromUnion(GameObject container, Planet planet)
        {
            if (container == null || planet == null) return;
            var m = Material; if (m == null) return;
            var walls = CaveBuilder.CachedWalls(planet);
            var vs = new List<Vector3>();
            var ts = new List<int>();
            double R = planet.Radius;
            foreach (var ch in walls)
            {
                if (ch.pts == null || ch.pts.Count < 3) continue;
                // 开链首尾都在地表、直接相连闭合；闭链原样。并集链无自交（PolygonClipping 保证）。
                var poly = new List<Vec2>(ch.pts);
                int baseIdx = vs.Count;
                foreach (var pt in poly) vs.Add(To3(ClampBelow(pt, R)));
                var local = new List<int>();
                EarClip(poly, local);
                foreach (var t in local) ts.Add(baseIdx + t);
            }
            ApplyMesh(container, vs, ts, m);
        }

        // 简单多边形耳切三角化（并集链无自交）。输入 Vec2，输出顶点索引三元组。
        static void EarClip(List<Vec2> poly, List<int> outTs)
        {
            int n = poly.Count;
            if (n < 3) return;
            double area = 0;
            for (int i = 0; i < n; i++)
            {
                var a = poly[i]; var b = poly[(i + 1) % n];
                area += a.x * b.y - b.x * a.y;
            }
            var idx = new List<int>(n);
            for (int i = 0; i < n; i++) idx.Add(area >= 0 ? i : n - 1 - i); // 统一 CCW
            int guard = 0;
            while (idx.Count > 3 && guard++ < n * n)
            {
                bool clipped = false;
                for (int i = 0; i < idx.Count; i++)
                {
                    int ip = idx[(i - 1 + idx.Count) % idx.Count], ic = idx[i], inx = idx[(i + 1) % idx.Count];
                    var a = poly[ip]; var b = poly[ic]; var c = poly[inx];
                    double cross = (b.x - a.x) * (c.y - a.y) - (b.y - a.y) * (c.x - a.x);
                    if (cross <= 1e-9) continue;                    // 非凸（凹）不能当耳
                    bool contains = false;
                    for (int j = 0; j < idx.Count; j++)
                    {
                        int ij = idx[j];
                        if (ij == ip || ij == ic || ij == inx) continue;
                        if (PtInTri(poly[ij], a, b, c)) { contains = true; break; }
                    }
                    if (contains) continue;                          // 耳内有其他顶点
                    outTs.Add(ip); outTs.Add(ic); outTs.Add(inx);
                    idx.RemoveAt(i);
                    clipped = true;
                    break;
                }
                if (!clipped) break; // 退化：保留剩余（fan 兜底）
            }
            if (idx.Count == 3) { outTs.Add(idx[0]); outTs.Add(idx[1]); outTs.Add(idx[2]); }
            else if (idx.Count > 3) // fan 兜底
                for (int i = 1; i + 1 < idx.Count; i++) { outTs.Add(idx[0]); outTs.Add(idx[i]); outTs.Add(idx[i + 1]); }
        }

        static bool PtInTri(Vec2 q, Vec2 a, Vec2 b, Vec2 c)
        {
            double d1 = (q.x - b.x) * (a.y - b.y) - (a.x - b.x) * (q.y - b.y);
            double d2 = (q.x - c.x) * (b.y - c.y) - (b.x - c.x) * (q.y - c.y);
            double d3 = (q.x - a.x) * (c.y - a.y) - (c.x - a.x) * (q.y - a.y);
            return (d1 >= 0 && d2 >= 0 && d3 >= 0) || (d1 <= 0 && d2 <= 0 && d3 <= 0);
        }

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
                // 只画地表以下的部分：裁剪点链成若干地下段
                foreach (var seg in ClipUnderground(pts, hw, R))
                {
                    if (seg.Count < 2) continue;
                    int start = vs.Count;
                    for (int i = 0; i < seg.Count; i++)
                    {
                        var a = seg[Mathf.Max(0, i - 1)];
                        var b = seg[Mathf.Min(seg.Count - 1, i + 1)];
                        float dx = (float)(b.x - a.x), dy = (float)(b.y - a.y);
                        float len = Mathf.Sqrt(dx * dx + dy * dy);
                        if (len < 1e-5f) { dx = 0; dy = 1; len = 1; }
                        float nx = -dy / len * hw, ny = dx / len * hw;
                        vs.Add(To3(ClampBelow(new Vec2(seg[i].x + nx, seg[i].y + ny), R)));
                        vs.Add(To3(ClampBelow(new Vec2(seg[i].x - nx, seg[i].y - ny), R)));
                    }
                    for (int i = 0; i + 1 < seg.Count; i++)
                    {
                        int l0 = start + i * 2, r0 = l0 + 1, l1 = l0 + 2, r1 = l0 + 3;
                        ts.Add(l0); ts.Add(l1); ts.Add(r1);
                        ts.Add(l0); ts.Add(r1); ts.Add(r0);
                    }
                    // 端帽只在端点确实在地下时画完整圆；端点在地表之上(带宽下缘才在地下)时
                    // 不画——否则 ClampBelow 会把整个圆盘压成贴地表的扁半圆("半圆残留")，
                    // 此时带宽已由 ClampBelow 沿地表自然收口，无需端帽。
                    if (InsideSurf(seg[0], R)) AddDisk(vs, ts, seg[0], hw, 10, R);
                    if (InsideSurf(seg[seg.Count - 1], R)) AddDisk(vs, ts, seg[seg.Count - 1], hw, 10, R);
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

        // 中心线点 p 的带宽是否有部分在地表以下：朝地心侧边缘 p_in=p-hw*r̂ 半径 ≤ Rsurf。
        // ★ 用带宽下缘而非中心线判定——否则中心线刚出地表就把整段带宽丢弃，
        //   但带宽下半仍埋在地下 → 轨迹提前消失（过度裁剪）。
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
        static Vec2 ClampBelow(Vec2 p, double R)
        {
            double rad = System.Math.Sqrt(p.x * p.x + p.y * p.y);
            if (rad < 1e-9) return p;
            double th = System.Math.Atan2(p.y, p.x);
            double surf = CaveGeometry.Rsurf(th, R);
            if (rad <= surf) return p;
            double s = surf / rad;
            return new Vec2(p.x * s, p.y * s);
        }

        static void AddDisk(List<Vector3> vs, List<int> ts, Vec2 center, float radius, int sides, double R)
        {
            int c = vs.Count;
            vs.Add(To3Cap(ClampBelow(center, R)));
            for (int i = 0; i < sides; i++)
            {
                double a = System.Math.PI * 2.0 * i / sides;
                var p = new Vec2(center.x + (float)(System.Math.Cos(a) * radius),
                                 center.y + (float)(System.Math.Sin(a) * radius));
                vs.Add(To3Cap(ClampBelow(p, R)));
            }
            for (int i = 0; i < sides; i++)
            {
                ts.Add(c); ts.Add(c + 1 + i); ts.Add(c + 1 + (i + 1) % sides);
            }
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
            var mesh = tf.GetComponent<MeshFilter>().sharedMesh;
            if (mesh == null) { mesh = new Mesh(); tf.GetComponent<MeshFilter>().sharedMesh = mesh; }
            mesh.Clear();
            mesh.vertices = vs.ToArray();
            mesh.triangles = ts.ToArray();
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
        }

        // 每帧把容器摆到行星中心的渲染帧坐标。返回是否成功。
        // 优先从 collider chunk transform 反推（旧 mod 已验证的量级正确方式），
        // 失败再退回日心系换算。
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
