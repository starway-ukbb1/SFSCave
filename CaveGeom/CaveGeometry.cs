// Cave geometry pipeline — port of cave_sandbox.html core functions.
// Rsurf / capsuleEnvelope / union + densify / clipChainToSurface / bridges / firstWall / centerBlocked.
using System;
using System.Collections.Generic;

namespace CaveGeom
{
    public sealed class Stroke
    {
        public List<Vec2> points = new List<Vec2>();
        public double HalfThickness = 0; // per-stroke half width in meters; 0 => use global default
        public Stroke() { }
        public Stroke(IEnumerable<Vec2> pts) { points.AddRange(pts); }
    }

    // A wall chain: open polyline or closed ring (closed=true means last->first edge exists).
    public sealed class Chain
    {
        public List<Vec2> pts = new List<Vec2>();
        public bool closed;
        public Chain() { }
        public Chain(List<Vec2> pts, bool closed) { this.pts = pts; this.closed = closed; }
    }

    public sealed class WallResult
    {
        public List<Chain> chains = new List<Chain>();
        public int rings;
    }

    public static class CaveGeometry
    {
        public const double TAU = Math.PI * 2;

        // Surface radius provider: theta -> absolute radius from planet center.
        // Default is the sandbox formula (R=250). The game sets this to a lookup
        // of the native height field R + h(theta) before building each planet.
        // Single-threaded use: reset per planet at each build/hook call.
        public static Func<double, double, double> SurfFn = (th, R) =>
            R + 9 * Math.Sin(3 * th) + 5 * Math.Cos(7 * th) + 3 * Math.Sin(11 * th);

        public static double Rsurf(double th, double R = 250)
        {
            return SurfFn(th, R);
        }

        static double Hypot(double a, double b) { return Math.Sqrt(a * a + b * b); }

        public static double DistPtSeg(double px, double py, Vec2 a, Vec2 b)
        {
            double dx = b.x - a.x, dy = b.y - a.y, den = dx * dx + dy * dy;
            double t = den > 1e-9 ? ((px - a.x) * dx + (py - a.y) * dy) / den : 0;
            if (t < 0) t = 0; if (t > 1) t = 1;
            return Hypot(px - (a.x + t * dx), py - (a.y + t * dy));
        }

        static bool InsideSurf(Vec2 p, double R)
        {
            double th = Math.Atan2(p.y, p.x);
            return Hypot(p.x, p.y) <= Rsurf(th, R);
        }

        // Binary-search crossing point along segment a->b where inside/outside flips.
        static Vec2 SurfCrossPt(Vec2 a, Vec2 b, double R)
        {
            double lo = 0, hi = 1;
            bool insideA = InsideSurf(a, R);
            for (int i = 0; i < 26; i++)
            {
                double m = (lo + hi) / 2;
                var p = new Vec2(a.x + (b.x - a.x) * m, a.y + (b.y - a.y) * m);
                if (InsideSurf(p, R) == insideA) lo = m; else hi = m;
            }
            double f = (lo + hi) / 2;
            return new Vec2(a.x + (b.x - a.x) * f, a.y + (b.y - a.y) * f);
        }

        // Clip a (closed?) point chain against the surface; returns open/closed sub-chains.
        public static List<Chain> ClipChainToSurface(List<Vec2> chain, bool closed, double R)
        {
            var pts = new List<Vec2>(chain);
            if (closed) pts.Add(chain[0]);
            var segs = new List<Chain>();
            var cur = new List<Vec2>();
            for (int i = 0; i < pts.Count - 1; i++)
            {
                var a = pts[i]; var b = pts[i + 1];
                bool ia = InsideSurf(a, R), ib = InsideSurf(b, R);
                if (ia && ib) { if (cur.Count == 0) cur.Add(a); cur.Add(b); }
                else if (ia && !ib)
                {
                    var c = SurfCrossPt(a, b, R);
                    if (cur.Count == 0) cur.Add(a);
                    cur.Add(c);
                    if (cur.Count > 1) segs.Add(new Chain(cur, false));
                    cur = new List<Vec2>();
                }
                else if (!ia && ib)
                {
                    var c = SurfCrossPt(a, b, R);
                    cur = new List<Vec2> { c, b };
                }
                else { if (cur.Count > 1) segs.Add(new Chain(cur, false)); cur = new List<Vec2>(); }
            }
            if (cur.Count > 1) segs.Add(new Chain(cur, false));
            // mark closed if first==last (uncut ring)
            foreach (var s in segs)
            {
                if (s.pts.Count > 2 && Hypot(s.pts[0].x - s.pts[s.pts.Count - 1].x, s.pts[0].y - s.pts[s.pts.Count - 1].y) < 1e-4)
                {
                    s.pts.RemoveAt(s.pts.Count - 1);
                    s.closed = true;
                }
            }
            return segs;
        }

