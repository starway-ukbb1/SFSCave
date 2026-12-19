// Second half of polygon-clipping port: input/output rings, sweep line, operation entry.
using System;
using System.Collections.Generic;

namespace CaveGeom
{
    // ---- PolygonClipping public entry + rounder singleton ---------------------
    public static class PolygonClipping
    {
        static readonly PtRounder rounder = new PtRounder();
        public static Pt RoundPoint(double x, double y) { return rounder.Round(x, y); }
        public static void ResetRounder() { rounder.Reset(); }

        // 差集模式标志：IsInResult() 据此切换 fill 规则（union: 任一侧有面；difference: 在A内且不在B内）。
        // 单线程（游戏主线程 / 离线测试），与 Rounder 同样用静态标志；每次运算前后成对设置/还原。
        public static bool DifferenceMode;

        // A - B（多边形差集）。subject=A，clipping=B，均为 MultiPolygon。
        // 返回 A 扣掉 B 后的 MultiPolygon（环闭合，环方向语义同 Union 输出）。
        public static List<List<List<Vec2>>> Difference(List<List<List<Pt>>> subject, List<List<List<Pt>>> clipping)
        {
            bool prev = DifferenceMode;
            DifferenceMode = true;
            try
            {
                return new Operation().RunDifference(subject, clipping);
            }
            finally { DifferenceMode = prev; }
        }

        // Input geometry: MultiPolygon = List<Polygon>, Polygon = List<Ring>, Ring = List<Pt>.
        // Each stroke envelope is one polygon containing one ring.
        // Returns MultiPolygon: List<List<List<Vec2>>> (polys -> rings -> points, ring closed with repeated first).
        public static List<List<List<Vec2>>> Union(List<List<List<Pt>>> geom)
        {
            return new Operation().Run(geom);
        }

        // convenience: envelope rings as Vec2; each ring becomes a one-ring polygon
        public static List<List<List<Vec2>>> UnionEnvelopes(List<List<Vec2>> envelopes)
        {
            var geom = new List<List<List<Pt>>>();
            foreach (var env in envelopes)
            {
                var ring = new List<Pt>();
                foreach (var p in env) ring.Add(new Pt(p.x, p.y));
                geom.Add(new List<List<Pt>> { ring });
            }
            return Union(geom);
        }
    }

    // ---- input rings ---------------------------------------------------------
    public sealed class RingIn
    {
        public PolyIn poly;
        public bool isExterior;
        public List<Segment> segments = new List<Segment>();
        public Bbox bbox;
        public RingIn(List<Pt> geomRing, PolyIn poly, bool isExterior)
        {
            this.poly = poly; this.isExterior = isExterior;
            var first = PolygonClipping.RoundPoint(geomRing[0].x, geomRing[0].y);
            bbox = new Bbox { llx = first.x, lly = first.y, urx = first.x, ury = first.y };
            var prev = first;
            for (int i = 1; i < geomRing.Count; i++)
            {
                var point = PolygonClipping.RoundPoint(geomRing[i].x, geomRing[i].y);
                if (point.x == prev.x && point.y == prev.y) continue; // skip repeated
                segments.Add(Segment.FromRing(prev, point, this));
                if (point.x < bbox.llx) bbox.llx = point.x;
                if (point.y < bbox.lly) bbox.lly = point.y;
                if (point.x > bbox.urx) bbox.urx = point.x;
                if (point.y > bbox.ury) bbox.ury = point.y;
                prev = point;
            }
            if (first.x != prev.x || first.y != prev.y) segments.Add(Segment.FromRing(prev, first, this));
        }
        public List<SweepEvent> GetSweepEvents()
        {
            var evs = new List<SweepEvent>();
            foreach (var s in segments) { evs.Add(s.leftSE); evs.Add(s.rightSE); }
            return evs;
        }
    }

