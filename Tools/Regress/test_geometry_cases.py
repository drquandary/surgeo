#!/usr/bin/env python3
"""Fast CPU geometry controls over the independent stored procedure fixtures.

Run from D:/SurgeoWork/Surgeo-world:

    python -I Tools/Regress/test_geometry_cases.py

The test discovers data procedures under Tools/Harness/cases (bench_* fixtures are
not independent procedures), resolves the structure Parts/Path references to
Assets/Surgeo/Generated/BodyParts3D/Meshes, and runs the same geometry checks on
every case.  No case or organ name is used by the geometry code.  The case's
Target field selects the mesh for the local obstacle test.

The stored meshes are source geometry, not a live Unity scene.  If fewer than two
independent procedures have all their stored geometry, the stored-geometry tests
are skipped and the analytic rotation/translation/obstacle controls below still
run.  Those controls have known answers and do not need project data.
"""

import json
import math
import re
import unittest
from pathlib import Path

import numpy as np


ROOT = Path(__file__).resolve().parents[2]
CASE_ROOT = ROOT / "Tools" / "Harness" / "cases"
MESH_ROOT = ROOT / "Assets" / "Surgeo" / "Generated" / "BodyParts3D" / "Meshes"
SAFE_PART = re.compile(r"[A-Za-z0-9_]+")
FJ_PART = re.compile(r"FJ[0-9]+M?")


def read_json(path):
    with path.open("r", encoding="ascii") as handle:
        return json.load(handle)


def structure_part_ids(structure):
    """The mesh names explicitly referenced by one data structure."""
    out = []
    for part in structure.get("Parts", []):
        if isinstance(part, str) and SAFE_PART.fullmatch(part) and part not in out:
            out.append(part)
    for item in structure.get("Path", []):
        if not isinstance(item, str):
            continue
        part = item.split("@", 1)[0]
        if FJ_PART.fullmatch(part) and part not in out:
            out.append(part)
    return out


