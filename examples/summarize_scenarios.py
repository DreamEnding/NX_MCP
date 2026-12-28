"""Summarize one dedicated, local mechanical acceptance JUnit file without copying logs."""

import argparse
import json
import math
import re
from pathlib import Path
from xml.etree import ElementTree as ET

PROFILES = (
    "circle",
    "arc",
    "hole",
    "fillet",
    "chamfer",
    "grid",
    "ring",
    "unite",
    "subtract",
    "intersect",
    "bracket",
)


def summarize(root: ET.Element, build: str) -> dict:
    if root.tag == "testsuites" and len(root) == 1:
        root = root[0]
    if root.tag != "testsuite":
        raise ValueError("Supply a single pytest suite")
    properties = {
        item.get("name"): item.get("value") for item in root.findall("properties/property")
    }
    if len(properties) != len(root.findall("properties/property")):
        raise ValueError("Duplicate suite properties")
    mode = properties.get("hole_mode", "independent")
    if mode not in ("independent", "associative"):
        raise ValueError("Unknown hole mode")
    bridge = properties.get("bridge_implementation")
    if bridge not in ("python_batch", "csharp_gui"):
        raise ValueError("Missing or unknown bridge")
    if (
        not re.fullmatch(r"[0-9]{4}\.[0-9]+", build)
        or properties.get("nx_version") != "v" + build[:4]
    ):
        raise ValueError("Check the NX build against the runner")
    rows = {}
    for case in root.findall("testcase"):
        name = re.fullmatch(r"test_mechanical_solid\[([a-z]+)\]", case.get("name", ""))
        if not name or name[1] not in PROFILES or name[1] in rows:
            raise ValueError("Unexpected or duplicate scenario")
        duration = float(case.get("time", "nan"))
        if not math.isfinite(duration) or duration < 0:
            raise ValueError("Invalid case duration")
        outcomes = [
            node.tag for node in case if node.tag not in ("system-out", "system-err", "properties")
        ]
        if len(outcomes) > 1 or set(outcomes) - {"error", "failure", "skipped"}:
            raise ValueError("Ambiguous case outcome")
        status = outcomes[0] if outcomes else "passed"
        rows[name[1]] = {"status": status, "seconds": duration}
    if set(rows) != set(PROFILES):
        raise ValueError("Incomplete mechanical suite")
    counts = {"tests": len(rows)}
    for key, outcome in (("errors", "error"), ("failures", "failure"), ("skipped", "skipped")):
        counts[key] = sum(row["status"] == outcome for row in rows.values())
    if any(key in root.attrib and int(root.attrib[key]) != n for key, n in counts.items()):
        raise ValueError("Suite totals disagree with cases")
    seconds = sum(row["seconds"] for row in rows.values())
    if not math.isfinite(seconds):
        raise ValueError("Invalid total duration")
    passed = sum(row["status"] == "passed" for row in rows.values())
    return {
        "nx_build": build,
        "bridge": bridge,
        "passed": passed,
        "first_pass_rate": passed / len(rows),
        "workflow": "mechanical",
        "hole_mode": mode,
        "model_version": None,
        "final_pass_rate": passed / len(rows),
        "handoff_rate": (len(rows) - passed) / len(rows),
        "false_successes": None,
        "seconds": round(seconds, 3),
        "model_calls": 0,
        "model_cost": 0,
        "automatic_retries": 0,
        "cases": rows,
    }


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("junit", type=Path)
    parser.add_argument("--nx-build", required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    report = summarize(ET.parse(args.junit).getroot(), args.nx_build)
    with args.output.open("x", encoding="utf-8") as stream:
        json.dump(report, stream, indent=2, allow_nan=False)
        stream.write("\n")
    if report["passed"] != len(PROFILES):
        raise SystemExit("At least one scenario failed or was skipped")


if __name__ == "__main__":
    main()
