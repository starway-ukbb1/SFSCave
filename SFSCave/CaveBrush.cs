using System;
using System.Collections.Generic;
using SFS.World;
using SFS.WorldBase;
using UnityEngine;
using UnityEngine.UI;
using CaveGeom;

namespace SFSCave
{
    // 屏幕固定像素笔刷：面板开关挖掘模式 → 屏幕圆环（闲置黄/挖掘红）→ 按住左键开挖 → 松手 commit + 重建描边。
    //   屏幕像素半径换算世界半厚度（整笔固定）；插值补点保证胶囊连续。
    // 坐标链：鼠标屏幕点 → 相机射线 → z=0 平面 → 减去行星中心(渲染帧) → 行星本地坐标(米)。
    public class CaveBrush : MonoBehaviour
    {
        // ---- 配置（与旧 mod 一致）----
        const float BrushPixelRadius = 28f;
        static readonly Color ColorIdle = new Color(1f, 0.85f, 0.2f, 0.85f);
        static readonly Color ColorDig = new Color(1f, 0.25f, 0.15f, 0.95f);
        const float MinPixelStep = 8f;
        const double InterpRatio = 0.8;     // 补点间距 / 半厚
        const int InterpMaxPoints = 64;
        const int InterpMaxPointsElev = 4096;   // 抬高笔横铺窗口窄(≈2hw)，横划需密补点防断开
        const double MinHalfThickness = 2.0;
        const double MaxHalfThickness = 5000.0;

        Canvas canvas;
        RectTransform brushRect;
        Image brushImage;
        Sprite ringSprite;

        bool active;
        bool wasDown;
        Planet planet;
        double strokeHalfThickness;
        Vector2 lastScreen;
        GameObject vizRoot;
        int vizVersion = -1;
        Planet oceanPlanet; // 上次重建水体的行星（换星球时重建）
        Planet savePlanet;  // 上次加载存档的行星（换星球时加载）

        // 挖掘模式开启时屏蔽相机拖拽平移。
        public static bool SuppressPan;
        static CaveBrush instance;
        void Awake() { instance = this; }

        void OnGUI() { if (CaveState.enabled) CavePanel.OnGUI(); }

        void Update()
        {
            try
            {
                Tick();
            }
            catch (Exception e) { Debug.LogWarning("[SFSCave] CaveBrush.Tick: " + e.Message); }
        }

        // ---- 面板请求处理（由 CavePanel 按钮调用）----
        // 笔刷三态互斥：0=关，1=挖掘，2=抬高。active 是"是否激活"，
        // elevationMode 只在激活时区分挖/抬；二者由 SetMode 统一维护，绝不各自独立翻转。
        const int MODE_OFF = 0, MODE_DIG = 1, MODE_RAISE = 2;

        public static int CurrentMode
        {
            get
            {
                var b = instance;
                if (b == null || !b.active) return MODE_OFF;
                return CaveState.elevationMode ? MODE_RAISE : MODE_DIG;
            }
        }

        static void SetMode(int mode)
        {
            var brush = instance;
            if (brush == null) return;
            bool on = mode != MODE_OFF;
            // 切换模式时丢弃未收笔的笔画，避免不同模式混在一笔里
            bool wasElev = CaveState.elevationMode;
            bool hadPending = brush.planet != null && CaveState.PendingCount(brush.planet) > 0;
            if (brush.planet != null) brush.AbortStroke();
            // 丢弃的 pending 可能已被实时预览烘进缓存：抬高→增高场，挖掘(L1)→CachedWalls。
            // 切走时重建恢复，重置节流计时 + 强制笔迹层下一帧重建（抬高要抹掉黑带，挖掘要抹掉残留洞）。
            if (brush.planet != null && (wasElev || hadPending))
            {
                CaveBuilder.Rebuild(brush.planet);
                CaveBuilder.ResetLiveRefreshTimer();
            }
            brush.vizVersion = -1;
            brush.active = on;
            CaveState.elevationMode = (mode == MODE_RAISE);
            // 进入抬高模式时同步原地改顶点的 base 基准。
            //   有历史增高笔 -> 先销毁重建一次对齐顶点/桶场，再捕获原生 base；
            //   无增高 -> 直接捕获当前（原生）顶点为 base。此后拖动/收笔全走原地改顶点。
            if (on && mode == MODE_RAISE && brush.planet != null)
                CaveElevationMesh.SyncBase(brush.planet);
            CavePanel.brushActive = on;
            SuppressPan = on;
            CaveState.suppressPan = on;
            string msg = !on ? CaveL10n.T(CaveL10n.KToastBrushOff)
                : mode == MODE_RAISE ? CaveL10n.T(CaveL10n.KToastTerrainOn)
                : mode == MODE_DIG ? CaveL10n.T(CaveL10n.KToastDigOn)
                : CaveL10n.T(CaveL10n.KToastBrushOff);
            CavePanel.Toast(msg);
            Debug.Log("[SFSCave] " + msg + (on ? "（互斥模式，另一模式已自动关闭）" : ""));
        }

