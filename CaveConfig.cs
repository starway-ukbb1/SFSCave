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

        // 【薄段过滤阈值 v0.4.22 修复】BuildUF 里"实体段 <= 阈值就丢"的绝对阈值。
        // 原为硬编码 2m：远景笔刷世界半厚 25m > chunk 角宽 22m，把岩层挤成 <2m
        // 薄片 → 全被过滤 → 单 chunk 内的笔挖不出洞（细笔/拉近视野正常）。
        // 改相对值：max(minRedThickness, 管半厚 × 比例)。粗笔放宽阈值保住薄岩层，
        // 细笔仍用 2m 不受影响。比例可调；0 或负 → 退回固定 minRedThickness。
        public static double minSolidSegRatio = 0.0;   // 0=退回固定 minRedThickness(2m)；相对值曾把阈值放大到12.5m误杀正常段，已停用

        // v0.4.23：BuildUF 同角“伪细缝”合并阈值（米）。
        // 【不能用 tubeHalfThickness=25m】那是全局配置值，不是实际笔画半厚
        // （屏幕像素换算，实测 3~12m）。用它会把收口角厚度 6m 的真洞当伪缝填实，
        // 表现就是“悬空岛里挖的洞被吃掉一部分”。U 形自交伪缝只有 1~3m，
        // 这里用独立小阈值即可；game_sandbox.html A/B 验证 25m→5m 吃洞归零。
        public static double pseudoGapMax = 2.0;

        // v0.4.25：path 最小面积（平方米）。圆管自交/端帽收口偶尔会吐出
        // “顶点几十个、面积只有几平方米”的细条 path —— Box2D 会把它剖成细丝，
        // 渲染严格同源后也会显示成细丝。在 EmitUFPath 出口按面积过滤，
        // 碰撞和渲染同时消失，不会重新制造“看得见/撞得到”不一致。
        public static double minPathArea = 16.0;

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

        // ---------------- v0.4.41：采样结果缓存（方案 A，子代理实现）----------------
        // 按采样角缓存“未截断的合并区间”，命中时只叠加新增笔画，历史笔画不再重扫。
        // false = 完全走原始全量 Sample（回退开关）。
        public static bool sampleCacheEnabled = true;

        // true = 对同一批采样角同时跑“增量缓存路径”和“原始全量路径”，逐角比对
        // cavities（Span.a/b 容差 1e-6）。不一致 Warn 打印并采用全量结果保证画面正确。
        // 【测性能前请置 false】：校验模式会让 Sample 跑两遍。
        public static bool cacheVerify = false;   // 默认关（校验会双跑拖慢）；A 的 headless fuzz 已验证 0 差异

        // 单颗行星缓存的最大角度条目数，超了整表清空（只丢性能不丢正确性）。
        public const int sampleCacheMaxEntries = 200000;

        // v0.4.47：洞穴黑底是纯平面 quad + Sprites/Default（unlit），法线不参与渲染。
        // 跳过 RecalculateNormals 省 5~15% 建网格耗时；若黑底显示异常置 false 回退。
        public static bool skipFillNormals = true;

        // 【拖拽低密度 v0.4.16】拖拽中（pending 笔画）每个笔画点的角向加密采样数，
        // 松手提交后回到 cavityArcSamples。实测拖拽一次重建 25 chunk × 3 套 mesh，
        // 采样角数随笔画点数线性增长 → 采样 180ms + 建网格 360ms。
        // 预览用 3 个采样点（糙一点但跟手），收笔 CommitStroke 仍用完整 5 → 最终质量不变。
        // 单线程全局标志，由 CaveBrush 起笔/收笔时切换；不得在别处写。
        public static bool dragLowDetail = false;
        public const int dragArcSamples = 3;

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

        // 【实时绘制补点】鼠标拖快/转弯时一帧能跨几百像素，只在整像素步长处采一个点会让
        // 相邻笔刷点世界间距 >> 2t → 圆管断裂 → 每个点成一个独立空腔/碰撞体（实测"自建碰撞体过多"）。
        // 打开后在两点间按世界间距 <= interpSpacingRatio×t 插值补点，保证圆管连续重叠。
        public static bool brushInterpolate = true;
        public static double brushInterpSpacingRatio = 0.8;   // 补点间距 / 管半厚，<1 保证重叠
        public static int brushInterpMaxPoints = 64;          // 单次补点上限，防半厚极小时补爆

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
        public static bool debugDrawColliders = false;  // v0.4.24：改运行时按钮切换（Meth 面板），默认关

        // v0.4.24：渲染网格严格走 BuildShadowPaths 发出的同一份 path。
        // false = 旧行为（BuildShadowMesh 按精确段另铺 quad，可能与碰撞不完全一致）。
        public static bool renderMatchesCollider = true;

        public static float debugColliderZOffset = -0.5f;   // 稍微往前，压住地形避免 z-fighting

        // 笔画轨迹可视化：拖拽时的轻量预览层。挖洞全程只走这条，不重建地形。
        // 松手 CommitStroke 才一次性重建 mesh + collider（见 dragPreviewOnly）。
        public static bool debugDrawStrokes = true;

        // 【拖拽只涂色 v0.4.17】拖拽中不重建地形 mesh/collider，只更新轻量笔画带；
        // 松手时一次性做全 mesh + collider。
        // 实测拖拽重建 25 chunk × 3 套 mesh = 500ms+，是卡顿唯一来源；
        // 飞船在拖拽期间本来也下不去，没有实时碰撞的需求。
        public static bool dragPreviewOnly = true;
        public static Color strokeColor = Color.black;
        // 拖拽涂色带颜色。v0.4.22：从「岩体暗色」改成【纯灰】——
        // 岩体暗色在地下岩层背景上对比度不足，玩家看不出笔刷轨迹。
        // R=G=B 即中性灰；alpha 0.9 保证压住地形但留一点底下质感。
        public static Color strokePreviewColor = new Color(0.62f, 0.62f, 0.62f, 0.9f);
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

        // v0.4.54 临时诊断：打印 CaveRed 与原生地形 chunk 的材质/shader/贴图名，
        // 以及两者在同角度的 uv/uv2/uv3 对比，定位"沙滩白"。定位完关掉。
        public static bool uvColorDiag = false;   // v0.4.59：定位完成，关掉刷屏日志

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

        // v0.4.58：自建碰撞体洞壁的 uv.y 映射。
        // 起初用 1-r/R（固定全局 R），月球上 v≈1e-4 出 1D 条纹；
        // 改成 (rs-r)/depth 后实测 depth=20000 正常（v≈1e-4，接近原生但用【局部地表半径 rs】而非全局 R）。
        // 关键差异：rs 含地形起伏、逐角变化，让相邻顶点 v 有真实的小差异，shader 导数不再退化。
        // depth 越大 v 越小、越接近原生地表色；20000 是实测平衡点。
        public static bool caveWallRadialUv = true;
        public static float caveWallUvDepth = 20000f;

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

        // 洞内壁/黑底/涂色带的暗色系数（乘到岩体贴图上的 RGB tint）。
        // 0=纯黑（旧行为），0.45=岩体压到 45% 亮度，1=原岩体色。
        public static float caveWallDark = 0.45f;

        // 洞穴内部黑底的 z 偏移。负值朝镜头，正值朝后。
        // 放在比地形略后的位置，让洞口边缘由地形网格自己压住，接缝更干净。
        public static float cavityFillZOffset = 0.5f;

        // 洞穴黑底相对空腔的放大倍数。
        // 1:1 时黑底边缘恰好压在洞壁轮廓线上，抗锯齿会把边缘啃掉一条，
        // 露出一圈"没包裹住"的背景色。放大让黑底伸进岩石后面（黑底画在地形后面，
        // 被岩石盖住），只有洞里的部分露出来 —— 确保空腔颜色无遗漏。
        // v0.4.60：1.25→2，进一步盖住洞边缘亮边（用户要求"无遗漏"）。
        public static float cavityFillScale = 2f;

        // 碰撞路径瘦身阈值（米）。
        // Box2D 分解凹多边形时，重复点/近共线点会产生细长的退化多边形，
        // 表现就是洞里横着几根看不见的"细丝"挡路。瘦身把这类顶点剔掉。
        public static float colliderPathEpsilon = 0.01f;

        // 红区碰撞块切分方式。
        // true  = StripConvex 判凸：月牙带 n≥2 必非凸 → 逐段切成凸四边形（实测 83 块）
        // false = 不判凸，整条带按 <=256 顶点上限切成大块（实测碰撞正常、path 少）
        // 【2026-12-04 实测】false 胜出；true 保留作对照。
        public static bool convexSplitEnabled = false;

        // 碰撞体足量日志：逐块打印角域/采样数/空腔点/实体层数/path 数/每条 path 顶点数，
        // 每次重建后再打一行全星汇总。诊断用；平时可关（避免刷屏+GC）。
        public static bool logColliderDetail = true;

        // 【灯泡模型】自建碰撞体生成方式。
        // true  = 灯泡模型：笔画=墙、光从核心径向射、只第一堵墙挡光、背光[b0,rSurf]连成块。
        //         实测竖井2 / U形3 / 闭合圈2 / 横坑1 / 双层1。
        // false = 旧的径向分层：遍历所有空腔层各出一条红区带（实测碎成17块）。
        public static bool bulbColliderModel = true;

        // 【连通域模型 v0.4.7】首墙阴影 + 2D flood fill 连通域。
        // true  = 阴影起点取 c[0].b、扣掉所有后续笔画 c[1..]，在 (θ,r) 网格做
        //         4-邻接 flood fill，一个连通域 = 一个自建碰撞体，边界追踪导多边形。
        //         修复逐角扫描在 U 形拐角把岩芯切出伪细楔的问题（U形 3→1，闭合圈仍 2）。
        //         碰撞与渲染共用同一份连通域结果。
        // false = 旧 BuildShadowBands 逐角扫描（U 形会碎成 3~5 块）。
        public static bool componentModel = true;

        // 【无格子连通域 v0.4.8】精确实体段 + Union-Find，替代格子 flood fill。
        // true  = 每角的精确径向段 [c[i].b, c[i+1].a]，相邻角径向重叠就 Union-Find 合并；
        //         每连通域每角度取段包络（填实 U 形拐角伪细缝），边界是精确采样值→无方块化。
        //         数量规则与 HTML 验证一致：竖井1 / U形1 / 闭合圈2 / 横坑1 / X形1。
        // false = 回退到格子 flood fill（componentModel，边界有格子锯齿）。
        // 优先级高于 componentModel。
        public static bool ufModel = true;

        // 【洞口端帽倾斜跨度 v0.4.9】端帽从洞口斜向延拓到地表，跨越的采样角数。
        // 1=几乎竖直（v0.4.9 原样）；8=水平约20m、明显倾斜；越大越缓但盖住更多地表岩层。
        // 端帽终点取 theta[k±span] 的地表点，要求中间角全无洞。
        // v0.4.22：8→1。斜端帽跨 8 角会在相邻 path 间拉出细丝，1 几乎竖直、消除细丝。
        // 20:19 实测：端帽 1 在洞两端透蓝天（端帽缝），临时改回 8 对照。
        public static int ufCapSpan = 8;

        // 【细丝外扩 v0.4.22】把自建碰撞体 path 沿外法线外扩，堵住 Box2D 剖分细丝。
        // 碰撞走 ExpandPolygon(colliderExpand)；渲染实体带半径同步外扩 renderExpand
        // （外边界夹到 rSurf 内），两者一致。0=关闭，回到 v0.4.21 行为。
        // 2026-12-05 20:01 实测调整：碰撞外扩关掉（0，避免近共线细丝），渲染外扩加大到 0.2
        // ——视觉实体带比碰撞体略宽，盖住接缝，物理侧不再外扩。
        // 2026-12-06：用户接受缩小洞以堵住贯穿 chunk 的竖直裂缝
        // （沙盒实测 expand=1m 竖缝堵死、0.5m 折中）。碰撞/渲染同步外扩。
        // v0.4.44：全局外扩回到 0.5m（v0.4.43 的 1.5m 全局会把整条隧道压窄，非本意）。
        // 洞穴端竖缝改为【仅两端】局部加宽处理：endcapExpand=1.5m。
        public static double colliderExpand = 0.5;
        public static double renderExpand = 0.5;
        // v0.4.44：仅在 path 的两个洞口端(eL/eR 端帽侧)额外横向加宽的量（米）。
        // 靠里向外+靠外向里各 1.5m 重叠堵死端部竖缝，中段保持 0.5m 不变 → 洞中段不被压窄。
        public static double endcapExpand = 1.5;
        // 端部渐变区宽度（米）：离最左/最右端这个距离内从 0.5m 渐变到 1.5m。
        // 超过 path 横向全宽一半时自动截断，避免两端渐变区重叠。
        public static double endcapWindow = 12.0;

        // 2026-12-06：外扩只作用于切向 x（横向），不动径向 y —— 堵竖直缝但不缩小洞的上下边界。
        public static bool expandHorizontalOnly = true;

        // v0.4.33：细丝诊断（只报不删）。用户线索：细丝 = 长宽比极高 + 必和上下独立 path 接触。
        // v0.4.34：诊断判据已被实测证实，升级为真正的过滤。默认关诊断日志（高频 O(n²) 端点距离
        // 计算是收笔卡顿源之一），只保留过滤；需要排查时手动打开。
        public static bool thinPathDiag = false;   // v0.4.51：抓完漏网细丝，v0.4.52 关回
        public static double thinPathAspect = 6.0;   // 长宽比超过此值视为“细长候选”
        public static int thinPathDiagTop = 60;      // v0.4.51：临时调大覆盖所有 path（排查完改回16）
        public static double thinDiagContactEps = 0.5; // 接触容差（米）
        // v0.4.35 宽口径诊断：比过滤判据更松，把“接近判据但没命中”的 path 也打出来，
        // 看漏网细丝到底差在哪一项（aspect / 短边 / 端点距离）。只报不删。
        public static double thinDiagLooseAspect = 2.5;
        public static double thinDiagLooseWidth = 10.0;

        // v0.4.36 细颈诊断：细丝现在是正常 path 内部的细长凸起，不再独立成 path。
        // “细颈”= 多边形边界上两个顶点空间很近、但沿边界绕了很远的一对。
        // 打印最近的一对 + 两段面积，先看清形态再设计“内部切除”，绝不自作主张切。
        public static bool neckDiag = false;  // v0.4.37：诊断完成，关掉
        public static double neckDistThr = 12.0;   // 细颈空间距离上限（米）
        public static int neckMinSep = 5;          // 沿边界至少隔几个顶点才算（排除正常 lo/hi 相邻）

        // v0.4.37：内部细刺切除。细丝是正常 path 内部的细长凸起，不能整条删，
        // 而是在“细颈”处切开、丢掉细长那段、用短弦连回主体。
        // 判据（来自 v0.4.36 实测）：颈宽<=spurNeckWidth、细段面积/主体面积<=spurAreaRatio、
        // 细段顶点>=spurMinVerts、主体顶点>=spurMinBodyVerts。全部满足才切，宁可漏切不误切。
        public static bool spurCutEnabled = true;
        public static double spurNeckWidth = 4.0;    // 颈宽上限（米），实测细刺 2.9~3.65m
        public static double spurNeckMin = 0.5;      // 颈宽下限（米）：排除重合退化边（距离≈0，v0.4.38）
        // v0.4.45：面积占比判据作废——主体小时细丝占比也会很大而漏网（用户实测）。
        // 改用绝对判据：细段弧长/颈宽（矩形细丝的弧长是宽度很多倍），与主体大小无关。
        public static double spurAspect = 5.0;       // 废弃（v0.4.46 改用面积÷长度）
        // v0.4.46：细丝宽度 = 2×细段面积/细段弧长，<= 此值判为细丝（量纲=米，与主体大小无关）。
        // 实测细丝 2×104/189≈1.1m，正常隧道壁 2×43585/2107≈41m，阈值取 2.5m 可区分。
        public static double spurWidthFromArea = 2.5;
        public static double spurAreaRatio = 0.06;  // 保留但仅作参考，不再用于判定
        public static double spurMinArea = 20.0;    // 细段面积下限，排除 0~1㎡ 锯齿
        public static bool spurCandidateLog = true; // 打印所有颈宽合格候选的判据值，定位漏网
        public static int spurMinVerts = 6;          // 细段至少几个顶点（v0.4.38：4 会抓到 0㎡ 退化边，改 6 对齐诊断版间距5）
        public static int spurMinBodyVerts = 12;     // 主体至少几个顶点（保护小多边形）
        public static bool spurCutLog = true;

        // v0.4.50：debug 把"形态像细丝但宽度超标、没被切"的可疑段标黄，肉眼确认判据漏了什么。
        // 只影响 debug 绘制，不改切除逻辑。默认 false；要看得手动开。
        public static bool markSuspectSpurs = false;  // v0.4.51：保持关（黄色标的是内部刺，非用户细丝）
        public static double suspectSpurMaxWidth = 8.0;  // 可疑段 2A/L 上限（超过这个不算细丝）

        // v0.4.34：细丝过滤总开关。判据（v0.4.33 端点诊断实测验证）：
        //   aspect >= thinPathAspect && min(boxW,boxH) <= thinFilterWidth
        //   && 上端点贴着别的 path(<=thinDiagContactEps) && 下端点也贴着别的 path
        // 过滤放在 BuildUFPaths 出口，碰撞与渲染共用同一份结果，严格同源。
        public static bool thinPathFilter = true;
        public static double thinFilterWidth = 4.0;   // 细宽阈值：较短边 <= 4m 才算细丝
        public static bool thinFilterLog = true;      // 打印被删细丝（低频，仅真删时打）
        // v0.4.52：漏网细丝补丁。实测细丝 box≈2.6~3.2x70.7、aspect 22~27、verts 7~8，
        // 但端点距 0.5~1.45m 超过 0.5m 阈值而漏删。加"极窄+极少顶点"形态判据（OR 原端点判据）。
        // 实测 aspect>=15 的 path 全是 verts7~8 细丝，正常 path verts 18~127，0 误伤。
        public static bool thinFilterByShape = true;
        public static double thinFilterShapeAspect = 15.0;
        public static int thinFilterShapeMaxVerts = 10;


        // v0.4.34：chunk 脏标记 + 采样缓存。同一 version 下重复刷新直接跳过未变 chunk；
        // 只处理笔画角域覆盖到的块。关掉可在出问题时快速回退到“每次全算”。
        public static bool chunkDirtyEnabled = true;

        // 【局部包络补段 v0.4.14】修"拆3段就会裂"。
        // true  = 层 j>0 的链断开时，在收口角补 [整段 ∩ 本层段 lo/hi]：
        //         整段是该角层0/层1合并后的真实实体，取交集使补段 hi 被整段外缘截住，
        //         停在真洞之前 → 补缝但不吃洞。输出全是简单多边形，无内孔 path。
        // false = v0.4.11 原样分层导出（断链处留缝）。
        public static bool ufLocalEnvelope = true;

        // 连通域网格半径方向行数。越大边界越平滑但越慢；96 实测形状正确、格子锯齿可接受。
        public static int componentGridRows = 96;

        // 视觉 mesh 用的连通域网格行数。比碰撞少得多（视觉采样角更密），
        // 省顶点；锯齿被地层贴图掩盖，肉眼不明显。0 = 与碰撞共用 componentGridRows。
        public static int componentVisualGridRows = 24;

        // 【灯泡模型渲染】上覆实体层用背光区生成，与碰撞完全一致（渲染=碰撞，消除漏天蓝缝）。
        // false = 旧的三层空腔上方面（悬空岛/顶板），与灯泡碰撞对不上。
        public static bool bulbRenderModel = true;

        // 【渲染细分】灯泡渲染的两种铺面方式：
        // false = 逐层【严格阴影区】：渲染判定与碰撞 BuildShadowPaths 逐字对应，几何完全一致。
        //         洞口段的缝是灯泡模型本身的几何结果（不是 bug），接受它。双层视觉正确。
        // true  = 单层（旧 0.4.1）：每角一段 [c[0].b, rSurf] 铺到地表，无缝但把内部空腔填成绿岩
        //         —— 违背"笔画=墙=空气"，双层视觉合并，仅作对照，勿作默认。
        // 碰撞层始终用逐层 BuildShadowPaths（双层物理正确），此开关只影响渲染。
        public static bool shadowRenderSingleLayer = false;

        // 禁用水的渲染层（chunk 的水面网格）。逻辑层本就一直用 clampToWater:false 采样。
        public static bool disableWater = true;
    }
}
