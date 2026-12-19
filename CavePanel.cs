using System;
using UnityEngine;
using SFS.World;

namespace VoxelCave
{
    // 游戏内可拖拽调参面板 (IMGUI, 零依赖 SFS UI 框架).
    // ` 键切换显隐; 挖洞模式: 勾选后按住 LMB 在星球表面擦除.
    public class CavePanel : MonoBehaviour
    {
        bool visible = true;
        bool digMode = true;   // v0.12.x 默认开启挖地模式 (进发射界面即可直接擦)
        float lastDigTime = -1f;
        bool lastFlushWasDown = false;   // v0.11.76 松手 flush 沿检测
        // v0.11.66: 双层双色准星 (retA 黑粗描边 + retB 白细芯), 替代旧单黑 reticle
        LineRenderer retA = null, retB = null;
        Rect win = new Rect(20, 20, 340, 400);
        Vector2 scrollPos = Vector2.zero;   // scroll view for the crowded panel

        // All cave sizes are ABSOLUTE METERS (see CaveConfig v0.11.45): the
        // opening width, floor depth, tunnel height and tunnel length are all
        // in meters and converted to angles at the local surface radius, so the
        // same real-size cave carves on any planet.
        const float DEF_ENT = 90f, DEF_OPEN = 10f, DEF_DEPTH = 50f, DEF_TH = 5f, DEF_LEN = 150f;

        void Awake()
        {
            // v0.12.x 默认开启挖地模式: 面板默认 digMode=true, 并强制地下视图
            // (能看见在擦什么). 只在发射界面有效, 其余场景 Update/OnGUI 已门控.
            digMode = true;
            CaveCarver.sForceGeo = true;
        }

        // v0.12.x: 面板只在"发射界面"出现 = 世界场景已加载 + 火箭未在飞行.
        // 菜单/建造/地图 (WorldView null) 或飞行中 (速度 >30m/s) 一律隐藏面板+禁用挖地.
        public static bool IsLaunchScreen()
        {
            try
            {
                if (WorldView.main == null) return false;
                var pc = PlayerController.main;
                if (pc == null) return false;
                var p = pc.player.Value;
                if (p is Rocket r && r.rb2d != null)
                {
                    float spd = r.rb2d.velocity.magnitude;
                    if (spd > 30f) return false;   // 飞行中隐藏
                }
                return true;
            }
            catch { return false; }
        }

        void Update()
        {
            // ` 键切换显隐. 隐藏时退出橡皮擦模式, 避免误擦 + 清掉强制地下状态.
            if (Input.GetKeyDown(KeyCode.BackQuote))
            {
                visible = !visible;
                if (!visible && digMode)
                {
                    digMode = false;
                    CaveCarver.sForceGeo = false;
                    VCLog.Log("[Panel] hidden -> eraser mode OFF");
                }
            }
            // 橡皮擦: LMB 按住拖动, 每 0.05s 擦一次 (mesh 重建便宜, 碰撞体在 DigAt 内节流).
            // v0.12 视觉优先: 拖拽中【零碰撞更新】(碰撞重建是 3600 列全量, 每 1s 一次
            // 会把笔刷卡断), 碰撞交给松手后 FlushDig 的延后分批(见 CaveCarver).
            if (IsLaunchScreen() && digMode && Input.GetMouseButton(0) && Time.time - lastDigTime > 0.05f)
            {
                lastDigTime = Time.time;
                DigFromMouse();
            }
            // v0.11.76 FIX: 松手 flush 用"沿检测"(wasDown && !isDown) 只触发一次 --
            // 旧 `!GetMouseButton(0) && 0.5s 节流` 在松手后每 0.5s 重复触发全量
            // 重刻 -> 卡死循环.
            bool isDown = Input.GetMouseButton(0);
            if (IsLaunchScreen() && digMode && lastFlushWasDown && !isDown)
            {
                CaveCarver.FlushDig();
            }
            lastFlushWasDown = isDown;
            // v0.12: 松手/未按住时重置连线状态, 避免下次点击从旧位置插值补圆
            if (!isDown) { sDigHavePrev = false; }
            CaveCarver.TickGeologyMode();   // state-driven geology mode (surface/underground)
            UpdateReticle();
            // Flush any pending log lines so the on-disk log is never stale.
            VCLog.FlushIdle();
        }

