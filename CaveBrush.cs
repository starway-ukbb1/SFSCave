using System;
using System.Collections.Generic;
using SFS.World;
using SFS.WorldBase;
using UnityEngine;
using UnityEngine.UI;

namespace SFSCave
{
    // 屏幕固定像素笔刷。
    //
    // 反馈图形：ScreenSpaceOverlay 的 Canvas 上放一个圆环 Image。
    //   屏幕空间 = 天然是"固定像素"，缩放不影响笔刷大小，这是最简单也最可靠的做法。
    //
    // 坐标链路（关键）：
    //   鼠标屏幕点 → 相机射线 → z=0 平面 → 渲染帧世界坐标
    //   → 减去 WorldView.ToLocalPosition(planet.GetSolarSystemPosition()) 得行星本地坐标
    //   两者同处渲染帧，浮动原点 positionOffset 自动抵消，不需要手动补偿。
    //
    // 三阶段（先渲染、再重建）：
    //   拖拽中 UpdateStroke()  —— 挂 pending + 只渲染
    //   松手   CommitStroke()  —— 进持久列表 + 渲染 + 重建碰撞体
    public class CaveBrush : MonoBehaviour
    {
        Canvas canvas;
        RectTransform brushRect;
        Image brushImage;
        Sprite ringSprite;

        bool active;
        bool wasDown;
        List<Vector2> points;
        Vector2 lastScreen;      // 上一个笔画点的屏幕坐标，用于按像素步长采样
        double strokeHalfThickness;   // 本条笔画的管半厚度（由屏幕半径换算，整条保持一致）
        Planet planet;

        // 笔画轨迹可视化容器
        GameObject strokeVizGo;
        int lastStrokeVersion = -1;
        Planet lastStrokePlanet;

        // 挖掘模式开启时置 true，用于屏蔽 SFS 的「左键拖拽 = 平移相机」。
        // 反编译事实：PlayerController.OnDrag 做的是
        //     cameraOffset.Value += data.DeltaWorld(0f);
        // 平移量恰好等于拖拽的世界位移 → 光标下的地形纹丝不动 → 整条笔画被挤成一个点。
        // 绑到「挖掘模式」而不是「按键按下」，是为了避开脚本执行顺序问题：
        // SFS 的输入处理和本 Update() 谁先跑不确定，绑按下状态会漏掉第一帧。
        public static bool SuppressPan;

        void Awake()
        {
            CaveLog.Info($"笔刷就绪。按 {CaveConfig.brushToggleKey} 开关挖掘模式，按住左键开挖。");
        }

        void Update()
        {
            try { Tick(); }
            catch (System.Exception e) { CaveLog.Ex(e, "CaveBrush.Update"); }
        }

        // ---------------- 屏幕左上角耗时叠加 ----------------
        float fpsSmoothed = 60f;

