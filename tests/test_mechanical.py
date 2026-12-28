"""Opt-in sketch geometry and native through holes."""

import math
import os
import sys
from pathlib import Path
from types import SimpleNamespace

import pytest
from mcp.client import Client
from mcp.client.stdio import StdioServerParameters

from nx_mcp.nx_bridge import NXOpenExecutor
from nx_mcp.real_smoke import _call
from nx_mcp.runtime import NXToolError
from nx_mcp.server import create_server
from nx_mcp.workspace import Workspace
from tests.test_nx_executor import FAKE_NXOPEN, FakeObject, FakeSession


@pytest.mark.fake_nx
@pytest.mark.asyncio
async def test_arc_in_sketch_coordinates(tmp_path, monkeypatch):
    monkeypatch.delenv("NX_MCP_ENABLE_MECHANICAL", raising=False)
    session = FakeSession()
    executor = NXOpenExecutor(session, FAKE_NXOPEN, "test", Workspace(tmp_path))
    params = {
        "sketch_id": "id",
        "center": {"x": 2, "y": 3},
        "radius": 5,
        "start_deg": 0,
        "end_deg": 180,
    }
    with pytest.raises(NXToolError, match="disabled"):
        executor.execute("nx_add_arc", params)
    monkeypatch.setenv("NX_MCP_ENABLE_MECHANICAL", "1")
    part = session.Parts.Work
    params["sketch_id"] = executor.execute("nx_create_sketch", {})["object"]["id"]
    sketch = part.Sketches.values[-1]
    sketch.Origin.Z = 8
    sketch.Orientation.Element.Yy = 0
    sketch.Orientation.Element.Yz = 1
    calls = []

    def arc(*args):
        calls.append(args)
        return FakeObject(800 + len(calls), "arc")

    part.Curves.CreateArc = arc
    mark = session.next_mark
    for invalid in [
        {"radius": 0},
        {"radius": float("inf")},
        {"start_deg": -1},
        {"end_deg": 361},
        {"start_deg": 180},
        {"center": {"x": 0}},
        {"end_deg": True},
    ]:
        with pytest.raises(NXToolError) as error:
            executor.execute("nx_add_arc", params | invalid)
        assert error.value.code == "NX_INVALID_ARGUMENT"
    assert session.next_mark == mark

    class Bridge:
        async def call(self, method, args):
            return executor.execute(method, args)

    async with Client(create_server(Bridge())) as client:
        await _call(client, "nx_sketch_arc", params)
        await _call(
            client, "nx_sketch_circle", {k: params[k] for k in ("sketch_id", "center", "radius")}
        )
    assert len(sketch.geometry) == 2
    point, frame, radius, start, end = calls[0]
    assert point == (2, 0, 11)
    assert frame is sketch.Orientation
    assert (radius, start, end) == (5, 0, math.pi)
    assert calls[1][-1] == 2 * math.pi


@pytest.mark.fake_nx
@pytest.mark.parametrize("diameter", [0, -1, float("nan"), True, "9"])
def test_invalid_hole_does_not_start(tmp_path, monkeypatch, diameter):
    monkeypatch.setenv("NX_MCP_ENABLE_MECHANICAL", "1")
    session = FakeSession()
    executor = NXOpenExecutor(session, FAKE_NXOPEN, "test", Workspace(tmp_path))
    with pytest.raises(NXToolError) as error:
        executor.execute(
            "nx_through_hole", {"body_id": "body", "center": {"x": 0, "y": 0}, "diameter": diameter}
        )
    assert error.value.code == "NX_INVALID_ARGUMENT"
    assert session.next_mark == 1


@pytest.mark.fake_nx
@pytest.mark.parametrize(
    "kind,size", [("fillet", 0), ("chamfer", -1), ("thread", 1), ("fillet", True)]
)
def test_invalid_edge_finish(tmp_path, monkeypatch, kind, size):
    monkeypatch.setenv("NX_MCP_ENABLE_MECHANICAL", "1")
    session = FakeSession()
    executor = NXOpenExecutor(session, FAKE_NXOPEN, "test", Workspace(tmp_path))
    with pytest.raises(NXToolError) as error:
        executor.execute(
            "nx_finish_edge",
            {"body_id": "body", "corner": {"x": 60, "y": 40}, "kind": kind, "size": size},
        )
    assert error.value.code == "NX_INVALID_ARGUMENT"
    assert session.next_mark == 1


