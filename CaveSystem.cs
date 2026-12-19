using System;
using System.Collections.Generic;

namespace VoxelCave
{
    // v0.11.59 北纬30°地质带洞穴生成器: 沿星球角度环带程序化生成参考现实
    // 北纬30°地形序列的洞穴系统(峡谷/盆地/溶洞/天坑/地下河/风蚀洞/地堑).
    // 每个特征 = 一个挖空带 (a0,a1,topM,bottomM): topM=0 敞口(挖到 bottomM),
    // topM>0 封闭空腔带 [H-bottomM, H-topM]; 同一角度可叠多个带 = 多层溶洞.
    // 视觉 mesh(CaveCarver.SolidIntervals 差集) / 原生碰撞 sink / 自建 ceiling
    // (AddCeilingColumn 取 iv 上半段) 全走 SolidIntervals 单一真源.
    public static class CaveSystem
    {
        // 生成的挖空带(弧度, 已归一化 [0,2pi)): a0..a1 角度范围, topM/bottomM 米制深度
        public static readonly List<(double a0, double a1, double topM, double bottomM)> Bands =
            new List<(double, double, double, double)>();

        public static bool InBand(double angleRad)
        {
            if (!CaveConfig.N30Enabled) return false;   // v0.11.78 现实地形总开关
            angleRad = NormRad(angleRad);   // GetTerrainPoints 的角度可超 2pi/为负, 必须先归一化
            for (int i = 0; i < Bands.Count; i++)
            {
                var b = Bands[i];
                if (angleRad >= b.a0 - 1e-9 && angleRad <= b.a1 + 1e-9) return true;
            }
            return false;
        }

        // 角度跨度 [a0,a1] (a0<=a1) 是否与任何带相交
        public static bool HitsBand(double a0, double a1)
        {
            if (!CaveConfig.N30Enabled) return false;   // v0.11.78 现实地形总开关
            if (a1 <= a0) return false;
            for (int i = 0; i < Bands.Count; i++)
            {
                var b = Bands[i];
                if (b.a0 <= a1 && a0 <= b.a1) return true;
            }
            return false;
        }

        public static void Clear() { Bands.Clear(); }

        // 生成: 从 entranceDeg 起顺时针排列参照北纬30°的洞穴带 (角度做 0/2pi 环绕拆分, 入口角随意).
        public static void Generate(double entranceDeg)
        {
            Bands.Clear();
            double e = entranceDeg * Math.PI / 180.0;
            double d2r = Math.PI / 180.0;

            void Add(double fromDeg, double toDeg, double topM, double bottomM)
            {
                double a0 = NormRad(e + fromDeg * d2r);
                double a1 = NormRad(e + toDeg * d2r);
                if (a0 <= a1)
                {
                    Bands.Add((a0, a1, topM, bottomM));
                }
                else
                {
                    Bands.Add((a0, Math.PI * 2.0, topM, bottomM));
                    Bands.Add((0.0, a1, topM, bottomM));
                }
            }

            double deg = 0;
            // ---- 1) 青藏高原/喜马拉雅: 两条山系峡谷 + 高山溶洞 ----
            Add(deg, deg + 1.2, 0, 900);                 // 峡谷1 (深)
            Add(deg + 0.5, deg + 1.3, 120, 260);         // 高山溶洞 (封闭带)
            deg += 2.2;
            Add(deg, deg + 1.0, 0, 750);                 // 峡谷2
            deg += 2.2;
            // ---- 2) 四川盆地: 宽浅盆地 (敞口, 浅削顶) ----
            Add(deg, deg + 7.0, 0, 350);
            deg += 8.0;
            // ---- 3) 长江中下游平原: 平缓稀疏浅洞 ----
            Add(deg + 1.0, deg + 2.4, 60, 150);
            Add(deg + 3.6, deg + 4.6, 80, 160);
            deg += 9.0;
            // ---- 4) 恩施喀斯特核心: 腾龙洞式分层溶洞 + 天坑 + 地下河伏流 ----
            // 层与层错开角度 (每列最多一个封闭带): 自建 ceiling 是单环 per 列,
            // 同角度叠层会导致下层无 ceiling 可穿层; 错开后每层独立封闭带.
            // 天坑垂直挖穿层2/层3 是真实喀斯特行为(天坑贯通多层溶洞).
            Add(deg, deg + 1.5, 90, 170);                // 溶洞层1 (浅)
            Add(deg + 2.0, deg + 3.5, 190, 260);         // 溶洞层2 (中)
            Add(deg + 4.0, deg + 5.5, 300, 350);         // 溶洞层3 (深)
            Add(deg + 1.7, deg + 2.9, 0, 950);           // 锣圈岩式天坑 (敞口深竖井, 贯通层2)
            Add(deg + 3.0, deg + 4.2, 110, 180);         // 溶洞群2 上层
            Add(deg + 4.6, deg + 5.8, 210, 270);         // 溶洞群2 下层 (错开)
            Add(deg + 6.0, deg + 7.0, 100, 170);         // 溶洞群3
            for (int k = 0; k < 5; k++)                  // 地下河: 蜿蜒细长封闭带
                Add(deg + 8.0 + k * 0.9, deg + 8.5 + k * 0.9, 420, 470);
            deg += 14.0;
            // ---- 5) 撒哈拉沙漠: 少量风蚀洞 ----
            Add(deg + 2.0, deg + 3.2, 200, 320);
            deg += 6.0;
            // ---- 6) 死海裂谷: 深地堑 (低于地表) ----
            Add(deg, deg + 3.5, 0, 1600);
        }

        static double NormRad(double a)
        {
            a = a % (Math.PI * 2.0);
            if (a < 0) a += Math.PI * 2.0;
            return a;
        }
    }
}
