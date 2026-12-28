"""Real-NX acceptance runner for the certified v0.2 workflow."""

from __future__ import annotations

import argparse
import asyncio
import json
import math
import os
import sys
import time
from pathlib import Path
from typing import Any

from mcp.client import Client
from mcp.client.stdio import StdioServerParameters

from nx_mcp.workspace import Workspace


class OutcomeUnknown(RuntimeError):
    """The runner must leave the disposable part for manual inspection."""


class NotStarted(RuntimeError):
    """The bridge explicitly confirmed a retryable request never ran."""


class StepBudget:
    def __init__(self, client: Client, *, steps: int = 32, seconds: float = 300) -> None:
        self.client = client
        self.remaining = steps
        self.deadline = time.monotonic() + seconds
        self.unknown = False
        self.retries = 0

    async def call(self, name: str, arguments: dict[str, Any]) -> dict[str, Any]:
        if self.unknown:
            raise OutcomeUnknown("Inspect the previous request before continuing")
        if self.remaining <= 0 or time.monotonic() >= self.deadline:
            raise RuntimeError("Acceptance step or time budget exhausted")
        self.remaining -= 1
        try:
            return await _call(self.client, name, arguments)
        except NotStarted:
            if self.retries:
                raise
            self.retries += 1
            await asyncio.sleep(0.25)
            return await self.call(name, arguments)
        except (OutcomeUnknown, OSError, asyncio.CancelledError):
            self.unknown = True
            raise


async def _call(client: Client, name: str, arguments: dict[str, Any]) -> dict[str, Any]:
    try:
        result = await client.call_tool(name, arguments)
    except OSError:
        raise
    except Exception as error:
        raise OutcomeUnknown(f"{name} lost its reply. Inspect the disposable part.") from error
    if result.is_error:
        text = getattr(result.content[0], "text", None) if result.content else None
        message = text if isinstance(text, str) else "unknown error"
        try:
            payload = json.loads(message)
        except ValueError:
            payload = {}
        details = payload.get("details") if isinstance(payload, dict) else None
        if isinstance(details, dict) and details.get("execution_state") == "unknown":
            raise OutcomeUnknown(f"{name} outcome unknown. Inspect the disposable part.")
        if (
            isinstance(details, dict)
            and details.get("execution_state") == "not_started"
            and payload.get("retryable") is True
        ):
            raise NotStarted(f"{name} not started: {message}")
        raise RuntimeError(f"{name} failed: {message}")
    if result.structured_content is None:
        raise OutcomeUnknown(f"{name} returned no structured content")
    return result.structured_content


def _iteration_paths(workspace: Path, prefix: str, index: int) -> tuple[Path, Path]:
    if not prefix.strip():
        raise ValueError("run prefix must not be empty")
    boundary = Workspace(workspace)
    paths = (
        boundary.resolve(f"{prefix}/run-{index:02d}.prt"),
        boundary.resolve(f"{prefix}/run-{index:02d}.stp"),
    )
    if any(path.exists() for path in paths):
        raise ValueError("Acceptance output already exists; choose a unique run prefix")
    return paths


def _verify_file(path: Path) -> None:
    if not path.is_file() or path.stat().st_size == 0:
        raise RuntimeError(f"Acceptance output was not created or is empty: {path.name}")


def _verify_step_solid(path: Path) -> None:
    if b"MANIFOLD_SOLID_BREP" not in path.read_bytes():
        raise RuntimeError(f"STEP export contains no solid geometry: {path.name}")


def _verify_block(box: dict[str, Any], volume: dict[str, Any]) -> None:
    if box["units"] != "mm" or volume["units"] != "mm^3":
        raise RuntimeError("Block measurements require mm and mm^3")
    if box["coordinate_system"] != "work_part_absolute" or box["exact"] is not True:
        raise RuntimeError("Block requires exact work_part_absolute bounds")
    for field in ("dimensions", "min", "max"):
        for axis, size in zip("xyz", (20, 10, 12.5), strict=True):
            target = 0 if field == "min" else size
            actual = box[field][axis]
            if not math.isclose(actual, target, rel_tol=0, abs_tol=1e-6):
                raise RuntimeError(f"{field}.{axis}: expected {target} mm, got {actual} mm")
    if not math.isclose(volume["volume"], 2500, rel_tol=0, abs_tol=1e-3):
        raise RuntimeError(f"volume: expected 2500 mm^3, got {volume['volume']} mm^3")


