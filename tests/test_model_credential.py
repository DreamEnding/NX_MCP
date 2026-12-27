"""Exercise target isolation without contacting any service or reading user keys."""

import os
import subprocess
import sys
from pathlib import Path

import pytest


@pytest.mark.skipif(sys.platform != "win32", reason="Windows Credential Manager")
def test_model_credential(tmp_path):
    compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
    if not compiler.exists():
        pytest.skip("in-box compiler unavailable")
    root = Path(__file__).resolve().parents[1] / "nx_gui_bridge"
    harness = tmp_path / "Credentials.cs"
    harness.write_text(
        """
using System;
using System.ComponentModel;
using NxMcp.GuiBridge;

class Credentials
{
    static void Main()
    {
        string model = Guid.NewGuid().ToString("N");
        string address = "http://127.0.0.1:1/v1";
        string target = ModelCredential.Target(address, model);
        if (target == ModelCredential.Target(address, model + "2") ||
            target == ModelCredential.Target(address + "/other", model) ||
            target.Contains(model) || target.Contains("127.")) throw new Exception("target");
        foreach (string invalid in new[] { "http://example.org", "https://key@example.org", "invalid" })
        {
            try { ModelCredential.Target(invalid, model); }
            catch (ArgumentException) { continue; }
            throw new Exception("invalid address accepted");
        }
        if (Environment.GetEnvironmentVariable("NX_MCP_TEST_CREDENTIALS") != "1") return;
        string synthetic = Guid.NewGuid().ToString("N");
        ModelCredential.Save(target, synthetic);
        try
        {
            if (ModelCredential.Read(target) != synthetic) throw new Exception("round trip");
        }
        finally { ModelCredential.Delete(target); }
        try { ModelCredential.Read(target); }
        catch (Win32Exception error) { if (error.NativeErrorCode == 1168) return; throw; }
        throw new Exception("test credential still present");
    }
}
""",
        encoding="utf-8",
    )
    exe = tmp_path / "Credentials.exe"
    subprocess.run(
        [
            compiler,
            "/nologo",
            "/codepage:65001",
            f"/out:{exe}",
            root / "UiText.cs",
            root / "ModelCredential.cs",
            harness,
        ],
        check=True,
        timeout=30,
    )
    subprocess.run([exe], check=True, timeout=15)
