// 每种申请类型对应哪几个"必填"的日期/时间字段（id）
const REQUIRED_FIELDS_BY_TYPE = {
    Leave:              ['fLeaveStart', 'fLeaveEnd'],
    PunchReplenishment: ['fPunchDate', 'fPunchTime'],   // 打卡时间也是必填：手机浏览器的时间框可能显示默认值但其实没选，提交后被服务器拒绝
    Overtime:           ['fOvertimeStart', 'fOvertimeEnd'],
    BusinessTrip:       ['fTripStart', 'fTripEnd'],
    ShiftChange:        ['fShiftStart', 'fShiftEnd', 'fShiftTarget']
};

// 切换"申请类型"时：① 只显示当前类型对应的那组字段，其余隐藏；
// ② 同时把"必填"也跟着切换——只有当前选中类型的字段才是必填，其它类型的字段虽然被隐藏了，
//    但它们在网页源码里本来就写了 required，如果不跟着去掉，切到别的类型后点提交，
//    浏览器会去检查那些"看不见"的字段有没有填，结果明明该填的都填了，却提示"还有必填项没填"。
function syncApplyTypeFields(type) {
    document.getElementById('leaveFields').classList.toggle('d-none', type !== 'Leave');
    document.getElementById('punchFields').classList.toggle('d-none', type !== 'PunchReplenishment');
    document.getElementById('overtimeFields').classList.toggle('d-none', type !== 'Overtime');
    document.getElementById('businessTripFields').classList.toggle('d-none', type !== 'BusinessTrip');
    document.getElementById('shiftChangeFields').classList.toggle('d-none', type !== 'ShiftChange');

    for (const [t, ids] of Object.entries(REQUIRED_FIELDS_BY_TYPE)) {
        ids.forEach(id => {
            const el = document.getElementById(id);
            if (el) el.required = (t === type);
        });
    }
}

const applyTypeSelect = document.getElementById('applyTypeSelect');
syncApplyTypeFields(applyTypeSelect.value);   // 页面刚打开时，也要按当前选中的类型先同步一次
applyTypeSelect.addEventListener('change', function() { syncApplyTypeFields(this.value); });

// ── 日期/时间选择限制：避免选出不合逻辑的时间（结束早于开始、请假选到过去、补卡选到未来）──
// 说明：这里做的是“前端友好提示 + 限制选择器可选范围”，真正兜底的校验在后端（服务器不会信任前端）。
function pad(n) { return String(n).padStart(2, '0'); }
function toLocalInputValue(d) {   // Date -> "yyyy-MM-dd HH:mm"（显示用空格，不用 T）
    return `${d.getFullYear()}-${pad(d.getMonth()+1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}`;
}
function toDateInputValue(d) {    // Date -> "yyyy-MM-dd"，date 输入框要的格式
    return `${d.getFullYear()}-${pad(d.getMonth()+1)}-${pad(d.getDate())}`;
}

function parseDateTimeMs(value) {
  const m = String(value || '').trim().match(/^(\d{4})-(\d{2})-(\d{2})(?:[ T](\d{1,2}):(\d{1,2})(?::(\d{1,2}))?)?$/);
  if (!m) return null;
  return new Date(Number(m[1]), Number(m[2]) - 1, Number(m[3]), Number(m[4] || 0), Number(m[5] || 0), Number(m[6] || 0)).getTime();
}
function isBefore(a, b) { const x = parseDateTimeMs(a), y = parseDateTimeMs(b); return x !== null && y !== null && x < y; }
function isAfter(a, b) { const x = parseDateTimeMs(a), y = parseDateTimeMs(b); return x !== null && y !== null && x > y; }
function endNotAfter(start, end) { const x = parseDateTimeMs(start), y = parseDateTimeMs(end); return x !== null && y !== null && y <= x; }


// 当前时间以服务器为准：员工手机时钟可能被设错（曾出现年份 2626），不能直接 new Date()
function serverNow() {
    const today = window.APP_TODAY;
    const time  = window.APP_NOW_TIME;
    if (today && time) {
        const d = new Date(`${today}T${time}:00`);
        if (!isNaN(d.getTime())) return d;
    }
    return new Date();
}

const now       = serverNow();
const nowStr    = toLocalInputValue(now);
const todayStr  = toDateInputValue(now);
const leaveMinDate = new Date(now.getTime() - 24 * 60 * 60 * 1000);
const leaveMinStr  = toLocalInputValue(leaveMinDate);   // 现在往前推24小时
const todayStartStr = todayStr + ' 00:00';   // 今天0点
const todayEndStr   = todayStr + ' 23:59';   // 今天23:59（当天24点前）
const tomorrow      = new Date(now.getFullYear(), now.getMonth(), now.getDate() + 1);
const tomorrowEndStr = toDateInputValue(tomorrow) + ' 23:59';   // 明天23:59：加班结束时间最晚只能到这（允许跨半夜，但不能随便选到更远的日期）
const maxAdvanceDate = new Date(now.getFullYear(), now.getMonth() + 3, now.getDate());
const maxAdvanceStr  = toLocalInputValue(maxAdvanceDate);   // 请假/出差开始时间最多能提前3个月，避免选到离谱的未来日期（2026-09-30）