async def run_iteration(
    client: Client,
    workspace: Path,
    index: int,
    *,
    prefix: str = "smoke",
) -> dict[str, Any]:
    expected_part, expected_step = _iteration_paths(workspace, prefix, index)
    part_path = f"{prefix}/run-{index:02d}.prt"
    step_path = f"{prefix}/run-{index:02d}.stp"
    budget = StepBudget(client)
    status = await budget.call("nx_status", {})
    if not status["connected"]:
        raise RuntimeError("NX bridge reports disconnected")

    if status.get("active_part") is not None:
        raise RuntimeError("Acceptance requires no existing work part")
    owned_part_id = None
    measurements = {}
    try:
        created = await budget.call("nx_create_part", {"path": part_path, "units": "mm"})
        owned_part_id = created["part"]["part_id"]
        before = await budget.call("nx_list_bodies", {})
        sketch = await budget.call("nx_create_sketch", {"plane": "XY", "name": "PROFILE"})
        sketch_id = sketch["object"]["id"]
        await budget.call(
            "nx_sketch_rectangle",
            {
                "sketch_id": sketch_id,
                "corner1": {"x": 0, "y": 0},
                "corner2": {"x": 20, "y": 10},
            },
        )
        await budget.call("nx_finish_sketch", {"sketch_id": sketch_id})
        sketches = await budget.call("nx_list_sketches", {})
        if not any(value["id"] == sketch_id for value in sketches["objects"]):
            raise RuntimeError("Created sketch is absent from the sketch list")
        extruded = await budget.call(
            "nx_extrude",
            {"sketch_id": sketch_id, "distance": 12.5, "reverse": False},
        )
        after = await budget.call("nx_list_bodies", {})
        if len(after["objects"]) != len(before["objects"]) + 1:
            raise RuntimeError("Extrude did not add exactly one body")
        if os.environ.get("NX_MCP_ENABLE_INSPECTION") == "1":
            body_id = extruded["body"]["id"]
            if before["objects"] or [body["id"] for body in after["objects"]] != [body_id]:
                raise RuntimeError("Expected exactly one body matching the extrude")
            box = await budget.call("nx_get_bounding_box", {"body_id": body_id})
            volume = await budget.call("nx_measure_volume", {"body_id": body_id})
            _verify_block(box, volume)
            measurements = {"bounding_box": box, "volume": volume}
        features = await budget.call("nx_list_features", {})
        if not any(value["id"] == extruded["feature"]["id"] for value in features["objects"]):
            raise RuntimeError("Created extrude is absent from the feature list")
        await budget.call("nx_fit_view", {})
        exported = await budget.call("nx_export_step", {"path": step_path})
        exported_path = Workspace(workspace).ensure_inside(workspace / exported["path"])
        if exported_path != expected_step:
            raise RuntimeError("STEP export returned an unexpected path")
        _verify_file(exported_path)
        _verify_step_solid(exported_path)
        await budget.call("nx_undo", {})
        after_undo = await budget.call("nx_list_bodies", {})
        if len(after_undo["objects"]) != len(before["objects"]):
            raise RuntimeError("Undo did not restore the original body count")
        await budget.call("nx_save_part", {})
        await budget.call("nx_close_part", {"save": False})
        owned_part_id = None
        _verify_file(expected_part)
        reopened = await budget.call("nx_open_part", {"path": part_path})
        owned_part_id = reopened["part"]["part_id"]
        reopened_bodies = await budget.call("nx_list_bodies", {})
        if len(reopened_bodies["objects"]) != len(before["objects"]):
            raise RuntimeError("Reopened part body count differs from the saved model")
        await budget.call("nx_close_part", {"save": False})
        owned_part_id = None
    except Exception:
        if owned_part_id is not None and not budget.unknown:
            try:
                current = (await _call(client, "nx_status", {})).get("active_part")
                if current is not None and current["part_id"] == owned_part_id:
                    await _call(client, "nx_close_part", {"save": False})
                else:
                    print(
                        "Acceptance cleanup skipped: current part ownership changed.",
                        file=sys.stderr,
                    )
            except Exception:
                print(
                    "Acceptance cleanup could not confirm a safe close; inspect the disposable workspace.",
                    file=sys.stderr,
                )
        else:
            print(
                "Acceptance did not confirm ownership of an open part; no cleanup close attempted.",
                file=sys.stderr,
            )
        raise

    return {
        "iteration": index,
        "automatic_retries": budget.retries,
        "nx_version": status["nx_version"],
        "bridge_implementation": status["bridge_implementation"],
        "feature_id": extruded["feature"]["id"],
        "body_id": extruded["body"]["id"],
        **measurements,
    }


