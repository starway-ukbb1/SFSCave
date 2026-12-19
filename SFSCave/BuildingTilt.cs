using System;
using System.Reflection;
using SFS.World;
using SFS.WorldBase;
using UnityEngine;

namespace SFSCave
{
    // 让航天中心建筑（发射台/组装楼）贴合"笔画抬高"形成的坡面：
    //   - 位置：沿径向叠加该角度的增高量（保留建筑原有离地高度，不动原生地形/洞）
    //   - 旋转：容器 z 在原 发射台方位角-90 基础上叠加坡面倾角
    // 只有该星球存在增高场时才改，否则把建筑还原到原始位置/旋转（零副作用）。
    // 通过反射访问 SpaceCenter / StaticWorldObject，避免编译期依赖具体字段布局。
    public class BuildingTilt : MonoBehaviour
    {
        static BuildingTilt instance;
        static bool reflectTried;
        static Type tSpaceCenter, tBuilding;
        static FieldInfo fVab, fLaunchPad, fBuilding;
        static MethodInfo miElev, miTilt;

        // 每个建筑记录未抬高时的原始 planet-local 位置与容器原始旋转，用于还原与增量
        sealed class Original
        {
            public Double2 pos;
            public bool has;
        }
        static Original vabOrig = new Original();
        static Original padOrig = new Original();
        static bool rotCaptured;
        static float baseRotZ;
        static bool lastEnabled;   // 上一帧该星球是否有增高场
        static Planet lastPlanet;
        static UnityEngine.Object cachedSpaceCenter; // 缓存 FindObjectsOfType 结果；场景切换后 Unity 假 null 自动失效重查

        void Awake()
        {
            if (instance != null && instance != this) { Destroy(this); return; }
            instance = this;
        }

        static void Resolve()
        {
            if (reflectTried) return;
            reflectTried = true;
            try
            {
                tSpaceCenter = Type.GetType("SFS.World.SpaceCenter, Assembly-CSharp");
                if (tSpaceCenter == null) return;
                tBuilding = tSpaceCenter.GetNestedType("Building", BindingFlags.Public | BindingFlags.NonPublic);
                fVab = tSpaceCenter.GetField("vab", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                fLaunchPad = tSpaceCenter.GetField("launchPad", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (tBuilding != null) fBuilding = tBuilding.GetField("building", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                var cb = typeof(CaveBuilder);
                miElev = cb.GetMethod("ElevatedRadius", BindingFlags.Static | BindingFlags.Public);
                miTilt = cb.GetMethod("ElevationTiltDeg", BindingFlags.Static | BindingFlags.Public);
            }
            catch (Exception e) { Debug.LogWarning("[SFSCave][BuildingTilt] reflect: " + e.Message); }
        }

        void LateUpdate()
        {
            try { Apply(); }
            catch (Exception e) { Debug.LogWarning("[SFSCave][BuildingTilt] Apply: " + e.Message); }
        }

        static StaticWorldObject BuildingOf(object spaceCenter, FieldInfo buildingField)
        {
            if (spaceCenter == null || buildingField == null || fBuilding == null) return null;
            var b = buildingField.GetValue(spaceCenter);
            if (b == null) return null;
            return fBuilding.GetValue(b) as StaticWorldObject;
        }

        static void Apply()
        {
            if (!CaveState.enabled) return;
            Resolve();
            if (tSpaceCenter == null || fVab == null || fLaunchPad == null) return;

            // 缓存首次 FindObjectsOfType 结果；SpaceCenter 销毁/场景切换后 UnityEngine.Object 假 null 会自动失效，
            //   下一帧重查一次即可。稳态零全场景扫描。
            if (cachedSpaceCenter == null)
            {
                var scs = UnityEngine.Object.FindObjectsOfType(tSpaceCenter);
                cachedSpaceCenter = (scs != null && scs.Length > 0) ? scs[0] : null;
            }
            object sc = cachedSpaceCenter;
            if (sc == null) { lastPlanet = null; lastEnabled = false; return; }
            var vab = BuildingOf(sc, fVab);
            var pad = BuildingOf(sc, fLaunchPad);
            var padMono = pad as MonoBehaviour;
            if (padMono == null) return;
            Planet planet = pad.location.Value.planet;
            if (planet == null) return;

            // 该星球是否有增高场
            bool elevOn = CaveState.HasElevation(planet) && CaveBuilder.HasElevationField(planet);
            bool planetChanged = planet != lastPlanet;

            // 捕获原始状态（无增高时）
            if (!elevOn || planetChanged)
            {
                if (pad.location != null)
                {
                    var pv = pad.location.Value;
                    if (!padOrig.has) { padOrig.pos = pv.position; padOrig.has = true; }
                }
                if (vab != null && vab.location != null)
                {
                    var vv = vab.location.Value;
                    if (!vabOrig.has) { vabOrig.pos = vv.position; vabOrig.has = true; }
                }
            }

            if (!elevOn)
            {
                // 还原到原始位置/旋转（只在从有增高切到无增高的那一帧做一次）
                if (lastEnabled)
                {
                    Restore(pad, padOrig); Restore(vab, vabOrig);
                    var tr = padMono.transform.parent;
                    if (tr != null && rotCaptured) tr.localEulerAngles = new Vector3(0f, 0f, baseRotZ);
                }
                lastEnabled = false; lastPlanet = planet;
                return;
            }

            // 首次增高时记录容器原始旋转
            var parent = padMono.transform.parent;
            if (!rotCaptured)
            {
                baseRotZ = parent != null ? parent.localEulerAngles.z : 0f;
                rotCaptured = true;
            }

            // 位置：原 planet-local 半径 + 该角度增高量（保留建筑离地高度）
            LiftBuilding(pad, padOrig, planet);
            LiftBuilding(vab, vabOrig, planet);

            // 旋转：发射台方位角处的坡面倾角
            if (parent != null)
            {
                double th = padOrig.has ? padOrig.pos.AngleRadians : pad.location.Value.position.AngleRadians;
                double tilt = CaveBuilder.ElevationTiltDeg(planet, th);
                parent.localEulerAngles = new Vector3(0f, 0f, baseRotZ + (float)tilt);
            }

            lastEnabled = true;
            lastPlanet = planet;
        }

        static void LiftBuilding(StaticWorldObject b, Original orig, Planet planet)
        {
            if (b == null || b.location == null) return;
            if (!orig.has) return;
            double r0 = orig.pos.magnitude;
            if (r0 < 1) return;
            double th = orig.pos.AngleRadians;
            double newR = r0 + CaveBuilder.CachedElevation(planet, th);
            // 直接反射调 API 也行；这里编译期同程序集可直接调，但保留方法统一
            Double2 np = Double2.CosSin(th, newR);
            var cur = b.location.Value;
            if (Math.Abs(cur.position.x - np.x) > 1e-6 || Math.Abs(cur.position.y - np.y) > 1e-6)
                b.location.Value = new Location(planet, np, cur.velocity);
        }

        static void Restore(StaticWorldObject b, Original orig)
        {
            if (b == null || b.location == null || !orig.has) return;
            var cur = b.location.Value;
            b.location.Value = new Location(cur.planet, orig.pos, cur.velocity);
        }

        public static void Reset()
        {
            vabOrig.has = false; padOrig.has = false; rotCaptured = false;
            lastEnabled = false; lastPlanet = null; cachedSpaceCenter = null;
        }
    }
}