const fLeaveStart = document.getElementById('fLeaveStart');
const fLeaveEnd    = document.getElementById('fLeaveEnd');
const fPunchDate   = document.getElementById('fPunchDate');
const fPunchTime   = document.getElementById('fPunchTime');
// 打卡时间现在是文本框：允许直接输数字（2030 / 930），失焦时自动补成 20:30 / 09:30。
// 原来是 type=time，部分手机浏览器会显示时间但实际没提交值，导致服务器收到空值（2026-11-20）。
function normalizePunchTime() {
    if (!fPunchTime) return;
    let v = (fPunchTime.value || '').replace(/：/g, ':').replace(/[^\d]/g, '');
    if (v.length === 3) v = '0' + v;
    if (v.length >= 4) v = v.slice(0, 2) + ':' + v.slice(2, 4);
    fPunchTime.value = v;
}
if (fPunchTime) fPunchTime.addEventListener('blur', normalizePunchTime);
const fOvertimeStart = document.getElementById('fOvertimeStart');
const fOvertimeEnd   = document.getElementById('fOvertimeEnd');
const fTripStart = document.getElementById('fTripStart');
const fTripEnd   = document.getElementById('fTripEnd');

// 请假：开始时间最早只能选到“现在往前推24小时”，最晚只能提前3个月；结束时间不能早于开始时间
fLeaveStart.min = leaveMinStr;
fLeaveStart.max = maxAdvanceStr;
fLeaveStart.addEventListener('change', function () {
    fLeaveEnd.min = this.value;
    if (fLeaveEnd.value && endNotAfter(this.value, fLeaveEnd.value)) fLeaveEnd.value = '';
});

// 补卡：补的是过去漏打的卡，日期不能选未来
fPunchDate.max = todayStr;

// 加班：加班当天24点前必须提交，不能事后补报；夜班员工可以提前一天提交（能不能提前由后端按排班判断，这里只放宽到明天）；
// 结束时间不能早于开始时间，最晚只能选到"开始日期的第二天"23:59（允许夜班/晚上加班跨过午夜，但不能一次选出好几天）
const dayAfterTomorrow = new Date(now.getFullYear(), now.getMonth(), now.getDate() + 2);
const dayAfterTomorrowEndStr = toDateInputValue(dayAfterTomorrow) + ' 23:59';
function overtimeEndMax(startValue) {
    if (!startValue) return dayAfterTomorrowEndStr;
    const d = new Date(startValue.slice(0, 10) + 'T00:00');
    d.setDate(d.getDate() + 1);
    return toDateInputValue(d) + ' 23:59';   // 开始日期的第二天 23:59
}
fOvertimeStart.min = todayStartStr;
fOvertimeStart.max = tomorrowEndStr;
fOvertimeEnd.max    = dayAfterTomorrowEndStr;
fOvertimeStart.addEventListener('change', function () {
    fOvertimeEnd.min = this.value;
    fOvertimeEnd.max = overtimeEndMax(this.value);
    if (fOvertimeEnd.value && endNotAfter(this.value, fOvertimeEnd.value)) fOvertimeEnd.value = '';
});

// 出差：开始时间最早只能选到今天0点（方便补提今天已经开始的出差），最晚只能提前3个月；结束时间不能早于开始时间
fTripStart.min = todayStartStr;
fTripStart.max = maxAdvanceStr;
fTripStart.addEventListener('change', function () {
    fTripEnd.min = this.value;
    if (fTripEnd.value && endNotAfter(this.value, fTripEnd.value)) fTripEnd.value = '';
});

