using System.Collections.Generic;
using SFS.WorldBase;
using UnityEngine;

namespace SFSCave
{
    // 笔画轨迹可视化：把所有笔画的"管"画成黑色实体带，压在最高图层。
    //
    // 容器 GameObject 由 CaveBrush 持有，每帧被摆到行星中心
    //   WorldView.ToLocalPosition(planet.GetSolarSystemPosition())
    // 所以网格顶点直接写行星本地坐标即可 —— 浮动原点靠每帧重定位跟随，不去订阅事件，
    // 省掉"订阅/退订时机"这类容易漏的坑（原生是订阅 positionOffset.OnChange 的）。
    //
    // 只在 CaveStore.Version 变化时重建网格，不是每帧重算。
    public static class CaveStrokeViz
    {
        const string ChildName = "CaveStrokeViz";

        static Material blackMat;

        public static Material BlackMaterial
        {
            get
            {
                if (blackMat != null) return blackMat;

                Shader sh = Shader.Find("Sprites/Default")
                         ?? Shader.Find("Unlit/Color")
                         ?? Shader.Find("Standard");
                if (sh == null)
                {
                    CaveLog.Warn("找不到可用 Shader，笔画轨迹可视化关闭。");
                    return null;
                }

                blackMat = new Material(sh);
                // v0.4.22：拖拽涂色带改【纯灰】——岩体暗色在地下对比度不足，
                // 玩家看不清笔刷轨迹。颜色走配置 strokePreviewColor，便于微调深浅。
                blackMat.color = CaveConfig.dragPreviewOnly
                    ? CaveConfig.strokePreviewColor
                    : CaveConfig.strokeColor;
                // 【不要】写死 renderQueue。
                // sortingOrder 只在同一 renderQueue 里生效 —— 之前写 4000，
                // 而地形材质在更低的队列，黑带于是永远后画、永远压在地形上，
                // sortingOrder 调到多低都没用。改为每次重建时跟地形材质同队列。
                return blackMat;
            }
        }

        // 拖拽预览专用：只画 pending 那一笔，不用整个 ActiveList。
        // 涂色带在拖拽中存在，松手后由 CaveBrush 清掉（洞已经渲染出来）。
        public static void RebuildPending(GameObject container, Planet planet)
        {
            if (container == null || planet == null) return;
            Material mat = BlackMaterial;
            if (mat == null) return;
            mat.renderQueue = TerrainRenderQueue(container);

            var stroke = CaveStore.GetPending(planet);
            var vs = new List<Vector3>();
            var ts = new List<int>();
            float z = CaveConfig.strokeVizZOffset;

            if (stroke != null && stroke.theta != null && stroke.theta.Length >= 2)
            {
                float t = (float)(stroke.halfThickness > 0 ? stroke.halfThickness : CaveConfig.tubeHalfThickness);
                int n = stroke.theta.Length;
                var left = new Vector2[n];
                var right = new Vector2[n];
                for (int i = 0; i < n; i++)
                {
                    Vector2 p = CaveShape.Polar(stroke.theta[i], stroke.radius[i]);
                    Vector2 prev = (i > 0) ? CaveShape.Polar(stroke.theta[i - 1], stroke.radius[i - 1]) : p;
                    Vector2 next = (i < n - 1) ? CaveShape.Polar(stroke.theta[i + 1], stroke.radius[i + 1]) : p;
                    Vector2 dir = next - prev;
                    if (dir.sqrMagnitude < 1e-6f) dir = Vector2.up;
                    dir.Normalize();
                    Vector2 nrm = new Vector2(-dir.y, dir.x);
                    left[i] = p + nrm * t;
                    right[i] = p - nrm * t;
                }
                for (int i = 0; i + 1 < n; i++)
                {
                    int a = vs.Count; vs.Add(ToV3(left[i], z));
                    int b = vs.Count; vs.Add(ToV3(left[i + 1], z));
                    int c = vs.Count; vs.Add(ToV3(right[i + 1], z));
                    int d = vs.Count; vs.Add(ToV3(right[i], z));
                    ts.Add(a); ts.Add(b); ts.Add(c);
                    ts.Add(a); ts.Add(c); ts.Add(d);
                }
                // 圆笔头：首尾各一个 12 边形圆盘，半径=t。单面三角。
                AddDisk(vs, ts, CaveShape.Polar(stroke.theta[0], stroke.radius[0]), t, z, 12);
                AddDisk(vs, ts, CaveShape.Polar(stroke.theta[n - 1], stroke.radius[n - 1]), t, z, 12);
            }
            ApplyMesh(container, vs, ts, mat);
        }

        static void AddDisk(List<Vector3> vs, List<int> ts, Vector2 center, float radius, float z, int sides)
        {
            int c = vs.Count;
            vs.Add(ToV3(center, z));
            for (int i = 0; i < sides; i++)
            {
                double a = System.Math.PI * 2.0 * i / sides;
                vs.Add(ToV3(center + new Vector2((float)(System.Math.Cos(a) * radius),
                                                  (float)(System.Math.Sin(a) * radius)), z));
            }
            for (int i = 0; i < sides; i++)
            {
                ts.Add(c);
                ts.Add(c + 1 + i);
                ts.Add(c + 1 + (i + 1) % sides);
            }
        }

