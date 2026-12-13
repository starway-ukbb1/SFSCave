using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using SFS.World;
using SFS.WorldBase;
using UnityEngine;

namespace SFSCave
{

    public static class CaveStrata
    {
        const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        static Type worldEnvType;
        static FieldInfo environmentsF, envPlanetF, envTerrainF, allChunksF, dynamicChunkF, chunkWaterF;
        static bool reflected;
        static UnityEngine.Object worldEnv;   // FindObjectOfType 很贵，缓存；场景切换后 Unity 假 null 会自动刷新
        static int lastChunkCount = -1;       // 只在 chunk 数量变化时才重新全扫
        static Planet watched;
        static bool underground;
        static readonly HashSet<GameObject> touched = new HashSet<GameObject>();

        // 与 CaveOcean.Tick 同一判据：火箭低于该角度的真实地表 → 地下。
        public static void Tick(Planet p)
        {
            bool nowUnderground = false;
            var loc = WorldView.main != null ? WorldView.main.ViewLocation : null;
            if (p != null && loc != null && loc.planet == p)
            {
                double surfH;
                try { surfH = p.GetTerrainHeightAtAngle(loc.position.AngleRadians, false); }
                catch { surfH = 0; }
                nowUnderground = loc.Height < surfH;
            }

            bool planetChanged = p != watched;
            if (planetChanged)
            {
                // 换星球（或失去观察目标）：先把上一颗星球被我们隐藏的水面全部恢复，
                // 否则回到那颗星球时水面仍是隐藏的。
                foreach (var go in touched) if (go != null) go.SetActive(true);
                touched.Clear();
                watched = p;
            }

            bool force = planetChanged || nowUnderground != underground;
            Apply(p, nowUnderground, force);

            if (planetChanged || nowUnderground != underground)
            {
                Debug.Log($"[SFSCave][WATER] 切换: planet={(p == null ? "null" : p.codeName)} " +
                          $"underground={nowUnderground} height={(loc == null ? 0 : loc.Height):F0}m " +
                          $"waterSheets={touched.Count}");
                watched = p;
                underground = nowUnderground;
            }
        }

        static void Apply(Planet p, bool hide, bool force)
        {
            if (!reflected) { Reflect(); reflected = true; }
            if (worldEnvType == null || environmentsF == null) return;

            if (worldEnv == null) worldEnv = UnityEngine.Object.FindObjectOfType(worldEnvType);
            if (worldEnv == null) return;
            var environments = environmentsF.GetValue(worldEnv) as Array;
            if (environments == null) return;

            foreach (var env in environments)
            {
                if (env == null) continue;
                if (envPlanetF != null && envPlanetF.GetValue(env) is Planet ep && p != null && ep != p) continue;
                var terrain = envTerrainF == null ? null : envTerrainF.GetValue(env);
                if (terrain == null) continue;
                var chunks = allChunksF == null ? null : allChunksF.GetValue(terrain) as IList;
                if (chunks == null) continue;
                if (!force && chunks.Count == lastChunkCount) continue; // chunk 没变，水面状态就不会变
                lastChunkCount = chunks.Count;
                foreach (var dc in chunks)
                {
                    if (dc == null) continue;
                    var chunk = dynamicChunkF == null ? null : dynamicChunkF.GetValue(dc);
                    if (chunk == null) continue;
                    var wt = chunkWaterF == null ? null : chunkWaterF.GetValue(chunk) as Transform;
                    if (wt == null) continue;
                    var go = wt.gameObject;
                    if (go.activeSelf == hide) go.SetActive(!hide);
                    touched.Add(go);
                }
            }
        }

        static void Reflect()
        {
            worldEnvType = Type.GetType("SFS.World.WorldEnvironment, Assembly-CSharp");
            var envType = Type.GetType("SFS.World.Environment, Assembly-CSharp");
            var dynType = Type.GetType("SFS.World.Terrain.DynamicTerrain, Assembly-CSharp");
            var chunkType = Type.GetType("SFS.World.Terrain.Chunk, Assembly-CSharp");
            if (worldEnvType != null) environmentsF = worldEnvType.GetField("environments", F);
            if (envType != null)
            {
                envPlanetF = envType.GetField("planet", F);
                envTerrainF = envType.GetField("terrain", F);
            }
            if (dynType != null) allChunksF = dynType.GetField("allChunks", F);
            if (dynType != null)
            {
                var dcType = dynType.GetNestedType("DynamicChunk", F);
                if (dcType != null) dynamicChunkF = dcType.GetField("chunk", F);
            }
            if (chunkType != null) chunkWaterF = chunkType.GetField("waterTransform", F);
            Debug.Log($"[SFSCave][WATER] reflect env={worldEnvType != null} fields={environmentsF != null}/{envPlanetF != null}/" +
                      $"{envTerrainF != null}/{allChunksF != null}/{dynamicChunkF != null}/{chunkWaterF != null}");
        }

        public static void Clear()
        {
            foreach (var go in touched)
                if (go != null) go.SetActive(true);
            touched.Clear();
            watched = null;
            underground = false;
            lastChunkCount = -1;
        }
    }
}
