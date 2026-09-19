using UnityEngine;

namespace SFSCave
{
    // 所有可调参数集中在此。角度=弧度，长度=米。
    public static class CaveConfig
    {
        public static bool enabled = true;

        // 仅高 LOD 生成视觉洞穴网格（碰撞体另走一套分块，不受此限）。
        public static int minLod = 2;

        // 笔画 = 空腔。这是笔画管的半厚度（米），即玩家可活动通道的半宽。
        public static double tubeHalfThickness = 25.0;

        // 红区（顶板/背壁）厚度低于此值就不生成碰撞体。
        // 垂直洞 b=rSurf → 厚度 0 → 自然不出红，无需特判。
        public static double minRedThickness = 2.0;

        // 挖的位置没有原生碰撞体时，自己造一块。
        //
        // 原生 TerrainColliderModule 只在
        //     |火箭位置| < Radius + maxTerrainHeight + 火箭半径
        // 时才生成碰撞体块，超出就 Clear() 掉整颗星球的全部地形碰撞体。
        // 缩远看全局、或火箭还在高空时，一块都没有 —— 洞看得见、撞不到。
        // 与其提示用户"飞近点"（这是甩锅，根本不是距离问题而是高度条件），
        // 不如按原生的构造流程自己补一块。
        public static bool autoCreateCollider = true;

        // 一次提交最多补造多少块碰撞体。一条笔画可能横跨好几块分格（凑近时尤其如此），
        // 全造的话缩远了可能要几千块；超过上限就只造角向中点附近那一截，
        // 其余部分等玩家飞过去时原生会自己生成碰撞体块、由 RebuildCollidersLast 补上。
        public const int maxAutoColliders = 24;

        // 视觉 chunk 角向采样密度。
        //
        // 【不要再用固定米数当步长】反编译事实：原生 chunk 的顶点数是随 LOD 变的
        //   GetVerticeCount = max(SurfaceArea * size / verticeSize, 10)
        //   GetVerticeSize  = 2.55^(LOD_Max - LOD) * verticeSize
        // 即「近处（高 LOD）密、远处（低 LOD）疏」。写死 120m 的后果是两头都错：
        //   低 LOD（远处）：原生只要 ~10 个顶点，我们却铺 500+，白烧性能；
        //   高 LOD（近处，正是挖洞的地方）：原生要上百个，我们却被 120m 卡到十几个
        //   → 挖出来的洞一圈全是直棱，跟旁边原生地形一比明显发方。
        // 所以改成「跟随原生密度 × 倍率」：
        public static bool matchNativeVertexDensity = true;
        public static float vertexDensityMultiplier = 1.0f;   // 1.0 = 与原生完全一致；调 1.5~2 更平滑但更吃性能
        public static float surfaceStep = 120f;               // 仅在 matchNativeVertexDensity=false 时生效
        public const int minSegments = 16;
        public const int maxSegments = 4096;

        // 洞穴轮廓平滑 —— 管体用「射线 × 圆盘」精确求交，而不是方形盒。
        //
        // 原来的判据是 |Δθ|·r ≤ t 且 |Δr| ≤ t，也就是在 (弧长, 半径) 平面里放一个【方框】。
        // 一串方框拼出来的管壁是楼梯状：每两个笔画点之间，半径是常数 → 一条水平直线段，
        // 相邻段用竖直面相接 → 锯齿。改成按欧氏距离做真正的圆管后，
        // 管壁在每个角度上都是圆盘与射线的交点，天然是圆弧，不需要后处理平滑。
        public static bool smoothTube = true;

        // 横跨管口的采样点数（奇数，含正中）。用余弦分布聚集到管口两侧 ——
        // 圆弧在那儿曲率最大，均匀采样会在边缘留下明显的直线段。
        public const int cavityArcSamples = 5;

        // 采样角总数上限。笔画一多，自适应加密会把点数堆上去，这里兜底防爆。
        public const int maxSampleAngles = 8000;

        // 碰撞体 chunk 重采样段数。原生只有 11 点，表达不了洞穴，这里加密。
        public const int colliderSegments = 64;

