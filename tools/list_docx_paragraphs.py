from __future__ import annotations

import sys
from pathlib import Path

from docx import Document


sys.stdout.reconfigure(encoding="utf-8")
doc = Document(Path(sys.argv[1]))
for index, paragraph in enumerate(doc.paragraphs):
    has_drawing = bool(paragraph._element.xpath(".//w:drawing|.//w:pict"))
    text = paragraph.text.replace("\n", "\\n")
    if text.strip() or has_drawing:
        print(
            f"{index:03d}\tstyle={paragraph.style.name if paragraph.style else ''}"
            f"\tdrawing={has_drawing}\t{text}"
        )
