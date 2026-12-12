# SFSCave 全新底层 · 本次更新（2026-12-12 ~ 12-13）

> 从 ARCH_SPEC 沙盒落地为可玩的新一代洞穴 mod。核心：可挖穿的地下洞穴 + 全周常驻洞壁碰撞 + 原生精确地表 + 海洋水体剖面 + 笔画轨迹并集预览。

## 一、底层架构（全新，非旧 mod 修补丁）

- **CaveGeom 几何库**（独立项目）：胶囊轮廓（`CapsuleEnvelope`）→ 多边形并集（`PolygonClipping`）→ 地表裁剪（`ClipChainToSurface`）→ 首墙查询（`FirstWallRadius`）。移植自规格沙盒，C# 实现。
- **高度场同源判据**：`SurfFn` 直接调游戏 `Planet.GetTerrainHeightAtAngle(θ, false)` + 量化缓存，**弃用自建插值表**（4096 表在海岸线误差近 2km，是之前洞/补偿弧错位的根因）。clamp:false 不受 P5 hook 污染。
- **P1/P5 挂点**：P1 chunk 构造 postfix 改写 `PolygonCollider2D.points` 地表点（高度场真正落地）；P5 `GetTerrainHeightAtAngles` postfix 只在 `clamp:true` 且真洞区压低，保护海洋入水/接地。
- **全周常驻描边**：自建洞壁 collider 脱离 chunk、全周常驻容器（`DontDestroyOnLoad`），火箭高速不失效；每段独立实心矩形 `PolygonCollider2D`（单向岩石侧加厚），不用 CompositeCollider（会随 chunk 切换丢失）。

## 二、洞穴物理与碰撞

- 独立实心矩形段 + 单向加厚（洞腔侧保持不变，岩石侧外扩），规避零厚度 EdgeCollider 高速插入卡墙；AABB 预筛防止侵入相邻洞腔。
- 原生 collider 地表点按首墙半径压低（只压真洞区），无洞海洋区保留游戏原始精确地形，海底碰撞不被插值污染。

## 三、海洋水体（本次攻关重点）

- **CaveOcean**：地下模式显示海洋剖面水体，从海平面 R 填到真实海底。
- 判据 `h<0`（与游戏真实下压结果、旧 mod、实机 CSV 逐点同源），采样 4m/点、玩家角度 ±8° 窗口低频重建（旧 mod 按 chunk 的等价实现）。
- 修复历程（关键教训）：oceanMask 判据比真实 h<0 多判 **0.8%（24/2880）浅滩点** → 水带爬上岸；全周 2880 点 = 687m/点 → 海岸线拉成几百米斜坡。两者都修正后水带贴合真实海岸。

## 四、笔画轨迹预览

- 拖笔刷时逐笔扩带实时预览（0.24ms/帧）；**收笔后刷新为底层并集结果**（`RebuildFromUnion` + 耳切三角化），端帽是并集轮廓一部分、天然完整，与碰撞同源。
- 端帽绕序修复（Cull Off + Z 提前），轨迹深度去重（ZTest=Less/ZWrite=On）防交叉处 alpha 累积。

## 五、取舍与清理

- **地层材质切换（地质图）已停用**：用户决定不换地下贴图，进地下保留游戏原生地表（岸线/海底色原样）。`CaveStrata` 简化为空壳。
- P6 海下洞：洞腔内跳过水物理（spine≤hw 判据），`_verify --uwcave` 验证。
- 发布版已清理全部 F6/F7 诊断开关与 PERF/OCEAN 埋点日志。

## 六、验证

- `_verify/` 30+ 验证脚本（shape/seam/bridge/field/clip/uwcave/oshape/solidband/shift 等），基线 9/9 通过。
- 性能实测：拖笔刷轨迹重建 avg 0.24ms / max 3.76ms；收笔并集+高度场+collider 稳定 9~17ms（1~2笔）。

## 交付物

- `SFSCave/`（mod 源码，netstandard2.1）+ `CaveGeom/`（几何库）
- 编译产物 `SFSCave.dll` + `CaveGeom.dll`
- `_verify/`（离线验证脚本）、`HANDOFF.md`（完整交接与调试记录）
