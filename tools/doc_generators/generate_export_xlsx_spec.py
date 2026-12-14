from openpyxl import Workbook
from openpyxl.styles import Alignment, Border, Font, PatternFill, Side
from openpyxl.utils import get_column_letter
from pathlib import Path

OUT = Path(r"C:\Users\w\Desktop\AttendanceSystem(1)\AttendanceSystem") / "docs\\接口\\考勤打卡明细导出接口_对接说明_20261127.xlsx"

wb = Workbook()
ws = wb.active
ws.title = "考勤导出接口"

thin = Side(style="thin", color="B7C4D8")
border = Border(left=thin, right=thin, top=thin, bottom=thin)
dark = PatternFill("solid", fgColor="1F4E78")
light = PatternFill("solid", fgColor="DCE6F1")
white_bold = Font(name="Microsoft YaHei", size=10, bold=True, color="FFFFFF")
bold = Font(name="Microsoft YaHei", size=10, bold=True)
normal = Font(name="Microsoft YaHei", size=10)
mono = Font(name="Consolas", size=9)

ws.column_dimensions["A"].width = 22
ws.column_dimensions["B"].width = 52
ws.column_dimensions["C"].width = 16
ws.column_dimensions["D"].width = 9
ws.column_dimensions["E"].width = 52


def cell(row, col, value="", font=normal, fill=None, wrap=True, align="left"):
    c = ws.cell(row=row, column=col, value=value)
    c.font = font
    c.border = border
    c.alignment = Alignment(vertical="center", wrap_text=wrap,
                            horizontal=align)
    if fill:
        c.fill = fill
    return c


def title_row(row, value):
    ws.merge_cells(start_row=row, start_column=1, end_row=row, end_column=5)
    c = cell(row, 1, value, bold)
    c.fill = light
    c.alignment = Alignment(vertical="center", horizontal="left")


def data_row(row, a, c="", d="", e="", b=""):
    cell(row, 1, a)
    cell(row, 2, b)
    cell(row, 3, c)
    cell(row, 4, d)
    cell(row, 5, e)


# ── 顶部接口信息 ──
ws.merge_cells("A1:B1")
cell(1, 1, "接口名称", bold, light)
cell(1, 3, "考勤打卡明细导出接口", bold)
ws.merge_cells("C1:E1")

ws.merge_cells("A2:B2")
cell(2, 1, "接口地址", bold, light)
ws.merge_cells("C2:E2")
cell(2, 3, "https://adt.colibri.com.cn:15080/api/AttendanceExport/ExportClockDetail", mono)

ws.merge_cells("A3:B3")
cell(3, 1, "请求方法", bold, light)
ws.merge_cells("C3:E3")
cell(3, 3, "POST", bold)

ws.merge_cells("A4:B4")
cell(4, 1, "说明", bold, light)
ws.merge_cells("C4:E4")
cell(4, 3, "供外部系统按考勤归属日 + 部门/工号拉取打卡明细。日期跨度不超过 31 天；5000 行以内同步返回 Data.Rows；超过请缩小日期或部门范围。", normal)

ws.merge_cells("A5:B5")
cell(5, 1, "认证方式", bold, light)
ws.merge_cells("C5:E5")
cell(5, 3, "公开只读接口，无需认证，直接调用即可。", normal)

# ── 输入参数 ──
r = 7
title_row(r, "输入参数（JSON 请求体）")
r += 1
ws.merge_cells(start_row=r, start_column=1, end_row=r, end_column=2)
cell(r, 1, "字段", white_bold, dark, align="center")
cell(r, 3, "类型", white_bold, dark, align="center")
cell(r, 4, "必填", white_bold, dark, align="center")
cell(r, 5, "说明", white_bold, dark, align="center")
inputs = [
    ("startDate", "String", "是", "开始日期（yyyy-MM-dd），按考勤归属日，含当天。"),
    ("endDate", "String", "是", "结束日期（含当天）；与 startDate 跨度不超过 31 天。"),
    ("deptIds", "Array<Long>", "否", "部门 ID 数组；不传=全部部门。"),
    ("userIds", "Array<String>", "否", "工号数组（字符串，保留前导零）；不传=部门下全部人员。"),
    ("templateCode", "String", "否", "detail=明细（默认，当前只支持该值）。"),
]
for name, typ, req, desc in inputs:
    r += 1
    cell(r, 1, name)
    cell(r, 2, typ)
    cell(r, 3, req, align="center")
    ws.merge_cells(start_row=r, start_column=4, end_row=r, end_column=5)
    cell(r, 4, desc)

