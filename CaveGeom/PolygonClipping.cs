// Polygon boolean operations — port of polygon-clipping v0.15.7 (MIT), Martinez-Rueda-Feito sweep line.
// Only the UNION path is required by the cave wall envelope; other ops are stubbed out.
// Zero NuGet dependencies. Uses RobustPredicates.Orient2d + SplayTree.
using System;
using System.Collections.Generic;

namespace CaveGeom
{
    // ---- geometry base types -------------------------------------------------
    public struct Vec2
    {
        public double x, y;
        public Vec2(double x, double y) { this.x = x; this.y = y; }
        public static Vec2 operator +(Vec2 a, Vec2 b) { return new Vec2(a.x + b.x, a.y + b.y); }
        public static Vec2 operator -(Vec2 a, Vec2 b) { return new Vec2(a.x - b.x, a.y - b.y); }
        public static Vec2 operator *(Vec2 a, double s) { return new Vec2(a.x * s, a.y * s); }
        public double Length { get { return Math.Sqrt(x * x + y * y); } }
    }

    // A point in the algorithm. `events` is shared by reference when points are linked.
    public sealed class Pt
    {
        public double x, y;
        public List<SweepEvent> events;
        public Pt(double x, double y) { this.x = x; this.y = y; events = new List<SweepEvent>(); }
    }

    public sealed class Bbox
    {
        public double llx, lly, urx, ury;
    }

    // ---- helpers -------------------------------------------------------------
    static class Geom
    {
        public const double epsilon = 2.220446049250313e-16; // Number.EPSILON (JS double)
        static readonly double EPSILON_SQ = epsilon * epsilon;

        public static bool IsInBbox(Bbox b, Pt p) { return b.llx <= p.x && p.x <= b.urx && b.lly <= p.y && p.y <= b.ury; }

        public static Bbox GetBboxOverlap(Bbox b1, Bbox b2)
        {
            if (b2.urx < b1.llx || b1.urx < b2.llx || b2.ury < b1.lly || b1.ury < b2.lly) return null;
            double lowerX = b1.llx < b2.llx ? b2.llx : b1.llx;
            double upperX = b1.urx < b2.urx ? b1.urx : b2.urx;
            double lowerY = b1.lly < b2.lly ? b2.lly : b1.lly;
            double upperY = b1.ury < b2.ury ? b1.ury : b2.ury;
            return new Bbox { llx = lowerX, lly = lowerY, urx = upperX, ury = upperY };
        }

        // FLP comparator used by coordinate rounder
        public static int Cmp(double a, double b)
        {
            if (-epsilon < a && a < epsilon) { if (-epsilon < b && b < epsilon) return 0; }
            double ab = a - b;
            if (ab * ab < EPSILON_SQ * a * b) return 0;
            return a < b ? -1 : 1;
        }

        public static double CrossProduct(Vec2 a, Vec2 b) { return a.x * b.y - a.y * b.x; }
        public static double DotProduct(Vec2 a, Vec2 b) { return a.x * b.x + a.y * b.y; }

        // orient2d -> compareVectorAngles: res>0 => -1, res<0 => 1
        public static int CompareVectorAngles(Pt basePt, Pt e1, Pt e2)
        {
            double res = RobustPredicates.Orient2d(basePt.x, basePt.y, e1.x, e1.y, e2.x, e2.y);
            if (res > 0) return -1;
            if (res < 0) return 1;
            return 0;
        }

        public static double SineOfAngle(Pt shared, Pt b, Pt a)
        {
            double vx = a.x - shared.x, vy = a.y - shared.y;
            double bx = b.x - shared.x, by = b.y - shared.y;
            return (vx * by - vy * bx) / Math.Sqrt(vx * vx + vy * vy) / Math.Sqrt(bx * bx + by * by);
        }
        public static double CosineOfAngle(Pt shared, Pt b, Pt a)
        {
            double vx = a.x - shared.x, vy = a.y - shared.y;
            double bx = b.x - shared.x, by = b.y - shared.y;
            return (vx * bx + vy * by) / Math.Sqrt(vx * vx + vy * vy) / Math.Sqrt(bx * bx + by * by);
        }