        void OnGUI()
        {
            // v0.4.24：红区 debug 从编译期开关改成运行时按钮，永远可见。
            if (GUI.Button(new Rect(Screen.width - 166f, 10f, 156f, 24f),
                    "红区 debug " + (CaveConfig.debugDrawColliders ? "开" : "关")))
            {
                CaveConfig.debugDrawColliders = !CaveConfig.debugDrawColliders;
                CaveRuntime.RefreshRedViz(planet);
            }

            // v0.4.58：运行时切换洞壁 uv.y 模式，循环 depth，找不条纹又不纯色的值。
            if (GUI.Button(new Rect(Screen.width - 166f, 66f, 156f, 24f),
                    "洞壁UV " + (CaveConfig.caveWallRadialUv ? "深" + CaveConfig.caveWallUvDepth.ToString("0") : "绝对r")))
            {
                if (!CaveConfig.caveWallRadialUv)
                    CaveConfig.caveWallRadialUv = true;   // 首次点：进相对洞深模式
                else
                {
                    float[] depths = { 50f, 200f, 1000f, 5000f, 20000f, -1f };
                    int idx = -1;
                    for (int i = 0; i < depths.Length; i++)
                        if (System.Math.Abs(depths[i] - CaveConfig.caveWallUvDepth) < 0.5f) { idx = i; break; }
                    idx = (idx + 1) % depths.Length;
                    if (depths[idx] < 0f)
                        CaveConfig.caveWallRadialUv = false;   // 最后一项：回退绝对半径
                    else
                        CaveConfig.caveWallUvDepth = depths[idx];
                }
                if (planet != null) CaveRuntime.ForceRebuildVisual(planet);
            }

            // v0.4.50：标可疑细丝（漏网段）——强制重算碰撞以重新收集，再重画红/黄
            if (GUI.Button(new Rect(Screen.width - 166f, 38f, 156f, 24f),
                    "标可疑丝 " + (CaveConfig.markSuspectSpurs ? "开" : "关")))
            {
                CaveConfig.markSuspectSpurs = !CaveConfig.markSuspectSpurs;
                if (planet != null)
                {
                    CaveConfig.debugDrawColliders = true;
                    CaveRuntime.ForceRebuildColliders(planet);
                    CaveRuntime.RefreshRedViz(planet);
                }
            }

            if (!CaveConfig.showTimingOverlay) return;

            fpsSmoothed = Mathf.Lerp(fpsSmoothed, 1f / Mathf.Max(Time.deltaTime, 1e-4f), 0.1f);

            GUI.Box(new Rect(10f, 10f, 380f, 276f), GUIContent.none);

            float y = 16f;
            Row(ref y, $"SFSCave   挖掘模式 {(active ? "开" : "关")}   [{CaveConfig.brushToggleKey}]");
            Row(ref y, $"FPS {fpsSmoothed:F0}" + (fpsSmoothed < 20f ? "   ← 太低，笔画会被饿死" : ""));
            Row(ref y, $"渲染 {CaveRuntime.lastVisualMs:F1} ms / {CaveRuntime.lastVisualChunks} chunk");
            Row(ref y, $"  有洞 {CaveRuntime.statVisCavityChunks} / 重铺 {CaveRuntime.statVisRebuiltChunks}" +
                       $" · 采样 {CaveRuntime.statVisSampleMs:F0} + 网格 {CaveRuntime.statVisMeshMs:F0} ms");
            string meth = !CaveConfig.bulbColliderModel ? "Band"
                : !CaveConfig.ufModel ? "FloodFill"
                : CaveConfig.ufLocalEnvelope ? "UF-局部包络" : "UF-分层";
            Row(ref y, $"meth {meth}   渲染=碰撞 {(CaveConfig.renderMatchesCollider ? "严格同源" : "旧分离")}");
            Row(ref y, $"重建碰撞体 {CaveRuntime.lastColliderMs:F1} ms / {CaveRuntime.lastColliderChunks}");
            Row(ref y, $"笔画 {CaveStore.ActiveCount(planet)} 条  本条 {points?.Count ?? 0} 点  半厚 {strokeHalfThickness:F1} m");
            if (ringSkew > 2f)
                Row(ref y, $"落点偏差 {ringSkew:F1} px   ← 换算链有偏，看日志");

            // ---- 自建碰撞体扫描汇总（诊断 U 形中心接缝用）----
            y += 6f;
            Row(ref y, "── 碰撞体扫描 ──");
            Row(ref y, $"登记块 {CaveRuntime.statRegisteredChunks}   含顶板 {CaveRuntime.statChunksWithRed}");
            Row(ref y, $"自建 path 总数 {CaveRuntime.statTotalRedPaths}   单块最多 {CaveRuntime.statMaxPathsPerChunk}");
            Row(ref y, $"采样点 {CaveRuntime.statSamplePoints}   空腔点 {CaveRuntime.statCavityPoints}   实体层 {CaveRuntime.statRedLayers}");
            Row(ref y, $"逐块日志 {(CaveConfig.logColliderDetail ? "开(Player.log)" : "关")}");
        }