        // 面板按钮：挖掘。已处于挖掘→关闭；否则切到挖掘（自动关掉抬高）
        public static void RequestToggleBrush()
        {
            SetMode(CurrentMode == MODE_DIG ? MODE_OFF : MODE_DIG);
        }

        // 面板按钮：抬高。已处于抬高→关闭；否则切到抬高（自动关掉挖掘）
        public static void RequestToggleElevation()
        {
            SetMode(CurrentMode == MODE_RAISE ? MODE_OFF : MODE_RAISE);
        }

        // 面板按钮：碰撞诊断开关（原 F9）
        public static void RequestToggleDebug()
        {
            CaveDebug.Enabled = !CaveDebug.Enabled;
            CavePanel.debugActive = CaveDebug.Enabled;
            var brush = instance;
            if (brush == null) return;
            if (brush.vizRoot == null)
            {
                brush.vizRoot = new GameObject("CaveStrokeViz.Root");
                UnityEngine.Object.DontDestroyOnLoad(brush.vizRoot);
            }
            if (brush.planet == null) return;
            CaveStrokeViz.Follow(brush.vizRoot, brush.planet);
            if (CaveDebug.Enabled)
            {
                CaveBuilder.CollectColliderGeometry(brush.planet, out var core, out var aux, out var bridges, out var expand);
                CaveDebug.Rebuild(brush.vizRoot, core, aux, bridges, expand);
                Debug.Log($"[SFSCave] collider debug 开: core线={core.Count} aux线={aux.Count}");
            }
            else CaveDebug.Clear(brush.vizRoot);
            CavePanel.Toast(CaveDebug.Enabled ? CaveL10n.T(CaveL10n.KToastDebugOn) : CaveL10n.T(CaveL10n.KToastDebugOff));
        }

        public static void RequestUndo()
        {
            var brush = instance;
            if (brush == null || brush.planet == null) return;
            var p = brush.planet;
            var last = CaveState.PeekLast(p);
            if (last == null) return;
            // 拒绝判据（最简几何）：火箭在待撤销笔的洞腔胶囊内 → 撤销会填埋火箭 → 拒绝。
            var loc = WorldView.main != null ? WorldView.main.ViewLocation : null;
            if (loc != null && loc.planet == p)
            {
                var rp = new Vec2(loc.position.x, loc.position.y);
                if (CaveState.WouldBury(rp, last))
                {
                    CavePanel.Toast(CaveL10n.T(CaveL10n.KToastUndoRejected));
                    Debug.Log("[SFSCave] undo rejected: rocket inside stroke");
                    return;
                }
            }
            CaveState.UndoLast(p);
            CaveBuilder.Rebuild(p);
            brush.vizVersion = -1;
            CaveSave.Save(p);
            CavePanel.Toast(CaveL10n.T(CaveL10n.KToastUndoDone));
        }

        public static void RequestRedo()
        {
            var brush = instance;
            if (brush == null || brush.planet == null) return;
            var p = brush.planet;
            if (CaveState.RedoLast(p) == null) { CavePanel.Toast(CaveL10n.T(CaveL10n.KToastRedoEmpty)); return; }
            CaveBuilder.Rebuild(p);
            brush.vizVersion = -1;
            CaveSave.Save(p);
            CavePanel.Toast(CaveL10n.T(CaveL10n.KToastRedoDone));
        }

        public static void RequestClear()
        {
            var brush = instance;
            if (brush == null || brush.planet == null) return;
            var p = brush.planet;
            CaveState.Clear(p);
            CaveBuilder.Rebuild(p);
            brush.vizVersion = -1;
            CaveSave.Save(p);
            CavePanel.Toast(CaveL10n.T(CaveL10n.KToastClearDone));
        }

