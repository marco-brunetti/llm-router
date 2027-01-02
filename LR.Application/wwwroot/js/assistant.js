/* In-page router assistant widget. Self-contained; survives htmx body swaps. */
(function () {
    'use strict';
    if (window.__lrAssistantLoaded) return;
    window.__lrAssistantLoaded = true;

    var state = {
        config: null,
        configLoading: false,
        open: false,
        messages: [],
        conversationId: null,
        modelKey: localStorage.getItem('lrAssistantModel') || '',
        mode: 'read',
        busy: false,
        abort: null,
        currentAssistant: null,
        approvalEntries: new Map(),
        notice: null,
        unlockDesired: false,
        renderScheduled: false
    };
    var els = {};

    function $(id) { return document.getElementById(id); }

    function newId() {
        return 'm_' + Date.now().toString(36) + '_' + Math.random().toString(36).slice(2, 8);
    }

    function csrfToken() {
        var el = document.querySelector('#assistant-csrf input[name="__RequestVerificationToken"]');
        if (!el) el = document.querySelector('#csrf-form input[name="__RequestVerificationToken"]');
        return el ? el.value : '';
    }

    function escapeHtml(s) {
        return String(s == null ? '' : s)
            .replace(/&/g, '&amp;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;')
            .replace(/'/g, '&#39;');
    }

    function renderMarkdown(raw) {
        var parts = String(raw == null ? '' : raw).split('```');
        return parts.map(function (part, i) {
            if (i % 2 === 1) {
                var code = part;
                var nl = code.indexOf('\n');
                if (nl >= 0 && /^[a-zA-Z0-9_+.-]*\s*$/.test(code.slice(0, nl))) code = code.slice(nl + 1);
                return '<pre class="assistant-code"><code>' + escapeHtml(code) + '</code></pre>';
            }
            var s = escapeHtml(part);
            s = s.replace(/`([^`\n]+)`/g, '<code>$1</code>');
            s = s.replace(/\*\*([^*\n]+)\*\*/g, '<strong>$1</strong>');
            s = s.replace(/\[([^\]\n]+)\]\(([^)\s]+)\)/g, function (m, label, url) {
                var decoded = url.replace(/&amp;/g, '&');
                if (/^\/[A-Za-z0-9_\-./?=&%#]*$/.test(decoded)) {
                    return '<a href="' + decoded + '">' + label + '</a>';
                }
                if (/^https?:\/\/[A-Za-z0-9_\-./?=&%#:+~]+$/i.test(decoded)) {
                    return '<a href="' + decoded + '" target="_blank" rel="noopener noreferrer">' + label + '</a>';
                }
                return m;
            });
            s = s.replace(/\n/g, '<br>');
            return '<div class="assistant-text">' + s + '</div>';
        }).join('');
    }

    // ---------- binding (htmx swaps the body, so re-run after settle) ----------

    function bindDom() {
        els.widget = $('assistantWidget');
        els.panel = $('assistantPanel');
        els.fab = $('assistantFab');
        els.close = $('assistantClose');
        els.model = $('assistantModel');
        els.modeRead = $('assistantModeRead');
        els.modeWrite = $('assistantModeWrite');
        els.notice = $('assistantNotice');
        els.messages = $('assistantMessages');
        els.form = $('assistantForm');
        els.input = $('assistantInput');
        els.send = $('assistantSend');
        els.stop = $('assistantStop');
        els.status = $('assistantStatus');
        els.context = $('assistantContextLabel');
        els.clear = $('assistantClear');
        if (!els.widget || !els.panel || !els.fab) return;

        if (!els.fab.dataset.bound) {
            els.fab.dataset.bound = '1';
            els.fab.addEventListener('click', function () { toggleOpen(!state.open); });
        }
        if (!els.close.dataset.bound) {
            els.close.dataset.bound = '1';
            els.close.addEventListener('click', function () { toggleOpen(false); });
        }
        if (!els.form.dataset.bound) {
            els.form.dataset.bound = '1';
            els.form.addEventListener('submit', function (e) { e.preventDefault(); sendMessage(); });
            els.input.addEventListener('input', autoResize);
            els.input.addEventListener('keydown', function (e) {
                if (e.key === 'Enter' && !e.shiftKey) {
                    e.preventDefault();
                    sendMessage();
                }
            });
        }
        if (!els.model.dataset.bound) {
            els.model.dataset.bound = '1';
            els.model.addEventListener('change', function () {
                state.modelKey = els.model.value;
                try { localStorage.setItem('lrAssistantModel', state.modelKey); } catch (e) { }
                if (selectedModel() && selectedModel().source === 'opencode' && state.mode === 'write') {
                    state.mode = 'read';
                }
                updateWarnings();
                updateUi();
            });
        }
        if (!els.modeRead.dataset.bound) {
            els.modeRead.dataset.bound = '1';
            els.modeRead.addEventListener('click', function () { setMode('read'); });
        }
        if (!els.modeWrite.dataset.bound) {
            els.modeWrite.dataset.bound = '1';
            els.modeWrite.addEventListener('click', function () { requestWriteMode(); });
        }
        if (!els.stop.dataset.bound) {
            els.stop.dataset.bound = '1';
            els.stop.addEventListener('click', stopStream);
        }
        if (!els.clear.dataset.bound) {
            els.clear.dataset.bound = '1';
            els.clear.addEventListener('click', clearChat);
        }
        if (!els.notice.dataset.bound) {
            els.notice.dataset.bound = '1';
            els.notice.addEventListener('click', function (e) {
                var t = e.target;
                if (t && t.dataset && t.dataset.assistantUnlock !== undefined) {
                    doUnlock();
                } else if (t && t.dataset && t.dataset.assistantLock !== undefined) {
                    doLock();
                }
            });
            els.notice.addEventListener('keydown', function (e) {
                if (e.key === 'Enter' && e.target && e.target.id === 'assistantUnlockToken') {
                    e.preventDefault();
                    doUnlock();
                }
            });
        }

        if (els.context) {
            var p = location.pathname + location.search;
            els.context.textContent = p.length > 48 ? p.slice(0, 45) + '…' : p;
            els.context.title = p;
        }
        els.panel.classList.toggle('assistant-hidden', !state.open);
        els.fab.setAttribute('aria-expanded', state.open ? 'true' : 'false');

        if (!state.config && !state.configLoading) loadConfig();
        else { populateModels(); renderAll(); }
    }

    function toggleOpen(open) {
        state.open = !!open;
        if (els.panel) els.panel.classList.toggle('assistant-hidden', !state.open);
        if (els.fab) els.fab.setAttribute('aria-expanded', state.open ? 'true' : 'false');
        if (state.open) {
            if (!state.config) loadConfig();
            if (els.input) setTimeout(function () { try { els.input.focus(); } catch (e) { } }, 20);
            renderAll();
            scrollBottom();
        }
    }

    // ---------- config / models / modes ----------

    async function loadConfig(force) {
        if (state.configLoading) return;
        state.configLoading = true;
        try {
            var resp = await fetch('/api/assistant/config', { headers: { 'Accept': 'application/json' }, cache: 'no-store' });
            if (!resp.ok) throw new Error('HTTP ' + resp.status);
            var cfg = await resp.json();
            state.config = cfg;
            if (!cfg.enabled) {
                if (els.widget) els.widget.classList.add('assistant-hidden');
                return;
            }
            if (els.widget) els.widget.classList.remove('assistant-hidden');
            if (els.input && cfg.maxInputChars) els.input.maxLength = cfg.maxInputChars;
            if (state.mode === 'write' && (!cfg.allowReadWrite || !cfg.writeAuthorized)) {
                state.mode = 'read';
            }
            populateModels();
            updateWarnings();
            renderAll();
        } catch (e) {
            showBanner('error', 'Could not load assistant configuration: ' + e.message);
        } finally {
            state.configLoading = false;
        }
    }

    function opencodeModelKey(provider, model) {
        return 'opencode:' + provider + '/' + model;
    }

    function opencodeProviderLabel(provider) {
        if (provider === 'opencode-go') return 'OpenCode Go (subscription)';
        if (provider === 'opencode') return 'OpenCode';
        return 'OpenCode · ' + provider;
    }

    function openCodeModels() {
        var oc = (state.config && state.config.opencode) || {};
        return Array.isArray(oc.models) ? oc.models.filter(function (m) { return m && m.provider && m.model; }) : [];
    }

    function defaultOpenCodeKey() {
        var oc = (state.config && state.config.opencode) || {};
        var models = openCodeModels();
        var def = models.find(function (m) { return m.isDefault; });
        if (def) return opencodeModelKey(def.provider, def.model);
        if (oc.defaultProvider && oc.defaultModel) return opencodeModelKey(oc.defaultProvider, oc.defaultModel);
        if (models.length > 0) return opencodeModelKey(models[0].provider, models[0].model);
        return 'opencode';
    }

    function populateModels() {
        if (!els.model) return;
        var cfg = state.config;
        if (!cfg || !cfg.enabled) return;
        var previous = state.modelKey || els.model.value;
        if (previous === 'opencode') previous = defaultOpenCodeKey();
        var html = '';
        var localModels = Array.isArray(cfg.localModels) ? cfg.localModels : [];
        var availableLocal = localModels.filter(function (m) { return m.available && m.enabled; });
        if (localModels.length > 0) {
            html += '<optgroup label="Local gateway models">';
            localModels.forEach(function (m) {
                var tags = [];
                if (m.running) tags.push('running');
                else if (m.loading) tags.push('loading');
                if (!m.available) tags.push('unavailable');
                if (!m.enabled) tags.push('disabled');
                var label = m.name + (tags.length ? ' · ' + tags.join(', ') : '') + ' · ' + m.serverName;
                var key = 'local:' + m.id;
                html += '<option value="' + escapeHtml(key) + '"' + ((!m.available || !m.enabled) ? ' disabled' : '') + '>' + escapeHtml(label) + '</option>';
            });
            html += '</optgroup>';
        }
        var oc = cfg.opencode || {};
        var ocDisabled = !oc.configured || !oc.healthy;
        var ocModels = openCodeModels();
        if (ocModels.length > 0) {
            var providers = [];
            ocModels.forEach(function (m) {
                if (providers.indexOf(m.provider) < 0) providers.push(m.provider);
            });
            providers.sort(function (a, b) {
                var pref = { 'opencode-go': 0, 'opencode': 1 };
                var pa = pref[a] === undefined ? 2 : pref[a];
                var pb = pref[b] === undefined ? 2 : pref[b];
                if (pa !== pb) return pa - pb;
                return a.localeCompare(b);
            });
            providers.forEach(function (provider) {
                var group = ocModels.filter(function (m) { return m.provider === provider; });
                group.sort(function (a, b) {
                    if (a.isDefault !== b.isDefault) return a.isDefault ? -1 : 1;
                    return String(a.name || a.model).localeCompare(String(b.name || b.model));
                });
                var groupLabel = opencodeProviderLabel(provider) + (ocDisabled ? (oc.configured ? ' · unavailable' : ' · not configured') : '');
                html += '<optgroup label="' + escapeHtml(groupLabel) + '">';
                group.forEach(function (m) {
                    var label = (m.name || m.model) + (m.isDefault ? ' · default' : '') + (m.status && m.status !== 'active' ? ' · ' + m.status : '');
                    var key = opencodeModelKey(provider, m.model);
                    html += '<option value="' + escapeHtml(key) + '"' + (ocDisabled ? ' disabled' : '') + '>' + escapeHtml(label) + '</option>';
                });
                html += '</optgroup>';
            });
        } else {
            var ocLabel = 'OpenCode API';
            if (oc.model) ocLabel += ' · ' + oc.model;
            else if (oc.healthy && oc.version) ocLabel += ' · v' + oc.version;
            if (ocDisabled) ocLabel += oc.configured ? ' · unavailable' : ' · not configured';
            html += '<optgroup label="OpenCode API">';
            html += '<option value="opencode"' + (ocDisabled ? ' disabled' : '') + '>' + escapeHtml(ocLabel) + '</option>';
            html += '</optgroup>';
        }
        els.model.innerHTML = html;

        var options = Array.from(els.model.options).filter(function (o) { return !o.disabled; });
        var keys = options.map(function (o) { return o.value; });
        var chosen = keys.indexOf(previous) >= 0 ? previous : '';
        if (!chosen) {
            var running = availableLocal.find(function (m) { return m.running; });
            if (running) chosen = 'local:' + running.id;
            else if (availableLocal.length > 0) chosen = 'local:' + availableLocal[0].id;
            else if (!ocDisabled) chosen = defaultOpenCodeKey();
        }
        if (chosen) {
            state.modelKey = chosen;
            els.model.value = chosen;
        }
        if (state.mode === 'write' && selectedModel() && selectedModel().source === 'opencode') state.mode = 'read';
    }

    function selectedModel() {
        if (!els.model) return null;
        var value = els.model.value;
        if (!value || !state.config) return null;
        if (value === 'opencode') {
            var oc = state.config.opencode || {};
            var models0 = openCodeModels();
            var def = models0.find(function (m) { return m.isDefault; });
            var provider0 = def ? def.provider : (oc.defaultProvider || null);
            var model0 = def ? def.model : (oc.defaultModel || null);
            var label0 = def ? (def.name + ' (' + def.provider + ')') : (oc.model || 'OpenCode API');
            return { source: 'opencode', presetId: null, openCodeProvider: provider0, openCodeModel: model0, provider: provider0, name: label0 };
        }
        if (value.indexOf('opencode:') === 0) {
            var rest = value.slice('opencode:'.length);
            var slash = rest.indexOf('/');
            if (slash <= 0) return null;
            var provider = rest.slice(0, slash);
            var model = rest.slice(slash + 1);
            var m = openCodeModels().find(function (x) { return x.provider === provider && x.model === model; });
            return {
                source: 'opencode',
                presetId: null,
                openCodeProvider: provider,
                openCodeModel: model,
                provider: provider,
                name: m ? (m.name + ' (' + provider + ')') : (provider + '/' + model),
                model: m || null
            };
        }
        if (value.indexOf('local:') === 0) {
            var id = value.slice(6);
            var lm = (state.config.localModels || []).find(function (x) { return String(x.id).toLowerCase() === id.toLowerCase(); });
            if (!lm) return null;
            return { source: 'local', presetId: lm.id, name: lm.name, model: lm };
        }
        return null;
    }

    function setMode(mode) {
        if (mode === 'write') { requestWriteMode(); return; }
        state.mode = 'read';
        state.unlockDesired = false;
        state.notice = null;
        updateWarnings();
        updateUi();
    }

    function requestWriteMode() {
        if (!state.config) return;
        if (!state.config.allowReadWrite) {
            showBanner('info', 'Read + write mode is disabled by configuration.');
            return;
        }
        var sel = selectedModel();
        if (sel && sel.source === 'opencode') {
            showBanner('info', 'OpenCode API is available in Read only mode. Choose a local model to use Read + write.');
            return;
        }
        if (state.config.requireAdminForWrite && !state.config.writeAuthorized) {
            state.unlockDesired = true;
            showUnlockNotice('Read + write requires local admin unlock. Enter the Guided Development admin token (on the router host: python3 scripts/guided.py admin-token, or the *.guided-admin.token file beside lr.db).');
            return;
        }
        state.mode = 'write';
        state.notice = null;
        updateWarnings();
        updateUi();
    }

    function showBanner(kind, text) {
        state.notice = { kind: kind || 'info', text: text || '', unlock: false };
        renderNotice();
    }

    function showUnlockNotice(text) {
        state.notice = { kind: 'warn', text: text, unlock: true };
        renderNotice();
    }

    function updateWarnings() {
        if (!state.config) return;
        if (state.mode === 'write') {
            state.notice = {
                kind: 'warn',
                text: 'Read + write is active. Every proposed change is validated server-side and requires your explicit confirmation before it runs.',
                unlock: false
            };
            return;
        }
        var sel = selectedModel();
        var oc = state.config.opencode || {};
        var openCodeProvider = sel && sel.source === 'opencode' ? (sel.provider || oc.provider) : null;
        if (sel && sel.source === 'opencode' && (oc.cloudWarning || (openCodeProvider && openCodeProvider !== 'local'))) {
            var label = sel.name || oc.model || 'OpenCode API';
            var providerNote = openCodeProvider === 'opencode-go'
                ? ' via your OpenCode Go subscription'
                : (openCodeProvider ? ' via ' + openCodeProvider : '');
            state.notice = {
                kind: 'warn',
                text: 'OpenCode API: ' + label + providerNote + '. The router snapshot is sent to this model provider (outside the LAN if it is a cloud provider). Read-only; no router writes.',
                unlock: false
            };
        } else if (state.notice && state.notice.unlock) {
            // keep unlock prompt visible
        } else {
            state.notice = null;
        }
        renderNotice();
    }

    async function doUnlock() {
        var input = $('assistantUnlockToken');
        var token = input ? input.value.trim() : '';
        if (!token) return;
        try {
            var resp = await fetch('/api/assistant/unlock', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': csrfToken() },
                body: JSON.stringify({ token: token })
            });
            var data = await resp.json().catch(function () { return {}; });
            if (!resp.ok) {
                showBanner('error', (data && data.error && data.error.message) || 'Unlock failed.');
                return;
            }
            await reloadConfigNow();
            if (state.config && state.config.writeAuthorized) {
                var sel = selectedModel();
                if (sel && sel.source !== 'opencode' && state.config.allowReadWrite) state.mode = 'write';
                state.unlockDesired = false;
                state.notice = null;
                updateWarnings();
                updateUi();
            }
        } catch (e) {
            showBanner('error', 'Unlock failed: ' + e.message);
        }
    }

    async function doLock() {
        try {
            await fetch('/api/assistant/lock', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': csrfToken() },
                body: '{}'
            });
        } catch (e) { }
        state.mode = 'read';
        state.notice = null;
        await reloadConfigNow();
        updateWarnings();
        updateUi();
    }

    async function reloadConfigNow() {
        state.configLoading = false;
        state.config = null;
        await loadConfig(true);
    }

    // ---------- rendering ----------

    function scheduleRender() {
        if (state.renderScheduled) return;
        state.renderScheduled = true;
        requestAnimationFrame(function () {
            state.renderScheduled = false;
            renderMessages();
        });
    }

    function renderAll() {
        renderNotice();
        renderMessages();
        updateUi();
    }

    function renderNotice() {
        if (!els.notice) return;
        var n = state.notice;
        if (!n) {
            els.notice.className = 'assistant-notice assistant-hidden';
            els.notice.innerHTML = '';
            return;
        }
        els.notice.className = 'assistant-notice' + (n.kind === 'error' ? ' error' : n.kind === 'warn' ? ' warn' : '');
        var html = '<div>' + escapeHtml(n.text) + '</div>';
        if (n.unlock) {
            html += '<div class="assistant-unlock-row">' +
                '<input id="assistantUnlockToken" type="password" autocomplete="off" placeholder="Admin token" aria-label="Admin token">' +
                '<button type="button" class="assistant-btn" data-assistant-unlock>Unlock</button>' +
                (state.config && state.config.writeAuthorized ? '<button type="button" class="assistant-btn ghost" data-assistant-lock>Lock</button>' : '') +
                '</div>';
        }
        els.notice.innerHTML = html;
    }

    function renderMessages() {
        if (!els.messages) return;
        var container = els.messages;
        container.innerHTML = '';
        if (state.messages.length === 0) {
            var empty = document.createElement('div');
            empty.className = 'assistant-empty';
            empty.innerHTML = 'Ask about the router — servers, presets, models, settings, errors, source code, or where to change something.<ul><li>“Which model is currently loaded?”</li><li>“Why is a preset unavailable?”</li><li>“Where is prefix caching implemented?”</li></ul>';
            container.appendChild(empty);
            return;
        }
        state.messages.forEach(function (msg) {
            var wrap = document.createElement('div');
            wrap.className = 'assistant-msg ' + msg.role;
            var bubble = document.createElement('div');
            bubble.className = 'assistant-bubble';
            if (msg.role === 'user') {
                bubble.textContent = msg.text;
            } else {
                var text = msg.text || '';
                if (!text && msg.pending) text = 'Thinking…';
                bubble.innerHTML = renderMarkdown(text);
                if (msg.error) {
                    var err = document.createElement('div');
                    err.className = 'assistant-error-text';
                    err.textContent = msg.error;
                    bubble.appendChild(err);
                }
            }
            wrap.appendChild(bubble);
            if (msg.role === 'assistant' && msg.tools && msg.tools.length > 0) {
                msg.tools.forEach(function (tool) { wrap.appendChild(renderToolCard(tool)); });
            }
            container.appendChild(wrap);
        });
        scrollBottom();
    }

    function renderToolCard(tool) {
        var card = document.createElement('div');
        if (tool.kind === 'approval') {
            card.className = 'assistant-tool-card assistant-approval';
            var head = document.createElement('div');
            head.className = 'assistant-tool-head';
            var dot = document.createElement('span');
            dot.className = 'assistant-tool-dot ' + (tool.status === 'approved' || tool.status === 'done' ? 'ok' : tool.status === 'pending' ? 'pending' : tool.status === 'denied' || tool.status === 'failed' || tool.status === 'expired' ? 'err' : 'pending');
            head.appendChild(dot);
            var title = document.createElement('span');
            title.textContent = 'Proposed: ' + (tool.summary || tool.tool);
            head.appendChild(title);
            card.appendChild(head);
            if (tool.details) {
                var det = document.createElement('details');
                var sum = document.createElement('summary');
                sum.textContent = 'Details';
                var pre = document.createElement('pre');
                pre.textContent = tool.details;
                det.appendChild(sum);
                det.appendChild(pre);
                card.appendChild(det);
            }
            var actions = document.createElement('div');
            actions.className = 'assistant-approval-actions';
            if (tool.status === 'pending' || tool.status === 'approving' || tool.status === 'denying') {
                var approve = document.createElement('button');
                approve.type = 'button';
                approve.className = 'assistant-btn';
                approve.textContent = tool.status === 'approving' ? 'Approving…' : 'Approve';
                approve.disabled = state.busy || tool.status !== 'pending';
                approve.addEventListener('click', function () { handleApprove(tool, true); });
                var cancel = document.createElement('button');
                cancel.type = 'button';
                cancel.className = 'assistant-btn danger';
                cancel.textContent = tool.status === 'denying' ? 'Cancelling…' : 'Cancel';
                cancel.disabled = state.busy || tool.status !== 'pending';
                cancel.addEventListener('click', function () { handleApprove(tool, false); });
                actions.appendChild(approve);
                actions.appendChild(cancel);
                var exp = document.createElement('span');
                exp.className = 'assistant-approval-status';
                exp.textContent = 'Expires ' + new Date(tool.expiresAt).toLocaleTimeString();
                actions.appendChild(exp);
            } else {
                var st = document.createElement('span');
                st.className = 'assistant-approval-status';
                st.textContent = tool.status === 'approved' ? 'Approved — executing…' : tool.status === 'done' ? 'Executed' : tool.status === 'denied' ? 'Cancelled' : tool.status === 'expired' ? 'Expired' : tool.status === 'failed' ? 'Failed' : tool.status;
                actions.appendChild(st);
                if (tool.resultSummary) {
                    var rs = document.createElement('span');
                    rs.className = 'assistant-tool-summary';
                    rs.textContent = tool.resultSummary;
                    actions.appendChild(rs);
                }
            }
            card.appendChild(actions);
            return card;
        }
        card.className = 'assistant-tool-card';
        var h = document.createElement('div');
        h.className = 'assistant-tool-head';
        var d = document.createElement('span');
        d.className = 'assistant-tool-dot ' + (tool.ok ? 'ok' : 'err');
        h.appendChild(d);
        var nm = document.createElement('span');
        nm.className = 'assistant-tool-name';
        nm.textContent = tool.name || 'tool';
        h.appendChild(nm);
        var sm = document.createElement('span');
        sm.className = 'assistant-tool-summary';
        sm.textContent = tool.summary || '';
        h.appendChild(sm);
        card.appendChild(h);
        return card;
    }

    function updateUi() {
        var cfg = state.config;
        var sel = selectedModel();
        if (els.status) {
            if (!cfg) els.status.textContent = 'Loading…';
            else if (!sel) els.status.textContent = 'No model selected';
            else if (sel.source === 'opencode') els.status.textContent = (sel.name || 'OpenCode API') + ' · Read only';
            else els.status.textContent = sel.name + ' · ' + (state.mode === 'write' ? 'Read + write' : 'Read only');
        }
        if (els.modeRead) els.modeRead.classList.toggle('active', state.mode !== 'write');
        if (els.modeWrite) els.modeWrite.classList.toggle('active', state.mode === 'write');
        if (els.model) els.model.disabled = state.busy;
        if (els.send) els.send.classList.toggle('assistant-hidden', state.busy);
        if (els.stop) els.stop.classList.toggle('assistant-hidden', !state.busy);
        if (els.input) els.input.disabled = state.busy;
        if (els.clear) els.clear.disabled = state.busy;
    }

    function scrollBottom() {
        if (!els.messages) return;
        els.messages.scrollTop = els.messages.scrollHeight;
    }

    function autoResize() {
        if (!els.input) return;
        els.input.style.height = 'auto';
        els.input.style.height = Math.min(els.input.scrollHeight, 110) + 'px';
    }

    // ---------- chat / stream ----------

    function ensureAssistant() {
        if (state.currentAssistant) return state.currentAssistant;
        var msg = { id: newId(), role: 'assistant', text: '', tools: [], error: null, pending: true };
        state.messages.push(msg);
        state.currentAssistant = msg;
        scheduleRender();
        return msg;
    }

    function ensureConversationAssociation(actionId, entry) {
        state.approvalEntries.set(actionId, entry);
    }

    async function sendMessage() {
        if (state.busy) return;
        var input = els.input;
        var text = input ? input.value.trim() : '';
        if (!text) return;
        if (!state.config) await loadConfig();
        if (!state.config || !state.config.enabled) return;
        var sel = selectedModel();
        if (!sel) { showBanner('error', 'Select a model first.'); return; }
        if (state.mode === 'write' && sel.source === 'opencode') {
            state.mode = 'read';
            updateUi();
        }
        if (state.mode === 'write' && state.config.requireAdminForWrite && !state.config.writeAuthorized) {
            requestWriteMode();
            return;
        }
        if (state.config.opencode && sel.source === 'opencode' && (!state.config.opencode.configured || !state.config.opencode.healthy)) {
            showBanner('error', 'OpenCode API is not available: ' + (state.config.opencode.error || 'check its service and password.'));
            return;
        }
        input.value = '';
        input.style.height = 'auto';
        state.messages.push({ id: newId(), role: 'user', text: text, tools: [] });
        if (state.notice && state.notice.kind === 'error') state.notice = null;
        updateWarnings();
        scheduleRender();

        var modelPayload = sel.source === 'local'
            ? { source: 'local', presetId: sel.presetId }
            : { source: 'opencode', openCodeProvider: sel.openCodeProvider || null, openCodeModel: sel.openCodeModel || null };
        var result = await runStreamRequest('/api/assistant/chat', {
            conversationId: state.conversationId,
            message: text,
            model: modelPayload,
            mode: state.mode,
            pagePath: location.pathname + location.search,
            allowColdStart: false
        }, { createAssistantOnMeta: true });

        if (result && result.error && result.error.code === 'cold_start_required') {
            var ok = window.confirm(result.error.message || 'Load this model? It may stop or evict the currently loaded model.');
            if (ok) {
                result = await runStreamRequest('/api/assistant/chat', {
                    conversationId: state.conversationId,
                    message: text,
                    model: modelPayload,
                    mode: state.mode,
                    pagePath: location.pathname + location.search,
                    allowColdStart: true
                }, { createAssistantOnMeta: true });
            }
        }
        if (result && result.error) handleRequestError(result.error);
    }

    async function handleApprove(tool, approve) {
        if (state.busy) return;
        if (!state.config) return;
        if (state.config.requireAdminForWrite && !state.config.writeAuthorized) {
            requestWriteMode();
            return;
        }
        tool.status = approve ? 'approving' : 'denying';
        state.notice = null;
        renderMessages();
        updateUi();
        var result = await runStreamRequest('/api/assistant/approve', {
            conversationId: state.conversationId,
            actionId: tool.actionId,
            approve: !!approve,
            mode: state.mode
        }, { approvalEntry: tool });
        if (result && result.error) {
            if (result.error.code === 'approval_expired' || result.error.code === 'approval_not_found') {
                tool.status = 'expired';
                showBanner('error', result.error.message || 'This action confirmation expired.');
            } else {
                tool.status = 'pending';
                handleRequestError(result.error);
            }
            renderAll();
        }
    }

    function handleRequestError(err) {
        if (!err) return;
        if (err.code === 'write_auth_required' || err.code === 'read_only') {
            if (state.config) state.config.writeAuthorized = false;
            state.mode = 'read';
            showUnlockNotice('Write mode requires admin unlock. ' + (err.message || ''));
            updateUi();
            return;
        }
        if (err.code === 'opencode_unavailable' || err.code === 'opencode_read_only') {
            showBanner('error', err.message || 'OpenCode API is not available.');
            return;
        }
        showBanner('error', err.message || 'Request failed.');
    }

    async function runStreamRequest(url, body, options) {
        options = options || {};
        state.busy = true;
        state.currentAssistant = null;
        state.abort = new AbortController();
        updateUi();
        try {
            var resp = await fetch(url, {
                method: 'POST',
                headers: {
                    'Content-Type': 'application/json',
                    'Accept': 'application/x-ndjson',
                    'RequestVerificationToken': csrfToken()
                },
                body: JSON.stringify(body),
                signal: state.abort.signal
            });
            var ct = resp.headers.get('content-type') || '';
            if (!resp.ok) {
                var raw = await resp.text();
                var parsed = null;
                try { parsed = JSON.parse(raw); } catch (e) { }
                var errObj = (parsed && parsed.error) ? parsed.error : { code: 'http_' + resp.status, message: raw || ('HTTP ' + resp.status) };
                if (options.approvalEntry && errObj.code && errObj.code.indexOf('approval_') === 0) {
                    // caller handles approval-specific codes
                }
                return { error: errObj };
            }
            if (!ct.includes('application/x-ndjson')) {
                var text = await resp.text();
                return { error: { code: 'bad_response', message: text || 'Unexpected response from assistant endpoint.' } };
            }
            var reader = resp.body.getReader();
            var decoder = new TextDecoder();
            var buffer = '';
            var streamDone = false;
            var streamError = null;
            while (true) {
                var chunk = await reader.read();
                if (chunk.done) break;
                buffer += decoder.decode(chunk.value, { stream: true });
                var idx;
                while ((idx = buffer.indexOf('\n')) >= 0) {
                    var line = buffer.slice(0, idx);
                    buffer = buffer.slice(idx + 1);
                    if (!line.trim()) continue;
                    var evt;
                    try { evt = JSON.parse(line); } catch (e) { continue; }
                    handleStreamEvent(evt, options);
                }
            }
            if (buffer.trim()) {
                try { handleStreamEvent(JSON.parse(buffer), options); } catch (e) { }
            }
            if (state.currentAssistant) state.currentAssistant.pending = false;
            scheduleRender();
            return { ok: true };
        } catch (e) {
            if (e && e.name === 'AbortError') {
                if (state.currentAssistant) state.currentAssistant.pending = false;
                showBanner('info', 'Stopped.');
                return { aborted: true };
            }
            return { error: { code: 'network', message: e && e.message ? e.message : 'Network error' } };
        } finally {
            state.busy = false;
            state.currentAssistant = null;
            state.abort = null;
            updateUi();
            scheduleRender();
        }
    }

    function handleStreamEvent(evt, options) {
        if (!evt || !evt.type) return;
        switch (evt.type) {
            case 'meta':
                if (evt.conversationId) state.conversationId = evt.conversationId;
                if (options.createAssistantOnMeta) ensureAssistant();
                break;
            case 'delta':
                var m = ensureAssistant();
                m.text += evt.text || '';
                m.pending = false;
                scheduleRender();
                break;
            case 'tool_result':
                if (options.approvalEntry) {
                    var ae = options.approvalEntry;
                    if (ae.status === 'approved' || ae.status === 'approving') {
                        ae.status = evt.ok ? 'done' : 'failed';
                    }
                    ae.resultSummary = evt.summary || '';
                    ae.ok = !!evt.ok;
                    scheduleRender();
                } else {
                    var am = ensureAssistant();
                    am.pending = false;
                    am.tools.push({ kind: 'tool', name: evt.name, ok: !!evt.ok, summary: evt.summary || '' });
                    scheduleRender();
                }
                break;
            case 'approval_requested':
                var em = ensureAssistant();
                em.pending = false;
                var entry = {
                    kind: 'approval',
                    actionId: evt.actionId,
                    tool: evt.tool,
                    summary: evt.summary || evt.tool,
                    details: evt.details || '',
                    expiresAt: evt.expiresAt,
                    status: 'pending'
                };
                em.tools.push(entry);
                ensureConversationAssociation(entry.actionId, entry);
                showBanner('info', 'Action proposed — review the details and Approve or Cancel below.');
                scheduleRender();
                break;
            case 'approval_resolved':
                var found = null;
                state.messages.forEach(function (mm) {
                    (mm.tools || []).forEach(function (t) {
                        if (t.kind === 'approval' && t.actionId === evt.actionId) found = t;
                    });
                });
                if (!found && options.approvalEntry) found = options.approvalEntry;
                if (found) {
                    found.status = evt.approved ? 'approved' : 'denied';
                    if (!evt.approved) found.resultSummary = 'Cancelled — no changes made.';
                }
                if (!evt.approved) {
                    if (state.notice && state.notice.kind === 'info') state.notice = null;
                }
                scheduleRender();
                break;
            case 'error':
                var errm = ensureAssistant();
                errm.error = evt.message || 'Assistant error';
                errm.pending = false;
                scheduleRender();
                break;
            case 'done':
                if (state.currentAssistant) {
                    state.currentAssistant.pending = false;
                }
                if (evt.awaitingApproval) {
                    // keep the info banner visible; buttons become enabled after stream ends
                }
                scheduleRender();
                break;
        }
    }

    function stopStream() {
        if (state.abort) {
            try { state.abort.abort(); } catch (e) { }
        }
    }

    async function clearChat() {
        if (state.busy) stopStream();
        var cid = state.conversationId;
        state.messages = [];
        state.conversationId = null;
        state.currentAssistant = null;
        state.approvalEntries.clear();
        state.notice = null;
        renderAll();
        if (cid) {
            try {
                await fetch('/api/assistant/reset', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': csrfToken() },
                    body: JSON.stringify({ conversationId: cid })
                });
            } catch (e) { }
        }
        updateWarnings();
    }

    function init() {
        bindDom();
        document.addEventListener('keydown', function (e) {
            if (e.key === 'Escape' && state.open && els.panel && !els.panel.classList.contains('assistant-hidden')) {
                toggleOpen(false);
            }
        });
        document.addEventListener('htmx:afterSettle', function () {
            setTimeout(bindDom, 0);
        });
        document.addEventListener('htmx:afterSwap', function () {
            setTimeout(bindDom, 0);
        });
    }

    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', init);
    else init();
})();
