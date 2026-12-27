"""Acceptance test for a dedicated runner with a live Siemens NX session."""

from __future__ import annotations

import os
import sys
from pathlib import Path

import pytest
from mcp.client import Client
from mcp.client.stdio import StdioServerParameters

from nx_mcp import real_smoke
from nx_mcp.bridge import (
    BridgeClient,
    BridgeDescriptor,
    DescriptorBridgeClient,
    default_descriptor_path,
)
from nx_mcp.provenance import git_state
from nx_mcp.real_smoke import _call, run, run_line_profile
from nx_mcp.runtime import NXToolError

pytestmark = pytest.mark.real_nx


@pytest.mark.asyncio
@pytest.mark.parametrize("profile", ["rectangle", "lines"])
@pytest.mark.parametrize(
    ("plane", "low", "high"),
    [
        ("XY", (2, 3, 0), (19, 10, 4)),
        ("XZ", (2, 0, -10), (19, 4, -3)),
        ("YZ", (0, 2, 3), (4, 19, 10)),
    ],
)
async def test_real_nx_sketch_frame(plane, low, high, profile):
    if os.getenv("NX_MCP_REAL_NX") != "1" or os.getenv("NX_MCP_ENABLE_INSPECTION") != "1":
        pytest.skip("requires an opt-in dedicated inspection runner")
    parameters = StdioServerParameters(
        command=sys.executable, args=["-m", "nx_mcp.server"], env=dict(os.environ)
    )
    prefix = os.getenv("NX_MCP_REAL_NX_RUN_PREFIX", "pytest-real-nx")
    path = f"{prefix}/frame-{plane}-{profile}.prt"
    assert not (Path(os.environ["NX_MCP_WORKSPACE"]) / path).exists()
    async with Client(parameters) as client:
        status = await _call(client, "nx_status", {})
        assert status["active_part"] is None
        if expected := os.getenv("NX_MCP_EXPECTED_BRIDGE"):
            assert status["bridge_implementation"] == expected
        owner = (await _call(client, "nx_create_part", {"path": path, "units": "mm"}))["part"]
        try:
            sketch = (await _call(client, "nx_create_sketch", {"plane": plane}))["object"]
            args = {"sketch_id": sketch["id"]}
            corners = [{"x": x, "y": y} for x, y in ((2, 3), (19, 3), (19, 10), (2, 10))]
            if profile == "rectangle":
                await _call(
                    client,
                    "nx_sketch_rectangle",
                    dict(args, corner1=corners[0], corner2=corners[2]),
                )
            else:
                for start, end in zip(corners, corners[1:] + corners[:1], strict=True):
                    await _call(client, "nx_sketch_line", dict(args, start=start, end=end))
            await _call(client, "nx_finish_sketch", args)
            solid = await _call(client, "nx_extrude", dict(args, distance=4))
            body = {"body_id": solid["body"]["id"]}
            box = await _call(client, "nx_get_bounding_box", body)
            volume = await _call(client, "nx_measure_volume", body)
            print(status["bridge_implementation"], plane, profile, box, volume)
            assert box["units"] == "mm" and box["coordinate_system"] == "work_part_absolute"
            assert box["exact"] is True
            for field, target in (("min", low), ("max", high)):
                assert box[field] == pytest.approx(dict(zip("xyz", target, strict=True)), abs=1e-6)
            assert volume["units"] == "mm^3"
            assert volume["volume"] == pytest.approx(476, abs=1e-3)
        finally:
            current = (await _call(client, "nx_status", {}))["active_part"]
            assert current and current["part_id"] == owner["part_id"]
            await _call(client, "nx_close_part", {"save": False})