        void Tick()
        {
            if (!CaveState.enabled) { SetVisible(false); return; }

            var view = WorldView.main != null ? WorldView.main.ViewLocation : null;
            planet = view != null ? view.planet : null;
            if (planet == null) { SetVisible(false); CavePanel.currentPlanet = null; return; }

            // 换星球：从磁盘加载该星球笔画（若从未挖过则保持空）。存档是收笔自动写。
            if (planet != savePlanet)
            {
                savePlanet = planet;
                CaveSave.Load(planet);
                vizVersion = -1;
                CaveBuilder.Rebuild(planet);
            }
            CavePanel.currentPlanet = planet;
            // 彩色轨迹：容器跟随行星中心，笔画变化时重建（纯视觉层）
            if (vizRoot == null) { vizRoot = new GameObject("CaveStrokeViz.Root"); UnityEngine.Object.DontDestroyOnLoad(vizRoot); }
            CaveStrokeViz.Follow(vizRoot, planet);
            // 全周常驻描边容器每帧跟随行星中心：洞壁碰撞不依赖 chunk 加载。
            CaveBuilder.FollowEdgeRoot(planet);
            // 海洋水体：每帧跟随中心 + 地下模式显隐；换星球时清缓存（Tick 内部按玩家窗口重建）。
            if (planet != oceanPlanet) { oceanPlanet = planet; CaveOcean.Clear(); }
            CaveOcean.Tick(planet);
            // 地下地层材质：进地下换分层贴图，出地表恢复原图（边沿切换）。
            CaveStrata.Tick(planet);

            // 所有开关只走面板按钮，不绑定快捷键
            if (!active) { SetVisible(false); RebuildVizIfNeeded(); return; }

            Camera cam = Camera.main;
            if (cam == null) { SetVisible(false); return; }
            EnsureUI();
            SetVisible(true);

            Vector3 mouse = Input.mousePosition;
            bool hit = ScreenToPlanetLocal(cam, mouse, planet, out Vector2 local, out Vector2 center, out float rayDist);
            if (hit) { PlaceRing(cam, mouse, center, local); }
            else { brushRect.position = mouse; }

            bool down = Input.GetMouseButton(0);
            if (down)
            {
                brushImage.color = ColorDig;
                if (!wasDown) BeginStroke();
                if (hit)
                {
                    if (CaveState.PendingCount(planet) == 0)
                        strokeHalfThickness = ComputeHalfThickness(cam, rayDist);
                    AddPoint(local, mouse);
                    // 实时预览：拖动中每帧尝试刷新，内部按 125ms 节流。
                    //   抬高 → 增高场 + 可见网格；挖掘 → 并集 + 高度场（L1，不碰 collider）。
                    if (CaveState.elevationMode && CaveState.HasPendingElevation(planet))
                        CaveBuilder.LiveElevationRefresh(planet);
                    else if (!CaveState.elevationMode && CaveState.PendingCount(planet) > 0)
                        CaveBuilder.LiveUnionRefresh(planet);
                }
            }
            else
            {
                brushImage.color = ColorIdle;
                if (wasDown) EndStroke();
            }
            wasDown = down;
            RebuildVizIfNeeded();
        }

        int debugChunkSig = -1; // 上次 debug 线对应的 chunk 集合签名

        void RebuildVizIfNeeded()
        {
            if (planet == null || vizRoot == null) return;
            int v=CaveState.elevationMode?0:CaveState.PendingCount(planet);
            if(v!=vizVersion)
            {
                // Preview only the unfinished stroke. Committed walls cut the mesh.
                var preview=new List<Stroke>();
                if(v>0)
                {
                    var all=CaveState.AllActive(planet);
                    if(all.Count>0) preview.Add(all[all.Count-1]);
                }
                CaveStrokeViz.Rebuild(vizRoot,planet,preview);
                vizVersion = v;
            }
            // debug 线跟随动态 chunk：玩家移动时游戏增删 collider chunk，新 chunk 有物理却没线。
            // 检测 chunk 集合变化就重建 F9 线框（数量 + 所有 go 的 hash 累加，轻量）。
            if (CaveDebug.Enabled)
            {
                int sig = 0;
                var chunks = CaveState.Chunks(planet);
                foreach (var ck in chunks) sig = unchecked(sig * 31 + (ck.go == null ? 0 : ck.go.GetInstanceID()));
                if (sig != debugChunkSig || v != vizVersion)
                {
                    CaveBuilder.CollectColliderGeometry(planet, out var core, out var aux, out var bridges, out var expand);
                    CaveDebug.Rebuild(vizRoot, core, aux, bridges, expand);
                    debugChunkSig = sig;
                }
            }
            else debugChunkSig = -1;
        }

