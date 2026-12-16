using System;
using System.Collections.Generic;
using Surgeo.Core;
using Surgeo.Core.Processing;

class LiningTest
{
    static void Main()
    {
        var space = new VoxelSpace(Vec3.Zero, .001f, 48, 48, 48);
        var wall = new bool[space.Count];
        var organs = new bool[space.Count];
        var soft = new bool[space.Count];
        for (int i=0; i<space.Count; ++i)
        {
            space.Coords(i,out int x,out int y,out int z);
            wall[i]=x<6 || y<6 || z<6 || x>41 || y>41 || z>41;
            organs[i]=x>=28 && x<42 && y>14 && y<32 && z>14 && z<32;
            soft[i]=x>=21 && x<28 && y>17 && y<29 && z>18 && z<31;
        }
        var opts = new CavityLiningSettings { CoverRadius=.001f, CloseRadius=.001f, MinPieceTriangles=0 };
        var seed = new List<Vec3>{space.Centre(space.Index(14,24,24))};
        var open = CavityLining.Build(space,wall,null,organs,seed,opts,null,soft);
        opts.ClosedEnvelope=true;
        var closed = CavityLining.Build(space,wall,null,organs,seed,opts,null,soft);
        if (open.Mesh==null || closed.Mesh==null || open.DroppedTriangles==0 ||
            closed.DroppedTriangles!=0 || open.CavityVoxels!=closed.CavityVoxels) throw new Exception("gas mask or envelope mismatch");
        for (int i=0; i<space.Count; ++i)
            if (open.Cavity[i]!=closed.Cavity[i]) throw new Exception("gas voxel changed");
        Console.WriteLine("PASS old dropped "+open.DroppedTriangles+" closed dropped 0, "+closed.Mesh.TriangleCount+" triangles, gas unchanged "+closed.CavityVoxels);
    }
}
