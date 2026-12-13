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
        static bool p6Logged; // P6 一次性诊断，确认 hook 真的生效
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
                if (!CaveState.enabled || planet == null) return;
                var strokes = CaveState.Strokes(planet);
                if (strokes.Count == 0) return; // 无洞：原生块照常，不做任何反射/扫描

                if (!CaveBuilder.HasField(planet))
                {
                    CaveBuilder.Rebuild(planet); // 罕见：缓存尚未建立（首块/换星球）
                    return;
                }
                var ct = __instance.GetType();
                var go = AccessTools.Field(ct, "gameObject")?.GetValue(__instance) as GameObject;
                var posObj = AccessTools.Field(ct, "position")?.GetValue(__instance);
                if (go == null || !CaveBuilder.TryReadDouble2(posObj, out double px, out double py)) return;
                var pc = go.GetComponent<PolygonCollider2D>();
                if (pc == null) return;

                CaveBuilder.RegisterChunk(planet, go, pc, px, py);
                bool full = CaveGeometry.CenterBlocked(CaveState.AllActive(planet), Config.halfThickness);
                if (full) { pc.enabled = false; return; }
                CaveBuilder.RewriteNativeSurface(pc, planet, planet.Radius, px, py);
                pc.enabled = true;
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
                FieldInfo locF = null;
                for (var cur = rt; cur != null && locF == null; cur = cur.BaseType)
                    locF = cur.GetField("location", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                object locObj = locF?.GetValue(rocket);
                if (locObj == null) return true;
                // location 是 WorldLocation（.Value 属性 → Location），Location 有 public planet/position
                var loc = ResolveLocation(locObj) as SFS.World.Location;
                if (loc == null)
                {
                    if (!p6Logged) { Debug.LogWarning("[SFSCave] P6: location resolve failed: " + locObj.GetType().FullName); p6Logged = true; }
                    return true;
                }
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
                        {
                            if (!p6Logged) { Debug.Log("[SFSCave] P6: 洞腔内跳过水物理 (海底隧道)"); p6Logged = true; }
                            return false; // 洞腔内 → 跳过水物理
                        }
                }
            }
            catch { /* 异常时放行原逻辑，绝不因 mod 崩游戏 */ }
            return true;
        }

        static object ResolveLocation(object locObj)
        {

            var f = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var t = locObj.GetType();
            var vP = t.GetProperty("Value", f);
            if (vP != null && vP.GetValue(locObj) is object vp) return vp;
            var vF = t.GetField("Value", f);
            if (vF != null && vF.GetValue(locObj) is object vf) return vf;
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