        static void Row(ref float y, string text)
        {
            GUI.Label(new Rect(18f, y, 340f, 20f), text);
            y += 20f;
        }

        void Tick()
        {
            if (!CaveConfig.enabled)
            {
                CaveConfig.dragLowDetail = false;   // 保险：异常路径也要恢复完整密度
                SetVisible(false);
                return;
            }

            // 行星不管有没有开挖掘模式都要解析 —— 笔画轨迹要一直画着
            planet = WorldView.main != null ? WorldView.main.ViewLocation.planet : null;
            if (planet == null || !CaveRuntime.HasTerrain(planet))
            {
                SetVisible(false);
                ClearStrokeViz();
                return;
            }

            // 地下模式开关：玩家高度 < 0（0 米基准面以下）即视为地下
            if (CaveConfig.undergroundMode)
            {
                bool underground = false;
                try
                {
                    var loc = WorldView.main != null ? WorldView.main.ViewLocation : null;
                    underground = loc != null && loc.planet != null && loc.Height < 0.0;
                    if (underground) CaveRuntime.UpdateUnderground(true, loc.planet, loc.Radius);
                    else CaveRuntime.UpdateUnderground(false, loc != null ? loc.planet : null, 0.0);
                }
                catch (System.Exception) { }
            }

            UpdateStrokeViz();

            if (!CaveConfig.brushEnabled)
            {
                SetVisible(false);
                return;
            }

            if (Input.GetKeyDown(CaveConfig.brushToggleKey))
            {
                active = !active;
                SuppressPan = active && CaveConfig.suppressCameraPan;
                CaveLog.Info("挖掘模式：" + (active ? "开" : "关") +
                             (active ? (CaveConfig.suppressCameraPan ? "（已屏蔽相机拖拽平移，可正常画笔画）" : "（未屏蔽平移，画不出笔画）") : ""));
                if (!active) AbortStroke();
            }

            if (!active)
            {
                SetVisible(false);
                return;
            }

            Camera cam = Camera.main;
            if (cam == null)
            {
                SetVisible(false);
                CaveLog.Warn("Camera.main 为空，笔刷无法定位");
                return;
            }

            EnsureUI();
            SetVisible(true);

            Vector3 mouse = Input.mousePosition;

            // 不论是否在挖都换算一次：环要指着「真正会挖的位置」，
            // 而且凑近看偏差也得在按下前就能看到。
            bool hit = ScreenToPlanetLocal(cam, mouse, planet,
                out Vector2 local, out Vector2 center, out float rayDist);
            if (hit) PlaceRing(cam, mouse, center, local);
            else { brushRect.position = mouse; ringSkew = 0f; }

            bool down = Input.GetMouseButton(0);

            if (down)
            {
                brushImage.color = CaveConfig.brushColorDig;
                if (!wasDown) BeginStroke();

                if (hit)
                {
                    // 整条笔画用同一个半厚度，起笔时按当时的缩放定下来。
                    // 若逐点重算，拖拽途中一缩放，通道就会沿笔画忽粗忽细。
                    if (points != null && points.Count == 0)
                        strokeHalfThickness = ComputeHalfThickness(cam, rayDist);

                    AddPoint(local, mouse);
                }
                else
                {
                    CaveLog.Verbose("射线没打到 z=0 平面，跳过该点");
                }
            }
            else
            {
                brushImage.color = CaveConfig.brushColorIdle;
                if (wasDown) EndStroke();
            }

            wasDown = down;
        }

