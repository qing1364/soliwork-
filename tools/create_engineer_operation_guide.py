from __future__ import annotations

from pathlib import Path
from docx import Document
from docx.enum.section import WD_SECTION
from docx.enum.table import WD_CELL_VERTICAL_ALIGNMENT
from docx.enum.text import WD_ALIGN_PARAGRAPH
from docx.oxml import OxmlElement
from docx.oxml.ns import qn
from docx.shared import Inches, Pt, RGBColor


ROOT = Path(__file__).resolve().parents[1]
OUTPUT = ROOT / "deliverables" / "PartReuse_Studio工程师操作指南_Windows10.docx"

BLUE = "2E74B5"
DARK_BLUE = "1F4D78"
INK = "0B2545"
MUTED = "667085"
LIGHT_BLUE = "E8EEF5"
LIGHT_GRAY = "F4F6F9"
PALE_GREEN = "ECFDF3"
PALE_GOLD = "FFF8E8"
RED = "9B1C1C"
WHITE = "FFFFFF"
BODY_FONT = "Calibri"
CJK_FONT = "Microsoft YaHei"
TABLE_WIDTH_DXA = 9360
TABLE_INDENT_DXA = 120


def set_run_font(run, size=11, bold=False, color="000000", italic=False):
    run.font.name = BODY_FONT
    run._element.get_or_add_rPr().rFonts.set(qn("w:ascii"), BODY_FONT)
    run._element.get_or_add_rPr().rFonts.set(qn("w:hAnsi"), BODY_FONT)
    run._element.get_or_add_rPr().rFonts.set(qn("w:eastAsia"), CJK_FONT)
    run.font.size = Pt(size)
    run.font.bold = bold
    run.font.italic = italic
    run.font.color.rgb = RGBColor.from_string(color)


def set_cell_shading(cell, fill):
    tc_pr = cell._tc.get_or_add_tcPr()
    shd = tc_pr.find(qn("w:shd"))
    if shd is None:
        shd = OxmlElement("w:shd")
        tc_pr.append(shd)
    shd.set(qn("w:fill"), fill)


def set_cell_margins(cell, top=80, start=120, bottom=80, end=120):
    tc = cell._tc
    tc_pr = tc.get_or_add_tcPr()
    tc_mar = tc_pr.first_child_found_in("w:tcMar")
    if tc_mar is None:
        tc_mar = OxmlElement("w:tcMar")
        tc_pr.append(tc_mar)
    for side, value in (("top", top), ("start", start), ("bottom", bottom), ("end", end)):
        node = tc_mar.find(qn(f"w:{side}"))
        if node is None:
            node = OxmlElement(f"w:{side}")
            tc_mar.append(node)
        node.set(qn("w:w"), str(value))
        node.set(qn("w:type"), "dxa")


def set_repeat_table_header(row):
    tr_pr = row._tr.get_or_add_trPr()
    header = OxmlElement("w:tblHeader")
    header.set(qn("w:val"), "true")
    tr_pr.append(header)


def set_table_geometry(table, widths):
    assert sum(widths) == TABLE_WIDTH_DXA
    table.autofit = False
    tbl_pr = table._tbl.tblPr
    tbl_w = tbl_pr.find(qn("w:tblW"))
    if tbl_w is None:
        tbl_w = OxmlElement("w:tblW")
        tbl_pr.append(tbl_w)
    tbl_w.set(qn("w:w"), str(TABLE_WIDTH_DXA))
    tbl_w.set(qn("w:type"), "dxa")
    tbl_ind = tbl_pr.find(qn("w:tblInd"))
    if tbl_ind is None:
        tbl_ind = OxmlElement("w:tblInd")
        tbl_pr.append(tbl_ind)
    tbl_ind.set(qn("w:w"), str(TABLE_INDENT_DXA))
    tbl_ind.set(qn("w:type"), "dxa")

    grid = table._tbl.tblGrid
    for child in list(grid):
        grid.remove(child)
    for width in widths:
        col = OxmlElement("w:gridCol")
        col.set(qn("w:w"), str(width))
        grid.append(col)

    for row in table.rows:
        for index, cell in enumerate(row.cells):
            tc_pr = cell._tc.get_or_add_tcPr()
            tc_w = tc_pr.find(qn("w:tcW"))
            if tc_w is None:
                tc_w = OxmlElement("w:tcW")
                tc_pr.append(tc_w)
            tc_w.set(qn("w:w"), str(widths[index]))
            tc_w.set(qn("w:type"), "dxa")
            cell.width = Inches(widths[index] / 1440)
            cell.vertical_alignment = WD_CELL_VERTICAL_ALIGNMENT.CENTER
            set_cell_margins(cell)