        // 双层双色准星: 黑粗外描边 + 白细内芯.
        // v0.11.70 FIX: 同一 GO 上 AddComponent 第二个 LineRenderer 返回 null
        // (SFS 的 Unity 版本 LineRenderer 带 DisallowMultipleComponent) ->
        // 改成两个独立 GO 各一个 LineRenderer. FAIL 日志 2s 节流防刷屏.
        void EnsureReticle()
        {
            if (retA != null && retB != null) return;
            try
            {
                if (retA != null) { UnityEngine.Object.Destroy(retA.gameObject); retA = null; }
                if (retB != null) { UnityEngine.Object.Destroy(retB.gameObject); retB = null; }
                var goA = new GameObject("VoxelCaveDigReticleA");
                UnityEngine.Object.DontDestroyOnLoad(goA);
                retA = goA.AddComponent<LineRenderer>();
                var goB = new GameObject("VoxelCaveDigReticleB");
                UnityEngine.Object.DontDestroyOnLoad(goB);
                retB = goB.AddComponent<LineRenderer>();
                if (retA == null || retB == null)
                {
                    LogRetFail("AddComponent null (A=" + (retA != null) + " B=" + (retB != null) + ")");
                    retA = null; retB = null;
                    return;
                }
                Shader sh = Shader.Find("Sprites/Default");
                if (sh == null)
                {
                    LogRetFail("Sprites/Default missing, fallback");
                    sh = Shader.Find("Hidden/InternalErrorShader");
                }
                var mat = new Material(sh);
                if (mat == null || mat.shader == null)
                {
                    LogRetFail("material invalid (shader=" + (sh != null ? sh.name : "NULL") + ")");
                    retA = null; retB = null;
                    return;
                }
                retA.useWorldSpace = true; retA.loop = false; retA.positionCount = 0;
                retA.material = mat; retA.sortingOrder = 999;
                retA.startColor = Color.black; retA.endColor = Color.black;
                retB.useWorldSpace = true; retB.loop = false; retB.positionCount = 0;
                retB.material = mat; retB.sortingOrder = 999;
                retB.startColor = Color.white; retB.endColor = Color.white;
                VCLog.Log("[Reticle] created OK (" + sh.name + ")");
            }
            catch (System.Exception e)
            {
                retA = null; retB = null;
                if (Time.time - sLastRetErr > 2f) { sLastRetErr = Time.time; VCLog.Log("[Panel] reticle create err: " + e); }
            }
        }
        static float sLastRetErr = -10f;
        static void LogRetFail(string msg)
        {
            if (Time.time - sLastRetErr > 2f) { sLastRetErr = Time.time; VCLog.Log("[Reticle] FAIL: " + msg); }
        }

        // 世界相机 (安全获取: WorldView.main.worldCamera 是包装类型, .camera 内部
        // 可能 null/抛异常; 任何失败回落 Camera.main, 再失败返回 null).
        // v0.11.69: 失败打一次日志 (SFS 场景 Camera.main 可能 null -> 静默断链).
        static Camera WorldCam()
        {
            Camera fallback = null;
            try
            {
                if (WorldView.main != null && WorldView.main.worldCamera != null)
                {
                    var c = WorldView.main.worldCamera.camera;
                    if (c != null) return c;
                }
                fallback = Camera.main;
                if (fallback != null) return fallback;
                if (Time.time - sLastCamLog > 5f) { sLastCamLog = Time.time; VCLog.Log("[Panel] WARN: worldCamera.camera null AND Camera.main null"); }
            }
            catch (System.Exception e)
            {
                fallback = Camera.main;
                if (fallback != null) return fallback;
                if (Time.time - sLastCamLog > 5f) { sLastCamLog = Time.time; VCLog.Log("[Panel] WARN: WorldCam err: " + e.Message); }
            }
            return null;
        }
        static float sLastCamLog = -10f;

