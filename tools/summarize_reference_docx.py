from __future__ import annotations

import collections
import json
import sys
from pathlib import Path


data = json.loads(Path(sys.argv[1]).read_text(encoding="utf-8"))
print(
    f"sha256={data['sha256']} size={data['size']} "
    f"paragraphs={len(data['paragraphs'])} tables={len(data['tables'])} "
    f"parts={len(data['package_parts'])}"
)
print("sections=", json.dumps(data["sections"], ensure_ascii=True))
styles = collections.Counter(p["style"] for p in data["paragraphs"])
print("paragraph_styles=", dict(styles))
font_chars = collections.Counter()
sizes = collections.Counter()
colors = collections.Counter()
alignments = collections.Counter()
spacing = collections.Counter()
for p in data["paragraphs"]:
    alignments[p["alignment"]] += 1
    spacing[
        (
            p["space_before_pt"],
            p["space_after_pt"],
            p["line_spacing"],
            p["left_indent_in"],
            p["first_line_indent_in"],
        )
    ] += 1
    for r in p["runs"]:
        n = len(r["text"])
        font_chars[r["name"]] += n
        sizes[r["size_pt"]] += n
        colors[r["color"]] += n
print("fonts_by_chars=", font_chars.most_common(10))
print("sizes_by_chars=", sizes.most_common(10))
print("colors_by_chars=", colors.most_common(10))
print("alignments=", alignments.most_common())
print("spacing_top=", spacing.most_common(12))
for table in data["tables"]:
    cell_fonts = collections.Counter()
    fills = collections.Counter()
    borders = collections.Counter()
    for row in table["cells"]:
        for cell in row:
            fills[cell["shading"]] += 1
            borders[json.dumps(cell["borders"], sort_keys=True)] += 1
            for p in cell["paragraphs"]:
                for r in p["runs"]:
                    cell_fonts[(r["name"], r["size_pt"], r["bold"], r["color"])] += len(
                        r["text"]
                    )
    print(
        "table",
        table["index"],
        "style=",
        table["style"],
        "shape=",
        (table["rows"], table["cols"]),
        "alignment=",
        table["alignment"],
        "width=",
        table["width"],
        "grid=",
        table["grid_widths"],
        "fills=",
        fills.most_common(),
        "fonts=",
        cell_fonts.most_common(6),
        "borders=",
        borders.most_common(2),
    )
print("header_nonempty=", [p["text"] for h in data["headers"] for p in h["paragraphs"] if p["text"]])
print("footer_nonempty=", [p["text"] for f in data["footers"] for p in f["paragraphs"] if p["text"]])
