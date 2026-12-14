from datetime import date
from pathlib import Path

from docx import Document
from docx.enum.section import WD_SECTION
from docx.enum.table import WD_TABLE_ALIGNMENT
from docx.enum.text import WD_ALIGN_PARAGRAPH
from docx.oxml import OxmlElement
from docx.oxml.ns import qn
from docx.shared import Cm, Pt, RGBColor

OUT = Path(r"C:\Users\w\Desktop\AttendanceSystem(1)\AttendanceSystem") / "docs\\使用说明\\员工离职停用与跨子公司再入职处理规则_20261202.docx"

doc = Document()
section = doc.sections[0]
section.page_width, section.page_height = Cm(21.0), Cm(29.7)
section.left_margin = section.right_margin = Cm(2.0)
section.top_margin = section.bottom_margin = Cm(1.8)

style = doc.styles["Normal"]
style.font.name = "Microsoft YaHei"
style.font.size = Pt(10)
style.element.rPr.rFonts.set(qn("w:eastAsia"), "Microsoft YaHei")


def set_run_font(run, size=10, bold=False, color=None):
    run.font.name = "Microsoft YaHei"
    run.font.size = Pt(size)
    run.bold = bold
    run._element.get_or_add_rPr().rFonts.set(qn("w:eastAsia"), "Microsoft YaHei")
    if color:
        run.font.color.rgb = RGBColor(*color)


def para(text="", size=10, bold=False, color=None, before=0, after=4, align=None):
    p = doc.add_paragraph()
    p.paragraph_format.space_before = Pt(before)
    p.paragraph_format.space_after = Pt(after)
    if align is not None:
        p.alignment = align
    r = p.add_run(text)
    set_run_font(r, size=size, bold=bold, color=color)
    return p


def heading(text, level=1):
    p = doc.add_paragraph(style=f"Heading {level}")
    p.paragraph_format.space_before = Pt(10 if level == 1 else 6)
    p.paragraph_format.space_after = Pt(3)
    r = p.add_run(text)
    set_run_font(r, size=16 if level == 1 else 12, bold=True, color=(0x1F, 0x3A, 0x5F))


def bullet(text, size=10):
    p = doc.add_paragraph(style="List Bullet")
    p.paragraph_format.space_after = Pt(2)
    r = p.add_run(text)
    set_run_font(r, size=size)


def shade(cell, fill):
    tcPr = cell._tc.get_or_add_tcPr()
    shd = OxmlElement("w:shd")
    shd.set(qn("w:val"), "clear")
    shd.set(qn("w:color"), "auto")
    shd.set(qn("w:fill"), fill)
    tcPr.append(shd)


def table(headers, rows, widths=None, size=9):
    t = doc.add_table(rows=1, cols=len(headers))
    t.style = "Table Grid"
    t.alignment = WD_TABLE_ALIGNMENT.CENTER
    t.autofit = False
    for i, h in enumerate(headers):
        c = t.rows[0].cells[i]
        c.text = ""
        p = c.paragraphs[0]
        p.alignment = WD_ALIGN_PARAGRAPH.CENTER
        p.paragraph_format.space_after = Pt(0)
        r = p.add_run(h)
        set_run_font(r, size=size, bold=True, color=(0xFF, 0xFF, 0xFF))
        shade(c, "1F4E78")
        if widths:
            c.width = widths[i]
    for row in rows:
        cells = t.add_row().cells
        for i, val in enumerate(row):
            cells[i].text = ""
            p = cells[i].paragraphs[0]
            p.paragraph_format.space_after = Pt(0)
            r = p.add_run(str(val))
            set_run_font(r, size=size)
            if widths:
                cells[i].width = widths[i]
    doc.add_paragraph()
    return t


# 页眉页脚
header = section.header.paragraphs[0]
header.alignment = WD_ALIGN_PARAGRAPH.RIGHT
r = header.add_run("员工离职、停用与跨子公司再入职处理规则")
set_run_font(r, size=8.5, color=(0x66, 0x66, 0x66))