    public sealed class PolyIn
    {
        public RingIn exteriorRing;
        public List<RingIn> interiorRings = new List<RingIn>();
        public MultiPolyIn multiPoly;
        public Bbox bbox;
        public PolyIn(List<Pt> exterior, MultiPolyIn mp)
        {
            exteriorRing = new RingIn(exterior, this, true);
            bbox = new Bbox { llx = exteriorRing.bbox.llx, lly = exteriorRing.bbox.lly, urx = exteriorRing.bbox.urx, ury = exteriorRing.bbox.ury };
            this.multiPoly = mp;
        }
        public void AddInterior(List<Pt> ring)
        {
            var r = new RingIn(ring, this, false);
            if (r.bbox.llx < bbox.llx) bbox.llx = r.bbox.llx;
            if (r.bbox.lly < bbox.lly) bbox.lly = r.bbox.lly;
            if (r.bbox.urx > bbox.urx) bbox.urx = r.bbox.urx;
            if (r.bbox.ury > bbox.ury) bbox.ury = r.bbox.ury;
            interiorRings.Add(r);
        }
        public List<SweepEvent> GetSweepEvents()
        {
            var evs = exteriorRing.GetSweepEvents();
            foreach (var r in interiorRings) evs.AddRange(r.GetSweepEvents());
            return evs;
        }
    }

    public sealed class MultiPolyIn
    {
        public List<PolyIn> polys = new List<PolyIn>();
        public Bbox bbox = new Bbox { llx = double.PositiveInfinity, lly = double.PositiveInfinity, urx = double.NegativeInfinity, ury = double.NegativeInfinity };
        public bool isSubject;
        public MultiPolyIn(List<List<List<Pt>>> geom, bool isSubject)
        {
            this.isSubject = isSubject;
            foreach (var polyGeom in geom)
            {
                // polyGeom = list of rings (polygon); ring0 exterior, rest interior
                var poly = new PolyIn(polyGeom[0], this);
                for (int i = 1; i < polyGeom.Count; i++) poly.AddInterior(polyGeom[i]);
                if (poly.bbox.llx < bbox.llx) bbox.llx = poly.bbox.llx;
                if (poly.bbox.lly < bbox.lly) bbox.lly = poly.bbox.lly;
                if (poly.bbox.urx > bbox.urx) bbox.urx = poly.bbox.urx;
                if (poly.bbox.ury > bbox.ury) bbox.ury = poly.bbox.ury;
                polys.Add(poly);
            }
        }
        public List<SweepEvent> GetSweepEvents()
        {
            var evs = new List<SweepEvent>();
            foreach (var p in polys) evs.AddRange(p.GetSweepEvents());
            return evs;
        }
    }

    // ---- output rings --------------------------------------------------------
    public sealed class RingOut
    {
        public List<SweepEvent> events;
        public PolyOut poly;
        bool _isExteriorSet; bool _isExterior;
        bool _enclosingSet; RingOut _enclosing;

        public static List<RingOut> Factory(List<Segment> allSegments)
        {
            var ringsOut = new List<RingOut>();
            foreach (var segment in allSegments)
            {
                if (!segment.IsInResult() || segment.ringOut != null) continue;
                SweepEvent prevEvent = null;
                SweepEvent evt = segment.leftSE;
                SweepEvent nextEvent = segment.rightSE;
                var events = new List<SweepEvent> { evt };
                var startingPoint = evt.point;
                var intersectionLEs = new List<KeyValuePair<int, Pt>>(); // index, point
                while (true)
                {
                    prevEvent = evt;
                    evt = nextEvent;
                    events.Add(evt);
                    if (ReferenceEquals(evt.point, startingPoint)) break;
                    while (true)
                    {
                        var avail = evt.GetAvailableLinkedEvents();
                        if (avail.Count == 0)
                            throw new Exception("Unable to complete output ring");
                        if (avail.Count == 1) { nextEvent = avail[0].otherSE; break; }
                        int indexLE = -1;
                        for (int j = 0; j < intersectionLEs.Count; j++)
                            if (ReferenceEquals(intersectionLEs[j].Value, evt.point)) { indexLE = j; break; }
                        if (indexLE != -1)
                        {
                            var intersectionLE = intersectionLEs[indexLE];
                            intersectionLEs.RemoveRange(indexLE, intersectionLEs.Count - indexLE);
                            var ringEvents = new List<SweepEvent>(events.GetRange(intersectionLE.Key, events.Count - intersectionLE.Key));
                            events.RemoveRange(intersectionLE.Key, events.Count - intersectionLE.Key);
                            ringEvents.Insert(0, ringEvents[0].otherSE);
                            ringEvents.Reverse();
                            ringsOut.Add(new RingOut(ringEvents));
                            continue;
                        }
                        intersectionLEs.Add(new KeyValuePair<int, Pt>(events.Count, evt.point));
                        var cmp = evt.GetLeftmostComparator(prevEvent);
                        avail.Sort(cmp);
                        nextEvent = avail[0].otherSE;
                        break;
                    }
                }
                ringsOut.Add(new RingOut(events));
            }
            return ringsOut;
        }

