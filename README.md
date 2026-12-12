# SFSCave（全新底层）

可挖穿的地下洞穴 mod for Spaceflight Simulator 1.7。这是从零重写的全新底层，非旧版修补丁。

> 当前 main 分支 = 全新底层。旧版 v0.4.60 的完整源码仍保留在 git 历史中（commit `c11c736`），可随时检出。

## 功能

- **可挖洞穴**：F8 开关挖掘模式，左键拖动画洞，可进入洞内飞行。
- **洞壁碰撞**：全周常驻洞壁，火箭高速飞行不穿模；原生地表按首墙半径压低（只压真洞区），海洋/无洞区保留游戏原始地形。
- **原生精确地表**：直接消费游戏的 `GetTerrainHeightAtAngle`，海岸线零插值误差。
- **海洋水体剖面**：地下模式显示从海平面到海底的蓝色水体，贴合真实海岸线。
- **笔画轨迹预览**：拖笔刷实时预览，收笔后刷新为底层并集结果（端帽完整）。
- **海下洞**：洞腔内自动跳过水物理（不会在空气洞里产生浮力）。

## 安装

1. 把 `dist/SFSCave.dll` 和 `dist/CaveGeom.dll` 复制到游戏目录 `Mods/SFSCave/`。
2. 启动游戏，进一个星球，按 **F8** 开关挖掘模式，左键拖动画洞。

依赖：Harmony（游戏自带）、Unity Mod Loader。目标游戏：Spaceflight Simulator 1.7。

## 从源码编译

需要 .NET SDK。项目引用游戏目录的 DLL，先改 `SFSCave/SFSCave.csproj` 里的 `<GameDir>` 指向你的游戏安装目录，然后：

```
dotnet build SFSCave/SFSCave.csproj -c Release
```

产物在 `SFSCave/bin/Release/netstandard2.1/`，连同 `CaveGeom.dll` 一起放进 `Mods/SFSCave/`。

## 项目结构

- `SFSCave/` — mod 主程序（Harmony patches、笔刷、水体、轨迹预览）
- `CaveGeom/` — 独立几何库（胶囊轮廓、多边形并集、地表裁剪、首墙查询）
- `dist/` — 预编译 DLL
- `CHANGELOG.md` — 本次全新底层的更新详情

## 操作键

- **F8**：开关挖掘模式
- 左键拖动：挖洞

## 许可

见 LICENSE。