        static void ApplyMesh(GameObject container, List<Vector3> vs, List<int> ts, Material mat)
        {
            Transform tf = container.transform.Find(ChildName);
            if (vs.Count == 0)
            {
                if (tf != null) Object.Destroy(tf.gameObject);
                return;
            }
            if (tf == null)
            {
                var child = new GameObject(ChildName);
                child.transform.SetParent(container.transform, worldPositionStays: false);
                child.AddComponent<MeshFilter>();
                var mr = child.AddComponent<MeshRenderer>();
                mr.sharedMaterial = mat;
                mr.sortingLayerName = "Default";
                mr.sortingOrder = CaveConfig.dragPreviewOnly
                    ? CaveConfig.terrainSortingOrder + 1
                    : CaveConfig.strokeSortingOrder;
                tf = child.transform;
            }
            var mf = tf.GetComponent<MeshFilter>();
            var mesh = mf.sharedMesh;
            if (mesh == null) { mesh = new Mesh(); mf.sharedMesh = mesh; }
            mesh.Clear();
            mesh.vertices = vs.ToArray();
            mesh.triangles = ts.ToArray();
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
        }

        public static void Rebuild(GameObject container, Planet planet)
        {
            if (container == null || planet == null) return;

            Material mat = BlackMaterial;
            if (mat == null) return;

            // 与地形材质同 renderQueue，sortingOrder 才有资格参与排序
            mat.renderQueue = TerrainRenderQueue(container);

            var list = CaveStore.ActiveList(planet);
            var vs = new List<Vector3>();
            var ts = new List<int>();
            float z = CaveConfig.strokeVizZOffset;

            if (list != null)
            {
                float fallback = (float)CaveConfig.tubeHalfThickness;
                float scale = CaveConfig.strokeVizScale > 0 ? CaveConfig.strokeVizScale : 1f;

                foreach (var st in list)
                {
                    float t = (st.halfThickness > 0 ? (float)st.halfThickness : fallback) * scale;
                    int n = st.theta.Length;
                    if (n < 2) continue;            // 单点画不出带，跳过

                    // 【渲染层】裁剪：地表以上的点不画。
                    // 只在显示层做，洞穴本身照挖 —— 逻辑层不做任何丢弃，
                    // 否则会连带把洞也挖不出来。
                    double[] hs = planet.GetTerrainHeightAtAngles(st.theta, false);
                    var below = new bool[n];
                    for (int i = 0; i < n; i++)
                        below[i] = st.radius[i] < planet.Radius + hs[i];

                    var left = new Vector2[n];
                    var right = new Vector2[n];

                    for (int i = 0; i < n; i++)
                    {
                        Vector2 p = CaveShape.Polar(st.theta[i], st.radius[i]);
                        Vector2 prev = (i > 0) ? CaveShape.Polar(st.theta[i - 1], st.radius[i - 1]) : p;
                        Vector2 next = (i < n - 1) ? CaveShape.Polar(st.theta[i + 1], st.radius[i + 1]) : p;

                        Vector2 dir = next - prev;
                        if (dir.sqrMagnitude < 1e-6f) dir = Vector2.up;
                        dir.Normalize();

                        Vector2 nrm = new Vector2(-dir.y, dir.x);
                        left[i] = p + nrm * t;
                        right[i] = p - nrm * t;
                    }

                    for (int i = 0; i + 1 < n; i++)
                    {
                        // 两端都在地表以下才画，避免出现悬在空中的黑线
                        if (!below[i] || !below[i + 1]) continue;

                        int a = vs.Count; vs.Add(ToV3(left[i], z));
                        int b = vs.Count; vs.Add(ToV3(left[i + 1], z));
                        int c = vs.Count; vs.Add(ToV3(right[i + 1], z));
                        int d = vs.Count; vs.Add(ToV3(right[i], z));

                        ts.Add(a); ts.Add(b); ts.Add(c);
                        ts.Add(a); ts.Add(c); ts.Add(d);
                    }
                }
            }

            Transform tf = container.transform.Find(ChildName);

            if (vs.Count == 0)
            {
                if (tf != null) Object.Destroy(tf.gameObject);
                return;
            }

            if (tf == null)
            {
                var child = new GameObject(ChildName);
                child.transform.SetParent(container.transform, worldPositionStays: false);
                child.AddComponent<MeshFilter>();
                var mr = child.AddComponent<MeshRenderer>();
                mr.sharedMaterial = mat;
                mr.sortingLayerName = "Default";
                // 拖拽预览（地形不挖）：带要画在地形【上面】才看得见涂色。
                // 非预览模式：画在地形下面，只有洞里的部分露出来（原行为）。
                mr.sortingOrder = CaveConfig.dragPreviewOnly
                    ? CaveConfig.terrainSortingOrder + 1
                    : CaveConfig.strokeSortingOrder;
                tf = child.transform;
            }

            var mf = tf.GetComponent<MeshFilter>();
            var mesh = mf.sharedMesh;
            if (mesh == null) { mesh = new Mesh(); mf.sharedMesh = mesh; }

            mesh.Clear();
            mesh.vertices = vs.ToArray();
            mesh.triangles = ts.ToArray();
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();

            CaveLog.Verbose($"笔画轨迹重建：{vs.Count} 顶点 / {ts.Count / 3} 三角");
        }

        static Vector3 ToV3(Vector2 v, float z)
        {
            return new Vector3(v.x, v.y, z);
        }

        // 取地形材质的 renderQueue。trace 容器就挂在行星地形根节点下，
        // 随便抓一个子 Renderer 的 sharedMaterial 即可。
        static int TerrainRenderQueue(GameObject container)
        {
            Transform root = container != null ? container.transform.parent : null;
            if (root != null)
            {
                var r = root.GetComponentInChildren<MeshRenderer>();
                if (r != null && r.sharedMaterial != null) return r.sharedMaterial.renderQueue;
            }
            return 3000;   // Sprites/Default 的默认队列，兜底
        }
    }
}