@pytest.mark.fake_nx
@pytest.mark.parametrize(
    "centers",
    [
        [],
        [{"x": 1, "y": 0}],
        [{"x": 0, "y": 0}] * 17,
        [None, None],
        [{"x": 0, "y": 1}, {"x": 1, "y": float("nan")}],
    ],
)
def test_invalid_pattern_has_no_side_effects(tmp_path, monkeypatch, centers):
    monkeypatch.setenv("NX_MCP_ENABLE_MECHANICAL", "1")
    session = FakeSession()
    executor = NXOpenExecutor(session, FAKE_NXOPEN, "test", Workspace(tmp_path))
    with pytest.raises(NXToolError) as error:
        executor.execute("nx_hole_group", {"body_id": "id", "centers": centers, "diameter": 9})
    assert error.value.code == "NX_INVALID_ARGUMENT"
    assert session.next_mark == 1


@pytest.mark.fake_nx
@pytest.mark.asyncio
async def test_hole_layouts(monkeypatch):
    calls = []
    patterns = []

    class Bridge:
        async def call(self, method, args):
            assert method == "nx_hole_group"
            calls.append(args["centers"])
            patterns.append(args.get("pattern"))
            return {"objects": []}

    monkeypatch.setenv("NX_MCP_ENABLE_MECHANICAL", "1")
    async with Client(create_server(Bridge())) as client:
        grid = {
            "origin": {"x": -48, "y": -28},
            "columns": 2,
            "rows": 2,
            "pitch_x": 96,
            "pitch_y": 56,
            "diameter": 9,
            "body_id": "body",
        }
        ring = {
            "center": {"x": 1, "y": 2},
            "pitch_radius": 10,
            "count": 4,
            "diameter": 9,
            "body_id": "body",
        }
        for invalid in ({"pitch_y": 9}, {"rows": 9}, {"columns": 0}):
            assert (await client.call_tool("nx_grid_holes", grid | invalid)).is_error
        assert (await client.call_tool("nx_ring_holes", ring | {"pitch_radius": 4})).is_error
        assert not calls
        await _call(client, "nx_grid_holes", grid)
        await _call(client, "nx_ring_holes", ring)
        assert patterns == [None, None]
        monkeypatch.delenv("NX_MCP_ENABLE_PATTERNS", raising=False)
        assert (await client.call_tool("nx_grid_holes", grid | {"associative": True})).is_error
        monkeypatch.setenv("NX_MCP_ENABLE_PATTERNS", "1")
        await _call(client, "nx_grid_holes", grid | {"associative": True})
        await _call(client, "nx_ring_holes", ring | {"associative": True})
        assert patterns[2:] == ["grid", "ring"]
        assert calls[0] == [{"x": x, "y": y} for y in (-28, 28) for x in (-48, 48)]
        for point, (x, y) in zip(calls[1], [(11, 2), (1, 12), (-9, 2), (1, -8)], strict=True):
            assert point == pytest.approx({"x": x, "y": y})


@pytest.mark.fake_nx
@pytest.mark.parametrize("operation,other", [("unite", "a"), ("subtract", ""), ("invalid", "b")])
def test_boolean_requires_two_distinct_bodies(tmp_path, monkeypatch, operation, other):
    monkeypatch.setenv("NX_MCP_ENABLE_MECHANICAL", "1")
    session = FakeSession()
    executor = NXOpenExecutor(session, FAKE_NXOPEN, "test", Workspace(tmp_path))
    with pytest.raises(NXToolError) as error:
        executor.execute(
            "nx_combine_solids", {"operation": operation, "body_id": "a", "other_body_id": other}
        )
    assert error.value.code == "NX_INVALID_ARGUMENT"
    assert session.next_mark == 1


