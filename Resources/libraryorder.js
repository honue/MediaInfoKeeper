;(function () {
    if (window.__mikLibraryTransfer) return;
    window.__mikLibraryTransfer = true;
    const selector = 'input[id$="MikProviderTransfer"]';

    function mount(input, attempt = 0) {
        if (!input.isConnected || input.dataset.mikTransfer) return;
        if (!input.value) {
            if (attempt < 30) setTimeout(() => mount(input, attempt + 1), 100);
            return;
        }
        if (!input.value.startsWith('{')) return;
        const {providers, current} = JSON.parse(input.value);
        input.dataset.mikTransfer = '1';
        input.style.display = 'none';
        const root = document.createElement('div');
        root.className = 'mik-transfer';
        input.after(root);
        root.innerHTML = `
            <style>
            .mik-transfer {margin:.5em 0 1em; color:inherit; font-size:.97em}
            .mik-transfer .mik-panes {display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:12px}
            .mik-transfer section {border:1px solid #8885;border-radius:9px;overflow:hidden;display:flex;flex-direction:column}
            .mik-transfer header,.mik-transfer .mik-row {display:flex;align-items:center;gap:5px;padding:6px 8px}
            .mik-transfer header {background:#8881;min-height:32px;border-bottom:1px solid #8883}
            .mik-transfer strong,.mik-transfer .mik-name {flex:1;overflow-wrap:anywhere}
            .mik-transfer button {color:inherit;font:inherit;background:transparent;border:1px solid #8885;border-radius:6px;padding:5px 8px;cursor:pointer}
            .mik-transfer button:hover:not(:disabled) {background:#54b94826}
            .mik-transfer button:disabled {opacity:.28;cursor:default}
            .mik-transfer .mik-items {min-height:105px;max-height:245px;overflow:auto;flex:1}
            .mik-transfer .mik-row {min-height:33px;border-bottom:1px solid #8882;cursor:grab;user-select:none;-webkit-user-select:none}
            .mik-transfer .mik-index {touch-action:none;cursor:grab;padding:6px;margin:-4px}
            .mik-transfer .mik-dragging {opacity:.4}
            .mik-transfer .mik-ghost {position:fixed;pointer-events:none;z-index:2147483647;background:#303630;color:white;border-radius:6px;box-shadow:0 4px 14px #0005;box-sizing:border-box}
            .mik-transfer .mik-row button {min-width:30px;padding:5px}
            .mik-transfer .mik-empty {padding:20px 8px;text-align:center;opacity:.7}
            .mik-transfer .mik-drop {background:#54b94822;box-shadow:inset 0 2px #52b54b}
            .mik-transfer .mik-end {box-shadow:inset 0 -2px #52b54b}
            .mik-transfer .mik-index {opacity:.65;font-variant-numeric:tabular-nums}
            .mik-transfer .mik-note {margin-top:9px;opacity:.85}
            .mik-transfer .mik-preview {margin-top:16px;overflow-wrap:anywhere}
            .mik-transfer .mik-preview div {border-top:1px solid #8883;padding:8px 0;line-height:1.6}
            .mik-transfer .mik-preview strong {display:block;margin-bottom:6px}
            .mik-transfer .mik-before {opacity:.7}
            @media(max-width:600px){.mik-transfer .mik-panes{gap:6px}.mik-transfer header,.mik-transfer .mik-row{flex-wrap:wrap;padding:5px}.mik-transfer .mik-name{flex-basis:70%}.mik-transfer header strong{flex-basis:100%}}
            </style>
            <div class="mik-panes"><section></section><section></section></div>
            <div class="mik-note"></div>
            <div class="mik-preview" aria-live="polite"></div>`;
        const note = root.querySelector('.mik-note');
        const panes = root.querySelectorAll('section');
        const ids = providers.map((_, i) => i);
        let enabled = [];

        function button(text, title, action, disabled = false) {
            const el = document.createElement('button');
            el.type = 'button';
            el.textContent = text;
            el.title = title;
            el.setAttribute('aria-label', title);
            el.disabled = disabled;
            el.onclick = event => {
                event.preventDefault();
                event.stopPropagation();
                action();
            };
            return el;
        }

        function update(next) {
            enabled = next;
            input.value = JSON.stringify(enabled);
            input.dispatchEvent(new Event('input', {bubbles: true}));
            input.dispatchEvent(new Event('change', {bubbles: true}));
            render();
        }

        function move(id, position) {
            const next = enabled.filter(i => i !== id);
            if (position >= 0) next.splice(position, 0, id);
            update(next);
        }

        function clearDrop() {
            root.querySelectorAll('.mik-drop').forEach(el => el.classList.remove('mik-drop', 'mik-end'));
        }

        function makePane(pane, right, items) {
            const header = document.createElement('header');
            const title = document.createElement('strong');
            title.textContent = (right ? '已启用' : '未启用') + ' · ' + items.length;
            header.append(title, right
                ? button('全部移出', '全部移出', () => update([]), !items.length)
                : button('全部选入', '全部选入', () => update([...enabled, ...items]), !items.length));
            const list = document.createElement('div');
            list.className = 'mik-items';
            const scrollTop = pane.querySelector('.mik-items')?.scrollTop || 0;
            pane.replaceChildren(header, list);
            if (!items.length) {
                const empty = document.createElement('div');
                empty.className = 'mik-empty';
                empty.textContent = right ? '拖到这里启用' : '拖到这里禁用';
                list.append(empty);
            }
            items.forEach((id, i) => {
                const name = providers[id];
                const row = document.createElement('div');
                row.className = 'mik-row';

                row.innerHTML = '<span class="mik-index"></span><span class="mik-name"></span>';
                row.firstChild.textContent = right ? '☰ ' + (i + 1) : '☰';
                row.lastChild.textContent = name;
                if (right) {
                    row.append(button('↑', '上移' + name, () => move(id, i - 1), !i),
                        button('↓', '下移' + name, () => move(id, i + 1), i === items.length - 1),
                        button('←', '移出' + name, () => move(id, -1)));
                } else row.append(button('→', '选入' + name, () => move(id, enabled.length)));
                row.addEventListener('pointerdown', event => {
                    if (!event.isPrimary || event.button !== 0 || event.target.closest('button')) return;
                    if (event.pointerType === 'touch' && !event.target.closest('.mik-index')) return;
                    startDrag(event, row, id, right, i);
                });
                list.append(row);
            });
            list.scrollTop = scrollTop;
        }

        function startDrag(start, row, id, fromRight, originalIndex) {
            start.preventDefault();
            start.stopPropagation();
            const bounds = row.getBoundingClientRect();
            const listeners = new AbortController();
            const options = {capture: true, signal: listeners.signal};
            let ghost;
            let target;
            let frame;
            let pointer = start;

            // 用可见列表的坐标判断落点，避免弹窗遮罩或指针捕获改变事件目标。
            function locate() {
                const {clientX: x, clientY: y} = pointer;
                clearDrop();
                target = null;
                for (const pane of panes) {
                    const list = pane.querySelector('.mik-items');
                    const rect = list.getBoundingClientRect();
                    if (x < rect.left || x > rect.right || y < rect.top || y > rect.bottom) continue;
                    const right = pane === panes[1];
                    if (!right && !fromRight) return;
                    const rows = Array.from(list.querySelectorAll('.mik-row')).filter(item => item !== row);
                    const index = right ? rows.findIndex(item => {
                        const box = item.getBoundingClientRect();
                        return y < box.top + box.height / 2;
                    }) : -1;
                    target = right ? (index < 0 ? rows.length : index) : -1;
                    const marker = right && rows.length ? rows[index] || rows[rows.length - 1] : list;
                    marker.classList.add('mik-drop');
                    if (right && index < 0 && rows.length) marker.classList.add('mik-end');
                    const previous = list.scrollTop;
                    if (y < rect.top + 20) list.scrollTop -= 6;
                    else if (y > rect.bottom - 20) list.scrollTop += 6;
                    if (previous !== list.scrollTop) frame = requestAnimationFrame(locate);
                    return;
                }
            }

            function drag(event) {
                if (event.pointerId !== start.pointerId) return;
                const dx = event.clientX - start.clientX;
                const dy = event.clientY - start.clientY;
                if (!ghost) {
                    if (Math.hypot(dx, dy) < 4) return;
                    ghost = row.cloneNode(true);
                    ghost.classList.add('mik-ghost');
                    ghost.setAttribute('aria-hidden', 'true');
                    ghost.inert = true;
                    ghost.style.width = bounds.width + 'px';
                    ghost.style.left = ghost.style.top = '0px';
                    root.append(ghost);
                    row.classList.add('mik-dragging');
                }
                const box = ghost.getBoundingClientRect();
                ghost.style.left = (parseFloat(ghost.style.left) || 0) + bounds.left + dx - box.left + 'px';
                ghost.style.top = (parseFloat(ghost.style.top) || 0) + bounds.top + dy - box.top + 'px';
                pointer = event;
                cancelAnimationFrame(frame);
                locate();
            }

            function cancel() {
                listeners.abort();
                cancelAnimationFrame(frame);
                ghost?.remove();
                row.classList.remove('mik-dragging');
                clearDrop();
            }

            // 在捕获阶段接收移动和松开事件，不依赖行元素持续持有指针。
            window.addEventListener('pointermove', drag, options);
            window.addEventListener('pointerup', event => {
                if (event.pointerId !== start.pointerId) return;
                if (ghost) drag(event);
                cancel();
                if (target !== null && (!fromRight || target !== originalIndex)) move(id, target);
            }, options);
            window.addEventListener('pointercancel', event => {
                if (event.pointerId === start.pointerId) cancel();
            }, options);
            window.addEventListener('blur', cancel, options);
            window.addEventListener('keydown', event => {
                if (event.key === 'Escape') cancel();
            }, options);
        }

        const preview = root.querySelector('.mik-preview');
        const targets = input.closest('form')?.querySelector('select[id$="Targets"]')
            ?? document.getElementById(input.id.replace(/MikProviderTransfer$/, 'Targets'));

        function renderPreview() {
            // Emby 多选框独立保存选中值，不同步原生 option.selected。
            const values = targets?.getValues?.() ?? targets?.values;
            const selected = Array.isArray(values)
                ? Array.from(targets.options).filter(option => values.includes(option.value))
                : Array.from(targets?.selectedOptions ?? []);
            const title = document.createElement('strong');
            title.textContent = selected.length ? '应用预览 · ' + selected.length + ' 个媒体库' : '应用预览';
            preview.replaceChildren(title);
            if (!selected.length) {
                preview.append('选择目标媒体库后查看预览。');
                return;
            }
            const after = enabled.map(id => providers[id]).join(' → ') || '全部禁用';
            for (const option of selected) {
                const row = document.createElement('div');
                const before = document.createElement('span');
                before.className = 'mik-before';
                const names = current[option.value];
                before.textContent = '当前　' + (names ? names.join(' → ') || '全部禁用' : '未配置');
                row.append(option.text, document.createElement('br'), before, document.createElement('br'), '应用后　' + after);
                preview.append(row);
            }
        }

        targets?.addEventListener('change', renderPreview);
        targets?.addEventListener('input', renderPreview);

        function render() {
            renderPreview();
            makePane(panes[0], false, ids.filter(id => !enabled.includes(id)));
            makePane(panes[1], true, enabled);
            note.textContent = !providers.length ? '暂无可选项' :
                enabled.length ? '拖动可跨栏移动，右栏从上到下按优先级排列。' : '右栏为空，应用后将全部禁用。';
        }

        update([]);
    }

    function scan(node) {
        if (node.nodeType !== 1) return;
        if (node.matches(selector)) mount(node);
        else node.querySelectorAll(selector).forEach(input => mount(input));
    }
    new MutationObserver(records => {
        for (const record of records) record.addedNodes.forEach(scan);
    }).observe(document.documentElement, {childList: true, subtree: true});
    scan(document.documentElement);
})();
