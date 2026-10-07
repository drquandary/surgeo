using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// The laparoscopy scene's state and the scope's views: the abdomen flat or filled with gas, the table tilted for the
    /// operation or level (the organs that slide with it), and preset laparoscope positions (the scope through the umbilical port, aimed with its 30 degree view at a
    /// target). Points are in the patient root's local space (the catalog frame: X left, Y up, Z posterior).
    /// Command line: -surgeo-lap-state flat|insufflated|ready (ready: gas in and the table tilted), -surgeo-scope N (start
    /// in the scope picture at preset N, 1 based), -surgeo-lap-shots folder (a set of pictures for checks: the room view
    /// with the abdomen flat and full, every scope preset before and after the tilt; then quit). F5 to F7 jump
    /// to the scope presets.
    /// </summary>
    [AddComponentMenu("Surgeo/Demo/Laparoscopy Director")]
    public sealed class LapDirector : MonoBehaviour
    {
        public Transform Patient;
        public Endoscope Endoscope;
        [Tooltip("The laparoscope: its lens (Endoscope.Tip) at the tip of the shaft along its forward axis, the light post up.")]
        public Transform Scope;
        [Tooltip("The abdominal wall rising with the gas (0 flat, 1 full).")]
        public MeshBlend Insufflation;
        [Tooltip("The organs that slide when the table is tilted for the operation (0 level, 1 tilted).")]
        public MeshBlend TableTilt;
        [Tooltip("Other organ moves of the operation (a lifted liver), by their labels.")]
        public MeshBlend[] Moves = Array.Empty<MeshBlend>();
        [Tooltip("The camera port's skin point on the gas filled abdomen (patient root space).")]
        public Vector3 CameraPortSite;
        [Tooltip("Depth of the port's pivot under the skin (m): the middle of the abdominal wall.")]
        public float PivotDepth = 0.015f;

        [Serializable]
        public struct ScopeShot
        {
            public string Name;
            public Vector3 Target;
            [Tooltip("Lens to target (m).")]
            public float Distance;
        }

        public ScopeShot[] Shots = Array.Empty<ScopeShot>();
        [Tooltip("Where the scope lies when it is not in use (world), when set.")]
        public bool HasScopeRest;
        public Vector3 ScopeRestPosition;
        public Quaternion ScopeRestRotation = Quaternion.identity;
        public int CurrentShot { get; private set; } = -1;

        void Start()
        {
            if (Give == null) Give = FindAnyObjectByType<OrganGive>();
            if (SurgeoCommandLine.Has("-surgeo-lap-no-sight-give")) { Give = null; Debug.Log("[Surgeo] Lap director: organs that hide the target stay (-surgeo-lap-no-sight-give)."); }
            string state = SurgeoCommandLine.Value("-surgeo-lap-state");
            if (state == "insufflated" || state == "ready") { if (Insufflation != null) Insufflation.SetWeight(1f); }
            if (state == "ready") { if (TableTilt != null) TableTilt.SetWeight(1f); }
            string shots = SurgeoCommandLine.RawValue("-surgeo-lap-shots");
            if (!string.IsNullOrEmpty(shots)) { StartCoroutine(Gallery(shots)); return; }
            string s = SurgeoCommandLine.Value("-surgeo-scope");
            if (s != null && int.TryParse(s, out int n) && n >= 1)
            {
                ShowShot(n - 1);
                if (Endoscope != null) Endoscope.EnterScope();
            }
            else ParkScope();
        }

        float _insW = -1f, _slideW = -1f, _movesW = -1f;

        float _sum = float.NaN, _sumChanged;

        /// <summary>
        /// The wall or the organs moved since the clearance field was made: it is made again once they have stopped
        /// moving for a moment (not on every step of a tilt or a lift).
        /// </summary>
        void CheckBlends()
        {
            if (Clearance == null) return;
            float iw = Insufflation != null ? Insufflation.Weight : 0f, sw = TableTilt != null ? TableTilt.Weight : 0f, mw = 0f;
            foreach (MeshBlend m in Moves) if (m != null) mw += m.Weight * (1f + Array.IndexOf(Moves, m));
            float sum = iw + 3.1f * sw + 7.3f * mw;
            if (float.IsNaN(_sum) || Mathf.Abs(sum - _sum) > 1e-4f) { _sum = sum; _sumChanged = Time.realtimeSinceStartup; }
            bool settled = Time.realtimeSinceStartup - _sumChanged > 0.3f;
            if (settled && (Mathf.Abs(iw - _insW) > 0.01f || Mathf.Abs(sw - _slideW) > 0.01f || Mathf.Abs(mw - _movesW) > 0.01f))
            {
                Clearance.Invalidate();
                _hasPose = false;
                _insW = iw; _slideW = sw; _movesW = mw;
            }
        }

        void Update()
        {
            CheckBlends();
            int k = SurgeoInput.KeyDown(SurgeoKey.F5) ? 0 : SurgeoInput.KeyDown(SurgeoKey.F6) ? 1 : SurgeoInput.KeyDown(SurgeoKey.F7) ? 2 : -1;
            if (k >= 0)
            {
                ShowShot(k);
                if (Endoscope != null && !Endoscope.InScope) Endoscope.EnterScope();
            }
        }

        IEnumerator Gallery(string folder)
        {
            Directory.CreateDirectory(folder);
            yield return new WaitForSeconds(3f);
            int count = 0;
            IEnumerator Shot(string name)
            {
                // Let the temporal anti aliasing and the exposure settle.
                for (int i = 0; i < 45; i++) yield return null;
                yield return new WaitForEndOfFrame();
                string path = Path.Combine(folder, (++count).ToString("00") + "_" + name + ".png");
                ScreenCapture.CaptureScreenshot(path);
                Debug.Log("Surgeo: lap shot " + path);
                for (int i = 0; i < 5; i++) yield return null;
            }
            DesktopViewController orbit = Endoscope != null ? Endoscope.Orbit : null;
            ParkScope();
            if (Insufflation != null) Insufflation.SetWeight(0f);
            if (TableTilt != null) TableTilt.SetWeight(0f);
            if (orbit != null) orbit.SetView(4);
            yield return Shot("room_side_flat");
            if (orbit != null) orbit.SetView(0);
            yield return Shot("room_surgeon_flat");
            if (Insufflation != null) Insufflation.SetWeight(1f);
            if (orbit != null) orbit.SetView(4);
            yield return Shot("room_side_insufflated");
            if (orbit != null) orbit.SetView(0);
            yield return Shot("room_surgeon_insufflated");
            ShowShot(0);
            if (Endoscope != null) Endoscope.EnterScope();
            yield return Shot("scope_1_before_slide");
            if (TableTilt != null) TableTilt.SetWeight(1f);
            for (int k = 0; k < Shots.Length; k++)
            {
                ShowShot(k);
                yield return Shot("scope_" + (k + 1) + "_" + Shots[k].Name.Replace(' ', '_').ToLowerInvariant());
            }
            if (Endoscope != null) Endoscope.ExitScope();
            Debug.Log("Surgeo: lap shots done (" + count + " pictures in " + folder + ").");
            Application.Quit();
        }

        Vector3 W(Vector3 local) => Patient != null ? Patient.TransformPoint(local) : local;
        Vector3 Anterior => Patient != null ? Patient.TransformDirection(new Vector3(0f, 0f, -1f)) : Vector3.up;

        /// <summary>The port's pivot (world): the skin point moved into the wall towards the middle of the abdomen.</summary>
        /// <summary>An organ move by its label (null when there is none).</summary>
        public MeshBlend Move(string label)
        {
            foreach (MeshBlend m in Moves) if (m != null && m.Label == label) return m;
            return null;
        }

        public Vector3 Pivot(Vector3 portLocal)
        {
            Vector3 inward = (new Vector3(0f, portLocal.y, -0.10f) - portLocal).normalized;
            return W(portLocal + inward * PivotDepth);
        }

        /// <summary>Puts the scope through the umbilical port, its view on the preset shot.</summary>
        public void ShowShot(int index)
        {
            if (Shots == null || Shots.Length == 0) return;
            index = Mathf.Clamp(index, 0, Shots.Length - 1);
            CurrentShot = index;
            ScopeShot shot = Shots[index];
            ResetPose();
            AimScope(Pivot(CameraPortSite), W(shot.Target), shot.Distance);
            string pose = "";
            if (Patient != null && Endoscope != null && Endoscope.Tip != null)
            {
                Vector3 lens = Patient.InverseTransformPoint(Endoscope.Tip.position);
                pose = "; lens at (" + lens.x.ToString("F4") + ", " + lens.y.ToString("F4") + ", " + lens.z.ToString("F4") + ") looking at (" + shot.Target.x.ToString("F4") + ", " + shot.Target.y.ToString("F4") + ", " + shot.Target.z.ToString("F4") + "), catalog";
            }
            Debug.Log("Surgeo: scope view " + (index + 1) + " '" + shot.Name + "', lens " + (LastLensClearance >= 0f ? (LastLensClearance * 1000f).ToString("F0") + " mm from the tissue" : "clearance not checked") + pose + ".");
        }

        [Tooltip("The scope's shaft stays within this angle (degrees) of the port's inward direction: it can lie under the domed wall to look up at a port site, not along it.")]
        public float MaxShaftAngle = 70f;
        [Tooltip("How far the lens goes past the pivot (m): at least past the wall, at most most of the shaft.")]
        public float MinInside = 0.035f, MaxInside = 0.2f;
        [Tooltip("The lens stays at least this deep (m) past the pivot along the port's inward direction: in the cavity, never in the wall (the clearance field knows only the lining and the organs, so a lens inside the wall looked clear).")]
        public float MinDepth = 0.025f;

        /// <summary>The least the lens goes in along a shaft direction to be MinDepth deep (and MinInside along the shaft).</summary>
        float MinInsideFor(Vector3 shaft, Vector3 inward) => Mathf.Max(MinInside, MinDepth / Mathf.Max(0.15f, Vector3.Dot(shaft, inward)));

        /// <summary>The port's inward direction (world): from the skin point towards the middle of the abdomen at its height.</summary>
        public Vector3 Inward(Vector3 portLocal)
        {
            Vector3 inward = (new Vector3(0f, portLocal.y, -0.10f) - portLocal).normalized;
            return Patient != null ? Patient.TransformDirection(inward) : inward;
        }

        /// <summary>
        /// Places the scope (through the umbilical port's pivot) to look at the target from about distance: the shaft
        /// points a little above the target (the 30 degree view turns down away from the light post), kept within
        /// MaxShaftAngle of the port's inward direction and with the lens MinInside to MaxInside past the pivot; the light
        /// post turns so that the view turns towards the target (the target is in the middle of the picture when the
        /// shaft could point where it wanted, near it otherwise). The camera head keeps the horizon (Endoscope).
        /// </summary>
        public void AimScope(Vector3 pivot, Vector3 target, float distance)
        {
            long cost = FrameCost.Begin();
            Aim(pivot, target, distance);
            FrameCost.End("AimScope", cost);
        }

        void Aim(Vector3 pivot, Vector3 target, float distance)
        {
            if (Scope == null || Endoscope == null || Endoscope.Tip == null) return;
            float angle = Endoscope.ViewAngle * Mathf.Deg2Rad;
            Vector3 inward = Inward(CameraPortSite);
            Vector3 v0 = (target - pivot).normalized;
            Vector3 up0 = Vector3.ProjectOnPlane(Anterior, v0);
            up0 = up0.sqrMagnitude > 1e-8f ? up0.normalized : Vector3.ProjectOnPlane(Vector3.up, v0).normalized;
            Vector3 shaft = (v0 * Mathf.Cos(angle) + up0 * Mathf.Sin(angle)).normalized;
            // A target out at the side of the cone (the front wall round a port, a far corner): the shaft turns towards
            // the port's inward direction instead and the oblique view looks out from it, as the assistant turns the
            // light post to look up at the wall.
            if (Vector3.Angle(shaft, inward) > MaxShaftAngle)
            {
                Vector3 toward = Vector3.ProjectOnPlane(inward, v0);
                if (toward.sqrMagnitude > 1e-6f) shaft = (v0 * Mathf.Cos(angle) + toward.normalized * Mathf.Sin(angle)).normalized;
            }
            float off = Vector3.Angle(shaft, inward);
            if (off > MaxShaftAngle) shaft = Vector3.Slerp(inward, shaft, MaxShaftAngle / off).normalized;
            float inside = Mathf.Clamp(Vector3.Dot(target - pivot, shaft) - distance * 0.9f, MinInsideFor(shaft, inward), MaxInside);
            Vector3 lens = pivot + shaft * inside;
            if (Clearance != null)
            {
                CheckBlends();
                // The last clear pose holds while the target and the pivot stay put (or for a quarter of a second while
                // they move), so the search does not run every frame and the picture does not flick between poses.
                bool same = _hasPose && (target - _poseTarget).sqrMagnitude < 0.003f * 0.003f && (pivot - _posePivot).sqrMagnitude < 0.002f * 0.002f;
                bool fresh = _hasPose && Time.unscaledTime - _poseTime < 0.25f;
                // A pose the search could not make clear (the best it found) holds on the same terms, measured against
                // the clearance it had: else the search, which is not cheap, would run on every frame.
                float keep = Mathf.Min(0.6f * LensClearance, 0.8f * _poseClear);
                if ((same || fresh) && Clearance.Distance(pivot + _poseShaft * _poseInside, LensClearance) >= keep)
                {
                    shaft = _poseShaft; inside = _poseInside; lens = pivot + shaft * inside;
                }
                else
                {
                    // near: the last third of the line of sight (at least 20 mm) is the target's own surroundings (the
                    // fold, the duct, the peritoneum behind them); a loop of bowel farther out hides the target.
                    ClearPose(pivot, target, inward, distance, Mathf.Max(0.02f, distance * 0.35f), ref shaft, ref lens, ref inside);
                    _hasPose = true; _poseTarget = target; _posePivot = pivot; _poseShaft = shaft; _poseInside = inside; _poseTime = Time.unscaledTime;
                    _poseClear = Clearance.Distance(lens, LensClearance);
                }
            }
            // The camera assistant moves the scope smoothly from pose to pose: a new pose from the search is not a jump
            // (it blurred the picture); a preset view (ResetPose) goes there at once.
            if (PoseSmoothing > 0f && _applied && !_snap && Application.isPlaying)
            {
                float k = 1f - Mathf.Exp(-Time.deltaTime * PoseSmoothing);
                shaft = Vector3.Slerp(_appliedShaft, shaft, k).normalized;
                inside = Mathf.Lerp(_appliedInside, inside, k);
                lens = pivot + shaft * inside;
            }
            _applied = true; _snap = false; _appliedShaft = shaft; _appliedInside = inside;
            LastLensClearance = Clearance != null ? Clearance.Distance(lens, 0.03f) : -1f;
            // The lens is in the gas: the cavity the instruments keep to is the region round it.
            if (Clearance != null && LastLensClearance >= 0.004f) Clearance.SeedGas(lens);
            // An organ that still hides the target from the lens (a loop of bowel between them: no pose cleared it) is
            // put aside off the line of sight, as the team would hold it aside with an instrument; the target's own
            // surroundings (the last 15 %, at least 1 cm) stay. With the pose search's last third left out, the loops
            // that lay next to the appendix's base were never put aside and hid the work in the last steps.
            if (Give != null && Clearance != null && Clearance.GasKnown)
            {
                float near = Mathf.Max(0.01f, Vector3.Distance(lens, target) * 0.15f);
                if (Clearance.BlockedAt(lens, target, SightMargin, near, false) >= 0f) Give.SetSight(lens, target - (target - lens).normalized * near, SightRadius);
                else Give.ClearSight();
            }
            Vector3 view = (target - lens).normalized;
            Vector3 perp = view - shaft * Vector3.Dot(view, shaft);
            Vector3 post = perp.sqrMagnitude > 1e-6f ? -perp.normalized : Vector3.ProjectOnPlane(Anterior, shaft).normalized;
            Quaternion rot = Quaternion.LookRotation(shaft, post);
            Scope.SetPositionAndRotation(lens - rot * Endoscope.Tip.localPosition, rot);
        }

        [Tooltip("Optional: keeps the lens clear of the tissue and its view of the target open (ScopeClearance).")]
        public ScopeClearance Clearance;
        [Tooltip("The lens stays at least this far (m) from every tissue surface.")]
        public float LensClearance = 0.015f;
        [Tooltip("The line from the lens to the target keeps this far (m) from the tissue, except near the target.")]
        public float SightMargin = 0.003f;
        [Tooltip("Organs that hide the target are put this far (m) off the line of sight (OrganGive).")]
        public float SightRadius = 0.006f;
        /// <summary>The organs that give way (to the instruments and to the line of sight); found at start.</summary>
        public OrganGive Give;
        bool _hasPose;
        Vector3 _poseTarget, _posePivot, _poseShaft;
        float _poseInside, _poseTime, _poseClear;

        /// <summary>Forgets the last clear pose (the next AimScope searches again and goes there at once).</summary>
        public void ResetPose() { _hasPose = false; _snap = true; }

        [Tooltip("How fast (1/s) the scope moves to a new pose (0: at once).")]
        public float PoseSmoothing = 3f;
        bool _applied, _snap;
        Vector3 _appliedShaft;
        float _appliedInside;

        /// <summary>The lens's distance (m) from the nearest tissue after the last AimScope (-1 without Clearance).</summary>
        public float LastLensClearance { get; private set; } = -1f;

        /// <summary>
        /// The pose's lens too near the tissue, its view of the target blocked or far from the wanted distance: of the
        /// clear poses, the one with the lens nearest the wanted distance from the target. The
        /// light post may turn the 30 degree view any way round the shaft, so the shaft may lie on any side of the line
        /// to the target (above it first, as the assistant holds it, then at the sides, then below), at the full 30
        /// degrees and then nearer the line (two thirds, one third: the target off the middle of the picture); each of
        /// those is tried turned back towards the port's inward direction (to 40 % of its tilt) and with the lens drawn
        /// back towards the pivot (the deepest clear lens on each shaft counts). None clear: the pose that sees the target with the lens the
        /// farthest from the tissue, else the lens the farthest from the tissue.
        /// </summary>
        void ClearPose(Vector3 pivot, Vector3 target, Vector3 inward, float distance, float near, ref Vector3 shaft, ref Vector3 lens, ref float inside)
        {
            // near: the last part of the line of sight, where the target's own surface is (the organ looked at).
            // The line of sight is kept clear of the static surfaces (organs, the lining); the soft bodies round the
            // target are what the work is on, so the camera may come close past them.
            bool Sees(Vector3 l) => Clearance.Sees(l, target, SightMargin, near, false);
            if (Clearance.Distance(lens, LensClearance) >= LensClearance && Sees(lens) && Mathf.Abs(Vector3.Distance(lens, target) - distance) < 0.02f) return;
            Vector3 bestShaft = shaft, bestLens = lens;
            float bestInside = inside, bestClear = Clearance.Distance(lens, LensClearance);
            // A pose that sees the target counts as such for the fallback only with the lens at least half the
            // clearance from the tissue.
            bool bestSees = bestClear >= 0.5f * LensClearance && Sees(lens);
            float angle = Endoscope != null ? Endoscope.ViewAngle * Mathf.Deg2Rad : 0.52f;
            Vector3 v0 = (target - pivot).normalized;
            Vector3 up = Vector3.ProjectOnPlane(shaft - v0 * Vector3.Dot(shaft, v0), v0);
            if (up.sqrMagnitude < 1e-8f) up = Vector3.ProjectOnPlane(Anterior, v0);
            up.Normalize();
            Vector3 side = Vector3.Cross(v0, up).normalized;
            // Round the line to the target: above, the two upper diagonals, the sides, the lower diagonals, below.
            float[] turns = { 0f, 45f, -45f, 90f, -90f, 135f, -135f, 180f };
            bool found = false;
            float okMiss = float.MaxValue, okInside = inside;
            Vector3 okShaft = shaft, okLens = lens;
            float[] tilts = { 1f, 0.8f, 0.6f, 0.4f };
            // The full oblique first (the target in the middle of the picture); then the shaft nearer the line to the
            // target (the lens nearer that line when it comes close; the target off the middle of the picture by the
            // rest of the 30 degrees, still well inside it).
            foreach (float share in new[] { 1f, 0.66f, 0.33f })
            foreach (float turn in turns)
            {
                float t = turn * Mathf.Deg2Rad;
                Vector3 r = up * Mathf.Cos(t) + side * Mathf.Sin(t);
                Vector3 sh0 = (v0 * Mathf.Cos(angle * share) + r * Mathf.Sin(angle * share)).normalized;
                float off = Vector3.Angle(sh0, inward);
                if (off > MaxShaftAngle) sh0 = Vector3.Slerp(inward, sh0, MaxShaftAngle / off).normalized;
                foreach (float a in tilts)
                {
                    Vector3 sh = Vector3.Slerp(inward, sh0, a).normalized;
                    float least = MinInsideFor(sh, inward);
                    float ideal = Mathf.Clamp(Vector3.Dot(target - pivot, sh) - distance * 0.9f, least, MaxInside);
                    for (float ins = ideal; ins >= least - 1e-4f; ins -= 0.015f)
                    {
                        Vector3 l = pivot + sh * ins;
                        // Clearance up to LensClearance only (the soft bodies' grid is searched that far: cheap), and
                        // the line of sight only for a lens far enough from the tissue to be of use.
                        float c = Clearance.Distance(l, LensClearance);
                        bool usable = c >= 0.5f * LensClearance && Sees(l);
                        if (c >= LensClearance && usable)
                        {
                            // Clear: the one nearest the wanted distance from the target wins (a shallow pose on the
                            // first shaft tried is not the best); one within 10 mm of it ends the search.
                            float miss = Mathf.Abs(Vector3.Distance(l, target) - distance);
                            if (miss < okMiss) { okMiss = miss; okShaft = sh; okLens = l; okInside = ins; found = true; }
                            if (miss < 0.01f) { shaft = okShaft; lens = okLens; inside = okInside; return; }
                            break;
                        }
                        if ((usable && !bestSees) || (usable == bestSees && c > bestClear)) { bestSees = usable; bestClear = c; bestShaft = sh; bestLens = l; bestInside = ins; }
                    }
                }
            }
            if (found) { shaft = okShaft; lens = okLens; inside = okInside; return; }
            shaft = bestShaft; lens = bestLens; inside = bestInside;
            // No clear pose: say why (at most every 2 s), in the catalog frame, to look at offline.
            if (Patient != null && Time.unscaledTime - _lastPoseLog > 2f)
            {
                _lastPoseLog = Time.unscaledTime;
                float blocked = Clearance.BlockedAt(lens, target, SightMargin, near, false);
                Vector3 tl = Patient.InverseTransformPoint(target), ll = Patient.InverseTransformPoint(lens);
                string at = blocked >= 0f ? "blocked " + (blocked * 1000f).ToString("0") + " mm from the lens at " + Patient.InverseTransformPoint(lens + (target - lens).normalized * blocked).ToString("F4") : "open";
                Debug.Log("[Surgeo] Scope: no clear pose for " + tl.ToString("F4") + " at " + (distance * 1000f).ToString("0") + " mm; lens at " + ll.ToString("F4") + ", " + (Clearance.Distance(lens, 0.03f) * 1000f).ToString("0") + " mm from the tissue, sight " + at + " (catalog).");
            }
        }

        float _lastPoseLog = -10f;

        /// <summary>The scope outside, above the umbilical port, ready to go in.</summary>
        public void ParkScope()
        {
            if (Scope == null || Endoscope == null || Endoscope.Tip == null) return;
            if (HasScopeRest) { Scope.SetPositionAndRotation(ScopeRestPosition, ScopeRestRotation); return; }
            Vector3 port = W(CameraPortSite);
            Vector3 axis = (Pivot(CameraPortSite) - port).normalized;
            Quaternion rot = Quaternion.LookRotation(axis, Vector3.ProjectOnPlane(Patient != null ? Patient.TransformDirection(Vector3.up) : Vector3.forward, axis).normalized);
            Scope.SetPositionAndRotation(port - axis * 0.05f - rot * Endoscope.Tip.localPosition, rot);
        }
    }
}