footer = section.footer.paragraphs[0]
footer.alignment = WD_ALIGN_PARAGRAPH.CENTER
r = footer.add_run("第 ")
set_run_font(r, size=9, color=(0x88, 0x88, 0x88))
fld_begin = OxmlElement("w:fldChar")
fld_begin.set(qn("w:fldCharType"), "begin")
instr = OxmlElement("w:instrText")
instr.set(qn("xml:space"), "preserve")
instr.text = "PAGE"
fld_end = OxmlElement("w:fldChar")
fld_end.set(qn("w:fldCharType"), "end")
run_page = footer.add_run()
run_page._r.append(fld_begin)
run_page._r.append(instr)
run_page._r.append(fld_end)
set_run_font(run_page, size=9, color=(0x88, 0x88, 0x88))
r = footer.add_run(" 页")
set_run_font(r, size=9, color=(0x88, 0x88, 0x88))

# 封面标题
para("", after=40)
para("员工离职、停用与跨子公司再入职", size=22, bold=True, color=(0x1F, 0x3A, 0x5F), align=WD_ALIGN_PARAGRAPH.CENTER, after=6)
para("处理规则", size=22, bold=True, color=(0x1F, 0x3A, 0x5F), align=WD_ALIGN_PARAGRAPH.CENTER, after=18)
para("适用于考勤管理系统的人事、行政、分公司管理员", size=11, color=(0x55, 0x5F, 0x6D), align=WD_ALIGN_PARAGRAPH.CENTER, after=48)
para(f"版本：V1.2        整理日期：{date.today():%Y-%m-%d}", size=10, color=(0x66, 0x66, 0x66), align=WD_ALIGN_PARAGRAPH.CENTER)
doc.add_page_break()

# 1
heading("1. 目的")
para("规范员工离职、停用、重新启用以及跨子公司再入职时的系统操作，避免误删历史数据、重复建档、考勤机残留工号和人脸无法识别等问题。")

heading("2. 核心原则")
bullet("一个自然人在系统里可以有多条员工记录，但每条记录只有一个工号，工号全公司唯一。")
bullet("正常离职只做“停用”，不做“删除”。")
bullet("跨子公司再入职，推荐“旧公司停用 + 新公司新建工号”。")
bullet("停用会保留历史考勤、审批和打卡记录；删除会一并删除这些记录。")
bullet("系统没有“多段任职历史”功能，同一账号不能同时表示两家公司的任职。")

# 3
heading("3. 停用、删除、拉黑的区别")
table(
    ["操作", "能否登录", "历史记录", "考勤机", "能否恢复", "适用场景"],
    [
        ["停用", "不能", "保留", "下发删除该工号", "可重新启用", "正常离职、调动、长期不在职"],
        ["删除", "不能", "连带删除", "下发删除该工号", "不能恢复", "建错、重复账号、测试账号"],
        ["拉黑", "不能", "保留", "下发删除该工号", "需先移出黑名单", "永不录用"],
    ],
    widths=[Cm(1.7), Cm(1.7), Cm(1.9), Cm(3.0), Cm(2.6), Cm(5.0)],
)

heading("4. 正常离职流程：点“停用”")
para("操作步骤：")
bullet("在员工管理中找到该员工，点“停用”。")
bullet("确认离职日期；没有填写时系统默认当天。")
bullet("保存后，账号立即不能登录。")
bullet("系统保留全部考勤、打卡、审批历史。")
bullet("未处理的审批单会自动改派。")
bullet("系统向该员工绑定的、启用中的考勤机排队下发删除工号命令。")

para("考勤机上的删除不是立即完成：", bold=True, before=4)
bullet("设备在线：下次心跳时执行删除。")
bullet("设备离线：命令排队，设备联网后才执行。")
bullet("员工没有绑定该设备：设备上本来就没有他的资料。")
bullet("删除的是设备上的工号/用户信息，通常会连带删除设备上的人脸模板。")
bullet("系统里的考勤记录和打卡记录不会删除。")

