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
        // 水带判定完全接管原生：所有位置（洞内/洞外）一律按【自制水带 CaveOcean.InBand】决定浮力。
        //   原生 GetTerrainHeightAtAngles 经 P7 叠加抬高场 lift，地形调节把盆地压到海面以下时
        //   原生会误判为海 → 产生"隐形水"（没有水却托起火箭）。InBand 旁路 lift、按原生海底
        //   判据，与视觉水体同源，彻底消除隐形水。
        //   - 落进原生水带(海底≤rad≤海面) → 放行原生水物理(浮力)。
        //   - 否则(陆地/盆地/水带外) → 跳过水物理。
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

                // 完全接管：不再要求"火箭在洞内"。所有位置一律按自制水带 InBand 判定。
                //   InBand 旁路 P7 抬高场、按原生海底判据，与视觉水体同源：
                //   地形调节把盆地压到海面以下（h+lift<0）时原生会误判为海产生隐形水，
                //   接管后按原生 h 判据 → 盆地无水 → 跳过浮力，隐形水消失。
                double rad = System.Math.Sqrt(px * px + py * py);
                bool inBand = CaveOcean.InBand(planet, px, py);
                if (!p6Logged)
                {
                    Debug.Log(inBand
                        ? $"[SFSCave] P6: 水带内(rad={rad:F0}) → 放行浮力"
                        : $"[SFSCave] P6: 水带外/盆地/空气腔(rad={rad:F0}) → 跳过水物理");
                    p6Logged = true;
                }
                return inBand; // true=放行原水物理(浮力); false=跳过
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

        // ---- P9: 视觉 Chunk ctor postfix —— 海岸线选择性重算 ----
        // 游戏海岸线是 shader 按 Chunk 构造时写进 UV 的高度编码实时画的（沙滩/浅水/深水）。
        // 地形调节 P7 把 lift 叠加进 height[]，同一份 height 既用于顶点半径 又用于 UV 高度编码。
        // 选择性策略：原生是海(h<0)且被抬高(lift>0) → UV 用 h+lift 重算（抬高造岛周围形成新海岸线）；
        //   其余（调盆地/陆地调节）→ UV 锁原生 h（调盆地不冒假海岸线）。顶点半径始终含 lift 不动。
        // UV 映射（对齐 Chunk.cs 反编译）：
        //   uv4.x = height[k]            (k=0..pointCount-1，写在索引 k+1)
        //   uv5.y = uv6.y = 1 - R/(R-height[k])
        //   waterMesh.uv3.x = height[k]  (水体判海同源)
        public static void ViewChunkPostfix(object __instance, double from, double size, int pointCount,
            Planet planet)
        {
            try
            {
                if (!CaveState.enabled || planet == null || planet.data == null || !planet.data.hasWater) return;
                if (!CaveBuilder.HasElevationField(planet)) return; // 无抬高场：原生海岸线，不动
                var t = __instance.GetType();
                var meshF = AccessTools.Field(t, "terrainMesh");
                var waterF = AccessTools.Field(t, "waterMesh");
                var terrainMesh = meshF?.GetValue(__instance) as Mesh;
                var waterMesh = waterF?.GetValue(__instance) as Mesh;
                if (terrainMesh == null) return;

                double R = planet.Radius;
                double from01 = (from + 1.0) % 1.0;
                double ang0 = from01 * CaveGeometry.TAU;
                double step = size * CaveGeometry.TAU / (pointCount - 1);
                int n = Math.Min(pointCount, Math.Max(terrainMesh.uv4?.Length ?? 0, terrainMesh.uv5?.Length ?? 0) - 1);
                if (n <= 0) return;

                // 选择性重算：原生是海(nativeH<0)且被抬高(lift>0) → 用 nativeH+lift 重算海岸线
                // （抬高造岛周围要形成新海岸线）；否则一律锁原生 nativeH（调盆地不冒假海岸线）。
                // nativeH 旁路 P7（与 Rebuild 判海同源）；lift 直接读桶场，不受 geometrySampling 影响。
                bool prev = CaveState.geometrySampling;
                CaveState.geometrySampling = true;
                float[] uvH = new float[n]; // 写进 UV 的高度编码
                try
                {
                    for (int k = 0; k < n; k++)
                    {
                        double th = ang0 + step * k;
                        double h;
                        try { h = planet.GetTerrainHeightAtAngle(th, false); }
                        catch { h = 0; }
                        double lift = CaveBuilder.CachedElevation(planet, th);
                        if (double.IsNaN(lift)) lift = 0;
                        bool seaRaised = h < 0 && lift > 0; // 海里面抬的：重算
                        uvH[k] = (float)(seaRaised ? h + lift : h);
                    }
                }
                finally { CaveState.geometrySampling = prev; }

                // uv4.x = height（原始米值）
                var uv4 = terrainMesh.uv4;
                if (uv4 != null)
                {
                    for (int k = 0; k < n && k + 1 < uv4.Length; k++)
                        uv4[k + 1].x = uvH[k];
                    terrainMesh.uv4 = uv4;
                }
                // uv5.y / uv6.y = 1 - R/(R-height)（归一化水深）
                foreach (var fname in new[] { "uv5", "uv6" })
                {
                    var fp = typeof(Mesh).GetProperty(fname);
                    var uv = fp?.GetValue(terrainMesh) as Vector2[];
                    if (uv == null) continue;
                    for (int k = 0; k < n && k + 1 < uv.Length; k++)
                    {
                        double denom = R - uvH[k];
                        uv[k + 1].y = Math.Abs(denom) > 1e-6 ? (float)(1.0 - R / denom) : 0f;
                    }
                    fp.SetValue(terrainMesh, uv);
                }
                // waterMesh.uv3.x = height（水体判海同源）
                if (waterMesh != null)
                {
                    var wuv3 = waterMesh.uv3;
                    if (wuv3 != null)
                    {
                        for (int k = 0; k < n && k + 1 < wuv3.Length; k++)
                            wuv3[k + 1].x = uvH[k];
                        waterMesh.uv3 = wuv3;
                    }
                }
            }
            catch (Exception e) { Debug.LogWarning("[SFSCave] P9 coast-lock: " + e.Message); }
            finally { CaveCutaway.Register(__instance as SFS.World.Terrain.Chunk,planet,from,size); }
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

