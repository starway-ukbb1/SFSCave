using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using SFS.World;
using SFS.WorldBase;
using SFS.World.Terrain;
using UnityEngine;

namespace SFSCave
{
    // 「原地改 mesh 顶点」机制：保留 chunk 与 UV，
    // 只沿径向改写 chunk.terrainMesh.vertices，Chunk 构造里的岸线噪声 UV 不再被重算 -> 海岸线稳定。
    //
    // 抬升源改用 SFSCave 自己的 CaveBuilder.CachedElevation(p, ang)（P7 同源：网格/碰撞/读数一致）。
    // base（无抬升的原生顶点）按 mesh 缓存一次；首次捕获时顶点已含当前抬升，
    // 反算 base = rad - lift 得到原生。之后恒定从 base + 当前 lift 重建。
    //
    // 时序保障：进入抬高模式时由 CaveBrush 调 SyncBase()——清空 base、
    // 必要时销毁重建一次让顶点与桶场对齐，再捕获。之后拖动/收笔/撤销都只走 Refresh()。
    static class CaveElevationMesh
    {
        static readonly BindingFlags IF = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        static readonly FieldInfo allChunksF = typeof(DynamicTerrain).GetField("allChunks", IF);
        static readonly FieldInfo planetF = typeof(DynamicTerrain).GetField("planet", IF);
        static readonly FieldInfo chunkF = typeof(DynamicTerrain.DynamicChunk).GetField("chunk", IF);
        static readonly FieldInfo meshF = typeof(Chunk).GetField("terrainMesh", IF);
        static readonly FieldInfo tfF = typeof(Chunk).GetField("terrainTransform", IF);

        sealed class MeshBase
        {
            public Vector3[] verts;   // 原生顶点（局部坐标，未抬升）
            public Vector2 off;       // 捕获时的 terrainTransform.localPosition
        }
        static readonly Dictionary<Mesh, MeshBase> cache = new Dictionary<Mesh, MeshBase>();
        static DynamicTerrain cachedDt;
        static Planet cachedPlanet;
        static int statMeshes, statVerts;
        // 桶场脏检查：桶场版本没变就整块跳过 mesh 全遍历（O(1) 早退）。
        //   Reset() / 换星球会置 -1 强制下一次重跑。
        static int lastAppliedVersion = -1;
        static string lastAppliedKey;

        public static void Reset()
        {
            cache.Clear();
            cachedDt = null; cachedPlanet = null;
            statMeshes = statVerts = 0;
            lastAppliedVersion = -1; lastAppliedKey = null;
        }

        // 进入抬高模式时的同步点：清 base；若桶场已有抬升，销毁重建一次让顶点对齐
        // （一次性成本，低频离散事件，不是拖动中持续刷新），随后捕获 base。
        public static void SyncBase(Planet p)
        {
            Reset();
            if (p == null) return;
            if (CaveBuilder.HasElevationField(p)) CaveTerrainRefresh.Refresh(p);
            Refresh(p);
        }

