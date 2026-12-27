import sys
from types import SimpleNamespace

import pytest
from mcp.client import Client

from nx_mcp.certified import CERTIFIED_TOOL_NAMES
from nx_mcp.nx_bridge import NXOpenExecutor
from nx_mcp.runtime import NXToolError
from nx_mcp.server import create_server
from nx_mcp.workspace import Workspace
from tests.test_nx_executor import FAKE_NXOPEN, FakeObject, FakeSession

pytestmark = pytest.mark.fake_nx


@pytest.fixture
def model(tmp_path):
    session = FakeSession()
    part = session.Parts.Work
    part.Bodies.values.append(FakeObject(202, "second"))
    for body in part.Bodies:
        body.IsSolidBody = True
    session.Measurement = SimpleNamespace(GetMinimumDistance=lambda a, b: (3.0, None, None, 0))
    executor = NXOpenExecutor(session, FAKE_NXOPEN, "test", Workspace(tmp_path))
    ids = [obj["id"] for obj in executor.execute("nx_list_bodies", {})["objects"]]
    return executor, ids


@pytest.mark.asyncio
async def test_opt_in_inspection(model, monkeypatch):
    executor, (first, second) = model

    class Bridge:
        async def call(self, method, params):
            return executor.execute(method, params)

    monkeypatch.setenv("NX_MCP_ENABLE_INSPECTION", "1")
    async with Client(create_server(Bridge())) as client:
        tools = {t.name: t for t in (await client.list_tools()).tools}
        extra = set(tools) - CERTIFIED_TOOL_NAMES
        assert extra == {"nx_get_bounding_box", "nx_measure_volume", "nx_measure_distance"}
        for name in extra:
            assert tools[name].annotations.read_only_hint
            assert not tools[name].annotations.destructive_hint
        for other, expected in [(second, 3.0), (first, 0.0)]:
            result = await client.call_tool(
                "nx_measure_distance", {"body_id": first, "other_body_id": other}
            )
            assert result.structured_content == {
                "status": "success",
                "distance": expected,
                "units": "mm",
            }
    assert not executor.session.marks


def test_inspection_rejects_invalid_ids_and_sheet(model):
    executor, (first, _) = model
    part = executor.session.Parts.Work
    part.Bodies.values[0].IsSolidBody = False
    wrong = executor.execute("nx_status", {})["active_part"]["id"]
    for value, code in [
        (None, "NX_INVALID_ARGUMENT"),
        ("", "NX_INVALID_ARGUMENT"),
        ("unknown", "NX_OBJECT_NOT_FOUND"),
        (wrong, "NX_OBJECT_TYPE_MISMATCH"),
        (first, "NX_NOT_SOLID"),
    ]:
        with pytest.raises(NXToolError) as exc:
            executor.execute("nx_inspect_volume", {"body_id": value})
        assert exc.value.code == code
    executor.objects.invalidate_part(executor._part_id(part))
    with pytest.raises(NXToolError) as exc:
        executor.execute("nx_inspect_box", {"body_id": first})
    assert exc.value.code == "NX_OBJECT_STALE"


def test_absolute_box_and_volume_in_recovery(model, monkeypatch):
    executor, (first, _) = model
    part = executor.session.Parts.Work
    part.PartUnits = FAKE_NXOPEN.BasePart.Units.Inches
    executor._unsafe_parts.add(executor._part_id(part))

    part.Bodies.values[0].GetFaces = lambda: [FakeObject(301, "bottom"), FakeObject(302, "top")]

    def extreme(tag, direction, second, third):
        assert tag in (301, 302)
        return None, [10 * direction[0], 10 if direction[1] > 0 else 0, -12.5 if tag == 301 else 0]

    props = [0, 2500]

    def mass(tags, count, kind, units, density, mode, accuracy):
        assert tags == [201] and units == 1
        return props, None

    modeling = SimpleNamespace(AskExtreme=extreme, AskMassProps3d=mass)
    uf = SimpleNamespace(Modeling=modeling)
    monkeypatch.setitem(
        sys.modules,
        "NXOpen.UF",
        SimpleNamespace(UFSession=SimpleNamespace(GetUFSession=lambda: uf)),
    )
    args = {"body_id": first}
    assert executor.execute("nx_inspect_box", args) == {
        "min": {"x": -10, "y": 0, "z": -12.5},
        "max": {"x": 10, "y": 10, "z": 0},
        "dimensions": {"x": 20, "y": 10, "z": 12.5},
        "coordinate_system": "work_part_absolute",
        "exact": True,
        "units": "inch",
    }
    assert executor.execute("nx_inspect_volume", args) == {"volume": 2500, "units": "inch^3"}
    part.PartUnits = FAKE_NXOPEN.BasePart.Units.Millimeters
    modeling.AskMassProps3d = lambda *args: ([0, 2.5e-6], None)
    volume = executor.execute("nx_inspect_volume", args)
    assert volume["units"] == "mm^3"
    assert volume["volume"] == pytest.approx(2500)
    part.PartUnits = FAKE_NXOPEN.BasePart.Units.Inches
    modeling.AskMassProps3d = mass
    modeling.AskExtreme = lambda *args: (None, [float("nan"), 0, 0])
    with pytest.raises(NXToolError, match="Invalid bounding box"):
        executor.execute("nx_inspect_box", args)
    props[1] = float("nan")
    with pytest.raises(NXToolError, match="Invalid body volume"):
        executor.execute("nx_inspect_volume", args)
    assert not executor.session.marks


def test_distance_rejects_cross_part_and_preserves_native_error(model):
    executor, (first, second) = model
    args = {"body_id": first, "other_body_id": second}

    executor.session.Measurement.GetMinimumDistance = lambda *args: (-1, None, None, 0)
    with pytest.raises(NXToolError, match="Invalid body distance"):
        executor.execute("nx_inspect_distance", args)

    def fail(a, b):
        error = RuntimeError("NX rejected distance")
        error.ErrorCode = 1234
        raise error

    executor.session.Measurement.GetMinimumDistance = fail
    with pytest.raises(NXToolError) as exc:
        executor.execute("nx_inspect_distance", args)
    assert exc.value.code == "NX_API_ERROR" and exc.value.nx_code == 1234
    executor.session.Parts.Work.Tag += 1
    with pytest.raises(NXToolError) as exc:
        executor.execute("nx_inspect_distance", args)
    assert exc.value.code == "NX_OBJECT_STALE"


@pytest.mark.asyncio
async def test_opt_in_inspection_takes_precedence_over_legacy():
    from tests.test_certified_server import RecordingBridge

    bridge = RecordingBridge({"volume": 2500, "units": "mm^3"})
    server = create_server(bridge, enable_experimental=True, enable_inspection=True)
    async with Client(server) as client:
        names = [tool.name for tool in (await client.list_tools()).tools]
        assert names.count("nx_measure_volume") == 1
        assert "nx_run_journal" not in names
        result = await client.call_tool("nx_measure_volume", {"body_id": "body-1"})
        assert result.structured_content["volume"] == 2500
        assert bridge.calls == [("nx_inspect_volume", {"body_id": "body-1"})]
