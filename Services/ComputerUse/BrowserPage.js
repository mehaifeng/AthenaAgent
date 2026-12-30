globalThis.athenaPage ??= (() => {
    const docToken = Math.random().toString(36).slice(2) + Date.now().toString(36);
    const MAX_CONTROLS = 160;
    const MAX_VISIBLE_TEXT = 6000;
    const MAX_EXTRACT_CHARS = 10000;

    const INTERACTIVE_SELECTOR = [
        'a[href]',
        'button',
        'input:not([type=hidden])',
        'textarea',
        'select',
        'summary',
        '[contenteditable=""]',
        '[contenteditable="true"]',
        '[contenteditable="plaintext-only"]',
        '[role=button]',
        '[role=link]',
        '[role=tab]',
        '[role=menuitem]',
        '[role=option]',
        '[role=checkbox]',
        '[role=radio]',
        '[role=switch]',
        '[role=combobox]',
        '[role=textbox]',
        '[role=searchbox]',
        '[role=listbox]',
        '[role=spinbutton]',
        '[role=slider]',
        '[role=treeitem]',
        '[onclick]',
        '[tabindex]:not([tabindex="-1"])'
    ].join(',');

    let controls = [];
    let refMap = new Map();

    const viewport = () => ({
        width: innerWidth,
        height: innerHeight,
        scale: devicePixelRatio,
        scrollX,
        scrollY,
        url: location.href,
        docToken
    });

    function getScrollInfo() {
        const root = document.scrollingElement || document.documentElement;
        const maxX = Math.max(0, (root?.scrollWidth || innerWidth) - (root?.clientWidth || innerWidth));
        const maxY = Math.max(0, (root?.scrollHeight || innerHeight) - (root?.clientHeight || innerHeight));
        const curX = Math.max(0, scrollX || root?.scrollLeft || 0);
        const curY = Math.max(0, scrollY || root?.scrollTop || 0);
        const percentY = maxY > 1 ? Math.round((curY / maxY) * 100) : 100;
        return { scrollX: curX, scrollY: curY, maxScrollX: maxX, maxScrollY: maxY, percentY };
    }

    function horizontalPageDirections() {
        const root = document.scrollingElement;
        if (!root) return [];
        const max = root.scrollWidth - root.clientWidth;
        if (max <= 1) return [];
        const style = getComputedStyle(document.documentElement);
        const overflow = document.body && style.overflowX === 'visible' && style.overflowY === 'visible'
            ? getComputedStyle(document.body).overflowX : style.overflowX;
        if (overflow === 'hidden' || overflow === 'clip') return [];
        const offset = root.scrollLeft + (style.direction === 'rtl' ? max : 0);
        const directions = [];
        if (offset > 1) directions.push('left');
        if (max - offset > 1) directions.push('right');
        return directions;
    }

    function deepElementFromPoint(doc, x, y) {
        if (!doc || !Number.isFinite(x) || !Number.isFinite(y)) return null;
        let target = doc.elementFromPoint(x, y);
        let guard = 0;
        while (target && guard++ < 12) {
            if (target.shadowRoot) {
                const inner = target.shadowRoot.elementFromPoint(x, y);
                if (!inner || inner === target) break;
                target = inner;
                continue;
            }
            if (target.localName === 'iframe') {
                try {
                    const frameDoc = target.contentDocument;
                    if (!frameDoc) break;
                    const r = target.getBoundingClientRect();
                    const inner = frameDoc.elementFromPoint(x - r.left, y - r.top);
                    if (!inner) break;
                    target = inner;
                    continue;
                } catch {
                    break;
                }
            }
            break;
        }
        return target;
    }

    function horizontalScrollWidth(x, y) {
        const root = document.scrollingElement;
        const target = deepElementFromPoint(document, x, y);
        for (let element = target; element && element !== root; element = element.parentElement ?? element.getRootNode()?.host) {
            if (!(element instanceof Element)) continue;
            if (element.scrollWidth <= element.clientWidth || !/^(auto|scroll|overlay)$/.test(getComputedStyle(element).overflowX))
                continue;
            const rect = element.getBoundingClientRect();
            return Math.min(element.clientWidth, Math.min(innerWidth, rect.right) - Math.max(0, rect.left));
        }
        return root?.clientWidth || innerWidth;
    }

    function collectInnerHorizontalScrollHints() {
        const hints = [];
        const root = document.scrollingElement || document.documentElement;
        const allRoots = [];
        collectRoots(document, { x: 0, y: 0 }, allRoots);
        for (const { root: r, frameOffset } of allRoots) {
            const nodes = r.querySelectorAll('div,section,main,article,aside,table,tbody,[role="grid"],[role="table"]');
            let checked = 0;
            for (const el of nodes) {
                if (++checked > 400) break;
                if (el === root || el === document.body) continue;
                const overflowX = (el.scrollWidth || 0) - (el.clientWidth || 0);
                if (overflowX <= 16) continue;
                const style = getComputedStyle(el);
                if (!/^(auto|scroll|overlay)$/.test(style.overflowX)) continue;
                if (style.display === 'none' || style.visibility === 'hidden') continue;
                const rect = getTopViewportRect(el, frameOffset);
                if (rect.width < 100 || rect.height < 40) continue;
                if (rect.right <= 0 || rect.left >= innerWidth || rect.bottom <= 0 || rect.top >= innerHeight) continue;
                const cx = Math.round((Math.max(0, rect.left) + Math.min(innerWidth, rect.right)) / 2);
                const cy = Math.round((Math.max(0, rect.top) + Math.min(innerHeight, rect.bottom)) / 2);
                const cur = Math.round(el.scrollLeft || 0);
                const canLeft = cur > 2;
                const canRight = overflowX - cur > 2;
                if (!canLeft && !canRight) continue;
                hints.push({
                    x: cx,
                    y: cy,
                    canLeft,
                    canRight,
                    remainingRight: Math.max(0, Math.round(overflowX - cur)),
                    remainingLeft: cur,
                    hasTable: !!el.querySelector('table,[role="table"],[role="grid"]')
                });
                if (hints.length >= 3) return hints;
            }
        }
        return hints;
    }

    function findInnerScrollTarget(direction) {
        const dir = String(direction || 'down').toLowerCase();
        const isHoriz = dir === 'left' || dir === 'right';
        const root = document.scrollingElement || document.documentElement;
        // If the document root itself can scroll in this direction, keep normal page scrolling.
        if (root) {
            if (dir === 'right' && (root.scrollWidth - root.clientWidth - (scrollX || root.scrollLeft || 0)) > 4)
                return { ok: false };
            if (dir === 'left' && (scrollX || root.scrollLeft || 0) > 4)
                return { ok: false };
            if (dir === 'down' && (root.scrollHeight - root.clientHeight - (scrollY || root.scrollTop || 0)) > 4)
                return { ok: false };
            if (dir === 'up' && (scrollY || root.scrollTop || 0) > 4)
                return { ok: false };
        }
        const allRoots = [];
        collectRoots(document, { x: 0, y: 0 }, allRoots);
        let best = null;
        for (const { root: r, frameOffset } of allRoots) {
            const nodes = r.querySelectorAll('div,section,main,article,aside,ul,ol,table,tbody,[role="listbox"],[role="grid"]');
            let checked = 0;
            for (const el of nodes) {
                if (++checked > 500) break;
                if (el === root || el === document.body) continue;
                const style = getComputedStyle(el);
                if (style.display === 'none' || style.visibility === 'hidden') continue;
                const ov = isHoriz ? style.overflowX : style.overflowY;
                if (!/^(auto|scroll|overlay)$/.test(ov)) continue;
                const remaining = dir === 'right' ? (el.scrollWidth - el.clientWidth - el.scrollLeft)
                    : dir === 'left' ? el.scrollLeft
                    : dir === 'down' ? (el.scrollHeight - el.clientHeight - el.scrollTop)
                    : el.scrollTop;
                if (remaining <= 4) continue;
                const rect = getTopViewportRect(el, frameOffset);
                if (rect.width < 80 || rect.height < 40) continue;
                if (rect.right <= 0 || rect.left >= innerWidth || rect.bottom <= 0 || rect.top >= innerHeight) continue;
                const visW = Math.min(innerWidth, rect.right) - Math.max(0, rect.left);
                const visH = Math.min(innerHeight, rect.bottom) - Math.max(0, rect.top);
                const area = visW * visH;
                if (!best || area > best.area) {
                    best = {
                        ok: true,
                        x: Math.max(0, rect.left) + visW / 2,
                        y: Math.max(0, rect.top) + visH / 2,
                        area
                    };
                }
            }
        }
        return best || { ok: false };
    }

    function scrollContainerBy(x, y, deltaX, deltaY) {
        const root = document.scrollingElement || document.documentElement;
        const target = deepElementFromPoint(document, x, y);
        const wantX = Math.abs(deltaX || 0) > 0.5;
        const wantY = Math.abs(deltaY || 0) > 0.5;
        for (let el = target; el && el !== root; el = el.parentElement ?? el.getRootNode()?.host) {
            if (!(el instanceof Element)) continue;
            const style = getComputedStyle(el);
            const canX = wantX && el.scrollWidth > el.clientWidth + 2 && /^(auto|scroll|overlay)$/.test(style.overflowX);
            const canY = wantY && el.scrollHeight > el.clientHeight + 2 && /^(auto|scroll|overlay)$/.test(style.overflowY);
            if (!canX && !canY) continue;
            const prevL = el.scrollLeft, prevT = el.scrollTop;
            if (canX) el.scrollLeft = Math.max(0, Math.min(el.scrollWidth - el.clientWidth, prevL + deltaX));
            if (canY) el.scrollTop = Math.max(0, Math.min(el.scrollHeight - el.clientHeight, prevT + deltaY));
            if (Math.abs(el.scrollLeft - prevL) >= 1 || Math.abs(el.scrollTop - prevT) >= 1) {
                el.dispatchEvent(new Event('scroll', { bubbles: false }));
                return { moved: true, scrollLeft: Math.round(el.scrollLeft), scrollTop: Math.round(el.scrollTop) };
            }
        }
        return { moved: false };
    }

    function isPasswordInput(el) {
        return el?.localName === 'input' && (el.type || '').toLowerCase() === 'password';
    }

    function isDisabledOrBlocked(el) {
        if (!el || !(el instanceof Element)) return true;
        if (isPasswordInput(el)) return true;
        try {
            if (el.matches(':disabled,[aria-disabled="true"],[inert]')) return true;
        } catch {
            // ignore selector mismatch
        }
        const style = getComputedStyle(el);
        if (style.display === 'none' || style.visibility === 'hidden' || style.pointerEvents === 'none') return true;
        if (parseFloat(style.opacity || '1') <= 0.01) return true;
        return false;
    }

    function isEditableElement(el) {
        if (!el || !(el instanceof Element) || isPasswordInput(el)) return false;
        const ce = (el.getAttribute?.('contenteditable') || '').toLowerCase();
        if (el.isContentEditable || ce === 'true' || ce === 'plaintext-only') return true;
        try {
            return el.matches(
                'textarea:not([readonly]),input:not([readonly]):is([type=text],[type=search],[type=email],[type=url],[type=tel],[type=number],[type=date],[type=datetime-local],[type=time],:not([type]))'
            );
        } catch {
            return false;
        }
    }

    function getTopViewportRect(el, frameOffset) {
        const r = el.getBoundingClientRect();
        const ox = frameOffset?.x || 0;
        const oy = frameOffset?.y || 0;
        return {
            left: r.left + ox,
            top: r.top + oy,
            right: r.right + ox,
            bottom: r.bottom + oy,
            width: r.width,
            height: r.height
        };
    }

    function computeLabel(el) {
        if (!el) return '';
        const doc = el.ownerDocument || document;
        let labelledBy = '';
        const ids = el.getAttribute('aria-labelledby');
        if (ids) {
            labelledBy = ids.trim().split(/\s+/).map(id => doc.getElementById(id)?.innerText || '').join(' ').trim();
        }
        let caption = '';
        if (el.localName === 'select') {
            caption = el.selectedOptions?.[0]?.text || '';
        } else if (el.localName === 'input' && /^(button|submit|reset)$/.test((el.type || '').toLowerCase())) {
            caption = el.value || '';
        } else {
            caption = el.innerText || el.textContent || '';
        }
        const imgAlt = !caption.trim() ? (el.querySelector?.('img[alt]')?.getAttribute('alt') || el.querySelector?.('svg[aria-label]')?.getAttribute('aria-label') || '') : '';
        const raw = (
            el.getAttribute('aria-label') ||
            labelledBy ||
            el.labels?.[0]?.innerText ||
            el.getAttribute('placeholder') ||
            caption ||
            imgAlt ||
            el.getAttribute('title') ||
            el.getAttribute('data-tooltip') ||
            el.getAttribute('data-tip') ||
            el.getAttribute('data-title') ||
            el.getAttribute('name') ||
            el.id ||
            ''
        ).trim().replace(/\s+/g, ' ');
        return raw.slice(0, 120);
    }

    function computeRole(el) {
        const explicit = el.getAttribute('role');
        if (explicit) return explicit.trim();
        if (el.localName === 'input') return (el.type || 'text') + ' field';
        if (el.localName === 'a') return 'link';
        if (el.localName === 'textarea') return 'textarea';
        if (el.localName === 'select') return 'select';
        if (isEditableElement(el)) return 'textbox';
        return el.localName;
    }

    function computeValue(el) {
        if (isPasswordInput(el)) return '';
        if (el.localName === 'input') {
            const type = (el.type || 'text').toLowerCase();
            if (/^(text|search|email|url|tel|number|date|time|datetime-local)$/.test(type)) {
                return (el.value || '').trim().slice(0, 80);
            }
        } else if (el.localName === 'textarea') {
            return (el.value || '').trim().slice(0, 80);
        } else if (el.localName === 'select') {
            return (el.selectedOptions?.[0]?.text || '').trim().slice(0, 80);
        } else if (isEditableElement(el)) {
            return (el.innerText || el.textContent || '').trim().slice(0, 80);
        }
        return '';
    }

    function computeState(el) {
        const flags = [];
        if (el.getAttribute('aria-selected') === 'true') flags.push('selected');
        if (el.getAttribute('aria-checked') === 'true' || (el.localName === 'input' && el.checked)) flags.push('checked');
        const expanded = el.getAttribute('aria-expanded');
        if (expanded === 'true') flags.push('expanded');
        else if (expanded === 'false') flags.push('collapsed');
        if (el.hasAttribute('readonly')) flags.push('readonly');
        if (document.activeElement === el) flags.push('focused');
        return flags.join(',');
    }

    function belongsToElement(hit, el) {
        if (!hit || !el) return false;
        if (hit === el || el.contains(hit)) return true;
        // Walk up through shadow hosts
        let cur = hit;
        let guard = 0;
        while (cur && guard++ < 12) {
            if (cur === el) return true;
            if (cur.parentElement) {
                cur = cur.parentElement;
            } else {
                const root = cur.getRootNode?.();
                cur = root?.host || null;
            }
        }
        // Associated <label for="...">
        if (el.labels && el.labels.length > 0) {
            for (const lbl of el.labels) {
                if (lbl === hit || lbl.contains(hit)) return true;
            }
        }
        return false;
    }

    function pickClickablePoint(el, rect) {
        const left = Math.max(0, rect.left);
        const right = Math.min(innerWidth, rect.right);
        const top = Math.max(0, rect.top);
        const bottom = Math.min(innerHeight, rect.bottom);
        const w = right - left;
        const h = bottom - top;
        if (w <= 0.5 || h <= 0.5) return null;

        const cx = (left + right) / 2;
        const cy = (top + bottom) / 2;
        const dx = Math.min(w * 0.25, 16);
        const dy = Math.min(h * 0.25, 12);
        const probes = [
            [cx, cy],
            [left + Math.max(1, dx), top + Math.max(1, dy)],
            [right - Math.max(1, dx), top + Math.max(1, dy)],
            [left + Math.max(1, dx), bottom - Math.max(1, dy)],
            [right - Math.max(1, dx), bottom - Math.max(1, dy)]
        ];
        for (const [px, py] of probes) {
            const hit = deepElementFromPoint(document, px, py);
            if (belongsToElement(hit, el)) {
                return { x: px, y: py };
            }
        }
        return null;
    }

    function collectRoots(root, frameOffset, out) {
        if (!root) return;
        out.push({ root, frameOffset });
        const walker = (root instanceof Document ? root.body || root.documentElement : root);
        if (!walker) return;
        const all = walker.querySelectorAll('*');
        for (const node of all) {
            if (node.shadowRoot) {
                collectRoots(node.shadowRoot, frameOffset, out);
            }
            if (node.localName === 'iframe') {
                try {
                    const fdoc = node.contentDocument;
                    if (fdoc && fdoc.body) {
                        const r = node.getBoundingClientRect();
                        if (r.width > 0 && r.height > 0) {
                            collectRoots(fdoc, { x: frameOffset.x + r.left, y: frameOffset.y + r.top }, out);
                        }
                    }
                } catch {
                    // Cross-origin iframe: skipped safely
                }
            }
        }
    }

    function isNonInteractiveMediaTag(tag) {
        return tag === 'img' || tag === 'svg' || tag === 'picture' || tag === 'canvas' || tag === 'video' || tag === 'audio' || tag === 'path' || tag === 'figure';
    }

    function hasCapturedAncestor(el, seen) {
        let cur = el.parentElement;
        let guard = 0;
        while (cur && guard++ < 8) {
            if (seen.has(cur)) return true;
            cur = cur.parentElement;
        }
        return false;
    }

    function isSemanticInteractiveElement(el) {
        if (!el || !(el instanceof Element)) return false;
        try {
            if (el.matches(INTERACTIVE_SELECTOR)) return true;
        } catch {
            // ignore
        }
        if (el.localName === 'input' && (el.type || '').toLowerCase() === 'image') return true;
        return false;
    }

    function collectInteractiveCandidates() {
        const roots = [];
        collectRoots(document, { x: 0, y: 0 }, roots);
        const seen = new Set();
        const found = [];

        for (const { root, frameOffset } of roots) {
            const matched = root.querySelectorAll(INTERACTIVE_SELECTOR);
            for (const el of matched) {
                if (seen.has(el)) continue;
                // Do not emit decorative media tags just because a stray tabindex/attribute exists without real role/onclick.
                if (isNonInteractiveMediaTag(el.localName) && !el.hasAttribute('role') && !el.hasAttribute('onclick')) continue;
                // Avoid emitting nested children inside an already-captured interactive anchor/button unless it's its own form control.
                if (hasCapturedAncestor(el, seen) && !/^(input|select|textarea|button|a)$/.test(el.localName)) continue;
                seen.add(el);
                found.push({ el, frameOffset });
            }
            // Capture cursor:pointer SPA controls (including <a> without href, styled CTA buttons, and icon-only labeled controls).
            // Check cheap geometry/viewport bounds BEFORE getComputedStyle so complex 3000+ node SPAs never hit premature cutoffs.
            const extra = root.querySelectorAll('a,div,span,li,td,label,dt,dd');
            let styledChecked = 0;
            for (const el of extra) {
                if (seen.has(el)) continue;
                if (hasCapturedAncestor(el, seen)) continue;
                if (el.childElementCount > 5) continue;
                // Skip <label> if its associated form control is already captured
                if (el.localName === 'label' && el.control && seen.has(el.control)) continue;
                const r = el.getBoundingClientRect();
                if (r.width < 12 || r.height < 12 || r.width > innerWidth * 0.85 || r.height > 160) continue;
                const left = r.left + frameOffset.x;
                const right = r.right + frameOffset.x;
                const top = r.top + frameOffset.y;
                const bottom = r.bottom + frameOffset.y;
                if (right <= 0 || left >= innerWidth || bottom <= 0 || top >= innerHeight) continue;
                if (++styledChecked > 1000) break;
                const style = getComputedStyle(el);
                if (style.cursor !== 'pointer') continue;
                // Skip containers wrapping an interactive child (let the interactive child represent itself)
                if (el.querySelector(INTERACTIVE_SELECTOR)) continue;
                // Reject large decorative media/promo cards (allow only small button icons <= 48px alongside text)
                let hasLargeMedia = false;
                const mediaNodes = el.querySelectorAll('img,svg,canvas,video,picture');
                for (const m of mediaNodes) {
                    const mr = m.getBoundingClientRect();
                    if (mr.width > 48 || mr.height > 48) {
                        hasLargeMedia = true;
                        break;
                    }
                }
                if (hasLargeMedia) continue;

                const text = (el.innerText || '').trim().replace(/\s+/g, ' ');
                const explicitAriaOrTitle = (el.getAttribute('aria-label') || el.getAttribute('title') || '').trim();
                const hasOnlyMedia = !text && !explicitAriaOrTitle && mediaNodes.length > 0;
                if (hasOnlyMedia) continue;
                const label = text || explicitAriaOrTitle;
                if (!label || label.length > 80) continue;

                // Boundary check: ignore inherited cursor:pointer from an ancestor container UNLESS this element is
                // an explicit anchor/action or a distinct styled CTA button surface (e.g., SPA search button inside a pointer container).
                const parent = el.parentElement;
                if (parent && getComputedStyle(parent).cursor === 'pointer'
                    && el.localName !== 'a'
                    && !el.hasAttribute('onclick')
                    && !el.hasAttribute('role')
                    && !el.hasAttribute('data-action')) {
                    const parentBg = getComputedStyle(parent).backgroundColor;
                    const hasOwnBg = (style.backgroundColor && style.backgroundColor !== 'rgba(0, 0, 0, 0)' && style.backgroundColor !== 'transparent' && style.backgroundColor !== parentBg)
                        || (style.backgroundImage && style.backgroundImage !== 'none');
                    const isCompactCta = hasOwnBg && text.length >= 1 && text.length <= 24 && r.width <= 340 && r.height <= 76;
                    if (!isCompactCta) continue;
                }

                seen.add(el);
                found.push({ el, frameOffset });
            }
        }
        return found;
    }

    function collectVisibleText() {
        const allRoots = [];
        collectRoots(document, { x: 0, y: 0 }, allRoots);
        const containers = [];
        const openModals = Array.from(document.querySelectorAll('dialog[open],[role="dialog"][aria-modal="true"]'));
        for (const m of openModals) containers.push({ root: m, frameOffset: { x: 0, y: 0 } });
        for (const entry of allRoots) {
            const container = entry.root instanceof Document ? (entry.root.querySelector('main') || entry.root.body) : entry.root;
            if (container && !containers.some(c => c.root === container))
                containers.push({ root: container, frameOffset: entry.frameOffset });
        }

        const lines = [];
        const seenText = new Set();
        let total = 0;

        function pushLine(text) {
            const clean = (text || '').trim().replace(/\s+/g, ' ').slice(0, 420);
            if (!clean) return false;
            if (seenText.has(clean)) return true;
            seenText.add(clean);
            lines.push(clean);
            total += clean.length + 1;
            return total < MAX_VISIBLE_TEXT;
        }

        function isInViewport(el, frameOffset) {
            const rect = getTopViewportRect(el, frameOffset);
            if (rect.width <= 0 || rect.height <= 0) return false;
            if (rect.right <= 0 || rect.left >= innerWidth || rect.bottom <= 0 || rect.top >= innerHeight) return false;
            const style = getComputedStyle(el);
            return style.display !== 'none' && style.visibility !== 'hidden' && parseFloat(style.opacity || '1') > 0.01;
        }

        const handledTableCells = new WeakSet();

        for (const { root: container, frameOffset } of containers) {
            // 1. Structured table rows first (preserve columns with ' | ')
            for (const tr of container.querySelectorAll('tr')) {
                if (!isInViewport(tr, frameOffset)) continue;
                const cells = [];
                for (const cell of tr.querySelectorAll(':scope > th, :scope > td')) {
                    handledTableCells.add(cell);
                    if (!isInViewport(cell, frameOffset)) continue;
                    const t = (cell.innerText || cell.textContent || '').trim().replace(/\s+/g, ' ');
                    if (t) cells.push(t);
                }
                if (cells.length > 0 && !pushLine(cells.join(' | '))) return lines.join('\n').slice(0, MAX_VISIBLE_TEXT);
            }

            // 2. Semantic blocks & leaf SPA text blocks
            const nodes = container.querySelectorAll('h1,h2,h3,h4,p,li,dt,dd,th,td,article,section,div,span');
            for (const el of nodes) {
                if (handledTableCells.has(el)) continue;
                if (!isInViewport(el, frameOffset)) continue;
                const tag = el.localName;
                if (tag === 'div' || tag === 'span' || tag === 'section' || tag === 'article') {
                    // Only take leaf-ish blocks to avoid duplicating entire page containers
                    if (el.querySelector('h1,h2,h3,h4,p,li,tr,table,article,section')) continue;
                    let hasDirectText = false;
                    for (const child of el.childNodes) {
                        if (child.nodeType === 3 && child.nodeValue && child.nodeValue.trim().length > 0) {
                            hasDirectText = true;
                            break;
                        }
                    }
                    if (!hasDirectText) continue;
                }
                if (!pushLine(el.innerText || el.textContent)) return lines.join('\n').slice(0, MAX_VISIBLE_TEXT);
            }
        }
        return lines.join('\n').slice(0, MAX_VISIBLE_TEXT);
    }

    const AUTH_LOGIN_RE = /账号登录|密码登录|手机(?:号|验证码)?登录|扫码登录|扫一扫登录|验证码登录|立即登录|注册\s*\/\s*登录|登录(?:您的|会员|继续)|sign\s*in|log\s*in|enter\s+password/i;
    const CAPTCHA_GATE_RE = /滑块验证|人机验证|安全验证|请拖动滑块|拖动滑块|图形验证码|点击验证|verify\s+you\s+are\s+human|captcha|recaptcha|turnstile|security\s+check|access\s+denied/i;
    const DISMISS_BTN_RE = /^(?:×|✕|✖|x|关闭|暂不登录|跳过|取消|稍后再说|以后再说|close|dismiss|skip|cancel|not now)$/i;

    function hasVisibleDismissControl(container) {
        if (!container) return false;
        const nodes = container.querySelectorAll('button,a,[role=button],[onclick],[class*="close" i],[aria-label*="close" i],[aria-label*="关闭"],[title*="close" i],[title*="关闭"]');
        let checked = 0;
        for (const el of nodes) {
            if (++checked > 80) break;
            if (isDisabledOrBlocked(el)) continue;
            const r = el.getBoundingClientRect();
            if (r.width < 10 || r.height < 10 || r.right <= 0 || r.left >= innerWidth || r.bottom <= 0 || r.top >= innerHeight) continue;
            const label = computeLabel(el);
            const cls = typeof el.className === 'string' ? el.className : '';
            if (DISMISS_BTN_RE.test(label) || /暂不登录|关闭弹窗|跳过登录/.test(label)
                || (/(?:close|dismiss)/i.test(cls) && r.width <= 60 && r.height <= 60 && getComputedStyle(el).cursor === 'pointer')) {
                const hit = pickClickablePoint(el, r);
                if (hit) return true;
            }
        }
        return false;
    }

    function detectBlockingGate() {
        const vpArea = Math.max(1, innerWidth * innerHeight);
        // 1. Check semantic dialogs and fixed/high-z-index modal overlays
        const modalCandidates = [];
        const seen = new Set();
        for (const el of document.querySelectorAll('dialog[open],[role="dialog"],[aria-modal="true"],[class*="login" i],[class*="modal" i],[class*="dialog" i],[class*="popup" i],[class*="captcha" i],[class*="verify" i],[id*="login" i],[id*="modal" i],[id*="captcha" i]')) {
            if (seen.has(el)) continue;
            const tag = el.localName;
            if (tag === 'header' || tag === 'nav' || tag === 'footer' || tag === 'html' || tag === 'body' || tag === 'main') continue;
            if (el.getAttribute('role') === 'banner' || el.getAttribute('role') === 'navigation') continue;
            const r = el.getBoundingClientRect();
            if (r.width < 240 || r.height < 170) continue;
            if (r.right <= 0 || r.left >= innerWidth || r.bottom <= 0 || r.top >= innerHeight) continue;
            const style = getComputedStyle(el);
            if (style.display === 'none' || style.visibility === 'hidden' || parseFloat(style.opacity || '1') <= 0.05) continue;
            const z = parseInt(style.zIndex || '0', 10) || 0;
            const isOverlay = el.matches('dialog[open],[role="dialog"],[aria-modal="true"]')
                || ((style.position === 'fixed' || style.position === 'absolute') && (z >= 10 || (r.width * r.height) / vpArea >= 0.14));
            if (!isOverlay) continue;
            seen.add(el);
            modalCandidates.push({ el, r, z });
        }

        // Prefer highest z-index / front-most modal
        modalCandidates.sort((a, b) => b.z - a.z);
        for (const { el, r } of modalCandidates) {
            const cx = Math.min(innerWidth - 2, Math.max(2, (Math.max(0, r.left) + Math.min(innerWidth, r.right)) / 2));
            const cy = Math.min(innerHeight - 2, Math.max(2, (Math.max(0, r.top) + Math.min(innerHeight, r.bottom)) / 2));
            const topHit = deepElementFromPoint(document, cx, cy);
            if (topHit && !belongsToElement(topHit, el) && !el.contains(topHit)) continue;

            const txt = (el.innerText || '').trim().replace(/\s+/g, ' ').slice(0, 1200);
            if (!txt) continue;

            const hasPassword = !!el.querySelector('input[type="password"]');
            const hasVisibleInput = !!el.querySelector('input:not([type="hidden"])');
            const isCaptcha = CAPTCHA_GATE_RE.test(txt);
            const isLogin = AUTH_LOGIN_RE.test(txt) && (hasPassword || hasVisibleInput || /扫码登录|扫一扫登录|手机验证码登录|账号登录/.test(txt));
            if (!isCaptcha && !isLogin) continue;

            const hasCloseButton = hasVisibleDismissControl(el);
            const kind = isCaptcha ? (isLogin ? 'login+captcha' : 'captcha') : 'login';
            return {
                kind,
                hasCloseButton,
                summary: txt.slice(0, 180)
            };
        }

        // 2. Check dedicated full-page login / CAPTCHA gate (e.g. interstitial wall with no normal site content)
        const bodyText = (document.body?.innerText || '').trim().replace(/\s+/g, ' ');
        if (bodyText.length > 0 && bodyText.length <= 1600) {
            const hasPassword = !!document.querySelector('input[type="password"]');
            const isCaptcha = CAPTCHA_GATE_RE.test(bodyText);
            const isLogin = AUTH_LOGIN_RE.test(bodyText) && hasPassword;
            if (isCaptcha || isLogin) {
                const kind = isCaptcha ? (isLogin ? 'login+captcha' : 'captcha') : 'login';
                return {
                    kind,
                    hasCloseButton: false,
                    summary: bodyText.slice(0, 180)
                };
            }
        }
        return null;
    }

    function observe() {
        const state = {
            ...viewport(),
            title: document.title,
            ready: !!document.body && document.readyState !== 'loading'
        };
        controls = [];
        refMap = new Map();

        const candidates = collectInteractiveCandidates();
        const visible = [];
        for (const { el, frameOffset } of candidates) {
            if (isDisabledOrBlocked(el)) continue;
            const rect = getTopViewportRect(el, frameOffset);
            const hit = pickClickablePoint(el, rect);
            if (!hit) continue;
            const label = computeLabel(el);
            if (!label) continue;
            const role = computeRole(el);
            const value = computeValue(el);
            const st = computeState(el);
            const left = Math.max(0, rect.left);
            const top = Math.max(0, rect.top);
            const right = Math.min(innerWidth, rect.right);
            const bottom = Math.min(innerHeight, rect.bottom);

            visible.push({
                el,
                frameOffset,
                role,
                label,
                value,
                state: st,
                x: hit.x,
                y: hit.y,
                left,
                top,
                width: Math.max(1, right - left),
                height: Math.max(1, bottom - top),
                tag: el.localName,
                id: el.id || '',
                name: el.getAttribute('name') || '',
                href: el.localName === 'a' ? (el.getAttribute('href') || '').slice(0, 160) : ''
            });
        }

        // Sort visually top-to-bottom (bucketed by 12px rows), then left-to-right
        visible.sort((a, b) => {
            const rowDiff = Math.round(a.top / 12) - Math.round(b.top / 12);
            return rowDiff !== 0 ? rowDiff : a.left - b.left;
        });

        const outputControls = [];
        for (const item of visible) {
            if (outputControls.length >= MAX_CONTROLS) break;
            const idx = outputControls.length + 1;
            const ref = 'e' + idx;
            controls.push(item.el);
            refMap.set(ref, {
                el: item.el,
                frameOffset: item.frameOffset,
                meta: {
                    tag: item.tag,
                    role: item.role,
                    label: item.label,
                    id: item.id,
                    name: item.name,
                    href: item.href
                }
            });
            outputControls.push({
                ref,
                label: item.label,
                role: item.role,
                value: item.value,
                state: item.state,
                x: item.x,
                y: item.y,
                left: item.left,
                top: item.top,
                width: item.width,
                height: item.height
            });
        }

        const blockingGate = detectBlockingGate();
        return {
            ...state,
            horizontalPageDirections: horizontalPageDirections(),
            innerHorizontalScrollHints: collectInnerHorizontalScrollHints(),
            scrollInfo: getScrollInfo(),
            blockingGate,
            controls: outputControls,
            visibleText: collectVisibleText()
        };
    }

    function computeFrameOffsetForElement(el) {
        let ox = 0, oy = 0;
        let win = el?.ownerDocument?.defaultView;
        let guard = 0;
        while (win && win !== window && guard++ < 8) {
            const frameEl = win.frameElement;
            if (!frameEl) break;
            const r = frameEl.getBoundingClientRect();
            ox += r.left;
            oy += r.top;
            win = win.parent;
        }
        return { x: ox, y: oy };
    }

    function refindByMeta(meta) {
        if (!meta) return null;
        if (meta.id) {
            const byId = document.getElementById(meta.id);
            if (byId && !isDisabledOrBlocked(byId)) return byId;
        }
        const roots = [];
        collectRoots(document, { x: 0, y: 0 }, roots);
        const matches = [];
        for (const { root } of roots) {
            const list = root.querySelectorAll(meta.tag || '*');
            for (const candidate of list) {
                if (isDisabledOrBlocked(candidate)) continue;
                if (computeRole(candidate) !== meta.role) continue;
                if (computeLabel(candidate) !== meta.label) continue;
                if (meta.name && (candidate.getAttribute('name') || '') !== meta.name) continue;
                matches.push(candidate);
            }
        }
        return matches.length >= 1 ? matches[0] : null;
    }

    function findBySelectorAndText(selector, text, exact) {
        const roots = [];
        collectRoots(document, { x: 0, y: 0 }, roots);
        const needle = (text || '').trim().toLowerCase();
        const exactMatches = [];
        const partialMatches = [];

        function consider(el) {
            if (isDisabledOrBlocked(el)) return;
            const r = el.getBoundingClientRect();
            if (r.width <= 0 || r.height <= 0) return;
            if (!needle) {
                exactMatches.push(el);
                return;
            }
            const candidateText = (computeLabel(el) || el.innerText || el.textContent || '').trim().replace(/\s+/g, ' ').toLowerCase();
            if (!candidateText) return;
            if (candidateText === needle) {
                exactMatches.push(el);
            } else if (!exact && candidateText.includes(needle)) {
                partialMatches.push({ el, len: candidateText.length });
            }
        }

        for (const { root } of roots) {
            if (selector) {
                let containers = [];
                try {
                    containers = Array.from(root.querySelectorAll(selector));
                } catch {
                    containers = [];
                }
                for (const c of containers) {
                    if (!needle) {
                        consider(c);
                    } else {
                        // Prefer interactive/leaf descendants matching the text inside the container (e.g. #panel_cities + "嘉兴南")
                        const descendants = c.querySelectorAll('a,button,li,span,div,td,option,[role=option],[role=menuitem],[role=button]');
                        let foundDesc = false;
                        for (const d of descendants) {
                            if (d.childElementCount > 3) continue;
                            const beforeE = exactMatches.length;
                            const beforeP = partialMatches.length;
                            consider(d);
                            if (exactMatches.length > beforeE || partialMatches.length > beforeP) foundDesc = true;
                        }
                        if (!foundDesc) consider(c);
                    }
                }
            } else if (needle) {
                for (const el of root.querySelectorAll(INTERACTIVE_SELECTOR)) {
                    consider(el);
                }
                if (exactMatches.length === 0 && partialMatches.length === 0) {
                    for (const el of root.querySelectorAll('li,span,div,td,label,p')) {
                        if (el.childElementCount > 2) continue;
                        consider(el);
                    }
                }
            }
        }

        if (exactMatches.length > 0) return exactMatches[0];
        if (partialMatches.length > 0) {
            partialMatches.sort((a, b) => a.len - b.len);
            return partialMatches[0].el;
        }
        return null;
    }

    function resolveTarget(query, scrollIfNeeded = true) {
        if (!query || typeof query !== 'object') {
            return { ok: false, reason: 'invalid_query' };
        }
        let el = null;
        const refKey = query.ref || (typeof query.index === 'number' ? 'e' + query.index : null);
        if (refKey) {
            const entry = refMap.get(String(refKey).toLowerCase());
            if (entry) {
                el = entry.el;
                if (!el || !el.isConnected) {
                    el = refindByMeta(entry.meta);
                    if (el) entry.el = el;
                }
            } else if (typeof query.index === 'number' && controls[query.index - 1]) {
                el = controls[query.index - 1];
            }
        }
        if (!el && (query.selector || query.text)) {
            el = findBySelectorAndText(query.selector, query.text, !!query.exact);
        }
        if (!el) return { ok: false, reason: 'not_found' };
        if (isPasswordInput(el)) return { ok: false, reason: 'password_blocked' };
        if (isDisabledOrBlocked(el)) return { ok: false, reason: 'disabled_or_hidden' };

        let frameOffset = computeFrameOffsetForElement(el);
        let rect = getTopViewportRect(el, frameOffset);
        const clipped = rect.left < 0 || rect.top < 0 || rect.right > innerWidth || rect.bottom > innerHeight;
        if (scrollIfNeeded && clipped) {
            try {
                el.scrollIntoView({ block: 'center', inline: 'center', behavior: 'instant' });
            } catch {
                el.scrollIntoView();
            }
            frameOffset = computeFrameOffsetForElement(el);
            rect = getTopViewportRect(el, frameOffset);
        }
        if (rect.width <= 0 || rect.height <= 0) return { ok: false, reason: 'hidden' };

        const hit = pickClickablePoint(el, rect);
        if (!hit) {
            // Fallback to clamped center if element is visible but wrapped by custom overlay/label
            const left = Math.max(0, rect.left);
            const right = Math.min(innerWidth, rect.right);
            const top = Math.max(0, rect.top);
            const bottom = Math.min(innerHeight, rect.bottom);
            if (right <= left || bottom <= top) return { ok: false, reason: 'offscreen' };
            return {
                ok: false,
                reason: 'occluded',
                x: (left + right) / 2,
                y: (top + bottom) / 2,
                left, top, width: right - left, height: bottom - top,
                viewportWidth: innerWidth, viewportHeight: innerHeight
            };
        }

        const left = Math.max(0, rect.left);
        const top = Math.max(0, rect.top);
        const right = Math.min(innerWidth, rect.right);
        const bottom = Math.min(innerHeight, rect.bottom);

        return {
            ok: true,
            x: hit.x,
            y: hit.y,
            left,
            top,
            width: Math.max(1, right - left),
            height: Math.max(1, bottom - top),
            viewportWidth: innerWidth,
            viewportHeight: innerHeight,
            editable: isEditableElement(el),
            tag: el.localName,
            label: computeLabel(el)
        };
    }

    function selectOption(query, optionValueOrLabel) {
        const resolved = resolveTarget(query, true);
        if (!resolved.ok) return resolved;
        const refKey = query.ref || (typeof query.index === 'number' ? 'e' + query.index : null);
        let el = refKey ? refMap.get(String(refKey).toLowerCase())?.el : null;
        if (!el && (query.selector || query.text)) {
            el = findBySelectorAndText(query.selector, query.text, !!query.exact);
        }
        if (!el || el.localName !== 'select') {
            return { ok: false, reason: 'not_a_select' };
        }
        const target = String(optionValueOrLabel || '').trim().toLowerCase();
        let chosenIndex = -1;
        for (let i = 0; i < el.options.length; i++) {
            const opt = el.options[i];
            if ((opt.value || '').trim().toLowerCase() === target || (opt.text || '').trim().toLowerCase() === target) {
                chosenIndex = i;
                break;
            }
        }
        if (chosenIndex < 0) {
            for (let i = 0; i < el.options.length; i++) {
                const opt = el.options[i];
                if ((opt.text || '').trim().toLowerCase().includes(target)) {
                    chosenIndex = i;
                    break;
                }
            }
        }
        if (chosenIndex < 0) {
            return { ok: false, reason: 'option_not_found' };
        }
        el.selectedIndex = chosenIndex;
        el.dispatchEvent(new Event('input', { bubbles: true }));
        el.dispatchEvent(new Event('change', { bubbles: true }));
        return {
            ...resolved,
            ok: true,
            selectedValue: el.options[chosenIndex].value,
            selectedText: (el.options[chosenIndex].text || '').trim()
        };
    }

    function clearFocused() {
        const active = getDeepActiveElement();
        if (!active || isPasswordInput(active)) return { cleared: false, isContentEditable: false, prevLength: 0 };
        const ce = (active.getAttribute?.('contenteditable') || '').toLowerCase();
        if (active.isContentEditable || ce === 'true' || ce === 'plaintext-only') {
            // Select all contents inside the editable element without stomping textContent directly,
            // then let genuine CDP Backspace / ArrowRight+Backspace clear it safely across all OSes.
            const prevText = String(active.textContent || '');
            selectFocusedAll();
            return { cleared: false, isContentEditable: true, prevLength: prevText.length };
        }
        if (active.localName === 'input' || active.localName === 'textarea') {
            const prevLen = String(active.value || '').length;
            const proto = active.localName === 'textarea' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
            const setter = Object.getOwnPropertyDescriptor(proto, 'value')?.set;
            if (setter) setter.call(active, '');
            else active.value = '';
            active.dispatchEvent(new Event('input', { bubbles: true }));
            active.dispatchEvent(new Event('change', { bubbles: true }));
            return { cleared: true, isContentEditable: false, prevLength: prevLen };
        }
        return { cleared: false, isContentEditable: false, prevLength: 0 };
    }

    function selectFocusedAll() {
        const active = getDeepActiveElement();
        if (!active || isPasswordInput(active)) return false;
        const ce = (active.getAttribute?.('contenteditable') || '').toLowerCase();
        if (active.isContentEditable || ce === 'true' || ce === 'plaintext-only') {
            try {
                const range = document.createRange();
                range.selectNodeContents(active);
                const sel = window.getSelection();
                sel?.removeAllRanges();
                sel?.addRange(range);
                return true;
            } catch {
                return false;
            }
        }
        let selected = false;
        if (typeof active.select === 'function') {
            try {
                active.select();
                selected = true;
            } catch {
                // input[type=number] may ignore or throw on select() in some builds
            }
        }
        try {
            if (document.execCommand) {
                document.execCommand('selectAll', false, null);
                selected = true;
            }
        } catch {
            // ignore
        }
        return selected;
    }

    function focusedTextValue() {
        const active = getDeepActiveElement();
        if (!active || isPasswordInput(active)) return { ok: false, isInput: false, inputType: '', value: '' };
        if (active.localName === 'input' || active.localName === 'textarea') {
            const inputType = active.localName === 'input' ? String(active.type || 'text').toLowerCase() : 'textarea';
            return { ok: true, isInput: true, inputType, value: String(active.value || '') };
        }
        return { ok: true, isInput: false, inputType: active.localName || '', value: String(active.textContent || '') };
    }

    function setFocusedValueAtomic(nextText) {
        const active = getDeepActiveElement();
        if (!active || isPasswordInput(active)) return { ok: false, value: '' };
        if (active.localName !== 'input' && active.localName !== 'textarea')
            return { ok: false, value: String(active.textContent || '') };
        const proto = active.localName === 'textarea' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
        const setter = Object.getOwnPropertyDescriptor(proto, 'value')?.set;
        const str = String(nextText ?? '');
        if (setter) setter.call(active, str);
        else active.value = str;
        active.dispatchEvent(new Event('input', { bubbles: true }));
        active.dispatchEvent(new Event('change', { bubbles: true }));
        return { ok: true, value: String(active.value || '') };
    }

    function extract(kind, selector, maxChars) {
        const limit = Math.min(MAX_EXTRACT_CHARS, Math.max(500, Number(maxChars) || 6000));
        const allRoots = [];
        collectRoots(document, { x: 0, y: 0 }, allRoots);

        let searchRoots = [];
        let primaryEl = null;
        if (selector) {
            for (const { root, frameOffset } of allRoots) {
                try {
                    const matched = root.querySelector(selector);
                    if (matched) {
                        searchRoots.push({ root: matched, frameOffset });
                        primaryEl ??= matched;
                    }
                } catch {
                    return { ok: false, reason: 'invalid_selector', content: '' };
                }
            }
            if (searchRoots.length === 0) return { ok: false, reason: 'selector_not_found', content: '' };
        } else {
            for (const { root, frameOffset } of allRoots) {
                const container = root instanceof Document ? (root.querySelector('main') || root.body) : root;
                if (container) {
                    searchRoots.push({ root: container, frameOffset });
                    primaryEl ??= (container instanceof Element ? container : null);
                }
            }
        }
        if (searchRoots.length === 0) return { ok: false, reason: 'empty_document', content: '' };

        const rect = primaryEl ? primaryEl.getBoundingClientRect() : { left: 0, top: 0, right: 0, bottom: 0, width: 0, height: 0 };
        const highlight = rect.width > 0 && rect.height > 0 ? {
            left: Math.max(0, rect.left),
            top: Math.max(0, rect.top),
            width: Math.max(1, Math.min(innerWidth, rect.right) - Math.max(0, rect.left)),
            height: Math.max(1, Math.min(innerHeight, rect.bottom) - Math.max(0, rect.top)),
            viewportWidth: innerWidth,
            viewportHeight: innerHeight
        } : null;

        const mode = String(kind || 'text').toLowerCase();
        const out = [];
        let len = 0;

        function append(line) {
            const clean = String(line || '').trim().replace(/\s+/g, ' ');
            if (!clean) return true;
            if (len + clean.length + 1 > limit) {
                const remain = limit - len;
                if (remain > 40) out.push(clean.slice(0, remain - 3) + '...');
                len = limit;
                return false;
            }
            out.push(clean);
            len += clean.length + 1;
            return true;
        }

        if (mode === 'table') {
            let rowCount = 0;
            outerTable: for (const { root } of searchRoots) {
                const rows = root.querySelectorAll('tr,[role=row]');
                for (const row of rows) {
                    const style = getComputedStyle(row);
                    if (style.display === 'none' || style.visibility === 'hidden') continue;
                    const cellNodes = row.querySelectorAll(':scope > th, :scope > td, [role=cell], [role=columnheader], [role=gridcell]');
                    const cells = [];
                    for (const c of cellNodes) {
                        const t = (c.innerText || c.textContent || '').trim().replace(/\s+/g, ' ');
                        if (t) cells.push(t);
                    }
                    if (cells.length === 0) {
                        const fallback = (row.innerText || row.textContent || '').trim().replace(/\s+/g, ' ');
                        if (fallback) cells.push(fallback);
                    }
                    if (cells.length > 0) {
                        rowCount++;
                        if (!append(cells.join(' | '))) break outerTable;
                    }
                }
            }
            return { ok: true, kind: 'table', count: rowCount, truncated: len >= limit, content: out.join('\n'), highlight };
        }

        if (mode === 'list') {
            let count = 0;
            outerList: for (const { root } of searchRoots) {
                const items = root.querySelectorAll('li,[role=listitem],[role=option],article');
                for (const item of items) {
                    const style = getComputedStyle(item);
                    if (style.display === 'none' || style.visibility === 'hidden') continue;
                    const t = (item.innerText || item.textContent || '').trim().replace(/\s+/g, ' ');
                    if (!t) continue;
                    count++;
                    if (!append('- ' + t)) break outerList;
                }
            }
            return { ok: true, kind: 'list', count, truncated: len >= limit, content: out.join('\n'), highlight };
        }

        if (mode === 'links') {
            let count = 0;
            const seen = new Set();
            outerLinks: for (const { root } of searchRoots) {
                const links = root.querySelectorAll('a[href]');
                for (const a of links) {
                    const style = getComputedStyle(a);
                    if (style.display === 'none' || style.visibility === 'hidden') continue;
                    const href = a.href || a.getAttribute('href') || '';
                    if (!href || href.startsWith('javascript:')) continue;
                    const label = (a.innerText || a.getAttribute('aria-label') || a.title || '').trim().replace(/\s+/g, ' ');
                    const key = label + '|' + href;
                    if (seen.has(key)) continue;
                    seen.add(key);
                    count++;
                    if (!append(`${label || '(link)'} -> ${href}`)) break outerLinks;
                }
            }
            return { ok: true, kind: 'links', count, truncated: len >= limit, content: out.join('\n'), highlight };
        }

        // Default: full cleaned text across document + open shadow roots + same-origin iframes
        outerText: for (const { root } of searchRoots) {
            const raw = (root.innerText || root.textContent || '').replace(/\r\n/g, '\n');
            for (const line of raw.split('\n')) {
                if (!append(line)) break outerText;
            }
        }
        return { ok: true, kind: 'text', count: out.length, truncated: len >= limit, content: out.join('\n'), highlight };
    }

    function checkCondition(selector, text) {
        const needle = (text || '').trim().toLowerCase();
        const allRoots = [];
        collectRoots(document, { x: 0, y: 0 }, allRoots);
        if (selector) {
            let visibleCount = 0;
            for (const { root } of allRoots) {
                let nodes = [];
                try {
                    nodes = Array.from(root.querySelectorAll(selector));
                } catch {
                    return { matched: false, reason: 'invalid_selector' };
                }
                for (const n of nodes) {
                    const style = getComputedStyle(n);
                    const r = n.getBoundingClientRect();
                    if (style.display === 'none' || style.visibility === 'hidden' || r.width <= 0 || r.height <= 0) continue;
                    visibleCount++;
                    if (!needle || (n.innerText || n.textContent || '').toLowerCase().includes(needle)) {
                        return { matched: true, count: visibleCount };
                    }
                }
            }
            return { matched: false, count: visibleCount };
        }
        if (needle) {
            for (const { root } of allRoots) {
                const container = root instanceof Document ? root.body : root;
                const bodyText = (container?.innerText || container?.textContent || '').toLowerCase();
                if (bodyText.includes(needle)) return { matched: true, count: 1 };
            }
            return { matched: false, count: 0 };
        }
        return { matched: document.readyState === 'complete', count: 1 };
    }

    function hasEditableFocus() {
        const active = getDeepActiveElement();
        return isEditableElement(active);
    }

    function focusedTextLength() {
        const active = getDeepActiveElement();
        if (!active || isPasswordInput(active)) return 0;
        if (active.localName === 'input' || active.localName === 'textarea')
            return String(active.value || '').length;
        return String(active.textContent || '').length;
    }

    function getDeepActiveElement() {
        let active = document.activeElement;
        let guard = 0;
        while (active && guard++ < 12) {
            if (active.shadowRoot?.activeElement) {
                active = active.shadowRoot.activeElement;
                continue;
            }
            if (active.localName === 'iframe') {
                try {
                    if (active.contentDocument?.activeElement) {
                        active = active.contentDocument.activeElement;
                        continue;
                    }
                } catch {
                    break;
                }
            }
            break;
        }
        return active;
    }

    function simpleHash(str) {
        let h = 2166136261 >>> 0;
        const step = str.length > 4000 ? Math.ceil(str.length / 4000) : 1;
        for (let i = 0; i < str.length; i += step) {
            h ^= str.charCodeAt(i);
            h = Math.imul(h, 16777619) >>> 0;
        }
        return h.toString(36);
    }

    function computeInnerScrollHash() {
        const parts = [];
        const allRoots = [];
        collectRoots(document, { x: 0, y: 0 }, allRoots);
        let found = 0;
        outer: for (const { root } of allRoots) {
            const nodes = root.querySelectorAll('div,main,section,aside,ul,ol,table,tbody,article,[role="listbox"],[role="grid"]');
            let checked = 0;
            for (const el of nodes) {
                if (++checked > 600) break;
                const sh = el.scrollHeight || 0;
                const ch = el.clientHeight || 0;
                const sw = el.scrollWidth || 0;
                const cw = el.clientWidth || 0;
                if (sh <= ch + 4 && sw <= cw + 4) continue;
                const st = Math.round(el.scrollTop || 0);
                const sl = Math.round(el.scrollLeft || 0);
                if (st === 0 && sl === 0) continue;
                parts.push(`${el.localName}#${el.id || ''}:${st},${sl}`);
                if (++found >= 32) break outer;
            }
        }
        return parts.length > 0 ? simpleHash(parts.join('|')) : '0';
    }

    function fingerprint() {
        let active = document.activeElement;
        let guard = 0;
        while (active && guard++ < 8) {
            if (active.shadowRoot?.activeElement) { active = active.shadowRoot.activeElement; continue; }
            break;
        }
        const activeSig = active
            ? `${active.localName || ''}#${active.id || ''}[${active.getAttribute?.('name') || ''}]:${isPasswordInput(active) ? '***' : String(active.value || '').slice(0, 32)}`
            : '';
        // Hash full document text via O(4000) strided FNV-1a (no 12k cutoff) PLUS visible viewport text across Shadow DOM & iframes.
        const bodyText = document.body?.innerText || '';
        const visibleText = collectVisibleText();
        const innerScrollHash = computeInnerScrollHash();
        const modals = document.querySelectorAll('dialog[open],[role="dialog"],[aria-modal="true"],.modal.show,.modal.open').length;
        const inputs = document.querySelectorAll('input:not([type=hidden]):not([type=password]),textarea,select');
        let inputVals = '';
        let count = 0;
        for (const inp of inputs) {
            if (++count > 40) break;
            inputVals += `${inp.localName}:${inp.checked ? '1' : '0'}:${String(inp.value || '').slice(0, 24)}|`;
        }
        const controlCount = document.querySelectorAll(INTERACTIVE_SELECTOR).length;
        const gate = detectBlockingGate();
        return {
            url: location.href,
            docToken,
            title: document.title || '',
            activeSig,
            scrollX: Math.round(scrollX || 0),
            scrollY: Math.round(scrollY || 0),
            innerScrollHash,
            modalCount: modals,
            controlCount,
            textLen: bodyText.length,
            textHash: simpleHash(bodyText),
            visibleTextHash: simpleHash(visibleText),
            inputHash: simpleHash(inputVals),
            hasBlockingGate: !!gate,
            blockingGateDismissible: !!(gate && gate.hasCloseButton),
            blockingGateKind: gate ? gate.kind : '',
            blockingGateSummary: gate ? gate.summary : ''
        };
    }

    function inspectPoint(x, y) {
        const hit = deepElementFromPoint(document, x, y);
        if (!hit || !(hit instanceof Element)) {
            return { hitTag: '', hitRole: '', hitLabel: '', isInteractive: false, isMedia: false, nearestRef: '', nearestLabel: '' };
        }
        const hitTag = hit.localName || '';
        const isCanvas = hitTag === 'canvas';
        const isMedia = !isCanvas && isNonInteractiveMediaTag(hitTag);
        const hitLabel = (hit.getAttribute('alt') || hit.getAttribute('aria-label') || hit.innerText || hit.textContent || '')
            .trim().replace(/\s+/g, ' ').slice(0, 80);

        // Walk up ancestors to see if this point is inside an interactive control or registered [eN] ref
        let interactive = isCanvas;
        let interactiveTag = isCanvas ? 'canvas' : '';
        let matchedRef = '';
        let cur = hit;
        let guard = 0;
        while (cur && guard++ < 8) {
            for (const [ref, entry] of refMap.entries()) {
                if (entry.el === cur) {
                    matchedRef = ref;
                    interactive = true;
                    interactiveTag = cur.localName || '';
                    break;
                }
            }
            if (interactive) break;
            if (isSemanticInteractiveElement(cur) && !isNonInteractiveMediaTag(cur.localName)) {
                interactive = true;
                interactiveTag = cur.localName || '';
                break;
            }
            if (!isNonInteractiveMediaTag(cur.localName)) {
                const style = getComputedStyle(cur);
                const parent = cur.parentElement;
                if (style.cursor === 'pointer' && (!parent || getComputedStyle(parent).cursor !== 'pointer')) {
                    const txt = (cur.innerText || '').trim();
                    const rect = cur.getBoundingClientRect();
                    const isCompactIconBtn = txt.length === 0 && rect.width >= 12 && rect.height >= 12 && rect.width <= 56 && rect.height <= 56;
                    if ((txt.length > 0 && txt.length <= 120) || isCompactIconBtn) {
                        interactive = true;
                        interactiveTag = cur.localName || '';
                        break;
                    }
                }
            }
            cur = cur.parentElement || cur.getRootNode?.()?.host || null;
        }

        // If non-interactive, find nearest real interactive [eN] within 160px to guide the model
        let nearestRef = '';
        let nearestLabel = '';
        let nearestDist = 160;
        if (!interactive) {
            for (const [ref, entry] of refMap.entries()) {
                const el = entry.el;
                if (!el || !el.isConnected || isDisabledOrBlocked(el)) continue;
                const r = getTopViewportRect(el, entry.frameOffset);
                if (r.width <= 0 || r.height <= 0) continue;
                const cx = (r.left + r.right) / 2;
                const cy = (r.top + r.bottom) / 2;
                const dist = Math.hypot(cx - x, cy - y);
                if (dist < nearestDist) {
                    nearestDist = dist;
                    nearestRef = ref;
                    nearestLabel = `${entry.meta?.role || el.localName} ${entry.meta?.label || ''}`.trim().slice(0, 60);
                }
            }
        }

        return {
            hitTag,
            hitRole: computeRole(hit),
            hitLabel,
            isInteractive: interactive,
            isMedia,
            interactiveTag,
            matchedRef,
            nearestRef,
            nearestLabel
        };
    }

    function hits(index, x, y) {
        if (index === null || index === undefined) return true;
        const target = controls[index - 1];
        if (!target) return false;
        const hit = deepElementFromPoint(document, x, y);
        return belongsToElement(hit, target);
    }

    return {
        viewport,
        observe,
        resolveTarget,
        selectOption,
        clearFocused,
        selectFocusedAll,
        focusedTextValue,
        setFocusedValueAtomic,
        extract,
        checkCondition,
        hasEditableFocus,
        focusedTextLength,
        horizontalScrollWidth,
        findInnerScrollTarget,
        scrollContainerBy,
        fingerprint,
        inspectPoint,
        hits
    };
})();