        static Pt HorizontalIntersection(Pt p, Vec2 v, double y)
        {
            if (v.y == 0) return null;
            return new Pt(p.x + v.x / v.y * (y - p.y), y);
        }
        static Pt VerticalIntersection(Pt p, Vec2 v, double x)
        {
            if (v.x == 0) return null;
            return new Pt(x, p.y + v.y / v.x * (x - p.x));
        }

        // Intersection of two infinite lines (pt + v). Returns null if parallel.
        public static Pt LineIntersection(Pt pt1, Vec2 v1, Pt pt2, Vec2 v2)
        {
            if (v1.x == 0) return VerticalIntersection(pt2, v2, pt1.x);
            if (v2.x == 0) return VerticalIntersection(pt1, v1, pt2.x);
            if (v1.y == 0) return HorizontalIntersection(pt2, v2, pt1.y);
            if (v2.y == 0) return HorizontalIntersection(pt1, v1, pt2.y);
            double kross = CrossProduct(v1, v2);
            if (kross == 0) return null;
            Vec2 ve = new Vec2(pt2.x - pt1.x, pt2.y - pt1.y);
            double d1 = CrossProduct(ve, v1) / kross;
            double d2 = CrossProduct(ve, v2) / kross;
            double x1 = pt1.x + d2 * v1.x, x2 = pt2.x + d1 * v2.x;
            double y1 = pt1.y + d2 * v1.y, y2 = pt2.y + d1 * v2.y;
            return new Pt((x1 + x2) / 2, (y1 + y2) / 2);
        }

        public static int ComparePoints(Pt a, Pt b)
        {
            if (a.x < b.x) return -1;
            if (a.x > b.x) return 1;
            if (a.y < b.y) return -1;
            if (a.y > b.y) return 1;
            return 0;
        }
    }

    // coordinate rounder — snaps near-duplicate coords to first-seen value
    sealed class CoordRounder
    {
        readonly SplayTree<double, double> tree = new SplayTree<double, double>((a, b) => Geom.Cmp(a, b));
        public CoordRounder() { Round(0); }
        public double Round(double coord)
        {
            var node = tree.Add(coord, 0);
            var prev = tree.Prev(node);
            if (prev != null && Geom.Cmp(node.key, prev.key) == 0) { tree.Remove(coord); return prev.key; }
            var next = tree.Next(node);
            if (next != null && Geom.Cmp(node.key, next.key) == 0) { tree.Remove(coord); return next.key; }
            return coord;
        }
    }
    sealed class PtRounder
    {
        CoordRounder xr, yr;
        public PtRounder() { Reset(); }
        public void Reset() { xr = new CoordRounder(); yr = new CoordRounder(); }
        public Pt Round(double x, double y) { return new Pt(xr.Round(x), yr.Round(y)); }
    }

    // ---- SweepEvent ----------------------------------------------------------
    public sealed class SweepEvent
    {
        public Pt point;
        public bool isLeft;
        public Segment segment;
        public SweepEvent otherSE;
        public SweepEvent consumedBy;
        public bool ringOutSet; // stands in for segment.ringOut check via segment

        public SweepEvent(Pt point, bool isLeft)
        {
            point.events.Add(this);
            this.point = point;
            this.isLeft = isLeft;
        }

        public static int Compare(SweepEvent a, SweepEvent b)
        {
            int ptCmp = Geom.ComparePoints(a.point, b.point);
            if (ptCmp != 0) return ptCmp;
            if (!ReferenceEquals(a.point, b.point)) a.Link(b);
            if (a.isLeft != b.isLeft) return a.isLeft ? 1 : -1;
            return Segment.Compare(a.segment, b.segment);
        }