# ── 响应外层 ──
r += 2
title_row(r, "输出参数（响应外层）")
r += 1
cell(r, 1, "字段", white_bold, dark, align="center")
cell(r, 2, "类型", white_bold, dark, align="center")
cell(r, 3, "必填", white_bold, dark, align="center")
ws.merge_cells(start_row=r, start_column=4, end_row=r, end_column=5)
cell(r, 4, "说明", white_bold, dark, align="center")
outer = [
    ("IsSuccess", "Boolean", "是", "true=成功，false=失败。"),
    ("Code", "String", "是", "成功为“200”，失败为业务错误码。"),
    ("ErrorMessage", "String", "是", "错误信息，成功时为空。"),
    ("Data", "Object", "是", "数据体，字段见下方 Data 与 Rows。"),
]
for a, b, c, d in outer:
    r += 1
    data_row(r, a, b, c, d)

# ── Data ──
r += 2
title_row(r, "输出参数 · Data")
r += 1
cell(r, 1, "字段", white_bold, dark, align="center")
cell(r, 2, "类型", white_bold, dark, align="center")
cell(r, 3, "必填", white_bold, dark, align="center")
ws.merge_cells(start_row=r, start_column=4, end_row=r, end_column=5)
cell(r, 4, "说明", white_bold, dark, align="center")
das = [
    ("Total", "Integer", "是", "本次返回的记录数，等于 Rows 长度。"),
    ("ExportTime", "String", "是", "导出快照时间 yyyy-MM-dd HH:mm:ss。"),
    ("TaskId", "String", "否", "当前同步接口固定为空字符串。"),
    ("Rows", "Array<Object>", "是", "打卡明细行；没有数据时为空数组。"),
]
for a, b, c, d in das:
    r += 1
    data_row(r, a, b, c, d)

# ── Rows ──
r += 2
title_row(r, "输出参数 · Rows（单行对象）")
r += 1
cell(r, 1, "字段", white_bold, dark, align="center")
cell(r, 2, "类型", white_bold, dark, align="center")
cell(r, 3, "必填", white_bold, dark, align="center")
ws.merge_cells(start_row=r, start_column=4, end_row=r, end_column=5)
cell(r, 4, "说明", white_bold, dark, align="center")
rows = [
    ("employeeNo", "String", "是", "工号（文本，保留前导零）。"),
    ("employeeName", "String", "是", "员工姓名。"),
    ("deptName", "String", "是", "部门名称。"),
    ("positionName", "String", "是", "岗位。"),
    ("attendanceDate", "String", "是", "考勤归属日 yyyy-MM-dd；夜班记排班日。"),
    ("shiftName", "String", "是", "班次名称。"),
    ("clockInTime", "String", "否", "上班打卡时间 yyyy-MM-dd HH:mm；未打卡为空。"),
    ("clockOutTime", "String", "否", "下班打卡时间；跨天班次可能落在次日。"),
    ("actualWorkHours", "Number", "是", "当天实际正班工时（小时）。"),
    ("overtimeHours", "Number", "是", "当天已审批加班工时（小时）。"),
    ("leaveHours", "Number", "是", "当天请假工时（小时）。"),
    ("punchLocation", "String", "是", "打卡地点/设备（多个来源用、连接）。"),
    ("punchType", "String", "是", "正常打卡 / 补卡申请 / 外勤打卡。"),
    ("lateMinutes", "Integer", "否", "迟到分钟；缺卡行返回 null。"),
    ("earlyLeaveMinutes", "Integer", "否", "早退分钟；缺卡行返回 null。"),
    ("isMissingPunch", "Boolean", "是", "true=任一侧无有效打卡。"),
    ("remark", "String", "否", "补卡单号、审批状态、异常说明。"),
]
for a, b, c, d in rows:
    r += 1
    data_row(r, a, b, c, d)

# ── 请求示例 ──
r += 2
title_row(r, "请求示例")
example_req = '''{
  "startDate": "2026-11-01",
  "endDate": "2026-11-30",
  "deptIds": [16],
  "userIds": ["0032942"],
  "templateCode": "detail"
}'''
for line in example_req.split("\n"):
    r += 1
    ws.merge_cells(start_row=r, start_column=1, end_row=r, end_column=5)
    cell(r, 1, line, mono)

