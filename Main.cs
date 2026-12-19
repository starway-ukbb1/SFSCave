using HarmonyLib;
using ModLoader;
using UnityEngine;

namespace VoxelCave
{
    // Official SFS ModLoader entry point.
    // The contract (Mod base class, Load()) comes from the game's own API
    // (Assembly-CSharp / ModLoader namespace), NOT from any third-party mod.
    public class Main : Mod
    {
        public override string ModNameID => "voxelcave";
        public override string DisplayName => "VoxelCave";
        public override string Author => "starway (WorkBuddy)";
        public override string MinimumGameVersionNecessary => "1.0.0";
        public override string ModVersion => "0.15.1";
        public override string Description =>
            "SFS terrain caves + paint-eraser (brush = screen circle; drag to erase the circle-intersect-planet region; visual AND collider erased, rockets can fly in; erased area shows near-black). No depth concept. Static L-cave + geology mode + N30 cave system. Logs to voxelcave.log.";

        public override void Load()
        {
            VCLog.Init();
            VCLog.Log("==== VoxelCave Load (v0.15.1) ====");
            var harmony = new Harmony("com.voxelcave.patch");
            // 每个子系统独立 try: 单个 patch 失败不拖垮其余, 也不会刷屏
            ApplyPatch(harmony, "CaveCarver", () => CaveCarver.ApplyPatches(harmony));
            ApplyPatch(harmony, "CaveCollider", () => CaveCollider.ApplyPatches(harmony));
            ApplyPatch(harmony, "FlightInfoGuard", () => FlightInfoGuard.ApplyPatches(harmony));
            VCLog.Log("[VoxelCave] patches applied");

            // Spawn the in-game tuning panel (draggable IMGUI window).
            try
            {
                if (UnityEngine.Object.FindObjectOfType<CavePanel>() == null)
                {
                    var go = new UnityEngine.GameObject("VoxelCavePanel");
                    go.AddComponent<CavePanel>();
                    UnityEngine.Object.DontDestroyOnLoad(go);
                    VCLog.Log("[VoxelCave] panel spawned");
                }
            }
            catch (System.Exception e)
            {
                VCLog.Log("[VoxelCave] panel spawn failed: " + e);
                Debug.LogException(e);
            }

            VCLog.Log("[VoxelCave] ready (v0.15.1)");
            VCLog.Flush();
        }

        // Run one subsystem's patch setup with its own guard so failures are
        // isolated and logged (never propagated as a batch-killing exception).
        static void ApplyPatch(Harmony h, string name, System.Action setup)
        {
            try { setup(); }
            catch (System.Exception e) { VCLog.Log($"[VoxelCave] PATCH FAILED ({name}): {e}"); }
        }
    }
}