        public void Link(SweepEvent other)
        {
            if (ReferenceEquals(other.point, point)) throw new Exception("Tried to link already linked events");
            var otherEvents = other.point.events;
            for (int i = 0; i < otherEvents.Count; i++) { var evt = otherEvents[i]; point.events.Add(evt); evt.point = point; }
            CheckForConsuming();
        }

        public void CheckForConsuming()
        {
            int num = point.events.Count;
            for (int i = 0; i < num; i++)
            {
                var e1 = point.events[i];
                if (e1.segment.consumedBy != null) continue;
                for (int j = i + 1; j < num; j++)
                {
                    var e2 = point.events[j];
                    if (e2.consumedBy != null) continue;
                    if (!ReferenceEquals(e1.otherSE.point.events, e2.otherSE.point.events)) continue;
                    e1.segment.Consume(e2.segment);
                }
            }
        }

        public List<SweepEvent> GetAvailableLinkedEvents()
        {
            var events = new List<SweepEvent>();
            for (int i = 0; i < point.events.Count; i++)
            {
                var evt = point.events[i];
                if (!ReferenceEquals(evt, this) && evt.segment.ringOut == null && evt.segment.IsInResult()) events.Add(evt);
            }
            return events;
        }

        public Comparison<SweepEvent> GetLeftmostComparator(SweepEvent baseEvent)
        {
            var cache = new Dictionary<SweepEvent, KeyValuePair<double, double>>();
            Action<SweepEvent> fill = linked =>
            {
                var next = linked.otherSE;
                cache[linked] = new KeyValuePair<double, double>(
                    Geom.SineOfAngle(point, baseEvent.point, next.point),
                    Geom.CosineOfAngle(point, baseEvent.point, next.point));
            };
            return (a, b) =>
            {
                if (!cache.ContainsKey(a)) fill(a);
                if (!cache.ContainsKey(b)) fill(b);
                var ca = cache[a]; var cb = cache[b];
                double asine = ca.Key, acosine = ca.Value, bsine = cb.Key, bcosine = cb.Value;
                if (asine >= 0 && bsine >= 0) { if (acosine < bcosine) return 1; if (acosine > bcosine) return -1; return 0; }
                if (asine < 0 && bsine < 0) { if (acosine < bcosine) return -1; if (acosine > bcosine) return 1; return 0; }
                if (bsine < asine) return -1;
                if (bsine > asine) return 1;
                return 0;
            };
        }
    }

    // ---- Segment -------------------------------------------------------------
    public sealed class Segment
    {
        static int segmentId = 0;
        public int id;
        public SweepEvent leftSE, rightSE;
        public List<RingIn> rings;
        public List<int> windings;
        public RingOut ringOut;
        public Segment consumedBy;
        public Segment prev;
        bool _isInResultSet; bool _isInResultVal;