        // 演示用：是否为行星播撒确定性 L 形笔画（正式由笔刷写入 CaveStore）。
        // 【默认关】：正式玩法用笔刷，开局撒 12 个洞只会干扰观察和性能。
        public static bool seedDemoStrokes = false;
        public static int demoStrokeCount = 0;
        public static double demoDepthMin = 300.0;
        public static double demoDepthMax = 900.0;
        // 横臂长度 = demoTunnelFrac * (相邻演示洞的间距)
        public static double demoTunnelFrac = 0.55;

        // 演示洞集中布置的角度范围（度）。中心那条正好落在 demoCenterAngleDeg。
        public static double demoCenterAngleDeg = 90.0;
        public static double demoSpreadDeg = 120.0;

        // ---------------- 笔刷 ----------------
        public static bool brushEnabled = true;

        // 开/关挖掘模式
        public static KeyCode brushToggleKey = KeyCode.F8;

        // 挖掘模式下屏蔽 SFS 的「左键拖拽 = 平移相机」。
        // 必须开：平移量等于拖拽位移，光标下地形不动，笔画会被挤成一个点。
        // 关掉它就只能靠点击画点，画不出连续的 U/L 形。
        public static bool suppressCameraPan = true;

        // 屏幕固定像素半径：不随缩放变化
        public static float brushPixelRadius = 28f;

        // 反馈环的像素厚度
        public static float brushRingThickness = 3f;

        // 笔刷反馈环颜色（未按下 / 正在挖）
        public static Color brushColorIdle = new Color(1f, 0.85f, 0.2f, 0.85f);
        public static Color brushColorDig = new Color(1f, 0.25f, 0.15f, 0.95f);

        // 笔画采样步长。必须用【屏幕像素】而不是世界距离：
        // 放大到能看清地下时，整个屏幕可能才几十米宽，用 15m 当门槛会让
        // 第一点之后的所有位移都被判为"太近"而丢弃，整条笔画只剩 1 个点。
        public static float brushMinPixelStep = 8f;

        // 拖拽时的网格重建节流间隔（秒）。
        // 每加一个采样点就全量重建一次网格，拖快了会直接卡死。
        public static float brushRenderInterval = 0.12f;

        // 笔画管的半厚度【不再写死成世界距离】。
        // 之前 tubeHalfThickness=25m 是硬编码的世界距离，而视觉圆环是屏幕像素，
        // 两者单位不同、缩放后必然对不上。现在按屏幕半径换算：
        //     半厚度 = brushPixelRadius × (世界单位 / 像素)
        // 屏幕上圆环多大，挖出来的通道就多宽，且随缩放自动跟随。
        public static float brushMinHalfThickness = 2f;
        public static float brushMaxHalfThickness = 5000f;

        // ---------------- 调试 ----------------
        public static bool logEnabled = true;
        public static bool logVerbose = false;      // 高频细节
        public static bool logBrush = true;

        // 把 RenderVisual / RebuildColliders 的耗时打到控制台
        public static bool logTiming = true;

        // 屏幕左上角实时显示 FPS / 耗时 / 笔画信息
        public static bool showTimingOverlay = true;

        // 自建碰撞体可视化：把红区碰撞体画成实体色块。
        // 【默认关】：红区地壳现在用真实地形贴图渲染了，再叠一层半透明红块会把
        // 贴图糊住，分不清哪是岩石哪是标记。要查"生成了几块、连不连通"再临时开。
        public static bool debugDrawColliders = false;
        public static float debugColliderZOffset = -0.5f;   // 稍微往前，压住地形避免 z-fighting

        // 笔画轨迹可视化：已取消（黑色带会糊在地形上，且洞本身有黑底后就不需要它了）
        public static bool debugDrawStrokes = false;
        public static Color strokeColor = Color.black;
        public static float strokeVizZOffset = -1.0f;       // 比地形/红区都更靠前

        // 黑痕迹相对「管半厚度」的放大倍数。
        // 1.3 是为了让它盖住洞穴轮廓 —— 洞穴是按管半厚度挖的，视觉和逻辑同一套数据，
        // 痕迹按 1:1 画会恰好压在洞壁上、被锯齿啃掉一部分，放大一点才看得出是连续的带。
        public static float strokeVizScale = 1.3f;