        // ---- 坐标换算 ----
        static bool ScreenToPlanetLocal(Camera cam, Vector3 screen, Planet planet,
            out Vector2 local, out Vector2 center, out float distToPlane)
        {
            local = Vector2.zero; center = Vector2.zero; distToPlane = 0f;
            Ray ray = cam.ScreenPointToRay(screen);
            var plane = new Plane(Vector3.forward, 0f);
            if (!plane.Raycast(ray, out float dist)) return false;
            distToPlane = dist;
            Vector3 world = ray.GetPoint(dist);
            if (!TryGetPlanetCenter(planet, out center)) return false;
            local = new Vector2(world.x, world.y) - center;
            return true;
        }

        // 当前行星中心（渲染帧坐标），必须与相机射线交点【同帧】。
        // positionOffset 由 ViewLocation.position 驱动，是相对"当前观察行星"的偏移，非日心基准。
        // 当前行星中心 = ToLocalPosition(default) = -positionOffset。
        // 用 GetSolarSystemPosition() 会把日心值(≈1e9)减相对偏移 → 荒谬值（实测 74 亿米）。
        static bool TryGetPlanetCenter(Planet planet, out Vector2 center)
        {
            center = Vector2.zero;
            try
            {
                if (WorldView.main == null) return false;
                center = WorldView.ToLocalPosition(default(Double2));
                return true;
            }
            catch { return false; }
        }

        // 抬高模式笔点不做地表钳制：笔刷悬空高度 = 抬升高度，
        //   笔点直接存抬起后的世界位置(rad = 原生地表 + lift)，重建时 lift = rad - 原生地表。
        //   地表以下的点 lift<=0，RebuildFromStrokes 会跳过，无需在此拦截。

        void PlaceRing(Camera cam, Vector3 mouse, Vector2 center, Vector2 local)
        {
            Vector3 world = new Vector3(center.x + local.x, center.y + local.y, 0f);
            Vector3 sp = cam.WorldToScreenPoint(world);
            brushRect.position = sp.z <= 0f ? mouse : sp;
        }

        static double ComputeHalfThickness(Camera cam, float distToPlane)
        {
            float wpp = cam.orthographic
                ? 2f * cam.orthographicSize / Screen.height
                : 2f * distToPlane * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad) / Screen.height;
            double t = BrushPixelRadius * wpp;
            return Math.Max(MinHalfThickness, Math.Min(MaxHalfThickness, t));
        }

        // ---- 笔画采集 ----
        void BeginStroke()
        {
            strokeHalfThickness = 0;
            CaveState.CancelStroke(planet);
        }

        void AddPoint(Vector2 local, Vector3 screen)
        {
            // 桶场语义：抬高笔点 = 抬起后世界位置，不做任何地表钳制。
            //   笔刷悬空多高就抬多高；地表以下的点重建时自动忽略(lift<=0)。

            int before = CaveState.PendingCount(planet);
            if (before > 0)
            {
                float pix = new Vector2(screen.x - lastScreen.x, screen.y - lastScreen.y).magnitude;
                if (pix < MinPixelStep) return;

                // 插值补点：两点间按 <= ratio*hw 插，保证胶囊重叠连续
                double hw = strokeHalfThickness > 0 ? strokeHalfThickness : Config.halfThickness;
                double wantStep = InterpRatio * hw;
                var pend = CaveState.PendingLast(planet);
                if (pend.HasValue && wantStep > 0)
                {
                    double gap = Math.Sqrt((local.x - pend.Value.x) * (local.x - pend.Value.x) + (local.y - pend.Value.y) * (local.y - pend.Value.y));
                    if (gap > wantStep)
                    {
                        int steps = (int)Math.Ceiling(gap / wantStep);
                        // 抬高笔每个笔点只横铺 [ang±hwAngle]（窗口≈2hw≈24m）。补点上限 64
                        // 在快速横划(一帧跨 3000m+)时把步长撑到 47~156m > 窗口 → 相邻笔点
                        // 覆盖不重叠 → 抬高带断开成一串。抬高笔放宽到 4096 保证连续。
                        int cap = CaveState.elevationMode ? InterpMaxPointsElev : InterpMaxPoints;
                        if (steps > cap) steps = cap;
                        for (int i = 1; i < steps; i++)
                            CaveState.AppendRaw(planet, new Vec2(
                                pend.Value.x + (local.x - pend.Value.x) * i / steps,
                                pend.Value.y + (local.y - pend.Value.y) * i / steps));
                    }
                }
            }
            if (before == 0) CaveState.BeginStroke(planet, new Vec2(local.x, local.y), strokeHalfThickness);
            else CaveState.AppendRaw(planet, new Vec2(local.x, local.y));
            lastScreen = new Vector2(screen.x, screen.y);
        }

