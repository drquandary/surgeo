using System;
using Surgeo.Core.Deformable;

namespace Surgeo.Core.Tissue
{
    /// <summary>Pure blade-travel gate, shared by synchronous cutting and the ordered worker queue.</summary>
    public struct BladeTravelAccumulator
    {
        public bool HasAnchor;
        public Vec3 Base,Tip;
        public bool Prepare(in BladeSweep input,float minimumAdvance,out BladeSweep prepared,out string reason)
        {
            prepared=input; reason=null;
            if(input.IsDegenerate) { reason="degenerate sweep"; return false; }
            float advance=Math.Max(0f,minimumAdvance);
            if(!HasAnchor || Vec3.Distance(input.Tip0,Tip)>Math.Max(advance*2f,.002f)+Vec3.Distance(input.Tip0,input.Tip1))
            { Base=input.Base0; Tip=input.Tip0; HasAnchor=true; }
            if(Vec3.Distance((Base+Tip)*.5f,(input.Base1+input.Tip1)*.5f)<advance && Vec3.Distance(Tip,input.Tip1)<advance)
            { reason="gathering blade travel"; return false; }
            prepared.Base0=Base; prepared.Tip0=Tip;
            Base=input.Base1; Tip=input.Tip1;
            return true;
        }
    }
}
