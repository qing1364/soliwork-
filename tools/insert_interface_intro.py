from __future__ import annotations

from pathlib import Path

from docx import Document
from docx.enum.text import WD_ALIGN_PARAGRAPH
from docx.oxml.ns import qn
from docx.shared import Pt, RGBColor


ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / "deliverables" / "PartReuse_Studio工程师操作指南_Windows10_参考版式.docx"
OUTPUT = ROOT / "deliverables" / "PartReuse_Studio工程师操作指南_Windows10_已补充界面说明.docx"

FONT = "微软雅黑"
COLOR = RGBColor(0x20, 0x21, 0x24)


def format_run(run, bold=False):
    run.font.name = FONT
    r_fonts = run._element.get_or_add_rPr().get_or_add_rFonts()
    r_fonts.set(qn("w:ascii"), FONT)
    r_fonts.set(qn("w:hAnsi"), FONT)
    r_fonts.set(qn("w:eastAsia"), FONT)
    run.font.size = Pt(9.5)
    run.font.bold = bold
    run.font.color.rgb = COLOR


def fill_paragraph(paragraph, label, text):
    paragraph.clear()
    paragraph.alignment = WD_ALIGN_PARAGRAPH.LEFT
    paragraph.paragraph_format.left_indent = Pt(0)
    paragraph.paragraph_format.first_line_indent = Pt(0)
    paragraph.paragraph_format.space_before = Pt(0)
    paragraph.paragraph_format.space_after = Pt(2)
    paragraph.paragraph_format.line_spacing = 1.2
    format_run(paragraph.add_run(label), bold=True)
    format_run(paragraph.add_run(text))


def add_image_alt_text(doc):
    descriptions = iter(
        [
            "产品目录作为输入的界面示例",
            "单个零件文件拖入软件的界面示例",
        ]
    )
    for drawing in doc._element.xpath(".//w:drawing"):
        nodes = drawing.xpath(".//wp:docPr")
        if not nodes:
            continue
        node = nodes[0]
        if not node.get("descr") and not node.get("title"):
            description = next(descriptions, "PartReuse Studio 操作界面示例")
            node.set("descr", description)
            node.set("title", description)


def main():
    doc = Document(SOURCE)
    paragraphs = doc.paragraphs
    target_heading = next(
        i for i, p in enumerate(paragraphs) if p.text.strip() == "二、使用前准备"
    )
    blank_indices = [
        i
        for i in range(max(0, target_heading - 6), target_heading)
        if not paragraphs[i].text.strip()
        and not paragraphs[i]._element.xpath(".//w:drawing|.//w:pict")
    ]
    if len(blank_indices) < 3:
        raise RuntimeError("在“二、使用前准备”前未找到三个可用空白段落。")
    selected = blank_indices[-3:]
    fill_paragraph(
        paragraphs[selected[0]],
        "左侧（工程问答助手）：",
        "显示问答记录、当前问答范围、已导入文件或文件夹以及问题输入框。可导入产品数据，并针对全局结果或当前选中的 A/B 候选追问几何和尺寸差异；点击“展开”可扩大问答区域。",
    )
    fill_paragraph(
        paragraphs[selected[1]],
        "中间（零件对比分析区）：",
        "顶部显示可比较零件、高度复用、改型复用和独特零件数量；下方显示相似候选、公共零件、独特零件、零件实际数据和镜像件等页签，用于筛选候选并查看综合分、几何分、尺寸分、证据覆盖率及 A/B 实际数据。",
    )
    fill_paragraph(
        paragraphs[selected[2]],
        "右侧（AI 工程分析报告）：",
        "显示“提取数据”“AI分析”按钮及产品级全局报告，包括总体结论、平均几何相似度、平均尺寸匹配度、证据覆盖率、公共零件、复用机会、风险提示和优先行动清单。",
    )
    add_image_alt_text(doc)
    doc.save(OUTPUT)
    print(OUTPUT)


if __name__ == "__main__":
    main()
