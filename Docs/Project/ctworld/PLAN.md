# CT body on DissectWorld (thread "Put CT body on particle solver")

Base: dissect thread's commit after dw24 (message pending), worktree D:\SurgeoWork\Surgeo-ctworld, merge ct-splat 12994176
(CT patient case, catalog builder, scene builder, s1086_body volumes). Build folder D:\SurgeoBuilds\SurgeoCtWorld.
PC lock: write C:\Users\jeffr\SurgeoTest\pc_busy_ctbody.txt while running; never run while pc_busy_dissect.txt exists.

Hook (DissectWorld.cs, behind -surgeo-dissect-world-ct [case]):
1. Organ gets `CtWorldColours Ct`; after static organs are read (o.V in world): o.Ct = CtWorldColours.For(o.Name, o.V, base colour of o.Renderer.sharedMaterials[0]). Soft body organ (gall bladder) the same from its rest mesh.
2. TryBuild splat loop: parallel List<uint> col; surface splat ColourAt(rest, N, true), inside splat (Pad>0) ColourAt(rest, N, false), spare 0xFFFFFFFF; cut face splats (ApplySweep) ColourAt(rest, n, false) written to the colour buffer too.
3. Compute SkinWorld: StructuredBuffer<uint> _SplatCol; int _UseCol; vertex colour = _UseCol ? _SplatCol[s] : 0xBF4080FF.
4. Per organ draw renderer: MaterialPropertyBlock _SurgeoSplat 2, _SurgeoTint (1, Ct.Gain) when o.Ct != null.

Run flags: -surgeo-agent -surgeo-dissect-world 2 -surgeo-dissect-world-ct s1086_body
 -surgeo-dissect-world-organs "Liver (CT" -surgeo-dissect-world-more "Stomach_(CT*+Duodenum_(CT*;Colon_(CT*;Small_bowel_(CT*;Pancreas_(CT*;Spleen_(CT*;Right_kidney_(CT*;Left_kidney_(CT*"
 (check how -more splits spaces) + the dissect thread's current flags (dw_args.txt). NOT -surgeo-ct-splats.
