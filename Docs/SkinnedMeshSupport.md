# Skinned (animated) meshes and soft bodies

Surgeo simulates a soft body from a static source mesh. An animated character or organ (a SkinnedMeshRenderer driven
by an Animator: breathing, a heartbeat, a limb that moves) can still be combined with the simulation. This page
describes the supported setup, what it does and what it does not do.

## What is supported

`SkinnedSoftBodyDriver` (Assets/Surgeo/SurgeryDemo/Patient/SkinnedSoftBodyDriver.cs) lets an animated mesh pull a
soft body along:

1. The soft body is generated from the model in its bind pose (the same mesh the SkinnedMeshRenderer uses, or any
   mesh that occupies the same space) with the usual SoftBodyObject workflow.
2. A SkinnedMeshRenderer with the animation stays in the scene, usually as a hidden copy (the driver hides it at
   Start when `HideSource` is on). It must sit at the same world pose as the soft body's bind pose.
3. At Start the driver bakes the skinned pose (`SkinnedMeshRenderer.BakeMesh`), takes every Nth vertex
   (`SampleEvery`) and binds it to the nearest particle within `SearchRadius` through
   `SoftBodyObject.AddAttachment` (one attachment per particle, owner id unique to the driver).
4. Every FixedUpdate it bakes the pose again and writes the new world positions of the sampled vertices into the
   attachment targets. The XPBD solver then pulls the particles toward the animated pose with the given compliance and
   weight, while distance, bending and volume constraints, collisions, grabs and cuts keep working on top.

The result is a hybrid: the animation sets the coarse motion, the simulation adds contact, deformation under the
hands and tools, tearing and cutting. Cut particles keep their attachments (particle indices are stable), so an
animated body that has been cut keeps following the animation on both sides of the incision.

Tuning:

* `Compliance` 1e-6 to 1e-5 m/N follows the animation tightly; 1e-4 and above lets the tissue lag and jiggle.
* `Weight` scales the correction (0.6 by default). A weight of 1 with zero compliance makes the sampled particles
  rigidly follow the animation; contact with them then behaves like a kinematic object.
* `SampleEvery` 4 to 8 keeps the attachment count low on Quest (attachments cost about the same as distance
  constraints). Sample every vertex only for small meshes.
* A sampled particle is any particle, surface or interior; interior particles are reached only when a skinned vertex
  happens to be within `SearchRadius` of them, so volume bodies are effectively driven through their surface.

## What is not supported

* Bone weights are not transferred to the simulation. The soft body does not know about the skeleton; it only sees
  the baked vertex positions. Large rotations of a limb therefore stretch the constraints between driven and free
  particles until the free ones catch up (increase `Weight`, lower `Compliance`, or sample more vertices).
* The render mesh of the soft body is the one the pipeline bound to the particles; the original SkinnedMeshRenderer
  is only a pose source. Blend shapes and skin shaders on the original renderer do not carry over automatically
  (assign the same material to the soft body's MeshRenderer).
* Baking a skinned mesh every physics step costs a skinning pass on the CPU. On Quest keep the driven meshes small
  (a few thousand vertices) or bake at a lower rate by disabling the driver on alternate steps.
* Two way coupling (the simulation moving the bones) is out of scope.

## Alternative for rigid articulation

When the animated part is rigid (a jaw, a bone), do not drive a soft body at all: give the SoftBodyObject
`SimulationMode.Rigid` (it becomes a MeshCollider + Rigidbody) and animate its transform, or attach it to the
animated bone as a kinematic rigidbody. Soft bodies collide with it like with any other collider.
