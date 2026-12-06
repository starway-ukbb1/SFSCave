using System.Collections.Generic;
using SFS.WorldBase;
using UnityEngine;

namespace SFSCave
{
    // 自建碰撞体可视化：把红区 PolygonCollider2D 覆盖的区域画成实体色块。
    //
    // 存在的意义：红区到底生成了几块、连不连通、有没有被井口破口切断，
    // 光看地形根本判断不出来。画出来才能肉眼验证——这是本 mod 最该被看见的东西。
    //
    // 注意：这里画的是「几何」，不是把 collider.points 直接画出来。
    // 二者来源相同（同一份 theta/b/rSurf），若出现画得出来但撞不上的情况，就是 SetPath 那步出问题了。
    public static class CaveDebugViz
    {
        const string ChildName = "CaveRedViz";

        static Material redMat;

        // 洞穴内壁材质，取自 VoxelCave 地下模式（CaveCarver.cs:GetHoleMat）：
        //   Sprites/Default + 1×1 白贴图，纯黑 alpha 0.7，双面靠双绕序保证。
        // 半透明是为了能透出洞穴结构层次。
        static Material wallMat;

        // 洞内壁/黑底/涂色带用的材质缓存：按 行星+深度层 分开。
        // v0.4.18：从纯黑改成【岩体贴图 × 暗色】——用 CaveGeoTexture 的层贴图
        // （已含岩体本色 + 温度辉光），叠一个暗 tint，比地表暗但保留岩石纹理。
        static readonly Dictionary<string, Material> wallCache = new Dictionary<string, Material>();

        public static Material CaveWallMaterialFor(Planet planet, int layer)
        {
            Shader sh = Shader.Find("Sprites/Default") ?? Shader.Find("Hidden/InternalErrorShader");
            if (sh == null) return null;

            string key = (planet != null ? planet.codeName : "?") + "#" + layer;
            if (wallCache.TryGetValue(key, out var cached) && cached != null) return cached;

            var mat = new Material(sh);
            var tex = CaveGeoTexture.Get(planet, layer);
            if (tex != null) mat.mainTexture = tex;
            // 暗色 tint：alpha 保留 0.7 透出层次，RGB 压到 ~45% 亮度
            mat.color = new Color(
                CaveConfig.caveWallDark, CaveConfig.caveWallDark, CaveConfig.caveWallDark, 0.7f);
            wallCache[key] = mat;
            return mat;
        }

        // 兼容旧调用（无 planet 信息）：给个中性岩体暗色，不含贴图。
        public static Material CaveWallMaterial
        {
            get
            {
                if (wallMat != null) return wallMat;
                Shader sh = Shader.Find("Sprites/Default") ?? Shader.Find("Hidden/InternalErrorShader");
                if (sh == null) return null;
                wallMat = new Material(sh);
                var tex = new Texture2D(1, 1);
                tex.SetPixel(0, 0, Color.white);
                tex.Apply();
                wallMat.mainTexture = tex;
                wallMat.color = new Color(CaveConfig.caveWallDark, CaveConfig.caveWallDark,
                                          CaveConfig.caveWallDark, 0.7f);
                return wallMat;
            }
        }

        public static Material RedMaterial
        {
            get
            {
                if (redMat != null) return redMat;

                Shader sh = Shader.Find("Sprites/Default")
                         ?? Shader.Find("Unlit/Color")
                         ?? Shader.Find("Standard");
                if (sh == null)
                {
                    CaveLog.Warn("找不到可用 Shader，红区碰撞体可视化关闭。");
                    return null;
                }

                redMat = new Material(sh);
                redMat.color = new Color(1f, 0.12f, 0.08f, 0.6f);
                return redMat;
            }
        }

