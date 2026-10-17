using System.Collections.Generic;
using UnityEngine;
using Surgeo.Core;
using Surgeo.Core.Deformable;
using Surgeo.Runtime;

namespace Surgeo.Demo
{
    /// <summary>
    /// Lets an animated (skinned) mesh drive a soft body: a sample of the skinned vertices is bound to the nearest
    /// particles once, and every physics step the baked skinned pose moves those particles' attachment targets, so the
    /// soft body follows the animation (breathing, a heartbeat, a limb) while it still deforms, collides and can be cut.
    /// The skinned renderer is usually a hidden copy of the same model; see Docs/SkinnedMeshSupport.md.
    /// Attachments are owned by this driver (one owner id) and removed when it is disabled.
    /// </summary>
    [RequireComponent(typeof(SoftBodyObject))]
    [AddComponentMenu("Surgeo/Demo/Skinned Soft Body Driver")]
    public class SkinnedSoftBodyDriver : MonoBehaviour, IPatientPartReset
    {
        [Tooltip("The animated mesh that provides the pose. Its vertices are matched to particles by position at Start.")]
        public SkinnedMeshRenderer Source;
        [Tooltip("Every Nth skinned vertex becomes a driver (1 = all vertices).")]
        public int SampleEvery = 4;
        [Tooltip("World distance (m) within which a skinned vertex is bound to a particle.")]
        public float SearchRadius = 0.02f;
        [Tooltip("Attachment compliance (m/N); larger lets the soft body lag behind the animation.")]
        public float Compliance = 1e-5f;
        [Range(0f, 1f)] public float Weight = 0.6f;
        [Tooltip("Hide the source renderer at Start (the soft body shows the deformed mesh).")]
        public bool HideSource = true;

        public int DriverCount => _pairs.Count;
        public bool IsBound { get; private set; }
        public int OwnerId => _owner;

        private struct Pair { public int Particle; public int Vertex; }

        private SoftBodyObject _body;
        private Mesh _baked;
        private int _owner;
        private readonly List<Pair> _pairs = new List<Pair>(256);
        private readonly List<Vector3> _bakedVertices = new List<Vector3>(4096);
        private readonly List<int> _scratch = new List<int>(16);
        private Vec3[] _targetByParticle = new Vec3[0];
        private bool[] _hasTarget = new bool[0];

        private void Awake()
        {
            _body = GetComponent<SoftBodyObject>();
            _owner = GrabOwnerIds.Next();
        }

        private void OnEnable()
        {
            if (_body != null && _body.IsReady) Bind();
        }

        private void Start()
        {
            if (!IsBound) Bind();
            if (HideSource && Source != null) Source.enabled = false;
        }

        private void OnDisable()
        {
            Unbind();
        }

        /// <summary>Samples the skinned vertices and creates the attachments. Safe to call again after the source changed.</summary>
        public void Bind()
        {
            Unbind();
            if (_body == null || !_body.IsReady || Source == null || Source.sharedMesh == null) return;
            if (_baked == null) _baked = new Mesh { name = "SkinnedSoftBodyDriver_baked" };
            Source.BakeMesh(_baked, true);
            _baked.GetVertices(_bakedVertices);
            int every = Mathf.Max(1, SampleEvery);
            var used = new HashSet<int>();
            Matrix4x4 sourceToWorld = SourceToWorld();
            for (int v = 0; v < _bakedVertices.Count; v += every)
            {
                Vector3 world = sourceToWorld.MultiplyPoint3x4(_bakedVertices[v]);
                _scratch.Clear();
                if (_body.FindParticlesNear(world, SearchRadius, _scratch, false) == 0) continue;
                int particle = _scratch[0];
                if (!used.Add(particle)) continue;
                _body.AddAttachment(particle, world, Mathf.Max(0f, Compliance), Mathf.Clamp01(Weight), _owner, 0f);
                _pairs.Add(new Pair { Particle = particle, Vertex = v });
            }
            IsBound = _pairs.Count > 0;
        }

        public void OnPatientReset() { Bind(); }

        public void Unbind()
        {
            if (_body != null && _body.State != null) _body.RemoveAttachments(_owner);
            _pairs.Clear();
            IsBound = false;
        }

        /// <summary>BakeMesh with scale applied gives vertices in the renderer's local frame without its scale, so only position and rotation remain.</summary>
        private Matrix4x4 SourceToWorld() => Matrix4x4.TRS(Source.transform.position, Source.transform.rotation, Vector3.one);

        private void FixedUpdate()
        {
            long fcStart = Surgeo.Runtime.FrameCost.Begin();
            try
            {
                if (!IsBound || _body == null || _body.State == null || Source == null) return;
                Source.BakeMesh(_baked, true);
                _baked.GetVertices(_bakedVertices);
                Matrix4x4 toWorld = SourceToWorld();
                Matrix4x4 worldToSim = _body.WorldToSim;
                SoftBodyState state = _body.State;
                int capacity = state.ParticleCapacity;
                if (_targetByParticle.Length < capacity)
                {
                    _targetByParticle = new Vec3[capacity];
                    _hasTarget = new bool[capacity];
                }
                System.Array.Clear(_hasTarget, 0, _hasTarget.Length);
                for (int i = 0; i < _pairs.Count; i++)
                {
                    Pair pair = _pairs[i];
                    if (pair.Vertex >= _bakedVertices.Count || pair.Particle >= state.ParticleCount) continue;
                    Vector3 world = toWorld.MultiplyPoint3x4(_bakedVertices[pair.Vertex]);
                    _targetByParticle[pair.Particle] = CoreConvert.ToVec3(worldToSim.MultiplyPoint3x4(world));
                    _hasTarget[pair.Particle] = true;
                }
                // Attachments are uploaded to the solver every step anyway, so writing the targets in place costs nothing extra.
                var att = state.Attachments;
                for (int i = 0; i < att.Count; i++)
                {
                    ref AttachmentConstraintData a = ref att.Items[i];
                    if (a.Owner != _owner || a.Particle < 0 || a.Particle >= _hasTarget.Length || !_hasTarget[a.Particle]) continue;
                    a.Target = _targetByParticle[a.Particle];
                }
                _body.Solver?.Wake();
            }
            finally { Surgeo.Runtime.FrameCost.End("Script SkinnedSoftBodyDriver FixedUpdate", fcStart); }
        }

        private void OnDestroy()
        {
            if (_baked != null) Destroy(_baked);
        }
    }
}
