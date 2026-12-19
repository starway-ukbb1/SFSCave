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

        // P6 每帧 FixedUpdate 的反射元数据缓存：按实际 Type 缓存 FieldInfo/PropertyInfo，
        //   命中即 O(1) 字典查，首次或未命中才走一次真反射。类型稳定后稳态零反射查找。
        const BindingFlags P6BF = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        static System.Type p6RocketOwnerType;                       // 缓存对应的 __instance 类型
        static FieldInfo p6RocketField;                            // Water_Rocket.rocket
        static readonly Dictionary<System.Type, FieldInfo> p6LocFields = new Dictionary<System.Type, FieldInfo>();   // rocket 实际类型 -> location 字段
        static readonly Dictionary<System.Type, PropertyInfo> p6ValueProps = new Dictionary<System.Type, PropertyInfo>(); // loc 类型 -> Value 属性
        static readonly Dictionary<System.Type, FieldInfo> p6ValueFields = new Dictionary<System.Type, FieldInfo>();    // loc 类型 -> Value 字段

        static FieldInfo P6RocketField(System.Type t)
        {
            if (p6RocketOwnerType == t && p6RocketField != null) return p6RocketField;
            p6RocketOwnerType = t;
            p6RocketField = t.GetField("rocket", P6BF);
            return p6RocketField;
        }
        static FieldInfo P6LocField(System.Type rocketType)
        {
            if (p6LocFields.TryGetValue(rocketType, out var f)) return f;
            for (var cur = rocketType; cur != null; cur = cur.BaseType)
            {
                f = cur.GetField("location", P6BF);
                if (f != null) break;
            }
            p6LocFields[rocketType] = f; // 查不到也缓存(null)，避免每帧重扫继承链
            return f;
        }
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
                if (strokes.Count == 0 && !CaveState.HasAnyHole(planet)) return; // 无洞：原生块照常，不做任何反射/扫描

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
                if (!CaveState.HasAnyHole(planet)) return; // 没洞：原生 Rsurf 照常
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
                if (!CaveState.HasAnyHole(__instance)) return;
                if (CaveBuilder.CachedWalls(__instance).Count == 0) return;
                double R = __instance.Radius;
                int n = Math.Min(angleRadians.Length, __result.Length);
                for (int i = 0; i < n; i++)
                {
                    double th = angleRadians[i];
                    // 统一采样：与碰撞 collider / 描边高度场同源 CachedHeight。
                    //   无洞区 CachedHeight==Rsurf（同一 provider），差严格为0 → 不碰游戏
                    //   原始值，保护海洋 clamp / 入水 / 接地；只有真撞洞壁才压低。
                    if (!CaveBuilder.IsHollowField(__instance, th, R, out double rad)) continue;
                    double h = rad - R;
                    if (h < __result[i]) __result[i] = h;
                }
            }
            catch (Exception e) { Debug.LogWarning("[SFSCave] TerrainHeightPostfix: " + e.Message); }
        }

        // ---- P6: Water_Rocket.FixedUpdate prefix ----
        // 洞内浮力只按【自制水带 CaveOcean.InBand】判定。
        //   - 火箭在洞内且落进水带(原生海 海底≤rad≤海面) → 放行原生水物理(浮力)。
        //   - 否则(陆地洞/水带外) → 跳过水物理(空气腔)。
        //   洞内判据 = 火箭到笔迹 spine 距离 ≤ hw。
        public static bool WaterRocketPrefix(object __instance)
        {
            try
            {
                if (!CaveState.enabled) return true;
                var rocket = P6RocketField(__instance.GetType())?.GetValue(__instance);
                if (rocket == null) return true;
                object locObj = P6LocField(rocket.GetType())?.GetValue(rocket);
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
                    bool inThisHole = false;
                    for (int i = 0; i + 1 < st.points.Count; i++)
                        if (CaveGeometry.DistPtSeg(p.x, p.y, st.points[i], st.points[i + 1]) <= hw)
                        { inThisHole = true; break; }
                    if (!inThisHole) continue;
                    // 水带判定（唯一判据）：原生海区域放行浮力；陆地洞/水带外跳过。
                    double rad = System.Math.Sqrt(px * px + py * py);
                    bool inBand = CaveOcean.InBand(planet, px, py);
                    if (!p6Logged)
                    {
                        Debug.Log(inBand
                            ? $"[SFSCave] P6: 水带内(rad={rad:F0}) → 放行浮力"
                            : $"[SFSCave] P6: 水带外/空气腔(rad={rad:F0}) → 跳过水物理");
                        p6Logged = true;
                    }
                    return inBand; // true=放行原水物理(浮力); false=跳过
                }
            }
            catch { /* 异常时放行原逻辑，绝不因 mod 崩游戏 */ }
            return true;
        }

        static object ResolveLocation(object locObj)
        {
            var t = locObj.GetType();
            // 缓存 "Value" 成员元数据，避免重复的字符串反射查找。
            if (!p6ValueProps.TryGetValue(t, out var vP) && !p6ValueFields.ContainsKey(t))
            {
                vP = t.GetProperty("Value", P6BF);
                var vF = t.GetField("Value", P6BF);
                p6ValueProps[t] = vP;
                p6ValueFields[t] = vF;
            }
            else vP = p6ValueProps[t];
            if (vP != null && vP.GetValue(locObj) is object vp) return vp;
            if (p6ValueFields.TryGetValue(t, out var vF2) && vF2 != null && vF2.GetValue(locObj) is object vf) return vf;
            return locObj;
        }

        // ---- P7: TerrainSampler.GetTerrainSamples postfix（增高场，一处覆盖视觉/碰撞/读数）----
        // GetTerrainHeightAtAngle(s) 最终都调到这里，视觉网格(Chunk forCollider:false)与碰撞
        // (GetTerrainPoints forCollider:true)也各自调它。postfix 给每个采样高度加增高场抬升量。
        // P5 在其外层(GetTerrainHeightAtAngles)按洞壁压低，洞会自然从抬高的地表往下挖。
        // 增高必须零副作用：无增高笔画时直接返回，不碰 __result。
        public static void TerrainSamplesPostfix(Planet a, double[] angles_Rad,
            double startAngle_Radians, double endAngle_Radians, double[] __result)
        {
            try
            {
                // 洞几何采样旁路：nativeHeight 在取"原生地表基准"时置此标志，
                // 此时绝不抬升——否则洞的裁剪基准随增高漂移，洞位置被带跑。
                if (CaveState.geometrySampling) return;
                if (!CaveState.enabled || a == null || angles_Rad == null || __result == null) return;
                // 门控用 Live 版本：抬高拖动中的 pending 笔也要让 P7 立即抬高采样高度。
                // 挖掘模式 HasElevationLive 为假，P7 零副作用。
                if (!CaveState.HasElevationLive(a) || !CaveBuilder.HasElevationField(a)) return;
                int n = Math.Min(angles_Rad.Length, __result.Length);
                for (int i = 0; i < n; i++)
                {
                    double lift = CaveBuilder.CachedElevation(a, angles_Rad[i]);
                    if (lift != 0 && !double.IsNaN(lift)) __result[i] += lift; // 地形调节：+(悬空抬高)/-(陷地下降)
                }
            }
            catch (Exception e) { Debug.LogWarning("[SFSCave] P7 TerrainSamples: " + e.Message); }
        }

        // ---- P8: RocketManager.GetSpawnLocation postfix ----
        // 地形调节：让"火箭发射落点"走高度场（唯一真源）。
        //   游戏原生火箭落点 = LaunchPadLocation(固定 R+56.2m) + 质心偏移，完全不读高度场；
        //   而发射台模型已由 BuildingTilt 抬到高度场位置 → 火箭仍从固定高度生成，错位/进地里。
        //   这里按落点角度把高度场 lift 叠加到落点半径（保留质心横向偏移），与建筑同源。
        //   只 patch 火箭落点，不动 LaunchPadLocation（避免 SpaceCenter.Start 建筑双抬）。
        public static void RocketSpawnLocationPostfix(ref SFS.World.Location __result)
        {
            try
            {
                if (!CaveState.enabled) return;
                if (__result == null || __result.planet == null) return;
                var p = __result.planet;
                if (!CaveState.HasElevation(p) || !CaveBuilder.HasElevationField(p)) return;
                double th = __result.position.AngleRadians;
                double lift = CaveBuilder.CachedElevation(p, th);
                if (lift == 0 || double.IsNaN(lift)) return;
                double r = __result.position.magnitude + lift;
                if (r <= 0) return;
                __result = new SFS.World.Location(p, Double2.CosSin(th, r), __result.velocity);
            }
            catch { /* 异常时放行原位置，绝不因 mod 崩游戏 */ }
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