        public static int Compare(Segment a, Segment b)
        {
            double alx = a.leftSE.point.x, blx = b.leftSE.point.x;
            double arx = a.rightSE.point.x, brx = b.rightSE.point.x;
            if (brx < alx) return 1;
            if (arx < blx) return -1;
            double aly = a.leftSE.point.y, bly = b.leftSE.point.y;
            double ary = a.rightSE.point.y, bry = b.rightSE.point.y;
            // left endpoint of B is more right
            if (alx < blx)
            {
                if (bly < aly && bly < ary) return 1;
                if (bly > aly && bly > ary) return -1;
                int aCmpBLeft = a.ComparePoint(b.leftSE.point);
                if (aCmpBLeft < 0) return 1;
                if (aCmpBLeft > 0) return -1;
                int bCmpARight = b.ComparePoint(a.rightSE.point);
                if (bCmpARight != 0) return bCmpARight;
                return -1;
            }
            // left endpoint of A is more right
            if (alx > blx)
            {
                if (aly < bly && aly < bry) return -1;
                if (aly > bly && aly > bry) return 1;
                int bCmpALeft = b.ComparePoint(a.leftSE.point);
                if (bCmpALeft != 0) return bCmpALeft;
                int aCmpBRight = a.ComparePoint(b.rightSE.point);
                if (aCmpBRight < 0) return 1;
                if (aCmpBRight > 0) return -1;
                return 1;
            }
            // alx === blx: lower left endpoint first
            if (aly < bly) return -1;
            if (aly > bly) return 1;
            if (arx < brx) { int bCmpARight = b.ComparePoint(a.rightSE.point); if (bCmpARight != 0) return bCmpARight; }
            if (arx > brx) { int aCmpBRight = a.ComparePoint(b.rightSE.point); if (aCmpBRight < 0) return 1; if (aCmpBRight > 0) return -1; }
            if (arx != brx)
            {
                double ay = ary - aly, ax = arx - alx, by = bry - bly, bx = brx - blx;
                if (ay > ax && by < bx) return 1;
                if (ay < ax && by > bx) return -1;
            }
            if (arx > brx) return 1;
            if (arx < brx) return -1;
            if (ary < bry) return -1;
            if (ary > bry) return 1;
            if (a.id < b.id) return -1;
            if (a.id > b.id) return 1;
            return 0;
        }

        public Segment(SweepEvent leftSE, SweepEvent rightSE, List<RingIn> rings, List<int> windings)
        {
            this.id = ++segmentId;
            this.leftSE = leftSE; leftSE.segment = this; leftSE.otherSE = rightSE;
            this.rightSE = rightSE; rightSE.segment = this; rightSE.otherSE = leftSE;
            this.rings = rings; this.windings = windings;
        }

        public static Segment FromRing(Pt p1, Pt p2, RingIn ring)
        {
            Pt left, right; int winding;
            int cmp = Geom.ComparePoints(p1, p2);
            if (cmp < 0) { left = p1; right = p2; winding = 1; }
            else if (cmp > 0) { left = p2; right = p1; winding = -1; }
            else throw new Exception("Tried to create degenerate segment");
            return new Segment(new SweepEvent(left, true), new SweepEvent(right, false),
                new List<RingIn> { ring }, new List<int> { winding });
        }

        public void ReplaceRightSE(SweepEvent newRightSE)
        {
            rightSE = newRightSE; newRightSE.segment = this; newRightSE.otherSE = leftSE; leftSE.otherSE = newRightSE;
        }

        public Bbox Bbox()
        {
            double y1 = leftSE.point.y, y2 = rightSE.point.y;
            return new Bbox { llx = leftSE.point.x, lly = y1 < y2 ? y1 : y2, urx = rightSE.point.x, ury = y1 > y2 ? y1 : y2 };
        }
        public Vec2 Vector() { return new Vec2(rightSE.point.x - leftSE.point.x, rightSE.point.y - leftSE.point.y); }
        public bool IsAnEndpoint(Pt p)
        {
            return (p.x == leftSE.point.x && p.y == leftSE.point.y) || (p.x == rightSE.point.x && p.y == rightSE.point.y);
        }

        // 1 = above/left, 0 = collinear, -1 = below/right
        public int ComparePoint(Pt point)
        {
            if (IsAnEndpoint(point)) return 0;
            var lPt = leftSE.point; var rPt = rightSE.point; var v = Vector();
            if (lPt.x == rPt.x) { if (point.x == lPt.x) return 0; return point.x < lPt.x ? 1 : -1; }
            double yDist = (point.y - lPt.y) / v.y;
            double xFromYDist = lPt.x + yDist * v.x;
            if (point.x == xFromYDist) return 0;
            double xDist = (point.x - lPt.x) / v.x;
            double yFromXDist = lPt.y + xDist * v.y;
            if (point.y == yFromXDist) return 0;
            return point.y < yFromXDist ? -1 : 1;
        }