# 5
heading("5. 重新启用时会发生什么")
para("重新启用会：")
bullet("把账号恢复为在职，清空离职日期和停用时间。")
bullet("如果该员工仍然绑定着原考勤机，并且设备启用中，系统会重新下发工号和姓名。")
bullet("如果设备离线，命令会排队，等设备联网后执行。")

para("重新启用不会：", bold=True, before=4)
bullet("不会自动恢复人脸模板。")
bullet("不会自动把员工绑定到新设备。")
bullet("不会恢复已删除的账号和绑定关系。")

para("因此：", bold=True, before=4)
bullet("同一台设备重新启用：工号和姓名会自动回去，但需要在设备上重新录人脸。")
bullet("换了新设备：先在员工管理里重新绑定设备，再在设备上录人脸。")
bullet("如果是彻底删除后新建账号：必须重新绑定设备、重新录人脸。")

heading("6. 跨子公司再入职：推荐做法")
para("推荐流程：旧公司停用，新公司新建员工、新工号。")

table(
    ["步骤", "操作", "说明"],
    [
        ["1", "旧公司账号点“停用”", "不要删除，保留旧公司历史"],
        ["2", "确认旧考勤机已删除旧工号", "同一台设备继续使用时尤其重要"],
        ["3", "新公司新建员工", "使用新的工号，不能与旧工号相同"],
        ["4", "设置新部门、考勤组、合同公司", "按新公司实际归属填写"],
        ["5", "绑定新公司考勤机", "不要沿用旧公司的设备绑定"],
        ["6", "在设备上重新录人脸", "工号和人脸必须对应新账号"],
        ["7", "设置登录密码、权限", "新账号独立登录"],
        ["8", "核对打卡记录", "确认打卡记到新工号"],
    ],
    widths=[Cm(1.3), Cm(6.6), Cm(9.0)],
)

para("这样做的结果：", bold=True, before=4)
bullet("旧公司考勤、打卡、审批历史完整保留。")
bullet("新公司从新工号重新开始，数据不混。")
bullet("两个公司分别核算考勤和工资。")
bullet("同一个人在系统里有两条员工记录，属于正常情况。")

heading("6.1 新公司入职时查看历史任职记录（2026-12-02 新增）", 2)
para("新公司的管理员、文员在办理入职时，可以按身份证号查看该员工以前在哪些公司、哪些部门任职过。")
para("查看入口：", bold=True, before=4)
bullet("管理员手动新增员工：在身份证号旁点「查历史」，或输入身份证号后自动查询。")
bullet("员工扫码登记后，管理员在「待确认登记」列表可以看到历史任职摘要；点「确认录入」时弹窗会自动显示完整记录。")
para("显示内容：", bold=True, before=4)
bullet("历史公司、历史部门、岗位、原工号。")
bullet("入职日期、离职日期、当前状态（在职 / 已停用 / 黑名单）。")
para("不显示旧公司的考勤、打卡、工资、手机号等明细。")

para("查询条件：", bold=True, before=4)
bullet("两边都要有身份证号，且必须完全一致。")
bullet("旧账号要保留为“停用”状态，不能删除；删除后查不到历史。")
bullet("只有管理员、文员有查询权限；普通员工、主管、班组长看不到。")
bullet("系统会记录查询日志。")

para("使用注意：", bold=True, before=4)
bullet("历史记录只是提醒，不能代替重复入职检查；系统不会自动阻止同一身份证存在多个在职账号。")
bullet("看到状态为“在职”的旧账号时，先核实是否重复建档，不要直接再建新账号。")
bullet("同一公司重复入职：旧账号还在时点「启用」，启用弹窗没有历史任职提示，需要另外按身份证号查询确认。")
bullet("跨子公司再入职：旧公司停用，新公司新建账号；历史记录会显示旧公司信息。")

heading("7. 什么情况下可以复用原账号")
para("只有同时满足以下条件才建议复用原账号：")
bullet("同一公司内部调动，或集团明确要求连续工龄。")
bullet("公司接受历史考勤、审批数据跟着这个人走。")
bullet("不需要区分旧公司和新公司的考勤报表。")

