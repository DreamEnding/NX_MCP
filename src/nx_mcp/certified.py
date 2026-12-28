"""The explicitly certified v0.2 MCP tool surface."""

from __future__ import annotations

import json
import math
import os
from pathlib import Path
from typing import Annotated, Any, Literal, Protocol

from mcp.server.mcpserver import MCPServer
from mcp.server.mcpserver.exceptions import ToolError as MCPToolError
from mcp.types import ToolAnnotations
from pydantic import Field

from nx_mcp import __version__
from nx_mcp.contracts import (
    BoundingBoxResult,
    DistanceResult,
    ExportResult,
    ExtrudeResult,
    NXToolError,
    ObjectListResult,
    ObjectResult,
    OperationResult,
    PartResult,
    Point2D,
    StatusResult,
    VolumeResult,
)
from nx_mcp.workspace import Workspace, WorkspaceViolation, validate_step_destination


class BridgeCaller(Protocol):
    async def call(self, method: str, params: dict[str, Any]) -> dict[str, Any]: ...


CERTIFIED_TOOL_NAMES = {
    "nx_status",
    "nx_create_part",
    "nx_open_part",
    "nx_save_part",
    "nx_close_part",
    "nx_export_step",
    "nx_list_sketches",
    "nx_list_bodies",
    "nx_list_features",
    "nx_create_sketch",
    "nx_sketch_line",
    "nx_sketch_rectangle",
    "nx_finish_sketch",
    "nx_extrude",
    "nx_undo",
    "nx_fit_view",
}