        void EndStroke()
        {
            int pts = CaveState.PendingCount(planet);
            var last = CaveState.PendingLast(planet);
            string depthInfo = "n/a";
            if (last.HasValue && planet != null)
            {
                double th = Math.Atan2(last.Value.y, last.Value.x);
                try
                {
                    double rs = planet.Radius + planet.GetTerrainHeightAtAngles(new double[] { th }, false)[0];
                    depthInfo = $"r={last.Value.x:F0},{last.Value.y:F0} mag={Math.Sqrt(last.Value.x * last.Value.x + last.Value.y * last.Value.y):F0} 地表={rs:F0} 深度={rs - Math.Sqrt(last.Value.x * last.Value.x + last.Value.y * last.Value.y):F0}";
                }
                catch (Exception e) { depthInfo = "取地表失败:" + e.Message; }
            }
            string centerInfo = "中心取不到";
            if (TryGetPlanetCenter(planet, out var cc)) centerInfo = $"中心=({cc.x:F0},{cc.y:F0}) mag={Math.Sqrt(cc.x * cc.x + cc.y * cc.y):F0}";
            Debug.Log($"[SFSCave] 收笔: {pts}点 hw={strokeHalfThickness:F1}m {depthInfo} {centerInfo} 累计笔={CaveState.Strokes(planet).Count}");
            CaveState.CommitStroke(planet);
            CaveSave.Save(planet);       // 收笔自动存档（按 codeName 分桶写盘）
            CaveBuilder.ResetLiveRefreshTimer(); // 收笔已完整重建，清掉实时节流计时
            CaveBuilder.Rebuild(planet); // pointerup 一次性重建（并集已缓存到 CachedWalls）
            vizVersion = -1; // 让 RebuildVizIfNeeded 下一帧重建黑带
            if (CaveDebug.Enabled && vizRoot != null)
            {
                CaveBuilder.CollectColliderGeometry(planet, out var core2, out var aux2, out var bridges2, out var expand2);
                CaveDebug.Rebuild(vizRoot, core2, aux2, bridges2, expand2);
            }
        }

        void AbortStroke() { CaveState.CancelStroke(planet); vizVersion = -1; }

        // ---- 屏幕空间圆环 UI ----
        void EnsureUI()
        {
            if (canvas != null) return;
            if (ringSprite == null) ringSprite = MakeRingSprite(64, 5);
            var canvasGo = new GameObject("SFSCave.BrushCanvas");
            canvasGo.transform.SetParent(transform, false);
            canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 32767;
            var imgGo = new GameObject("BrushRing");
            imgGo.transform.SetParent(canvasGo.transform, false);
            brushImage = imgGo.AddComponent<Image>();
            brushImage.sprite = ringSprite;
            brushImage.raycastTarget = false;
            brushImage.color = ColorIdle;
            brushRect = imgGo.GetComponent<RectTransform>();
            brushRect.anchorMin = Vector2.zero;
            brushRect.anchorMax = Vector2.zero;
            brushRect.pivot = new Vector2(0.5f, 0.5f);
            brushRect.sizeDelta = new Vector2(BrushPixelRadius * 2f, BrushPixelRadius * 2f);
        }

        void SetVisible(bool v) { if (canvas != null && canvas.gameObject.activeSelf != v) canvas.gameObject.SetActive(v); }

        static Sprite MakeRingSprite(int size, int thickness)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            var px = new Color32[size * size];
            float c = (size - 1) * 0.5f, inner = c - thickness;
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float dx = x - c, dy = y - c, d = Mathf.Sqrt(dx * dx + dy * dy);
                    px[y * size + x] = new Color32(255, 255, 255, (byte)(d <= c && d >= inner ? 255 : 0));
                }
            tex.SetPixels32(px); tex.Apply();
            return Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f));
        }
    }
}

