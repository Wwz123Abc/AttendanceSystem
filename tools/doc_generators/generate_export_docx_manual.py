from datetime import datetime
from pathlib import Path

from docx import Document
from docx.enum.table import WD_TABLE_ALIGNMENT, WD_CELL_VERTICAL_ALIGNMENT
from docx.enum.text import WD_ALIGN_PARAGRAPH
from docx.oxml import OxmlElement
from docx.oxml.ns import qn
from docx.shared import Cm, Pt, RGBColor

OUT = Path(r"C:\Users\w\Desktop\AttendanceSystem(1)\AttendanceSystem") / "docs\\接口\\考勤打卡明细导出接口_操作说明_20261127.docx"

doc = Document()
sec = doc.sections[0]
sec.page_width, sec.page_height = Cm(21.0), Cm(29.7)
sec.left_margin = sec.right_margin = Cm(2.0)
sec.top_margin = sec.bottom_margin = Cm(1.7)

style = doc.styles["Normal"]
style.font.name = "Microsoft YaHei"
style.font.size = Pt(10)
style.element.rPr.rFonts.set(qn("w:eastAsia"), "Microsoft YaHei")


def font(run, size=10, bold=False, color=None, mono=False):
    run.font.name = "Consolas" if mono else "Microsoft YaHei"
    run.font.size = Pt(size)
    run.bold = bold
    run._element.get_or_add_rPr().rFonts.set(qn("w:eastAsia"), "Microsoft YaHei")
    if color:
        run.font.color.rgb = RGBColor(*color)


def para(text="", size=10, bold=False, color=None, before=0, after=4, align=None, mono=False):
    p = doc.add_paragraph()
    p.paragraph_format.space_before = Pt(before)
    p.paragraph_format.space_after = Pt(after)
    if align is not None:
        p.alignment = align
    r = p.add_run(text)
    font(r, size=size, bold=bold, color=color, mono=mono)
    return p


def heading(text, level=1):
    p = doc.add_paragraph(style=f"Heading {level}")
    p.paragraph_format.space_before = Pt(10 if level == 1 else 8)
    p.paragraph_format.space_after = Pt(4)
    r = p.add_run(text)
    font(r, size=16 if level == 1 else 13 if level == 2 else 11, bold=True, color=(0x1F, 0x3A, 0x5F))


def shade(cell, fill):
    tcPr = cell._tc.get_or_add_tcPr()
    shd = OxmlElement("w:shd")
    shd.set(qn("w:val"), "clear")
    shd.set(qn("w:color"), "auto")
    shd.set(qn("w:fill"), fill)
    tcPr.append(shd)


def table(headers, rows, widths=None, size=8.8):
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
        font(r, size=size, bold=True)
        r.font.color.rgb = RGBColor(0xFF, 0xFF, 0xFF)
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
            font(r, size=size)
            if widths:
                cells[i].width = widths[i]
    doc.add_paragraph()
    return t


def bullet(text, size=10):
    p = doc.add_paragraph(style="List Bullet")
    p.paragraph_format.space_after = Pt(2)
    r = p.add_run(text)
    font(r, size=size)


def code_block(text, size=8):
    p = doc.add_paragraph()
    p.paragraph_format.left_indent = Cm(0.3)
    p.paragraph_format.space_before = Pt(2)
    p.paragraph_format.space_after = Pt(4)
    for line in text.split("\n"):
        r = p.add_run(line)
        font(r, size=size, mono=True)
        r.add_break()


# ── 封面 ──
para("", after=60)
para("考勤打卡明细导出接口", size=24, bold=True, color=(0x1F, 0x3A, 0x5F), align=WD_ALIGN_PARAGRAPH.CENTER, after=6)
para("对 接 操 作 说 明", size=19, bold=True, color=(0x1F, 0x4E, 0x78), align=WD_ALIGN_PARAGRAPH.CENTER, after=20)
para("按公司《考勤打卡明细导出模板》整理", size=11, color=(0x55, 0x5F, 0x6D), align=WD_ALIGN_PARAGRAPH.CENTER, after=80)
para(f"版本：V1.0        编写日期：{datetime.now().strftime('%Y-%m-%d')}", size=10, align=WD_ALIGN_PARAGRAPH.CENTER)
doc.add_page_break()