@pytest.mark.asyncio
@pytest.mark.parametrize("units", ["mm", "inch"])
async def test_real_nx_status_units_survive_save_and_reopen(units) -> None:
    if os.environ.get("NX_MCP_REAL_NX") != "1":
        pytest.skip("requires a dedicated Siemens NX runner")
    prefix = os.environ.get("NX_MCP_REAL_NX_RUN_PREFIX", "pytest-real-nx")
    parameters = StdioServerParameters(
        command=sys.executable, args=["-m", "nx_mcp.server"], env=dict(os.environ)
    )
    async with Client(parameters) as client:
        initial = await _call(client, "nx_status", {})
        assert initial["active_part"] is None, "Do not run against a user work part"
        assert initial["units"] is None
        path = f"{prefix}/units-{units}.prt"
        workspace = Path(os.environ["NX_MCP_WORKSPACE"]).resolve()
        assert not (workspace / path).exists()
        owned_id = None
        failed = False
        try:
            created = await _call(client, "nx_create_part", {"path": path, "units": units})
            owned_id = created["part"]["part_id"]
            status = await _call(client, "nx_status", {})
            assert status["active_part"]["part_id"] == owned_id
            assert status["units"] == units
            await _call(client, "nx_save_part", {})
            await _call(client, "nx_close_part", {"save": False})
            owned_id = None
            closed = await _call(client, "nx_status", {})
            assert closed["active_part"] is None
            assert closed["units"] is None
            reopened = await _call(client, "nx_open_part", {"path": path})
            owned_id = reopened["part"]["part_id"]
            assert (await _call(client, "nx_status", {}))["units"] == units
        except BaseException:
            failed = True
            raise
        finally:
            if owned_id is not None:
                try:
                    current = (await _call(client, "nx_status", {}))["active_part"]
                    assert current is not None and current["part_id"] == owned_id
                    await _call(client, "nx_close_part", {"save": False})
                except Exception as cleanup_error:
                    if not failed:
                        raise
                    print(f"Units acceptance cleanup failed: {cleanup_error}", file=sys.stderr)


@pytest.mark.asyncio
async def test_real_nx_certified_workflow(record_testsuite_property) -> None:
    if os.environ.get("NX_MCP_REAL_NX") != "1":
        pytest.skip("requires NX_MCP_REAL_NX=1 on a dedicated Siemens NX runner")

    workspace = Path(os.environ["NX_MCP_WORKSPACE"]).resolve()
    iterations = int(os.environ.get("NX_MCP_REAL_NX_ITERATIONS", "20"))
    prefix = os.environ.get("NX_MCP_REAL_NX_RUN_PREFIX", "pytest-real-nx")
    git_commit, git_dirty = git_state(Path(__file__).resolve().parents[1])
    record_testsuite_property("git_commit", git_commit)
    record_testsuite_property("git_dirty", str(git_dirty).lower())
    record_testsuite_property("acceptance_iterations", iterations)
    record_testsuite_property("run_prefix", prefix)
    workspace.mkdir(parents=True, exist_ok=True)

    results = await run(workspace, iterations, prefix)

    assert len(results) == iterations
    assert all(result["nx_version"] for result in results)
    expected = os.environ.get("NX_MCP_EXPECTED_BRIDGE")
    assert all(
        result["bridge_implementation"] in {"python_batch", "csharp_gui"} for result in results
    )
    if expected:
        assert all(result["bridge_implementation"] == expected for result in results)
    assert all(result["feature_id"] and result["body_id"] for result in results)
    if os.environ.get("NX_MCP_ENABLE_INSPECTION") == "1":
        assert all("bounding_box" in result and "volume" in result for result in results)
        record_testsuite_property(
            "block_dimensions_mm", str(results[0]["bounding_box"]["dimensions"])
        )
        record_testsuite_property("block_volume_mm3", results[0]["volume"]["volume"])
    record_testsuite_property("bridge_implementation", results[0]["bridge_implementation"])
    record_testsuite_property("nx_version", results[0]["nx_version"])


