"""NX-process command executor and manual bridge lifecycle."""

from __future__ import annotations

import inspect
import math
import os
import secrets
from collections.abc import Callable
from contextlib import suppress
from dataclasses import dataclass
from pathlib import Path
from shutil import rmtree
from typing import Any

from nx_mcp.bridge import (
    BRIDGE_PROTOCOL_VERSION,
    BridgeDescriptor,
    BridgeServer,
    MainThreadDispatcher,
    ObjectRegistry,
    default_descriptor_path,
    descriptor_startup_lock,
    refuse_live_descriptor,
)
from nx_mcp.runtime import NXToolError, ObjectKind
from nx_mcp.workspace import Workspace, WorkspaceViolation, validate_step_destination


class NXOpenExecutor:
    """Executes the certified bridge commands against one live NX session."""

    _MODEL_MUTATIONS = {
        "nx_create_sketch",
        "nx_sketch_line",
        "nx_add_arc",
        "nx_through_hole",
        "nx_finish_edge",
        "nx_hole_group",
        "nx_revolve_solid",
        "nx_combine_solids",
        "nx_sketch_rectangle",
        "nx_finish_sketch",
        "nx_extrude",
    }

    def __init__(
        self,
        session: Any,
        nxopen: Any,
        nx_version: str,
        workspace: Workspace,
        *,
        enable_experimental: bool = False,
        enable_journal: bool = False,
    ) -> None:
        self.session = session
        self.nxopen = nxopen
        self.nx_version = nx_version
        self.workspace = workspace
        self.enable_experimental = enable_experimental
        self.enable_journal = enable_experimental and enable_journal
        self.objects = ObjectRegistry()
        self._undo_marks: list[Any] = []
        self._undo_part_id: str | None = None
        self._part_instances: dict[int, tuple[Any, str]] = {}
        self._unsafe_parts: set[str] = set()
        self._handlers: dict[str, Callable[..., dict[str, Any]]] = {
            "nx_status": self._status,
            "nx_create_part": self._create_part,
            "nx_open_part": self._open_part,
            "nx_save_part": self._save_part,
            "nx_close_part": self._close_part,
            "nx_export_step": self._export_step,
            "nx_list_sketches": lambda: self._list_objects("Sketches", "sketch"),
            "nx_list_bodies": lambda: self._list_objects("Bodies", "body"),
            "nx_list_features": lambda: self._list_objects("Features", "feature"),
            "nx_inspect_box": self._inspect_box,
            "nx_inspect_volume": self._inspect_volume,
            "nx_inspect_distance": self._inspect_distance,
            "nx_create_sketch": self._create_sketch,
            "nx_sketch_line": self._sketch_line,
            "nx_add_arc": self._add_arc,
            "nx_through_hole": self._through_hole,
            "nx_finish_edge": self._finish_edge,
            "nx_hole_group": self._hole_group,
            "nx_revolve_solid": self._revolve_solid,
            "nx_combine_solids": self._combine_solids,
            "nx_sketch_rectangle": self._sketch_rectangle,
            "nx_finish_sketch": self._finish_sketch,
            "nx_extrude": self._extrude,
            "nx_undo": self._undo,
            "nx_fit_view": self._fit_view,
        }

    def execute(self, method: str, params: dict[str, Any]) -> dict[str, Any]:
        if (
            method
            in {
                "nx_add_arc",
                "nx_through_hole",
                "nx_finish_edge",
                "nx_hole_group",
                "nx_revolve_solid",
                "nx_combine_solids",
            }
            and os.getenv("NX_MCP_ENABLE_MECHANICAL") != "1"
        ):
            raise NXToolError("NX_TOOL_NOT_FOUND", "Mechanical tools are disabled on this bridge")
        part = self._work_part(required=False)
        part_id = self._part_id(part) if part is not None else None
        self._sync_undo_part(part_id)
        if part_id in self._unsafe_parts and not (
            method
            in {
                "nx_inspect_box",
                "nx_inspect_volume",
                "nx_inspect_distance",
                "nx_status",
                "nx_list_sketches",
                "nx_list_bodies",
                "nx_list_features",
            }
            or (method == "nx_close_part" and params.get("save") is False)
        ):
            raise NXToolError(
                "NX_ROLLBACK_FAILED",
                "This part requires recovery: close without saving and reopen, or restart the bridge.",
            )
        handler = self._handlers.get(method)
        if handler is None:
            if self.enable_experimental:
                from nx_mcp.experimental import execute_legacy

                return execute_legacy(
                    method,
                    params,
                    self.workspace,
                    enable_journal=self.enable_journal,
                )
            raise NXToolError("NX_TOOL_NOT_FOUND", f"Unsupported bridge command: {method}")
        self._validate_params(handler, params)
        undo_mark = None
        try:
            if method in self._MODEL_MUTATIONS:
                work = self._work_part()
                if method != "nx_finish_sketch":
                    self._units(work)
                if "body_id" in params or method == "nx_revolve_solid":
                    self.workspace.ensure_inside(work.FullPath)
                if "body_id" in params:
                    self._body(work, params["body_id"])
                if "other_body_id" in params:
                    self._body(work, params["other_body_id"])
                undo_mark = self.session.SetUndoMark(
                    self.nxopen.Session.MarkVisibility.Visible,
                    f"NX MCP: {method}",
                )
            result = handler(**params)
            current_part = self._work_part(required=False)
            self._sync_undo_part(self._part_id(current_part) if current_part is not None else None)
            if undo_mark is not None:
                self._undo_marks.append(undo_mark)
            return result
        except WorkspaceViolation as error:
            raise NXToolError("NX_PATH_OUTSIDE_WORKSPACE", str(error)) from error
        except NXToolError as error:
            if undo_mark is not None:
                self._rollback(undo_mark, error, part_id)
            raise
        except Exception as error:
            if undo_mark is not None:
                self._rollback(undo_mark, error, part_id)
            raise NXToolError(
                "NX_API_ERROR",
                str(error),
                nx_code=getattr(error, "ErrorCode", None),
            ) from error

    def _sync_undo_part(self, part_id: str | None) -> None:
        if self._undo_part_id != part_id:
            if self._undo_part_id is not None:
                self.objects.invalidate_part(self._undo_part_id)
            self._undo_marks.clear()
            self._undo_part_id = part_id

    @staticmethod
    def _number(value: Any) -> float:
        try:
            if type(value) not in (int, float) or not math.isfinite(value):
                raise ValueError
            return float(value)
        except (ValueError, OverflowError) as error:
            raise NXToolError(
                "NX_INVALID_ARGUMENT", "Coordinates and distances must be finite numbers"
            ) from error

    def _validate_params(self, handler: Callable[..., Any], params: dict[str, Any]) -> None:
        try:
            bound = inspect.signature(handler).bind(**params)
        except TypeError as error:
            raise NXToolError(
                "NX_INVALID_ARGUMENT", "Command parameters do not match its signature"
            ) from error
        bound.apply_defaults()
        values = bound.arguments
        if "axis" in values and values["axis"] not in ("x", "y"):
            raise NXToolError("NX_INVALID_ARGUMENT", "Axis must be sketch x or y")
        if "operation" in values and (
            values["operation"] not in ("unite", "subtract", "intersect")
            or values["body_id"] == values["other_body_id"]
        ):
            raise NXToolError(
                "NX_INVALID_ARGUMENT", "Choose a Boolean operation and two distinct bodies"
            )
        for field, choices in (("units", ("mm", "inch")), ("plane", ("XY", "XZ", "YZ"))):
            if field in values and values[field] not in choices:
                raise NXToolError("NX_INVALID_ARGUMENT", f"Invalid {field}")
        for field in ("path", "sketch_id", "body_id", "other_body_id"):
            if field in values and (
                not isinstance(values[field], str)
                or not values[field].strip()
                or "\0" in values[field]
            ):
                raise NXToolError("NX_INVALID_ARGUMENT", f"{field} must be a non-empty string")
        if values.get("name") is not None and not isinstance(values["name"], str):
            raise NXToolError("NX_INVALID_ARGUMENT", "name must be a string or null")
        for field in ("save", "reverse"):
            if field in values and type(values[field]) is not bool:
                raise NXToolError("NX_INVALID_ARGUMENT", f"{field} must be a boolean")
        if "distance" in values and self._number(values["distance"]) <= 0:
            raise NXToolError("NX_INVALID_ARGUMENT", "distance must be greater than zero")
        if "size" in values and (
            values["kind"] not in ("fillet", "chamfer") or self._number(values["size"]) <= 0
        ):
            raise NXToolError(
                "NX_INVALID_ARGUMENT", "Require fillet or chamfer and a positive size"
            )
        if "diameter" in values and self._number(values["diameter"]) <= 0:
            raise NXToolError("NX_INVALID_ARGUMENT", "Diameter must be positive")
        if "radius" in values and (
            self._number(values["radius"]) <= 0
            or not 0 <= self._number(values["start_deg"]) < self._number(values["end_deg"]) <= 360
        ):
            raise NXToolError(
                "NX_INVALID_ARGUMENT", "Require radius > 0 and 0 <= start < end <= 360"
            )
        if "centers" in values:
            pattern = values["pattern"]
            if pattern not in ("", "grid", "ring") or (
                pattern and os.getenv("NX_MCP_ENABLE_PATTERNS") != "1"
            ):
                raise NXToolError("NX_INVALID_ARGUMENT", "Unsupported or disabled pattern")
            centers = values["centers"]
            if not isinstance(centers, list) or not 2 <= len(centers) <= 16:
                raise NXToolError("NX_INVALID_ARGUMENT", "Expected 2 to 16 hole centers")
            for center in centers:
                if not isinstance(center, dict) or set(center) != {"x", "y"}:
                    raise NXToolError("NX_INVALID_ARGUMENT", "Each center must contain x and y")
                self._number(center["x"])
                self._number(center["y"])
            if pattern:
                self._pattern_parameters(centers, values["diameter"], pattern)
        points = {}
        for field in ("start", "end", "corner1", "corner2", "center", "corner"):
            if field in values:
                point = values[field]
                if not isinstance(point, dict) or set(point) != {"x", "y"}:
                    raise NXToolError("NX_INVALID_ARGUMENT", f"{field} must contain x and y")
                points[field] = (self._number(point["x"]), self._number(point["y"]))
        if "start" in points and points["start"] == points["end"]:
            raise NXToolError("NX_INVALID_ARGUMENT", "Line length must be non-zero")
        if "corner1" in points and any(
            a == b for a, b in zip(points["corner1"], points["corner2"], strict=True)
        ):
            raise NXToolError("NX_INVALID_ARGUMENT", "Rectangle width and height must be non-zero")
        if "sketch_id" in values:
            self.objects.resolve(
                values["sketch_id"],
                expected_kind="sketch",
                part_id=self._part_id(self._work_part()),
            )

    def _rollback(self, undo_mark: Any, original_error: Exception, part_id: str | None) -> None:
        try:
            self.session.UndoToMark(undo_mark, None)
            self.session.DeleteUndoMark(undo_mark, None)
        except Exception as rollback_error:
            self._undo_marks.clear()
            if part_id is not None:
                self._unsafe_parts.add(part_id)
            raise NXToolError(
                "NX_ROLLBACK_FAILED",
                "Operation failed and rollback requires recovery: close without saving and reopen, or restart the bridge.",
                details={
                    "operation_error": str(original_error),
                    "rollback_error": str(rollback_error),
                },
            ) from rollback_error
        finally:
            if part_id is not None:
                self.objects.invalidate_part(part_id)

    def _work_part(self, *, required: bool = True) -> Any | None:
        part = getattr(self.session.Parts, "Work", None)
        if part is None and required:
            raise NXToolError(
                "NX_NO_WORK_PART",
                "No work part is open.",
                suggestion="Use nx_open_part or nx_create_part first.",
            )
        return part

    @staticmethod
    def _name(value: Any, fallback: str) -> str:
        name = getattr(value, "Name", fallback)
        return str(name() if callable(name) else name)

    def _part_id(self, part: Any) -> str:
        # A newly opened part can reuse both the previous part's tag and its object tags.
        tag = getattr(part, "Tag", id(part))
        known = self._part_instances.get(tag)
        if known is None or known[0] is not part:
            known = (part, "part_" + secrets.token_hex(16))
            self._part_instances[tag] = known
        return known[1]

    def _reference(self, value: Any, kind: ObjectKind, part: Any, fallback: str) -> dict[str, Any]:
        return self.objects.register(
            value,
            kind=kind,
            name=self._name(value, fallback),
            part_id=self._part_id(part),
        ).model_dump()

    def _units(self, part: Any) -> str:
        native = part.PartUnits
        if native == self.nxopen.BasePart.Units.Millimeters:
            return "mm"
        if native == self.nxopen.BasePart.Units.Inches:
            return "inch"
        raise NXToolError("NX_UNSUPPORTED_UNITS", "Unrecognized work part units")

    def _status(self) -> dict[str, Any]:
        part = self._work_part(required=False)
        units = self._units(part) if part is not None else None
        return {
            "connected": True,
            "nx_version": self.nx_version,
            "bridge_protocol": BRIDGE_PROTOCOL_VERSION,
            "bridge_implementation": "python_batch",
            "active_part": self._reference(part, "part", part, "Part") if part else None,
            "units": units,
        }

    def _body(self, part: Any, body_id: str) -> Any:
        return self.objects.resolve(body_id, expected_kind="body", part_id=self._part_id(part))

    def _inspect_box(self, body_id: str) -> dict[str, Any]:
        part = self._work_part()
        body = self._body(part, body_id)
        units = self._units(part)
        from NXOpen.UF import UFSession

        # A temporary CSYS dirties saved parts. Query exact face extrema in absolute axes.
        modeling = UFSession.GetUFSession().Modeling
        faces = body.GetFaces()
        axes = [[1.0, 0.0, 0.0], [0.0, 1.0, 0.0], [0.0, 0.0, 1.0]]
        low, high, size = [], [], []
        for i, axis in enumerate(axes):
            second, third = axes[(i + 1) % 3], axes[(i + 2) % 3]
            for sign, bounds in ((1, high), (-1, low)):
                direction = [sign * x for x in axis]
                extreme = -math.inf
                for face in faces:
                    _, point = modeling.AskExtreme(face.Tag, direction, second, third)
                    if not math.isfinite(point[i]):
                        raise NXToolError("NX_API_ERROR", "Invalid bounding box")
                    extreme = max(extreme, sign * point[i])
                bounds.append(sign * extreme)
            extent = high[i] - low[i]
            if not math.isfinite(extent) or extent < 0:
                raise NXToolError("NX_API_ERROR", "Invalid bounding box")
            size.append(extent)
        return {
            "min": dict(zip("xyz", low, strict=True)),
            "max": dict(zip("xyz", high, strict=True)),
            "dimensions": dict(zip("xyz", size, strict=True)),
            "units": units,
            "coordinate_system": "work_part_absolute",
            "exact": True,
        }

    def _inspect_volume(self, body_id: str) -> dict[str, Any]:
        part = self._work_part()
        body = self._body(part, body_id)
        units = self._units(part)
        if not body.IsSolidBody:
            raise NXToolError("NX_NOT_SOLID", "Volume requires a solid body")
        from NXOpen.UF import UFSession

        # UF mass units 4 and 1 report cubic metres and cubic inches respectively.
        props, _ = UFSession.GetUFSession().Modeling.AskMassProps3d(
            [body.Tag], 1, 1, 4 if units == "mm" else 1, 1.0, 1, [0.999] + [0.0] * 10
        )
        volume = props[1] * (1e9 if units == "mm" else 1)
        if not math.isfinite(volume) or volume <= 0:
            raise NXToolError("NX_API_ERROR", "Invalid body volume")
        return {"volume": volume, "units": units + "^3"}

    def _mechanical_body(self, body_id: str) -> tuple[Any, Any]:
        part = self._work_part()
        body = self._body(part, body_id)
        if (
            self._units(part) != "mm"
            or not body.IsSolidBody
            or body.IsOccurrence
            or self.session.Parts.Display.Tag != part.Tag
            or part.ComponentAssembly.RootComponent
        ):
            raise NXToolError(
                "NX_INVALID_ARGUMENT", "Select a native solid in a standalone mm work part"
            )
        return part, body

    def _finish_edge(
        self, body_id: str, corner: dict[str, Any], kind: str, size: float
    ) -> dict[str, Any]:
        part, body = self._mechanical_body(body_id)
        box = self._inspect_box(body_id)
        dims = box["dimensions"]
        before = self._inspect_volume(body_id)["volume"]
        if (
            len(body.GetFaces()) != 6
            or size >= min(dims["x"], dims["y"])
            or not math.isclose(before, math.prod(dims.values()), rel_tol=0, abs_tol=1e-3)
        ):
            raise NXToolError(
                "NX_INVALID_ARGUMENT", "Expected a plain mm block and size below both XY spans"
            )
        edges = []
        for edge in body.GetEdges():
            a, b = edge.GetVertices()
            if abs(abs(a.Z - b.Z) - dims["z"]) <= 1e-6 and all(
                abs(p.X - corner["x"]) <= 1e-6 and abs(p.Y - corner["y"]) <= 1e-6 for p in (a, b)
            ):
                edges.append(edge)
        if len(edges) != 1:
            raise NXToolError("NX_INVALID_ARGUMENT", "Select a unique vertical corner edge")
        fillet = kind == "fillet"
        builder = (
            part.Features.CreateEdgeBlendBuilder(None)
            if fillet
            else part.Features.CreateChamferBuilder(None)
        )
        try:
            collector = part.ScCollectors.CreateCollector()
            collector.ReplaceRules([part.ScRuleFactory.CreateRuleEdgeDumb(edges)], False)
            if fillet:
                builder.AddChainset(collector, str(float(size)))
            else:
                builder.SmartCollector = collector
                builder.Option = self.nxopen.Features.ChamferBuilder.ChamferOption.SymmetricOffsets
                builder.FirstOffsetExp.RightHandSide = str(float(size))
            feature = builder.CommitFeature()
        finally:
            builder.Destroy()
        removed = before - self._inspect_volume(body_id)["volume"]
        target = size**2 * dims["z"] * (1 - math.pi / 4 if fillet else 0.5)
        if removed <= 0 or not math.isclose(removed, target, rel_tol=0, abs_tol=1e-3):
            raise NXToolError("NX_INVALID_ARGUMENT", "Edge volume check failed")
        return {"object": self._reference(feature, "feature", part, kind)}

    def _hole_group(
        self, body_id: str, centers: list[dict[str, Any]], diameter: float, pattern: str = ""
    ) -> dict[str, Any]:
        if pattern:
            return self._pattern_holes(body_id, centers, diameter, pattern)
        return {
            "objects": [
                self._through_hole(body_id, center, diameter)["object"] for center in centers
            ]
        }

    @staticmethod
    def _pattern_parameters(centers, diameter, pattern):
        points = [(float(c["x"]), float(c["y"])) for c in centers]
        n = len(points)
        if any(math.dist(p, q) <= diameter for i, p in enumerate(points) for q in points[:i]):
            raise NXToolError("NX_INVALID_ARGUMENT", "Pattern holes touch or overlap")
        x, y = points[0]
        if pattern == "grid":
            cols = sum(py == y for _, py in points)
            rows = n // cols
            dx = points[1][0] - x if cols > 1 else 1.0
            dy = points[cols][1] - y if rows > 1 else 1.0
            if cols * rows != n or dx <= 0 or dy <= 0:
                raise NXToolError("NX_INVALID_ARGUMENT", "Invalid grid")
            expected = [(x + i * dx, y + j * dy) for j in range(rows) for i in range(cols)]
            params = (str(cols), str(dx), str(rows), str(dy))
        else:
            cx = sum(px / n for px, _ in points)
            cy = sum(py / n for _, py in points)
            radius = x - cx
            expected = [
                (cx + radius * math.cos(math.tau * i / n), cy + radius * math.sin(math.tau * i / n))
                for i in range(n)
            ]
            params = ([cx, cy, 0.0], [0.0, 0.0, 1.0], str(n), str(360.0 / n))
        if any(not math.dist(p, q) <= 1e-6 for p, q in zip(points, expected, strict=True)):
            raise NXToolError("NX_INVALID_ARGUMENT", "Irregular pattern")
        return params

    def _pattern_holes(self, body_id, centers, diameter, pattern):
        from NXOpen.UF import UFSession

        modl = UFSession.GetUFSession().Modeling
        create = getattr(
            modl, "CreateLinearIset" if pattern == "grid" else "CreateCircularIset", None
        )
        if create is None:
            create = self._native_pattern_creator(pattern)
        params = self._pattern_parameters(centers, diameter, pattern)
        part, body = self._mechanical_body(body_id)
        box = self._inspect_box(body_id)
        low, high = box["min"], box["max"]
        if any(
            not low[a] + diameter / 2 < c[a] < high[a] - diameter / 2 for c in centers for a in "xy"
        ):
            raise NXToolError("NX_INVALID_ARGUMENT", "Pattern crosses plate boundary")
        if any(modl.AskFaceData(f.Tag)[0] != 22 for f in body.GetFaces()):
            raise NXToolError("NX_INVALID_ARGUMENT", "Pattern requires a plain plate")
        before = self._inspect_volume(body_id)["volume"]
        previous = {f.Tag for f in part.Features}
        feature = self._drill_hole(part, body, body_id, centers[0], diameter)
        tag = create(0, *params, [feature.Tag])
        # NX replaces the seed when it builds the instance set. Only register live features.
        added = [f for f in part.Features if f.Tag not in previous]
        seeds = [f for f in added if f.FeatureType == "SIMPLE HOLE" and f.Tag != tag]
        if len(seeds) != 1:
            raise NXToolError("NX_INVALID_ARGUMENT", "Expected one rebuilt pattern seed")
        array = next((f for f in added if f.Tag == tag), None)
        removed = before - self._inspect_volume(body_id)["volume"]
        target = len(centers) * math.pi * (diameter / 2) ** 2 * (high["z"] - low["z"])
        if array is None or not math.isclose(removed, target, abs_tol=1e-3, rel_tol=0):
            raise NXToolError("NX_INVALID_ARGUMENT", "Pattern feature or volume mismatch")
        found = set()
        for face in body.GetFaces():
            kind, point, axis, bounds, radius, _, _ = modl.AskFaceData(face.Tag)
            if kind != 16:
                continue
            if (
                abs(axis[2]) > 1 - 1e-8
                and abs(radius * 2 - diameter) <= 1e-6
                and abs(bounds[2] - low["z"]) <= 1e-6
                and abs(bounds[5] - high["z"]) <= 1e-6
            ):
                for i, c in enumerate(centers):
                    if math.hypot(point[0] - c["x"], point[1] - c["y"]) <= 1e-6:
                        found.add(i)
        if len(found) != len(centers):
            raise NXToolError("NX_INVALID_ARGUMENT", "Pattern hole verification failed")
        seed = self._reference(seeds[0], "feature", part, "Through hole")
        return {"objects": [seed, self._reference(array, "feature", part, "Hole pattern")]}

    def _through_hole(
        self, body_id: str, center: dict[str, Any], diameter: float
    ) -> dict[str, Any]:
        part, body = self._mechanical_body(body_id)
        feature = self._drill_hole(part, body, body_id, center, diameter)
        return {"object": self._reference(feature, "feature", part, "Through hole")}

    def _drill_hole(self, part, body, body_id, center, diameter):
        x, y = float(center["x"]), float(center["y"])
        radius = diameter / 2
        box = self._inspect_box(body_id)
        low, high = box["min"], box["max"]
        if not (
            low["x"] + radius < x < high["x"] - radius
            and low["y"] + radius < y < high["y"] - radius
        ):
            raise NXToolError("NX_INVALID_ARGUMENT", "Hole must lie strictly inside the plate")

        from NXOpen.UF import UFSession

        modeling = UFSession.GetUFSession().Modeling
        z0, z1 = low["z"], high["z"]
        top = bottom = None
        sides = 0
        for face in body.GetFaces():
            kind, point, axis, bounds, r, _, _ = modeling.AskFaceData(face.Tag)
            vertical = abs(axis[2]) > 1 - 1e-8
            if (
                kind == 16
                and vertical
                and abs(bounds[2] - z0) <= 1e-6
                and abs(bounds[5] - z1) <= 1e-6
            ):
                if math.hypot(point[0] - x, point[1] - y) <= r + radius:
                    raise NXToolError("NX_INVALID_ARGUMENT", "Hole intersects an existing cylinder")
            elif kind == 22 and vertical:
                if abs(point[2] - z1) <= 1e-6 and top is None:
                    top = face.Tag
                elif abs(point[2] - z0) <= 1e-6 and bottom is None:
                    bottom = face.Tag
                else:
                    raise NXToolError("NX_INVALID_ARGUMENT", "Ambiguous plate faces")
            elif kind == 22 and max(abs(axis[0]), abs(axis[1])) > 1 - 1e-8:
                sides += 1
            else:
                raise NXToolError("NX_INVALID_ARGUMENT", "Expected a horizontal rectangular plate")
        if sides != 4 or top is None or bottom is None:
            raise NXToolError(
                "NX_INVALID_ARGUMENT", "Expected four sides and unique top and bottom faces"
            )

        before = self._inspect_volume(body_id)["volume"]
        tag = self._simple_hole((x, y, z1), diameter, z1 - z0, top, bottom)
        removed = before - self._inspect_volume(body_id)["volume"]
        if removed <= 0 or not math.isclose(
            removed, math.pi * radius**2 * (z1 - z0), rel_tol=0, abs_tol=1e-3
        ):
            raise NXToolError("NX_INVALID_ARGUMENT", "Hole volume check failed")
        for feature in part.Features:
            if feature.Tag != tag or feature.FeatureType != "SIMPLE HOLE":
                continue
            for face in feature.GetFaces():
                kind, point, axis, bounds, r, _, _ = modeling.AskFaceData(face.Tag)
                if (
                    kind == 16
                    and abs(axis[2]) > 1 - 1e-8
                    and abs(2 * r - diameter) <= 1e-6
                    and abs(point[0] - x) <= 1e-6
                    and abs(point[1] - y) <= 1e-6
                    and abs(bounds[2] - z0) <= 1e-6
                    and abs(bounds[5] - z1) <= 1e-6
                ):
                    return feature
        raise NXToolError(
            "NX_INVALID_ARGUMENT", "Hole axis, position, diameter or depth check failed"
        )

    def _uf_library(self):
        import ctypes as c

        root = Path(self.session.GetEnvironmentVariableValue("UGII_BASE_DIR"))
        if os.name != "nt" or not root.is_absolute():
            raise NXToolError("NX_API_ERROR", "Windows NX installation required")
        return c.CDLL(str(root / "NXBIN" / "libufun.dll"))

    def _native_pattern_creator(self, pattern):
        # NX 2506 Python omits both instance-set wrappers. Resolve before cutting the seed.
        import ctypes as c

        lib = self._uf_library()
        grid = pattern == "grid"
        try:
            allocate = lib.UF_MODL_create_list
            insert = lib.UF_MODL_put_list_item
            release = lib.UF_MODL_delete_list
            create = lib.UF_MODL_create_linear_iset if grid else lib.UF_MODL_create_circular_iset
        except AttributeError as error:
            raise NXToolError(
                "NX_API_ERROR", "Native pattern API unavailable on this build"
            ) from error

        allocate.argtypes = release.argtypes = [c.POINTER(c.c_void_p)]
        insert.argtypes = [c.c_void_p, c.c_uint]
        xyz = c.c_double * 3
        first = c.c_char_p if grid else xyz
        create.argtypes = [
            c.c_int,
            first,
            first,
            c.c_char_p,
            c.c_char_p,
            c.c_void_p,
            c.POINTER(c.c_uint),
        ]
        for function in (allocate, insert, release, create):
            function.restype = c.c_int

        def check(code):
            if code:
                raise NXToolError("NX_API_ERROR", "Native pattern operation failed", nx_code=code)

        def build(method, a, b, count, spacing, seeds):
            features = c.c_void_p()
            result = c.c_uint()
            check(allocate(c.byref(features)))
            try:
                check(insert(features, seeds[0]))
                check(
                    create(
                        method,
                        a.encode("ascii") if grid else xyz(*a),
                        b.encode("ascii") if grid else xyz(*b),
                        count.encode("ascii"),
                        spacing.encode("ascii"),
                        features,
                        c.byref(result),
                    )
                )
            finally:
                cleanup = release(c.byref(features))
            check(cleanup)
            return result.value

        return build

    def _simple_hole(
        self,
        center: tuple[float, float, float],
        diameter: float,
        depth: float,
        top: int,
        bottom: int,
    ) -> int:
        # NX 2506 exposes UF_MODL_create_simple_hole in .NET but omits the Python wrapper.
        import ctypes as c

        create = self._uf_library().UF_MODL_create_simple_hole
        xyz = c.c_double * 3
        create.argtypes = [
            xyz,
            xyz,
            c.c_char_p,
            c.c_char_p,
            c.c_char_p,
            c.c_uint,
            c.c_uint,
            c.POINTER(c.c_uint),
        ]
        create.restype = c.c_int
        result = c.c_uint()
        code = create(
            xyz(*center),
            xyz(0, 0, -1),
            str(float(diameter)).encode("ascii"),
            str(depth).encode("ascii"),
            b"118",
            top,
            bottom,
            c.byref(result),
        )
        if code:
            raise NXToolError("NX_API_ERROR", "Simple hole creation failed", nx_code=code)
        return result.value

    def _inspect_distance(self, body_id: str, other_body_id: str) -> dict[str, Any]:
        part = self._work_part()
        first = self._body(part, body_id)
        second = self._body(part, other_body_id)
        units = self._units(part)
        distance = 0.0
        if first.Tag != second.Tag:
            distance = self.session.Measurement.GetMinimumDistance(first, second)[0]
        if not math.isfinite(distance) or distance < 0:
            raise NXToolError("NX_API_ERROR", "Invalid body distance")
        return {"distance": distance, "units": units}

    def _list_objects(self, collection_name: str, kind: ObjectKind) -> dict[str, Any]:
        part = self._work_part()
        collection = getattr(part, collection_name)
        values = list(collection)
        return {
            "objects": [self._reference(value, kind, part, kind.title()) for value in values],
            "message": f"Found {len(values)} {kind}(s).",
        }

    def _create_part(self, path: str, units: str = "mm") -> dict[str, Any]:
        if units not in {"mm", "inch"}:
            raise NXToolError("NX_INVALID_ARGUMENT", "units must be 'mm' or 'inch'")
        destination = self.workspace.ensure_inside(path)
        destination.parent.mkdir(parents=True, exist_ok=True)
        builder = self.session.Parts.FileNew()
        try:
            builder.TemplateFileName = (
                "model-plain-1-mm-template.prt"
                if units == "mm"
                else "model-plain-1-inch-template.prt"
            )
            builder.Units = (
                self.nxopen.Part.Units.Millimeters
                if units == "mm"
                else self.nxopen.Part.Units.Inches
            )
            builder.NewFileName = str(destination)
            builder.DisplayPartOption = self.nxopen.DisplayPartOption.AllowAdditional
            part = builder.Commit() or self._work_part()
        finally:
            builder.Destroy()
        return {
            "part": self._reference(part, "part", part, destination.stem),
            "message": f"Created part: {self._name(part, destination.stem)}",
        }

    def _open_part(self, path: str) -> dict[str, Any]:
        source = self.workspace.ensure_inside(path)
        if not source.is_file():
            raise NXToolError("NX_FILE_NOT_FOUND", f"Part file does not exist: {source.name}")
        load_status = None
        try:
            part, load_status = self.session.Parts.OpenBaseDisplay(str(source))
        finally:
            if load_status is not None:
                load_status.Dispose()
        work_part = self._work_part(required=False)
        if work_part is not None:
            part = work_part
        return {
            "part": self._reference(part, "part", part, source.stem),
            "message": f"Opened part: {self._name(part, source.stem)}",
        }

    def _save_part(self) -> dict[str, Any]:
        part = self._work_part()
        path = getattr(part, "FullPath", "")
        if not isinstance(path, str) or not path or not Path(path).is_absolute():
            raise NXToolError("NX_INVALID_ARGUMENT", "The work part has no absolute save path")
        self.workspace.ensure_inside(path)
        save_status = None
        try:
            save_status = part.Save(
                self.nxopen.BasePart.SaveComponents.FalseValue,
                self.nxopen.BasePart.CloseAfterSave.FalseValue,
            )
            if save_status is not None and (
                save_status.NumberUnsavedParts or save_status.NumberUnsavedObjects
            ):
                raise NXToolError(
                    "NX_API_ERROR",
                    "The work part could not be fully saved; it remains open.",
                    nx_code=(
                        save_status.GetStatus(0)
                        if save_status.NumberUnsavedParts
                        else save_status.GetObjectStatus(0)
                    ),
                )
        finally:
            if save_status is not None:
                save_status.Dispose()
        self._undo_marks.clear()
        return {"message": f"Saved part: {self._name(part, 'Part')}"}

    def _close_part(self, save: bool = True) -> dict[str, Any]:
        part = self._work_part()
        part_name = self._name(part, "Part")
        part_id = self._part_id(part)
        tag = getattr(part, "Tag", id(part))
        if save:
            self._save_part()
        part.Close(
            self.nxopen.BasePart.CloseWholeTree.FalseValue,
            self.nxopen.BasePart.CloseModified.CloseModified,
            None,
        )
        self.objects.invalidate_part(part_id)
        self._part_instances.pop(tag, None)
        self._unsafe_parts.discard(part_id)
        self._undo_marks.clear()
        return {"message": f"Closed part: {part_name}"}

    def _export_step(self, path: str) -> dict[str, Any]:
        part = self._work_part()
        destination = self.workspace.ensure_inside(path)
        validate_step_destination(destination)
        destination.parent.mkdir(parents=True, exist_ok=True)
        # Translate into a temporary directory beside the destination and move the result
        # into place only once the translator wrote a non-empty file, so an earlier export
        # can never make a failed translation look successful. The file keeps its name
        # there: NX records that name in the STEP header.
        staging_directory = destination.parent / f".nx-mcp-{secrets.token_hex(4)}"
        staging = staging_directory / destination.name
        log = destination.with_suffix(".log")
        staging_directory.mkdir()
        try:
            self._translate_step(part, staging)
            if not staging.is_file() or staging.stat().st_size == 0:
                raise NXToolError(
                    "NX_OPERATION_FAILED",
                    f"The STEP translator wrote no output; see {log.name} in the workspace.",
                )
            staging.replace(destination)
        finally:
            # NX writes its translator log next to the output. Keep that log under the
            # destination's name, and never leave a partial export behind. Cleanup must
            # not mask the failure that brought us here.
            with suppress(OSError):
                staging_log = staging.with_suffix(".log")
                if staging_log.is_file():
                    staging_log.replace(log)
                rmtree(staging_directory, ignore_errors=True)
        return {
            "path": str(destination),
            "message": f"Exported STEP: {destination.name}",
        }

    def _translate_step(self, part: Any, destination: Path) -> None:
        builder = self.session.DexManager.CreateStepCreator()
        try:
            # NXOpen does not load the interactive STEP defaults (ugstep214.def): the
            # layer mask starts empty and every object type is off, so the file would
            # contain no geometry. A saved, unmodified part is translated from
            # InputFile, which also starts empty; a modified part still exports its
            # in-session model. Hold makes Commit wait for the translator.
            builder.InputFile = part.FullPath
            builder.LayerMask = "1-256"
            builder.ObjectTypes.Solids = True
            builder.ObjectTypes.Surfaces = True
            builder.ProcessHoldFlag = True
            builder.OutputFile = str(destination)
            builder.Commit()
        finally:
            builder.Destroy()

    def _create_sketch(self, plane: str = "XY", name: str | None = None) -> dict[str, Any]:
        frames = {
            "XY": ((1.0, 0.0, 0.0), (0.0, 1.0, 0.0)),
            "XZ": ((1.0, 0.0, 0.0), (0.0, 0.0, -1.0)),
            "YZ": ((0.0, 1.0, 0.0), (0.0, 0.0, 1.0)),
        }
        if plane not in frames:
            raise NXToolError("NX_INVALID_ARGUMENT", "plane must be XY, XZ, or YZ")
        part = self._work_part()
        x_axis, y_axis = frames[plane]
        update = self.nxopen.SmartObject.UpdateOption.WithinModeling
        transform = part.Xforms.CreateXform(
            self.nxopen.Point3d(0.0, 0.0, 0.0),
            self.nxopen.Vector3d(*x_axis),
            self.nxopen.Vector3d(*y_axis),
            update,
            1.0,
        )
        builder = part.Sketches.CreateSketchInPlaceBuilder2(self.nxopen.Sketch.Null)
        try:
            # NX 2506 infers the attachment from Csystem. Forcing NewCsys fails at commit.
            builder.Csystem = part.CoordinateSystems.CreateCoordinateSystem(transform, update)
            sketch = builder.Commit()
        finally:
            builder.Destroy()
        o, m = sketch.Origin, sketch.Orientation.Element
        actual = (o.X, o.Y, o.Z, m.Xx, m.Xy, m.Xz, m.Yx, m.Yy, m.Yz)
        expected = (0, 0, 0, *x_axis, *y_axis)
        if not all(
            math.isclose(a, b, abs_tol=1e-8, rel_tol=0)
            for a, b in zip(actual, expected, strict=True)
        ):
            raise NXToolError("NX_OPERATION_FAILED", f"Unexpected {plane} sketch frame: {actual}")
        if name:
            sketch.SetName(name)
        sketch.Activate(self.nxopen.Sketch.ViewReorient.TrueValue)
        reference = self.objects.register(
            sketch,
            kind="sketch",
            name=self._name(sketch, name or "Sketch"),
            part_id=self._part_id(part),
        )
        return {
            "object": reference.model_dump(),
            "message": f"Created sketch: {reference.name}",
        }

    def _create_sketch_line(
        self,
        sketch: Any,
        part: Any,
        start: dict[str, Any],
        end: dict[str, Any],
    ) -> dict[str, Any]:
        curve = part.Curves.CreateLine(
            self._model_point(sketch, start), self._model_point(sketch, end)
        )
        sketch.AddGeometry(curve, self.nxopen.Sketch.InferConstraintsOption.InferNoConstraints)
        return self._reference(curve, "curve", part, "Line")

    def _model_point(self, sketch: Any, point: dict[str, Any]) -> Any:
        origin, axes = sketch.Origin, sketch.Orientation.Element
        x, y = float(point["x"]), float(point["y"])
        return self.nxopen.Point3d(
            origin.X + x * axes.Xx + y * axes.Yx,
            origin.Y + x * axes.Xy + y * axes.Yy,
            origin.Z + x * axes.Xz + y * axes.Yz,
        )

    def _add_arc(
        self,
        sketch_id: str,
        center: dict[str, Any],
        radius: float,
        start_deg: float,
        end_deg: float,
    ) -> dict[str, Any]:
        part = self._work_part()
        sketch = self.objects.resolve(
            sketch_id, expected_kind="sketch", part_id=self._part_id(part)
        )
        arc = part.Curves.CreateArc(
            self._model_point(sketch, center),
            sketch.Orientation,
            float(radius),
            math.radians(start_deg),
            math.radians(end_deg),
        )
        sketch.AddGeometry(arc, self.nxopen.Sketch.InferConstraintsOption.InferNoConstraints)
        return {"object": self._reference(arc, "curve", part, "Arc")}

    def _sketch_line(
        self,
        sketch_id: str,
        start: dict[str, Any],
        end: dict[str, Any],
    ) -> dict[str, Any]:
        part = self._work_part()
        sketch = self.objects.resolve(
            sketch_id,
            expected_kind="sketch",
            part_id=self._part_id(part),
        )
        reference = self._create_sketch_line(sketch, part, start, end)
        return {"object": reference, "message": f"Created line: {reference['name']}"}

    def _sketch_rectangle(
        self,
        sketch_id: str,
        corner1: dict[str, Any],
        corner2: dict[str, Any],
    ) -> dict[str, Any]:
        part = self._work_part()
        sketch = self.objects.resolve(
            sketch_id,
            expected_kind="sketch",
            part_id=self._part_id(part),
        )
        x1, y1 = float(corner1["x"]), float(corner1["y"])
        x2, y2 = float(corner2["x"]), float(corner2["y"])
        if x1 == x2 or y1 == y2:
            raise NXToolError("NX_INVALID_ARGUMENT", "Rectangle width and height must be non-zero")
        corners = [
            {"x": x1, "y": y1},
            {"x": x2, "y": y1},
            {"x": x2, "y": y2},
            {"x": x1, "y": y2},
        ]
        references = [
            self._create_sketch_line(sketch, part, corners[index], corners[(index + 1) % 4])
            for index in range(4)
        ]
        return {"objects": references, "message": "Created sketch rectangle"}

    def _finish_sketch(self, sketch_id: str) -> dict[str, Any]:
        part = self._work_part()
        sketch = self.objects.resolve(
            sketch_id,
            expected_kind="sketch",
            part_id=self._part_id(part),
        )
        sketch.Deactivate(
            self.nxopen.Sketch.ViewReorient.TrueValue,
            self.nxopen.Sketch.UpdateLevel.Model,
        )
        reference = self.objects.register(
            sketch,
            kind="sketch",
            name=self._name(sketch, "Sketch"),
            part_id=self._part_id(part),
        )
        return {"object": reference.model_dump(), "message": f"Finished sketch: {reference.name}"}

    def _profile_section(self, part: Any, sketch: Any) -> Any:
        section = part.Sections.CreateSection()
        rule = part.ScRuleFactory.CreateRuleCurveFeature(
            [sketch.Feature],
            self.nxopen.DisplayableObject.Null,
            part.ScRuleFactory.CreateRuleOptions(),
        )
        section.AddToSection(
            [rule],
            self.nxopen.NXObject.Null,
            self.nxopen.NXObject.Null,
            self.nxopen.NXObject.Null,
            self.nxopen.Point3d(0.0, 0.0, 0.0),
            self.nxopen.Section.Mode.Create,
            False,
        )
        return section

    def _solid_result(self, part: Any, feature: Any, count: int) -> dict[str, Any]:
        bodies = feature.GetBodies()
        if len(bodies) != 1 or not bodies[0].IsSolidBody or len(list(part.Bodies)) != count:
            raise NXToolError("NX_OPERATION_FAILED", "Expected exactly one result solid")
        return {
            "feature": self._reference(feature, "feature", part, feature.FeatureType),
            "body": self._reference(bodies[0], "body", part, "Body"),
        }

    def _revolve_solid(self, sketch_id: str, axis: str) -> dict[str, Any]:
        part = self._work_part()
        sketch = self.objects.resolve(
            sketch_id, expected_kind="sketch", part_id=self._part_id(part)
        )
        count = len(list(part.Bodies))
        matrix = sketch.Orientation.Element
        direction = (
            (matrix.Xx, matrix.Xy, matrix.Xz) if axis == "x" else (matrix.Yx, matrix.Yy, matrix.Yz)
        )
        builder = part.Features.CreateRevolveBuilder(None)
        try:
            builder.Section = self._profile_section(part, sketch)
            update = self.nxopen.SmartObject.UpdateOption.WithinModeling
            origin = part.Points.CreatePoint(sketch.Origin)
            vector = part.Directions.CreateDirection(
                sketch.Origin, self.nxopen.Vector3d(*direction), update
            )
            builder.Axis = part.Axes.CreateAxis(origin, vector, update)
            builder.Limits.StartExtend.Value.RightHandSide = "0"
            builder.Limits.EndExtend.Value.RightHandSide = "360"
            builder.BooleanOperation.Type = (
                self.nxopen.GeometricUtilities.BooleanOperation.BooleanType.Create
            )
            feature = builder.CommitFeature()
        finally:
            builder.Destroy()
        return self._solid_result(part, feature, count + 1)

    def _combine_solids(self, body_id: str, other_body_id: str, operation: str) -> dict[str, Any]:
        part, target = self._mechanical_body(body_id)
        _, tool = self._mechanical_body(other_body_id)
        if target.Tag == tool.Tag:
            raise NXToolError("NX_INVALID_ARGUMENT", "Choose two distinct bodies")
        count = len(list(part.Bodies))

        def collector(body: Any) -> Any:
            result = part.ScCollectors.CreateCollector()
            result.ReplaceRules([part.ScRuleFactory.CreateRuleBodyDumb([body])], False)
            return result

        builder = part.Features.CreateBooleanBuilderUsingCollector(None)
        try:
            builder.Operation = getattr(
                self.nxopen.Features.Feature.BooleanType, operation.capitalize()
            )
            builder.TargetBodyCollector = collector(target)
            builder.ToolBodyCollector = collector(tool)
            builder.CopyTargets = False
            builder.CopyTools = False
            feature = builder.CommitFeature()
        finally:
            builder.Destroy()
        self.objects.invalidate_part(self._part_id(part))
        return self._solid_result(part, feature, count - 1)

    def _extrude(self, sketch_id: str, distance: float, reverse: bool = False) -> dict[str, Any]:
        if distance <= 0:
            raise NXToolError("NX_INVALID_ARGUMENT", "distance must be greater than zero")
        part = self._work_part()
        sketch = self.objects.resolve(
            sketch_id,
            expected_kind="sketch",
            part_id=self._part_id(part),
        )
        bodies_before = list(part.Bodies)
        section = self._profile_section(part, sketch)
        direction = part.Directions.CreateDirection(
            sketch,
            self.nxopen.Sense.Reverse if reverse else self.nxopen.Sense.Forward,
            self.nxopen.SmartObject.UpdateOption.WithinModeling,
        )
        builder = part.Features.CreateExtrudeBuilder(self.nxopen.Features.Feature.Null)
        try:
            builder.Section = section
            builder.Direction = direction
            builder.Limits.StartExtend.Value.RightHandSide = "0"
            builder.Limits.EndExtend.Value.RightHandSide = str(distance)
            builder.BooleanOperation.Type = (
                self.nxopen.GeometricUtilities.BooleanOperation.BooleanType.Create
            )
            builder.AllowSelfIntersectingSection(True)
            feature = builder.CommitFeature()
        finally:
            builder.Destroy()
        feature_bodies = list(feature.GetBodies()) if hasattr(feature, "GetBodies") else []
        if feature_bodies:
            body = feature_bodies[0]
        else:
            new_bodies = [body for body in part.Bodies if body not in bodies_before]
            if not new_bodies:
                raise NXToolError("NX_OPERATION_FAILED", "Extrude did not create a body")
            body = new_bodies[0]
        return {
            "feature": self._reference(feature, "feature", part, "Extrude"),
            "body": self._reference(body, "body", part, "Body"),
            "message": f"Extruded {self._name(sketch, 'Sketch')} by {distance}",
        }

    def _undo(self) -> dict[str, Any]:
        if not self._undo_marks:
            raise NXToolError("NX_UNDO_UNAVAILABLE", "No NX MCP operation is available to undo")
        part = self._work_part()
        self.session.UndoToMark(self._undo_marks[-1], None)
        self._undo_marks.pop()
        self.objects.invalidate_part(self._part_id(part))
        return {"message": "Undo successful"}

    def _fit_view(self) -> dict[str, Any]:
        part = self._work_part()
        part.ModelingViews.WorkView.Fit()
        return {"message": "View fitted"}


