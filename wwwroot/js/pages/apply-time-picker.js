// 提交申请页专用“选日期+时间”小工具：只给本页的时间框加按钮，不监听整页 DOM。
// 2026-11-24：员工反馈手输数字太麻烦；点开选年/月/日/时/分，点确定即可。
// 日期/“现在”都以服务器时间为准，避免手机时钟被设错（曾出现年份跳到 2626）。
(function () {
    'use strict';

    var HOURS = [], MINUTES = [];
    for (var h = 0; h < 24; h++) HOURS.push((h < 10 ? '0' : '') + h);
    // 分钟必须能选任意值：管理员补卡的只读时间框要能选 20:33 这种实际打卡时间。
    for (var m = 0; m < 60; m++) MINUTES.push((m < 10 ? '0' : '') + m);

    var currentInput = null;
    var panel = null, backdrop = null;
    var yearSel = null, monthSel = null, daySel = null, hourSel = null, minuteSel = null, dateRow = null, timeRow = null;

    function pad(n) { return n < 10 ? '0' + n : String(n); }

    function serverToday() {
        // 员工手机时钟可能被设成 2626 年，日期补全不能读手机本地时间
        if (window.APP_TODAY) return window.APP_TODAY;
        var d = new Date();
        return d.getFullYear() + '-' + pad(d.getMonth() + 1) + '-' + pad(d.getDate());
    }

    function serverNowTime() {
        var m = String(window.APP_NOW_TIME || '').match(/^(\d{1,2}):(\d{2})/);
        if (m) return { h: pad(parseInt(m[1], 10) % 24), m: m[2] };
        var d = new Date();
        return { h: pad(d.getHours()), m: pad(d.getMinutes()) };
    }

    function dateIn(value) {
        var m = String(value || '').match(/(\d{4})-(\d{2})-(\d{2})/);
        return m ? m[0] : '';
    }

    // 结束时间没填日期时，优先沿用同组开始时间的日期，避免选完变成“今天”而错一天
    function fallbackDate(input) {
        if (input && /End$/.test(input.id || '')) {
            var start = document.getElementById(input.id.replace(/End$/, 'Start'));
            var d = start ? dateIn(start.value) : '';
            if (d) return d;
        }
        return '';
    }

    // 补卡的“打卡时间”旁边有一个独立的“补卡日期”输入框，选时间时一起选日期
    function pairedDateInput(input) {
        if (input.getAttribute('data-dt') !== 'time') return null;
        var id = input.id || '';
        // 只有 fPunchTime 这种“Time 结尾、配对 fPunchDate”的字段才带日期；
        // WorkStart 这类纯时间字段不能把自身当配对日期，否则会多显示日期选择。
        if (!/Time$/.test(id)) return null;
        var paired = document.getElementById(id.replace(/Time$/, 'Date'));
        return paired && paired !== input ? paired : null;
    }

    function showDateFor(input) {
        return input.getAttribute('data-dt') === 'datetime' || pairedDateInput(input) !== null;
    }

    function currentTime(value) {
        var m = String(value || '').match(/(\d{1,2}):(\d{2})/);
        if (m) return { h: pad(parseInt(m[1], 10) % 24), m: m[2] };
        return serverNowTime();
    }

    function ensureMinuteOption(mm) {
        if (MINUTES.indexOf(mm) >= 0) return;
        var opt = document.createElement('option');
        opt.value = mm; opt.textContent = mm;
        minuteSel.appendChild(opt);
        MINUTES.push(mm);
    }

    function serverYear() {
        return parseInt((window.APP_TODAY || '2026-01-01').slice(0, 4), 10) || new Date().getFullYear();
    }

    function buildPanel() {
        if (panel) return;

        var style = document.createElement('style');
        style.textContent = [
            '.tp-wrap{display:flex;gap:.4rem;align-items:center;width:100%}',
            '.tp-wrap>input{flex:1 1 auto;min-width:0}',
            '.tp-btn{flex:0 0 auto;border:1px solid #d5dbe5;background:#fff;border-radius:8px;padding:.36rem .55rem;line-height:1.2;font-size:.85rem;color:#1456cc;white-space:nowrap}',
            '.tp-btn:hover{background:#f2f6ff;border-color:#1456cc}',
            '.tp-backdrop{position:fixed;inset:0;background:rgba(15,23,42,.38);z-index:1998;display:none}',
            '.tp-panel{position:fixed;z-index:1999;left:50%;top:50%;transform:translate(-50%,-50%);width:min(360px,calc(100vw - 28px));background:#fff;border-radius:14px;box-shadow:0 18px 50px rgba(16,24,40,.28);display:none;overflow:hidden}',
            '.tp-head{display:flex;align-items:center;justify-content:space-between;padding:.8rem 1rem;border-bottom:1px solid #eef1f5;font-weight:600}',
            '.tp-close{border:0;background:transparent;font-size:1.3rem;line-height:1;color:#8b93a3;cursor:pointer}',
            '.tp-body{padding:.9rem 1rem 1rem}',
            '.tp-date-row{display:flex;align-items:center;gap:.3rem;margin-bottom:.7rem}',
            '.tp-date-row select{flex:1 1 0;min-width:0;border:1px solid #d5dbe5;border-radius:8px;padding:.5rem .35rem;background:#fff;font-size:.95rem}',
            '.tp-date-row span{font-size:.78rem;color:#667085;flex:0 0 auto}',
            '.tp-row{display:flex;align-items:center;gap:.6rem}',
            '.tp-row select{flex:1 1 0;min-width:0;border:1px solid #d5dbe5;border-radius:8px;padding:.55rem .5rem;background:#fff;font-size:1rem}',
            '.tp-split{color:#98a2b3}',
            '.tp-actions{display:flex;gap:.4rem;margin-top:.9rem}',
            '.tp-actions button{flex:1;border-radius:8px;padding:.52rem .2rem;border:1px solid #d5dbe5;background:#fff;font-size:.86rem;white-space:nowrap}',
            '.tp-actions .tp-ok{background:#1456cc;border-color:#1456cc;color:#fff}',
            '.tp-actions .tp-now,.tp-actions .tp-today{color:#1456cc}',
            '@media(max-width:600px){.tp-panel{left:8px;right:8px;top:auto;bottom:10px;transform:none;width:auto}}'
        ].join('');
        document.head.appendChild(style);

        backdrop = document.createElement('div');
        backdrop.className = 'tp-backdrop';
        backdrop.addEventListener('click', close);

        panel = document.createElement('div');
        panel.className = 'tp-panel';
        panel.innerHTML =
            '<div class="tp-head"><span>选择日期时间</span><button type="button" class="tp-close" aria-label="关闭">×</button></div>' +
            '<div class="tp-body">' +
            '  <div class="tp-date-row">' +
            '    <select class="tp-year" aria-label="年"></select><span>年</span>' +
            '    <select class="tp-month" aria-label="月"></select><span>月</span>' +
            '    <select class="tp-day" aria-label="日"></select><span>日</span>' +
            '  </div>' +
            '  <div class="tp-row tp-time-row">' +
            '    <select class="tp-hour" aria-label="小时"></select><span class="tp-split">:</span><select class="tp-minute" aria-label="分钟"></select>' +
            '  </div>' +
            '  <div class="tp-actions">' +
            '    <button type="button" class="tp-today">今天</button>' +
            '    <button type="button" class="tp-now">现在</button>' +
            '    <button type="button" class="tp-cancel">取消</button>' +
            '    <button type="button" class="tp-ok">确定</button>' +
            '  </div>' +
            '</div>';
        document.body.appendChild(backdrop);
        document.body.appendChild(panel);

        yearSel = panel.querySelector('.tp-year');
        monthSel = panel.querySelector('.tp-month');
        daySel = panel.querySelector('.tp-day');
        hourSel = panel.querySelector('.tp-hour');
        minuteSel = panel.querySelector('.tp-minute');
        dateRow = panel.querySelector('.tp-date-row');
        timeRow = panel.querySelector('.tp-time-row');

        var y = serverYear();
        for (var yy = y - 1; yy <= y + 2; yy++) {
            var oy = document.createElement('option');
            oy.value = String(yy); oy.textContent = String(yy);
            yearSel.appendChild(oy);
        }
        for (var mm = 1; mm <= 12; mm++) {
            var om = document.createElement('option');
            om.value = pad(mm); om.textContent = pad(mm);
            monthSel.appendChild(om);
        }
        HOURS.forEach(function (x) { var o = document.createElement('option'); o.value = x; o.textContent = x; hourSel.appendChild(o); });
        MINUTES.forEach(function (x) { var o = document.createElement('option'); o.value = x; o.textContent = x; minuteSel.appendChild(o); });

        yearSel.addEventListener('change', function () { rebuildDays(); });
        monthSel.addEventListener('change', function () { rebuildDays(); });
        panel.querySelector('.tp-close').addEventListener('click', close);
        panel.querySelector('.tp-cancel').addEventListener('click', close);
        panel.querySelector('.tp-ok').addEventListener('click', apply);
        panel.querySelector('.tp-today').addEventListener('click', function () {
            setDateSelectors(serverToday());
        });
        panel.querySelector('.tp-now').addEventListener('click', function () {
            var t = serverNowTime();
            setDateSelectors(serverToday());
            hourSel.value = t.h;
            ensureMinuteOption(t.m);
            minuteSel.value = t.m;
        });
        // Esc 只关闭选择器，不能继续冒泡到 Bootstrap 模态框，否则会把未保存的班次编辑一起关掉。
        // 用 capture 阶段拦截，保证比模态框自己的 keydown 处理更早执行。
        document.addEventListener('keydown', function (e) {
            if (e.key !== 'Escape' || !panel || panel.style.display !== 'block') return;
            e.preventDefault();
            e.stopPropagation();
            e.stopImmediatePropagation();
            close();
        }, true);
    }

    function daysInMonth(y, m) {
        return new Date(parseInt(y, 10), parseInt(m, 10), 0).getDate();
    }

    function rebuildDays() {
        var keep = daySel.value || '01';
        var count = daysInMonth(yearSel.value, monthSel.value);
        daySel.innerHTML = '';
        for (var d = 1; d <= count; d++) {
            var od = document.createElement('option');
            od.value = pad(d); od.textContent = pad(d);
            daySel.appendChild(od);
        }
        daySel.value = parseInt(keep, 10) <= count ? keep : pad(count);
    }

    function setDateSelectors(dateText) {
        var m = String(dateText || '').match(/^(\d{4})-(\d{2})-(\d{2})$/);
        if (!m) return false;
        var y = m[1];
        if (!Array.prototype.some.call(yearSel.options, function (o) { return o.value === y; })) return false;
        yearSel.value = y;
        monthSel.value = m[2];
        rebuildDays();
        daySel.value = m[3];
        return true;
    }

    function open(input) {
        buildPanel();
        // Bootstrap 模态框会把焦点限制在 .modal 内部；面板挂在 body 上时，点里面的
        // 年/月/日/时/分会被焦点陷阱抢回。把面板和遮罩放进当前输入框所在的模态框。
        var container = (input.closest && input.closest('.modal')) || document.body;
        if (backdrop.parentNode !== container) container.appendChild(backdrop);
        if (panel.parentNode !== container) container.appendChild(panel);
        currentInput = input;
        var kind = input.getAttribute('data-dt');
        var isDateOnly = kind === 'date';
        var t = currentTime(input.value);
        var showDate = isDateOnly || showDateFor(input);
        dateRow.style.display = showDate ? 'flex' : 'none';
        timeRow.style.display = isDateOnly ? 'none' : 'flex';
        panel.querySelector('.tp-head span').textContent = isDateOnly ? '选择日期' : '选择日期时间';
        panel.querySelector('.tp-now').style.display = isDateOnly ? 'none' : '';
        if (showDate) {
            var paired = pairedDateInput(input);
            var d = dateIn(input.value) || dateIn(paired ? paired.value : '') || fallbackDate(input) || serverToday();
            if (!setDateSelectors(d)) setDateSelectors(serverToday());
        }
        var hasHour = HOURS.indexOf(t.h) >= 0;
        hourSel.value = hasHour ? t.h : serverNowTime().h;
        ensureMinuteOption(t.m);
        minuteSel.value = t.m;

        backdrop.style.display = 'block';
        panel.style.display = 'block';
    }

    function close() {
        var target = currentInput;
        if (panel) panel.style.display = 'none';
        if (backdrop) backdrop.style.display = 'none';
        currentInput = null;
        // 关闭后把焦点还给原输入框：模态框里的选择器按 Esc 关闭后，
        // 下一次 Esc 才能继续交给 Bootstrap 关闭模态框，也方便继续编辑。
        if (target && document.documentElement.contains(target)) {
            try { target.focus(); } catch (e) { /* 元素已不可聚焦时忽略 */ }
        }
    }

    function apply() {
        if (!currentInput) return close();
        var target = currentInput;
        var time = hourSel.value + ':' + minuteSel.value;
        var kind = target.getAttribute('data-dt');
        var paired = pairedDateInput(target);
        var isDateOnly = kind === 'date';
        var showDate = isDateOnly || showDateFor(target);
        var dateText = showDate
            ? yearSel.value + '-' + monthSel.value + '-' + daySel.value
            : (dateIn(target.value) || fallbackDate(target) || serverToday());

        if (kind === 'date') {
            target.value = dateText;
        } else if (kind === 'time' && !paired) {
            target.value = time;
        } else if (kind === 'time' && paired) {
            paired.value = dateText;
            paired.dispatchEvent(new Event('input', { bubbles: true }));
            paired.dispatchEvent(new Event('change', { bubbles: true }));
            target.value = time;
        } else {
            target.value = dateText + ' ' + time;
        }

        target.dispatchEvent(new Event('input', { bubbles: true }));
        target.dispatchEvent(new Event('change', { bubbles: true }));
        close();
        target.focus();
    }

    function initElement(input) {
        if (!input || input.getAttribute('data-tp-ready') === '1') return false;
        // 先把选择器样式挂到页面，再包输入框。否则页面刚打开时 tp-wrap 还没有 flex 样式，
        // 按钮会先掉到输入框下面，等第一次点开选择器才变成一行，看起来像“按钮会变”。
        buildPanel();
        input.setAttribute('data-tp-ready', '1');
        var wrap = document.createElement('div');
        wrap.className = 'tp-wrap';
        input.parentNode.insertBefore(wrap, input);
        wrap.appendChild(input);
        var btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'tp-btn';
        btn.textContent = input.getAttribute('data-dt') === 'date' ? '选日期' : '选时间';
        btn.title = btn.textContent;
        btn.setAttribute('aria-label', btn.textContent);
        btn.disabled = input.disabled;
        btn.addEventListener('click', function (ev) {
            ev.preventDefault();
            if (input.disabled) return;
            open(input);
        });
        wrap.appendChild(btn);
        return true;
    }

    function init() {
        var inputs = document.querySelectorAll('input[data-dt="date"], input[data-dt="time"], input[data-dt="datetime"]');
        for (var i = 0; i < inputs.length; i++) initElement(inputs[i]);
    }

    // 有些页面（如用餐时间设置）会动态新增行；初始化只跑一次的话新输入框没有按钮。
    // 监听 DOM 变化，对新出现的 [data-dt] 输入框补按钮；用 requestAnimationFrame 合并连续变化。
    var pending = false;
    function scheduleInit() {
        if (pending) return;
        pending = true;
        (window.requestAnimationFrame || function (fn) { return setTimeout(fn, 16); })(function () {
            pending = false;
            init();
        });
    }

    function watchDynamicInputs() {
        if (!window.MutationObserver || !document.body) return;
        new MutationObserver(function (mutations) {
            for (var i = 0; i < mutations.length; i++) {
                var added = mutations[i].addedNodes;
                for (var j = 0; j < added.length; j++) {
                    var node = added[j];
                    if (node.nodeType !== 1) continue;
                    if ((node.matches && node.matches('input[data-dt]')) ||
                        (node.querySelector && node.querySelector('input[data-dt]'))) {
                        scheduleInit();
                        return;
                    }
                }
            }
        }).observe(document.body, { childList: true, subtree: true });
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', function () { init(); watchDynamicInputs(); });
    } else {
        init();
        watchDynamicInputs();
    }
})();
