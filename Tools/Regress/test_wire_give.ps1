# Exercise the production shaft calculation independently of Unity.
$ErrorActionPreference = "Stop"
$src = Get-Content "$PSScriptRoot/../../Assets/Surgeo/Runtime/Endoscopy/OrganGive.cs" -Raw
$i = $src.IndexOf("bool Shaft(LapInstrument tool,")
$j = $src.IndexOf("///", $i)
$method = $src.Substring($i, $j-$i)
Add-Type -TypeDefinition @"
using System;
using System.Numerics;
public class WireGiveTest {
    class Pose {
        public Vector3 position, forward=Vector3.UnitZ;
        public Pose transform => this;
    }
    class LapInstrument {
        public Pose Port=new Pose(), Tip=new Pose(), transform=new Pose();
        public bool Holding=false, WireHook=true;
        public LapInstrument CurrentWire => this;
        public Vector3 Root=new Vector3(0,0,.08f);
    }
    bool s_WireShaftGive;
    float HeldFree=.02f;
    bool WallEnd(Vector3 p,Vector3 axis,float length,out float start){start=.01f;return true;}
    $method
    void Test(bool enabled,bool wire){
        var t=new LapInstrument();
        t.WireHook=wire;
        s_WireShaftGive=enabled;
        t.Port.position=new Vector3(.0002f,0,0);
        t.Tip.position=new Vector3(.004f,0,.09f);
        bool useRoot=enabled && wire;
        if(!Shaft(t,out var a,out var b) || b!=(useRoot?t.Root:t.Tip.position)
            || a!=new Vector3(useRoot?0:.0002f,0,.01f)) throw new Exception("wrong shaft");
        t.Root=new Vector3(0,0,.005f);
        if(Shaft(t,out a,out b)==useRoot) throw new Exception("wall cutoff");
    }
    public static void Run(){
        foreach(bool on in new[]{false,true})
            foreach(bool wire in new[]{false,true})new WireGiveTest().Test(on,wire);
    }
}
"@
[WireGiveTest]::Run()
Write-Output "8 shaft endpoint and wall checks passed"
