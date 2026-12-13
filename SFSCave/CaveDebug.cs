using System.Collections.Generic;
using SFS.World;
using SFS.WorldBase;
using UnityEngine;
using CaveGeom;

namespace SFSCave
{
    // 调试可视化：把两种 collider 的真实几何画成线框，叠加在笔迹上对比对位。
    // F9 切换。三种颜色：
    //   青色 = 自建 EdgeCollider2D（洞壁 U 形 + 补偿弧）
    //   品红 = 原生 PolygonCollider2D 地表段（高度场碰撞边界，points[1..11]）
    //   橙色 = 自建碰撞矩形（含岩石侧外扩 2m）—— 查空气碰撞时看实体带有没有侵入洞腔
    //   笔迹本身仍由 CaveStrokeViz 叠加显示
    // 所有点还原成行星本地坐标（collider 局部 + chunk offset），与笔迹同系。
    // 线宽必须远小于段长：原生地表点间距约 2m，自建端帽弧段可低到 ~1m，
    // 用 4m 宽会把每段画成径向辐条（放射梳齿），故两种线都用 0.3m 半宽。
    public static class CaveDebug
    {
        public static bool Enabled;
        const string ChildName = "CaveDebug.Colliders";
        const float Z = -2f; // 比笔迹(-1)更靠前
        static Material coreMat, auxMat, bridgeMat, expandMat;

        static Material MakeMat(Color c)
        {
            var sh = Shader.Find("Sprites/Default") ?? Shader.Find("Unlit/Color") ?? Shader.Find("Standard");
            if (sh == null) return null;
            var m = new Material(sh); m.color = c; return m;
        }

        // 画一串折线为线段网格（每两点一个 quad），加到 vs/ts
        static void AddPolyline(List<Vector3> vs, List<int> ts, List<Vec2> pts, float w)
        {
            for (int i = 0; i + 1 < pts.Count; i++)
            {
                float dx = (float)(pts[i + 1].x - pts[i].x), dy = (float)(pts[i + 1].y - pts[i].y);
                float len = Mathf.Sqrt(dx * dx + dy * dy);
                if (len < 1e-4f) continue;
                float nx = -dy / len * w, ny = dx / len * w;
                int b = vs.Count;
                vs.Add(new Vector3((float)(pts[i].x + nx), (float)(pts[i].y + ny), Z));
                vs.Add(new Vector3((float)(pts[i].x - nx), (float)(pts[i].y - ny), Z));
                vs.Add(new Vector3((float)(pts[i + 1].x + nx), (float)(pts[i + 1].y + ny), Z));
                vs.Add(new Vector3((float)(pts[i + 1].x - nx), (float)(pts[i + 1].y - ny), Z));
                ts.Add(b); ts.Add(b + 2); ts.Add(b + 3);
                ts.Add(b); ts.Add(b + 3); ts.Add(b + 1);
            }
        }

        static void ApplyMesh(GameObject container, List<Vector3> vs, List<int> ts, Material mat)
        {
            Transform tf = container.transform.Find(ChildName);
            if (vs.Count == 0) { if (tf != null) Object.Destroy(tf.gameObject); return; }
            if (tf == null)
            {
                var child = new GameObject(ChildName);
                child.transform.SetParent(container.transform, false);
                child.AddComponent<MeshFilter>();
                var mr = child.AddComponent<MeshRenderer>();
                mr.sharedMaterial = mat;
                mr.sortingLayerName = "Default";
                mr.sortingOrder = 12;
                tf = child.transform;
            }
            var mf = tf.GetComponent<MeshFilter>();
            var mesh = mf.sharedMesh;
            if (mesh == null) { mesh = new Mesh(); mf.sharedMesh = mesh; }
            mesh.Clear();
            mesh.vertices = vs.ToArray();
            mesh.triangles = ts.ToArray();
            mesh.RecalculateBounds();
        }

        // 重建 debug 网格。四色：青=洞壁 黄=补偿弧 品红=原生高度场 橙=外扩后的实体碰撞矩形
        public static void Rebuild(GameObject container, List<List<Vec2>> coreLines,
            List<List<Vec2>> wallLines, List<List<Vec2>> bridgeLines, List<List<Vec2>> expandLines)
        {
            if (container == null) return;
            if (coreMat == null) coreMat = MakeMat(new Color(0.2f, 0.9f, 0.95f, 0.9f)); // 青=洞壁
            if (auxMat == null) auxMat = MakeMat(new Color(1f, 0.2f, 0.8f, 0.9f));       // 品红=原生高度场
            if (bridgeMat == null) bridgeMat = MakeMat(new Color(1f, 0.85f, 0.1f, 0.95f)); // 黄=补偿弧
            if (expandMat == null) expandMat = MakeMat(new Color(1f, 0.45f, 0.05f, 0.95f)); // 橙=外扩实体带

            // 半宽 0.3m（全宽 0.6m），远小于段长，避免径向辐条。
            var cv = new List<Vector3>(); var ct = new List<int>();
            foreach (var line in wallLines) AddPolyline(cv, ct, line, 0.3f);
            var bv = new List<Vector3>(); var bt = new List<int>();
            foreach (var line in bridgeLines) AddPolyline(bv, bt, line, 0.3f);
            var av = new List<Vector3>(); var at = new List<int>();
            foreach (var line in coreLines) AddPolyline(av, at, line, 0.3f);
            var ev = new List<Vector3>(); var et = new List<int>();
            if (expandLines != null)
                foreach (var line in expandLines) AddPolyline(ev, et, line, 0.3f);

            ApplyMeshNamed(container, "CaveDebug.Core", cv, ct, coreMat);     // 青=洞壁
            ApplyMeshNamed(container, "CaveDebug.Bridge", bv, bt, bridgeMat); // 黄=补偿弧
            ApplyMeshNamed(container, "CaveDebug.Aux", av, at, auxMat);       // 品红=高度场
            ApplyMeshNamed(container, "CaveDebug.Expand", ev, et, expandMat); // 橙=外扩实体带
        }

        static void ApplyMeshNamed(GameObject container, string name, List<Vector3> vs, List<int> ts, Material mat)
        {
            Transform tf = container.transform.Find(name);
            if (vs.Count == 0) { if (tf != null) Object.Destroy(tf.gameObject); return; }
            if (tf == null)
            {
                var child = new GameObject(name);
                child.transform.SetParent(container.transform, false);
                child.AddComponent<MeshFilter>();
                var mr = child.AddComponent<MeshRenderer>();
                mr.sharedMaterial = mat;
                mr.sortingLayerName = "Default";
                mr.sortingOrder = 12;
                tf = child.transform;
            }
            var mf = tf.GetComponent<MeshFilter>();
            var mesh = mf.sharedMesh;
            if (mesh == null) { mesh = new Mesh(); mf.sharedMesh = mesh; }
            mesh.Clear();
            mesh.vertices = vs.ToArray();
            mesh.triangles = ts.ToArray();
            mesh.RecalculateBounds();
        }

        public static void Clear(GameObject container)
        {
            if (container == null) return;
            var a = container.transform.Find("CaveDebug.Core"); if (a != null) Object.Destroy(a.gameObject);
            var b = container.transform.Find("CaveDebug.Aux"); if (b != null) Object.Destroy(b.gameObject);
            var c = container.transform.Find("CaveDebug.Bridge"); if (c != null) Object.Destroy(c.gameObject);
            var d = container.transform.Find("CaveDebug.Expand"); if (d != null) Object.Destroy(d.gameObject);
        }
    }
}