@dataclass
class BridgeRuntime:
    server: BridgeServer
    dispatcher: MainThreadDispatcher
    descriptor: BridgeDescriptor
    descriptor_path: Path

    def stop(self) -> None:
        self.dispatcher.stop()
        self.server.stop()
        try:
            # Serialize the token check and the delete against a replacing startup,
            # so a bridge shutting down cannot remove its successor's descriptor.
            with descriptor_startup_lock(self.descriptor_path):
                current = BridgeDescriptor.read(self.descriptor_path)
                if current.token == self.descriptor.token:
                    self.descriptor_path.unlink(missing_ok=True)
        except (OSError, ValueError):
            pass


_runtime: BridgeRuntime | None = None


def _detect_nx_version(session: Any) -> str:
    try:
        value = session.GetEnvironmentVariableValue("UGII_VERSION")
        if value:
            return str(value)
    except Exception:
        pass
    return "NX build unknown"


def start_bridge(
    workspace_root: str | Path,
    *,
    descriptor_path: str | Path | None = None,
    allow_unverified_threading: bool = False,
) -> BridgeDescriptor:
    """Start the Python feasibility bridge from inside NX.

    NXOpen threading must be validated on the target build before this gate is
    enabled for a pilot. If it fails, the agreed fallback is a minimal C# bridge.
    """
    global _runtime
    if _runtime is not None:
        return _runtime.descriptor
    if (
        not allow_unverified_threading
        and os.environ.get("NX_MCP_ALLOW_UNVERIFIED_PYTHON_BRIDGE") != "1"
    ):
        raise RuntimeError(
            "Python bridge execution has not been verified on this NX build. "
            "Set NX_MCP_ALLOW_UNVERIFIED_PYTHON_BRIDGE=1 only for the real-NX feasibility test."
        )

    import NXOpen

    destination = Path(descriptor_path) if descriptor_path else default_descriptor_path()
    # One NX process at a time may check the descriptor, bind a port and publish.
    with descriptor_startup_lock(destination):
        refuse_live_descriptor(destination)
        session = NXOpen.Session.GetSession()
        executor = NXOpenExecutor(
            session,
            NXOpen,
            _detect_nx_version(session),
            Workspace(workspace_root),
            enable_experimental=os.environ.get("NX_MCP_ENABLE_EXPERIMENTAL") == "1",
            enable_journal=os.environ.get("NX_MCP_ENABLE_JOURNAL") == "1",
        )
        token = secrets.token_hex(32)
        dispatcher = MainThreadDispatcher(executor.execute)
        server = BridgeServer(dispatcher.call, token=token)
        try:
            server.start()
            descriptor = BridgeDescriptor.create(
                server.port,
                executor.nx_version,
                token=token,
            )
            descriptor.write(destination)
        except Exception:
            # Attempt every cleanup without hiding the startup failure.
            with suppress(Exception):
                dispatcher.stop()
            with suppress(Exception):
                server.stop()
            raise
        _runtime = BridgeRuntime(server, dispatcher, descriptor, destination)
    return descriptor


def pump_bridge(timeout: float = 0.1) -> int:
    """Run pending bridge calls on the NX journal's main thread."""
    if _runtime is None:
        return 0
    return _runtime.dispatcher.drain(timeout=timeout)


def stop_bridge() -> None:
    global _runtime
    if _runtime is not None:
        _runtime.stop()
        _runtime = None
