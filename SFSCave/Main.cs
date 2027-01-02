using System;
using System.Reflection;
using HarmonyLib;
using SFS.WorldBase;
using UnityEngine;

namespace SFSCave
{
    // Entry point. Registers Harmony patches by reflection (no compile-time access needed
    // for nested/private game types). Geometry core lives in CaveGeom (pure, zero-dependency).
    public class Main : ModLoader.Mod
    {
        const string Asm = ", Assembly-CSharp";

        static Main()
        {
            try
            {
                var harmony = new Harmony("com.sfsCave.reboot.mod");
                // P1' 已停用：GetTerrainPoints 的 out height[] 在 return 前已被消费成 points，
                // postfix 改写无效（静态证明，见 JAGGED_INVESTIGATION/P1 章节）。
                // 高度场改由 P1（Chunk ctor postfix 直接改 PolygonCollider2D.points）落地。
                // PatchGetTerrainPoints(harmony);
                PatchColliderChunk(harmony);   // P1（真正生效的高度场落地）
                PatchDrag(harmony);            // P3
                PatchTerrainHeight(harmony);   // P5
                PatchTerrainSamples(harmony);  // P7: 增高场（视觉/碰撞/读数一处生效）
                PatchIsInsideTerrain(harmony); // P4 (framework; falls through)
                PatchWaterRocket(harmony);     // P6: 洞内不算水（海下洞）
                PatchRocketSpawn(harmony);       // P8: 火箭发射落点走高度场（地形调节）
                PatchViewChunk(harmony);         // P9: 视觉Chunk UV高度选择性重算 → 海岸线只随"海里面抬高"刷新
                SpawnBrush();
                CaveL10n.Init();
                Debug.Log("[SFSCave] reboot loaded: union-based wall edges + D1/D2/D3/D4; lang=" + CaveL10n.Code);
            }
            catch (Exception e) { Debug.LogException(e); }
        }

        // P1': TerrainModule.GetTerrainPoints(double,double,int,bool,bool,Planet,out Double2,out double[],out double[])
        // postfix 仅 forCollider==true 时把 height[i] 改成 首墙半径-R，让原生 collider 按绿线造；
        // 视觉走 forCollider:false 不受影响。这是"绿线=collider"落地的关键挂点。
        static void PatchGetTerrainPoints(Harmony h)
        {
            try
            {
                var t = Type.GetType("SFS.World.PlanetModules.TerrainModule, Assembly-CSharp");
                if (t == null) { Warn("TerrainModule 未找到，P1' 跳过"); return; }
                MethodInfo m = null;
                foreach (var mi in t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (mi.Name != "GetTerrainPoints") continue;
                    var ps = mi.GetParameters();
                    if (ps.Length == 9 && ps[4].ParameterType == typeof(bool)) { m = mi; break; } // forCollider 在第5位
                }
                if (m == null) { Warn("GetTerrainPoints 签名未匹配，P1' 跳过"); return; }
                var pm = M("GetTerrainPointsPostfix");
                if (pm == null) { Warn("GetTerrainPointsPostfix 未找到"); return; }
                h.Patch(m, postfix: pm);
                Debug.Log("[SFSCave] P1' 已挂 GetTerrainPoints（collider 按首墙半径造）");
            }
            catch (Exception e) { Debug.LogException(e); }
        }

        static void PatchColliderChunk(Harmony h)
        {
            try
            {
                var t = Type.GetType("SFS.World.Terrain.TerrainColliderManager+Chunk" + Asm);
                if (t == null) { Warn("TerrainColliderManager+Chunk not found; physics injection skipped."); return; }
                ConstructorInfo ctor = null;
                foreach (var c in t.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    var p = c.GetParameters();
                    if (p.Length == 4 && p[0].ParameterType == typeof(double) && p[1].ParameterType == typeof(double)
                        && p[2].ParameterType == typeof(Planet) && p[3].ParameterType == typeof(Transform))
                    { ctor = c; break; }
                }
                if (ctor == null) { Warn("Chunk ctor signature not found."); return; }
                var pm = M("ColliderPostfix");
                if (pm == null) { Warn("ColliderPostfix method not found."); return; }
                h.Patch(ctor, postfix: pm);
                Debug.Log("[SFSCave] P1 patch 已注册到 " + ctor.DeclaringType.FullName + ".ctor");
            }
            catch (Exception e) { Debug.LogException(e); }
        }

