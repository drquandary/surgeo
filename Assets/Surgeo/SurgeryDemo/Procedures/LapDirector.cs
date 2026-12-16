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
            if (DissectWorld.ScopeFree) DissectWorld.ExtraClearance = p => Clearance != null ? Clearance.Distance(p, 0.03f) : 1f;      // the static anatomy's field, for the world's lens check too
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
        // -surgeo-world-readback-wait: the scope pose's timers on game time (the pose moves the lens, and the world's SetSight pushes
        // particles off its line); off, each keeps the clock it always read
        static float BlendClock => DissectWorld.ReadbackWait ? Time.time : Time.realtimeSinceStartup;
        // In-process replay keeps the settled pose and its relative cache ages. Do not reuse
        // an occupancy task from the trial that just ended, even if its version happens to match.
        internal Action CaptureReplayView()
        {
            if (_worldTask != null) { _world = _worldTask.GetAwaiter().GetResult(); _worldTask = null; }
            var grid = (_world, _worldVersion, _worldTaskVersion);
            var pose = (_hasPose, _poseTarget, _posePivot, _poseShaft, _poseInside, _poseClear);
            var motion = (_applied, _snap, _appliedRot, _appliedShaft, _appliedInside, LastLensClearance);
            var axis = (_bapFloor, _bapTarget, _bapShaft, _bapInside, _bapAxis, _bapOk);
            var view = (_floorNow, _needFront, _agTarget, _agShaft, _strictView, _lastViewWon);
            var hold = (_forceOn, _forceLens, _worldHeld, _worldHeldTarget);
            float age = PoseClock - _poseTime, lastAxis = PoseClock - _bapT;
            float open = _worldOpenSince, blocked = _blockedSince, clock = Time.time;
            int frames = _agUntil - Time.frameCount;
            return () =>
            {
                if (_worldTask != null) { _worldTask.GetAwaiter().GetResult(); _worldTask = null; }
                (_world, _worldVersion, _worldTaskVersion) = grid;
                (_hasPose, _poseTarget, _posePivot, _poseShaft, _poseInside, _poseClear) = pose;
                (_applied, _snap, _appliedRot, _appliedShaft, _appliedInside, LastLensClearance) = motion;
                (_bapFloor, _bapTarget, _bapShaft, _bapInside, _bapAxis, _bapOk) = axis;
                (_floorNow, _needFront, _agTarget, _agShaft, _strictView, _lastViewWon) = view;
                (_forceOn, _forceLens, _worldHeld, _worldHeldTarget) = hold;
                _poseTime = PoseClock - age; _bapT = PoseClock - lastAxis;
                _agUntil = Time.frameCount + frames;
                _worldOpenSince = open < 0f ? open : open + (Time.time - clock);
                _blockedSince = blocked < 0f ? blocked : blocked + (Time.time - clock);
            };
        }

        static float PoseClock => DissectWorld.ReadbackWait ? Time.time : Time.unscaledTime;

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
            if (float.IsNaN(_sum) || Mathf.Abs(sum - _sum) > 1e-4f) { _sum = sum; _sumChanged = BlendClock; }
            bool settled = BlendClock - _sumChanged > 0.3f;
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
            // -surgeo-scope-clip-view 2: the lens held where ClipViewPose put it (no pose search)
            if (_forceOn) { Vector3 fd = _forceLens - pivot; float fl = fd.magnitude; if (fl > 1e-4f) { shaft = fd / fl; inside = fl; lens = _forceLens; } }
            RefreshWorld();
            if (Clearance != null && !_forceOn)
            {
                CheckBlends();
                // The last clear pose holds while the target and the pivot stay put (or for a quarter of a second while
                // they move), so the search does not run every frame and the picture does not flick between poses.
                bool same = _hasPose && (target - _poseTarget).sqrMagnitude < 0.003f * 0.003f && (pivot - _posePivot).sqrMagnitude < 0.002f * 0.002f;
                bool fresh = _hasPose && PoseClock - _poseTime < 0.25f;
                // A pose the search could not make clear (the best it found) holds on the same terms, measured against
                // the clearance it had: else the search, which is not cheap, would run on every frame.
                float keep = Mathf.Min(0.6f * LensClearance, 0.8f * _poseClear);
                // Particle tissue come between the held pose and the target: searched again, at most once a second.
                bool hidden = _hasPose && PoseClock - _poseTime > 1f && WorldBlockedAt(pivot + _poseShaft * _poseInside, target, Mathf.Max(0.02f, distance * 0.35f)) >= 0f;
                // -surgeo-scope-clear-view 1: an instrument's shaft has come between the held pose's lens and the target: searched again, at most twice a second
                if (ClearView && !hidden && _hasPose && PoseClock - _poseTime > 0.5f && (!ToolsClearOfSight(pivot + _poseShaft * _poseInside, target) || (_lastViewWon == 1 && !TissueClear(pivot + _poseShaft * _poseInside, target)))) hidden = true;
                if ((same || fresh) && !hidden && LensDistance(pivot + _poseShaft * _poseInside, LensClearance) >= keep)
                {
                    shaft = _poseShaft; inside = _poseInside; lens = pivot + shaft * inside;
                }
                else
                {
                    // near: the last third of the line of sight (at least 20 mm) is the target's own surroundings (the
                    // fold, the duct, the peritoneum behind them); a loop of bowel farther out hides the target.
                    ClearPose(pivot, target, inward, distance, Mathf.Max(0.02f, distance * 0.35f), ref shaft, ref lens, ref inside);
                    _hasPose = true; _poseTarget = target; _posePivot = pivot; _poseShaft = shaft; _poseInside = inside; _poseTime = PoseClock;
                    _poseClear = LensDistance(lens, LensClearance);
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
            // The scope is a rigid rod in a hand: its turn (its roll about the shaft too: the light post) and its slide
            // through the port are limited in speed. The picture had jumped 20 to 80 px in one frame and gone there and
            // back between two poses (run dw50: the light post follows the side the target lies off the shaft, and
            // flipped when the smoothed shaft passed the line to the target; a new pose's roll was applied at once).
            {
                Vector3 view0 = (target - lens).normalized;
                Vector3 perp0 = view0 - shaft * Vector3.Dot(view0, shaft);
                // Nearly along the shaft the side is not defined: the post stays where it was.
                Vector3 post0 = perp0.sqrMagnitude > 0.09f * 0.09f || !_applied ? (perp0.sqrMagnitude > 1e-6f ? -perp0.normalized : Vector3.ProjectOnPlane(Anterior, shaft).normalized)
                                                                    : Vector3.ProjectOnPlane(_appliedRot * Vector3.up, shaft).normalized;
                Quaternion want = Quaternion.LookRotation(shaft, post0);
                if (_applied && !_snap && Application.isPlaying && MaxTurn > 0f)
                {
                    float dt = Mathf.Min(Time.deltaTime, 0.1f);
                    want = Quaternion.RotateTowards(_appliedRot, want, MaxTurn * dt);
                    inside = Mathf.MoveTowards(_appliedInside, inside, MaxSlide * dt);
                    shaft = want * Vector3.forward;
                    lens = pivot + shaft * inside;
                }
                if (DissectWorld.ScopeFree) { FreeGuard(pivot, inward, ref want, ref shaft, ref inside, ref lens); AxisGuard(pivot, inward, target, ref shaft, ref inside, ref lens); }
                _appliedRot = want;
            }
            _applied = true; _snap = false; _appliedShaft = shaft; _appliedInside = inside;
            LastLensClearance = Clearance != null ? LensDistance(lens, 0.03f) : -1f;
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
            HoldWorldSight(lens, target);
            Quaternion rot = _appliedRot;
            Scope.SetPositionAndRotation(lens - rot * Endoscope.Tip.localPosition, rot);
        }

        // ------------------------------------------------------------------ the particle organs (dissect world)

        /// <summary>
        /// With the dissect world on, the organs are particles and are not where the meshes the clearance field is made
        /// of lie (a loop of bowel that slid with the table filled the picture while the field said the view was open,
        /// run dw50). The lens's clearance and the line of sight are then also checked against the particles as last
        /// read back (PointOccupancy, rebuilt in the background at each new read-back), and tissue that still hides the
        /// target can be held aside by the world's sight line (DissectWorld.SetSight; -surgeo-scope-world-hold).
        /// -surgeo-scope-no-world: as before. -surgeo-scope-world-cell-mm N: the cell of the particles' grid (4).
        /// </summary>
        public static readonly bool WorldSight = DissectWorld.On && !SurgeoCommandLine.Has("-surgeo-scope-no-world");
        // Off unless asked for (-surgeo-scope-world-hold): the line pushed the stomach and the colon as a rod would, bits
        // of them flew into the picture as flecks and it bored a hole where an organ lay on the target (runs ag1, ag2).
        static readonly bool WorldHold = SurgeoCommandLine.Has("-surgeo-scope-world-hold");
        static readonly float WorldCell = 0.001f * (float.TryParse(SurgeoCommandLine.RawValue("-surgeo-scope-world-cell-mm"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float wc) && wc > 0.5f ? wc : 4f);
        Surgeo.Core.Tissue.PointOccupancy _world;
        /// <summary>The particle organs as last read back (null: not known), for the instruments' paths too.</summary>
        public Surgeo.Core.Tissue.PointOccupancy World => _world;
        System.Threading.Tasks.Task<Surgeo.Core.Tissue.PointOccupancy> _worldTask;
        int _worldVersion = -1, _worldTaskVersion;
        bool _worldHeld;
        Vector3 _worldHeldTarget;
        float _worldOpenSince = -1f;
        /// <summary>Frames aimed with the particles known; of them, frames whose line of sight particles blocked; frames the world's sight line held tissue aside (counted since the last ReadSight).</summary>
        public int SightFrames, SightBlockedFrames, SightHeldFrames, SightCoveredFrames, SightFrontFrames;
        readonly Dictionary<string, int> _fronts = new Dictionary<string, int>();
        float _frontMm;
        // What fills the whole picture: 21 rays over the view (a 5 by 5 grid less its corners, out to 28 degrees), every
        // 6th aimed frame, each to the first tissue it meets, particle or mesh, by name.
        readonly Dictionary<string, int> _picture = new Dictionary<string, int>();
        int _pictureRays;
        /// <summary>The longest stretch (s) the view stayed blocked since the last ReadSight.</summary>
        public float SightLongestBlocked;
        float _blockedSince = -1f;

        /// <summary>The sight counts since the last call, as a line for the log, and resets them.</summary>
        public string ReadSight()
        {
            if (_blockedSince >= 0f) { SightLongestBlocked = Mathf.Max(SightLongestBlocked, Time.time - _blockedSince); _blockedSince = Time.time; }
            string s = SightFrames + " aimed frames, " + SightBlockedFrames + " with the target hidden by an organ that could move aside (longest " + SightLongestBlocked.ToString("0.0") + " s; by: " + Top(_blockers) + "), " +
                       SightCoveredFrames + " with such an organ lying on the target itself (" + Top(_covers) + "), " + SightHeldFrames + " with tissue held off the line of sight";
            {
                var list = new List<KeyValuePair<string, int>>(_fronts);
                list.Sort((a, b) => b.Value.CompareTo(a.Value));
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < Mathf.Min(3, list.Count); i++) sb.Append(i > 0 ? ", " : "").Append(list[i].Key).Append(' ').Append(list[i].Value);
                s = SightFrames + " aimed frames; the middle of the picture shows tissue over 15 mm in front of the target in " + SightFrontFrames + (SightFrontFrames > 0 ? " (" + sb + "; " + (_frontMm / SightFrontFrames).ToString("0") + " mm in front on average)" : "") + "; " + s;
            }
            if (_pictureRays > 0)
            {
                var list = new List<KeyValuePair<string, int>>(_picture);
                list.Sort((a, b) => b.Value.CompareTo(a.Value));
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < Mathf.Min(6, list.Count); i++) sb.Append(i > 0 ? ", " : "").Append(list[i].Key).Append(' ').Append((100f * list[i].Value / _pictureRays).ToString("0")).Append(" %");
                s += "; the picture is filled by: " + sb;
            }
            SightFrames = SightBlockedFrames = SightHeldFrames = SightCoveredFrames = SightFrontFrames = 0; SightLongestBlocked = 0f; _frontMm = 0f;
            _blockers.Clear(); _covers.Clear(); _fronts.Clear(); _picture.Clear(); _pictureRays = 0;
            return s;
        }

        void RefreshWorld()
        {
            if (!WorldSight) return;
            DissectWorld w = DissectWorld.Instance;
            if (w == null) return;
            if (_worldTask != null)
            {
                if (DissectWorld.ReadbackWait) try { _worldTask.Wait(); } catch (System.AggregateException) { }      // -surgeo-world-readback-wait: the grid is used at the next call, not when its task happens to end (a fault is logged below)
                if (!_worldTask.IsCompleted) return;
                // The world's arrays stay untouched until the refresh after next: a grid that took longer is not used.
                bool have = w.TryPositions(out _, out _, out int now);
                if (_worldTask.Status == System.Threading.Tasks.TaskStatus.RanToCompletion && (!have || now - _worldTaskVersion <= 1)) _world = _worldTask.Result;
                else if (_worldTask.IsFaulted) Debug.LogWarning("[Surgeo] Scope: the particles' grid failed: " + _worldTask.Exception?.GetBaseException().Message);
                _worldTask = null;
            }
            if (!w.TryPositions(out Vector3[] world, out int[] organ, out int version) || version == _worldVersion || world == null || organ == null) return;
            _worldVersion = _worldTaskVersion = version;
            int n = Mathf.Min(world.Length, organ.Length);
            float cell = WorldCell;
            _worldTask = System.Threading.Tasks.Task.Run(() => new Surgeo.Core.Tissue.PointOccupancy(n, i => new Surgeo.Core.Vec3(world[i].x, world[i].y, world[i].z), i => organ[i] >= 0, cell, Surgeo.Core.Vec3.Zero, Surgeo.Core.Vec3.Zero, i => organ[i]));
        }

        float LensDistance(Vector3 p, float max)
        {
            float c = Clearance.Distance(p, max);
            if (_world != null) c = Mathf.Min(c, _world.Distance(new Surgeo.Core.Vec3(p.x, p.y, p.z), max));
            return c;
        }

        /// <summary>Where (m from the lens) particle tissue blocks the line to the target, -1 when it does not (or the particles are not known).</summary>
        float WorldBlockedAt(Vector3 lens, Vector3 target, float near) => WorldBlockedAt(lens, target, near, out _);

        float WorldBlockedAt(Vector3 lens, Vector3 target, float near, out int organ)
        {
            organ = -1;
            if (_world == null) return -1f;
            // The particles are centres 2 to 3 mm apart, not a surface: half a cell more than the margin.
            return _world.BlockedAt(new Surgeo.Core.Vec3(lens.x, lens.y, lens.z), new Surgeo.Core.Vec3(target.x, target.y, target.z), SightMargin + 0.5f * _world.Cell, near, out organ);
        }

        /// <summary>
        /// The organs the sight line does not hold aside: what the operation is on or what does not move out of the
        /// way (the liver is lifted by the fundus' grasper, not pushed by a line of sight: pushed, bits of it came off
        /// as flecks in the picture, run ag1). By parts of their names; -surgeo-scope-hold-not "a;b" sets others.
        /// </summary>
        static readonly string[] HoldNot = (SurgeoCommandLine.RawValue("-surgeo-scope-hold-not") ?? "liver;hepat;caudate;gall;cystic;calot;duct;artery;vein;portal;lining;wall").ToLowerInvariant().Split(';');
        readonly Dictionary<int, bool> _mobile = new Dictionary<int, bool>();
        readonly Dictionary<int, int> _blockers = new Dictionary<int, int>(), _covers = new Dictionary<int, int>();

        bool Mobile(int organ)
        {
            if (organ < 0) return false;
            if (_mobile.TryGetValue(organ, out bool m)) return m;
            string name = (DissectWorld.Instance != null ? DissectWorld.Instance.OrganName(organ) : null) ?? "";
            string low = name.ToLowerInvariant();
            m = true;
            foreach (string part in HoldNot) if (part.Length > 0 && low.Contains(part)) { m = false; break; }
            return _mobile[organ] = m;
        }

        static string Top(Dictionary<int, int> counts)
        {
            if (counts.Count == 0) return "none";
            var list = new List<KeyValuePair<int, int>>(counts);
            list.Sort((a, b) => b.Value.CompareTo(a.Value));
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < Mathf.Min(3, list.Count); i++)
                sb.Append(i > 0 ? ", " : "").Append(DissectWorld.Instance != null ? DissectWorld.Instance.OrganName(list[i].Key) : list[i].Key.ToString()).Append(' ').Append(list[i].Value);
            return sb.ToString();
        }

        /// <summary>
        /// Particle tissue between the lens and the target (no pose cleared it) is held aside by the world's sight line,
        /// as the team would hold a loop aside. Once held for a target it stays held while the scope looks there (let
        /// go when the view opens, the tissue would fall back and be pushed again); it is let go when the target moves
        /// 3 cm away and the view has been open for a second without it.
        /// </summary>
        void HoldWorldSight(Vector3 lens, Vector3 target)
        {
            if (_world == null) return;
            // The last quarter of the line (at least 2 cm) is the target's own surroundings; only an organ that can move
            // aside counts as hiding it (the liver's edge and the gall bladder round a target are the work itself).
            float near = Mathf.Max(0.02f, Vector3.Distance(lens, target) * 0.25f);
            bool blocked = WorldBlockedAt(lens, target, near, out int by) >= 0f && Mobile(by);
            SightFrames++;
            if (blocked) { _blockers.TryGetValue(by, out int nb); _blockers[by] = nb + 1; }
            // A movable organ lying on the target itself (within 6 mm): nothing the camera can do shows the target.
            if (_world.Distance(new Surgeo.Core.Vec3(target.x, target.y, target.z), 0.006f, out int on) < 0.006f && Mobile(on))
            { SightCoveredFrames++; _covers.TryGetValue(on, out int nc); _covers[on] = nc + 1; }
            if (blocked) { SightBlockedFrames++; if (_blockedSince < 0f) _blockedSince = Time.time; }
            else if (_blockedSince >= 0f) { SightLongestBlocked = Mathf.Max(SightLongestBlocked, Time.time - _blockedSince); _blockedSince = -1f; }
            // What the middle of the picture shows: the first tissue on the line from the lens to the target, particle
            // or mesh, and how far in front of the target it lies (over 15 mm in front: the target is not what is seen).
            {
                Vector3 dir = (target - lens).normalized;
                float len = Vector3.Distance(lens, target), hit = -1f;
                string what = null;
                for (float s = 0.004f; s <= len; s += 0.003f)
                {
                    Vector3 q = lens + dir * s;
                    if (_world.Distance(new Surgeo.Core.Vec3(q.x, q.y, q.z), 0.004f, out int o) < 0.004f) { hit = s; what = DissectWorld.Instance != null ? DissectWorld.Instance.OrganName(o) : "particles"; break; }
                    if (Clearance != null && Clearance.Distance(q, 0.002f) < 0.002f) { hit = s; what = Clearance.OrganAt(q); if (string.IsNullOrEmpty(what)) what = "a soft body or the wall"; break; }
                }
                if (hit >= 0f && len - hit > 0.015f)
                {
                    SightFrontFrames++;
                    _fronts.TryGetValue(what, out int nf); _fronts[what] = nf + 1;
                    _frontMm += (len - hit) * 1000f;
                }
            }
            if (SightFrames % 6 == 0)
            {
                Vector3 f = (target - lens).normalized;
                Vector3 r = Vector3.Cross(Mathf.Abs(f.y) < 0.9f ? Vector3.up : Vector3.right, f).normalized, u = Vector3.Cross(f, r);
                const float spread = 0.266f; // tan(28 degrees) / 2: the grid's step
                for (int gy = -2; gy <= 2; gy++)
                    for (int gx = -2; gx <= 2; gx++)
                    {
                        if (Mathf.Abs(gx) == 2 && Mathf.Abs(gy) == 2) continue;
                        Vector3 d = (f + r * (gx * spread) + u * (gy * spread)).normalized;
                        string what = "nothing within 20 cm";
                        for (float t = 0.006f; t <= 0.2f; t += 0.004f)
                        {
                            Vector3 q = lens + d * t;
                            if (_world.Distance(new Surgeo.Core.Vec3(q.x, q.y, q.z), 0.004f, out int o) < 0.004f) { what = DissectWorld.Instance != null ? DissectWorld.Instance.OrganName(o) : "particles"; break; }
                            if (Clearance != null && Clearance.Distance(q, 0.002f) < 0.002f)
                            {
                                what = Clearance.OrganAt(q);
                                // The field names an organ inside it only: looked for up to 2 cm further along the ray.
                                for (float deeper = 0.004f; deeper <= 0.02f && string.IsNullOrEmpty(what); deeper += 0.004f) what = Clearance.OrganAt(q + d * deeper);
                                if (string.IsNullOrEmpty(what)) what = "a soft body or the wall";
                                break;
                            }
                        }
                        _picture.TryGetValue(what, out int np); _picture[what] = np + 1;
                        _pictureRays++;
                    }
            }
            DissectWorld w = DissectWorld.Instance;
            if (!WorldHold || w == null) return;
            if (blocked && !_worldHeld)
            {
                _worldHeld = true; _worldHeldTarget = target;
                Debug.Log("[Surgeo] Scope: particle tissue hides the target; held off the line of sight (" + (DissectWorld.Instance != null ? DissectWorld.Instance.OrganName(by) : "") + ", " + (SightRadius * 1000f + 2f).ToString("0") + " mm).");
            }
            if (_worldHeld)
            {
                if (blocked) _worldOpenSince = -1f; else if (_worldOpenSince < 0f) _worldOpenSince = Time.time;
                bool moved = (target - _worldHeldTarget).sqrMagnitude > 0.03f * 0.03f;
                if (moved && !blocked && Time.time - _worldOpenSince > 1f) { _worldHeld = false; w.ClearSight(); return; }
                if (moved && blocked) _worldHeldTarget = target;
                SightHeldFrames++;
                w.SetSight(lens, target - (target - lens).normalized * near, SightRadius + 0.002f);
            }
        }

        /// <summary>The world's sight line let go (the scope parked, a reset).</summary>
        void DropWorldSight()
        {
            if (!_worldHeld) return;
            _worldHeld = false; _worldOpenSince = -1f;
            if (DissectWorld.Instance != null) DissectWorld.Instance.ClearSight();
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
        Quaternion _appliedRot = Quaternion.identity;
        /// <summary>The fastest the scope turns (degrees a second, its roll too) and slides through its port (m/s) from pose to pose. -surgeo-scope-turn-deg-s N (0: no limit), -surgeo-scope-slide-mm-s N.</summary>
        public static readonly float MaxTurn = float.TryParse(SurgeoCommandLine.RawValue("-surgeo-scope-turn-deg-s"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float mt) && mt >= 0f ? mt : 40f;
        public static readonly float MaxSlide = 0.001f * (float.TryParse(SurgeoCommandLine.RawValue("-surgeo-scope-slide-mm-s"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float ms) && ms > 0f ? ms : 60f);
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
            if (!DissectWorld.ScopeFree) { ClearPoseView(pivot, target, inward, distance, near, ref shaft, ref lens, ref inside); return; }
            // -surgeo-scope-free 1, two tiers: a pose with 15 mm of lens clearance and 30 mm of free way; else the best pose with at least 4 mm (never
            // less); else the first tier's pose is left to FreeGuard
            _floorNow = LensFloor; _needFront = true;
            Vector3 s1 = shaft, l1 = lens; float i1 = inside;
            ClearPoseView(pivot, target, inward, distance, near, ref s1, ref l1, ref i1);
            if (LensClear(l1, out _) >= LensFloor && FrontFree(l1, target)) { shaft = s1; lens = l1; inside = i1; LogAim("tier 1", pivot, target, shaft, lens); return; }
            // no pose with 15 mm of lens clearance and 40 mm of free view axis: the clearest axis toward the target over the port's cone (bowel under the
            // port: tilted away from it, drawn back), 15 mm first, then 4 mm
            foreach (float fl in new[] { LensFloor, LensMin })
                if (BestAxisCached(pivot, target, inward, distance, fl, out Vector3 sb, out float ib, out float axb))
                {
                    shaft = sb; inside = ib; lens = pivot + sb * ib;
                    LogAim(fl >= LensFloor ? "clearest axis (lens 15 mm)" : "clearest axis (tier 2, lens 4 mm)", pivot, target, shaft, lens);
                    return;
                }
            _floorNow = LensMin; _needFront = false;
            Vector3 s2 = shaft, l2 = lens; float i2 = inside;
            ClearPoseView(pivot, target, inward, distance, near, ref s2, ref l2, ref i2);
            _floorNow = LensFloor; _needFront = true;
            float c2 = LensClear(l2, out string org2);
            if (c2 >= LensMin)
            {
                shaft = s2; lens = l2; inside = i2;
                if (Time.unscaledTime - _tierLog > 1f) { _tierLog = Time.unscaledTime; Debug.Log("[Surgeo] Scope free: tier 2 pose (no pose with 15 mm of lens clearance and 30 mm of free way): lens " + (c2 * 1000f).ToString("0.0") + " mm from " + (org2 ?? "tissue") + "."); }
                return;
            }
            shaft = s1; lens = l1; inside = i1;      // none with 4 mm either: FreeGuard keeps the lens off
        }

        float _floorNow = 0.015f, _tierLog = -10f, _aimLog = -10f; bool _needFront = true;

        // BestAxisPose at most once in 0.5 s for the same target and floor, its answer (or none) kept in between
        float _bapT = -10f, _bapFloor; Vector3 _bapTarget, _bapShaft; float _bapInside, _bapAxis; bool _bapOk;
        bool BestAxisCached(Vector3 pivot, Vector3 target, Vector3 inward, float distance, float floor, out Vector3 shaftOut, out float insideOut, out float axisOut)
        {
            if (PoseClock - _bapT < 0.5f && Mathf.Approximately(_bapFloor, floor) && (target - _bapTarget).sqrMagnitude < 0.003f * 0.003f)
            { shaftOut = _bapShaft; insideOut = _bapInside; axisOut = _bapAxis; return _bapOk; }
            _bapOk = BestAxisPose(pivot, target, inward, distance, floor, out _bapShaft, out _bapInside, out _bapAxis);
            _bapT = PoseClock; _bapFloor = floor; _bapTarget = target;
            shaftOut = _bapShaft; insideOut = _bapInside; axisOut = _bapAxis;
            return _bapOk;
        }

        // AxisGuard: "no free place on this axis" kept for 15 frames, or until the target or the axis moves
        int _agUntil; Vector3 _agTarget, _agShaft;

        /// <summary>The entry and survey poses, in the log (at most twice a second): how the pose was chosen, the axis distance to the first tissue, the angle off the target.</summary>
        void LogAim(string how, Vector3 pivot, Vector3 target, Vector3 shaft, Vector3 lens)
        {
            if (Time.unscaledTime - _aimLog < 0.5f) return;
            _aimLog = Time.unscaledTime;
            Vector3 to = target - lens;
            Debug.Log("[Surgeo] Scope free: " + (_applied ? "survey" : "entry") + " pose (" + how + "): lens " + ((lens - pivot).magnitude * 1000f).ToString("0") + " mm in, lens clearance " + (LensClear(lens, out string org) * 1000f).ToString("0.0") + " mm" + (org != null ? " (" + org + ")" : "") +
                      ", view axis free " + (AxisDistance(lens, target) * 1000f).ToString("0") + " mm to the first tissue, shaft " + Vector3.Angle(shaft, to).ToString("0") + " deg off the target, target " + (to.magnitude * 1000f).ToString("0") + " mm away.");
        }

        void ClearPoseView(Vector3 pivot, Vector3 target, Vector3 inward, float distance, float near, ref Vector3 shaft, ref Vector3 lens, ref float inside)
        {
            if (!ClearView) { ClearPoseCore(pivot, target, inward, distance, near, ref shaft, ref lens, ref inside); return; }
            // -surgeo-scope-clear-view 1: first a pose whose line to the target passes no tissue at all (the world's particles, the static
            // surfaces: only the last 8 mm, the target's own surface, are left out, not the last third as the old rule), no shaft; when none
            // is clear the old rule's pose is kept
            Vector3 s0 = shaft, l0 = lens; float i0 = inside;
            _strictView = true;
            Vector3 s1 = shaft, l1 = lens; float i1 = inside;
            ClearPoseCore(pivot, target, inward, distance, near, ref s1, ref l1, ref i1);
            bool strictOk = LensDistance(l1, LensClearance) >= LensClearance && TissueClear(l1, target) && ToolsClearOfSight(l1, target);
            _strictView = false;
            if (strictOk) { shaft = s1; lens = l1; inside = i1; if (_lastViewWon != 1) Debug.Log("[Surgeo] Scope clear view: a pose with the line to the target clear of tissue and shafts."); _lastViewWon = 1; return; }
            ClearPoseCore(pivot, target, inward, distance, near, ref s0, ref l0, ref i0);
            shaft = s0; lens = l0; inside = i0;
            if (_lastViewWon != 2) Debug.Log("[Surgeo] Scope clear view: no pose with the line clear of tissue and shafts; the old rule's pose is kept" + (TissueClear(lens, target) ? "" : " (tissue lies in the line)") + (ToolsClearOfSight(lens, target) ? "" : " (a shaft lies in it)") + ".");
            _lastViewWon = 2;
        }

        bool _strictView; int _lastViewWon;

        // -surgeo-scope-free 1: the lens never goes inside or through tissue.
        /// <summary>The least clearance (m) a lens place may have: 15 mm (4 mm pressed the lens against the bowel in the first video).</summary>
        const float LensFloor = 0.015f, LensMin = 0.004f, GuardMinInside = 0.010f;      // the guard may draw the lens back to 10 mm past the pivot (into the cannula) where tissue lies in front      // tier 1 (preferred) and tier 2 (never less)
        /// <summary>The free way wanted in front of the lens towards the target (m).</summary>
        const float FrontWanted = 0.04f;

        /// <summary>Free space in front of the lens: the way to the target, 30 mm of it (up to the target's own surface), is 4 mm clear of tissue at every 5 mm.</summary>
        bool FrontFree(Vector3 lens, Vector3 target)
        {
            float len = (target - lens).magnitude;
            if (len < 1e-4f) return true;
            return AxisDistance(lens, target) >= Mathf.Min(FrontWanted, len - 0.008f);
        }

        /// <summary>
        /// How far (m) along the view axis (from the lens towards the target) the first tissue lies: a cast every 4 mm through the world's
        /// particles and the static organs (LensClear under 3 mm), up to 80 mm or the target's own surface (8 mm short of it). The
        /// cap when nothing is met.
        /// </summary>
        float AxisDistance(Vector3 lens, Vector3 target, float cap = 0.08f)
        {
            Vector3 d = target - lens; float len = d.magnitude;
            if (len < 1e-4f) return 0.08f;
            d /= len;
            float reach = Mathf.Min(cap, len - 0.008f);
            for (float t = 0.004f; t <= reach; t += 0.004f) if (LensClear(lens + d * t, out _) < 0.003f) return t;
            return Mathf.Max(reach, 0f);
        }

        /// <summary>
        /// The clearest way to look at the target: lens places over the port's cone (rings of directions off the port axis, a place every 12 mm
        /// along each) whose lens has at least floor of clearance and from which the target is within the scope's oblique view of the shaft; the
        /// most free view axis (distance to the first tissue, to 60 mm) wins, a distance near the wanted one breaking ties. False when none.
        /// </summary>
        bool BestAxisPose(Vector3 pivot, Vector3 target, Vector3 inward, float distance, float floor, out Vector3 shaftOut, out float insideOut, out float axisOut)
        {
            shaftOut = inward; insideOut = MinInside; axisOut = 0f;
            Vector3 a1 = Vector3.Cross(inward, Mathf.Abs(inward.y) < 0.9f ? Vector3.up : Vector3.right).normalized, a2 = Vector3.Cross(inward, a1);
            float best = -1e9f; bool any = false;
            float viewAngle = Endoscope != null ? Endoscope.ViewAngle : 30f;
            for (int ring = 0; ring < 2; ring++)
            {
                float tilt = ring * 0.5f * MaxShaftAngle;
                int az = ring == 0 ? 1 : 6;
                for (int k = 0; k < az; k++)
                {
                    float ang = k * 2f * Mathf.PI / Mathf.Max(1, az);
                    Vector3 dir = (inward * Mathf.Cos(tilt * Mathf.Deg2Rad) + (a1 * Mathf.Cos(ang) + a2 * Mathf.Sin(ang)) * Mathf.Sin(tilt * Mathf.Deg2Rad)).normalized;
                    float least = Mathf.Min(MinInsideFor(dir, inward), GuardMinInside);
                    for (float ins = Mathf.Min(MaxInside, Vector3.Dot(target - pivot, dir)); ins >= least - 1e-4f; ins -= 0.016f)
                    {
                        Vector3 l = pivot + dir * ins;
                        Vector3 to = target - l; float dt = to.magnitude;
                        if (dt < 0.02f || Vector3.Angle(dir, to) > viewAngle + 5f) continue;
                        if (LensClear(l, out _) < floor) continue;
                        float ax = AxisDistance(l, target, 0.06f);
                        float score = Mathf.Min(ax, 0.06f) - 0.2f * Mathf.Abs(dt - distance);
                        if (score > best) { best = score; shaftOut = dir; insideOut = ins; axisOut = ax; any = true; }
                    }
                }
            }
            return any;
        }
        float _sfLog = -10f;

        /// <summary>The lens's clearance from tissue: the least of the static field, the particles' (LensDistance) and the world's own (hash of the latest readback, the static organs on the paper surface).</summary>
        int _lcCalls, _lcFrame;      // LensClear calls since the last log: the cost, logged every 300 frames
        float LensClear(Vector3 p, out string organ)
        {
            organ = null;
            _lcCalls++;
            if (Time.frameCount - _lcFrame >= 300) { Debug.Log("[Surgeo] Scope free: " + (_lcCalls / (float)Mathf.Max(1, Time.frameCount - _lcFrame)).ToString("0.0") + " clearance queries a frame over the last " + (Time.frameCount - _lcFrame) + " frames."); _lcCalls = 0; _lcFrame = Time.frameCount; }
            float c = Clearance != null ? LensDistance(p, 0.03f) : 1f;
            if (DissectWorld.Instance != null) { float w = DissectWorld.Instance.ClearanceAt(p, out organ); if (w < c) c = w; else organ = null; }
            return c;
        }

        /// <summary>
        /// The final pose of a frame, held clear: the lens needs LensFloor of clearance. Where the pose the movement has come to is nearer tissue,
        /// the scope is drawn back along its axis (2 mm at a time, the new axis first: it turns at the shorter reach, then the next frames go
        /// forward again, stopping where the clearance is 4 mm), and where no place on the new axis is clear it stays on the axis it has. Said
        /// in the log, at most once a second.
        /// </summary>
        void FreeGuard(Vector3 pivot, Vector3 inward, ref Quaternion want, ref Vector3 shaft, ref float inside, ref Vector3 lens)
        {
            if (DissectWorld.Instance == null) return;
            if (!DissectWorld.Instance.ClearanceKnown)
            {
                // The world's particles are not read back yet (the scope has just come in, or the last read is stale; ClearanceAt asks for one at the
                // next step): no deeper than where it is, at the entry depth, until they are known (first run: the lens went to the bowel then)
                float hold = _applied ? Mathf.Min(inside, Mathf.Max(_appliedInside, MinInsideFor(shaft, inward))) : MinInsideFor(shaft, inward);
                if (inside > hold)
                {
                    inside = hold; lens = pivot + shaft * inside;
                    if (Time.unscaledTime - _sfLog > 1f) { _sfLog = Time.unscaledTime; Debug.Log("[Surgeo] Scope free: the world's particles are not read back yet: the lens is held at " + (hold * 1000f).ToString("0") + " mm."); }
                }
            }
            float c = LensClear(lens, out string organ);
            if (c >= LensFloor) return;      // tier 1 holds
            float least = Mathf.Min(MinInsideFor(shaft, inward), GuardMinInside);      // drawn back as far as the port needs, past the survey's usual least depth
            bool found = false; float ins = inside; string what = null;
            // tier 1: drawn back along the axis, at most 30 mm, to 15 mm of clearance
            for (float t = inside - 0.002f; t >= Mathf.Max(least, inside - 0.03f) - 1e-4f; t -= 0.002f)
                if (LensClear(pivot + shaft * t, out _) >= LensFloor) { ins = t; found = true; break; }
            if (found) { what = "drawn back " + ((inside - ins) * 1000f).ToString("0") + " mm along the port axis"; inside = ins; lens = pivot + shaft * ins; }
            else if (c >= LensMin) what = "tier 2: no place within 30 mm back with 15 mm of clearance, kept at " + (c * 1000f).ToString("0.0") + " mm (4 mm is the least)";
            else
            {
                // tier 2: the farthest in place on the new axis with 4 mm, however far back (never parked at the port while one exists)
                for (float t = inside - 0.002f; t >= least - 1e-4f; t -= 0.002f)
                    if (LensClear(pivot + shaft * t, out _) >= LensMin) { ins = t; found = true; break; }
                if (found) { what = "tier 2: drawn back " + ((inside - ins) * 1000f).ToString("0") + " mm to 4 mm of clearance"; inside = ins; lens = pivot + shaft * ins; }
                else if (_applied)
                {
                    // no clear place on the new axis: stays on the axis it has, drawn back there if it is not clear either
                    want = _appliedRot; shaft = _appliedShaft; inside = _appliedInside;
                    float lo2 = Mathf.Min(MinInsideFor(shaft, inward), GuardMinInside), t2 = inside;
                    while (t2 >= lo2 && LensClear(pivot + shaft * t2, out _) < LensMin) t2 -= 0.002f;
                    float back = inside - Mathf.Max(t2, lo2);
                    inside -= back; lens = pivot + shaft * inside;
                    what = "no place with 4 mm on the new axis: stayed on the old one" + (back > 0f ? ", drawn back " + (back * 1000f).ToString("0") + " mm" : "");
                }
                else what = "no place with 4 mm on the axis (kept)";
            }
            if (Time.unscaledTime - _sfLog > 1f)
            {
                _sfLog = Time.unscaledTime;
                Debug.Log("[Surgeo] Scope free: the lens would be " + (c * 1000f).ToString("0.0") + " mm from " + (organ ?? "tissue") + ": " + what + ".");
            }
        }

        /// <summary>
        /// After FreeGuard: 40 mm of free view axis. Where tissue (the bowel under the port) lies on the axis nearer than that, short of the target's
        /// own surface, the lens is drawn back along the port to the farthest-in place whose axis is free (and whose lens has 15 mm, else 4 mm).
        /// </summary>
        void AxisGuard(Vector3 pivot, Vector3 inward, Vector3 target, ref Vector3 shaft, ref float inside, ref Vector3 lens)
        {
            if (DissectWorld.Instance == null || !DissectWorld.Instance.ClearanceKnown) return;
            float len = (target - lens).magnitude;
            if (len - 0.008f < 0.01f) return;
            float want = Mathf.Min(FrontWanted, len - 0.008f);
            if (Time.frameCount < _agUntil && (target - _agTarget).sqrMagnitude < 0.002f * 0.002f && Vector3.Angle(shaft, _agShaft) < 1f) return;      // no free place was found a moment ago
            float af = AxisDistance(lens, target);
            if (af >= want) return;
            float least = Mathf.Min(MinInsideFor(shaft, inward), GuardMinInside);
            foreach (float floor in new[] { LensFloor, LensMin })
                for (float t = inside - 0.008f; t >= least - 1e-4f; t -= 0.008f)
                {
                    Vector3 l = pivot + shaft * t;
                    float lw = Mathf.Min(FrontWanted, (target - l).magnitude - 0.008f);
                    if (lw < 0.01f || LensClear(l, out _) < floor) continue;
                    if (AxisDistance(l, target) >= lw)
                    {
                        if (Time.unscaledTime - _aimLog > 0.5f) { _aimLog = Time.unscaledTime; Debug.Log("[Surgeo] Scope free: tissue " + (af * 1000f).ToString("0") + " mm down the view axis: the lens drawn back " + ((inside - t) * 1000f).ToString("0") + " mm along the port to " + (AxisDistance(l, target) * 1000f).ToString("0") + " mm free."); }
                        inside = t; lens = l;
                        return;
                    }
                }
            _agUntil = Time.frameCount + 15; _agTarget = target; _agShaft = shaft;      // none on this axis: not looked for again for 15 frames
        }

        /// <summary>-surgeo-scope-clip-view 2: a close-up of each placed clip from a pose with a clear line to it (ClipViewPose).</summary>
        public static readonly bool ClipView2 = SurgeoCommandLine.RawValue("-surgeo-scope-clip-view") == "2";
        bool _forceOn; Vector3 _forceLens;
        /// <summary>The lens held at a place (inside the port's cone) until ClearForcedLens: AimScope then does no pose search.</summary>
        public void ForceLens(Vector3 lens) { _forceOn = true; _forceLens = lens; _hasPose = false; }
        public void ClearForcedLens() { _forceOn = false; _hasPose = false; }

        static float PointSegment(Vector3 p, Vector3 a, Vector3 b)
        {
            Vector3 ab = b - a; float l = ab.sqrMagnitude;
            float t = l > 1e-12f ? Mathf.Clamp01(Vector3.Dot(p - a, ab) / l) : 0f;
            return (p - (a + ab * t)).magnitude;
        }

        /// <summary>
        /// A lens place from which the clip is seen with nothing between: candidate eye points on a cap round the clip (30 to 45 mm out,
        /// within 60 degrees of the way to the camera port), those inside the cone the port can reach, each tested for the line of sight
        /// from the eye to the clip's pivot and to the corners of its renderer bounds (all but the last 8 mm of each): against every
        /// instrument's shaft (the clip applier, as it would be drawn back along its shaft until its tip is outside the frustum), against the
        /// world's particles within 1.5 mm of the line (the latest read back), and against the static surfaces (the clearance field).
        /// The clear one nearest the present view direction wins; none fully clear: the clearest. applierTip is where the applier's tip
        /// should be drawn back to. info says what was found.
        /// </summary>
        public bool ClipViewPose(Vector3 clipPivot, Vector3[] clipPoints, LapInstrument applier, out Vector3 lens, out Vector3 applierTip, out string info)
        {
            bool ok1 = ClipViewPoseTier(clipPivot, clipPoints, applier, LensFloor, out lens, out applierTip, out info, out float f1);
            if (!DissectWorld.ScopeFree || (ok1 && f1 >= 1f)) return ok1;
            // tier 2: where no eye point with 15 mm of lens clearance sees the whole clip, the best with at least 4 mm (never less)
            bool ok2 = ClipViewPoseTier(clipPivot, clipPoints, applier, LensMin, out Vector3 l2, out Vector3 t2, out string info2, out float f2);
            if (ok2 && (!ok1 || f2 > f1 + 1e-4f))
            {
                lens = l2; applierTip = t2; info = "tier 2 (lens clearance 4 mm, no 15 mm eye point saw the whole clip): " + info2;
                return true;
            }
            return ok1;
        }

        bool ClipViewPoseTier(Vector3 clipPivot, Vector3[] clipPoints, LapInstrument applier, float floor, out Vector3 lens, out Vector3 applierTip, out string info, out float frac)
        {
            frac = 0f;
            lens = Vector3.zero; applierTip = applier != null && applier.Tip != null ? applier.Tip.position : Vector3.zero; info = "";
            if (Scope == null || Endoscope == null || Endoscope.Tip == null || Clearance == null) { info = "no scope or clearance field"; return false; }
            Vector3 pivot = Pivot(CameraPortSite), inward = Inward(CameraPortSite);
            RefreshWorld();
            Vector3[] px = null; int[] po = null;
            var near = new List<Vector3>();
            if (DissectWorld.Instance != null && DissectWorld.Instance.TryPositions(out px, out po, out _))
            {
                // one in three of the particles within 7 cm (the 78 eyes x 17 points test is the cost), so the line is held off by 2.5 mm, not 1.5
                int stride = 0;
                for (int i = 0; i < px.Length; i++) if (po[i] >= 0 && (px[i] - clipPivot).sqrMagnitude < 0.07f * 0.07f && (stride++ % 3) == 0) near.Add(px[i]);
            }
            var pts = new List<Vector3> { clipPivot };
            if (clipPoints != null) pts.AddRange(clipPoints);
            Vector3 cur = Endoscope.Tip.position;
            Vector3 axis = (pivot - clipPivot).normalized;
            Vector3 a1 = Vector3.Cross(axis, Mathf.Abs(axis.y) < 0.9f ? Vector3.up : Vector3.right).normalized, a2 = Vector3.Cross(axis, a1);
            var dirs = new List<Vector3> { axis, (cur - clipPivot).normalized };
            foreach (float pol in new[] { 20f, 40f, 60f })
                for (int k = 0; k < 8; k++)
                {
                    float az = k * 45f * Mathf.Deg2Rad;
                    Vector3 side = a1 * Mathf.Cos(az) + a2 * Mathf.Sin(az);
                    dirs.Add((axis * Mathf.Cos(pol * Mathf.Deg2Rad) + side * Mathf.Sin(pol * Mathf.Deg2Rad)).normalized);
                }
            // the instruments' shafts: from their port to their tip (the applier's tip is moved back below)
            var tools = new List<LapInstrument>();
            foreach (LapInstrument li in LapInstrument.All)
                if (li != null && li.isActiveAndEnabled && li.Tool != LapTool.Scope && li.Tip != null) tools.Add(li);
            Camera cam = Endoscope.Camera;
            Matrix4x4 proj = cam != null ? cam.projectionMatrix : Matrix4x4.Perspective(70f, 16f / 9f, 0.01f, 1f);
            int reachable = 0, fullClear = 0;
            float bestFrac = -1f, bestAngle = 1e9f, bestS = 1f; Vector3 bestEye = Vector3.zero, bestTip = applierTip;
            Vector3 curDir = (cur - clipPivot).normalized;
            foreach (Vector3 dir in dirs)
                foreach (float r in new[] { 0.030f, 0.0375f, 0.045f })
                {
                    Vector3 eye = clipPivot + dir * r;
                    Vector3 sh = (eye - pivot).normalized;
                    float inside = (eye - pivot).magnitude;
                    if (Vector3.Angle(sh, inward) > MaxShaftAngle || inside < MinInsideFor(sh, inward) || inside > MaxInside) continue;
                    if (LensDistance(eye, LensClearance) < 0.5f * LensClearance) continue;
                    if (DissectWorld.ScopeFree && LensClear(eye, out _) < floor) continue;      // the tier's floor: 15 mm, then 4 mm, never less
                    reachable++;
                    // the frustum of this pose
                    Matrix4x4 view = Matrix4x4.Scale(new Vector3(1f, 1f, -1f)) * Matrix4x4.TRS(eye, Quaternion.LookRotation((clipPivot - eye).normalized, Anterior), Vector3.one).inverse;
                    Plane[] planes = GeometryUtility.CalculateFrustumPlanes(proj * view);
                    bool InFrustum(Vector3 p) { foreach (Plane pl in planes) if (pl.GetDistanceToPoint(p) < -0.002f) return false; return true; }
                    int clear = 0; float usedS = 1f; Vector3 tipUsed = applierTip; bool applierOk = true;
                    // the line of sight to each point of the clip
                    var segs = new List<(Vector3 a, Vector3 b)>();
                    foreach (Vector3 q in pts) segs.Add((eye, q - (q - eye).normalized * 0.008f));
                    // the applier drawn back along its shaft until its tip is outside the frustum and its shaft is off every line of sight
                    if (applier != null && applier.Tip != null && applier.Port != null)
                    {
                        Vector3 pp = applier.Port.transform.position, tip = applier.Tip.position;
                        applierOk = false;
                        for (float sc = 1f; sc >= 0.15f; sc -= 0.05f)
                        {
                            Vector3 t2 = pp + (tip - pp) * sc;
                            if (InFrustum(t2)) continue;
                            bool off = true;
                            foreach (var sg in segs) if (SegmentDistance(sg.a, sg.b, pp, t2) < applier.ShaftRadius + 0.002f) { off = false; break; }
                            if (off) { applierOk = true; usedS = sc; tipUsed = t2; break; }
                        }
                    }
                    for (int pi = 0; pi < pts.Count; pi++)
                    {
                        var sg = segs[pi];
                        bool ok = applierOk;
                        if (ok && !Clearance.Sees(eye, pts[pi], SightMargin, 0.008f, false)) ok = false;
                        if (ok) foreach (Vector3 pp2 in near) if (PointSegment(pp2, sg.a, sg.b) < 0.0025f) { ok = false; break; }
                        if (ok)
                            foreach (LapInstrument li in tools)
                            {
                                if (li == applier) continue;      // drawn back, tested above
                                Vector3 fwd = li.transform.forward;
                                Vector3 b = li.Tip.position + fwd * 0.01f, a = li.Port != null ? li.Port.transform.position : b - fwd * 0.25f;
                                if (SegmentDistance(sg.a, sg.b, a, b) < li.ShaftRadius + 0.002f) { ok = false; break; }
                            }
                        if (ok) clear++;
                    }
                    float fr = clear / (float)pts.Count;
                    float ang = Vector3.Angle(dir, curDir);
                    if (fr >= 1f) fullClear++;
                    if (fr > bestFrac + 1e-4f || (Mathf.Abs(fr - bestFrac) <= 1e-4f && ang < bestAngle))
                    { bestFrac = fr; bestAngle = ang; bestEye = eye; bestTip = tipUsed; bestS = usedS; }
                }
            if (bestFrac <= 0f)
            {
                info = "no clear pose: " + reachable + " reachable eye points of " + dirs.Count * 3 + ", none sees any point of the clip (" + near.Count + " particles near)";
                return false;
            }
            lens = bestEye; applierTip = bestTip; frac = bestFrac;
            info = (bestFrac >= 1f ? "clear pose" : "best pose, only " + (bestFrac * 100f).ToString("0") + " % of the clip points clear") + ": eye " + ((bestEye - clipPivot).magnitude * 1000f).ToString("0") + " mm from the clip, "
                 + bestAngle.ToString("0") + " deg off the view before, " + fullClear + " of " + reachable + " reachable eye points fully clear, applier drawn back to " + (bestS * 100f).ToString("0") + " % of its length";
            return true;
        }

        /// <summary>No static surface and no particle of the world on the line from the lens to the target but its last 8 mm.</summary>
        bool TissueClear(Vector3 lens, Vector3 target) => Clearance == null || (Clearance.Sees(lens, target, SightMargin, 0.008f, false) && WorldBlockedAt(lens, target, 0.008f) < 0f);

        void ClearPoseCore(Vector3 pivot, Vector3 target, Vector3 inward, float distance, float near, ref Vector3 shaft, ref Vector3 lens, ref float inside)
        {
            // near: the last part of the line of sight, where the target's own surface is (the organ looked at).
            // The line of sight is kept clear of the static surfaces (organs, the lining); the soft bodies round the
            // target are what the work is on, so the camera may come close past them.
            bool Sees(Vector3 l) => Clearance.Sees(l, target, SightMargin, near, false) && WorldBlockedAt(l, target, near) < 0f && (!ClearView || (ToolsClearOfSight(l, target) && (!_strictView || TissueClear(l, target)))) && (!DissectWorld.ScopeFree || (LensClear(l, out _) >= _floorNow && (!_needFront || FrontFree(l, target))));
            if (LensDistance(lens, LensClearance) >= LensClearance && Sees(lens) && Mathf.Abs(Vector3.Distance(lens, target) - distance) < 0.02f) return;
            // The pose in use stays while it still serves: its lens clear, the target seen, within 3 cm of the wanted
            // distance and 15 to 45 degrees off the shaft (in the 30 degree view's picture, whichever way the post
            // turns). A new search would pick another side of the target for a small gain and the picture would swing.
            if (_applied && !_snap)
            {
                Vector3 l0 = pivot + _appliedShaft * _appliedInside;
                float off0 = Vector3.Angle(_appliedShaft, target - l0);
                if (off0 >= 15f && off0 <= 45f && Mathf.Abs(Vector3.Distance(l0, target) - distance) < 0.03f && LensDistance(l0, LensClearance) >= LensClearance && Sees(l0))
                { shaft = _appliedShaft; lens = l0; inside = _appliedInside; return; }
            }
            Vector3 bestShaft = shaft, bestLens = lens;
            float bestInside = inside, bestClear = LensDistance(lens, LensClearance);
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
                        float c = LensDistance(l, LensClearance);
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
                float byWorld = WorldBlockedAt(lens, target, near);
                if (byWorld >= 0f && (blocked < 0f || byWorld < blocked)) blocked = byWorld;
                Vector3 tl = Patient.InverseTransformPoint(target), ll = Patient.InverseTransformPoint(lens);
                string at = blocked >= 0f ? "blocked " + (blocked * 1000f).ToString("0") + " mm from the lens at " + Patient.InverseTransformPoint(lens + (target - lens).normalized * blocked).ToString("F4") : "open";
                Debug.Log("[Surgeo] Scope: no clear pose for " + tl.ToString("F4") + " at " + (distance * 1000f).ToString("0") + " mm; lens at " + ll.ToString("F4") + ", " + (Clearance.Distance(lens, 0.03f) * 1000f).ToString("0") + " mm from the tissue, sight " + at + " (catalog).");
            }
        }

        float _lastPoseLog = -10f;

        /// <summary>-surgeo-scope-clear-view 1: the scope takes a pose that sees the target with no instrument shaft between (any action: clip, tie, cut, grasp).</summary>
        public static readonly bool ClearView = SurgeoCommandLine.RawValue("-surgeo-scope-clear-view") == "1";
        /// <summary>The instruments' shafts the last pose search counted in the way (read by the self-check).</summary>
        public int ViewBlockedByTools { get; private set; }

        /// <summary>
        /// False when an instrument other than the scope has its shaft near the line from the lens to the target. The last 8 mm of the
        /// instrument from its tip (the jaws working on the target) is left out, as the part of the line within 8 mm of the target is.
        /// The shaft counts from there to the instrument's port (or 25 cm).
        /// </summary>
        public bool ToolsClearOfSight(Vector3 lens, Vector3 target)
        {
            Vector3 view = target - lens; float vl = view.magnitude;
            if (vl < 1e-4f) return true;
            Vector3 vdir = view / vl;
            Vector3 sightEnd = target - vdir * Mathf.Min(0.008f, 0.5f * vl);
            foreach (LapInstrument li in LapInstrument.All)
            {
                if (li == null || !li.isActiveAndEnabled || li.Tool == LapTool.Scope || li.Tip == null) continue;
                Vector3 fwd = li.transform.forward;
                Vector3 a = li.Tip.position - fwd * 0.008f;
                Vector3 b = li.Port != null ? li.Port.transform.position : a - fwd * 0.25f;
                if ((b - a).sqrMagnitude < 1e-8f) continue;
                if (SegmentDistance(lens, sightEnd, a, b) < li.ShaftRadius + 0.004f) { ViewBlockedByTools++; return false; }
            }
            return true;
        }

        static float SegmentDistance(Vector3 p0, Vector3 p1, Vector3 q0, Vector3 q1)
        {
            Vector3 d1 = p1 - p0, d2 = q1 - q0, r = p0 - q0;
            float a = Vector3.Dot(d1, d1), e = Vector3.Dot(d2, d2), f = Vector3.Dot(d2, r);
            float s, t;
            if (a < 1e-12f && e < 1e-12f) return r.magnitude;
            if (a < 1e-12f) { s = 0f; t = Mathf.Clamp01(f / e); }
            else
            {
                float c = Vector3.Dot(d1, r);
                if (e < 1e-12f) { t = 0f; s = Mathf.Clamp01(-c / a); }
                else
                {
                    float b = Vector3.Dot(d1, d2), den = a * e - b * b;
                    s = den > 1e-12f ? Mathf.Clamp01((b * f - c * e) / den) : 0f;
                    t = (b * s + f) / e;
                    if (t < 0f) { t = 0f; s = Mathf.Clamp01(-c / a); }
                    else if (t > 1f) { t = 1f; s = Mathf.Clamp01((b - c) / a); }
                }
            }
            return ((p0 + d1 * s) - (q0 + d2 * t)).magnitude;
        }

        /// <summary>The scope outside, above the umbilical port, ready to go in.</summary>
        public void ParkScope()
        {
            DropWorldSight();
            if (Scope == null || Endoscope == null || Endoscope.Tip == null) return;
            if (HasScopeRest) { Scope.SetPositionAndRotation(ScopeRestPosition, ScopeRestRotation); return; }
            Vector3 port = W(CameraPortSite);
            Vector3 axis = (Pivot(CameraPortSite) - port).normalized;
            Quaternion rot = Quaternion.LookRotation(axis, Vector3.ProjectOnPlane(Patient != null ? Patient.TransformDirection(Vector3.up) : Vector3.forward, axis).normalized);
            Scope.SetPositionAndRotation(port - axis * 0.05f - rot * Endoscope.Tip.localPosition, rot);
        }
    }
}