        // Full closed capsule envelope: +n wall -> tail cap -> -n wall -> head cap (all 1D).
        public static List<Vec2> CapsuleEnvelope(List<Vec2> st, double hw, int capN)
        {
            if (st.Count < 2) return new List<Vec2>();
            int m = st.Count;
            var chain = new List<Vec2>();
            Func<int, Vec2> normal = i =>
            {
                var a = st[Math.Max(0, i - 1)]; var b = st[Math.Min(m - 1, i + 1)];
                double dx = b.x - a.x, dy = b.y - a.y, len = Hypot(dx, dy);
                if (len == 0) len = 1;
                return new Vec2(-dy / len, dx / len);
            };
            for (int i = 0; i < m; i++)
            {
                var n = normal(i);
                chain.Add(new Vec2(st[i].x + n.x * hw, st[i].y + n.y * hw));
            }
            var last = st[m - 1]; var nl = normal(m - 1);
            double angL = Math.Atan2(nl.y, nl.x);
            for (int k = 1; k < capN; k++)
            {
                double t = angL - Math.PI * k / capN;
                chain.Add(new Vec2(last.x + hw * Math.Cos(t), last.y + hw * Math.Sin(t)));
            }
            for (int i = m - 1; i >= 0; i--)
            {
                var n = normal(i);
                chain.Add(new Vec2(st[i].x - n.x * hw, st[i].y - n.y * hw));
            }
            var first = st[0]; var nf = normal(0);
            double angF = Math.Atan2(nf.y, nf.x);
            for (int k = 1; k < capN; k++)
            {
                double t = angF + Math.PI - Math.PI * k / capN;
                chain.Add(new Vec2(first.x + hw * Math.Cos(t), first.y + hw * Math.Sin(t)));
            }
            return chain;
        }

        // Union all capsule envelopes, densify long edges to <=maxEdge, then clip to surface.
        public static WallResult UnionByClipping(List<Stroke> strokes, double hw, int capN, double R, double maxEdge = 8)
        {
            var envelopes = new List<List<Vec2>>();
            foreach (var st in strokes)
            {
                double strokeHw = st.HalfThickness > 0 ? st.HalfThickness : hw;
                var env = CapsuleEnvelope(st.points, strokeHw, capN);
                if (env.Count >= 3) envelopes.Add(env);
            }
            var result = new WallResult();
            if (envelopes.Count == 0) return result;
            var merged = PolygonClipping.UnionEnvelopes(envelopes);
            foreach (var poly in merged)
                foreach (var ring in poly)
                {
                    result.rings++;
                    var raw = new List<Vec2>();
                    for (int i = 0; i < ring.Count; i++) raw.Add(new Vec2(ring[i].x, ring[i].y));
                    if (raw.Count > 1 && Hypot(raw[0].x - raw[raw.Count - 1].x, raw[0].y - raw[raw.Count - 1].y) < 1e-6)
                        raw.RemoveAt(raw.Count - 1);
                    // densify every edge to <= maxEdge
                    var pts = new List<Vec2>();
                    int n = raw.Count;
                    for (int i = 0; i < n; i++)
                    {
                        var a = raw[i]; var b = raw[(i + 1) % n];
                        double len = Hypot(b.x - a.x, b.y - a.y);
                        int steps = Math.Max(1, (int)Math.Ceiling(len / maxEdge));
                        for (int k = 0; k < steps; k++)
                            pts.Add(new Vec2(a.x + (b.x - a.x) * k / steps, a.y + (b.y - a.y) * k / steps));
                    }
                    pts.Add(new Vec2(pts[0].x, pts[0].y)); // exact closure
                    foreach (var seg in ClipChainToSurface(pts, false, R))
                        if (seg.pts.Count > 1) result.chains.Add(seg);
                }
            return result;
        }

