# Run the exact managed route search without a Unity build or a case fixture.
$ErrorActionPreference = "Stop"
$source = Get-Content "$PSScriptRoot/../../Assets/Surgeo/SurgeryDemo/Procedures/LapSurgeonBase.ShaftGuard.cs" -Raw
$begin = $source.IndexOf("internal static class StrokeRoute")
if ($begin -lt 0) { throw "StrokeRoute missing" }
$class = $source.Substring($begin, $source.LastIndexOf('}') - $begin)
$tests = @"
using System;
using System.Collections.Generic;
$class
public static class RouteChecks
{
    static void Check(bool ok) { if (!ok) throw new Exception("Route assertion failed"); }
    static bool Exhaustive(List<int>[] nodes, int layer, int current, bool[,] edge)
    {
        if (layer == nodes.Length) return true;
        foreach (var v in nodes[layer])
            if (edge[current,v] && Exhaustive(nodes, layer + 1, v, edge)) return true;
        return false;
    }
    public static void Run()
    {
        var poses = new[] { new List<int>{1,2}, new List<int>{3,4}, new List<int>{5} };
        Check(StrokeRoute.Find(poses, 0, (a,b) => a != 0) == null);
        Check(StrokeRoute.Find(poses, 0, (a,b) => b < 3 || b > 4) == null);
        int blocked;
        Check(StrokeRoute.Find(poses, 0, (a,b) => a != 0, out blocked) == null && blocked == -1);
        Check(StrokeRoute.Find(poses, 0, (a,b) => b != 5, out blocked) == null && blocked == 1);
        Check(StrokeRoute.Find(poses, 0, (a,b) => b < 3 || b > 4, out blocked) == null && blocked == 0);
        var alt = StrokeRoute.Find(poses, 0, (a,b) => b != 1 && b != 3);
        Check(alt != null && alt[0] == 2 && alt[1] == 4 && alt[2] == 5);
        Check(StrokeRoute.Find(new List<int>[0], 0, (a,b) => true) == null);
        // Same barrier under translations, mirroring, and different shaft approach angles.
        for (int i = 0; i < 24; i++)
        {
            double x = Math.Cos(i * Math.PI / 12), y = Math.Sin(i * Math.PI / 12);
            Func<double,double,double[]> point = (u,v) => new double[]{i+x*u-y*v,-i+y*u+x*v};
            var p = new[] {new List<double[]>{point(-2,0)}, new List<double[]>{point(2,0), point(0,3)}, new List<double[]>{point(3,0)}};
            Func<double[],double[],bool> safe = (a,b) => {
                for (int j=0;j<=100;j++) {
                    double t=j/100.0, dx=a[0]+t*(b[0]-a[0])-i, dy=a[1]+t*(b[1]-a[1])+i;
                    if (dx*dx+dy*dy < 1) return false;
                }
                return true;
            };
            var route = StrokeRoute.Find(p, point(-3,0), safe);
            Check(route != null && route[1] == p[1][1]);
            p[1].RemoveAt(1);
            Check(StrokeRoute.Find(p, point(-3,0), safe) == null);
        }
        var random = new Random(23);
        for (int trial=0; trial<1000; trial++)
        {
            var nodes = new List<int>[random.Next(1,8)];
            int n=1;
            for (int i=0; i<nodes.Length; i++)
            {
                nodes[i]=new List<int>();
                int size=random.Next(0,6);
                for(int j=0;j<size;j++) nodes[i].Add(n++);
            }
            var edges = new bool[n,n];
            for(int i=0;i<n;i++) for(int j=0;j<n;j++) edges[i,j]=random.Next(2)==1;
            var path=StrokeRoute.Find(nodes,0,(a,b)=>edges[a,b]);
            Check((path!=null)==Exhaustive(nodes,0,0,edges));
            if(path==null) continue;
            Check(path.Length==nodes.Length);
            for (int i=0;i<path.Length;i++) Check(nodes[i].Contains(path[i]) && edges[i==0 ? 0 : path[i-1],path[i]]);
        }
    }
}
"@
Add-Type -TypeDefinition $tests
[RouteChecks]::Run()
Write-Output "StrokeRoute passed 7 controls, 24 transformed obstacle layouts and 1000 exhaustive comparisons"
