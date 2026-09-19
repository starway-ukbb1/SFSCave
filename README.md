# SFSCave · 地下洞穴

> Spaceflight Simulator 模组 —— 在行星地表下面**真的挖出可以走进去的洞穴**。

SFS 的地形是"一层高度场 + 三角扇网格"，本身没有"内部空间"这个概念。
本模组不去改那份高度场，而是把洞穴做成**一层独立的碰撞体与网格**，于是洞顶、洞壁、洞底都是实体，
火箭/宇航员能进去、能撞到壁、能停在洞底 —— 而不是"看得见洞但穿模"。

---

## 原理

每条"笔画"在地表某处把岩层切成三段：

```
        红区  [b, rSurf]   顶板 / 背壁 —— 自建碰撞体
        空腔  [a, b]       空，可进入      ← 洞穴本体
        下实体 [0, a]      原生碰撞体被改写到这里，玩家落在洞底
```

- **视觉**：Harmony 反射定位 `DynamicTerrain+DynamicChunk`（每个地形 chunk 的构建口）注入网格改写。
- **物理**：同样反射定位 `TerrainColliderManager+Chunk` 注入碰撞体改写。
  两者**同步挖空**，这是"能走进去"和"看得见"不分家的前提。
- **不改高度场**：洞是独立的碰撞层，所以原生 `GetTerrainHeightAtAngle` 读到的仍是原来那层地表
  —— 这也意味着**其他依赖高度场的系统（比如海浪）不会因为挖了洞就漏进洞里**（代价是它们"看不见"洞）。

⚠️ **坐标系是这类"全星球单物体几何"最大的坑**（已在本工程内踩全并记录）：
原生地形的挂载点**不是** `Planet.transform`，而是独立的 `<codeName> Dynamic Terrain` root 物体，
且它的世界坐标与 `Planet.transform` 并不相同；物理侧更是另一套坐标系（SFS 有浮动原点，
`WorldView.ToLocalPosition(global) = global − positionOffset`）。
自建几何必须挂对父级、按**绝对行星角**绘制，**绝不能复制某个 chunk 的 transform**（每个 chunk 带的旋转+偏移都不同，
复制任一 chunk 只有那一段对得上，其余整体错位）。

---

## 挖掘模式（画笔）

按 **`F8`** 开/关挖掘模式。开启后鼠标左键拖拽 = 沿轨迹开挖（同时屏蔽 SFS 原本的"左键拖拽平移相机"）。

| 配置项 | 含义 |
|---|---|
| `brushEnabled` | 是否启用画笔 |
| `brushToggleKey` | 切换键（默认 `F8`） |
| `brushPixelRadius` / `brushRingThickness` | 笔刷半径 / 环宽（像素） |
| `brushMinPixelStep` | 采样最小步长（防抖与性能） |
| `brushMinHalfThickness` / `brushMaxHalfThickness` | 洞穴半厚度的上下限 |
| `suppressCameraPan` | 挖掘时屏蔽原生相机平移 |

## 其他配置

| 配置项 | 含义 |
|---|---|
| `enabled` | 总开关 |
| `tubeHalfThickness` / `minRedThickness` | 管道半厚度 / 红色区最小厚度 |
| `autoCreateCollider` | 是否自动生成碰撞体 |
| `matchNativeVertexDensity` | 与原生网格顶点密度对齐（`1.0` = 完全一致） |
| `vertexDensityMultiplier` / `surfaceStep` | 密度倍率 / 手动步长（后者仅在不对齐时生效） |
| `smoothTube` | 管道平滑 |
| `minLod` | 参与改造的最低 LOD（性能取舍） |
| `seedDemoStrokes` / `demoStrokeCount` / `demoDepthMin` / `demoDepthMax` / `demoTunnelFrac` / `demoCenterAngleDeg` / `demoSpreadDeg` | 进世界时自动生成的示范洞穴（位置/深度/角度分布） |

配置在 `CaveConfig` 里，改完重编或按其热键重载（见 `CaveLog` 输出）。

---

## 安装与构建

```
Mods/SFSCave/SFSCave.dll
```

```bash
dotnet build -c Release
```

最低游戏版本 **1.0**（SFS 1.5 / 1.6 均可，反射定位 API，抗版本差异）。

## 许可

MIT © 2026 ukbb1 —— 见 [LICENSE](LICENSE)。