def set_table_borders(table, color="D0D5DD", size=6):
    tbl_pr = table._tbl.tblPr
    borders = tbl_pr.find(qn("w:tblBorders"))
    if borders is None:
        borders = OxmlElement("w:tblBorders")
        tbl_pr.append(borders)
    for edge in ("top", "left", "bottom", "right", "insideH", "insideV"):
        node = borders.find(qn(f"w:{edge}"))
        if node is None:
            node = OxmlElement(f"w:{edge}")
            borders.append(node)
        node.set(qn("w:val"), "single")
        node.set(qn("w:sz"), str(size))
        node.set(qn("w:color"), color)


def set_paragraph_border(paragraph, color="D0D5DD", size=8, space=4):
    p_pr = paragraph._p.get_or_add_pPr()
    p_bdr = p_pr.find(qn("w:pBdr"))
    if p_bdr is None:
        p_bdr = OxmlElement("w:pBdr")
        p_pr.append(p_bdr)
    bottom = OxmlElement("w:bottom")
    bottom.set(qn("w:val"), "single")
    bottom.set(qn("w:sz"), str(size))
    bottom.set(qn("w:space"), str(space))
    bottom.set(qn("w:color"), color)
    p_bdr.append(bottom)


def add_page_field(paragraph):
    run = paragraph.add_run()
    fld_char1 = OxmlElement("w:fldChar")
    fld_char1.set(qn("w:fldCharType"), "begin")
    instr = OxmlElement("w:instrText")
    instr.set(qn("xml:space"), "preserve")
    instr.text = " PAGE "
    fld_char2 = OxmlElement("w:fldChar")
    fld_char2.set(qn("w:fldCharType"), "end")
    run._r.extend([fld_char1, instr, fld_char2])
    set_run_font(run, size=9, color=MUTED)


def add_numbering_definition(doc, abstract_id, num_id, bullet=False):
    numbering = doc.part.numbering_part.element
    abstract = OxmlElement("w:abstractNum")
    abstract.set(qn("w:abstractNumId"), str(abstract_id))
    multi = OxmlElement("w:multiLevelType")
    multi.set(qn("w:val"), "singleLevel")
    abstract.append(multi)
    level = OxmlElement("w:lvl")
    level.set(qn("w:ilvl"), "0")
    start = OxmlElement("w:start")
    start.set(qn("w:val"), "1")
    level.append(start)
    fmt = OxmlElement("w:numFmt")
    fmt.set(qn("w:val"), "bullet" if bullet else "decimal")
    level.append(fmt)
    text = OxmlElement("w:lvlText")
    text.set(qn("w:val"), "•" if bullet else "%1.")
    level.append(text)
    jc = OxmlElement("w:lvlJc")
    jc.set(qn("w:val"), "left")
    level.append(jc)
    p_pr = OxmlElement("w:pPr")
    tabs = OxmlElement("w:tabs")
    tab = OxmlElement("w:tab")
    tab.set(qn("w:val"), "num")
    tab.set(qn("w:pos"), "540")
    tabs.append(tab)
    p_pr.append(tabs)
    ind = OxmlElement("w:ind")
    ind.set(qn("w:left"), "540")
    ind.set(qn("w:hanging"), "270")
    p_pr.append(ind)
    spacing = OxmlElement("w:spacing")
    spacing.set(qn("w:after"), "80")
    spacing.set(qn("w:line"), "300")
    spacing.set(qn("w:lineRule"), "auto")
    p_pr.append(spacing)
    level.append(p_pr)
    if bullet:
        r_pr = OxmlElement("w:rPr")
        fonts = OxmlElement("w:rFonts")
        fonts.set(qn("w:ascii"), "Arial")
        fonts.set(qn("w:hAnsi"), "Arial")
        r_pr.append(fonts)
        level.append(r_pr)
    abstract.append(level)
    numbering.append(abstract)
    num = OxmlElement("w:num")
    num.set(qn("w:numId"), str(num_id))
    abstract_ref = OxmlElement("w:abstractNumId")
    abstract_ref.set(qn("w:val"), str(abstract_id))
    num.append(abstract_ref)
    numbering.append(num)