# ── 1 ──
heading("1. 接口信息")
table(
    ["项目", "内容"],
    [
        ["接口名称", "考勤打卡明细导出接口"],
        ["接口地址", "https://adt.colibri.com.cn:15080/api/AttendanceExport/ExportClockDetail"],
        ["请求方法", "POST"],
        ["认证方式", "公开只读，无需认证"],
        ["数据格式", "请求体 JSON，响应 JSON，UTF-8"],
        ["单次范围", "日期跨度不超过 31 天；5000 行以内同步返回"],
    ],
    widths=[Cm(3.6), Cm(13.4)],
)
para("说明：按考勤归属日 + 部门/工号拉取打卡明细；考勤日不是打卡日历日，夜班仍记排班当天。", size=9, color=(0x55, 0x5F, 0x6D))
para("注意：地址必须带端口 15080，域名默认 443 端口不是本考勤系统。", size=9, color=(0xB0, 0x30, 0x30), bold=True)

heading("2. 请求参数（JSON 请求体）")
table(
    ["字段", "类型", "必填", "说明"],
    [
        ["startDate", "String", "是", "开始日期，yyyy-MM-dd，按考勤归属日，含当天"],
        ["endDate", "String", "是", "结束日期，含当天；与 startDate 跨度不超过 31 天"],
        ["deptIds", "Array<Long>", "否", "部门 ID 数组；不传=全部部门"],
        ["userIds", "Array<String>", "否", "工号数组（字符串，保留前导零）；不传=全部人员"],
        ["templateCode", "String", "否", "detail=明细（默认，当前只支持该值）"],
    ],
    widths=[Cm(3.3), Cm(3.8), Cm(1.8), Cm(8.1)],
)

heading("3. 返回字段")
heading("3.1 响应外层", 2)
table(
    ["字段", "类型", "说明"],
    [
        ["IsSuccess", "Boolean", "true=成功，false=失败"],
        ["Code", "String", "成功为“200”，失败为业务错误码"],
        ["ErrorMessage", "String", "错误信息，成功时为空"],
        ["Data", "Object", "数据体，字段见 3.2、3.3"],
    ],
    widths=[Cm(3.8), Cm(3.2), Cm(10.0)],
)
heading("3.2 Data", 2)
table(
    ["字段", "类型", "说明"],
    [
        ["Total", "Integer", "本次返回记录数，等于 Rows 长度"],
        ["ExportTime", "String", "导出快照时间 yyyy-MM-dd HH:mm:ss"],
        ["TaskId", "String", "当前同步接口固定为空字符串"],
        ["Rows", "Array<Object>", "打卡明细行；无数据时为空数组"],
    ],
    widths=[Cm(3.8), Cm(3.2), Cm(10.0)],
)
heading("3.3 Rows（单行对象）", 2)
table(
    ["字段", "类型", "说明"],
    [
        ["employeeNo", "String", "工号（文本，保留前导零）"],
        ["employeeName", "String", "员工姓名"],
        ["deptName", "String", "部门名称"],
        ["positionName", "String", "岗位"],
        ["attendanceDate", "String", "考勤归属日 yyyy-MM-dd；夜班记排班日"],
        ["shiftName", "String", "班次名称"],
        ["clockInTime", "String", "上班打卡时间 yyyy-MM-dd HH:mm；未打卡为空"],
        ["clockOutTime", "String", "下班打卡时间；跨天班次可能落在次日"],
        ["actualWorkHours", "Number", "当天实际正班工时（小时）"],
        ["overtimeHours", "Number", "当天已审批加班工时（小时）"],
        ["leaveHours", "Number", "当天请假工时（小时）"],
        ["punchLocation", "String", "打卡地点/设备，多个来源用、连接"],
        ["punchType", "String", "正常打卡 / 补卡申请 / 外勤打卡"],
        ["lateMinutes", "Integer", "迟到分钟；缺卡行返回 null"],
        ["earlyLeaveMinutes", "Integer", "早退分钟；缺卡行返回 null"],
        ["isMissingPunch", "Boolean", "true=任一侧无有效打卡"],
        ["remark", "String", "补卡单号、审批状态、异常说明"],
    ],
    widths=[Cm(3.8), Cm(3.2), Cm(10.0)],
    size=8.5,
)

heading("4. 请求示例")
code_block(
    'POST https://adt.colibri.com.cn:15080/api/AttendanceExport/ExportClockDetail\n'
    'Content-Type: application/json\n'
    
    '\n'
    '{\n'
    '  "startDate": "2026-11-01",\n'
    '  "endDate": "2026-11-30",\n'
    '  "deptIds": [16],\n'
    '  "userIds": ["0032942"],\n'
    '  "templateCode": "detail"\n'
    '}'
)

