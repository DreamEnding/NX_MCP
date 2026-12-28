"""Exercise the same request history used by the optional NX Copilot window."""

import os
import subprocess
import sys
from pathlib import Path

import pytest


@pytest.mark.fake_nx
@pytest.mark.skipif(sys.platform != "win32", reason="Windows .NET Framework compiler")
def test_copilot_history(tmp_path):
    compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
    if not compiler.exists():
        pytest.skip("in-box .NET Framework compiler unavailable")
    source = Path(__file__).resolve().parents[1] / "nx_gui_bridge/CallHistory.cs"
    harness = tmp_path / "HistoryTests.cs"
    harness.write_text(
        """
using System;
using NxMcp.GuiBridge;

class HistoryTests
{
    static void Check(bool passed, string reason)
    {
        if (!passed) throw new Exception(reason);
    }

    static void Main()
    {
        var history = new CallHistory();
        Check(history.Snapshot().Length == 0, "new session");
        var request = history.Begin("nx_extrude");
        foreach (string phase in new[] { "Queued", "Waiting", "Running", "Unknown" })
        {
            if (phase != "Queued") request.Update(phase);
            Check(history.Snapshot()[0].Phase == phase, phase);
            Check(history.Snapshot(true).Length == (phase == "Unknown" ? 1 : 0), "filter");
        }
        request.Update("Completed");
        request.Update("Waiting");
        var outcome = history.Snapshot(true)[0];
        Check(outcome.Phase == "Completed" && outcome.TimedOut, "late result");
        var restarted = new CallHistory();
        restarted.Begin("nx_extrude");
        var fresh = restarted.Snapshot()[0];
        Check(fresh.Id == outcome.Id && fresh.SessionId != outcome.SessionId, "restart identity");
        Check(outcome.SessionId.Length == 32, "local session ID");
        Check(history.Revision == 1, "late result invalidates previous counts once");
        var safe = new CallHistory();
        safe.Begin("nx_secret").Update("private/path.prt");
        var live = safe.Begin("nx_export_step");
        live.Update("Unknown");
        var report = safe.Diagnostics();
        Check(report.Contains("unknown=1") && report.Contains("failed=1"), "outcome counts");
        Check(!report.Contains("secret") && !report.Contains("private") &&
            !report.Contains(outcome.SessionId), "aggregate only");
        safe.ClearFinished();
        Check(safe.Snapshot().Length == 1 && safe.Snapshot()[0].TimedOut, "preserve pending");
        live.Update("Completed");
        Check(safe.Diagnostics().Contains("late=1"), "late completion");
        safe.ClearFinished();
        Check(safe.Snapshot().Length == 0 && safe.Revision == 2, "clear without revision loss");
        var failed = history.Begin("nx_create_part");
        failed.Update("NX_API_ERROR");
        Check(history.Snapshot(true)[0].Phase == "NX_API_ERROR", "failure code");
        var pending = history.Begin("nx_status");
        var before = history.Snapshot()[0];
        pending.Update("Completed");
        Check(before.Phase == "Queued", "stable snapshot");
        Check(before.Id != outcome.Id && before.SessionId == outcome.SessionId, "request identity");
        Check(history.Snapshot(true).Length == 2, "exclude success");
        int revision = history.Revision;
        foreach (var read in new[] { "nx_inspect_box", "nx_inspect_volume", "nx_inspect_distance" })
            history.Begin(read).Update("Completed");
        Check(history.Revision == revision, "inspection must preserve the plate undo context");
        history.Begin("nx_secret/path.prt");
        Check(!history.Snapshot()[0].Name.Contains("secret"), "invalid method");
        for (int i = 0; i < 31; i++) history.Begin("nx_status").Update("Completed");
        var rows = history.Snapshot();
        Check(rows.Length == 30 && rows[29].Name == "nx_status", "bounded session");
        Check(history.Snapshot(true).Length == 0, "evict old errors");
    }
}
""",
        encoding="utf-8",
    )
    exe = tmp_path / "HistoryTests.exe"
    subprocess.run(
        [compiler, "/nologo", "/langversion:5", "/codepage:65001", f"/out:{exe}", source, harness],
        check=True,
        timeout=30,
    )
    subprocess.run([exe], check=True, timeout=15)