def apply_num(paragraph, num_id):
    p_pr = paragraph._p.get_or_add_pPr()
    num_pr = p_pr.find(qn("w:numPr"))
    if num_pr is None:
        num_pr = OxmlElement("w:numPr")
        p_pr.append(num_pr)
    ilvl = OxmlElement("w:ilvl")
    ilvl.set(qn("w:val"), "0")
    num = OxmlElement("w:numId")
    num.set(qn("w:val"), str(num_id))
    num_pr.extend([ilvl, num])


def add_list_item(doc, text, numbered=False, bold_prefix=None):
    p = doc.add_paragraph()
    apply_num(p, 21 if numbered else 20)
    if bold_prefix and text.startswith(bold_prefix):
        lead = p.add_run(bold_prefix)
        set_run_font(lead, bold=True)
        rest = p.add_run(text[len(bold_prefix):])
        set_run_font(rest)
    else:
        run = p.add_run(text)
        set_run_font(run)
    return p


def add_paragraph(doc, text="", bold_lead=None, color="000000", after=6):
    p = doc.add_paragraph()
    p.paragraph_format.space_after = Pt(after)
    p.paragraph_format.line_spacing = 1.25
    if bold_lead and text.startswith(bold_lead):
        r1 = p.add_run(bold_lead)
        set_run_font(r1, bold=True, color=color)
        r2 = p.add_run(text[len(bold_lead):])
        set_run_font(r2, color=color)
    else:
        run = p.add_run(text)
        set_run_font(run, color=color)
    return p


def add_callout(doc, label, text, fill=LIGHT_GRAY, accent=BLUE):
    p = doc.add_paragraph()
    p.paragraph_format.left_indent = Inches(0.08)
    p.paragraph_format.right_indent = Inches(0.08)
    p.paragraph_format.space_before = Pt(4)
    p.paragraph_format.space_after = Pt(8)
    p.paragraph_format.line_spacing = 1.2
    p.paragraph_format.keep_together = True
    p_pr = p._p.get_or_add_pPr()
    shd = OxmlElement("w:shd")
    shd.set(qn("w:fill"), fill)
    p_pr.append(shd)
    p_bdr = OxmlElement("w:pBdr")
    for edge in ("top", "left", "bottom", "right"):
        border = OxmlElement(f"w:{edge}")
        border.set(qn("w:val"), "single")
        border.set(qn("w:sz"), "6")
        border.set(qn("w:space"), "5")
        border.set(qn("w:color"), fill)
        p_bdr.append(border)
    p_pr.append(p_bdr)
    r1 = p.add_run(f"{label}  ")
    set_run_font(r1, bold=True, color=accent)
    r2 = p.add_run(text)
    set_run_font(r2, color=INK)


def add_heading(doc, text, level=1):
    p = doc.add_heading(text, level=level)
    p.paragraph_format.keep_with_next = True
    return p


def add_table(doc, headers, rows, widths, header_fill=LIGHT_BLUE):
    table = doc.add_table(rows=1, cols=len(headers))
    table.style = "Table Grid"
    set_table_geometry(table, widths)
    set_table_borders(table)
    header = table.rows[0]
    set_repeat_table_header(header)
    for idx, title in enumerate(headers):
        cell = header.cells[idx]
        set_cell_shading(cell, header_fill)
        p = cell.paragraphs[0]
        p.alignment = WD_ALIGN_PARAGRAPH.CENTER
        p.paragraph_format.space_after = Pt(0)
        r = p.add_run(title)
        set_run_font(r, size=10, bold=True, color=INK)
    for row_data in rows:
        row = table.add_row()
        for idx, value in enumerate(row_data):
            cell = row.cells[idx]
            p = cell.paragraphs[0]
            p.paragraph_format.space_after = Pt(0)
            p.paragraph_format.line_spacing = 1.15
            if idx == 0 and len(headers) > 2:
                p.alignment = WD_ALIGN_PARAGRAPH.CENTER
            r = p.add_run(str(value))
            set_run_font(r, size=9.5)
    doc.add_paragraph().paragraph_format.space_after = Pt(2)
    return table