        void UpdateReticle()
        {
            if (!digMode || !IsLaunchScreen())
            {
                if (retA != null && retA.positionCount > 0) { retA.positionCount = 0; retB.positionCount = 0; }
                return;
            }
            try
            {
                EnsureReticle();
                if (retA == null || retB == null) return;
                Camera cam = WorldCam();
                if (cam == null) return;
                // v0.11.70: 射线-z0 求交取两点 (屏幕固定像素半径 -> 世界半径)
                if (!MouseWorldPoint(cam, out Vector3 wc)) return;
                var rayE = cam.ScreenPointToRay(new Vector3(Input.mousePosition.x + CaveConfig.DigBrushPx, Input.mousePosition.y, 0f));
                if (Mathf.Abs(rayE.direction.z) < 1e-6f) return;
                float tE = -rayE.origin.z / rayE.direction.z;
                Vector3 we = rayE.origin + rayE.direction * tE;
                float R = (we - wc).magnitude;
                retA.startWidth = retA.endWidth = Mathf.Max(R * 0.035f, 0.08f);   // thick black outline
                retB.startWidth = retB.endWidth = Mathf.Max(R * 0.014f, 0.03f);   // thin white core
                const int N = 48;
                retA.positionCount = N; retB.positionCount = N;
                for (int i = 0; i < N; i++)
                {
                    float a = i / (float)N * Mathf.PI * 2f;
                    var p = wc + new Vector3(Mathf.Cos(a) * R, Mathf.Sin(a) * R, -0.5f);
                    retA.SetPosition(i, p);
                    retB.SetPosition(i, p);
                }
            }
            catch (System.Exception e)
            {
                // v0.11.68: 完整异常含堆栈 (定位 NRE 行), 2s 节流防刷屏
                if (Time.time - sLastRetErr > 2f) { sLastRetErr = Time.time; VCLog.Log("[Panel] reticle err: " + e); }
            }
        }

        // 鼠标屏幕点 -> 世界坐标 (z=0 平面交点). SFS 2D 星球 mesh 在 z=0 平面.
        // v0.11.70 FIX (橡皮擦总根源): 旧 cam.ScreenToWorldPoint(x,y,0) 的 z=0 是
        // "距相机深度 0" = 近裁剪面 = 相机位置 -- 透视相机下所有屏幕点都收敛到相机
        // 原点 -> 鼠标点与右移点重合 -> 笔刷半径 R=0 -> 擦除圆心恒在相机位置 ->
        // 拖拽无轨迹 (橡皮擦从 v0.11.53 起从未真正工作过的深层共性). 射线与 z=0
        // 平面求交不依赖 z, 精确得到鼠标指向的星球平面点.
        static bool MouseWorldPoint(Camera cam, out Vector3 p)
        {
            p = Vector3.zero;
            try
            {
                var ray = cam.ScreenPointToRay(Input.mousePosition);
                if (Mathf.Abs(ray.direction.z) < 1e-6f) return false;   // 视线平行 z=0, 无交
                float t = -ray.origin.z / ray.direction.z;
                p = ray.origin + ray.direction * t;
                return true;
            }
            catch { return false; }
        }

