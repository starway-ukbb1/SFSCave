using System.Collections.Generic;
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
                wallMat.color = new Color(0f, 0f, 0f, 0.7f);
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

        public static void UpdateRedViz(GameObject parent, double[] theta, double[] rSurf,
            List<Span>[] cavities, Vector2 offset)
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

            // 所有上覆实体层都算红区：地壳 + 各层悬空岛。
            // 灯泡模型里它们同属"被笔画围住的阴影"，悬空岛只是红区的另一种形态。
            CaveShape.BuildAllBandsMesh(theta, rSurf, cavities, offset,
                CaveConfig.debugColliderZOffset, CaveConfig.minRedThickness,
                out var verts, out var tris);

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
    }
}