        public Pt GetIntersection(Segment other)
        {
            var tBbox = Bbox(); var oBbox = other.Bbox();
            var overlap = Geom.GetBboxOverlap(tBbox, oBbox);
            if (overlap == null) return null;
            var tlp = leftSE.point; var trp = rightSE.point; var olp = other.leftSE.point; var orp = other.rightSE.point;
            bool touchesOtherLSE = Geom.IsInBbox(tBbox, olp) && ComparePoint(olp) == 0;
            bool touchesThisLSE = Geom.IsInBbox(oBbox, tlp) && other.ComparePoint(tlp) == 0;
            bool touchesOtherRSE = Geom.IsInBbox(tBbox, orp) && ComparePoint(orp) == 0;
            bool touchesThisRSE = Geom.IsInBbox(oBbox, trp) && other.ComparePoint(trp) == 0;
            if (touchesThisLSE && touchesOtherLSE)
            {
                if (touchesThisRSE && !touchesOtherRSE) return trp;
                if (!touchesThisRSE && touchesOtherRSE) return orp;
                return null;
            }
            if (touchesThisLSE)
            {
                if (touchesOtherRSE && tlp.x == orp.x && tlp.y == orp.y) return null;
                return tlp;
            }
            if (touchesOtherLSE)
            {
                if (touchesThisRSE && trp.x == olp.x && trp.y == olp.y) return null;
                return olp;
            }
            if (touchesThisRSE && touchesOtherRSE) return null;
            if (touchesThisRSE) return trp;
            if (touchesOtherRSE) return orp;
            var pt = Geom.LineIntersection(tlp, Vector(), olp, other.Vector());
            if (pt == null) return null;
            if (!Geom.IsInBbox(overlap, pt)) return null;
            return PolygonClipping.RoundPoint(pt.x, pt.y);
        }

        public List<SweepEvent> Split(Pt point)
        {
            var newEvents = new List<SweepEvent>();
            bool alreadyLinked = point.events.Count > 0;
            var newLeftSE = new SweepEvent(point, true);
            var newRightSE = new SweepEvent(point, false);
            var oldRightSE = rightSE;
            ReplaceRightSE(newRightSE);
            newEvents.Add(newRightSE); newEvents.Add(newLeftSE);
            var newSeg = new Segment(newLeftSE, oldRightSE, new List<RingIn>(rings), new List<int>(windings));
            if (Geom.ComparePoints(newSeg.leftSE.point, newSeg.rightSE.point) > 0) newSeg.SwapEvents();
            if (Geom.ComparePoints(leftSE.point, rightSE.point) > 0) SwapEvents();
            if (alreadyLinked) { newLeftSE.CheckForConsuming(); newRightSE.CheckForConsuming(); }
            return newEvents;
        }

        public void SwapEvents()
        {
            var tmp = rightSE; rightSE = leftSE; leftSE = tmp;
            leftSE.isLeft = true; rightSE.isLeft = false;
            for (int i = 0; i < windings.Count; i++) windings[i] *= -1;
        }

        public void Consume(Segment other)
        {
            var consumer = this; var consumee = other;
            while (consumer.consumedBy != null) consumer = consumer.consumedBy;
            while (consumee.consumedBy != null) consumee = consumee.consumedBy;
            int cmp = Segment.Compare(consumer, consumee);
            if (cmp == 0) return;
            if (cmp > 0) { var tmp = consumer; consumer = consumee; consumee = tmp; }
            if (consumer.prev == consumee) { var tmp = consumer; consumer = consumee; consumee = tmp; }
            for (int i = 0; i < consumee.rings.Count; i++)
            {
                var ring = consumee.rings[i]; int winding = consumee.windings[i];
                int index = consumer.rings.IndexOf(ring);
                if (index == -1) { consumer.rings.Add(ring); consumer.windings.Add(winding); }
                else consumer.windings[index] += winding;
            }
            consumee.rings = null; consumee.windings = null; consumee.consumedBy = consumer;
            consumee.leftSE.consumedBy = consumer.leftSE; consumee.rightSE.consumedBy = consumer.rightSE;
        }

