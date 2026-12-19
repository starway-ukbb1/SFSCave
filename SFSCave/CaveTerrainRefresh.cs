using System;
using System.Reflection;
using SFS.World;
using SFS.WorldBase;
using SFS.World.Terrain;
using UnityEngine;

namespace SFSCave
{
    // 游戏的可见地形把 TerrainSampler 的第一次采样烘进每个 Mesh，之后拆分/合并只会
    // 复用或销毁这些块，不会重新采样。P7 改了高度源，但已经存在的 DynamicTerrain
    // 仍在显示旧网格（岩石也按旧高度摆放）。提交增高/撤销/清空并更新缓存后，用游戏
    // 自己的工厂按同一视角重建该星球的 DynamicTerrain，让世界地形、岩石都重新采样。
    static class CaveTerrainRefresh
    {
        const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        static readonly FieldInfo PositionField = typeof(DynamicTerrain).GetField("position", Instance);
        static readonly FieldInfo VerticeSizeField = typeof(DynamicTerrain).GetField("verticeSizeMultiplier", Instance);
        static readonly FieldInfo LoadDistanceField = typeof(DynamicTerrain).GetField("loadDistanceMultiplier", Instance);
        static readonly FieldInfo SetupChunkField = typeof(DynamicTerrain).GetField("setupChunk", Instance);
        static readonly FieldInfo LayerField = typeof(DynamicTerrain).GetField("layer", Instance);

        /// <summary>重建当前世界中该星球的可见地形。返回重建的 DynamicTerrain 数量。</summary>
        public static int Refresh(Planet p)
        {
            if (p == null) return 0;
            var gm = GameManager.main;
            if (gm == null || gm.environment == null || gm.environment.environments == null) return 0;
            int count = 0;
            foreach (var env in gm.environment.environments)
            {
                if (env == null || env.planet != p || env.terrain == null) continue;
                try
                {
                    if (Replace(env, env.terrain)) count++;
                }
                catch (Exception e)
                {
                    Debug.LogWarning("[SFSCave] 可见地形刷新失败: " + e.Message + "\n" + e.StackTrace);
                }
            }
            if (count > 0) Debug.Log("[SFSCave] 可见地形已重建: planet=" + p.codeName + " 环境数=" + count);
            return count;
        }

        static bool Replace(SFS.World.Environment env, DynamicTerrain old)
        {
            if (env == null || old == null || env.holder == null || PositionField == null) return false;

            // DynamicTerrain.Create 只把 z 依次除以 3、乘以 0.5；从旧实例取回已折算的
            // 视角坐标后只还原 z（x/y 本来就是世界视角坐标），后续仍由 WorldEnvironment 驱动。
            Double3 internalPosition = (Double3)PositionField.GetValue(old);
            Double3 viewPosition = internalPosition;
            viewPosition.z *= 6.0;
            float verticeSize = VerticeSizeField != null ? (float)VerticeSizeField.GetValue(old) : 1f;
            float loadDistance = LoadDistanceField != null ? (float)LoadDistanceField.GetValue(old) : 1f;
            var setup = SetupChunkField != null ? SetupChunkField.GetValue(old) as Action<DynamicTerrain.DynamicChunk> : null;
            int oldLayer = LayerField != null ? (int)LayerField.GetValue(old) : 0;
            string layerName = LayerMask.LayerToName(oldLayer);
            if (string.IsNullOrEmpty(layerName)) layerName = "Default";

            // 此时 P7 + 新的桶场已生效，构造器里的 GetTerrainPoints 会直接取到新高度。
            var fresh = DynamicTerrain.Create(env.planet, viewPosition, setup, verticeSize, loadDistance,
                layerName, old.material, old.useTerrainUV, old.chunkPrefab, old.rockData, old.rockPrefab);
            if (fresh == null) return false;
            fresh.transform.SetParent(env.holder, false);
            // world/map 视野的层不同（默认层或 Scaled Space 等），保留旧实例当前所在层。
            fresh.SetLayer(layerName);
            env.terrain = fresh;

            // 旧对象仍被 WorldEnvironment 的其他状态或本帧渲染引用；停用后延迟销毁，
            // OnDestroy 会让游戏清理它自己的 allChunks / rocks / water 材质。
            old.gameObject.SetActive(false);
            UnityEngine.Object.Destroy(old.gameObject);
            return true;
        }
    }
}