        // ---------- 坐标换算 ----------
        static bool ScreenToPlanetLocal(Camera cam, Vector3 screen, Planet planet,
            out Vector2 local, out Vector2 center, out float distToPlane)
        {
            local = Vector2.zero;
            center = Vector2.zero;
            distToPlane = 0f;

            Ray ray = cam.ScreenPointToRay(screen);
            var plane = new Plane(Vector3.forward, 0f);   // 地形所在的 z=0 平面
            if (!plane.Raycast(ray, out float dist)) return false;
            distToPlane = dist;

            Vector3 world = ray.GetPoint(dist);
            Vector2 world2 = new Vector2(world.x, world.y);

            // 优先用「按行星半径校验」挑出的中心：登记表里混着不同场景的 chunk，
            // 候选中心不止一个，得挑让光标半径最接近行星半径的那个。
            if (!CaveRuntime.TryGetCenter(planet, world2, out center) &&
                !CaveRuntime.TryGetCenter(planet, out center))
                return false;

            local = world2 - center;
            return true;
        }

        // 反馈环画在【换算出的落点】投影回屏幕的位置，而不是鼠标原始位置。
        //
        // 两者理应重合。不重合就说明「屏幕 → 行星本地」这条链有偏差 ——
        // 相机拿错了 / z=0 平面不对 / 行星中心不对，全都会在这里现形，
        // 而且环从此永远指着真正会挖的位置，不再有「看着在这、挖在别处」的错觉。
        // 偏差超过 2px 就打日志并记进叠加层，歪多少有数，不用再猜。
        float lastSkewLog = -99f;

        void PlaceRing(Camera cam, Vector3 mouse, Vector2 center, Vector2 local)
        {
            Vector3 world = new Vector3(center.x + local.x, center.y + local.y, 0f);
            Vector3 sp = cam.WorldToScreenPoint(world);

            if (sp.z <= 0f) { brushRect.position = mouse; ringSkew = 0f; return; }
            brushRect.position = sp;

            ringSkew = Vector2.Distance(new Vector2(sp.x, sp.y), new Vector2(mouse.x, mouse.y));

            if (ringSkew > 2f && Time.unscaledTime - lastSkewLog > 1f)
            {
                lastSkewLog = Time.unscaledTime;
                CaveLog.Warn($"落点偏差 {ringSkew:F1}px：鼠标({mouse.x:F0},{mouse.y:F0}) → " +
                             $"落点投影({sp.x:F0},{sp.y:F0})，相机={cam.name} 正交={cam.orthographic} " +
                             $"FOV={cam.fieldOfView:F0}");
            }
        }

        // 最近一次的落点偏差（px），给叠加层显示
        public static float ringSkew;

        // 把笔刷的屏幕半径换算成世界半厚度，使挖出来的通道宽度 = 屏幕上看到的圆环大小。
        static double ComputeHalfThickness(Camera cam, float distToPlane)
        {
            float worldPerPixel;
            if (cam.orthographic)
            {
                worldPerPixel = 2f * cam.orthographicSize / Screen.height;
            }
            else
            {
                // 透视相机：z=0 平面处的 世界单位/像素
                worldPerPixel = 2f * distToPlane *
                                Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad) / Screen.height;
            }

            double t = CaveConfig.brushPixelRadius * worldPerPixel;
            return Math.Max(CaveConfig.brushMinHalfThickness,
                   Math.Min(CaveConfig.brushMaxHalfThickness, t));
        }

        // ---------- 笔画采集 ----------
        void BeginStroke()
        {
            points = new List<Vector2>();
            strokeHalfThickness = 0;
            // 拖拽中降采样密度：预览跟手；收笔 CommitStroke 前会恢复完整密度
            CaveConfig.dragLowDetail = true;

            Vector2 c;
            string centerStr = TryGetPlanetCenter(planet, out c)
                ? $"({c.x:F1}, {c.y:F1})"
                : "取不到";
            CaveLog.Info($"起笔 [{planet.codeName}]：行星中心(渲染帧)={centerStr}，半径={planet.Radius:F0}m");
        }