def create_certified_server(
    bridge: BridgeCaller,
    workspace: Workspace | None = None,
    *,
    enable_inspection: bool = False,
    enable_mechanical: bool = False,
    enable_experimental: bool = False,
    enable_journal: bool = False,
) -> MCPServer:
    mcp = MCPServer(
        "nx-mcp",
        instructions="Certified Siemens NX tools for a local NX session.",
        version=__version__,
    )

    async def call(method: str, params: dict[str, Any]) -> dict[str, Any]:
        try:
            return await bridge.call(method, params)
        except NXToolError as error:
            raise MCPToolError(json.dumps(error.as_dict(), ensure_ascii=False)) from error

    def resolve_path(path: str) -> str:
        if workspace is None:
            raise MCPToolError(
                json.dumps(
                    NXToolError(
                        "NX_WORKSPACE_NOT_CONFIGURED",
                        "NX_MCP_WORKSPACE must be configured before file operations are used.",
                    ).as_dict(),
                    ensure_ascii=False,
                )
            )
        try:
            return str(workspace.resolve(path))
        except WorkspaceViolation as error:
            tool_error = NXToolError("NX_PATH_OUTSIDE_WORKSPACE", str(error))
            raise MCPToolError(json.dumps(tool_error.as_dict(), ensure_ascii=False)) from error

    @mcp.tool(annotations=ToolAnnotations(read_only_hint=True, destructive_hint=False))
    async def nx_status() -> StatusResult:
        """Report bridge, NX version, active part, and its native units (mm/inch)."""
        return StatusResult(**await call("nx_status", {}))

    @mcp.tool(annotations=ToolAnnotations(read_only_hint=False, destructive_hint=False))
    async def nx_create_part(path: str, units: Literal["mm", "inch"] = "mm") -> PartResult:
        """Create a part inside the configured workspace."""
        return PartResult(
            **await call("nx_create_part", {"path": resolve_path(path), "units": units})
        )

    @mcp.tool(annotations=ToolAnnotations(read_only_hint=False, destructive_hint=False))
    async def nx_open_part(path: str) -> PartResult:
        """Open a part from the configured workspace."""
        return PartResult(**await call("nx_open_part", {"path": resolve_path(path)}))

    @mcp.tool(annotations=ToolAnnotations(read_only_hint=False, destructive_hint=True))
    async def nx_save_part() -> OperationResult:
        """Save the active work part."""
        return OperationResult(**await call("nx_save_part", {}))

    @mcp.tool(annotations=ToolAnnotations(read_only_hint=False, destructive_hint=True))
    async def nx_close_part(save: bool = True) -> OperationResult:
        """Close the active work part, optionally saving it first."""
        return OperationResult(**await call("nx_close_part", {"save": save}))

    @mcp.tool(annotations=ToolAnnotations(read_only_hint=False, destructive_hint=True))
    async def nx_export_step(path: str) -> ExportResult:
        """Export the active work part as STEP inside the configured workspace."""
        destination = resolve_path(path)
        try:
            validate_step_destination(Path(destination))
        except NXToolError as error:
            raise MCPToolError(json.dumps(error.as_dict())) from error
        return ExportResult(**await call("nx_export_step", {"path": destination}))

    @mcp.tool(annotations=ToolAnnotations(read_only_hint=True, destructive_hint=False))
    async def nx_list_sketches() -> ObjectListResult:
        """List sketches in the active work part."""
        return ObjectListResult(**await call("nx_list_sketches", {}))

    @mcp.tool(annotations=ToolAnnotations(read_only_hint=True, destructive_hint=False))
    async def nx_list_bodies() -> ObjectListResult:
        """List bodies in the active work part."""
        return ObjectListResult(**await call("nx_list_bodies", {}))

    @mcp.tool(annotations=ToolAnnotations(read_only_hint=True, destructive_hint=False))
    async def nx_list_features() -> ObjectListResult:
        """List features in the active work part."""
        return ObjectListResult(**await call("nx_list_features", {}))

    @mcp.tool(annotations=ToolAnnotations(read_only_hint=False, destructive_hint=False))
    async def nx_create_sketch(
        plane: Literal["XY", "XZ", "YZ"] = "XY", name: str | None = None
    ) -> ObjectResult:
        """Create and activate a sketch on a principal datum plane."""
        return ObjectResult(**await call("nx_create_sketch", {"plane": plane, "name": name}))

    @mcp.tool(annotations=ToolAnnotations(read_only_hint=False, destructive_hint=False))
    async def nx_sketch_line(sketch_id: str, start: Point2D, end: Point2D) -> ObjectResult:
        """Add a line to an explicit sketch reference, using the work part's native units."""
        return ObjectResult(
            **await call(
                "nx_sketch_line",
                {"sketch_id": sketch_id, "start": start.model_dump(), "end": end.model_dump()},
            )
        )

    @mcp.tool(annotations=ToolAnnotations(read_only_hint=False, destructive_hint=False))
    async def nx_sketch_rectangle(
        sketch_id: str, corner1: Point2D, corner2: Point2D
    ) -> ObjectListResult:
        """Add a rectangle to an explicit sketch reference, using the work part's native units."""
        return ObjectListResult(
            **await call(
                "nx_sketch_rectangle",
                {
                    "sketch_id": sketch_id,
                    "corner1": corner1.model_dump(),
                    "corner2": corner2.model_dump(),
                },
            )
        )

    @mcp.tool(annotations=ToolAnnotations(read_only_hint=False, destructive_hint=False))
    async def nx_finish_sketch(sketch_id: str) -> ObjectResult:
        """Deactivate and finish an explicit sketch reference."""
        return ObjectResult(**await call("nx_finish_sketch", {"sketch_id": sketch_id}))

    @mcp.tool(annotations=ToolAnnotations(read_only_hint=False, destructive_hint=False))
    async def nx_extrude(
        sketch_id: str,
        distance: Annotated[float, Field(gt=0, allow_inf_nan=False)],
        reverse: bool = False,
    ) -> ExtrudeResult:
        """Extrude a sketch into a new body; distance uses the work part's native units."""
        return ExtrudeResult(
            **await call(
                "nx_extrude",
                {"sketch_id": sketch_id, "distance": distance, "reverse": reverse},
            )
        )

    @mcp.tool(annotations=ToolAnnotations(read_only_hint=False, destructive_hint=True))
    async def nx_undo() -> OperationResult:
        """Undo the last visible NX MCP operation."""
        return OperationResult(**await call("nx_undo", {}))

    @mcp.tool(annotations=ToolAnnotations(read_only_hint=False, destructive_hint=False))
    async def nx_fit_view() -> OperationResult:
        """Fit the active modeling view."""
        return OperationResult(**await call("nx_fit_view", {}))

    names = CERTIFIED_TOOL_NAMES
    if enable_mechanical:
        names = names | {"nx_sketch_circle", "nx_sketch_arc", "nx_through_hole", "nx_finish_edge"}
        names |= {"nx_grid_holes", "nx_ring_holes", "nx_revolve_solid", "nx_combine_solids"}
        write = ToolAnnotations(read_only_hint=False, destructive_hint=False)

        @mcp.tool(annotations=write)
        async def nx_sketch_arc(
            sketch_id: str,
            center: Point2D,
            radius: Annotated[float, Field(gt=0, allow_inf_nan=False)],
            start_deg: Annotated[float, Field(ge=0, lt=360)],
            end_deg: Annotated[float, Field(gt=0, le=360)],
        ) -> ObjectResult:
            """Add a counterclockwise sketch arc from +X, 0 <= start < end <= 360 degrees."""
            return ObjectResult(
                **await call(
                    "nx_add_arc",
                    {
                        "sketch_id": sketch_id,
                        "center": center.model_dump(),
                        "radius": radius,
                        "start_deg": start_deg,
                        "end_deg": end_deg,
                    },
                )
            )

        @mcp.tool(annotations=write)
        async def nx_sketch_circle(
            sketch_id: str,
            center: Point2D,
            radius: Annotated[float, Field(gt=0, allow_inf_nan=False)],
        ) -> ObjectResult:
            """Add a full circle in sketch coordinates using native length units."""
            return await nx_sketch_arc(sketch_id, center, radius, 0, 360)

        @mcp.tool(annotations=write)
        async def nx_through_hole(
            body_id: str,
            center: Point2D,
            diameter: Annotated[float, Field(gt=0, allow_inf_nan=False)],
        ) -> ObjectResult:
            """Drill a plain through hole from the unique +Z top of a horizontal mm plate. Absolute XY in mm."""
            return ObjectResult(
                **await call(
                    "nx_through_hole",
                    {
                        "body_id": body_id,
                        "center": center.model_dump(),
                        "diameter": diameter,
                    },
                )
            )

        @mcp.tool(annotations=write)
        async def nx_finish_edge(
            body_id: str,
            corner: Point2D,
            kind: Literal["fillet", "chamfer"],
            size: Annotated[float, Field(gt=0, allow_inf_nan=False)],
        ) -> ObjectResult:
            """Round or symmetrically chamfer a vertical edge of a plain mm block. Use absolute corner XY and radius or offset in mm."""
            return ObjectResult(
                **await call(
                    "nx_finish_edge",
                    {
                        "body_id": body_id,
                        "corner": corner.model_dump(),
                        "kind": kind,
                        "size": size,
                    },
                )
            )

        async def hole_group(
            body_id: str, centers: list[Point2D], diameter: float, pattern: str
        ) -> ObjectListResult:
            args: dict[str, Any] = {
                "body_id": body_id,
                "centers": [p.model_dump() for p in centers],
                "diameter": diameter,
            }
            if pattern:
                if os.getenv("NX_MCP_ENABLE_PATTERNS") != "1":
                    raise MCPToolError("Experimental associative patterns are disabled")
                args["pattern"] = pattern
            return ObjectListResult(**await call("nx_hole_group", args))

        @mcp.tool(annotations=write)
        async def nx_grid_holes(
            body_id: str,
            origin: Point2D,
            columns: Annotated[int, Field(ge=1, le=16)],
            rows: Annotated[int, Field(ge=1, le=16)],
            pitch_x: Annotated[float, Field(ge=0, allow_inf_nan=False)],
            pitch_y: Annotated[float, Field(ge=0, allow_inf_nan=False)],
            diameter: Annotated[float, Field(gt=0, allow_inf_nan=False)],
            associative: bool = False,
        ) -> ObjectListResult:
            """Drill 2–16 holes in absolute mm. Experimental associative mode returns seed and pattern."""
            if (
                not 2 <= rows * columns <= 16
                or (columns > 1 and pitch_x <= diameter)
                or (rows > 1 and pitch_y <= diameter)
            ):
                raise MCPToolError("Require 2 to 16 non-touching holes")
            centers = [
                Point2D(x=origin.x + i * pitch_x, y=origin.y + j * pitch_y)
                for j in range(rows)
                for i in range(columns)
            ]
            return await hole_group(body_id, centers, diameter, "grid" if associative else "")

        @mcp.tool(annotations=write)
        async def nx_ring_holes(
            body_id: str,
            center: Point2D,
            pitch_radius: Annotated[float, Field(gt=0, allow_inf_nan=False)],
            count: Annotated[int, Field(ge=2, le=16)],
            diameter: Annotated[float, Field(gt=0, allow_inf_nan=False)],
            associative: bool = False,
        ) -> ObjectListResult:
            """Drill evenly spaced through holes starting at absolute +X in mm. Experimental associative mode returns seed and pattern."""
            if 2 * pitch_radius * math.sin(math.pi / count) <= diameter:
                raise MCPToolError("Ring holes must not overlap or touch")
            centers = [
                Point2D(
                    x=center.x + pitch_radius * math.cos(math.tau * i / count),
                    y=center.y + pitch_radius * math.sin(math.tau * i / count),
                )
                for i in range(count)
            ]
            return await hole_group(body_id, centers, diameter, "ring" if associative else "")

        @mcp.tool(annotations=write)
        async def nx_revolve_solid(sketch_id: str, axis: Literal["x", "y"]) -> ExtrudeResult:
            """Revolve a closed sketch 360 degrees around its local X or Y axis to make one new solid."""
            return ExtrudeResult(
                **await call("nx_revolve_solid", {"sketch_id": sketch_id, "axis": axis})
            )

        @mcp.tool(annotations=ToolAnnotations(read_only_hint=False, destructive_hint=True))
        async def nx_combine_solids(
            body_id: str, other_body_id: str, operation: Literal["unite", "subtract", "intersect"]
        ) -> ExtrudeResult:
            """Combine two explicit mm solids into one. Consumes the tool (other_body_id). Refresh all IDs after use."""
            return ExtrudeResult(
                **await call(
                    "nx_combine_solids",
                    {"body_id": body_id, "other_body_id": other_body_id, "operation": operation},
                )
            )

    if enable_inspection:
        names = names | {"nx_get_bounding_box", "nx_measure_volume", "nx_measure_distance"}
        readonly = ToolAnnotations(read_only_hint=True, destructive_hint=False)

        @mcp.tool(annotations=readonly)
        async def nx_get_bounding_box(body_id: str) -> BoundingBoxResult:
            """Read exact work-part absolute bounds for a body ID, independent of WCS."""
            return BoundingBoxResult(**await call("nx_inspect_box", {"body_id": body_id}))

        @mcp.tool(annotations=readonly)
        async def nx_measure_volume(body_id: str) -> VolumeResult:
            """Read a solid body's volume in cubic work-part units."""
            return VolumeResult(**await call("nx_inspect_volume", {"body_id": body_id}))

        @mcp.tool(annotations=readonly)
        async def nx_measure_distance(body_id: str, other_body_id: str) -> DistanceResult:
            """Read minimum separation of two work-part bodies in native length units."""
            return DistanceResult(
                **await call(
                    "nx_inspect_distance", {"body_id": body_id, "other_body_id": other_body_id}
                )
            )

    if enable_experimental:
        from nx_mcp.experimental import add_experimental_tools

        add_experimental_tools(
            mcp,
            call,
            names,
            workspace,
            enable_journal=enable_journal,
        )

    return mcp
