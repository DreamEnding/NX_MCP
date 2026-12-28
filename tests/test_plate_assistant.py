"""Tests for the optional Copilot plate extraction process."""

import json
import subprocess
import sys
from pathlib import Path

import pytest

from nx_mcp import plate_assistant as assistant


def answer(arguments):
    function = {"name": "propose_plate", "arguments": json.dumps(arguments)}
    return {"choices": [{"message": {"tool_calls": [{"type": "function", "function": function}]}}]}


def test_review_sources_are_field_specific_and_conservative():
    draft = {"length": "25.4", "width": "60", "thickness": "10", "margin": "8"}
    previous = {"length": "20", "width": "60", "thickness": "8", "diameter": "4"}
    assert assistant.review_sources("长 1 inch，厚度 10 mm", draft, previous) == {
        "length": "1 inch → 25.4 mm",
        "width": "unchanged",
        "thickness": "10 mm",
        "margin": "proposal",
    }
    for text in ("长 2 cm", "长 1 inch，长 2 cm", "长 1 inchx", "长 1 inch + 3 mm"):
        assert assistant.review_sources(text, draft, previous)["length"] == "proposal"
    assert assistant.review_sources("width: 6 cm", draft, {})["width"] == "6 cm → 60 mm"


def test_extract_complete_and_incomplete():
    proposal = {"length": 120, "width": 80.5, "thickness": None, "supported": True}
    assert assistant.parse(answer(proposal)) == {"length": "120", "width": "80.5", "thickness": ""}
    proposal["thickness"] = 2.5
    assert assistant.parse(answer(proposal))["thickness"] == "2.5"


def test_four_hole_draft_can_be_completed_revised_and_removed():
    base = {"length": 120, "width": 80, "thickness": 10, "supported": True}
    first = assistant.parse(answer({**base, "four_holes": True, "diameter": 9, "margin": None}))
    assert first["diameter"] == "9" and first["margin"] == ""
    patch = dict.fromkeys(assistant.FIELDS)
    patch.update(supported=True, four_holes=None, diameter=None, margin=12)
    second = assistant.parse(answer(patch), first)
    assert second == {**first, "margin": "12"}
    changed = assistant.parse(answer({**patch, "margin": None, "width": 85}), second)
    assert changed == {**second, "width": "85"}
    plain = assistant.parse(answer({**patch, "margin": None, "four_holes": False}), changed)
    assert plain == {"length": "120", "width": "85", "thickness": "10"}


@pytest.mark.parametrize("flag, diameter", [(False, 9), (None, 9), ("true", 9), (True, -1)])
def test_invalid_hole_request(flag, diameter):
    data = {"length": 120, "width": 80, "thickness": 10, "supported": True}
    with pytest.raises(ValueError):
        assistant.parse(answer({**data, "four_holes": flag, "diameter": diameter, "margin": None}))


def test_followups_keep_unmentioned_dimensions_and_never_mutate_prior():
    first = {"length": "120", "width": "75", "thickness": ""}
    patch = {"length": None, "width": None, "thickness": 8, "supported": True}
    complete = assistant.parse(answer(patch), first)
    assert complete == {**first, "thickness": "8"}
    changed = assistant.parse(answer({**patch, "thickness": 12.5}), complete)
    assert changed == {"length": "120", "width": "75", "thickness": "12.5"}
    assert first["thickness"] == ""
    assert complete["thickness"] == "8"
    assert assistant.parse(answer(patch)) == {"length": "", "width": "", "thickness": "8"}
    for invalid in [None, -1, "12", True]:
        with pytest.raises(ValueError):
            assistant.parse(answer({**patch, "thickness": invalid}), complete)


@pytest.mark.parametrize("bad", ["-1", "1e2", "nan", "1,2", "0", "10 mm", "1\n", True, None])
def test_reject_invalid_context_before_network(bad):
    draft = {"length": "120", "width": bad, "thickness": ""}
    with pytest.raises(ValueError):
        assistant.propose("http://127.0.0.1:1/v1", "test", "", "厚度8", draft=draft)


