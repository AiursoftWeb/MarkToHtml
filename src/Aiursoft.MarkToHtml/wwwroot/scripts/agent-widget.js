(() => {
    'use strict';

    const STORAGE_KEY = 'marktohtml.floatingAssistant.v1';

    function resolveSameOriginUrl(rawUrl) {
        if (!rawUrl || typeof rawUrl !== 'string') return null;
        try {
            const parsed = new URL(rawUrl, window.location.origin);
            if (parsed.origin !== window.location.origin) return null;
            if (!['http:', 'https:'].includes(parsed.protocol)) return null;
            return parsed.href;
        } catch {
            return null;
        }
    }

    function sanitizeRenderedAssistantHtml(fragment) {
        for (const img of Array.from(fragment.querySelectorAll('img'))) {
            img.removeAttribute('srcset');
            img.removeAttribute('sizes');
            img.removeAttribute('ping');
            const safeSrc = resolveSameOriginUrl(img.getAttribute('src'));
            if (!safeSrc) {
                img.remove();
            } else {
                img.setAttribute('src', safeSrc);
                img.setAttribute('referrerpolicy', 'no-referrer');
                img.setAttribute('loading', 'lazy');
            }
        }

        for (const source of Array.from(fragment.querySelectorAll('source'))) {
            source.removeAttribute('srcset');
            const safeSrc = resolveSameOriginUrl(source.getAttribute('src'));
            if (!safeSrc) {
                source.remove();
            } else {
                source.setAttribute('src', safeSrc);
            }
        }

        for (const anchor of Array.from(fragment.querySelectorAll('a'))) {
            const rawHref = anchor.getAttribute('href');
            if (!rawHref) continue;
            try {
                const parsed = new URL(rawHref, window.location.origin);
                if (!['http:', 'https:'].includes(parsed.protocol)) {
                    anchor.removeAttribute('href');
                    anchor.removeAttribute('target');
                    anchor.removeAttribute('rel');
                    continue;
                }
                if (parsed.origin !== window.location.origin) {
                    anchor.setAttribute('href', parsed.href);
                    anchor.setAttribute('target', '_blank');
                    anchor.setAttribute('rel', 'noopener noreferrer nofollow');
                }
            } catch {
                anchor.removeAttribute('href');
                anchor.removeAttribute('target');
                anchor.removeAttribute('rel');
            }
        }
    }

    function renderMarkdownSafe(target, markdownText) {
        try {
            const renderFn = window.AiursoftMarkdownUi?.renderMarkdown;
            if (typeof renderFn !== 'function') throw new Error('Markdown renderer unavailable');
            const template = document.createElement('template');
            template.innerHTML = renderFn(markdownText || '');
            sanitizeRenderedAssistantHtml(template.content);
            target.style.whiteSpace = '';
            target.replaceChildren(template.content);
        } catch {
            target.style.whiteSpace = 'pre-wrap';
            target.textContent = markdownText || '';
        }
    }

    function upgradeInlineCitations(container, citations) {
        const verified = new Map();
        for (const citation of citations || []) {
            const href = resolveSameOriginUrl(citation?.Url);
            if (citation?.Label && href) {
                const rawLabel = citation.Label.replace(/^\[|\]$/g, '');
                const bracketed = `[${rawLabel}]`;
                verified.set(bracketed, {
                    href,
                    title: citation.Title || bracketed,
                    shortLabel: rawLabel,
                    accessLabel: citation.AccessLabel || ''
                });
            }
        }
        if (verified.size === 0) return;

        const walker = document.createTreeWalker(container, NodeFilter.SHOW_TEXT, {
            acceptNode(node) {
                const parent = node.parentElement;
                if (!parent) return NodeFilter.FILTER_REJECT;
                if (parent.closest('pre, code, a')) return NodeFilter.FILTER_REJECT;
                return /\[D\d+\]/.test(node.nodeValue || '')
                    ? NodeFilter.FILTER_ACCEPT
                    : NodeFilter.FILTER_SKIP;
            }
        });

        const textNodes = [];
        let current;
        while ((current = walker.nextNode())) {
            textNodes.push(current);
        }

        const tokenPattern = /(\[D\d+\])/g;
        for (const textNode of textNodes) {
            const parts = (textNode.nodeValue || '').split(tokenPattern);
            if (parts.length <= 1) continue;
            const fragment = document.createDocumentFragment();
            let replaced = false;
            for (const part of parts) {
                const entry = verified.get(part);
                if (entry) {
                    const badge = document.createElement('a');
                    badge.className = 'doc-inline-citation';
                    badge.href = entry.href;
                    badge.setAttribute('aria-label', entry.title);
                    badge.dataset.citationBadge = entry.shortLabel;
                    badge.dataset.citationTitle = entry.title;
                    if (entry.accessLabel) {
                        badge.dataset.citationAccess = entry.accessLabel;
                    }
                    try {
                        const parsed = new URL(entry.href);
                        badge.dataset.citationPath = parsed.searchParams.get('path') || decodeURIComponent(parsed.pathname);
                    } catch {
                        badge.dataset.citationPath = '';
                    }
                    badge.textContent = entry.shortLabel;
                    fragment.append(badge);
                    replaced = true;
                } else if (part) {
                    fragment.append(document.createTextNode(part));
                }
            }
            if (replaced && textNode.parentNode) {
                textNode.parentNode.replaceChild(fragment, textNode);
            }
        }
    }

    function initFloatingWidget(root) {
        const panel = document.getElementById('doc-assistant-panel');
        const backdrop = document.getElementById('doc-assistant-backdrop');
        const toggleBtn = document.getElementById('doc-assistant-toggle');
        const minimizeBtn = document.getElementById('doc-assistant-minimize');
        const expandBtn = document.getElementById('doc-assistant-expand');
        const resetBtn = document.getElementById('doc-assistant-new');
        const historyBtn = document.getElementById('doc-assistant-history-btn');
        const historyBadge = document.getElementById('doc-assistant-history-badge');
        const historyPopover = document.getElementById('doc-assistant-history-popover');
        const historyListEl = document.getElementById('doc-assistant-history-list');
        const historyEmptyEl = document.getElementById('doc-assistant-history-empty');
        const viewport = document.getElementById('doc-assistant-viewport');
        const welcome = document.getElementById('doc-assistant-welcome');
        const messagesEl = document.getElementById('doc-assistant-chat');
        const liveEl = document.getElementById('doc-assistant-live');
        const statusEl = document.getElementById('doc-assistant-status');
        const form = document.getElementById('doc-assistant-form');
        const input = document.getElementById('doc-assistant-input');
        const sendBtn = document.getElementById('doc-assistant-send');
        const stopBtn = document.getElementById('doc-assistant-cancel');

        if (!panel || !toggleBtn || !form || !input || !sendBtn || !stopBtn || !messagesEl || !liveEl || !viewport) {
            return;
        }

        const tokenInput = form.querySelector('input[name="__RequestVerificationToken"]');
        const csrfToken = tokenInput ? tokenInput.value : '';
        const headers = { 'Content-Type': 'application/json', RequestVerificationToken: csrfToken };

        const pageDocId = (root.dataset.currentDocId || '').trim();
        const pageCanEdit = root.dataset.canEdit === 'true';

        let editorBridge = window.__MarkToHtmlPendingEditorBridge || null;
        if (window.__MarkToHtmlPendingEditorBridge) {
            delete window.__MarkToHtmlPendingEditorBridge;
        }

        let conversationId = null;
        let isOpen = false;
        let isExpanded = false;
        let historyOpen = false;
        let recentConversations = [];
        let busy = false;
        let generation = 0;
        let version = -1;
        let timer = null;
        let delay = 550;
        let lastSubmittedPrompt = '';

        function loadSavedState() {
            try {
                const raw = window.sessionStorage.getItem(STORAGE_KEY);
                if (!raw) return { conversationId: null, isOpen: false, isExpanded: false, pageDocId: '' };
                const parsed = JSON.parse(raw);
                return {
                    conversationId: typeof parsed?.conversationId === 'string' && parsed.conversationId.length > 0
                        ? parsed.conversationId
                        : null,
                    isOpen: parsed?.isOpen === true,
                    isExpanded: parsed?.isExpanded === true,
                    pageDocId: typeof parsed?.pageDocId === 'string' ? parsed.pageDocId : ''
                };
            } catch {
                return { conversationId: null, isOpen: false, isExpanded: false, pageDocId: '' };
            }
        }

        function saveState() {
            try {
                window.sessionStorage.setItem(STORAGE_KEY, JSON.stringify({
                    conversationId,
                    isOpen,
                    isExpanded,
                    pageDocId
                }));
            } catch {
                // Ignore storage quota / privacy mode errors
            }
        }

        function getLiveEditorContent() {
            if (!pageCanEdit || !editorBridge || typeof editorBridge.getContent !== 'function') {
                return null;
            }
            if (editorBridge.documentId && pageDocId &&
                editorBridge.documentId.toLowerCase() !== pageDocId.toLowerCase()) {
                return null;
            }
            try {
                return editorBridge.getContent();
            } catch {
                return null;
            }
        }

        function applyEditorContent(content) {
            if (!pageCanEdit || !editorBridge || typeof editorBridge.applyContent !== 'function') {
                return false;
            }
            try {
                editorBridge.applyContent(content);
                return true;
            } catch (err) {
                console.error('Failed to apply AI edit to editor:', err);
                return false;
            }
        }

        function autoResizeTextarea() {
            if (!input.value) {
                input.style.height = '';
                input.style.overflowY = 'hidden';
            } else {
                input.style.height = 'auto';
                const nextHeight = Math.min(input.scrollHeight, 108);
                input.style.height = `${nextHeight}px`;
                input.style.overflowY = input.scrollHeight > 108 ? 'auto' : 'hidden';
            }
            updateSendDisabled();
        }

        function updateSendDisabled() {
            sendBtn.disabled = busy || input.value.trim().length === 0;
        }

        function setBusy(nextBusy) {
            busy = nextBusy;
            root.classList.toggle('is-busy', nextBusy);
            sendBtn.hidden = nextBusy;
            stopBtn.hidden = !nextBusy;
            stopBtn.disabled = !nextBusy;
            updateSendDisabled();
        }

        function createRetryIconSvg() {
            const ns = 'http://www.w3.org/2000/svg';
            const svg = document.createElementNS(ns, 'svg');
            svg.setAttribute('viewBox', '0 0 16 16');
            svg.setAttribute('fill', 'none');
            const path = document.createElementNS(ns, 'path');
            path.setAttribute('d', 'M13.2 8A5.2 5.2 0 1 1 11.7 4.3M13.2 2.8V5.6H10.4');
            path.setAttribute('stroke', 'currentColor');
            path.setAttribute('stroke-width', '1.5');
            path.setAttribute('stroke-linecap', 'round');
            path.setAttribute('stroke-linejoin', 'round');
            svg.append(path);
            return svg;
        }

        function createCopyIconSvg() {
            const ns = 'http://www.w3.org/2000/svg';
            const svg = document.createElementNS(ns, 'svg');
            svg.setAttribute('viewBox', '0 0 16 16');
            svg.setAttribute('fill', 'none');
            const rect = document.createElementNS(ns, 'rect');
            rect.setAttribute('x', '5.2');
            rect.setAttribute('y', '5.2');
            rect.setAttribute('width', '7.6');
            rect.setAttribute('height', '8.2');
            rect.setAttribute('rx', '1.5');
            rect.setAttribute('stroke', 'currentColor');
            rect.setAttribute('stroke-width', '1.4');
            const back = document.createElementNS(ns, 'path');
            back.setAttribute('d', 'M3.2 10.6V3.7C3.2 2.9 3.9 2.2 4.7 2.2H10.6');
            back.setAttribute('stroke', 'currentColor');
            back.setAttribute('stroke-width', '1.4');
            back.setAttribute('stroke-linecap', 'round');
            svg.append(rect, back);
            return svg;
        }

        function createDownArrowIconSvg() {
            const ns = 'http://www.w3.org/2000/svg';
            const svg = document.createElementNS(ns, 'svg');
            svg.setAttribute('viewBox', '0 0 16 16');
            svg.setAttribute('fill', 'none');
            const path = document.createElementNS(ns, 'path');
            path.setAttribute('d', 'M8 3.2V12.2M4.3 8.8L8 12.5L11.7 8.8');
            path.setAttribute('stroke', 'currentColor');
            path.setAttribute('stroke-width', '1.6');
            path.setAttribute('stroke-linecap', 'round');
            path.setAttribute('stroke-linejoin', 'round');
            svg.append(path);
            return svg;
        }

        const scrollBottomBtn = document.createElement('button');
        scrollBottomBtn.type = 'button';
        scrollBottomBtn.className = 'doc-scroll-bottom-btn';
        scrollBottomBtn.hidden = true;
        scrollBottomBtn.setAttribute('aria-label', 'Scroll to bottom');
        scrollBottomBtn.append(createDownArrowIconSvg());
        scrollBottomBtn.addEventListener('click', () => {
            viewport.scrollTo({ top: viewport.scrollHeight, behavior: 'smooth' });
            scrollBottomBtn.hidden = true;
        });
        viewport.insertAdjacentElement('afterend', scrollBottomBtn);

        function isNearBottom() {
            return viewport.scrollHeight - viewport.scrollTop - viewport.clientHeight < 88;
        }

        function syncScrollBottomBtn() {
            const dist = viewport.scrollHeight - viewport.scrollTop - viewport.clientHeight;
            scrollBottomBtn.hidden = dist <= 120;
        }

        viewport.addEventListener('scroll', syncScrollBottomBtn, { passive: true });

        const citationPopover = document.createElement('div');
        citationPopover.className = 'doc-citation-popover';
        citationPopover.setAttribute('role', 'tooltip');
        citationPopover.hidden = true;
        root.append(citationPopover);

        let activeCitationTarget = null;
        function hideCitationPopover() {
            activeCitationTarget = null;
            citationPopover.hidden = true;
            citationPopover.replaceChildren();
        }

        function showCitationPopover(anchor) {
            const title = anchor.dataset.citationTitle || '';
            if (!title) return;
            activeCitationTarget = anchor;

            const topRow = document.createElement('div');
            topRow.className = 'doc-citation-popover-top';
            const badgePill = document.createElement('span');
            badgePill.className = 'doc-citation-popover-badge';
            badgePill.textContent = anchor.dataset.citationBadge || '';
            topRow.append(badgePill);

            if (anchor.dataset.citationAccess) {
                const accessPill = document.createElement('span');
                accessPill.className = 'doc-citation-popover-access';
                accessPill.textContent = anchor.dataset.citationAccess;
                topRow.append(accessPill);
            }

            const titleEl = document.createElement('div');
            titleEl.className = 'doc-citation-popover-title';
            titleEl.textContent = title;

            citationPopover.replaceChildren(topRow, titleEl);

            const pathText = anchor.dataset.citationPath || '';
            if (pathText) {
                const pathEl = document.createElement('div');
                pathEl.className = 'doc-citation-popover-path';
                pathEl.textContent = pathText;
                citationPopover.append(pathEl);
            }

            citationPopover.style.visibility = 'hidden';
            citationPopover.hidden = false;
            const rect = anchor.getBoundingClientRect();
            const popRect = citationPopover.getBoundingClientRect();
            const gap = 8;
            let top = rect.top - popRect.height - gap;
            if (top < 12) {
                top = rect.bottom + gap;
            }
            const rawLeft = rect.left + (rect.width / 2) - (popRect.width / 2);
            const left = Math.max(12, Math.min(rawLeft, window.innerWidth - popRect.width - 12));
            citationPopover.style.top = `${Math.round(top)}px`;
            citationPopover.style.left = `${Math.round(left)}px`;
            citationPopover.style.visibility = '';
        }

        messagesEl.addEventListener('mouseover', event => {
            const target = event.target instanceof Element ? event.target.closest('.doc-inline-citation') : null;
            if (target && target !== activeCitationTarget) {
                showCitationPopover(target);
            }
        });

        messagesEl.addEventListener('mouseout', event => {
            if (!activeCitationTarget) return;
            const related = event.relatedTarget instanceof Element ? event.relatedTarget.closest('.doc-inline-citation') : null;
            if (related !== activeCitationTarget) {
                hideCitationPopover();
            }
        });

        messagesEl.addEventListener('focusin', event => {
            const target = event.target instanceof Element ? event.target.closest('.doc-inline-citation') : null;
            if (target) showCitationPopover(target);
        });

        messagesEl.addEventListener('focusout', event => {
            if (activeCitationTarget && event.target === activeCitationTarget) {
                hideCitationPopover();
            }
        });

        viewport.addEventListener('scroll', hideCitationPopover, { passive: true });
        window.addEventListener('resize', hideCitationPopover, { passive: true });

        function setStatusBanner(message, isSuccess = false, showRetry = false) {
            if (!statusEl) return;
            statusEl.classList.toggle('is-success', isSuccess);
            statusEl.replaceChildren();
            if (!message) {
                statusEl.hidden = true;
                return;
            }
            const textSpan = document.createElement('span');
            textSpan.className = 'doc-assistant-status-text';
            textSpan.textContent = message;
            statusEl.append(textSpan);
            if (showRetry && lastSubmittedPrompt && !busy) {
                const retryBtn = document.createElement('button');
                retryBtn.type = 'button';
                retryBtn.className = 'doc-assistant-retry-btn';
                retryBtn.setAttribute('aria-label', 'Retry');
                retryBtn.title = 'Retry';
                retryBtn.append(createRetryIconSvg());
                retryBtn.addEventListener('click', () => {
                    const prompt = lastSubmittedPrompt;
                    if (!prompt || busy) return;
                    void sendMessageText(prompt);
                });
                statusEl.append(retryBtn);
            }
            statusEl.hidden = false;
        }

        function scrollToBottom(force = false) {
            window.requestAnimationFrame(() => {
                if (force || isNearBottom()) {
                    viewport.scrollTop = viewport.scrollHeight;
                }
                syncScrollBottomBtn();
            });
        }

        function setOpen(nextOpen, skipAnimate = false) {
            if (skipAnimate) {
                root.classList.add('no-animate');
            }
            isOpen = nextOpen;
            root.classList.toggle('is-open', nextOpen);
            if (nextOpen) {
                root.classList.remove('has-unread');
            } else {
                setHistoryOpen(false);
            }
            panel.setAttribute('aria-hidden', (!nextOpen).toString());
            toggleBtn.setAttribute('aria-expanded', nextOpen.toString());
            saveState();
            if (skipAnimate) {
                window.requestAnimationFrame(() => root.classList.remove('no-animate'));
            }
            if (nextOpen) {
                window.setTimeout(() => {
                    input.focus();
                    scrollToBottom(true);
                }, 140);
            }
        }

        function setExpanded(nextExpanded) {
            isExpanded = nextExpanded;
            root.classList.toggle('is-expanded', nextExpanded);
            if (expandBtn) {
                expandBtn.classList.toggle('is-active', nextExpanded);
                expandBtn.setAttribute('aria-pressed', nextExpanded.toString());
            }
            saveState();
        }

        function setHistoryOpen(nextOpen) {
            historyOpen = nextOpen;
            if (historyPopover) historyPopover.hidden = !nextOpen;
            if (historyBtn) {
                historyBtn.classList.toggle('is-active', nextOpen);
                historyBtn.setAttribute('aria-expanded', nextOpen.toString());
            }
            if (nextOpen) {
                void refreshConversations();
            }
        }

        function updateHistoryBadge() {
            if (!historyBadge) return;
            const count = recentConversations.length;
            const shouldShow = count > 1 || (count === 1 && !conversationId);
            historyBadge.hidden = !shouldShow;
            if (shouldShow) {
                historyBadge.textContent = count > 9 ? '9+' : String(count);
            }
        }

        function renderHistoryList() {
            if (!historyListEl || !historyEmptyEl) return;
            historyListEl.replaceChildren();
            historyEmptyEl.hidden = recentConversations.length > 0;
            updateHistoryBadge();

            for (const item of recentConversations) {
                const row = document.createElement('div');
                row.className = 'doc-assistant-history-item';
                if (item.ConversationId === conversationId) {
                    row.classList.add('is-current');
                }

                const selectBtn = document.createElement('button');
                selectBtn.type = 'button';
                selectBtn.className = 'doc-assistant-history-select';

                const titleEl = document.createElement('span');
                titleEl.className = 'doc-assistant-history-title';
                titleEl.textContent = item.Title || item.DocumentTitle || form.dataset.modeWorkspace;

                const metaEl = document.createElement('span');
                metaEl.className = 'doc-assistant-history-meta';

                if (item.ConversationId === conversationId) {
                    const pill = document.createElement('span');
                    pill.className = 'doc-assistant-history-pill';
                    pill.textContent = form.dataset.historyCurrent;
                    metaEl.append(pill);
                } else if (item.State === 'Thinking') {
                    const pill = document.createElement('span');
                    pill.className = 'doc-assistant-history-pill';
                    pill.textContent = form.dataset.historyThinking;
                    metaEl.append(pill);
                } else if (item.State === 'AwaitingApproval') {
                    const pill = document.createElement('span');
                    pill.className = 'doc-assistant-history-pill';
                    pill.textContent = form.dataset.historyApproval;
                    metaEl.append(pill);
                }

                const turns = document.createElement('span');
                turns.textContent = `${item.TurnCount || 0} ${form.dataset.turnsLabel}`;
                metaEl.append(turns);

                if (item.DocumentTitle) {
                    const docSpan = document.createElement('span');
                    docSpan.textContent = `· ${item.DocumentTitle}`;
                    metaEl.append(docSpan);
                }

                selectBtn.append(titleEl, metaEl);
                selectBtn.addEventListener('click', () => {
                    void switchConversation(item.ConversationId);
                });

                const delBtn = document.createElement('button');
                delBtn.type = 'button';
                delBtn.className = 'doc-assistant-history-delete';
                delBtn.title = form.dataset.historyDelete;
                delBtn.setAttribute('aria-label', form.dataset.historyDelete);
                delBtn.innerHTML = '<svg viewBox="0 0 16 16" fill="none" aria-hidden="true"><path d="M4 4L12 12M12 4L4 12" stroke="currentColor" stroke-width="1.8" stroke-linecap="round"/></svg>';
                delBtn.addEventListener('click', (e) => {
                    e.stopPropagation();
                    void deleteConversation(item.ConversationId);
                });

                row.append(selectBtn, delBtn);
                historyListEl.append(row);
            }
        }

        async function refreshConversations() {
            try {
                const res = await window.fetch(form.dataset.conversations, { cache: 'no-store' });
                if (!res.ok || res.redirected) return;
                const data = await res.json();
                if (Array.isArray(data)) {
                    recentConversations = data;
                    renderHistoryList();
                }
            } catch {
                // Ignore transient errors
            }
        }

        async function deleteConversation(targetId) {
            try {
                await window.fetch(`${form.dataset.delete}?conversationId=${encodeURIComponent(targetId)}`, {
                    method: 'POST',
                    headers
                });
                if (conversationId === targetId) {
                    resetConversationState();
                }
                await refreshConversations();
            } catch {
                setStatusBanner(form.dataset.error);
            }
        }

        async function switchConversation(targetId) {
            setHistoryOpen(false);
            if (!targetId) return;
            closeStream();
            clearStreamingBubble();
            window.clearTimeout(timer);
            generation++;
            conversationId = targetId;
            version = -1;
            messagesEl.replaceChildren();
            liveEl.hidden = true;
            setStatusBanner('');
            saveState();
            const currentGeneration = generation;
            await poll(currentGeneration);
        }

        function resetConversationState() {
            closeStream();
            clearStreamingBubble();
            window.clearTimeout(timer);
            generation++;
            conversationId = null;
            version = -1;
            lastSubmittedPrompt = '';
            setBusy(false);
            messagesEl.replaceChildren();
            liveEl.hidden = true;
            if (welcome) welcome.hidden = false;
            setStatusBanner('');
            saveState();
            renderHistoryList();
        }

        function createCheckIconSvg() {
            const ns = 'http://www.w3.org/2000/svg';
            const svg = document.createElementNS(ns, 'svg');
            svg.setAttribute('viewBox', '0 0 16 16');
            svg.setAttribute('fill', 'none');
            const path = document.createElementNS(ns, 'path');
            path.setAttribute('d', 'M3.5 8.4L6.6 11.4L12.5 4.8');
            path.setAttribute('stroke', 'currentColor');
            path.setAttribute('stroke-width', '1.8');
            path.setAttribute('stroke-linecap', 'round');
            path.setAttribute('stroke-linejoin', 'round');
            svg.append(path);
            return svg;
        }

        function createWarnIconSvg() {
            const ns = 'http://www.w3.org/2000/svg';
            const svg = document.createElementNS(ns, 'svg');
            svg.setAttribute('viewBox', '0 0 16 16');
            svg.setAttribute('fill', 'none');
            const line = document.createElementNS(ns, 'path');
            line.setAttribute('d', 'M8 4.4V8.8');
            line.setAttribute('stroke', 'currentColor');
            line.setAttribute('stroke-width', '1.8');
            line.setAttribute('stroke-linecap', 'round');
            const dot = document.createElementNS(ns, 'circle');
            dot.setAttribute('cx', '8');
            dot.setAttribute('cy', '11.4');
            dot.setAttribute('r', '1');
            dot.setAttribute('fill', 'currentColor');
            svg.append(line, dot);
            return svg;
        }

        function renderDocTimelineList(events, activeTrailingText = null) {
            const list = document.createElement('ol');
            list.className = 'doc-timeline';

            for (const ev of events || []) {
                const isWarn = (typeof ev.ResultCount === 'number' && ev.ResultCount === 0) || ev.Status === 'Failed';
                const li = document.createElement('li');
                li.className = `doc-timeline-step ${isWarn ? 'is-warn' : 'is-done'}`;

                const dot = document.createElement('span');
                dot.className = 'doc-timeline-dot';
                dot.append(isWarn ? createWarnIconSvg() : createCheckIconSvg());

                const text = document.createElement('span');
                text.className = 'doc-timeline-text';
                const baseLabel = ev.Label || (ev.ToolName || '').replace(/_/g, ' ');
                text.textContent = ev.Query ? `${baseLabel}: “${ev.Query}”` : baseLabel;

                li.append(dot, text);

                if (typeof ev.ResultCount === 'number') {
                    const meta = document.createElement('span');
                    meta.className = 'doc-timeline-meta';
                    meta.textContent = ev.ResultCount === 0
                        ? (form.dataset.trailNoMatch || '0')
                        : String(ev.ResultCount);
                    li.append(meta);
                }

                list.append(li);
            }

            if (activeTrailingText) {
                const li = document.createElement('li');
                li.className = 'doc-timeline-step is-active';
                const dot = document.createElement('span');
                dot.className = 'doc-timeline-dot';
                const spinner = document.createElement('span');
                spinner.className = 'doc-timeline-spinner';
                dot.append(spinner);
                const text = document.createElement('span');
                text.className = 'doc-timeline-text';
                text.textContent = activeTrailingText;
                li.append(dot, text);
                list.append(li);
            }

            return list;
        }

        function createTrailElement(events) {
            if (!events || events.length === 0) return null;
            const details = document.createElement('details');
            details.className = 'doc-trail-details';

            const summary = document.createElement('summary');
            summary.className = 'doc-trail-summary';
            const summaryLabel = document.createElement('span');
            summaryLabel.textContent = `${form.dataset.trailReviewed} (${events.length})`;
            const ns = 'http://www.w3.org/2000/svg';
            const chevron = document.createElementNS(ns, 'svg');
            chevron.setAttribute('viewBox', '0 0 16 16');
            chevron.setAttribute('fill', 'none');
            chevron.setAttribute('class', 'doc-trail-chevron');
            const chevPath = document.createElementNS(ns, 'path');
            chevPath.setAttribute('d', 'M4.5 6.2L8 9.7L11.5 6.2');
            chevPath.setAttribute('stroke', 'currentColor');
            chevPath.setAttribute('stroke-width', '1.5');
            chevPath.setAttribute('stroke-linecap', 'round');
            chevPath.setAttribute('stroke-linejoin', 'round');
            chevron.append(chevPath);
            summary.append(summaryLabel, chevron);
            details.append(summary);

            const body = document.createElement('div');
            body.className = 'doc-trail-list';
            body.append(renderDocTimelineList(events));
            details.append(body);
            return details;
        }

        function createSourcesFooter(citations) {
            const valid = (citations || []).filter(c => c && c.Label && resolveSameOriginUrl(c.Url));
            if (valid.length === 0) return null;

            const footer = document.createElement('div');
            footer.className = 'doc-assistant-sources';
            footer.setAttribute('aria-label', form.dataset.sourcesLabel);

            for (const c of valid) {
                const href = resolveSameOriginUrl(c.Url);
                if (!href) continue;
                const chip = document.createElement('a');
                chip.className = 'doc-source-chip';
                chip.href = href;
                chip.title = c.AccessLabel ? `${c.Title} (${c.AccessLabel})` : c.Title;

                const badge = document.createElement('span');
                badge.className = 'doc-source-badge';
                badge.textContent = `[${c.Label.replace(/^\[|\]$/g, '')}]`;

                const title = document.createElement('span');
                title.className = 'doc-source-title';
                title.textContent = c.Title || c.Label;

                chip.append(badge, title);
                footer.append(chip);
            }
            return footer;
        }

        function createAdviceCard(advice) {
            const card = document.createElement('div');
            card.className = 'doc-advice-card';
            card.dataset.adviceId = advice.AdviceId;

            const header = document.createElement('div');
            header.className = 'doc-advice-header';

            const title = document.createElement('span');
            title.className = 'doc-advice-title';
            title.textContent = form.dataset.adviceTitle || advice.ToolDisplayName;

            const statusPill = document.createElement('span');
            statusPill.className = 'doc-advice-status-pill';
            statusPill.textContent = form.dataset.adviceStatusPending;

            header.append(title, statusPill);
            card.append(header);

            if (advice.DiffHunks && advice.DiffHunks.length > 0) {
                const diffBox = document.createElement('div');
                diffBox.className = 'doc-advice-diff';

                for (const hunk of advice.DiffHunks) {
                    const hunkHeader = document.createElement('div');
                    hunkHeader.className = 'doc-diff-hunk-header';
                    hunkHeader.textContent = `@@ -${hunk.OldStart},${hunk.OldLines} +${hunk.NewStart},${hunk.NewLines} @@`;
                    diffBox.append(hunkHeader);

                    for (const line of hunk.Lines || []) {
                        const lineEl = document.createElement('div');
                        const prefix = line[0];
                        lineEl.className = 'doc-diff-line ' + (
                            prefix === '+' ? 'doc-diff-add' :
                            prefix === '-' ? 'doc-diff-remove' : 'doc-diff-context'
                        );
                        lineEl.textContent = line;
                        diffBox.append(lineEl);
                    }
                }
                card.append(diffBox);
            } else if (advice.OldString || advice.NewString) {
                const diffBox = document.createElement('div');
                diffBox.className = 'doc-advice-diff';
                if (advice.OldString) {
                    const del = document.createElement('div');
                    del.className = 'doc-diff-line doc-diff-remove';
                    del.textContent = `- ${advice.OldString}`;
                    diffBox.append(del);
                }
                if (advice.NewString) {
                    const add = document.createElement('div');
                    add.className = 'doc-diff-line doc-diff-add';
                    add.textContent = `+ ${advice.NewString}`;
                    diffBox.append(add);
                }
                card.append(diffBox);
            }

            const actions = document.createElement('div');
            actions.className = 'doc-advice-actions';

            const approveBtn = document.createElement('button');
            approveBtn.type = 'button';
            approveBtn.className = 'doc-advice-btn doc-advice-btn-approve';
            approveBtn.textContent = form.dataset.adviceApprove;

            const rejectBtn = document.createElement('button');
            rejectBtn.type = 'button';
            rejectBtn.className = 'doc-advice-btn doc-advice-btn-reject';
            rejectBtn.textContent = form.dataset.adviceReject;

            approveBtn.addEventListener('click', async () => {
                approveBtn.disabled = true;
                rejectBtn.disabled = true;
                setStatusBanner(form.dataset.approving);
                await decideAdvice(advice.AdviceId, true, approveBtn, rejectBtn);
            });

            rejectBtn.addEventListener('click', async () => {
                approveBtn.disabled = true;
                rejectBtn.disabled = true;
                setStatusBanner(form.dataset.rejecting);
                await decideAdvice(advice.AdviceId, false, approveBtn, rejectBtn);
            });

            actions.append(approveBtn, rejectBtn);
            card.append(actions);
            return card;
        }

        async function decideAdvice(adviceId, approve, approveBtn, rejectBtn) {
            if (!conversationId) return;
            const currentGeneration = ++generation;
            try {
                const endpoint = approve ? form.dataset.approve : form.dataset.reject;
                const url = `${endpoint}?conversationId=${encodeURIComponent(conversationId)}&adviceId=${encodeURIComponent(adviceId)}`;
                const options = {
                    method: 'POST',
                    headers
                };
                if (approve) {
                    const liveContent = getLiveEditorContent();
                    options.body = JSON.stringify({
                        ConversationId: conversationId,
                        AdviceId: adviceId,
                        FullDocumentContent: liveContent
                    });
                }

                const response = await window.fetch(url, options);
                if (currentGeneration !== generation) return;
                if (!response.ok || response.redirected) {
                    throw new Error('decision failed');
                }
                setBusy(approve);
                delay = 400;
                await poll(currentGeneration);
            } catch {
                if (currentGeneration === generation) {
                    setStatusBanner(form.dataset.error);
                    approveBtn.disabled = false;
                    rejectBtn.disabled = false;
                }
            }
        }

        function renderLiveStage(state, activeEvents) {
            if (state !== 'Thinking') {
                liveEl.hidden = true;
                liveEl.replaceChildren();
                return;
            }

            liveEl.hidden = false;
            liveEl.replaceChildren();

            const header = document.createElement('div');
            header.className = 'doc-live-header';

            const iconWrap = document.createElement('div');
            iconWrap.className = 'doc-live-pulse-icon';
            iconWrap.innerHTML = '<svg viewBox="0 0 20 20" fill="none" aria-hidden="true"><circle cx="9" cy="9" r="5.5" stroke="currentColor" stroke-width="1.8"/><path d="M13.2 13.2L16.8 16.8" stroke="currentColor" stroke-width="1.8" stroke-linecap="round"/></svg>';

            const headline = document.createElement('span');
            headline.className = 'doc-live-headline';
            const events = activeEvents || [];
            const hasSearch = events.some(e => e.ToolName === 'SearchAccessibleDocuments' || e.ToolName === 'ListMyFoldersAndDocuments');
            const hasFoundDocs = events.some(e => (e.Citations || []).length > 0);
            if (hasFoundDocs) {
                headline.textContent = form.dataset.readingDocs;
            } else if (hasSearch) {
                headline.textContent = form.dataset.searching;
            } else if (pageDocId) {
                headline.textContent = form.dataset.thinkingContext;
            } else {
                headline.textContent = form.dataset.thinkingGeneral;
            }

            header.append(iconWrap, headline);
            liveEl.append(header);

            const progress = document.createElement('div');
            progress.className = 'doc-live-progress';
            liveEl.append(progress);

            if (events.length > 0) {
                const stream = document.createElement('div');
                stream.className = 'doc-live-stream';
                stream.append(renderDocTimelineList(events, headline.textContent));

                const seenDocs = new Set();
                const docsGrid = document.createElement('div');
                docsGrid.className = 'doc-live-docs-grid';
                for (const ev of events) {
                    for (const c of ev.Citations || []) {
                        if (!c?.DocumentId || seenDocs.has(c.DocumentId)) continue;
                        seenDocs.add(c.DocumentId);
                        const href = resolveSameOriginUrl(c.Url);
                        if (!href) continue;
                        const docCard = document.createElement('a');
                        docCard.className = 'doc-live-doc-card';
                        docCard.href = href;
                        docCard.textContent = `[${c.Label}] ${c.Title}`;
                        docsGrid.append(docCard);
                    }
                }
                if (docsGrid.childElementCount > 0) {
                    stream.append(docsGrid);
                }
                liveEl.append(stream);
            }
        }

        function renderConversation(stateData) {
            const messages = (stateData.Messages || []).filter(m =>
                !m.IsMeta && (m.Role === 'user' || (m.Role === 'assistant' && m.Content && m.Content.trim().length > 0))
            );
            const pendingAdvice = stateData.PendingAdvice || [];
            const allCitations = stateData.Citations || [];

            const hadStreamingEl = Boolean(streamingEl && streamingEl.parentNode === messagesEl);
            if (hadStreamingEl) {
                streamingEl.remove();
            }

            if (welcome) {
                welcome.hidden = messages.length > 0 || pendingAdvice.length > 0 || stateData.State === 'Thinking' || Boolean(streamingText);
            }

            messagesEl.replaceChildren();

            for (const msg of messages) {
                const row = document.createElement('div');
                row.className = msg.Role === 'user' ? 'doc-msg doc-msg-user' : 'doc-msg doc-msg-assistant';

                const bubble = document.createElement('div');
                bubble.className = 'doc-msg-bubble';

                if (msg.Role === 'assistant') {
                    const trail = createTrailElement(msg.ProcessEvents);
                    if (trail) bubble.append(trail);

                    const md = document.createElement('div');
                    md.className = 'doc-assistant-markdown';
                    renderMarkdownSafe(md, msg.Content || '');
                    const combinedCitations = (msg.Citations && msg.Citations.length > 0) ? msg.Citations : allCitations;
                    upgradeInlineCitations(md, combinedCitations);
                    bubble.append(md);

                    const sources = createSourcesFooter(msg.Citations);
                    if (sources) bubble.append(sources);

                    if (msg.Content && msg.Content.trim().length > 0) {
                        const actionsRow = document.createElement('div');
                        actionsRow.className = 'doc-msg-actions';
                        const copyBtn = document.createElement('button');
                        copyBtn.type = 'button';
                        copyBtn.className = 'doc-msg-copy-btn';
                        copyBtn.setAttribute('aria-label', 'Copy');
                        copyBtn.title = 'Copy';
                        copyBtn.append(createCopyIconSvg());
                        copyBtn.addEventListener('click', async () => {
                            try {
                                await navigator.clipboard.writeText(msg.Content || '');
                                copyBtn.classList.add('is-copied');
                                copyBtn.replaceChildren(createCheckIconSvg());
                                window.setTimeout(() => {
                                    copyBtn.classList.remove('is-copied');
                                    copyBtn.replaceChildren(createCopyIconSvg());
                                }, 1800);
                            } catch {
                                // Clipboard permission denied.
                            }
                        });
                        actionsRow.append(copyBtn);
                        bubble.append(actionsRow);
                    }
                } else {
                    lastSubmittedPrompt = (msg.Content || '').trim() || lastSubmittedPrompt;
                    bubble.textContent = msg.Content || '';
                }

                row.append(bubble);
                messagesEl.append(row);
            }

            for (const advice of pendingAdvice) {
                messagesEl.append(createAdviceCard(advice));
            }

            if (hadStreamingEl && streamingEl && streamingText && stateData.State === 'Thinking') {
                messagesEl.append(streamingEl);
            }

            renderLiveStage(stateData.State, stateData.ActiveProcessEvents);
            scrollToBottom();
        }

        let activeEventSource = null;
        let streamingEl = null;
        let streamingMdEl = null;
        let streamingText = '';
        let streamingRenderScheduled = false;

        function closeStream() {
            if (activeEventSource) {
                activeEventSource.close();
                activeEventSource = null;
            }
        }

        function clearStreamingBubble() {
            streamingText = '';
            streamingRenderScheduled = false;
            if (streamingEl) {
                streamingEl.remove();
                streamingEl = null;
                streamingMdEl = null;
            }
        }

        function ensureStreamingBubble() {
            if (streamingEl && streamingEl.isConnected) return streamingMdEl;
            const row = document.createElement('div');
            row.className = 'doc-msg doc-msg-assistant doc-msg-streaming';
            row.dataset.streaming = 'true';
            const bubble = document.createElement('div');
            bubble.className = 'doc-msg-bubble';
            const md = document.createElement('div');
            md.className = 'doc-assistant-markdown';
            bubble.append(md);
            row.append(bubble);
            messagesEl.append(row);
            if (welcome) welcome.hidden = true;
            streamingEl = row;
            streamingMdEl = md;
            return md;
        }

        function flushStreamingRender() {
            streamingRenderScheduled = false;
            if (!streamingText) {
                clearStreamingBubble();
                return;
            }
            const md = ensureStreamingBubble();
            renderMarkdownSafe(md, streamingText);
            scrollToBottom();
        }

        function applyStreamingDelta(delta, reset) {
            if (reset) {
                if (!delta) {
                    clearStreamingBubble();
                    return;
                }
                streamingText = '';
            }
            if (!delta) return;
            streamingText += delta;
            if (!streamingRenderScheduled) {
                streamingRenderScheduled = true;
                window.requestAnimationFrame(flushStreamingRender);
            }
        }

        function applyStateData(stateData, currentGeneration) {
            if (currentGeneration !== generation) return false;

            if (typeof stateData.UpdatedDocumentContent === 'string') {
                if (applyEditorContent(stateData.UpdatedDocumentContent)) {
                    setStatusBanner(form.dataset.applied, true);
                }
            }

            const nextVersion = typeof stateData.Version === 'number' ? stateData.Version : version + 1;
            if (nextVersion >= version) {
                version = nextVersion;
                renderConversation(stateData);
            }

            if (stateData.State === 'Thinking') {
                setBusy(true);
                if (typeof stateData.StreamingText === 'string' && stateData.StreamingText.length > streamingText.length) {
                    streamingText = stateData.StreamingText;
                    flushStreamingRender();
                } else if (streamingEl && streamingText && !streamingEl.isConnected) {
                    messagesEl.append(streamingEl);
                }
                return true;
            }

            clearStreamingBubble();
            closeStream();
            setBusy(false);
            if (!isOpen) {
                root.classList.add('has-unread');
            }

            if (stateData.State === 'AwaitingApproval') {
                setStatusBanner(form.dataset.awaitingApproval);
            } else if (stateData.State === 'Error') {
                setStatusBanner(stateData.ErrorMessage || form.dataset.error, false, true);
            } else if (stateData.State === 'Cancelled') {
                setStatusBanner(form.dataset.cancelled, false, true);
            } else if (!statusEl.classList.contains('is-success')) {
                setStatusBanner('');
            }

            void refreshConversations();
            return false;
        }

        function openStream(currentGeneration) {
            if (currentGeneration !== generation || !conversationId) return false;
            if (typeof window.EventSource !== 'function' || !form.dataset.stream) return false;
            closeStream();
            window.clearTimeout(timer);

            const es = new window.EventSource(`${form.dataset.stream}?conversationId=${encodeURIComponent(conversationId)}`);
            activeEventSource = es;

            es.addEventListener('delta', event => {
                if (currentGeneration !== generation || activeEventSource !== es) return;
                try {
                    const payload = JSON.parse(event.data);
                    applyStreamingDelta(payload.Text || '', payload.Reset === true);
                } catch {
                    // Ignore malformed delta frames.
                }
            });

            es.addEventListener('snapshot', event => {
                if (currentGeneration !== generation || activeEventSource !== es) return;
                try {
                    const stateData = JSON.parse(event.data);
                    const stillRunning = applyStateData(stateData, currentGeneration);
                    if (!stillRunning) {
                        closeStream();
                    }
                } catch {
                    // Ignore malformed snapshot frames.
                }
            });

            es.onerror = () => {
                if (currentGeneration !== generation || activeEventSource !== es) return;
                closeStream();
                if (busy) {
                    delay = 900;
                    schedule(currentGeneration);
                }
            };
            return true;
        }

        function schedule(currentGeneration) {
            window.clearTimeout(timer);
            timer = window.setTimeout(() => void poll(currentGeneration), delay);
        }

        async function poll(currentGeneration) {
            if (currentGeneration !== generation || !conversationId) return;
            try {
                const response = await window.fetch(
                    `${form.dataset.status}?conversationId=${encodeURIComponent(conversationId)}`,
                    { cache: 'no-store' }
                );
                if (currentGeneration !== generation) return;
                if ([401, 403, 404].includes(response.status) || response.redirected) {
                    closeStream();
                    clearStreamingBubble();
                    setStatusBanner(form.dataset.lost);
                    setBusy(false);
                    conversationId = null;
                    saveState();
                    return;
                }
                if (response.status === 429) {
                    delay = Math.min(Math.max(delay * 2, 2000), 10000);
                    schedule(currentGeneration);
                    return;
                }
                if (!response.ok) throw new Error('status');

                const stateData = await response.json();
                const stillRunning = applyStateData(stateData, currentGeneration);
                if (stillRunning) {
                    if (!activeEventSource && !openStream(currentGeneration)) {
                        delay = 1000;
                        schedule(currentGeneration);
                    }
                }
            } catch {
                if (currentGeneration === generation) {
                    setStatusBanner(form.dataset.retrying);
                    delay = Math.min(delay * 2, 10000);
                    schedule(currentGeneration);
                }
            }
        }

        async function sendMessageText(rawText) {
            const message = (rawText || '').trim();
            if (!message || busy) return;
            lastSubmittedPrompt = message;

            const currentGeneration = ++generation;
            setHistoryOpen(false);
            setStatusBanner('');
            setBusy(true);

            // Optimistically show user message & live card immediately
            if (welcome) welcome.hidden = true;
            const optimisticUser = document.createElement('div');
            optimisticUser.className = 'doc-msg doc-msg-user';
            const optimisticBubble = document.createElement('div');
            optimisticBubble.className = 'doc-msg-bubble';
            optimisticBubble.textContent = message;
            optimisticUser.append(optimisticBubble);
            messagesEl.append(optimisticUser);
            renderLiveStage('Thinking', []);
            scrollToBottom(true);

            const payload = {
                Message: message,
                ConversationId: conversationId,
                DocumentId: pageDocId || '00000000-0000-0000-0000-000000000000'
            };
            const liveContent = getLiveEditorContent();
            if (liveContent !== null) {
                payload.FullDocumentContent = liveContent;
            }

            try {
                const response = await window.fetch(form.dataset.send, {
                    method: 'POST',
                    headers,
                    body: JSON.stringify(payload)
                });
                if (currentGeneration !== generation) return;
                if (response.redirected) throw new Error('auth');

                const result = await response.json();
                if (!response.ok) {
                    optimisticUser.remove();
                    liveEl.hidden = true;
                    setStatusBanner(result.Error || result.ErrorMessage || form.dataset.error, false, true);
                    setBusy(false);
                    return;
                }

                conversationId = result.ConversationId;
                version = -1;
                input.value = '';
                autoResizeTextarea();
                saveState();
                clearStreamingBubble();
                if (!openStream(currentGeneration)) {
                    delay = 450;
                    await poll(currentGeneration);
                }
            } catch {
                if (currentGeneration === generation) {
                    optimisticUser.remove();
                    liveEl.hidden = true;
                    setStatusBanner(form.dataset.error, false, true);
                    setBusy(false);
                }
            }
        }

        // Event bindings
        toggleBtn.addEventListener('click', () => setOpen(!isOpen));
        minimizeBtn?.addEventListener('click', () => setOpen(false));
        backdrop?.addEventListener('click', () => setOpen(false));
        expandBtn?.addEventListener('click', () => setExpanded(!isExpanded));

        historyBtn?.addEventListener('click', (e) => {
            e.stopPropagation();
            setHistoryOpen(!historyOpen);
        });

        document.addEventListener('click', (e) => {
            if (historyOpen && historyPopover && !historyPopover.contains(e.target) && !historyBtn?.contains(e.target)) {
                setHistoryOpen(false);
            }
        });

        document.addEventListener('keydown', (e) => {
            if (e.key === 'Escape') {
                if (historyOpen) {
                    setHistoryOpen(false);
                } else if (isOpen) {
                    setOpen(false);
                }
            }
        });

        resetBtn?.addEventListener('click', () => {
            resetConversationState();
            input.focus();
        });

        stopBtn.addEventListener('click', async () => {
            if (!conversationId || !busy) return;
            stopBtn.disabled = true;
            setStatusBanner(form.dataset.cancelling);
            try {
                await window.fetch(`${form.dataset.stop}?conversationId=${encodeURIComponent(conversationId)}`, {
                    method: 'POST',
                    headers
                });
                delay = 300;
                schedule(generation);
            } catch {
                stopBtn.disabled = false;
                setStatusBanner(form.dataset.error);
            }
        });

        input.addEventListener('input', autoResizeTextarea);
        input.addEventListener('keydown', (e) => {
            if (e.key === 'Enter' && !e.shiftKey) {
                e.preventDefault();
                form.requestSubmit();
            }
        });

        form.addEventListener('submit', (e) => {
            e.preventDefault();
            void sendMessageText(input.value);
        });

        root.querySelectorAll('.doc-assistant-starter-chip').forEach(btn => {
            btn.addEventListener('click', () => {
                const prompt = btn.dataset.starterPrompt || btn.textContent || '';
                if (!prompt.trim()) return;
                void sendMessageText(prompt);
            });
        });

        // Public bridge for editor page toolbar & live Monaco integration
        window.MarkToHtmlAssistant = {
            open: () => setOpen(true),
            close: () => setOpen(false),
            toggle: () => setOpen(!isOpen),
            registerEditor: (bridge) => {
                editorBridge = bridge;
            }
        };

        // Restore UI preferences & matching conversation if on same document/workspace
        const saved = loadSavedState();
        if (saved.isExpanded) {
            setExpanded(true);
        }
        if (saved.isOpen) {
            setOpen(true, true);
        }
        if (saved.conversationId && saved.pageDocId === pageDocId) {
            conversationId = saved.conversationId;
            const currentGeneration = ++generation;
            void poll(currentGeneration);
        }
        void refreshConversations();
        autoResizeTextarea();
    }

    const root = document.getElementById('doc-assistant-widget');
    if (root) {
        initFloatingWidget(root);
    }
})();
