const rowLimit = 50;
const maxFileSize = 10 * 1024 * 1024;
const maxTextLength = 100000;
const maxDocumentLength = 1000000;
const tags = new Set('p div span br strong b em i u s del sub sup ul ol li blockquote pre code h1 h2 h3 h4 h5 h6 a table thead tbody tfoot tr td th'.split(' '));
const blocked = new Set('script style link meta base iframe object embed svg math form input button textarea select video audio source img'.split(' '));
const styles = ['color', 'background-color', 'font-weight', 'font-style', 'font-size', 'font-family',
    'text-decoration', 'text-align', 'white-space', 'vertical-align', 'border-top', 'border-right', 'border-bottom', 'border-left'];

function safeStyle(value) {
    return value.length > 0 && value.length <= 160 && /^[a-zA-Z0-9\s#(),.%+\-"'/]+$/.test(value) &&
        !/(?:url|expression|var|attr)\s*\(/i.test(value);
}

function safeLink(href) {
    if (!href || href.length > 2048) return false;
    try { return ['http:', 'https:', 'mailto:'].includes(new URL(href).protocol); }
    catch { return false; }
}

function clipboardRules(doc) {
    // Excel and Word put much of their formatting in class rules instead of inline styles.
    const result = [];
    for (const style of doc.querySelectorAll('style')) {
        try {
            const sheet = new CSSStyleSheet();
            sheet.replaceSync(style.textContent);
            for (const rule of sheet.cssRules) {
                if (rule.selectorText && rule.style) result.push(rule);
            }
        } catch { /* Inline formatting is still available for unsupported stylesheet syntax. */ }
    }
    return result;
}

function readNodes(parent, rules = [], depth = 0, budget = { count: 0 }) {
    if (depth > 40) throw Error('The copied formatting is too complex. Paste a smaller selection.');
    const result = [];
    for (const child of parent.childNodes) {
        if (++budget.count > 20000) throw Error('The copied formatting is too large. Paste a smaller selection.');
        if (child.nodeType === Node.TEXT_NODE) { result.push({ text: child.textContent }); continue; }
        if (child.nodeType !== Node.ELEMENT_NODE) continue;
        const originalTag = child.localName.toLowerCase();
        if (blocked.has(originalTag)) continue;
        const children = readNodes(child, rules, depth + 1, budget);
        const tag = originalTag === 'font' ? 'span' : originalTag;
        if (!tags.has(tag)) { result.push(...children); continue; }
        const node = { tag, children };
        const declarations = [];
        for (const rule of rules) {
            try { if (child.matches(rule.selectorText)) declarations.push(rule.style); } catch { }
        }
        declarations.push(child.style);
        const kept = {};
        for (const declaration of declarations) {
            for (const name of styles) {
                const value = declaration.getPropertyValue(name).trim();
                if (safeStyle(value)) kept[name] = value;
            }
        }
        if (originalTag === 'font') {
            if (safeStyle(child.getAttribute('color') ?? '')) kept.color = child.getAttribute('color');
            if (safeStyle(child.getAttribute('face') ?? '')) kept['font-family'] = child.getAttribute('face');
        }
        if (Object.keys(kept).length) node.styles = kept;
        if (tag === 'a' && safeLink(child.getAttribute('href'))) node.href = child.getAttribute('href');
        if (tag === 'td' || tag === 'th') {
            if (child.colSpan > 1) node.colSpan = Math.min(child.colSpan, 1000);
            if (child.rowSpan > 1) node.rowSpan = Math.min(child.rowSpan, rowLimit - 1);
        }
        result.push(node);
    }
    return result;
}

function fragment(nodes) {
    const content = document.createDocumentFragment();
    for (const node of nodes) {
        if (!node.tag) { content.append(document.createTextNode(node.text ?? '')); continue; }
        const element = document.createElement(node.tag);
        for (const [name, value] of Object.entries(node.styles ?? {})) element.style.setProperty(name, value);
        if (node.href) { element.setAttribute('href', node.href); element.rel = 'noopener noreferrer'; }
        if (node.colSpan) element.colSpan = node.colSpan;
        if (node.rowSpan) element.rowSpan = node.rowSpan;
        element.append(fragment(node.children ?? []));
        content.append(element);
    }
    return content;
}

function plainText(nodes) {
    let text = '';
    for (const node of nodes) {
        if (!node.tag) { text += node.text ?? ''; continue; }
        if (node.tag === 'br') { text += '\n'; continue; }
        text += plainTextChildren(node.children ?? []);
        if (node.tag === 'td' || node.tag === 'th') text += '\t';
        if (/^(p|div|li|tr|pre|blockquote|h[1-6])$/.test(node.tag)) text += '\n';
    }
    return text;
}
const plainTextChildren = nodes => plainText(nodes);

// RFC 4180 quoting, embedded newlines, CRLF, escaped quotes and empty cells.
export function parseDelimited(text, delimiter) {
    const rows = [], row = [];
    let value = '', quoted = false, closed = false;
    text = text.replace(/^\uFEFF/, '');
    for (let i = 0; i < text.length; i++) {
        const char = text[i];
        if (quoted) {
            if (char === '"') {
                if (text[i + 1] === '"') { value += '"'; i++; }
                else { quoted = false; closed = true; }
            } else value += char;
            continue;
        }
        if (char === '"' && value === '' && !closed) { quoted = true; continue; }
        if (char === delimiter) { row.push(value); value = ''; closed = false; continue; }
        if (char === '\r' || char === '\n') {
            if (char === '\r' && text[i + 1] === '\n') i++;
            row.push(value); rows.push(row.splice(0)); value = ''; closed = false;
            continue;
        }
        if (closed) return null;
        value += char;
    }
    if (quoted) return null;
    if (row.length || value !== '' || closed || !/[\r\n]$/.test(text)) { row.push(value); rows.push(row); }
    return rows;
}

function sqlRows(text) {
    const lines = text.replace(/\r\n?/g, '\n').split('\n');
    while (lines.at(-1)?.trim() === '') lines.pop();
    if (/^\(\d+ rows? affected\)$/i.test(lines.at(-1)?.trim() ?? '')) lines.pop();
    while (lines.at(-1)?.trim() === '') lines.pop();
    if (lines.length < 3 || !/^-{2,}(?:\s+-{2,})*\s*$/.test(lines[1])) return null;
    const columns = [...lines[1].matchAll(/-{2,}/g)];
    const split = line => columns.map((column, i) => line.slice(column.index, columns[i + 1]?.index).trim());
    return [split(lines[0]), ...lines.slice(2).map(split)];
}

export function detectRows(text) {
    const sql = sqlRows(text);
    if (sql) return sql;
    for (const delimiter of ['\t', ',', ';']) {
        if (!text.includes(delimiter)) continue;
        const rows = parseDelimited(text, delimiter);
        if (!rows?.length) continue;
        const width = rows.reduce((maximum, row) => Math.max(maximum, row.length), 0);
        if (width < 2) continue;
        if (delimiter === '\t' || (rows.length > 1 && rows.every(row => row.length === width))) {
            return rows.map(row => Array.from({ length: width }, (_, i) => row[i] ?? ''));
        }
    }
    return null;
}

function tableNodes(rows) {
    return [{ tag: 'table', children: [{ tag: 'tbody', children: rows.map(row => ({
        tag: 'tr', children: row.map(value => ({ tag: 'td', children: [{ text: value }] }))
    })) }] }];
}

function htmlRows(table) {
    const rows = [];
    const occupied = [];
    for (const [index, row] of [...table.rows].entries()) {
        rows[index] ??= [];
        occupied[index] ??= [];
        let column = 0;
        for (const cell of row.cells) {
            while (occupied[index][column]) column++;
            const width = Math.min(cell.colSpan || 1, 1000);
            const height = Math.min(cell.rowSpan || 1, table.rows.length - index);
            rows[index][column] = plainText(readNodes(cell)).replace(/[\n\t]+$/, '');
            for (let y = index; y < index + height; y++) {
                rows[y] ??= [];
                occupied[y] ??= [];
                for (let x = column; x < column + width; x++) {
                    occupied[y][x] = true;
                    rows[y][x] ??= '';
                }
            }
            column += width;
        }
    }
    const width = rows.reduce((maximum, row) => Math.max(maximum, row.length), 0);
    return rows.map(row => Array.from({ length: width }, (_, i) => row[i] ?? ''));
}

export function csvText(rows) {
    return '\uFEFF' + rows.map(row => row.map(cell => '"' + cell.replace(/"/g, '""') + '"').join(',')).join('\r\n') + '\r\n';
}

export function readClipboard(html, text) {
    if (html) {
        const doc = new DOMParser().parseFromString(html, 'text/html');
        const tables = [...doc.querySelectorAll('table')].filter(table => !table.parentElement?.closest('table'));
        if (tables.length) {
            const rows = tables.flatMap(htmlRows);
            if (rows.length >= rowLimit) return { rows, nodes: [] };
            return { nodes: readNodes(doc.body, clipboardRules(doc)), rows: null };
        }
        const rows = detectRows(text);
        if (rows) return { rows, nodes: rows.length < rowLimit ? tableNodes(rows) : [] };
        const nodes = readNodes(doc.body, clipboardRules(doc));
        if (plainText(nodes).trim()) return { nodes, rows: null };
    }
    const rows = detectRows(text);
    return { rows, nodes: rows ? (rows.length < rowLimit ? tableNodes(rows) : []) : [{ text }] };
}

export function attach(element, callback, chatId, text, richContent, allowAttachments = true) {
    let pendingFile = null, fileRows = 0, sending = false, stopped = false;
    let callbackQueue = Promise.resolve();
    const initial = richContent ? JSON.parse(richContent).nodes : [{ text }];
    element.replaceChildren(fragment(initial));
    element.dataset.ready = 'true';

    function snapshot() {
        const nodes = readNodes(element);
        const content = plainText(nodes).replace(/[\n\t]+$/, '');
        element.dataset.empty = String(!content);
        const rich = JSON.stringify({ version: 1, nodes });
        return {
            text: content, richContent: content.trim() ? rich : null,
            fileName: pendingFile?.name ?? null, fileSize: pendingFile?.size ?? 0, fileRows
        };
    }

    function report(error = null) {
        if (stopped) return;
        try {
            const draft = { ...snapshot(), error };
            callbackQueue = callbackQueue.catch(() => {}).then(() =>
                stopped ? undefined : callback.invokeMethodAsync('ComposerChanged', chatId, draft));
        } catch (failure) {
            callbackQueue = callbackQueue.catch(() => {}).then(() =>
                stopped ? undefined : callback.invokeMethodAsync('ComposerError', chatId, failure.message));
        }
    }

    function fileForRows(rows) {
        return new File([csvText(rows)], 'pasted-data-' + new Date().toISOString().replace(/[:.]/g, '-') + '.csv',
            { type: 'text/csv;charset=utf-8' });
    }

    function keepFile(file, rows = 0) {
        if (!allowAttachments) throw Error('Attachments cannot be added while editing. Send a new message instead.');
        if (pendingFile) throw Error('Send or remove the pasted attachment before pasting another file.');
        if (!file.size || file.size > maxFileSize) throw Error('The pasted file must be between 1 byte and 10 MB. Copy a smaller selection.');
        pendingFile = file;
        fileRows = rows;
    }

    function insert(nodes) {
        element.focus();
        const selection = window.getSelection();
        let range;
        if (selection.rangeCount && element.contains(selection.anchorNode) && element.contains(selection.focusNode)) {
            range = selection.getRangeAt(0);
        } else {
            range = document.createRange(); range.selectNodeContents(element); range.collapse(false);
        }
        range.deleteContents();
        const content = fragment(nodes);
        const last = content.lastChild;
        range.insertNode(content);
        if (last) { range.setStartAfter(last); range.collapse(true); selection.removeAllRanges(); selection.addRange(range); }
    }

    function checkSize(nodes) {
        if (plainText(nodes).length > maxTextLength || JSON.stringify({ version: 1, nodes }).length > maxDocumentLength)
            throw Error('The message is too large. Attach it as a file or copy a smaller selection.');
    }

    function receive(event) {
        event.preventDefault();
        if (sending) return;
        const transfer = event.clipboardData ?? event.dataTransfer;
        if (!transfer) return;
        try {
            const text = transfer.getData('text/plain');
            const html = transfer.getData('text/html');
            if (!text && !html && transfer.files.length) {
                if (transfer.files.length > 1) throw Error('Paste one file at a time.');
                keepFile(transfer.files[0]); report(); return;
            }
            const parsed = readClipboard(html, text);
            if (parsed.rows?.length >= rowLimit) {
                keepFile(fileForRows(parsed.rows), parsed.rows.length);
            } else {
                // Keep the original draft intact when a paste would exceed message limits.
                const before = element.cloneNode(true);
                checkSize([...readNodes(element), ...parsed.nodes]);
                insert(parsed.nodes);
                try {
                    const tables = [...element.querySelectorAll('table')].filter(table => !table.parentElement?.closest('table'));
                    if (element.querySelectorAll('tr').length >= rowLimit) {
                        const rows = tables.flatMap(htmlRows);
                        keepFile(fileForRows(rows), rows.length);
                        for (const table of tables) table.remove();
                    }
                } catch (failure) { element.replaceChildren(...before.childNodes); throw failure; }
            }
            report();
        } catch (failure) { report(failure.message); }
    }

    function input() { report(); }
    function keydown(event) {
        if (event.key === 'Enter' && !event.shiftKey && !event.isComposing && event.keyCode !== 229) {
            event.preventDefault();
            if (!sending) callback.invokeMethodAsync('SendFromComposer', chatId).catch(() => {});
        }
    }
    function dragover(event) { event.preventDefault(); }
    element.addEventListener('paste', receive);
    element.addEventListener('drop', receive);
    element.addEventListener('dragover', dragover);
    element.addEventListener('input', input);
    element.addEventListener('keydown', keydown);
    snapshot();
    return {
        snapshot() {
            const draft = snapshot();
            try { checkSize(readNodes(element)); } catch (failure) { draft.error = failure.message; }
            return draft;
        },
        clearText() { element.replaceChildren(); report(); },
        focus(revealContainer = false) {
            element.focus();
            const range = document.createRange();
            range.selectNodeContents(element);
            range.collapse(false);
            window.getSelection().removeAllRanges();
            window.getSelection().addRange(range);
            if (revealContainer) element.parentElement.scrollIntoView({ block: 'nearest', inline: 'nearest' });
        },
        clearFile() { pendingFile = null; fileRows = 0; report(); },
        // InvokeAsync<IJSStreamReference> marshals the Blob into a stream reference.
        fileStream() { return pendingFile; },
        setSending(value) { sending = value; element.contentEditable = String(!value); element.setAttribute('aria-disabled', String(value)); },
        stop() {
            stopped = true;
            element.dataset.ready = 'false';
            element.removeEventListener('paste', receive);
            element.removeEventListener('drop', receive);
            element.removeEventListener('dragover', dragover);
            element.removeEventListener('input', input);
            element.removeEventListener('keydown', keydown);
        }
    };
}
