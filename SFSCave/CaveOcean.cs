using System.Collections.Generic;
using SFS.World;
using SFS.WorldBase;
using UnityEngine;

namespace SFSCave
{

    public static class CaveOcean
    {
        const string ChildName = "CaveOcean.Body";
        const float Z = 0.35f;           // 海洋水体网格 z 偏移
        // 水带排序沉到地形之下：地形实心扇形只到海底 R+h，水带画在 [R+h, R]，
        //   径向首尾相接不重叠 → 降到地形之下不会盖住海水。
        const int SortingOrder = -1;

        const double WINDOW_DEG = 8.0;   // 玩家角度窗口半宽（±8°，足够覆盖地下视野）
        const double STEP_M = 4.0;       // 采样间距（米）——4m 足够贴合海岸线，比 2m 省一半

        static readonly Color Shallow = new Color(0.16f, 0.52f, 0.82f, 1f);
        static readonly Color Deep = new Color(0.05f, 0.18f, 0.48f, 1f);
        const float DepthRef = 5000f;

        static Material mat;
        static Material Material
        {
            get
            {
                if (mat != null) return mat;
                var sh = Shader.Find("Sprites/Default") ?? Shader.Find("Unlit/Color");
                if (sh == null) return null;
                mat = new Material(sh);
                mat.color = Color.white;
                return mat;
            }
        }

        static GameObject root;
        static void EnsureRoot()
        {
            if (root != null) return;
            root = new GameObject("SFSCave.OceanBody");
            UnityEngine.Object.DontDestroyOnLoad(root);
        }