async def check_shaft(client, operation):
    async def cylinder(left, right, radius):
        sketch = (await _call(client, "nx_create_sketch", {"plane": "XY"}))["object"]["id"]
        await _call(
            client,
            "nx_sketch_rectangle",
            {
                "sketch_id": sketch,
                "corner1": {"x": left, "y": 0},
                "corner2": {"x": right, "y": radius},
            },
        )
        await _call(client, "nx_finish_sketch", {"sketch_id": sketch})
        result = await _call(client, "nx_revolve_solid", {"sketch_id": sketch, "axis": "x"})
        volume = await _call(client, "nx_measure_volume", {"body_id": result["body"]["id"]})
        assert volume["volume"] == pytest.approx(math.pi * radius**2 * (right - left), abs=1e-3)
        return result["body"]["id"]

    first = await cylinder(0, 30, 10)
    second = await cylinder(20, 50, 5)
    combined = await _call(
        client,
        "nx_combine_solids",
        {"operation": operation, "body_id": first, "other_body_id": second},
    )
    body = {"body_id": combined["body"]["id"]}
    assert len((await _call(client, "nx_list_bodies", {}))["objects"]) == 1
    expected = {"unite": 3500, "subtract": 2750, "intersect": 250}[operation]
    assert (await _call(client, "nx_measure_volume", body))["volume"] == pytest.approx(
        math.pi * expected, abs=1e-3
    )
    box = await _call(client, "nx_get_bounding_box", body)
    length = {"unite": 50, "subtract": 30, "intersect": 10}[operation]
    assert box["dimensions"]["x"] == pytest.approx(length, abs=1e-6)
    await _call(client, "nx_undo", {})
    assert len((await _call(client, "nx_list_bodies", {}))["objects"]) == 2


async def check_bracket(client, plate):
    """Round a base, drill two mounting holes and unite an upright along its back edge."""
    await _call(
        client, "nx_finish_edge", dict(plate, corner={"x": 60, "y": 40}, kind="fillet", size=5)
    )
    for x in (-35, 35):
        await _call(client, "nx_through_hole", dict(plate, center={"x": x, "y": 15}, diameter=9))
    sketch = (await _call(client, "nx_create_sketch", {"plane": "XY"}))["object"]["id"]
    args = {"sketch_id": sketch}
    await _call(
        client,
        "nx_sketch_rectangle",
        dict(args, corner1={"x": -60, "y": -40}, corner2={"x": 60, "y": -30}),
    )
    await _call(client, "nx_finish_sketch", args)
    upright = await _call(client, "nx_extrude", dict(args, distance=50))
    result = await _call(
        client,
        "nx_combine_solids",
        dict(plate, other_body_id=upright["body"]["id"], operation="unite"),
    )
    bounds = await _call(client, "nx_get_bounding_box", {"body_id": result["body"]["id"]})
    assert bounds["units"] == "mm"
    assert bounds["dimensions"] == pytest.approx({"x": 120, "y": 80, "z": 50}, abs=1e-6)
    return 96000 + 120 * 10 * 40 - 250 * (1 - math.pi / 4) - 405 * math.pi


