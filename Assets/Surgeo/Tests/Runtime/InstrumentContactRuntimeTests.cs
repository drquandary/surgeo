using System;
using System.Collections;
using NUnit.Framework;
using Surgeo.Runtime;
using Surgeo.Runtime.Contact;
using Surgeo.Runtime.Laparoscopy;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.SceneManagement;
#if UNITY_EDITOR
using UnityEditor.SceneManagement;
#endif

namespace Surgeo.Tests
{
    public sealed class InstrumentContactRuntimeTests
    {
        GameObject _tissue, _tool;
        [UnitySetUp]
        public IEnumerator IsolateFixture()
        {
            var old = SceneManager.GetActiveScene();
            if (old.path.StartsWith("Assets/Surgeo/"))
            {
                SceneManager.SetActiveScene(SceneManager.CreateScene("Contact geometry fixtures"));
                yield return SceneManager.UnloadSceneAsync(old);
            }
        }
        [TearDown] public void Cleanup() { if (_tool != null) UnityEngine.Object.DestroyImmediate(_tool); if (_tissue != null) UnityEngine.Object.DestroyImmediate(_tissue); }
        [UnityTest]
        public IEnumerator LegacyFullBodySceneRetainsAvailableSolidInstruments()
        {
            const string path="Assets/Surgeo/Scenes/FullBodyAppendectomy.unity";
#if UNITY_EDITOR
            yield return EditorSceneManager.LoadSceneAsyncInPlayMode(path,new LoadSceneParameters(LoadSceneMode.Single));
#else
            yield return SceneManager.LoadSceneAsync(path);
#endif
            float limit=Time.realtimeSinceStartup+90f;
            bool ready=false;
            while(!ready && Time.realtimeSinceStartup<limit)
            {
                ready=true;
                foreach(var body in UnityEngine.Object.FindObjectsByType<SoftBodyObject>(FindObjectsSortMode.None))
                    if(body.isActiveAndEnabled && !body.IsRigid && !body.IsReady) ready=false;
                if(!ready) yield return null;
            }
            Assert.That(ready,Is.True,"Legacy anatomy generation must finish.");
            for(int i=0;i<5;i++) yield return new WaitForFixedUpdate();
            InstrumentContactWorld.Instance.Discover();
            var tools=UnityEngine.Object.FindObjectsByType<RigidInstrumentContact>(FindObjectsSortMode.None);
            Assert.That(tools.Length,Is.GreaterThanOrEqualTo(5));
            foreach(var tool in tools)
            {
                tool.Enforce(); Assert.That(tool.Faulted,Is.False,tool.name+": "+tool.Obstruction);
            }
        }
        TissueCollisionSurface Solid(Vector3 position, Vector3 scale)
        {
            _tissue = GameObject.CreatePrimitive(PrimitiveType.Cube); _tissue.name = "Imported solid test anatomy";
            _tissue.transform.position = position; _tissue.transform.localScale = scale;
            var surface = _tissue.AddComponent<TissueCollisionSurface>(); surface.Refresh(1); return surface;
        }
        LaparoscopicPort Port()
        {
            _tool = new GameObject("test port"); var port = _tool.AddComponent<LaparoscopicPort>();
            var tip = new GameObject("tip"); tip.transform.SetParent(_tool.transform, false); port.Tip = tip.transform;
            return port;
        }
        [TestCase(0.002f)] [TestCase(0.025f)]
        public void FastInsertionCannotTunnelAcrossThinOrThickAnatomy(float thickness)
        {
            Solid(Vector3.forward * 0.12f, new Vector3(.06f, .06f, thickness)); var port = Port();
            Assert.That(port.Apply(PortInput.At(.06f)), Is.True); port.Apply(PortInput.At(.24f));
            Assert.That(port.Applied.Insertion, Is.LessThan(.12f - thickness * .5f));
            Assert.That(port.GetComponent<LaparoscopicContact>().Blocked, Is.True);
            Assert.That(Vector3.Distance(port.Pivot, port.Tip.position), Is.EqualTo(port.Applied.Insertion).Within(1e-6f));
        }
        [Test]
        public void ShaftCollisionBlocksRotationEvenWhenTipIsClear()
        {
            Solid(new Vector3(.024f, 0, .07f), new Vector3(.008f, .016f, .025f)); var port = Port();
            port.Apply(PortInput.At(.16f)); var request = PortInput.At(.16f); request.Yaw = 30f; port.Apply(request);
            Assert.That(port.Applied.Yaw, Is.LessThan(30f));
            Assert.That(port.GetComponent<LaparoscopicContact>().Blocked, Is.True);
        }
        [Test]
        public void WorkingJawsArePartOfTheContactEnvelope()
        {
            Solid(Vector3.forward * .14f, Vector3.one * .02f); var port = Port();
            var instrument = _tool.AddComponent<LaparoscopicInstrument>(); instrument.Port = port; instrument.JawLength = .016f;
            port.Apply(PortInput.At(.13f));
            Assert.That(port.Applied.Insertion, Is.LessThan(.13f - .014f));
        }
        [Test]
        public void RetractionIsAllowedAfterBlockedInsertion()
        {
            Solid(Vector3.forward * .12f, Vector3.one * .025f); var port = Port();
            port.Apply(PortInput.At(.18f)); port.Apply(PortInput.At(.055f));
            Assert.That(port.Applied.Insertion, Is.EqualTo(.055f).Within(1e-5f));
        }
        [Test]
        public void TrackingLossCannotLeaveAVisibleToolInsideMovingAnatomy()
        {
            Solid(new Vector3(.08f,0,.1f),Vector3.one*.025f); var port=Port();
            var visual=GameObject.CreatePrimitive(PrimitiveType.Sphere); visual.transform.SetParent(port.Tip,false);
            visual.transform.localScale=Vector3.one*.003f; var renderer=visual.GetComponent<Renderer>();
            port.Apply(PortInput.At(.14f)); Assert.That(renderer.enabled,Is.True);
            var lost=port.Input; lost.Tracked=false; port.Apply(lost);
            Assert.That(port.HasTracking,Is.False); Assert.That(renderer.enabled,Is.False);
            _tissue.transform.position=Vector3.forward*.1f;
            Assert.That(port.Apply(PortInput.At(.14f)),Is.True);
            Assert.That(renderer.enabled,Is.True); Assert.That(port.Applied.Insertion,Is.LessThan(.1f));
            var shapes=new ToolCapsule[3]; var guard=port.GetComponent<LaparoscopicContact>();
            Assert.That(InstrumentContactWorld.Instance.Overlaps(shapes,guard.Geometry(port.Applied,shapes),out var obstruction,out _,port.transform),Is.False,obstruction);
        }
        [Test]
        public void TransformedImportedMeshUsesWorldGeometry()
        {
            var surface = Solid(new Vector3(.1f, .2f, .3f), new Vector3(.03f, .01f, .06f));
            _tissue.transform.rotation = Quaternion.Euler(20, 40, 10); surface.Refresh(2);
            var capsule = new ToolCapsule(_tissue.transform.TransformPoint(Vector3.left), _tissue.transform.TransformPoint(Vector3.right), .002f);
            Assert.That(surface.Overlaps(capsule, 0, out _, out _), Is.True);
        }
        [Test]
        public void SweptShapeTraversalAgreesWithExactTriangleDistances()
        {
            var surface=Solid(new Vector3(.012f,-.006f,.028f),new Vector3(.035f,.024f,.046f));
            _tissue.transform.rotation=Quaternion.Euler(19,33,11); surface.CheckInterior=false; surface.Refresh(2);
            var mesh=_tissue.GetComponent<MeshFilter>().sharedMesh; var vertices=mesh.vertices; var indices=mesh.triangles;
            for(int i=0;i<vertices.Length;i++) vertices[i]=_tissue.transform.TransformPoint(vertices[i]);
            var random=new System.Random(1483); int hits=0,misses=0;
            for(int sample=0;sample<400;sample++)
            {
                Vector3 Point()=>new Vector3((float)random.NextDouble()*.16f-.08f,(float)random.NextDouble()*.12f-.06f,(float)random.NextDouble()*.16f-.05f);
                var shape=new ToolCapsule(Point(),Point(),.0002f+(float)random.NextDouble()*.006f);
                if(sample%8==0) shape.B=shape.A;
                bool expected=false;
                for(int k=0;k<indices.Length;k+=3)
                    expected|=ContactGeometry.SegmentTriangleDistance(shape.A,shape.B,vertices[indices[k]],vertices[indices[k+1]],vertices[indices[k+2]],out _) < shape.Radius+.00025f;
                if(expected) hits++; else misses++;
                Assert.That(surface.Overlaps(shape,.00025f,out _,out _),Is.EqualTo(expected),"Swept sample "+sample);
            }
            Assert.That(hits,Is.GreaterThan(20)); Assert.That(misses,Is.GreaterThan(20));
        }
        [Test]
        public void TransformChangesInvalidateContactWithinTheSameQueryEpoch()
        {
            var surface=Solid(Vector3.forward*.2f,Vector3.one*.02f);
            var capsule=new ToolCapsule(Vector3.zero,Vector3.forward*.12f,.002f);
            Assert.That(surface.Overlaps(capsule,0,out _,out _),Is.False);
            _tissue.transform.position=Vector3.forward*.08f; surface.Refresh(1);
            Assert.That(surface.Overlaps(capsule,0,out _,out _),Is.True);
        }
        [Test]
        public void MirroredSolidStillRejectsAnInstrumentWhollyInside()
        {
            var surface=Solid(Vector3.zero,new Vector3(-.1f,.1f,.1f));
            Assert.That(surface.Overlaps(new ToolCapsule(Vector3.zero,Vector3.one*.01f,.001f),0,out _,out _),Is.True);
        }
        [Test]
        public void AStationaryPortWithdrawsWhenAnatomyMovesIntoItsShaft()
        {
            Solid(Vector3.forward*.2f,Vector3.one*.025f); var port=Port();
            port.Apply(PortInput.At(.14f)); _tissue.transform.position=Vector3.forward*.1f;
            port.Apply(PortInput.At(.14f));
            Assert.That(port.Applied.Insertion,Is.LessThan(.0875f));
            Assert.That(port.GetComponent<LaparoscopicContact>().HasSafePose,Is.True);
        }
        [Test]
        public void RigidInstrumentIsCorrectedBeforeAnOverlappingSpawnIsShown()
        {
            Solid(Vector3.forward*.12f,Vector3.one*.04f);
            _tool=GameObject.CreatePrimitive(PrimitiveType.Sphere); _tool.transform.position=Vector3.forward*.12f; _tool.transform.localScale=Vector3.one*.004f;
            var body=_tool.AddComponent<Rigidbody>(); body.isKinematic=true;
            var guard=_tool.AddComponent<RigidInstrumentContact>(); guard.Enforce();
            var shape=new[] { RigidInstrumentContact.Shape(_tool.GetComponent<Collider>()) };
            Assert.That(guard.Faulted,Is.False);
            Assert.That(InstrumentContactWorld.Instance.Overlaps(shape,1,out _,out _,_tool.transform),Is.False);
            Assert.That(guard.Blocks,Is.GreaterThan(0));
        }
        [Test]
        public void RigidInstrumentIsCorrectedWhenMovingAnatomyEnclosesIt()
        {
            Solid(Vector3.forward*.2f,Vector3.one*.04f);
            _tool=GameObject.CreatePrimitive(PrimitiveType.Sphere); _tool.transform.position=Vector3.forward*.06f; _tool.transform.localScale=Vector3.one*.004f;
            var body=_tool.AddComponent<Rigidbody>(); body.isKinematic=true;
            var guard=_tool.AddComponent<RigidInstrumentContact>(); guard.Enforce();
            _tissue.transform.position=Vector3.forward*.06f; guard.Enforce();
            var shape=new[] { RigidInstrumentContact.Shape(_tool.GetComponent<Collider>()) };
            Assert.That(guard.Faulted,Is.False);
            Assert.That(InstrumentContactWorld.Instance.Overlaps(shape,1,out _,out _,_tool.transform),Is.False);
        }
        [Test]
        public void FullRotationTestsTheArcRatherThanAChordBetweenEndpoints()
        {
            Solid(Vector3.right*.04f,Vector3.one*.012f);
            _tool=GameObject.CreatePrimitive(PrimitiveType.Cube); _tool.transform.localScale=new Vector3(.004f,.004f,.12f);
            var body=_tool.AddComponent<Rigidbody>(); body.isKinematic=true;
            var guard=_tool.AddComponent<RigidInstrumentContact>(); guard.Enforce();
            body.rotation=Quaternion.Euler(0,180,0); _tool.transform.rotation=body.rotation; guard.Enforce();
            Assert.That(guard.Blocks,Is.GreaterThan(0));
            Assert.That(Quaternion.Angle(Quaternion.identity,body.rotation),Is.LessThan(85f));
        }
        [Test]
        public void GeometryPublicationInvalidatesADeformedMeshWithoutChangingItsIdentity()
        {
            var surface=Solid(Vector3.forward*.2f,Vector3.one*.02f);
            var original=_tissue.GetComponent<MeshFilter>().sharedMesh; var mesh=UnityEngine.Object.Instantiate(original);
            _tissue.GetComponent<MeshFilter>().sharedMesh=mesh; surface.DynamicMesh=true; surface.Refresh(2);
            var positions=mesh.vertices; for(int i=0;i<positions.Length;i++) positions[i]+=Vector3.back*6f;
            mesh.vertices=positions; surface.GeometryChanged(); surface.Refresh(2);
            Assert.That(surface.Overlaps(new ToolCapsule(Vector3.zero,Vector3.forward*.12f,.002f),0,out _,out _),Is.True);
            UnityEngine.Object.DestroyImmediate(mesh);
        }
        [Test]
        public void WholeToolInsideVolumeCannotBeAccepted()
        {
            var surface = Solid(Vector3.zero, Vector3.one * .1f);
            Assert.That(surface.Overlaps(new ToolCapsule(Vector3.zero, Vector3.one * .01f, .001f), 0, out _, out _), Is.True);
        }
        [Test]
        public void InwardWoundCavityLeavesItsEmptyInteriorAvailable()
        {
            var surface = Solid(Vector3.zero, Vector3.one * .2f);
            var mesh = UnityEngine.Object.Instantiate(_tissue.GetComponent<MeshFilter>().sharedMesh); var triangles = mesh.triangles;
            for (int i = 0; i < triangles.Length; i += 3) { int v = triangles[i]; triangles[i] = triangles[i+1]; triangles[i+1] = v; }
            mesh.triangles = triangles; _tissue.GetComponent<MeshFilter>().sharedMesh = mesh; surface.Refresh(2);
            Assert.That(surface.Overlaps(new ToolCapsule(Vector3.zero, Vector3.one * .01f, .001f), 0, out _, out _), Is.False);
            Assert.That(surface.Overlaps(new ToolCapsule(Vector3.zero, Vector3.right * .15f, .001f), 0, out _, out _), Is.True);
            UnityEngine.Object.DestroyImmediate(mesh);
        }
        [Test]
        public void OpeningIntentCannotTurnContactDrivenJawMotionIntoACut()
        {
            Assert.That(LaparoscopicInstrument.MayCut(true,true,.25f,.8f,false),Is.False);
            Assert.That(LaparoscopicInstrument.MayCut(true,true,.25f,.8f,true),Is.True);
            var port=Port(); var instrument=_tool.AddComponent<LaparoscopicInstrument>(); instrument.Port=port; instrument.Mode=LaparoscopicToolMode.Scissors;
            var shapes=new ToolCapsule[3]; var contact=_tool.GetComponent<LaparoscopicContact>();
            port.Input=PortInput.At(.08f); port.Input.Closure=1f; var actual=port.Input; actual.Closure=.5f;
            contact.Geometry(actual,shapes); Assert.That(shapes[1].CutDepth,Is.GreaterThan(0f));
            port.Input.Closure=0f; contact.Geometry(actual,shapes);
            Assert.That(shapes[1].CutDepth,Is.Zero); Assert.That(shapes[2].CutDepth,Is.Zero);
        }
        [Test]
        public void HidingAnatomyDoesNotRemoveItsPhysicalContact()
        {
            Solid(Vector3.forward*.12f,Vector3.one*.02f); var port=Port();
            _tissue.GetComponent<Renderer>().enabled=false;
            Assert.That(port.Apply(PortInput.At(.18f)),Is.True);
            Assert.That(port.Applied.Insertion,Is.LessThan(.11f));
            Assert.That(port.GetComponent<LaparoscopicContact>().Blocked,Is.True);
        }
        [Test]
        public void DeactivatedSurfaceReleasesContactAndRegistry()
        {
            var surface = Solid(Vector3.forward * .12f, Vector3.one * .02f); var port = Port();
            port.Apply(PortInput.At(.18f)); _tissue.SetActive(false); port.Apply(PortInput.At(.18f));
            Assert.That(port.Applied.Insertion, Is.EqualTo(.18f).Within(1e-5f));
            Assert.That(surface.Participates, Is.False);
        }
        [Test]
        public void UnreadableAnatomyBlocksMovementInsteadOfLosingItsCollision()
        {
            var surface=Solid(Vector3.forward*.12f,Vector3.one*.02f);
            var mesh=UnityEngine.Object.Instantiate(_tissue.GetComponent<MeshFilter>().sharedMesh);
            try
            {
                _tissue.GetComponent<MeshFilter>().sharedMesh=mesh; mesh.UploadMeshData(true);
                surface.GeometryChanged(); var port=Port();
                Assert.That(port.Apply(PortInput.At(.06f)),Is.True,"Unrelated unavailable geometry must not disable a distant safe tool.");
                Assert.That(port.Apply(PortInput.At(.18f)),Is.True);
                Assert.That(port.Applied.Insertion,Is.LessThan(.11f),"The tool must stop before entering unavailable anatomy.");
                Assert.That(port.GetComponent<LaparoscopicContact>().Blocked,Is.True);
                Assert.That(surface.Failure,Does.Contain("readable"));
                _tissue.transform.position=Vector3.forward*.025f;
                Assert.That(port.Apply(PortInput.At(.18f)),Is.False,"An unsafe initial region still fails closed.");
                Assert.That(port.HasTracking,Is.False);
            }
            finally { UnityEngine.Object.DestroyImmediate(mesh); }
        }
        [Test]
        public void OriginalCollisionMeshSurvivesAReplacementByAnUnreadableDrawingBatch()
        {
            var surface=Solid(Vector3.forward*.12f,Vector3.one*.02f);
            surface.AuthoredMesh=_tissue.GetComponent<MeshFilter>().sharedMesh;
            var batch=new Mesh();
            try
            {
                batch.vertices=new[] { Vector3.one*100,Vector3.one*100+Vector3.up,Vector3.one*100+Vector3.right }; batch.triangles=new[] {0,1,2}; batch.UploadMeshData(true);
                _tissue.GetComponent<MeshFilter>().sharedMesh=batch; surface.Refresh(2);
                Assert.That(surface.Ready,Is.True); Assert.That(surface.Failure,Is.Null);
                Assert.That(surface.Overlaps(new ToolCapsule(Vector3.zero,Vector3.forward*.18f,.002f),0,out _,out _),Is.True);
            }
            finally { UnityEngine.Object.DestroyImmediate(batch); }
        }
        [Test]
        public void InvalidInstrumentNumbersAreRejected()
        {
            var shape=new[] { new ToolCapsule(Vector3.zero,new Vector3(float.NaN,0,.1f),.002f) };
            Assert.That(InstrumentContactWorld.Instance.Overlaps(shape,1,out var reason,out _),Is.True);
            Assert.That(reason,Does.Contain("Invalid instrument"));
        }
        [Test]
        public void AToolWithoutSolidGeometryIsUnavailableRatherThanPassingItsAudit()
        {
            _tool=new GameObject("unsupported tool"); _tool.AddComponent<Rigidbody>().isKinematic=true;
            var guard=_tool.AddComponent<RigidInstrumentContact>(); guard.Enforce();
            Assert.That(guard.Faulted,Is.True);
            Assert.That(guard.Geometry(new ToolCapsule[3]),Is.LessThan(0));
        }
        [TestCase(true)] [TestCase(false)]
        public void OnlyTheDeclaredActiveScalpelBladeHasABoundedWorkingEdge(bool requireHeld)
        {
            _tool=new GameObject("legacy scalpel fixture"); var body=_tool.AddComponent<Rigidbody>(); body.isKinematic=true;
            var handle=_tool.AddComponent<CapsuleCollider>(); handle.direction=2; handle.height=.1f; handle.radius=.006f; handle.center=Vector3.back*.02f;
            var blade=new GameObject("working blade"); blade.transform.SetParent(_tool.transform,false); blade.transform.localPosition=Vector3.forward*.06f;
            var collider=blade.AddComponent<BoxCollider>(); collider.size=new Vector3(.0015f,.012f,.04f); collider.center=Vector3.down*.002f;
            var scalpel=_tool.AddComponent<ScalpelTool>(); scalpel.RequireHeld=requireHeld;
            scalpel.BladeBase=new GameObject("base").transform; scalpel.BladeBase.SetParent(_tool.transform,false); scalpel.BladeBase.localPosition=new Vector3(0,-.008f,.04f);
            scalpel.BladeTip=new GameObject("tip").transform; scalpel.BladeTip.SetParent(_tool.transform,false); scalpel.BladeTip.localPosition=new Vector3(0,-.008f,.08f);
            var guard=_tool.AddComponent<RigidInstrumentContact>(); var shapes=new ToolCapsule[2]; Assert.That(guard.Geometry(shapes),Is.EqualTo(2));
            Assert.That(shapes[0].CutDepth,Is.Zero,"The handle remains solid while the blade is active.");
            Assert.That(shapes[1].CutDepth,Is.EqualTo(requireHeld ? 0 : .0012f));
            if(!requireHeld) { Assert.That(shapes[1].ToolId,Is.EqualTo(scalpel.ToolId)); Assert.That(shapes[1].Kind,Is.EqualTo(SurgicalToolKind.Scalpel)); }
        }
        [UnityTest]
        public IEnumerator LegacyInteractionCallbacksObserveTheClampedPose()
        {
            Solid(Vector3.forward*.12f,new Vector3(.04f,.04f,.003f));
            _tool=GameObject.CreatePrimitive(PrimitiveType.Sphere); _tool.transform.localScale=Vector3.one*.004f; _tool.transform.position=Vector3.forward*.06f;
            var body=_tool.AddComponent<Rigidbody>(); body.isKinematic=true;
            var guard=_tool.AddComponent<RigidInstrumentContact>(); guard.Enforce();
            var witness=_tool.AddComponent<ContactInteractionWitness>(); witness.Body=body;
            body.position=Vector3.forward*.2f; _tool.transform.position=body.position;
            yield return new WaitForFixedUpdate();
            Assert.That(witness.Samples,Is.GreaterThan(0));
            Assert.That(witness.Position.z,Is.LessThan(.12f),"A cut callback must never receive the requested pose beyond solid anatomy.");
        }
        [UnityTest]
        public IEnumerator GraspTractionMovesLiveTissueAndEveryFinalJawPoseStaysClear()
        {
            Vector3 gravity=Physics.gravity; Physics.gravity=Vector3.zero;
            var mesh=CoreConvert.ToUnityMesh(Surgeo.Core.Geometry.ProceduralMeshes.IcoSphere(.018f,2,"grasp contact fixture"));
            try
            {
                _tissue=new GameObject("live grasp fixture"); _tissue.SetActive(false); _tissue.transform.position=Vector3.forward*.13f;
                _tissue.AddComponent<MeshFilter>().sharedMesh=mesh; _tissue.AddComponent<MeshRenderer>();
                var body=_tissue.AddComponent<SoftBodyObject>(); body.Mode=Surgeo.Core.Deformable.SimulationMode.Surface;
                body.Resolution=Surgeo.Core.Deformable.ResolutionPreset.Low; body.Quality=Surgeo.Core.Deformable.QualityPreset.QuestLow;
                body.CollisionLayers=0; body.SimulateWhenInvisible=true; Assert.That(body.Generate(mesh).Success,Is.True);
                _tissue.SetActive(true); var port=Port();
                var grasp=_tool.AddComponent<LaparoscopicInstrument>(); grasp.Port=port; grasp.Mode=LaparoscopicToolMode.Grasper; grasp.BreakForce=0;
                var pose=PortInput.At(.098f); pose.Closure=1; port.Apply(pose);
                for(int i=0;i<20 && !grasp.IsGripping;i++) yield return new WaitForFixedUpdate();
                Assert.That(grasp.IsGripping,Is.True,"Contact must attach the actual live body.");
                Vector3 initial=Vector3.zero; for(int i=0;i<body.State.ParticleCount;i++) initial+=body.GetParticleWorldPosition(i); initial/=body.State.ParticleCount;
                float start=port.Applied.Insertion; var shapes=new ToolCapsule[3];
                for(int step=1;step<=40;step++)
                {
                    pose.Insertion=start-step*.00025f; port.Input=pose; yield return new WaitForFixedUpdate();
                    Assert.That(port.HasTracking,Is.True);
                    var contact=port.GetComponent<LaparoscopicContact>();
                    Assert.That(InstrumentContactWorld.Instance.Overlaps(shapes,contact.Geometry(port.Applied,shapes),out var obstruction,out _,port.transform),Is.False,obstruction);
                }
                Vector3 final=Vector3.zero; for(int i=0;i<body.State.ParticleCount;i++) final+=body.GetParticleWorldPosition(i); final/=body.State.ParticleCount;
                Assert.That(final.z,Is.LessThan(initial.z-.003f),"A collision-safe grip must transmit traction to the specimen.");
            }
            finally { Physics.gravity=gravity; UnityEngine.Object.DestroyImmediate(mesh); }
        }
        [Test]
        public void OppositeJawContactCanGraspWithoutPenetratingTheBody()
        {
            var mesh=CoreConvert.ToUnityMesh(Surgeo.Core.Geometry.ProceduralMeshes.IcoSphere(.004f,2,"opposite jaw fixture"));
            try
            {
                _tissue=new GameObject("opposite jaw tissue"); _tissue.SetActive(false);
                _tissue.transform.position=new Vector3(0,-.011f,.105f);
                _tissue.AddComponent<MeshFilter>().sharedMesh=mesh; _tissue.AddComponent<MeshRenderer>();
                var body=_tissue.AddComponent<SoftBodyObject>(); body.Mode=Surgeo.Core.Deformable.SimulationMode.Surface;
                body.CollisionLayers=0; body.SimulateWhenInvisible=true;
                Assert.That(body.Generate(mesh).Success,Is.True); _tissue.SetActive(true);
                var port=Port(); var grasp=_tool.AddComponent<LaparoscopicInstrument>();
                grasp.Port=port; grasp.Mode=LaparoscopicToolMode.Grasper; grasp.BreakForce=0;
                var pose=PortInput.At(.09f); port.Apply(pose);
                var guard=port.GetComponent<LaparoscopicContact>(); var shapes=new ToolCapsule[3];
                int count=guard.Geometry(port.Applied,shapes);
                Assert.That(InstrumentContactWorld.Instance.Overlaps(shapes,count,out var obstruction,out _,port.transform),Is.False,obstruction);
                // The old single-jaw probe points into positive Y; this body is on the opposite side.
                Assert.That(shapes[1].B.y,Is.GreaterThan(0));
                pose.Closure=1; port.Input=pose; grasp.Step(Time.fixedDeltaTime);
                Assert.That(grasp.IsGripping,Is.True,"A physical contact on jaw B must be eligible for grasping.");
                Assert.That(grasp.HeldBody,Is.SameAs(body));
                Assert.That(InstrumentContactWorld.Instance.Overlaps(shapes,guard.Geometry(port.Applied,shapes),out obstruction,out _,port.transform),Is.False,obstruction);
            }
            finally { UnityEngine.Object.DestroyImmediate(mesh); }
        }
        [Test]
        public void SingularAnatomyBlocksAndCanRecoverWithinTheSameQueryEpoch()
        {
            var surface=Solid(Vector3.forward*.12f,Vector3.one*.02f);
            _tissue.transform.localScale=Vector3.zero; surface.Refresh(1);
            Assert.That(surface.Failure,Does.Contain("singular"));
            _tissue.transform.localScale=Vector3.one*.02f; surface.Refresh(1);
            Assert.That(surface.Ready,Is.True); Assert.That(surface.Failure,Is.Null);
            Assert.That(surface.Overlaps(new ToolCapsule(Vector3.zero,Vector3.forward*.18f,.002f),0,out _,out _),Is.True);
        }
        [Test]
        public void NonfiniteAnatomyVerticesDoNotCreateAnEmptyContactSurface()
        {
            var surface=Solid(Vector3.forward*.12f,Vector3.one*.02f);
            var mesh=UnityEngine.Object.Instantiate(_tissue.GetComponent<MeshFilter>().sharedMesh);
            try
            {
                _tissue.GetComponent<MeshFilter>().sharedMesh=mesh; var vertices=mesh.vertices;
                vertices[0]=new Vector3(float.PositiveInfinity,0,0); mesh.vertices=vertices;
                surface.GeometryChanged(); surface.Refresh(1);
                Assert.That(surface.Failure,Does.Contain("nonfinite"));
                Assert.That(InstrumentContactWorld.Instance.Overlaps(new[] {new ToolCapsule(Vector3.zero,Vector3.forward*.18f,.002f)},1,out _,out _),Is.True);
            }
            finally { UnityEngine.Object.DestroyImmediate(mesh); }
        }
        [Test]
        public void RigidAndScriptedInstrumentsShareTheSameBlockingRule()
        {
            Solid(Vector3.forward * .12f, new Vector3(.04f,.04f,.003f));
            _tool = GameObject.CreatePrimitive(PrimitiveType.Capsule); _tool.transform.localScale = new Vector3(.004f,.016f,.004f);
            _tool.transform.position = Vector3.forward * .06f;
            var body = _tool.AddComponent<Rigidbody>(); body.isKinematic = true;
            var guard = _tool.AddComponent<RigidInstrumentContact>(); guard.Enforce();
            body.position = Vector3.forward * .20f; _tool.transform.position = body.position; guard.Enforce();
            Assert.That(guard.Blocks, Is.GreaterThan(0)); Assert.That(body.position.z, Is.LessThan(.12f));
        }
        [Test]
        public void TubeHasCurvatureTaperAndCompleteRestTextureCoordinates()
        {
            _tool = new GameObject("tube frame"); var tube = new AnatomicTubeMesh("quality test");
            try
            {
                tube.Update(_tool.transform, Vector3.zero, Vector3.up * .05f, Vector3.right * .006f, .003f, .7f, new bool[3], 0, 1, Vector3.zero);
                Assert.That(tube.Mesh.vertexCount, Is.GreaterThan(2000));
                Assert.That(tube.Mesh.uv.Length, Is.EqualTo(tube.Mesh.vertexCount)); Assert.That(tube.Mesh.uv2.Length, Is.EqualTo(tube.Mesh.vertexCount));
                Assert.That(tube.Mesh.bounds.max.x, Is.GreaterThan(.008f));
                foreach (var normal in tube.Mesh.normals) Assert.That(normal.magnitude, Is.EqualTo(1f).Within(.001f));
            }
            finally { UnityEngine.Object.DestroyImmediate(tube.Mesh); }
        }
        [TestCase(0f)] [TestCase(.002f)] [TestCase(.05f)]
        public void SegmentTriangleDistanceHandlesContactAndSeparation(float offset)
        {
            float distance = ContactGeometry.SegmentTriangleDistance(new Vector3(0,0,offset), new Vector3(.01f,0,offset),
                new Vector3(-1,-1,0), new Vector3(1,-1,0), new Vector3(0,1,0), out _);
            Assert.That(distance, Is.EqualTo(offset).Within(1e-5f));
        }
    }
    public sealed class ContactInteractionWitness : MonoBehaviour
    {
        public Rigidbody Body; public Vector3 Position; public int Samples;
        void FixedUpdate() { Position=Body.position; Samples++; }
    }
}