def configure_styles(doc):
    normal = doc.styles["Normal"]
    normal.font.name = BODY_FONT
    normal._element.rPr.rFonts.set(qn("w:eastAsia"), CJK_FONT)
    normal.font.size = Pt(11)
    normal.paragraph_format.space_before = Pt(0)
    normal.paragraph_format.space_after = Pt(6)
    normal.paragraph_format.line_spacing = 1.25

    tokens = {
        "Title": (30, INK, 0, 8),
        "Subtitle": (14, MUTED, 0, 12),
        "Heading 1": (16, BLUE, 18, 10),
        "Heading 2": (13, BLUE, 14, 7),
        "Heading 3": (12, DARK_BLUE, 10, 5),
    }
    for style_name, (size, color, before, after) in tokens.items():
        style = doc.styles[style_name]
        style.font.name = BODY_FONT
        style._element.rPr.rFonts.set(qn("w:eastAsia"), CJK_FONT)
        style.font.size = Pt(size)
        style.font.color.rgb = RGBColor.from_string(color)
        if style_name != "Subtitle":
            style.font.bold = style_name != "Title"
        style.paragraph_format.space_before = Pt(before)
        style.paragraph_format.space_after = Pt(after)
        style.paragraph_format.keep_with_next = True


def configure_page(doc):
    section = doc.sections[0]
    section.page_width = Inches(8.5)
    section.page_height = Inches(11)
    section.top_margin = Inches(1)
    section.bottom_margin = Inches(1)
    section.left_margin = Inches(1)
    section.right_margin = Inches(1)
    section.header_distance = Inches(0.492)
    section.footer_distance = Inches(0.492)
    section.different_first_page_header_footer = True

    header = section.header
    p = header.paragraphs[0]
    p.paragraph_format.space_after = Pt(2)
    left = p.add_run("PartReuse Studio")
    set_run_font(left, size=9, bold=True, color=MUTED)
    right = p.add_run("  |  工程师操作指南")
    set_run_font(right, size=9, color=MUTED)
    set_paragraph_border(p, color="D7DBE2", size=6, space=3)

    footer = section.footer
    fp = footer.paragraphs[0]
    fp.alignment = WD_ALIGN_PARAGRAPH.RIGHT
    label = fp.add_run("内部工程参考  |  第 ")
    set_run_font(label, size=9, color=MUTED)
    add_page_field(fp)
    tail = fp.add_run(" 页")
    set_run_font(tail, size=9, color=MUTED)


