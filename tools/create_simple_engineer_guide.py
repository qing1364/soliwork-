from __future__ import annotations

import shutil
import tempfile
import zipfile
import os
from pathlib import Path

from lxml import etree
from docx import Document
from docx.enum.table import WD_CELL_VERTICAL_ALIGNMENT, WD_ROW_HEIGHT_RULE
from docx.enum.text import WD_ALIGN_PARAGRAPH
from docx.oxml import OxmlElement
from docx.oxml.ns import qn
from docx.shared import Pt, RGBColor


ROOT = Path(__file__).resolve().parents[1]
REFERENCE = Path(os.environ.get("PARTREUSE_GUIDE_REFERENCE", ROOT / "references" / "guide-template.docx"))
OUTPUT = ROOT / "deliverables" / "PartReuse_Studio工程师操作指南_Windows10_参考版式.docx"
WORKING = OUTPUT.parent / "template_work" / "guide-working.docx"

FONT = "微软雅黑"
TEXT = "202124"
RED = "C00000"
HEADER_FILL = "F5F7FA"
BORDER = "DFE3E8"
TABLE_WIDTH = 9628


def set_font(run, size=9.5, bold=False, color=TEXT):
    run.font.name = FONT
    rpr = run._element.get_or_add_rPr()
    fonts = rpr.get_or_add_rFonts()
    fonts.set(qn("w:ascii"), FONT)
    fonts.set(qn("w:hAnsi"), FONT)
    fonts.set(qn("w:eastAsia"), FONT)
    run.font.size = Pt(size)
    run.font.bold = bold
    run.font.color.rgb = RGBColor.from_string(color)


def clear_body(doc):
    body = doc._element.body
    sect_pr = body.sectPr
    for child in list(body):
        if child is not sect_pr:
            body.remove(child)


def style_document(doc):
    normal = doc.styles["Normal"]
    normal.font.name = FONT
    normal._element.get_or_add_rPr().get_or_add_rFonts().set(qn("w:eastAsia"), FONT)
    normal.font.size = Pt(9.5)
    normal.font.color.rgb = RGBColor.from_string(TEXT)
    normal.paragraph_format.space_before = Pt(0)
    normal.paragraph_format.space_after = Pt(2)
    normal.paragraph_format.line_spacing = 1.2

    h1 = doc.styles["Heading 1"]
    h1.font.name = FONT
    h1._element.get_or_add_rPr().get_or_add_rFonts().set(qn("w:eastAsia"), FONT)
    h1.font.size = Pt(11)
    h1.font.bold = True
    h1.font.color.rgb = RGBColor.from_string(TEXT)
    h1.paragraph_format.space_before = Pt(8)
    h1.paragraph_format.space_after = Pt(3)
    h1.paragraph_format.keep_with_next = True

    h2 = doc.styles["Heading 2"]
    h2.font.name = FONT
    h2._element.get_or_add_rPr().get_or_add_rFonts().set(qn("w:eastAsia"), FONT)
    h2.font.size = Pt(10)
    h2.font.bold = True
    h2.font.color.rgb = RGBColor.from_string(TEXT)
    h2.paragraph_format.space_before = Pt(5)
    h2.paragraph_format.space_after = Pt(2)
    h2.paragraph_format.keep_with_next = True


def add_title(doc):
    p = doc.add_paragraph()
    p.alignment = WD_ALIGN_PARAGRAPH.CENTER
    p.paragraph_format.space_after = Pt(3)
    set_font(p.add_run("PartReuse Studio 工程师操作指南"), 15, True)

    p = doc.add_paragraph()
    p.alignment = WD_ALIGN_PARAGRAPH.CENTER
    p.paragraph_format.space_after = Pt(8)
    set_font(
        p.add_run("零件相似度、改型复用与合并生产评审（Windows 10）"),
        10,
        False,
    )

    p = doc.add_paragraph()
    p.alignment = WD_ALIGN_PARAGRAPH.CENTER
    p.paragraph_format.space_after = Pt(8)
    set_font(p.add_run("适用版本：PartReuse Studio 1.14.0　SolidWorks 2024"), 9)


def add_heading(doc, text, level=1):
    return doc.add_paragraph(text, style=f"Heading {level}")


