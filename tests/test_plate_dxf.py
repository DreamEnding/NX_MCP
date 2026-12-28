"""Offline tests for the intentionally narrow drawing reader."""

import pytest
from examples.plate_dxf import extract


def drawing(units=4, extra="", outline=""):
    header = f"0\nSECTION\n2\nHEADER\n9\n$INSUNITS\n70\n{units}\n0\nENDSEC\n"
    points = outline or "10 0 20 0 10 120 20 0 10 120 20 80 10 0 20 80"
    body = "0 SECTION 2 ENTITIES 0 LWPOLYLINE 90 4 70 1 " + points + " " + extra
    return header + "\n".join((body + " 0 ENDSEC 0 EOF").split())


def test_plate_dxf_preserves_missing_thickness_and_units():
    assert extract(drawing(1)) == {"length": 3048, "width": 2032, "thickness": None}
    holes = " ".join(f"0 CIRCLE 10 {x} 20 {y} 40 4.5" for x in (12, 108) for y in (12, 68))
    assert extract(drawing(extra=holes)) == {
        "length": 120,
        "width": 80,
        "thickness": None,
        "diameter": 9,
        "margin": 12,
    }
    for bad in (holes.replace("108", "107"), holes.replace("4.5", "5", 1), holes * 2):
        with pytest.raises(ValueError):
            extract(drawing(extra=bad))


@pytest.mark.parametrize(
    "change",
    [
        drawing(0),
        drawing(extra="42 1"),
        drawing(extra="0 INSERT"),
        drawing(extra="0 CIRCLE 10 8 20 8 40 3"),
        drawing(extra="210 1"),
        drawing(outline="10 0 20 0 10 120 20 80 10 120 20 0 10 0 20 80"),
        drawing().replace("120", "nan"),
        drawing().replace("70\n1", "70\n0"),
        drawing() + "\n0\nINSERT",
        drawing()[:-3],
    ],
)
def test_plate_dxf_rejects_partial_or_ambiguous_geometry(change):
    with pytest.raises(ValueError):
        extract(change)