def test_context_rejects_unexpected_fields():
    draft = {"length": "120", "width": "75", "thickness": "", "path": "private.prt"}
    with pytest.raises(ValueError):
        assistant.propose("http://127.0.0.1:1/v1", "test", "", "厚度8", draft=draft)


@pytest.mark.parametrize("invalid", [0, -2, True, "12", [], float("inf"), 1e-30, 1e20])
def test_invalid_dimension(invalid):
    with pytest.raises(ValueError):
        assistant.parse(answer({"length": invalid, "width": 2, "thickness": 1, "supported": True}))


def test_refuse_unsupported_and_unexpected_calls():
    data = {"length": 5, "width": 2, "thickness": 1, "supported": True}
    for arg in ({**data, "supported": False}, {**data, "command": "run"}, {}, []):
        with pytest.raises(ValueError):
            assistant.parse(answer(arg))
    response = answer(data)
    calls = response["choices"][0]["message"]["tool_calls"]
    calls[0]["function"]["name"] = "nx_extrude"
    with pytest.raises(ValueError):
        assistant.parse(response)
    calls[0]["function"]["name"] = "propose_plate"
    calls.append(calls[0])
    with pytest.raises(ValueError):
        assistant.parse(response)


@pytest.mark.parametrize(
    "url",
    [
        "http://example.com",
        "https://user:pw@example.org",
        "file:///C:/test",
        "https://example.org/?key=x",
        "http://localhost.example.org",
    ],
)
def test_invalid_endpoint(url):
    with pytest.raises(ValueError):
        assistant.endpoint(url)


@pytest.mark.parametrize("language, message", [(None, "无法提取"), ("en", "Cannot extract")])
def test_worker_stdio(tmp_path, language, message):
    request = {"base": "http://remote.invalid", "model": "test", "key": "private", "prompt": "part"}
    if language:
        request["language"] = language
    result = subprocess.run(
        [sys.executable, "-I", "-S", "-X", "utf8", str(Path(assistant.__file__).resolve())],
        input=json.dumps(request),
        capture_output=True,
        text=True,
        encoding="utf-8",
        cwd=tmp_path,
        timeout=10,
        check=True,
    )
    assert message in json.loads(result.stdout)["error"]
    assert "private" not in result.stdout + result.stderr


@pytest.mark.parametrize("language, probe", [("zh", assistant.TEST), ("en", assistant.TEST_EN)])
def test_local_provider_request_and_fixed_probe(language, probe):
    from http.server import BaseHTTPRequestHandler, HTTPServer
    from threading import Thread

    calls = []

    class Handler(BaseHTTPRequestHandler):
        def do_POST(self):
            payload = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            calls.append((self.path, self.headers.get("Authorization"), payload))
            data = {"length": 100, "width": 60, "thickness": 20, "supported": True}
            self.send_response(200)
            self.end_headers()
            self.wfile.write(json.dumps(answer(data)).encode())

    with HTTPServer(("127.0.0.1", 0), Handler) as server:
        thread = Thread(target=server.serve_forever, daemon=True)
        thread.start()
        try:
            base = f"http://127.0.0.1:{server.server_port}/v1/"
            draft = {"length": "55", "width": "42", "thickness": ""}
            for test in [False, True]:
                result = assistant.propose(
                    base, "fixture", "dummy-token", "底板", test, draft, language
                )
                assert result == {"length": "100", "width": "60", "thickness": "20"}
        finally:
            server.shutdown()
            thread.join(timeout=2)
    for (path, auth, payload), prompt in zip(calls, ["底板", probe], strict=True):
        assert path == "/v1/chat/completions"
        assert auth == "Bearer dummy-token"
        assert payload["model"] == "fixture"
        assert payload["messages"][-1]["content"] == prompt
        assert ("55" in json.dumps(payload["messages"])) == (prompt != probe)
        assert payload["tool_choice"]["function"]["name"] == "propose_plate"
        assert "dummy-token" not in json.dumps(payload)
