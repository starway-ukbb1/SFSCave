# VoxelCave（历史版本 v0.15.1）

这是 SFSCave 的前身项目 **VoxelCave** 的历史源码存档，保留作纪念，不再维护。

> 当前活跃项目请见 [SFSCave](https://github.com/starway-ukbb1/SFSCave) 主分支。

## 它是什么

VoxelCave 是 Spaceflight Simulator 的一个早期洞穴 mod，约 2026 年 8 月开发。核心想法是 Terraria 式的 L 形洞穴：一条竖直入口竖井加埋地的水平隧道，视觉网格与自建物理碰撞体同步挖空，火箭可以飞进洞穴。

玩法上用"橡皮擦"模型：笔刷是屏幕上的一个圆，拖动时擦掉圆与行星相交的区域（视觉和碰撞同时擦除），被擦区域显示为近黑色。除静态 L 形洞穴外，还包含地质模式和北纬 30° 洞穴系统。

功能列表以源码 `Main.cs` 的描述为准。

## 源码

- `CaveCarver.cs` — 挖掘 / 擦除、地形生成、洞穴系统
- `CaveCollider.cs` — 自建物理碰撞体
- `CavePanel.cs` — 面板交互
- `CaveSystem.cs`、`TerrainGen.cs` — 洞穴系统与地形生成
- `PocketScannerPolar.cs` — 空腔扫描
- `FlightInfoGuard.cs`、`VCLog.cs` — 飞行信息保护与日志
- `Main.cs` — Harmony 入口
- `VoxelCave.csproj` — 项目文件

## 从源码编译

需要 .NET SDK。通过 `GameDir` 传入游戏安装目录：

```
dotnet build VoxelCave.csproj -c Release -p:GameDir="你的游戏安装目录"
```

依赖游戏本体 `Spaceflight Simulator_Data/Managed/` 下的程序集与 Harmony。目标游戏版本：1.0 及以上（该版本为历史存档，未针对新版游戏验证）。

## 许可

见主仓库 LICENSE。