        public RingOut(List<SweepEvent> events)
        {
            this.events = events;
            foreach (var e in events) e.segment.ringOut = this;
        }

        public List<Vec2> GetGeom()
        {
            var prevPt = events[0].point;
            var points = new List<Pt> { prevPt };
            for (int i = 1; i < events.Count - 1; i++)
            {
                var pt = events[i].point; var nextPt = events[i + 1].point;
                if (Geom.CompareVectorAngles(pt, prevPt, nextPt) == 0) continue;
                points.Add(pt); prevPt = pt;
            }
            if (points.Count == 1) return null;
            var pt0 = points[0]; var next = points[1];
            if (Geom.CompareVectorAngles(pt0, prevPt, next) == 0) points.RemoveAt(0);
            points.Add(points[0]);
            bool ext = IsExteriorRing();
            int step = ext ? 1 : -1;
            int iStart = ext ? 0 : points.Count - 1;
            int iEnd = ext ? points.Count : -1;
            var ordered = new List<Vec2>();
            for (int i = iStart; i != iEnd; i += step) ordered.Add(new Vec2(points[i].x, points[i].y));
            return ordered;
        }

        public bool IsExteriorRing()
        {
            if (!_isExteriorSet) { var enc = EnclosingRing(); _isExterior = enc == null ? true : !enc.IsExteriorRing(); _isExteriorSet = true; }
            return _isExterior;
        }
        public RingOut EnclosingRing() { if (!_enclosingSet) { _enclosing = CalcEnclosingRing(); _enclosingSet = true; } return _enclosing; }
        RingOut CalcEnclosingRing()
        {
            var leftMost = events[0];
            for (int i = 1; i < events.Count; i++) if (SweepEvent.Compare(leftMost, events[i]) > 0) leftMost = events[i];
            var prevSeg = leftMost.segment.PrevInResult();
            var prevPrevSeg = prevSeg != null ? prevSeg.PrevInResult() : null;
            while (true)
            {
                if (prevSeg == null) return null;
                if (prevPrevSeg == null) return prevSeg.ringOut;
                if (prevPrevSeg.ringOut != prevSeg.ringOut)
                {
                    if (prevPrevSeg.ringOut.EnclosingRing() != prevSeg.ringOut) return prevSeg.ringOut;
                    else return prevSeg.ringOut.EnclosingRing();
                }
                prevSeg = prevPrevSeg.PrevInResult();
                prevPrevSeg = prevSeg != null ? prevSeg.PrevInResult() : null;
            }
        }
    }

    public sealed class PolyOut
    {
        public RingOut exteriorRing;
        public List<RingOut> interiorRings = new List<RingOut>();
        public PolyOut(RingOut ext) { exteriorRing = ext; ext.poly = this; }
        public void AddInterior(RingOut r) { interiorRings.Add(r); r.poly = this; }
        public List<List<Vec2>> GetGeom()
        {
            var geom = new List<List<Vec2>>();
            var extGeom = exteriorRing.GetGeom();
            if (extGeom == null) return null;
            geom.Add(extGeom);
            foreach (var r in interiorRings) { var g = r.GetGeom(); if (g != null) geom.Add(g); }
            return geom;
        }
    }