        public Segment PrevInResult()
        {
            if (_prevInResultSet) return _prevInResult;
            if (prev == null) { _prevInResult = null; _prevInResultSet = true; }
            else if (prev.IsInResult()) { _prevInResult = prev; _prevInResultSet = true; }
            else { _prevInResult = prev.PrevInResult(); _prevInResultSet = true; }
            return _prevInResult;
        }
        Segment _prevInResult; bool _prevInResultSet;

        State BeforeState()
        {
            if (_beforeStateSet) return _beforeState;
            if (prev == null) _beforeState = new State();
            else { var seg = prev.consumedBy ?? prev; _beforeState = seg.AfterState(); }
            _beforeStateSet = true;
            return _beforeState;
        }
        State _beforeState; bool _beforeStateSet;

        State AfterState()
        {
            if (_afterStateSet) return _afterState;
            var before = BeforeState();
            var ringsAfter = new List<RingIn>(before.rings);
            var windingsAfter = new List<int>(before.windings);
            var mpsAfter = new List<MultiPolyIn>();
            for (int i = 0; i < rings.Count; i++)
            {
                var ring = rings[i]; int winding = windings[i];
                int index = ringsAfter.IndexOf(ring);
                if (index == -1) { ringsAfter.Add(ring); windingsAfter.Add(winding); }
                else windingsAfter[index] += winding;
            }
            var polysAfter = new List<PolyIn>(); var polysExclude = new List<PolyIn>();
            for (int i = 0; i < ringsAfter.Count; i++)
            {
                if (windingsAfter[i] == 0) continue; // non-zero rule
                var ring = ringsAfter[i]; var poly = ring.poly;
                if (polysExclude.Contains(poly)) continue;
                if (ring.isExterior) polysAfter.Add(poly);
                else
                {
                    if (!polysExclude.Contains(poly)) polysExclude.Add(poly);
                    int index = polysAfter.IndexOf(ring.poly);
                    if (index != -1) polysAfter.RemoveAt(index);
                }
            }
            for (int i = 0; i < polysAfter.Count; i++) { var mp = polysAfter[i].multiPoly; if (!mpsAfter.Contains(mp)) mpsAfter.Add(mp); }
            _afterState = new State { rings = ringsAfter, windings = windingsAfter, multiPolys = mpsAfter };
            _afterStateSet = true;
            return _afterState;
        }
        State _afterState; bool _afterStateSet;

        public bool IsInResult()
        {
            if (consumedBy != null) return false;
            if (_isInResultSet) return _isInResultVal;
            var mpsBefore = BeforeState().multiPolys; var mpsAfter = AfterState().multiPolys;
            if (PolygonClipping.DifferenceMode)
            {
                // A - B: fill predicate = (inside subject A) AND (outside clipping B).
                // Edge is on result boundary iff predicate differs across it.
                bool Fill(List<MultiPolyIn> mps)
                {
                    bool inA = false, inB = false;
                    for (int i = 0; i < mps.Count; i++)
                    {
                        if (mps[i].isSubject) inA = true; else inB = true;
                    }
                    return inA && !inB;
                }
                _isInResultVal = Fill(mpsBefore) != Fill(mpsAfter);
            }
            else
            {
                // union only: included iff exactly one side has zero polygons
                bool noBefores = mpsBefore.Count == 0, noAfters = mpsAfter.Count == 0;
                _isInResultVal = noBefores != noAfters;
            }
            _isInResultSet = true;
            return _isInResultVal;
        }

        sealed class State
        {
            public List<RingIn> rings = new List<RingIn>();
            public List<int> windings = new List<int>();
            public List<MultiPolyIn> multiPolys = new List<MultiPolyIn>();
        }
    }
}