def build_document():
    doc = Document()
    configure_page(doc)
    configure_styles(doc)
    add_numbering_definition(doc, 20, 20, bullet=True)
    add_numbering_definition(doc, 21, 21, bullet=False)

    # Cover: editorial_cover pattern, compact-reference-guide palette.
    for _ in range(5):
        doc.add_paragraph()
    kicker = doc.add_paragraph()
    kicker.alignment = WD_ALIGN_PARAGRAPH.CENTER
    kicker.paragraph_format.space_after = Pt(18)
    set_run_font(kicker.add_run("工程应用指南"), size=11, bold=True, color=BLUE)
    title = doc.add_paragraph(style="Title")
    title.alignment = WD_ALIGN_PARAGRAPH.CENTER
    set_run_font(title.add_run("PartReuse Studio"), size=30, bold=True, color=INK)
    subtitle = doc.add_paragraph(style="Subtitle")
    subtitle.alignment = WD_ALIGN_PARAGRAPH.CENTER
    set_run_font(subtitle.add_run("零件相似度、改型复用与合并生产评审"), size=15, color=DARK_BLUE)
    lead = doc.add_paragraph()
    lead.alignment = WD_ALIGN_PARAGRAPH.CENTER
    lead.paragraph_format.space_before = Pt(12)
    lead.paragraph_format.space_after = Pt(58)
    set_run_font(lead.add_run("Windows 10 操作指南"), size=12, bold=True, color=MUTED)
    principle = doc.add_paragraph()
    principle.alignment = WD_ALIGN_PARAGRAPH.CENTER
    principle.paragraph_format.space_after = Pt(10)
    set_run_font(
        principle.add_run("先用几何与尺寸筛选，再由工程师决定改型方案与合并生产可行性"),
        size=13, italic=True, color=BLUE)
    meta = doc.add_paragraph()
    meta.alignment = WD_ALIGN_PARAGRAPH.CENTER
    set_run_font(meta.add_run("适用软件版本：1.14.0  |  SolidWorks 2024  |  更新日期：2026-07-28"),
                 size=9.5, color=MUTED)
    doc.add_page_break()

    add_heading(doc, "使用前先读", 1)
    add_callout(
        doc,
        "核心原则",
        "软件只依据几何形状和尺寸接口计算相似度。材料、工艺、装配、配合和工程图不影响相似度分数；但工程师决定能否合并生产或直接互换时，仍应在线下单独核验这些生产条件。",
        fill=PALE_GOLD,
        accent="7A5A00",
    )
    add_paragraph(
        doc,
        "本指南用于帮助工程师在 Windows 10 电脑上完成产品文件导入、相似度分析、候选筛选、改型复用评审和结果留档。软件给出的是候选关系，不替代设计批准、工艺评审或质量放行。",
    )

    add_heading(doc, "目录", 2)
    toc_items = [
        "1. 软件用途与适用范围",
        "2. 分析前准备",
        "3. 五步快速操作",
        "4. 如何读懂分析结果",
        "5. 改型复用与合并生产评审流程",
        "6. 几何与尺寸证据怎么核对",
        "7. 工程助手怎么问",
        "8. 如何定位 SolidWorks 零件",
        "9. 常见问题与处理",
        "10. 工程师最终确认清单",
    ]
    for item in toc_items:
        add_list_item(doc, item, numbered=False)

    add_heading(doc, "1. 软件用途与适用范围", 1)
    add_paragraph(
        doc,
        "PartReuse Studio 用于比较不同产品文件夹中的 SolidWorks 零件，找出公共零件、高相似候选、可改型复用零件和结构参考件，为减少重复设计、统一零件和安排合并生产提供数据依据。",
    )
    add_heading(doc, "适合解决的问题", 2)
    for text in [
        "两个产品中哪些零件可以共用或优先统一图号？",
        "哪些零件主体形状接近，只需调整尺寸或接口即可复用？",
        "哪些零件可作为结构参考，但不宜直接套用？",
        "两件零件的主要几何和尺寸差异在哪里？",
        "某个候选零件在源文件或装配体中的位置在哪里？",
    ]:
        add_list_item(doc, text)
    add_heading(doc, "不适合直接下结论的问题", 2)
    add_paragraph(
        doc,
        "软件不能仅凭相似度自动批准直接互换、合并工单或批量生产。材料牌号、热处理、表面处理、公差、载荷、工装、加工路线和质量要求，应由工程师在相似候选确定后另行评审。",
    )

    add_heading(doc, "2. 分析前准备", 1)
    add_table(
        doc,
        ["检查项", "要求", "不满足时的影响"],
        [
            ("操作系统", "Windows 10，建议64位", "可能无法正常运行桌面程序"),
            ("SolidWorks", "建议 SolidWorks 2024，可正常打开源文件", "提取可能失败或连接中断"),
            ("产品数据", "每个产品使用独立文件夹，包含真实 .SLDPRT/.SLDASM", "产品归属和零件数量可能不准确"),
            ("访问权限", "本地盘或网络共享目录具有读取权限", "文件会被跳过或读取失败"),
            ("文件状态", "尽量关闭正在编辑或被锁定的CAD文件", "可能出现锁定、修复或COM异常"),
            ("网络稳定性", "网络共享路径保持在线", "大批量提取可能中断"),
        ],
        [1900, 3730, 3730],
    )
    add_callout(
        doc,
        "建议",
        "首次正式分析前，先用两个小型产品文件夹完成一次试运行，确认 SolidWorks 能被程序调用、文件数量合理、结果页可以正常打开。",
        fill=PALE_GREEN,
        accent="047857",
    )

    add_heading(doc, "3. 五步快速操作", 1)
    quick_steps = [
        ("启动程序", "双击 PartReuse.App.exe。若 Windows 10 出现安全提示，确认程序来源后选择“更多信息”并运行。"),
        ("导入产品", "在左侧选择“选择文件夹”，依次加入产品A、产品B；每个产品应选择其独立3D根目录。"),
        ("提取数据", "点击“提取数据/开始分析”，等待 SolidWorks 后台只读打开文件并完成几何、尺寸和配置提取。"),
        ("筛选候选", "先看“公共零件”，再看“相似候选”；按综合分从高到低优先检查。"),
        ("工程确认", "打开“A/B实际数据”，核对几何和尺寸差异，填写改型复用或合并生产结论并导出Excel留档。"),
    ]
    for title_text, detail in quick_steps:
        p = add_list_item(doc, f"{title_text}：{detail}", numbered=True)
        p.paragraph_format.keep_with_next = False

    add_heading(doc, "导入范围注意事项", 2)
    for text in [
        "程序会递归扫描所选文件夹下的 .SLDPRT 和 .SLDASM。",
        "普通候选只使用真实位于当前产品文件夹内的零件；目录外装配引用不会冒充当前产品零件。",
        "临时锁文件、空文件和无法打开的文件会被跳过，并记录到提取问题中。",
        "同名“3D”文件夹会自动附带产品A/产品B及上级目录，避免混淆。",
    ]:
        add_list_item(doc, text)

    add_heading(doc, "4. 如何读懂分析结果", 1)
    add_heading(doc, "顶部统计", 2)
    add_paragraph(
        doc,
        "“可比较零件”是两侧进入比较范围的配置数量；公共零件、镜像件和普通相似候选会分开统计。候选区间分别为90分及以上、80至不足90分、70至不足80分，三区间之和等于当前普通相似候选总数。",
    )
    add_table(
        doc,
        ["结果类型", "软件含义", "工程师建议动作"],
        [
            ("公共零件", "同文件已确认，或满足高置信公共件规则", "优先核对版本与关键接口，确认后统一图库/图号"),
            ("高度复用候选", "综合≥88、几何≥90、尺寸≥90、非镜像", "优先评估直接沿用或少量改型"),
            ("改型复用候选", "综合≥72且几何≥75", "识别需要修改的尺寸、孔位或局部结构"),
            ("结构参考", "几何≥60，但不足以列入更高等级", "参考布局和结构思路，不建议直接套用"),
            ("独特零件", "没有达到显示门槛的跨产品普通候选", "按新件设计或扩大搜索范围"),
            ("镜像件", "检测到镜像关系或名称镜像标记", "单独处理，不按普通同件直接互换"),
        ],
        [1750, 3400, 4210],
    )

    add_heading(doc, "公共零件规则", 2)
    for text in [
        "源文件 SHA-256 完全一致：标记为“文件一致（已确认）”。",
        "名称严格相同，且综合分、几何分、尺寸分均≥98：列为高置信公共候选，仍需工程师确认。",
        "还存在一条严格几何公共件规则：拓扑一致、体积/表面积差在严格范围、尺寸100，并满足点云证据要求。",
        "公共零件从普通相似候选中移出，避免重复统计。",
    ]:
        add_list_item(doc, text)

    add_heading(doc, "5. 改型复用与合并生产评审流程", 1)
    add_callout(
        doc,
        "推荐顺序",
        "先确认是否为公共件，再确认是否具备改型复用价值，最后才评估能否合并生产。不要直接从一个高分跳到“可以一起生产”。",
        fill=PALE_GOLD,
        accent="7A5A00",
    )
    review_steps = [
        ("确认比较对象", "核对产品A/B、零件名称、源路径和配置，避免拿错版本或拿展开配置比较。"),
        ("看综合等级", "先判断候选属于公共件、高度复用、改型复用还是结构参考。"),
        ("看几何分", "检查点云形状、拓扑、体积和表面积，确认主体形状是否真接近。"),
        ("看尺寸分", "检查包围盒三边、孔径和孔深，找出需要改动的接口和外形尺寸。"),
        ("形成改型方案", "记录保留结构、需修改区域、预计改图工作量和验证方法。"),
        ("评估合并生产", "在线下另行核对材料、工艺、公差、表面处理、工装、设备、批量和质量要求。"),
        ("批准并留档", "由设计/工艺/质量负责人确认，导出Excel并记录最终处置。"),
    ]
    for title_text, detail in review_steps:
        add_list_item(doc, f"{title_text}：{detail}", numbered=True)

    add_heading(doc, "建议的工程结论用语", 2)
    add_table(
        doc,
        ["结论", "适用情况", "建议写法"],
        [
            ("可直接沿用", "公共件已确认，版本和关键接口一致", "确认沿用现有零件，统一图号和采购/生产编码"),
            ("可改型复用", "主体几何接近，尺寸或局部接口需修改", "复用主体模型，修改指定尺寸/孔位后重新验证"),
            ("可合并生产", "相似性高，且线下生产条件也已核对一致", "建议合并排产；材料、工艺、工装和检验要求已确认"),
            ("仅结构参考", "几何有参考价值，但修改范围较大", "仅参考结构方案，不直接复制生产数据"),
            ("不可复用", "关键几何或尺寸差异明显", "按新件设计，避免误用现有工艺与工装"),
        ],
        [1700, 3450, 4210],
    )

    add_heading(doc, "6. 几何与尺寸证据怎么核对", 1)
    add_heading(doc, "几何分包含什么", 2)
    add_table(
        doc,
        ["几何项目", "内部占比", "工程含义"],
        [
            ("点云形状", "55%", "主体轮廓在旋转、平移对齐后的接近程度"),
            ("拓扑结构", "25%", "面、边、顶点及曲面类型数量是否接近"),
            ("体积", "10%", "实体总体用料规模是否接近"),
            ("表面积", "10%", "零件外表面规模是否接近"),
        ],
        [2100, 1500, 5760],
    )
    add_heading(doc, "尺寸分包含什么", 2)
    for text in [
        "包围盒三边：最终实体的长、宽、高，比较时忽略摆放方向。",
        "孔径序列：比较孔的直径规模和数量特征。",
        "孔深序列：比较孔的深度接口。",
        "SolidWorks草图尺寸、拉伸深度等建模历史不参与评分。",
    ]:
        add_list_item(doc, text)
    add_callout(
        doc,
        "判断技巧",
        "几何高、尺寸低：通常是形状相近但整体比例或接口尺寸不同，适合评估改型复用。几何和尺寸都高：优先检查公共件或少量改型。几何低：即使名称相同，也应谨慎。",
        fill=LIGHT_BLUE,
        accent=BLUE,
    )

    add_heading(doc, "7. 工程助手怎么问", 1)
    add_paragraph(
        doc,
        "工程助手只解释已经计算好的几何和尺寸证据，不修改分数。选中候选后提问时，模型只会收到脱敏的几何、尺寸和相应评分，不会收到材料、制造工艺、装配配合或工程图数据。",
    )
    add_heading(doc, "推荐问题", 2)
    for text in [
        "“这两个零件的主要几何差异在哪里？”",
        "“为什么尺寸分不是100？具体差在哪些接口？”",
        "“这两个零件适合改型复用吗？需要优先修改什么？”",
        "“几何高但尺寸低通常代表什么？”",
        "“这组候选为什么被归为公共零件/改型复用？”",
    ]:
        add_list_item(doc, text)
    add_heading(doc, "不要让助手替代的工作", 2)
    for text in [
        "不要让助手批准直接互换或最终生产放行。",
        "不要要求助手根据未发送的材料、工艺或装配信息推断结论。",
        "不要把AI文字当作图纸、公差或质量标准。",
    ]:
        add_list_item(doc, text)

    add_heading(doc, "8. 如何定位 SolidWorks 零件", 1)
    add_heading(doc, "打开文件位置", 2)
    add_paragraph(
        doc,
        "在候选详情中选择“文件位置A/B”，程序会打开 Windows 文件资源管理器并高亮对应 .SLDPRT。适合快速确认文件名、目录和版本。",
    )
    add_heading(doc, "装配定位", 2)
    add_paragraph(
        doc,
        "选择“装配定位A/B”后，程序会在当前导入的全部产品根目录中查找真实装配引用，打开装配体、选中匹配实例并缩放到选择范围。",
    )
    add_callout(
        doc,
        "定位限制",
        "如果装配体保留的是缺失历史路径、零件未被任何装配体引用、网络路径不可访问，程序不会按名称猜测位置。此时仍可使用“文件位置”查找源零件。",
        fill=PALE_GOLD,
        accent="7A5A00",
    )

    add_heading(doc, "9. 常见问题与处理", 1)
    add_table(
        doc,
        ["现象", "常见原因", "处理方法"],
        [
            ("只能识别少量零件", "选错目录、零件在目录外、文件为空/锁定、SolidWorks打开失败", "核对产品根目录和磁盘文件数；查看提取问题；关闭锁定文件后重试"),
            ("分析很久", "零件数量多、点云精算、网络共享读取慢", "保持网络稳定；先用本地小样本验证；分析期间不要频繁操作SolidWorks"),
            ("连接断开", "SolidWorks COM 会话崩溃、GDI资源不足或文件修复异常", "关闭程序和SolidWorks后重启；先单独打开问题文件检查；分批提取"),
            ("公共零件数量变化", "规则/算法版本更新、提取范围变化、旧文件重新提取", "确认软件版本、导入目录和可比较零件数；以当前报告规则为准"),
            ("候选区间数字变化", "候选被重新归入公共件或镜像件", "三区间只统计普通候选；核对公共件和镜像件页签"),
            ("装配定位失败", "装配引用路径缺失或零件未被装配体使用", "使用“文件位置”；在SolidWorks中修复真实引用路径"),
            ("AI回答不准确", "未选中正确候选、问题范围不清楚或使用旧会话", "重新选中A/B候选，直接询问几何或尺寸差异；以实际数据页为准"),
        ],
        [1900, 3370, 4090],
    )

    add_heading(doc, "10. 工程师最终确认清单", 1)
    add_heading(doc, "软件内确认", 2)
    for text in [
        "□ 产品A/B、零件名称、配置和源路径正确。",
        "□ 已查看综合分、几何分、尺寸分和候选等级。",
        "□ 已打开A/B实际数据，核对点云、拓扑、体积和表面积。",
        "□ 已核对包围盒三边、孔径和孔深。",
        "□ 已确认是否属于公共件、镜像件或普通候选。",
        "□ 已记录需要修改的具体几何区域和尺寸接口。",
    ]:
        add_list_item(doc, text)
    add_heading(doc, "合并生产前线下确认", 2)
    for text in [
        "□ 材料牌号、热处理、表面处理和毛坯状态。",
        "□ 尺寸公差、形位公差、表面粗糙度和检验方法。",
        "□ 加工路线、设备能力、刀具、工装夹具和装夹基准。",
        "□ 装配载荷、配合关系、使用方向和安全要求。",
        "□ 批量、交期、成本和质量风险。",
        "□ 设计、工艺、质量负责人已签字或在流程系统中批准。",
    ]:
        add_list_item(doc, text)

    add_heading(doc, "推荐评审记录", 2)
    add_table(
        doc,
        ["记录项", "填写内容"],
        [
            ("产品/零件", "产品A：________  零件A：________  产品B：________  零件B：________"),
            ("软件结论", "□ 公共件  □ 高度复用  □ 改型复用  □ 结构参考  □ 不复用"),
            ("关键分数", "综合：______  几何：______  尺寸：______"),
            ("主要差异", "____________________________________________________________"),
            ("改型内容", "____________________________________________________________"),
            ("生产结论", "□ 可合并生产  □ 分开生产  □ 补充验证后再定"),
            ("审批", "设计：________  工艺：________  质量：________  日期：________"),
        ],
        [2700, 6660],
    )

    add_callout(
        doc,
        "最终提醒",
        "分数用于排序和筛选，不是批准。任何“可改型复用”或“可合并生产”结论，都应有明确的修改范围、验证方法和责任人。",
        fill=PALE_GREEN,
        accent="047857",
    )

    OUTPUT.parent.mkdir(parents=True, exist_ok=True)
    doc.core_properties.title = "PartReuse Studio工程师操作指南"
    doc.core_properties.subject = "Windows 10零件相似度、改型复用与合并生产评审操作指南"
    doc.core_properties.author = "PartReuse Studio 项目组"
    doc.core_properties.keywords = "PartReuse Studio, SolidWorks, 零件相似度, 改型复用, 合并生产"
    doc.save(OUTPUT)
    print(OUTPUT)


if __name__ == "__main__":
    build_document()
