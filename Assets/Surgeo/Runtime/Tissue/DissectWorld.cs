using System;
using System.Collections.Generic;
using System.Diagnostics;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Debug = UnityEngine.Debug;

namespace Surgeo.Runtime
{
    /// <summary>
    /// The organs simulated the Dissectible Anatomy way (McGraw and Myers; github.com/temcgraw/dissectible_anatomy): every
    /// organ in the world is a lattice of particles in ONE solver on the GPU (Resources/Surgeo/DissectWorld.compute):
    /// lattice shape matching over 4x4x4 blocks, particle against particle collision through a uniform grid (any two
    /// particles nearer than their two radii are pushed apart, whichever organs they belong to), and the splats that are
    /// drawn are carried by the same particles. Two organs that touch as built share blocks: that is what glues them; a
    /// block that is broken lets them part, and from then on only the collision acts between them.
    ///
    /// First milestone: the liver (its segments) and the gall bladder. What is not in the world yet (the other organs, the
    /// lining) is two distance fields its particles are kept out of; the instruments are shapes that push its particles.
    /// The gall bladder's old soft body stays as the handle the surgery script works on (grasps, probes): its particles
    /// ride in the lattice, their holds go to the lattice, and its state is read back from the GPU; the manager no longer
    /// steps it (ExternallyStepped) and the tissue bed's holds are off (the shared blocks hold it; TissueBed.Release
    /// breaks them band by band).
    ///
    ///   -surgeo-dissect-world [mm]            on (particle spacing, world; default 3)
    ///   -surgeo-dissect-world-organs a;b      static organs taken in, by name part (default the liver's parts)
    ///   -surgeo-dissect-world-substeps n      (6)   -iters n (1)   -collide n (3 passes a substep)
    ///   -surgeo-dissect-world-ae f (0.5)      -beta f (0.5)   -omega f (0.33)   -damp f (0.985 a substep)
    ///   -surgeo-dissect-world-gravity f       m/s2 along the scene's gravity (default 0: no support tissue yet)
    ///   -surgeo-dissect-world-splat mm (1.0)  -body-splat mm (0.4): splat spacing of the static organs and of the body
    ///   -surgeo-dissect-world-field-every n   frames between rebuilds of the other organs' field when they moved (150; 0 never)
    ///   -surgeo-dissect-world-main NAME       the main body by the start of its name (_ for a space; default the gall bladder)
    ///   -surgeo-dissect-world-main-fine       the main body on the fine lattice too (a thin patch)
    ///   -surgeo-dissect-world-organs none     no static organ glued to the main body (a case without the liver)
    ///   -surgeo-dissect-world-rim-full        rims pinned on the wall were built with the lining's blends at full (the gas in)
    ///   -surgeo-dissect-world-pin-holds       keep the old bodies' rim pins (SheetAnchors) as holds instead of pinning the world's particles
    /// The diagnostic laparoscopy (case diagnostic) puts its nodule's patch in the world with these: dxw_args.txt.
    /// Logs start with "[Surgeo] Dissect world".
    /// </summary>
    [DefaultExecutionOrder(1001)]
    public sealed partial class DissectWorld : MonoBehaviour
    {
        public static readonly bool On = SurgeoCommandLine.Has("-surgeo-dissect-world");
        public static DissectWorld Instance { get; private set; }
        static readonly string BodyPrefix = MainBodyName();   // -surgeo-dissect-world-main (DissectWorld.App.cs)
        /// <summary>-surgeo-dissect-world-main-fine: the main body's particles on the fine lattice too (a thin patch: the peritoneal nodule).</summary>
        static readonly bool MainFine = SurgeoCommandLine.Has("-surgeo-dissect-world-main-fine");
        /// <summary>
        /// -surgeo-dissect-world-rim-full: the rims pinned on the wall (<see cref="SheetAnchors"/> with nothing to follow) were
        /// built on the lining as the gas holds it (its blends at full): they go with the lining's blends from there.
        /// </summary>
        static readonly bool RimFull = SurgeoCommandLine.Has("-surgeo-dissect-world-rim-full");
        static string[] s_OrganParts;

        /// <summary>
        /// Grasps on the particles (-surgeo-dissect-world-grasp): the jaws following the transform take the particles of the
        /// body's tissue within reach of the point, on the GPU, at the next step. False when the world cannot (the flag is
        /// off, the body is not in the world, or all holds are taken): the caller holds the old soft body's points instead.
        /// </summary>
        public bool Grasp(SoftBodyObject body, Vector3 point, float reach, int owner, Transform follow)
        {
            if (!_built || !GraspOnParticles || body == null || follow == null || _gHeld == null) return false;
            int organ = -1;
            foreach (BodyRef r in _bodies) if (ReferenceEquals(r.Body, body)) { organ = _organs.IndexOf(r.Organ); break; }
            if (organ < 0) return false;
            return GraspOrgan(organ, body.name, point, reach, owner, follow);
        }

        bool GraspOrgan(int organ, string name, Vector3 point, float reach, int owner, Transform follow)
        {
            int slot = -1;
            for (int k = 0; k < HoldCount && slot < 0; k++) if (_holdSlots[k].On && _holdSlots[k].Owner == owner && _holdSlots[k].Follow == follow) slot = k;
            for (int k = 0; k < HoldCount && slot < 0; k++) if (!_holdSlots[k].On) slot = k;
            if (slot < 0) { Debug.LogWarning("[Surgeo] Dissect world: all " + HoldCount + " holds taken; " + name + " is not held."); return false; }
            if (!_holdSlots[slot].On) _holdSlots[slot] = new HoldSlot { Owner = owner, Follow = follow, On = true, Pos = follow.position, Rot = follow.rotation };
            reach = Mathf.Min(reach, GraspReachMax);
            _holdReqs.Add(new HoldReq { Slot = slot, Organ = organ, At = point, Reach = reach });
            Debug.Log("[Surgeo] Dissect world: hold " + slot + " (owner " + owner + ", " + follow.name + ") takes the particles of " + name + " within " + (reach * 1e3f).ToString("0.0") + " mm of " + point.ToString("F4") + ".");
            return true;
        }

        /// <summary>The owner's jaws let go of the particles they hold.</summary>
        public void LetGo(int owner)
        {
            for (int k = 0; k < HoldCount; k++)
            {
                if (!_holdSlots[k].On || _holdSlots[k].Owner != owner) continue;
                if (k == _bagSlot && BagSlotLive()) continue;      // the pouch keeps the specimen until it is out (SpecimenOut)
                _holdSlots[k].On = false;
                _holdReqs.Add(new HoldReq { Slot = k, Drop = true });
            }
        }

        /// <summary>
        /// A clip on the tube's particles (-surgeo-dissect-world-clip-squeeze): those of the body's tissue in a slab across
        /// the tube's axis (half its width along it) within reach of the centre are held in their shape squeezed flat along
        /// the jaws' closing way, by the solver, from the next step. False when the world cannot (flag off, body not in it,
        /// all clips used): the caller's own tie holds the tube.
        /// </summary>
        public bool Clip(SoftBodyObject body, Vector3 centre, Vector3 axis, Vector3 squeeze, float half, float reach)
        {
            if (!_built || !ClipsOnParticles || body == null || _gClipCount == null) return false;
            int organ = -1;
            foreach (BodyRef r in _bodies) if (ReferenceEquals(r.Body, body)) { organ = _organs.IndexOf(r.Organ); break; }
            return ClipOrgan(organ, body.name, centre, axis, squeeze, half, reach);
        }

        bool ClipOrgan(int organ, string name, Vector3 centre, Vector3 axis, Vector3 squeeze, float half, float reach)
        {
            if (organ < 0 || _clips + _clipReqs.Count >= ClipMax) return false;
            Vector3 ax = axis.normalized, sq = Vector3.ProjectOnPlane(squeeze, ax).normalized;
            if (sq.sqrMagnitude < 0.5f) return false;
            LastClipSlot = _clips + _clipReqs.Count;      // the slot this clip takes (-surgeo-world-clip-follow-group reads its particles back)
            _clipReqs.Add(new ClipReq { Open = _nextClipOpen, Slot = _clips + _clipReqs.Count, Organ = organ, At = centre, Axis = ax, Squeeze = sq, Half = half, Reach = reach });
            _nextClipOpen = Vector4.zero;      // used once
            SelfCheckNoteClip(organ, name, centre, ax, sq, half, reach, _clipReqs[_clipReqs.Count - 1].Open, _clipReqs[_clipReqs.Count - 1].Slot);
            Debug.Log("[Surgeo] Dissect world: clip " + (_clips + _clipReqs.Count - 1) + " on " + name + " at " + centre.ToString("F4") + " (" + (half * 2e3f).ToString("0.0") + " mm wide, reach " + (reach * 1e3f).ToString("0.0") + " mm, closed to " + (ClipLeft * 100f).ToString("0") + " % of its depth).");
            return true;
        }

        void ClipUpkeep(CommandBuffer cmd, ComputeShader cs, int nodes)
        {
            foreach (int k in new[] { _kClipPick, _kClipMatch })
            {
                cmd.SetComputeBufferParam(cs, k, "_ClipCount", _gClipCount); cmd.SetComputeBufferParam(cs, k, "_ClipItems", _gClipItems);
                cmd.SetComputeBufferParam(cs, k, "_ClipRef", _gClipRef); cmd.SetComputeBufferParam(cs, k, "_X", _gX);
                cmd.SetComputeBufferParam(cs, k, "_Info", _gInfo); cmd.SetComputeBufferParam(cs, k, "_Held", _gHeld);
            }
            cmd.SetComputeBufferParam(cs, _kClipMatch, "_ClipQ", _gClipQ);
            cmd.SetComputeBufferParam(cs, _kClipGather, "_ClipCount", _gClipCount); cmd.SetComputeBufferParam(cs, _kClipGather, "_ClipItems", _gClipItems);
            cmd.SetComputeBufferParam(cs, _kClipGather, "_X", _gX); cmd.SetComputeBufferParam(cs, _kClipGather, "_ClipPos", _gClipPos);
            cmd.SetComputeFloatParam(cs, "_ClipK", 1f);
            cmd.SetComputeFloatParam(cs, "_ClipTurnCos", ClipTurnMax > 0f ? Mathf.Cos(0.5f * ClipTurnMax * Mathf.Deg2Rad) : -2f);
            if (_clipReqs.Count == 0) return;
            int groups = (nodes + 63) / 64;
            foreach (ClipReq r in _clipReqs)
            {
                cmd.SetComputeIntParam(cs, "_PickSlot", r.Slot); cmd.SetComputeIntParam(cs, "_PickOrgan", r.Organ);
                cmd.SetComputeVectorParam(cs, "_PickAt", new Vector4(r.At.x, r.At.y, r.At.z, r.Reach));
                cmd.SetComputeVectorParam(cs, "_ClipAxis", new Vector4(r.Axis.x, r.Axis.y, r.Axis.z, r.Half));
                cmd.SetComputeVectorParam(cs, "_ClipSqueeze", new Vector4(r.Squeeze.x, r.Squeeze.y, r.Squeeze.z, ClipLeft));
                cmd.SetComputeVectorParam(cs, "_ClipOpen", r.Open);      // per clip: the open span only where the plan asked for it (ClipOpenNext)
                cmd.DispatchCompute(cs, _kClipPick, groups, 1, 1);
                if (r.Slot >= 0 && r.Slot < ClipMax) _clipStepAt[r.Slot] = _step;
            }
            _clips += _clipReqs.Count;
            _clipReqs.Clear();
        }

        /// <summary>True while the owner's jaws hold particles of the world.</summary>
        public bool Holding(int owner) { for (int k = 0; k < HoldCount; k++) if (_holdSlots[k].On && _holdSlots[k].Owner == owner) return true; return false; }

        void HoldUpkeep(CommandBuffer cmd, ComputeShader cs, int nodes)
        {
            bool any = _holdReqs.Count > 0;
            for (int k = 0; k < HoldCount; k++)
            {
                HoldSlot h = _holdSlots[k];
                if (h.On && h.Follow == null) { h.On = false; _holdReqs.Add(new HoldReq { Slot = k, Drop = true }); }
                Vector3 p1 = h.On ? h.Follow.position : h.Pos; Quaternion q1 = h.On ? h.Follow.rotation : h.Rot;
                _holdPose[k * 4 + 0] = new Vector4(p1.x, p1.y, p1.z, h.On ? 1f : 0f);
                _holdPose[k * 4 + 1] = new Vector4(q1.x, q1.y, q1.z, q1.w);
                _holdPose[k * 4 + 2] = new Vector4(h.Pos.x, h.Pos.y, h.Pos.z, 0f);
                _holdPose[k * 4 + 3] = new Vector4(h.Rot.x, h.Rot.y, h.Rot.z, h.Rot.w);
                if (h.On) { h.Pos = p1; h.Rot = q1; any = true; }
                _holdSlots[k] = h;
            }
            if (!any && _holdReqs.Count == 0) return;
            cmd.SetBufferData(_gHoldPose, _holdPose);
            int groups = (nodes + 63) / 64;
            foreach (HoldReq r in _holdReqs)
            {
                cmd.SetComputeIntParam(cs, "_PickSlot", r.Slot);
                if (r.Drop)
                {
                    cmd.DispatchCompute(cs, _kHoldDrop, groups, 1, 1); _holdDrops++;
                    CarryNoteDrop(r.Slot);      // -surgeo-dissect-world-grasp-spread-connected (off: nothing)
                    // Option C: HoldPick skips particles another hold has, so what the grasper still held when the pouch took the
                    // specimen was bagged but not taken. Now that one let go, the pouch takes the bagged particles again.
                    if (r.Slot != _bagSlot && BagSlotLive())
                    {
                        Vector3 pp = _holdSlots[_bagSlot].Pos;
                        cmd.SetComputeIntParam(cs, "_PickSlot", _bagSlot); cmd.SetComputeIntParam(cs, "_PickOrgan", -2);
                        cmd.SetComputeVectorParam(cs, "_PickAt", new Vector4(pp.x, pp.y, pp.z, 100f));
                        cmd.DispatchCompute(cs, _kHoldPick, groups, 1, 1);
                        _holdPicks++;
                    }
                    continue;
                }
                cmd.SetComputeIntParam(cs, "_PickOrgan", r.Organ);
                cmd.SetComputeVectorParam(cs, "_PickAt", new Vector4(r.At.x, r.At.y, r.At.z, r.Reach));
                cmd.DispatchCompute(cs, _kHoldPick, groups, 1, 1);
                _holdPicks++;
                CarryNotePick(r.Slot, r.Organ);      // -surgeo-dissect-world-grasp-spread-connected (off: nothing)
            }
            _holdReqs.Clear();
        }

        /// <summary>Groups for a prefix sum over g blocks, as dispatched (rows of at most 65,535).</summary>
        static int ScanGroups(int g) { int gx = Mathf.Clamp(g, 1, 65535); return gx * ((g + gx - 1) / gx); }

        /// <summary>
        /// The paper's prefix sum over the grid's counts (list_range_prefix_sum_cs): _GridStart turns from each cell's
        /// count into where its particles begin. Blocks of 1,024 summed in place; their totals summed the same way at the
        /// next level, then added back (three levels: up to 1,024^3 cells).
        /// </summary>
        void GridPrefixSum(CommandBuffer cmd, ComputeShader cs, int count)
        {
            void Pass(int kernel, ComputeBuffer data, ComputeBuffer sums, int n)
            {
                int g = (n + 1023) / 1024, gx = Mathf.Clamp(g, 1, 65535), gy = (g + gx - 1) / gx;
                cmd.SetComputeIntParam(cs, "_ScanN", n); cmd.SetComputeIntParam(cs, "_ScanGroupsX", gx);
                cmd.SetComputeBufferParam(cs, kernel, "_ScanData", data); cmd.SetComputeBufferParam(cs, kernel, "_ScanSums", sums);
                cmd.DispatchCompute(cs, kernel, gx, gy, 1);
            }
            int g0 = (count + 1023) / 1024, g1 = (g0 + 1023) / 1024;
            Pass(_kScan, _gGridStart, _gScan1, count);
            if (g0 <= 1) return;
            Pass(_kScan, _gScan1, _gScan2, g0);
            if (g1 > 1)
            {
                Pass(_kScan, _gScan2, _gScan3, g1);
                Pass(_kScanAdd, _gScan1, _gScan2, g0);
            }
            Pass(_kScanAdd, _gGridStart, _gScan1, count);
        }

        static float Arg(string flag, float fallback)
        {
            string s = SurgeoCommandLine.RawValue(flag);
            return !string.IsNullOrEmpty(s) && !s.StartsWith("-") && float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float v) && v > 0 ? v : fallback;
        }

        static string[] OrganParts()
        {
            if (s_OrganParts != null) return s_OrganParts;
            string s = SurgeoCommandLine.RawValue("-surgeo-dissect-world-organs");
            s = string.IsNullOrEmpty(s) || s.StartsWith("-") ? "Hepatovenous segment;Caudate lobe of liver" : s.Replace('_', ' ');
            // "none": no organ glued to the main body (a case without the liver: the diagnostic laparoscopy's nodule lies on the wall)
            s_OrganParts = string.Equals(s.Trim(), "none", StringComparison.OrdinalIgnoreCase) ? new string[0] : s.Split(';');
            return s_OrganParts;
        }

        static string[][] s_More;

        /// <summary>
        /// The other organs in the world, each entry a body of its own (names joined by + are one body, e.g. the stomach
        /// and the duodenum): -surgeo-dissect-world-more "A+B;C" ("none" for only the liver and the gall bladder). A name
        /// is the part's name without its FJ number, whole; one ending in * may lie anywhere in it.
        /// </summary>
        static string[][] MoreParts()
        {
            if (s_More != null) return s_More;
            string s = SurgeoCommandLine.RawValue("-surgeo-dissect-world-more");
            if (string.IsNullOrEmpty(s) || s.StartsWith("-")) s = "Stomach+Duodenum;Transverse colon+Ascending colon";
            s = s.Replace('_', ' ');      // _ for a space (the run scripts split the arguments at spaces)
            var list = new List<string[]>();
            if (!string.Equals(s.Trim(), "none", StringComparison.OrdinalIgnoreCase))
                foreach (string e in s.Split(';'))
                {
                    var names = new List<string>();
                    foreach (string nm0 in e.Split('+')) { string nm = nm0.Replace('_', ' ').Trim(); if (nm.Length > 0) names.Add(nm); }   // _ for a space
                    if (names.Count > 0) list.Add(names.ToArray());
                }
            s_More = list.ToArray();
            return s_More;
        }

        /// <summary>A bed entry or a static organ's name for matching: underscores as spaces, a trailing star off.</summary>
        int[] _glueAtBuild = new int[0];
        /// <summary>The glue blocks a data tissue had when the world was built (0 for a tissue it does not know): what tells "never glued" from "released since".</summary>
        public int GlueAtBuild(WorldTissue t) { int o = LiveOrgan(t); return o >= 0 && o < _glueAtBuild.Length ? _glueAtBuild[o] : 0; }

        static string BedName(string name) => (name ?? "").Replace('_', ' ').Trim().TrimEnd('*').Trim();

        /// <summary>
        /// Whether a static organ ("FJ2820 Hepatovenous segment IV", a CT part "CT_liver Liver (CT s1233)") is a Bed entry: an atlas
        /// id (or CT id) equals its leading token exactly; a name equals the organ's name exactly, a CT part's up to "(CT".
        /// </summary>
        static bool BedMatches(string organName, string entry)
        {
            string on = (organName ?? "").Trim(), en = (entry ?? "").Trim();
            if (en.Length == 0) return false;
            int sp = on.IndexOf(' ');
            string lead = sp > 0 ? on.Substring(0, sp) : on, rest = sp > 0 ? on.Substring(sp + 1) : on;
            if ((en.IndexOf(' ') < 0 && en.IndexOf('_') < 0) || en.StartsWith("CT_", StringComparison.OrdinalIgnoreCase))
                if (string.Equals(lead, en, StringComparison.OrdinalIgnoreCase)) return true;
            string rk = CtKey(BedName(rest)), ek = CtKey(BedName(en));
            return ek.Length > 0 && string.Equals(rk, ek, StringComparison.OrdinalIgnoreCase);
        }
        static string CtKey(string n) { int ct = n.IndexOf("(CT", StringComparison.OrdinalIgnoreCase); return (ct > 0 ? n.Substring(0, ct) : n).Trim(); }

        static string Bare(string name)
        {
            if (name.Length > 3 && name[0] == 'F' && name[1] == 'J' && char.IsDigit(name[2])) { int sp = name.IndexOf(' '); if (sp > 0) return name.Substring(sp + 1).Trim(); }
            return name.Trim();
        }

        static bool LiverPart(string name)
        {
            foreach (string p in OrganParts()) if (p.Trim().Length > 0 && name.IndexOf(p.Trim(), StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return VesselsOn && (InList(s_WideVessels, name) || InList(s_ThinVessels, name));
        }

        /// <summary>
        /// -surgeo-dissect-world-vessels: the vessels and ducts of the liver's hilum are particles of the liver's body too
        /// (whole names, without the FJ number). The wide ones on the world's lattice, the thin ones on the fine lattice
        /// when there is one (-surgeo-dissect-world-fine).
        /// </summary>
        static readonly bool VesselsOn = SurgeoCommandLine.Has("-surgeo-dissect-world-vessels");
        static readonly string[] s_WideVessels = { "Hepatic portal vein", "Pre-hepatic portal vein", "Trunk of right portal vein", "Trunk of left portal vein" };
        static readonly string[] s_ThinVessels = { "Common hepatic duct", "Right hepatic duct", "Left hepatic duct", "Hepatic artery proper", "Common hepatic artery", "Trunk of right hepatic artery", "Trunk of left hepatic artery", "Trunk of gastroduodenal artery" };
        static bool InList(string[] list, string name)
        {
            string bare = Bare(name);
            foreach (string p in list) if (string.Equals(bare, p, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        static bool FineStatic(string name) => (VesselsOn && InList(s_ThinVessels, name)) || AddFine(name);

        // -surgeo-world-add "A+B:coarse+C": static organs (any part of whose name, case blind, _ for a space, matches) that join the
        // world as organs of their own (one body each, after the -more bodies). Thin ones (artery, vein, duct, mesentery, mesocolon,
        // mesoappendix, omentum) go on the fine lattice unless ":coarse"; ":fine" forces it. Needed because RawValue reads the first
        // occurrence of a flag, so a second -surgeo-dissect-world-more appended after a case's own flags would be ignored.
        static string[] s_AddNames; static int[] s_AddFine;     // -1 coarse, 0 by name, 1 fine
        static bool[] s_AddAuto;                               // -surgeo-world-auto-add: the entry was chosen from the tool paths (its crop is a radius round them)
        static float[] s_AddRadius;                            // m; 0 = the whole organ
        static void AddParse()
        {
            if (s_AddNames != null && !(AutoAddWanted && !s_AutoDone && !s_AutoResolving)) return;
            var names = new List<string>(); var fine = new List<int>(); var rad = new List<float>();
            string s = SurgeoCommandLine.RawValue("-surgeo-world-add");
            if (!string.IsNullOrEmpty(s) && !s.StartsWith("-"))
                foreach (string e0 in s.Replace(';', '+').Split('+'))
                {
                    // "Name[:fine|:coarse][:rMM]": rMM clips the organ to the part within MM millimetres of the main tissue
                    string[] tok = e0.Replace('_', ' ').Split(':');
                    string e = tok[0].Trim(); int f = 0; float r = 0f;
                    for (int ti = 1; ti < tok.Length; ti++)
                    {
                        string tk = tok[ti].Trim();
                        if (string.Equals(tk, "fine", StringComparison.OrdinalIgnoreCase)) f = 1;
                        else if (string.Equals(tk, "coarse", StringComparison.OrdinalIgnoreCase)) f = -1;
                        else if (tk.Length > 1 && (tk[0] == 'r' || tk[0] == 'R') && float.TryParse(tk.Substring(1), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float mm) && mm > 0f) r = mm * 1e-3f;
                    }
                    if (e.Length > 0) { names.Add(e); fine.Add(f); rad.Add(r); }
                }
            s_AddNames = names.ToArray(); s_AddFine = fine.ToArray(); s_AddRadius = rad.ToArray(); s_AddAuto = new bool[names.Count];
            if (AutoAddWanted && !s_AutoDone && !s_AutoResolving) AutoResolve(names, fine, rad);
        }
        static int AddIndex(string name)
        {
            AddParse();
            if (s_AddNames.Length == 0 || string.IsNullOrEmpty(name)) return -1;
            string n = name.Replace('_', ' ');
            int sp = n.IndexOf(' ');
            string lead = sp > 0 ? n.Substring(0, sp) : n;
            for (int i = 0; i < s_AddNames.Length; i++)
            {
                string e = s_AddNames[i];
                // an auto-add entry names exactly one organ (its full name): never a substring match that pulls in others
                if (s_AddAuto != null && i < s_AddAuto.Length && s_AddAuto[i]) { if (string.Equals(n.Trim(), e, StringComparison.OrdinalIgnoreCase)) return i; continue; }
                // an atlas id ("FJ1853") names exactly that part, not every name that contains the digits
                if (e.Length > 2 && (e[0] == 'F' || e[0] == 'f') && (e[1] == 'J' || e[1] == 'j') && char.IsDigit(e[2]) && e.IndexOf(' ') < 0)
                { if (string.Equals(lead, e, StringComparison.OrdinalIgnoreCase)) return i; continue; }
                if (n.IndexOf(e, StringComparison.OrdinalIgnoreCase) >= 0) return i;
            }
            return -1;
        }

        static Bounds s_AddMain; static bool s_AddMainKnown;
        /// <summary>True, with the clip radius (m), when the -surgeo-world-add entry that takes this organ clips it to a radius round the
        /// main tissue. False when it is taken whole, or when no main tissue is known (the world then takes the whole organ).</summary>
        public static bool AddClipped(string name, out float radius)
        {
            radius = 0f;
            if (!On) return false;
            int i = AddIndex(name);
            if (i >= 0 && s_AddAuto != null && i < s_AddAuto.Length && s_AddAuto[i]) { if (s_AddRadius[i] <= 0f) return false; radius = -s_AddRadius[i]; return true; }      // a negative radius: round the tool paths (AddInside); none: a sheet taken whole
            if (i < 0 || s_AddRadius[i] <= 0f) return false;
            if (!s_AddMainKnown)
            {
                bool any = false; Bounds b = new Bounds();
                foreach (WorldTissue t in WorldTissue.All)
                {
                    if (t == null || !t.Main) continue;
                    Renderer r = t.GetComponent<Renderer>();
                    if (r == null) continue;
                    if (!any) { b = r.bounds; any = true; } else b.Encapsulate(r.bounds);
                }
                if (!any) return false;
                s_AddMain = b; s_AddMainKnown = true;
            }
            radius = s_AddRadius[i];
            return true;
        }
        /// <summary>Whether a world space point lies within the clip radius of the main tissue's box (one test for the world's part and the static skin's rest).</summary>
        public static bool AddInside(Vector3 worldPoint, float radius) => radius < 0f ? AutoNear(worldPoint, -radius) : s_AddMain.SqrDistance(worldPoint) <= radius * radius;
        /// <summary>-surgeo-world-fine-box-max N: the most cells the fine lattice's box may have when an added organ would grow it (default 20 million, the old limit). The build's hard limits follow it.</summary>
        public static readonly long FineBoxMax = (long)Arg("-surgeo-world-fine-box-max", 20_000_000f);
        static bool AddFine(string name)
        {
            int i = AddIndex(name);
            if (i < 0 || s_AddFine[i] < 0) return false;
            if (s_AddFine[i] > 0) return true;
            foreach (string k in new[] { "artery", "vein", "duct", "mesentery", "mesocolon", "mesoappendix", "omentum" })
                if (name.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        /// <summary>The body a static part belongs to: 1 the liver (the gall bladder is glued to it), 2 and up the others, 0 not in the world.</summary>
        static int ClassOf(string name)
        {
            if (LiverPart(name)) return 1;
            string bare = Bare(name);
            string[][] more = MoreParts();
            for (int c = 0; c < more.Length && c < 60; c++)
                foreach (string part in more[c])
                {
                    if (part.EndsWith("*")) { if (bare.IndexOf(part.TrimEnd('*').Trim(), StringComparison.OrdinalIgnoreCase) >= 0) return c + 2; }
                    else if (string.Equals(bare, part, StringComparison.OrdinalIgnoreCase)) return c + 2;
                }
            int ai = AddIndex(name);
            if (ai >= 0 && more.Length + 2 + ai <= 63) return more.Length + 2 + ai;
            return 0;
        }

        /// <summary>A static organ the world simulates and draws (StaticSplatRenderer leaves it alone).</summary>
        public static bool ClaimsStatic(string name)
        {
            if (!On || string.IsNullOrEmpty(name)) return false;
            return ClassOf(name) > 0;
        }

        /// <summary>A soft body the world simulates and draws (SoftBodySplatRenderer leaves it alone).</summary>
        public static bool ClaimsBody(string name)
        {
            if (!On || string.IsNullOrEmpty(name)) return false;
            foreach (string p in BodyPrefixes()) if (name.StartsWith(p, StringComparison.Ordinal)) return true;
            return false;
        }

        static string[] s_Bodies;

        /// <summary>
        /// The soft bodies in the world, by the start of their names: -surgeo-dissect-world-bodies "A;B". The first is the
        /// main one (the gall bladder: the bed, the bag). The others ride in the same lattice as part of the same tissue.
        /// </summary>
        static string[] s_CoarseBodies;
        /// <summary>
        /// -surgeo-dissect-world-coarse-bodies "A;B" (_ for a space, names matched from their start): these bodies go on the
        /// world's own lattice, not the fine one. For thick solid bodies: on the fine lattice a solid volume over-fills the
        /// collision grid's cells (appendectomy, terminal ileum and ileocaecal junction: 2.5 to 4 million particles in over-full
        /// cells per 150 steps, 9 to 10 mm of jitter a frame), while thin tissues beside them stay fine.
        /// </summary>
        public static bool CoarseBody(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (s_CoarseBodies == null)
            {
                string s = SurgeoCommandLine.RawValue("-surgeo-dissect-world-coarse-bodies");
                var list = new List<string>();
                if (!string.IsNullOrEmpty(s) && !s.StartsWith("-")) foreach (string e0 in s.Split(';')) { string e = e0.Replace('_', ' ').Trim(); if (e.Length > 0) list.Add(e); }
                s_CoarseBodies = list.ToArray();
            }
            foreach (string q in s_CoarseBodies) if (name.StartsWith(q, StringComparison.Ordinal)) return true;
            return false;
        }

        static string[] s_OldSkin;
        /// <summary>
        /// A body the world simulates but does not draw: its own renderer draws it from its points, which ride on the world's
        /// particles (-surgeo-dissect-world-old-skin "Name;Name", _ for a space). The thin sheet over Calot's triangle drawn
        /// from the particles had a ragged rim and loose dots at 0.5 mm and blocks at 2 mm; drawn from its own points it is
        /// smooth (stills s54b, s54c against dw53).
        /// </summary>
        public static bool OldSkin(string name)
        {
            if (!On || string.IsNullOrEmpty(name)) return false;
            if (s_OldSkin == null)
            {
                string s = SurgeoCommandLine.RawValue("-surgeo-dissect-world-old-skin");
                var list = new List<string>();
                if (!string.IsNullOrEmpty(s) && !s.StartsWith("-")) foreach (string e0 in s.Split(';')) { string e = e0.Replace('_', ' ').Trim(); if (e.Length > 0) list.Add(e); }
                s_OldSkin = list.ToArray();
            }
            foreach (string q in s_OldSkin) if (name.StartsWith(q, StringComparison.Ordinal)) return true;
            return false;
        }

        static string[] BodyPrefixes()
        {
            if (s_Bodies != null) return s_Bodies;
            string s = SurgeoCommandLine.RawValue("-surgeo-dissect-world-bodies");
            var list = new List<string> { BodyPrefix };
            if (!string.IsNullOrEmpty(s) && !s.StartsWith("-"))
                foreach (string e0 in s.Split(';')) { string e = e0.Replace('_', ' ').Trim(); if (e.Length > 0 && !list.Contains(e)) list.Add(e); }   // _ for a space (the run scripts split the arguments at spaces)
            s_Bodies = list.ToArray();
            return s_Bodies;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Install()
        {
            if (!On) return;
            var go = new GameObject("Surgeo dissect world");
            DontDestroyOnLoad(go);
            Instance = go.AddComponent<DissectWorld>();
            SceneManager.sceneLoaded += (s, m) => { if (Instance != null) Instance.Rearm(); };
        }

        // ------------------------------------------------------------------ settings

        float _h, _radius;
        int _substeps, _iters, _collide;
        float _ae, _beta, _omega, _damp, _gravity, _splatMm, _bodySplatMm;
        int _fieldEvery;
        /// <summary>The step's solver passes recorded this many times (-surgeo-dissect-world-repeat K: a bench of the GPU cost from the frame time; the motion is then K steps a frame).</summary>
        int _repeat = 1;

        // ------------------------------------------------------------------ lattice

        /// <summary>A tissue's rest surface in a hash grid: whether a point lies within reach of it (point to triangle, Ericson 5.1.5). Built once per tissue at build time.</summary>
        sealed class SurfaceGrid
        {
            readonly Vector3[] _v; readonly int[] _t; readonly float _cell, _reach;
            readonly Dictionary<long, List<int>> _at = new Dictionary<long, List<int>>();
            static long Key(int x, int y, int z) => ((long)(x + 1048576) << 42) | ((long)(y + 1048576) << 21) | (long)(z + 1048576);
            public SurfaceGrid(Mesh m, Matrix4x4 l2w, float reach)
            {
                _reach = reach; _cell = Mathf.Max(0.004f, 2f * reach);
                if (m == null) { _v = new Vector3[0]; _t = new int[0]; return; }
                _v = m.vertices; for (int i = 0; i < _v.Length; i++) _v[i] = l2w.MultiplyPoint3x4(_v[i]);
                _t = m.triangles;
                for (int i = 0; i + 2 < _t.Length; i += 3)
                {
                    Vector3 a = _v[_t[i]], b = _v[_t[i + 1]], c = _v[_t[i + 2]];
                    Vector3 lo = Vector3.Min(a, Vector3.Min(b, c)) - Vector3.one * reach, hi = Vector3.Max(a, Vector3.Max(b, c)) + Vector3.one * reach;
                    for (int ix = Mathf.FloorToInt(lo.x / _cell); ix <= Mathf.FloorToInt(hi.x / _cell); ix++)
                        for (int iy = Mathf.FloorToInt(lo.y / _cell); iy <= Mathf.FloorToInt(hi.y / _cell); iy++)
                            for (int iz = Mathf.FloorToInt(lo.z / _cell); iz <= Mathf.FloorToInt(hi.z / _cell); iz++)
                            {
                                long k = Key(ix, iy, iz);
                                if (!_at.TryGetValue(k, out List<int> l)) { l = new List<int>(); _at[k] = l; }
                                l.Add(i);
                            }
                }
            }
            public bool Within(Vector3 p)
            {
                if (!_at.TryGetValue(Key(Mathf.FloorToInt(p.x / _cell), Mathf.FloorToInt(p.y / _cell), Mathf.FloorToInt(p.z / _cell)), out List<int> l)) return false;
                foreach (int i in l) if (Dist(p, _v[_t[i]], _v[_t[i + 1]], _v[_t[i + 2]]) <= _reach) return true;
                return false;
            }
            static float Dist(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
            {
                Vector3 ab = b - a, ac = c - a, ap = p - a;
                float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
                if (d1 <= 0f && d2 <= 0f) return (p - a).magnitude;
                Vector3 bp = p - b;
                float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
                if (d3 >= 0f && d4 <= d3) return (p - b).magnitude;
                float vc = d1 * d4 - d3 * d2;
                if (vc <= 0f && d1 >= 0f && d3 <= 0f) return (p - (a + ab * (d1 / (d1 - d3)))).magnitude;
                Vector3 cp = p - c;
                float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
                if (d6 >= 0f && d5 <= d6) return (p - c).magnitude;
                float vb = d5 * d2 - d1 * d6;
                if (vb <= 0f && d2 >= 0f && d6 <= 0f) return (p - (a + ac * (d2 / (d2 - d6)))).magnitude;
                float va = d3 * d6 - d5 * d4;
                if (va <= 0f && d4 - d3 >= 0f && d5 - d6 >= 0f) return (p - (b + (c - b) * ((d4 - d3) / ((d4 - d3) + (d5 - d6))))).magnitude;
                float denom = 1f / (va + vb + vc);
                return (p - (a + ab * (vb * denom) + ac * (vc * denom))).magnitude;
            }
        }

        sealed class Organ
        {
            public string Name;
            public Transform T;
            public MeshRenderer Renderer;
            public bool RtSaved;
            public UnityEngine.Experimental.Rendering.RayTracingMode RtOld;
            public ShadowCastingMode RtShadowOld;
            public MeshFilter Filter;
            public SoftBodyObject Body;
            /// <summary>A tissue made from data (option C): no old body; its rest mesh's vertices ride as its points.</summary>
            public WorldTissue Data;
            /// <summary>A tissue the surgeon works on (an old body or a data tissue): finer splats, room for cut faces.</summary>
            public bool IsTissue => Body != null || Data != null;
            public int Group;
            public int Class = 1;         // the body it belongs to (ClassOf); blocks, splats and anchors keep to one
            public Vector3[] V;          // world, as built
            public int[] Tris, TriSub, AllTris, Tets;
            public bool Fine;            // on the fine lattice
            public bool Lining;          // the wall's lining: particles that go with the wall and are only collided with
            public int SpareFirst, SpareCount, SpareUsed;   // room for the splats of cut faces
            public bool SpareWarned;                        // the log line for spares used up has been written once
            public int SubCount = 1;
            public int Nodes;
            public readonly List<Vector3> SplatAt = new List<Vector3>(), SplatN = new List<Vector3>();
            public readonly List<int> SplatSub = new List<int>();
            public int SplatFirst, SplatCount;
            public float Half;
            public Mesh Mesh;
            public GraphicsBuffer Vb;
            public GameObject Draw;
            public Matrix4x4 ToLocal;
        }

        readonly List<Organ> _organs = new List<Organ>();
        SoftBodyObject _body;
        Organ _bodyOrgan;
        /// <summary>
        /// Built from data (option C): WorldTissue objects in the scene, no old soft body. The world's main tissue is the
        /// main WorldTissue, the others are bodies of it too; nothing rides on them but their own rest meshes' vertices.
        /// </summary>
        bool _dataMode;
        /// <summary>The colliders the data tissues meet (instruments, cannulas): the old main body's CollisionLayers otherwise.</summary>
        public LayerMask DataCollisionLayers = ~0;
        List<int>[] _organNodes;      // each organ's particles (the cuts scan only the cut tissue's)
        float3x3[] _fCutBuf;
        Camera _eyeCam;      // the splats of the insides turn to it
        sealed class BodyRef { public SoftBodyObject Body; public WorldTissue Data; public Organ Organ; public int First, Count, Cap; }   // Cap: room for the particles a cut makes
        readonly List<BodyRef> _bodies = new List<BodyRef>();   // the main one first; organs [0, _bodyCount) are theirs
        int _bodyCount = 1;
        const float DataRiderWide = 2f;   // cells: how far a data tissue's vertex looks for its own organ's particles
        TissueBed _bed;
        Vector3 _origin;
        int _nx, _ny, _nz, _nodes, _regions, _regionsBase, _points;      // _regions counts the spare blocks of -surgeo-world-cut-region-b too
        /// <summary>A lattice: the world's own, or the fine one of the thin tissues (-surgeo-dissect-world-fine D: the duct, the artery and the peritoneum on particles D times finer).</summary>
        sealed class Lat { public Vector3 Origin; public float H; public int Nx, Ny, Nz; public int[] Owner, NodeAt; }
        Lat _coarse, _fine;
        float _lh;                     // the spacing of the lattice in use (Use)
        int _fineDiv, _fineIters, _nodesC;         // _nodesC: particles [0, _nodesC) are the world lattice's, the rest the fine one's
        const int NR = 12;             // blocks a particle can be in: 8 of its own lattice, 4 more where a fine particle is taken into the blocks of the organ it lies on
        const int FineBit = 1 << 29;   // _Info bit: a particle of the fine lattice
        Vector3 _gridOriginF; int _fgx, _fgy, _fgz;
        void Use(Lat l) { _origin = l.Origin; _lh = l.H; _nx = l.Nx; _ny = l.Ny; _nz = l.Nz; _owner = l.Owner; _nodeAt = l.NodeAt; }
        int[] _nodeAt;                 // lattice cell to particle (-1 none)
        int[] _owner;                  // lattice cell to organ + 1
        int[] _info;
        Vector3[] _rest;
        int[] _regOn, _regBand;
        float _releasedSeen = -1f;
        Bounds _box;
        bool _built, _failed;
        int _armFrame, _tries;
        string _failWhy;

        // ------------------------------------------------------------------ GPU

        struct GpuShape { public float4 A, B, C, Axis, He, Rot; }
        struct GpuAtt { public float4 Tc, Nw; public int Mode, Pad0, Pad1, Pad2; }
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct WSplat { public Vector3 Rest; public float Sub; public Vector3 N; public float Pad; public int4 N0, N1; public float4 W0, W1; }

        ComputeShader _cs;
        int _kPredict, _kRegion, _kGoal, _kEmbed, _kGather, _kShapes, _kClear, _kInsert, _kCollide, _kApply, _kVelocity, _kOutput, _kNodeF, _kSkin;
        // the paper's collision grid (count, prefix sum, fill; no cell limit): -surgeo-dissect-world-grid count
        int _kFill, _kScan, _kScanAdd, _kHoldPick, _kHoldDrop, _kClipPick, _kClipMatch;
        // clips on the particles (-surgeo-dissect-world-clip-squeeze [left]): each clip a shape-matched group of the tube's
        // particles squeezed flat ("left" what is left of the tube's depth, default 0.1)
        const int ClipCap = 256, ClipMax = 32;
        ComputeBuffer _gClipCount, _gClipItems, _gClipRef, _gClipQ, _gClipPos;
        int _kClipGather;
        static readonly bool s_ClipGather = Arg("-surgeo-world-clip-follow-group", 0f) > 0.5f;
        // ---- -surgeo-world-clip-fine 1 (default 0): a clip's shape match (ClipMatch) also runs in the fine particles' own passes, after their Goal,
        // as it does after Goal in the main passes. A clip on a fine tissue (vessels and ducts are built on the fine lattice) had the fine passes'
        // block shapes as the last word every substep, and nothing of the clip: run H1 (12-03), judged on the particles it holds
        // (-surgeo-selfcheck-clip-own), the cystic duct's first clip came apart while the gall bladder came off the liver bed and went back
        // after. Not in the paper (it has no clips): part of the clips' marked deviation. Generic: every clip, no names.
        static readonly bool s_ClipFine = Arg("-surgeo-world-clip-fine", 0f) > 0.5f;
        // -surgeo-world-clip-last 1 (default 0): one more clip match per substep, after Embed/Gather and the fine passes and before
        // NodeShapes and the collision passes. The clip match in the iterations is followed by Gather (and, with fine passes, by their
        // Region/Goal/Embed/Gather each iteration, which is why -surgeo-world-clip-fine did not help in run I1): a clipped particle
        // left the substep where Gather put it, not where the clip held it. Run I2 (12-03): the one particle past twice its placed
        // distance in a torn clip was a fine particle, no tool near. Clips are not in the paper: a marked deviation. Generic.
        static readonly bool s_ClipLast = Arg("-surgeo-world-clip-last", 0f) > 0.5f;
        int _clips;
        struct ClipReq { public int Slot, Organ; public Vector3 At, Axis, Squeeze; public float Half, Reach; public Vector4 Open; }
        readonly List<ClipReq> _clipReqs = new List<ClipReq>();
        public static readonly bool ClipsOnParticles = SurgeoCommandLine.Has("-surgeo-dissect-world-clip-squeeze");
        static readonly float ClipLeft = Mathf.Clamp(Arg("-surgeo-dissect-world-clip-squeeze", 0.1f), 0.02f, 1f);
        /// <summary>-surgeo-dissect-world-clip-turn-max DEG: the most a clip's turn changes in one match (0: any; see ClipMatch).</summary>
        static readonly float ClipTurnMax = Mathf.Clamp(Arg("-surgeo-dissect-world-clip-turn-max", 0f), 0f, 180f);
        // grasps on the particles (-surgeo-dissect-world-grasp): a hold a pair of jaws, the particles in it on the GPU
        ComputeBuffer _gHeld, _gHeldOff, _gHoldPose;
        const int HoldCount = 8;
        struct HoldSlot { public int Owner; public Transform Follow; public bool On; public Vector3 Pos; public Quaternion Rot; }
        readonly HoldSlot[] _holdSlots = new HoldSlot[HoldCount];
        struct HoldReq { public int Slot, Organ; public Vector3 At; public float Reach; public bool Drop; }
        readonly List<HoldReq> _holdReqs = new List<HoldReq>();
        readonly Vector4[] _holdPose = new Vector4[HoldCount * 4];
        int _holdPicks, _holdDrops;
        /// <summary>-surgeo-dissect-world-grasp: jaws hold the world's particles directly, not the old soft body's points.</summary>
        public static readonly bool GraspOnParticles = SurgeoCommandLine.Has("-surgeo-dissect-world-grasp");
        /// <summary>
        /// The most the jaws take hold of round their point (m; -surgeo-dissect-world-grasp MM, default 4): what lies between
        /// them. The old grab reach (10 mm for the ileum) held so much rigidly that it was swung through the lining (w2grasp).
        /// </summary>
        static readonly float GraspReachMax = Arg("-surgeo-dissect-world-grasp", 4f) * 1e-3f;
        /// <summary>
        /// The most a held particle moves towards its place in the jaws in one substep (m; -surgeo-dissect-world-grasp-slip
        /// MM, default 0.8, 0 holds exactly): under the fields' 1 mm push, so a jaw driven into the wall leaves its tissue
        /// pressed on the lining (w3graspchole: held exactly, the fundus went 11 mm behind it).
        /// </summary>
        static readonly float GraspSlip = Arg("-surgeo-dissect-world-grasp-slip", 0.8f) * 1e-3f;
        /// <summary>
        /// -surgeo-dissect-world-grasp-soft K: a held particle is not fixed in the solver; each iteration it goes the share K
        /// of the way to its place in the jaws (0: fixed, the default). Fixed holds carried the fundus through the lining
        /// as a rigid part however slowly they moved (w4graspchole: behind the lining 998, most 11 mm).
        /// </summary>
        static readonly float GraspSoft = Mathf.Clamp01(Arg("-surgeo-dissect-world-grasp-soft", 0f));
        bool _gridCompact;
        ComputeBuffer _gGridStart, _gGridFill, _gGridItems, _gScan1, _gScan2, _gScan3;
        ComputeBuffer _gX, _gPrev, _gV, _gDx, _gRest, _gInfo, _gNodeReg, _gRegNodes, _gRegRestMean, _gRegMass, _gRegInvAqq, _gRegOn, _gRegAlt, _gRegXMean, _gRegF, _gRegQ,
            _gEmbN, _gEmbW, _gEmbInvW2, _gKind, _gKin, _gDp, _gNodePtStart, _gNodePtItems, _gAtt, _gAttStart, _gAttItems, _gShapes, _gDistA, _gDistB, _gBaseA, _gBaseB,
            _gGridCount, _gGridSlots, _gStats, _gOut, _gNodeF, _gSplats, _gPtOff, _gDrive;
        CommandBuffer _cmd;
        Vector3 _gridOrigin; int _gx, _gy, _gz;
        int[] _kind; Vector3[] _kin;
        GpuAtt[] _att = new GpuAtt[1024]; int[] _attStart, _attItems = new int[1024], _attFill, _attOwner = new int[1024];
        GpuShape[] _shapes = new GpuShape[64];
        readonly Collider[] _colliders = new Collider[256];
        readonly uint[] _zero = new uint[16];      // 12 to 14: -surgeo-selfcheck-letgo (DissectWorld.LetGo.cs)
        StaticDistanceField _others, _lining;
        int _othersVersion = int.MinValue, _liningVersion = int.MinValue, _fieldFrame, _fieldBuilds;
        long _fieldHash;
        OrganGive _give;
        float _baseEase;
        Vector3[] _driveBase;      // a pinned rim's drive with no blend moved (-surgeo-dissect-world-rim-full: minus the lining's blends at full)
        readonly HashSet<int> _pinOwners = new HashSet<int>();     // old pins whose rims the world pins itself
        bool _leavingForced;       // SpecimenLeaving: the bagged particles let go of the fields and the rest
        MeshBlend[] _driveBlends = new MeshBlend[0]; Vector3[][] _driveD; int[][] _driveIdx; float[] _driveW; Vector3[] _drive; float _pullMax;
        // -surgeo-dissect-world-tilt-gravity A (m/s^2): the tilt as gravity on the particles it slides, not a pull to its places
        float _tiltA; float[] _driveMax; Vector3[] _fall; ComputeBuffer _gFall;
        /// <summary>
        /// -surgeo-dissect-world-drive-gpu: the blends' offsets on the GPU once and summed there each step (DriveSum). On
        /// the CPU every step a blend moves was summed over the particles it moves and both buffers uploaded over their range
        /// (most of the world's 400,000): the chole's solver commands 9 to 11 ms a step through the tilt against 1.5 (w9chole).
        /// </summary>
        static readonly bool DriveGpu = SurgeoCommandLine.Has("-surgeo-dissect-world-drive-gpu");
        ComputeBuffer _gDriveD, _gDriveBase; int _kDriveSum = -1; bool _driveOnGpu;
        /// <summary>
        /// The particles a drive ever moves (a rim's base drive, found once) and the range of particle numbers all the
        /// drives touch: only that range is cleared and uploaded when a blend moves. All of the drive and the fall (5.7 MB
        /// each at 480,000 particles) were cleared, looped and uploaded every frame of the tilt: the solver's main thread
        /// went from 3 to 13-15 ms a step in the chole's step 7 with the small bowel in the world (w4chole).
        /// </summary>
        int[] _driveBaseIdx; int _driveLo = -1, _driveHi = -2;
        readonly List<MeshFilter> _otherMeshes = new List<MeshFilter>();
        readonly List<Vector3> _corners = new List<Vector3>(1 << 16), _fronts = new List<Vector3>(1 << 14), _vertsScratch = new List<Vector3>(1 << 14);
        readonly List<int> _ids = new List<int>(1 << 16);

        struct Pending { public AsyncGPUReadbackRequest Out, Stats; public int Step; public bool HasOut; }
        readonly List<Pending> _pending = new List<Pending>(8);
        int _readbacksSkipped;   // requests not made because six were pending (whole run)
        Action _afterStep;
        int _step, _applied, _leaving;
        float _dt;

        // statistics
        static CustomSampler s_Sampler;
        static Recorder s_Recorder;
        readonly Stopwatch _watch = new Stopwatch();
        double _mainMs, _gpuMs, _applyMs; int _frames, _gpuFrames, _lagSum, _statSteps;
        /// <summary>The main thread's step by part, summed over a report's steps: holds, shapes, fields, bed, cuts, bag, checks, the solver's commands (drives, uploads, dispatches).</summary>
        readonly double[] _partMs = new double[8];
        readonly long[] _pairSum = new long[4]; uint _deepest, _deepestEver, _overfull, _farStatic, _farBody, _nan, _pushA, _pushB; long _pairsEver;
        int _shapeCount, _attCount;

        // ------------------------------------------------------------------ life cycle

        // G2: readbacks applied over the whole run, and the fail-fast for a clean scene where none ever reaches a WorldTissue
        int _readbacksEver; float _builtAtReal, _readbackCheckAt; int _builtFrame; bool _readbackFailed;   // _readbacksEver: whole run, never reset
        const float ReadbackDeadlineS = 10f;

        /// <summary>Once a second at most: a clean (data mode) scene whose tissues have not read back ReadbackDeadlineS after the build is a failed run.</summary>
        void CheckReadbackAlive()
        {
            if (!_dataMode || _readbackFailed || WorldTissue.All.Count == 0) return;
            float now = Time.realtimeSinceStartup;
            if (now < _readbackCheckAt) return;
            _readbackCheckAt = now + 1f;
            var all = WorldTissue.All;
            for (int i = 0; i < all.Count; i++) if (all[i] != null && all[i].Ready) { _readbackFailed = true; return; }   // alive: stop checking
            if (now - _builtAtReal < ReadbackDeadlineS || Time.frameCount - _builtFrame < 60 || _step < 30) return;
            _readbackFailed = true;
            SurgeoPlayerAutomation.FailFast("[Surgeo] Dissect world: clean scene, no tissue read back " + (now - _builtAtReal).ToString("0") + " s after the build, " + (Time.frameCount - _builtFrame) + " frames, " + _step + " steps (readbacks applied " + _readbacksEver + "): the GPU readback is not reaching the WorldTissue points.");
        }

        void Rearm() { Release(); _failed = false; _tries = 0; _armFrame = Time.frameCount; }

        void Awake() { _armFrame = Time.frameCount; }

        void OnDestroy() { if (_built) Debug.Log("[Surgeo] Dissect world: readbacks applied " + _readbacksEver + " (whole run, step " + _step + ", final)."); Release(); if (Instance == this) Instance = null; }

        void FixedUpdate()
        {
            if (_failed) return;
            if (!_built)
            {
                if (Time.frameCount - _armFrame < 5) return;
                try { TryBuild(); }
                catch (Exception e) { Debug.LogError("[Surgeo] Dissect world: build failed, the scene stays as it was: " + e); _failed = true; _failWhy = "build failed: " + e.GetType().Name + ": " + e.Message; Release(); }
                // w23: a clean scene (WorldTissue objects) has nothing to simulate without the world, and the run waited 90 minutes on it.
                // Every way the build gives up lands here, once.
                if (_failed && WorldTissue.All.Count > 0) SurgeoPlayerAutomation.FailFast("[Surgeo] Dissect world: clean scene without a world: " + (_failWhy ?? "see the lines above"));
                return;
            }
            if (ProbeSkipStep) { ProbeApplyDraw(); if (_afterStep == null) ApplyReadback(); return; }
            Step(Time.fixedDeltaTime);
            if (_afterStep == null) ApplyReadback();
            CheckReadbackAlive();
        }

        // Frame-cost probe (LapPerfProbe, -surgeo-perf-probe): both false means the code path is as before.
        /// <summary>Probe: true skips the step (no solver, skin or readback dispatches); the particles stay where they are.</summary>
        public static bool ProbeSkipStep;
        /// <summary>Probe: true hides the splat draw objects (no splat draw calls); the step still skins them.</summary>
        public static bool ProbeHideDraw;
        static readonly bool s_ContactSkin = Arg("-surgeo-world-contact-skin", 0f) > 0.5f;      // a kept contact splat is carried by its own organ's particles
        static readonly bool s_FillNormalEye = Arg("-surgeo-world-fill-normal-eye", 0f) > 0.5f;      // fill splats lit with the eye facing normal
        static readonly bool s_PaperF = Arg("-surgeo-world-paper-f", 0f) > 0.5f || Arg("-surgeo-world-levelset", 0f) > 0.5f;      // the level-set surface always uses the paper's affine      // splats carried by the paper's per particle affine (F, t): thin tissue stretches, no 2x cap, no tear hiding
        ComputeBuffer _gNodeAff, _gPaperStat;      // the affines (4 float3 a particle; one dummy element when the switch is off), the NaN / singular counts
        UnityEngine.Rendering.AsyncGPUReadbackRequest _paperReq; bool _paperReqOn, _paperLogged;
        static readonly bool s_FillSolid = Arg("-surgeo-world-fill-solid", 0f) > 0.5f;      // fill splats grow with the stretch and keep the rest normal
        /// <summary>Probe: the steps taken so far, and whether the build failed (read only).</summary>
        public int ProbeSteps => _step;
        public bool ProbeFailed => _failed;
        /// <summary>Probe: the substep count (read, and set for a phase; restored by the caller).</summary>
        public int ProbeSubsteps { get => _substeps; set => _substeps = Mathf.Max(1, value); }
        // With the step skipped, Step's own draw loop does not run: this keeps the draw objects in step with ProbeHideDraw.
        void ProbeApplyDraw()
        {
            foreach (Organ o in _organs)
            {
                if (o.Draw == null) continue;
                bool shown = !ProbeHideDraw && (o.Renderer == null || (o.Renderer.enabled && o.Renderer.gameObject.activeInHierarchy));
                if (o.Draw.activeSelf != shown) o.Draw.SetActive(shown);
            }
        }

        void Release()
        {
            ReleaseCheckpoint();
            if (_afterStep != null) { SoftBodyManager.RemoveAfterStep(_afterStep); _afterStep = null; }
            _pending.Clear();
            void R(ref ComputeBuffer b) { b?.Release(); b = null; }
            R(ref _gX); R(ref _gPrev); R(ref _gV); R(ref _gDx); R(ref _gRest); R(ref _gInfo); R(ref _gNodeReg); R(ref _gRegNodes); R(ref _gRegRestMean); R(ref _gRegMass);
            R(ref _gRegParent); R(ref _gRegInvAqq); R(ref _gRegOn); R(ref _gRegAlt); R(ref _gRegXMean); R(ref _gRegF); R(ref _gRegQ); R(ref _gEmbN); R(ref _gEmbW); R(ref _gEmbInvW2); R(ref _gKind);
            R(ref _gKin); R(ref _gDp); R(ref _gNodePtStart); R(ref _gNodePtItems); R(ref _gAtt); R(ref _gAttStart); R(ref _gAttItems); R(ref _gShapes); R(ref _gShapesPrev); R(ref _gDistA); R(ref _gDistB);
            SolidRelease();
            WholeRelease(); CarryRelease();
            R(ref _gBaseA); R(ref _gBaseB); R(ref _gGridCount); R(ref _gGridSlots); R(ref _gStats); R(ref _gPairs); R(ref _gPairsDummy); R(ref _gGasBase); R(ref _gGasOrg); R(ref _gGasDummy); R(ref _gOut); R(ref _gNodeF); R(ref _gNodeAff); R(ref _gPaperStat); _paperReqOn = false; R(ref _gSplats); R(ref _gPtOff); R(ref _gDrive);
            R(ref _gGridStart); R(ref _gGridFill); R(ref _gGridItems); R(ref _gScan1); R(ref _gScan2); R(ref _gScan3);
            _clipReads.Clear(); Array.Clear(_clipStepAt, 0, _clipStepAt.Length); LastClipSlot = -1; _splitCache.Clear();      // clip-follow, cut-split state
            _regParentDirty.Clear(); _regOnDirty = false; _regBFullWarned = false; _regBMade = _regBParticles = _regBWouldLoose = _regBUnmade = 0;
            R(ref _gHeld); R(ref _gHeldOff); R(ref _gHoldPose); R(ref _gFall); R(ref _gDriveD); R(ref _gDriveBase); _driveOnGpu = false;
            R(ref _gClipPos); R(ref _gClipCount); R(ref _gClipItems); R(ref _gClipRef); R(ref _gClipQ);
            for (int hs = 0; hs < HoldCount; hs++) _holdSlots[hs] = default; _holdReqs.Clear();
            CtRelease();
            LevelSetRelease();
            MtRelease();      // -surgeo-mem-trim pools (DissectWorld.MemTrim.cs); nothing held when off
            _cmd?.Release(); _cmd = null;
            foreach (Organ o in _organs)
            {
                o.Vb?.Dispose();
                if (o.Draw != null) Destroy(o.Draw);
                if (o.Mesh != null) Destroy(o.Mesh);
                if (o.Renderer != null) o.Renderer.forceRenderingOff = false;
                if (o.Renderer != null && o.RtSaved) { o.Renderer.rayTracingMode = o.RtOld; o.Renderer.shadowCastingMode = o.RtShadowOld; o.RtSaved = false; }
            }
            _organs.Clear();
            foreach (BodyRef br in _bodies) if (br.Body != null) br.Body.ExternallyStepped = false;
            // a data tissue is no longer in a world: its index is stale (LiveOrgan would refuse it anyway)
            foreach (WorldTissue wt in WorldTissue.All) { wt.Organ = -1; wt.Built = false; wt.Read = false; }
            _bodies.Clear();
            CuttableObject.AnySweep -= OnSweep;
            if (_bed != null) _bed.Suspended = false;
            _body = null; _bodyOrgan = null; _bed = null; _driveBase = null; _pinOwners.Clear(); _leavingForced = false;
            _others?.Dispose(); _lining?.Dispose(); _others = null; _lining = null;
            _othersVersion = _liningVersion = int.MinValue;
            _built = false;
        }

        // ------------------------------------------------------------------ build

        void TryBuild()
        {
            _tries++;
            if (AutoAddWanted)
            {
                AddParse();      // resolves the auto-add once the plan's tool points and the organs are there
                if (!s_AutoDone)
                {
                    if (_tries < 900) return;
                    if (_tries == 900) Debug.LogWarning("[Surgeo] world auto-add: no tool points or no organs after 900 frames; the world is built without it.");
                    s_AutoDone = true;
                }
                if (s_AutoDone) AutoConvertRun();
            }
            SoftBodyObject body = null;
            OrganGive give = null;
            foreach (OrganGive g in FindObjectsByType<OrganGive>(FindObjectsSortMode.None)) { give = g; break; }
            var data = new List<WorldTissue>();
            foreach (WorldTissue t in FindObjectsByType<WorldTissue>(FindObjectsSortMode.None))
            {
                MeshFilter tf = t.GetComponent<MeshFilter>();
                if (!t.isActiveAndEnabled || tf == null || tf.sharedMesh == null) continue;
                if (!tf.sharedMesh.isReadable) { Debug.LogWarning("[Surgeo] Dissect world: data tissue '" + t.name + "' mesh is not readable; left out."); continue; }
                data.Add(t);
            }
            // the main one first, then by name
            data.Sort((ta, tb) => ta.Main != tb.Main ? (ta.Main ? -1 : 1) : string.CompareOrdinal(ta.name, tb.name));
            _dataMode = data.Count > 0;
            var moreBodies = new List<SoftBodyObject>();
            if (_dataMode)
            {
                if (give == null)
                {
                    if (_tries == 600) { Debug.LogWarning("[Surgeo] Dissect world: data tissues but no organ give in the scene after 600 frames; off."); _failed = true; _failWhy = "no organ give in the scene after 600 frames"; }
                    return;
                }
                DataBuildChecks(data);
            }
            else
            {
                foreach (SoftBodyObject b in FindObjectsByType<SoftBodyObject>(FindObjectsSortMode.None))
                    if (b.name.StartsWith(BodyPrefix, StringComparison.Ordinal) && b.isActiveAndEnabled) { body = b; break; }
                if (body == null || give == null || body.State == null || !body.IsReady)
                {
                    if (_tries == 600) { Debug.LogWarning("[Surgeo] Dissect world: no '" + BodyPrefix + "' soft body or no organ give in the scene after 600 frames; off."); _failed = true; }
                    return;
                }
                foreach (SoftBodyObject b in FindObjectsByType<SoftBodyObject>(FindObjectsSortMode.None))
                {
                    if (b == body || !ClaimsBody(b.name) || !b.isActiveAndEnabled) continue;
                    if (b.State == null || !b.IsReady) { if (_tries < 600) return; continue; }
                    moreBodies.Add(b);
                }
                moreBodies.Sort((ba, bb) => string.CompareOrdinal(ba.name, bb.name));
            }
            if (!SystemInfo.supportsComputeShaders) { Debug.LogError("[Surgeo] Dissect world: no compute shaders on this device; off."); _failed = true; _failWhy = "no compute shaders"; return; }
            _cs = Resources.Load<ComputeShader>("Surgeo/DissectWorld");
            if (_cs == null) { Debug.LogError("[Surgeo] Dissect world: Resources/Surgeo/DissectWorld.compute not found; off."); _failed = true; _failWhy = "DissectWorld.compute not found"; return; }
            _cs = Instantiate(_cs);
            var watch = Stopwatch.StartNew();

            _h = Arg("-surgeo-dissect-world", 3f) * 1e-3f; _radius = 0.5f * _h;
            _substeps = Mathf.Max(1, (int)Arg("-surgeo-dissect-world-substeps", 6f));
            _iters = Mathf.Max(1, (int)Arg("-surgeo-dissect-world-iters", 1f));
            _collide = Mathf.Max(1, (int)Arg("-surgeo-dissect-world-collide", 3f));
            _ae = Mathf.Clamp01(Arg("-surgeo-dissect-world-ae", 0.5f)); _beta = Mathf.Clamp01(Arg("-surgeo-dissect-world-beta", 0.5f));
            _omega = Mathf.Clamp01(Arg("-surgeo-dissect-world-omega", 0.33f)); _damp = Mathf.Clamp01(Arg("-surgeo-dissect-world-damp", 0.985f));
            _gravity = Arg("-surgeo-dissect-world-gravity", 0f);
            _splatMm = Arg("-surgeo-dissect-world-splat", 1.0f); _bodySplatMm = Arg("-surgeo-dissect-world-body-splat", 0.4f);
            _fieldEvery = SurgeoCommandLine.RawValue("-surgeo-dissect-world-field-every") == "0" ? 0 : (int)Arg("-surgeo-dissect-world-field-every", 150f);
            _repeat = Mathf.Max(1, (int)Arg("-surgeo-dissect-world-repeat", 1f));
            _pullMax = Arg("-surgeo-dissect-world-pull", 0.1f) * 1e-3f;
            _fineDiv = (int)Arg("-surgeo-dissect-world-fine", 0f); if (_fineDiv < 2) _fineDiv = 0;
            _fineIters = Mathf.Max(0, (int)Arg("-surgeo-dissect-world-fine-iters", 4f));
            _give = give; _body = body;

            // ---- the organs: the body first, then the static ones
            _bodies.Clear();
            // data tissues (option C): each a body of the world from its rest mesh; its vertices ride as its points
            foreach (WorldTissue t in data)
            {
                MeshFilter tf = t.GetComponent<MeshFilter>();
                Mesh m = tf.sharedMesh;
                var o = new Organ { Name = t.name, T = t.transform, Renderer = t.GetComponent<MeshRenderer>(), Filter = tf, Data = t, Group = 1 };
                Vector3[] v = m.vertices;
                Matrix4x4 l2w = t.transform.localToWorldMatrix;
                o.V = new Vector3[v.Length];
                for (int i = 0; i < v.Length; i++) o.V[i] = l2w.MultiplyPoint3x4(v[i]);
                var tl = new List<int>(); var ts = new List<int>();
                for (int sm = 0; sm < m.subMeshCount; sm++)
                {
                    if (m.GetTopology(sm) != MeshTopology.Triangles) continue;
                    int[] ix = m.GetTriangles(sm);
                    tl.AddRange(ix);
                    for (int k = 0; k < ix.Length / 3; k++) ts.Add(sm);
                }
                o.Tris = tl.ToArray(); o.TriSub = ts.ToArray(); o.SubCount = Mathf.Max(1, m.subMeshCount); o.AllTris = o.Tris;
                o.ToLocal = t.transform.worldToLocalMatrix;
                o.Fine = _fineDiv > 0 && t.Fine;
                t.Organ = _organs.Count;
                t.Rest = (Vector3[])o.V.Clone(); t.Current = (Vector3[])o.V.Clone(); t.SkinCut = false; t.Built = false; t.Read = false;
                _organs.Add(o);
                _bodies.Add(new BodyRef { Data = t, Organ = o, Count = o.V.Length });
                if (_bodyOrgan == null) _bodyOrgan = o;
            }
            if (_dataMode)
            {
                // as the scene builders set the old bodies': everything but the operative field's colliders (the probe's)
                int fieldLayer = LayerMask.NameToLayer("OperativeField");
                DataCollisionLayers = fieldLayer >= 0 ? ~(1 << fieldLayer) : ~0;
            }
            if (_dataMode) Debug.Log("[Surgeo] Dissect world: built from data (option C): " + data.Count + " tissues (" + string.Join(", ", data.ConvertAll(t => t.name + (t.Main ? " (main)" : "") + (t.Fine ? " (fine)" : "") + " " + t.Rest.Length + " points")) + "); no old soft body.");
            var allBodies = new List<SoftBodyObject>();
            if (body != null) allBodies.Add(body);
            allBodies.AddRange(moreBodies);
            foreach (SoftBodyObject sbody in allBodies)
            {
                SoftBodyState sst = sbody.State;
                Matrix4x4 s2w = sbody.SimToWorld;
                var o = new Organ { Name = sbody.name, T = sbody.transform, Renderer = sbody.GetComponent<MeshRenderer>(), Body = sbody, Group = 1 };
                int np = sst.ParticleCount;
                o.V = new Vector3[np];
                for (int i = 0; i < np; i++) o.V[i] = s2w.MultiplyPoint3x4(CoreConvert.ToVector3(sst.RestPositions[i]));
                int[] tris = sst.GetSurfaceTriangles(out int[] slotToCompact);
                var sub = new int[tris.Length / 3];
                for (int slot = 0; slot < slotToCompact.Length; slot++)
                {
                    int ci = slotToCompact[slot];
                    if (ci >= 0 && ci < sub.Length && slot < sst.SurfaceTriangleSubMesh.Count) sub[ci] = sst.SurfaceTriangleSubMesh.Items[slot];
                }
                var outer = new List<int>(tris.Length);
                for (int t = 0; t < sub.Length; t++) if (sub[t] == 0) { outer.Add(tris[3 * t]); outer.Add(tris[3 * t + 1]); outer.Add(tris[3 * t + 2]); }
                if (outer.Count == 0) outer.AddRange(tris);
                o.Tris = outer.ToArray(); o.TriSub = new int[o.Tris.Length / 3];
                // A solid tissue (not the wall of a tube): every face of it is its outside, each with its own material. (The
                // yellow sheet over Calot's triangle had a skin on its top face only: its rim and underside were drawn by the
                // inside's splats alone, as stray squares; run s61.)
                if (!sbody.name.Contains("hollow organ wall") && Arg("-surgeo-dissect-world-all-faces", 1f) > 0.5f)
                {
                    o.Tris = tris; o.TriSub = sub;
                    int smax = 0; foreach (int sv in sub) smax = Mathf.Max(smax, sv);
                    o.SubCount = smax + 1;
                }
                // Its tetrahedra: the fine lattice takes the cells inside them. (Counting crossings of the surface filled only
                // the thin top layer of the sheet, 2,086 particles of some 8,000, the rest scattered singly.)
                if (Arg("-surgeo-dissect-world-tet-fill", 1f) > 0.5f)
                {
                    var tl4 = new List<int>(4 * sst.Volume.Count);
                    for (int ti = 0; ti < sst.Volume.Count; ti++)
                    {
                        VolumeConstraintData vc = sst.Volume.Items[ti];
                        if (vc.A < 0 || vc.B < 0 || vc.C < 0 || vc.D < 0 || vc.A >= np || vc.B >= np || vc.C >= np || vc.D >= np) continue;
                        tl4.Add(vc.A); tl4.Add(vc.B); tl4.Add(vc.C); tl4.Add(vc.D);
                    }
                    if (tl4.Count > 0) o.Tets = tl4.ToArray();
                }
                o.ToLocal = sbody.transform.worldToLocalMatrix;
                o.AllTris = tris; o.Fine = _fineDiv > 0 && (sbody != body || MainFine) && !CoarseBody(sbody.name);
                _organs.Add(o);
                _bodies.Add(new BodyRef { Body = sbody, Organ = o, Count = np });
                if (sbody == body) _bodyOrgan = o;
            }
            _bodyCount = _bodies.Count;
            int B = _bodyCount;
            foreach (MeshFilter f in StaticOrganMeshes(give))      // OrganGive's organs, and the plain meshes the auto-add took
            {
                if (f == null || f.sharedMesh == null || !ClaimsStatic(f.name)) continue;
                Mesh m = f.sharedMesh;
                if (!m.isReadable) { Debug.LogWarning("[Surgeo] Dissect world: '" + f.name + "' mesh is not readable; left out."); continue; }
                var o = new Organ { Name = f.name, T = f.transform, Renderer = f.GetComponent<MeshRenderer>(), Filter = f, Group = 2, Class = ClassOf(f.name) };
                o.Fine = _fineDiv > 0 && FineStatic(f.name);
                Vector3[] v = m.vertices;
                Matrix4x4 l2w = f.transform.localToWorldMatrix;
                o.V = new Vector3[v.Length];
                for (int i = 0; i < v.Length; i++) o.V[i] = l2w.MultiplyPoint3x4(v[i]);
                var tl = new List<int>(); var ts = new List<int>();
                for (int sm = 0; sm < m.subMeshCount; sm++)
                {
                    if (m.GetTopology(sm) != MeshTopology.Triangles) continue;
                    int[] ix = m.GetTriangles(sm);
                    tl.AddRange(ix);
                    for (int k = 0; k < ix.Length / 3; k++) ts.Add(sm);
                }
                o.Tris = tl.ToArray(); o.TriSub = ts.ToArray(); o.SubCount = Mathf.Max(1, m.subMeshCount);
                o.ToLocal = f.transform.worldToLocalMatrix;
                if (AddClipped(f.name, out float clipR))
                {
                    // -surgeo-world-add "Name:rMM": the world takes only the triangles within MM mm of the main tissue (compacted); the static skin keeps the rest
                    var nvIdx = new Dictionary<int, int>(); var nv = new List<Vector3>(); var nt = new List<int>(); var nts = new List<int>();
                    for (int t3 = 0; t3 + 2 < o.Tris.Length; t3 += 3)
                    {
                        Vector3 cen = (o.V[o.Tris[t3]] + o.V[o.Tris[t3 + 1]] + o.V[o.Tris[t3 + 2]]) / 3f;
                        if (!AddInside(cen, clipR)) continue;
                        for (int k3 = 0; k3 < 3; k3++)
                        {
                            int vi = o.Tris[t3 + k3];
                            if (!nvIdx.TryGetValue(vi, out int ni)) { ni = nv.Count; nvIdx[vi] = ni; nv.Add(o.V[vi]); }
                            nt.Add(ni);
                        }
                        nts.Add(o.TriSub[t3 / 3]);
                    }
                    Debug.Log("[Surgeo] world-add: '" + f.name + "' clipped to " + (clipR * 1e3f).ToString("0") + " mm of the main tissue: " + nts.Count + " of " + o.TriSub.Length + " triangles, " + nv.Count + " of " + o.V.Length + " vertices go in the world.");
                    o.V = nv.ToArray(); o.Tris = nt.ToArray(); o.TriSub = nts.ToArray();
                }
                if (o.Tris.Length > 0) _organs.Add(o);
            }
            // ---- the wall's lining as particles (-surgeo-dissect-world-lining): a shell of particles on it, in the field's
            // box, that go where the wall goes (the gas, the tilt: its blends) and that the organs' particles collide with
            Organ liningOrgan = null;
            if (SurgeoCommandLine.Has("-surgeo-dissect-world-lining") && _organs.Count > B)
            {
                MeshFilter lf = give.Lining != null ? give.Lining : (give.Clearance != null && give.Clearance.Static.Count > 0 ? give.Clearance.Static[0] : null);
                bool blended = false;
                if (lf != null && lf.sharedMesh != null && lf.sharedMesh.isReadable)
                    foreach (MeshBlend bl in FindObjectsByType<MeshBlend>(FindObjectsSortMode.None))
                        foreach (MeshBlend.Entry e in bl.Entries)
                            if (e.Filter == lf && e.From != null && e.To != null && e.From.isReadable && e.To.isReadable && e.From.vertexCount == lf.sharedMesh.vertexCount && e.To.vertexCount == lf.sharedMesh.vertexCount) blended = true;
                if (!blended) Debug.LogWarning("[Surgeo] Dissect world: the lining has no readable mesh or no blend moves it (its particles could not follow the wall); it stays a field only.");
                else
                {
                    int top = 1;
                    foreach (Organ o2 in _organs) top = Mathf.Max(top, o2.Class);
                    Mesh lm = lf.sharedMesh;
                    Vector3[] lv = lm.vertices;
                    Matrix4x4 l2w2 = lf.transform.localToWorldMatrix;
                    var lo2 = new Organ { Name = lf.name, T = lf.transform, Filter = lf, Group = 3, Class = top + 1, Lining = true };
                    lo2.V = new Vector3[lv.Length];
                    for (int i = 0; i < lv.Length; i++) lo2.V[i] = l2w2.MultiplyPoint3x4(lv[i]);
                    lo2.Tris = lm.triangles; lo2.TriSub = new int[lo2.Tris.Length / 3];
                    lo2.ToLocal = lf.transform.worldToLocalMatrix;
                    _organs.Add(lo2); liningOrgan = lo2;
                }
            }
            if (_organs.Count < B + 1) { Debug.LogWarning("[Surgeo] Dissect world: no static organ matched (" + string.Join(";", OrganParts()) + "); off."); _failed = true; _failWhy = "no static organ matched (" + string.Join(";", OrganParts()) + ")"; Release(); return; }

            // ---- each data tissue's bed (WorldTissue.Bed): the static organs it is attached to. A fine one (a tube, a sheet) is
            // taken into a static organ's blocks (glued) only for those; an organ (or any tissue on the world's coarse lattice) that
            // lists a Bed is glued to those parts only, and to nothing else it touches (coarseBed: the block split below keeps its
            // particles out of the blocks of the other static parts; the parts must be class 1, so the builder adds every Bed part to
            // -organs). null = no restriction (today's behaviour: everything it touches in class 1).
            var bedOk = new bool[_organs.Count][]; var bedReach = new float[_organs.Count]; bool staleBedWarned = false;
            var coarseBed = new bool[_organs.Count][]; bool anyCoarseBed = false;
            for (int oi = 0; oi < B; oi++)
            {
                WorldTissue bt = _organs[oi].Data;
                if (bt == null) continue;
                bool thinKind = bt.Kind == "tube" || bt.Kind == "sheet", given = bt.Bed != null && bt.Bed.Length > 0;
                if (!thinKind && !given)
                {
                    // a data organ that is not the main tissue and declares no Bed glues to nothing (it only collides): J1's principle for organs
                    if (bt.BedSet && !bt.Main && !_organs[oi].Fine && bt.Kind == "organ")
                    {
                        coarseBed[oi] = new bool[_organs.Count]; anyCoarseBed = true;
                        Debug.Log("[Surgeo] Dissect world: '" + _organs[oi].Name + "' is not the main tissue and declares no Bed: no glue (it only collides).");
                    }
                    continue;
                }
                if (!bt.BedSet)
                {
                    if (!staleBedWarned) { Debug.LogWarning("[Surgeo] Dissect world: the scene predates per-structure Bed (WorldTissue.BedSet is false); tubes and sheets keep gluing to everything they touch. Rebuild the scene."); staleBedWarned = true; }
                    continue;
                }
                var okBed = new bool[_organs.Count];
                if (given)
                    for (int si = B; si < _organs.Count; si++)
                    {
                        foreach (string pat in bt.Bed) if (BedMatches(_organs[si].Name, pat)) { okBed[si] = true; break; }
                    }
                if (!_organs[oi].Fine)
                {
                    if (given) { coarseBed[oi] = okBed; anyCoarseBed = true; }
                    continue;
                }
                bedOk[oi] = okBed; bedReach[oi] = Mathf.Max(0f, bt.GlueReach);
            }
            var leftOut = new Dictionary<long, HashSet<int>>();     // (data organ, static organ) -> the blocks they only touch in
            int bridgeBlocks = 0, staticBridgeBlocks = 0;
            _glueAtBuild = new int[B];

            // ---- -surgeo-world-add: an added organ that would grow the fine lattice's box past the limit goes on the coarse lattice
            if (_fineDiv > 0 && s_AddNames != null && s_AddNames.Length > 0)
            {
                float hfa = _h / _fineDiv;
                Vector3 alo = Vector3.positiveInfinity, ahi = Vector3.negativeInfinity;
                for (int bi = 0; bi < _organs.Count; bi++) if (_organs[bi].Fine && !(_organs[bi].Group == 2 && AddIndex(_organs[bi].Name) >= 0)) foreach (Vector3 p in _organs[bi].V) { alo = Vector3.Min(alo, p); ahi = Vector3.Max(ahi, p); }
                for (int bi = 0; bi < _organs.Count; bi++)
                {
                    Organ ao = _organs[bi];
                    if (!ao.Fine || ao.Group != 2 || AddIndex(ao.Name) < 0) continue;
                    Vector3 nlo = alo, nhi = ahi;
                    foreach (Vector3 p in ao.V) { nlo = Vector3.Min(nlo, p); nhi = Vector3.Max(nhi, p); }
                    Vector3 ext = nhi - nlo;
                    long ac = (long)(Mathf.CeilToInt(ext.x / hfa) + 10) * (Mathf.CeilToInt(ext.y / hfa) + 10) * (Mathf.CeilToInt(ext.z / hfa) + 10);
                    if (ac > FineBoxMax)
                    {
                        ao.Fine = false;
                        Debug.LogWarning("[Surgeo] world-add: '" + ao.Name + "' would grow the fine lattice box to " + ac + " cells (limit " + FineBoxMax + ", -surgeo-world-fine-box-max): put on the world lattice instead.");
                    }
                    else { alo = nlo; ahi = nhi; }
                    Debug.Log("[Surgeo] world-add: '" + ao.Name + "': " + ao.V.Length + " vertices, fine box now " + ac + " cells" + (ao.Fine ? "" : " (over the limit: world lattice)") + ".");
                }
            }

            // ---- one lattice for all of them
            Vector3 lo = Vector3.positiveInfinity, hi = Vector3.negativeInfinity;
            foreach (Organ o in _organs) if (!o.Lining) foreach (Vector3 p in o.V) { lo = Vector3.Min(lo, p); hi = Vector3.Max(hi, p); }
            float h = _h;
            _lh = h;
            _origin = lo - Vector3.one * (2f * h);
            _nx = Mathf.CeilToInt((hi.x - _origin.x) / h) + 3; _ny = Mathf.CeilToInt((hi.y - _origin.y) / h) + 3; _nz = Mathf.CeilToInt((hi.z - _origin.z) / h) + 3;
            long cells = (long)_nx * _ny * _nz;
            if (cells > 40_000_000) throw new InvalidOperationException("the lattice would have " + cells + " cells; raise the spacing");
            _owner = new int[cells];
            var votes = new byte[cells];
            var ownerBefore = new int[cells];   // the static organs alone (before the body takes its cells)
            for (int oi = B; oi < _organs.Count; oi++)
            {
                if (_organs[oi].Fine || _organs[oi].Lining || SheetSlabReach(_organs[oi]) > 0f) continue;      // a sheet slab takes no inside vote (an open mesh has no inside): its cells come last, below
                Array.Clear(votes, 0, votes.Length);
                if (!BandVoxelize(_organs[oi], votes)) Voxelize(_organs[oi].V, _organs[oi].Tris, votes);      // -surgeo-world-workset-band: a band crop's cells from its whole mesh, cut by the crop (DissectWorld.Band.cs); false when off
                for (int c = 0; c < votes.Length; c++) if (votes[c] >= 2 && _owner[c] == 0) _owner[c] = oi + 1;
            }
            // A body of several parts (the liver's segments) is also filled as one: a part whose own surface is not closed
            // (segments VI and VIII had 48 and 223 particles in run dw4, the liver was hollow there) gets its cells from
            // the whole, each given to the part that owns the nearest cell.
            int unionFilled = 0;
            {
                int topClass = 1;
                foreach (Organ o in _organs) topClass = Mathf.Max(topClass, o.Class);
                for (int cl = 1; cl <= topClass; cl++)
                {
                    var vs = new List<Vector3>(); var ts = new List<int>(); int partsIn = 0;
                    for (int oi = B; oi < _organs.Count; oi++)
                    {
                        if (_organs[oi].Class != cl || _organs[oi].Fine || _organs[oi].Lining) continue;
                        int b0 = vs.Count; vs.AddRange(_organs[oi].V);
                        foreach (int t in _organs[oi].Tris) ts.Add(b0 + t);
                        partsIn++;
                    }
                    if (partsIn < 2) continue;
                    Array.Clear(votes, 0, votes.Length);
                    Voxelize(vs.ToArray(), ts.ToArray(), votes);
                    var queue = new Queue<int>();
                    for (int c = 0; c < votes.Length; c++) if (_owner[c] > B && _organs[_owner[c] - 1].Class == cl) queue.Enqueue(c);
                    int nxy = _nx * _ny;
                    while (queue.Count > 0)
                    {
                        int c = queue.Dequeue(); int i = c % _nx, j = (c / _nx) % _ny, k = c / nxy;
                        for (int q = 0; q < 6; q++)
                        {
                            int ii = i + (q == 0 ? 1 : q == 1 ? -1 : 0), jj = j + (q == 2 ? 1 : q == 3 ? -1 : 0), kk = k + (q == 4 ? 1 : q == 5 ? -1 : 0);
                            if (ii < 0 || jj < 0 || kk < 0 || ii >= _nx || jj >= _ny || kk >= _nz) continue;
                            int c2 = Idx(ii, jj, kk);
                            if (_owner[c2] != 0 || votes[c2] < 2) continue;
                            _owner[c2] = _owner[c]; unionFilled++;
                            queue.Enqueue(c2);
                        }
                    }
                }
            }
            Array.Copy(_owner, ownerBefore, _owner.Length);
            if (!_bodyOrgan.Fine)
            {
                Array.Clear(votes, 0, votes.Length);
                Voxelize(_bodyOrgan.V, _bodyOrgan.Tris, votes);
                for (int c = 0; c < votes.Length; c++) if (votes[c] >= 2) _owner[c] = 1;
            }
            // data mode: every solid data tissue fills its closed mesh too (an old body other than the main one is a thin
            // tube or sheet, which takes only the cells at its particles below); the main one keeps what it took
            if (_dataMode)
                for (int bi = 1; bi < B; bi++)
                {
                    if (_organs[bi].Fine) continue;
                    Array.Clear(votes, 0, votes.Length);
                    Voxelize(_organs[bi].V, _organs[bi].Tris, votes);
                    for (int c = 0; c < votes.Length; c++) if (votes[c] >= 2 && (_owner[c] == 0 || _owner[c] > B)) _owner[c] = bi + 1;
                }
            // every particle of an old body has a lattice particle of its own organ next to it. The other bodies (thin: a
            // sheet, a tube's wall) get only these cells, and none of the main body's.
            for (int bi = 0; bi < B; bi++)
                if (!_organs[bi].Fine) foreach (Vector3 p in _organs[bi].V)
                {
                    Vector3 g = (p - _origin) / h;
                    int i = Mathf.Clamp(Mathf.RoundToInt(g.x), 0, _nx - 1), j = Mathf.Clamp(Mathf.RoundToInt(g.y), 0, _ny - 1), k = Mathf.Clamp(Mathf.RoundToInt(g.z), 0, _nz - 1);
                    int c = Idx(i, j, k);
                    if (bi == 0 || _owner[c] == 0 || _owner[c] > B) _owner[c] = bi + 1;
                }
            if (liningOrgan != null) MarkNear(liningOrgan.V, liningOrgan.Tris, 0.6f, _organs.IndexOf(liningOrgan) + 1);
            // -surgeo-world-sheet-mm T (DEVIATION D-S1, DissectWorld.AutoAdd.cs SheetSlabReach): a sheet slab takes the cells still free within its reach of its
            // triangles, last, so the organs, the body, the data tissues and the lining keep their own cells where the slab overlaps them
            for (int oi = B; oi < _organs.Count; oi++) { float sr = SheetSlabReach(_organs[oi]); if (sr > 0f) MarkNear(_organs[oi].V, _organs[oi].Tris, sr / h, oi + 1); }
            SheetSlabJoin();      // -surgeo-world-sheet-join 1 (T9b): a slab takes its best Group 2 neighbour's class, before the classes go into _info
            _nodeAt = new int[cells];
            int n = 0;
            for (int c = 0; c < _owner.Length; c++) _nodeAt[c] = _owner[c] != 0 ? n++ : -1;
            int nc = n; _nodesC = nc;
            _lh = h; _coarse = new Lat { Origin = _origin, H = h, Nx = _nx, Ny = _ny, Nz = _nz, Owner = _owner, NodeAt = _nodeAt };
            _fine = null;
            // ---- the fine lattice: the thin tissues (a sheet, a tube's wall, an artery are thinner than a particle of the
            // world's lattice: run dw9 gave them 75 to 176 particles and they tore in particle-sized steps) get particles
            // D times finer, in their own lattice over the same place. Each takes the cells inside its closed surface (the
            // wall of a tube, not its bore) and those within 0.6 of a cell of its surface.
            if (_fineDiv > 0)
            {
                float hf = h / _fineDiv;
                Vector3 flo = Vector3.positiveInfinity, fhi = Vector3.negativeInfinity; bool anyFine = false;
                for (int bi = 0; bi < _organs.Count; bi++) if (_organs[bi].Fine) foreach (Vector3 p in _organs[bi].V) { flo = Vector3.Min(flo, p); fhi = Vector3.Max(fhi, p); anyFine = true; }
                if (anyFine)
                {
                    var fl = new Lat { H = hf, Origin = flo - Vector3.one * (3f * hf) };
                    fl.Nx = Mathf.CeilToInt((fhi.x - fl.Origin.x) / hf) + 4; fl.Ny = Mathf.CeilToInt((fhi.y - fl.Origin.y) / hf) + 4; fl.Nz = Mathf.CeilToInt((fhi.z - fl.Origin.z) / hf) + 4;
                    long fcells = (long)fl.Nx * fl.Ny * fl.Nz;
                    Debug.Log("[Surgeo] Dissect world: fine lattice box " + fl.Nx + " x " + fl.Ny + " x " + fl.Nz + " = " + fcells + " cells (" + (hf * 1e3f).ToString("0.###") + " mm).");
                    if (fcells > Math.Max(40_000_000L, FineBoxMax + FineBoxMax / 4)) throw new InvalidOperationException("the fine lattice would have " + fcells + " cells; lower -surgeo-dissect-world-fine or raise -surgeo-world-fine-box-max");
                    fl.Owner = new int[fcells]; fl.NodeAt = new int[fcells];
                    Use(fl);
                    var fvotes = new byte[fcells];
                    // the fill is first come: a cell taken by one tissue stays its. The tubes fill first, then the sheets, then
                    // by organ index (main, then name, as before): a sheet lying on a tube must not cut cells out of its rod (the
                    // gastrosplenic ligament took 1,352 of the splenic artery's 5,048 cells and parted it, w26)
                    var fineOrder = new List<int>();
                    for (int bi = 0; bi < _organs.Count; bi++) if (_organs[bi].Fine) fineOrder.Add(bi);
                    int FillRank(int bi) { string kd = _organs[bi].Data != null ? _organs[bi].Data.Kind : null; return kd == "tube" ? 0 : kd == "sheet" ? 1 : 2; }
                    fineOrder.Sort((a, b) => { int ra = FillRank(a), rb = FillRank(b); return ra != rb ? ra.CompareTo(rb) : a.CompareTo(b); });
                    foreach (int bi in fineOrder)
                    {
                        Organ o = _organs[bi];
                        Array.Clear(fvotes, 0, fvotes.Length);
                        if (o.Tets != null) FillTets(o.V, o.Tets, bi + 1);
                        else
                        {
                            Voxelize(o.V, o.AllTris ?? o.Tris, fvotes);
                            for (int c = 0; c < fvotes.Length; c++) if (fvotes[c] >= 2 && _owner[c] == 0) _owner[c] = bi + 1;
                        }
                        MarkNear(o.V, o.AllTris ?? o.Tris, 0.6f, bi + 1);
                        foreach (Vector3 p in o.V)
                        {
                            Vector3 g = (p - _origin) / hf;
                            int i = Mathf.Clamp(Mathf.RoundToInt(g.x), 0, _nx - 1), j = Mathf.Clamp(Mathf.RoundToInt(g.y), 0, _ny - 1), k = Mathf.Clamp(Mathf.RoundToInt(g.z), 0, _nz - 1);
                            int c = Idx(i, j, k);
                            if (_owner[c] == 0) _owner[c] = bi + 1;
                        }
                    }
                    for (int c = 0; c < _owner.Length; c++) _nodeAt[c] = _owner[c] != 0 ? n++ : -1;
                    _fine = fl;
                    Use(_coarse);
                }
            }
            _nodes = n;
            if (n == 0) throw new InvalidOperationException("no lattice particles");
            _rest = new Vector3[n]; _info = new int[n];
            var cellOf = new int[n];
            for (int k = 0; k < _nz; k++) for (int j = 0; j < _ny; j++) for (int i = 0; i < _nx; i++)
            {
                int c = Idx(i, j, k); int a = _nodeAt[c];
                if (a < 0) continue;
                _rest[a] = _origin + new Vector3(i, j, k) * h;
                Organ o = _organs[_owner[c] - 1];
                o.Nodes++;
                _info[a] = o.Group | (o.Class << 10) | ((_owner[c] - 1) << 16);
                cellOf[a] = c;
            }
            if (_fine != null)
            {
                Use(_fine);
                for (int k = 0; k < _nz; k++) for (int j = 0; j < _ny; j++) for (int i = 0; i < _nx; i++)
                {
                    int c = Idx(i, j, k); int a = _nodeAt[c];
                    if (a < 0) continue;
                    _rest[a] = _origin + new Vector3(i, j, k) * _lh;
                    Organ o = _organs[_owner[c] - 1];
                    o.Nodes++;
                    _info[a] = o.Group | (o.Class << 10) | ((_owner[c] - 1) << 16) | FineBit;
                    cellOf[a] = c;
                }
                Use(_coarse);
            }

            // ---- the blocks (4x4x4 at stride 2); one that spans the body and another organ glues them
            var blockId = new Dictionary<long, int>(n / 4);
            var blockOrigin = new List<Vector3Int>(n / 4);
            var nodeReg = new int[NR * n];
            for (int a = 0; a < NR * n; a++) nodeReg[a] = -1;
            var blockFine = new List<bool>(n / 4);
            for (int a = 0; a < n; a++)
            {
                if (a == nc && _fine != null) Use(_fine);
                int c = cellOf[a]; int i = c % _nx, j = (c / _nx) % _ny, k = c / (_nx * _ny);
                for (int q = 0; q < 8; q++)
                {
                    // the two block origins on each axis that hold this cell: the even one at or below it, and that minus 2
                    int bx = (i & ~1) - 2 * (q & 1), by = (j & ~1) - 2 * ((q >> 1) & 1), bz = (k & ~1) - 2 * ((q >> 2) & 1);
                    long key = (a >= nc ? 1L << 62 : 0L) | ((long)(bx + 4) << 42) | ((long)(by + 4) << 21) | (long)(bz + 4);
                    if (!blockId.TryGetValue(key, out int r)) { r = blockOrigin.Count; blockId[key] = r; blockOrigin.Add(new Vector3Int(bx, by, bz)); blockFine.Add(a >= nc); }
                    nodeReg[NR * a + q] = r;
                }
            }
            Use(_coarse);
            int whole = blockOrigin.Count;
            var regNodes = new List<int>(whole * 64 + 4096);
            var regAlt = new List<int>(whole * 2 + 128);
            var regOn = new List<int>(whole + 64);
            var crossOf = new List<int>();
            // A block holds one body's particles only: where two bodies meet in one (the stomach against the liver), each
            // gets its own block there, so they are not welded and only collide. The gall bladder and the liver are one
            // body here (class 1): their shared blocks are the glue, split below when the bed is released.
            var tmp64 = new int[64]; var keyTmp = new int[64];
            // a block's grouping key of each particle: its class; but a coarse tissue with an explicit Bed whose block holds a static particle of a
            // part it does not list gets a key of its own there (it shares that block with no such part; the statics keep their keys and
            // stay welded to each other, and a bridge below keeps the tissue glued to the Bed parts of the block). first: the key the block
            // keeps (the first particle that is not set apart)
            int BlockKeys()
            {
                int firstKey = -1, firstAny = -1;
                for (int q = 0; q < 64; q++) keyTmp[q] = tmp64[q] >= 0 ? (_info[tmp64[q]] >> 10) & 63 : -1;
                if (anyCoarseBed)
                    for (int q = 0; q < 64; q++)
                    {
                        int a = tmp64[q]; if (a < 0 || (_info[a] & 255) != 1) continue;
                        int ob = (_info[a] >> 16) & 0xFFF; if (ob >= B || coarseBed[ob] == null) continue;
                        for (int w = 0; w < 64; w++)
                        {
                            // only statics of the tissue's own class share its region; other classes and the lining are in
                            // their own regions already (splitting on them would cut the tissue out of r and its data joins)
                            int a2 = tmp64[w]; if (a2 < 0 || (_info[a2] & 255) == 1 || ((_info[a2] >> 10) & 63) != ((_info[a] >> 10) & 63)) continue;
                            if (!coarseBed[ob][(_info[a2] >> 16) & 0xFFF]) { keyTmp[q] |= (1 + ob) << 6; break; }
                        }
                    }
                for (int q = 0; q < 64; q++)
                {
                    if (keyTmp[q] < 0) continue;
                    if (firstAny < 0) firstAny = keyTmp[q];
                    if (firstKey < 0 && keyTmp[q] < 64) firstKey = keyTmp[q];
                }
                return firstKey >= 0 ? firstKey : firstAny;
            }
            var multi = new List<int>();
            int splitBlocks = 0;
            for (int r = 0; r < whole; r++)
            {
                Use(blockFine[r] ? _fine : _coarse);
                Vector3Int b = blockOrigin[r];
                bool many = false;
                for (int q = 0; q < 64; q++)
                {
                    int i = b.x + (q & 3), j = b.y + ((q >> 2) & 3), k = b.z + (q >> 4);
                    tmp64[q] = i >= 0 && j >= 0 && k >= 0 && i < _nx && j < _ny && k < _nz ? _nodeAt[Idx(i, j, k)] : -1;
                }
                int first = BlockKeys();
                for (int q = 0; q < 64; q++) if (keyTmp[q] >= 0 && keyTmp[q] != first) many = true;
                for (int q = 0; q < 64; q++) regNodes.Add(tmp64[q] >= 0 && keyTmp[q] == first ? tmp64[q] : -1);
                regAlt.Add(-1); regAlt.Add(-1); regOn.Add(1);
                if (many) multi.Add(r);
            }
            foreach (int r in multi)
            {
                Use(blockFine[r] ? _fine : _coarse);
                Vector3Int b = blockOrigin[r];
                for (int q = 0; q < 64; q++)
                {
                    int i = b.x + (q & 3), j = b.y + ((q >> 2) & 3), k = b.z + (q >> 4);
                    tmp64[q] = i >= 0 && j >= 0 && k >= 0 && i < _nx && j < _ny && k < _nz ? _nodeAt[Idx(i, j, k)] : -1;
                }
                int first = BlockKeys();
                var seen = new List<int> { first };
                for (int q = 0; q < 64; q++)
                {
                    if (tmp64[q] < 0) continue;
                    int cl = keyTmp[q];
                    if (seen.Contains(cl)) continue;
                    seen.Add(cl);
                    int id = regOn.Count;
                    for (int q2 = 0; q2 < 64; q2++)
                    {
                        int a2 = tmp64[q2];
                        bool mine = a2 >= 0 && keyTmp[q2] == cl;
                        regNodes.Add(mine ? a2 : -1);
                        if (mine) for (int sl = 0; sl < NR; sl++) if (nodeReg[NR * a2 + sl] == r) nodeReg[NR * a2 + sl] = id;
                    }
                    regAlt.Add(-1); regAlt.Add(-1); regOn.Add(1);
                    splitBlocks++;
                }
            }
            Use(_coarse);
            // ---- J2: data tissues join each other (share blocks) only at declared junctions, and only near them. Declared: a tube
            // and the tissue its end (the last point of its line) lies at; a sheet and a tissue in its Touches; two organs as before.
            // Near: a tube's end within its GlueReach (3 mm) and half a lattice spacing; a sheet within its seam reach (1.5 mm + 1 mm)
            // of the other's particles. Anywhere else the pair only collides. Off (as before) for a scene without BedSet.
            bool j2On = _dataMode && B > 0;
            for (int oi = 0; oi < B && j2On; oi++) if (_organs[oi].Data == null || !_organs[oi].Data.BedSet) j2On = false;
            var tubeLine = new Vector3[B][]; var lineArc = new float[B][]; var tubeEnd = new Vector3[B]; var hasEnd = new bool[B];
            var endReach = new float[B]; var endD = new float[B][]; var touchOf = new HashSet<int>[B]; var joinedOf = new HashSet<int>[B]; bool explicitJoins = false;
            var pairKept = new Dictionary<long, HashSet<int>>(); var pairDropped = new Dictionary<long, HashSet<int>>();
            var pairShare = new Dictionary<long, Vector2>();
            float sheetReach = WorldTissue.SheetJoinReach(_fine != null ? _fine.H : h);
            // a sheet's particle joins a tissue where it lies within sheetReach of the tissue's SURFACE (its rest mesh), as the builder places the seam
            // (the tissue's own particles sit up to half a spacing outside it, so a particle-to-particle test would reach further)
            var surfGrid = new SurfaceGrid[B];
            bool NearSurf(int tissue, Vector3 p)
            {
                if (tissue >= B) return false;
                if (surfGrid[tissue] == null) surfGrid[tissue] = new SurfaceGrid(_organs[tissue].Filter != null ? _organs[tissue].Filter.sharedMesh : null, _organs[tissue].T != null ? _organs[tissue].T.localToWorldMatrix : Matrix4x4.identity, sheetReach);
                return surfGrid[tissue].Within(p);
            }
            if (j2On)
            {
                var byTissue = new Dictionary<string, int>();
                for (int oi = 0; oi < B; oi++) byTissue[_organs[oi].Data.TissueName ?? ""] = oi;
                for (int oi = 0; oi < B; oi++)
                {
                    WorldTissue jt = _organs[oi].Data;
                    touchOf[oi] = new HashSet<int>(); joinedOf[oi] = new HashSet<int>();
                    if (jt.JoinedTo != null) foreach (string jn in jt.JoinedTo) if (byTissue.TryGetValue(jn, out int ji) && ji != oi) { joinedOf[oi].Add(ji); explicitJoins = true; }
                    if (jt.Touches != null) foreach (string tn in jt.Touches) if (byTissue.TryGetValue(tn, out int ti)) touchOf[oi].Add(ti);
                    if (jt.Kind == "tube" && jt.Line != null && jt.Line.Length >= 2)
                    {
                        tubeLine[oi] = jt.Line; hasEnd[oi] = true; tubeEnd[oi] = jt.Line[jt.Line.Length - 1];
                        var arc = new float[jt.Line.Length]; float tot = 0f;
                        for (int q = 1; q < arc.Length; q++) { tot += Vector3.Distance(jt.Line[q - 1], jt.Line[q]); arc[q] = tot; }
                        if (tot > 1e-9f) for (int q = 0; q < arc.Length; q++) arc[q] /= tot;
                        lineArc[oi] = arc;
                        endReach[oi] = (jt.GlueReach > 0f ? jt.GlueReach : 0.003f) + 0.5f * h;
                        endD[oi] = new float[B]; for (int e = 0; e < B; e++) endD[oi][e] = float.MaxValue;
                    }
                }
                if (!explicitJoins) Debug.Log("[Surgeo] Dissect world: no data tissue names the one it is joined to (WorldTissue.JoinedTo); the junctions are inferred from where a tube ends and what a sheet touches.");
                else for (int oi = 0; oi < B; oi++) if (_organs[oi].Data.Kind == "tube" || _organs[oi].Data.Kind == "sheet") Debug.Log("[Surgeo] Dissect world: '" + _organs[oi].Name + "' is joined to " + (joinedOf[oi].Count == 0 ? "none" : string.Join(", ", System.Linq.Enumerable.Select(joinedOf[oi], x0 => _organs[x0].Name))) + " (JoinedTo).");
                for (int a = 0; a < n; a++)
                {
                    if ((_info[a] & 255) != 1) continue;
                    int ob = (_info[a] >> 16) & 0xFFF; if (ob >= B) continue;
                    for (int d = 0; d < B; d++)
                        if (hasEnd[d]) { float dd = (_rest[a] - tubeEnd[d]).sqrMagnitude; if (dd < endD[d][ob]) endD[d][ob] = dd; }
                }
            }
            bool DeclEnd(int d, int e) => d != e && hasEnd[d] && endD[d][e] <= endReach[d] * endReach[d];
            bool OrganKind(int x) => _organs[x].Data != null && _organs[x].Data.Kind == "organ";
            bool Declared(int d, int e)
            {
                if (!j2On || d == e) return true;
                if (explicitJoins) return joinedOf[d].Contains(e) || joinedOf[e].Contains(d) || (OrganKind(d) && OrganKind(e));
                if (DeclEnd(d, e) || DeclEnd(e, d) || touchOf[d].Contains(e) || touchOf[e].Contains(d)) return true;
                return OrganKind(d) && OrganKind(e);
            }
            // a particle a of tissue d may join tissue e's block (nodes: the block's particles): the pair is declared and a lies near the junction
            bool JoinOk(int a, int d, int e, List<int> nodes)
            {
                if (!j2On || d == e || d >= B || e >= B) return true;
                Vector3 pt = _rest[a];
                if (explicitJoins)
                {
                    for (int side = 0; side < 2; side++)
                    {
                        int x0 = side == 0 ? d : e, y0 = side == 0 ? e : d;      // x0 names y0
                        if (!joinedOf[x0].Contains(y0)) continue;
                        if (hasEnd[x0]) { if ((pt - tubeEnd[x0]).sqrMagnitude <= endReach[x0] * endReach[x0]) return true; continue; }
                        // x0 is the sheet: its own particle (side 0) against the tissue's surface, or (side 1) the sheet's particles in the block against ours
                        if (side == 0) { if (NearSurf(e, pt)) return true; }
                        else foreach (int n2 in nodes) if (((_info[n2] >> 16) & 0xFFF) == e && NearSurf(d, _rest[n2])) return true;
                    }
                    return OrganKind(d) && OrganKind(e);
                }
                if (DeclEnd(d, e) && (pt - tubeEnd[d]).sqrMagnitude <= endReach[d] * endReach[d]) return true;
                if (DeclEnd(e, d) && (pt - tubeEnd[e]).sqrMagnitude <= endReach[e] * endReach[e]) return true;
                if (touchOf[d].Contains(e) || touchOf[e].Contains(d))
                {
                    float lim = sheetReach * sheetReach;
                    bool dSheet = _organs[d].Data != null && _organs[d].Data.Kind == "sheet", eSheet = _organs[e].Data != null && _organs[e].Data.Kind == "sheet";
                    if (dSheet && !eSheet) { if (NearSurf(e, pt)) return true; }
                    else if (eSheet && !dSheet) { foreach (int n2 in nodes) if (((_info[n2] >> 16) & 0xFFF) == e && NearSurf(d, _rest[n2])) return true; }
                    else foreach (int n2 in nodes) if (((_info[n2] >> 16) & 0xFFF) == e && (pt - _rest[n2]).sqrMagnitude <= lim) return true;
                }
                return OrganKind(d) && OrganKind(e);
            }
            int FreeSlot(int x0) { for (int sl = 8; sl < NR; sl++) if (nodeReg[NR * x0 + sl] < 0) return sl; return -1; }
            // one more region of fixedNodes (up to 48) and an even sample of extra (up to 16); false when either side is empty
            bool MakeBridge(List<int> fixedNodes, List<int> extra, List<int> sampled)
            {
                var bn = new List<int>(64); var bs = new List<int>(64);
                foreach (int x0 in fixedNodes) { if (bn.Count >= 48) break; int sl0 = FreeSlot(x0); if (sl0 < 0) continue; bn.Add(x0); bs.Add(sl0); }
                if (bn.Count == 0 || extra.Count == 0) return false;
                int bcap = Mathf.Min(64 - bn.Count, 16); if (bcap <= 0) return false;
                int every = (extra.Count + bcap - 1) / bcap, got = 0; sampled.Clear();
                for (int s0 = 0; s0 < extra.Count && bn.Count < 64; s0 += every)
                {
                    int x0 = extra[s0], sl0 = FreeSlot(x0);
                    if (sl0 < 0) continue;
                    bn.Add(x0); bs.Add(sl0); sampled.Add(x0); got++;
                }
                if (got == 0) return false;
                int bid = regOn.Count;
                for (int q = 0; q < 64; q++) regNodes.Add(q < bn.Count ? bn[q] : -1);
                for (int q = 0; q < bn.Count; q++) nodeReg[NR * bn[q] + bs[q]] = bid;
                regAlt.Add(-1); regAlt.Add(-1); regOn.Add(1);
                return true;
            }
            float ShareAlong(int d, Vector3 pt)
            {
                Vector3[] ln = tubeLine[d]; int best = 0; float bd = float.MaxValue;
                for (int q = 0; q < ln.Length; q++) { float dd = (ln[q] - pt).sqrMagnitude; if (dd < bd) { bd = dd; best = q; } }
                return lineArc[d][best];
            }
            void RecordPair(int d, int e, int blk, bool kept, int a)
            {
                if (d >= B || e >= B || d == e) return;
                long key = ((long)Math.Min(d, e) << 20) | (long)Math.Max(d, e);
                var dict = kept ? pairKept : pairDropped;
                if (!dict.TryGetValue(key, out HashSet<int> set)) { set = new HashSet<int>(); dict[key] = set; }
                set.Add(blk);
                if (kept && a >= 0 && tubeLine[d] != null)
                {
                    float sh = ShareAlong(d, _rest[a]); long sk = ((long)d << 20) | (long)e;
                    pairShare[sk] = pairShare.TryGetValue(sk, out Vector2 old) ? new Vector2(Mathf.Min(old.x, sh), Mathf.Max(old.y, sh)) : new Vector2(sh, sh);
                }
            }
            // a coarse tissue with an explicit Bed that BlockKeys set apart from the static parts it does not list: a region of its particles
            // and the Bed parts' of the block, so it stays glued to those
            int coarseBedBridges = 0;
            if (anyCoarseBed)
            {
                var cbData = new Dictionary<int, List<int>>(); var cbStat = new List<int>(); var cbSampled = new List<int>();
                foreach (int r in multi)
                {
                    if (blockFine[r]) continue;
                    Vector3Int b = blockOrigin[r];
                    for (int q = 0; q < 64; q++)
                    {
                        int i = b.x + (q & 3), j = b.y + ((q >> 2) & 3), k = b.z + (q >> 4);
                        tmp64[q] = i >= 0 && j >= 0 && k >= 0 && i < _nx && j < _ny && k < _nz ? _nodeAt[Idx(i, j, k)] : -1;
                    }
                    BlockKeys();
                    cbData.Clear();
                    for (int q = 0; q < 64; q++)
                        if (tmp64[q] >= 0 && keyTmp[q] >= 64 && (_info[tmp64[q]] & 255) == 1)
                        {
                            int ob = (_info[tmp64[q]] >> 16) & 0xFFF;
                            if (!cbData.TryGetValue(ob, out List<int> dl)) { dl = new List<int>(); cbData[ob] = dl; }
                            dl.Add(tmp64[q]);
                        }
                    foreach (var kv in cbData)
                    {
                        cbStat.Clear();
                        for (int q = 0; q < 64; q++)
                        {
                            int a = tmp64[q];
                            if (a >= 0 && (_info[a] & 255) != 1 && keyTmp[q] < 64 && coarseBed[kv.Key][(_info[a] >> 16) & 0xFFF] && ((_info[a] >> 10) & 63) == (_info[kv.Value[0]] >> 10 & 63)) cbStat.Add(a);
                        }
                        if (cbStat.Count > 0 && MakeBridge(kv.Value, cbStat, cbSampled)) coarseBedBridges++;
                    }
                }
            }
            // the fine lattice's blocks that hold two data tissues: kept whole where the pair is declared and near, else split
            // into one block per group of tissues that are joined (the tube against the sheet that is not its own)
            int fineSplit = 0, finePairSplit = 0; var finePairRegions = new Dictionary<long, int>();
            if (j2On && _fine != null)
            {
                var fnb = new List<int>(64); var forgs = new List<int>();
                for (int r = 0; r < whole; r++)
                {
                    if (!blockFine[r]) continue;
                    fnb.Clear(); forgs.Clear();
                    for (int q = 0; q < 64; q++)
                    {
                        int a = regNodes[r * 64 + q]; if (a < 0) continue;
                        fnb.Add(a); int ob = (_info[a] >> 16) & 0xFFF;
                        if (ob < B && !forgs.Contains(ob)) forgs.Add(ob);
                    }
                    if (forgs.Count < 2) continue;
                    var label = new int[forgs.Count]; for (int i = 0; i < label.Length; i++) label[i] = i;
                    var okm = new bool[forgs.Count, forgs.Count];
                    for (int i = 0; i < forgs.Count; i++) for (int j = i + 1; j < forgs.Count; j++)
                    {
                        int d = forgs[i], e = forgs[j]; bool okPair = false;
                        if (Declared(d, e))
                        {
                            foreach (int a in fnb) { int ob = (_info[a] >> 16) & 0xFFF; if ((ob == d && JoinOk(a, d, e, fnb)) || (ob == e && JoinOk(a, e, d, fnb))) { okPair = true; RecordPair(ob, ob == d ? e : d, r, true, a); } }
                        }
                        if (okPair) { okm[i, j] = okm[j, i] = true; int from = label[j], to = label[i]; for (int k = 0; k < label.Length; k++) if (label[k] == from) label[k] = to; }
                        else RecordPair(d, e, r, false, -1);
                    }
                    var seenLabels = new List<int>();
                    for (int i = 0; i < label.Length; i++) if (!seenLabels.Contains(label[i])) seenLabels.Add(label[i]);
                    // the regions of the block: one per group of joined tissues whose join graph is complete (a pair, or all of them
                    // when every pair is joined); where it is not (A-S and B-S joined, A-B not) one per joined pair, so A and B never
                    // share a region through S (not transitive); a tissue of several pairs (S) is in each, in spare slots
                    var specs = new List<List<int>>(); bool byPair = false;
                    foreach (int lab in seenLabels)
                    {
                        var members = new List<int>(); for (int i = 0; i < label.Length; i++) if (label[i] == lab) members.Add(i);
                        int edges = 0; for (int i = 0; i < members.Count; i++) for (int j = i + 1; j < members.Count; j++) if (okm[members[i], members[j]]) edges++;
                        if (members.Count <= 2 || edges == members.Count * (members.Count - 1) / 2) specs.Add(members);
                        else
                        {
                            byPair = true;
                            for (int i = 0; i < members.Count; i++) for (int j = i + 1; j < members.Count; j++)
                                if (okm[members[i], members[j]])
                                {
                                    specs.Add(new List<int> { members[i], members[j] });
                                    long pk = ((long)Math.Min(forgs[members[i]], forgs[members[j]]) << 20) | (long)Math.Max(forgs[members[i]], forgs[members[j]]);
                                    finePairRegions[pk] = finePairRegions.TryGetValue(pk, out int pc) ? pc + 1 : 1;
                                }
                        }
                    }
                    if (specs.Count < 2) continue;
                    var snapshot = new int[64]; for (int q = 0; q < 64; q++) snapshot[q] = regNodes[r * 64 + q];
                    // each particle is in exactly one region of the block (its base slot, no spare slots taken: the mixed stage's glue
                    // and the bridges need them): a particle of a tissue in several pair-regions (the sheet) goes to the region whose
                    // other tissue lies nearer to it; its 8 overlapping blocks connect it to the others
                    var specOf = new int[64];
                    for (int q = 0; q < 64; q++)
                    {
                        specOf[q] = -1;
                        int a = snapshot[q]; if (a < 0) continue;
                        int idx = forgs.IndexOf((_info[a] >> 16) & 0xFFF); if (idx < 0) continue;
                        float best = float.MaxValue;
                        for (int si = 0; si < specs.Count; si++)
                        {
                            if (!specs[si].Contains(idx)) continue;
                            float dmin = 0f;
                            if (specs[si].Count == 2 && byPair)
                            {
                                int other = forgs[specs[si][0] == idx ? specs[si][1] : specs[si][0]];
                                dmin = float.MaxValue;
                                foreach (int n2 in fnb) if (((_info[n2] >> 16) & 0xFFF) == other) dmin = Mathf.Min(dmin, (_rest[a] - _rest[n2]).sqrMagnitude);
                            }
                            if (dmin < best) { best = dmin; specOf[q] = si; }
                        }
                    }
                    for (int q = 0; q < 64; q++) if (specOf[q] > 0) regNodes[r * 64 + q] = -1;
                    for (int si = 1; si < specs.Count; si++)
                    {
                        int id = regOn.Count;
                        for (int q = 0; q < 64; q++)
                        {
                            int a = snapshot[q];
                            bool mine = a >= 0 && specOf[q] == si;
                            regNodes.Add(mine ? a : -1);
                            if (mine) for (int sl = 0; sl < NR; sl++) if (nodeReg[NR * a + sl] == r) { nodeReg[NR * a + sl] = id; break; }
                        }
                        regAlt.Add(-1); regAlt.Add(-1); regOn.Add(1);
                    }
                    if (byPair) finePairSplit++;
                    fineSplit++;
                }
            }
            // Where the fine tissues lie on an organ of the world's lattice (the peritoneum on the liver, the duct at the
            // gall bladder's neck), that organ's blocks take some of their particles in: one fit for both, so they hold
            // to each other both ways until a cut parts them, as the tissues of one lattice do.
            int mixedBlocks = 0, mixedNodes = 0;
            if (_fine != null)
            {
                Lat f = _fine;
                bool anyNarrow = false;
                for (int oi = 0; oi < B; oi++) if (_organs[oi].Fine && _organs[oi].Data != null && _organs[oi].Data.Narrow && bedOk[oi] != null) anyNarrow = true;
                var inCube = new List<int>(); var heldBack = new List<int>(); var statHere = new List<int>(); var statNodes = new List<int>(); var dataNodesHere = new List<int>(); var dataOrgs = new List<int>(); var heldOrgs = new List<int>(); var heldStat = new List<bool>(); var heldMask = new List<int>(); var sampledNodes = new List<int>();
                for (int r = 0; r < whole; r++)
                {
                    if (blockFine[r]) continue;
                    int free = 0, cls = -1;
                    for (int q = 0; q < 64; q++) { int a = regNodes[r * 64 + q]; if (a < 0) free++; else if (cls < 0) cls = (_info[a] >> 10) & 63; }
                    // J3: a Narrow sheet (no pins: held by glue to its far part, its Bed) is taken into the blocks of that organ
                    // whatever the organ's class; every other tissue only into class 1's
                    if (free == 0 || (cls != 1 && (!anyNarrow || cls < 0))) continue;
                    Vector3Int b = blockOrigin[r];
                    Vector3 lo3 = _coarse.Origin + new Vector3(b.x, b.y, b.z) * h - Vector3.one * (0.25f * h), hi3 = lo3 + Vector3.one * (3.5f * h);
                    int i0 = Mathf.Max(0, Mathf.CeilToInt((lo3.x - f.Origin.x) / f.H)), i1 = Mathf.Min(f.Nx - 1, Mathf.FloorToInt((hi3.x - f.Origin.x) / f.H));
                    int j0 = Mathf.Max(0, Mathf.CeilToInt((lo3.y - f.Origin.y) / f.H)), j1 = Mathf.Min(f.Ny - 1, Mathf.FloorToInt((hi3.y - f.Origin.y) / f.H));
                    int k0 = Mathf.Max(0, Mathf.CeilToInt((lo3.z - f.Origin.z) / f.H)), k1 = Mathf.Min(f.Nz - 1, Mathf.FloorToInt((hi3.z - f.Origin.z) / f.H));
                    if (i0 > i1 || j0 > j1 || k0 > k1) continue;
                    // the static organs this block holds (glue), and whether it holds a data tissue's particles
                    statHere.Clear(); statNodes.Clear(); dataNodesHere.Clear(); dataOrgs.Clear(); int dataHere = 0;
                    for (int q = 0; q < 64; q++)
                    {
                        int a = regNodes[r * 64 + q]; if (a < 0) continue;
                        if ((_info[a] & 255) == 1) { dataHere++; dataNodesHere.Add(a); int dob = (_info[a] >> 16) & 0xFFF; if (!dataOrgs.Contains(dob)) dataOrgs.Add(dob); }
                        else { int so = (_info[a] >> 16) & 0xFFF; if (!statHere.Contains(so)) statHere.Add(so); statNodes.Add(a); }
                    }
                    inCube.Clear(); heldBack.Clear(); heldStat.Clear(); heldMask.Clear();
                    for (int k = k0; k <= k1; k++) for (int j = j0; j <= j1; j++) for (int i = i0; i <= i1; i++)
                    {
                        int a = f.NodeAt[i + f.Nx * (j + f.Ny * k)];
                        if (a < 0) continue;
                        int dOrg = (_info[a] >> 16) & 0xFFF;
                        // a fine tissue lying on a static organ of this block that is not in its Bed only collides with it
                        bool[] okBed = bedOk[dOrg];
                        bool pass = true;
                        if (cls != 1)
                        {
                            // a block of another class: only a Narrow sheet whose Bed holds a static organ here, within its reach
                            WorldTissue nt = dOrg < B ? _organs[dOrg].Data : null;
                            if (nt == null || !nt.Narrow || okBed == null) continue;
                        }
                        if (okBed != null && statHere.Count > 0)
                        {
                            pass = false; foreach (int so in statHere) if (okBed[so]) { pass = true; break; }
                            // a tube attached only at its end (GlueReach): glued only where it lies within that reach (and half a
                            // lattice spacing, the organ's particles being that coarse) of the Bed organ's particles
                            float reach = pass ? bedReach[dOrg] : 0f;
                            if (reach > 0f)
                            {
                                float lim = reach + 0.5f * h; lim *= lim; pass = false;
                                foreach (int sn in statNodes) if (okBed[(_info[sn] >> 16) & 0xFFF] && (_rest[a] - _rest[sn]).sqrMagnitude <= lim) { pass = true; break; }
                            }
                        }
                        // J2: nor does it join a data tissue of this block it is not declared to, or not near the junction of; the
                        // ones it passes are in its mask (by index in dataOrgs)
                        bool dataBad = false; int mask = 0;
                        for (int ei = 0; ei < dataOrgs.Count; ei++)
                        {
                            int e = dataOrgs[ei];
                            if (e == dOrg) { mask |= 1 << ei; continue; }
                            if (JoinOk(a, dOrg, e, dataNodesHere)) mask |= 1 << ei;
                            else { dataBad = true; RecordPair(dOrg, e, r, false, -1); }
                        }
                        if (cls != 1 && !pass) continue;
                        if (pass && !dataBad) inCube.Add(a); else { heldBack.Add(a); heldStat.Add(pass); heldMask.Add(mask); }
                    }
                    if (heldBack.Count > 0)
                    {
                        for (int hx = 0; hx < heldBack.Count; hx++)
                        {
                            if (heldStat[hx]) continue;
                            int dOrgan = (_info[heldBack[hx]] >> 16) & 0xFFF;
                            foreach (int so in statHere)
                            {
                                if (bedOk[dOrgan] == null || (bedOk[dOrgan][so] && bedReach[dOrgan] <= 0f)) continue;
                                long lk = ((long)dOrgan << 20) | (long)so;
                                if (!leftOut.TryGetValue(lk, out HashSet<int> lb)) { lb = new HashSet<int>(); leftOut[lk] = lb; }
                                lb.Add(r);
                            }
                        }
                        heldOrgs.Clear();
                        foreach (int a in heldBack) { int d0 = (_info[a] >> 16) & 0xFFF; if (!heldOrgs.Contains(d0)) heldOrgs.Add(d0); }
                        foreach (int d0 in heldOrgs)
                        {
                            // (1) the data tissues of the block the held-back tissue passed its join test for (the gall bladder for the
                            // duct) still hold the nodes that passed, without the static organ: a region of their particles and the nodes'
                            for (int ei = 0; ei < dataOrgs.Count; ei++)
                            {
                                int e = dataOrgs[ei]; if (e == d0) continue;
                                var eNodes = new List<int>(); var passed = new List<int>();
                                foreach (int dn in dataNodesHere) if (((_info[dn] >> 16) & 0xFFF) == e) eNodes.Add(dn);
                                for (int hx = 0; hx < heldBack.Count; hx++)
                                    if (((_info[heldBack[hx]] >> 16) & 0xFFF) == d0 && (heldMask[hx] & (1 << ei)) != 0) passed.Add(heldBack[hx]);
                                if (passed.Count == 0 || eNodes.Count == 0) continue;
                                if (MakeBridge(eNodes, passed, sampledNodes)) { bridgeBlocks++; foreach (int sa in sampledNodes) RecordPair(d0, e, r, true, sa); }
                            }
                            // (2) the nodes that passed their Bed but failed a data join keep their static glue: a region of the Bed
                            // organs' particles and the nodes', without the data organ
                            var okNodes = new List<int>();
                            for (int hx = 0; hx < heldBack.Count; hx++) if (heldStat[hx] && ((_info[heldBack[hx]] >> 16) & 0xFFF) == d0) okNodes.Add(heldBack[hx]);
                            if (okNodes.Count > 0 && statNodes.Count > 0)
                            {
                                var bedNodes = new List<int>();
                                foreach (int sn in statNodes) if (bedOk[d0] == null || bedOk[d0][(_info[sn] >> 16) & 0xFFF]) bedNodes.Add(sn);
                                if (MakeBridge(bedNodes, okNodes, sampledNodes)) staticBridgeBlocks++;
                            }
                        }
                    }
                    if (inCube.Count == 0) continue;
                    int cap = Mathf.Min(free, 16), every = (inCube.Count + cap - 1) / cap, q0 = 0; bool any = false;
                    for (int s = 0; s < inCube.Count; s += every)
                    {
                        int a = inCube[s], slot = -1;
                        for (int sl = 8; sl < NR; sl++) if (nodeReg[NR * a + sl] < 0) { slot = sl; break; }
                        if (slot < 0) continue;
                        while (q0 < 64 && regNodes[r * 64 + q0] >= 0) q0++;
                        if (q0 >= 64) break;
                        regNodes[r * 64 + q0] = a; nodeReg[NR * a + slot] = r; mixedNodes++; any = true;
                        { int d1 = (_info[a] >> 16) & 0xFFF; foreach (int e1 in dataOrgs) if (e1 != d1) RecordPair(d1, e1, r, true, a); }
                    }
                    if (any) mixedBlocks++;
                }
            }
            // the glue the tissue bed releases: the blocks that hold the main body (the gall bladder) and another organ
            int solid = regOn.Count;
            for (int r = 0; r < solid; r++)
            {
                bool g1 = false, g2 = false;
                // data mode: the glue of every data tissue (an organ below _bodyCount with Data), not only organ 0's
                for (int q = 0; q < 64; q++)
                {
                    int a = regNodes[r * 64 + q];
                    if (a < 0) continue;
                    if ((_info[a] & 255) == 1)
                    {
                        int ob = (_info[a] >> 16) & 0xFFF;
                        if (_dataMode ? ob < _bodyCount && _bodies[ob].Data != null : ob == 0) g1 = true;
                    }
                    else g2 = true;
                }
                if (g1 && g2) crossOf.Add(r);
            }
            _crossRegs = crossOf.ToArray();
            // the glue per data tissue, by static organ (the log; data-to-data shared blocks are not glue and not counted here)
            {
                var glueOf = new Dictionary<long, HashSet<int>>();
                var dOrgans = new List<int>(); var sOrgans = new List<int>();
                foreach (int r in crossOf)
                {
                    dOrgans.Clear(); sOrgans.Clear();
                    for (int q = 0; q < 64; q++)
                    {
                        int a = regNodes[r * 64 + q]; if (a < 0) continue;
                        int ob = (_info[a] >> 16) & 0xFFF;
                        if ((_info[a] & 255) == 1) { if (!dOrgans.Contains(ob)) dOrgans.Add(ob); }
                        else if (!sOrgans.Contains(ob)) sOrgans.Add(ob);
                    }
                    foreach (int dOb in dOrgans) foreach (int sOb in sOrgans)
                    {
                        long gk = ((long)dOb << 20) | (long)sOb;
                        if (!glueOf.TryGetValue(gk, out HashSet<int> gb)) { gb = new HashSet<int>(); glueOf[gk] = gb; }
                        gb.Add(r);
                    }
                }
                for (int oi = 0; oi < B; oi++)
                {
                    if (_organs[oi].Data == null) continue;
                    var to = new List<string>(); var out0 = new List<string>();
                    for (int si = B; si < _organs.Count; si++)
                    {
                        long key = ((long)oi << 20) | (long)si;
                        if (glueOf.TryGetValue(key, out HashSet<int> gset)) to.Add(_organs[si].Name + " " + gset.Count + " blocks");
                        if (leftOut.TryGetValue(key, out HashSet<int> lset)) out0.Add(_organs[si].Name + " " + lset.Count + " blocks");
                    }
                    if (coarseBed[oi] != null && _organs[oi].Data.Bed != null && _organs[oi].Data.Bed.Length > 0)
                    {
                        // an explicit Bed (an organ's): the glue blocks of each part it names, and an error for one that gives none
                        var perPart = new List<string>(); int declaredGlue = 0; var zeroParts = new List<string>();
                        foreach (string pat in _organs[oi].Data.Bed)
                        {
                            var blocksOf = new HashSet<int>(); bool inWorld = false;
                            for (int si = B; si < _organs.Count; si++)
                            {
                                if (!BedMatches(_organs[si].Name, pat)) continue;
                                inWorld = true;
                                if (glueOf.TryGetValue(((long)oi << 20) | (long)si, out HashSet<int> pb)) blocksOf.UnionWith(pb);
                            }
                            perPart.Add(pat + " " + blocksOf.Count);
                            declaredGlue += blocksOf.Count;
                            if (blocksOf.Count == 0) zeroParts.Add(pat + (inWorld ? " (in the world, not touching)" : " (not in the world)"));
                            if (blocksOf.Count == 0)
                                Debug.LogError("[Surgeo] Dissect world: '" + _organs[oi].Name + "' lists " + pat + " in its Bed but is glued to it by 0 blocks: " + (inWorld ? "it is in the world but does not touch the tissue (or its class-1 blocks hold no free slot)." : "no static organ of the world is named so (add it to -surgeo-dissect-world-organs: a Bed part must be class 1)."));
                        }
                        Debug.Log("[Surgeo] Dissect world: '" + _organs[oi].Name + "' has an explicit Bed; glue blocks per part: " + string.Join(", ", perPart) + ".");
                        // a declared Bed with no glue at all is a false pass for the release and the bag (nothing to let go, nothing to tear): the
                        // build fails (parts of a long list, the liver's other segments, may lie off the organ: those are only logged above)
                        if (declaredGlue == 0)
                            Surgeo.Runtime.SurgeoPlayerAutomation.FailFast("[Surgeo] Dissect world: '" + _organs[oi].Name + "' declares a Bed but is glued to none of it (0 blocks): " + string.Join("; ", zeroParts) + ". A Bed part must be a mesh of the scene's OrganGive and in -surgeo-dissect-world-organs.");
                    }
                    {
                        int built = 0;
                        for (int si = B; si < _organs.Count; si++) if (glueOf.TryGetValue(((long)oi << 20) | (long)si, out HashSet<int> gb0)) built += gb0.Count;
                        _glueAtBuild[oi] = built;
                    }
                    if (_organs[oi].Data.Narrow)
                    {
                        int narrowTotal = 0;
                        for (int si = B; si < _organs.Count; si++)
                            if (glueOf.TryGetValue(((long)oi << 20) | (long)si, out HashSet<int> ng)) { narrowTotal += ng.Count; Debug.Log("[Surgeo] Dissect world: narrow sheet '" + _organs[oi].Name + "' glued to " + _organs[si].Name + " (class " + _organs[si].Class + ") by " + ng.Count + " blocks."); }
                        if (narrowTotal == 0) Debug.LogWarning("[Surgeo] Dissect world: narrow sheet '" + _organs[oi].Name + "' is glued to nothing (no pins, no glue to its far part): it is held by nothing.");
                    }
                    Debug.Log("[Surgeo] Dissect world: glue: '" + _organs[oi].Name + "' " + (to.Count == 0 ? "to none" : "to " + string.Join(", ", to)) + (out0.Count > 0 ? "; left out (touching, not attached): " + string.Join(", ", out0) : "") + (bedOk[oi] != null ? " (Bed: " + (_organs[oi].Data.Bed != null && _organs[oi].Data.Bed.Length > 0 ? string.Join(", ", _organs[oi].Data.Bed) : "none") + ")" : "") + ".");
                }
                if (j2On)
                {
                    var pairKeys = new List<long>(pairKept.Keys); foreach (long pk in pairDropped.Keys) if (!pairKept.ContainsKey(pk)) pairKeys.Add(pk); pairKeys.Sort();
                    foreach (long key in pairKeys)
                    {
                        int pa = (int)(key >> 20), pb = (int)(key & 0xFFFFF);
                        int kept0 = pairKept.TryGetValue(key, out HashSet<int> ks) ? ks.Count : 0, drop0 = pairDropped.TryGetValue(key, out HashSet<int> ds) ? ds.Count : 0;
                        string range = "";
                        foreach (int tb in new[] { pa, pb })
                            if (pairShare.TryGetValue(((long)tb << 20) | (long)(tb == pa ? pb : pa), out Vector2 sr)) range += "; where it joins '" + _organs[tb].Name + "' lies at " + sr.x.ToString("0.00") + " to " + sr.y.ToString("0.00") + " of its length";
                        Debug.Log("[Surgeo] Dissect world: joins: '" + _organs[pa].Name + "' and '" + _organs[pb].Name + "': " + kept0 + " blocks kept, " + drop0 + " dropped as contact only" + (Declared(pa, pb) ? " (declared)" : " (not declared)") + range + ".");
                    }
                    Debug.Log("[Surgeo] Dissect world: joins: " + fineSplit + " fine-lattice blocks split between tissues that are not joined here.");
                    foreach (var kv in finePairRegions) Debug.Log("[Surgeo] Dissect world: joins: '" + _organs[(int)(kv.Key >> 20)].Name + "' and '" + _organs[(int)(kv.Key & 0xFFFFF)].Name + "': " + kv.Value + " fine-block regions of their own (the block also holds a tissue they are each joined to, not to each other; a particle of that tissue is in the region of the nearer one).");
                    Debug.Log("[Surgeo] Dissect world: joins: fine blocks split by pair (non-transitive): " + finePairSplit + "; no spare slot taken (each particle keeps its base slot)" + ".");
                }
                else Debug.Log("[Surgeo] Dissect world: joins: the scene predates BedSet; data tissues join wherever they touch (as before).");
                if (coarseBedBridges > 0) Debug.Log("[Surgeo] Dissect world: " + coarseBedBridges + " blocks keep a tissue with an explicit Bed glued to its Bed parts where it also touches parts it does not list.");
                if (staticBridgeBlocks > 0) Debug.Log("[Surgeo] Dissect world: " + staticBridgeBlocks + " blocks keep a tissue glued to its Bed organ where it failed a data join (a region of the Bed organ's particles and the tissue's, without the data organ).");
                if (bridgeBlocks > 0) Debug.Log("[Surgeo] Dissect world: " + bridgeBlocks + " blocks keep a held-back tissue joined to the data tissues of a block that also holds a static organ (the duct to the gall bladder), without that organ.");
            }
            foreach (int r in crossOf)
            {
                for (int part = 0; part < 2; part++)
                {
                    int id = regOn.Count;
                    for (int q = 0; q < 64; q++)
                    {
                        int a = regNodes[r * 64 + q];
                        regNodes.Add(a >= 0 && ((_info[a] & 255) == 1) == (part == 0) ? a : -1);
                    }
                    regAlt[2 * r + part] = id;
                    regAlt.Add(-1); regAlt.Add(-1); regOn.Add(0);
                }
            }
            _regionsBase = regOn.Count;
            if (s_CutRegionB)
            {
                // -surgeo-world-cut-region-b: spare blocks (off, no particles) for the blocks a cut makes of the particles it parts from a block
                // (xpbd_3d_lsm_region_cut_cs.glsl:356, :439: the paper too has a fixed region buffer and skips the cut when it is full)
                int spare = Mathf.Max(64, (int)Arg("-surgeo-world-cut-region-b-spare", 4096f));
                for (int sp = 0; sp < spare; sp++)
                {
                    for (int q = 0; q < 64; q++) regNodes.Add(-1);
                    regAlt.Add(-1); regAlt.Add(-1); regOn.Add(0);
                }
                _regSpareNext = _regionsBase; _regSpareEnd = regOn.Count;
            }
            _regions = regOn.Count;
            _regOn = regOn.ToArray();
            _regBand = new int[_regions];
            var regRestMean = new Vector3[_regions]; var regMass = new float[_regions]; var regInvAqq = new float3x3[_regions];
            var regQ = new float4[_regions]; var regF = new float3x3[_regions]; var regXMean = new Vector3[_regions];
            for (int r = 0; r < _regions; r++)
            {
                Vector3 mean = Vector3.zero; int count = 0;
                for (int q = 0; q < 64; q++) { int a = regNodes[r * 64 + q]; if (a >= 0) { mean += _rest[a]; count++; } }
                if (count > 0) mean /= count;
                float3x3 aqq = float3x3.zero;
                for (int q = 0; q < 64; q++)
                {
                    int a = regNodes[r * 64 + q]; if (a < 0) continue;
                    float3 d = _rest[a] - mean;
                    aqq += new float3x3(d * d.x, d * d.y, d * d.z);
                }
                regRestMean[r] = mean; regMass[r] = Mathf.Max(1, count); regInvAqq[r] = PseudoInverse(aqq);
                regQ[r] = new float4(0, 0, 0, 1); regF[r] = float3x3.identity; regXMean[r] = mean;
                _regBand[r] = -1;
            }

            // ---- the tissue bed: off (the shared blocks hold the body); its bands of release go to the blocks
            foreach (TissueBed bed in FindObjectsByType<TissueBed>(FindObjectsSortMode.None))
                if (body != null && (bed.Body == body || (bed.Layered != null && bed.Layered.Body == body))) { _bed = bed; break; }
            if (_bed != null)
            {
                _bed.Suspended = true;
                int bands = Mathf.Max(1, _bed.Bands);
                Vector3[] line = _bed.Line;
                var arc = new float[line.Length];
                for (int i = 1; i < line.Length; i++) arc[i] = arc[i - 1] + Vector3.Distance(line[i - 1], line[i]);
                float total = line.Length > 1 ? Mathf.Max(1e-6f, arc[line.Length - 1]) : 1f;
                foreach (int r in crossOf)
                {
                    Vector3 c = Vector3.zero; int cnt = 0;
                    for (int q = 0; q < 64; q++) { int a = regNodes[r * 64 + q]; if (a >= 0 && (_info[a] & 255) == 1) { c += _rest[a]; cnt++; } }
                    c /= Mathf.Max(1, cnt);
                    Vector3 local = _bed.Space != null ? _bed.Space.InverseTransformPoint(c) : c;
                    float best = float.MaxValue, at = 0f;
                    for (int i = 0; i + 1 < line.Length; i++)
                    {
                        Vector3 ab = line[i + 1] - line[i];
                        float u = Mathf.Clamp01(Vector3.Dot(local - line[i], ab) / Mathf.Max(1e-10f, ab.sqrMagnitude));
                        float d = (line[i] + ab * u - local).sqrMagnitude;
                        if (d < best) { best = d; at = (arc[i] + u * ab.magnitude) / total; }
                    }
                    _regBand[r] = Mathf.Clamp((int)(at * bands), 0, bands - 1);
                }
            }
            else foreach (int r in crossOf) _regBand[r] = 0;
            _releasedSeen = 0f;

            // ---- the anatomy that is not in the world: two fields, and how deep each particle lies in them as built
            _box = new Bounds((lo + hi) * 0.5f, hi - lo);
            Bounds fieldBox = _box; fieldBox.Expand(2f * 0.03f);
            _otherMeshes.Clear();
            foreach (MeshFilter f in give.Organs) if (f != null && !ClaimsStatic(f.name)) _otherMeshes.Add(f);
            _others = new StaticDistanceField { BackgroundWorkers = 4 };
            GatherOthers(fieldBox);
            _others.Build(_corners, _fronts, fieldBox, _ids, _idVertices);
            int otherTris = _corners.Count / 3;
            FindBlends();
            _fieldHash = OthersHash(); _fieldFrame = Time.frameCount;
            MeshFilter liningFilter = give.Lining != null ? give.Lining : (give.Clearance != null && give.Clearance.Static.Count > 0 ? give.Clearance.Static[0] : null);
            int liningTris = 0;
            if (liningFilter != null && liningFilter.sharedMesh != null && liningFilter.sharedMesh.isReadable)
            {
                _lining = new StaticDistanceField { Band = 0.010f, CarryInside = false };
                GatherMesh(liningFilter, fieldBox, 1f, true);
                liningTris = _corners.Count / 3;
                if (liningTris > 0) _lining.Build(_corners, _fronts, fieldBox, _ids, _idVertices);
                else { _lining.Dispose(); _lining = null; }
            }
            var baseA = new float[n]; var baseB = new float[n];
            var readB = new float[n];
            int pinned = 0, deepA = 0, deepB = 0;
            for (int a = 0; a < n; a++)
            {
                float3 w = _rest[a];
                if (_others.Ready && StaticDistanceField.SampleGradient(_others.Dist, _others.Origin, _others.Dims, _others.Cell, w, out float da, out float3 ga) && da < 0f) { baseA[a] = -da; if (-da > 0.001f) deepA++; }
                readB[a] = 1f;
                if (_lining != null && _lining.Ready && StaticDistanceField.SampleGradient(_lining.Dist, _lining.Origin, _lining.Dims, _lining.Cell, w, out float db, out float3 gb))
                {
                    readB[a] = db;
                    if (db < 0f) { baseB[a] = -db; if (-db > 0.001f) deepB++; }
                }
            }
            // Deeper behind the lining than its field's band the field reads gas (not a distance): a particle there is
            // let go by it. Found from the particles just inside the band's far side, through their neighbours that read
            // far gas. Without this the liver's inside was pushed about by the field and clumped (runs dw1, dw2).
            int deepLet = 0;
            {
                var queue = new Queue<int>();
                var let = new bool[n];
                for (int a = 0; a < nc; a++)
                {
                    if (readB[a] > -0.005f) continue;
                    queue.Enqueue(a);
                }
                while (queue.Count > 0)
                {
                    int a = queue.Dequeue();
                    int c = cellOf[a]; int i = c % _nx, j = (c / _nx) % _ny, k = c / (_nx * _ny);
                    for (int q = 0; q < 6; q++)
                    {
                        int ii = i + (q == 0 ? 1 : q == 1 ? -1 : 0), jj = j + (q == 2 ? 1 : q == 3 ? -1 : 0), kk = k + (q == 4 ? 1 : q == 5 ? -1 : 0);
                        if (ii < 0 || jj < 0 || kk < 0 || ii >= _nx || jj >= _ny || kk >= _nz) continue;
                        int b = _nodeAt[Idx(ii, jj, kk)];
                        if (b < 0 || let[b] || readB[b] < 0.0085f) continue;
                        let[b] = true; baseB[b] = 10f; deepLet++;
                        queue.Enqueue(b);
                    }
                }
            }
            // anchors: a static organ's particle whose free side is tissue behind the lining (not another organ) stays
            var pin = new bool[n];
            int surface = 0;
            int maxClass = 1;
            foreach (Organ o in _organs) maxClass = Mathf.Max(maxClass, o.Class);
            var pinnedC = new int[maxClass + 1]; var surfaceC = new int[maxClass + 1]; var nodesC = new int[maxClass + 1];
            // -surgeo-world-sheet-join 1 (T9b): a joined slab leaves its class's pins as they are without it. Its particles are not counted for the quota
            // or the fallback and keep only the lining rule's pins; to the others a slab cell is a free side, as it was before the slab took it. Null: as before.
            bool[] slabP = SheetJoinedParticles(n);
            for (int a = 0; a < nc; a++) if ((_info[a] & 255) == 2 && (slabP == null || !slabP[a])) nodesC[(_info[a] >> 10) & 63]++;
            if (_lining != null)
                for (int a = 0; a < nc; a++)
                {
                    if ((_info[a] & 255) != 2) continue;
                    int c = cellOf[a]; int i = c % _nx, j = (c / _nx) % _ny, k = c / (_nx * _ny);
                    bool edge = false;
                    for (int q = 0; q < 6 && !pin[a]; q++)
                    {
                        int di = q == 0 ? 1 : q == 1 ? -1 : 0, dj = q == 2 ? 1 : q == 3 ? -1 : 0, dk = q == 4 ? 1 : q == 5 ? -1 : 0;
                        int ii = i + di, jj = j + dj, kk = k + dk;
                        if (ii >= 0 && jj >= 0 && kk >= 0 && ii < _nx && jj < _ny && kk < _nz && _nodeAt[Idx(ii, jj, kk)] >= 0 && (slabP == null || slabP[a] || !slabP[_nodeAt[Idx(ii, jj, kk)]])) continue;
                        edge = true;
                        float3 w = _rest[a] + new Vector3(di, dj, dk) * h;
                        if (!StaticDistanceField.Sample(_lining.Dist, _lining.Origin, _lining.Dims, _lining.Cell, w, out float dl) || dl > -0.4f * h) continue;
                        if (StaticDistanceField.Sample(_others.Dist, _others.Origin, _others.Dims, _others.Cell, w, out float dorg) && dorg < 0.2f * h) continue;
                        if (PinUnderSkips(a, n, di, dj, dk)) continue;      // -surgeo-dissect-world-pin-under 1 (DissectWorld.PinUnder.cs); off: never
                        pin[a] = true;
                    }
                    if (edge) { surface++; if (slabP == null || !slabP[a]) surfaceC[(_info[a] >> 10) & 63]++; }
                    if (pin[a]) { pinned++; if (slabP == null || !slabP[a]) pinnedC[(_info[a] >> 10) & 63]++; }
                }
            string pinHow = "their free side behind the lining";
            PinUnderLog(pin, n);
            int staticNodes = n;
            for (int bi = 0; bi < B; bi++) staticNodes -= _organs[bi].Nodes;
            for (int cl = 1; cl <= maxClass; cl++)
            {
                if (nodesC[cl] == 0 || pinnedC[cl] >= (PinUnder ? 8 : Mathf.Max(8, surfaceC[cl] / 50))) continue;
                // none found that way: the fifth of this body's particles farthest from the gall bladder stays
                Vector3 cb = Vector3.zero, cs = Vector3.zero; int nb = 0, ns = 0;
                for (int a = 0; a < n; a++)
                {
                    if ((_info[a] & 255) == 1) { cb += _rest[a]; nb++; }
                    else if (((_info[a] >> 10) & 63) == cl && (slabP == null || !slabP[a])) { cs += _rest[a]; ns++; }
                }
                cb /= Mathf.Max(1, nb); cs /= Mathf.Max(1, ns);
                Vector3 dir = (cs - cb).normalized;
                var along = new List<float>(ns);
                for (int a = 0; a < n; a++) if ((_info[a] & 255) != 1 && ((_info[a] >> 10) & 63) == cl && (slabP == null || !slabP[a])) along.Add(Vector3.Dot(_rest[a] - cb, dir));
                along.Sort();
                float cut = along.Count > 0 ? along[(int)(along.Count * 0.8f)] : 0f;
                int got = 0;
                for (int a = 0; a < n; a++)
                {
                    if ((_info[a] & 255) == 1 || ((_info[a] >> 10) & 63) != cl || (slabP != null && slabP[a])) continue;
                    pin[a] = Vector3.Dot(_rest[a] - cb, dir) >= cut;
                    if (pin[a]) got++;
                }
                pinHow += "; body " + cl + ": the fifth farthest from the gall bladder (" + got + "; only " + pinnedC[cl] + " lay with their free side behind the lining)";
                pinnedC[cl] = got;
            }
            SheetJoinPinLog(pin, slabP);      // T9b: the joined slabs' own pins (none with the join off)
            SheetRootPins(pin, baseA, 0.25f * h);      // -surgeo-world-sheet-root 1: a slab's particles embedded over h/4 deep in the anatomy not in the world are pinned
            // the lining's particles all go with the wall; a thin vessel's particles (fine lattice) stay where no particle of
            // the liver's body is within two spacings (its run on to the duodenum or the aorta, which are not in the world)
            int liningNodes = 0, finePinned = 0;
            for (int a = 0; a < nc; a++) if ((_info[a] & 255) == 3) { pin[a] = true; liningNodes++; }
            if (_fine != null)
                for (int a = nc; a < n; a++)
                {
                    if ((_info[a] & 255) == 1) continue;
                    if (s_AddNames != null && s_AddNames.Length > 0) { int fo = (_info[a] >> 16) & 0xFFF; if (fo < _organs.Count && _organs[fo].Group == 2 && AddIndex(_organs[fo].Name) >= 0) continue; }
                    Vector3 g = (_rest[a] - _coarse.Origin) / h;
                    int ci = Mathf.RoundToInt(g.x), cj = Mathf.RoundToInt(g.y), ck = Mathf.RoundToInt(g.z);
                    bool near = false;
                    for (int kk = ck - 2; kk <= ck + 2 && !near; kk++) for (int jj = cj - 2; jj <= cj + 2 && !near; jj++) for (int ii = ci - 2; ii <= ci + 2 && !near; ii++)
                    {
                        if (ii < 0 || jj < 0 || kk < 0 || ii >= _coarse.Nx || jj >= _coarse.Ny || kk >= _coarse.Nz) continue;
                        int b = _coarse.NodeAt[ii + _coarse.Nx * (jj + _coarse.Ny * kk)];
                        if (b >= 0 && ((_info[b] >> 10) & 63) == 1 && (_info[b] & 255) != 3) near = true;
                    }
                    if (!near) { pin[a] = true; finePinned++; }
                }
            // the rims the old bodies were pinned at on the wall (SheetAnchors with nothing to follow: the nodule's patch held at
            // its edge): the world's particles there are pinned instead and go with the lining's blends (below), and the old
            // pins are left out of the solver. Before, the surgery script moved the pins' targets with the gas from C#, a
            // hold set from the scene's state a frame late, which the dissect thread found makes the world jitter.
            _pinOwners.Clear();
            var rimNodes = new List<int>();
            string rimHow = "";
            if (!SurgeoCommandLine.Has("-surgeo-dissect-world-pin-holds"))
                for (int bi = 0; bi < B; bi++)
                {
                    float spc = _organs[bi].Fine && _fine != null ? _fine.H : h;
                    float reach;
                    Vector3[] pts;
                    WorldTissue dtis = _organs[bi].Data;
                    if (dtis != null)
                    {
                        // a data tissue's own pins (option C): where it goes on into the patient
                        if (dtis.Pinned == null || dtis.Pinned.Length == 0) continue;
                        reach = Mathf.Max(dtis.PinRadius + spc, 3f * spc);
                        pts = dtis.Pinned;
                    }
                    else
                    {
                        SheetAnchors sa = _organs[bi].Body != null ? _organs[bi].Body.GetComponent<SheetAnchors>() : null;
                        if (sa == null || sa.Follow != null || sa.Pinned == null || sa.Pinned.Length == 0) continue;
                        reach = Mathf.Max(sa.Radius + spc, 3f * spc);
                        pts = new Vector3[sa.Pinned.Length];
                        for (int k = 0; k < pts.Length; k++) pts[k] = sa.Space != null ? sa.Space.TransformPoint(sa.Pinned[k]) : sa.Pinned[k];
                        _pinOwners.Add(sa.PinOwner);
                    }
                    float reach2 = reach * reach;
                    int got = 0;
                    for (int a = 0; a < n; a++)
                    {
                        if (((_info[a] >> 16) & 0xFFF) != bi || pin[a]) continue;
                        foreach (Vector3 w in pts) if ((_rest[a] - w).sqrMagnitude <= reach2) { pin[a] = true; rimNodes.Add(a); got++; break; }
                    }
                    rimHow += " '" + _organs[bi].Name + "' " + got + " particles within " + (reach * 1e3f).ToString("0.0") + " mm of its " + pts.Length + " rim points;";
                }
            pinned = 0;
            for (int a = 0; a < n; a++) if (pin[a]) pinned++;

            // ---- the bodies the table's tilt slides (the colon, the stomach): the tilt's blend gives each particle the
            // way it goes; the anchors go all of it, the rest are drawn that way gently (a pull with a ceiling, standing in
            // for gravity on the tilted table) and collide as they go
            var driveBlends = new List<MeshBlend>(); var driveD = new List<Vector3[]>();
            int driven = 0;
            {
                var byFilter = new Dictionary<MeshFilter, int>();
                for (int oi = B; oi < _organs.Count; oi++) if (_organs[oi].Filter != null && _organs[oi].Class > 1) byFilter[_organs[oi].Filter] = oi;
                FollowMovesBegin();      // -surgeo-world-follow-moves (DissectWorld.FollowMoves.cs); off: nothing
                if (byFilter.Count > 0 || FollowMovesOn)
                    foreach (MeshBlend bl in FindObjectsByType<MeshBlend>(FindObjectsSortMode.None))
                    {
                        Vector3[] d = null;
                        foreach (MeshBlend.Entry e in bl.Entries)
                        {
                            if (FollowMovesOn && FollowEntry(bl, e, ref d, n, h, ref driven)) continue;
                            if (e.Filter == null || !byFilter.TryGetValue(e.Filter, out int oi) || e.From == null || e.To == null || !e.From.isReadable || !e.To.isReadable) continue;
                            Organ o = _organs[oi];
                            Vector3[] from = e.From.vertices, to = e.To.vertices;
                            if (from.Length != to.Length || from.Length != o.V.Length) { Debug.LogWarning("[Surgeo] Dissect world: '" + o.Name + "' in blend '" + bl.Label + "' has other vertices than its mesh; not moved by it."); continue; }
                            Matrix4x4 l2w = o.T.localToWorldMatrix;
                            float cell = 2f * h;
                            var grid = new Dictionary<long, List<int>>();
                            for (int v = 0; v < o.V.Length; v++)
                            {
                                Vector3 g = (o.V[v] - _origin) / cell;
                                long key = ((long)(Mathf.FloorToInt(g.x) + 1024) << 42) | ((long)(Mathf.FloorToInt(g.y) + 1024) << 21) | (long)(Mathf.FloorToInt(g.z) + 1024);
                                if (!grid.TryGetValue(key, out List<int> l)) { l = new List<int>(4); grid[key] = l; }
                                l.Add(v);
                            }
                            if (d == null) d = new Vector3[n];
                            // the pinned rims go with the lining where they lie on it: as its nearest vertex as built
                            if (o.Lining && rimNodes.Count > 0)
                            {
                                if (_driveBase == null) _driveBase = new Vector3[n];
                                double moved = 0;
                                foreach (int a in rimNodes)
                                {
                                    int best = -1; float bd = float.MaxValue;
                                    for (int v = 0; v < o.V.Length; v++) { float dd = (o.V[v] - _rest[a]).sqrMagnitude; if (dd < bd) { bd = dd; best = v; } }
                                    if (best < 0) continue;
                                    if (RimNearM > 0f && bd > RimNearM * RimNearM) d[a] = RimNearMove(bl, e.Filter, _rest[a]);      // -surgeo-dissect-world-rim-near-mm (RimNear.cs)
                                    else d[a] = l2w.MultiplyVector(to[best] - from[best]);
                                    if (RimFull) _driveBase[a] -= d[a];
                                    moved += d[a].magnitude;
                                }
                                rimHow += " the rims go with the lining in blend '" + bl.Label + "' (" + (moved / rimNodes.Count * 1e3).ToString("0.0") + " mm at full on average" + (RimFull ? ", built at full" : "") + RimNearNote() + ");";
                            }
                            for (int a = 0; a < n; a++)
                            {
                                if ((_info[a] >> 16) != oi) continue;
                                Vector3 g = (_rest[a] - _origin) / cell;
                                int gi = Mathf.FloorToInt(g.x), gj = Mathf.FloorToInt(g.y), gk = Mathf.FloorToInt(g.z);
                                int best = -1; float bd = float.MaxValue;
                                for (int ring = 1; ring <= 6 && best < 0; ring++)
                                    for (int kk = gk - ring; kk <= gk + ring; kk++) for (int jj = gj - ring; jj <= gj + ring; jj++) for (int ii = gi - ring; ii <= gi + ring; ii++)
                                    {
                                        long key = ((long)(ii + 1024) << 42) | ((long)(jj + 1024) << 21) | (long)(kk + 1024);
                                        if (!grid.TryGetValue(key, out List<int> l)) continue;
                                        foreach (int v in l) { float dd = (o.V[v] - _rest[a]).sqrMagnitude; if (dd < bd) { bd = dd; best = v; } }
                                    }
                                if (best < 0) for (int v = 0; v < o.V.Length; v++) { float dd = (o.V[v] - _rest[a]).sqrMagnitude; if (dd < bd) { bd = dd; best = v; } }
                                if (best < 0) continue;
                                d[a] = l2w.MultiplyVector(to[best] - from[best]);
                                if ((_info[a] & 512) == 0) { _info[a] |= 512; driven++; }
                            }
                        }
                        if (d != null) { driveBlends.Add(bl); driveD.Add(d); }
                    }
            }
            _driveBlends = driveBlends.ToArray(); _driveD = driveD.ToArray(); _driveIdx = null; _driveW = new float[_driveBlends.Length]; _drive = new Vector3[n];
            _tiltA = Arg("-surgeo-dissect-world-tilt-gravity", 0f); _fall = new Vector3[n]; _driveMax = new float[_driveD.Length];
            for (int b = 0; b < _driveD.Length; b++) { float m = 0f; foreach (Vector3 dv in _driveD[b]) m = Mathf.Max(m, dv.magnitude); _driveMax[b] = m; }
            if (FollowMovesOn) FollowMovesBuilt();
            _baseEase = 0f;      // the rims' offset eased in (Step): set at once it moved them up to 3 mm in one step
            // -surgeo-world-add-hold-edge 1: a world-add organ clipped to a radius round the main tissue (AddClipped) is cut from the rest
            // of its (static) organ along the clip; its particles within 1.5 spacings of that boundary are held where they were, as the
            // organ was held by its rest, so the piece does not fall free of it. Any clipped world-add; no name is used.
            if (Arg("-surgeo-world-add-hold-edge", 0f) > 0.5f && s_AddNames != null && s_AddNames.Length > 0)
            {
                var heldEdge = new Dictionary<string, int>();
                for (int a = 0; a < n; a++)
                {
                    if (pin[a] || (_info[a] & 255) == 1) continue;
                    int fo = (_info[a] >> 16) & 0xFFF;
                    if (fo >= _organs.Count || _organs[fo].Group != 2 || !AddClipped(_organs[fo].Name, out float er)) continue;
                    float sp = _organs[fo].Fine && _fineDiv > 0 ? _h / _fineDiv : _h;
                    float edgeDist = er < 0f ? AutoDist(_rest[a], -er) : Mathf.Sqrt(s_AddMain.SqrDistance(_rest[a]));
                    if (Mathf.Abs(er) - edgeDist > 1.5f * sp) continue;
                    pin[a] = true;
                    heldEdge.TryGetValue(_organs[fo].Name, out int hc); heldEdge[_organs[fo].Name] = hc + 1;
                }
                foreach (var kv in heldEdge) Debug.Log("[Surgeo] world-add: '" + kv.Key + "': " + kv.Value + " particles at the clip's edge held in place.");
            }
            for (int a = 0; a < n; a++) if (pin[a]) _info[a] |= 256;
            if (s_AddRoot) AddRootPins(n, pin, nodeReg, regNodes.ToArray(), regAlt.ToArray(), baseA);      // -surgeo-world-add-root 1: a world-add piece joined to no pin is held at its root

            // ---- the old body's particles ride in the lattice
            int P = 0;
            foreach (BodyRef br in _bodies) { br.First = P; br.Cap = br.Count + Mathf.Max(256, br.Count / 2); P += br.Cap; }
            _points = P;
            var embN = new int[8 * P]; var embW = new float[8 * P]; var embInvW2 = new float[P];
            for (int q = 0; q < embN.Length; q++) embN[q] = -1;
            var ptRest = new Vector3[P];
            var perNode = new int[n + 1];
            var ptOff = new Vector3[P];
            int lone = 0;
            foreach (BodyRef br in _bodies)
            {
                // a data tissue's vertices ride on its own particles first (a tube's wall beside the liver's), by the smooth
                // weights of the splats of a thin tissue; where it has none near, the body's as before
                int ownOrgan = br.Data != null ? br.Data.Organ : -1;
                for (int lp = 0; lp < br.Count; lp++)
                {
                    int p = br.First + lp;
                    // Bind falls through to the body's own particles when the wide search finds none
                    if (!Bind(br.Organ.V[lp], 1, embN, embW, 8 * p, 1, br.Organ.Fine, ownOrgan, ownOrgan >= 0 ? DataRiderWide : 0f)) { lone++; continue; }
                    float w2 = 0f;
                    for (int q = 0; q < 8; q++) if (embN[8 * p + q] >= 0) { w2 += embW[8 * p + q] * embW[8 * p + q]; perNode[embN[8 * p + q] + 1]++; }
                    embInvW2[p] = w2 > 0f ? 1f / w2 : 0f;
                    Vector3 mean = Vector3.zero;
                    for (int q = 0; q < 8; q++) if (embN[8 * p + q] >= 0) mean += embW[8 * p + q] * _rest[embN[8 * p + q]];
                    ptOff[p] = br.Organ.V[lp] - mean;
                    ptRest[p] = br.Organ.V[lp];
                }
            }
            for (int a = 0; a < n; a++) perNode[a + 1] += perNode[a];
            var nodePtItems = new int[Mathf.Max(1, perNode[n])];
            var fill = new int[n];
            for (int p = 0; p < P; p++)
                for (int q = 0; q < 8; q++) { int a = embN[8 * p + q]; if (a >= 0 && embInvW2[p] > 0f) nodePtItems[perNode[a] + fill[a]++] = 8 * p + q; }
            _kind = new int[P]; _kin = new Vector3[P]; _attStart = new int[P + 1]; _attFill = new int[P + 1];

            // ---- the splats: each organ's surface shell, carried by the lattice particles of its own group
            int culledInside = 0, bedSplats = 0, contactKept = 0;
            bool contactSkin = Arg("-surgeo-world-contact-skin", 0f) > 0.5f;      // keep the static skin splats that are dropped for lying in the body's cells or against the same Class
            LevelSetBegin();
            for (int bi = 0; bi < B; bi++)
            {
                if (!LevelSetPrepare(_organs[bi], bi)) BakeShell(_organs[bi], _bodySplatMm * 1e-3f, Arg("-surgeo-body-splat-band", 1.6f), 4);
                _organs[bi].Half = Arg("-surgeo-body-splat-size", 1.15f) * _bodySplatMm * 1e-3f;
            }
            for (int oi = B; oi < _organs.Count; oi++)
            {
                Organ o = _organs[oi];
                if (o.Lining && !_lsLining) continue;
                if (!LevelSetPrepare(o, oi) && !o.Lining) BakeShell(o, _splatMm * 1e-3f, Arg("-surgeo-static-splat-band", 1.5f), 3);
                o.Half = Arg("-surgeo-static-splat-size", 1.0f) * _splatMm * 1e-3f;
                // a splat inside the body's cells, or on a face that lies against another part of the same organ, is not drawn
                int keep = 0;
                for (int s = 0; s < o.SplatAt.Count; s++)
                {
                    int here = OwnerAt(o.SplatAt[s]);
                    int beyond = OwnerAt(o.SplatAt[s] + o.SplatN[s] * h);
                    int far = OwnerAt(o.SplatAt[s] + o.SplatN[s] * (2f * h));
                    bool drop = (here >= 1 && here <= B) || (beyond > B && beyond != oi + 1 && _organs[beyond - 1].Class == o.Class && far > B && _organs[far - 1].Class == o.Class);
                    if (drop && contactSkin && !(here >= 1 && here <= B)) { contactKept++; drop = false; }
                    if (drop) { culledInside++; continue; }
                    o.SplatAt[keep] = o.SplatAt[s]; o.SplatN[keep] = o.SplatN[s]; o.SplatSub[keep] = o.SplatSub[s]; keep++;
                }
                o.SplatAt.RemoveRange(keep, o.SplatAt.Count - keep); o.SplatN.RemoveRange(keep, o.SplatN.Count - keep); o.SplatSub.RemoveRange(keep, o.SplatSub.Count - keep);
            }
            // the body's bed in a static organ: where the body's surface lies inside the organ as built, the organ's own
            // surface is the body's, facing it (one volume, one interface; the meshes overlapped there)
            {
                float stepS = Mathf.Max(1, Mathf.RoundToInt(_splatMm / Mathf.Max(0.05f, _bodySplatMm)));
                int every = Mathf.Max(1, (int)(stepS * stepS));
                for (int s = 0; s < _bodyOrgan.SplatAt.Count; s += every)
                {
                    Vector3 p = _bodyOrgan.SplatAt[s];
                    Vector3 g = (p - _origin) / h;
                    int i = Mathf.RoundToInt(g.x), j = Mathf.RoundToInt(g.y), k = Mathf.RoundToInt(g.z);
                    if (i < 0 || j < 0 || k < 0 || i >= _nx || j >= _ny || k >= _nz) continue;
                    int was = ownerBefore[Idx(i, j, k)];
                    if (was <= B || _organs[was - 1].Class != 1) continue;
                    Organ o = _organs[was - 1];
                    o.SplatAt.Add(p); o.SplatN.Add(-_bodyOrgan.SplatN[s]); o.SplatSub.Add(0);
                    bedSplats++;
                }
            }
            var splats = new List<WSplat>(1 << 18);
            var nb8 = new int[8]; var w8 = new float[8];
            int unbound = 0;
            int fillPer = Mathf.Clamp((int)Arg("-surgeo-dissect-world-fill", 2f), 0, 4), fillMade = 0, fillSkipped = 0, oIndex = 0;
            // -surgeo-dissect-world-shell 0: no surface layer, the organs drawn by their volume's splats only (the paper's
            // way; run cw4: the inside splats poking through the surface layer, lit and turned differently, showed as
            // patches of a second colour). The volume's splats then reach the surface itself.
            bool shell = SurgeoCommandLine.RawValue("-surgeo-dissect-world-shell") != "0" || fillPer == 0;
            var nodesOf = new List<int>[_organs.Count];
            float thinWide = Arg("-surgeo-dissect-world-thin-wide", 0f);
            _organNodes = nodesOf;
            for (int fa0 = 0; fa0 < n; fa0++)
                {
                    int fo0 = (_info[fa0] >> 16) & 0xFFF;
                    if (fo0 >= _organs.Count) continue;
                    (nodesOf[fo0] ??= new List<int>(1024)).Add(fa0);
                }
            MtPresize(splats, nodesOf, fillPer);      // -surgeo-mem-trim 1: the list made at a bound of what the loop adds (no doubling); nothing when off
            foreach (Organ o in _organs)
            {
                if (LevelSetEmit(o, splats)) { oIndex++; continue; }
                // by submesh, so each is one range of the index buffer
                var order = new List<int>(o.SplatAt.Count);
                for (int sm = 0; sm < o.SubCount; sm++) for (int s = 0; s < o.SplatAt.Count; s++) if (o.SplatSub[s] == sm) order.Add(s);
                o.SplatFirst = splats.Count;
                _subStarts[o] = new int[o.SubCount + 1];
                int sub = 0;
                foreach (int s in order)
                {
                    if (!shell && !o.Lining && nodesOf[oIndex] != null) break;
                    if (!Bind(o.SplatAt[s], o.Group, nb8, w8, 0, o.Class, o.Fine, oIndex, o.Fine && o.IsTissue ? thinWide : 0f)) { unbound++; continue; }
                    while (sub < o.SplatSub[s]) _subStarts[o][++sub] = splats.Count - o.SplatFirst;
                    splats.Add(new WSplat
                    {
                        Rest = o.SplatAt[s], Sub = o.SplatSub[s], N = o.SplatN[s],
                        N0 = new int4(nb8[0], nb8[1], nb8[2], nb8[3]), N1 = new int4(nb8[4], nb8[5], nb8[6], nb8[7]),
                        W0 = new float4(w8[0], w8[1], w8[2], w8[3]), W1 = new float4(w8[4], w8[5], w8[6], w8[7])
                    });
                }
                // The inside (the paper's way: splats through the whole volume, on the particles): each particle of the
                // organ carries fill x fill x fill splats over its own cell, turned to the eye when drawn. Those at or past
                // the organ's surface are left to the surface's own splats. (Run dw18: the organs were drawn as skins.)
                if (fillPer > 0 && !o.Lining && nodesOf[oIndex] != null && !(o.Fine && Arg("-surgeo-dissect-world-fill-thin", 1f) < 0.5f))
                {
                    int per = o.IsTissue ? fillPer : 1;      // the tissues that are cut: finer; the large organs: one a particle
                    float sMm = (o.Fine && _fine != null ? _fine.H : _h) / per;
                    float cellS = Mathf.Max(o.Half * 2f, sMm) * 1.5f;
                    var surf = new Dictionary<long, List<int>>(o.SplatAt.Count / 2 + 1);
                    long Key(Vector3 kq) { return ((long)(Mathf.FloorToInt(kq.x / cellS) + 100000) << 42) | ((long)(Mathf.FloorToInt(kq.y / cellS) + 100000) << 21) | (long)(Mathf.FloorToInt(kq.z / cellS) + 100000); }
                    for (int fs = 0; fs < o.SplatAt.Count; fs++) { long fk = Key(o.SplatAt[fs]); if (!surf.TryGetValue(fk, out List<int> fl)) surf[fk] = fl = new List<int>(4); fl.Add(fs); }
                    float fillDepth = Arg("-surgeo-world-fill-depth", 0.5f);      // the keep margin under the skin, in fill spacings
                    float fillHalf = Arg("-surgeo-world-fill-solid", 0f) > 0.5f ? 1.2f : 0.8f;      // fill splat half size, in fill spacings
                    Vector3 fMid = Vector3.zero; foreach (int fm in nodesOf[oIndex]) fMid += _rest[fm]; fMid /= nodesOf[oIndex].Count;
                    foreach (int fa in nodesOf[oIndex])
                    {
                        float fSpc = (_info[fa] & FineBit) != 0 && _fine != null ? _fine.H : _h;
                        float fSt = fSpc / per;
                        for (int iz = 0; iz < per; iz++) for (int iy = 0; iy < per; iy++) for (int ix = 0; ix < per; ix++)
                        {
                            Vector3 fPw = _rest[fa] + new Vector3((ix + 0.5f) * fSt - 0.5f * fSpc, (iy + 0.5f) * fSt - 0.5f * fSpc, (iz + 0.5f) * fSt - 0.5f * fSpc);
                            // inside by half a fill spacing of the nearest piece of the surface, or not drawn
                            float fBest = float.MaxValue; int fBs = -1;
                            for (int fz = -1; fz <= 1; fz++) for (int fy = -1; fy <= 1; fy++) for (int fx = -1; fx <= 1; fx++)
                            {
                                if (!surf.TryGetValue(Key(fPw + new Vector3(fx, fy, fz) * cellS), out List<int> fl2)) continue;
                                foreach (int fs2 in fl2) { float fd2 = (o.SplatAt[fs2] - fPw).sqrMagnitude; if (fd2 < fBest) { fBest = fd2; fBs = fs2; } }
                            }
                            // A thin tissue (half a millimetre of wall) has no inside farther from its skin than the search looks:
                            // no skin near means outside it, past its rim (drawn before: loose squares round the yellow patch, run dw50).
                            if (fBs < 0 && o.Fine && Arg("-surgeo-dissect-world-fill-far", 0f) < 0.5f) { fillSkipped++; continue; }
                            if (fBs >= 0 && Vector3.Dot(fPw - o.SplatAt[fBs], o.SplatN[fBs]) > (shell ? -fillDepth * fSt : 0f)) { fillSkipped++; continue; }
                            splats.Add(new WSplat { Rest = fPw, Sub = o.SubCount - 1, N = fBs >= 0 ? o.SplatN[fBs] : ((fPw - fMid).sqrMagnitude > 1e-12f ? (fPw - fMid).normalized : Vector3.up), Pad = fillHalf * fSt, N0 = new int4(fa, -1, -1, -1), N1 = new int4(-1, -1, -1, -1), W0 = new float4(1f, 0f, 0f, 0f) });
                            fillMade++;
                        }
                    }
                }
                oIndex++;
                if (o.IsTissue)
                {
                    // room for the faces a cut bares (ApplySweep)
                    // A data tissue's room grows with its surface: a long sheet cut along its length bares many more faces than a
                    // small one, and a fixed 4096 ran out (the cut faces then went undrawn). Twice its surface splats, between 1024
                    // and 32768 (never under the old 4096, so small tubes get no fewer). The old path keeps 4096 so its splat buffers are as before.
                    o.SpareFirst = splats.Count; o.SpareCount = o.Data != null ? Mathf.Clamp(2 * o.SplatAt.Count, 4096, 32768) : 4096; o.SpareUsed = 0; o.SpareWarned = false;
                    var empty = new WSplat { Rest = o.V[0], N = Vector3.up, N0 = new int4(-1, -1, -1, -1), N1 = new int4(-1, -1, -1, -1) };
                    for (int e = 0; e < o.SpareCount; e++) splats.Add(empty);
                }
                o.SplatCount = splats.Count - o.SplatFirst;
                while (sub < o.SubCount) _subStarts[o][++sub] = o.SplatCount;
            }

            ScanShadowProxies(true);
            LogShadowCasters("at the build");
            AtlasShadowsOff();
            ShadowsOnlyNearWorld("at the build");
            if (contactSkin) Debug.Log("[Surgeo] Dissect world: contact skin: " + contactKept + " extra static skin splats kept (in the body's cells or against the same Class).");
            Debug.Log("[Surgeo] Dissect world: the organs' insides: " + fillMade + " splats on the particles (" + fillPer + " a side in each particle's cell; " + fillSkipped + " at or past a surface left to the surface's own).");
            MtGathered(splats);      // -surgeo-mem-trim: (1) garbage collected, a line; nothing when off
            // ---- GPU
            _kPredict = _cs.FindKernel("Predict"); _kRegion = _cs.FindKernel("Region"); _kGoal = _cs.FindKernel("Goal"); _kEmbed = _cs.FindKernel("Embed");
            _kGather = _cs.FindKernel("Gather"); _kShapes = _cs.FindKernel("NodeShapes"); _kClear = _cs.FindKernel("GridClear"); _kInsert = _cs.FindKernel("GridInsert");
            _kCollide = _cs.FindKernel("Collide"); _kApply = _cs.FindKernel("Apply"); _kVelocity = _cs.FindKernel("Velocity"); _kOutput = _cs.FindKernel("Output");
            _kNodeF = _cs.FindKernel("NodeF"); _kSkin = _cs.FindKernel("SkinWorld");
            _kFill = _cs.FindKernel("GridFill"); _kScan = _cs.FindKernel("ScanBlocks"); _kScanAdd = _cs.FindKernel("ScanAdd");
            _kHoldPick = _cs.FindKernel("HoldPick"); _kHoldDrop = _cs.FindKernel("HoldDrop");
            _kClipPick = _cs.FindKernel("ClipPick"); _kClipMatch = _cs.FindKernel("ClipMatch"); _kClipGather = _cs.FindKernel("ClipGather");
            _gX = Make(_rest, 12); _gPrev = Make(_rest, 12); _gV = Make(new Vector3[n], 12); _gDx = Make(new Vector3[n], 12); _gRest = Make(_rest, 12); _gInfo = Make(_info, 4);
            _nodeRegA = nodeReg; _regNodesA = regNodes.ToArray(); _regAltA = regAlt.ToArray(); _regRestMeanA = regRestMean; _regMassA = regMass; _regInvAqqA = regInvAqq;
            _embNA = embN; _embWA = embW; _embInvW2A = embInvW2; _ptOffA = ptOff; _ptRestA = ptRest; _splatsA = splats.ToArray();
            MtDropList(splats);      // -surgeo-mem-trim 1: the list emptied; its count is _splatsA.Length below
            _splatNode0 = new int[_splatsA.Length];
            for (int i = 0; i < _splatsA.Length; i++) _splatNode0[i] = _splatsA[i].N0.x >= 0 ? _splatsA[i].N0.x : _splatsA[i].N1.x;
            _nearStamp = new int[n]; _regStamp = new int[_regions]; _stamp = 0; _faced = new bool[n]; _bagged = null; _bagStays = null; _bagCount = 0; _bagNew = false; _specimenGone = false; _bagSlot = -1; _bagSlotFollow = null; _bagOrganList.Clear(); _bagTarget = -1; _bagSpread.Clear(); _bagSide.Clear(); _bagWhole = null;
            JoinsReport("as built");
            _kerf = Arg("-surgeo-dissect-world-kerf", 0.2f) * 1e-3f;
            _gNodeReg = Make(nodeReg, 4); _gRegNodes = Make(_regNodesA, 4); _gRegRestMean = Make(regRestMean, 12); _gRegMass = Make(regMass, 4);
            _regParentA = new int[_regions]; for (int rp = 0; rp < _regions; rp++) _regParentA[rp] = -1; _gRegParent = Make(_regParentA, 4);
            _gRegInvAqq = Make(regInvAqq, 36); _gRegOn = Make(_regOn, 4); _gRegAlt = Make(_regAltA, 4); _gRegXMean = Make(regXMean, 12); _gRegF = Make(regF, 36); _gRegQ = Make(regQ, 16);
            _gEmbN = Make(embN, 4); _gEmbW = Make(embW, 4); _gEmbInvW2 = Make(embInvW2, 4); _gKind = Make(_kind, 4); _gKin = Make(_kin, 12); _gDp = Make(new Vector3[P], 12);
            _gNodePtStart = Make(perNode, 4); _gNodePtItems = Make(nodePtItems, 4); _gPtOff = Make(ptOff, 12);
            _gAtt = new ComputeBuffer(_att.Length, 48); _gAttStart = new ComputeBuffer(P + 1, 4); _gAttItems = new ComputeBuffer(_attItems.Length, 4); _gShapes = new ComputeBuffer(_shapes.Length, 96);
            _gBaseA = Make(baseA, 4); _gBaseB = Make(baseB, 4); _gDrive = Make(_drive, 12); _gFall = Make(_fall, 12);
            _driveOnGpu = false;
            if (DriveGpu && _driveD.Length > 0 && _driveD.Length <= 4)
            {
                var all = new Vector3[n * _driveD.Length];
                for (int b = 0; b < _driveD.Length; b++) Array.Copy(_driveD[b], 0, all, b * n, n);
                _gDriveD = Make(all, 12);
                _gDriveBase = Make(_driveBase ?? new Vector3[n], 12);
                _kDriveSum = _cs.FindKernel("DriveSum");
                _driveOnGpu = true;
                Debug.Log("[Surgeo] Dissect world: the drives of " + _driveD.Length + " blends summed on the GPU (" + (all.Length * 12 / 1048576f).ToString("0.0") + " MB of offsets uploaded once).");
            }
            _gDistA = new ComputeBuffer(1, 4); _gDistB = new ComputeBuffer(1, 4);
            float margin = 0.04f;
            _gridOrigin = _origin - Vector3.one * (Mathf.Ceil(margin / h) * h + 0.5f * h);   // particles at rest in the middle of their cells (on a cell face they fell either side: 2,000 in cells over full at 2 mm, run dw7)
            _gx = _nx + 2 * Mathf.CeilToInt(margin / h) + 2; _gy = _ny + 2 * Mathf.CeilToInt(margin / h) + 2; _gz = _nz + 2 * Mathf.CeilToInt(margin / h) + 2;
            int gridCells = _gx * _gy * _gz;
            // the fine particles' own grid (cells of their size) over the fine lattice and 2 cm round it; they meet the
            // world's particles through the world's grid
            int fineCells = 0; _fgx = _fgy = _fgz = 0;
            if (_fine != null)
            {
                float hf = _fine.H, fm = 0.02f;
                for (int tries = 0; tries < 8; tries++, fm *= 0.5f)
                {
                    int mc = Mathf.CeilToInt(fm / hf);
                    _gridOriginF = _fine.Origin - Vector3.one * (mc * hf + 0.5f * hf);
                    _fgx = _fine.Nx + 2 * mc + 2; _fgy = _fine.Ny + 2 * mc + 2; _fgz = _fine.Nz + 2 * mc + 2;
                    if ((long)_fgx * _fgy * _fgz <= 8_000_000) break;
                }
                if ((long)_fgx * _fgy * _fgz > Math.Max(24_000_000L, FineBoxMax + FineBoxMax / 3)) throw new InvalidOperationException("the fine particles' grid would have " + (long)_fgx * _fgy * _fgz + " cells");
                fineCells = _fgx * _fgy * _fgz;
            }
            _gridCompact = string.Equals(SurgeoCommandLine.RawValue("-surgeo-dissect-world-grid"), "count", StringComparison.OrdinalIgnoreCase);
            if (_gridCompact)
            {
                // the paper's grid: a start per cell (and one past the last), a fill count per cell, one item per particle,
                // and the prefix sum's block totals at three levels (1,024 a block)
                int total = gridCells + fineCells;
                int g0 = (total + 1 + 1023) / 1024, g1 = (g0 + 1023) / 1024, g2 = (g1 + 1023) / 1024;
                _gGridCount = new ComputeBuffer(1, 4); _gGridSlots = new ComputeBuffer(1, 4);
                _gGridStart = new ComputeBuffer(total + 1, 4); _gGridFill = new ComputeBuffer(total, 4); _gGridItems = new ComputeBuffer(Mathf.Max(1, n), 4);
                _gScan1 = new ComputeBuffer(ScanGroups(g0), 4); _gScan2 = new ComputeBuffer(ScanGroups(g1), 4); _gScan3 = new ComputeBuffer(ScanGroups(g2), 4);
            }
            else
            {
                _gGridCount = new ComputeBuffer(gridCells + fineCells, 4); _gGridSlots = new ComputeBuffer((gridCells + fineCells) * 8, 4);
                _gGridStart = new ComputeBuffer(1, 4); _gGridFill = new ComputeBuffer(1, 4); _gGridItems = new ComputeBuffer(1, 4);
                _gScan1 = new ComputeBuffer(1, 4); _gScan2 = new ComputeBuffer(1, 4); _gScan3 = new ComputeBuffer(1, 4);
            }
            _gStats = new ComputeBuffer(16, 4); _gStats.SetData(_zero);
            MotionChecksCreate();
            {
                var none = new int[Mathf.Max(1, n)];
                for (int a = 0; a < none.Length; a++) none[a] = -1;
                _gHeld = Make(none, 4); _gHeldOff = new ComputeBuffer(Mathf.Max(1, n), 12); _gHoldPose = new ComputeBuffer(HoldCount * 4, 16);
                _gHoldPose.SetData(_holdPose);
                _gClipCount = new ComputeBuffer(ClipMax, 4); _gClipCount.SetData(new uint[ClipMax]);
                _gClipItems = new ComputeBuffer(ClipMax * ClipCap, 4); _gClipRef = new ComputeBuffer(ClipMax * ClipCap, 12);
                _gClipQ = new ComputeBuffer(ClipMax, 16); _gClipPos = new ComputeBuffer(ClipMax * ClipCap, 12);
                var ident = new Vector4[ClipMax]; for (int k = 0; k < ClipMax; k++) ident[k] = new Vector4(0, 0, 0, 1);
                _gClipQ.SetData(ident); _clips = 0; _clipReqs.Clear();
            }
            _gOut = new ComputeBuffer(Mathf.Max(1, 2 * P), 12); _gNodeF = Make(Identities(n), 36);
            _gNodeAff = new ComputeBuffer(s_PaperF ? Mathf.Max(1, 4 * n) : 1, 12); _gPaperStat = new ComputeBuffer(2, 4); _gPaperStat.SetData(new uint[2]);
            if (s_PaperF) Debug.Log($"[Surgeo] paper-f: on, {n} particles, {_regions} regions ({(4L * n * 12) >> 20} MB of affines)");
            if (MemTrim) { _gSplats = new ComputeBuffer(Mathf.Max(1, _splatsA.Length), 96); if (_splatsA.Length > 0) _gSplats.SetData(_splatsA); }      // the same splats, from the array
            else { _gSplats = new ComputeBuffer(Mathf.Max(1, splats.Count), 96); if (splats.Count > 0) _gSplats.SetData(splats); }
            LevelSetUpload();
            CtBuild();
            _cmd = new CommandBuffer { name = "Surgeo dissect world" };
            if (s_Sampler == null) { s_Sampler = CustomSampler.Create("Surgeo.DissectWorld", true); s_Recorder = s_Sampler.GetRecorder(); s_Recorder.enabled = true; }
            _rtCleanOrig = _rtCleanSplat = 0;
            foreach (Organ o in _organs) if (!(o.Body != null && OldSkin(o.Name))) BuildDraw(o);
            if (RtClean) Debug.Log("[Surgeo] rt-clean: " + _rtCleanOrig + " original renderers and " + _rtCleanSplat + " splat renderers taken out of ray tracing");

            foreach (BodyRef br in _bodies) if (br.Body != null) br.Body.ExternallyStepped = true;
            foreach (BodyRef br in _bodies) if (br.Data != null) br.Data.Built = true;
            CuttableObject.AnySweep -= OnSweep; CuttableObject.AnySweep += OnSweep;
            _sweeps.Clear(); _cutReading = false;
            // the old soft bodies' after-step hook runs only when they step: a clean (data) world has none, so it reads back in its own
            // FixedUpdate (w24-w26: the hook never ran on the clean path, no readback was ever applied: tissue points stayed at rest,
            // Ready never true, the probes skipped the world tissues, the overlap stats were over 0 steps)
            if (SoftBodyManager.Overlap && !_dataMode) { _afterStep = ApplyReadback; SoftBodyManager.AddAfterStep(-1000, _afterStep); }
            _built = true; _step = 0; _applied = 0;
            // -surgeo-shader-warmup: every shader made ready now (tried for the 0.7 to 2.7 s wait at the first picture inside the abdomen, step 4: it took 239 s and the wait stayed, run p38)
            if (SurgeoCommandLine.Has("-surgeo-shader-warmup")) { var sw = Stopwatch.StartNew(); Shader.WarmupAllShaders(); Debug.Log("[Surgeo] Dissect world: all shaders warmed in " + sw.ElapsedMilliseconds + " ms."); }

            var sb = new System.Text.StringBuilder("[Surgeo] Dissect world: built in ").Append(watch.ElapsedMilliseconds).Append(" ms: ").Append(n).Append(" particles ").Append((h * 1e3f).ToString("0.##"))
                .Append(" mm apart (radius ").Append((_radius * 1e3f).ToString("0.##")).Append(" mm) on a lattice of ").Append(_nx).Append(" x ").Append(_ny).Append(" x ").Append(_nz).Append(", ")
                .Append(whole).Append(" blocks, ").Append(crossOf.Count).Append(" of them shared by the body and another organ (the glue; ").Append(_bed != null ? "released by the tissue bed's bands" : "no tissue bed found")
                .Append("), ").Append(pinned).Append(" of ").Append(staticNodes).Append(" static organ particles pinned (").Append(pinHow).Append("), collision grid ").Append(_gx).Append(" x ").Append(_gy).Append(" x ").Append(_gz)
                .Append("; ").Append(P).Append(" particles of '").Append(body != null ? body.name : "the data tissues' surfaces").Append("' ride in it (").Append(lone).Append(" with no lattice particle), sim to world scale ").Append(body != null ? body.SimToWorldScale.ToString("0.####") : "1")
                .Append("; fields: other organs ").Append(_others.Ready ? _others.Size : "none").Append(" from ").Append(otherTris).Append(" triangles of ").Append(_otherMeshes.Count).Append(" meshes, lining ")
                .Append(_lining != null ? _lining.Size + " from " + liningTris + " triangles" : "none").Append("; as built ").Append(deepA).Append(" particles past 1 mm in the other organs, ").Append(deepB)
                .Append(" behind the lining and ").Append(deepLet).Append(" deeper than its field reaches (let go by it); splats ").Append(MemTrim ? _splatsA.Length : splats.Count).Append(" (").Append(culledInside).Append(" inside faces left out, ").Append(bedSplats).Append(" bed splats added, ").Append(unbound).Append(" unbound); ")
                .Append(_substeps).Append(" substeps, ").Append(_iters).Append(" shape passes, ").Append(_collide).Append(" collision passes, a_e ").Append(_ae).Append(", beta ").Append(_beta).Append(", omega ").Append(_omega)
                .Append(", damping ").Append(_damp).Append(", gravity ").Append(_gravity).Append(_gridCompact ? ", the paper's collision grid (count, prefix sum, fill; no cell limit)" : "").Append(_repeat > 1 ? ", solver passes recorded " + _repeat + " times a step (bench)" : "").Append(".");
            Debug.Log(sb.ToString());
            Debug.Log("[Surgeo] Dissect world: vessels of the hilum " + (VesselsOn ? "in the liver's body" : "not in the world") + "; lining " + (liningOrgan != null ? liningNodes + " particles that go with the wall" : "a field only") + "; " + finePinned + " fine particles of thin vessels held (no particle of the liver's body near).");
            if (_fine != null) Debug.Log("[Surgeo] Dissect world: fine lattice for the thin tissues: " + (n - nc) + " particles " + (_fine.H * 1e3f).ToString("0.###") + " mm apart on " + _fine.Nx + " x " + _fine.Ny + " x " + _fine.Nz + " (the world's: " + nc + "), their grid " + _fgx + " x " + _fgy + " x " + _fgz + "; " + mixedBlocks + " blocks of the organs they lie on took in " + mixedNodes + " of them.");
            foreach (Organ o in _organs) Debug.Log("[Surgeo] Dissect world: organ '" + o.Name + "' (body " + o.Class + "): " + o.Nodes + " particles, " + o.SplatCount + " splats.");
            if (s_AddNames != null && s_AddNames.Length > 0)
            {
                int addedNodes = 0, addedOrgans = 0;
                foreach (Organ o in _organs)
                    if (o.Group == 2 && AddIndex(o.Name) >= 0)
                    {
                        addedOrgans++; addedNodes += o.Nodes;
                        Debug.Log("[Surgeo] world-add: '" + o.Name + "' moved into the particle world (body " + o.Class + (o.Fine ? ", fine lattice" : ", world lattice") + "): " + o.Nodes + " particles.");
                    }
                AutoAddReport(n);
                Debug.Log("[Surgeo] world-add: " + addedOrgans + " of " + s_AddNames.Length + " entries matched, " + addedNodes + " particles added; world total " + n + " particles.");
            }
            if (rimNodes.Count > 0 || _pinOwners.Count > 0) Debug.Log("[Surgeo] Dissect world: rims pinned on the wall:" + rimHow + " " + _pinOwners.Count + " old pin owners left out of the solver.");
            Debug.Log("[Surgeo] Dissect world: bodies " + maxClass + " (1 the liver with the gall bladder glued on); " + unionFilled + " particles filled in from a body taken whole; " + splitBlocks + " blocks made where two bodies meet (each its own, not welded); " + driven + " particles of " + _driveBlends.Length + " blends slide with the table (pull ceiling " + (_pullMax * 1e3f).ToString("0.00") + " mm a substep); anchors: " + pinHow + ".");
            // G2: stamped last (after the warmup), in real time: Time.unscaledTime is frozen for the frame and a clean build takes 17-50 s.
            // A second world (Rearm) is checked afresh; _readbacksEver is deliberately NOT reset: it counts the whole run.
            _builtAtReal = Time.realtimeSinceStartup; _builtFrame = Time.frameCount; _readbackFailed = false; _readbackCheckAt = _builtAtReal + 1f;
            MtBuildEnd();      // -surgeo-mem-trim: pools dropped, the summary line; nothing when off
            WorksetBuildEnd();      // -surgeo-world-workset / -surgeo-world-levelset-preflight (DissectWorld.Workset.cs): nothing when off
        }

        readonly Dictionary<Organ, int[]> _subStarts = new Dictionary<Organ, int[]>();
        int _idVertices;

        /// <summary>
        /// The inverse of a block's rest moment on the directions it spans (a block that is one layer or one row of
        /// particles has none across it): by its eigenvectors (Jacobi), a direction under a thousandth of the largest
        /// left out. A term added to the diagonal instead made every block's fit a few percent small, and the organs
        /// drew in on themselves at rest (run dw1: the gall bladder 19 to 25 mm off its rest place).
        /// </summary>
        static float3x3 PseudoInverse(float3x3 m)
        {
            double[,] a = { { m.c0.x, m.c1.x, m.c2.x }, { m.c0.y, m.c1.y, m.c2.y }, { m.c0.z, m.c1.z, m.c2.z } };
            double[,] v = { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } };
            for (int sweep = 0; sweep < 24; sweep++)
            {
                double off = Math.Abs(a[0, 1]) + Math.Abs(a[0, 2]) + Math.Abs(a[1, 2]);
                double diag = Math.Abs(a[0, 0]) + Math.Abs(a[1, 1]) + Math.Abs(a[2, 2]);
                if (off <= 1e-14 * diag || diag <= 0) break;
                for (int p = 0; p < 2; p++)
                for (int q = p + 1; q < 3; q++)
                {
                    if (Math.Abs(a[p, q]) < 1e-300) continue;
                    double theta = (a[q, q] - a[p, p]) / (2.0 * a[p, q]);
                    double t = (theta >= 0 ? 1.0 : -1.0) / (Math.Abs(theta) + Math.Sqrt(theta * theta + 1.0));
                    double c = 1.0 / Math.Sqrt(t * t + 1.0), sn = t * c;
                    for (int k = 0; k < 3; k++) { double akp = a[k, p], akq = a[k, q]; a[k, p] = c * akp - sn * akq; a[k, q] = sn * akp + c * akq; }
                    for (int k = 0; k < 3; k++) { double apk = a[p, k], aqk = a[q, k]; a[p, k] = c * apk - sn * aqk; a[q, k] = sn * apk + c * aqk; }
                    for (int k = 0; k < 3; k++) { double vkp = v[k, p], vkq = v[k, q]; v[k, p] = c * vkp - sn * vkq; v[k, q] = sn * vkp + c * vkq; }
                }
            }
            double largest = Math.Max(a[0, 0], Math.Max(a[1, 1], a[2, 2]));
            var r = new double[3, 3];
            if (largest > 0)
                for (int e = 0; e < 3; e++)
                {
                    double l = a[e, e];
                    if (l < 1e-3 * largest) continue;
                    for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) r[i, j] += v[i, e] * v[j, e] / l;
                }
            return new float3x3(new float3((float)r[0, 0], (float)r[1, 0], (float)r[2, 0]), new float3((float)r[0, 1], (float)r[1, 1], (float)r[2, 1]), new float3((float)r[0, 2], (float)r[1, 2], (float)r[2, 2]));
        }

        static float3x3[] Identities(int n) { var a = new float3x3[n]; for (int i = 0; i < n; i++) a[i] = float3x3.identity; return a; }

        static ComputeBuffer Make<T>(T[] data, int stride) where T : struct
        {
            var b = new ComputeBuffer(Mathf.Max(1, data.Length), stride);
            if (data.Length > 0) b.SetData(data);
            return b;
        }

        int Idx(int i, int j, int k) => i + _nx * (j + _ny * k);

        int OwnerAt(Vector3 p)
        {
            Vector3 g = (p - _origin) / _lh;
            int i = Mathf.RoundToInt(g.x), j = Mathf.RoundToInt(g.y), k = Mathf.RoundToInt(g.z);
            if (i < 0 || j < 0 || k < 0 || i >= _nx || j >= _ny || k >= _nz) return 0;
            return _owner[Idx(i, j, k)];
        }

        /// <summary>The 8 lattice particles round a point that belong to group (1: the body; else: any other) and their weights (summing to 1); the nearest within two cells when none of the 8 does.</summary>
        // The shadows only copies of an organ's own mesh (the "(shadow)" objects StaticSplatRenderer, CtSplatOrgan and
        // SoftBodySplatRenderer make as children of the organ's renderer) keep casting the original surface's shadow over the
        // organ's inside: everything under it is always in shadow. Always counted (once at the build, logged); with
        // -surgeo-world-no-proxy-shadow 1 they are switched off, and looked for again every 120 frames (they may be made after the build).
        static readonly bool s_NoProxyShadow = Arg("-surgeo-world-no-proxy-shadow", 0f) > 0.5f;
        int _diagSteps;
        static readonly bool s_ShadowProxiesOff = Arg("-surgeo-shadow-proxies-off", 0f) > 0.5f;      // every shadows only renderer (but the instruments' and the scope's) stops casting
        static string[] Words(string s)
        {
            var w = new List<string>();
            foreach (string t in System.Text.RegularExpressions.Regex.Split(s.ToLowerInvariant(), "[^a-z]+"))
                if (t.Length >= 4 && t != "mesh" && t != "patient" && t != "bodyparts" && t != "shadow" && t != "splat" && t != "splats" && t != "static" && t != "organ") w.Add(t);
            return w.ToArray();
        }
        /// <summary>Always logs (when != null; no behaviour change) every shadows only renderer within 2 cm of a world organ (200 lines, full paths, marked where its name shares a word with a world organ's);
        /// with -surgeo-shadow-proxies-off 1 sets every enabled shadows only renderer (not under LapInstrument or Endoscope) to Off and logs the count.</summary>
        void ShadowsOnlyNearWorld(string when)
        {
            var boxes = new List<Bounds>(); var organWords = new HashSet<string>();
            foreach (Organ po in _organs) if (po.Renderer != null) { Bounds b = po.Renderer.bounds; b.Expand(0.04f); boxes.Add(b); foreach (string w in Words(po.Name)) organWords.Add(w); }
            int near = 0, shown = 0, off = 0, same = 0; var sb = new System.Text.StringBuilder();
            foreach (MeshRenderer r in UnityEngine.Object.FindObjectsByType<MeshRenderer>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (r.shadowCastingMode != UnityEngine.Rendering.ShadowCastingMode.ShadowsOnly) continue;
                bool instr = r.GetComponentInParent<LapInstrument>() != null || r.GetComponentInParent<Endoscope>() != null;
                if (s_ShadowProxiesOff && r.enabled && !instr) { r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off; off++; }
                if (when == null) continue;
                bool nr = false; Bounds rb = r.bounds;
                foreach (Bounds b in boxes) if (b.Intersects(rb)) { nr = true; break; }
                if (!nr) continue;
                near++;
                string path = r.name; Transform tp = r.transform.parent;
                while (tp != null) { path = tp.name + "/" + path; tp = tp.parent; }
                bool share = false; foreach (string w in Words(path)) if (organWords.Contains(w)) { share = true; break; }
                if (share) same++;
                if (shown < 200) { shown++; sb.Append("\n    ").Append(path).Append(r.enabled ? "" : " (disabled)").Append(instr ? " (instrument or scope)" : "").Append(share ? "  <-- shares a word with a world organ" : ""); }
            }
            if (when != null)
                Debug.Log("[Surgeo] Dissect world: shadows only renderers near a world organ " + when + ": " + near + " (" + same + " share a word with a world organ's name" + (near > shown ? "; first " + shown : "") + ")" + (s_ShadowProxiesOff ? "; shadows-proxies-off set " + off + " to Off" : "") + sb);
            else if (off > 0)
                Debug.Log("[Surgeo] Dissect world: shadows-proxies-off: " + off + " more shadows only renderers set to Off.");
        }
        /// <summary>-surgeo-world-atlas-shadows-off 1 (default off): the plain meshes (the patient atlas's organs and the rest) that cast shadows and lie within 2 cm of a world organ stop casting; instruments and the scope are left.</summary>
        void AtlasShadowsOff()
        {
            if (Arg("-surgeo-world-atlas-shadows-off", 0f) < 0.5f) return;
            var boxes = new List<Bounds>();
            foreach (Organ po in _organs) if (po.Renderer != null) { Bounds b = po.Renderer.bounds; b.Expand(0.04f); boxes.Add(b); }
            Endoscope scope = UnityEngine.Object.FindFirstObjectByType<Endoscope>();
            Camera cam = scope != null && scope.Camera != null ? scope.Camera : Camera.main;
            int off = 0, visible = 0, skippedInstr = 0;
            foreach (MeshRenderer r in UnityEngine.Object.FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
            {
                if (r.shadowCastingMode != UnityEngine.Rendering.ShadowCastingMode.On || !r.enabled || r.forceRenderingOff) continue;
                bool near = false; Bounds rb = r.bounds;
                foreach (Bounds b in boxes) if (b.Intersects(rb)) { near = true; break; }
                if (!near) continue;
                if (r.GetComponentInParent<LapInstrument>() != null || r.GetComponentInParent<Endoscope>() != null) { skippedInstr++; continue; }
                r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                off++;
                if (cam != null && (cam.cullingMask & (1 << r.gameObject.layer)) != 0) visible++;
            }
            Debug.Log("[Surgeo] Dissect world: atlas shadows off: " + off + " renderers no longer cast shadows (" + visible + " of them on a layer the scope camera draws; " + skippedInstr + " instrument or scope renderers left).");
        }
        /// <summary>Diagnostic only (no behaviour change): every renderer that casts shadows, is on, and lies within 2 cm of a world organ's bounds; and every light with shadows.</summary>
        void LogShadowCasters(string when)
        {
            
            var boxes = new List<Bounds>();
            foreach (Organ po in _organs) if (po.Renderer != null) { Bounds b = po.Renderer.bounds; b.Expand(0.04f); boxes.Add(b); }
            if (boxes.Count == 0) { Debug.Log("[Surgeo] Dissect world: shadow casters " + when + ": no organ bounds."); return; }
            int found = 0, shown = 0;
            var sb = new System.Text.StringBuilder();
            foreach (Renderer r in UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None))
            {
                if (r.shadowCastingMode == UnityEngine.Rendering.ShadowCastingMode.Off || !r.enabled || r.forceRenderingOff || !r.gameObject.activeInHierarchy) continue;
                bool near = false; Bounds rb = r.bounds;
                foreach (Bounds b in boxes) if (b.Intersects(rb)) { near = true; break; }
                if (!near) continue;
                found++;
                if (shown < 40)
                {
                    shown++;
                    string path = r.name; Transform tp = r.transform.parent; int depth = 0;
                    while (tp != null && depth++ < 6) { path = tp.name + "/" + path; tp = tp.parent; }
                    sb.Append("\n    ").Append(path).Append("  [").Append(r.shadowCastingMode).Append(", ").Append(r.GetType().Name).Append("]");
                }
            }
            Debug.Log("[Surgeo] Dissect world: shadow casters " + when + " (renderers on, not force-off, within 2 cm of a world organ): " + found + (found > shown ? " (first " + shown + ")" : "") + sb);
            var lt = new System.Text.StringBuilder(); int nl = 0;
            foreach (Light l in UnityEngine.Object.FindObjectsByType<Light>(FindObjectsSortMode.None))
            {
                if (l.shadows == LightShadows.None || !l.isActiveAndEnabled) continue;
                nl++;
                lt.Append("\n    ").Append(l.name).Append("  [").Append(l.type).Append(", ").Append(l.shadows);
                lt.Append("]");
            }
            Debug.Log("[Surgeo] Dissect world: lights with shadows " + when + ": " + nl + lt);
        }

        void ScanShadowProxies(bool force)
        {
            int proxies = 0, proxiesOff = 0; var proxyOrgans = new System.Text.StringBuilder();
            foreach (Organ po in _organs)
            {
                if (po.Renderer == null) continue;
                int here = 0;
                foreach (MeshRenderer pr in po.Renderer.GetComponentsInChildren<MeshRenderer>(true))
                {
                    if (pr == po.Renderer || pr.shadowCastingMode != UnityEngine.Rendering.ShadowCastingMode.ShadowsOnly) continue;
                    here++;
                    if (s_NoProxyShadow) { pr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off; proxiesOff++; }
                }
                if (here > 0) { proxies += here; if (proxyOrgans.Length < 600) proxyOrgans.Append(po.Name).Append(' '); }
            }
            if (force || proxiesOff > 0)
                Debug.Log("[Surgeo] Dissect world: shadows only proxies on the world's organs: " + proxies + (s_NoProxyShadow ? " (switched off: " + proxiesOff + ")" : " (left on)") + (proxies > 0 ? ": " + proxyOrgans : "") + ".");
        }

        bool Bind(Vector3 p, int group, int[] nodes, float[] weights, int at, int cls = 1, bool fine = false, int organ = -1, float wide = 0f)
        {
            Lat L = fine && _fine != null ? _fine : _coarse;
            Vector3 _origin = L.Origin; int _nx = L.Nx, _ny = L.Ny, _nz = L.Nz; int[] _nodeAt = L.NodeAt;
            int Idx(int ii, int jj, int kk) => ii + _nx * (jj + _ny * kk);
            Vector3 g = (p - _origin) / L.H;
            // A splat of a thin tissue: carried by the eight nearest particles of its own organ within a few cells, weighted
            // smoothly. (Run dw53: at the sheet's rim a splat had one or two particles in its cell, some of them the duct's,
            // and followed each one's own small shifts: the ragged rim and loose dots of the yellow sheet.)
            if (wide > 0f && organ >= 0)
            {
                int wr = Mathf.CeilToInt(wide); float R2 = wide * wide * L.H * L.H; int got = 0;
                for (int q = 0; q < 8; q++) { nodes[at + q] = -1; weights[at + q] = 0f; }
                int wi = Mathf.RoundToInt(g.x), wj = Mathf.RoundToInt(g.y), wk = Mathf.RoundToInt(g.z);
                for (int k = wk - wr; k <= wk + wr; k++) for (int j = wj - wr; j <= wj + wr; j++) for (int i = wi - wr; i <= wi + wr; i++)
                {
                    if (i < 0 || j < 0 || k < 0 || i >= _nx || j >= _ny || k >= _nz) continue;
                    int a = _nodeAt[Idx(i, j, k)];
                    if (a < 0 || ((_info[a] >> 16) & 0xFFF) != organ) continue;
                    float d2 = (_rest[a] - p).sqrMagnitude;
                    if (d2 >= R2) continue;
                    float w = (1f - d2 / R2) * (1f - d2 / R2);
                    int slot = -1;
                    if (got < 8) slot = got++;
                    else { float lw = w; for (int q = 0; q < 8; q++) if (weights[at + q] < lw) { lw = weights[at + q]; slot = q; } }
                    if (slot >= 0) { nodes[at + slot] = a; weights[at + slot] = w; }
                }
                float ws = 0f; for (int q = 0; q < 8; q++) ws += weights[at + q];
                if (ws > 1e-6f) { for (int q = 0; q < 8; q++) weights[at + q] /= ws; return true; }
                for (int q = 0; q < 8; q++) { nodes[at + q] = -1; weights[at + q] = 0f; }
            }
            int i0 = Mathf.FloorToInt(g.x), j0 = Mathf.FloorToInt(g.y), k0 = Mathf.FloorToInt(g.z);
            float fx = g.x - i0, fy = g.y - j0, fz = g.z - k0, sum = 0f;
            // -surgeo-world-contact-skin 1: a static organ's splat is carried by its own organ's particles when there are any (pass 0)
            bool ownFirst = s_ContactSkin && organ >= 0 && group != 1;
            for (int pass = ownFirst ? 0 : 1; pass < 2; pass++)
            {
            bool ownOnly = pass == 0; sum = 0f;
            for (int q = 0; q < 8; q++)
            {
                int i = i0 + (q & 1), j = j0 + ((q >> 1) & 1), k = k0 + (q >> 2);
                int a = i >= 0 && j >= 0 && k >= 0 && i < _nx && j < _ny && k < _nz ? _nodeAt[Idx(i, j, k)] : -1;
                if (a >= 0 && (((_info[a] & 255) == 1) != (group == 1) || ((_info[a] >> 10) & 63) != cls)) a = -1;
                if (a >= 0 && ownOnly && ((_info[a] >> 16) & 0xFFF) != organ) a = -1;
                float w = ((q & 1) != 0 ? fx : 1f - fx) * (((q >> 1) & 1) != 0 ? fy : 1f - fy) * ((q >> 2) != 0 ? fz : 1f - fz);
                if (a < 0 || w <= 1e-6f) { nodes[at + q] = -1; weights[at + q] = 0f; continue; }
                nodes[at + q] = a; weights[at + q] = w; sum += w;
            }
            if (sum > 1e-4f) { for (int q = 0; q < 8; q++) weights[at + q] /= sum; return true; }
            for (int q = 0; q < 8; q++) { nodes[at + q] = -1; weights[at + q] = 0f; }
            int best = -1; float bd = float.MaxValue;
            int ci = Mathf.RoundToInt(g.x), cj = Mathf.RoundToInt(g.y), ck = Mathf.RoundToInt(g.z);
            for (int k = ck - 2; k <= ck + 2; k++) for (int j = cj - 2; j <= cj + 2; j++) for (int i = ci - 2; i <= ci + 2; i++)
            {
                if (i < 0 || j < 0 || k < 0 || i >= _nx || j >= _ny || k >= _nz) continue;
                int a = _nodeAt[Idx(i, j, k)];
                if (a < 0 || ((_info[a] & 255) == 1) != (group == 1) || ((_info[a] >> 10) & 63) != cls) continue;
                if (ownOnly && ((_info[a] >> 16) & 0xFFF) != organ) continue;
                float d = (_rest[a] - p).sqrMagnitude;
                if (d < bd) { bd = d; best = a; }
            }
            if (best >= 0) { nodes[at] = best; weights[at] = 1f; return true; }
            }
            return false;
        }

        /// <summary>
        /// Inside votes for every lattice point from a closed surface: along each axis, the points between an odd and the
        /// next even crossing of the surface on their grid line get a vote (a point is inside with two of the three).
        /// </summary>
        /// <summary>Gives the free cells of the lattice in use within reach (in cells) of a surface to an organ.</summary>
        void MarkNear(Vector3[] v, int[] tris, float reach, int owner)
        {
            float h = _lh, r2 = reach * reach;
            for (int t = 0; t + 2 < tris.Length; t += 3)
            {
                Vector3 A = (v[tris[t]] - _origin) / h, B = (v[tris[t + 1]] - _origin) / h, C = (v[tris[t + 2]] - _origin) / h;
                Vector3 lo = Vector3.Min(A, Vector3.Min(B, C)), hi = Vector3.Max(A, Vector3.Max(B, C));
                int i0 = Mathf.Max(0, Mathf.CeilToInt(lo.x - reach)), i1 = Mathf.Min(_nx - 1, Mathf.FloorToInt(hi.x + reach));
                int j0 = Mathf.Max(0, Mathf.CeilToInt(lo.y - reach)), j1 = Mathf.Min(_ny - 1, Mathf.FloorToInt(hi.y + reach));
                int k0 = Mathf.Max(0, Mathf.CeilToInt(lo.z - reach)), k1 = Mathf.Min(_nz - 1, Mathf.FloorToInt(hi.z + reach));
                for (int k = k0; k <= k1; k++) for (int j = j0; j <= j1; j++) for (int i = i0; i <= i1; i++)
                {
                    int c = Idx(i, j, k);
                    if (_owner[c] != 0) continue;
                    Vector3 p = new Vector3(i, j, k);
                    if ((ClosestOnTriangle(p, A, B, C) - p).sqrMagnitude <= r2) _owner[c] = owner;
                }
            }
        }

        static Vector3 ClosestOnTriangle(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
        {
            Vector3 ab = b - a, ac = c - a, ap = p - a;
            float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
            if (d1 <= 0f && d2 <= 0f) return a;
            Vector3 bp = p - b;
            float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
            if (d3 >= 0f && d4 <= d3) return b;
            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0f && d1 >= 0f && d3 <= 0f) return a + ab * (d1 / (d1 - d3));
            Vector3 cp = p - c;
            float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
            if (d6 >= 0f && d5 <= d6) return c;
            float vb = d5 * d2 - d1 * d6;
            if (vb <= 0f && d2 >= 0f && d6 <= 0f) return a + ac * (d2 / (d2 - d6));
            float va = d3 * d6 - d5 * d4;
            if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f) return b + (c - b) * ((d4 - d3) / ((d4 - d3) + (d5 - d6)));
            float den = va + vb + vc;
            if (Mathf.Abs(den) < 1e-20f) return a;
            return a + ab * (vb / den) + ac * (vc / den);
        }

        /// <summary>Gives the free cells of the lattice in use whose centre lies in one of the tetrahedra (or within a tenth of a cell of one) to an organ.</summary>
        void FillTets(Vector3[] v, int[] tets, int owner)
        {
            float h = _lh;
            for (int t = 0; t + 3 < tets.Length; t += 4)
            {
                Vector3 A = (v[tets[t]] - _origin) / h, B = (v[tets[t + 1]] - _origin) / h, C = (v[tets[t + 2]] - _origin) / h, D = (v[tets[t + 3]] - _origin) / h;
                Vector3 e1 = B - A, e2 = C - A, e3 = D - A;
                float det = Vector3.Dot(e1, Vector3.Cross(e2, e3));
                if (Mathf.Abs(det) < 1e-9f) continue;
                Vector3 r1 = Vector3.Cross(e2, e3) / det, r2 = Vector3.Cross(e3, e1) / det, r3 = Vector3.Cross(e1, e2) / det;
                // the slack in barycentric terms: a tenth of a cell over the tetrahedron's smallest height
                float eps = 0.1f * Mathf.Max(r1.magnitude, Mathf.Max(r2.magnitude, Mathf.Max(r3.magnitude, (r1 + r2 + r3).magnitude)));
                eps = Mathf.Min(eps, 0.5f);
                Vector3 lo = Vector3.Min(Vector3.Min(A, B), Vector3.Min(C, D)), hi = Vector3.Max(Vector3.Max(A, B), Vector3.Max(C, D));
                int i0 = Mathf.Max(0, Mathf.CeilToInt(lo.x - 0.1f)), i1 = Mathf.Min(_nx - 1, Mathf.FloorToInt(hi.x + 0.1f));
                int j0 = Mathf.Max(0, Mathf.CeilToInt(lo.y - 0.1f)), j1 = Mathf.Min(_ny - 1, Mathf.FloorToInt(hi.y + 0.1f));
                int k0 = Mathf.Max(0, Mathf.CeilToInt(lo.z - 0.1f)), k1 = Mathf.Min(_nz - 1, Mathf.FloorToInt(hi.z + 0.1f));
                for (int k = k0; k <= k1; k++)
                for (int j = j0; j <= j1; j++)
                for (int i = i0; i <= i1; i++)
                {
                    int c = Idx(i, j, k);
                    if (_owner[c] != 0) continue;
                    Vector3 q = new Vector3(i, j, k) - A;
                    float u = Vector3.Dot(q, r1), w = Vector3.Dot(q, r2), x = Vector3.Dot(q, r3);
                    if (u < -eps || w < -eps || x < -eps || u + w + x > 1f + eps) continue;
                    _owner[c] = owner;
                }
            }
        }

        void Voxelize(Vector3[] v, int[] tris, byte[] votes)
        {
            float h = _lh;
            int[] dims = { _nx, _ny, _nz };
            for (int axis = 0; axis < 3; axis++)
            {
                int b = (axis + 1) % 3, c = (axis + 2) % 3;
                int nb = dims[b], nc = dims[c], na = dims[axis];
                var lines = new List<float>[nb * nc];
                for (int t = 0; t + 2 < tris.Length; t += 3)
                {
                    Vector3 A = (v[tris[t]] - _origin) / h, B = (v[tris[t + 1]] - _origin) / h, C = (v[tris[t + 2]] - _origin) / h;
                    float ab0 = A[b], ac0 = A[c], bb0 = B[b], bc0 = B[c], cb0 = C[b], cc0 = C[c];
                    float det = (bb0 - ab0) * (cc0 - ac0) - (cb0 - ab0) * (bc0 - ac0);
                    if (Mathf.Abs(det) < 1e-12f) continue;
                    int ib0 = Mathf.Max(0, Mathf.CeilToInt(Mathf.Min(ab0, Mathf.Min(bb0, cb0)) - 1f)), ib1 = Mathf.Min(nb - 1, Mathf.FloorToInt(Mathf.Max(ab0, Mathf.Max(bb0, cb0))));
                    int ic0 = Mathf.Max(0, Mathf.CeilToInt(Mathf.Min(ac0, Mathf.Min(bc0, cc0)) - 1f)), ic1 = Mathf.Min(nc - 1, Mathf.FloorToInt(Mathf.Max(ac0, Mathf.Max(bc0, cc0))));
                    for (int ic = ic0; ic <= ic1; ic++)
                    for (int ib = ib0; ib <= ib1; ib++)
                    {
                        // the grid line a hair off the lattice, so it does not run through vertices and edges
                        float pb = ib + 0.00037f, pc = ic + 0.00061f;
                        float u = ((pb - ab0) * (cc0 - ac0) - (cb0 - ab0) * (pc - ac0)) / det;
                        float w = ((bb0 - ab0) * (pc - ac0) - (pb - ab0) * (bc0 - ac0)) / det;
                        if (u < 0f || w < 0f || u + w > 1f) continue;
                        float ta = A[axis] + u * (B[axis] - A[axis]) + w * (C[axis] - A[axis]);
                        (lines[ib + nb * ic] ??= new List<float>(4)).Add(ta);
                    }
                }
                for (int ic = 0; ic < nc; ic++)
                for (int ib = 0; ib < nb; ib++)
                {
                    List<float> l = lines[ib + nb * ic];
                    if (l == null || l.Count < 2) continue;
                    l.Sort();
                    for (int e = 0; e + 1 < l.Count; e += 2)
                    {
                        int a0 = Mathf.Max(0, Mathf.CeilToInt(l[e])), a1 = Mathf.Min(na - 1, Mathf.FloorToInt(l[e + 1]));
                        for (int ia = a0; ia <= a1; ia++)
                        {
                            int i = axis == 0 ? ia : (b == 0 ? ib : ic), j = axis == 1 ? ia : (b == 1 ? ib : ic), k = axis == 2 ? ia : (b == 2 ? ib : ic);
                            votes[Idx(i, j, k)]++;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// The splats of an organ's surface (world, as built), as StaticSplatRenderer bakes them: a grid of points round a
        /// smoothed copy of the surface, those in a thin shell put onto it, each with the smooth normal and its submesh.
        /// </summary>
        void BakeShell(Organ o, float h, float band, int smooth)
        {
            Vector3[] v = o.V; int[] tris = o.Tris;
            int nv = v.Length, nt = tris.Length / 3;
            var weld = new Dictionary<Vector3, int>(nv);
            var wid = new int[nv];
            var wpos = new List<Vector3>(nv);
            for (int i = 0; i < nv; i++)
            {
                if (!weld.TryGetValue(v[i], out int w)) { w = wpos.Count; weld[v[i]] = w; wpos.Add(v[i]); }
                wid[i] = w;
            }
            int nw = wpos.Count;
            var wt = new int[tris.Length];
            for (int i = 0; i < tris.Length; i++) wt[i] = wid[tris[i]];
            Vector3[] sp = StaticSplatRenderer.Taubin(wpos.ToArray(), wt, smooth);
            var wn = new Vector3[nw];
            for (int t = 0; t < nt; t++)
            {
                int a = wt[3 * t], b = wt[3 * t + 1], c = wt[3 * t + 2];
                Vector3 fn = Vector3.Cross(sp[b] - sp[a], sp[c] - sp[a]);
                wn[a] += fn; wn[b] += fn; wn[c] += fn;
            }
            for (int i = 0; i < nw; i++) { float l = wn[i].magnitude; wn[i] = l > 1e-20f ? wn[i] / l : Vector3.up; }
            Vector3 lo = Vector3.positiveInfinity;
            for (int i = 0; i < nw; i++) lo = Vector3.Min(lo, sp[i]);
            lo -= Vector3.one * (band + 2f) * h;
            float reach = (band + 0.75f) * h;
            var cell = new Dictionary<long, int>(1 << 15);
            var gp = new List<Vector3>(1 << 15); var gd2 = new List<float>(1 << 15); var gt = new List<int>(1 << 15); var gu = new List<Vector3>(1 << 15);
            for (int t = 0; t < nt; t++)
            {
                Vector3 A = sp[wt[3 * t]], B = sp[wt[3 * t + 1]], C = sp[wt[3 * t + 2]];
                Vector3 tlo = Vector3.Min(A, Vector3.Min(B, C)) - Vector3.one * reach, thi = Vector3.Max(A, Vector3.Max(B, C)) + Vector3.one * reach;
                int i0 = Mathf.CeilToInt((tlo.x - lo.x) / h), i1 = Mathf.FloorToInt((thi.x - lo.x) / h);
                int j0 = Mathf.CeilToInt((tlo.y - lo.y) / h), j1 = Mathf.FloorToInt((thi.y - lo.y) / h);
                int k0 = Mathf.CeilToInt((tlo.z - lo.z) / h), k1 = Mathf.FloorToInt((thi.z - lo.z) / h);
                if ((long)(i1 - i0 + 1) * (j1 - j0 + 1) * (k1 - k0 + 1) > 4_000_000) continue;
                for (int k = k0; k <= k1; k++)
                for (int j = j0; j <= j1; j++)
                for (int i = i0; i <= i1; i++)
                {
                    Vector3 p = new Vector3(lo.x + i * h, lo.y + j * h, lo.z + k * h);
                    Vector3 q = StaticSplatRenderer.Closest(p, A, B, C, out float wa, out float wb, out float wc);
                    float d2 = (p - q).sqrMagnitude;
                    if (d2 > reach * reach) continue;
                    long key = ((long)(i + 1) << 42) | ((long)(j + 1) << 21) | (long)(k + 1);
                    if (cell.TryGetValue(key, out int s)) { if (d2 < gd2[s]) { gd2[s] = d2; gt[s] = t; gu[s] = new Vector3(wa, wb, wc); } }
                    else { cell[key] = gp.Count; gp.Add(p); gd2.Add(d2); gt.Add(t); gu.Add(new Vector3(wa, wb, wc)); }
                }
            }
            o.SplatAt.Clear(); o.SplatN.Clear(); o.SplatSub.Clear();
            for (int s = 0; s < gp.Count; s++)
            {
                int t = gt[s]; Vector3 w = gu[s];
                int a = wt[3 * t], b = wt[3 * t + 1], c = wt[3 * t + 2];
                Vector3 q = sp[a] * w.x + sp[b] * w.y + sp[c] * w.z;
                Vector3 nq = wn[a] * w.x + wn[b] * w.y + wn[c] * w.z;
                float nl = nq.magnitude;
                nq = nl > 1e-12f ? nq / nl : Vector3.up;
                float d = Vector3.Dot(gp[s] - q, nq) >= 0f ? Mathf.Sqrt(gd2[s]) : -Mathf.Sqrt(gd2[s]);
                if (d > 0.5f * h || d < -band * h) continue;
                // On the surface itself (the nearest point of it). Before run s53 the grid point was moved back along the normal
                // by its distance, which is on the surface only for a point straight above it: round the rim of a thin sheet the
                // splats stood off it as loose crumbs (the yellow patch over Calot's triangle, run dw50).
                o.SplatAt.Add(Arg("-surgeo-dissect-world-splat-project", 0f) > 0.5f ? gp[s] - d * nq : q); o.SplatN.Add(nq); o.SplatSub.Add(o.TriSub[t]);
            }
        }

        // -surgeo-world-rt-clean 1: the hidden originals and the splat draws leave the ray-tracing structure (no ghost shadows)
        static readonly bool RtClean = SurgeoCommandLine.RawValue("-surgeo-world-rt-clean") == "1";
        int _rtCleanOrig, _rtCleanSplat;

        void RtCleanOriginal(Organ o)
        {
            if (!RtClean || o.Renderer == null) return;
            if (!o.RtSaved) { o.RtSaved = true; o.RtOld = o.Renderer.rayTracingMode; o.RtShadowOld = o.Renderer.shadowCastingMode; _rtCleanOrig++; }
            // set every call: MarkSoftBodies and OrganGive can put the original back into ray tracing
            o.Renderer.rayTracingMode = UnityEngine.Experimental.Rendering.RayTracingMode.Off;
            o.Renderer.shadowCastingMode = ShadowCastingMode.Off;
        }

        void BuildDraw(Organ o)
        {
            if (o.SplatCount == 0) return;
            o.Draw = new GameObject(o.Name + " (world splats)");
            o.Draw.transform.SetParent(transform, false);
            o.Draw.layer = o.T.gameObject.layer;
            var mf = o.Draw.AddComponent<MeshFilter>();
            var mr = o.Draw.AddComponent<MeshRenderer>();
            mr.shadowCastingMode = ShadowCastingMode.Off;
            if (RtClean) { mr.rayTracingMode = UnityEngine.Experimental.Rendering.RayTracingMode.Off; _rtCleanSplat++; }
            Material[] src = o.Renderer != null ? o.Renderer.sharedMaterials : new Material[0];
            var mats = new Material[o.SubCount];
            for (int i = 0; i < o.SubCount; i++) mats[i] = DissectSplatRenderer.SplatMaterial(src.Length > i ? src[i] : (src.Length > 0 ? src[src.Length - 1] : null));
            SplatSurface.Dull(mats, o.Name);      // -surgeo-splat-shine (SplatSurface.cs): duller copies of the wet materials; nothing when off
            mr.sharedMaterials = mats;
            if (o.Renderer != null) { mr.receiveShadows = o.Renderer.receiveShadows; mr.renderingLayerMask = o.Renderer.renderingLayerMask; }
            if (!o.IsTissue) { var block = new MaterialPropertyBlock(); block.SetFloat("_SurgeoSplat", 2f); mr.SetPropertyBlock(block); }
            CtDraw(o, mr);

            int count = o.SplatCount;
            o.Mesh = new Mesh { name = o.Name + "_world_splats", indexFormat = IndexFormat.UInt32 };
            o.Mesh.vertexBufferTarget |= GraphicsBuffer.Target.Raw;
            o.Mesh.SetVertexBufferParams(4 * count,
                new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3),
                new VertexAttributeDescriptor(VertexAttribute.Normal, VertexAttributeFormat.Float32, 3),
                new VertexAttributeDescriptor(VertexAttribute.Color, VertexAttributeFormat.UNorm8, 4),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord1, VertexAttributeFormat.Float32, 2),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord2, VertexAttributeFormat.Float32, 2),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord3, VertexAttributeFormat.Float32, 2));
            var idx = MemTrim ? MtQuadIndex(6 * count) : new int[6 * count];      // -surgeo-mem-trim 1: one pooled array (at least 6 x count; the loop writes those)
            for (int q = 0; q < count; q++)
            {
                int v = 4 * q, i = 6 * q;
                idx[i] = v; idx[i + 1] = v + 1; idx[i + 2] = v + 2; idx[i + 3] = v; idx[i + 4] = v + 2; idx[i + 5] = v + 3;
            }
            var flags = MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices;
            o.Mesh.SetIndexBufferParams(6 * count, IndexFormat.UInt32);
            o.Mesh.SetIndexBufferData(idx, 0, 0, 6 * count, flags);
            int[] starts = _subStarts[o];
            o.Mesh.subMeshCount = o.SubCount;
            for (int sm = 0; sm < o.SubCount; sm++) o.Mesh.SetSubMesh(sm, new SubMeshDescriptor(6 * starts[sm], 6 * (starts[sm + 1] - starts[sm])), flags);
            Bounds b = _box; b.Expand(0.2f);
            o.Mesh.bounds = b;
            MtMeshUpload(o);      // -surgeo-mem-trim 1: a never-cut organ's mesh keeps no CPU copy (its GPU buffer stays, written by the compute shader); nothing when off
            mf.sharedMesh = o.Mesh;
            o.Vb = o.Mesh.GetVertexBuffer(0);
            if (o.Renderer != null) o.Renderer.forceRenderingOff = true;
            RtCleanOriginal(o);
        }

        // ------------------------------------------------------------------ the fields of what is not in the world

        void GatherMesh(MeshFilter f, Bounds box, float side, bool fresh)
        {
            if (fresh) { _corners.Clear(); _fronts.Clear(); _ids.Clear(); _idVertices = 0; }
            Mesh m = f != null ? f.sharedMesh : null;
            if (m == null || !m.isReadable) return;
            Renderer r = f.GetComponent<Renderer>();
            if (r != null && !r.bounds.Intersects(box)) return;
            m.GetVertices(_vertsScratch);
            int[] t = m.triangles;
            float wind = side;
            if (side == 0f)
            {
                // a closed organ's winding: outward when its signed volume is positive
                double vol = 0;
                for (int j = 0; j + 2 < t.Length; j += 3) vol += Vector3.Dot(_vertsScratch[t[j]], Vector3.Cross(_vertsScratch[t[j + 1]], _vertsScratch[t[j + 2]]));
                wind = vol >= 0 ? 1f : -1f;
            }
            Matrix4x4 toWorld = f.transform.localToWorldMatrix;
            Vector3 bmin = box.min, bmax = box.max;
            for (int j = 0; j + 2 < t.Length; j += 3)
            {
                Vector3 a = toWorld.MultiplyPoint3x4(_vertsScratch[t[j]]), b = toWorld.MultiplyPoint3x4(_vertsScratch[t[j + 1]]), c = toWorld.MultiplyPoint3x4(_vertsScratch[t[j + 2]]);
                Vector3 lo = Vector3.Min(a, Vector3.Min(b, c)), hi = Vector3.Max(a, Vector3.Max(b, c));
                if (hi.x < bmin.x || lo.x > bmax.x || hi.y < bmin.y || lo.y > bmax.y || hi.z < bmin.z || lo.z > bmax.z) continue;
                Vector3 nrm = Vector3.Cross(b - a, c - a);
                float len = nrm.magnitude;
                if (len < 1e-10f) continue;
                nrm /= len;
                _corners.Add(a); _corners.Add(b); _corners.Add(c);
                _fronts.Add(nrm * wind);
                _ids.Add(_idVertices + t[j]); _ids.Add(_idVertices + t[j + 1]); _ids.Add(_idVertices + t[j + 2]);
            }
            _idVertices += _vertsScratch.Count;
        }

        void GatherOthers(Bounds box)
        {
            _corners.Clear(); _fronts.Clear(); _ids.Clear(); _idVertices = 0;
            foreach (MeshFilter f in _otherMeshes) GatherMesh(f, box, 0f, false);
        }

        readonly List<MeshBlend> _blends = new List<MeshBlend>();

        /// <summary>
        /// The blends that move the organs that are not in the world (the table's tilt, the gas), by their weights in
        /// steps of 0.02. Not the meshes' write counts: OrganGive writes them every few frames while a shaft is near, and
        /// the field was built again every 150 frames for it, about 75 ms on the main thread each time (run dw1).
        /// </summary>
        long OthersHash()
        {
            long hash = 17;
            foreach (MeshBlend b in _blends) if (b != null) hash = hash * 31 + Mathf.RoundToInt(b.Weight * 50f);
            return hash;
        }

        void FindBlends()
        {
            _blends.Clear();
            var others = new HashSet<MeshFilter>(_otherMeshes);
            foreach (MeshBlend b in FindObjectsByType<MeshBlend>(FindObjectsSortMode.None))
            {
                bool moves = false;
                foreach (MeshBlend.Entry e in b.Entries) if (e.Filter != null && others.Contains(e.Filter)) { moves = true; break; }
                if (moves) _blends.Add(b);
            }
        }

        void FieldUpkeep()
        {
            if (_others == null) return;
            _others.Finish(ReadbackWait);      // -surgeo-world-readback-wait: a background build is waited for and swapped in at the next step, not when its job happens to end
            if (_fieldEvery <= 0 || _others.Busy || Time.frameCount - _fieldFrame < _fieldEvery) return;
            _fieldFrame = Time.frameCount;
            long hash = OthersHash();
            if (hash == _fieldHash) return;
            _fieldHash = hash;
            Bounds box = _others.Box;
            GatherOthers(box);
            _others.Schedule(_corners, _fronts, box, _ids, _idVertices);
            _fieldBuilds++;
        }

        void UploadField(StaticDistanceField f, ref ComputeBuffer buffer, ref int version)
        {
            if (f == null || !f.Ready || f.Version == version) return;
            if (buffer == null || buffer.count < f.Dist.Length) { buffer?.Release(); buffer = new ComputeBuffer(f.Dist.Length, 4); }
            buffer.SetData(f.Dist);
            version = f.Version;
        }

        // ------------------------------------------------------------------ cuts

        // Every cut of the surgery goes through CuttableObject.TryCut as a blade sweep (a quad in the world). Here it
        // breaks the shape constraints it passes through: a block loses the particles that lie across the sweep from
        // the block's middle (they stay in the overlapping blocks on their own side), and splats and the old bodies'
        // particles let go of the lattice particles across it. No new connectivity is made: tissue is cut by forgetting.
        struct Sweep { public Vector3 B0, T0, B1, T1; public int Organ; }
        readonly List<Sweep> _sweeps = new List<Sweep>();
        AsyncGPUReadbackRequest _cutRead, _cutReadF; bool _cutReading; int _cutTaken;
        float3x3[] _fCut; bool[] _faced; float _kerf; int _cutFaces, _cutKerf;
        int[] _regNodesA, _nodeRegA, _regAltA, _embNA, _nearStamp, _regStamp; Vector3[] _regRestMeanA, _ptOffA, _ptRestA; float[] _regMassA, _embWA, _embInvW2A; float3x3[] _regInvAqqA; WSplat[] _splatsA;
        static readonly bool s_CutRegionB = Arg("-surgeo-world-cut-region-b", 0f) > 0.5f;
        ComputeBuffer _gRegParent; int[] _regParentA; readonly List<int> _regParentDirty = new List<int>();
        int _regSpareNext, _regSpareEnd; bool _regOnDirty, _regBFullWarned; int _regBMade, _regBParticles, _regBWouldLoose, _regBUnmade;
        int _stamp, _cutSweeps, _cutRegions, _cutLeft, _cutSplats, _cutPoints, _cutNewPoints, _cutLogs;
        bool _embDirty;
        Vector3[] _xCut; int[] _splatNode0; int _looseChecked, _cutLoose;
        const int Loose = 1 << 30;      // _Info bit: a sliver cut loose (bits 10 to 15 are the body class, 16 up the organ)
        readonly List<int> _dirtyInfo = new List<int>();
        readonly List<int> _dirtyRegions = new List<int>(), _dirtyNodes = new List<int>(), _dirtySplats = new List<int>(), _candRegions = new List<int>();

        void OnSweep(SoftBodyObject body, BladeSweep sweep)
        {
            if (!_built || body == null) return;
            int mine = -1;
            for (int bi = 0; bi < _bodies.Count; bi++) if (_bodies[bi].Body == body) { mine = bi; break; }
            if (mine < 0) return;
            WholeNoteCut(mine);      // -surgeo-dissect-world-whole: a cut organ goes on without the whole-piece term
            _sweeps.Add(new Sweep { Organ = mine, B0 = CoreConvert.ToVector3(sweep.Base0), T0 = CoreConvert.ToVector3(sweep.Tip0), B1 = CoreConvert.ToVector3(sweep.Base1), T1 = CoreConvert.ToVector3(sweep.Tip1) });
            ToolChecksNoteAction("cut", 0.25f * CoreConvert.ToVector3(sweep.Base0 + sweep.Tip0 + sweep.Base1 + sweep.Tip1), mine);      // -surgeo-selfcheck-tools (organs [0, _bodyCount) are the bodies')
        }

        // -surgeo-dissect-world-cut-ms: the main thread time a step gives the blade sweeps (default 10 ms, at least one sweep
        // a step; the rest wait for the next step on the same positions). All at once they took 60 to 93 ms in 27 steps
        // of a run and made most of its frames over 0.1 s (run p44). 0: all at once, as before.
        static readonly float CutBudgetMs = float.TryParse(SurgeoCommandLine.RawValue("-surgeo-dissect-world-cut-ms"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float cbm) ? cbm : 10f;
        bool _cutHave;

        void CutUpkeep()
        {
            if (_sweeps.Count > 0 || _cutReading || _cutHave)
            {
                // -surgeo-world-readback-wait: the read made and waited for here, so the branch below applies the sweeps on this step's positions
                if (ReadbackWait && !_cutReading && !_cutHave) { _cutRead = AsyncGPUReadback.Request(_gX); _cutReadF = AsyncGPUReadback.Request(_gNodeF); _cutRead.WaitForCompletion(); _cutReadF.WaitForCompletion(); _cutReading = true; _cutTaken = _sweeps.Count; }
                if (!_cutReading && !_cutHave) { _cutRead = AsyncGPUReadback.Request(_gX); _cutReadF = AsyncGPUReadback.Request(_gNodeF); _cutReading = true; _cutTaken = _sweeps.Count; }
                else if (_cutReading && _cutRead.done && _cutReadF.done)
                {
                    _cutReading = false;
                    _cutTaken = Mathf.Min(_cutTaken, _sweeps.Count);
                    bool ok = false;
                    if (!_cutRead.hasError)
                    {
                        NativeArray<Vector3> xn = _cutRead.GetData<Vector3>();
                        if (xn.Length >= _nodes)
                        {
                            if (_xCut == null || _xCut.Length != xn.Length) _xCut = new Vector3[xn.Length];
                            xn.CopyTo(_xCut);     // a managed copy: reading the native array element by element took 50 to 75 ms a sweep (run dw9)
                            _fCut = null;
                            if (!_cutReadF.hasError)
                            {
                                NativeArray<float3x3> fn = _cutReadF.GetData<float3x3>();
                                if (fn.Length >= _nodes) { if (_fCutBuf == null || _fCutBuf.Length != fn.Length) _fCutBuf = new float3x3[fn.Length]; fn.CopyTo(_fCutBuf); _fCut = _fCutBuf; }
                            }
                            ok = true;
                        }
                    }
                    if (ok) _cutHave = _cutTaken > 0;
                    else { _sweeps.RemoveRange(0, _cutTaken); _cutTaken = 0; }
                }
                if (_cutHave)
                {
                    Vector3[] x = _xCut;
                    long t0 = Stopwatch.GetTimestamp();
                    int left0 = _cutLeft, reg0 = _cutRegions, sp0 = _cutSplats, pt0 = _cutPoints;
                    int done = 0;
                    // a backlog of over 16 sweeps is worked off at once (the cut must not fall behind the blade)
                    Array.Clear(_cutMs, 0, _cutMs.Length);
                    _cutNearN = _cutCandN = _cutSplatN = _cutFaceSkipN = 0;
                    while (done < _cutTaken && (done == 0 || CutBudgetMs <= 0f || ReadbackWait || _cutTaken > 16 || (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency < CutBudgetMs)) ApplySweep(x, _sweeps[done++]);
                    long tf = Stopwatch.GetTimestamp();
                    FlushCut();
                    if (s_CutRegionB) RegionBLog(done);
                    _cutMs[5] = Ms(tf);
                    _cutSweeps += done;
                    WholeAfterCut();      // -surgeo-dissect-world-whole-pieces: the pieces are found again (off: nothing)
                    if (_cutLogs++ < 60)
                        Debug.Log("[Surgeo] Dissect world: " + done + " blade sweeps (" + _cutSweeps + " so far): " + (_cutRegions - reg0) + " blocks let go of " + (_cutLeft - left0) + " particles across the cut, " + (_cutSplats - sp0) + " splats and " + (_cutPoints - pt0) + " old particles rebound to their side, " + _cutLoose + " slivers cut loose and taken away, " + _cutKerf + " splats in the cut's width gone and " + _cutFaces + " splats of cut faces made so far, in " + ((Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency).ToString("0.0") + " ms (finding blocks " + _cutMs[0].ToString("0.0") + ", parting " + _cutMs[1].ToString("0.0") + ", faces " + _cutMs[2].ToString("0.0") + ", splats " + _cutMs[3].ToString("0.0") + ", riding particles " + _cutMs[4].ToString("0.0") + ", upload " + _cutMs[5].ToString("0.0") + "; near the blade " + _cutNearN + " particles, " + _cutCandN + " blocks, " + _cutSplatN + " splats looked at, " + _cutFaceSkipN + " of them cut faces).");
                    _sweeps.RemoveRange(0, done);
                    _cutTaken -= done;
                    if (_cutTaken <= 0) _cutHave = false;
                }
            }
            if (_embDirty) UploadPoints();
        }

        static bool CrossTri(Vector3 p, Vector3 d, Vector3 a, Vector3 b, Vector3 c)
        {
            Vector3 e1 = b - a, e2 = c - a, h = Vector3.Cross(d, e2);
            float det = Vector3.Dot(e1, h);
            if (det > -1e-14f && det < 1e-14f) return false;
            float inv = 1f / det;
            Vector3 sv = p - a;
            float u = Vector3.Dot(sv, h) * inv;
            if (u < 0f || u > 1f) return false;
            Vector3 qv = Vector3.Cross(sv, e1);
            float v = Vector3.Dot(d, qv) * inv;
            if (v < 0f || u + v > 1f) return false;
            float t = Vector3.Dot(e2, qv) * inv;
            return t > 0f && t < 1f;
        }

        static bool Crosses(Vector3 p, Vector3 q, in Sweep w)
        {
            Vector3 d = q - p;
            return CrossTri(p, d, w.B0, w.T0, w.T1) || CrossTri(p, d, w.B0, w.T1, w.B1);
        }

        // where a sweep's main thread time goes (logged with the sweeps): finding the blocks, parting them, the cut faces,
        // the splats, the riding particles, the upload
        readonly double[] _cutMs = new double[6];
        /// <summary>Per logged batch of sweeps: particles near the blade, blocks looked at, splats looked at, of them cut faces skipped.</summary>
        long _cutNearN, _cutCandN, _cutSplatN, _cutFaceSkipN;
        // -surgeo-dissect-world-cut-fast: the same cut with less looking (w2base: 55 ms a sweep, 30 of them walking every
        // splat of the cut tissue for the few near the blade, 17 testing every particle of every block near it against the
        // blade's quad). The splats are found through their first particle (an index made once), and a particle is tested
        // against the quad only when it and its block's centre lie on two sides of the blade's plane (with the quad's
        // own twist as slack, so nothing that crosses is missed).
        static readonly bool CutFast = SurgeoCommandLine.Has("-surgeo-dissect-world-cut-fast");
        /// <summary>The near-the-blade margins by each particle's own lattice (see ApplySweep).</summary>
        static readonly bool CutFineReach = SurgeoCommandLine.Has("-surgeo-dissect-world-cut-fine-reach");
        readonly List<int> _nearList = new List<int>();
        int[] _spByNodeStart, _spByNode;

        /// <summary>Splats by their first particle (CSR over all splats), made at the first cut.</summary>
        void SplatIndex()
        {
            if (_spByNodeStart != null && _spByNodeStart.Length == _nodes + 1) return;
            int n = _nodes;
            var start = new int[n + 1];
            for (int i = 0; i < _splatNode0.Length; i++) { int a = _splatNode0[i]; if (a >= 0 && a < n) start[a + 1]++; }
            for (int a = 0; a < n; a++) start[a + 1] += start[a];
            var items = new int[start[n]];
            var fill = new int[n];
            for (int i = 0; i < _splatNode0.Length; i++) { int a = _splatNode0[i]; if (a >= 0 && a < n) items[start[a] + fill[a]++] = i; }
            _spByNodeStart = start; _spByNode = items;
        }
        static double Ms(long t0) => (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;

        void ApplySweep(Vector3[] x, Sweep w)
        {
            _splatEdits++;
            long tc = Stopwatch.GetTimestamp();
            Vector3 c = (w.B0 + w.T0 + w.B1 + w.T1) * 0.25f;
            float rad = Mathf.Sqrt(Mathf.Max(Mathf.Max((w.B0 - c).sqrMagnitude, (w.T0 - c).sqrMagnitude), Mathf.Max((w.B1 - c).sqrMagnitude, (w.T1 - c).sqrMagnitude)));
            float reach = rad + 7f * _h, reach2 = reach * reach;
            // only what lies in a slab round the sweep's plane can be parted by it (a block reaches 5.2 spacings, a splat
            // or a riding particle 1.8 from its first particle): without this each sweep took 40 to 50 ms (run dw11)
            Vector3 nAvg = Vector3.Cross(w.T1 - w.B0, w.T0 - w.B1); float nl = nAvg.magnitude;
            float slab = float.MaxValue;
            if (nl > 1e-12f)
            {
                nAvg /= nl;
                slab = Mathf.Max(Mathf.Max(Mathf.Abs(Vector3.Dot(w.B0 - c, nAvg)), Mathf.Abs(Vector3.Dot(w.T0 - c, nAvg))), Mathf.Max(Mathf.Abs(Vector3.Dot(w.B1 - c, nAvg)), Mathf.Abs(Vector3.Dot(w.T1 - c, nAvg)))) + 5.5f * _h;
            }
            _stamp++;
            _candRegions.Clear();
            _nearList.Clear();
            // the quad's twist off its mean plane: two points farther than this on one side of the plane cannot be joined
            // across the quad
            float twist = 0f;
            if (nl > 1e-12f) twist = Mathf.Max(Mathf.Max(Mathf.Abs(Vector3.Dot(w.B0 - c, nAvg)), Mathf.Abs(Vector3.Dot(w.T0 - c, nAvg))), Mathf.Max(Mathf.Abs(Vector3.Dot(w.B1 - c, nAvg)), Mathf.Abs(Vector3.Dot(w.T1 - c, nAvg)))) + 1e-5f;
            bool planeTest = CutFast && nl > 1e-12f;
            bool OneSide(Vector3 p0, Vector3 p1)
            {
                float s0 = Vector3.Dot(p0 - c, nAvg), s1 = Vector3.Dot(p1 - c, nAvg);
                return (s0 > twist && s1 > twist) || (s0 < -twist && s1 < -twist);
            }
            List<int> cutNodes = _organNodes != null && w.Organ < _organNodes.Length ? _organNodes[w.Organ] : null;      // all 406,000 were scanned here, twice a sweep
            if (cutNodes == null) return;
            // -surgeo-dissect-world-cut-fine-reach: the margins by the particle's own lattice. A fine particle held only by
            // fine blocks (slots 0 to 7) is parted by a block reaching 5.2 fine spacings, not the world's; one taken into
            // an organ's block (slots 8 on) keeps the world's margins. With the world's margins for all, a sweep through the
            // mesoappendix (fine, 0.5 mm) looked at 7,000 to 34,000 particles and 47,000 to 181,000 splats, 25 to 67 ms a
            // sweep (w8app).
            bool fineReach = CutFineReach && _fine != null && nl > 1e-12f;
            float reachF2 = 0f, slabF = slab;
            if (fineReach)
            {
                float rf = rad + 7f * _fine.H;
                reachF2 = rf * rf;
                slabF = slab - 5.5f * _h + 5.5f * _fine.H;
            }
            foreach (int a in cutNodes)
            {
                Vector3 xa = x[a];
                float r2 = reach2, sb = slab;
                if (fineReach && (_info[a] & FineBit) != 0)
                {
                    bool inOrganBlock = false;
                    for (int sl = 8; sl < NR && !inOrganBlock; sl++) inOrganBlock = _nodeRegA[NR * a + sl] >= 0;
                    if (!inOrganBlock) { r2 = reachF2; sb = slabF; }
                }
                if ((xa - c).sqrMagnitude > r2) continue;
                if (Mathf.Abs(Vector3.Dot(xa - c, nAvg)) > sb) continue;
                _nearStamp[a] = _stamp;
                _cutNearN++;
                if (CutFast) _nearList.Add(a);
                for (int sl = 0; sl < NR; sl++)
                {
                    int r = _nodeRegA[NR * a + sl];
                    if (r < 0) continue;
                    if (_regStamp[r] != _stamp) { _regStamp[r] = _stamp; _candRegions.Add(r); }
                    for (int part = 0; part < 2; part++)
                    {
                        int alt = _regAltA[2 * r + part];
                        if (alt >= 0 && _regStamp[alt] != _stamp) { _regStamp[alt] = _stamp; _candRegions.Add(alt); }
                    }
                }
            }
            _cutMs[0] += Ms(tc); tc = Stopwatch.GetTimestamp();
            _cutCandN += _candRegions.Count;
            foreach (int r in _candRegions)
            {
                Vector3 xm = Vector3.zero; int count = 0;
                for (int q = 0; q < 64; q++) { int a = _regNodesA[r * 64 + q]; if (a >= 0) { xm += x[a]; count++; } }
                if (count < 2) continue;
                xm /= count;
                int removed = 0;
                // -surgeo-world-cut-region-b: the particles parted from this block make a block of their own (the paper's region B,
                // xpbd_3d_lsm_region_cut_cs.glsl:439) when there are two or more of them and a spare block is left
                if (s_CutRegionB) _regBList.Clear();
                for (int q = 0; q < 64; q++)
                {
                    int a = _regNodesA[r * 64 + q];
                    if (a < 0 || ((_info[a] >> 16) & 0xFFF) != w.Organ) continue;
                    if (planeTest && OneSide(xm, x[a])) continue;
                    if (!Crosses(xm, x[a], in w)) continue;      // the cut parts the tissue it was made in
                    _regNodesA[r * 64 + q] = -1; removed++;
                    int slotOf = -1;
                    for (int sl = 0; sl < NR; sl++) if (_nodeRegA[NR * a + sl] == r) { _nodeRegA[NR * a + sl] = -1; _dirtyNodes.Add(a); slotOf = sl; }
                    if (s_CutRegionB) _regBList.Add(new Vector3Int(q, a, slotOf));
                }
                if (removed == 0) continue;
                _cutLeft += removed; _cutRegions++;
                Vector3 mean = Vector3.zero; int left = 0;
                for (int q = 0; q < 64; q++) { int a = _regNodesA[r * 64 + q]; if (a >= 0) { mean += _rest[a]; left++; } }
                if (left > 0) mean /= left;
                float3x3 aqq = float3x3.zero;
                for (int q = 0; q < 64; q++)
                {
                    int a = _regNodesA[r * 64 + q]; if (a < 0) continue;
                    float3 d = _rest[a] - mean;
                    aqq += new float3x3(d * d.x, d * d.y, d * d.z);
                }
                _regRestMeanA[r] = mean; _regMassA[r] = Mathf.Max(1, left); _regInvAqqA[r] = PseudoInverse(aqq);
                _dirtyRegions.Add(r);
                if (s_CutRegionB && _regBList.Count > 0) MakeRegionB(r);
            }
            // A particle left in no block is a sliver cut loose: it is taken away (not drawn, not collided with). In run
            // dw9 such particles drifted and their splats trailed off as crumbs; keeping each in its last block instead
            // (run dw10) left bridges across the cut and the gall bladder stretched 50 mm.
            for (int i = _looseChecked; i < _dirtyNodes.Count; i++)
            {
                int a = _dirtyNodes[i];
                if ((_info[a] & Loose) != 0) continue;
                bool any = false;
                for (int sl = 0; sl < NR && !any; sl++) any = _nodeRegA[NR * a + sl] >= 0;
                if (!any) { _info[a] |= Loose; _dirtyInfo.Add(a); _cutLoose++; }
            }
            _looseChecked = _dirtyNodes.Count;
            // The faces the cut bares, the paper's way in small: each particle of the cut tissue within three quarters of a
            // spacing of the sweep gets splats on the sweep's plane over its own cell, facing the other side, carried by
            // it alone (their rest places through its deformation, read back with the positions).
            _cutMs[1] += Ms(tc); tc = Stopwatch.GetTimestamp();
            Organ fo = _organs[w.Organ];
            bool lsCut = LevelSetCut(fo, w.Organ, x, c, nAvg, w, cutNodes, nl);      // a level-set tissue: the cut changes the distance, no bared faces, no kerf
            if (!lsCut && fo.SpareCount > 0 && _fCut != null && nl > 1e-12f)
            {
                Vector3 t1 = Vector3.Cross(nAvg, Mathf.Abs(nAvg.x) < 0.9f ? Vector3.right : Vector3.up).normalized, t2 = Vector3.Cross(nAvg, t1);
                foreach (int a in cutNodes)
                {
                    if (fo.SpareUsed >= fo.SpareCount) break;
                    if (_nearStamp[a] != _stamp || _faced[a] || ((_info[a] >> 16) & 0xFFF) != w.Organ || (_info[a] & Loose) != 0) continue;
                    float spc = (_info[a] & FineBit) != 0 && _fine != null ? _fine.H : _h;
                    Vector3 xa = x[a];
                    float dist = Vector3.Dot(xa - c, nAvg);
                    if (Mathf.Abs(dist) > 0.75f * spc) continue;
                    Vector3 foot = xa - nAvg * dist;
                    if (!Crosses(foot - nAvg * (0.5f * spc), foot + nAvg * (0.5f * spc), in w)) continue;
                    float side = dist >= 0f ? 1f : -1f;
                    float3x3 F = _fCut[a];
                    float det = math.determinant(F);
                    if (!(math.abs(det) > 1e-3f) || !(math.abs(det) < 1e3f)) F = float3x3.identity;
                    float3x3 Fi = math.inverse(F);
                    Vector3 nw = -side * nAvg;
                    float3 nr = math.normalizesafe(math.mul(math.transpose(F), (float3)nw), (float3)nw);
                    int m = Mathf.Clamp(Mathf.CeilToInt(spc / (1.6f * Mathf.Max(1e-5f, fo.Half))), 1, 6);
                    float stepF = spc / m;
                    for (int iu = 0; iu < m; iu++) for (int iv = 0; iv < m; iv++)
                    {
                        if (fo.SpareUsed >= fo.SpareCount) break;
                        Vector3 pw = foot + t1 * ((iu + 0.5f) * stepF - 0.5f * spc) + t2 * ((iv + 0.5f) * stepF - 0.5f * spc) + nAvg * (side * _kerf);
                        float3 rest = (float3)_rest[a] + math.mul(Fi, (float3)(pw - xa));
                        int si = fo.SpareFirst + fo.SpareUsed++;
                        _splatsA[si] = new WSplat { Rest = rest, N = nr, N0 = new int4(a, -1, -1, -1), N1 = new int4(-1, -1, -1, -1), W0 = new float4(1f, 0f, 0f, 0f) };
                        _splatNode0[si] = a; _dirtySplats.Add(si); _cutFaces++;
                    }
                    _faced[a] = true;
                }
                // Out of room: the faces of further cuts are not made, so they show as a hole. Said once for each tissue.
                if (_dataMode && fo.SpareUsed >= fo.SpareCount && !fo.SpareWarned)
                {
                    fo.SpareWarned = true;
                    Debug.LogWarning("[Surgeo] Dissect world: " + fo.Name + " has used all " + fo.SpareCount + " spare splats for cut faces; later cuts of it bare faces that are not drawn.");
                }
            }
            _cutMs[2] += Ms(tc); tc = Stopwatch.GetTimestamp();
            // the cut tissue's splats and its old particles near the sweep let go of the lattice particles across it; a
            // splat in the cut's own width is gone
            if (CutFast) SplatIndex();
            int iFirst = fo.SplatFirst, iEnd = fo.SplatFirst + fo.SplatCount;
            int nearAt = 0, spAt = 0, spEnd = 0;
            for (int i0 = iFirst; ; )
            {
                int i;
                if (CutFast)
                {
                    // the next splat of a near particle (each splat is listed under its first particle once)
                    while (spAt >= spEnd && nearAt < _nearList.Count) { int nn = _nearList[nearAt++]; spAt = _spByNodeStart[nn]; spEnd = _spByNodeStart[nn + 1]; }
                    if (spAt >= spEnd) break;
                    i = _spByNode[spAt++];
                    if (i < iFirst || i >= iEnd) continue;
                }
                else
                {
                    if (i0 >= iEnd) break;
                    i = i0++;
                }
                int n0 = _splatNode0[i];
                if (n0 < 0 || _nearStamp[n0] != _stamp) continue;
                _cutSplatN++;
                if (i >= fo.SpareFirst && fo.SpareCount > 0) { _cutFaceSkipN++; continue; }      // a cut face: carried by one particle
                WSplat sp = _splatsA[i];
                Vector3 pos = Vector3.zero;
                for (int q = 0; q < 8; q++) { int a = q < 4 ? sp.N0[q] : sp.N1[q - 4]; float wq = q < 4 ? sp.W0[q] : sp.W1[q - 4]; if (a >= 0 && wq > 0f) pos += wq * x[a]; }
                if (_kerf > 0f && !lsCut && !(planeTest && OneSide(pos - nAvg * _kerf, pos + nAvg * _kerf)) && Crosses(pos - nAvg * _kerf, pos + nAvg * _kerf, in w))
                {
                    sp.N0 = new int4(-1, -1, -1, -1); sp.N1 = new int4(-1, -1, -1, -1); sp.W0 = 0f; sp.W1 = 0f;
                    _splatsA[i] = sp; _splatNode0[i] = -1; _dirtySplats.Add(i); _cutKerf++;
                    continue;
                }
                float sum = 0f; bool changed = false;
                for (int q = 0; q < 8; q++)
                {
                    int a = q < 4 ? sp.N0[q] : sp.N1[q - 4]; float wq = q < 4 ? sp.W0[q] : sp.W1[q - 4];
                    if (a < 0 || wq <= 0f) continue;
                    if (!(planeTest && OneSide(pos, x[a])) && Crosses(pos, x[a], in w)) { if (q < 4) sp.W0[q] = 0f; else sp.W1[q - 4] = 0f; changed = true; }
                    else sum += wq;
                }
                if (!changed || sum < 1e-5f) continue;
                sp.W0 /= sum; sp.W1 /= sum;
                _splatsA[i] = sp; _dirtySplats.Add(i); _cutSplats++;
            }
            _cutMs[3] += Ms(tc); tc = Stopwatch.GetTimestamp();
            BodyRef cutBody = _bodies[w.Organ];
            for (int p = cutBody.First, pEnd = cutBody.First + cutBody.Count; p < pEnd; p++)
            {
                if (_embInvW2A[p] <= 0f) continue;
                int n0 = -1;
                for (int q = 0; q < 8 && n0 < 0; q++) if (_embNA[8 * p + q] >= 0 && _embWA[8 * p + q] > 0f) n0 = _embNA[8 * p + q];
                if (n0 < 0 || _nearStamp[n0] != _stamp) continue;
                Vector3 pos = Vector3.zero;
                for (int q = 0; q < 8; q++) { int a = _embNA[8 * p + q]; if (a >= 0) pos += _embWA[8 * p + q] * x[a]; }
                float sum = 0f; bool changed = false;
                for (int q = 0; q < 8; q++)
                {
                    int a = _embNA[8 * p + q]; float wq = _embWA[8 * p + q];
                    if (a < 0 || wq <= 0f) continue;
                    if (Crosses(pos, x[a], in w)) changed = true; else sum += wq;
                }
                if (!changed || sum < 1e-5f) continue;
                for (int q = 0; q < 8; q++)
                {
                    int a = _embNA[8 * p + q]; float wq = _embWA[8 * p + q];
                    if (a < 0 || wq <= 0f) continue;
                    if (Crosses(pos, x[a], in w)) { _embWA[8 * p + q] = 0f; _embNA[8 * p + q] = -1; } else _embWA[8 * p + q] = wq / sum;
                }
                SetPointFromWeights(p);
                _embDirty = true; _cutPoints++;
            }
            _cutMs[4] += Ms(tc);
        }

        /// <summary>A riding particle's sum of squared weights and its rest offset from its lattice particles, after its weights changed.</summary>
        void SetPointFromWeights(int p)
        {
            float w2 = 0f; Vector3 mean = Vector3.zero;
            for (int q = 0; q < 8; q++)
            {
                int a = _embNA[8 * p + q];
                if (a < 0) continue;
                float wq = _embWA[8 * p + q];
                w2 += wq * wq; mean += wq * _rest[a];
            }
            _embInvW2A[p] = w2 > 0f ? 1f / w2 : 0f;
            _ptOffA[p] = _ptRestA[p] - mean;
        }

        static void Runs(List<int> ids, Action<int, int> range)
        {
            if (ids.Count == 0) return;
            ids.Sort();
            int first = ids[0], last = first;
            for (int i = 1; i < ids.Count; i++)
            {
                if (ids[i] <= last + 16) { last = ids[i]; continue; }
                range(first, last - first + 1);
                first = last = ids[i];
            }
            range(first, last - first + 1);
        }

        /// <summary>Which of the data tissues' points went with the specimen: most of their weight on bagged particles (a tie goes with the point's own organ).</summary>
        void DataComputeGone()
        {
            // which of the data tissues' points went with the specimen (most of their weight on bagged particles)
            foreach (BodyRef br in _bodies)
            {
                if (br.Data == null) continue;
                var wentOut = new bool[br.Count];
                int g = 0;
                int ownOrgan = _bodies.IndexOf(br);
                for (int lp = 0; lp < br.Count; lp++)
                {
                    int p = br.First + lp;
                    float wBag = 0f, wStay = 0f, ownBag = 0f, ownStay = 0f;
                    // weight on a loose particle (a sliver cut away) counts for neither side; a point is gone when most of its
                    // weight is on bagged particles (a tie goes with its own organ's particles: DataResideRiders' rule)
                    for (int q = 0; q < 8; q++)
                    {
                        int a = _embNA[8 * p + q]; float wq = _embWA[8 * p + q];
                        if (a < 0 || wq <= 0f || (_info[a] & Loose) != 0) continue;
                        if (_bagged[a]) wBag += wq; else wStay += wq;
                        if (((_info[a] >> 16) & 0xFFF) == ownOrgan) { if (_bagged[a]) ownBag += wq; else ownStay += wq; }
                    }
                    wentOut[lp] = (wBag > 0f || wStay > 0f) && (wBag != wStay ? wBag > wStay : ownBag > ownStay);
                    if (wentOut[lp]) g++;
                }
                br.Data.Gone = wentOut;
                if (g > 0) Debug.Log("[Surgeo] Dissect world: '" + br.Organ.Name + "': " + g + " of its " + br.Count + " points went with the specimen.");
            }
        }

        /// <summary>
        /// The specimen is out of the body (the bag drawn out through the port): its particles are taken away like slivers
        /// cut loose (left where they are, not drawn, not met). Left in, the pieces went on moving outside the body for the
        /// rest of the run (the gall bladder's edges 17 to 28 mm past rest, the duct's piece in the checks of steps 16 to 19,
        /// run dw45). -surgeo-dissect-world-specimen-stays: as before.
        /// </summary>
        public void SpecimenOut()
        {
            if (!_built || _bagged == null || SurgeoCommandLine.Has("-surgeo-dissect-world-specimen-stays")) return;
            _specimenGone = true; _splatEdits++;
            // a bag still waiting for its step (a cut in flight): its pieces held by the patient stay and its riders go to one side first
            if (_dataMode && _bagNew && _bagged != null) { DataBagStays(out _, out _); DataResideRiders(out _); DataComputeGone(); _bagNew = false; _bagPouch = null; }
            // the pouch's hold (one of the 8) is done with: the specimen's particles are loose from here
            if (_dataMode && _bagSlot >= 0)
            {
                if (_bagSlot < HoldCount && _holdSlots[_bagSlot].On && _holdSlots[_bagSlot].Follow == _bagSlotFollow) { _holdSlots[_bagSlot].On = false; _holdReqs.Add(new HoldReq { Slot = _bagSlot, Drop = true }); }
                _bagSlot = -1; _bagSlotFollow = null;
            }
            int n = 0;
            var gone = new List<int>();
            for (int a = 0; a < _bagged.Length; a++)
                if (_bagged[a] && (_info[a] & Loose) == 0) { _info[a] |= Loose; _dirtyInfo.Add(a); n++; gone.Add(a); }
            // A sliver cut loose is in no block (that is why it is loose); the specimen's particles were made loose still in
            // their blocks, so a block they shared with tissue that stays went on fitting both: the stays' goals followed
            // the specimen's frozen particles (A7: the duct's stump jumped 67 mm a second after the specimen went out, chole
            // step 15-16, w0 and w4ct). Counted always; with -surgeo-dissect-world-specimen-unblock they leave their blocks
            // as a cut's parted particles do and the blocks are fitted again to what stays.
            bool unblock = SurgeoCommandLine.Has("-surgeo-dissect-world-specimen-unblock");
            _stamp++;
            int sharedBlocks = 0, left = 0;
            var stayByOrgan = new Dictionary<int, int>();
            void Block(int r)
            {
                if (r < 0 || _regStamp[r] == _stamp) return;
                _regStamp[r] = _stamp;
                int stay = 0, out0 = 0;
                for (int q = 0; q < 64; q++)
                {
                    int b = _regNodesA[r * 64 + q];
                    if (b < 0) continue;
                    if ((_info[b] & Loose) != 0) out0++;
                    else { stay++; if (_nearStamp[b] != _stamp) { _nearStamp[b] = _stamp; int ob = (_info[b] >> 16) & 0xFFF; stayByOrgan.TryGetValue(ob, out int c0); stayByOrgan[ob] = c0 + 1; } }
                }
                if (stay == 0 || out0 == 0) return;
                sharedBlocks++;
                if (!unblock) return;
                for (int q = 0; q < 64; q++)
                {
                    int b = _regNodesA[r * 64 + q];
                    if (b < 0 || (_info[b] & Loose) == 0) continue;
                    _regNodesA[r * 64 + q] = -1; left++;
                    for (int sl = 0; sl < NR; sl++) if (_nodeRegA[NR * b + sl] == r) { _nodeRegA[NR * b + sl] = -1; _dirtyNodes.Add(b); }
                }
                Vector3 mean = Vector3.zero; int cnt = 0;
                for (int q = 0; q < 64; q++) { int b = _regNodesA[r * 64 + q]; if (b >= 0) { mean += _rest[b]; cnt++; } }
                if (cnt > 0) mean /= cnt;
                float3x3 aqq = float3x3.zero;
                for (int q = 0; q < 64; q++)
                {
                    int b = _regNodesA[r * 64 + q]; if (b < 0) continue;
                    float3 d = _rest[b] - mean;
                    aqq += new float3x3(d * d.x, d * d.y, d * d.z);
                }
                _regRestMeanA[r] = mean; _regMassA[r] = Mathf.Max(1, cnt); _regInvAqqA[r] = PseudoInverse(aqq);
                _dirtyRegions.Add(r);
            }
            foreach (int a in gone)
                for (int sl = 0; sl < NR; sl++)
                {
                    int r = _nodeRegA[NR * a + sl];
                    if (r < 0) continue;
                    Block(r);
                    Block(_regAltA[2 * r]); Block(_regAltA[2 * r + 1]);
                }
            FlushCut();
            Debug.Log("[Surgeo] Dissect world: the specimen is out at step " + _step + ": " + n + " of its particles taken away; " + sharedBlocks + " blocks held them with particles that stay (" +
                      string.Join(", ", System.Linq.Enumerable.Select(stayByOrgan, kv => (kv.Key < _organs.Count ? _organs[kv.Key].Name : "organ " + kv.Key) + " " + kv.Value)) + ")" +
                      (unblock ? "; " + left + " places in them let go" : " (left in them)") + ".");
            if (_dataMode) SpecimenCheck();
        }

        /// <summary>
        /// The world's cut rule on its own, for the tests: particles on the lattice cells given (filled[i, j, k], spacing h
        /// from origin), in blocks of 4x4x4 at stride 2 as TryBuild makes them; each sweep (a quad: base0, tip0, base1, tip1)
        /// takes out of every block the particles across it from the block's middle, as ApplySweep does (the particles
        /// lie at rest here); then the pieces, joined where two particles share a block. Returns how many pieces, their
        /// sizes largest first.
        /// </summary>
        public static int LatticePieces(bool[,,] filled, Vector3 origin, float h, IList<(Vector3 b0, Vector3 t0, Vector3 b1, Vector3 t1)> sweeps, List<int> sizes)
        {
            int nx = filled.GetLength(0), ny = filled.GetLength(1), nz = filled.GetLength(2);
            var at = new int[nx, ny, nz];
            var pos = new List<Vector3>(); var cell = new List<Vector3Int>();
            for (int k = 0; k < nz; k++) for (int j = 0; j < ny; j++) for (int i = 0; i < nx; i++)
            {
                at[i, j, k] = -1;
                if (!filled[i, j, k]) continue;
                at[i, j, k] = pos.Count; pos.Add(origin + new Vector3(i, j, k) * h); cell.Add(new Vector3Int(i, j, k));
            }
            var blockId = new Dictionary<Vector3Int, int>();
            var members = new List<List<int>>();
            for (int a = 0; a < pos.Count; a++)
            {
                Vector3Int c = cell[a];
                for (int q = 0; q < 8; q++)
                {
                    var b = new Vector3Int((c.x & ~1) - 2 * (q & 1), (c.y & ~1) - 2 * ((q >> 1) & 1), (c.z & ~1) - 2 * ((q >> 2) & 1));
                    if (!blockId.TryGetValue(b, out int r)) { r = members.Count; blockId[b] = r; members.Add(new List<int>()); }
                    members[r].Add(a);
                }
            }
            foreach (var sw in sweeps)
            {
                var w = new Sweep { B0 = sw.b0, T0 = sw.t0, B1 = sw.b1, T1 = sw.t1 };
                foreach (List<int> m in members)
                {
                    if (m.Count < 2) continue;
                    Vector3 xm = Vector3.zero;
                    foreach (int a in m) xm += pos[a];
                    xm /= m.Count;
                    m.RemoveAll(a => Crosses(xm, pos[a], in w));
                }
            }
            var of = new List<int>[pos.Count];
            for (int r = 0; r < members.Count; r++) foreach (int a in members[r]) (of[a] ??= new List<int>()).Add(r);
            var piece = new int[pos.Count];
            for (int a = 0; a < piece.Length; a++) piece[a] = -1;
            int pieces = 0;
            sizes?.Clear();
            var queue = new List<int>();
            for (int s = 0; s < pos.Count; s++)
            {
                if (piece[s] >= 0 || of[s] == null) continue;
                queue.Clear(); queue.Add(s); piece[s] = pieces;
                for (int head = 0; head < queue.Count; head++)
                    foreach (int r in of[queue[head]])
                        foreach (int b in members[r]) if (piece[b] < 0) { piece[b] = pieces; queue.Add(b); }
                sizes?.Add(queue.Count);
                pieces++;
            }
            sizes?.Sort((x, y) => y.CompareTo(x));
            return pieces;
        }

        /// <summary>True while blade sweeps wait to be worked off (queued, or waiting for the particles' positions).</summary>
        public bool CutsPending => _built && (_sweeps.Count > 0 || _cutReading || _cutHave);

        /// <summary>
        /// The bagged particles are on their way out (drawn out through a port by the jaws, with no bag): they let go of
        /// the fields and of the other particles, as a specimen in its bag does. The rest of the body stays as it is.
        /// </summary>
        public void SpecimenLeaving(bool on) { _leavingForced = on; }

        /// <summary>
        /// How a body of the world lies in pieces now: its particles (not cut loose, not bagged) joined when they share a
        /// block that still holds them both. A piece with a pinned particle is held; the largest piece with none is the free
        /// one. freeOld gets the old body's particles that ride (by most of their weight) on the free piece. False when the
        /// world does not hold the body.
        /// </summary>
        public bool BodyPieces(SoftBodyObject body, out int pieces, out int heldParticles, out int freeParticles, List<int> freeOld, List<int> sizes = null)
        {
            pieces = heldParticles = freeParticles = 0;
            freeOld?.Clear(); sizes?.Clear();
            if (!_built || body == null || _organNodes == null) return false;
            int bi = -1;
            for (int i = 0; i < _bodies.Count; i++) if (ReferenceEquals(_bodies[i].Body, body)) { bi = i; break; }
            if (bi < 0 || bi >= _organNodes.Length || _organNodes[bi] == null) return false;
            var piece = new Dictionary<int, int>(_organNodes[bi].Count);
            var queue = new List<int>();
            int freeId = -1;
            _stamp++;
            foreach (int seed in _organNodes[bi])
            {
                if (piece.ContainsKey(seed) || (_info[seed] & Loose) != 0 || (_bagged != null && _bagged[seed])) continue;
                int id = pieces++;
                queue.Clear(); queue.Add(seed); piece[seed] = id;
                bool held = false;
                for (int head = 0; head < queue.Count; head++)
                {
                    int a = queue[head];
                    if ((_info[a] & 256) != 0) held = true;
                    for (int sl = 0; sl < NR; sl++)
                    {
                        int r = _nodeRegA[NR * a + sl];
                        if (r < 0) continue;
                        // a block the bed broke holds its parts only
                        if (_regOn[r] == 0) { int alt = _regAltA[2 * r]; r = alt >= 0 && _regOn[alt] != 0 ? alt : -1; if (r < 0) continue; }
                        if (_regStamp[r] == _stamp) continue;
                        _regStamp[r] = _stamp;
                        for (int q = 0; q < 64; q++)
                        {
                            int b = _regNodesA[r * 64 + q];
                            if (b < 0 || piece.ContainsKey(b) || ((_info[b] >> 16) & 0xFFF) != bi || (_info[b] & Loose) != 0 || (_bagged != null && _bagged[b])) continue;
                            piece[b] = id; queue.Add(b);
                        }
                    }
                }
                sizes?.Add(held ? -queue.Count : queue.Count);
                if (held) heldParticles += queue.Count;
                else if (queue.Count > freeParticles) { freeParticles = queue.Count; freeId = id; }
            }
            if (freeOld != null && freeId >= 0)
            {
                BodyRef br = _bodies[bi];
                int count = body.State != null ? Mathf.Min(br.Count, body.State.ParticleCount) : br.Count;
                for (int lp = 0; lp < count; lp++)
                {
                    int p = br.First + lp;
                    float wFree = 0f, wAll = 0f;
                    for (int q = 0; q < 8; q++)
                    {
                        int a = _embNA[8 * p + q]; float wq = _embWA[8 * p + q];
                        if (a < 0 || wq <= 0f || !piece.TryGetValue(a, out int pid)) continue;
                        wAll += wq; if (pid == freeId) wFree += wq;
                    }
                    if (wAll > 0f && wFree > 0.5f * wAll) freeOld.Add(lp);
                }
            }
            return true;
        }

        // ---- -surgeo-world-cut-region-b 1: region B from the removed particles
        // xpbd_3d_lsm_region_cut_cs.glsl:439 (push_back_region), :466-487 (each side keeps a full block), :519-527 (the removed particles'
        // slots rewritten from A to B). DEVIATION (D-B3b): no ghost clones, so the new block holds only the removed particles in their
        // old slot positions (it may be flat or a line; PseudoInverse and the Region kernel's small-block rule handle that). Blocks that
        // lose a single particle are left as before; so are cuts after the spare blocks are used up (the paper skips the cut then, :356).
        readonly List<Vector3Int> _regBList = new List<Vector3Int>();
        void MakeRegionB(int r)
        {
            int m = _regBList.Count;
            for (int i = 0; i < m; i++)
            {
                int a = _regBList[i].y; bool any = false;
                for (int sl = 0; sl < NR && !any; sl++) any = _nodeRegA[NR * a + sl] >= 0;
                if (!any) _regBWouldLoose++;      // what the old rule would have left in no block (loose)
            }
            if (m < 3) { _regBUnmade += m; return; }      // fewer than three would be a block with no turn of its own worth the name
            if (_regSpareNext >= _regSpareEnd)
            {
                _regBUnmade += m;
                if (!_regBFullWarned) { _regBFullWarned = true; Debug.LogWarning("[Surgeo] cut-region-b: all " + (_regSpareEnd - _regionsBase) + " spare blocks are used; later cuts part blocks as before."); }
                return;
            }
            int b = _regSpareNext++;
            Vector3 mean = Vector3.zero; int left = 0;
            for (int i = 0; i < m; i++)
            {
                Vector3Int e = _regBList[i];
                if (e.z < 0) continue;
                _regNodesA[b * 64 + e.x] = e.y; _nodeRegA[NR * e.y + e.z] = b; _dirtyNodes.Add(e.y);
                mean += _rest[e.y]; left++;
            }
            if (left > 0) mean /= left;
            float3x3 aqq = float3x3.zero;
            for (int q = 0; q < 64; q++)
            {
                int a = _regNodesA[b * 64 + q]; if (a < 0) continue;
                float3 d = _rest[a] - mean;
                aqq += new float3x3(d * d.x, d * d.y, d * d.z);
            }
            _regRestMeanA[b] = mean; _regMassA[b] = Mathf.Max(1, left); _regInvAqqA[b] = PseudoInverse(aqq);
            _regOn[b] = 1; _regOnDirty = true; _dirtyRegions.Add(b);
            _regParentA[b] = r; _regParentDirty.Add(b);      // starts with block r's turn (the Region kernel copies _RegQ[r] once)
            _regBMade++; _regBParticles += left;
        }

        void RegionBLog(int sweeps)
        {
            if (_regBMade == 0 && _regBWouldLoose == 0 && _regBUnmade == 0) return;
            Debug.Log("[Surgeo] cut-region-b: " + sweeps + " sweeps: " + _regBMade + " blocks made (3 or more parted particles each) of " + _regBParticles + " parted particles; " + _regBWouldLoose + " particles would have gone loose without them; " + _regBUnmade + " parted particles left as before (single, or no spare block); " + (_regSpareEnd - _regSpareNext) + " spare blocks left.");
            _regBMade = _regBParticles = _regBWouldLoose = _regBUnmade = 0;
        }

        void FlushCut()
        {
            Runs(_dirtyRegions, (f, c) =>
            {
                _gRegNodes.SetData(_regNodesA, f * 64, f * 64, c * 64);
                _gRegRestMean.SetData(_regRestMeanA, f, f, c); _gRegMass.SetData(_regMassA, f, f, c); _gRegInvAqq.SetData(_regInvAqqA, f, f, c);
            });
            if (_regOnDirty) { _gRegOn.SetData(_regOn); _regOnDirty = false; }
            foreach (int pb in _regParentDirty) _gRegParent.SetData(_regParentA, pb, pb, 1);
            _regParentDirty.Clear();
            Runs(_dirtyNodes, (f, c) => _gNodeReg.SetData(_nodeRegA, f * NR, f * NR, c * NR));
            Runs(_dirtySplats, (f, c) => { _gSplats.SetData(_splatsA, f, f, c); CtFlush(f, c); });
            Runs(_dirtyInfo, (f, c) => _gInfo.SetData(_info, f, f, c));
            LevelSetFlush();
            _dirtyRegions.Clear(); _dirtyNodes.Clear(); _dirtySplats.Clear(); _dirtyInfo.Clear(); _looseChecked = 0;
        }

        /// <summary>The riding particles' weights to the GPU, and each lattice particle's list of them, after a change.</summary>
        void UploadPoints()
        {
            long tu = Stopwatch.GetTimestamp();
            _embDirty = false;
            int n = _nodes, P = _points;
            var perNode = new int[n + 1];
            for (int p = 0; p < P; p++)
            {
                if (_embInvW2A[p] <= 0f) continue;
                for (int q = 0; q < 8; q++) { int a = _embNA[8 * p + q]; if (a >= 0) perNode[a + 1]++; }
            }
            for (int a = 0; a < n; a++) perNode[a + 1] += perNode[a];
            var items = new int[Mathf.Max(1, perNode[n])];
            var fill = new int[n];
            for (int p = 0; p < P; p++)
            {
                if (_embInvW2A[p] <= 0f) continue;
                for (int q = 0; q < 8; q++) { int a = _embNA[8 * p + q]; if (a >= 0) items[perNode[a] + fill[a]++] = 8 * p + q; }
            }
            _gEmbN.SetData(_embNA); _gEmbW.SetData(_embWA); _gEmbInvW2.SetData(_embInvW2A); _gPtOff.SetData(_ptOffA);
            _gNodePtStart.SetData(perNode);
            if (_gNodePtItems.count < items.Length) { _gNodePtItems.Release(); _gNodePtItems = new ComputeBuffer(items.Length + items.Length / 4, 4); }
            _gNodePtItems.SetData(items);
            double um = Ms(tu);
            if (um > 5.0 && _uploadLogs++ < 30) Debug.Log("[Surgeo] Dissect world: the riding particles' lists rebuilt and uploaded after a cut in " + um.ToString("0.0") + " ms (" + n + " lattice particles, " + P + " riding).");
        }
        int _uploadLogs;

        // ------------------------------------------------------------------ step

        int _linksLeft = -1, _pinsLeft = -1;
        int _clipsLeft = -1;
        readonly bool _keepClips = Arg("-surgeo-dissect-world-clips", 0f) > 0.5f;
        readonly bool _keepLinks = Arg("-surgeo-dissect-world-links", 0f) > 0.5f;
        /// <summary>True when a sheet's links to the body it follows are left to the shared blocks (both bodies ride in this world): SheetAnchors then makes none.</summary>
        public bool LinksLeft(SoftBodyObject sheet, SoftBodyObject follow) => _built && !_keepLinks && Holds(sheet) && Holds(follow);

        // ------------------------------------------------------------------ for the camera: where the particles are, and room for the line of sight

        AsyncGPUReadbackRequest _posRead; bool _posReading; float _posAsked = -10f; int _posStep = -1000, _posVersion;
        readonly Vector3[][] _posX = new Vector3[2][]; readonly int[][] _posOrgan = new int[2][];
        static readonly int PosEvery = int.TryParse(SurgeoCommandLine.RawValue("-surgeo-dissect-world-positions-every"), out int pev) ? Mathf.Max(1, pev) : 10;

        /// <summary>
        /// Where every particle of the world is (world space) and whose it is: organ[i] is the organ's index (see
        /// <see cref="OrganName"/>), or -1 - index for a particle to skip (pinned, of the wall's lining, cut loose, or of the
        /// specimen in its bag). Read back from the GPU in the background every -surgeo-dissect-world-positions-every steps
        /// (10) while somebody has asked within the last second; nothing is read otherwise. False until the first copy is
        /// there. The arrays are the world's own: do not write to them. Two pairs of arrays take turns, so a copy stays
        /// untouched until the refresh after the next one (about 2 x every steps): a reader on another thread must be done
        /// with it by then, and can tell by the version.
        /// </summary>
        public bool TryPositions(out Vector3[] world, out int[] organ, out int version)
        {
            _posAsked = Time.unscaledTime;
            world = _posVersion > 0 ? _posX[_posVersion & 1] : null; organ = _posVersion > 0 ? _posOrgan[_posVersion & 1] : null; version = _posVersion;
            return _built && world != null;
        }

        /// <summary>The name of the organ of that index (TryPositions), or null.</summary>
        public string OrganName(int organ) => organ >= 0 && organ < _organs.Count ? _organs[organ].Name : null;
        public int OrganCount => _organs.Count;

        // -surgeo-dissect-world-dump DIR: every 1000 steps (and at step 100) the rest and present places of the particles of
        // the thin cut tissues, and once their splats' rest places, as CSV files there (to see what the drawn dots follow).
        static readonly string DumpDir = SurgeoCommandLine.RawValue("-surgeo-dissect-world-dump");
        int _dumpVersion = -1, _dumpNext = 100; bool _dumpSplats;
        void DumpUpkeep()
        {
            if (string.IsNullOrEmpty(DumpDir) || !_built) return;
            _posAsked = Time.unscaledTime;
            if (_posVersion <= 0 || _posVersion == _dumpVersion || _posStep < _dumpNext) return;
            _dumpVersion = _posVersion;
            try
            {
                System.IO.Directory.CreateDirectory(DumpDir);
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                Vector3[] x = _posX[_posVersion & 1];
                var sb = new System.Text.StringBuilder(1 << 20);
                sb.Append("a,organ,info,rx,ry,rz,x,y,z\n");
                for (int a = 0; a < _nodes; a++)
                {
                    int oi = (_info[a] >> 16) & 0xFFF;
                    if (oi >= _organs.Count || !_organs[oi].IsTissue || !_organs[oi].Fine) continue;
                    sb.Append(a).Append(',').Append(oi).Append(',').Append(_info[a]).Append(',')
                      .Append(_rest[a].x.ToString("F5", ci)).Append(',').Append(_rest[a].y.ToString("F5", ci)).Append(',').Append(_rest[a].z.ToString("F5", ci)).Append(',')
                      .Append(x[a].x.ToString("F5", ci)).Append(',').Append(x[a].y.ToString("F5", ci)).Append(',').Append(x[a].z.ToString("F5", ci)).Append('\n');
                }
                System.IO.File.WriteAllText(System.IO.Path.Combine(DumpDir, "particles_" + _posStep + ".csv"), sb.ToString());
                if (!_dumpSplats)
                {
                    _dumpSplats = true;
                    sb.Clear(); sb.Append("organ,name,x,y,z,nx,ny,nz,sub\n");
                    for (int oi = 0; oi < _organs.Count; oi++)
                    {
                        Organ o = _organs[oi];
                        if (!o.IsTissue || !o.Fine) continue;
                        for (int q = 0; q < o.SplatAt.Count; q++)
                            sb.Append(oi).Append(',').Append(o.Name.Replace(',', ' ')).Append(',')
                              .Append(o.SplatAt[q].x.ToString("F5", ci)).Append(',').Append(o.SplatAt[q].y.ToString("F5", ci)).Append(',').Append(o.SplatAt[q].z.ToString("F5", ci)).Append(',')
                              .Append(o.SplatN[q].x.ToString("F3", ci)).Append(',').Append(o.SplatN[q].y.ToString("F3", ci)).Append(',').Append(o.SplatN[q].z.ToString("F3", ci)).Append(',').Append(o.SplatSub[q]).Append('\n');
                    }
                    System.IO.File.WriteAllText(System.IO.Path.Combine(DumpDir, "splats.csv"), sb.ToString());
                }
            }
            catch (System.Exception e) { Debug.LogWarning("Surgeo: dissect world dump failed: " + e.Message); }
            _dumpNext = _dumpNext < 1000 ? 1000 : _dumpNext + 1000;
        }

        void PositionsUpkeep()
        {
            SelfCheckTick();
            DumpUpkeep();
            // -surgeo-world-readback-wait: every PosEvery steps, asked for or not (no real-time gate), and taken below in this step
            if (ReadbackWait && !_posReading && _gX != null && _step - _posStep >= PosEvery) { _posRead = AsyncGPUReadback.Request(_gX); _posReading = true; _posStep = _step; _posRead.WaitForCompletion(); }
            CollectPositionReadback();
            if (!_posReading && _gX != null && Time.unscaledTime - _posAsked < 1f && _step - _posStep >= PosEvery)
            {
                _posRead = AsyncGPUReadback.Request(_gX); _posReading = true; _posStep = _step;
            }
        }

        void CollectPositionReadback()
        {
            if (_posReading && _posRead.done)
            {
                _posReading = false;
                if (!_posRead.hasError)
                {
                    NativeArray<Vector3> xn = _posRead.GetData<Vector3>();
                    if (xn.Length >= _nodes)
                    {
                        int slot = (_posVersion + 1) & 1;
                        if (_posX[slot] == null || _posX[slot].Length != _nodes) { _posX[slot] = new Vector3[_nodes]; _posOrgan[slot] = new int[_nodes]; }
                        NativeArray<Vector3>.Copy(xn, _posX[slot], _nodes);
                        int[] og = _posOrgan[slot];
                        for (int a = 0; a < _nodes; a++)
                        {
                            int f = _info[a], oi = (f >> 16) & 0xFFF;
                            bool skip = (f & (Loose | BagBit)) != 0 || ((f & 256) != 0 && !FollowSeen(a)) || (oi < _organs.Count && _organs[oi].Lining);
                            og[a] = skip ? -1 - oi : oi;
                        }
                        _posVersion++;
                    }
                }
            }
        }

        bool _sightOn; Vector3 _sightA, _sightB; float _sightR, _sightEase;

        /// <summary>
        /// The camera's line of sight is held open (the world's OrganGive.SetSight): the particles of the organs are put off
        /// the line from the lens to the point, to the radius (m), as the team holds a loop of bowel aside. Eased in and out
        /// over half a second. The tissues being operated on (the gall bladder, duct, artery, peritoneum: the bodies) and the
        /// pinned particles are not pushed. Until ClearSight.
        /// </summary>
        public void SetSight(Vector3 lens, Vector3 to, float radius) { _sightOn = true; _sightA = lens; _sightB = to; _sightR = radius; }
        public void ClearSight() { _sightOn = false; }
        /// <summary>0 to 1: how far the line of sight's room is open now.</summary>
        public float SightOpen => _sightEase;

        int SightShape(int n)
        {
            _sightEase = Mathf.MoveTowards(_sightEase, _sightOn ? 1f : 0f, Mathf.Max(1e-4f, _dt) / 0.5f);
            if (_sightEase <= 0f || _sightR <= 0f || (_sightB - _sightA).sqrMagnitude < 1e-8f) return n;
            if (n >= _shapes.Length) Array.Resize(ref _shapes, _shapes.Length * 2);
            float e = _sightEase * _sightEase * (3f - 2f * _sightEase);
            // He.w = 1: not against the bodies (NodeShapes)
            ShapeKey(n, -7);
            _shapes[n++] = new GpuShape { A = new float4(_sightA.x, _sightA.y, _sightA.z, 1f), B = new float4(_sightB.x, _sightB.y, _sightB.z, _sightR * e), He = new float4(0f, 0f, 0f, 1f), Rot = new float4(0, 0, 0, 1) };
            if (_gShapes.count < _shapes.Length) { _gShapes.Release(); _gShapes = new ComputeBuffer(_shapes.Length, 96); }
            return n;
        }
        /// <summary>True when the world simulates this soft body (built, and the body is one of its bodies).</summary>
        public bool HoldsBody(SoftBodyObject b) => _built && Holds(b);
        bool Holds(SoftBodyObject b) { if (b == null) return false; foreach (BodyRef r in _bodies) if (ReferenceEquals(r.Body, b)) return true; return false; }

        void Step(float dt)
        {
            if (!_dataMode && (_body == null || _body.State == null)) return;
            _watch.Restart();
            _dt = dt;
            int P = _points;
            bool bodyOn = _dataMode || _body.isActiveAndEnabled;

            // the old bodies' fixed particles and holds
            int na = 0;
            foreach (BodyRef br in _bodies) if (br.Body != null && br.Body.State != null && br.Body.isActiveAndEnabled) na += br.Body.State.Attachments.Count;
            if (_att.Length < na) { _att = new GpuAtt[na + na / 2]; _attItems = new int[na + na / 2]; }
            if (_attOwner.Length < na) _attOwner = new int[na + na / 2];
            Array.Clear(_attFill, 0, _attFill.Length);
            int linksLeft = 0, clipsLeft = 0, pinsLeft = 0;
            int ai = 0;
            foreach (BodyRef br in _bodies)
            {
                if (br.Body == null || br.Body.State == null) continue;
                SoftBodyState bs = br.Body.State;
                Matrix4x4 s2w = br.Body.SimToWorld;
                if (bs.ParticleCount > br.Count && br.Count < br.Cap)
                {
                    // particles a cut made in the old body: they ride in the lattice where they lie at rest
                    int upTo = Mathf.Min(bs.ParticleCount, br.Cap);
                    for (int lp = br.Count; lp < upTo; lp++)
                    {
                        int p = br.First + lp;
                        Vector3 rw = s2w.MultiplyPoint3x4(CoreConvert.ToVector3(bs.RestPositions[lp]));
                        _ptRestA[p] = rw;
                        if (!Bind(rw, 1, _embNA, _embWA, 8 * p, 1, br.Organ.Fine)) { _embInvW2A[p] = 0f; continue; }
                        SetPointFromWeights(p);
                    }
                    _cutNewPoints += upTo - br.Count;
                    br.Count = upTo;
                    _embDirty = true;
                }
                int pb = Mathf.Min(br.Count, bs.ParticleCount);
                bool on = br.Body.isActiveAndEnabled;
                for (int lp = 0; lp < pb; lp++)
                {
                    bool kin = on && bs.InvMass[lp] <= 0f;
                    _kind[br.First + lp] = kin ? 1 : 0;
                    if (kin) _kin[br.First + lp] = s2w.MultiplyPoint3x4(CoreConvert.ToVector3(bs.Positions[lp]));
                }
                if (!on) continue;
                var items = bs.Attachments.Items;
                int nb = bs.Attachments.Count;
                for (int i = 0; i < nb; i++, ai++)
                {
                    AttachmentConstraintData a = items[i];
                    Vector3 t = s2w.MultiplyPoint3x4(CoreConvert.ToVector3(a.Target));
                    Vector3 nrm = s2w.MultiplyVector(CoreConvert.ToVector3(a.Normal));
                    float nl = nrm.magnitude; if (nl > 1e-12f) nrm /= nl;
                    _att[ai] = new GpuAtt { Tc = new float4(t.x, t.y, t.z, a.Compliance), Nw = new float4(nrm.x, nrm.y, nrm.z, a.Weight), Mode = (int)a.Mode };
                    int gp = (uint)a.Particle < (uint)pb ? br.First + a.Particle : -1;
                    // a link to another body of this world: the shared blocks join the two, and the link's target is a frame or two late
                    if (gp >= 0 && !_keepLinks && SheetAnchors.LinkAnchors.TryGetValue(a.Owner, out SheetAnchors sa) && sa != null && Holds(sa.Follow)) { gp = -1; linksLeft++; }
                    if (gp >= 0 && !_keepClips && Ligature.Owners.Contains(a.Owner)) { gp = -1; clipsLeft++; }
                    if (gp >= 0 && _pinOwners.Contains(a.Owner)) { gp = -1; pinsLeft++; }
                    _attOwner[ai] = gp;
                    if (gp >= 0) _attFill[gp + 1]++;
                }
            }
            for (int p = 0; p < P; p++) _attFill[p + 1] += _attFill[p];
            Array.Copy(_attFill, _attStart, P + 1);
            for (int i = 0; i < na; i++) { int p = _attOwner[i]; if (p >= 0) _attItems[_attFill[p]++] = i; }
            _attCount = na;
            if (clipsLeft != _clipsLeft) { _clipsLeft = clipsLeft; Debug.Log($"[Surgeo] Dissect world: {clipsLeft} holds of loops and clips left out of the solver (step {_step})."); }
            if (pinsLeft != _pinsLeft) { _pinsLeft = pinsLeft; Debug.Log($"[Surgeo] Dissect world: {pinsLeft} rim pins left out of the solver: the world pins those rims itself (step {_step})."); }
            if (linksLeft != _linksLeft) { _linksLeft = linksLeft; Debug.Log($"[Surgeo] Dissect world: {linksLeft} links between two bodies of the world left to the shared blocks (step {_step})."); }
            if (_gAtt.count < _att.Length) { _gAtt.Release(); _gAtt = new ComputeBuffer(_att.Length, 48); _gAttItems.Release(); _gAttItems = new ComputeBuffer(_attItems.Length, 4); }

            // on its way out (the specimen in its bag): the fields let it go and it may be packed
            _leaving = _leavingForced || (!_dataMode && _body.StaticField != null && !_body.StaticField.Enabled) ? 1 : 0;

            double m0 = _watch.Elapsed.TotalMilliseconds;
            int shapeCount = GatherShapes();
            shapeCount = SightShape(shapeCount);
            ShapePrevPrepare(shapeCount);
            double m1 = _watch.Elapsed.TotalMilliseconds;
            FieldUpkeep();
            UploadField(_others, ref _gDistA, ref _othersVersion);
            UploadField(_lining, ref _gDistB, ref _liningVersion);
            double m2 = _watch.Elapsed.TotalMilliseconds;
            BedRelease();
            double m3 = _watch.Elapsed.TotalMilliseconds;
            CutUpkeep();
            double m4 = _watch.Elapsed.TotalMilliseconds;
            BagUpkeep();
            double m5 = _watch.Elapsed.TotalMilliseconds;
            Diagnose();      // every step: a readback's data lasts a frame
            if (_bagged != null && !_specimenGone && _step <= _bagDiagUntil && _step % 30 == 0) DiagnoseAsk();
            PositionsUpkeep();
            double m6 = _watch.Elapsed.TotalMilliseconds;
            _partMs[0] += m0; _partMs[1] += m1 - m0; _partMs[2] += m2 - m1; _partMs[3] += m3 - m2; _partMs[4] += m4 - m3; _partMs[5] += m5 - m4; _partMs[6] += m6 - m5;
            _partMs[7] -= m6;      // the rest of the step (the solver's commands) is added at its end
            if (m6 > 20.0) Debug.Log("[Surgeo] Dissect world: long step " + _step + " before the GPU, " + m6.ToString("0") + " ms: holds " + m0.ToString("0") + ", shapes " + (m1 - m0).ToString("0") + ", fields " + (m2 - m1).ToString("0") + ", bed " + (m3 - m2).ToString("0") + ", cuts " + (m4 - m3).ToString("0") + ", bag " + (m5 - m4).ToString("0") + ", checks " + (m6 - m5).ToString("0") + ".");

            ComputeShader cs = _cs; CommandBuffer cmd = _cmd;
            cmd.Clear();
            cmd.BeginSample(s_Sampler);
            cmd.SetBufferData(_gKind, _kind, 0, 0, P);
            cmd.SetBufferData(_gKin, _kin, 0, 0, P);
            if (na > 0) { cmd.SetBufferData(_gAtt, _att, 0, 0, na); cmd.SetBufferData(_gAttItems, _attItems, 0, 0, na); }
            cmd.SetBufferData(_gAttStart, _attStart, 0, 0, P + 1);
            if (shapeCount > 0) cmd.SetBufferData(_gShapes, _shapes, 0, 0, shapeCount);
            ShapePrevUpload(cmd, cs, shapeCount);
            {
                bool moved = false;
                if (FollowMovesOn) FollowMovesTick();
                if (_driveBase != null && _baseEase < 1f) { _baseEase = Mathf.Min(1f, _baseEase + dt / 1.5f); moved = true; }
                for (int b = 0; b < _driveBlends.Length; b++)
                {
                    float w = _driveBlends[b] != null ? _driveBlends[b].Weight : 0f;
                    if (Mathf.Abs(w - _driveW[b]) > 1e-5f) { _driveW[b] = w; moved = true; }
                }
                if (moved && _driveOnGpu)
                {
                    var w4 = Vector4.zero; var k4 = Vector4.zero;
                    for (int b = 0; b < _driveBlends.Length && b < 4; b++)
                    {
                        w4[b] = _driveW[b];
                        k4[b] = _tiltA > 0f && _driveMax[b] > 1e-6f && !FollowNoFall(b) ? _driveW[b] / _driveMax[b] : 0f;
                    }
                    float e = _driveBase != null ? _baseEase * _baseEase * (3f - 2f * _baseEase) : 0f;
                    cmd.SetComputeVectorParam(_cs, "_DriveW", w4); cmd.SetComputeVectorParam(_cs, "_DriveK", k4);
                    cmd.SetComputeFloatParam(_cs, "_BaseE", e);
                    cmd.SetComputeIntParam(_cs, "_DriveCount", Mathf.Min(4, _driveBlends.Length)); cmd.SetComputeIntParam(_cs, "_FallOn", _tiltA > 0f ? 1 : 0);
                    cmd.SetComputeIntParam(_cs, "_Nodes", _nodes);
                    cmd.SetComputeBufferParam(_cs, _kDriveSum, "_DriveD", _gDriveD); cmd.SetComputeBufferParam(_cs, _kDriveSum, "_DriveBase", _gDriveBase);
                    cmd.SetComputeBufferParam(_cs, _kDriveSum, "_DriveOut", _gDrive); cmd.SetComputeBufferParam(_cs, _kDriveSum, "_FallOut", _gFall);
                    cmd.SetComputeBufferParam(_cs, _kDriveSum, "_Info", _gInfo);
                    cmd.DispatchCompute(_cs, _kDriveSum, (_nodes + 63) / 64, 1, 1);
                }
                else if (moved)
                {
                    if (_driveIdx == null || _driveIdx.Length != _driveBlends.Length)
                    {
                        // the particles each blend moves, found once (all 406,000 summed every frame of a blend took 9 to 14 ms)
                        _driveIdx = new int[_driveBlends.Length][];
                        var tmpIdx = new List<int>();
                        _driveLo = int.MaxValue; _driveHi = -1;
                        for (int b = 0; b < _driveBlends.Length; b++)
                        {
                            tmpIdx.Clear();
                            Vector3[] d0 = _driveD[b];
                            for (int a = 0; a < d0.Length; a++) if (d0[a].x != 0f || d0[a].y != 0f || d0[a].z != 0f) tmpIdx.Add(a);
                            _driveIdx[b] = tmpIdx.ToArray();
                            if (tmpIdx.Count > 0) { _driveLo = Math.Min(_driveLo, tmpIdx[0]); _driveHi = Math.Max(_driveHi, tmpIdx[tmpIdx.Count - 1]); }
                        }
                        tmpIdx.Clear();
                        if (_driveBase != null)
                            for (int a = 0; a < _driveBase.Length; a++) if (_driveBase[a].x != 0f || _driveBase[a].y != 0f || _driveBase[a].z != 0f) tmpIdx.Add(a);
                        _driveBaseIdx = tmpIdx.ToArray();
                        if (_driveBaseIdx.Length > 0) { _driveLo = Math.Min(_driveLo, _driveBaseIdx[0]); _driveHi = Math.Max(_driveHi, _driveBaseIdx[_driveBaseIdx.Length - 1]); }
                        if (_driveHi < 0) { _driveLo = 0; _driveHi = -1; }
                    }
                    int lo = _driveLo, cnt = _driveHi - _driveLo + 1;
                    if (cnt > 0) Array.Clear(_drive, lo, cnt);
                    if (_driveBase != null && _driveBaseIdx != null)
                    {
                        float e = _baseEase * _baseEase * (3f - 2f * _baseEase);
                        foreach (int a in _driveBaseIdx) _drive[a] = _driveBase[a] * e;
                    }
                    for (int b = 0; b < _driveBlends.Length; b++)
                    {
                        float w = _driveW[b]; if (w == 0f) continue;
                        Vector3[] d = _driveD[b];
                        int[] ix = _driveIdx[b];
                        for (int q = 0; q < ix.Length; q++) { int a = ix[q]; _drive[a] += w * d[a]; }
                    }
                    if (cnt > 0) cmd.SetBufferData(_gDrive, _drive, lo, lo, cnt);
                    if (_tiltA > 0f)
                    {
                        // the tilt as gravity: each slid particle's way at the blend's weight, 1 where the blend slides furthest
                        if (cnt > 0) Array.Clear(_fall, lo, cnt);
                        for (int b = 0; b < _driveBlends.Length; b++)
                        {
                            float w = _driveW[b]; if (w == 0f || _driveMax[b] <= 1e-6f || FollowNoFall(b)) continue;
                            Vector3[] d = _driveD[b]; int[] ix = _driveIdx[b]; float k = w / _driveMax[b];
                            for (int q = 0; q < ix.Length; q++) { int a = ix[q]; if ((_info[a] & 256) == 0) _fall[a] += k * d[a]; }
                        }
                        if (cnt > 0) cmd.SetBufferData(_gFall, _fall, lo, lo, cnt);
                    }
                }
            }
            cmd.SetBufferData(_gStats, _zero);
            PairsClear(cmd, cs);

            float h = dt / _substeps;
            int nodes = _nodes;
            cmd.SetComputeIntParam(cs, "_Nodes", nodes); cmd.SetComputeIntParam(cs, "_Regions", _regions); cmd.SetComputeIntParam(cs, "_Points", bodyOn ? P : 0);
            int rx = Mathf.Min(Mathf.Max(1, _regions), 4096), ry = (_regions + rx - 1) / rx;
            cmd.SetComputeIntParam(cs, "_GroupsX", rx);
            cmd.SetComputeIntParam(cs, "_ShapeCount", shapeCount); cmd.SetComputeIntParam(cs, "_StatsOn", 0); cmd.SetComputeIntParam(cs, "_StatsShapes", 0); cmd.SetComputeIntParam(cs, "_Leaving", _leaving); cmd.SetComputeIntParam(cs, "_BagMarks", _bagCount > 0 ? 1 : 0);
            cmd.SetComputeFloatParam(cs, "_H", h); cmd.SetComputeFloatParam(cs, "_InvH", 1f / h); cmd.SetComputeFloatParam(cs, "_InvH2", 1f / (h * h));
            cmd.SetComputeFloatParam(cs, "_Beta", _beta); cmd.SetComputeFloatParam(cs, "_AE", _ae); cmd.SetComputeFloatParam(cs, "_Damp", _damp);
            cmd.SetComputeFloatParam(cs, "_MaxV", 1f); cmd.SetComputeFloatParam(cs, "_Radius", _radius); cmd.SetComputeFloatParam(cs, "_Omega", _omega);
            cmd.SetComputeFloatParam(cs, "_RestSkip", 0.25f * _h);
            Vector3 g = _gravity > 0f && Physics.gravity.sqrMagnitude > 0f ? Physics.gravity.normalized * _gravity : Vector3.zero;
            cmd.SetComputeVectorParam(cs, "_GravityH", new Vector4(g.x * h, g.y * h, g.z * h, 0f));
            cmd.SetComputeVectorParam(cs, "_GridOrigin", new Vector4(_gridOrigin.x, _gridOrigin.y, _gridOrigin.z, _h));
            int gridCells = _gx * _gy * _gz, fineCells = _fgx * _fgy * _fgz;
            cmd.SetComputeIntParams(cs, "_GridDims", _gx, _gy, _gz, gridCells);
            float hfine = _fine != null ? _fine.H : _h;
            cmd.SetComputeVectorParam(cs, "_GridOriginF", new Vector4(_gridOriginF.x, _gridOriginF.y, _gridOriginF.z, hfine));
            cmd.SetComputeIntParams(cs, "_GridDimsF", _fgx, _fgy, _fgz, gridCells);
            cmd.SetComputeIntParam(cs, "_GridTotal", gridCells + fineCells); cmd.SetComputeIntParam(cs, "_FineOnly", 0); cmd.SetComputeFloatParam(cs, "_Break", BreakDistance());      // -surgeo-dissect-world-break-mm (DissectWorld.LetGo.cs); 3 spacings by default
            cmd.SetComputeIntParam(cs, "_LetGoOn", 0);
            cmd.SetComputeFloatParam(cs, "_RadiusF", 0.5f * hfine); cmd.SetComputeFloatParam(cs, "_RestSkipF", 0.25f * hfine);
            bool fa = _others != null && _others.Ready && _othersVersion == _others.Version, fb = _lining != null && _lining.Ready && _liningVersion == _lining.Version;
            cmd.SetComputeFloatParam(cs, "_DeepSkip", 0.0075f); cmd.SetComputeFloatParam(cs, "_PullMax", _pullMax); cmd.SetComputeIntParam(cs, "_HasA", fa ? 1 : 0); cmd.SetComputeIntParam(cs, "_HasB", fb ? 1 : 0);
            if (fa)
            {
                cmd.SetComputeVectorParam(cs, "_OriginA", new Vector4(_others.Origin.x, _others.Origin.y, _others.Origin.z, _others.Cell));
                cmd.SetComputeIntParams(cs, "_DimsA", _others.Dims.x, _others.Dims.y, _others.Dims.z, 0);
                cmd.SetComputeFloatParam(cs, "_TolA", 0.001f); cmd.SetComputeFloatParam(cs, "_MaxStepA", 0.001f);
            }
            if (fb)
            {
                cmd.SetComputeVectorParam(cs, "_OriginB", new Vector4(_lining.Origin.x, _lining.Origin.y, _lining.Origin.z, _lining.Cell));
                cmd.SetComputeIntParams(cs, "_DimsB", _lining.Dims.x, _lining.Dims.y, _lining.Dims.z, 0);
                cmd.SetComputeFloatParam(cs, "_TolB", 0.001f); cmd.SetComputeFloatParam(cs, "_MaxStepB", 0.001f);
            }

            void B(int k, string name, ComputeBuffer b) => cmd.SetComputeBufferParam(cs, k, name, b);
            B(_kPredict, "_Fall", _gFall); cmd.SetComputeFloatParam(cs, "_TiltA", _tiltA);
            B(_kPredict, "_X", _gX); B(_kPredict, "_Drive", _gDrive); B(_kPredict, "_Prev", _gPrev); B(_kPredict, "_V", _gV); B(_kPredict, "_Rest", _gRest); B(_kPredict, "_Info", _gInfo);
            B(_kRegion, "_RegNodes", _gRegNodes); B(_kRegion, "_X", _gX); B(_kRegion, "_RegMass", _gRegMass); B(_kRegion, "_Rest", _gRest); B(_kRegion, "_RegOn", _gRegOn);
            B(_kRegion, "_RegParent", _gRegParent); B(_kRegion, "_RegRestMean", _gRegRestMean); B(_kRegion, "_RegInvAqq", _gRegInvAqq); B(_kRegion, "_RegQ", _gRegQ); B(_kRegion, "_RegF", _gRegF); B(_kRegion, "_RegXMean", _gRegXMean);
            B(_kGoal, "_Rest", _gRest); B(_kGoal, "_NodeReg", _gNodeReg); B(_kGoal, "_RegF", _gRegF); B(_kGoal, "_RegRestMean", _gRegRestMean); B(_kGoal, "_RegXMean", _gRegXMean);
            B(_kGoal, "_X", _gX); B(_kGoal, "_Drive", _gDrive); B(_kGoal, "_Info", _gInfo); B(_kGoal, "_RegOn", _gRegOn); B(_kGoal, "_RegAlt", _gRegAlt);
            B(_kEmbed, "_EmbInvW2", _gEmbInvW2); B(_kEmbed, "_Dp", _gDp); B(_kEmbed, "_EmbN", _gEmbN); B(_kEmbed, "_EmbW", _gEmbW); B(_kEmbed, "_X", _gX); B(_kEmbed, "_Kind", _gKind);
            B(_kEmbed, "_Kin", _gKin); B(_kEmbed, "_AttStart", _gAttStart); B(_kEmbed, "_Att", _gAtt); B(_kEmbed, "_AttItems", _gAttItems); B(_kEmbed, "_NodeFRead", _gNodeF); B(_kEmbed, "_PtOff", _gPtOff);
            B(_kGather, "_NodePtStart", _gNodePtStart); B(_kGather, "_NodePtItems", _gNodePtItems); B(_kGather, "_Dp", _gDp); B(_kGather, "_EmbW", _gEmbW); B(_kGather, "_X", _gX); B(_kGather, "_Info", _gInfo);
            B(_kShapes, "_X", _gX); B(_kShapes, "_Stats", _gStats); B(_kShapes, "_Info", _gInfo); B(_kShapes, "_Shapes", _gShapes); ShapePrevBind(cmd, cs); B(_kShapes, "_DistA", _gDistA); B(_kShapes, "_DistB", _gDistB); B(_kShapes, "_BaseA", _gBaseA); B(_kShapes, "_BaseB", _gBaseB);
            SolidBind(cmd, cs);      // -surgeo-static-solid (DissectWorld.Solid.cs): the static level-set organs' combined distance, bound to NodeShapes
            B(_kClear, "_GridCount", _gGridCount); B(_kClear, "_GridStart", _gGridStart); B(_kClear, "_GridFill", _gGridFill);
            B(_kInsert, "_X", _gX); B(_kInsert, "_Info", _gInfo); B(_kInsert, "_GridCount", _gGridCount); B(_kInsert, "_GridSlots", _gGridSlots); B(_kInsert, "_Stats", _gStats); B(_kInsert, "_GridStart", _gGridStart);
            B(_kCollide, "_X", _gX); B(_kCollide, "_Drive", _gDrive); B(_kCollide, "_Rest", _gRest); B(_kCollide, "_Info", _gInfo); B(_kCollide, "_GridCount", _gGridCount); B(_kCollide, "_GridSlots", _gGridSlots); B(_kCollide, "_Dx", _gDx); B(_kCollide, "_Stats", _gStats);
            B(_kCollide, "_GridStart", _gGridStart); B(_kCollide, "_GridItems", _gGridItems);
            B(_kFill, "_X", _gX); B(_kFill, "_Info", _gInfo); B(_kFill, "_GridStart", _gGridStart); B(_kFill, "_GridFill", _gGridFill); B(_kFill, "_GridItems", _gGridItems);
            cmd.SetComputeIntParam(cs, "_GridCompact", _gridCompact ? 1 : 0); cmd.SetComputeIntParam(cs, "_PaperF", s_PaperF ? 1 : 0);
            foreach (int k in new[] { _kPredict, _kGoal, _kGather, _kShapes, _kCollide, _kVelocity, _kHoldPick, _kHoldDrop })   // the kernels that read Pinned
                B(k, "_Held", _gHeld);
            B(_kPredict, "_HeldOff", _gHeldOff); B(_kPredict, "_HoldPose", _gHoldPose);
            B(_kGoal, "_HeldOff", _gHeldOff); B(_kGoal, "_HoldPose", _gHoldPose);      // soft holds pull in Goal
            B(_kGoal, "_Stats", _gStats);      // -surgeo-selfcheck-letgo: Goal counts what its far-off rule leaves out (off: bound, not written)
            WholeBind(cmd, cs, nodes);      // -surgeo-dissect-world-whole (DissectWorld.Whole.cs): the paper's whole-piece fit; off: bound, not used
            B(_kHoldPick, "_HeldOff", _gHeldOff); B(_kHoldPick, "_HoldPose", _gHoldPose); B(_kHoldPick, "_X", _gX); B(_kHoldPick, "_Info", _gInfo);
            CarryBind(cmd, cs, nodes);      // -surgeo-dissect-world-grasp-spread (DissectWorld.Carry.cs): the paper's spreading grip; off: bound, not read
            HoldUpkeep(cmd, cs, nodes);
            CarryUpkeep(cmd, cs, nodes);      // -surgeo-dissect-world-grasp-spread-connected (off: nothing)
            ClipUpkeep(cmd, cs, nodes);
            B(_kApply, "_X", _gX); B(_kApply, "_Dx", _gDx);
            B(_kVelocity, "_X", _gX); B(_kVelocity, "_Prev", _gPrev); B(_kVelocity, "_V", _gV); B(_kVelocity, "_Info", _gInfo);
            B(_kOutput, "_EmbN", _gEmbN); B(_kOutput, "_EmbW", _gEmbW); B(_kOutput, "_X", _gX); B(_kOutput, "_V", _gV); B(_kOutput, "_Kind", _gKind); B(_kOutput, "_Kin", _gKin); B(_kOutput, "_Out", _gOut); B(_kOutput, "_NodeFRead", _gNodeF); B(_kOutput, "_PtOff", _gPtOff);
            B(_kNodeF, "_NodeReg", _gNodeReg); B(_kNodeF, "_RegF", _gRegF); B(_kNodeF, "_RegOn", _gRegOn); B(_kNodeF, "_RegAlt", _gRegAlt); B(_kNodeF, "_Info", _gInfo); B(_kNodeF, "_NodeF", _gNodeF);
            B(_kNodeF, "_Rest", _gRest); B(_kNodeF, "_RegRestMean", _gRegRestMean); B(_kNodeF, "_RegXMean", _gRegXMean); B(_kNodeF, "_NodeAff", _gNodeAff); B(_kNodeF, "_PaperStat", _gPaperStat); B(_kNodeF, "_X", _gX);
            B(_kSkin, "_NodeAffRead", _gNodeAff);
            B(_kSkin, "_Splats", _gSplats); B(_kSkin, "_Info", _gInfo); B(_kSkin, "_X", _gX); B(_kSkin, "_Rest", _gRest); B(_kSkin, "_NodeFRead", _gNodeF);
            CtBind(cmd, cs);
            LevelSetBind(cmd, cs);

            int nodeGroups = (nodes + 63) / 64, pointGroups = (P + 63) / 64, gridGroups = (gridCells + fineCells + 1 + 63) / 64;   // + 1: the paper's grid's start one past the last cell
            int clearX = Mathf.Min(gridGroups, 32768), clearY = (gridGroups + clearX - 1) / clearX;
            cmd.SetComputeIntParam(cs, "_ClearRow", clearX * 64);
            if (nodeGroups > 65535 || pointGroups > 65535) throw new InvalidOperationException("too many particles for one row of dispatch groups");
            cmd.SetComputeFloatParam(cs, "_HoldStep", GraspSlip);
            cmd.SetComputeFloatParam(cs, "_HoldSoft", GraspSoft);
            for (int s = 0; s < _substeps * _repeat; s++)
            {
                cmd.SetComputeFloatParam(cs, "_SubT", (s % _substeps + 1f) / _substeps);
                cmd.DispatchCompute(cs, _kPredict, nodeGroups, 1, 1);
                for (int it = 0; it < _iters; it++)
                {
                    cmd.DispatchCompute(cs, _kRegion, rx, ry, 1);
                    WholeDispatch(cmd, cs, nodeGroups);      // -surgeo-dissect-world-whole: the pieces' fits for this pass (off: nothing)
                    bool letGoCount = LetGoCheck && s == _substeps * _repeat - 1 && it == _iters - 1;      // -surgeo-selfcheck-letgo: the step's last pass is counted
                    if (letGoCount) cmd.SetComputeIntParam(cs, "_LetGoOn", 1);
                    cmd.DispatchCompute(cs, _kGoal, nodeGroups, 1, 1);
                    if (letGoCount) cmd.SetComputeIntParam(cs, "_LetGoOn", 0);
                    if (_clips > 0) cmd.DispatchCompute(cs, _kClipMatch, _clips, 1, 1);
                }
                if (bodyOn && P > 0)
                {
                    cmd.DispatchCompute(cs, _kEmbed, pointGroups, 1, 1);
                    cmd.DispatchCompute(cs, _kGather, nodeGroups, 1, 1);
                }
                if (_fine != null && _fineIters > 0)
                {
                    // the fine particles' own passes, their holds taken again after each: a hold on a few of them reaches the rest
                    cmd.SetComputeIntParam(cs, "_FineOnly", 1);
                    for (int it = 0; it < _fineIters; it++)
                    {
                        cmd.DispatchCompute(cs, _kRegion, rx, ry, 1);
                        cmd.DispatchCompute(cs, _kGoal, nodeGroups, 1, 1);
                        if (_clips > 0 && s_ClipFine) cmd.DispatchCompute(cs, _kClipMatch, _clips, 1, 1);      // -surgeo-world-clip-fine 1
                        if (bodyOn && P > 0)
                        {
                            cmd.DispatchCompute(cs, _kEmbed, pointGroups, 1, 1);
                            cmd.DispatchCompute(cs, _kGather, nodeGroups, 1, 1);
                        }
                    }
                    cmd.SetComputeIntParam(cs, "_FineOnly", 0);
                }
                if (_clips > 0 && s_ClipLast) cmd.DispatchCompute(cs, _kClipMatch, _clips, 1, 1);      // -surgeo-world-clip-last 1
                bool lastSub = s == _substeps * _repeat - 1;
                if (lastSub) cmd.SetComputeIntParam(cs, "_StatsShapes", 1);
                cmd.DispatchCompute(cs, _kShapes, nodeGroups, 1, 1);
                if (lastSub) cmd.SetComputeIntParam(cs, "_StatsShapes", 0);
                for (int c = 0; c < _collide; c++)
                {
                    bool last = s == _substeps * _repeat - 1 && c == _collide - 1;
                    if (last) cmd.SetComputeIntParam(cs, "_StatsOn", 1);
                    cmd.DispatchCompute(cs, _kClear, clearX, clearY, 1);
                    cmd.DispatchCompute(cs, _kInsert, nodeGroups, 1, 1);
                    if (_gridCompact)
                    {
                        GridPrefixSum(cmd, cs, gridCells + fineCells + 1);
                        cmd.DispatchCompute(cs, _kFill, nodeGroups, 1, 1);
                    }
                    cmd.DispatchCompute(cs, _kCollide, nodeGroups, 1, 1);
                    cmd.DispatchCompute(cs, _kApply, nodeGroups, 1, 1);
                }
                cmd.DispatchCompute(cs, _kVelocity, nodeGroups, 1, 1);
            }
            cmd.DispatchCompute(cs, _kNodeF, nodeGroups, 1, 1);
            if (_clips > 0 && s_ClipGather) cmd.DispatchCompute(cs, _kClipGather, ClipCap / 64, _clips, 1);      // the clips' particles' places, for WorldClipFollow
            if (s_PaperF && !_paperLogged)
            {
                if (!_paperReqOn && _step >= 30) { _paperReq = AsyncGPUReadback.Request(_gPaperStat); _paperReqOn = true; }
                else if (_paperReqOn && _paperReq.done)
                {
                    _paperLogged = true;
                    if (!_paperReq.hasError) { var st = _paperReq.GetData<uint>(); Debug.Log($"[Surgeo] paper-f: at step {_step}, {st[0]} particles without a usable affine, {st[1]} nearly singular (counts of the steps since the start)."); }
                }
            }
            if (bodyOn && P > 0) cmd.DispatchCompute(cs, _kOutput, pointGroups, 1, 1);

            // the splats, from the particles as they are now
            if (_eyeCam == null || !_eyeCam.isActiveAndEnabled || (Time.frameCount & 31) == 0)
            {
                _eyeCam = null; float eyeTop = float.NegativeInfinity;
                foreach (Camera eyeC in Camera.allCameras) if (eyeC.isActiveAndEnabled && eyeC.depth > eyeTop) { eyeTop = eyeC.depth; _eyeCam = eyeC; }
                if (_eyeCam == null) _eyeCam = Camera.main;
            }
            Vector4 eyeAt = _eyeCam != null ? (Vector4)_eyeCam.transform.position : Vector4.zero;
            // -surgeo-hollow-probe 1 (a measuring switch, default off): skin splats seen from their inside drawn flat green (SkinWorld)
            int hollowLevel = SurgeoCommandLine.RawValue("-surgeo-hollow-probe") == "2" ? 2 : (SurgeoCommandLine.RawValue("-surgeo-hollow-probe") == "1" ? 1 : 0);
            bool hollowProbe = hollowLevel > 0;
            Shader.SetGlobalFloat("_SurgeoHollowProbe", hollowProbe ? 1f : 0f);
            if (s_NoProxyShadow && (Time.frameCount % 120) == 7) ScanShadowProxies(false);
            if (++_diagSteps == 10) { LogShadowCasters("at step 10"); ShadowsOnlyNearWorld("at step 10"); }
            if (s_ShadowProxiesOff && (Time.frameCount % 120) == 11) ShadowsOnlyNearWorld(null);
            foreach (Organ o in _organs)
            {
                if (o.Draw == null) continue;
                bool shown = o.Renderer == null || (o.Renderer.enabled && o.Renderer.gameObject.activeInHierarchy);
                if (o.Draw.activeSelf != (shown && !ProbeHideDraw)) o.Draw.SetActive(shown && !ProbeHideDraw);
                if (o.Renderer != null && !o.Renderer.forceRenderingOff) o.Renderer.forceRenderingOff = true;
                RtCleanOriginal(o);
                if (!shown) continue;
                Matrix4x4 m = o.ToLocal, nm = m.inverse.transpose;
                cmd.SetComputeVectorParam(cs, "_ToLocal0", m.GetRow(0)); cmd.SetComputeVectorParam(cs, "_ToLocal1", m.GetRow(1)); cmd.SetComputeVectorParam(cs, "_ToLocal2", m.GetRow(2));
                cmd.SetComputeVectorParam(cs, "_Normal0", nm.GetRow(0)); cmd.SetComputeVectorParam(cs, "_Normal1", nm.GetRow(1)); cmd.SetComputeVectorParam(cs, "_Normal2", nm.GetRow(2));
                cmd.SetComputeIntParam(cs, "_SplatFirst", o.SplatFirst); cmd.SetComputeIntParam(cs, "_SplatCount", o.SplatCount);
                CtSkinParams(cmd, cs, o);
                cmd.SetComputeFloatParam(cs, "_Half", o.Half);
                cmd.SetComputeFloatParam(cs, "_Lift", o.IsTissue && o.Fine && o.Name.Contains("Peritoneum") ? Arg("-surgeo-dissect-world-sheet-lift", 0f) * 1e-3f : 0f);
                cmd.SetComputeIntParam(cs, "_HollowProbe", hollowLevel); cmd.SetComputeIntParam(cs, "_FillSolid", s_FillSolid ? 1 : 0); cmd.SetComputeIntParam(cs, "_FillNormalEye", s_FillNormalEye ? 1 : 0);
                cmd.SetComputeVectorParam(cs, "_Eye", eyeAt); cmd.SetComputeIntParam(cs, "_ThinRigid", Arg("-surgeo-dissect-world-thin-rigid", 1f) > 0.5f ? 1 : 0);
                // the layout: asked of the mesh, or (-surgeo-mem-trim 1, a mesh with no CPU copy) as read at the build (MtStride, MtOff)
                cmd.SetComputeIntParam(cs, "_Stride", MtStride(o));
                cmd.SetComputeIntParam(cs, "_OffNormal", MtOff(o, VertexAttribute.Normal, 1));
                cmd.SetComputeIntParam(cs, "_OffColor", MtOff(o, VertexAttribute.Color, 2));
                cmd.SetComputeIntParam(cs, "_OffUV0", MtOff(o, VertexAttribute.TexCoord0, 3));
                cmd.SetComputeIntParam(cs, "_OffUV1", MtOff(o, VertexAttribute.TexCoord1, 4));
                cmd.SetComputeIntParam(cs, "_OffUV2", MtOff(o, VertexAttribute.TexCoord2, 5));
                cmd.SetComputeIntParam(cs, "_OffUV3", MtOff(o, VertexAttribute.TexCoord3, 6));
                if (!LevelSetDispatch(cmd, cs, o))
                {
                cmd.SetComputeBufferParam(cs, _kSkin, "_Vertices", o.Vb);
                cmd.DispatchCompute(cs, _kSkin, (o.SplatCount + 63) / 64, 1, 1);
                }
            }
            cmd.EndSample(s_Sampler);
            Graphics.ExecuteCommandBuffer(cmd);

            _step++;
            if (_checkpoint != null) ReplaySample();
            // six requests pending: the new one is skipped, the queue kept (dropping the oldest, still in flight, left none to
            // finish and the state fell behind without bound); ApplyReadback takes the newest finished one
            if (_pending.Count >= 6) _readbacksSkipped++;
            else
            {
                var pend = new Pending { Step = _step, Stats = AsyncGPUReadback.Request(_gStats, 16 * 4, 0) };
                if (bodyOn && P > 0) { pend.Out = AsyncGPUReadback.Request(_gOut, 2 * P * 12, 0); pend.HasOut = true; }
                _pending.Add(pend);
                if (ReadbackWait) { pend.Stats.WaitForCompletion(); if (pend.HasOut) pend.Out.WaitForCompletion(); }      // -surgeo-world-readback-wait: ApplyReadback (next) takes this step's state (DissectWorld.Checksum.cs)
            }
            _shapeCount = shapeCount;
            PairsReadback();

            _mainMs += _watch.Elapsed.TotalMilliseconds; _frames++;
            _partMs[7] += _watch.Elapsed.TotalMilliseconds;
            if (s_Recorder != null && s_Recorder.isValid && s_Recorder.gpuElapsedNanoseconds > 0) { _gpuMs += s_Recorder.gpuElapsedNanoseconds * 1e-6; _gpuFrames++; }
            if (_frames >= 150) Report();
        }

        AsyncGPUReadbackRequest _diagRead; bool _diagReading; Vector3[] _diagX;

        /// <summary>Which particles are far from where they were built, by organ, with what holds the farthest (runs dw18, dw19:
        /// the body's farthest particle read metres and nothing said which).</summary>
        void Diagnose()
        {
            if (_diagReading && _diagRead.done)
            {
                _diagReading = false;
                if (!_diagRead.hasError)
                {
                    NativeArray<Vector3> xn = _diagRead.GetData<Vector3>();
                    if (xn.Length >= _nodes)
                    {
                        if (_diagX == null || _diagX.Length != xn.Length) _diagX = new Vector3[xn.Length];
                        xn.CopyTo(_diagX);
                        int no = _organs.Count;
                        var far = new int[no]; var farBag = new int[no]; var top = new float[no]; var topAt = new int[no]; var all = new int[no]; var sum = new double[no];
                        for (int o = 0; o < no; o++) topAt[o] = -1;
                        for (int a = 0; a < _nodes; a++)
                        {
                            int o = (_info[a] >> 16) & 0xFFF;
                            if (o >= no) continue;
                            float d = (_diagX[a] - _rest[a]).magnitude;
                            if (!(d < 1e9f)) d = 1e9f;
                            all[o]++; sum[o] += Math.Min(d, 10f);
                            bool body = (_info[a] & 255) == 1;
                            if (d > (body ? 0.03f : 0.08f)) { far[o]++; if (_bagged != null && _bagged[a]) farBag[o]++; }
                            if (d > top[o]) { top[o] = d; topAt[o] = a; }
                        }
                        var sb = new System.Text.StringBuilder("[Surgeo] Dissect world: far from rest at step " + _step + ":");
                        for (int o = 0; o < no; o++)
                        {
                            if (far[o] == 0 || topAt[o] < 0) continue;
                            int a = topAt[o];
                            int live = 0; float least = float.MaxValue;
                            for (int sl = 0; sl < NR; sl++) { int rg = _nodeRegA[NR * a + sl]; if (rg >= 0) { live++; least = Mathf.Min(least, _regMassA[rg]); } }
                            sb.Append(" '" + _organs[o].Name + "' " + far[o] + " of " + all[o] + (_bagged != null ? " (" + farBag[o] + " of them bagged)" : "") + " (mean " + (sum[o] / Math.Max(1, all[o]) * 1e3).ToString("0.0") + " mm), farthest " + (top[o] * 1e3f).ToString("0") + " mm: particle " + a +
                                      ((_info[a] & 256) != 0 ? " pinned" : "") + ((_info[a] & 512) != 0 ? " tilt" : "") + ((_info[a] & FineBit) != 0 ? " fine" : "") + ((_info[a] & Loose) != 0 ? " loose" : "") +
                                      ", " + live + " blocks" + (live > 0 ? " (least " + least.ToString("0") + " particles)" : "") + ";");
                        }
                        Debug.Log(sb.ToString());
                        if (_bagged != null) StayReport();
                    }
                }
            }
        }

        /// <summary>What moves the particles that stay and are far from rest all the same: their blocks, and the old particles
        /// that ride on them (packed, fixed, held by which owners).</summary>
        void StayReport()
        {
            var sb = new System.Text.StringBuilder("[Surgeo] Dissect world: stay but far at step " + _step + ":");
            var owners = new Dictionary<int, int>();
            // the particles in a clip's group with a bagged one (a clip holds its group in its shape)
            HashSet<int> clipWithBag = null;
            if (_clips > 0 && _gClipCount != null && _gClipItems != null)
            {
                var cnt = new uint[ClipMax]; _gClipCount.GetData(cnt);
                var items0 = new int[ClipMax * ClipCap]; _gClipItems.GetData(items0);
                clipWithBag = new HashSet<int>();
                for (int c = 0; c < _clips && c < ClipMax; c++)
                {
                    int cn = (int)Math.Min(cnt[c], (uint)ClipCap); bool bag = false;
                    for (int k = 0; k < cn && !bag; k++) { int a = items0[c * ClipCap + k]; bag = a >= 0 && a < _nodes && _bagged[a]; }
                    if (bag) for (int k = 0; k < cn; k++) { int a = items0[c * ClipCap + k]; if (a >= 0 && a < _nodes && !_bagged[a]) clipWithBag.Add(a); }
                }
            }
            for (int o = 0; o < _bodies.Count && o < _organNodes.Length; o++)
            {
                if (_organNodes[o] == null) continue;
                BodyRef br = _bodies[o];
                if (br.Body == null || br.Body.State == null) continue;
                int n = 0, marked = 0, noBlock = 0, withBag = 0, withOther = 0, loose = 0, inClip = 0, clipFar = 0; double speed = 0; float farSum = 0f;
                var farNode = new HashSet<int>();
                foreach (int a in _organNodes[o])
                {
                    if (_bagged[a]) continue;
                    float d = (_diagX[a] - _rest[a]).magnitude;
                    if (!(d > 0.03f)) continue;
                    n++; farNode.Add(a); farSum += d;
                    if (_bagStays[a]) marked++;
                    if (clipWithBag != null && clipWithBag.Contains(a)) clipFar++;
                    if ((_info[a] & Loose) != 0) loose++;
                    bool any = false, bag = false, other = false;
                    for (int sl = 0; sl < NR; sl++)
                    {
                        int r = _nodeRegA[NR * a + sl];
                        if (r < 0) continue;
                        any = true;
                        for (int q = 0; q < 64; q++)
                        {
                            int b = _regNodesA[r * 64 + q];
                            if (b < 0 || b == a) continue;
                            if (_bagged[b]) bag = true; else if (((_info[b] >> 16) & 0xFFF) != o) other = true;
                        }
                    }
                    if (!any) noBlock++; if (bag) withBag++; if (other) withOther++;
                }
                if (n == 0) continue;
                int pts = 0, kin = 0, held = 0;
                owners.Clear();
                SoftBodyState bs = br.Body.State;
                int pb = Mathf.Min(br.Count, bs.ParticleCount);
                var ptFar = new bool[pb];
                for (int lp = 0; lp < pb; lp++)
                {
                    int p = br.First + lp;
                    bool on = false;
                    for (int q = 0; q < 8 && !on; q++) { int a = _embNA[8 * p + q]; on = a >= 0 && _embWA[8 * p + q] > 0f && farNode.Contains(a); }
                    if (!on) continue;
                    ptFar[lp] = true; pts++;
                    if (bs.InvMass[lp] <= 0f) kin++;
                }
                var items = bs.Attachments.Items;
                for (int i = 0; i < bs.Attachments.Count; i++)
                {
                    int lp = items[i].Particle;
                    if ((uint)lp >= (uint)pb || !ptFar[lp]) continue;
                    held++;
                    owners.TryGetValue(items[i].Owner, out int c); owners[items[i].Owner] = c + 1;
                }
                if (clipWithBag != null) foreach (int a in _organNodes[o]) if (!_bagged[a] && clipWithBag.Contains(a)) inClip++;
                sb.Append(" '" + _organs[o].Name + "' " + n + " particles (mean " + (farSum / n * 1e3f).ToString("0") + " mm from rest; " + marked + " marked to stay, " + loose + " loose, " + noBlock + " in no block, " + withBag + " in a block with a bagged one, " + withOther + " in a block with another organ, " +
                          clipFar + " in a clip's group with a bagged one (of the organ's " + inClip + " there)); " + pts + " old particles ride on them (" + kin + " fixed, " + held + " holds:");
                foreach (var kv in owners) sb.Append(" owner " + kv.Key + " x" + kv.Value);
                sb.Append(");");
            }
            Debug.Log(sb.ToString());
        }

        void DiagnoseAsk() { if (!_diagReading && _gX != null) { _diagRead = AsyncGPUReadback.Request(_gX); _diagReading = true; } }

        /// <summary>True once the specimen is out (SpecimenOut): until then, from the bag on, the far particles are looked at
        /// every 30 steps (the duct's stump went out with the bag between two of the 150-step reports, w12chole).</summary>
        bool _specimenGone; int _bagDiagUntil;   // at most 300 steps from the bag (a case without SpecimenOut)

        void Report()
        {
            DiagnoseAsk();
            float r = _radius * 1e3f;
            int st = Mathf.Max(1, _statSteps);
            Debug.Log("[Surgeo] Dissect world: step " + _step + ", " + _nodes + " particles, main thread " + (_mainMs / _frames).ToString("0.000") + " ms a step (apply " + (_applyMs / _frames).ToString("0.000") +
                      " ms), GPU " + (_gpuFrames > 0 ? (_gpuMs / _gpuFrames).ToString("0.00") + " ms" : "n/a") + ", state " + (_lagSum / (float)_frames).ToString("0.0") + " steps behind, " + _shapeCount + " instrument shapes, " +
                      _attCount + " holds; pairs of particles of two organs overlapping at the end of a step (mean over " + _statSteps + " steps): past " + (0.25f * r).ToString("0.00") + " mm " + (_pairSum[0] / (float)st).ToString("0.0") +
                      ", past " + (0.5f * r).ToString("0.00") + " mm " + (_pairSum[1] / (float)st).ToString("0.0") + ", past " + r.ToString("0.00") + " mm " + (_pairSum[2] / (float)st).ToString("0.0") + ", past " + (1.5f * r).ToString("0.00") +
                      " mm " + (_pairSum[3] / (float)st).ToString("0.0") + "; deepest " + (_deepest * 1e-3f).ToString("0.00") + " mm (ever " + (_deepestEver * 1e-3f).ToString("0.00") + " mm; a particle is " + (2f * r).ToString("0.0") +
                      " mm across); farthest from rest: static organs " + (_farStatic * 1e-3f).ToString("0.0") + " mm, the body " + (_farBody * 1e-3f).ToString("0.0") + " mm; particles in cells over full " + _overfull + "; not a number or flown off (most in a step) " + _nan + "; pushed by a field in the last substep of each step: other organs " + _pushA + ", lining " + _pushB + "; field rebuilds " + _fieldBuilds + (_leaving != 0 ? "; the body is on its way out" : "") + ".");
            if (_frames > 0)
                Debug.Log("[Surgeo] Dissect world: main thread by part, mean over " + _frames + " steps (ms): holds " + (_partMs[0] / _frames).ToString("0.00") + ", shapes " + (_partMs[1] / _frames).ToString("0.00") + ", fields " + (_partMs[2] / _frames).ToString("0.00") + ", bed " + (_partMs[3] / _frames).ToString("0.00") + ", cuts " + (_partMs[4] / _frames).ToString("0.00") + ", bag " + (_partMs[5] / _frames).ToString("0.00") + ", checks " + (_partMs[6] / _frames).ToString("0.00") + ", solver commands " + (_partMs[7] / _frames).ToString("0.00") + ".");
            Debug.Log("[Surgeo] Dissect world: readbacks applied " + _readbacksEver + ", requests skipped " + _readbacksSkipped + " (whole run, step " + _step + ").");
            SplatCensus();
            LetGoLog();
            Array.Clear(_partMs, 0, _partMs.Length);
            _mainMs = _gpuMs = _applyMs = 0; _frames = _gpuFrames = 0; _lagSum = 0; _statSteps = 0; _deepest = 0; _overfull = 0; _farStatic = 0; _farBody = 0; _nan = 0; _pushA = 0; _pushB = 0;
            for (int i = 0; i < 4; i++) _pairSum[i] = 0;
        }

        int GatherShapes()
        {
            Bounds box = _box; box.Expand(2f * 0.04f);
            int count = Physics.OverlapBoxNonAlloc(box.center, box.extents, _colliders, Quaternion.identity, _dataMode ? (int)DataCollisionLayers : (int)_body.CollisionLayers, QueryTriggerInteraction.Ignore);
            int n = 0;
            Transform bt = _dataMode ? null : _body.transform;
            for (int i = 0; i < count; i++)
            {
                Collider c = _colliders[i];
                _colliders[i] = null;
                if (c == null || !c.enabled) continue;
                if (!_dataMode && _body.IgnoredColliders.Count > 0 && _body.IgnoredColliders.Contains(c)) continue;
                Transform t = c.transform;
                if (bt != null && (t == bt || t.IsChildOf(bt))) continue;
                if (_dataMode && c.GetComponentInParent<WorldTissue>() != null) continue;
                if (n >= _shapes.Length) Array.Resize(ref _shapes, _shapes.Length * 2);
                Vector3 ls = t.lossyScale;
                Vector3 sc = new Vector3(Mathf.Abs(ls.x), Mathf.Abs(ls.y), Mathf.Abs(ls.z));
                ShapeKey(n, c.GetInstanceID());
                // an instrument's shaft collider pushes every group but no pinned particle (3); not the scope's, and not the tool at work on tissue (as before)
                LapInstrument toolLi = TipMode >= 2 ? c.GetComponentInParent<LapInstrument>() : null;
                float toolW = toolLi != null && toolLi.Tool != LapTool.Scope && !toolLi.Engaged ? 3f : 0f;
                if (c is SphereCollider sphere)
                {
                    Vector3 w = t.TransformPoint(sphere.center);
                    _shapes[n++] = new GpuShape { A = new float4(w.x, w.y, w.z, 0f), B = new float4(0, 0, 0, sphere.radius * Mathf.Max(sc.x, Mathf.Max(sc.y, sc.z))), He = new float4(0f, 0f, 0f, toolW), Rot = new float4(0, 0, 0, 1) };
                }
                else if (c is CapsuleCollider cap)
                {
                    Vector3 w = t.TransformPoint(cap.center);
                    int dir = Mathf.Clamp(cap.direction, 0, 2);
                    Vector3 axis = t.TransformDirection(dir == 0 ? Vector3.right : dir == 1 ? Vector3.up : Vector3.forward);
                    float axisScale = dir == 0 ? sc.x : dir == 1 ? sc.y : sc.z;
                    float radial = dir == 0 ? Mathf.Max(sc.y, sc.z) : dir == 1 ? Mathf.Max(sc.x, sc.z) : Mathf.Max(sc.x, sc.y);
                    float radius = cap.radius * radial;
                    float half = Mathf.Max(0f, 0.5f * cap.height * axisScale - radius);
                    Vector3 p0 = w - axis * half, p1 = w + axis * half;
                    _shapes[n++] = new GpuShape { A = new float4(p0.x, p0.y, p0.z, 1f), B = new float4(p1.x, p1.y, p1.z, radius), He = new float4(0f, 0f, 0f, toolW), Rot = new float4(0, 0, 0, 1) };
                }
                else if (c is BoxCollider bc)
                {
                    Vector3 w = t.TransformPoint(bc.center);
                    Vector3 he = Vector3.Scale(bc.size * 0.5f, sc);
                    Quaternion q = t.rotation;
                    _shapes[n++] = new GpuShape { A = new float4(w.x, w.y, w.z, 2f), He = new float4(he.x, he.y, he.z, toolW), Rot = new float4(q.x, q.y, q.z, q.w) };
                }
            }
            if (TipColliders)
            {
                // the working ends (jaws, hook, tip) push the organs round them; he.w = 1 as for the sight's room: the tissues
                // operated on (group 1) are not pushed, so grasp, clip and cut reach their tissue
                int tips = 0;
                foreach (LapInstrument li in LapInstrument.All)
                {
                    if (li == null || !li.isActiveAndEnabled || (TipMode >= 2 && li.Engaged) || !li.TipCapsule(out Vector3 q0, out Vector3 q1, out float qr)) continue;
                    if (li.WireHook)
                    {
                        var wire = li.CurrentWire;
                        for (int part = 0; part < 2; part++)
                        {
                            Vector3 start = part == 0 ? wire.Root : wire.Bend;
                            Vector3 stop = part == 0 ? wire.Bend : wire.End;
                            if (!box.Contains(start) && !box.Contains(stop)) continue;
                            if (n >= _shapes.Length) Array.Resize(ref _shapes, _shapes.Length * 2);
                            ShapeKey(n, unchecked(1000003 * li.GetInstanceID() + part));
                            _shapes[n++] = new GpuShape { A = new float4(start.x, start.y, start.z, 1f),
                                B = new float4(stop.x, stop.y, stop.z, LapInstrument.WireRadius),
                                He = new float4(0f, 0f, 0f, TipMode >= 2 ? 2f : 1f), Rot = new float4(0, 0, 0, 1) };
                            tips++;
                        }
                        continue;
                    }
                    if (!box.Contains(q1) && !box.Contains(q0)) continue;
                    if (n >= _shapes.Length) Array.Resize(ref _shapes, _shapes.Length * 2);
                    ShapeKey(n, 1000003 * li.GetInstanceID());
                    _shapes[n++] = new GpuShape { A = new float4(q0.x, q0.y, q0.z, 1f), B = new float4(q1.x, q1.y, q1.z, qr), He = new float4(0f, 0f, 0f, TipMode >= 2 ? 2f : 1f), Rot = new float4(0, 0, 0, 1) };
                    tips++;
                }
                if (tips > _tipShapesMax)
                {
                    _tipShapesMax = tips;
                    Debug.Log("[Surgeo] lap-tip-colliders: " + tips + " instrument tip shapes in the world now (the most so far; tissue operated on is not pushed).");
                }
            }
            if (_gShapes.count < _shapes.Length) { _gShapes.Release(); _gShapes = new ComputeBuffer(_shapes.Length, 96); }
            return n;
        }

        // -surgeo-lap-tip-colliders 1
        static readonly bool TipColliders = SurgeoCommandLine.RawValue("-surgeo-lap-tip-colliders") == "1" || SurgeoCommandLine.RawValue("-surgeo-lap-tip-colliders") == "2";
        int _tipShapesMax;

        /// <summary>The bed's bands released so far break the blocks the body shares with the other organs there: each organ's part goes on alone.</summary>
        void BedRelease()
        {
            float released = _bed != null ? _bed.Released : 0f;
            if (released == _releasedSeen) return;
            if (released < _releasedSeen) { _releasedSeen = released; return; }   // a reset: what is broken stays broken
            _releasedSeen = released;
            int bands = _bed != null ? Mathf.Max(1, _bed.Bands) : 1, broke = 0, left = 0;
            for (int r = 0; r < _regions; r++)
            {
                if (_regBand[r] < 0) continue;
                if (_regOn[r] == 0) continue;
                if ((_regBand[r] + 0.5f) / bands >= released) { left++; continue; }
                _regOn[r] = 0; broke++;
            }
            if (broke == 0) return;
            // the parts of the broken blocks: the two entries after each one, in the order they were made
            int part = 0;
            for (int r = 0; r < _regions; r++) if (_regBand[r] >= 0) { part++; }
            int whole = _regionsBase - 2 * part, at = whole;
            for (int r = 0; r < whole; r++)
            {
                if (_regBand[r] < 0) continue;
                if (_regOn[r] == 0) { _regOn[at] = 1; _regOn[at + 1] = 1; }
                at += 2;
            }
            _gRegOn.SetData(_regOn);
            Debug.Log("[Surgeo] Dissect world: the bed released to " + released.ToString("0.00") + ": " + broke + " shared blocks broken, " + left + " still hold the body.");
        }

        // ------------------------------------------------------------------ the specimen in its bag

        const int BagBit = 1 << 28;     // _Info bit: a particle of the specimen in its bag
        bool[] _bagged, _bagStays; bool _bagNew; int _bagCount;      // _bagStays: an old particle that was not packed rides on it
        readonly List<int> _bagSpread = new List<int>();
        readonly Dictionary<int, bool[]> _bagPacked = new Dictionary<int, bool[]>();
        readonly Dictionary<int, bool[]> _bagSide = new Dictionary<int, bool[]>();
        bool[] _bagWhole;

        /// <summary>
        /// Marks (true) the old body's particles that went with the specimen, packed by the script or not (the piece they
        /// ride on went whole into the bag); false when the body has none. The checks leave them out as they do the
        /// particles the bag holds.
        /// </summary>
        public bool MarkSpecimen(SoftBodyObject body, ref bool[] mask, bool keep)
        {
            if (!_built || body == null || body.State == null || _bagSide.Count == 0) return false;
            for (int bi = 0; bi < _bodies.Count; bi++)
            {
                if (!ReferenceEquals(_bodies[bi].Body, body) || !_bagSide.TryGetValue(bi, out bool[] side)) continue;
                int n = body.State.ParticleCount;
                if (mask == null || mask.Length < n) { bool[] m2 = new bool[n + n / 4]; if (keep && mask != null) Array.Copy(mask, m2, Mathf.Min(mask.Length, m2.Length)); mask = m2; }
                else if (!keep) Array.Clear(mask, 0, mask.Length);
                bool any = false;
                for (int lp = 0; lp < side.Length && lp < mask.Length; lp++) if (side[lp]) { mask[lp] = true; any = true; }
                return any;
            }
            return false;
        }

        readonly bool _bagOff = Arg("-surgeo-dissect-world-bag", 1f) < 0.5f;

        /// <summary>The particles of an old body that were packed into the specimen bag. The world's particles they ride on
        /// are the specimen from here on: the blocks that held them and tissue that stays (the duct's and the artery's
        /// stumps, the liver under the peritoneum) let go of one side, and only they leave the fields and each other alone
        /// on the way out. Before run dw28 the bag's holds drew the stumps out with the specimen through those blocks.</summary>
        public void Bagged(SoftBodyObject body, IReadOnlyList<int> particles)
        {
            if (!_built || _bagOff || body == null || particles == null || _organNodes == null) return;
            int bi = -1;
            for (int i = 0; i < _bodies.Count; i++) if (ReferenceEquals(_bodies[i].Body, body)) { bi = i; break; }
            if (bi < 0 || bi >= _organNodes.Length || _organNodes[bi] == null) return;
            BodyRef br = _bodies[bi];
            if (_bagged == null) { _bagged = new bool[_nodes]; _bagStays = new bool[_nodes]; }
            int before = _bagCount;
            if (particles.Count >= br.Count)
            {
                foreach (int a in _organNodes[bi]) if (!_bagged[a]) { _bagged[a] = true; _bagCount++; }
            }
            else
            {
                var packed = new bool[br.Count];
                foreach (int lp in particles) if ((uint)lp < (uint)br.Count) packed[lp] = true;
                _bagPacked[bi] = packed;
                for (int lp = 0; lp < br.Count; lp++)
                {
                    int p = br.First + lp;
                    for (int q = 0; q < 8; q++)
                    {
                        int a = _embNA[8 * p + q];
                        if (a < 0 || _embWA[8 * p + q] <= 0f || ((_info[a] >> 16) & 0xFFF) != bi) continue;
                        if (!packed[lp]) { _bagStays[a] = true; continue; }
                        if (!_bagged[a]) { _bagged[a] = true; _bagCount++; }
                    }
                }
                _bagSpread.Add(bi);
            }
            Debug.Log("[Surgeo] Dissect world: bagged '" + body.name + "': " + particles.Count + " of " + br.Count + " old particles, " + (_bagCount - before) + " of " + _organNodes[bi].Count + " particles of the world.");
            _bagNew = true;
        }

        /// <summary>What each old body's particles that stay are joined to: how many share a block with another organ's particles.</summary>
        void JoinsReport(string when)
        {
            if (_organNodes == null) return;
            var sb = new System.Text.StringBuilder("[Surgeo] Dissect world: joins " + when + ":");
            var tally = new Dictionary<int, int>();
            var seen = new HashSet<int>();
            for (int o = 0; o < _bodies.Count && o < _organNodes.Length; o++)
            {
                if (_organNodes[o] == null) continue;
                tally.Clear();
                int stay = 0, joined = 0;
                foreach (int a in _organNodes[o])
                {
                    if ((_bagged != null && _bagged[a]) || (_info[a] & Loose) != 0) continue;
                    stay++;
                    seen.Clear();
                    for (int sl = 0; sl < NR; sl++)
                    {
                        int r = _nodeRegA[NR * a + sl];
                        if (r < 0) continue;
                        for (int q = 0; q < 64; q++)
                        {
                            int b = _regNodesA[r * 64 + q];
                            if (b < 0) continue;
                            int ob = (_info[b] >> 16) & 0xFFF;
                            if (ob != o) seen.Add(ob);
                        }
                    }
                    if (seen.Count > 0) joined++;
                    foreach (int ob in seen) { tally.TryGetValue(ob, out int c); tally[ob] = c + 1; }
                }
                sb.Append(" '" + _organs[o].Name + "' " + stay + " stay, " + joined + " share a block with another organ");
                foreach (var kv in tally) if (kv.Key < _organs.Count) sb.Append(" [" + _organs[kv.Key].Name + " " + kv.Value + "]");
                sb.Append(";");
            }
            Debug.Log(sb.ToString());
        }

        /// <summary>
        /// -surgeo-dissect-world-bag-clips: a clip's group that holds both the specimen and tissue that stays keeps only the
        /// side most of it is on. A clip holds the particles of its slab in their shape (ClipMatch), and the bag splits the
        /// blocks (above) but not the clips: in every chole run the duct's stump went out with the bag (868 of its particles
        /// that stay 0.5 m from rest as the specimen was out, none in a block with a bagged one, w12chole), then its rest
        /// support drew it back through the abdomen: the duct in the stomach and the colon in steps 15 to 19 (about 258 of
        /// the run's 260 soft-in-static samples), the suction's shaft in it in step 16, its jumps in steps 16 and 17. The
        /// groups' sides are logged either way.
        /// </summary>
        static readonly bool BagClipsSplit = SurgeoCommandLine.Has("-surgeo-dissect-world-bag-clips");

        void BagClips()
        {
            if (_clips <= 0 || _gClipCount == null || _gClipItems == null || _gClipRef == null || _bagged == null) return;
            var cnt = new uint[ClipMax]; _gClipCount.GetData(cnt);
            var items = new int[ClipMax * ClipCap]; _gClipItems.GetData(items);
            var refs = new Vector3[ClipMax * ClipCap]; _gClipRef.GetData(refs);
            var sb = new System.Text.StringBuilder("[Surgeo] Dissect world: the clips at the bag:");
            int mixed = 0; bool changed = false;
            for (int c = 0; c < _clips && c < ClipMax; c++)
            {
                int n = (int)Math.Min(cnt[c], (uint)ClipCap), nb = 0, ns = 0, nl = 0;
                for (int k = 0; k < n; k++)
                {
                    int a = items[c * ClipCap + k];
                    if (a < 0 || a >= _nodes) continue;
                    if ((_info[a] & Loose) != 0) nl++; else if (_bagged[a]) nb++; else ns++;
                }
                sb.Append(" clip " + c + " (organ " + (n > 0 && items[c * ClipCap] >= 0 && items[c * ClipCap] < _nodes ? ((_info[items[c * ClipCap]] >> 16) & 0xFFF).ToString() : "-") + ") " + n + ": " + nb + " bagged, " + ns + " stay" + (nl > 0 ? ", " + nl + " loose" : "") + ";");
                if (nb == 0 || ns == 0) continue;
                mixed++;
                if (!BagClipsSplit) continue;
                bool keepBag = nb > ns;
                int w = 0;
                for (int k = 0; k < n; k++)
                {
                    int a = items[c * ClipCap + k];
                    bool ok = a >= 0 && a < _nodes && (_info[a] & Loose) == 0 && _bagged[a] == keepBag;
                    if (!ok) continue;
                    items[c * ClipCap + w] = a; refs[c * ClipCap + w] = refs[c * ClipCap + k]; w++;
                }
                cnt[c] = (uint)w; changed = true;
                sb.Append(" (kept its " + w + (keepBag ? " bagged" : " that stay") + ")");
            }
            sb.Append(mixed == 0 ? " none holds both the specimen and tissue that stays." : " " + mixed + " held both" + (BagClipsSplit ? "; each keeps its side." : " (-surgeo-dissect-world-bag-clips parts them)."));
            Debug.Log(sb.ToString());
            if (changed) { _gClipCount.SetData(cnt); _gClipItems.SetData(items); _gClipRef.SetData(refs); }
        }

        void BagUpkeep()
        {
            if (!_bagNew || _sweeps.Count > 0 || _cutReading) return;
            _bagNew = false; _splatEdits++;
            _bagDiagUntil = _step + 300;
            long t0 = Stopwatch.GetTimestamp();
            if (_dataMode)
            {
                // Option C: nothing pinned and no piece held by a pinned particle goes out. The riders go to one side after the last
                // pass that can bag more particles (below), in one place.
                int freed = DataBagStays(out int pinnedOut, out int heldPieces);
                // the glue still holding the specimen to what stays, counted now: the parting below lets go of it
                _glueLeftAtBag = CountGlueLeft(); _bagTorn = 0; _bagJoins = 0; _bagTornBy.Clear();
                if (_bagTarget >= 0 && _bagTarget < _organNodes.Length && _organNodes[_bagTarget] != null)
                {
                    int inBag = 0;
                    foreach (int a in _organNodes[_bagTarget]) if (_bagged[a]) inBag++;
                    if (inBag == 0) Debug.LogWarning("[Surgeo] Dissect world: the specimen is kept whole: none of '" + _organs[_bagTarget].Name + "' is in the bag (a piece of it is held by a pinned particle or by glue still on); nothing goes out.");
                }
                if (freed > 0)
                    Debug.Log("[Surgeo] Dissect world: the specimen kept " + freed + " particles of " + heldPieces + " pieces held by the patient (" + pinnedOut + " pinned) out of the bag.");
            }
            // The particles no old particle rides on (the old bodies have fewer particles than the world has of them) go with
            // their side: with most of the settled particles of their own tissue in their blocks, which a cut has parted from
            // the other side. In run dw28 some 280 such particles of the duct were neither bagged nor held, and drifted.
            // First by what the cuts left joined: the organ's particles that still share blocks are one piece, and a piece
            // goes whole with most of its marked particles when under a fifth of them are of the other side. The script
            // packs the duct's free pieces only: the part at the gall bladder's neck, tied to its rest place there, was not
            // packed, was marked as staying, was parted from the specimen and drifted 10 to 20 cm through the abdomen
            // towards its rest place (in the colon and behind the lining in steps 15 to 19, runs dw47, dw48).
            int pieces = 0, wholeToBag = 0, wholeToStay = 0;
            if (_bagWhole == null || _bagWhole.Length != _nodes) _bagWhole = new bool[_nodes];
            // Off unless -surgeo-dissect-world-bag-pieces: run dw49 with it was worse than dw48 without (in organ 244 against
            // 202, drawn jumps 369 against 279, the artery's stump flagged again).
            bool byPieces = SurgeoCommandLine.Has("-surgeo-dissect-world-bag-pieces");
            foreach (int bi in _bagSpread) if (byPieces)
            {
                _stamp++;
                var queue = new List<int>();
                foreach (int seed in _organNodes[bi])
                {
                    if (_nearStamp[seed] == _stamp || (_info[seed] & Loose) != 0) continue;
                    queue.Clear(); queue.Add(seed); _nearStamp[seed] = _stamp;
                    int nb = 0, ns = 0;
                    for (int h = 0; h < queue.Count; h++)
                    {
                        int a = queue[h];
                        if (_bagged[a]) nb++; else if (_bagStays[a]) ns++;
                        for (int sl = 0; sl < NR; sl++)
                        {
                            int r = _nodeRegA[NR * a + sl];
                            if (r < 0 || _regStamp[r] == _stamp) continue;
                            _regStamp[r] = _stamp;
                            for (int q = 0; q < 64; q++)
                            {
                                int b = _regNodesA[r * 64 + q];
                                if (b < 0 || _nearStamp[b] == _stamp || ((_info[b] >> 16) & 0xFFF) != bi || (_info[b] & Loose) != 0) continue;
                                _nearStamp[b] = _stamp; queue.Add(b);
                            }
                        }
                    }
                    pieces++;
                    if (nb + ns == 0) continue;
                    bool toBag = nb > ns;
                    if (Mathf.Min(nb, ns) * 5 > nb + ns) continue;      // both sides in it: not parted by a cut, left to the rule below
                    foreach (int a in queue)
                    {
                        if (toBag) { if (!_bagged[a]) { _bagged[a] = true; _bagCount++; wholeToBag++; } _bagStays[a] = false; }
                        else { if (_bagged[a]) { _bagged[a] = false; _bagCount--; wholeToStay++; } _bagStays[a] = true; }
                        _bagWhole[a] = true;
                    }
                }
            }
            if (byPieces) Debug.Log("[Surgeo] Dissect world: the partly bagged organs lie in " + pieces + " pieces; whole pieces took " + wholeToBag + " more particles into the bag and " + wholeToStay + " out of it.");
            int spread = 0;
            foreach (int bi in _bagSpread)
            {
                for (int pass = 0; pass < 12; pass++)
                {
                    int changed = 0;
                    foreach (int a in _organNodes[bi])
                    {
                        if (_bagged[a] || _bagStays[a] || (_info[a] & Loose) != 0) continue;
                        int nb = 0, ns = 0;
                        for (int sl = 0; sl < 8; sl++)
                        {
                            int r = _nodeRegA[NR * a + sl];
                            if (r < 0) continue;
                            for (int q = 0; q < 64; q++)
                            {
                                int b = _regNodesA[r * 64 + q];
                                if (b < 0 || ((_info[b] >> 16) & 0xFFF) != bi) continue;
                                if (_bagged[b]) nb++; else if (_bagStays[b]) ns++;
                            }
                        }
                        if (nb == 0 && ns == 0) continue;
                        if (nb > ns) { _bagged[a] = true; _bagCount++; spread++; } else _bagStays[a] = true;
                        changed++;
                    }
                    if (changed == 0) break;
                }
            }
            if (_dataMode) DataResideRidersAtBag();      // the one place the data tissues' points and splats are given a side
            // Each old particle rides only on the world's particles of its own side: one that stays lets go of the bagged
            // ones it rode on and a packed one of those that stay (one with none left rides as its nearest neighbour of its
            // side does). Riding on both, 4 particles of the stumps went out with the bag and lay 84 to 206 mm from their
            // places, in the stomach and behind the lining, for the rest of the run (run dw47).
            int resided = 0, orphaned = 0;
            foreach (int bi in _bagSpread)
            {
                if (!_bagPacked.TryGetValue(bi, out bool[] packed)) continue;
                BodyRef br = _bodies[bi];
                int count = Mathf.Min(br.Count, packed.Length);
                var orphans = new List<int>();
                var whole = new bool[count];
                for (int lp = 0; lp < count; lp++)
                {
                    int p = br.First + lp;
                    float sum = 0f; bool changed = false, any = false;
                    // its side: as packed, or with the whole piece it rides on (by weight) where the cuts parted the organ
                    float wBag = 0f, wStay = 0f, wWhole = 0f;
                    for (int q = 0; q < 8; q++)
                    {
                        int a = _embNA[8 * p + q];
                        float wq = _embWA[8 * p + q];
                        if (a < 0 || wq <= 0f) continue;
                        if (_bagged[a]) wBag += wq; else wStay += wq;
                        if (_bagWhole[a]) wWhole += wq;
                    }
                    if (wWhole > 0.5f * (wBag + wStay)) packed[lp] = wBag > wStay;
                    for (int q = 0; q < 8; q++)
                    {
                        int a = _embNA[8 * p + q];
                        if (a < 0 || _embWA[8 * p + q] <= 0f) continue;
                        any = true;
                        if (_bagged[a] != packed[lp]) { _embNA[8 * p + q] = -1; _embWA[8 * p + q] = 0f; changed = true; }
                        else sum += _embWA[8 * p + q];
                    }
                    if (!any) continue;
                    if (!changed) { whole[lp] = true; continue; }
                    resided++;
                    if (sum > 1e-4f) { for (int q = 0; q < 8; q++) _embWA[8 * p + q] /= sum; SetPointFromWeights(p); whole[lp] = true; }
                    else orphans.Add(lp);
                }
                foreach (int lp in orphans)
                {
                    int p = br.First + lp, best = -1; float bd = float.MaxValue;
                    for (int l2 = 0; l2 < count; l2++)
                    {
                        if (!whole[l2] || packed[l2] != packed[lp]) continue;
                        float d = (_ptRestA[br.First + l2] - _ptRestA[p]).sqrMagnitude;
                        if (d < bd) { bd = d; best = l2; }
                    }
                    if (best < 0) continue;
                    int p2 = br.First + best;
                    for (int q = 0; q < 8; q++) { _embNA[8 * p + q] = _embNA[8 * p2 + q]; _embWA[8 * p + q] = _embWA[8 * p2 + q]; }
                    SetPointFromWeights(p);
                    orphaned++;
                }
                if (resided > 0) _embDirty = true;
            }
            BagClips();
            foreach (var kv in _bagPacked) _bagSide[kv.Key] = kv.Value;
            _bagPacked.Clear();
            if (resided > 0) Debug.Log("[Surgeo] Dissect world: " + resided + " old particles rode on both the specimen and tissue that stays and now ride on their own side only (" + orphaned + " of them as their nearest neighbour does).");
            _bagSpread.Clear();
            _stamp++;
            _candRegions.Clear();
            for (int a = 0; a < _nodes; a++)
            {
                if (!_bagged[a] || (_info[a] & Loose) != 0) continue;
                if ((_info[a] & BagBit) == 0) { _info[a] |= BagBit; _dirtyInfo.Add(a); }
                for (int sl = 0; sl < NR; sl++)
                {
                    int r = _nodeRegA[NR * a + sl];
                    if (r < 0) continue;
                    if (_regStamp[r] != _stamp) { _regStamp[r] = _stamp; _candRegions.Add(r); }
                    for (int part = 0; part < 2; part++)
                    {
                        int alt = _regAltA[2 * r + part];
                        if (alt >= 0 && _regStamp[alt] != _stamp) { _regStamp[alt] = _stamp; _candRegions.Add(alt); }
                    }
                }
            }
            int parted = 0, letGo = 0, letGoStay = 0;
            foreach (int r in _candRegions)
            {
                int cb = 0, cn = 0, fb = 0, fn = 0;
                for (int q = 0; q < 64; q++)
                {
                    int a = _regNodesA[r * 64 + q];
                    if (a < 0) continue;
                    bool fine = (_info[a] & FineBit) != 0;
                    if (_bagged[a]) { if (fine) fb++; else cb++; } else { if (fine) fn++; else cn++; }
                }
                if (cb + fb == 0 || cn + fn == 0) continue;
                if (_dataMode && _regOn[r] != 0)
                {
                    if (BlockJoinsStay(r)) _bagJoins++;
                    if (BlockTears(r)) { _bagTorn++; AddTearOwners(r, _bagTornBy); }
                }
                // the block stays with the organ whose block it is (the world lattice's particles in it), a block of thin tissue alone with most of it
                bool keepBagged = cb + cn > 0 ? cb > cn : fb > fn;
                for (int q = 0; q < 64; q++)
                {
                    int a = _regNodesA[r * 64 + q];
                    if (a < 0 || _bagged[a] == keepBagged) continue;
                    _regNodesA[r * 64 + q] = -1; letGo++;
                    if (!_bagged[a]) letGoStay++;
                    for (int sl = 0; sl < NR; sl++) if (_nodeRegA[NR * a + sl] == r) { _nodeRegA[NR * a + sl] = -1; _dirtyNodes.Add(a); }
                }
                parted++;
                Vector3 mean = Vector3.zero; int left = 0;
                for (int q = 0; q < 64; q++) { int a = _regNodesA[r * 64 + q]; if (a >= 0) { mean += _rest[a]; left++; } }
                if (left > 0) mean /= left;
                float3x3 aqq = float3x3.zero;
                for (int q = 0; q < 64; q++)
                {
                    int a = _regNodesA[r * 64 + q]; if (a < 0) continue;
                    float3 d = _rest[a] - mean;
                    aqq += new float3x3(d * d.x, d * d.y, d * d.z);
                }
                _regRestMeanA[r] = mean; _regMassA[r] = Mathf.Max(1, left); _regInvAqqA[r] = PseudoInverse(aqq);
                _dirtyRegions.Add(r);
            }
            int gone = 0, goneStay = 0;
            for (int i = 0; i < _dirtyNodes.Count; i++)
            {
                int a = _dirtyNodes[i];
                if ((_info[a] & Loose) != 0) continue;
                bool any = false;
                for (int sl = 0; sl < NR && !any; sl++) any = _nodeRegA[NR * a + sl] >= 0;
                if (!any) { _info[a] |= Loose; _dirtyInfo.Add(a); _cutLoose++; gone++; if (!_bagged[a]) goneStay++; }
            }
            // what stays of the bodies, and what still holds it
            var sb = new System.Text.StringBuilder();
            for (int o = 0; o < _bodies.Count && o < _organNodes.Length; o++)
            {
                if (_organNodes[o] == null) continue;
                int stay = 0, own = 0, other = 0, none = 0;
                foreach (int a in _organNodes[o])
                {
                    if (_bagged[a] || (_info[a] & Loose) != 0) continue;
                    stay++;
                    bool o1 = false, o2 = false;
                    for (int sl = 0; sl < NR; sl++) { if (_nodeRegA[NR * a + sl] < 0) continue; if (sl < 8) o1 = true; else o2 = true; }
                    if (o2) other++; else if (o1) own++; else none++;
                }
                if (stay > 0) sb.Append(" '" + _organs[o].Name + "' " + stay + " stay (" + other + " in blocks of the organ they lie on, " + own + " in their own blocks only)");
            }
            FlushCut();
            if (_dataMode && _embDirty) UploadPoints();      // the re-sided riders reach the GPU this step
            JoinsReport("after bagging");
            if (_dataMode) DataComputeGone();
            if (_dataMode && _bagPouch != null)
            {
                int slot = -1;
                for (int k = 0; k < HoldCount && slot < 0; k++) if (!_holdSlots[k].On) slot = k;
                if (slot >= 0)
                {
                    _holdSlots[slot] = new HoldSlot { Owner = _bagOwner, Follow = _bagPouch, On = true, Pos = _bagPouch.position, Rot = _bagPouch.rotation };
                    _bagSlot = slot; _bagSlotFollow = _bagPouch;
                    _holdReqs.Add(new HoldReq { Slot = slot, Organ = -2, At = _bagPouch.position, Reach = 100f });
                    Debug.Log("[Surgeo] Dissect world: hold " + slot + " (owner " + _bagOwner + ", " + _bagPouch.name + ") takes the bagged specimen.");
                }
                else Debug.LogWarning("[Surgeo] Dissect world: all holds taken; the bagged specimen is not held by the pouch.");
                _bagPouch = null;
            }
            Debug.Log("[Surgeo] Dissect world: the specimen bagged at step " + _step + ": " + _bagCount + " particles (" + spread + " taken with their side); " + parted + " blocks held both it and tissue that stays and let go of " + letGo + " particles (" + letGoStay + " that stay), " + gone + " left in no block and taken away (" + goneStay + " that stay);" + sb + " in " + ((Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency).ToString("0.0") + " ms.");
            if (_dataMode) SpecimenCheck();
        }

        // ------------------------------------------------------------------ the old body's state, from the GPU

        void ApplyReadback()
        {
            if (!_built || _pending.Count == 0) return;
            long t0 = Stopwatch.GetTimestamp();
            int use = -1;
            for (int i = 0; i < _pending.Count; i++)
            {
                Pending p = _pending[i];
                if (!p.Stats.done) continue;
                if (p.HasOut && !p.Out.done) continue;
                use = i;
            }
            if (use < 0) { _lagSum += _step - _applied; return; }
            for (int i = 0; i <= use; i++)
            {
                Pending p = _pending[i];
                if (p.Stats.done && !p.Stats.hasError)
                {
                    NativeArray<uint> s = p.Stats.GetData<uint>();
                    if (s.Length >= 6)
                    {
                        for (int k = 0; k < 4; k++) _pairSum[k] += s[k];
                        _pairsEver += s[1];
                        if (s[4] > _deepest) _deepest = s[4];
                        if (s[4] > _deepestEver) _deepestEver = s[4];
                        _overfull += s[5];
                        if (s.Length >= 8) { if (s[6] > _farStatic) _farStatic = s[6]; if (s[7] > _farBody) _farBody = s[7]; }
                        if (s.Length >= 12) { if (s[8] > _nan) _nan = s[8]; _pushA += s[9]; _pushB += s[10]; SolidCount(s[11]); }
                        if (s.Length >= 15) LetGoApply(s[12], s[13], s[14]);
                        _statSteps++;
                    }
                }
            }
            Pending last = _pending[use];
            _pending.RemoveRange(0, use + 1);
            _applied = last.Step;
            _lagSum += _step - _applied;
            if (!_dataMode && (_body == null || _body.State == null || !_body.isActiveAndEnabled)) return;
            bool has = last.HasOut && last.Out.done && !last.Out.hasError;
            if (!has) return;
            NativeArray<float3> data = last.Out.GetData<float3>();
            int P = _points;
            if (data.Length < 2 * P) return;
            _readbacksEver++;   // a readback actually written (done, no error, full length)
            float dt = _dt;
            foreach (BodyRef br in _bodies)
            {
                if (br.Data != null)
                {
                    // a data tissue's points: where its rest mesh's vertices are now (world)
                    Vector3[] cur = br.Data.Current;
                    int pc = Mathf.Min(br.Count, cur.Length);
                    for (int lp = 0; lp < pc; lp++)
                    {
                        float3 xw = data[br.First + lp];
                        if (!math.all(math.isfinite(xw)) || math.lengthsq(xw) < 1e-10f || math.lengthsq(xw - (float3)_box.center) > 9f) continue;
                        cur[lp] = new Vector3(xw.x, xw.y, xw.z);
                    }
                    br.Data.Read = true;
                    br.Data.ReadSerial++;   // this readback wrote its points
                    br.Data.ReadStep = last.Step;   // the physics step its data is from
                    continue;
                }
                if (br.Body == null || br.Body.State == null || !br.Body.isActiveAndEnabled) continue;
                SoftBodyState st = br.Body.State;
                int pb = Mathf.Min(br.Count, st.ParticleCount);
                Matrix4x4 w2s = br.Body.WorldToSim;
                for (int lp = 0; lp < pb; lp++)
                {
                    if (st.InvMass[lp] <= 0f) continue;
                    float3 xw = data[br.First + lp], vw = data[P + br.First + lp];
                    if (!math.all(math.isfinite(xw))) continue;
                    // one the solver has no place for yet (made by a cut or newly fixed, its weights not yet with the solver) comes
                    // back as the world's origin: it stays where the old body has it (run dw33: cut and clipped tissue drawn 1.16 m
                    // off, at the origin, for a few frames at each cut and clip)
                    if (math.lengthsq(xw) < 1e-10f) continue;
                    // one thrown far off stays where the old body last had it: with particles kilometres away the old body's own
                    // upkeep never came back (run dw15 hung at the end of the operation)
                    if (math.lengthsq(xw - (float3)_box.center) > 9f) continue;
                    Vector3 x = w2s.MultiplyPoint3x4(xw), v = w2s.MultiplyVector(vw);
                    st.Positions[lp] = new Vec3(x.x, x.y, x.z);
                    st.Velocities[lp] = new Vec3(v.x, v.y, v.z);
                    st.PrevPositions[lp] = new Vec3(x.x - v.x * dt, x.y - v.y * dt, x.z - v.z * dt);
                }
                st.StepCount++;
                br.Body.NotifyPositionsMoved();
                br.Body.Renderer?.Apply(st);
            }
            _applyMs += (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        }
    }
}
