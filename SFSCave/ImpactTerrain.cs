using System;
using System.Collections.Generic;
using CaveGeom;
using SFS.World;
using SFS.WorldBase;

namespace SFSCave
{
    // Separate from the brush/save lists. Remote bodies rebuild on first visit.
    public static class ImpactTerrain
    {
        static readonly Dictionary<Planet,List<Chain>> shapes=new Dictionary<Planet,List<Chain>>();
        public static bool Has(Planet p) => p && shapes.TryGetValue(p,out var list) && list.Count!=0;
        internal static void Include(Planet p,List<Chain> target)
        {
            if(shapes.TryGetValue(p,out var chains)) target.AddRange(chains);
        }
        public static int Cut(Planet p,double angle,double radius,double depth)
        {
            if(!p || !p.data.hasTerrain || !CaveState.enabled || !(radius>=1 && radius<=5000 && depth>=1 && depth<=5000)
                || double.IsNaN(angle) || double.IsInfinity(angle)) return 0;
            double r=p.Radius+p.GetTerrainHeightAtAngle(angle,false);
            if(!shapes.TryGetValue(p,out var list)) shapes.Add(p,list=new List<Chain>());
            if(list.Count>=128) return 0;
            return CaveBuilder.CutBowl(p,r*Math.Cos(angle),r*Math.Sin(angle),radius,depth,list,true);
        }
        // Snapshot only the chains just created by the caller. Each point is in
        // planet-local metres. Decouple rendering from collision cache lifetimes.
        public static Double2[][] Outline(Planet p,int count)
        {
            if(!shapes.TryGetValue(p,out var list) || count<=0 || count>list.Count)
                return Array.Empty<Double2[]>();
            var result=new Double2[count][];
            for(int i=0;i<count;i++)
            {
                var src=list[list.Count-count+i].pts;
                var points=new Double2[src.Count];
                for(int k=0;k<src.Count;k++) points[k]=new Double2(src[k].x,src[k].y);
                result[i]=points;
            }
            return result;
        }
        public static void Flush(Planet p)
        {
            var active=WorldView.main?WorldView.main.ViewLocation?.planet:null;
            if(p && active==p) CaveBuilder.Rebuild(p);
            else if(active) CaveBuilder.PrepareSurfacePublic(active);
        }
        public static void Reset()
        {
            var p=WorldView.main?WorldView.main.ViewLocation?.planet:null;
            bool refresh=Has(p);
            shapes.Clear();
            if(refresh) Flush(p);
        }
    }
}