para("复用原账号的风险：", bold=True, before=4)
bullet("旧公司历史记录会挂到同一账号下。")
bullet("更换部门后，数据权限按当前部门判断，可能出现新公司管理员看到旧公司记录、旧公司管理员看不到历史记录。")
bullet("入职日期只有一份，会被覆盖成新日期，旧入职日期没有历史留存。")
bullet("合同公司字段只有当前值，不保留旧公司信息。")

heading("8. 黑名单与工号限制")
para("黑名单是全公司共享的。")
bullet("旧公司拉黑后，新公司用同一身份证号也无法新建员工档案。")
bullet("必须先由有权限的人员移出黑名单，才能重新入职。")
bullet("工号全公司唯一，同一个工号不能同时存在两条员工记录。")
bullet("跨子公司再入职且保留旧账号时，必须使用新工号，不能复制旧工号。")

heading("9. 数据、报表与工龄")
bullet("旧账号和新账号的考勤、加班、请假记录分开统计。")
bullet("系统不会自动合并同一个人的两段任职记录。")
bullet("工龄、年假、加班余额不会自动从旧账号带到新账号。")
bullet("如集团要求连续工龄，需要 HR 人工核算或在制度上单独处理。")
bullet("报表按当前部门和工号统计，跨公司数据不会自动合并为一个人。")

heading("10. 操作检查清单")
para("离职时：", bold=True)
for t in ["确认离职日期", "点停用，不点删除", "确认账号已不能登录", "确认考勤机删除命令已执行", "确认待审批单已改派"]:
    bullet(t)

para("跨子公司再入职时：", bold=True, before=4)
for t in ["旧账号已停用", "旧工号已从设备删除", "新公司新工号已建立", "新部门/考勤组/合同公司已设置", "输入身份证号查看历史任职记录", "新设备已绑定", "人脸已在设备上重新录入", "打卡记录已正确记到新工号"]:
    bullet(t)

heading("11. 禁止事项")
bullet("不要对真实离职员工点“删除”。")
bullet("不要为了省事让新公司继续使用旧工号。")
bullet("不要在旧工号还没从设备删除时，就给同一个人录新工号的人脸。")
bullet("不要认为停用会自动保留设备上的人脸模板。")
bullet("不要认为重新启用会自动恢复人脸。")

doc.add_page_break()
heading("12. 常见问题")
table(
    ["问题", "答案"],
    [
        ["离职点停用还是删除？", "停用。删除会连带删除历史考勤和审批记录。"],
        ["停用后设备上还有这个人吗？", "系统会排队下发删除工号命令，设备联网后删除。"],
        ["停用后系统还有记录吗？", "有，考勤、打卡、审批历史都保留。"],
        ["重新启用会自动同步到考勤机吗？", "绑定关系还在、设备启用时，会自动下发工号和姓名；否则需要重新绑定。"],
        ["重新启用还要录人脸吗？", "通常要。设备上的人脸在停用时已被删除，重新启用不会下发人脸模板。"],
        ["跨子公司再入职怎么做？", "旧公司停用，新公司新建新工号、绑定新设备、重新录人脸。"],
        ["黑名单员工能去其他子公司吗？", "不能，黑名单全公司共享，必须先移出黑名单。"],
        ["新公司怎么看他以前的任职记录？", "在新增员工或扫码确认弹窗中输入身份证号，点「查历史」；待确认列表也会显示摘要。"],
        ["历史任职能查到旧公司考勤和工资吗？", "不能，只显示公司、部门、岗位、原工号、起止日期和状态。"],
        ["旧账号删除了还能查历史吗？", "不能。离职请点停用保留旧账号，删除后历史记录也会删除。"],
        ["工龄会自动连续吗？", "不会，新账号重新开始，工龄需要 HR 单独处理。"],
    ],
    widths=[Cm(5.4), Cm(11.2)],
)

para("本规则依据当前考勤系统实际逻辑整理；系统功能调整后应同步更新。", size=8.5, color=(0x66, 0x66, 0x66), before=8)

doc.save(OUT)
print(f"saved: {OUT}")
print(f"size: {OUT.stat().st_size}")