        void AddPoint(Vector2 local, Vector3 screen)
        {
            if (points == null) return;

            if (points.Count > 0)
            {
                // 屏幕像素步长：与缩放无关，任何缩放级别下都能画出平滑折线
                float pix = new Vector2(screen.x - lastScreen.x, screen.y - lastScreen.y).magnitude;
                if (pix < CaveConfig.brushMinPixelStep)
                {
                    CaveLog.Verbose($"笔画点被跳过：位移 {pix:F1}px < brushMinPixelStep {CaveConfig.brushMinPixelStep}px");
                    return;
                }
            }

            // 逻辑层照常记录，不做"地表以上就丢弃"的裁剪。
            // 黑线在天上那一截属于【渲染层】的问题，应在 CaveStrokeViz 里裁，
            // 在这里 return 会连带把洞也挖不出来 —— 别把渲染问题和逻辑混在一起。
            double t = strokeHalfThickness > 0 ? strokeHalfThickness : CaveConfig.tubeHalfThickness;

            // 实时绘制补点：鼠标拖快/转弯时一帧跨几百像素，只采一个点会让相邻笔刷点
            // 世界间距 >> 2t → 圆管断裂 → 每点一个独立空腔/碰撞体（缝+自建体过多）。
            // 在两点间按 <= ratio×t 插值，保证圆管连续重叠。
            if (CaveConfig.brushInterpolate && points.Count > 0 && t > 0)
            {
                Vector2 prev = points[points.Count - 1];
                double worldGap = (local - prev).magnitude;
                double wantStep = CaveConfig.brushInterpSpacingRatio * t;
                if (wantStep > 0 && worldGap > wantStep)
                {
                    int steps = (int)System.Math.Ceiling(worldGap / wantStep);
                    if (steps > CaveConfig.brushInterpMaxPoints) steps = CaveConfig.brushInterpMaxPoints;
                    for (int i = 1; i < steps; i++)
                        points.Add(Vector2.Lerp(prev, local, (float)i / steps));
                    CaveLog.Verbose($"补点：世界间距 {worldGap:F1}m > {wantStep:F1}m，插入 {steps - 1} 点");
                }
            }

            points.Add(local);
            lastScreen = new Vector2(screen.x, screen.y);

            // 诊断：直接看出这一笔落在地表下多深。
            // 若"深度"是负数或荒谬的大数，说明屏幕→行星本地的坐标换算错了。
            double th = Mathf.Atan2(local.y, local.x);
            double rs = planet.Radius + planet.GetTerrainHeightAtAngles(new double[] { th }, false)[0];
            double depth = rs - local.magnitude;

            // 顶板是否存在的判据：管顶 (r + t) 必须还在地表 (rSurf) 以下，
            // 也就是 深度 > 管半厚度。不满足时洞是"通地表"的，按模型不出红。
            bool tooShallow = depth < t;

            CaveLog.Info($"笔画点 {points.Count}: r={local.magnitude:F1}m, 地表={rs:F1}m, " +
                         $"深度={depth:F1}m, 管半厚={t:F1}m" +
                         (depth <= 0 ? "  <- 在地表之上，挖不到东西（坐标换算可疑）" : "") +
                         (tooShallow && depth > 0
                             ? $"  <- 浅于管半厚 {t:F0}m，管顶露出地表 → 该处不出红"
                             : ""));

            CaveRuntime.UpdateStroke(planet, MakeStroke());
        }

        void EndStroke()
        {
            // 收笔：恢复完整采样密度，让 CommitStroke 的重建成最终质量
            CaveConfig.dragLowDetail = false;
            // 拖拽涂色带在洞渲染出来后立即消失（CommitStroke 后面会重建真实 mesh）
            if (CaveConfig.dragPreviewOnly) ClearStrokeViz();
            if (points != null && points.Count >= 1)
            {
                CaveLog.Brush($"收笔：{points.Count} 点 → 提交并重建碰撞体");
                CaveRuntime.CommitStroke(planet, MakeStroke());
            }
            else
            {
                CaveStore.ClearPending(planet);
            }
            points = null;
        }