        // P9: 视觉 Chunk (SFS.World.Terrain.Chunk) ctor postfix —— 海岸线选择性重算。
        //   地形调节(P7)把 lift 叠加写进 UV 高度编码(uv4.x / uv5.y / uv6.y)。
        //   这里构造后按语义修正 UV：海里面抬高(h<0&&lift>0)用 h+lift 重算海岸线，
        //   其余(调盆地/陆地)锁原生 h(不冒假海岸线)。顶点半径保持含 lift 不动。
        static void PatchViewChunk(Harmony h)
        {
            try
            {
                var t = Type.GetType("SFS.World.Terrain.Chunk" + Asm);
                if (t == null) { Warn("View Chunk not found; coast-lock skipped."); return; }
                ConstructorInfo ctor = null;
                foreach (var c in t.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    var ps = c.GetParameters();
                    // (Transform,double,double,int,Planet,(Material,Material),bool,Transform,bool)
                    if (ps.Length == 9 && ps[3].ParameterType == typeof(int) && ps[4].ParameterType == typeof(Planet))
                    { ctor = c; break; }
                }
                if (ctor == null) { Warn("View Chunk ctor signature not found; coast-lock skipped."); return; }
                var pm = M("ViewChunkPostfix");
                if (pm == null) { Warn("ViewChunkPostfix not found."); return; }
                h.Patch(ctor, postfix: pm);
                Debug.Log("[SFSCave] P9 patch 已注册到 " + ctor.DeclaringType.FullName + ".ctor (coast lock)");
            }
            catch (Exception e) { Debug.LogException(e); }
        }

        static void PatchDrag(Harmony h)
        {
            try
            {
                var t = Type.GetType("SFS.World.PlayerController" + Asm);
                if (t == null) { Warn("PlayerController not found."); return; }
                var m = AccessTools.Method(t, "OnDrag");
                if (m == null) { Warn("PlayerController.OnDrag not found."); return; }
                h.Patch(m, prefix: M("DragPrefix"));
            }
            catch (Exception e) { Debug.LogException(e); }
        }

        static void PatchTerrainHeight(Harmony h)
        {
            try
            {
                var t = typeof(Planet);
                MethodInfo m = null;
                foreach (var mi in t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (mi.Name != "GetTerrainHeightAtAngles") continue;
                    var p = mi.GetParameters();
                    if (p.Length == 2 && p[0].ParameterType == typeof(double[]) && p[1].ParameterType == typeof(bool))
                    { m = mi; break; }
                }
                if (m == null) { Warn("Planet.GetTerrainHeightAtAngles not found."); return; }
                h.Patch(m, postfix: M("TerrainHeightPostfix"));
            }
            catch (Exception e) { Debug.LogException(e); }
        }

        // P7: TerrainSampler.GetTerrainSamples(Planet, double[], double, double) -> double[]
        // 视觉网格/碰撞/读数共用的根源高度源。postfix 叠加增高场。
        static void PatchTerrainSamples(Harmony h)
        {
            try
            {
                var t = Type.GetType("SFS.World.TerrainSampler" + Asm);
                if (t == null) { Warn("TerrainSampler 未找到，P7 跳过"); return; }
                MethodInfo m = null;
                foreach (var mi in t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (mi.Name != "GetTerrainSamples") continue;
                    var p = mi.GetParameters();
                    if (p.Length == 4 && p[0].ParameterType == typeof(Planet)
                        && p[1].ParameterType == typeof(double[])
                        && p[2].ParameterType == typeof(double) && p[3].ParameterType == typeof(double)
                        && mi.ReturnType == typeof(double[])) { m = mi; break; }
                }
                if (m == null) { Warn("GetTerrainSamples 签名未匹配，P7 跳过"); return; }
                var pm = M("TerrainSamplesPostfix");
                if (pm == null) { Warn("TerrainSamplesPostfix 未找到"); return; }
                h.Patch(m, postfix: pm);
                Debug.Log("[SFSCave] P7 patch 已注册到 TerrainSampler.GetTerrainSamples（增高场）");
            }
            catch (Exception e) { Debug.LogException(e); }
        }