        // First wall radius along ray at angle th: nearest intersection with any chain edge.
        // Closed chains include the last->first edge (critical bug fix per spec).
        public static double FirstWallRadius(double th, List<Chain> chains, double R)
        {
            double? best = null;
            double dx = Math.Cos(th), dy = Math.Sin(th);
            foreach (var ch in chains)
            {
                int n = ch.closed ? ch.pts.Count : ch.pts.Count - 1;
                for (int i = 0; i < n; i++)
                {
                    var a = ch.pts[i]; var b = ch.pts[(i + 1) % ch.pts.Count];
                    double rx = b.x - a.x, ry = b.y - a.y, den = dx * ry - dy * rx;
                    if (Math.Abs(den) < 1e-9) continue;
                    double t = (a.x * ry - a.y * rx) / den;
                    double u = (a.x * dy - a.y * dx) / den;
                    if (t > 0 && u >= -1e-6 && u <= 1 + 1e-6)
                        if (best == null || t < best) best = t;
                }
            }
            return best ?? Rsurf(th, R);
        }

        // center blocked: center lies inside any stroke cavity (dist from origin to spine <= hw)
        public static bool CenterBlocked(List<Stroke> strokes, double hw)
        {
            foreach (var st in strokes)
            {
                double strokeHw = st.HalfThickness > 0 ? st.HalfThickness : hw;
                for (int i = 0; i < st.points.Count - 1; i++)
                    if (DistPtSeg(0, 0, st.points[i], st.points[i + 1]) <= strokeHw) return true;
            }
            return false;
        }

        static bool SegHit(Vec2 p, Vec2 q, Vec2 a, Vec2 b)
        {
            double rx = q.x - p.x, ry = q.y - p.y, sx = b.x - a.x, sy = b.y - a.y;
            double den = rx * sy - ry * sx;
            if (Math.Abs(den) < 1e-9) return false;
            double t = ((a.x - p.x) * sy - (a.y - p.y) * sx) / den;
            double u = ((a.x - p.x) * ry - (a.y - p.y) * rx) / den;
            return t > 1e-7 && t < 1 - 1e-7 && u >= -1e-7 && u <= 1 + 1e-7;
        }

        public static int SelfIntersections(List<Chain> chains)
        {
            int n = 0;
            foreach (var ch in chains)
            {
                var pts = new List<Vec2>(ch.pts);
                if (ch.closed) pts.Add(ch.pts[0]);
                int m = pts.Count - 1;
                for (int i = 0; i < m; i++)
                    for (int j = i + 2; j < m; j++)
                    {
                        if (i == 0 && j == m - 1) continue;
                        if (SegHit(pts[i], pts[i + 1], pts[j], pts[j + 1])) n++;
                    }
            }
            return n;
        }

        public static int OpenEnds(List<Chain> chains, double hw)
        {
            var ends = new List<Vec2>();
            foreach (var ch in chains) { if (ch.pts.Count < 2) continue; ends.Add(ch.pts[0]); ends.Add(ch.pts[ch.pts.Count - 1]); }
            double tol = 4 * hw;
            var used = new bool[ends.Count];
            int open = 0;
            for (int i = 0; i < ends.Count; i++)
            {
                if (used[i]) continue;
                int cnt = 1;
                for (int j = i + 1; j < ends.Count; j++)
                    if (!used[j] && Hypot(ends[i].x - ends[j].x, ends[i].y - ends[j].y) < tol) { cnt++; used[j] = true; }
                if (cnt % 2 != 0) open++;
            }
            return open;
        }
    }
}
