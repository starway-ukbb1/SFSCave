// Robust orientation predicate — port of robust-predicates v3.0.2 (MIT) orient2d.
// Adaptive exact-ish floating point: two-term expansion with error bounds, avoids
// intersection ordering errors that pure double arithmetic produces. Zero dependencies.
using System;

namespace CaveGeom
{
    public static class RobustPredicates
    {
        const double epsilon = 1.1102230246251565e-16;
        const double splitter = 134217729;
        const double resulterrbound = (3 + 8 * epsilon) * epsilon;
        const double ccwerrboundA = (3 + 16 * epsilon) * epsilon;
        const double ccwerrboundB = (2 + 12 * epsilon) * epsilon;
        const double ccwerrboundC = (9 + 64 * epsilon) * epsilon * epsilon;

        static double Estimate(double[] e, int elen)
        {
            double Q = e[0];
            for (int i = 1; i < elen; i++) Q += e[i];
            return Q;
        }

        // fast_expansion_sum_zeroelim: h = e (0..elen) + f (0..flen), returns used length
        static int Sum(double[] e, int elen, double[] f, int flen, double[] h)
        {
            double Q, Qnew, hh, bvirt;
            double enow = e[0], fnow = f[0];
            int eindex = 0, findex = 0, hindex = 0;
            if ((fnow > enow) == (fnow > -enow)) { Q = enow; enow = e[++eindex]; }
            else { Q = fnow; fnow = f[++findex]; }
            if (eindex < elen && findex < flen)
            {
                if ((fnow > enow) == (fnow > -enow)) { Qnew = enow + Q; hh = Q - (Qnew - enow); enow = e[++eindex]; }
                else { Qnew = fnow + Q; hh = Q - (Qnew - fnow); fnow = f[++findex]; }
                Q = Qnew;
                if (hh != 0) h[hindex++] = hh;
                while (eindex < elen && findex < flen)
                {
                    if ((fnow > enow) == (fnow > -enow)) { Qnew = Q + enow; bvirt = Qnew - Q; hh = Q - (Qnew - bvirt) + (enow - bvirt); enow = e[++eindex]; }
                    else { Qnew = Q + fnow; bvirt = Qnew - Q; hh = Q - (Qnew - bvirt) + (fnow - bvirt); fnow = f[++findex]; }
                    Q = Qnew;
                    if (hh != 0) h[hindex++] = hh;
                }
            }
            while (eindex < elen)
            {
                Qnew = Q + enow; bvirt = Qnew - Q; hh = Q - (Qnew - bvirt) + (enow - bvirt); enow = e[++eindex];
                Q = Qnew;
                if (hh != 0) h[hindex++] = hh;
            }
            while (findex < flen)
            {
                Qnew = Q + fnow; bvirt = Qnew - Q; hh = Q - (Qnew - bvirt) + (fnow - bvirt); fnow = f[++findex];
                Q = Qnew;
                if (hh != 0) h[hindex++] = hh;
            }
            if (Q != 0 || hindex == 0) h[hindex++] = Q;
            return hindex;
        }

