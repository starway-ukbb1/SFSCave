using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SFS.WorldBase;
using UnityEngine;
using CaveGeom;

namespace SFSCave
{
    static class CavePatch
    {
        // ---- P1: TerrainColliderManager+Chunk ctor postfix ----
        // 这里才是"碰撞高度场"真正落地处：Chunk ctor 内 GetTerrainPoints 已用原始高度填好
        // PolygonCollider2D.points，postfix 立即按首墙半径覆盖地表点。P1'（改 out height[]）
        // 是无效的——那个数组在 return 前已被消费，且调用方只用 terrainPoints.points。
        // 注意 offset 必须取 chunk 自己的 position 字段（ctor 内 out 写入）：此刻 Position()
        // 尚未回调，go.transform.position 还没就位，ColliderOffset(go) 会读到错误值。
        public static void ColliderPostfix(object __instance, double from, double size, Planet planet)
        {
            try
            {
                if (!CaveState.enabled) return;
                if (planet == null) return;
                // 动态 chunk 增删（玩家移动）：无洞也要刷新登记，否则 debug 线漏画新块。
                if (CaveState.Strokes(planet).Count == 0) CaveBuilder.DiscoverChunksPublic(planet);
                var ct = __instance.GetType();
                var go = AccessTools.Field(ct, "gameObject")?.GetValue(__instance) as GameObject;
                if (go == null) { Debug.LogWarning("[SFSCave] P1 gameObject 字段读取为 null，chunk 未登记"); return; }
                var pc = go.GetComponent<PolygonCollider2D>();
                var posObj = AccessTools.Field(ct, "position")?.GetValue(__instance);

                // 新块构造：立即把地表点压到首墙半径（高度场真正生效）
                if (pc != null && CaveState.Strokes(planet).Count > 0 &&
                    CaveBuilder.TryReadDouble2(posObj, out double px, out double py) &&
                    CaveBuilder.RewriteNativeSurface(pc, planet, planet.Radius, px, py))
                {
                    Debug.Log($"[SFSCave] P1 新块地表点已按高度场改写 (off={px:F0},{py:F0})");
                }
                // 角域登记仍交给 DiscoverChunks（postfix 的 size 不可靠）；有洞时触发重建自建边。
                if (CaveState.Strokes(planet).Count > 0) CaveBuilder.Rebuild(planet);
            }
            catch (Exception e) { Debug.LogWarning("[SFSCave] ColliderPostfix: " + e.Message); }
        }

        // ---- P1': TerrainModule.GetTerrainPoints postfix ----
        // 仅 forCollider==true：把 out height[i] 改成 首墙半径-R，让原生 PolygonCollider2D
        // 地表点按绿线压低。视觉 forCollider:false 不动。深埋点(points[0/12]=R+h-1000)随之变。
        // 签名必须与原方法参数名一致才能注入 out/ref。
        public static void GetTerrainPointsPostfix(bool forCollider, Planet planet,
            double[] angles, ref double[] height)
        {
            try
            {
                if (!CaveState.enabled || !forCollider) return;
                if (planet == null || angles == null || height == null) return;
                if (CaveState.Strokes(planet).Count == 0) return; // 没洞：原生 Rsurf 照常
                if (!CaveBuilder.HasField(planet)) return;        // 缓存未就绪：不改，用原始高度
                double R = planet.Radius;
                int n = Math.Min(angles.Length, height.Length);
                for (int i = 0; i < n; i++)
                {
                    double h = CaveBuilder.CachedHeight(planet, angles[i], R) - R;
                    if (h < height[i]) height[i] = h; // 首墙半径(相对R) → 压低 collider 高度
                }
            }
            catch (Exception e) { Debug.LogWarning("[SFSCave] P1' GetTerrainPoints: " + e.Message); }
        }

        // ---- P3: PlayerController.OnDrag prefix ----
        // Eat camera pan while brush dragging, so the terrain under cursor stays put.
        public static bool DragPrefix() { return !CaveState.suppressPan; }