    public sealed class MultiPolyOut
    {
        public List<PolyOut> polys;
        public MultiPolyOut(List<RingOut> rings) { polys = ComposePolys(rings); }
        public List<List<List<Vec2>>> GetGeom()
        {
            var geom = new List<List<List<Vec2>>>();
            foreach (var p in polys) { var g = p.GetGeom(); if (g != null) geom.Add(g); }
            return geom;
        }
        List<PolyOut> ComposePolys(List<RingOut> rings)
        {
            var polys = new List<PolyOut>();
            foreach (var ring in rings)
            {
                if (ring.poly != null) continue;
                if (ring.IsExteriorRing()) polys.Add(new PolyOut(ring));
                else
                {
                    var enc = ring.EnclosingRing();
                    if (enc.poly == null) polys.Add(new PolyOut(enc));
                    enc.poly.AddInterior(ring);
                }
            }
            return polys;
        }
    }

    // ---- sweep line ----------------------------------------------------------
    public sealed class SweepLine
    {
        readonly SplayTree<SweepEvent, SweepEvent> queue;
        readonly SplayTree<Segment, Segment> tree;
        public List<Segment> segments = new List<Segment>();

        public SweepLine(SplayTree<SweepEvent, SweepEvent> queue)
        {
            this.queue = queue;
            tree = new SplayTree<Segment, Segment>(Segment.Compare);
        }

        public List<SweepEvent> Process(SweepEvent evt)
        {
            var segment = evt.segment;
            var newEvents = new List<SweepEvent>();
            if (evt.consumedBy != null)
            {
                if (evt.isLeft) queue.Remove(evt.otherSE); else tree.Remove(segment);
                return newEvents;
            }
            SplayNode<Segment, Segment> node;
            if (evt.isLeft) { var n = tree.Add(segment, segment); node = n; }
            else { node = tree.Find(segment); }
            if (node == null) throw new Exception("Unable to find segment in SweepLine tree");
            var prevNode = node; var nextNode = node;
            Segment prevSeg = null; bool prevFound = false;
            while (!prevFound)
            {
                prevNode = tree.Prev(prevNode);
                if (prevNode == null) { prevSeg = null; prevFound = true; }
                else if (prevNode.key.consumedBy == null) { prevSeg = prevNode.key; prevFound = true; }
            }
            Segment nextSeg = null; bool nextFound = false;
            while (!nextFound)
            {
                nextNode = tree.Next(nextNode);
                if (nextNode == null) { nextSeg = null; nextFound = true; }
                else if (nextNode.key.consumedBy == null) { nextSeg = nextNode.key; nextFound = true; }
            }
            if (evt.isLeft)
            {
                Pt prevMySplitter = null;
                if (prevSeg != null)
                {
                    var inter = prevSeg.GetIntersection(segment);
                    if (inter != null)
                    {
                        if (!segment.IsAnEndpoint(inter)) prevMySplitter = inter;
                        if (!prevSeg.IsAnEndpoint(inter)) newEvents.AddRange(SplitSafely(prevSeg, inter));
                    }
                }
                Pt nextMySplitter = null;
                if (nextSeg != null)
                {
                    var inter = nextSeg.GetIntersection(segment);
                    if (inter != null)
                    {
                        if (!segment.IsAnEndpoint(inter)) nextMySplitter = inter;
                        if (!nextSeg.IsAnEndpoint(inter)) newEvents.AddRange(SplitSafely(nextSeg, inter));
                    }
                }
                if (prevMySplitter != null || nextMySplitter != null)
                {
                    Pt mySplitter;
                    if (prevMySplitter == null) mySplitter = nextMySplitter;
                    else if (nextMySplitter == null) mySplitter = prevMySplitter;
                    else mySplitter = Geom.ComparePoints(prevMySplitter, nextMySplitter) <= 0 ? prevMySplitter : nextMySplitter;
                    queue.Remove(segment.rightSE);
                    newEvents.Add(segment.rightSE);
                    newEvents.AddRange(segment.Split(mySplitter));
                }
                if (newEvents.Count > 0)
                {
                    tree.Remove(segment);
                    newEvents.Add(evt);
                }
                else
                {
                    segments.Add(segment);
                    segment.prev = prevSeg;
                }
            }
            else
            {
                // event.isRight
                if (prevSeg != null && nextSeg != null)
                {
                    var inter = prevSeg.GetIntersection(nextSeg);
                    if (inter != null)
                    {
                        if (!prevSeg.IsAnEndpoint(inter)) newEvents.AddRange(SplitSafely(prevSeg, inter));
                        if (!nextSeg.IsAnEndpoint(inter)) newEvents.AddRange(SplitSafely(nextSeg, inter));
                    }
                }
                tree.Remove(segment);
            }
            return newEvents;
        }

