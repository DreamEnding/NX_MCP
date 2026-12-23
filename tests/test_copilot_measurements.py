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
    subprocess.run(
        [
            compiler,
            "/nologo",
            "/langversion:5",
            "/codepage:65001",
            f"/out:{exe}",
            root / "nx_gui_bridge/UiText.cs",
            root / "nx_gui_bridge/PanelMeasurement.cs",
            root / "nx_gui_bridge/PlatePlan.cs",
            root / "tests/panel_measurement_harness.cs",
        ],
        timeout=30,
        check=True,
    )
    subprocess.run([exe], timeout=15, check=True)