        // ---- P5: Planet.GetTerrainHeightAtAngles postfix ----
        // h(theta) = first-wall radius (B route). Only clamp:true branch; visual clamp:false untouched.
        // Side effects on HUD/landing are explicitly allowed (D1).
        // ★ 只在该角度【确实被洞压低】时才改：原实现无条件 h=fw−R 覆盖，海洋区地形高度本来是
        //   负值、被 clampToWater 钳到 0，我们却改回负值 → 火箭入水/水面火箭/烟雾接地全被污染
        //   （"盖过海位置"）。没洞角度必须原样返回，保护 clamp 语义。
        public static void TerrainHeightPostfix(Planet __instance, double[] angleRadians,
            bool clampToWater, double[] __result)
        {
            try
            {
                if (!CaveState.enabled || !clampToWater) return;
                if (__instance == null || angleRadians == null || __result == null) return;
                if (CaveState.Strokes(__instance).Count == 0) return;
                if (CaveBuilder.CachedWalls(__instance).Count == 0) return;
                double R = __instance.Radius;
                var walls = CaveBuilder.CachedWalls(__instance);
                int n = Math.Min(angleRadians.Length, __result.Length);
                for (int i = 0; i < n; i++)
                {
                    double th = angleRadians[i];
                    // 同源几何判定：无洞区 FirstWallRadius==Rsurf（同一 provider），差严格为0 →
                    // 不碰游戏原始值，保护海洋 clamp / 入水 / 接地。只有真撞洞壁才压低。
                    if (!CaveBuilder.IsHollowAngle(__instance, th, walls, R, out double fw)) continue;
                    double h = fw - R;
                    if (h < __result[i]) __result[i] = h;
                }
            }
            catch (Exception e) { Debug.LogWarning("[SFSCave] TerrainHeightPostfix: " + e.Message); }
        }

        // ---- P6: Water_Rocket.FixedUpdate prefix ----
        // 海下洞问题：火箭在海平面以下的洞腔内时，游戏原生水物理(Water_Rocket)用"高度<0"
        // 判为水区 → 错误施加浮力/阻力。洞腔是挖空的空气，不该有水物理。
        // 洞内判据 = 火箭位置到任一笔迹 spine 距离 ≤ hw（胶囊内部），与 P5 IsMouth 同源，
        // _verify/UnderwaterCave.cs 已验证海下洞各位置判定准确。洞内则跳过原水物理。
        public static bool WaterRocketPrefix(object __instance)
        {
            try
            {
                if (!CaveState.enabled) return true;
                var t = __instance.GetType();
                var rocketF = t.GetField("rocket", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                var rocket = rocketF?.GetValue(__instance);
                if (rocket == null) return true;
                var rt = rocket.GetType();
                var locF = rt.GetField("location", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                object locObj = locF?.GetValue(rocket);
                if (locObj == null) return true;
                // location 是 Obs<Location>（.Value=Location），Location 有 public planet/position
                var loc = ResolveLocation(locObj) as SFS.World.Location;
                if (loc == null) return true;
                var planet = loc.planet;
                var pos = loc.position;
                if (planet == null) return true;
                double px = pos.x, py = pos.y;
                var strokes = CaveState.Strokes(planet);
                if (strokes.Count == 0) return true;
                var p = new Vec2(px, py);
                foreach (var st in strokes)
                {
                    double hw = st.HalfThickness > 0 ? st.HalfThickness : Config.halfThickness;
                    for (int i = 0; i + 1 < st.points.Count; i++)
                        if (CaveGeometry.DistPtSeg(p.x, p.y, st.points[i], st.points[i + 1]) <= hw)
                            return false; // 洞腔内 → 跳过水物理
                }
            }
            catch { /* 异常时放行原逻辑，绝不因 mod 崩游戏 */ }
            return true;
        }

        static object ResolveLocation(object locObj)
        {
            // location 字段可能是 Obs<Location> (有 .Value) 或直接 Location
            var t = locObj.GetType();
            var vF = t.GetField("Value", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (vF != null && vF.GetValue(locObj) is object v) return v;
            return locObj;
        }

        // ---- P4: Planet.IsInsideTerrain prefix (optional; D2 orbit-mode crash fix) ----
        // Return false to skip original and supply custom result. Disabled by default:
        // physics-mode flight doesn't call this (反编译 Physics.cs:227 guated by !PhysicsMode).
        public static bool IsInsideTerrainPrefix(Planet __instance, Double2 position, double threshold, bool clampToWater, ref bool __result)
        {
            // Fall through to original by default. Future: use self-drawn edges for orbit crash.
            return true;
        }
    }
}
