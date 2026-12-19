using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace VoxelCave
{
    // 文件级日志 (Unity console 会吞/截断且卡死时无法滚动): 写到
    // Mods/VoxelCave/voxelcave.log 并镜像 Debug.Log. 缓冲 50 行或显式 Flush 落盘,
    // 高频 chunk 日志不会反复开文件; CavePanel.Update 每帧 FlushIdle 兜底 ~2s 内落盘.
    public static class VCLog
    {
        static string path;
        static bool ok;
        static readonly object locker = new object();
        static readonly List<string> buf = new List<string>();
        static long chunkLogs;
        const long MAX_CHUNK_LOGS = 512;
        static DateTime lastFlush = DateTime.MinValue;

        public static void Init()
        {
            if (ok) return;
            try
            {
                var asm = System.Reflection.Assembly.GetExecutingAssembly();
                string dir = Path.GetDirectoryName(asm.Location);
                if (string.IsNullOrEmpty(dir)) dir = ".";
                path = Path.Combine(dir, "voxelcave.log");
                try { if (File.Exists(path)) File.Delete(path); } catch { }
                ok = true;
                Log("==== VoxelCave log " + DateTime.Now + " ====");
                Log("dll: " + asm.Location);
                Log("game scale unknown yet; H (surface radius) will be printed per chunk");
            }
            catch (Exception e)
            {
                ok = false;
                try { UnityEngine.Debug.LogException(e); } catch { }
            }
        }

        public static void Log(string s)
        {
            try { if (!ok) Init(); } catch { }
            string line = "[" + DateTime.Now.ToString("HH:mm:ss.fff") + "] " + s;
            lock (locker)
            {
                buf.Add(line);
                if (buf.Count >= 50) Flush();
            }
            try { UnityEngine.Debug.Log("[VC] " + s); } catch { }
        }

        public static void Flush()
        {
            List<string> outp = null;
            lock (locker)
            {
                if (buf.Count == 0) return;
                outp = new List<string>(buf);
                buf.Clear();
            }
            if (outp != null && ok && path != null)
            {
                try { File.AppendAllText(path, string.Join("\n", outp) + "\n"); } catch { }
            }
            lastFlush = DateTime.Now;
        }

        // Called from CavePanel.Update(); flushes any leftover lines every ~2s.
        public static void FlushIdle()
        {
            if (buf.Count == 0) return;
            if ((DateTime.Now - lastFlush).TotalSeconds < 2) return;
            Flush();
        }

        // Hard cap on how many chunk-level detail logs we emit, so a pathological
        // terrain can't blow the log to gigabytes. The summary counts still log.
        public static bool AllowChunkLog()
        {
            return System.Threading.Interlocked.Increment(ref chunkLogs) <= MAX_CHUNK_LOGS;
        }
    }
}
