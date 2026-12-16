# Compile production narrow-phase methods with the System.Numerics vector API.
$ErrorActionPreference = "Stop"
$root = "$PSScriptRoot/../../Assets/Surgeo/Runtime/Tissue"
$depth = Get-Content "$root/StaticSplatRenderer.Depth.cs" -Raw
$bed = Get-Content "$root/TissueBed.cs" -Raw
$i = $depth.IndexOf("static float DrawnSegTriDistanceSq(")
$j = $depth.IndexOf("static bool DepthNear(", $i)
$k = $bed.IndexOf("internal static float PointTriangleDistanceSq(")
$l = $bed.IndexOf("`n        }", $k)
$methods = ($depth.Substring($i,$j-$i) + $bed.Substring($k,$l+10-$k)).Replace(".sqrMagnitude",".LengthSquared()").Replace("TissueBed.","")
Add-Type -TypeDefinition @"
using System;
using System.Numerics;
class Mathf { public static float Clamp01(float x) => Math.Max(0,Math.Min(x,1)); }
public class SegmentChecks {
    $methods
    public static void Run(){
        for(int i=0;i<24;i++){
            var r=Quaternion.CreateFromYawPitchRoll(i*.3f,i*.5f,i*.7f);
            Vector3 Map(float x,float y,float z)=>Vector3.Transform(new Vector3(x,y,z)*.001f,r)+new Vector3(.4f,1f,.2f);
            void Test(Vector3 p,Vector3 q,float expected){
                var d=Math.Sqrt(DrawnSegTriDistanceSq(p,q,Map(0,0,0),Map(10,0,0),Map(0,10,0)))*1000;
                if(!(Math.Abs(d-expected)<.002))throw new Exception($"sample {i} expected {expected} got {d}");
            }
            Test(Map(2,2,-4),Map(2,2,4),0);
            Test(Map(2,2,2),Map(2,2,2),2);
            Test(Map(-3,4,1),Map(12,4,1),1);
            Test(Map(2,-2,-3),Map(2,-2,3),2);
            Test(Map(-4,-3,0),Map(-4,-3,0),5);
        }
    }
}
"@
[SegmentChecks]::Run()
Write-Output "120 segment/triangle checks passed"