async def run_line_profile(client: Client, workspace: Path, prefix: str) -> None:
    """Prove four line calls produce an extrudable closed profile through MCP."""
    part_path, step_path = _iteration_paths(workspace, f"{prefix}/line", 1)
    budget = StepBudget(client)
    if (await budget.call("nx_status", {}))["active_part"] is not None:
        raise RuntimeError("Line acceptance requires no existing work part")
    owned_part_id = None
    failed = False
    try:
        created = await budget.call(
            "nx_create_part",
            {"path": part_path.relative_to(workspace).as_posix(), "units": "mm"},
        )
        owned_part_id = created["part"]["part_id"]
        before = await budget.call("nx_list_bodies", {})
        sketch = await budget.call("nx_create_sketch", {"plane": "XY"})
        sketch_id = sketch["object"]["id"]
        corners = ((0, 0), (20, 0), (20, 10), (0, 10))
        for start, end in zip(corners, corners[1:] + corners[:1], strict=True):
            line = await budget.call(
                "nx_sketch_line",
                {
                    "sketch_id": sketch_id,
                    "start": {"x": start[0], "y": start[1]},
                    "end": {"x": end[0], "y": end[1]},
                },
            )
            if line["object"]["kind"] != "curve" or line["object"]["part_id"] != owned_part_id:
                raise RuntimeError("Line returned an unexpected object reference")
        await budget.call("nx_finish_sketch", {"sketch_id": sketch_id})
        await budget.call("nx_extrude", {"sketch_id": sketch_id, "distance": 12.5})
        after = await budget.call("nx_list_bodies", {})
        if len(after["objects"]) != len(before["objects"]) + 1:
            raise RuntimeError("Line profile did not add exactly one solid body")
        exported = await budget.call(
            "nx_export_step", {"path": step_path.relative_to(workspace).as_posix()}
        )
        if Workspace(workspace).ensure_inside(exported["path"]) != step_path:
            raise RuntimeError("Line profile export returned an unexpected path")
        _verify_file(step_path)
        _verify_step_solid(step_path)
    except BaseException:
        failed = True
        raise
    finally:
        if owned_part_id is not None and not budget.unknown:
            try:
                current = (await _call(client, "nx_status", {}))["active_part"]
                if current is None or current["part_id"] != owned_part_id:
                    raise RuntimeError("Line acceptance cleanup cannot confirm part ownership")
                await _call(client, "nx_close_part", {"save": False})
            except Exception as cleanup_error:
                if not failed:
                    raise
                print(f"Line acceptance cleanup failed: {cleanup_error}", file=sys.stderr)


async def run(workspace: Path, iterations: int, prefix: str = "smoke") -> list[dict[str, Any]]:
    if iterations < 1:
        raise ValueError("iterations must be at least 1")
    workspace = workspace.resolve()
    for index in range(1, iterations + 1):
        _iteration_paths(workspace, prefix, index)
    environment = dict(os.environ)
    environment["NX_MCP_WORKSPACE"] = str(workspace)
    parameters = StdioServerParameters(
        command=sys.executable,
        args=["-m", "nx_mcp.server"],
        env=environment,
    )
    async with Client(parameters) as client:
        return [
            await run_iteration(client, workspace, index, prefix=prefix)
            for index in range(1, iterations + 1)
        ]


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--workspace", type=Path, required=True)
    parser.add_argument("--iterations", type=int, default=20)
    parser.add_argument("--run-prefix", default="smoke")
    arguments = parser.parse_args()
    if arguments.iterations < 1:
        parser.error("--iterations must be at least 1")
    if not arguments.run_prefix.strip():
        parser.error("--run-prefix must not be empty")
    workspace = arguments.workspace.resolve()
    workspace.mkdir(parents=True, exist_ok=True)
    results = asyncio.run(run(workspace, arguments.iterations, arguments.run_prefix))
    print(json.dumps({"status": "passed", "runs": results}, indent=2, ensure_ascii=False))


if __name__ == "__main__":
    main()
