"""Bake the gall bladder's rest-space render field for RestFieldDraw (Surgeo v2 phase 1).

  python rest_field_bake.py Assets/Surgeo/Generated/FullBodyLapChole/GallbladderWall_Mesh.asset \
         Assets/Surgeo/Resources/Surgeo/RestField/GallbladderWall_RestField.bytes [--h 0.25] [--loop 2]

Rebuilds the XPBD wall exactly as LayeredTissueModel.Build does for the lap chole spec (levels 0, 0.4, 0.9 mm, the
shell thickness scale, prisms split by column id), builds a narrow-band SDF in rest space from a Loop-subdivided copy of
the surface (so the drawing is smoother than the 1.7 mm physics triangles), extracts the iso-surface (draw "mesh") and
one surfel per surface voxel (draw "splat"), and binds every point to a tet: four particle ids, clamped barycentric
weights, and the remainder as coordinates in the tet's own edge basis (so the runtime recomputes it from its own rest
positions, whatever the sim space scale). Particle ids are column * 3 + level, the order LayeredTissueModel uses.
"""
import sys, struct, argparse, time, numpy as np, trimesh
from gbmesh import load_asset, Shell
from field import RestField

def tangent(nrm):
    a = np.where(np.abs(nrm[:, :1]) < 0.9, np.array([[1.0, 0, 0]]), np.array([[0, 1.0, 0]]))
    u = np.cross(nrm, a); u /= np.linalg.norm(u, axis=1, keepdims=True)
    return u, np.cross(nrm, u)

def records(sh, tet, w, off, vec_a, vec_b, a_is_normal):
    T = sh.tets[tet]; R = sh.rest
    Dm = np.stack([R[T[:, 1]] - R[T[:, 0]], R[T[:, 2]] - R[T[:, 0]], R[T[:, 3]] - R[T[:, 0]]], 2)
    Di = np.linalg.inv(Dm)
    alpha = np.einsum('nij,nj->ni', Di, off)
    if a_is_normal: A = np.einsum('nji,nj->ni', Dm, vec_a)       # Dm^T n
    else: A = np.einsum('nij,nj->ni', Di, vec_a)                # Dm^-1 u
    B = np.einsum('nij,nj->ni', Di, vec_b)
    rec = np.zeros(len(tet), dtype=[('p', '<i4', 4), ('w', '<f4', 4), ('alpha', '<f4', 3), ('a', '<f4', 3), ('b', '<f4', 3)])
    rec['p'] = T; rec['w'] = w; rec['alpha'] = alpha; rec['a'] = A; rec['b'] = B
    return rec

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('mesh'); ap.add_argument('out')
    ap.add_argument('--h', type=float, default=0.25, help='voxel size, mm')
    ap.add_argument('--loop', type=int, default=2, help='Loop subdivisions of the field source surface (0: the physics surface)')
    ap.add_argument('--radius', type=float, default=1.0, help='surfel radius in voxels')
    a = ap.parse_args()
    t0 = time.time()
    p, t = load_asset(a.mesh)
    sh = Shell(p, t, thickness_scale=True)
    fine = None
    if a.loop > 0:
        pv, pf = trimesh.remesh.subdivide_loop(p, t, iterations=a.loop)
        fine = Shell(pv, pf, thickness_scale=True)
    h = a.h * 1e-3
    F = RestField(sh, h, sdf_shell=fine)
    mv, mf = F.extract_mesh()
    if np.einsum('ij,ij->i', np.cross(mv[mf[:, 0]], mv[mf[:, 1]]), mv[mf[:, 2]]).sum() < 0: mf = mf[:, ::-1].copy()
    fn = np.cross(mv[mf[:, 1]] - mv[mf[:, 0]], mv[mf[:, 2]] - mv[mf[:, 0]])
    mn = np.zeros_like(mv)
    for k in range(3): np.add.at(mn, mf[:, k], fn)
    mn /= np.maximum(np.linalg.norm(mn, axis=1, keepdims=True), 1e-30)
    mt, _ = tangent(mn)
    sp, sn = F.surfels()
    su, sv = tangent(sn)
    mtet, mw, moff = F.embed(mv); stet, sw, soff = F.embed(sp)
    mrec = records(sh, mtet, mw, moff, mn, mt, True)
    srec = records(sh, stet, sw, soff, su, sv, False)
    with open(a.out, 'wb') as f:
        f.write(b'SRF1'); f.write(struct.pack('<ifii', 1, h, len(sh.rest), sh.levels))
        f.write(sh.rest.astype('<f4').tobytes())
        f.write(struct.pack('<ii', len(mrec), mf.size)); f.write(mrec.tobytes()); f.write(mf.astype('<i4').tobytes())
        f.write(struct.pack('<if', len(srec), a.radius * h)); f.write(srec.tobytes())
    print(f"particles {len(sh.rest)}, tets {len(sh.tets)}; field {a.h} mm, {int(F.band.sum())} band voxels; "
          f"mesh {len(mv)} verts {len(mf)} tris; surfels {len(sp)}; {time.time() - t0:.1f} s -> {a.out}")

if __name__ == '__main__':
    main()