        // 排序：地形 chunk 用 Default 层 + order 10（Chunk.CreateMesh 写死的）。
        // 痕迹要比星球【低一级】= 9：凡是和实心岩石重叠的部分会被地形盖住，
        // 只有落在洞穴空腔里的那段露出来 —— 黑带才不会糊在地表上。
        // （之前取 32767 压在最上面，整条黑带直接印在地表上，看不出洞在哪。）
        public const int terrainSortingOrder = 10;
        public const int strokeSortingOrder = terrainSortingOrder - 1;

        // 红区（顶板/背壁）地壳的材质。
        //
        // 默认【关】：地壳本来就是岩石，应该显示该位置的地形贴图
        // （uv/uv2/uv3 已按原生 Chunk 的配方复算过，贴图是对的）。
        // 之前强制套一层"纯黑内壁"材质，结果整条顶板糊成一块黑，
        // 看不出那是地壳还是空洞 —— 这也是"自建碰撞体是黑的"的来源。
        // 想做 VoxelCave 那种纯黑地下观感再开它。
        public static bool useCaveWallMaterial = false;

        // 洞穴空腔内部铺一层黑底（"洞自己搞黑色"，不再依赖笔画痕迹来标示）。
        // 与上面那项独立：黑的是【空腔】，贴图的是【岩石】。
        public static bool caveFillEnabled = true;

        // 地形贴图的 v 分量改用【绝对半径】而不是扇形的插值参数。
        //
        // 原生的地形网格是从圆心发散的扇形：圆心 uv=(0,1)、外缘 uv=(u,0)，
        // 中间线性插值。原生的可见表面半径恒为 R，所以 v 恒为 0，这套没问题。
        // 但我们的洞穴把"地表以下"暴露出来了：核心层外缘半径是 a(θ)（洞底），
        // 于是 v = 1 - ρ/a —— 分母是【每个 chunk 各自的洞深】。
        // 洞深随 chunk 变化，贴图的径向拉伸就随 chunk 变化，
        // 洞壁上的贴图被拉得忽长忽短、在 chunk 接缝处错开 —— 就是"贴图塌陷"。
        // 改成 v = 1 - ρ/R 后，v 只跟绝对半径有关，全星球一致；
        // 地表处（ρ≈R）v≈0，与原生一致，不影响原有观感。
        public static bool radialTerrainV = true;

        // 相邻碰撞体块之间的角向重叠量（归一化 0..1）。
        // 自造块和原生块共用同一套分格，理论上首尾相接；但每个块的
        // 局部原点不同、浮点的边界顶点会有微小差异，留一点重叠把缝堵上。
        // 太大没意义（会被地形盖住），太小还是会有缝。
        public static double colliderSeamEpsilon = 1e-7;

        // ---------------- 地下模式 ----------------
        // 玩家高度 < 0（0 米基准面以下）即视为地下：
        //   1) 才禁用水 —— 0 米以上可能正处在海里，水物理照常；
        //   2) 星球贴图切换成地壳图（terrainTexture_C，没有则退 _TextureB），回地表恢复。
        public static bool undergroundMode = true;

        // 程序化生成的地下分层贴图边长（像素）。按行星×层缓存，别开太大。
        public static int geoTextureSize = 256;

        // 洞穴内部黑底的 z 偏移。负值朝镜头，正值朝后。
        // 放在比地形略后的位置，让洞口边缘由地形网格自己压住，接缝更干净。
        public static float cavityFillZOffset = 0.5f;

        // 洞穴黑底相对空腔的放大倍数。
        // 1:1 时黑底边缘恰好压在洞壁轮廓线上，抗锯齿会把边缘啃掉一条，
        // 露出一圈"没包裹住"的背景色。放大一点（默认 1.25）让黑底伸进岩石
        // 后面（黑底画在地形后面，被岩石盖住），只有洞里的部分露出来。
        public static float cavityFillScale = 1.25f;

        // 碰撞路径瘦身阈值（米）。
        // Box2D 分解凹多边形时，重复点/近共线点会产生细长的退化多边形，
        // 表现就是洞里横着几根看不见的"细丝"挡路。瘦身把这类顶点剔掉。
        public static float colliderPathEpsilon = 0.01f;

        // 禁用水的渲染层（chunk 的水面网格）。逻辑层本就一直用 clampToWater:false 采样。
        public static bool disableWater = true;
    }
}