        static void PatchIsInsideTerrain(Harmony h)
        {
            try
            {
                var t = typeof(Planet);
                var m = AccessTools.Method(t, "IsInsideTerrain", new Type[] { typeof(Double2), typeof(double), typeof(bool) });
                if (m == null) return;
                h.Patch(m, prefix: M("IsInsideTerrainPrefix"));
            }
            catch (Exception e) { Debug.LogException(e); }
        }

        // P6: SFS.World.Drag.Water_Rocket.FixedUpdate prefix — 洞腔内跳过水物理。
        static void PatchWaterRocket(Harmony h)
        {
            try
            {
                var t = Type.GetType("SFS.World.Drag.Water_Rocket" + Asm);
                if (t == null) { Warn("Water_Rocket 未找到，P6 跳过"); return; }
                var m = AccessTools.Method(t, "FixedUpdate");
                if (m == null) { Warn("Water_Rocket.FixedUpdate 未找到"); return; }
                h.Patch(m, prefix: M("WaterRocketPrefix"));
                Debug.Log("[SFSCave] P6 patch 已注册到 Water_Rocket.FixedUpdate");
            }
            catch (Exception e) { Debug.LogException(e); }
        }

        // P8: RocketManager.GetSpawnLocation postfix — 火箭发射落点按高度场修正。
        // 只 patch 火箭落点（不动 LaunchPadLocation，避免 SpaceCenter.Start 建筑双抬）。
        static void PatchRocketSpawn(Harmony h)
        {
            try
            {
                var t = Type.GetType("SFS.World.RocketManager" + Asm);
                if (t == null) { Warn("RocketManager 未找到，P8 跳过"); return; }
                MethodInfo m = null;
                foreach (var mi in t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (mi.Name == "GetSpawnLocation" && mi.ReturnType == typeof(SFS.World.Location))
                    { m = mi; break; }
                }
                if (m == null) { Warn("GetSpawnLocation 未找到，P8 跳过"); return; }
                var pm = M("RocketSpawnLocationPostfix");
                if (pm == null) { Warn("RocketSpawnLocationPostfix 未找到"); return; }
                h.Patch(m, postfix: pm);
                Debug.Log("[SFSCave] P8 patch 已注册到 RocketManager.GetSpawnLocation（地形调节）");
            }
            catch (Exception e) { Debug.LogException(e); }
        }

        static void SpawnBrush()
        {
            try
            {
                var go = new GameObject("SFSCave.Brush");
                UnityEngine.Object.DontDestroyOnLoad(go);
                go.AddComponent<CaveBrush>();
                // 让航天中心建筑贴合笔画抬高的坡面（无增高时零副作用）
                go.AddComponent<BuildingTilt>();
            }
            catch (Exception e) { Debug.LogException(e); }
        }

        static HarmonyMethod M(string name)
        {
            var mi = typeof(CavePatch).GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            return mi == null ? null : new HarmonyMethod(mi);
        }

        static void Warn(string msg) { Debug.LogWarning("[SFSCave] " + msg); }

        public override string ModNameID => "SFSCaveReboot";
        public override string DisplayName => "SFS Cave (Reboot)";
        public override string Author => "starway";
        public override string ModVersion => "2.2.0";
        public override string MinimumGameVersionNecessary => "1.6";
        public override string Description =>
            "Dig playable underground caves with union-based wall collision, native terrain and ocean cross-sections, strokes save/undo and a draggable panel. 8 languages (auto-detected, switchable in panel).";
    }
}

