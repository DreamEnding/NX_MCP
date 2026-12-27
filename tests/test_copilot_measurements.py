"""Compile the panel measurement code against deterministic NX doubles."""

import os
import subprocess
import sys
from pathlib import Path

import pytest


@pytest.mark.fake_nx
@pytest.mark.skipif(sys.platform != "win32", reason="Windows .NET Framework compiler")
def test_copilot_measurements(tmp_path):
    compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
    if not compiler.exists():
        pytest.skip("in-box .NET Framework compiler unavailable")
    root = Path(__file__).resolve().parents[1]
    exe = tmp_path / "MeasureTests.exe"
    workflow = (root / "nx_gui_bridge/PlateWorkflow.cs").read_text(encoding="utf-8")
    # Exercise the production undo branch without loading NXOpen or WinForms.
    undo = tmp_path / "Undo.cs"
    undo.write_text(
        "using System; using System.Linq; using NXOpen; using System.Collections.Generic; "
        "using TagSet = System.Collections.Generic.HashSet<NXOpen.Tag>; "
        "namespace NxMcp.GuiBridge {"
        "partial class Executor {"
        + workflow[
            workflow.index("internal sealed class PlateState") : workflow.index(
                "private static Face PlateFace"
            )
        ]
        + 'internal string Undo(Part work, PlatePlan plan, bool undo = true) { string id = "part";'
        + workflow[
            workflow.index("var bodies = work.Bodies") : workflow.index(
                "if (plan == null || bodies.Length != 0"
            )
        ]
        + "throw new Exception(); } } }",
        encoding="utf-8",
    )
    subprocess.run(
        [
            compiler,
            "/nologo",
            "/langversion:5",
            "/codepage:65001",
            f"/out:{exe}",
            undo,
            root / "nx_gui_bridge/UiText.cs",
            root / "nx_gui_bridge/PanelMeasurement.cs",
            root / "nx_gui_bridge/PlatePlan.cs",
            root / "tests/panel_measurement_harness.cs",
        ],
        timeout=30,
        check=True,
    )
    subprocess.run([exe], timeout=15, check=True)