def add_text(doc, text, bold_lead=None, color=TEXT, indent=0):
    p = doc.add_paragraph()
    p.paragraph_format.left_indent = Pt(indent)
    p.paragraph_format.space_after = Pt(2)
    p.paragraph_format.line_spacing = 1.2
    if bold_lead and text.startswith(bold_lead):
        set_font(p.add_run(bold_lead), 9.5, True, color)
        set_font(p.add_run(text[len(bold_lead) :]), 9.5, False, color)
    else:
        set_font(p.add_run(text), 9.5, False, color)
    return p


def add_bullet(doc, text, level=0):
    p = doc.add_paragraph()
    left = 18 + level * 18
    p.paragraph_format.left_indent = Pt(left)
    p.paragraph_format.first_line_indent = Pt(-18)
    p.paragraph_format.space_after = Pt(1)
    p.paragraph_format.line_spacing = 1.2
    set_font(p.add_run("•　"), 9.5)
    set_font(p.add_run(text), 9.5)
    return p


def add_step(doc, number, title, text):
    p = doc.add_paragraph()
    p.paragraph_format.left_indent = Pt(21)
    p.paragraph_format.first_line_indent = Pt(-21)
    p.paragraph_format.space_after = Pt(2)
    p.paragraph_format.line_spacing = 1.2
    set_font(p.add_run(f"{number}. "), 9.5, True)
    set_font(p.add_run(f"{title}："), 9.5, True)
    set_font(p.add_run(text), 9.5)
    return p


def set_cell_fill(cell, fill):
    tc_pr = cell._tc.get_or_add_tcPr()
    shd = tc_pr.find(qn("w:shd"))
    if shd is None:
        shd = OxmlElement("w:shd")
        tc_pr.append(shd)
    shd.set(qn("w:fill"), fill)


def set_cell_margins(cell, top=55, start=90, bottom=55, end=90):
    tc_pr = cell._tc.get_or_add_tcPr()
    tc_mar = tc_pr.first_child_found_in("w:tcMar")
    if tc_mar is None:
        tc_mar = OxmlElement("w:tcMar")
        tc_pr.append(tc_mar)
    for name, value in (("top", top), ("start", start), ("bottom", bottom), ("end", end)):
        el = tc_mar.find(qn(f"w:{name}"))
        if el is None:
            el = OxmlElement(f"w:{name}")
            tc_mar.append(el)
        el.set(qn("w:w"), str(value))
        el.set(qn("w:type"), "dxa")


def set_cell_border(cell):
    tc_pr = cell._tc.get_or_add_tcPr()
    borders = tc_pr.find(qn("w:tcBorders"))
    if borders is None:
        borders = OxmlElement("w:tcBorders")
        tc_pr.append(borders)
    for edge in ("top", "left", "bottom", "right"):
        el = borders.find(qn(f"w:{edge}"))
        if el is None:
            el = OxmlElement(f"w:{edge}")
            borders.append(el)
        el.set(qn("w:val"), "single")
        el.set(qn("w:sz"), "6")
        el.set(qn("w:color"), BORDER)


def set_table_width(table, widths):
    table.autofit = False
    table.alignment = 1
    tbl_pr = table._tbl.tblPr
    tbl_w = tbl_pr.find(qn("w:tblW"))
    if tbl_w is None:
        tbl_w = OxmlElement("w:tblW")
        tbl_pr.append(tbl_w)
    tbl_w.set(qn("w:w"), str(TABLE_WIDTH))
    tbl_w.set(qn("w:type"), "dxa")
    tbl_ind = tbl_pr.find(qn("w:tblInd"))
    if tbl_ind is None:
        tbl_ind = OxmlElement("w:tblInd")
        tbl_pr.append(tbl_ind)
    tbl_ind.set(qn("w:w"), "90")
    tbl_ind.set(qn("w:type"), "dxa")
    grid = table._tbl.tblGrid
    for child in list(grid):
        grid.remove(child)
    for width in widths:
        col = OxmlElement("w:gridCol")
        col.set(qn("w:w"), str(width))
        grid.append(col)
    for row in table.rows:
        for i, cell in enumerate(row.cells):
            tc_w = cell._tc.get_or_add_tcPr().find(qn("w:tcW"))
            if tc_w is None:
                tc_w = OxmlElement("w:tcW")
                cell._tc.get_or_add_tcPr().append(tc_w)
            tc_w.set(qn("w:w"), str(widths[i]))
            tc_w.set(qn("w:type"), "dxa")
            cell.vertical_alignment = WD_CELL_VERTICAL_ALIGNMENT.CENTER
            set_cell_margins(cell)
            set_cell_border(cell)