        List<SweepEvent> SplitSafely(Segment seg, Pt pt)
        {
            tree.Remove(seg);
            var rightSE = seg.rightSE;
            queue.Remove(rightSE);
            var newEvents = seg.Split(pt);
            newEvents.Add(rightSE);
            if (seg.consumedBy == null) tree.Add(seg, seg);
            return newEvents;
        }
    }

    // ---- operation -----------------------------------------------------------
    public sealed class Operation
    {
        const int MAX_QUEUE = 1000000;
        const int MAX_SEGMENTS = 1000000;

        public List<List<List<Vec2>>> Run(List<List<List<Pt>>> geom)
        {
            PolygonClipping.ResetRounder();
            var mp = new MultiPolyIn(geom, true);
            return RunCore(new List<MultiPolyIn> { mp });
        }

        // 差集：A(subject) - B(clipping)。两个 MultiPoly 分开构造，isSubject 区分归属，
        // IsInResult() 在 DifferenceMode 下据此判定 "在A内且不在B内"。
        public List<List<List<Vec2>>> RunDifference(List<List<List<Pt>>> subject, List<List<List<Pt>>> clipping)
        {
            PolygonClipping.ResetRounder();
            var mps = new List<MultiPolyIn>();
            if (subject != null && subject.Count > 0) mps.Add(new MultiPolyIn(subject, true));
            if (clipping != null && clipping.Count > 0) mps.Add(new MultiPolyIn(clipping, false));
            return RunCore(mps);
        }

        List<List<List<Vec2>>> RunCore(List<MultiPolyIn> polys)
        {
            var queue = new SplayTree<SweepEvent, SweepEvent>(SweepEvent.Compare);
            foreach (var mp in polys)
                foreach (var e in mp.GetSweepEvents()) queue.Insert(e, e);
            var sweepLine = new SweepLine(queue);
            int prevSize = queue.size;
            // JS: node = queue.pop(); while (node) { process; insert new; node = queue.pop(); }
            // queue.Pop() decrements size; a valid node existed iff size decreased.
            var popped = queue.Pop();
            SweepEvent evt = popped.data;
            int guard = 0;
            while (evt != null)
            {
                if (queue.size == prevSize) throw new Exception("Unable to pop sweep event from queue");
                if (queue.size > MAX_QUEUE) throw new Exception("Queue too big");
                if (sweepLine.segments.Count > MAX_SEGMENTS) throw new Exception("Too many sweep segments");
                var newEvents = sweepLine.Process(evt);
                foreach (var ne in newEvents) if (ne.consumedBy == null) queue.Insert(ne, ne);
                prevSize = queue.size;
                popped = queue.Pop();
                evt = popped.data;
                if (++guard > MAX_QUEUE) throw new Exception("Guard: too many iterations");
            }
            PolygonClipping.ResetRounder();
            var ringsOut = RingOut.Factory(sweepLine.segments);
            return new MultiPolyOut(ringsOut).GetGeom();
        }
    }
}