        // 以玩家角度为中心重建窗口内的水体网格。
        static void Rebuild(Planet p, double centerAngle)
        {
            if (p == null || p.data == null || !p.data.hasWater) { Clear(); return; }
            var m = Material;
            if (m == null) { Clear(); return; }
            EnsureRoot();

            double R = p.Radius;
            double half = WINDOW_DEG * System.Math.PI / 180.0;
            double dAng = STEP_M / R;                 // 4m 对应的角度步长
            int n = (int)(2.0 * half / dAng) + 1;
            if (n < 2) n = 2;

            var theta = new double[n];
            for (int i = 0; i < n; i++)
                theta[i] = centerAngle - half + 2.0 * half * i / (n - 1);

            // 批量查询高度（含 oceanMask 下压的成品地表）：clamp:false 不吃 P5 hook。
            // 旁路 P7 抬高场（置 geometrySampling，与 CaveBuilder 取原生基准同源）：
            //   海洋判定必须基于【原生海底 → 海面 R】，与抬高造岛无关——抬高只是在 R 之上堆陆地，
            //   不该把原生海域的 h 从负抬成正、导致 wet=h<0 失效、那片海域不再画水。
            bool prevSampling = CaveState.geometrySampling;
            CaveState.geometrySampling = true;
            double[] h;
            try { h = p.GetTerrainHeightAtAngles(theta, false); }
            catch (System.Exception ex) { UnityEngine.Debug.LogWarning("[OCEAN] GetTerrainHeightAtAngles EXC n=" + n + " : " + ex.Message); Clear(); return; }
            finally { CaveState.geometrySampling = prevSampling; }

            var vs = new List<Vector3>();
            var ts = new List<int>();
            var cs = new List<Color32>();
            var rSurf = new double[n];
            var wet = new bool[n];
            for (int i = 0; i < n; i++)
            {
                rSurf[i] = R + h[i];
                wet[i] = h[i] < -1e-6;   // h<0 判海
            }

            int wetCount = 0;
            for (int k = 1; k < n; k++)
            {
                bool aOcean = wet[k - 1], bOcean = wet[k];
                if (wet[k - 1]) wetCount++;
                if (!aOcean && !bOcean) continue;

                double ra = aOcean ? rSurf[k - 1] : R;
                double rb = bOcean ? rSurf[k] : R;
                if (ra > R) ra = R;
                if (rb > R) rb = R;
                double thA = theta[k - 1], thB = theta[k];

                int i0 = vs.Count;
                AddVert(vs, cs, thA, R, R);
                AddVert(vs, cs, thB, R, R);
                AddVert(vs, cs, thB, rb, R);
                AddVert(vs, cs, thA, ra, R);
                ts.Add(i0); ts.Add(i0 + 1); ts.Add(i0 + 2);
                ts.Add(i0); ts.Add(i0 + 2); ts.Add(i0 + 3);
            }
            UnityEngine.Debug.Log($"[SFSCave][OCEAN] window rebuild center={centerAngle * 180.0 / System.Math.PI:F1}° n={n} step={STEP_M}m wet={wetCount}/{n} verts={vs.Count}");

            var tf = root.transform.Find(ChildName);
            if (vs.Count == 0) { if (tf != null) Object.Destroy(tf.gameObject); return; }
            if (tf == null)
            {
                var child = new GameObject(ChildName);
                child.transform.SetParent(root.transform, false);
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
            mesh.colors32 = cs.ToArray();
            mesh.RecalculateBounds();
        }

        static void AddVert(List<Vector3> vs, List<Color32> cs, double th, double radius, double R)
        {
            vs.Add(new Vector3((float)(radius * System.Math.Cos(th)),
                               (float)(radius * System.Math.Sin(th)), Z));
            float depth = (float)(R - radius);
            float t = Mathf.Clamp01(depth / DepthRef);
            Color c = Color.Lerp(Shallow, Deep, t);
            cs.Add(new Color32((byte)(Mathf.Clamp01(c.r) * 255f),
                               (byte)(Mathf.Clamp01(c.g) * 255f),
                               (byte)(Mathf.Clamp01(c.b) * 255f), 255));
        }

        // 水带覆盖判定：原生是海(h<0) 且 rad≤海面R → 自制水带覆盖。
        //   旁路 P7 抬高场（与 Rebuild 判海同源）——抬高造岛不改变"这里原本是不是海"，
        //   所以挖空浮空岛根部露出的原海域仍判为水，浮力/入水优先服从它。
        public static bool InBand(Planet p, double x, double y)
        {
            if (p == null || p.data == null || !p.data.hasWater) return false;
            double R = p.Radius;
            double rad = System.Math.Sqrt(x * x + y * y);
            if (rad > R) return false;                       // 海面以上不是水带
            double th = System.Math.Atan2(y, x);
            bool prev = CaveState.geometrySampling;
            CaveState.geometrySampling = true;
            double h;
            try { h = p.GetTerrainHeightAtAngle(th, false); }
            catch { h = 0; }
            finally { CaveState.geometrySampling = prev; }
            return h < -1e-6 && rad >= R + h;                // 原生海底≤rad≤海面R
        }

        static Planet builtPlanet;
        static double builtCenter;
        static double LastAngle(Planet p)
        {
            var loc = WorldView.main != null ? WorldView.main.ViewLocation : null;
            if (loc == null || loc.planet != p) return double.NaN;
            return loc.position.AngleRadians;
        }

        // 每帧：跟随行星中心 + 地下模式显隐 + 玩家移动超阈值时重建窗口。
        public static void Tick(Planet p)
        {
            EnsureRoot(); // 必须在最前：root 由 Rebuild 创建，但 Rebuild 又在 Tick 内触发，
                          //   若此处 root==null 就 return 会造成"永不 Rebuild → root 永不创建"死锁 → 水带消失。
            if (p == null || WorldView.main == null) { root.SetActive(false); return; }
            var c = WorldView.ToLocalPosition(default(Double2));
            root.transform.position = new Vector3(c.x, c.y, 0f);

            var loc = WorldView.main.ViewLocation;
            if (loc == null || loc.planet != p) { root.SetActive(false); return; }
            double surfH;
            try { surfH = p.GetTerrainHeightAtAngle(loc.position.AngleRadians, false); }
            catch (System.Exception ex) { UnityEngine.Debug.LogWarning("[OCEAN] surfH exc: " + ex.Message); surfH = 0; }
            bool underground = loc.Height < surfH;
            if (!underground) { root.SetActive(false); return; }

            double ang = loc.position.AngleRadians;
            double rebuildThresh = (WINDOW_DEG * 0.4) * System.Math.PI / 180.0; // 移动超窗口40%才重建
            bool needRebuild = builtPlanet != p || double.IsNaN(builtCenter) ||
                System.Math.Abs(AngleDelta(ang, builtCenter)) > rebuildThresh;
            if (needRebuild)
            {
                builtPlanet = p;
                builtCenter = ang;
                Rebuild(p, ang);
            }
            root.SetActive(true);
        }

        static double AngleDelta(double a, double b)
        {
            double d = a - b;
            while (d > System.Math.PI) d -= 2 * System.Math.PI;
            while (d < -System.Math.PI) d += 2 * System.Math.PI;
            return d;
        }

        public static void Clear()
        {
            builtPlanet = null; builtCenter = double.NaN;
            if (root == null) return;
            var tf = root.transform.Find(ChildName);
            if (tf != null) Object.Destroy(tf.gameObject);
        }
    }
}