        void AbortStroke()
        {
            CaveConfig.dragLowDetail = false;
            if (points != null)
            {
                CaveStore.ClearPending(planet);
                CaveRuntime.RenderVisual(planet);
                points = null;
            }
        }

        // Planet.GetSolarSystemPosition() 内部要 WorldTime.main（Planet.cs:217）。
        // 主菜单 / 世界未初始化时 WorldTime.main 为 null，直接调用会每帧抛 NullReference
        // 把日志刷爆。这里挡一层，并且只警告一次。
        static bool warnedNoPlanetCenter = false;
        static bool loggedCenterCompare = false;

        // 优先用从地形 transform 反推的中心（渲染帧，量级正确）；
        // 拿不到才退回日心系换算。首次成功时把两个值都打一次，便于对照。
        static bool TryGetPlanetCenter(Planet planet, out Vector2 center)
        {
            if (CaveRuntime.TryGetCenter(planet, out center))
            {
                if (!loggedCenterCompare)
                {
                    loggedCenterCompare = true;

                    string solar = "取不到";
                    try
                    {
                        if (WorldView.main != null && WorldTime.main != null)
                        {
                            Vector2 s = WorldView.ToLocalPosition(planet.GetSolarSystemPosition());
                            solar = $"({s.x:F1}, {s.y:F1})";
                        }
                    }
                    catch (System.Exception) { }

                    CaveLog.Info($"行星中心对照：地形推得=({center.x:F1}, {center.y:F1})，日心系换算={solar}");
                }
                return true;
            }

            center = Vector2.zero;

            if (planet == null || WorldView.main == null || WorldTime.main == null)
            {
                if (!warnedNoPlanetCenter)
                {
                    warnedNoPlanetCenter = true;
                    CaveLog.Warn("还没有地形 chunk 登记，且 WorldView/WorldTime 不可用，暂不更新");
                }
                return false;
            }

            try
            {
                center = WorldView.ToLocalPosition(planet.GetSolarSystemPosition());
                return true;
            }
            catch (System.Exception e)
            {
                if (!warnedNoPlanetCenter)
                {
                    warnedNoPlanetCenter = true;
                    CaveLog.Warn("取行星中心失败：" + e.Message);
                }
                return false;
            }
        }

        // ---------- 笔画轨迹可视化（黑色，最高图层） ----------
        void UpdateStrokeViz()
        {
            // 拖拽只涂色模式：涂色带只跟 pending 那一笔，松手后由 EndStroke 清掉。
            if (CaveConfig.dragPreviewOnly)
            {
                if (!active || points == null || points.Count == 0)
                {
                    ClearStrokeViz();
                    return;
                }
                if (strokeVizGo == null)
                {
                    strokeVizGo = new GameObject("SFSCave.StrokeViz");
                    Transform root0;
                    if (CaveRuntime.TryGetPlanetRoot(planet, out root0))
                        strokeVizGo.transform.SetParent(root0, worldPositionStays: false);
                    else strokeVizGo.transform.SetParent(transform, worldPositionStays: false);
                    strokeVizGo.transform.localPosition = Vector3.zero;
                    strokeVizGo.transform.localRotation = Quaternion.identity;
                }
                CaveStrokeViz.RebuildPending(strokeVizGo, planet);
                return;
            }

            if (!CaveConfig.debugDrawStrokes)
            {
                ClearStrokeViz();
                return;
            }

            if (strokeVizGo == null)
            {
                strokeVizGo = new GameObject("SFSCave.StrokeViz");
                lastStrokeVersion = -1;
                lastStrokePlanet = null;
            }

            // 【锁定】挂到行星地形根节点下，直接用行星本地坐标。
            // 之前是每帧按"算出来的行星中心"摆位：中心候选一变（登记表里混着
            // 不同场景的 chunk）就整体平移，表现就是黑痕迹随飞船乱飞。
            // 挂到地形根节点后，浮动原点由 SFS 自己的 transform 链跟随，
            // 彻底不用再自己算中心 —— 也就不会再漂。
            Transform root;
            if (CaveRuntime.TryGetPlanetRoot(planet, out root))
            {
                if (strokeVizGo.transform.parent != root)
                {
                    strokeVizGo.transform.SetParent(root, worldPositionStays: false);
                    strokeVizGo.transform.localPosition = Vector3.zero;
                    strokeVizGo.transform.localRotation = Quaternion.identity;
                    lastStrokeVersion = -1;      // 换父节点，强制重建
                }
            }
            else if (strokeVizGo.transform.parent == null)
            {
                strokeVizGo.transform.SetParent(transform, worldPositionStays: false);
            }

            // 只在笔画集变化或换星球时重建网格
            int v = CaveStore.Version(planet);
            if (v != lastStrokeVersion || planet != lastStrokePlanet)
            {
                lastStrokeVersion = v;
                lastStrokePlanet = planet;
                CaveStrokeViz.Rebuild(strokeVizGo, planet);
            }
        }

