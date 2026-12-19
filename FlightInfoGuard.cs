using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using SFS.World;
using SFS.UI;
using SFS.Parts.Modules;

namespace VoxelCave
{
    // WHY THIS EXISTS
    // ----------------
    // SFS 的 FlightInfoDrawer.Update() 对火箭分支执行
    //   massText.Text = mass.ToMassString(forceDecimal: true).Split(':')[1];
    // 若刚体质量 NaN/Infinity (物理求解器爆了, 如撞上半雕刻的洞), ToMassString()
    // 返回无 ':' 的字符串 -> Split(':')[1] 每帧 IndexOutOfRange -> 刷屏 + 拖垮会话.
    // v0.11.37 起完全接管 Update: 用永不抛的 SafeFmt 复刻 (缺 ':' 用整串,
    // 非有限值用占位符), 恒 return false 让有 bug 的原版永不执行.
    // 纯安全网; 真正的修复是碰撞体匹配视觉 mesh (CaveCollider).
    public static class FlightInfoGuard
    {
        public static void ApplyPatches(Harmony h)
        {
            var t = typeof(FlightInfoDrawer);
            var m = t.GetMethod("Update",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (m != null)
            {
                // v0.11.33 FIX: Prefix is PRIVATE STATIC, but the bare
                // GetMethod(nameof(Prefix)) only searches PUBLIC INSTANCE methods
                // -> it returned null -> new HarmonyMethod(null) threw
                // ArgumentNullException on EVERY Load. That aborted the whole
                // ApplyPatches batch (a real, console-flooding bug) and meant the
                // guard never actually protected FlightInfoDrawer. Look it up with
                // the right flags (or AccessTools) so the patch finally applies.
                MethodInfo prefix = typeof(FlightInfoGuard).GetMethod(nameof(Prefix),
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (prefix != null)
                {
                    h.Patch(m, prefix: new HarmonyMethod(prefix));
                    VCLog.Log("[FlightInfoGuard] Update patch applied");
                }
                else
                {
                    VCLog.Log("[FlightInfoGuard] FATAL: Prefix method not found");
                }
            }
            else
            {
                VCLog.Log("[FlightInfoGuard] FATAL: Update method not found on " + t.FullName);
            }
        }

        // Returns false (skip original) when ANY value FlightInfoDrawer.Update
        // formats this frame is non-finite, so we never spam the
        // IndexOutOfRangeException. v0.11.36 FIX: the old guard ONLY checked
        // mass -- but the decompiled Update() computes
        //   num = sum(engine.thrust * throttle_Out) + sum(booster.thrustVector)
        // and formats BOTH mass AND num AND num/mass with ToXString().Split(':')[1].
        // When thrust/TWR overflows to NaN/Infinity (e.g. firing with a tiny
        // mass, or after a physics blow-up), ToThrustString/ToTwrString return a
        // string WITHOUT ':' -> IndexOutOfRangeException EVERY FRAME.
        // Player.log showed 20,660 of these from FlightInfoDrawer.Update -- that
        // per-frame exception was the REAL "firing freezes the game" (it happens
        // in the air too, nothing to do with the collider). Now we pre-compute
        // the same num the original uses and skip when mass / num / (num/mass)
        // is non-finite.
        //
        // v0.11.37: TAKEOVER. The mass check was not enough -- Player.log kept
        // showing IndexOutOfRangeException from FlightInfoDrawer.Update even
        // with finite mass. Root cause: ToMassString/ToThrustString/ToTwrString
        // (whose format string a CN font / localization setup can alter) can
        // return a string WITHOUT the ASCII ':' the original's Split(':')[1]
        // requires -> IndexOutOfRange on the FIRST field, every frame, and the
        // panel freezes on its scene-serialized placeholder ("17.2t" on all
        // four fields -- the user's report). So instead of merely skipping, we
        // TAKE OVER the whole Update: replicate it with a safe formatter that
        // never throws (missing ':' -> whole string; non-finite -> placeholder),
        // and always return false so the buggy original never runs.
        static bool Prefix(FlightInfoDrawer __instance)
        {
            try
            {
                var pc = PlayerController.main;
                if (pc == null || __instance == null) return true; // let original run
                try
                {
                    var pval = pc.player.Value;
                    if (pval is Rocket r)
                    {
                        try { if (__instance.menuHolder != null) __instance.menuHolder.SetActive(true); } catch { }
                        float mass = (r.rb2d != null) ? r.rb2d.mass : 0f;
                        float num = 0f;
                        try
                        {
                            var ph = r.partHolder;
                            if (ph != null)
                            {
                                EngineModule[] ems = ph.GetModules<EngineModule>();
                                for (int i = 0; i < ems.Length; i++)
                                    num += ems[i].thrust.Value * ems[i].throttle_Out.Value;
                                BoosterModule[] bms = ph.GetModules<BoosterModule>();
                                for (int i = 0; i < bms.Length; i++)
                                    num += bms[i].thrustVector.Value.magnitude * bms[i].throttle_Out.Value;
                            }
                        }
                        catch { }
                        if (__instance.massText != null)
                            __instance.massText.Text = SafeFmt(mass.ToMassString(forceDecimal: true), mass);
                        if (__instance.thrustText != null)
                            __instance.thrustText.Text = SafeFmt(num.ToThrustString(), num);
                        float twr = (mass != 0f) ? num / mass : float.PositiveInfinity;
                        if (__instance.thrustToWeightText != null)
                            __instance.thrustToWeightText.Text = SafeFmt(twr.ToTwrString(), twr);
                        if (__instance.partCountText != null)
                        {
                            try { __instance.partCountText.Text = r.partHolder.parts.Count.ToString(); }
                            catch { __instance.partCountText.Text = "0"; }
                        }
                    }
                    else
                    {
                        if (__instance.massText != null) __instance.massText.Text = SafeFmt(0f.ToMassString(forceDecimal: true), 0f);
                        if (__instance.thrustText != null) __instance.thrustText.Text = SafeFmt(0f.ToThrustString(), 0f);
                        if (__instance.thrustToWeightText != null) __instance.thrustToWeightText.Text = SafeFmt(0f.ToTwrString(), 0f);
                        if (__instance.partCountText != null) __instance.partCountText.Text = "0";
                    }
                    try { if (__instance.timewarpText != null) __instance.timewarpText.Text = WorldTime.main.timewarpSpeed + "x"; } catch { }
                    return false; // takeover complete -- never run the buggy original
                }
                catch (Exception e)
                {
                    // Our own takeover failed; let the original run rather than
                    // freeze the panel (it may throw, but FlightInfoDrawer is
                    // non-critical UI).
                    VCLog.Log("[FlightInfoGuard] takeover err: " + e.Message);
                    return true;
                }
            }
            catch
            {
                return true;
            }
        }

        // The original's Split(':')[1] assumes the formatter emits "label: value".
        // Under a CN font / localization that string can come back WITHOUT the
        // ASCII colon, or the value itself can be NaN/Infinity. Never throw:
        //   - non-finite value -> stable placeholder (avoids "NaN t" noise)
        //   - no ':' present  -> use the whole string
        //   - otherwise       -> part after the LAST ':' (same as original)
        static string SafeFmt(string s, float v)
        {
            if (!float.IsFinite(v)) return "-";
            if (string.IsNullOrEmpty(s)) return "-";
            int i = s.LastIndexOf(':');
            if (i < 0) return s;
            string tail = s.Substring(i + 1);
            return string.IsNullOrWhiteSpace(tail) ? s : tail;
        }
    }
}
