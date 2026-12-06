using System;
using System.Reflection;
using HarmonyLib;
using ModLoader;
using SFS.WorldBase;
using UnityEngine;

namespace SFSCave
{
    // mod 入口：运行时用反射定位两个嵌套类型的构造器并手动 Harmony.Patch。
    // 不依赖它们在编译期的可访问性，也不读取任何外部洞穴 mod。
    //
    //   A) DynamicTerrain+DynamicChunk        —— 视觉网格
    //   B) TerrainColliderManager+Chunk       —— 物理碰撞体
    public class Main : ModLoader.Mod
    {
        const string Asm = ", Assembly-CSharp";

        static Main()
        {
            try
            {
                var harmony = new Harmony("com.sfsCave.mod");
                PatchDynamicChunk(harmony);
                PatchColliderChunk(harmony);
                PatchCameraDrag(harmony);
                PatchWaterLogic(harmony);
                SpawnBrush();
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        static void PatchDynamicChunk(Harmony harmony)
        {
            try
            {
                Type dt = Type.GetType("SFS.World.Terrain.DynamicTerrain+DynamicChunk" + Asm);
                if (dt == null)
                {
                    Warn("找不到 DynamicTerrain.DynamicChunk，视觉注入跳过。");
                    return;
                }

                ConstructorInfo ctor = null;
                foreach (var c in dt.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    var p = c.GetParameters();
                    if (p.Length == 4 && p[1].ParameterType == dt &&
                        p[2].ParameterType == typeof(double) && p[3].ParameterType == typeof(int))
                    {
                        ctor = c;
                        break;
                    }
                }
                if (ctor == null)
                {
                    Warn("找不到 DynamicChunk 目标构造器，视觉注入跳过。");
                    return;
                }

                harmony.Patch(ctor, postfix: Method("Postfix"));
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        static void PatchColliderChunk(Harmony harmony)
        {
            try
            {
                Type ct = Type.GetType("SFS.World.Terrain.TerrainColliderManager+Chunk" + Asm);
                if (ct == null)
                {
                    Warn("找不到 TerrainColliderManager.Chunk，物理注入跳过（洞穴将只能看不能进）。");
                    return;
                }

                ConstructorInfo ctor = null;
                foreach (var c in ct.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    var p = c.GetParameters();
                    if (p.Length == 4 &&
                        p[0].ParameterType == typeof(double) &&
                        p[1].ParameterType == typeof(double) &&
                        p[2].ParameterType == typeof(Planet) &&
                        p[3].ParameterType == typeof(Transform))
                    {
                        ctor = c;
                        break;
                    }
                }
                if (ctor == null)
                {
                    Warn("找不到 TerrainColliderManager.Chunk 目标构造器，物理注入跳过。");
                    return;
                }

                harmony.Patch(ctor, postfix: Method("ColliderPostfix"));
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        static void PatchCameraDrag(Harmony harmony)
        {
            try
            {
                Type pc = Type.GetType("SFS.World.PlayerController" + Asm);
                if (pc == null)
                {
                    Warn("找不到 PlayerController，无法屏蔽拖拽平移 —— 拖拽只会平移相机，画不出笔画。");
                    return;
                }

                MethodInfo onDrag = AccessTools.Method(pc, "OnDrag");
                if (onDrag == null)
                {
                    Warn("找不到 PlayerController.OnDrag，无法屏蔽拖拽平移。");
                    return;
                }

                harmony.Patch(onDrag, prefix: Method("DragPrefix"));
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        static void PatchWaterLogic(Harmony harmony)
        {
            try
            {
                Type wr = Type.GetType("SFS.World.Drag.Water_Rocket" + Asm);
                if (wr == null)
                {
                    Warn("找不到 Water_Rocket，水的物理（浮力/水阻/撞水解体）仍会生效。");
                    return;
                }

                MethodInfo fu = AccessTools.Method(wr, "FixedUpdate");
                if (fu == null)
                {
                    Warn("找不到 Water_Rocket.FixedUpdate。");
                    return;
                }

                harmony.Patch(fu, prefix: Method("WaterLogicPrefix"));
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        static void SpawnBrush()
        {
            try
            {
                var go = new GameObject("SFSCave.Brush");
                UnityEngine.Object.DontDestroyOnLoad(go);
                go.AddComponent<CaveBrush>();
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        static HarmonyMethod Method(string name)
        {
            return new HarmonyMethod(
                typeof(CavePatch).GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic));
        }

        static void Warn(string msg)
        {
            Debug.LogWarning("[SFSCave] " + msg);
        }

        public override string ModNameID => "SFSCave";
        public override string DisplayName => "SFS Cave";
        public override string Author => "independent";
        public override string ModVersion => "0.4.60";
        public override string MinimumGameVersionNecessary => "1.0";
        public override string Description =>
            "极坐标灯泡模型移植：笔画=空腔(可进入)，红区[b..rSurf]=自建碰撞体(背壁)。垂直洞自动不出红。";
    }
}