        // Mouse world position -> planet-local (center=0,0). Returns false if
        // no camera/world. out: px/py planet-local, ang [0,2pi), coreDist.
        bool MouseToPlanet(out double px, out double py, out double ang, out double coreDist)
        {
            px = py = ang = coreDist = 0;
            try
            {
                Camera cam = WorldCam();
                if (cam == null) return false;
                if (!MouseWorldPoint(cam, out Vector3 w)) return false;
                px = w.x; py = w.y;
                if (WorldView.main != null)
                {
                    var off = WorldView.main.positionOffset.Value; // player-rel physics frame
                    px += off.x; py += off.y;                      // planet-local (center=0,0)
                }
                ang = Math.Atan2(py, px);
                if (ang < 0) ang += Math.PI * 2.0;
                coreDist = Math.Sqrt(px * px + py * py);
                return true;
            }
            catch (System.Exception e) { VCLog.Log("[Panel] mouse err: " + e); return false; }
        }

        // 屏幕 -> 世界(物理系) -> 星球局部 -> 擦除. 行星=可擦图形, 笔刷=橡皮擦
        // (v0.11.63): 笔刷 = 屏幕圆 (DigBrushPx 像素, 缩放不变), 擦过 = 圆与
        // 星球圆盘交集区域整个消失 (视觉+碰撞). 无深度概念. 圆心用 planet-local
        // (MouseToPlanet 已加 positionOffset), 半径平移不变直接用世界值.
        // v0.11.68/69 诊断: 入口 + 每个失败分支都打日志 (1s 节流), 定位
        // "called 有但 circles 无" 的断点 -- cam null / MouseToPlanet / R<=0.
        // v0.12 连续性: 上次擦除点 -> 本次之间插值补圆 (每 R/2 一个, 单帧最多 8),
        // 消除快速拖动时擦除圆之间的空隙(虚线边缘). 全部 DigAdd 后 DigCommit 统一
        // 提交 (只加记录不逐个重刻, 预览 span 覆盖全部新圆).
        static float sLastDigMouse = -10f;
        static bool sDigHavePrev = false;
        static double sDigPrevX, sDigPrevY;
        void DigFromMouse()
        {
            bool log = Time.time - sLastDigMouse > 1f;
            if (log) sLastDigMouse = Time.time;
            if (log) VCLog.Log("[Dig] DigFromMouse called");
            Camera cam = WorldCam();
            if (!MouseToPlanet(out double px, out double py, out double ang, out double coreDist))
            {
                if (log) VCLog.Log("[Dig] FAIL: MouseToPlanet false (cam=" + (cam != null ? "ok" : "NULL") + ")");
                return;
            }
            double R = ScreenBrushRadiusWorld();
            if (R <= 0.0)
            {
                if (log) VCLog.Log("[Dig] FAIL: R<=0 (R=" + R.ToString("F2") + " cam=" + (cam != null ? "ok" : "NULL") + ")");
                sDigHavePrev = false;
                return;
            }
            // v0.12.x: 地表之上橡皮擦不生效. 鼠标指向太空/UI 时笔刷圆整体在空气里
            // (coreDist - R > 地表半径), 不再产生空 dig 编辑与无谓的碰撞重建.
            double surf = CaveCarver.SurfaceRadiusExact(ang);
            if (surf > 0.0 && coreDist > surf + R)
            {
                if (log) VCLog.Log($"[Dig] skipped: above surface (coreDist={coreDist:F0} surf={surf:F0} R={R:F0})");
                sDigHavePrev = false;
                return;
            }
            if (log) VCLog.Log($"[Dig] erase px={px:F0} py={py:F0} R={R:F0}m");
            // v0.12 插值补点: 上次圆心 -> 本次之间沿直线补圆, 保证擦除轨迹连续
            if (sDigHavePrev)
            {
                double dx = px - sDigPrevX, dy = py - sDigPrevY;
                double dist = Math.Sqrt(dx * dx + dy * dy);
                double step = Math.Max(R * 0.5, 1.0);
                int n = (int)(dist / step);
                if (n > 8) n = 8;
                for (int i = 1; i <= n; i++)
                {
                    double t = i / (double)(n + 1);
                    CaveCarver.DigAdd(sDigPrevX + dx * t, sDigPrevY + dy * t, R);
                }
            }
            CaveCarver.DigAdd(px, py, R);
            CaveCarver.DigCommit(true);   // dragging=true: 拖拽中节流轻量重刻, 松手 FlushDig
            sDigPrevX = px; sDigPrevY = py; sDigHavePrev = true;
        }