@pytest.mark.asyncio
async def test_real_nx_sketch_line() -> None:
    if os.environ.get("NX_MCP_REAL_NX") != "1":
        pytest.skip("requires a dedicated Siemens NX runner")
    workspace = Path(os.environ["NX_MCP_WORKSPACE"]).resolve()
    prefix = os.environ.get("NX_MCP_REAL_NX_RUN_PREFIX", "pytest-real-nx")
    parameters = StdioServerParameters(
        command=sys.executable, args=["-m", "nx_mcp.server"], env=dict(os.environ)
    )
    async with Client(parameters) as client:
        await run_line_profile(client, workspace, prefix)


@pytest.mark.asyncio
async def test_real_nx_rejects_unsafe_requests() -> None:
    if os.environ.get("NX_MCP_REAL_NX") != "1":
        pytest.skip("requires a dedicated Siemens NX runner")
    client = DescriptorBridgeClient()
    status = await client.call("nx_status", {})
    assert status["active_part"] is None, "Do not run acceptance against a user work part"
    descriptor = BridgeDescriptor.read(default_descriptor_path())
    unauthorized = BridgeClient(descriptor.host, descriptor.port, token="invalid-token")
    with pytest.raises(NXToolError) as caught:
        await unauthorized.call("nx_status", {})
    assert caught.value.code == "NX_AUTH_FAILED"
    for method, params, code in [
        ("nx_save_part", {}, "NX_NO_WORK_PART"),
        (
            "nx_open_part",
            {"path": str(Path(os.environ["NX_MCP_WORKSPACE"]).parent / "outside.prt")},
            "NX_PATH_OUTSIDE_WORKSPACE",
        ),
        ("nx_create_sketch", {"plane": "invalid"}, "NX_INVALID_ARGUMENT"),
    ]:
        with pytest.raises(NXToolError) as caught:
            await client.call(method, params)
        assert caught.value.code == code
    prefix = os.environ.get("NX_MCP_REAL_NX_RUN_PREFIX", "pytest-real-nx")
    path = Path(os.environ["NX_MCP_WORKSPACE"]) / prefix / "negative.prt"
    assert not path.exists()
    created = await client.call("nx_create_part", {"path": str(path)})
    owned_id = created["part"]["part_id"]
    try:
        with pytest.raises(NXToolError) as caught:
            await client.call("nx_finish_sketch", {"sketch_id": created["part"]["id"]})
        assert caught.value.code == "NX_OBJECT_TYPE_MISMATCH"
        sketch = await client.call("nx_create_sketch", {})
        sketch_id = sketch["object"]["id"]
        with pytest.raises(NXToolError) as caught:
            await client.call(
                "nx_sketch_rectangle",
                {
                    "sketch_id": sketch_id,
                    "corner1": {"x": 0, "y": 0},
                    "corner2": {"x": 0, "y": 1},
                },
            )
        assert caught.value.code == "NX_INVALID_ARGUMENT"
        await client.call("nx_undo", {})
        with pytest.raises(NXToolError) as caught:
            await client.call("nx_finish_sketch", {"sketch_id": sketch_id})
        assert caught.value.code == "NX_OBJECT_STALE"
    finally:
        current = (await client.call("nx_status", {}))["active_part"]
        if current is not None and current["part_id"] == owned_id:
            await client.call("nx_close_part", {"save": False})