        static double Orient2dAdapt(double ax, double ay, double bx, double by, double cx, double cy, double detsum)
        {
            double acxtail, acytail, bcxtail, bcytail;
            double bvirt, c, ahi, alo, bhi, blo, _i, _j, _0, s1, s0, t1, t0, u3;

            double acx = ax - cx, bcx = bx - cx, acy = ay - cy, bcy = by - cy;

            var B = new double[4];
            s1 = acx * bcy;
            c = splitter * acx; ahi = c - (c - acx); alo = acx - ahi;
            c = splitter * bcy; bhi = c - (c - bcy); blo = bcy - bhi;
            s0 = alo * blo - (s1 - ahi * bhi - alo * bhi - ahi * blo);
            t1 = acy * bcx;
            c = splitter * acy; ahi = c - (c - acy); alo = acy - ahi;
            c = splitter * bcx; bhi = c - (c - bcx); blo = bcx - bhi;
            t0 = alo * blo - (t1 - ahi * bhi - alo * bhi - ahi * blo);
            _i = s0 - t0; bvirt = s0 - _i; B[0] = s0 - (_i + bvirt) + (bvirt - t0);
            _j = s1 + _i; bvirt = _j - s1; _0 = s1 - (_j - bvirt) + (_i - bvirt);
            _i = _0 - t1; bvirt = _0 - _i; B[1] = _0 - (_i + bvirt) + (bvirt - t1);
            u3 = _j + _i; bvirt = u3 - _j; B[2] = _j - (u3 - bvirt) + (_i - bvirt);
            B[3] = u3;

            double det = Estimate(B, 4);
            double errbound = ccwerrboundB * detsum;
            if (det >= errbound || -det >= errbound) return det;

            bvirt = ax - acx; acxtail = ax - (acx + bvirt) + (bvirt - cx);
            bvirt = bx - bcx; bcxtail = bx - (bcx + bvirt) + (bvirt - cx);
            bvirt = ay - acy; acytail = ay - (acy + bvirt) + (bvirt - cy);
            bvirt = by - bcy; bcytail = by - (bcy + bvirt) + (bvirt - cy);

            if (acxtail == 0 && acytail == 0 && bcxtail == 0 && bcytail == 0) return det;

            errbound = ccwerrboundC * detsum + resulterrbound * Math.Abs(det);
            det += (acx * bcytail + bcy * acxtail) - (acy * bcxtail + bcx * acytail);
            if (det >= errbound || -det >= errbound) return det;

            var u = new double[4];
            var C1 = new double[8]; var C2 = new double[12]; var D = new double[16];

            s1 = acxtail * bcy;
            c = splitter * acxtail; ahi = c - (c - acxtail); alo = acxtail - ahi;
            c = splitter * bcy; bhi = c - (c - bcy); blo = bcy - bhi;
            s0 = alo * blo - (s1 - ahi * bhi - alo * bhi - ahi * blo);
            t1 = acytail * bcx;
            c = splitter * acytail; ahi = c - (c - acytail); alo = acytail - ahi;
            c = splitter * bcx; bhi = c - (c - bcx); blo = bcx - bhi;
            t0 = alo * blo - (t1 - ahi * bhi - alo * bhi - ahi * blo);
            _i = s0 - t0; bvirt = s0 - _i; u[0] = s0 - (_i + bvirt) + (bvirt - t0);
            _j = s1 + _i; bvirt = _j - s1; _0 = s1 - (_j - bvirt) + (_i - bvirt);
            _i = _0 - t1; bvirt = _0 - _i; u[1] = _0 - (_i + bvirt) + (bvirt - t1);
            u3 = _j + _i; bvirt = u3 - _j; u[2] = _j - (u3 - bvirt) + (_i - bvirt);
            u[3] = u3;
            int C1len = Sum(B, 4, u, 4, C1);

            s1 = acx * bcytail;
            c = splitter * acx; ahi = c - (c - acx); alo = acx - ahi;
            c = splitter * bcytail; bhi = c - (c - bcytail); blo = bcytail - bhi;
            s0 = alo * blo - (s1 - ahi * bhi - alo * bhi - ahi * blo);
            t1 = acy * bcxtail;
            c = splitter * acy; ahi = c - (c - acy); alo = acy - ahi;
            c = splitter * bcxtail; bhi = c - (c - bcxtail); blo = bcxtail - bhi;
            t0 = alo * blo - (t1 - ahi * bhi - alo * bhi - ahi * blo);
            _i = s0 - t0; bvirt = s0 - _i; u[0] = s0 - (_i + bvirt) + (bvirt - t0);
            _j = s1 + _i; bvirt = _j - s1; _0 = s1 - (_j - bvirt) + (_i - bvirt);
            _i = _0 - t1; bvirt = _0 - _i; u[1] = _0 - (_i + bvirt) + (bvirt - t1);
            u3 = _j + _i; bvirt = u3 - _j; u[2] = _j - (u3 - bvirt) + (_i - bvirt);
            u[3] = u3;
            int C2len = Sum(C1, C1len, u, 4, C2);

            s1 = acxtail * bcytail;
            c = splitter * acxtail; ahi = c - (c - acxtail); alo = acxtail - ahi;
            c = splitter * bcytail; bhi = c - (c - bcytail); blo = bcytail - bhi;
            s0 = alo * blo - (s1 - ahi * bhi - alo * bhi - ahi * blo);
            t1 = acytail * bcxtail;
            c = splitter * acytail; ahi = c - (c - acytail); alo = acytail - ahi;
            c = splitter * bcxtail; bhi = c - (c - bcxtail); blo = bcxtail - bhi;
            t0 = alo * blo - (t1 - ahi * bhi - alo * bhi - ahi * blo);
            _i = s0 - t0; bvirt = s0 - _i; u[0] = s0 - (_i + bvirt) + (bvirt - t0);
            _j = s1 + _i; bvirt = _j - s1; _0 = s1 - (_j - bvirt) + (_i - bvirt);
            _i = _0 - t1; bvirt = _0 - _i; u[1] = _0 - (_i + bvirt) + (bvirt - t1);
            u3 = _j + _i; bvirt = u3 - _j; u[2] = _j - (u3 - bvirt) + (_i - bvirt);
            u[3] = u3;
            int Dlen = Sum(C2, C2len, u, 4, D);

            return D[Dlen - 1];
        }

        // Returns sign of (b-a) x (c-a): >0 ccw, <0 cw, 0 collinear.
        // Matches robust-predicates orient2d(ax,ay,bx,by,cx,cy) exactly.
        public static double Orient2d(double ax, double ay, double bx, double by, double cx, double cy)
        {
            double detleft = (ay - cy) * (bx - cx);
            double detright = (ax - cx) * (by - cy);
            double det = detleft - detright;
            double detsum = Math.Abs(detleft + detright);
            if (Math.Abs(det) >= ccwerrboundA * detsum) return det;
            return -Orient2dAdapt(ax, ay, bx, by, cx, cy, detsum);
        }
    }
}