def add_table(doc, headers, rows, widths):
    table = doc.add_table(rows=1, cols=len(headers))
    table.style = "Normal Table"
    for i, title in enumerate(headers):
        cell = table.rows[0].cells[i]
        set_cell_fill(cell, HEADER_FILL)
        p = cell.paragraphs[0]
        p.alignment = WD_ALIGN_PARAGRAPH.CENTER
        p.paragraph_format.space_after = Pt(0)
        set_font(p.add_run(title), 9.5, True)
    tr_pr = table.rows[0]._tr.get_or_add_trPr()
    repeat = OxmlElement("w:tblHeader")
    repeat.set(qn("w:val"), "true")
    tr_pr.append(repeat)
    for values in rows:
        row = table.add_row()
        row.height_rule = WD_ROW_HEIGHT_RULE.AT_LEAST
        for i, value in enumerate(values):
            p = row.cells[i].paragraphs[0]
            p.paragraph_format.space_after = Pt(0)
            p.paragraph_format.line_spacing = 1.0
            set_font(p.add_run(str(value)), 9)
    set_table_width(table, widths)
    doc.add_paragraph().paragraph_format.space_after = Pt(0)
    return table


def build_body(doc):
    add_title(doc)

    add_heading(doc, "一、软件用途与判断原则")
    add_text(
        doc,
        "PartReuse Studio 用于比较不同产品文件夹中的 SolidWorks 零件，帮助工程师识别公共零件、"
        "高相似候选、可改型复用零件、结构参考件和独特零件，为减少重复设计、统一图号和安排合并生产提供依据。",
    )
    add_text(
        doc,
        "核心原则：当前相似度只参考几何和尺寸。材料、制造工艺、装配配合及工程图信息不参与相似度评分，"
        "但在决定能否直接互换或合并生产时，仍必须由工程师线下核对。",
        bold_lead="核心原则：",
        color=RED,
    )
    add_text(
        doc,
        "注意：系统结果是候选筛选和评审依据，不代替设计批准、工艺评审、质量放行或生产批准。",
        bold_lead="注意：",
        color=RED,
    )
    add_heading(doc, "界面区域说明", level=2)
    add_table(
        doc,
        ["界面区域", "主要显示内容", "主要用途"],
        [
            (
                "左侧：工程问答助手",
                "显示工程助手与用户的问答记录、当前问答范围、已导入的文件或文件夹，以及问题输入框。",
                "导入产品数据；针对全局结果或当前选中的 A/B 候选追问几何、尺寸差异。点击“展开”可扩大问答区域。",
            ),
            (
                "中间：零件对比分析区",
                "顶部显示可比较零件、高度复用、改型复用和独特零件数量；下方显示相似候选、公共零件、独特零件、零件实际数据和镜像件等页签。",
                "筛选和选中候选，查看综合分、几何分、尺寸分、证据覆盖率及候选等级，并打开 A/B 实际数据进行核对。",
            ),
            (
                "右侧：AI 工程分析报告",
                "显示“提取数据”“AI分析”按钮，以及全局结论、平均几何相似度、平均尺寸匹配度、证据覆盖率、公共零件和复用机会等报告内容。",
                "完成数据提取后生成产品级总体分析，用于掌握公共基础、复用机会、风险提示和优先行动清单。",
            ),
        ],
        [1838, 3890, 3900],
    )

    add_heading(doc, "二、使用前准备")
    add_table(
        doc,
        ["检查项目", "要求"],
        [
            ("操作系统", "Windows 10，建议 64 位。"),
            ("SolidWorks", "建议使用 SolidWorks 2024，并确认源文件可正常打开。"),
            ("产品目录", "每个产品使用独立根目录，目录内保存真实的 .SLDPRT 和 .SLDASM 文件。"),
            ("文件权限", "本地磁盘或网络共享目录具有读取权限，网络连接稳定。"),
            ("文件状态", "尽量关闭正在编辑、被锁定或正在修复的 CAD 文件。"),
        ],
        [1915, 7713],
    )
    add_bullet(doc, "首次使用时，先选择两个较小的产品目录试运行，确认 SolidWorks 调用和结果页面正常。")
    add_bullet(doc, "正式分析前记录产品名称、目录位置和预计零件数量，便于发现漏提取。")

    add_heading(doc, "三、标准操作流程")
    add_step(doc, 1, "启动软件", "双击 PartReuse.App.exe。Windows 出现安全提示时，确认程序来源后运行。")
    add_step(doc, 2, "导入产品", "在左侧选择“选择文件夹”，依次加入产品 A 和产品 B 的 3D 根目录。")
    add_step(doc, 3, "提取数据", "点击“提取数据/开始分析”，等待 SolidWorks 后台读取文件并完成几何、尺寸和配置提取。")
    add_step(doc, 4, "核对数量", "比较界面的 A/B 零件数与磁盘中的实际文件数；查看是否有跳过、锁定或打开失败的文件。")
    add_step(doc, 5, "查看结果", "先看“公共零件”，再看“相似候选”；按综合分从高到低检查。")
    add_step(doc, 6, "工程确认", "打开 A/B 实际数据，核对几何和尺寸差异，形成复用、改型或不复用结论。")
    add_step(doc, 7, "留档", "导出 Excel 或填写评审记录，注明结论、修改范围、验证要求和责任人。")

    add_heading(doc, "四、导入与提取范围")
    add_bullet(doc, "系统会递归扫描所选目录下的 .SLDPRT 和 .SLDASM 文件。")
    add_bullet(doc, "普通候选以当前产品根目录内的真实零件为准，避免把目录外装配引用误算成产品零件。")
    add_bullet(doc, "临时锁文件、空文件、损坏文件和 SolidWorks 无法打开的文件会被跳过，并记录提取问题。")
    add_bullet(doc, "装配体中的同一零件可能存在多个实例；界面零件数与磁盘文件数不一定完全相同，应结合配置数和实例数判断。")
    add_bullet(doc, "如果只识别到少量零件，优先检查是否选错目录、零件是否存放在目录外、网络路径是否断开。")

    add_heading(doc, "五、结果页面说明")
    add_table(
        doc,
        ["结果类型", "系统含义", "工程师处理建议"],
        [
            ("公共零件", "文件完全一致，或满足当前高置信公共件规则。", "优先核对版本和关键接口，确认后统一图号或物料。"),
            ("高度复用候选", "综合、几何和尺寸均较高，且不是镜像关系。", "优先评估直接沿用或少量改型。"),
            ("改型复用候选", "主体几何接近，但存在尺寸或局部结构差异。", "明确需要修改的外形、孔位和接口。"),
            ("结构参考", "具备结构借鉴价值，但不适合直接套用。", "只参考布局和设计思路。"),
            ("独特零件", "未达到当前跨产品候选显示条件。", "按新件设计，或扩大检索范围。"),
            ("镜像件", "检测到镜像关系或镜像命名特征。", "单独评审，不按普通同件直接互换。"),
        ],
        [1838, 3600, 4190],
    )
    add_text(
        doc,
        "候选分组：90 分及以上、80 至不足 90 分、70 至不足 80 分。三个分组只统计普通相似候选，"
        "公共零件和镜像件单独统计，因此分组数量变化不一定表示提取丢失。",
    )

    add_heading(doc, "六、公共零件判定规则")
    add_bullet(doc, "源文件 SHA-256 完全一致：标记为“文件一致（已确认）”。")
    add_bullet(doc, "零件名称严格相同，且综合分、几何分、尺寸分均大于或等于 98：列为高置信公共候选，仍需工程师确认。")
    add_bullet(doc, "系统还保留严格几何公共件规则：拓扑一致、体积和表面积差异在严格范围内、尺寸为 100，并满足点云证据要求。")
    add_bullet(doc, "公共零件会从普通相似候选中移出，避免重复统计。")
    add_text(
        doc,
        "工程师确认重点：文件版本、关键接口尺寸、左右件或镜像关系、使用方向以及产品变更记录。",
        bold_lead="工程师确认重点：",
    )

    add_heading(doc, "七、几何与尺寸证据")
    add_heading(doc, "1. 几何分", level=2)
    add_table(
        doc,
        ["几何项目", "内部占比", "工程含义"],
        [
            ("点云形状", "55%", "零件对齐后主体轮廓的接近程度。"),
            ("拓扑结构", "25%", "面、边、顶点和曲面类型数量是否接近。"),
            ("体积", "10%", "实体总体用料规模是否接近。"),
            ("表面积", "10%", "零件外表面规模是否接近。"),
        ],
        [2300, 1500, 5828],
    )
    add_heading(doc, "2. 尺寸分", level=2)
    add_bullet(doc, "包围盒三边：最终实体的长、宽、高；比较时忽略摆放方向。")
    add_bullet(doc, "孔径序列：孔的直径规模和数量特征。")
    add_bullet(doc, "孔深序列：孔的深度接口。")
    add_bullet(doc, "SolidWorks 草图尺寸、拉伸深度等建模历史尺寸不参与当前评分。")
    add_text(
        doc,
        "判断提示：几何高、尺寸低，通常表示主体形状相近但比例、孔位或接口尺寸不同，适合评估改型复用；"
        "几何和尺寸都高时，优先检查是否为公共件或少量改型件。",
    )

    add_heading(doc, "八、改型复用与合并生产评审")
    add_step(doc, 1, "确认对象", "核对产品 A/B、零件名称、源路径和配置，避免比较错误版本。")
    add_step(doc, 2, "确认等级", "判断候选属于公共件、高度复用、改型复用还是结构参考。")
    add_step(doc, 3, "核对几何", "查看点云、拓扑、体积和表面积差异，确认主体形状是否真正接近。")
    add_step(doc, 4, "核对尺寸", "查看包围盒三边、孔径和孔深，找出需要改动的接口。")
    add_step(doc, 5, "形成方案", "记录保留结构、修改区域、预计改图工作量和验证方法。")
    add_step(doc, 6, "评估生产", "线下核对材料、公差、工艺、表面处理、设备、工装、批量和质量要求。")
    add_step(doc, 7, "审批留档", "由设计、工艺和质量责任人确认后再决定沿用、改型或合并生产。")
    add_table(
        doc,
        ["工程结论", "适用情况", "建议记录"],
        [
            ("可直接沿用", "公共件已确认，版本和关键接口一致。", "统一图号、物料编码和适用产品。"),
            ("可改型复用", "主体几何接近，尺寸或局部接口需修改。", "列明修改位置、目标尺寸和验证方法。"),
            ("可合并生产", "相似性高，且线下生产条件已确认一致。", "记录材料、工艺、工装和检验要求。"),
            ("仅结构参考", "有参考价值，但修改范围较大。", "注明只参考结构，不沿用生产数据。"),
            ("不可复用", "关键几何或尺寸差异明显。", "按新件设计并保留判断依据。"),
        ],
        [1838, 3600, 4190],
    )

    add_heading(doc, "九、工程助手使用方法")
    add_text(
        doc,
        "工程助手只解释已计算的几何和尺寸证据，不修改评分，也不应推断未提供的材料、工艺、装配或工程图信息。"
        "选中候选后再提问，回答应与 A/B 实际数据页面相互核对。",
    )
    add_bullet(doc, "这两个零件的主要几何差异在哪里？")
    add_bullet(doc, "为什么尺寸分不是 100？具体差在哪些外形或孔接口？")
    add_bullet(doc, "这两个零件适合改型复用吗？优先需要修改什么？")
    add_bullet(doc, "为什么该组被归入公共零件或改型复用候选？")
    add_text(
        doc,
        "禁止用法：不要让助手直接批准互换、合并生产或质量放行；最终结论必须由工程师结合线下生产条件确认。",
        bold_lead="禁止用法：",
        color=RED,
    )

    add_heading(doc, "十、文件与装配体定位")
    add_bullet(doc, "候选详情中的“文件位置 A/B”可打开 Windows 文件资源管理器并定位对应 .SLDPRT。")
    add_bullet(doc, "“装配定位 A/B”会在已导入产品目录内查找真实装配引用，打开装配体并选中匹配实例。")
    add_bullet(doc, "如果装配体引用路径缺失、网络目录不可访问或零件从未被装配体使用，装配定位可能失败。")
    add_bullet(doc, "定位失败时先使用“文件位置”找到源零件，再在 SolidWorks 中修复装配引用。")

    add_heading(doc, "十一、常见问题处理")
    add_table(
        doc,
        ["现象", "常见原因", "处理方法"],
        [
            ("只能识别少量零件", "选错目录、零件在目录外、文件锁定或 SolidWorks 打开失败。", "核对根目录和磁盘文件数，查看提取问题，关闭锁定文件后重试。"),
            ("提取时间很长", "文件量大、点云精算或网络共享读取慢。", "保持网络稳定，先用本地小样本验证，分析时减少 SolidWorks 操作。"),
            ("连接断开", "SolidWorks COM 会话异常、资源不足或文件修复失败。", "关闭软件和 SolidWorks 后重启；单独打开问题文件；必要时分批提取。"),
            ("公共零件数量变化", "规则版本、导入范围或重新提取结果变化。", "核对软件版本、产品目录、可比较零件数和公共件规则。"),
            ("候选分组数字变化", "候选被重新归入公共件或镜像件。", "同时核对公共零件、镜像件和三个普通候选区间。"),
            ("装配定位失败", "引用路径缺失或零件未被装配体使用。", "改用文件位置，并在 SolidWorks 中修复真实引用。"),
            ("工程助手答非所问", "未选中正确候选、问题不明确或沿用旧会话。", "重新选中 A/B 候选，只询问几何或尺寸差异，并以实际数据为准。"),
        ],
        [1838, 3440, 4350],
    )

    add_heading(doc, "十二、最终确认清单")
    add_bullet(doc, "产品 A/B、零件名称、配置和源路径正确。")
    add_bullet(doc, "已查看综合分、几何分、尺寸分和候选等级。")
    add_bullet(doc, "已核对点云、拓扑、体积、表面积、包围盒三边、孔径和孔深。")
    add_bullet(doc, "已确认公共件、镜像件或普通候选的归类正确。")
    add_bullet(doc, "已记录需要修改的几何区域、尺寸接口和验证方法。")
    add_bullet(doc, "合并生产前已线下核对材料、公差、工艺、表面处理、工装和检验要求。")
    add_bullet(doc, "设计、工艺、质量责任人已批准并完成留档。")

    add_heading(doc, "十三、评审记录")
    add_table(
        doc,
        ["记录项", "填写内容"],
        [
            ("产品/零件", "产品 A：________　零件 A：________　产品 B：________　零件 B：________"),
            ("系统结论", "□ 公共件　□ 高度复用　□ 改型复用　□ 结构参考　□ 不复用"),
            ("关键分数", "综合：______　几何：______　尺寸：______"),
            ("主要差异", "____________________________________________________________"),
            ("改型内容", "____________________________________________________________"),
            ("生产结论", "□ 可合并生产　□ 分开生产　□ 补充验证后再定"),
            ("审批", "设计：________　工艺：________　质量：________　日期：________"),
        ],
        [1915, 7713],
    )