        void ClearStrokeViz()
        {
            if (strokeVizGo != null)
            {
                Destroy(strokeVizGo);
                strokeVizGo = null;
            }
            lastStrokeVersion = -1;
            lastStrokePlanet = null;
        }

        CaveStore.Stroke MakeStroke()
        {
            int n = points.Count;
            var th = new double[n];
            var rr = new double[n];
            for (int i = 0; i < n; i++)
            {
                th[i] = Mathf.Atan2(points[i].y, points[i].x);
                rr[i] = points[i].magnitude;
            }
            return new CaveStore.Stroke
            {
                theta = th,
                radius = rr,
                halfThickness = strokeHalfThickness > 0 ? strokeHalfThickness : CaveConfig.tubeHalfThickness
            };
        }

        // ---------- 屏幕空间反馈图形 ----------
        void EnsureUI()
        {
            if (canvas != null) return;
            if (ringSprite == null) ringSprite = MakeRingSprite(64, 5);

            var canvasGo = new GameObject("SFSCave.BrushCanvas");
            canvasGo.transform.SetParent(transform, worldPositionStays: false);
            canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 32767;          // 压在所有 UI 之上

            var imgGo = new GameObject("BrushRing");
            imgGo.transform.SetParent(canvasGo.transform, worldPositionStays: false);
            brushImage = imgGo.AddComponent<Image>();
            brushImage.sprite = ringSprite;
            brushImage.raycastTarget = false;     // 别挡住游戏自己的 UI 点击
            brushImage.color = CaveConfig.brushColorIdle;

            brushRect = imgGo.GetComponent<RectTransform>();
            brushRect.anchorMin = Vector2.zero;
            brushRect.anchorMax = Vector2.zero;
            brushRect.pivot = new Vector2(0.5f, 0.5f);
            brushRect.sizeDelta = new Vector2(CaveConfig.brushPixelRadius * 2f, CaveConfig.brushPixelRadius * 2f);

            CaveLog.Info($"笔刷图形已建立：半径 {CaveConfig.brushPixelRadius}px（屏幕固定，不随缩放变化）");
        }

        void SetVisible(bool v)
        {
            if (canvas != null && canvas.gameObject.activeSelf != v)
                canvas.gameObject.SetActive(v);
        }

        // 程序化生成一个圆环贴图，避免依赖任何外部资源
        static Sprite MakeRingSprite(int size, int thickness)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            var px = new Color32[size * size];
            float c = (size - 1) * 0.5f;
            float outer = c;
            float inner = c - thickness;

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = x - c;
                    float dy = y - c;
                    float d = Mathf.Sqrt(dx * dx + dy * dy);
                    bool on = d <= outer && d >= inner;
                    px[y * size + x] = new Color32(255, 255, 255, on ? (byte)255 : (byte)0);
                }
            }

            tex.SetPixels32(px);
            tex.Apply();
            return Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f));
        }
    }
}
