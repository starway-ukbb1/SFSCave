using UnityEngine;

namespace SFSCave
{
    // 统一调试日志。全部走 CaveConfig 开关，部署后可一键静音。
    public static class CaveLog
    {
        const string Tag = "[SFSCave] ";

        static bool On => CaveConfig.logEnabled;

        public static void Info(string msg)
        {
            if (On) Debug.Log(Tag + msg);
        }

        public static void Warn(string msg)
        {
            if (On) Debug.LogWarning(Tag + msg);
        }

        // 错误永远打，不受 logEnabled 控制 —— 否则出问题时反而看不到
        public static void Error(string msg)
        {
            Debug.LogError(Tag + msg);
        }

        public static void Ex(System.Exception e, string where)
        {
            Debug.LogError(Tag + where + " 抛异常: " + e);
        }

        // 高频细节（每次采样/建 mesh 都会打），只在 logVerbose 下开
        public static void Verbose(string msg)
        {
            if (On && CaveConfig.logVerbose) Debug.Log(Tag + "[V] " + msg);
        }

        public static void Brush(string msg)
        {
            if (On && CaveConfig.logBrush) Debug.Log(Tag + "[Brush] " + msg);
        }

        public static void Timing(string label, double ms)
        {
            if (On && CaveConfig.logTiming) Debug.Log($"{Tag}[耗时] {label}: {ms:F1} ms");
        }

        // 只打一次。给"每帧/每个 chunk 都会触发"的降级提示用，否则日志会被刷爆。
        static readonly System.Collections.Generic.HashSet<string> onceSet =
            new System.Collections.Generic.HashSet<string>();

        public static void WarnOnce(string msg)
        {
            if (!On) return;
            if (!onceSet.Add(msg)) return;
            Debug.LogWarning(Tag + msg);
        }
    }
}