def replace_document_xml(source_docx, generated_docx, output_docx):
    with zipfile.ZipFile(generated_docx, "r") as generated:
        new_document_xml = generated.read("word/document.xml")
    with zipfile.ZipFile(source_docx, "r") as source, zipfile.ZipFile(
        output_docx, "w"
    ) as target:
        for item in source.infolist():
            if item.filename == "word/document.xml":
                data = new_document_xml
            elif item.filename in {"word/header1.xml", "word/footer1.xml"}:
                root = etree.fromstring(source.read(item.filename))
                for child in list(root):
                    root.remove(child)
                paragraph = etree.SubElement(root, qn("w:p"))
                paragraph_properties = etree.SubElement(paragraph, qn("w:pPr"))
                paragraph_style = etree.SubElement(paragraph_properties, qn("w:pStyle"))
                paragraph_style.set(
                    qn("w:val"), "Header" if "header" in item.filename else "Footer"
                )
                data = etree.tostring(
                    root, xml_declaration=True, encoding="UTF-8", standalone=True
                )
            else:
                data = source.read(item.filename)
            target.writestr(item, data)


def main():
    OUTPUT.parent.mkdir(parents=True, exist_ok=True)
    WORKING.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory() as temp_dir:
        temp_copy = Path(temp_dir) / "template-copy.docx"
        shutil.copyfile(REFERENCE, temp_copy)
        doc = Document(temp_copy)
        clear_body(doc)
        style_document(doc)
        build_body(doc)
        doc.save(WORKING)
    replace_document_xml(REFERENCE, WORKING, OUTPUT)
    print(OUTPUT)


if __name__ == "__main__":
    main()