        // 原地刷新所有活跃 chunk 的可见顶点。不销毁 chunk、不重算 UV。
        public static int Refresh(Planet p)
        {
            if (p == null || allChunksF == null || chunkF == null || meshF == null || tfF == null) return 0;
            DynamicTerrain dt = Find(p);
            if (dt == null) return 0;
            int count = 0;
            // 桶场版本未变 + 同一星球 + 之前成功同步过 → 整块跳过，省掉全 active chunk 顶点遍历。
            // 安全前提：field 没变时所有已存在 chunk 顶点都处于正确状态（本类上次已刷新，
            // 或 LOD 新建 chunk 构造时 P7 已注入抬升）。Write 后版本必变，故不会漏刷。
            string key = p.codeName ?? p.Radius.ToString("R");
            int ver = CaveRaiseState.Version(p);
            if (lastAppliedVersion >= 0 && ver == lastAppliedVersion && key == lastAppliedKey)
                return statMeshes;
            try
            {
                IList all = (IList)allChunksF.GetValue(dt);
                statMeshes = 0; statVerts = 0;
                foreach (object dc in all)
                {
                    if (dc == null) continue;
                    object chunk = chunkF.GetValue(dc);
                    if (chunk == null) continue;
                    Mesh mesh = meshF.GetValue(chunk) as Mesh;
                    Transform tf = tfF.GetValue(chunk) as Transform;
                    if (mesh == null || tf == null) continue;
                    Vector2 off = new Vector2(tf.localPosition.x, tf.localPosition.y);
                    Vector3[] verts = mesh.vertices;
                    if (verts == null || verts.Length == 0) continue;

                    MeshBase mb;
                    if (!cache.TryGetValue(mesh, out mb))
                    {
                        // 首次见到该 mesh：当前顶点含抬升，反算原生基准。
                        mb = new MeshBase { verts = new Vector3[verts.Length], off = off };
                        for (int i = 0; i < verts.Length; i++)
                        {
                            Vector2 wl = new Vector2(verts[i].x + off.x, verts[i].y + off.y);
                            double rad = Math.Sqrt(wl.x * wl.x + wl.y * wl.y);
                            Vector2 baseWl = wl;
                            if (rad > 1e-6)
                            {
                                double ang = Math.Atan2(wl.y, wl.x);
                                double newRad = rad - CaveBuilder.CachedElevation(p, ang);
                                if (newRad < 1) newRad = 1;
                                baseWl = new Vector2((float)(wl.x / rad * newRad), (float)(wl.y / rad * newRad));
                            }
                            mb.verts[i] = new Vector3(baseWl.x - off.x, baseWl.y - off.y, verts[i].z);
                        }
                        cache[mesh] = mb;
                    }

                    // 从原生基准 + 当前抬升沿径向重建（保持角度、保留顶点相对层次）。
                    Vector3[] outV = new Vector3[mb.verts.Length];
                    for (int i = 0; i < mb.verts.Length; i++)
                    {
                        Vector2 wl = new Vector2(mb.verts[i].x + off.x, mb.verts[i].y + off.y);
                        double rad = Math.Sqrt(wl.x * wl.x + wl.y * wl.y);
                        Vector2 newWl = wl;
                        if (rad > 1e-6)
                        {
                            double ang = Math.Atan2(wl.y, wl.x);
                            double newRad = rad + CaveBuilder.CachedElevation(p, ang);
                            newWl = new Vector2((float)(wl.x / rad * newRad), (float)(wl.y / rad * newRad));
                        }
                        outV[i] = new Vector3(newWl.x - off.x, newWl.y - off.y, mb.verts[i].z);
                    }
                    mesh.vertices = outV;
                    mesh.RecalculateNormals();
                    mesh.RecalculateBounds();
                    statMeshes++; statVerts += outV.Length;
                    count++;
                }
                lastAppliedVersion = ver; lastAppliedKey = key;
            }
            catch (Exception e) { Debug.LogWarning("[SFSCave] 顶点原地刷新失败: " + e.Message); }
            return count;
        }

        static DynamicTerrain Find(Planet p)
        {
            if (cachedDt != null && ReferenceEquals(cachedPlanet, p)) return cachedDt;
            foreach (var o in UnityEngine.Object.FindObjectsOfType(typeof(DynamicTerrain)))
            {
                DynamicTerrain dt = o as DynamicTerrain;
                if (dt == null) continue;
                object dp = planetF != null ? planetF.GetValue(dt) : null;
                if (ReferenceEquals(dp, p)) { cachedDt = dt; cachedPlanet = p; return dt; }
            }
            cachedDt = null; cachedPlanet = null;
            return null;
        }

        public static string Stats() { return "网格" + statMeshes + " 顶点" + statVerts; }
    }
}