heading("5. 响应示例")
code_block(
    '{\n'
    '  "IsSuccess": true,\n'
    '  "Code": "200",\n'
    '  "ErrorMessage": "",\n'
    '  "Data": {\n'
    '    "Total": 1,\n'
    '    "ExportTime": "2026-11-27 14:10:00",\n'
    '    "TaskId": "",\n'
    '    "Rows": [\n'
    '      {\n'
    '        "employeeNo": "0032942",\n'
    '        "employeeName": "张守军",\n'
    '        "deptName": "南部地区",\n'
    '        "positionName": "电气熟手",\n'
    '        "attendanceDate": "2026-11-09",\n'
    '        "shiftName": "白班1",\n'
    '        "clockInTime": "2026-11-09 08:30",\n'
    '        "clockOutTime": "2026-11-09 22:01",\n'
    '        "punchLocation": "管理员补卡:维护工具、MobileFace",\n'
    '        "punchType": "补卡申请",\n'
    '        "lateMinutes": 0,\n'
    '        "earlyLeaveMinutes": 0,\n'
    '        "isMissingPunch": false,\n'
    '        "remark": "加班已审批通过（JB202611090184），3.5 小时"\n'
    '      }\n'
    '    ]\n'
    '  }\n'
    '}'
)

heading("6. 月度汇总接口")
para("除了每日明细，对接包还提供月度报表接口，直接返回每个人的月度总工时、总加班、出勤天数等统计数据。")
code_block(
    'POST https://adt.colibri.com.cn:15080/api/AttendanceExport/ExportMonthlySummary\n'
    'Content-Type: application/json\n\n'
    '{\n'
    '  "year": 2026,\n'
    '  "month": 11,\n'
    '  "deptIds": [16],\n'
    '  "userIds": ["0032942"]\n'
    '}'
)
para("请求字段：", size=10, bold=True)
table(
    ["字段", "类型", "说明"],
    [
        ["year", "Integer", "年份，必填，例如 2026"],
        ["month", "Integer", "月份，必填，1-12"],
        ["deptIds", "Array<Long>", "部门 ID，可选；不传=全部部门"],
        ["userIds", "Array<String>", "工号，可选；不传=全部人员"],
    ],
    widths=[Cm(3.6), Cm(4.0), Cm(9.0)],
)
para("返回行字段：", size=10, bold=True)
table(
    ["字段", "类型", "说明"],
    [
        ["employeeNo", "String", "工号"],
        ["employeeName", "String", "姓名"],
        ["deptName", "String", "部门"],
        ["positionName", "String", "岗位"],
        ["year / month", "Integer", "年月"],
        ["expectedWorkdays", "Integer", "应出勤天数"],
        ["actualWorkdays", "Number", "实际出勤天数"],
        ["totalWorkHours", "Number", "月度总工时"],
        ["totalOvertimeHours", "Number", "月度总加班"],
        ["leaveDays", "Number", "请假天数"],
        ["lateCount / earlyLeaveCount", "Integer", "迟到/早退次数"],
        ["absentDays / notPunchedCount", "Integer", "旷工/缺卡天数"],
        ["approvedCount", "Integer", "审批通过次数"],
        ["updatedAt", "String", "汇总最后更新时间"],
    ],
    widths=[Cm(4.4), Cm(3.2), Cm(8.8)],
)
para("月度数据来自系统月度汇总；如果当月汇总尚未生成，返回的 Rows 可能为空，请先确认系统已生成该月汇总。", size=9, color=(0x66, 0x66, 0x66))

heading("7. 实时同步建议")
bullet("每 10 秒调用一次，startDate/endDate 传当天（或最近 2 天），目标系统按（employeeNo + attendanceDate）覆盖更新。")
bullet("每天对最近 3 天和当月全量对账一次，处理补卡、审批回写和作废。")
bullet("Rows 是“每人每天一行”，不是每打一次卡一行；同一天多次打卡已合并为上下班时间。")
bullet("缺卡行 isMissingPunch=true，lateMinutes/earlyLeaveMinutes 为 null。")
bullet("超过 5000 行时请按部门或日期拆分；当前接口不返回异步 TaskId。")

heading("8. 注意事项")
bullet("接口只读，不能修改考勤数据。")
bullet("clockInTime / clockOutTime 为空字符串表示未打卡。")
bullet("punchLocation 为打卡设备/来源，可能包含“管理员补卡”“MobileFace”等。")
bullet("接口为公开只读，不需要 API Key。")
bullet("接口只返回考勤数据，不返回照片、密码、身份证、手机号、定位坐标。")

para("附：接口字段的 Excel 版见《考勤打卡明细导出接口_对接说明_20261127.xlsx》，OpenAPI 文件见《考勤打卡明细导出接口.openapi.yaml》。", size=8.5, color=(0x66, 0x66, 0x66), before=8)

doc.save(OUT)
print(f"saved: {OUT}")
print(f"size: {OUT.stat().st_size}")
