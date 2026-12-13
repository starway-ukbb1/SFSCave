# SFSCave

可挖穿的地下洞穴 mod for Spaceflight Simulator 1.7。这是从零重写的全新底层，非旧版修补丁。

> 旧版 v0.4.60 的完整源码仍保留在 git 历史中（commit `c11c736`），可随时检出。

## 功能

- **可挖洞穴**：开关挖掘模式后左键拖动画洞，可进入洞内飞行。
- **洞壁碰撞**：全周常驻洞壁，火箭高速飞行不穿模；原生地表按真实洞口压低，无洞区保留游戏原始地形。
- **海洋剖面**：地下模式显示从海平面到海底的水体，海岸线贴合真实地形；洞腔内不会误触发水物理。
- **存档**：收笔自动保存，按行星分别存储；换星球自动读取。
- **撤销 / 重做**：面板按钮操作；若撤销会填埋火箭则自动拒绝。
- **碰撞线诊断**：青色洞壁、黄色补偿弧、品红原生高度场、橙色外扩后的实体碰撞带。

## 安装

1. 把 `dist/SFSCave.dll` 和 `dist/CaveGeom.dll` 复制到游戏目录 `Mods/SFSCave/`。
2. 启动游戏并进入一个星球，用面板或 F8 打开挖掘模式，左键拖动挖洞。

依赖：Harmony（游戏自带）、Unity Mod Loader。目标游戏：Spaceflight Simulator 1.7。

## 操作

| 操作 | 说明 |
| --- | --- |
| 面板上排 | 撤销 / 重做 / 清空 |
| 面板下排 | 挖掘开关 / 碰撞线显示开关 |
| F8 | 切换挖掘模式 |
| F9 | 切换碰撞线显示 |
| 左键拖动 | 挖洞（挖掘模式开启时） |

面板标题栏可拖动。

## 从源码编译

需要 .NET SDK。仓库不保存任何本机游戏路径，构建时通过 `GameDir` 传入游戏安装目录：

```
dotnet build SFSCave/SFSCave.csproj -p:GameDir="你的游戏安装目录"
```

产物在 `SFSCave/bin/Debug/netstandard2.1/`，与 `CaveGeom.dll` 一同放入 `Mods/SFSCave/`。

## 项目结构

- `SFSCave/` — mod 主程序（Harmony patches、笔刷、面板、水体、轨迹预览）
- `CaveGeom/` — 独立几何库（胶囊轮廓、多边形并集、地表裁剪、首墙查询）
- `dist/` — 预编译 DLL
- `CHANGELOG.md` — 更新记录

## 许可

见 LICENSE。