# ── 响应示例 ──
r += 2
title_row(r, "响应示例")
example_resp = '''{
  "IsSuccess": true,
  "Code": "200",
  "ErrorMessage": "",
  "Data": {
    "Total": 1,
    "ExportTime": "2026-11-27 14:10:00",
    "TaskId": "",
    "Rows": [
      {
        "employeeNo": "0032942",
        "employeeName": "张守军",
        "deptName": "南部地区",
        "positionName": "电气熟手",
        "attendanceDate": "2026-11-09",
        "shiftName": "白班1",
        "clockInTime": "2026-11-09 08:30",
        "clockOutTime": "2026-11-09 22:01",
        "actualWorkHours": 8,
        "overtimeHours": 3.5,
        "leaveHours": 0,
        "punchLocation": "管理员补卡:维护工具、MobileFace",
        "punchType": "补卡申请",
        "lateMinutes": 0,
        "earlyLeaveMinutes": 0,
        "isMissingPunch": false,
        "remark": "加班已审批通过（JB202611090184），3.5 小时"
      }
    ]
  }
}'''
for line in example_resp.split("\n"):
    r += 1
    ws.merge_cells(start_row=r, start_column=1, end_row=r, end_column=5)
    cell(r, 1, line, mono)

# ── 调用建议 ──
r += 2
title_row(r, "对接建议")
tips = [
    "实时同步：每 10 秒调用一次，startDate/endDate 传当天（或最近 2 天），目标系统按（employeeNo + attendanceDate）覆盖更新。",
    "每天对最近 3 天和当月全量对账一次，处理补卡、审批回写、作废。",
    "5000 行是同步上限，超过时请按部门或日期拆分；当前接口不返回异步 TaskId。",
    "接口只读；不返回照片、密码、身份证、手机号、定位坐标。",
    "接口为公开只读，不需要 API Key。",
]
for tip in tips:
    r += 1
    ws.merge_cells(start_row=r, start_column=1, end_row=r, end_column=5)
    c = cell(r, 1, "• " + tip, normal)
    c.alignment = Alignment(vertical="top", wrap_text=True)

ws.freeze_panes = "A2"
wb.save(OUT)
print(f"saved: {OUT}")
print(f"size: {OUT.stat().st_size}")
# ── 月度汇总接口 ──
r += 3
title_row(r, "月度汇总接口")
monthly_lines = [
    ("接口地址", "https://adt.colibri.com.cn:15080/api/AttendanceExport/ExportMonthlySummary"),
    ("请求方法", "POST"),
    ("认证方式", "公开只读，无需认证"),
    ("请求字段", "year（年，必填）、month（月，必填）、deptIds（部门 ID，可选）、userIds（工号，可选）"),
    ("返回字段", "employeeNo、employeeName、deptName、positionName、year、month、expectedWorkdays、actualWorkdays、totalWorkHours、totalOvertimeHours、leaveDays、lateCount、earlyLeaveCount、absentDays、notPunchedCount、approvedCount、updatedAt"),
    ("说明", "按年月返回每人的月度报表；月度数据以系统月度汇总为准，月初未生成汇总时可能为 0 行。"),
]
for label, value in monthly_lines:
    r += 1
    cell(r, 1, label, bold)
    ws.merge_cells(start_row=r, start_column=2, end_row=r, end_column=5)
    cell(r, 2, value, mono if label == "接口地址" else normal)

r += 2
title_row(r, "月度汇总请求示例")
monthly_req = '''{
  "year": 2026,
  "month": 11,
  "deptIds": [16],
  "userIds": ["0032942"]
}'''
for line in monthly_req.split("\n"):
    r += 1
    ws.merge_cells(start_row=r, start_column=1, end_row=r, end_column=5)
    cell(r, 1, line, mono)

r += 2
title_row(r, "月度汇总响应示例")
monthly_resp = '''{
  "IsSuccess": true,
  "Code": "200",
  "ErrorMessage": "",
  "Data": {
    "Total": 1,
    "ExportTime": "2026-11-30 14:10:00",
    "TaskId": "",
    "Rows": [
      {
        "employeeNo": "0032942",
        "employeeName": "张守军",
        "deptName": "南部地区",
        "positionName": "电气熟手",
        "year": 2026,
        "month": 11,
        "expectedWorkdays": 21,
        "actualWorkdays": 21,
        "totalWorkHours": 160,
        "totalOvertimeHours": 44,
        "leaveDays": 0,
        "lateCount": 0,
        "earlyLeaveCount": 0,
        "absentDays": 0,
        "notPunchedCount": 1,
        "approvedCount": 15,
        "updatedAt": "2026-11-30 09:48:41"
      }
    ]
  }
}'''
for line in monthly_resp.split("\n"):
    r += 1
    ws.merge_cells(start_row=r, start_column=1, end_row=r, end_column=5)
    cell(r, 1, line, mono)
