# Run the production stroke iterator with deterministic 1-D motion and stubbed sensors.
# This tests execution order and aborts, not Unity physics or the pose solver.
$ErrorActionPreference = "Stop"
$src = Get-Content "$PSScriptRoot/../../Assets/Surgeo/SurgeryDemo/Procedures/LapSurgeonBase.ShaftGuard.cs" -Raw
$start = $src.IndexOf("Vector3[] ContactRoute(")
$end = $src.IndexOf("float _wireRoll;", $start)
$routeStart = $src.IndexOf("internal static class StrokeRoute")
$routeEnd = $src.IndexOf("`n    }", $routeStart)
if ($start -lt 0 -or $end -le $start -or $routeStart -lt 0 -or $routeEnd -le $routeStart) {
    throw "Could not extract ContactRoute, FollowContactRoute, and StrokeRoute"
}
$method = $src.Substring($start,$end-$start)
$strokeRoute = $src.Substring($routeStart,$routeEnd+6-$routeStart)
Add-Type -TypeDefinition @"
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
public class MotionCheck
{
    struct Vector3 {
        public static Vector3 Lerp(Vector3 a,Vector3 b,float t)=>new Vector3(a.x+(b.x-a.x)*t);
        public float x;
        public Vector3(float v){ x=v; }
        public static Vector3 operator +(Vector3 a, Vector3 b) => new Vector3(a.x+b.x);
        public static Vector3 operator -(Vector3 a, Vector3 b) => new Vector3(a.x-b.x);
        public float sqrMagnitude => x*x;
        public static float Distance(Vector3 a, Vector3 b) => Math.Abs(a.x-b.x);
        public static Vector3 MoveTowards(Vector3 a, Vector3 b, float d) =>
            Distance(a,b)<=d ? b : new Vector3(a.x+Math.Sign(b.x-a.x)*d);
    }
    class Mathf {public static int Max(int a,int b)=>Math.Max(a,b);public static int CeilToInt(float a)=>(int)Math.Ceiling(a);}
    class Debug {public static void Log(string s){}}
    class Trocar {}
    class Pose {public Vector3 position = new Vector3(0);}
    class LapInstrument {
        public Pose Tip = new Pose(); public Trocar Port = new Trocar();
        public bool Engaged=true,Active=true; public bool WireHook=>false; public string name=>"test";
    }
    class Effect {
        public Pose transform=new Pose(); public bool On=false;
        public void Play(){On=true;} public void Stop(){On=false;}
    }
    Effect Smoke=new Effect();
    bool phaseEnabled=true, trackingEnabled=true, retryEnabled=false, replanEnabled=false;
    bool ContactTracking=>trackingEnabled; bool ContactPhase=>phaseEnabled; bool ContactRetry=>retryEnabled; bool ContactReplan=>replanEnabled;
    const float ShaftReachTol=0.003f,ContactStep=0.001f;
    int _sgStrokes,_sgActStrokes,_sgWhole,_sgNone,_sgActNone,_sgPart,_sgActPart;
    bool ContactDetour => mode>=13;
    IEnumerable<Vector3> ApproachOptions(Vector3 a,Vector3 b){approachOptions++;yield return Vector3.Lerp(a,b,.5f);}
    int mode, moves,working,planningChecks,zeroChecks,routeSearches,transientBlocks,approachOptions,postBlock;
    string _sgActWhy="", ContactBlocker="test";
    float _wireRoll=0; bool Paused=>false; object _wait=>null;
    object WireChooseRoll(params object[] a)=>null;
    bool HookContactPose(LapInstrument tool,Trocar port,Vector3 seam,ref Vector3 tip,List<Vector3> choices=null) {
        Check(!tool.Active && tool.Engaged==!ContactPhase);
        planningChecks=0;
        routeSearches++;
        if(mode==1) return false;
        tip=seam;
        if(choices!=null) choices.Add(seam);
        return true;
    }
    Func<Vector3,Vector3> SoftGuard(LapInstrument t,Trocar p,Vector3 start) => q=>mode==2?start:q;
    bool ContactEdgeClear(LapInstrument t,Trocar p,Vector3 start,Vector3 end) {
        if(mode>=13 && mode<=18){
            if(start.x==0 && end.x>.009f) return false;
            if(mode==14 && moves==2) return false;
            if(mode==15 && start.x==0) return false;
        }
        if(mode==10) return planningChecks++==0;
        if(mode==11) return planningChecks++<2;
        if(mode==12) {
            if(planningChecks<2){planningChecks++;return true;}
            if(Vector3.Distance(start,end)>1e-7f) return true;
            zeroChecks++;
            return zeroChecks==1;
        }
        // 16: one transient short-edge block before contact; 17: the same block always;
        // 18: a block after point 0 was reached and the tool activated.
        if(mode==16 && transientBlocks==0 && start.x==0 && end.x>0 && Vector3.Distance(start,end)<=ContactStep+1e-6f){transientBlocks++;return false;}
        if(mode==17 && start.x==0 && end.x>0 && Vector3.Distance(start,end)<=ContactStep+1e-6f) return false;
        if(mode==18 && moves>=12 && start.x>=.00999f) return false;
        // 20/22: a short work edge blocks once / always. 21: the same block,
        // then the prior live sample moves away. 23: the retry's direct long
        // approach is blocked, but a detour would be clear if it were allowed.
        if((mode==20 || mode==21) && transientBlocks==0 && moves>=10 && start.x>=.00999f && end.x>start.x && Vector3.Distance(start,end)<=ContactStep+1e-6f){transientBlocks++;return false;}
        if((mode==20 || mode==21) && transientBlocks==1 && start.x==end.x && start.x<.011f) Check(!t.Active);
        if(mode==22 && moves>=10 && start.x>=.00999f && end.x>start.x && Vector3.Distance(start,end)<=ContactStep+1e-6f) return false;
        if(mode==23 && transientBlocks==0 && moves>=10 && start.x>=.00999f && end.x>start.x && Vector3.Distance(start,end)<=ContactStep+1e-6f){transientBlocks++;postBlock=1;return false;}
        if(mode==23 && postBlock==1 && start.x<.011f && end.x>.019f){return false;}
        return !(mode==3 && t.Active);
    }
    float ShaftJawsFrom(LapInstrument t, Vector3 q)=>Vector3.Distance(t.Tip.position,q);
    void FollowHolds(){}
    void Through(LapInstrument t,Trocar p,Vector3 q,float roll){
        Check(t.Port==p && (!ContactPhase || t.Active==t.Engaged) && t.Active==Smoke.On);
        Check(Vector3.Distance(q,t.Tip.position)<=ContactStep+1e-6f);
        if(t.Active){Check(t.Tip.position.x>=0.00999f);working++;}
        moves++; t.Tip.position=q;
    }
    void Check(bool ok){if(!ok) throw new Exception("contact motion assertion failed mode="+mode+" phase="+phaseEnabled+" tracking="+trackingEnabled+" retry="+retryEnabled+" replan="+replanEnabled);}
    $method
    Vector3 Live(int i, Vector3[] live){
        return live[i]+new Vector3(
            mode==4 && moves>=2?.002f:mode==5?moves*.002f:
            mode==16 && i==1 && routeSearches>=2?.002f:
            mode==19 && i==1 && moves>=10?.005f:
            mode==21 && i==0 && transientBlocks>=1?.01f:0f);
    }
    void Test(int scenario,bool phase,bool tracking,bool retry,bool replan=false) {
        mode=scenario; phaseEnabled=phase; trackingEnabled=tracking; retryEnabled=retry; replanEnabled=replan;
        routeSearches=0; transientBlocks=0; approachOptions=0; postBlock=0;
        var t=new LapInstrument();
        var a=new[]{new Vector3(.01f),new Vector3(.02f)};
        var live=new[]{new Vector3(.01f),new Vector3(.02f)};
        var reached=new bool[2];
        var iter=FollowContactRoute(t,mode==9?new Trocar():t.Port,a,i=>Live(i,live),reached);
        while(iter.MoveNext()){
            Check(moves<40);
            if(mode==6)t.Port=new Trocar();
            if(mode==7 && t.Active){((IDisposable)iter).Dispose();break;}
        }
        Check(!t.Active && t.Engaged==!ContactPhase && !Smoke.On);
        Check(!reached[1] || reached[0]);
        if(mode>=23){
            if(mode==23){
                Check(replanEnabled && reached[0] && !reached[1] && working==0 && moves==10);
                Check(routeSearches==4 && approachOptions==0 && _sgNone==1);
            }
        } else if(mode>=19){
            if(mode==19 && replanEnabled){
                Check(reached.All(x=>x) && working==15 && _sgWhole==1);
                Check(routeSearches==3 && moves==25);
                Check(Math.Abs(t.Tip.position.x-.025f)<1e-5f);
            } else if(mode==19){
                Check(reached[0] && !reached[1] && working==10 && moves==20);
            } else if(mode==20 && replanEnabled){
                Check(reached.All(x=>x) && working==10 && _sgWhole==1);
                Check(routeSearches==4 && moves==20);
            } else if(mode==20){
                Check(reached[0] && !reached[1] && working==0 && moves==10);
            } else if(mode==21){
                Check(replanEnabled && reached[0] && !reached[1] && working==0 && moves==10);
                Check(routeSearches==3 && _sgNone==1 && _sgActWhy=="live edge blocked");
            } else if(mode==22){
                Check(replanEnabled && reached[0] && !reached[1] && working==0 && moves==10);
                Check(routeSearches==4 && _sgNone==1 && _sgActWhy=="live edge blocked");
            }
        } else if(mode>=16){
            if(mode==16 && retryEnabled){
                Check(reached.All(x=>x) && working>0 && _sgWhole==1);
                Check(routeSearches==4 && moves==22);
                Check(Math.Abs(t.Tip.position.x-.022f)<1e-5f);
            } else if(mode==16){
                Check(!reached.Any(x=>x) && working==0 && moves==0 && _sgNone==1);
                Check(routeSearches==2 && _sgActWhy=="live edge blocked");
            } else if(mode==17){
                Check(!reached.Any(x=>x) && working==0 && moves==0 && _sgNone==1);
                Check(routeSearches==4 && _sgActWhy=="live edge blocked");
            } else {
                Check(reached[0] && !reached[1] && working==2 && moves==12);
                Check(routeSearches==2 && _sgNone==1 && _sgActNone==1);
                Check(_sgActWhy=="live edge blocked");
            }
        } else if(mode>=13){
            if(mode==13)Check(reached.All(x=>x) && working>0 && _sgWhole==1);
            else Check(!reached.Any(x=>x) && working==0 && moves==(mode==14?2:0) && _sgNone==1);
        } else if(mode>=9){
            var why=new[]{"port changed","blocked approach","live edge blocked","lost start contact"};
            Check(working==0);
            Check(moves==(mode==12?10:0));
            Check(reached[0]==(mode==12) && !reached[1]);
            Check(_sgStrokes==1 && _sgActStrokes==1);
            Check(_sgWhole==0 && _sgPart==0 && _sgNone==1);
            Check(_sgActPart==0 && _sgActNone==1);
            Check(_sgActWhy==why[mode-9]);
        } else if(mode==0 || mode==4 || mode==8){
            Check(reached.All(x=>x) && working>0);
            Check(Math.Abs(t.Tip.position.x-(mode==4?.022f:.02f))<1e-5f);
        } else {
            Check(!reached[1]);
            if(mode!=7)Check(working==0);
            if(mode==3)Check(reached[0]);
            if(mode==6)Check(moves==1);
        }
    }
    static void RunCase(int scenario,bool phase,bool tracking,bool retry,bool replan=false)=>new MotionCheck().Test(scenario,phase,tracking,retry,replan);
    public static void Run(){
        for(int i=0;i<9;i++)RunCase(i,i!=8,i!=8,false);
        for(int i=9;i<16;i++){
            RunCase(i,true,true,false);
            RunCase(i,false,true,false);
            RunCase(i,true,false,false);
            RunCase(i,false,false,false);
        }
        for(int i=16;i<19;i++){
            RunCase(i,true,true,true);
            RunCase(i,false,true,true);
            RunCase(i,true,false,true);
            RunCase(i,false,false,true);
        }
        for(int i=19;i<24;i++){
            RunCase(i,true,true,false,true);
            RunCase(i,false,true,false,true);
            RunCase(i,true,false,false,true);
            RunCase(i,false,false,false,true);
        }
        RunCase(16,true,true,false);
        RunCase(19,true,false,false,false);
        RunCase(20,true,true,false,false);
    }
}
$strokeRoute
"@
[MotionCheck]::Run()
Write-Output "72 contact motion checks passed"