        // DigBrushPx 像素笔刷半径 -> 世界半径 (reticle 同数学: 光标与右移
        // DigBrushPx 的点之距离). 半径是纯平移不变量, 无需加 offset.
        // v0.11.70: 射线-z0 平面求交 (旧 ScreenToWorldPoint z=0 收敛相机原点 -> R=0).
        double ScreenBrushRadiusWorld()
        {
            try
            {
                Camera cam = WorldCam();
                if (cam == null) return 0.0;
                if (!MouseWorldPoint(cam, out Vector3 c)) return 0.0;
                var rayE = cam.ScreenPointToRay(new Vector3(Input.mousePosition.x + CaveConfig.DigBrushPx, Input.mousePosition.y, 0f));
                if (Mathf.Abs(rayE.direction.z) < 1e-6f) return 0.0;
                float tE = -rayE.origin.z / rayE.direction.z;
                Vector3 e = rayE.origin + rayE.direction * tE;
                return (e - c).magnitude;
            }
            catch { return 0.0; }
        }

        void OnGUI()
        {
            // v0.12.x 面板只在发射界面出现 (世界场景未飞行); 其余场景整块不画
            if (!IsLaunchScreen()) return;
            // v0.12 右下角碰撞建造进度条 (独立于面板可见性): 分帧建造期间显示,
            // 让"慢慢挖"的过程可见, 防游戏无响应的焦虑.
            DrawColliderProgressBar();
            if (!visible) return;
            win = GUILayout.Window(987654, win, Draw, "VoxelCave 调参  ( ` 隐藏 )", GUILayout.MinWidth(340), GUILayout.MaxWidth(500), GUILayout.MinHeight(400));
            // GUILayout.Window auto-sizes to content height + scroll view inside Draw — no more "面板装不下了"
        }

        // v0.12: 碰撞分帧建造进度条 (右下角)
        static Texture2D sBarTex = null;
        static GUIStyle sBarStyle = null;
        static GUIStyle sPolarMono = null;
        void DrawColliderProgressBar()
        {
            float p = CaveCollider.BuildProgress;
            if (p <= 0.001f || p >= 0.999f) return;
            if (sBarTex == null)
            {
                sBarTex = new Texture2D(4, 4, TextureFormat.RGBA32, false);
                var px = new Color[16];
                for (int i = 0; i < 16; i++) px[i] = Color.white;
                sBarTex.SetPixels(px); sBarTex.Apply();
            }
            if (sBarStyle == null)
            {
                sBarStyle = new GUIStyle(GUI.skin.label) { fontSize = 14, alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold };
                sBarStyle.normal.textColor = Color.white;
            }
            var box = new Rect(Screen.width - 330f, Screen.height - 46f, 310f, 26f);
            GUI.color = new Color(0f, 0f, 0f, 0.55f);
            GUI.DrawTexture(box, sBarTex);
            GUI.color = new Color(0.28f, 0.85f, 1f, 0.85f);
            GUI.DrawTexture(new Rect(box.x + 2f, box.y + 2f, (box.width - 4f) * Mathf.Clamp01(p), box.height - 4f), sBarTex);
            GUI.color = Color.white;
            GUI.Label(box, "建造碰撞 " + (int)(p * 100f) + "%", sBarStyle);
        }

