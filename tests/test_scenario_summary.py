from xml.etree import ElementTree as ET

import pytest
from examples.summarize_scenarios import PROFILES, summarize


def suite():
    root = ET.Element("testsuite")
    properties = ET.SubElement(root, "properties")
    ET.SubElement(properties, "property", name="bridge_implementation", value="python_batch")
    ET.SubElement(properties, "property", name="nx_version", value="v2506")
    for profile in PROFILES:
        ET.SubElement(root, "testcase", name=f"test_mechanical_solid[{profile}]", time="1.5")
    return root


def test_summary_counts_errors_and_skips_without_exposing_logs():
    root = suite()
    ET.SubElement(root[1], "failure", message="private")
    ET.SubElement(root[2], "error")
    ET.SubElement(root[3], "skipped")
    report = summarize(root, "2506.4021")
    assert report["passed"] == len(PROFILES) - 3
    assert report["seconds"] == 1.5 * len(PROFILES)
    assert report["first_pass_rate"] == pytest.approx(report["passed"] / len(PROFILES))
    assert report["model_calls"] == 0
    assert "private" not in str(report)
    assert report["handoff_rate"] == pytest.approx(3 / len(PROFILES))
    assert report["final_pass_rate"] == report["first_pass_rate"]
    assert report["false_successes"] is None


@pytest.mark.parametrize("change", ["ambiguous", "unknown", "duplicate", "count", "overflow"])
def test_summary_never_certifies_ambiguous_evidence(change):
    root = suite()
    if change == "ambiguous":
        ET.SubElement(root[1], "failure")
        ET.SubElement(root[1], "skipped")
    elif change == "unknown":
        ET.SubElement(root[1], "unknown")
    elif change == "duplicate":
        root[0].append(root[0][0])
    elif change == "overflow":
        root[1].set("time", "1e308")
        root[2].set("time", "1e308")
    else:
        root.set("failures", "1")
    with pytest.raises(ValueError):
        summarize(root, "2506.4021")


@pytest.mark.parametrize("change", ["missing", "duplicate", "bridge", "build", "time"])
def test_summary_rejects_incomplete_or_ambiguous_evidence(change):
    root = suite()
    if change == "missing":
        root.remove(root[1])
    elif change == "duplicate":
        root.append(root[1])
    elif change == "bridge":
        root[0][0].set("value", "unknown")
    elif change == "time":
        root[1].set("time", "nan")
    with pytest.raises(ValueError):
        summarize(root, "2206.9101" if change == "build" else "2506.4021")