@pytest.mark.real_nx
@pytest.mark.asyncio
@pytest.mark.parametrize(
    "profile",
    [
        "circle",
        "arc",
        "hole",
        "fillet",
        "chamfer",
        "grid",
        "ring",
        "unite",
        "subtract",
        "intersect",
        "bracket",
    ],
)
async def test_mechanical_solid(profile, record_testsuite_property):
    if any(
        os.getenv(k) != "1"
        for k in ("NX_MCP_REAL_NX", "NX_MCP_ENABLE_MECHANICAL", "NX_MCP_ENABLE_INSPECTION")
    ):
        pytest.skip("requires a dedicated mechanical inspection runner")
    params = StdioServerParameters(
        command=sys.executable, args=["-m", "nx_mcp.server"], env=dict(os.environ)
    )
    path = f"mechanical-{profile}.prt"
    assert not (Path(os.environ["NX_MCP_WORKSPACE"]) / path).exists()
    async with Client(params) as client:
        status = await _call(client, "nx_status", {})
        assert status["active_part"] is None
        assert status["bridge_implementation"] == os.environ["NX_MCP_EXPECTED_BRIDGE"]
        if profile == "circle":
            record_testsuite_property("bridge_implementation", status["bridge_implementation"])
            record_testsuite_property("nx_version", status["nx_version"])
            record_testsuite_property(
                "hole_mode",
                "associative" if os.getenv("NX_MCP_ENABLE_PATTERNS") == "1" else "independent",
            )
        created = await _call(client, "nx_create_part", {"path": path, "units": "mm"})
        try:
            if profile in ("unite", "subtract", "intersect"):
                await check_shaft(client, profile)
                return
            sketch = (await _call(client, "nx_create_sketch", {"plane": "XY"}))["object"]["id"]
            args = {"sketch_id": sketch}
            if profile not in ("circle", "arc"):
                await _call(
                    client,
                    "nx_sketch_rectangle",
                    dict(args, corner1={"x": -60, "y": -40}, corner2={"x": 60, "y": 40}),
                )
                expected = 96000.0
            else:
                curve = dict(args, center={"x": 0, "y": 0}, radius=5)
                if profile == "circle":
                    await _call(client, "nx_sketch_circle", curve)
                else:
                    for start in (0, 180):
                        await _call(
                            client,
                            "nx_sketch_arc",
                            dict(curve, start_deg=start, end_deg=start + 180),
                        )
                expected = math.pi * 250
            await _call(client, "nx_finish_sketch", args)
            solid = await _call(client, "nx_extrude", dict(args, distance=10))
            body = {"body_id": solid["body"]["id"]}
            if profile == "bracket":
                expected = await check_bracket(client, body)
            if profile in ("grid", "ring"):
                grid = {
                    "origin": {"x": -48, "y": -28},
                    "columns": 2,
                    "rows": 2,
                    "pitch_x": 96,
                    "pitch_y": 56,
                    "diameter": 9,
                }
                bad = await client.call_tool("nx_grid_holes", dict(body, **grid) | {"pitch_x": 110})
                assert bad.is_error and "NX_INVALID_ARGUMENT" in bad.content[0].text
                body["body_id"] = (await _call(client, "nx_list_bodies", {}))["objects"][0]["id"]
                assert (await _call(client, "nx_measure_volume", body))["volume"] == pytest.approx(
                    96000, abs=1e-3
                )
                associative = os.getenv("NX_MCP_ENABLE_PATTERNS") == "1"
                if profile == "grid":
                    holes = await _call(
                        client, "nx_grid_holes", dict(body, **grid, associative=associative)
                    )
                else:
                    holes = await _call(
                        client,
                        "nx_ring_holes",
                        dict(
                            body,
                            center={"x": 0, "y": 0},
                            pitch_radius=26,
                            count=4,
                            diameter=9,
                            associative=associative,
                        ),
                    )
                ids = {h["id"] for h in holes["objects"]}
                assert len(ids) == (2 if associative else 4)
                if associative:
                    live = (await _call(client, "nx_list_features", {}))["objects"]
                    assert ids <= {f["id"] for f in live}
                expected -= 810 * math.pi
            if profile in ("fillet", "chamfer"):
                for corner, size in [({"x": 60, "y": 40}, 81), ({"x": 60, "y": 0}, 5)]:
                    result = await client.call_tool(
                        "nx_finish_edge", dict(body, corner=corner, kind=profile, size=size)
                    )
                    assert result.is_error and "NX_INVALID_ARGUMENT" in result.content[0].text
                    body["body_id"] = (await _call(client, "nx_list_bodies", {}))["objects"][0][
                        "id"
                    ]
                    volume = (await _call(client, "nx_measure_volume", body))["volume"]
                    assert volume == pytest.approx(expected, abs=1e-3)
                edge = await _call(
                    client,
                    "nx_finish_edge",
                    dict(body, corner={"x": 60, "y": 40}, kind=profile, size=5),
                )
                assert edge["object"]["kind"] == "feature"
                expected -= 250 * (1 - math.pi / 4 if profile == "fillet" else 0.5)
            if profile == "hole":
                for x in (-48, 48):
                    for y in (-28, 28):
                        hole = dict(body, center={"x": x, "y": y}, diameter=9)
                        feature = await _call(client, "nx_through_hole", hole)
                        assert feature["object"]["kind"] == "feature"
                        expected -= math.pi * 4.5**2 * 10
                for center in ({"x": 48, "y": 28}, {"x": 58, "y": 0}):
                    current_body = (await _call(client, "nx_list_bodies", {}))["objects"][0]
                    hole["body_id"] = current_body["id"]
                    result = await client.call_tool("nx_through_hole", dict(hole, center=center))
                    assert result.is_error
                    assert "NX_INVALID_ARGUMENT" in result.content[0].text
            bodies = (await _call(client, "nx_list_bodies", {}))["objects"]
            assert len(bodies) == 1
            reading = await _call(client, "nx_measure_volume", {"body_id": bodies[0]["id"]})
            assert reading["units"] == "mm^3"
            assert reading["volume"] == pytest.approx(expected, abs=1e-3)
            if profile in ("grid", "ring"):
                await _call(client, "nx_undo", {})
                body["body_id"] = (await _call(client, "nx_list_bodies", {}))["objects"][0]["id"]
                assert (await _call(client, "nx_measure_volume", body))["volume"] == pytest.approx(
                    96000, abs=1e-3
                )
        finally:
            current = (await _call(client, "nx_status", {}))["active_part"]
            assert current and current["part_id"] == created["part"]["part_id"]
            await _call(client, "nx_close_part", {"save": False})


