using System;
using System.Collections.Generic;
using CaveGeom;
using SFS.WorldBase;
using SFS.World.Terrain;
using UnityEngine;

namespace SFSCave
{
    // Terrain is a fan centred on vertex zero. Split only wedges that contain
    // wall edges; between successive ray events the order of disjoint walls is fixed.
    internal static class CaveCutaway
    {
        const double Tau=2*Math.PI;
        struct Edge
        {
            public double lo,hi,x,y,dx,dy,cross;
            public double At(double a)
            {
                double den=Math.Cos(a)*dy-Math.Sin(a)*dx;
                return Math.Abs(den)<1e-12?Math.Sqrt(x*x+y*y):cross/den;
            }
        }
        sealed class Cell
        {
            public Mesh mesh;
            public double start,span;
            public Vector3[] original;
            public int[] triangles;
            public Vector2[][] uv;
            public void Restore()
            {
                if(original==null) return;
                mesh.Clear(); mesh.vertices=original;
                for(int j=0;j<uv.Length;j++) if(uv[j].Length!=0) mesh.SetUVs(j,uv[j]);
                mesh.triangles=triangles; mesh.RecalculateNormals();
                original=null; uv=null; triangles=null;
            }
        }
        sealed class Body
        {
            public readonly List<Cell> cells=new List<Cell>();
            public readonly List<Edge> edges=new List<Edge>();
            public int additions;
        }
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Planet,Body> bodies=
            new System.Runtime.CompilerServices.ConditionalWeakTable<Planet,Body>();
        static double Norm(double a) => a-Tau*Math.Floor(a/Tau);
        static Body Get(Planet p)=>bodies.GetValue(p,_=>new Body());
        public static void Register(Chunk chunk,Planet p,double from,double size)
        {
            if(!p || chunk==null || !chunk.terrainMesh) return;
            var b=Get(p);
            if(++b.additions%64==0) b.cells.RemoveAll(c=>!c.mesh);
            var cell=new Cell{mesh=chunk.terrainMesh,start=Norm(from*Tau),span=size*Tau};
            b.cells.Add(cell);
            if(b.edges.Count!=0) Apply(cell,b.edges);
        }
        public static void Update(Planet p,List<Chain> walls)
        {
            var b=Get(p);
            if(walls.Count==0 && b.edges.Count==0) return;
            b.edges.Clear();
            foreach(var chain in walls)
            {
                var pts=chain.pts;
                int n=chain.closed?pts.Count:pts.Count-1;
                for(int i=0;i<n;i++)
                {
                    var a=pts[i]; var z=pts[(i+1)%pts.Count];
                    double l=Norm(Math.Atan2(a.y,a.x));
                    double h=l+Math.IEEERemainder(Math.Atan2(z.y,z.x)-l,Tau);
                    var e=new Edge{lo=Math.Min(l,h),hi=Math.Max(l,h),x=a.x,y=a.y,
                        dx=z.x-a.x,dy=z.y-a.y,cross=a.x*z.y-a.y*z.x};
                    if(e.hi-e.lo<1e-12) continue;
                    b.edges.Add(e);
                    if(e.lo<0 || e.hi>=Tau)
                    {
                        double shift=e.lo<0?Tau:-Tau;
                        e.lo+=shift;e.hi+=shift;b.edges.Add(e);
                    }
                }
            }
            b.edges.Sort((l,r)=>l.lo.CompareTo(r.lo));
            b.cells.RemoveAll(c=>!c.mesh);
            foreach(var c in b.cells)
            {
                c.Restore();
                if(b.edges.Count!=0) Apply(c,b.edges);
            }
        }
        static void Apply(Cell cell,List<Edge> edges)
        {
            double start=cell.start,end=start+cell.span;
            if(edges[0].lo>=end) return;
            List<Edge> overlap=null;
            foreach(var e in edges)
            {
                if(e.lo>=end) break;
                if(e.hi<=start) continue;
                (overlap??=new List<Edge>()).Add(e);
            }
            if(overlap==null) return;
            var m=cell.mesh;
            var src=cell.original=m.vertices;
            cell.triangles=m.triangles;
            if(src.Length<3) return;
            var dst=new List<Vector3>(src);
            var ts=new List<int>();
            cell.uv=new[]{m.uv,m.uv2,m.uv3,m.uv4,m.uv5,m.uv6};
            var channels=new List<Vector2>[6];
            for(int j=0;j<6;j++) if(cell.uv[j].Length==src.Length) channels[j]=new List<Vector2>(cell.uv[j]);
            var stops=new List<double>();
            var active=new List<Edge>();
            int first=0;
            double delta=cell.span/(src.Length-2);
            for(int i=1;i<src.Length-1;i++)
            {
                double l=start+delta*(i-1),r=l+delta;
                while(first<overlap.Count && overlap[first].hi<=l) first++;
                if(first>=overlap.Count || overlap[first].lo>=r)
                {
                    ts.Add(0);ts.Add(i+1);ts.Add(i);continue;
                }
                stops.Clear(); stops.Add(l); stops.Add(r);
                for(int j=first;j<overlap.Count && overlap[j].lo<r;j++)
                {
                    var e=overlap[j];
                    if(e.lo>l) stops.Add(e.lo);
                    if(e.hi>l && e.hi<r) stops.Add(e.hi);
                }
                stops.Sort();
                var v=src[i]; var w=src[i+1]; var o=src[0];
                double ax=(double)v.x-o.x,ay=(double)v.y-o.y,bx=(double)w.x-o.x,by=(double)w.y-o.y;
                double det=ax*by-ay*bx;
                if(Math.Abs(det)<1e-9){ts.Add(0);ts.Add(i+1);ts.Add(i);continue;}
                int Vertex(double angle,double radius)
                {
                    if(radius<=0) return 0;
                    double x=Math.Cos(angle),y=Math.Sin(angle);
                    double u=(x*by-y*bx)/det,q=(ax*y-ay*x)/det;
                    double length=Math.Min(radius,1/Math.Max(1e-15,u+q));
                    u*=length;q*=length;
                    dst.Add(new Vector3((float)(o.x+x*length),(float)(o.y+y*length),v.z));
                    for(int j=0;j<6;j++) if(channels[j]!=null)
                    {
                        var uv=cell.uv[j];
                        channels[j].Add(uv[0]*(float)(1-u-q)+uv[i]*(float)u+uv[i+1]*(float)q);
                    }
                    return dst.Count-1;
                }
                for(int s=1;s<stops.Count;s++)
                {
                    double a=stops[s-1],z=stops[s],mid=(a+z)*.5;
                    if(z-a<1e-12) continue;
                    active.Clear();
                    for(int j=first;j<overlap.Count && overlap[j].lo<mid;j++)
                        if(overlap[j].hi>mid) active.Add(overlap[j]);
                    if(active.Count>1) active.Sort((x,y)=>x.At(mid).CompareTo(y.At(mid)));
                    for(int j=0;j<=active.Count;j+=2)
                    {
                        int ll=j==0?0:Vertex(a,active[j-1].At(a));
                        int lr=j==0?0:Vertex(z,active[j-1].At(z));
                        int hl=Vertex(a,j==active.Count?double.PositiveInfinity:active[j].At(a));
                        int hr=Vertex(z,j==active.Count?double.PositiveInfinity:active[j].At(z));
                        ts.Add(ll);ts.Add(hr);ts.Add(hl);
                        if(j>0){ts.Add(ll);ts.Add(lr);ts.Add(hr);}
                    }
                }
            }
            m.Clear();
            if(dst.Count>65535) m.indexFormat=UnityEngine.Rendering.IndexFormat.UInt32;
            m.SetVertices(dst);
            for(int j=0;j<6;j++) if(channels[j]!=null) m.SetUVs(j,channels[j]);
            m.SetTriangles(ts,0); m.RecalculateNormals();
        }
    }
}