def load_unity_mesh(path):
    """Read positions and triangle indices from a text-serialized Unity Mesh.

    This follows the position-first vertex layout used by the project's mesh
    assets.  It reads the assets directly; importing the offline world builder
    would add scene and lock handling that this small test does not need.
    """
    text = path.read_text(encoding="ascii")
    count_match = re.search(r"^\s+m_VertexCount: (\d+)", text, re.M)
    data_match = re.search(r"^\s+_typelessdata: ([0-9a-f]*)", text, re.M)
    index_match = re.search(r"^\s+m_IndexBuffer: ([0-9a-f]*)", text, re.M)
    format_match = re.search(r"^\s+m_IndexFormat: (\d+)", text, re.M)
    if not all((count_match, data_match, index_match, format_match)):
        raise ValueError("incomplete Unity mesh data")
    count = int(count_match.group(1))
    if count <= 0:
        raise ValueError("empty vertex buffer")
    vertex_bytes = bytes.fromhex(data_match.group(1))
    if len(vertex_bytes) % count:
        raise ValueError("vertex buffer is not a whole number of vertices")
    stride = len(vertex_bytes) // count
    if stride < 12 or stride % 4:
        raise ValueError("unsupported vertex stride")
    vertices = np.frombuffer(vertex_bytes, "<f4").reshape(count, stride // 4)[:, :3]
    vertices = np.asarray(vertices, dtype=np.float64)

    index_format = int(format_match.group(1))
    if index_format == 0:
        dtype, index_size = "<u2", 2
    elif index_format == 1:
        dtype, index_size = "<u4", 4
    else:
        raise ValueError("unknown index format")
    indices = np.frombuffer(bytes.fromhex(index_match.group(1)), dtype).astype(np.int64)
    begin = text.index("m_SubMeshes:")
    end = text.index("m_Shapes:", begin)
    submeshes = re.findall(
        r"firstByte: (\d+)\s+indexCount: (\d+)\s+topology: (\d+)\s+baseVertex: (\d+)",
        text[begin:end],
    )
    triangles = []
    for first_byte, index_count, topology, base_vertex in submeshes:
        if int(topology) != 0:
            continue
        start = int(first_byte) // index_size
        stop = start + int(index_count)
        part = indices[start:stop]
        if len(part) % 3:
            raise ValueError("triangle index count is not divisible by three")
        triangles.append(part.reshape(-1, 3) + int(base_vertex))
    if not triangles:
        raise ValueError("no triangle submeshes")
    triangles = np.concatenate(triangles)
    if triangles.size == 0 or np.any(triangles < 0) or np.any(triangles >= count):
        raise ValueError("triangle index outside vertex buffer")
    return {"V": vertices, "T": triangles}


def target_part_id(case):
    """Resolve the target structure through case data, not a case-name table."""
    target = case["data"].get("Target")
    for structure in case["data"].get("Structures", []):
        if structure.get("Name") != target:
            continue
        for part in structure_part_ids(structure):
            if part in case["meshes"]:
                return part
    if case["meshes"]:
        return next(iter(case["meshes"]))
    raise ValueError("case has no target mesh")


def discover_cases():
    """Load each independent case whose explicitly referenced meshes all exist."""
    cases = []
    notes = []
    if not CASE_ROOT.is_dir() or not MESH_ROOT.is_dir():
        return cases, ["case or mesh directory is unavailable"]
    mesh_cache = {}
    for directory in sorted(CASE_ROOT.iterdir(), key=lambda p: p.name):
        if not directory.is_dir() or directory.name.startswith("bench_"):
            continue
        paths = [directory / name for name in ("case.json", "anatomy.json", "procedure.json")]
        if not all(path.is_file() for path in paths):
            continue
        try:
            case_data, anatomy, procedure = [read_json(path) for path in paths]
            part_ids = []
            for structure in case_data.get("Structures", []):
                for part in structure_part_ids(structure):
                    if part not in part_ids:
                        part_ids.append(part)
            if not part_ids:
                raise ValueError("no explicit structure meshes")
            missing = [part for part in part_ids if not (MESH_ROOT / (part + ".asset")).is_file()]
            if missing:
                raise ValueError("missing mesh assets: " + ", ".join(missing))
            meshes = {}
            for part in part_ids:
                if part not in mesh_cache:
                    mesh_cache[part] = load_unity_mesh(MESH_ROOT / (part + ".asset"))
                meshes[part] = mesh_cache[part]
            record = {
                "key": str(case_data.get("Key", directory.name)),
                "data": case_data,
                "anatomy": anatomy,
                "procedure": procedure,
                "meshes": meshes,
            }
            record["target_part"] = target_part_id(record)
            cases.append(record)
        except (OSError, ValueError, KeyError, json.JSONDecodeError) as exc:
            notes.append("{}: {}".format(directory.name, exc))
    return cases, notes


CASES, DISCOVERY_NOTES = discover_cases()


def rotation_axis_angle(axis, degrees):
    """Right-handed active rotation, returned as a column-vector matrix."""
    axis = np.asarray(axis, dtype=np.float64)
    length = np.linalg.norm(axis)
    if length == 0:
        raise ValueError("rotation axis is zero")
    x, y, z = axis / length
    angle = math.radians(degrees)
    c, s = math.cos(angle), math.sin(angle)
    return np.array([
        [c + x * x * (1 - c), x * y * (1 - c) - z * s, x * z * (1 - c) + y * s],
        [y * x * (1 - c) + z * s, c + y * y * (1 - c), y * z * (1 - c) - x * s],
        [z * x * (1 - c) - y * s, z * y * (1 - c) + x * s, c + z * z * (1 - c)],
    ])


def rigid_suite(scale):
    """Nontrivial rotations, including oblique axes, and translations."""
    return [
        (np.eye(3), np.zeros(3)),
        (rotation_axis_angle([0, 0, 1], 90), scale * np.array([0.3, -0.2, 0.5])),
        (rotation_axis_angle([1, 2, 3], 127), scale * np.array([-0.7, 0.4, 0.2])),
        (rotation_axis_angle([-2, 1, 0.5], 214), scale * np.array([0.1, 0.8, -0.3])),
        (rotation_axis_angle([1, 1, 1], 120), scale * np.array([-0.2, -0.5, 0.9])),
    ]


def transform_points(points, rotation, translation):
    return np.asarray(points, dtype=np.float64) @ rotation.T + translation


def triangle_arrays(vertices, triangles):
    return vertices[triangles[:, 0]], vertices[triangles[:, 1]], vertices[triangles[:, 2]]


def mesh_measurements(vertices, triangles):
    """Rigid-motion invariants independent of the mesh's size or anatomy."""
    a, b, c = triangle_arrays(vertices, triangles)
    cross = np.cross(b - a, c - a)
    twice_area = np.linalg.norm(cross, axis=1)
    centre = vertices.mean(axis=0)
    centred = vertices - centre
    ca, cb, cc = triangle_arrays(centred, triangles)
    volume = np.einsum("ij,ij->i", ca, np.cross(cb, cc)).sum() / 6.0
    count = min(48, len(vertices))
    landmark_ids = np.unique(np.linspace(0, len(vertices) - 1, count, dtype=np.int64))
    landmarks = vertices[landmark_ids]
    delta = landmarks[:, None, :] - landmarks[None, :, :]
    distances = np.einsum("ijk,ijk->ij", delta, delta)
    upper = np.triu_indices(len(landmark_ids), 1)
    return {
        "cross": cross,
        "twice_area": twice_area,
        "area": twice_area.sum() / 2.0,
        "centre": centre,
        "volume": volume,
        "landmarks": distances[upper],
    }


def closest_on_triangles(point, a, b, c):
    """Closest points on triangle arrays for one query (Ericson 5.1.5)."""
    with np.errstate(all="ignore"):
        ab, ac, ap = b - a, c - a, point - a
        d1, d2 = (ab * ap).sum(1), (ac * ap).sum(1)
        result = np.empty_like(a)
        done = np.zeros(len(a), dtype=bool)

        def put(mask, values):
            selected = mask & ~done
            result[selected] = values[selected]
            done[selected] = True

        put((d1 <= 0) & (d2 <= 0), a)
        bp = point - b
        d3, d4 = (ab * bp).sum(1), (ac * bp).sum(1)
        put((d3 >= 0) & (d4 <= d3), b)
        vc = d1 * d4 - d3 * d2
        put((vc <= 0) & (d1 >= 0) & (d3 <= 0), a + ab * (d1 / (d1 - d3))[:, None])
        cp = point - c
        d5, d6 = (ab * cp).sum(1), (ac * cp).sum(1)
        put((d6 >= 0) & (d5 <= d6), c)
        vb = d5 * d2 - d1 * d6
        put((vb <= 0) & (d2 >= 0) & (d6 <= 0), a + ac * (d2 / (d2 - d6))[:, None])
        va = d3 * d6 - d5 * d4
        put(
            (va <= 0) & ((d4 - d3) >= 0) & ((d5 - d6) >= 0),
            b + (c - b) * ((d4 - d3) / ((d4 - d3) + (d5 - d6)))[:, None],
        )
        denominator = va + vb + vc
        valid = np.abs(denominator) >= 1e-30
        put(valid, a + ab * (vb / denominator)[:, None] + ac * (vc / denominator)[:, None])
        put(np.ones(len(a), dtype=bool), a)
    return result


def nearest_triangle(point, a, b, c):
    closest = closest_on_triangles(point, a, b, c)
    delta = closest - point
    distance_squared = np.einsum("ij,ij->i", delta, delta)
    triangle = int(np.argmin(distance_squared))
    return triangle, closest[triangle], math.sqrt(float(distance_squared[triangle]))


def local_surface_probes(vertices, triangles, wanted=24):
    """Near-surface probes whose exact closest triangle and local side are known.

    A probe is accepted only if the closest point on the whole stored mesh is
    on the intended triangle.  The signed value is local to that oriented
    triangle: +offset on its normal side and -offset on the other side.  It is
    not a claim that an open anatomy mesh encloses a watertight solid.
    """
    a, b, c = triangle_arrays(vertices, triangles)
    cross = np.cross(b - a, c - a)
    twice_area = np.linalg.norm(cross, axis=1)
    largest_area = float(twice_area.max())
    if largest_area <= 0:
        return []
    usable = np.flatnonzero(twice_area > largest_area * 1e-12)
    if len(usable) == 0:
        return []
    selected = usable[np.linspace(0, len(usable) - 1, min(wanted, len(usable)), dtype=np.int64)]
    centres = (a + b + c) / 3.0
    normals = cross / twice_area[:, None]
    extent = float(np.linalg.norm(np.ptp(vertices, axis=0)))
    offset = extent * 1e-5
    probes = []
    for triangle in selected:
        for side in (1.0, -1.0):
            point = centres[triangle] + side * offset * normals[triangle]
            found, closest, distance = nearest_triangle(point, a, b, c)
            if found == triangle and abs(distance - offset) <= max(1e-12, offset * 1e-6):
                probes.append({
                    "point": point,
                    "triangle": int(triangle),
                    "normal": normals[triangle],
                    "closest": closest,
                    "distance": offset,
                    "signed": side * offset,
                })
    return probes


def point_in_triangle(point, a, b, c, tolerance=1e-12):
    """Barycentric containment in the triangle's own plane, not an XY projection."""
    v0, v1, v2 = b - a, c - a, point - a
    d00, d01, d11 = np.dot(v0, v0), np.dot(v0, v1), np.dot(v1, v1)
    d20, d21 = np.dot(v2, v0), np.dot(v2, v1)
    denominator = d00 * d11 - d01 * d01
    if abs(denominator) < tolerance:
        return False
    v = (d11 * d20 - d01 * d21) / denominator
    w = (d00 * d21 - d01 * d20) / denominator
    u = 1.0 - v - w
    return min(u, v, w) >= -tolerance and max(u, v, w) <= 1 + tolerance


def segment_triangle_hit(p0, p1, a, b, c):
    """Non-coplanar segment/triangle control, using an independent plane test."""
    p0, p1, a, b, c = [np.asarray(x, dtype=np.float64) for x in (p0, p1, a, b, c)]
    normal = np.cross(b - a, c - a)
    d0, d1 = np.dot(normal, p0 - a), np.dot(normal, p1 - a)
    tolerance = 1e-12 * max(1.0, float(np.linalg.norm(normal) * np.linalg.norm(p1 - p0)))
    if abs(d0) <= tolerance:
        d0 = 0.0
    if abs(d1) <= tolerance:
        d1 = 0.0
    if d0 * d1 > 0 or (d0 == 0 and d1 == 0):
        return False
    hit = p0 + (p1 - p0) * (d0 / (d0 - d1))
    return point_in_triangle(hit, a, b, c)


def sphere_surface_hit(distance, radius):
    """Whether a sphere centred at the probe reaches the surface at all."""
    return distance < radius


class FixtureTests(unittest.TestCase):
    def test_independent_procedure_geometry_is_available(self):
        if len(CASES) < 2:
            self.skipTest("fewer than two independent stored procedures; analytic controls remain active")
        self.assertEqual([], DISCOVERY_NOTES)
        self.assertGreaterEqual(len(CASES), 2)
        for case in CASES:
            kinds = {s.get("Kind") for s in case["anatomy"].get("Structures", [])}
            self.assertTrue({"organ", "tube", "sheet"}.issubset(kinds), case["key"])
            self.assertIn(case["target_part"], case["meshes"])
        print(
            "Independent stored procedures: "
            + ", ".join("{} ({})".format(c["key"], c["target_part"]) for c in CASES)
        )


@unittest.skipIf(len(CASES) < 2, "fewer than two independent stored procedures")
class StoredGeometryTests(unittest.TestCase):
    def test_mesh_sanity(self):
        mesh_count = triangle_count = 0
        seen = set()
        for case in CASES:
            for part, mesh in case["meshes"].items():
                if (case["key"], part) in seen:
                    continue
                seen.add((case["key"], part))
                with self.subTest(case=case["key"], part=part):
                    vertices, triangles = mesh["V"], mesh["T"]
                    self.assertGreater(len(vertices), 0)
                    self.assertGreater(len(triangles), 0)
                    self.assertTrue(np.isfinite(vertices).all())
                    self.assertGreater(np.linalg.norm(np.ptp(vertices, axis=0)), 0)
                    a, b, c = triangle_arrays(vertices, triangles)
                    area = np.linalg.norm(np.cross(b - a, c - a), axis=1)
                    self.assertGreater(float(area.max()), 0)
                    mesh_count += 1
                    triangle_count += len(triangles)
        print("Stored case meshes checked: {} meshes, {} triangle references".format(mesh_count, triangle_count))

    def test_rigid_motion_preserves_every_stored_part(self):
        transforms_checked = 0
        for case in CASES:
            for part, mesh in case["meshes"].items():
                vertices, triangles = mesh["V"], mesh["T"]
                before = mesh_measurements(vertices, triangles)
                extent = float(np.linalg.norm(np.ptp(vertices, axis=0)))
                coordinate_scale = max(1.0, extent, float(np.abs(vertices).max()))
                for index, (rotation, translation) in enumerate(rigid_suite(extent)):
                    moved = transform_points(vertices, rotation, translation)
                    after = mesh_measurements(moved, triangles)
                    with self.subTest(case=case["key"], part=part, transform=index):
                        self.assertTrue(np.isfinite(moved).all())
                        np.testing.assert_allclose(rotation.T @ rotation, np.eye(3), atol=1e-14)
                        self.assertAlmostEqual(float(np.linalg.det(rotation)), 1.0, places=14)
                        np.testing.assert_allclose(
                            after["centre"], rotation @ before["centre"] + translation,
                            rtol=0, atol=coordinate_scale * 1e-12,
                        )
                        np.testing.assert_allclose(
                            after["twice_area"], before["twice_area"],
                            rtol=1e-12, atol=max(float(before["twice_area"].max()) * 1e-13, 1e-18),
                        )
                        self.assertAlmostEqual(
                            after["area"], before["area"],
                            delta=max(abs(before["area"]) * 1e-12, 1e-15),
                        )
                        np.testing.assert_allclose(
                            after["cross"], before["cross"] @ rotation.T,
                            rtol=1e-12, atol=max(float(np.linalg.norm(before["cross"], axis=1).max()) * 1e-13, 1e-18),
                        )
                        np.testing.assert_allclose(
                            after["landmarks"], before["landmarks"],
                            rtol=1e-12, atol=extent * extent * 1e-13,
                        )
                        self.assertAlmostEqual(
                            after["volume"], before["volume"],
                            delta=max(abs(before["volume"]) * 1e-11, extent ** 3 * 1e-12, 1e-18),
                        )
                        round_trip = (moved - translation) @ rotation
                        np.testing.assert_allclose(
                            round_trip, vertices, rtol=0, atol=coordinate_scale * 1e-12,
                        )
                        transforms_checked += 1
        print("Stored rigid-motion transforms checked: {}".format(transforms_checked))

    def test_local_signed_obstacle_geometry_on_each_target(self):
        probe_count = 0
        for case in CASES:
            part = case["target_part"]
            mesh = case["meshes"][part]
            vertices, triangles = mesh["V"], mesh["T"]
            probes = local_surface_probes(vertices, triangles)
            with self.subTest(case=case["key"], part=part):
                self.assertGreaterEqual(len(probes), 8)
            extent = float(np.linalg.norm(np.ptp(vertices, axis=0)))
            coordinate_scale = max(1.0, extent, float(np.abs(vertices).max()))
            for transform_index, (rotation, translation) in enumerate(rigid_suite(extent)):
                moved = transform_points(vertices, rotation, translation)
                a, b, c = triangle_arrays(moved, triangles)
                for probe in probes:
                    point = rotation @ probe["point"] + translation
                    found, closest, distance = nearest_triangle(point, a, b, c)
                    expected_closest = rotation @ probe["closest"] + translation
                    expected_normal = rotation @ probe["normal"]
                    signed = float(np.dot(point - closest, expected_normal))
                    with self.subTest(
                        case=case["key"], part=part, transform=transform_index,
                        triangle=probe["triangle"], side=probe["signed"],
                    ):
                        self.assertEqual(found, probe["triangle"])
                        self.assertAlmostEqual(distance, probe["distance"], places=14)
                        self.assertAlmostEqual(signed, probe["signed"], places=14)
                        np.testing.assert_allclose(
                            closest, expected_closest, rtol=0, atol=coordinate_scale * 1e-12,
                        )
                        offset = probe["distance"]
                        self.assertFalse(sphere_surface_hit(distance, offset * 0.5))
                        self.assertTrue(sphere_surface_hit(distance, offset * 1.5))
                    probe_count += 1
        print("Stored local signed obstacle probes checked: {}".format(probe_count))


class AnalyticGeometryControls(unittest.TestCase):
    """Known-answer controls; these also run when stored geometry is absent."""

    def test_rotation_translation_and_signed_distance(self):
        x = np.array([1.0, 0.0, 0.0])
        y = np.array([0.0, 1.0, 0.0])
        z = np.array([0.0, 0.0, 1.0])
        quarter = rotation_axis_angle([0, 0, 1], 90)
        np.testing.assert_allclose(quarter @ x, y, atol=1e-15)
        np.testing.assert_allclose(quarter @ y, -x, atol=1e-15)
        cycle = rotation_axis_angle([1, 1, 1], 120)
        np.testing.assert_allclose(cycle @ x, y, atol=1e-15)
        np.testing.assert_allclose(cycle @ y, z, atol=1e-15)
        np.testing.assert_allclose(cycle @ z, x, atol=1e-15)

        a = np.array([[-1.0, -1.0, 0.0]])
        b = np.array([[1.0, -1.0, 0.0]])
        c = np.array([[0.0, 1.0, 0.0]])
        for rotation, translation in rigid_suite(1.0):
            aa = transform_points(a, rotation, translation)
            bb = transform_points(b, rotation, translation)
            cc = transform_points(c, rotation, translation)
            normal = rotation @ z
            centre = transform_points(np.array([[0.0, 0.0, 0.0]]), rotation, translation)[0]
            for side in (1.0, -1.0):
                distance = 0.037
                point = centre + side * distance * normal
                found, closest, measured = nearest_triangle(point, aa, bb, cc)
                self.assertEqual(found, 0)
                self.assertAlmostEqual(measured, distance, places=14)
                self.assertAlmostEqual(float(np.dot(point - closest, normal)), side * distance, places=14)
                np.testing.assert_allclose(closest, centre, atol=1e-15)
                self.assertFalse(sphere_surface_hit(measured, distance * 0.5))
                self.assertTrue(sphere_surface_hit(measured, distance * 1.5))
            # A translation is not rotated accidentally into another direction.
            np.testing.assert_allclose(
                transform_points(np.zeros((1, 3)), rotation, translation)[0], translation, atol=1e-15,
            )

    def test_segment_obstacle_controls(self):
        a = np.array([-1.0, -1.0, 0.0])
        b = np.array([1.0, -1.0, 0.0])
        c = np.array([0.0, 1.0, 0.0])
        segments = [
            (np.array([0.0, 0.0, -1.0]), np.array([0.0, 0.0, 1.0]), True),
            (np.array([2.0, 2.0, -1.0]), np.array([2.0, 2.0, 1.0]), False),
            (np.array([0.0, 0.0, 0.5]), np.array([0.0, 0.0, 1.5]), False),
            (np.array([0.0, 0.0, 0.0]), np.array([0.0, 0.0, 1.0]), True),
        ]
        for rotation, translation in rigid_suite(1.0):
            aa, bb, cc = [transform_points(x.reshape(1, 3), rotation, translation)[0] for x in (a, b, c)]
            for p0, p1, expected in segments:
                q0 = rotation @ p0 + translation
                q1 = rotation @ p1 + translation
                self.assertEqual(segment_triangle_hit(q0, q1, aa, bb, cc), expected)


if __name__ == "__main__":
    if DISCOVERY_NOTES:
        print("Geometry discovery notes: " + " | ".join(DISCOVERY_NOTES))
    unittest.main(verbosity=2)