@pytest.mark.fake_nx
@pytest.mark.parametrize(
    "failure", [None, "volume", "position", "boundary", "missing_api", "ambiguous", "no_seed"]
)
def test_native_pattern_checks_measured_result(tmp_path, monkeypatch, failure):
    executor = NXOpenExecutor(FakeSession(), FAKE_NXOPEN, "test", Workspace(tmp_path))
    positions = [{"x": 0, "y": 0}, {"x": 10, "y": 0}]
    created = []
    part = SimpleNamespace(Features=[SimpleNamespace(Tag=40, FeatureType="SIMPLE HOLE")])
    rebuilt = SimpleNamespace(Tag=43, FeatureType="SIMPLE HOLE")

    def create(*args):
        created.append(args)
        part.Features.append(SimpleNamespace(Tag=42, FeatureType="LINEAR_ISET"))
        if failure != "no_seed":
            part.Features.append(rebuilt)
        if failure == "ambiguous":
            part.Features.append(SimpleNamespace(Tag=44, FeatureType="SIMPLE HOLE"))
        return 42

    def face(tag):
        if not created:
            return (22,)
        x = 0 if tag == 1 or failure == "position" else 10
        return 16, (x, 0, 0), (0, 0, 1), [0, 0, 0, 0, 0, 10], 2, 0, 0

    modl = SimpleNamespace(AskFaceData=face)
    if failure != "missing_api":
        modl.CreateLinearIset = create
    else:
        monkeypatch.setattr(executor, "_uf_library", lambda: SimpleNamespace())
    uf = SimpleNamespace(GetUFSession=lambda: SimpleNamespace(Modeling=modl))
    monkeypatch.setitem(sys.modules, "NXOpen.UF", SimpleNamespace(UFSession=uf))
    body = SimpleNamespace(GetFaces=lambda: [SimpleNamespace(Tag=1), SimpleNamespace(Tag=2)])
    monkeypatch.setattr(executor, "_mechanical_body", lambda _: (part, body))
    monkeypatch.setattr(executor, "_drill_hole", lambda *a: SimpleNamespace(Tag=41))
    monkeypatch.setattr(executor, "_reference", lambda f, *a: {"id": str(f.Tag)})
    box = {
        "min": {"x": -10, "y": -5, "z": 0},
        "max": {"x": 12 if failure == "boundary" else 20, "y": 5, "z": 10},
    }
    monkeypatch.setattr(executor, "_inspect_box", lambda _: box)
    volumes = iter([3000, 3000 if failure == "volume" else 3000 - 80 * math.pi])
    monkeypatch.setattr(executor, "_inspect_volume", lambda _: {"volume": next(volumes)})
    if failure:
        with pytest.raises(NXToolError):
            executor._hole_group("body", positions, 4, "grid")
    else:
        assert executor._hole_group("body", positions, 4, "grid") == {
            "objects": [{"id": "43"}, {"id": "42"}]
        }
    assert len(created) == (0 if failure in ("boundary", "missing_api") else 1)