@pytest.mark.asyncio
async def test_real_smoke_rejects_wrong_height(monkeypatch):
    if os.environ.get("NX_MCP_REAL_NX") != "1" or os.environ.get("NX_MCP_ENABLE_INSPECTION") != "1":
        pytest.skip("requires an opt-in dedicated inspection runner")
    workspace = Path(os.environ["NX_MCP_WORKSPACE"]).resolve()
    prefix = os.environ.get("NX_MCP_REAL_NX_RUN_PREFIX", "pytest-real-nx") + "/wrong-height"

    async def wrong_height(client, name, arguments):
        if name == "nx_extrude":
            arguments = {**arguments, "distance": 13}
        return await _call(client, name, arguments)

    monkeypatch.setattr(real_smoke, "_call", wrong_height)
    parameters = StdioServerParameters(
        command=sys.executable, args=["-m", "nx_mcp.server"], env=dict(os.environ)
    )
    async with Client(parameters) as client:
        with pytest.raises(RuntimeError, match=r"dimensions\.z: expected 12\.5 mm, got 13"):
            await real_smoke.run_iteration(client, workspace, 1, prefix=prefix)
        assert (await _call(client, "nx_status", {}))["active_part"] is None
        assert not (workspace / prefix / "run-01.stp").exists()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("units", "scale", "reverse"), [("mm", 1.0, False), ("inch", 1 / 25.4, True)]
)
async def test_real_nx_inspection(units, scale, reverse):
    if os.environ.get("NX_MCP_REAL_NX") != "1" or os.environ.get("NX_MCP_ENABLE_INSPECTION") != "1":
        pytest.skip("requires an opt-in dedicated inspection runner")
    parameters = StdioServerParameters(
        command=sys.executable, args=["-m", "nx_mcp.server"], env=dict(os.environ)
    )
    path = f"inspection-{units}.prt"
    assert not (Path(os.environ["NX_MCP_WORKSPACE"]) / path).exists()
    async with Client(parameters) as client:
        initial = await _call(client, "nx_status", {})
        assert initial["active_part"] is None
        print(initial["nx_version"], initial["bridge_implementation"], units)

        async def block(x):
            sketch = (await _call(client, "nx_create_sketch", {"plane": "XY"}))["object"]["id"]
            await _call(
                client,
                "nx_sketch_rectangle",
                {
                    "sketch_id": sketch,
                    "corner1": {"x": x * scale, "y": 0},
                    "corner2": {"x": (x + 20) * scale, "y": 10 * scale},
                },
            )
            await _call(client, "nx_finish_sketch", {"sketch_id": sketch})
            return (
                await _call(
                    client,
                    "nx_extrude",
                    {"sketch_id": sketch, "distance": 12.5 * scale, "reverse": reverse},
                )
            )["body"]["id"]

        async def verify(body_id):
            args = {"body_id": body_id}
            box = await _call(client, "nx_get_bounding_box", args)
            volume = await _call(client, "nx_measure_volume", args)
            print(box, volume)
            assert box["coordinate_system"] == "work_part_absolute" and box["exact"] is True
            assert box["units"] == units and volume["units"] == units + "^3"
            for key, values in [
                ("min", (0, 0, -12.5 if reverse else 0)),
                ("max", (20, 10, 0 if reverse else 12.5)),
                ("dimensions", (20, 10, 12.5)),
            ]:
                assert box[key] == pytest.approx(
                    {k: v * scale for k, v in zip("xyz", values, strict=True)}, abs=1e-6 * scale
                )
            assert volume["volume"] == pytest.approx(2500 * scale**3, abs=1e-3 * scale**3)

        owned = (await _call(client, "nx_create_part", {"path": path, "units": units}))["part"][
            "part_id"
        ]
        try:
            first = await block(0)
            await verify(first)
            await _call(client, "nx_save_part", {})
            await _call(client, "nx_close_part", {"save": False})
            owned = None
            owned = (await _call(client, "nx_open_part", {"path": path}))["part"]["part_id"]
            bodies = (await _call(client, "nx_list_bodies", {}))["objects"]
            assert len(bodies) == 1
            first = bodies[0]["id"]
            await verify(first)
            for other, gap in [(first, 0), (await block(23), 3), (await block(-20), 0)]:
                result = await _call(
                    client, "nx_measure_distance", {"body_id": first, "other_body_id": other}
                )
                print(result)
                assert result["units"] == units
                assert result["distance"] == pytest.approx(gap * scale, abs=1e-6 * scale)
        finally:
            if owned is not None:
                current = (await _call(client, "nx_status", {}))["active_part"]
                assert current and current["part_id"] == owned
                await _call(client, "nx_close_part", {"save": False})
