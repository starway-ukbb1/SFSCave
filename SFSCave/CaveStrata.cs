using SFS.World;
using SFS.WorldBase;

namespace SFSCave
{
    // 地层材质切换（已停用）。
    // 用户决定（2026-12-13）：取舍——不要地质图，进地下仍显示游戏原生地表纹理（岸线/海底色保留原样）。
    // 水体剖面由 CaveOcean 独立实现，不受此处影响。保留空 Tick 仅为调用点兼容。
    public static class CaveStrata
    {
        public static void Tick(Planet p) { }
        public static void Clear() { }
    }
}