        void Draw(int id)
        {
            scrollPos = GUILayout.BeginScrollView(scrollPos, GUILayout.MaxHeight(600));
            GUILayout.BeginVertical();

            GUILayout.Label("入口角 (竖井中心): " + CaveConfig.EntranceDeg.ToString("F0") + "°");
            CaveConfig.EntranceDeg = GUILayout.HorizontalSlider(CaveConfig.EntranceDeg, 0f, 360f);

            GUILayout.Label("竖井开口宽: " + CaveConfig.CaveOpeningM.ToString("F0") + " m (地表弧长)");
            CaveConfig.CaveOpeningM = GUILayout.HorizontalSlider(CaveConfig.CaveOpeningM, 1f, 500f);

            GUILayout.Label("洞底深度: " + CaveConfig.CaveDepthM.ToString("F0") + " m");
            CaveConfig.CaveDepthM = GUILayout.HorizontalSlider(CaveConfig.CaveDepthM, 5f, 2000f);

            GUILayout.Label("地道高度: " + CaveConfig.CaveTunnelHtM.ToString("F0") + " m");
            CaveConfig.CaveTunnelHtM = GUILayout.HorizontalSlider(CaveConfig.CaveTunnelHtM, 5f, 1000f);

            GUILayout.Label("地道长度: " + CaveConfig.CaveTunnelLenM.ToString("F0") + " m");
            CaveConfig.CaveTunnelLenM = GUILayout.HorizontalSlider(CaveConfig.CaveTunnelLenM, 10f, 5000f);

            CaveConfig.Enabled = GUILayout.Toggle(CaveConfig.Enabled, "启用洞穴 (L 形: 竖井+地道)");
            // sForceGeo 只由 digMode 驱动 (旧独立 toggle 会互相覆盖); 这里只读显示
            GUILayout.Label("强制地质模式: " + (CaveCarver.sForceGeo ? "开 (挖洞模式激活)" : "关 (自动检测)"));

            // 碰撞面摩擦可实时调: 15 会把火箭"焊"在岩面 (推力被吃光 = 点着不动);
            // 1.0 像岩石, RocketStopper 负责法向止动, 摩擦只是切向辅助.
            GUILayout.Label("碰撞面摩擦: " + CaveConfig.ColliderFriction.ToString("F2") + " (1=岩石, 大=粘)");
            float newF = GUILayout.HorizontalSlider(CaveConfig.ColliderFriction, 0.1f, 10f);
            if (Mathf.Abs(newF - CaveConfig.ColliderFriction) > 0.01f)
            {
                CaveConfig.ColliderFriction = newF;
                VCLog.Log("[Panel] friction -> " + newF.ToString("F2"));
                CaveCollider.ApplyMaterialOnly(); // cheap: material only, no rebuild
            }

            GUILayout.Space(6);
            GUILayout.Label("--- 橡皮擦 (可擦图形) ---");
            bool newDig = GUILayout.Toggle(digMode, "橡皮擦 (左键按住拖 = 擦掉星球表面)");
            if (newDig != digMode)
            {
                digMode = newDig;
                // 开橡皮擦 = 强制进地下模式 (洞穴+地质可见, 能看见在擦什么);
                // 关掉恢复自动检测.
                CaveCarver.sForceGeo = digMode;
                VCLog.Log("[Panel] eraser mode -> " + (digMode ? "ON (force underground)" : "OFF (auto mode)"));
            }
            // 唯一交互参数是宽度(屏幕像素固定); 擦除厚度是内部常量 -- 画板橡皮擦
            // 没有"擦多深" (v0.11.62 用户拍板)
            GUILayout.Label("橡皮擦宽度: " + CaveConfig.DigBrushPx.ToString("F0") + " px (屏幕固定)");
            CaveConfig.DigBrushPx = GUILayout.HorizontalSlider(CaveConfig.DigBrushPx, 5f, 300f);
            GUILayout.Label("按住左键拖动 = 擦掉经过的星球表面 (黑色, 视觉与碰撞一起擦)");
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("撤销擦除"))
            {
                VCLog.Log("[Panel] UndoDig");
                CaveCarver.UndoDig();
            }
            if (GUILayout.Button("清空擦除"))
            {
                VCLog.Log("[Panel] ClearDigs");
                CaveCarver.ClearDigs();
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(6);
            GUILayout.Label("--- 极坐标模型诊断 (v0.15.1) ---");
            CaveCollider.sPolarVizEnabled = GUILayout.Toggle(CaveCollider.sPolarVizEnabled, "显示极坐标网格 (红=洞顶/橙=岩/黑=洞)");
            if (CaveCollider.sPolarVizEnabled && CaveCollider.sPolarTex != null)
            {
                GUILayout.Box(CaveCollider.sPolarTex, GUILayout.Width(300f), GUILayout.Height(120f));
                GUILayout.Label("红=洞顶待建环  橙=保留岩(连核心)  黑=洞穴空气");
                if (sPolarMono == null) sPolarMono = new GUIStyle(GUI.skin.textArea) { fontSize = 8 };
                GUILayout.TextArea(CaveCollider.sPolarAscii, sPolarMono, GUILayout.Height(170f));
            }

            GUILayout.Space(6);
            GUILayout.Label("--- 北纬30°地形+洞穴系统 (自生成, 默认禁用) ---");
            bool n30 = GUILayout.Toggle(CaveConfig.N30Enabled, "启用北纬30°地形+洞穴 (现实地形)");
            if (n30 != CaveConfig.N30Enabled)
            {
                CaveConfig.N30Enabled = n30;
                if (!n30)
                {
                    VCLog.Log("[Panel] N30 disabled -> clear generated terrain + caves");
                    TerrainGen.Clear();
                    CaveSystem.Clear();
                    CaveCarver.RecarveAll();
                }
                else
                {
                    VCLog.Log("[Panel] N30 enabled (generation is manual via button below)");
                }
            }
            GUI.enabled = CaveConfig.N30Enabled;
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("生成北纬30°地形+洞穴"))
            {
                VCLog.Log("[Panel] Generate N30 terrain + cave system");
                TerrainGen.Generate(CaveConfig.EntranceDeg);
                CaveSystem.Generate(CaveConfig.EntranceDeg);
                VCLog.Log($"[Panel] generated {CaveSystem.Bands.Count} cave bands + terrain offset");
                CaveCarver.RecarveAll();
                VCLog.Log("[Panel] mountains apply to REBUILT chunks -- move the camera / restart to see them fully");
            }
            if (GUILayout.Button("清除生成地形+洞穴"))
            {
                VCLog.Log("[Panel] Clear generated terrain + caves");
                TerrainGen.Clear();
                CaveSystem.Clear();
                CaveCarver.RecarveAll();
            }
            GUILayout.EndHorizontal();
            GUI.enabled = true;
            GUILayout.Label("参考现实北纬30°: 高原/山脉/盆地/平原/喀斯特/撒哈拉/死海");
            GUILayout.Label("生成带从入口角开始顺时针 75°(调入口角可换位置)");

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("应用 / 重建"))
            {
                VCLog.Log("[Panel] Apply pressed");
                CaveCarver.RecarveAll();
            }
            if (GUILayout.Button("重置默认"))
            {
                CaveConfig.EntranceDeg = DEF_ENT;
                CaveConfig.CaveOpeningM = DEF_OPEN;
                CaveConfig.CaveDepthM = DEF_DEPTH;
                CaveConfig.CaveTunnelHtM = DEF_TH;
                CaveConfig.CaveTunnelLenM = DEF_LEN;
                VCLog.Log("[Panel] Reset pressed");
                CaveCarver.RecarveAll();
            }
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("规划(简)")) CaveCarver.DumpPlan(15);
            if (GUILayout.Button("规划(逐度)")) CaveCarver.DumpPlan(1);
            GUILayout.EndHorizontal();

            GUILayout.Label((CaveConfig.Enabled ? "状态: 已启用" : "状态: 已禁用") + "  |  " + (CaveCarver.IsUnderground ? "模式: 地质剖面(地下)" : "模式: 地表(原生)"), GUILayout.Height(18));
            GUILayout.EndVertical();
            GUILayout.EndScrollView();
            GUI.DragWindow(new Rect(0, 0, win.width, 20));
        }
    }
}
