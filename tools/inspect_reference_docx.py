from __future__ import annotations

import hashlib
import json
import sys
import zipfile
from pathlib import Path

from docx import Document
from docx.oxml.ns import qn


def val(v):
    if v is None:
        return None
    if hasattr(v, "pt"):
        return round(v.pt, 3)
    if hasattr(v, "inches"):
        return round(v.inches, 4)
    return str(v)


def font_info(font):
    return {
        "name": font.name,
        "size_pt": val(font.size),
        "bold": font.bold,
        "italic": font.italic,
        "underline": font.underline,
        "color": font.color.rgb and str(font.color.rgb),
    }


def paragraph_info(p):
    pf = p.paragraph_format
    return {
        "text": p.text,
        "style": p.style.name if p.style else None,
        "alignment": str(p.alignment),
        "left_indent_in": val(pf.left_indent),
        "right_indent_in": val(pf.right_indent),
        "first_line_indent_in": val(pf.first_line_indent),
        "space_before_pt": val(pf.space_before),
        "space_after_pt": val(pf.space_after),
        "line_spacing": str(pf.line_spacing),
        "keep_with_next": pf.keep_with_next,
        "keep_together": pf.keep_together,
        "page_break_before": pf.page_break_before,
        "runs": [
            {"text": r.text, **font_info(r.font)}
            for r in p.runs
            if r.text or r._element.xpath(".//w:drawing|.//w:pict")
        ],
    }


def cell_shading(cell):
    tc_pr = cell._tc.tcPr
    shd = tc_pr.find(qn("w:shd"))
    return None if shd is None else shd.get(qn("w:fill"))


def border_info(tc):
    tc_pr = tc.tcPr
    borders = tc_pr.find(qn("w:tcBorders"))
    if borders is None:
        return {}
    out = {}
    for side in ("top", "left", "bottom", "right", "insideH", "insideV"):
        el = borders.find(qn(f"w:{side}"))
        if el is not None:
            out[side] = {
                "val": el.get(qn("w:val")),
                "sz": el.get(qn("w:sz")),
                "color": el.get(qn("w:color")),
            }
    return out


def main():
    path = Path(sys.argv[1]).resolve()
    doc = Document(path)
    report = {
        "path": str(path),
        "sha256": hashlib.sha256(path.read_bytes()).hexdigest(),
        "size": path.stat().st_size,
        "paragraphs": [paragraph_info(p) for p in doc.paragraphs],
        "sections": [],
        "styles": [],
        "tables": [],
        "headers": [],
        "footers": [],
        "package_parts": [],
    }
    for i, sec in enumerate(doc.sections):
        report["sections"].append(
            {
                "index": i,
                "start_type": str(sec.start_type),
                "orientation": str(sec.orientation),
                "page_width_in": val(sec.page_width),
                "page_height_in": val(sec.page_height),
                "top_margin_in": val(sec.top_margin),
                "bottom_margin_in": val(sec.bottom_margin),
                "left_margin_in": val(sec.left_margin),
                "right_margin_in": val(sec.right_margin),
                "header_distance_in": val(sec.header_distance),
                "footer_distance_in": val(sec.footer_distance),
                "different_first_page": sec.different_first_page_header_footer,
            }
        )
        report["headers"].append(
            {
                "section": i,
                "paragraphs": [paragraph_info(p) for p in sec.header.paragraphs],
            }
        )
        report["footers"].append(
            {
                "section": i,
                "paragraphs": [paragraph_info(p) for p in sec.footer.paragraphs],
            }
        )
    for style in doc.styles:
        if style.type == 1:
            pf = style.paragraph_format
            report["styles"].append(
                {
                    "name": style.name,
                    "style_id": style.style_id,
                    "base_style": style.base_style and style.base_style.name,
                    "font": font_info(style.font),
                    "paragraph": {
                        "alignment": str(pf.alignment),
                        "left_indent_in": val(pf.left_indent),
                        "first_line_indent_in": val(pf.first_line_indent),
                        "space_before_pt": val(pf.space_before),
                        "space_after_pt": val(pf.space_after),
                        "line_spacing": str(pf.line_spacing),
                    },
                }
            )
    for ti, table in enumerate(doc.tables):
        tbl_pr = table._tbl.tblPr
        width = tbl_pr.find(qn("w:tblW"))
        report["tables"].append(
            {
                "index": ti,
                "style": table.style and table.style.name,
                "rows": len(table.rows),
                "cols": len(table.columns),
                "alignment": str(table.alignment),
                "width": None
                if width is None
                else {"type": width.get(qn("w:type")), "value": width.get(qn("w:w"))},
                "grid_widths": [
                    int(x.get(qn("w:w"))) for x in table._tbl.tblGrid.findall(qn("w:gridCol"))
                ],
                "cells": [
                    [
                        {
                            "text": cell.text,
                            "width_in": val(cell.width),
                            "shading": cell_shading(cell),
                            "borders": border_info(cell._tc),
                            "paragraphs": [paragraph_info(p) for p in cell.paragraphs],
                        }
                        for cell in row.cells
                    ]
                    for row in table.rows
                ],
            }
        )
    with zipfile.ZipFile(path) as zf:
        for info in zf.infolist():
            data = zf.read(info.filename)
            report["package_parts"].append(
                {
                    "path": info.filename,
                    "size": len(data),
                    "sha256": hashlib.sha256(data).hexdigest(),
                }
            )
    payload = json.dumps(report, ensure_ascii=False, indent=2)
    if len(sys.argv) > 2:
        Path(sys.argv[2]).write_text(payload, encoding="utf-8")
    else:
        print(payload)


if __name__ == "__main__":
    main()
