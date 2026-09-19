using System;
using HarmonyLib;
using SFS.World;
using SFS.World.Terrain;
using SFS.WorldBase;
using UnityEngine;

namespace SFSCave
{
    // 两个注入点，只负责「登记 + 首次应用」。
    // 真正的改写逻辑都在 CaveRuntime 里 —— 这样笔刷挖掘后才能复用同一套逻辑，
    // 走「先渲染、再重建」两阶段重复调用。
    static class CavePatch
    {
        // ---------- A) 视觉 chunk ----------
        public static void Postfix(object __instance, object owner, double from, int LOD)
        {
            try
            {
                if (!CaveConfig.enabled) return;

                Chunk chunk = Traverse.Create(__instance).Field("chunk").GetValue<Chunk>();
                if (chunk == null || chunk.terrainMesh == null) return;

                Planet planet = Traverse.Create(owner).Field("planet").GetValue<Planet>();
                if (!CaveRuntime.HasTerrain(planet)) return;

                // 无条件先登记（不看 LOD、不看有没有笔画）：
                //   1) chunk 只在构造器建一次，漏登记就永远刷不出来
                //   2) 登记时会缓存行星中心，笔刷坐标换算要靠它
                //      —— 低 LOD chunk 也必须登记，否则缩得远时没有中心可用
                CaveRuntime.RegisterVisual(chunk, planet, from, LOD);

                CaveShape.SeedDemoStrokes(planet);
                if (LOD < CaveConfig.minLod) return;
                if (CaveStore.ActiveCount(planet) == 0) return;

                CaveRuntime.RenderVisualLast(planet);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        // ---------- B) 碰撞体 chunk ----------
        public static void ColliderPostfix(object __instance, double from, double size, Planet planet)
        {
            try
            {
                if (!CaveConfig.enabled) return;
                if (!CaveRuntime.HasTerrain(planet) || !planet.data.terrain.collider) return;

                var trav = Traverse.Create(__instance);
                GameObject go = trav.Field("gameObject").GetValue<GameObject>();
                if (go == null) return;

                var pc = go.GetComponent<PolygonCollider2D>();
                if (pc == null) return;

                // 同上：无条件先登记，否则后来挖的时候没有碰撞体可重建。
                // 原生碰撞体 GameObject 摆在 ToLocalPosition(position)，其 points 相对 position。
                // position 用反推法求，不要反射读字段（读到 0 会让碰撞整体偏移）。
                Vector2 pos = CaveRuntime.ColliderOffset(go);
                CaveRuntime.RegisterCollider(go, pc, planet, from, size, pos);

                CaveShape.SeedDemoStrokes(planet);
                if (CaveStore.ActiveCount(planet) == 0) return;

                CaveRuntime.RebuildCollidersLast(planet);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        // ---------- C) 屏蔽「左键拖拽 = 平移相机」 ----------
        // PlayerController.cs:155-161 的 OnDrag 做的是 cameraOffset += data.DeltaWorld(0)，
        // 平移量恰好等于拖拽的世界位移 —— 光标下的地形不动，整条笔画被挤成一个点。
        // 挖掘模式下必须吃掉它，否则画不出连续的 U / L 形。
        public static bool DragPrefix()
        {
            return !CaveBrush.SuppressPan;
        }

        // ---------- D) 水的【逻辑层】禁用（浮力 / 水阻 / 撞水解体） ----------
        //
        // 只在「玩家在 0 米以下 且 不在水里」时掐掉 Water_Rocket.FixedUpdate。
        //
        // 反编译事实：Water_Rocket.FixedUpdate 每帧做
        //     if (!planet.data.hasWater) return;
        //     if (magnitude - Radius > rocketSize+5) return;
        //     ... 浮力 / 水阻 / 撞水解体 ...
        // 判据里只看「离 0 米基准面多高」，完全不知道玩家是不是在洞里 ——
        // 所以在海底以下挖的洞里飞，会被当成泡在水里：浮力顶人、水阻拖人、快了还解体。
        //
        // 判定顺序：
        //   Height >= 0              → 水面以上，照常
        //   Height < 0 且 r > rSurf  → 在海底之上 = 真的在海水里，照常（游泳要能用）
        //   Height < 0 且 r <= rSurf → 在岩层或洞穴里，不在水中 → 禁用水
        // 即「0 米以下 且 未处于水环境之内」。
        //
        // 不能用 planet.data.hasWater = false 来关：
        //   Planet.DontDistortTextureCutout 会因为这个标志换一条 uv2 分支，
        //   已建好的原生 chunk 用旧分支、我们重写的 chunk 用新分支 —— 贴图对不上。
        // 所以直接掐 FixedUpdate，水面渲染和贴图分支都不受影响。
        static readonly double[] heightProbe = new double[1];

        public static bool WaterLogicPrefix()
        {
            if (!CaveConfig.disableWater) return true;

            try
            {
                if (WorldView.main == null) return true;
                var loc = WorldView.main.ViewLocation;
                if (loc == null || loc.planet == null) return true;

                Planet p = loc.planet;
                if (p.data == null || !p.data.hasWater) return true;   // 没水，原生自己就 return 了
                if (loc.Height >= 0.0) return true;                    // 水面以上

                // 海底之上 = 真在水里。用 clampToWater:false 取真实地形高度。
                heightProbe[0] = loc.position.AngleRadians;
                double[] h = p.GetTerrainHeightAtAngles(heightProbe, false);
                double rSurf = p.Radius + h[0];

                return loc.Radius > rSurf;      // 在水里→照常；在洞里/岩层里→禁用
            }
            catch
            {
                return true;
            }
        }

        // 避免依赖 Double2 的具体类型/隐式转换，用反射取 x/y。
        static Vector2 ToVector2(object o)
        {
            if (o == null) return Vector2.zero;
            if (o is Vector2 v) return v;

            var t = o.GetType();
            var fx = t.GetField("x");
            var fy = t.GetField("y");
            if (fx != null && fy != null)
                return new Vector2(Convert.ToSingle(fx.GetValue(o)), Convert.ToSingle(fy.GetValue(o)));
            return Vector2.zero;
        }
    }
}