        // v0.4.24：debug 红区直接画【碰撞实际发出的 path】，不再用 band 几何近似。
        // parent = 原生碰撞块 GameObject，paths 里的顶点已是相对它的局部坐标。
        public static void UpdateRedViz(GameObject parent, List<Vector2[]> paths, Vector2 offset)
        {
            if (parent == null) return;
            Transform tf = parent.transform.Find(ChildName);

            if (!CaveConfig.debugDrawColliders)
            {
                if (tf != null) Object.Destroy(tf.gameObject);
                return;
            }

            Material mat = RedMaterial;
            if (mat == null) return;

            CaveShape.BuildMeshFromPaths(paths, new Vector3(offset.x, offset.y, 0f),
                (float)CaveConfig.debugColliderZOffset, out var verts, out var tris);

            if (verts == null || verts.Length == 0)
            {
                if (tf != null) Object.Destroy(tf.gameObject);
                return;
            }

            if (tf == null)
            {
                var go = new GameObject(ChildName);
                go.transform.SetParent(parent.transform, worldPositionStays: false);
                go.layer = parent.layer;
                go.AddComponent<MeshFilter>();
                var mr = go.AddComponent<MeshRenderer>();
                mr.sharedMaterial = mat;
                mr.sortingLayerName = "Default";
                mr.sortingOrder = 20;
                tf = go.transform;
            }

            var mf = tf.GetComponent<MeshFilter>();
            var mesh = mf.sharedMesh;
            if (mesh == null) { mesh = new Mesh(); mf.sharedMesh = mesh; }

            mesh.Clear();
            mesh.vertices = verts;
            mesh.triangles = tris;
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();

            CaveLog.Verbose($"红区可视化更新：{verts.Length} 顶点 / {tris.Length / 3} 三角");
        }

        // v0.4.50：把"形态像细丝但宽度超标未切"的可疑段画成黄色，叠在红区上。
        // suspect 多边形已是 chunk 局部坐标（CaveShape 收集时加了 offset）。
        static Material yellowMat;
        public static void UpdateSuspectViz(GameObject parent, List<CaveShape.SuspectSpur> suspects,
            float z)
        {
            Transform tf = parent != null ? parent.transform.Find(SuspectChildName) : null;
            if (suspects == null || suspects.Count == 0)
            {
                if (tf != null) Object.Destroy(tf.gameObject);
                return;
            }
            if (yellowMat == null)
            {
                Shader sh = Shader.Find("Sprites/Default") ?? Shader.Find("Unlit/Color");
                if (sh == null) return;
                yellowMat = new Material(sh);
                yellowMat.color = new Color(1f, 0.85f, 0.1f, 0.85f);
            }
            var cv = new List<Vector3>();
            var ct = new List<int>();
            foreach (var s in suspects)
            {
                if (s == null || s.poly == null || s.poly.Length < 3) continue;
                CaveShape.BuildMeshFromPaths(new List<Vector2[]> { s.poly },
                    Vector3.zero, z, out var v, out var t);
                int baseIdx = cv.Count;
                if (v != null) cv.AddRange(v);
                if (t != null) foreach (int ti in t) ct.Add(baseIdx + ti);
            }
            if (cv.Count == 0)
            {
                if (tf != null) Object.Destroy(tf.gameObject);
                return;
            }
            if (tf == null)
            {
                var go = new GameObject(SuspectChildName);
                go.transform.SetParent(parent.transform, worldPositionStays: false);
                go.layer = parent.layer;
                go.AddComponent<MeshFilter>();
                var mr = go.AddComponent<MeshRenderer>();
                mr.sharedMaterial = yellowMat;
                mr.sortingLayerName = "Default";
                mr.sortingOrder = 21;
                tf = go.transform;
            }
            var mf = tf.GetComponent<MeshFilter>();
            var mesh = mf.sharedMesh;
            if (mesh == null) { mesh = new Mesh(); mf.sharedMesh = mesh; }
            mesh.Clear();
            mesh.vertices = cv.ToArray();
            mesh.triangles = ct.ToArray();
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
        }

        const string SuspectChildName = "CaveSuspectSpur";
    }
}