// 提交前再兜底提示一次（和后端校验规则保持一致，避免用户手动输入绕过选择器限制）
document.querySelector('form[enctype]').addEventListener('submit', function (e) {
    const type = document.getElementById('applyTypeSelect').value;
    let msg = null;
    if (type === 'Leave') {
        if (fLeaveStart.value && isBefore(fLeaveStart.value, leaveMinStr)) msg = '请假开始时间最早只能选到现在往前推24小时以内';
        else if (fLeaveStart.value && isAfter(fLeaveStart.value, maxAdvanceStr)) msg = '请假开始时间最多只能提前3个月申请';
        else if (fLeaveStart.value && fLeaveEnd.value && endNotAfter(fLeaveStart.value, fLeaveEnd.value)) msg = '请假结束时间必须晚于开始时间';
    } else if (type === 'PunchReplenishment') {
        normalizePunchTime();
        if (fPunchTime.value && !/^([01]\d|2[0-3]):[0-5]\d$/.test(fPunchTime.value))
            msg = '打卡时间格式不正确，请按 20:30 这样填写（也可以直接输 2030）';
        else if (fPunchDate.value && fPunchDate.value > todayStr) msg = '补卡日期不能晚于今天';
    } else if (type === 'Overtime') {
        if (fOvertimeStart.value && fOvertimeStart.value.slice(0, 10) < todayStr) msg = '加班申请不能事后补报，请在加班当天24点前提交（夜班员工可以提前一天提交）';
        else if (fOvertimeStart.value && isAfter(fOvertimeStart.value, tomorrowEndStr)) msg = '加班申请最早只能提前一天提交（仅夜班员工），请在加班前一天或当天提交';
        else if (fOvertimeStart.value && fOvertimeEnd.value && endNotAfter(fOvertimeStart.value, fOvertimeEnd.value)) msg = '加班结束时间必须晚于开始时间';
        else if (fOvertimeStart.value && fOvertimeEnd.value && isAfter(fOvertimeEnd.value, overtimeEndMax(fOvertimeStart.value))) msg = '加班结束时间最晚只能选到开始日期的第二天24点前，一次申请只对应一天的加班（跨夜的加班如果确实超过这个范围，请分开提交）';
    } else if (type === 'ShiftChange') {
        const sd = document.getElementById('fShiftStart').value, ed = document.getElementById('fShiftEnd').value;
        const earliest = new Date(now.getFullYear(), now.getMonth(), now.getDate() - 3);
        if (sd && sd < toDateInputValue(earliest)) msg = '转班最多只能补报最近 3 天，更早的日期请联系管理员处理';
        else if (sd && ed && ed < sd) msg = '转班结束日期不能早于开始日期';
        else if (sd && ed && (new Date(ed) - new Date(sd)) / 86400000 + 1 > 7) msg = '一张转班申请最多连续 7 天，请拆成多张提交';
    } else if (type === 'BusinessTrip') {
        if (fTripStart.value && isBefore(fTripStart.value, todayStartStr)) msg = '出差开始时间不能早于今天0点';
        else if (fTripStart.value && isAfter(fTripStart.value, maxAdvanceStr)) msg = '出差开始时间最多只能提前3个月申请';
        else if (fTripStart.value && fTripEnd.value && endNotAfter(fTripStart.value, fTripEnd.value)) msg = '出差结束时间必须晚于开始时间';
    }
    if (msg) { e.preventDefault(); alert(msg); return; }

    // 提交按钮点一下就立刻锁住、变成"提交中..."：防止手机上网络慢的时候用户以为没反应又连点几下，
    // 同一份申请被发了两三份一模一样的（发现于 2026-09-18 发工资前的数据核查：不少加班申请几百毫秒
    // 内被连续提交了 2-4 次，后端的重复检查在这么短的间隔里也可能来不及生效，源头上锁住按钮更可靠）。
    const submitBtn = this.querySelector('button[type="submit"]');
    if (submitBtn) {
        submitBtn.disabled = true;
        submitBtn.innerHTML = '<i class="bi bi-hourglass-split me-2"></i>提交中...';
    }
});

// 附件支持逐个添加、单独删除：用 DataTransfer 维护已选文件列表
const attachInput = document.getElementById('attachInput');
const staged = new DataTransfer();
const MAX_FILES = 5;
const MAX_SIZE  = 10 * 1024 * 1024;

attachInput.addEventListener('change', function () {
    for (const f of this.files) {
        if (staged.items.length >= MAX_FILES) { alert('最多只能上传 ' + MAX_FILES + ' 个附件'); break; }
        if (f.size > MAX_SIZE) { alert(`文件「${f.name}」超过 10MB，已跳过`); continue; }
        if ([...staged.files].some(x => x.name === f.name && x.size === f.size)) continue; // 去重
        staged.items.add(f);
    }
    attachInput.files = staged.files;   // 同步回输入框，提交时一并上传
    renderFileList();
});

function removeFile(idx) {
    const dt = new DataTransfer();
    [...staged.files].forEach((f, i) => { if (i !== idx) dt.items.add(f); });
    staged.items.clear();
    [...dt.files].forEach(f => staged.items.add(f));
    attachInput.files = staged.files;
    renderFileList();
}

function renderFileList() {
    const list = document.getElementById('fileList');
    list.innerHTML = [...staged.files].map((f, i) =>
        `<span class="badge bg-light text-dark border d-inline-flex align-items-center">
            <i class="bi bi-paperclip me-1"></i>${escapeHtml(f.name)} (${(f.size/1024).toFixed(0)}KB)
            <button type="button" class="btn-close btn-close-sm ms-2" style="font-size:.6rem"
                    aria-label="删除" onclick="removeFile(${i})"></button>
         </span>`
    ).join('');
}

// escapeHtml 已在 _Layout.cshtml 里全局定义一份，这里不再重复声明（2026-09-21 去重）。