@pytest.mark.fake_nx
def test_pattern_parameters_and_opt_in(tmp_path, monkeypatch):
    session = FakeSession()
    executor = NXOpenExecutor(session, FAKE_NXOPEN, "test", Workspace(tmp_path))
    layout = executor._pattern_parameters
    grid = [{"x": x, "y": y} for y in (-28, 28) for x in (-48, 48)]
    assert layout(grid, 9, "grid") == ("2", "96.0", "2", "56.0")
    ring = [{"x": x, "y": y} for x, y in [(11, 2), (1, 12), (-9, 2), (1, -8)]]
    assert layout(ring, 9, "ring") == ([1, 2, 0], [0, 0, 1], "4", "90.0")
    for bad in (grid[:-1], grid[::-1], grid * 2, ring):
        with pytest.raises(NXToolError):
            layout(bad, 9, "grid")
    with pytest.raises(NXToolError):
        layout(grid, 9, "ring")
    monkeypatch.setenv("NX_MCP_ENABLE_MECHANICAL", "1")
    monkeypatch.delenv("NX_MCP_ENABLE_PATTERNS", raising=False)
    with pytest.raises(NXToolError, match="disabled"):
        executor.execute(
            "nx_hole_group", {"body_id": "id", "centers": grid, "diameter": 9, "pattern": "grid"}
        )
    assert session.next_mark == 1


@pytest.mark.fake_nx
@pytest.mark.parametrize("pattern", ["grid", "ring"])
@pytest.mark.parametrize("failure", [None, "insert", "create"])
def test_native_pattern_fallback_releases_uf_list(tmp_path, monkeypatch, pattern, failure):
    import ctypes
    from unittest.mock import Mock

    executor = NXOpenExecutor(FakeSession(), FAKE_NXOPEN, "test", Workspace(tmp_path))
    lib = Mock()
    monkeypatch.setattr(executor, "_uf_library", lambda: lib)

    def allocate(pointer):
        ctypes.cast(pointer, ctypes.POINTER(ctypes.c_void_p))[0] = 123
        return 0

    def create(method, *args):
        assert method == 0 and args[-2].value == 123
        if pattern == "grid":
            assert args[:4] == (b"2", b"96.0", b"2", b"56.0")
        else:
            assert list(args[0]) == [1, 2, 0] and list(args[1]) == [0, 0, 1]
            assert args[2:4] == (b"4", b"90.0")
        ctypes.cast(args[-1], ctypes.POINTER(ctypes.c_uint))[0] = 42
        return 7 if failure == "create" else 0

    lib.UF_MODL_create_list.side_effect = allocate
    lib.UF_MODL_put_list_item.return_value = 5 if failure == "insert" else 0
    lib.UF_MODL_delete_list.return_value = 0
    native = (
        lib.UF_MODL_create_linear_iset if pattern == "grid" else lib.UF_MODL_create_circular_iset
    )
    native.side_effect = create
    params = (
        ("2", "96.0", "2", "56.0") if pattern == "grid" else ([1, 2, 0], [0, 0, 1], "4", "90.0")
    )
    if failure:
        with pytest.raises(NXToolError):
            executor._native_pattern_creator(pattern)(0, *params, [41])
    else:
        assert executor._native_pattern_creator(pattern)(0, *params, [41]) == 42
    assert native.call_count == (0 if failure == "insert" else 1)
    lib.UF_MODL_delete_list.assert_called_once()
