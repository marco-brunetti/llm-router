// Playground unified chat / audio / image UI. IIFE so it re-runs on htmx navigation.
(function () {
    const $ = id => document.getElementById(id);
    const transcript = $('pgTranscript');
    const presetSelect = $('pgPreset');
    const SETTINGS_KEY = 'playground.settings';
    const DRAFTS_KEY = 'playground.drafts';
    const CONVERSATIONS_KEY = 'playground.conversations';
    const CONVERSATIONS_VERSION = 1;
    const MAX_STORAGE_CHARS = 1500000;       // ~1.5 MB JSON budget for all saved conversations
    const MAX_CONVERSATIONS = 40;
    const MAX_ENTRIES_PER_CONVERSATION = 80;
    const MAX_HISTORY_MESSAGES = 100;
    const MAX_TEXT_CHARS = 100000;
    const MAX_PREVIEW_CHARS = 20000;
    const MAX_ARTIFACT_PREVIEW_TOTAL = 40000;
    const MAX_WORDS = 1500;
    const MAX_SEGMENTS = 500;
    const MAX_SPEAKER_TURNS = 100;
    const newId = () => crypto.randomUUID?.() ??
        '10000000-1000-4000-8000-100000000000'.replace(/[018]/g, c => (c ^ crypto.getRandomValues(new Uint8Array(1))[0] & 15 >> c / 4).toString(16));

    const state = {
        presets: [],
        byId: new Map(),
        mode: 'chat',
        selected: null,
        chatBusy: false,
        audioBusy: false,
        imageBusy: false,
        abort: null,
        audioCaps: null,
        audioCapsLoadedFor: null,
        chatAttachments: [],
        history: [],
        sessionResults: [],
        sessionId: newId(),
        lastByMode: {},
        loadPoll: null,
        lastAudio: null,
        lastImage: null,
        liveAudio: null,
        busyTimer: null,
        audioVoicesFor: null,
        audioVoicesLoadingFor: null,
        audioCapsLoadingFor: null,
        draftLoadedFor: null,
        pendingAudioOutput: null,
        entries: [],
        conversationKey: null,
        conversationMeta: null,
        restoring: false,
        persistTimer: null,
        benchCases: [],
        benchCasesById: new Map(),
        benchPending: null,
    };

    const MODE_META = {
        chat: { label: 'Chat', help: 'Chat and vision models. Attach images (and audio if the model accepts it).' },
        music: { label: 'Music', help: 'ACE-style music generation: description, lyrics, output, generation settings, score options and a final WAV download.' },
        speech: { label: 'Speech', help: 'Text to speech and voice cloning. Upload a reference clip for cloning models.' },
        transcribe: { label: 'Transcribe', help: 'Upload audio and transcribe it. Word timestamps, segments and speaker turns appear when the model returns them.' },
        audio: { label: 'Audio → Audio', help: 'Voice conversion, audio editing, separation and other audio-to-audio tasks.' },
        image: { label: 'Image / Video', help: 'Image and video generation presets (stable-diffusion.cpp).' },
    };

    const MODE_ORDER = ['chat', 'music', 'speech', 'transcribe', 'audio', 'image'];
    const QUICK_PROMPTS = [
        { title: 'Quick check', hint: 'Short reply — sanity check and TTFT', text: 'Reply with one short sentence confirming you are working.' },
        { title: 'Long generation', hint: '~600 words — generation speed', text: 'Write a detailed explanation, about 600 words, of how CPU caches work: cache lines, associativity, write policies, and why cache misses are expensive.' },
        { title: 'Code', hint: 'Structured output — typical coding use', text: 'Write a Python function that merges overlapping intervals, with type hints, a docstring, and a few pytest tests.' },
    ];

    const MUSIC_EXAMPLES = {
        indie: {
            description: 'An English indie pop song with a clear warm lead vocal, acoustic guitar, piano, bass and steady drums. Sing the supplied lyrics in order with verse and chorus sections. A flowing melody and a consistent mid-tempo groove.',
            lyrics: '[Verse]\nMorning light across the water\nWe follow the river home\n\n[Chorus]\nLight beside the water\nSing it back to me',
            instrumental: false,
        },
        piano: {
            description: 'An instrumental piano trio with warm upright bass, brushed drums and a clear flowing piano melody, relaxed jazz, studio recording.',
            lyrics: '',
            instrumental: true,
        },
        synth: {
            description: 'An instrumental synthwave drive track with warm analog pads, a pulsing arpeggio, tight electronic drums and a hopeful night-drive melody.',
            lyrics: '',
            instrumental: true,
        },
    };

    // Fallback params for ACE Music so the Music controls are available before the first
    // model load. The loaded audio.cpp model's /v1/models?include_params=true response replaces
    // it with the exact runtime contract (newer builds may add options).
    const ACE_FALLBACK_PARAMS = [
        { name: 'lyrics', type: 'string', description: 'Lyrics with optional section labels; empty selects instrumental music.', default: '' },
        { name: 'stop_after', type: 'enum', description: 'Generate a new ABC score, export semantic codes, or render audio.', values: ['abc', 'semantic', 'audio'], default: 'audio' },
        { name: 'export_semantic', type: 'bool', description: 'Include semantic.json alongside the audio.', default: false },
        { name: 'duration_sec', type: 'float', description: 'Requested music duration in seconds.', min: 0.08, max: 600, default: 30 },
        { name: 'language', type: 'string', description: 'Lyric language code; auto or zxx for instrumental.', default: 'auto' },
        { name: 'abc', type: 'string', description: 'Supplied ABC notation to follow instead of generating a score.' },
        { name: 'abc_file', type: 'string', description: 'Read ABC notation from a server-local file.' },
        { name: 'generate_score', type: 'bool', description: 'Generate an ABC score before the music and return score.abc.', default: false },
        { name: 'stream_chunk_policy', type: 'enum', description: 'Streaming window policy.', values: ['fixed', 'grow'], default: 'fixed' },
        { name: 'stream_frames_per_event', type: 'int', description: 'Streaming render window in music frames (40 ms each).', min: 32, max: 768, default: 768 },
        { name: 'seed', type: 'int', description: 'Generation seed.', min: 0, max: 4294967295, default: 42 },
        { name: 'num_inference_steps', type: 'int', description: 'Flow solver intervals.', min: 1, default: 15 },
        { name: 'sampler_mode', type: 'enum', description: 'Flow integration method.', values: ['euler', 'ab3'], default: 'ab3' },
        { name: 'loop_depth', type: 'int', description: 'Number of visits to the shared language-model core.', min: 1, max: 3, default: 2 },
    ];

    const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
    const fmtMs = ms => ms == null ? '—' : ms >= 10000 ? `${(ms / 1000).toFixed(1)} s` : ms >= 1000 ? `${(ms / 1000).toFixed(2)} s` : `${Math.round(ms)} ms`;
    const fmtBytes = n => n == null ? '' : n >= 1024 * 1024 ? `${(n / (1024 * 1024)).toFixed(1)} MB` : `${Math.max(1, Math.round(n / 1024))} KB`;
    const fmtTps = v => v == null || !isFinite(v) ? '—' : `${v.toFixed(v >= 100 ? 0 : 1)} tok/s`;
    const avg = arr => arr.length ? arr.reduce((a, b) => a + b, 0) / arr.length : null;
    const chip = (label, value, title) =>
        `<span class="inline-flex items-baseline gap-1 px-2 py-0.5 rounded-md bg-gray-800/30 border border-gray-700/40"${title ? ` title="${esc(title)}"` : ''}>` +
        `<span class="text-text-secondary">${esc(label)}</span><span class="font-mono text-text-primary">${esc(value)}</span></span>`;
    const randomSeed = () => Math.floor(Math.random() * 4294967295);
    const busy = () => state.chatBusy || state.audioBusy || state.imageBusy;

    // ---------- Markdown ----------
    function renderMarkdown(src) {
        const blocks = [];
        src = (src || '').replace(/```([^\n`]*)\n([\s\S]*?)(?:```|$)/g, (_, lang, code) => {
            blocks.push(`<div class="pg-code relative my-2"><div class="flex items-center justify-between px-3 py-1 text-[11px] text-text-secondary bg-gray-800/40 rounded-t-lg border border-gray-700/40 border-b-0"><span>${esc(lang.trim() || 'code')}</span><button type="button" class="pg-copy-code hover:text-neon-cyan">Copy</button></div>` +
                `<pre class="overflow-x-auto text-xs font-mono p-3 bg-black/30 rounded-b-lg border border-gray-700/40"><code>${esc(code.replace(/\n$/, ''))}</code></pre></div>`);
            return `\u0000${blocks.length - 1}\u0000`;
        });
        const inline = s => esc(s)
            .replace(/`([^`]+)`/g, '<code class="font-mono text-[0.85em] px-1 py-0.5 rounded bg-gray-800/50">$1</code>')
            .replace(/\*\*([^*]+)\*\*/g, '<strong>$1</strong>')
            .replace(/(^|[^*\w])\*([^*\n]+)\*(?!\w)/g, '$1<em>$2</em>')
            .replace(/\[([^\]]+)\]\((https?:\/\/[^)\s]+)\)/g, '<a href="$2" target="_blank" rel="noopener noreferrer" class="text-neon-cyan underline">$1</a>');
        const out = []; let list = null; let para = [];
        const flushPara = () => { if (para.length) { out.push(`<p class="my-2">${para.map(inline).join('<br>')}</p>`); para = []; } };
        const flushList = () => { if (list) { out.push(`<${list.tag} class="my-2 pl-5 ${list.tag === 'ul' ? 'list-disc' : 'list-decimal'} space-y-0.5">${list.items.map(i => `<li>${inline(i)}</li>`).join('')}</${list.tag}>`); list = null; } };
        for (const line of src.split('\n')) {
            const code = line.match(/^\u0000(\d+)\u0000$/);
            const heading = line.match(/^(#{1,4})\s+(.*)$/);
            const ul = line.match(/^\s*[-*+]\s+(.*)$/);
            const ol = line.match(/^\s*\d+[.)]\s+(.*)$/);
            const quote = line.match(/^>\s?(.*)$/);
            if (code) { flushPara(); flushList(); out.push(blocks[+code[1]]); }
            else if (heading) { flushPara(); flushList(); out.push(`<p class="mt-3 mb-1 font-semibold ${heading[1].length <= 2 ? 'text-base' : ''}">${inline(heading[2])}</p>`); }
            else if (ul || ol) {
                flushPara(); const tag = ul ? 'ul' : 'ol'; if (list && list.tag !== tag) flushList();
                list ??= { tag, items: [] }; list.items.push((ul ?? ol)[1]);
            }
            else if (quote) { flushPara(); flushList(); out.push(`<blockquote class="my-2 pl-3 border-l-2 border-gray-600 text-text-secondary">${inline(quote[1])}</blockquote>`); }
            else if (/^\s*([-*_])\1{2,}\s*$/.test(line)) { flushPara(); flushList(); out.push('<hr class="my-3 border-gray-700/50">'); }
            else if (line.trim() === '') { flushPara(); flushList(); }
            else { flushList(); para.push(line); }
        }
        flushPara(); flushList();
        return out.join('');
    }

    // ---------- Presets / modes ----------
    function modeOfPreset(p) {
        if (!p) return 'chat';
        if (p.modality === 'image') return 'image';
        if (p.modality === 'audio') {
            switch (p.audioKind) {
                case 'Music': return 'music';
                case 'Speech': return 'speech';
                case 'Transcription': return 'transcribe';
                default: return 'audio';
            }
        }
        return 'chat';
    }

    function badgesFor(p) {
        const badges = [];
        const mode = modeOfPreset(p);
        if (mode === 'music') badges.push(['Music', 'bg-amber-500/10 text-amber-600 dark:text-amber-300 border-amber-500/30']);
        else if (mode === 'speech') badges.push([p.task === 'clon' ? 'Clone' : 'Speech', 'bg-sky-500/10 text-sky-600 dark:text-sky-300 border-sky-500/30']);
        else if (mode === 'transcribe') badges.push(['Transcribe', 'bg-purple-500/10 text-purple-600 dark:text-purple-300 border-purple-500/30']);
        else if (mode === 'audio') badges.push(['Audio→Audio', 'bg-emerald-500/10 text-emerald-600 dark:text-emerald-300 border-emerald-500/30']);
        else if (mode === 'image') badges.push(['Image / Video', 'bg-pink-500/10 text-pink-600 dark:text-pink-300 border-pink-500/30']);
        else if (p.supportsVision) badges.push(['Vision', 'bg-cyan-500/10 text-cyan-600 dark:text-cyan-300 border-cyan-500/30']);
        else badges.push(['Chat', 'bg-gray-500/10 text-text-secondary border-gray-600']);
        if (p.modality === 'audio' && p.family) badges.push([p.family, 'bg-gray-500/10 text-text-secondary border-gray-600']);
        if (p.loaded) badges.push(['Loaded', 'bg-emerald-500/10 text-emerald-600 dark:text-emerald-300 border-emerald-500/30']);
        return badges;
    }

    function badgeHtml(p, limit = 99) {
        return badgesFor(p).slice(0, limit).map(([text, cls]) =>
            `<span class="text-[10px] px-1.5 py-0.5 rounded border whitespace-nowrap ${cls}">${esc(text)}</span>`).join(' ');
    }

    function localStorageSettings() {
        try { return JSON.parse(localStorage.getItem(SETTINGS_KEY) || '{}') || {}; } catch { return {}; }
    }

    function allDrafts() {
        try { return JSON.parse(localStorage.getItem(DRAFTS_KEY) || '{}') || {}; } catch { return {}; }
    }

    function saveDrafts(drafts) {
        try { localStorage.setItem(DRAFTS_KEY, JSON.stringify(drafts)); } catch { }
    }

    // ---------- Conversation persistence ----------
    function conversationKey(presetId, mode) {
        return `${presetId}::${mode}`;
    }

    function capStr(value, max) {
        const s = value == null ? '' : String(value);
        return s.length <= max ? s : s.slice(0, max) + '…';
    }

    function looksLikeBase64Payload(s) {
        if (typeof s !== 'string' || !s) return false;
        if (/^data:[^,]*;base64,/i.test(s)) return true;
        if (s.length >= 512 && /^[A-Za-z0-9+/=\s]+$/.test(s)) return true;
        return false;
    }

    function safeUrl(value) {
        if (typeof value !== 'string') return '';
        const s = value.trim();
        if (!s || s.length > 4096) return '';
        if (/^(data|blob|javascript):/i.test(s)) return '';
        if (/base64,/i.test(s)) return '';
        if (!s.startsWith('/') && !/^https?:\/\//i.test(s)) return '';
        return s;
    }

    function readConversations() {
        try {
            const parsed = JSON.parse(localStorage.getItem(CONVERSATIONS_KEY) || 'null');
            if (parsed && typeof parsed === 'object' && parsed.conversations && typeof parsed.conversations === 'object' && !Array.isArray(parsed.conversations)) {
                return parsed;
            }
        } catch { }
        return { v: CONVERSATIONS_VERSION, conversations: {} };
    }

    function serializedConversationsSize(map) {
        try { return JSON.stringify({ v: CONVERSATIONS_VERSION, conversations: map }).length; }
        catch { return Infinity; }
    }

    function trimConversations(map, target, preserveKey) {
        if (serializedConversationsSize(map) <= target) return false;
        if (Object.keys(map).length > 1) {
            const otherKeys = Object.keys(map).filter(k => k !== preserveKey);
            if (otherKeys.length) {
                otherKeys.sort((a, b) => (map[a]?.updatedAt || 0) - (map[b]?.updatedAt || 0));
                delete map[otherKeys[0]];
                return true;
            }
        }
        let bestKey = null, bestLen = -1;
        for (const [key, conv] of Object.entries(map)) {
            if (!Array.isArray(conv.entries) || !conv.entries.length) continue;
            const len = JSON.stringify(conv.entries).length;
            if (len > bestLen) { bestLen = len; bestKey = key; }
        }
        if (bestKey) {
            const conv = map[bestKey];
            conv.entries.shift();
            if (Array.isArray(conv.history) && conv.history.length > conv.entries.length * 2 + 4) conv.history.shift();
            return true;
        }
        for (const conv of Object.values(map)) {
            if (Array.isArray(conv.history) && conv.history.length) { conv.history.shift(); return true; }
        }
        for (const conv of Object.values(map)) {
            if (Array.isArray(conv.sessionResults) && conv.sessionResults.length) { conv.sessionResults.shift(); return true; }
        }
        for (const key of Object.keys(map)) {
            delete map[key];
            return true;
        }
        return false;
    }

    function writeConversations(data, preserveKey = null) {
        const map = data.conversations;
        const keys = Object.keys(map);
        if (keys.length > MAX_CONVERSATIONS) {
            const removable = keys.filter(k => k !== preserveKey).sort((a, b) => (map[a]?.updatedAt || 0) - (map[b]?.updatedAt || 0));
            for (const k of removable.slice(0, keys.length - MAX_CONVERSATIONS)) delete map[k];
        }
        let target = MAX_STORAGE_CHARS;
        for (let attempt = 0; attempt < 1000; attempt++) {
            let json;
            try { json = JSON.stringify({ v: CONVERSATIONS_VERSION, conversations: map }); }
            catch { return false; }
            if (json.length <= target) {
                try { localStorage.setItem(CONVERSATIONS_KEY, json); return true; }
                catch {
                    target = Math.max(0, Math.floor(json.length * 0.75));
                    if (!trimConversations(map, target, preserveKey)) return false;
                    continue;
                }
            }
            if (!trimConversations(map, target, preserveKey)) return false;
        }
        return false;
    }

    function sanitizeJsonValue(value, depth = 0, limits = {}) {
        const maxString = limits.maxString ?? 4000;
        const maxArray = limits.maxArray ?? 500;
        const maxDepth = limits.maxDepth ?? 8;
        const maxKeys = limits.maxKeys ?? 60;
        if (value == null) return undefined;
        if (typeof value === 'string') return looksLikeBase64Payload(value) ? '[omitted]' : capStr(value, maxString);
        if (typeof value === 'number') return Number.isFinite(value) ? value : null;
        if (typeof value === 'boolean') return value;
        if (depth >= maxDepth) return '[truncated]';
        if (Array.isArray(value)) return value.slice(0, maxArray).map(v => sanitizeJsonValue(v, depth + 1, limits));
        if (typeof value === 'object') {
            const out = {};
            let count = 0;
            for (const [k, v] of Object.entries(value)) {
                if (count >= maxKeys) break;
                if (/^(data|b64|b64_json|base64|payload|audio|audio_b64|raw_audio|image_b64|video_b64)$/i.test(k) || /base64/i.test(k)) continue;
                const sv = sanitizeJsonValue(v, depth + 1, limits);
                if (sv !== undefined) { out[k] = sv; count++; }
            }
            return out;
        }
        return null;
    }

    function sanitizeMediaList(media) {
        if (!Array.isArray(media)) return [];
        return media.slice(0, 32).map(m => {
            if (!m || typeof m !== 'object') return null;
            const out = sanitizeJsonValue(m, 0, { maxString: 500, maxArray: 10, maxDepth: 2, maxKeys: 24 }) || {};
            const url = safeUrl(out.url);
            const downloadUrl = safeUrl(out.downloadUrl);
            if (url) out.url = url; else delete out.url;
            if (downloadUrl) out.downloadUrl = downloadUrl; else delete out.downloadUrl;
            return (out.url || out.downloadUrl) ? out : null;
        }).filter(Boolean);
    }

    function sanitizeArtifacts(artifacts) {
        if (!Array.isArray(artifacts)) return [];
        let totalPreview = 0;
        return artifacts.slice(0, 64).map(a => {
            if (!a || typeof a !== 'object') return null;
            const out = {
                id: capStr(a.id ?? a.kind ?? 'artifact', 200),
                kind: capStr(a.kind ?? '', 100),
                mime: capStr(a.mime ?? '', 120),
            };
            const url = safeUrl(a.url); if (url) out.url = url;
            const downloadUrl = safeUrl(a.downloadUrl); if (downloadUrl) out.downloadUrl = downloadUrl;
            if (typeof a.preview === 'string' && a.preview) {
                const remaining = MAX_ARTIFACT_PREVIEW_TOTAL - totalPreview;
                if (remaining > 0) {
                    out.preview = capStr(a.preview, Math.min(MAX_PREVIEW_CHARS, remaining));
                    totalPreview += out.preview.length;
                } else {
                    out.preview = '…[preview omitted: storage limit]';
                }
            }
            if (a.error) out.error = capStr(a.error, 2000);
            if (Number.isFinite(a.bytes)) out.bytes = a.bytes;
            return (out.url || out.downloadUrl || out.preview || out.error) ? out : null;
        }).filter(Boolean);
    }

    function sanitizeAudioResultData(data) {
        if (!data || typeof data !== 'object') return null;
        const out = {
            kind: capStr(data.kind ?? '', 80),
            task: capStr(data.task ?? '', 80),
            server: capStr(data.server ?? '', 200),
            text: typeof data.text === 'string' ? capStr(data.text, MAX_TEXT_CHARS) : '',
            media: sanitizeMediaList(data.media),
            artifacts: sanitizeArtifacts(data.artifacts),
            coldStart: !!data.coldStart,
        };
        if (!out.media.length) {
            const url = safeUrl(data.url);
            if (url) {
                out.url = url;
                out.mediaId = capStr(data.mediaId ?? '', 100);
                out.mime = capStr(data.mime ?? '', 120);
                const downloadUrl = safeUrl(data.downloadUrl); if (downloadUrl) out.downloadUrl = downloadUrl;
                if (Number.isFinite(data.sampleRate)) out.sampleRate = data.sampleRate;
                if (Number.isFinite(data.channels)) out.channels = data.channels;
            }
        }
        if (data.timing && typeof data.timing === 'object') out.timing = sanitizeJsonValue(data.timing, 0, { maxString: 1000, maxArray: 100, maxDepth: 4, maxKeys: 40 });
        if (data.words != null) out.words = sanitizeJsonValue(data.words, 0, { maxString: 2000, maxArray: MAX_WORDS, maxDepth: 6, maxKeys: 30 });
        if (data.segments != null) out.segments = sanitizeJsonValue(data.segments, 0, { maxString: 4000, maxArray: MAX_SEGMENTS, maxDepth: 6, maxKeys: 30 });
        if (data.speakerTurns != null) out.speakerTurns = sanitizeJsonValue(data.speakerTurns, 0, { maxString: 4000, maxArray: MAX_SPEAKER_TURNS, maxDepth: 6, maxKeys: 30 });
        if (data.customSchemaOutput != null) {
            const sanitized = sanitizeJsonValue(data.customSchemaOutput, 0, { maxString: 4000, maxArray: 200, maxDepth: 8, maxKeys: 60 });
            try {
                out.customSchemaOutput = JSON.stringify(sanitized).length <= 60000 ? sanitized : '[custom output truncated: storage limit]';
            } catch { out.customSchemaOutput = '[custom output truncated: storage limit]'; }
        }
        if (Number.isFinite(data.loadMs)) out.loadMs = data.loadMs;
        if (Number.isFinite(data.totalMs)) out.totalMs = data.totalMs;
        return out;
    }

    function sanitizeImageResultData(data) {
        if (!data || typeof data !== 'object') return null;
        const out = {
            kind: capStr(data.kind ?? '', 80),
            media: sanitizeMediaList(data.media),
            coldStart: !!data.coldStart,
        };
        if (Number.isFinite(data.totalMs)) out.totalMs = data.totalMs;
        if (Number.isFinite(data.generationMs)) out.generationMs = data.generationMs;
        if (Number.isFinite(data.loadMs)) out.loadMs = data.loadMs;
        if (!out.media.length && data.result != null) {
            out.result = sanitizeJsonValue(data.result, 0, { maxString: MAX_PREVIEW_CHARS, maxArray: 32, maxDepth: 8, maxKeys: 60 });
        }
        return out;
    }

    function sanitizeEntry(entry) {
        if (!entry || typeof entry !== 'object') return null;
        if (entry.type === 'user') {
            return {
                type: 'user',
                text: capStr(entry.text ?? '', MAX_TEXT_CHARS),
                attachments: (Array.isArray(entry.attachments) ? entry.attachments : []).slice(0, 16).map(a => ({
                    kind: a?.kind === 'image' ? 'image' : 'audio',
                    name: capStr(a?.name || '', 300),
                    size: Number.isFinite(a?.size) ? a.size : 0,
                })),
            };
        }
        if (entry.type === 'assistant') {
            const out = {
                type: 'assistant',
                caption: capStr(entry.caption ?? '', 500),
                content: capStr(entry.content ?? '', MAX_TEXT_CHARS),
                contentMode: entry.contentMode === 'plain' ? 'plain' : 'markdown',
                reasoning: capStr(entry.reasoning ?? '', MAX_TEXT_CHARS),
                reasoningDone: !!entry.reasoningDone,
                error: capStr(entry.error ?? '', 2000),
                statsHtml: capStr(entry.statsHtml ?? '', 4000),
            };
            if (entry.resultType === 'audio' && entry.resultData) {
                out.resultType = 'audio';
                out.resultData = sanitizeAudioResultData(entry.resultData);
            } else if (entry.resultType === 'image' && entry.resultData) {
                out.resultType = 'image';
                out.resultData = sanitizeImageResultData(entry.resultData);
            } else if (entry.mediaHtml && !looksLikeBase64Payload(entry.mediaHtml)) {
                out.mediaHtml = capStr(entry.mediaHtml, 200000);
            }
            return out;
        }
        return null;
    }

    function sanitizeHistory(history) {
        return (Array.isArray(history) ? history : []).slice(-MAX_HISTORY_MESSAGES).map(h => {
            if (!h || typeof h !== 'object') return null;
            if (h.role === 'user') {
                return {
                    role: 'user',
                    content: capStr(h.content ?? '', MAX_TEXT_CHARS),
                    attachments: (Array.isArray(h.attachments) ? h.attachments : []).slice(0, 16).map(a => ({
                        kind: a?.kind === 'image' ? 'image' : 'audio',
                        name: capStr(a?.name || '', 300),
                        size: Number.isFinite(a?.size) ? a.size : 0,
                    })),
                };
            }
            if (h.role === 'assistant') return { role: 'assistant', content: capStr(h.content ?? '', MAX_TEXT_CHARS) };
            return null;
        }).filter(Boolean);
    }

    function sanitizeSessionResults(results) {
        return (Array.isArray(results) ? results : []).slice(-200).map(r => ({
            error: r?.error ? capStr(r.error, 500) : undefined,
            coldStart: !!r?.coldStart,
            ttftMs: Number.isFinite(r?.ttftMs) ? r.ttftMs : null,
            promptTps: Number.isFinite(r?.promptTps) ? r.promptTps : null,
            genTps: Number.isFinite(r?.genTps) ? r.genTps : null,
            totalMs: Number.isFinite(r?.totalMs) ? r.totalMs : null,
        }));
    }

    function schedulePersist(delay = 400) {
        if (state.restoring || !state.conversationKey) return;
        if (state.persistTimer) clearTimeout(state.persistTimer);
        state.persistTimer = setTimeout(() => {
            state.persistTimer = null;
            persistCurrentConversation();
        }, delay);
    }

    function persistCurrentConversation() {
        if (state.restoring) return;
        if (state.persistTimer) { clearTimeout(state.persistTimer); state.persistTimer = null; }
        const key = state.conversationKey;
        if (!key) return;
        const meta = state.conversationMeta || {};
        const data = readConversations();
        const entries = state.entries.slice(-MAX_ENTRIES_PER_CONVERSATION).map(sanitizeEntry).filter(Boolean);
        const history = sanitizeHistory(state.history);
        if (!entries.length && !history.length) {
            if (data.conversations[key]) {
                delete data.conversations[key];
                writeConversations(data);
            }
            return;
        }
        data.conversations[key] = {
            presetId: meta.presetId || key.split('::')[0],
            mode: meta.mode || key.split('::')[1] || 'chat',
            sessionId: state.sessionId,
            updatedAt: Date.now(),
            history,
            entries,
            sessionResults: sanitizeSessionResults(state.sessionResults),
        };
        writeConversations(data, key);
    }

    function clearCurrentConversation() {
        if (state.persistTimer) { clearTimeout(state.persistTimer); state.persistTimer = null; }
        const key = state.conversationKey;
        if (key) {
            const data = readConversations();
            if (data.conversations[key]) {
                delete data.conversations[key];
                writeConversations(data);
            }
        }
        state.entries = [];
        state.history = [];
        state.sessionResults = [];
        state.sessionId = newId();
    }

    function resetComposerForNewChat() {
        state.chatAttachments = [];
        if ($('pgChatFiles')) $('pgChatFiles').value = '';
        refreshChatAttachments();
        if ($('pgInput')) $('pgInput').value = '';
        syncChatSend();
        state.lastAudio = null;
        state.lastImage = null;
        updateAudioRerunState();
        updateImageRerunState();
        const p = state.selected;
        if (!p) return;
        const drafts = allDrafts();
        if (Object.prototype.hasOwnProperty.call(drafts, p.id)) {
            delete drafts[p.id];
            saveDrafts(drafts);
        }
        const mode = modeOfPreset(p);
        if (mode === 'image') {
            resetImageInputs();
            resetImageFiles();
            const status = $('pgImageStatus');
            if (status) { status.textContent = ''; delete status.dataset.base; }
            const preview = $('pgImagePreview');
            if (preview) preview.innerHTML = '';
            updateImagePanel();
        } else if (isAudioMode(mode)) {
            resetAudioInputs();
            resetAudioFiles();
            if (state.audioCaps) renderAudioParams();
            updateAudioPanel();
            const status = $('pgAudioStatus');
            if (status) status.textContent = '';
        }
        updateAudioRerunState();
        updateImageRerunState();
    }

    function restoreConversation(record) {
        state.restoring = true;
        try {
            state.entries = Array.isArray(record.entries) ? record.entries.filter(e => e && (e.type === 'user' || e.type === 'assistant')) : [];
            state.history = Array.isArray(record.history) ? record.history.filter(h => h && (h.role === 'user' || h.role === 'assistant')).map(h => ({
                role: h.role,
                content: typeof h.content === 'string' ? h.content : '',
                attachments: Array.isArray(h.attachments) ? h.attachments.map(a => ({
                    kind: a?.kind === 'image' ? 'image' : 'audio',
                    name: a?.name || '',
                    size: Number.isFinite(a?.size) ? a.size : 0,
                })) : [],
            })) : [];
            state.sessionResults = Array.isArray(record.sessionResults) ? record.sessionResults.slice() : [];
            state.sessionId = typeof record.sessionId === 'string' && record.sessionId ? record.sessionId : newId();
            transcript.innerHTML = '';
            for (const entry of state.entries) {
                if (entry.type === 'user') {
                    addUserBubble(entry.text || '', Array.isArray(entry.attachments) ? entry.attachments : [], { record: false, entry });
                } else {
                    const bubble = addAssistantBubble(entry.caption || '', { record: false, entry });
                    if (entry.resultType === 'audio' && entry.resultData) {
                        renderAudioResult(bubble, entry.resultData, entry.resultData.text ? '' : (entry.content || ''));
                        if (entry.error) bubble.setError(entry.error);
                    } else if (entry.resultType === 'image' && entry.resultData) {
                        renderImageResult(bubble, entry.resultData);
                        if (entry.error) bubble.setError(entry.error);
                    } else {
                        if (entry.contentMode === 'plain') bubble.setPlainContent(entry.content || '');
                        else bubble.setContent(entry.content || '');
                        if (entry.reasoning) bubble.setReasoning(entry.reasoning, entry.reasoningDone !== false);
                        if (entry.error) bubble.setError(entry.error);
                        if (entry.statsHtml) bubble.setStats(entry.statsHtml);
                        if (entry.mediaHtml) bubble.addMedia(entry.mediaHtml);
                    }
                }
            }
        } finally {
            state.restoring = false;
        }
        if (transcript.children.length) scrollToEnd(true);
    }

    function syncConversationForSelection(p) {
        if (!p) return;
        const key = conversationKey(p.id, modeOfPreset(p));
        if (state.conversationKey === key) return;
        if (state.conversationKey) persistCurrentConversation();
        state.conversationKey = key;
        state.conversationMeta = { presetId: p.id, mode: modeOfPreset(p) };
        const record = readConversations().conversations[key];
        if (record && ((Array.isArray(record.entries) && record.entries.length) || (Array.isArray(record.history) && record.history.length))) {
            restoreConversation(record);
        } else {
            state.entries = [];
            state.history = [];
            state.sessionResults = [];
            state.sessionId = newId();
            transcript.innerHTML = '';
        }
        updateSummary();
        syncTranscriptVisibility();
    }

    const IMAGE_FIELDS = [
        ['prompt', 'pgImagePrompt'], ['negative', 'pgImageNegative'], ['width', 'pgImageWidth'],
        ['height', 'pgImageHeight'], ['steps', 'pgImageSteps'], ['cfg', 'pgImageCfg'], ['sampler', 'pgImageSampler'],
        ['scheduler', 'pgImageScheduler'], ['seed', 'pgImageSeed'], ['kind', 'pgImageKind'], ['batch', 'pgImageBatch'],
        ['frames', 'pgImageFrames'], ['fps', 'pgImageFps'], ['advanced', 'pgImageAdvanced'],
    ];

    const isAudioMode = mode => mode === 'music' || mode === 'speech' || mode === 'transcribe' || mode === 'audio';

    function resetAudioInputs() {
        for (const id of ['pgAudioText', 'pgAudioLyrics', 'pgAudioAbc', 'pgAudioRefText', 'pgAudioVoice', 'pgAudioLanguage', 'pgAudioAdvanced']) {
            const el = $(id); if (el) el.value = '';
        }
        const inst = $('pgAudioInstrumental'); if (inst) inst.checked = false;
        const count = $('pgAudioCount'); if (count) count.value = '1';
        const play = $('pgAudioPlayWhileGenerating'); if (play) play.checked = false;
        document.querySelectorAll('#pgAudioPanel [data-audio-param]').forEach(el => { el.value = ''; });
        const dyn = $('pgAudioDynamic'); if (dyn) dyn.innerHTML = '';
        const out = $('pgAudioOutput');
        if (out && Array.from(out.options).some(o => o.value === 'audio')) out.value = 'audio';
        if (state.audioCaps) state.audioCaps.output = 'audio';
        syncInstrumental();
    }

    function resetAudioFiles() {
        for (const [inputId, previewId] of [['pgAudioSourceFile', 'pgAudioSourcePreview'], ['pgAudioVoiceRefFile', 'pgAudioVoiceRefPreview'], ['pgAudioScoreFile', null]]) {
            const input = $(inputId); if (input) input.value = '';
            const preview = previewId ? $(previewId) : null; if (preview) preview.innerHTML = '';
        }
    }

    function resetImageInputs() {
        for (const id of ['pgImagePrompt', 'pgImageNegative', 'pgImageWidth', 'pgImageHeight', 'pgImageSteps', 'pgImageCfg',
            'pgImageSampler', 'pgImageScheduler', 'pgImageSeed', 'pgImageFrames', 'pgImageFps', 'pgImageAdvanced']) {
            const el = $(id); if (el) el.value = '';
        }
        const batch = $('pgImageBatch'); if (batch) batch.value = '1';
        const kind = $('pgImageKind');
        if (kind && Array.from(kind.options).some(o => o.value === 'image')) kind.value = 'image';
        syncImageKind();
    }

    function resetImageFiles() {
        for (const [inputId, previewId] of [['pgImageInit', 'pgImageInitPreview'], ['pgImageEnd', 'pgImageEndPreview']]) {
            const input = $(inputId); if (input) input.value = '';
            const preview = $(previewId); if (preview) { preview.innerHTML = ''; preview.classList.add('hidden'); }
        }
    }

    function saveDraftFor(p) {
        if (!p) return;
        const drafts = allDrafts();
        const d = {};
        const add = (key, el) => { if (el) d[key] = el.type === 'checkbox' ? el.checked : el.value; };
        const mode = modeOfPreset(p);
        if (isAudioMode(mode)) {
            add('text', $('pgAudioText'));
            add('lyrics', $('pgAudioLyrics'));
            add('instrumental', $('pgAudioInstrumental'));
            add('language', $('pgAudioLanguage'));
            add('abc', $('pgAudioAbc'));
            add('referenceText', $('pgAudioRefText'));
            add('voiceId', $('pgAudioVoice'));
            add('advanced', $('pgAudioAdvanced'));
            add('count', $('pgAudioCount'));
            add('output', $('pgAudioOutput'));
            add('playWhileGenerating', $('pgAudioPlayWhileGenerating'));
            d.params = {};
            document.querySelectorAll('#pgAudioPanel [data-audio-param]').forEach(el => {
                if (el.closest('.hidden')) return;
                d.params[el.dataset.audioParam] = el.value;
            });
        } else if (mode === 'image') {
            for (const [key, id] of IMAGE_FIELDS) add(key, $(id));
        }
        drafts[p.id] = d;
        saveDrafts(drafts);
        saveSettings();
    }

    function loadDraftFor(p) {
        if (!p) return;
        const d = allDrafts()[p.id] || null;
        const mode = modeOfPreset(p);
        const fresh = state.draftLoadedFor !== p.id;
        if (fresh) {
            state.draftLoadedFor = p.id;
            state.pendingAudioOutput = null;
            if (isAudioMode(mode)) { resetAudioInputs(); resetAudioFiles(); }
            else if (mode === 'image') { resetImageInputs(); resetImageFiles(); }
        }
        const set = (id, key) => {
            const el = $(id); if (!el || !d || d[key] === undefined) return;
            if (el.type === 'checkbox') el.checked = !!d[key]; else el.value = d[key] ?? '';
        };
        if (isAudioMode(mode)) {
            set('pgAudioText', 'text'); set('pgAudioLyrics', 'lyrics'); set('pgAudioInstrumental', 'instrumental');
            set('pgAudioLanguage', 'language'); set('pgAudioAbc', 'abc'); set('pgAudioRefText', 'referenceText');
            set('pgAudioVoice', 'voiceId'); set('pgAudioAdvanced', 'advanced'); set('pgAudioCount', 'count');
            set('pgAudioPlayWhileGenerating', 'playWhileGenerating');
            if (d && d.params) {
                document.querySelectorAll('#pgAudioPanel [data-audio-param]').forEach(el => {
                    const v = d.params[el.dataset.audioParam];
                    if (v !== undefined) el.value = v;
                });
            }
            const wanted = d?.output || '';
            if (wanted) state.pendingAudioOutput = { presetId: p.id, value: wanted };
            if (state.audioCaps) {
                const allowed = outputChoices().map(o => o.value);
                if (wanted && allowed.includes(wanted)) {
                    state.audioCaps.output = wanted;
                    state.pendingAudioOutput = null;
                } else if (!allowed.includes(state.audioCaps.output)) {
                    state.audioCaps.output = allowed[0]?.value || 'audio';
                }
            }
            syncInstrumental();
            renderAudioParams();
        } else if (mode === 'image') {
            for (const [key, id] of IMAGE_FIELDS) set(id, key);
            syncImageKind();
            if (imageCapsFor?.presetId === p.id && imageCapsFor.caps) renderImageCapabilities(imageCapsFor.caps);
        }
    }

    function saveSettings() {
        const s = localStorageSettings();
        s.preset = state.selected?.id || presetSelect.value;
        s.mode = state.mode;
        s.lastByMode = state.lastByMode;
        s.label = $('pgLabel')?.value ?? '';
        if (state.benchPending) {
            s.benchCase = state.benchPending.case;
            s.benchSubject = state.benchPending.subject || '';
        } else {
            s.benchCase = $('pgBenchCase')?.value ?? '';
            s.benchSubject = $('pgBenchSubject')?.value ?? '';
        }
        s.record = $('pgRecord')?.checked ?? true;
        s.system = $('pgSystem')?.value ?? '';
        s.repeat = $('pgRepeat')?.value ?? '1';
        s.params = {};
        document.querySelectorAll('[data-param]').forEach(el => s.params[el.id] = el.value);
        try { localStorage.setItem(SETTINGS_KEY, JSON.stringify(s)); } catch { }
    }

    function loadSettings() {
        const s = localStorageSettings();
        state.lastByMode = s.lastByMode || {};
        state.benchPending = s.benchCase ? { case: s.benchCase, subject: s.benchSubject || '' } : null;
        if ($('pgLabel')) $('pgLabel').value = s.label ?? '';
        if ($('pgRecord')) $('pgRecord').checked = s.record ?? true;
        if ($('pgSystem')) $('pgSystem').value = s.system ?? '';
        if ($('pgRepeat')) $('pgRepeat').value = s.repeat || 1;
        document.querySelectorAll('[data-param]').forEach(el => {
            if (s.params && s.params[el.id] !== undefined) el.value = s.params[el.id];
        });
        syncRepeatHint();
        syncOverrides();
    }

    // ---------- Benchmark case / subject selector ----------
    function initBenchmarkControls() {
        const caseSel = $('pgBenchCase');
        const subjectSel = $('pgBenchSubject');
        if (!caseSel || !subjectSel) return;
        const subjectWrap = $('pgBenchSubjectWrap');
        const labelInput = $('pgLabel');

        const currentCase = () => state.benchCasesById.get(caseSel.value) || null;

        function syncBenchLabel() {
            const c = currentCase();
            const subjectId = subjectSel.value;
            if (!c || !subjectId || !labelInput) return;
            const current = labelInput.value.trim();
            if (current === '' || current.startsWith('bench/')) {
                const next = `bench/${c.id}/${subjectId}`;
                if (labelInput.value !== next) {
                    labelInput.value = next;
                    saveSettings();
                }
            }
        }

        function populateSubjects(selectedSubject) {
            const c = currentCase();
            subjectSel.replaceChildren();
            const subjects = c && Array.isArray(c.subjects) ? c.subjects : [];
            if (!c || subjects.length === 0) {
                subjectWrap?.classList.add('hidden');
                return;
            }
            for (const s of subjects) {
                const opt = document.createElement('option');
                opt.value = s.id;
                opt.textContent = s.label || s.id;
                subjectSel.appendChild(opt);
            }
            subjectWrap?.classList.remove('hidden');
            if (selectedSubject && subjects.some(s => s.id === selectedSubject)) subjectSel.value = selectedSubject;
        }

        caseSel.addEventListener('change', () => {
            populateSubjects(null);
            if (!caseSel.value && labelInput && labelInput.value.trim().startsWith('bench/')) labelInput.value = '';
            syncBenchLabel();
            saveSettings();
        });
        subjectSel.addEventListener('change', () => {
            syncBenchLabel();
            saveSettings();
        });

        async function loadCases() {
            try {
                const resp = await fetch('/api/benchmarks/cases', { cache: 'no-store' });
                if (!resp.ok) return;
                const cases = await resp.json();
                if (!document.body.contains(caseSel)) return;
                state.benchCases = Array.isArray(cases)
                    ? cases.filter(c => c && c.kind === 'quality')
                    : [];
                state.benchCasesById = new Map(state.benchCases.map(c => [String(c.id), c]));

                const current = caseSel.value;
                caseSel.replaceChildren();
                const freeOpt = document.createElement('option');
                freeOpt.value = '';
                freeOpt.textContent = 'None (free label)';
                caseSel.appendChild(freeOpt);
                for (const c of state.benchCases) {
                    const opt = document.createElement('option');
                    opt.value = c.id;
                    opt.textContent = c.title ? `${c.title} (${c.id})` : c.id;
                    caseSel.appendChild(opt);
                }

                const pending = state.benchPending;
                state.benchPending = null;
                const wantedCase = (pending && pending.case) || current;
                if (wantedCase && state.benchCasesById.has(wantedCase)) {
                    caseSel.value = wantedCase;
                    populateSubjects(pending ? pending.subject : null);
                } else {
                    caseSel.value = '';
                    populateSubjects(null);
                }
                syncBenchLabel();
            } catch (e) {
                console.error('Failed to load benchmark cases', e);
            }
        }
        return loadCases();
    }

    async function fetchPresets() {
        try {
            const resp = await fetch('/api/playground/presets');
            if (!resp.ok) return;
            state.presets = await resp.json();
            state.byId = new Map(state.presets.map(p => [p.id, p]));
            renderModeTabs();
            populatePresetSelect();
            if (!$('pgPresetMenu')?.classList.contains('hidden')) renderPresetMenu();
        } catch (e) { console.error('Failed to load Playground presets', e); }
    }

    function availableModes() {
        const modes = new Set(state.presets.map(modeOfPreset));
        return MODE_ORDER.filter(m => modes.has(m));
    }

    function renderModeTabs() {
        const host = $('pgModes');
        if (!host) return;
        const modes = availableModes();
        if (!modes.includes(state.mode)) state.mode = modes[0] || 'chat';
        host.innerHTML = modes.map(m =>
            `<button type="button" role="tab" data-mode="${m}" aria-selected="${m === state.mode}" title="${esc(MODE_META[m].help)}" ` +
            `class="px-2.5 py-1 rounded-md text-xs font-medium transition-colors ${m === state.mode ? 'tint-cyan-20 text-neon-cyan border border-tint-cyan' : 'text-text-secondary hover:text-text-primary border border-transparent'}">${esc(MODE_META[m].label)}</button>`
        ).join('');
    }

    function populatePresetSelect() {
        const all = state.presets.slice().sort((a, b) => a.name.localeCompare(b.name));
        presetSelect.innerHTML = all.map(p => `<option value="${p.id}">${esc(p.name)}</option>`).join('');
        if (state.selected && all.some(p => p.id === state.selected.id)) presetSelect.value = state.selected.id;
    }

    function renderPresetMenu() {
        const host = $('pgPresetList');
        if (!host) return;
        const q = ($('pgPresetSearch')?.value || '').trim().toLowerCase();
        const groups = new Map();
        for (const p of state.presets) {
            const hay = `${p.name} ${p.serverName || ''} ${p.family || ''} ${p.engine || ''} ${p.task || ''} ${MODE_META[modeOfPreset(p)].label}`.toLowerCase();
            if (q && !hay.includes(q)) continue;
            const mode = modeOfPreset(p);
            if (!groups.has(mode)) groups.set(mode, []);
            groups.get(mode).push(p);
        }
        const parts = [];
        const groupOrder = [state.mode, ...MODE_ORDER.filter(m => m !== state.mode)];
        for (const mode of groupOrder) {
            const list = groups.get(mode);
            if (!list?.length) continue;
            parts.push(`<div class="px-1 pt-1 pb-0.5 text-[10px] uppercase tracking-wider text-text-secondary">${esc(MODE_META[mode].label)}</div>`);
            for (const p of list.sort((a, b) => (Number(!!b.isLastActive) - Number(!!a.isLastActive)) || a.name.localeCompare(b.name))) {
                const sel = state.selected?.id === p.id;
                parts.push(`<button type="button" role="option" aria-selected="${sel}" data-pick-preset="${p.id}" ` +
                    `class="w-full text-left px-2 py-1.5 rounded-lg border mb-0.5 transition-colors ${sel ? 'border-tint-cyan tint-cyan' : 'border-transparent hover:bg-gray-700/20'}">` +
                    `<div class="flex items-center gap-2"><span class="truncate text-sm text-text-primary flex-1">${esc(p.name)}</span>` +
                    `<span class="w-1.5 h-1.5 rounded-full shrink-0 ${p.loaded ? 'bg-emerald-400' : p.serverStatus === 'Error' ? 'bg-red-500' : 'bg-gray-600'}" title="${esc(p.loaded ? 'Loaded' : p.serverStatus || '')}"></span></div>` +
                    `<div class="flex flex-wrap gap-1 mt-1">${badgeHtml(p, 4)}<span class="text-[10px] text-text-secondary self-center">${esc(p.serverName || '')}</span></div>` +
                    `</button>`);
            }
        }
        host.innerHTML = parts.length ? parts.join('') : '<p class="p-3 text-xs text-text-secondary text-center">No models match.</p>';
        host.querySelectorAll('[data-pick-preset]').forEach(btn => btn.addEventListener('click', () => {
            selectPreset(btn.dataset.pickPreset);
            closePresetMenu();
        }));
    }

    function openPresetMenu() {
        $('pgPresetMenu')?.classList.remove('hidden');
        $('pgPresetButton')?.setAttribute('aria-expanded', 'true');
        renderPresetMenu();
        const selected = $('pgPresetList')?.querySelector('[aria-selected="true"]');
        selected?.scrollIntoView?.({ block: 'nearest' });
        $('pgPresetSearch')?.focus();
    }

    function closePresetMenu() {
        $('pgPresetMenu')?.classList.add('hidden');
        $('pgPresetButton')?.setAttribute('aria-expanded', 'false');
    }

    function selectPreset(id, { keepMenu = false } = {}) {
        const p = state.byId.get(id);
        if (!p) return;
        if (busy()) return;
        state.mode = modeOfPreset(p);
        state.selected = p;
        state.lastByMode[state.mode] = p.id;
        renderModeTabs();
        populatePresetSelect();
        presetSelect.value = p.id;
        if (!keepMenu) closePresetMenu();
        applyPresetSelection();
    }

    function switchMode(mode) {
        if (busy()) return;
        state.mode = mode;
        const inMode = state.presets.filter(p => modeOfPreset(p) === mode);
        const preferred = state.lastByMode[mode];
        const pick = inMode.find(p => p.id === preferred) || inMode.find(p => p.isLastActive) || inMode.find(p => p.loaded) || inMode[0];
        if (pick) selectPreset(pick.id); else { renderModeTabs(); updateModePanels(); }
    }

    function pickInitialPreset() {
        const params = new URLSearchParams(location.search);
        const urlId = params.get('presetId');
        const saved = localStorageSettings();
        const byIdLoose = id => id ? state.presets.find(p => p.id.toLowerCase() === String(id).toLowerCase()) : null;
        const pick = byIdLoose(urlId) ||
            state.presets.find(p => p.isLastActive) ||
            state.presets.find(p => p.loaded) ||
            byIdLoose(saved.preset) ||
            state.presets[0];
        if (!pick) return;
        state.mode = modeOfPreset(pick);
        state.selected = pick;
        state.lastByMode[state.mode] = pick.id;
        renderModeTabs();
        populatePresetSelect();
        presetSelect.value = pick.id;
        applyPresetSelection();
    }

    function applyPresetSelection() {
        const id = presetSelect.value;
        const p = state.byId.get(id) || state.presets.find(x => x.id === id) || null;
        if (!p) return;
        const previousId = state.selected?.id;
        state.selected = p;
        if (modeOfPreset(p) !== state.mode) state.mode = modeOfPreset(p);
        state.lastByMode[state.mode] = p.id;
        if (previousId && previousId !== p.id) {
            state.audioCaps = null;
            state.audioCapsLoadedFor = null;
            if (state.audioVoicesFor !== p.id) $('pgAudioVoiceList').innerHTML = '';
        }
        renderModeTabs();
        populatePresetSelect();
        presetSelect.value = p.id;
        applyPresetState(p);
        saveSettings();
    }

    function updatePresetButton(p) {
        if (!p) return;
        $('pgPresetButtonLabel').textContent = p.name;
        const badge = $('pgPresetButtonBadge');
        const b = badgesFor(p)[0];
        if (b) {
            badge.textContent = b[0];
            badge.className = `text-[10px] px-1.5 py-0.5 rounded border whitespace-nowrap ${b[1]}`;
        }
    }

    function applyPresetState(p) {
        if (!p) return;
        const status = $('pgPresetStatus');
        const loadBtn = $('pgLoad');
        updatePresetButton(p);
        if (p.loaded) {
            status.innerHTML = '<span class="w-2 h-2 rounded-full bg-neon-green"></span><span class="text-neon-green">Loaded</span>';
            loadBtn.classList.add('hidden');
        } else if (p.serverStatus === 'Starting') {
            status.innerHTML = '<span class="w-2 h-2 rounded-full bg-neon-magenta animate-pulse"></span><span class="text-neon-magenta">Loading…</span>';
            loadBtn.classList.add('hidden');
        } else if (p.serverStatus === 'Error') {
            status.innerHTML = '<span class="w-2 h-2 rounded-full bg-neon-red"></span><span class="text-neon-red">Error</span>';
            loadBtn.classList.remove('hidden');
            loadBtn.disabled = busy();
        } else {
            status.innerHTML = '<span class="w-2 h-2 rounded-full border border-neon-magenta"></span><span class="text-text-secondary">Not loaded</span>';
            loadBtn.classList.remove('hidden');
            loadBtn.disabled = busy();
        }
        status.title = p.loaded ? `Running on ${p.serverName}` : `The first action will load the model on ${p.serverName}`;
        const bits = [p.serverName, MODE_META[modeOfPreset(p)]?.label, p.family || p.engine, p.contextSize ? `${Number(p.contextSize).toLocaleString()} ctx` : null,
            p.parameterSize, p.quantization].filter(Boolean);
        $('pgPresetDetails').textContent = bits.join(' · ');

        const defaults = p.defaults || {};
        document.querySelectorAll('[data-param]').forEach(el => {
            const v = defaults[el.dataset.param];
            el.placeholder = v == null ? 'default' : `${v} (preset)`;
        });
        const reasoningSelect = $('pgReasoning');
        if (reasoningSelect) {
            const options = p.reasoningEffortOptions || [];
            $('pgReasoningWrap').classList.toggle('hidden', !options.length);
            const keep = reasoningSelect.value;
            const pd = defaults.reasoning_effort;
            reasoningSelect.innerHTML = `<option value="">Preset default${pd ? ` (${esc(pd)})` : ''}</option>` +
                options.map(o => `<option value="${esc(o)}">${esc(o)}</option>`).join('');
            reasoningSelect.value = options.includes(keep) ? keep : '';
        }
        syncOverrides();
        updateModePanels();
        const mode = state.mode;
        if (mode !== 'chat' && mode !== 'image') {
            loadDraftFor(p);
            if (p.loaded) loadAudioCapabilities();
            else {
                renderAudioParams();
                updateAudioPanel();
            }
            if (p.loaded && mode === 'speech') loadAudioVoices();
        } else if (mode === 'image') {
            loadDraftFor(p);
            updateImagePanel();
        }
        syncConversationForSelection(p);
        renderSessionInfo(p);
        renderEmptyState();
        syncChatSend();
        updateAudioRerunState();
        updateImageRerunState();
    }

    function syncTranscriptVisibility() {
        if (!transcript) return;
        const hasBubble = !!transcript.querySelector('.pg-bubble');
        transcript.classList.toggle('hidden', state.mode !== 'chat' && !hasBubble);
    }

    function updateModePanels() {
        const m = state.mode;
        $('pgForm').classList.toggle('hidden', m !== 'chat');
        $('pgSummary').classList.toggle('hidden', m !== 'chat');
        $('pgAudioPanel').classList.toggle('hidden', m === 'chat' || m === 'image');
        $('pgImagePanel').classList.toggle('hidden', m !== 'image');
        $('pgImageSettings')?.classList.toggle('hidden', m !== 'image');
        $('pgChatSettings').classList.toggle('hidden', m !== 'chat');
        $('pgModeSettings').classList.toggle('hidden', m === 'chat');
        $('pgModeSession').classList.toggle('hidden', m === 'chat' || !state.selected || modeOfPreset(state.selected) === 'chat');
        if ($('pgModeHelp')) $('pgModeHelp').textContent = MODE_META[m]?.help || '';
        if (m === 'audio' || m === 'music' || m === 'speech' || m === 'transcribe') updateAudioPanel();
        if (m === 'image') updateImagePanel();
        renderEmptyState();
        syncTranscriptVisibility();
    }

    function renderSessionInfo(p) {
        if (!p) return;
        const link = $('pgModeEditPreset');
        if (link) link.href = `/Features/Presets/Edit?Id=${p.id}`;
        const audioLink = $('pgAudioEditPreset');
        if (audioLink) audioLink.href = `/Features/Presets/Edit?Id=${p.id}`;
        const lines = [];
        if (p.audio) {
            const so = p.audio.sessionOptions || {};
            const ro = p.audio.requestOptions || {};
            for (const [k, v] of Object.entries(so)) lines.push(`${k}=${v}`);
            if (!lines.length && p.audio.mode) lines.push(`mode=${p.audio.mode}`);
            if (Object.keys(ro).length) lines.push(`request defaults: ${Object.entries(ro).map(([k, v]) => `${k}=${v}`).join(', ')}`);
        } else if (p.image) {
            const d = p.image.defaults || {};
            const parts = Object.entries(d).filter(([, v]) => v != null).map(([k, v]) => `${k}=${v}`);
            if (parts.length) lines.push(...parts);
        }
        const list = $('pgModeSessionList');
        if (list) list.innerHTML = lines.length ? lines.map(l => `<div class="truncate" title="${esc(l)}">${esc(l)}</div>`).join('') : '<span class="text-text-secondary">No preset-level session overrides.</span>';
        const info = $('pgAudioSessionInfo');
        if (info) {
            if (p.audio && lines.length) {
                info.classList.remove('hidden');
                info.innerHTML = `<div class="font-semibold text-text-secondary">Preset session options</div>` + lines.map(l => `<div class="font-mono break-all">${esc(l)}</div>`).join('');
            } else {
                info.classList.add('hidden');
                info.innerHTML = '';
            }
        }
    }

    async function refreshPresetsForSelection() {
        await fetchPresets();
        const id = presetSelect.value;
        const p = state.byId.get(id);
        if (p) {
            state.selected = p;
            applyPresetState(p);
        }
    }

    async function loadModel() {
        const loadBtn = $('pgLoad');
        if (!state.selected) return;
        loadBtn.disabled = true;
        const form = new FormData();
        form.append('PresetId', state.selected.id);
        form.append('Command', 'Start');
        form.append('__RequestVerificationToken', document.querySelector('#csrf-form input[name="__RequestVerificationToken"]')?.value || '');
        try {
            const resp = await fetch('/Features/Presets/Actions', { method: 'POST', body: form });
            const result = await resp.json();
            if (!resp.ok || !result.success) { alert(result.message || 'Failed to load the model.'); loadBtn.disabled = false; return; }
        } catch (e) { alert('Failed to load the model: ' + e.message); loadBtn.disabled = false; return; }
        clearInterval(state.loadPoll);
        const presetId = state.selected.id;
        state.loadPoll = setInterval(async () => {
            if (!state.selected || state.selected.id !== presetId) { clearInterval(state.loadPoll); return; }
            await refreshPresetsForSelection();
            const p = state.byId.get(presetId);
            if (!p) { clearInterval(state.loadPoll); return; }
            if (p.loaded || p.serverStatus === 'Error') {
                clearInterval(state.loadPoll);
                if (p.serverStatus === 'Error') alert('The server failed to start — check its logs on the Servers page.');
            }
        }, 2000);
    }

    // ---------- Chat ----------
    function renderStats(m) {
        const chips = [];
        chips.push(chip('TTFT', fmtMs(m.ttftMs), 'Time to first token (includes queueing/load/prompt)'));
        if (m.promptTps != null) chips.push(chip('PP', fmtTps(m.promptTps)));
        if (m.genTps != null) chips.push(chip('TG', fmtTps(m.genTps)));
        if (m.promptTokens != null || m.completionTokens != null) {
            chips.push(chip('Tokens', `${m.promptTokens ?? '?'}${m.cachedTokens ? ` (${m.cachedTokens})` : ''} → ${m.completionTokens ?? '?'}`));
        }
        if (m.draftGenerated) chips.push(chip('Draft', `${Math.round(100 * (m.draftAccepted ?? 0) / m.draftGenerated)}%`));
        chips.push(chip('Total', fmtMs(m.totalMs)));
        if (m.finishReason && m.finishReason !== 'stop') chips.push(chip('Finish', m.finishReason));
        if (m.coldStart) chips.push(`<span class="px-2 py-0.5 rounded-md border border-tint-magenta text-neon-magenta" title="Latency includes loading the model">cold start</span>`);
        if (m.recorded) chips.push(`<span class="px-1 py-0.5 text-neon-green" title="Saved to run history">✓ recorded</span>`);
        return chips.join(' ');
    }

    function updateSummary() {
        const ok = state.sessionResults.filter(r => !r.error && !r.coldStart);
        const set = (k, v) => { const el = document.querySelector(`#pgSummary [data-sum="${k}"]`); if (el) el.textContent = v; };
        set('count', state.sessionResults.length);
        set('ttft', fmtMs(avg(ok.map(r => r.ttftMs).filter(v => v != null))));
        set('ptps', fmtTps(avg(ok.map(r => r.promptTps).filter(v => v != null))));
        set('gtps', fmtTps(avg(ok.map(r => r.genTps).filter(v => v != null))));
    }

    function nearBottom() { return transcript.scrollHeight - transcript.scrollTop - transcript.clientHeight < 80; }
    function scrollToEnd(force) { if (force || nearBottom()) transcript.scrollTop = transcript.scrollHeight; }

    function renderEmptyState() {
        if (!state.selected) return;
        if (transcript.querySelector('.pg-bubble')) { syncTranscriptVisibility(); return; }
        if (state.mode !== 'chat') {
            transcript.innerHTML = '';
            syncTranscriptVisibility();
            return;
        }
        const q = QUICK_PROMPTS.map((q, i) =>
            `<button type="button" data-quick="${i}" class="text-left p-3 rounded-xl border border-gray-700/50 hover:border-neon-cyan hover:tint-cyan-5 transition-colors">` +
            `<span class="block text-sm font-medium text-text-primary">${esc(q.title)}</span><span class="block text-xs text-text-secondary mt-0.5">${esc(q.hint)}</span></button>`).join('');
        transcript.innerHTML =
            `<div id="pgEmpty" class="h-full flex flex-col items-center justify-center text-center gap-5 py-8">` +
            `<div><p class="text-lg font-semibold text-text-primary"><span class="text-neon-cyan">${esc(state.selected.name)}</span></p>` +
            `<p class="text-sm text-text-secondary mt-1 max-w-md">${esc(MODE_META[state.mode]?.help || '')}</p></div>` +
            (state.mode === 'chat' ? `<div class="grid grid-cols-1 sm:grid-cols-2 gap-3 w-full max-w-xl">${q}</div>` : '') +
            `</div>`;
    }

    function addUserBubble(text, attachments = [], options = {}) {
        const { record = true, entry = null } = options;
        const persistentEntry = entry || (record ? {
            type: 'user',
            text: String(text ?? ''),
            attachments: (attachments || []).slice(0, 16).map(a => ({
                kind: a?.kind === 'image' ? 'image' : 'audio',
                name: capStr(a?.name || '', 300),
                size: Number.isFinite(a?.size) ? a.size : 0,
            })),
        } : null);
        if (record && persistentEntry) state.entries.push(persistentEntry);
        $('pgEmpty')?.remove();
        transcript.classList.remove('hidden');
        const el = document.createElement('div');
        el.className = 'flex justify-end pg-bubble';
        const long = text.length > 1200;
        el.innerHTML = `<div class="max-w-[85%] rounded-2xl rounded-br-md px-4 py-2 tint-cyan border border-tint-cyan text-text-primary text-sm">` +
            `<div class="pg-user-text whitespace-pre-wrap break-words ${long ? 'max-h-40 overflow-hidden' : ''}"></div>` +
            (long ? `<button type="button" class="pg-expand mt-1 text-xs text-neon-cyan hover:underline">Show all (${text.length.toLocaleString()} characters)</button>` : '') +
            (attachments.length ? `<div class="mt-2 flex flex-wrap gap-2">${attachments.map(a => attachmentPreviewHtml(a)).join('')}</div>` : '') +
            `</div>`;
        el.querySelector('.pg-user-text').textContent = text;
        el.querySelector('.pg-expand')?.addEventListener('click', e => {
            el.querySelector('.pg-user-text').classList.remove('max-h-40', 'overflow-hidden');
            e.target.remove();
        });
        transcript.appendChild(el);
        scrollToEnd(true);
        if (record) schedulePersist();
    }

    function attachmentPreviewHtml(a) {
        if (a.kind === 'image') {
            if (a.dataUrl) return `<img src="${esc(a.dataUrl)}" alt="${esc(a.name)}" class="h-20 rounded object-cover border border-gray-600" />`;
            return `<span class="inline-flex items-center gap-1 px-2 py-1 rounded bg-gray-900/40 border border-gray-600 text-xs">🖼 ${esc(a.name)} <span class="text-text-secondary">(preview not saved)</span></span>`;
        }
        return `<span class="inline-flex items-center gap-1 px-2 py-1 rounded bg-gray-900/40 border border-gray-600 text-xs">🎵 ${esc(a.name)}</span>`;
    }

    function addAssistantBubble(caption, options = {}) {
        const { record = true, entry = null } = options;
        const persistentEntry = entry || (record ? {
            type: 'assistant',
            caption: caption || '',
            content: '',
            contentMode: 'markdown',
            reasoning: '',
            reasoningDone: false,
            error: '',
            mediaHtml: '',
            statsHtml: '',
            resultType: null,
            resultData: null,
        } : null);
        if (record && persistentEntry) state.entries.push(persistentEntry);
        const touch = () => { if (persistentEntry && !state.restoring) schedulePersist(); };
        $('pgEmpty')?.remove();
        transcript.classList.remove('hidden');
        const el = document.createElement('div');
        el.className = 'group max-w-[92%] pg-bubble';
        el.innerHTML =
            `<div class="flex items-center gap-2 text-xs text-text-secondary mb-1"><span class="pg-caption">${esc(caption)}</span>` +
            `<button type="button" class="pg-copy opacity-0 group-hover:opacity-100 focus:opacity-100 hover:text-neon-cyan transition-opacity">Copy</button></div>` +
            `<div class="rounded-2xl rounded-tl-md px-4 py-2 bg-gray-800/20 border border-gray-700/40 text-sm">` +
            `<details class="pg-reasoning hidden my-1"><summary class="cursor-pointer text-xs text-text-secondary select-none">Thinking…</summary>` +
            `<div class="pg-reasoning-text mt-1 text-xs text-text-secondary whitespace-pre-wrap break-words border-l-2 border-gray-600 pl-3 max-h-72 overflow-y-auto"></div></details>` +
            `<div class="pg-content text-text-primary break-words leading-relaxed"><span class="inline-flex gap-1 py-2" aria-label="Waiting"><span class="w-1.5 h-1.5 rounded-full bg-gray-500 animate-pulse"></span><span class="w-1.5 h-1.5 rounded-full bg-gray-500 animate-pulse [animation-delay:150ms]"></span><span class="w-1.5 h-1.5 rounded-full bg-gray-500 animate-pulse [animation-delay:300ms]"></span></span></div>` +
            `<div class="pg-media mt-2 space-y-2"></div>` +
            `<div class="pg-error hidden mt-2 text-neon-red text-sm"></div>` +
            `</div>` +
            `<div class="pg-stats flex flex-wrap gap-1.5 mt-1.5 text-xs"></div>`;
        transcript.appendChild(el);
        scrollToEnd(true);
        let text = '';
        let pending = false;
        el.querySelector('.pg-copy').addEventListener('click', e => copyText(text, e.target));
        return {
            el,
            entry: persistentEntry,
            setCaption(t) {
                el.querySelector('.pg-caption').textContent = t;
                if (persistentEntry) { persistentEntry.caption = t || ''; touch(); }
            },
            setContent(t) {
                text = t || '';
                if (persistentEntry) { persistentEntry.content = text; persistentEntry.contentMode = 'markdown'; touch(); }
                if (pending) return;
                pending = true;
                requestAnimationFrame(() => {
                    pending = false;
                    const stick = nearBottom();
                    const host = el.querySelector('.pg-content');
                    host.innerHTML = text ? renderMarkdown(text) : '';
                    if (stick) scrollToEnd(true);
                });
            },
            setPlainContent(t) {
                text = t || '';
                if (persistentEntry) { persistentEntry.content = text; persistentEntry.contentMode = 'plain'; touch(); }
                const stick = nearBottom();
                el.querySelector('.pg-content').innerHTML = text ? `<div class="whitespace-pre-wrap break-words">${esc(text)}</div>` : '';
                if (stick) scrollToEnd(true);
            },
            clearContent() {
                text = '';
                if (persistentEntry) { persistentEntry.content = ''; touch(); }
                el.querySelector('.pg-content').innerHTML = '';
            },
            setReasoning(t, done) {
                const d = el.querySelector('.pg-reasoning');
                d.classList.remove('hidden');
                el.querySelector('.pg-reasoning-text').textContent = t;
                if (done) d.querySelector('summary').textContent = `Thought for ${t.length.toLocaleString()} characters`;
                if (persistentEntry) { persistentEntry.reasoning = t || ''; persistentEntry.reasoningDone = !!done; touch(); }
            },
            addMedia(htmlOrNode) {
                const host = el.querySelector('.pg-media');
                if (typeof htmlOrNode === 'string') {
                    host.insertAdjacentHTML('beforeend', htmlOrNode);
                    if (persistentEntry) { persistentEntry.mediaHtml = (persistentEntry.mediaHtml || '') + htmlOrNode; touch(); }
                } else {
                    host.appendChild(htmlOrNode);
                    if (persistentEntry && htmlOrNode?.outerHTML) { persistentEntry.mediaHtml = (persistentEntry.mediaHtml || '') + htmlOrNode.outerHTML; touch(); }
                }
                scrollToEnd(true);
            },
            clearMedia() {
                el.querySelector('.pg-media').innerHTML = '';
                if (persistentEntry) { persistentEntry.mediaHtml = ''; touch(); }
            },
            setError(msg) {
                const e = el.querySelector('.pg-error');
                e.textContent = msg;
                e.classList.remove('hidden');
                if (persistentEntry) { persistentEntry.error = msg || ''; touch(); }
            },
            setStats(html) {
                el.querySelector('.pg-stats').innerHTML = html;
                if (persistentEntry) { persistentEntry.statsHtml = html || ''; touch(); }
            },
        };
    }

    async function copyText(text, button) {
        try { await navigator.clipboard.writeText(text); }
        catch {
            const ta = Object.assign(document.createElement('textarea'), { value: text });
            document.body.appendChild(ta); ta.select(); document.execCommand('copy'); ta.remove();
        }
        if (button) {
            const old = button.textContent;
            button.textContent = 'Copied';
            setTimeout(() => button.textContent = old, 1200);
        }
    }

    function downloadText(name, text, mime = 'text/plain;charset=utf-8') {
        const blob = new Blob([text], { type: mime });
        const url = URL.createObjectURL(blob);
        const a = Object.assign(document.createElement('a'), { href: url, download: name });
        document.body.appendChild(a); a.click(); a.remove();
        setTimeout(() => URL.revokeObjectURL(url), 5000);
    }

    function onDocumentClick(e) {
        if (!document.body.contains(transcript)) { document.removeEventListener('click', onDocumentClick); return; }
        const quick = e.target.closest?.('[data-quick]');
        if (quick) {
            const q = QUICK_PROMPTS[+quick.dataset.quick];
            if (q) submitChat(typeof q.text === 'function' ? q.text() : q.text);
            return;
        }
        const copyCode = e.target.closest?.('.pg-copy-code');
        if (copyCode) copyText(copyCode.closest('.pg-code').querySelector('code').textContent, copyCode);
        if (!e.target.closest?.('#pgPresetPicker')) closePresetMenu();
    }
    document.addEventListener('click', onDocumentClick);

    function buildParams() {
        const params = {};
        document.querySelectorAll('[data-param]').forEach(el => {
            const v = el.value.trim();
            if (v === '') return;
            if (el.tagName === 'SELECT') params[el.dataset.param] = v;
            else params[el.dataset.param] = el.dataset.int ? parseInt(v, 10) : parseFloat(v);
        });
        return params;
    }

    function messageContentForHistory(entry) {
        const atts = (entry.attachments || []).filter(a => a && a.dataUrl);
        if (!atts.length) return entry.content || '';
        const parts = [];
        if ((entry.content || '').trim()) parts.push({ type: 'text', text: entry.content });
        for (const a of atts) {
            if (a.kind === 'image') parts.push({ type: 'image_url', image_url: { url: a.dataUrl } });
            else if (a.kind === 'audio') {
                const comma = a.dataUrl.indexOf(',');
                parts.push({ type: 'input_audio', input_audio: { data: comma >= 0 ? a.dataUrl.slice(comma + 1) : a.dataUrl, format: a.format || 'wav' } });
            }
        }
        return parts;
    }

    function buildChatMessages() {
        const system = $('pgSystem')?.value.trim();
        const msgs = [];
        if (system) msgs.push({ role: 'system', content: system });
        for (const h of state.history) {
            if (h.role === 'user') msgs.push({ role: 'user', content: messageContentForHistory(h) });
            else msgs.push({ role: 'assistant', content: h.content || '' });
        }
        return msgs;
    }

    function syncOverrides() {
        let count = 0;
        document.querySelectorAll('[data-param]').forEach(el => {
            const on = el.value.trim() !== '';
            if (on) count++;
            el.classList.toggle('!border-neon-cyan', on);
            el.classList.toggle('ring-tint-cyan', on);
        });
        $('pgResetParams')?.classList.toggle('hidden', count === 0);
    }

    function syncRepeatHint() {
        const n = parseInt($('pgRepeat').value, 10) || 1;
        const hint = $('pgRepeatHint');
        hint.classList.toggle('hidden', n <= 1);
        hint.textContent = n > 1 ? ` · each message is sent ${n}×` : '';
    }

    function setChatBusy(value) {
        state.chatBusy = value;
        const sendBtn = $('pgSend');
        $('pgSendLabel').textContent = value ? 'Stop' : 'Send';
        sendBtn.classList.toggle('!text-neon-red', value);
        sendBtn.classList.toggle('!border-neon-red', value);
        sendBtn.classList.toggle('!tint-red', value);
        sendBtn.type = value ? 'button' : 'submit';
        sendBtn.disabled = !value && (!($('pgInput').value.trim() || state.chatAttachments.length) || !state.selected);
        $('pgRerun').disabled = value || !state.history.some(h => h.role === 'user');
        presetSelect.disabled = busy();
        $('pgLoad').disabled = busy();
    }

    function refreshChatAttachments() {
        const host = $('pgChatAttachments');
        host.classList.toggle('hidden', state.chatAttachments.length === 0);
        host.classList.toggle('flex', state.chatAttachments.length > 0);
        host.innerHTML = state.chatAttachments.map((a, i) =>
            `<span class="inline-flex items-center gap-2 px-2 py-1 rounded-lg bg-cyber-surface border border-gray-600 text-xs">${a.kind === 'image' ? `<img src="${esc(a.dataUrl)}" class="h-8 w-8 object-cover rounded" />` : '🎵'} ${esc(a.name)}<span class="text-text-secondary">${fmtBytes(a.size)}</span><button type="button" data-remove-att="${i}" class="text-text-secondary hover:text-neon-red" aria-label="Remove attachment">✕</button></span>`
        ).join('');
        host.querySelectorAll('[data-remove-att]').forEach(btn => btn.addEventListener('click', () => {
            state.chatAttachments.splice(+btn.dataset.removeAtt, 1);
            refreshChatAttachments();
            syncChatSend();
        }));
    }

    function syncChatSend() {
        if (state.chatBusy) return;
        $('pgSend').disabled = !($('pgInput').value.trim() || state.chatAttachments.length) || !state.selected;
        $('pgRerun').disabled = state.chatBusy || !state.history.some(h => h.role === 'user');
    }

    async function runChatTurn(messages, caption, coldStart) {
        const bubble = addAssistantBubble(caption);
        const presetName = state.selected?.name;
        const params = buildParams();
        const m = { content: '', reasoning: '', coldStart, params, ttftMs: null, totalMs: null };
        const started = performance.now();
        let firstTokenAt = null, deltaCount = 0, tokensSoFar = null, usage = null, timings = null;
        let text = '';
        const ticker = setInterval(() => {
            const now = performance.now();
            let html = chip(firstTokenAt ? 'TTFT' : (coldStart ? 'Loading model' : 'Waiting'), fmtMs(firstTokenAt ? firstTokenAt - started : now - started));
            if (firstTokenAt && now - firstTokenAt > 250) html += ' ' + chip('≈ TG', fmtTps(Math.max((deltaCount - 1), 0) / ((now - firstTokenAt) / 1000)));
            bubble.setStats(html);
        }, 200);
        try {
            state.abort = new AbortController();
            const resp = await fetch('/api/playground/chat', {
                method: 'POST', headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ model: presetName, messages, stream: true, ...params }),
                signal: state.abort.signal,
            });
            const ct = resp.headers.get('content-type') || '';
            if (!resp.ok || !ct.includes('text/event-stream')) {
                const raw = await resp.text();
                let body = null; try { body = JSON.parse(raw); } catch { }
                if (!resp.ok || body?.error) throw new Error(body?.error?.message || body?.detail || raw || `HTTP ${resp.status}`);
                firstTokenAt = performance.now();
                const msg = body?.choices?.[0]?.message ?? {};
                m.content = contentText(msg.content);
                m.reasoning = msg.reasoning_content || '';
                m.finishReason = body?.choices?.[0]?.finish_reason;
                usage = body?.usage;
                bubble.setContent(m.content);
            } else {
                const reader = resp.body.getReader();
                const decoder = new TextDecoder();
                let buffer = '', done = false;
                while (!done) {
                    const { value, done: streamDone } = await reader.read();
                    if (streamDone) break;
                    buffer += decoder.decode(value, { stream: true });
                    const events = buffer.split(/\r?\n\r?\n/); buffer = events.pop();
                    for (const evt of events) {
                        for (const line of evt.split(/\r?\n/)) {
                            if (!line.startsWith('data:')) continue;
                            const data = line.slice(5).trim();
                            if (data === '[DONE]') { done = true; break; }
                            let obj; try { obj = JSON.parse(data); } catch { continue; }
                            if (obj.error) throw new Error(obj.error.message || 'Backend error');
                            const choice = obj.choices?.[0]; const delta = choice?.delta ?? {};
                            const chunk = contentText(delta.content);
                            if (chunk || delta.reasoning_content) { firstTokenAt ??= performance.now(); deltaCount++; }
                            if (typeof obj.generated_tokens === 'number') tokensSoFar = obj.generated_tokens;
                            if (chunk) { m.content += chunk; bubble.setContent(m.content); }
                            if (delta.reasoning_content) { m.reasoning += delta.reasoning_content; bubble.setReasoning(m.reasoning); }
                            if (delta.tool_calls) m.finishReason = 'tool_calls';
                            if (choice?.finish_reason) m.finishReason = choice.finish_reason;
                            if (obj.usage) usage = obj.usage;
                            if (obj.timings) timings = obj.timings;
                        }
                    }
                }
            }
        } catch (e) {
            m.error = e.name === 'AbortError' ? 'Stopped' : (e.message || String(e));
        } finally {
            clearInterval(ticker);
            state.abort = null;
        }
        m.totalMs = performance.now() - started;
        m.ttftMs = firstTokenAt ? firstTokenAt - started : null;
        if (usage) { m.promptTokens = usage.prompt_tokens ?? null; m.completionTokens = usage.completion_tokens ?? null; }
        if (timings) {
            m.cachedTokens = timings.cache_n ?? null;
            m.promptMs = timings.prompt_ms ?? null;
            m.promptTps = timings.prompt_per_second ?? null;
            m.genMs = timings.generation_ms ?? timings.predicted_ms ?? null;
            m.genTps = timings.generation_per_second ?? timings.predicted_per_second ?? null;
            m.draftGenerated = timings.draft_n ?? null;
            m.draftAccepted = timings.draft_n_accepted ?? null;
        }
        if (m.genTps == null && m.genMs && m.completionTokens) m.genTps = m.completionTokens / (m.genMs / 1000);
        bubble.setContent(m.content);
        if (m.reasoning) bubble.setReasoning(m.reasoning, true);
        if (m.error) bubble.setError(m.error === 'Stopped' ? 'Stopped.' : m.error);
        bubble.setStats(renderStats(m));
        m.bubble = bubble;
        return m;
    }

    function contentText(content) {
        if (content == null) return '';
        if (typeof content === 'string') return content;
        if (Array.isArray(content)) return content.map(p => p.text ?? '').join('');
        return '';
    }

    async function sendChatTurn(userText) {
        const repeat = Math.max(1, Math.min(50, parseInt($('pgRepeat').value, 10) || 1));
        const turnSessionId = state.sessionId;
        let stopped = false;
        setChatBusy(true);
        for (let i = 0; i < repeat && !stopped; i++) {
            if (state.sessionId !== turnSessionId) break;
            await refreshPresetsForSelection();
            const stateP = state.selected;
            const coldStart = stateP ? !stateP.loaded : false;
            const caption = (stateP?.name || '') + (repeat > 1 ? ` · run ${i + 1} of ${repeat}` : '');
            const m = await runChatTurn(buildChatMessages(), caption, coldStart);
            if (state.sessionId !== turnSessionId) break;
            if (i === 0 && m.content) state.history.push({ role: 'assistant', content: m.content });
            state.sessionResults.push(m);
            updateSummary();
            await recordRun({
                presetId: stateP?.id, sessionId: state.sessionId, label: $('pgLabel').value,
                coldStart: m.coldStart, messageCount: state.history.length + 1,
                requestParams: Object.keys(m.params).length ? JSON.stringify(m.params) : null,
                prompt: userText, response: m.content, reasoning: m.reasoning, finishReason: m.finishReason ?? null,
                error: m.error ?? null, timeToFirstTokenMs: m.ttftMs, totalMs: m.totalMs,
                promptTokens: m.promptTokens ?? 0, cachedTokens: m.cachedTokens ?? null, completionTokens: m.completionTokens ?? 0,
                promptMs: m.promptMs ?? null, promptTokensPerSec: m.promptTps ?? null, generationMs: m.genMs ?? null,
                genTokensPerSec: m.genTps ?? null, draftAccepted: m.draftAccepted ?? null, draftGenerated: m.draftGenerated ?? null,
                modality: 'chat', task: 'chat',
            }, m.bubble, m);
            persistCurrentConversation();
            if (m.error === 'Stopped') stopped = true;
        }
        setChatBusy(false);
        refreshPresetsForSelection();
        $('pgInput')?.focus();
    }

    function submitChat(text) {
        text = (text || '').trim();
        if (state.chatBusy || !state.selected) return;
        if (!text && !state.chatAttachments.length) return;
        const atts = state.chatAttachments.slice();
        state.history.push({ role: 'user', content: text, attachments: atts });
        addUserBubble(text, atts);
        persistCurrentConversation();
        state.chatAttachments = [];
        refreshChatAttachments();
        sendChatTurn(text);
    }

    // ---------- Run records ----------
    function setBubbleResult(bubble, type, resultData) {
        const entry = bubble?.entry;
        if (!entry) return;
        entry.resultType = type;
        entry.resultData = resultData;
        entry.mediaHtml = '';
        schedulePersist(0);
    }

    async function recordRun(payload, bubble, metrics) {
        if (!$('pgRecord')?.checked) return;
        try {
            const resp = await fetch('/api/playground/runs', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(payload) });
            if (resp.ok && bubble && metrics) {
                metrics.recorded = true;
                bubble.setStats(renderStats(metrics));
            }
        } catch (e) { console.error('Failed to record run:', e); }
    }

    // ---------- SSE helper ----------
    async function postSse(url, options, onEvent, signal) {
        const { signal: optionSignal, ...init } = options || {};
        const resp = await fetch(url, { ...init, signal: signal ?? optionSignal });
        const ct = resp.headers.get('content-type') || '';
        if (!resp.ok || !ct.includes('text/event-stream')) {
            const raw = await resp.text();
            let body = null; try { body = JSON.parse(raw); } catch { }
            throw new Error(body?.error?.message || body?.error || body?.detail || raw || `HTTP ${resp.status}`);
        }
        const reader = resp.body.getReader();
        const decoder = new TextDecoder();
        let buffer = '';
        while (true) {
            const { value, done } = await reader.read();
            if (done) break;
            buffer += decoder.decode(value, { stream: true });
            let match;
            while ((match = /\r?\n\r?\n/.exec(buffer))) {
                const block = buffer.slice(0, match.index);
                buffer = buffer.slice(match.index + match[0].length);
                let event = 'message'; const dataLines = [];
                for (const line of block.split(/\r?\n/)) {
                    if (line.startsWith('event:')) event = line.slice(6).trim();
                    else if (line.startsWith('data:')) dataLines.push(line.slice(5).trim());
                }
                if (!dataLines.length) continue;
                let data = dataLines.join('\n');
                try { data = JSON.parse(data); } catch { }
                await onEvent(event, data);
            }
        }
    }

    // ---------- Live streaming audio playback ----------
    function createLivePlayer() {
        let ctx = null, nextTime = 0;
        const sources = [];
        return {
            async push(b64) {
                try {
                    if (!ctx) ctx = new (window.AudioContext || window.webkitAudioContext)();
                    if (ctx.state === 'suspended') await ctx.resume();
                    const binary = atob(b64.includes(',') ? b64.slice(b64.indexOf(',') + 1) : b64);
                    const bytes = new Uint8Array(binary.length);
                    for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
                    const buffer = await ctx.decodeAudioData(bytes.buffer.slice(0));
                    const src = ctx.createBufferSource();
                    src.buffer = buffer;
                    src.connect(ctx.destination);
                    const start = Math.max(ctx.currentTime + 0.05, nextTime);
                    src.start(start);
                    nextTime = start + buffer.duration;
                    sources.push(src);
                } catch (e) { console.debug('Live audio chunk skipped', e); }
            },
            stop() {
                for (const s of sources) { try { s.stop(); } catch { } }
                sources.length = 0;
                try { ctx?.close(); } catch { }
                ctx = null; nextTime = 0;
            },
        };
    }

    // ---------- Audio panel ----------
    function audioTaskMeta(selected) {
        return { task: selected?.task || 'gen', kind: selected?.audioKind || 'Task' };
    }

    function syncInstrumental() {
        const inst = $('pgAudioInstrumental')?.checked;
        const ta = $('pgAudioLyrics');
        if (ta) {
            ta.disabled = !!inst;
            if (inst) ta.value = '';
        }
    }

    function syncImageKind() {
        const video = $('pgImageKind')?.value === 'video';
        $('pgImageFramesWrap')?.classList.toggle('hidden', !video);
        $('pgImageFpsWrap')?.classList.toggle('hidden', !video);
        $('pgImageEndWrap')?.classList.toggle('hidden', !video);
        $('pgImageBatchWrap')?.classList.toggle('hidden', video);
        const initLabel = $('pgImageInitAttachLabel');
        if (initLabel) initLabel.textContent = video ? 'First frame' : 'Add image';
        const attachHint = $('pgImageAttachHint');
        if (attachHint) attachHint.textContent = video ? 'Optional · first & end frame' : 'Optional · image-to-image / reference';
    }

    function updateAudioPanel() {
        const p = state.selected;
        if (!p) return;
        const { task } = audioTaskMeta(p);
        const mode = state.mode;
        const music = mode === 'music';
        const transcribe = mode === 'transcribe';
        const speak = mode === 'speech';
        const transform = mode === 'audio';

        $('pgAudioKindBadge').textContent = `${MODE_META[mode].label} · ${task}`;
        $('pgAudioModelHint').textContent = [p.family, p.audioMode || 'offline'].filter(Boolean).join(' · ');
        $('pgAudioLoadedHint').textContent = p.loaded ? 'capabilities from audio.cpp' : (p.family === 'ace_music' ? 'model not loaded — showing ACE defaults' : 'load the model to read its declared parameters');
        $('pgMusicExamplesWrap').classList.toggle('hidden', !music);
        $('pgAudioLyricsWrap').classList.toggle('hidden', !music);
        $('pgAudioScoreInputWrap').classList.toggle('hidden', !(music && state.audioCaps?.hasAbc === true && state.audioCaps?.output !== 'score' && state.audioCaps?.output !== 'semantic'));
        $('pgAudioSourceWrap').classList.toggle('hidden', !(transcribe || transform));
        $('pgAudioVoiceRefWrap').classList.toggle('hidden', !(transform || (speak && task === 'clon')));
        $('pgAudioRefTextWrap').classList.toggle('hidden', !(transform || (speak && task === 'clon')));
        $('pgAudioVoiceWrap').classList.toggle('hidden', !speak);
        $('pgAudioLanguageWrap').classList.toggle('hidden', !(music || speak || transcribe || transform));
        $('pgMusicSettings').classList.toggle('hidden', false);
        $('pgMusicUnsupportedNote').classList.toggle('hidden', !music);
        $('pgAudioCountWrap').classList.toggle('hidden', !music);

        const textWrap = $('pgAudioTextWrap');
        textWrap.classList.toggle('hidden', false);
        if (music) {
            $('pgAudioTextLabel').textContent = p.family === 'yue2' ? 'Style / description' : 'Description';
            $('pgAudioText').placeholder = p.family === 'yue2'
                ? 'Style tags: English, acoustic pop, warm lead vocal, bright acoustic guitar…'
                : 'Describe the song: genre, instruments, voice, mood, tempo…';
        } else if (speak) {
            $('pgAudioTextLabel').textContent = 'Text to speak';
            $('pgAudioText').placeholder = 'Type the words to synthesize…';
        } else if (transcribe) {
            $('pgAudioTextLabel').textContent = task === 'align' ? 'Transcript to align (required)' : 'Context / prompt (optional)';
            $('pgAudioText').placeholder = task === 'align' ? 'Exact transcript for alignment…' : 'Optional context or hotwords…';
        } else {
            $('pgAudioTextLabel').textContent = 'Prompt / instructions (optional)';
            $('pgAudioText').placeholder = 'Optional text instructions for the audio task…';
        }
        $('pgAudioSourceLabel').textContent = transcribe ? 'Audio to transcribe (WAV/MP3/FLAC/OGG/M4A)' : 'Source audio (WAV/MP3/FLAC/OGG/M4A)';
        syncInstrumental();
        renderAudioFilePreview($('pgAudioSourceFile'), $('pgAudioSourcePreview'));
        renderAudioFilePreview($('pgAudioVoiceRefFile'), $('pgAudioVoiceRefPreview'));
        if ($('pgAudioScoreFile')) {
            $('pgAudioScoreFile').onchange = async () => {
                const f = $('pgAudioScoreFile').files?.[0];
                if (f && $('pgAudioAbc')) {
                    $('pgAudioAbc').value = await f.text();
                    saveDraftFor(state.selected);
                }
            };
        }

        if (!state.audioCaps || state.audioCaps.presetId !== p.id) {
            if (p.family === 'ace_music') setupAudioCapabilities(p, { params: ACE_FALLBACK_PARAMS, loaded: false, family: 'ace_music', mode: p.audioMode, task: p.task });
            else { state.audioCaps = { presetId: p.id, params: [], loaded: false }; renderAudioParams(); }
        } else {
            renderAudioParams();
        }
        updatePlaybackAvailability();
    }

    function renderAudioFilePreview(input, host) {
        if (!input || !host) return;
        input.onchange = () => {
            const f = input.files?.[0];
            host.innerHTML = f ? `<span class="inline-flex items-center gap-2 text-xs text-text-secondary">🎵 ${esc(f.name)} <span class="opacity-70">(${Math.round(f.size / 1024)} KB)</span></span>` : '';
        };
    }

    function normalizeAudioParams(raw) {
        if (Array.isArray(raw)) {
            return raw.map(x => {
                if (typeof x === 'string') return { name: x };
                return x && typeof x === 'object' ? x : null;
            }).filter(Boolean);
        }
        if (raw && typeof raw === 'object') {
            return Object.entries(raw).map(([name, v]) => {
                if (v && typeof v === 'object') return { name, ...v };
                return { name, ...(v !== undefined && v !== null ? { default: v } : {}) };
            });
        }
        return [];
    }

    function setupAudioCapabilities(p, caps) {
        let params = normalizeAudioParams(caps.params ?? caps.model?.params);
        if (!params.length && caps.error && state.audioCaps?.presetId === p.id && state.audioCaps.params?.length) {
            params = state.audioCaps.params;
        }
        const has = name => params.some(x => x && x.name === name);
        const def = name => params.find(x => x && x.name === name);
        const stopDef = def('stop_after');
        const stopValues = Array.isArray(stopDef?.values)
            ? stopDef.values.map(String)
            : (has('stop_after') ? ['abc', 'semantic', 'audio'] : []);
        const pendingOutput = state.pendingAudioOutput?.presetId === p.id ? state.pendingAudioOutput.value : null;
        const prevOutput = state.audioCaps?.presetId === p.id ? state.audioCaps.output : null;
        state.audioCaps = {
            ...caps,
            presetId: p.id,
            params,
            hasAbc: has('abc') || has('abc_file'),
            hasStopAfter: has('stop_after'),
            hasGenerateScore: has('generate_score'),
            stopValues,
            output: pendingOutput || prevOutput || 'audio',
            loaded: !!caps.loaded,
        };
        // Keep existing output choice if it is still valid.
        const allowed = outputChoices().map(o => o.value);
        if (!allowed.includes(state.audioCaps.output)) state.audioCaps.output = allowed[0]?.value || 'audio';
        if (state.pendingAudioOutput?.presetId === p.id) state.pendingAudioOutput = null;
        renderAudioParams();
        updateAudioPanel();
    }

    function outputChoices() {
        const caps = state.audioCaps || {};
        const choices = [{ value: 'audio', label: 'Audio' }];
        if (caps.hasGenerateScore) choices.push({ value: 'score_audio', label: 'Score + audio (generate score, then follow it)' });
        if (caps.hasStopAfter) {
            if ((caps.stopValues || []).includes('abc')) choices.push({ value: 'score', label: 'Score only (ABC)' });
            if ((caps.stopValues || []).includes('semantic')) choices.push({ value: 'semantic', label: 'Semantic codes only' });
        }
        return choices;
    }

    async function loadAudioCapabilities(force = false) {
        const p = state.selected;
        if (!p) return;
        if (!force && state.audioCaps?.presetId === p.id && state.audioCaps.loaded) return;
        if (state.audioCapsLoadingFor === p.id) return;
        const requestId = p.id;
        state.audioCapsLoadingFor = p.id;
        try {
            const resp = await fetch(`/api/playground/presets/${encodeURIComponent(p.id)}/capabilities`);
            const caps = await resp.json();
            if (state.selected?.id !== requestId) return;
            if (caps.error) { console.warn('Audio capabilities error', caps.error); }
            setupAudioCapabilities(p, caps);
            renderSessionInfo(p);
        } catch (e) { console.warn('Audio capabilities failed', e); }
        finally { if (state.audioCapsLoadingFor === requestId) state.audioCapsLoadingFor = null; }
    }

    async function loadAudioVoices() {
        const p = state.selected;
        if (!p) return;
        if (state.audioVoicesLoadingFor === p.id) return;
        state.audioVoicesLoadingFor = p.id;
        try {
            const resp = await fetch(`/api/playground/audio/voices/${encodeURIComponent(p.id)}`);
            const data = await resp.json();
            if (state.selected?.id !== p.id) return;
            const raw = data.voices || data.data || data || [];
            const list = Array.isArray(raw) ? raw : [];
            const ids = list.map(v => typeof v === 'string' ? v : (v.id || v.name || v.voice_id || '')).filter(Boolean);
            const capVoice = (state.audioCaps?.params || []).find(x => x.name === 'voice_id');
            if (Array.isArray(capVoice?.values)) for (const v of capVoice.values) if (!ids.includes(String(v))) ids.push(String(v));
            $('pgAudioVoiceList').innerHTML = ids.map(v => `<option value="${esc(v)}"></option>`).join('');
            state.audioVoicesFor = p.id;
        } catch { }
        finally { if (state.audioVoicesLoadingFor === p.id) state.audioVoicesLoadingFor = null; }
    }

    function setParamField(wrapId, inputId, def, isSelect = false) {
        const wrap = $(wrapId), input = $(inputId);
        if (!wrap || !input) return;
        wrap.classList.toggle('hidden', !def);
        if (!def) return;
        if (def.default !== undefined && def.default !== null) input.placeholder = String(def.default);
        if (input.tagName === 'INPUT') {
            if (def.min !== undefined && def.min !== null) input.min = String(def.min);
            if (def.max !== undefined && def.max !== null) input.max = String(def.max);
        }
        if (isSelect && Array.isArray(def.values) && def.values.length) {
            const keep = input.value;
            const defLabel = def.default != null ? `Default (${def.default})` : 'Default';
            const vals = def.values.map(String);
            if (vals.join(',') !== Array.from(input.options).slice(1).map(o => o.value).join(',')) {
                input.innerHTML = `<option value="">${esc(defLabel)}</option>` + vals.map(v => `<option value="${esc(v)}">${esc(v)}</option>`).join('');
                input.value = vals.includes(keep) ? keep : '';
            } else if (input.options[0]) input.options[0].textContent = defLabel;
        }
    }

    function renderAudioParams() {
        if (state.mode !== 'music' && state.mode !== 'speech' && state.mode !== 'transcribe' && state.mode !== 'audio') return;
        const p = state.selected;
        if (!p) return;
        const music = state.mode === 'music';
        const params = state.audioCaps?.params || (p.family === 'ace_music' ? ACE_FALLBACK_PARAMS : []);
        const byName = new Map(params.filter(Boolean).map(x => [x.name, x]));
        const has = name => byName.has(name);
        const def = name => byName.get(name);

        // Dedicated ACE controls (shown only for Music when declared, or from fallback).
        const musicOnly = (wrapId, inputId, paramName, isSelect = false) => setParamField(wrapId, inputId, music ? def(paramName) : null, isSelect);
        musicOnly('pgAudioDurationWrap', 'pgAudioDuration', 'duration_sec');
        musicOnly('pgAudioSamplerWrap', 'pgAudioSampler', 'sampler_mode', true);
        musicOnly('pgAudioStepsWrap', 'pgAudioSteps', 'num_inference_steps');
        musicOnly('pgAudioLoopWrap', 'pgAudioLoopDepth', 'loop_depth', true);
        musicOnly('pgAudioSeedWrap', 'pgAudioSeed', 'seed');
        $('pgAudioOutputWrap').classList.toggle('hidden', !music || !state.audioCaps);
        const outSel = $('pgAudioOutput');
        const choices = outputChoices();
        let curOut = state.audioCaps?.output || 'audio';
        if (state.audioCaps && !choices.some(c => c.value === curOut)) curOut = choices[0]?.value || 'audio';
        if (outSel) {
            if (outSel.dataset.optionSig !== JSON.stringify(choices)) {
                outSel.innerHTML = choices.map(c => `<option value="${esc(c.value)}">${esc(c.label)}</option>`).join('');
                outSel.dataset.optionSig = JSON.stringify(choices);
            }
            outSel.value = choices.some(c => c.value === curOut) ? curOut : choices[0]?.value || 'audio';
            if (state.audioCaps) state.audioCaps.output = outSel.value || 'audio';
        }
        // Enable supplied ABC input only for audio/score_audio outputs.
        const output = outSel?.value || state.audioCaps?.output || 'audio';
        const scoreAllowed = music && state.audioCaps?.hasAbc && output !== 'score' && output !== 'semantic';
        $('pgAudioScoreInputWrap')?.classList.toggle('hidden', !scoreAllowed);

        const languageDef = def('language');
        if (music || state.mode === 'speech' || state.mode === 'transcribe' || state.mode === 'audio') {
            $('pgAudioLanguage').placeholder = languageDef?.default ? String(languageDef.default) : (state.mode === 'music' ? 'auto / en / zxx' : 'auto');
        }

        // Dynamic extra params (anything not rendered by a dedicated control).
        const skip = new Set(['lyrics', 'language', 'voice_id', 'reference_text']);
        if (music) {
            for (const name of ['duration_sec', 'seed', 'num_inference_steps', 'sampler_mode', 'loop_depth', 'stop_after', 'generate_score', 'abc', 'abc_file']) skip.add(name);
            if (p.family === 'yue2') skip.add('style');
        }
        const fields = params.filter(x => x && x.name && !skip.has(x.name));
        renderAudioDynamic(fields);

        const streaming = p.audioMode === 'streaming';
        $('pgAudioPlayWrap').classList.toggle('hidden', !streaming || (!music && state.mode !== 'speech'));
        const note = $('pgAudioStreamingNote');
        if (music || state.mode === 'speech') {
            note.classList.remove('hidden');
            note.textContent = streaming
                ? `Streaming preset: chunks play live when "Play while generating" is checked${state.mode === 'music' ? '; stream_chunk_policy/stream_frames_per_event shape the chunks.' : '.'}`
                : 'Preset mode is offline (no live playback). Set audio.mode = streaming on the preset to enable "Play while generating".';
        } else note.classList.add('hidden');
    }

    function audioParamFieldHtml(f) {
        const name = f.name;
        const id = 'pgAudioParam_' + name.replace(/[^a-zA-Z0-9_]/g, '_');
        const label = (f.label || name.replace(/_/g, ' ').replace(/\b\w/g, c => c.toUpperCase()));
        const placeholder = f.default != null ? String(f.default) : (f.required ? 'required' : 'default');
        const help = f.description ? `title="${esc(f.description)}"` : '';
        let input;
        if (Array.isArray(f.values) && f.values.length) {
            input = `<select id="${id}" data-audio-param="${esc(name)}" data-audio-type="${esc(f.type || 'enum')}" class="w-full bg-cyber-surface text-text-primary border border-gray-600 rounded-lg px-3 py-1.5 text-sm">` +
                `<option value="">Default${f.default != null ? ` (${esc(String(f.default))})` : ''}</option>` +
                f.values.map(v => `<option value="${esc(String(v))}">${esc(String(v))}</option>`).join('') + `</select>`;
        } else if (f.type === 'bool') {
            input = `<select id="${id}" data-audio-param="${esc(name)}" data-audio-type="bool" class="w-full bg-cyber-surface text-text-primary border border-gray-600 rounded-lg px-3 py-1.5 text-sm">` +
                `<option value="">Default${f.default != null ? ` (${esc(String(f.default))})` : ''}</option><option value="true">true</option><option value="false">false</option></select>`;
        } else if (f.type === 'int' || f.type === 'float') {
            const step = f.type === 'int' ? '1' : 'any';
            input = `<input id="${id}" data-audio-param="${esc(name)}" data-audio-type="${esc(f.type)}" type="number" step="${step}" ${f.min != null ? `min="${esc(String(f.min))}"` : ''} ${f.max != null ? `max="${esc(String(f.max))}"` : ''} placeholder="${esc(placeholder)}" class="w-full bg-cyber-surface text-text-primary border border-gray-600 rounded-lg px-3 py-1.5 text-sm" />`;
        } else {
            input = `<input id="${id}" data-audio-param="${esc(name)}" data-audio-type="${esc(f.type || 'string')}" placeholder="${esc(placeholder)}" class="w-full bg-cyber-surface text-text-primary border border-gray-600 rounded-lg px-3 py-1.5 text-sm" />`;
        }
        return `<div ${help}><label for="${id}" class="block text-xs font-medium text-text-secondary mb-1">${esc(label)}</label>${input}</div>`;
    }

    function renderAudioDynamic(fields) {
        const host = $('pgAudioDynamic');
        if (!host) return;
        const existing = new Map();
        host.querySelectorAll('[data-audio-param]').forEach(el => existing.set(el.dataset.audioParam, el.value));
        const draftParams = state.selected ? (allDrafts()[state.selected.id]?.params || {}) : {};
        host.innerHTML = fields.map(f => audioParamFieldHtml(f)).join('');
        if (!fields.length) return;
        host.querySelectorAll('[data-audio-param]').forEach(el => {
            const name = el.dataset.audioParam;
            const value = existing.has(name) ? existing.get(name) : draftParams[name];
            if (value === undefined || value === null) return;
            if (el.tagName === 'SELECT' && !Array.from(el.options).some(o => o.value === String(value))) return;
            el.value = value;
        });
        bindAudioParamInputs(host);
    }

    function bindAudioParamInputs(host) {
        if (!host) return;
        host.querySelectorAll('[data-audio-param]').forEach(el => {
            if (el.dataset.bound) return;
            el.dataset.bound = '1';
            el.addEventListener('change', () => saveDraftFor(state.selected));
            el.addEventListener('input', () => saveDraftFor(state.selected));
        });
    }

    function updatePlaybackAvailability() {
        const p = state.selected;
        const streaming = p?.audioMode === 'streaming';
        if ($('pgAudioPlayWrap')) $('pgAudioPlayWrap').classList.toggle('hidden', !streaming || !(state.mode === 'music' || state.mode === 'speech'));
    }

    function collectAudioOptions() {
        let options = {};
        const adv = $('pgAudioAdvanced')?.value.trim();
        if (adv) {
            try {
                const parsed = JSON.parse(adv);
                if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) throw new Error('must be a JSON object');
                options = { ...parsed };
            } catch (e) { throw new Error('Advanced request options JSON: ' + e.message); }
        }
        document.querySelectorAll('#pgAudioPanel [data-audio-param]').forEach(el => {
            if (el.closest('.hidden')) return;
            const raw = el.value.trim();
            if (raw === '') return;
            const name = el.dataset.audioParam;
            const type = el.dataset.audioType;
            let value = raw;
            if (type === 'int') value = parseInt(raw, 10);
            else if (type === 'float' || type === 'number') value = parseFloat(raw);
            else if (type === 'bool') value = raw === 'true';
            if (typeof value === 'number' && !isFinite(value)) throw new Error(`Invalid number for ${name}`);
            options[name] = value;
        });
        return options;
    }

    async function prepareAudioFile(file, force16kMono) {
        if (!file) return null;
        const isWav = file.name.toLowerCase().endsWith('.wav') || file.type === 'audio/wav' || file.type === 'audio/x-wav';
        if (isWav && !force16kMono) return new File([await file.arrayBuffer()], file.name, { type: 'audio/wav' });
        let arrayBuffer;
        try { arrayBuffer = await file.arrayBuffer(); }
        catch { throw new Error(`Could not read ${file.name}`); }
        const ctx = new AudioContext();
        let decoded;
        try { decoded = await ctx.decodeAudioData(arrayBuffer.slice(0)); }
        catch { await ctx.close(); throw new Error(`Could not decode ${file.name} as audio`); }
        await ctx.close();
        const targetRate = force16kMono ? 16000 : Math.min(decoded.sampleRate, 48000);
        const channels = force16kMono ? 1 : Math.min(2, decoded.numberOfChannels);
        let rendered = decoded;
        if (targetRate !== decoded.sampleRate || channels !== decoded.numberOfChannels) {
            const off = new OfflineAudioContext(channels, Math.max(1, Math.ceil(decoded.duration * targetRate)), targetRate);
            const src = off.createBufferSource(); src.buffer = decoded; src.connect(off.destination); src.start();
            rendered = await off.startRendering();
        }
        const pcm = new Int16Array(rendered.length);
        const chans = [];
        for (let c = 0; c < channels; c++) chans.push(rendered.getChannelData(Math.min(c, rendered.numberOfChannels - 1)));
        for (let i = 0; i < pcm.length; i++) {
            let s = 0;
            for (let c = 0; c < channels; c++) s += chans[c][i] || 0;
            s = Math.max(-1, Math.min(1, s / channels));
            pcm[i] = s < 0 ? s * 0x8000 : s * 0x7fff;
        }
        const header = new ArrayBuffer(44);
        const dv = new DataView(header);
        const writeStr = (off, str) => { for (let i = 0; i < str.length; i++) dv.setUint8(off + i, str.charCodeAt(i)); };
        writeStr(0, 'RIFF'); dv.setUint32(4, 36 + pcm.byteLength, true); writeStr(8, 'WAVE');
        writeStr(12, 'fmt '); dv.setUint32(16, 16, true); dv.setUint16(20, 1, true); dv.setUint16(22, channels, true);
        dv.setUint32(24, targetRate, true); dv.setUint32(28, targetRate * channels * 2, true); dv.setUint16(32, channels * 2, true); dv.setUint16(34, 16, true);
        writeStr(36, 'data'); dv.setUint32(40, pcm.byteLength, true);
        const blob = new Blob([header, pcm.buffer], { type: 'audio/wav' });
        return new File([blob], file.name.replace(/\.[^.]+$/, '') + '.wav', { type: 'audio/wav' });
    }

    function buildAudioSnapshot() {
        const p = state.selected;
        if (!p) throw new Error('No model selected.');
        const { task } = audioTaskMeta(p);
        const mode = state.mode;
        const music = mode === 'music';
        const speak = mode === 'speech';
        const transcribe = mode === 'transcribe';
        const transform = mode === 'audio';

        const caps = state.audioCaps || {};
        const options = collectAudioOptions();
        const text = $('pgAudioText').value.trim();
        const language = $('pgAudioLanguage').value.trim();
        const instrumental = !!$('pgAudioInstrumental')?.checked;
        const lyrics = music && !instrumental ? $('pgAudioLyrics').value : '';
        const abc = music && caps.hasAbc ? $('pgAudioAbc').value.trim() : '';

        if (music) {
            if (!text) throw new Error('Enter a music description.');
            if (abc) { delete options.abc; delete options.abc_file; }
            const outChoices = outputChoices().map(o => o.value);
            let out = $('pgAudioOutput')?.value || caps.output || 'audio';
            if (!outChoices.includes(out)) out = 'audio';
            const hasStop = v => !!caps.hasStopAfter && (caps.stopValues || []).includes(v);
            const hasGenScore = !!caps.hasGenerateScore;
            const hasSuppliedAbc = !!abc || (typeof options.abc === 'string' && options.abc.trim() !== '') || !!options.abc_file;
            if (out === 'score') {
                if (hasStop('abc')) options.stop_after = 'abc';
            } else if (out === 'semantic') {
                if (hasStop('semantic')) options.stop_after = 'semantic';
            } else if (out === 'score_audio') {
                if (hasStop('audio')) options.stop_after = 'audio';
                if (hasGenScore) options.generate_score = !hasSuppliedAbc;
            } else {
                if (hasStop('audio')) options.stop_after = 'audio';
                if (hasGenScore) options.generate_score = false;
            }
            if (instrumental || lyrics) delete options.lyrics;
            if (language) delete options.language;
        } else if (speak) {
            if (task !== 'clon' && !text) throw new Error('Enter text to speak.');
            if (task === 'clon' && !text) throw new Error('Enter text to speak.');
        } else if (transcribe) {
            if (!$('pgAudioSourceFile').files?.[0]) throw new Error('Choose an audio file to transcribe.');
            if (task === 'align' && !text) throw new Error('Enter the transcript to align.');
        } else if (transform) {
            if (!$('pgAudioSourceFile').files?.[0]) throw new Error('Choose a source audio file.');
        }

        const sourceFile = (transcribe || transform) ? ($('pgAudioSourceFile').files?.[0] || null) : null;
        const voiceFile = $('pgAudioVoiceRefFile').files?.[0] || null;
        const voiceRefVisible = !$('pgAudioVoiceRefWrap').classList.contains('hidden');
        const selectedVoiceFile = voiceRefVisible ? voiceFile : null;

        const payload = {
            text,
            lyrics,
            language,
            referenceText: $('pgAudioRefTextWrap').classList.contains('hidden') ? '' : $('pgAudioRefText').value.trim(),
            voiceId: $('pgAudioVoiceWrap').classList.contains('hidden') ? '' : $('pgAudioVoice').value.trim(),
            scoreAbc: abc,
            options,
            stream: $('pgAudioPlayWhileGenerating')?.checked || false,
        };
        const count = music ? Math.max(1, Math.min(4, parseInt($('pgAudioCount').value, 10) || 1)) : 1;
        return {
            presetId: p.id, mode, task, family: p.family || '', audioMode: p.audioMode || 'offline',
            payload, count, sourceFile, voiceFile: selectedVoiceFile,
            attachments: [
                sourceFile ? { kind: 'audio', name: sourceFile.name, size: sourceFile.size } : null,
                selectedVoiceFile ? { kind: 'voiceRef', name: selectedVoiceFile.name, size: selectedVoiceFile.size } : null,
            ].filter(Boolean),
            label: $('pgLabel')?.value || '',
        };
    }

    async function runAudio(snapshot = null) {
        if (state.audioBusy || !state.selected) return;
        let snap;
        try { snap = snapshot || buildAudioSnapshot(); }
        catch (e) { alert(e.message); return; }
        const p = state.selected;
        if (snap.presetId !== p.id) { alert('The selected model changed. Generate again.'); return; }
        const { mode, task, payload } = snap;
        const count = snap.count || 1;
        const playLive = !!payload.stream && snap.audioMode === 'streaming';

        state.audioBusy = true;
        $('pgAudioRun').disabled = true;
        $('pgAudioStop').classList.remove('hidden');
        updateAudioRerunState();
        setBusyStatus('pgAudioStatus', `Preparing audio…`);
        let preparedSource = null, preparedVoice = null;
        try {
            if (snap.sourceFile) preparedSource = await prepareAudioFile(snap.sourceFile, mode === 'transcribe');
            if (snap.voiceFile) {
                preparedVoice = await prepareAudioFile(snap.voiceFile, false);
                if (preparedVoice.size > 5 * 1024 * 1024) {
                    // Try a compact 16 kHz mono WAV before failing.
                    preparedVoice = await prepareAudioFile(snap.voiceFile, true);
                    if (preparedVoice.size > 5 * 1024 * 1024) throw new Error('Voice reference is larger than the 5 MB inline limit; use a shorter clip.');
                }
            }
        } catch (e) {
            state.audioBusy = false; $('pgAudioRun').disabled = false; $('pgAudioStop').classList.add('hidden');
            $('pgAudioStatus').textContent = 'Failed';
            $('pgAudioStatus').dataset.base = 'Failed';
            stopBusyStatus();
            updateAudioRerunState();
            alert(e.message || String(e));
            return;
        }

        let aborted = false;
        for (let runIndex = 0; runIndex < count; runIndex++) {
            if (aborted) break;
            const runPayload = JSON.parse(JSON.stringify(payload));
            if (count > 1) {
                const opts = runPayload.options || (runPayload.options = {});
                const baseSeed = opts.seed !== undefined ? Number(opts.seed) : null;
                opts.seed = baseSeed != null && isFinite(baseSeed) ? (baseSeed + runIndex) >>> 0 : randomSeed();
            }
            const caption = `${p.name} · ${MODE_META[mode].label}${count > 1 ? ` · run ${runIndex + 1} of ${count}` : ''}`;
            const bubble = addAssistantBubble(caption);
            let streamedText = '';
            let firstEvent = true;
            state.liveAudio = null;
            if (playLive) state.liveAudio = createLivePlayer();
            state.abort = new AbortController();
            let resultReceived = false;
            const startedAt = performance.now();
            startBusyStatus('pgAudioStatus', () => {
                const elapsed = ((performance.now() - startedAt) / 1000).toFixed(0);
                const last = $('pgAudioStatus').dataset.base || 'Generating';
                return `${last} · ${elapsed}s`;
            });
            try {
                const form = new FormData();
                form.append('presetId', p.id);
                form.append('payload', JSON.stringify(runPayload));
                if (preparedSource) form.append('audio', preparedSource, preparedSource.name);
                if (preparedVoice) form.append('voiceRef', preparedVoice, preparedVoice.name);

                await postSse('/api/playground/audio/run', { method: 'POST', body: form, signal: state.abort.signal }, async (evt, data) => {
                    if (evt === 'status') {
                        const phase = data.phase === 'loading' ? `Loading model on ${data.server || ''}…`
                            : data.phase === 'waiting' ? 'Waiting for server…'
                                : data.phase === 'streaming' ? 'Streaming audio…' : 'Generating…';
                        $('pgAudioStatus').dataset.base = phase.replace(/…$/, '');
                        $('pgAudioStatus').textContent = phase;
                    } else if (evt === 'text') {
                        streamedText = data.text || (streamedText + (data.delta || ''));
                        bubble.setPlainContent(streamedText);
                    } else if (evt === 'audioChunk') {
                        if (state.liveAudio && data.audio) await state.liveAudio.push(data.audio);
                    } else if (evt === 'error') {
                        bubble.setError(data.message || 'Audio generation failed.');
                        $('pgAudioStatus').textContent = data.message || 'Failed';
                        $('pgAudioStatus').dataset.base = 'Failed';
                    } else if (evt === 'result') {
                        resultReceived = true;
                        renderAudioResult(bubble, data, streamedText);
                        setBubbleResult(bubble, 'audio', sanitizeAudioResultData(data));
                        persistCurrentConversation();
                        $('pgAudioStatus').dataset.base = 'Done';
                        $('pgAudioStatus').textContent = 'Done';
                        await recordRun({
                            presetId: p.id, sessionId: state.sessionId, label: snap.label,
                            coldStart: !!data.coldStart, messageCount: 1,
                            requestParams: JSON.stringify(runPayload.options || {}),
                            prompt: runPayload.text || runPayload.lyrics || '',
                            response: data.text || (data.mediaId ? '[audio]' : ''), finishReason: 'stop', error: null,
                            totalMs: data.totalMs, promptTokens: 0, completionTokens: 0,
                            modality: mode, task,
                            mediaId: data.mediaId || null, mediaMime: data.mime || null,
                            mediaDurationMs: data.timing?.audio_duration_ms ?? null,
                            attachments: snap.attachments.length ? JSON.stringify(snap.attachments) : null,
                        }, null);
                    }
                });
            } catch (e) {
                if (e.name === 'AbortError') {
                    bubble.setError('Stopped.');
                    $('pgAudioStatus').textContent = 'Stopped';
                    $('pgAudioStatus').dataset.base = 'Stopped';
                    aborted = true;
                } else {
                    bubble.setError(e.message || String(e));
                    $('pgAudioStatus').textContent = 'Failed';
                    $('pgAudioStatus').dataset.base = 'Failed';
                }
            } finally {
                stopBusyStatus();
                state.liveAudio?.stop();
                state.liveAudio = null;
                state.abort = null;
                if (resultReceived) state.lastAudio = snap;
            }
        }
        state.audioBusy = false;
        $('pgAudioRun').disabled = false;
        $('pgAudioStop').classList.add('hidden');
        updateAudioRerunState();
        persistCurrentConversation();
        refreshPresetsForSelection();
    }

    function renderAudioResult(bubble, data, streamedText) {
        const text = data.text || streamedText || '';
        if (data.kind === 'Transcription') {
            bubble.setPlainContent(text || '(empty transcript)');
        } else {
            bubble.setContent(text || '');
        }
        const media = Array.isArray(data.media) && data.media.length
            ? data.media
            : (data.url ? [{ mediaId: data.mediaId, url: data.url, downloadUrl: data.downloadUrl, mime: data.mime, sampleRate: data.sampleRate, channels: data.channels }] : []);
        let mediaHtml = '';
        if (media.length) {
            mediaHtml += media.map((m, i) => {
                const mime = m.mime || 'audio/wav';
                const isAudio = mime.startsWith('audio/');
                if (!isAudio) return '';
                const label = m.label || (media.length > 1 ? `Audio ${i + 1}` : 'Audio');
                const kindLabel = mime.includes('wav') ? 'WAV' : mime.includes('mpeg') ? 'MP3' : mime.includes('flac') ? 'FLAC' : mime.includes('ogg') ? 'OGG' : mime.includes('mp4') ? 'M4A' : 'audio';
                return `<div class="rounded-lg border border-gray-700/50 bg-gray-900/20 p-2 space-y-1">` +
                    `<audio controls preload="metadata" class="w-full" src="${esc(m.url)}"></audio>` +
                    `<div class="flex flex-wrap items-center gap-2 text-xs">` +
                    `<span class="text-text-primary font-medium">${esc(label)}</span>` +
                    `<a class="text-neon-cyan hover:underline" href="${esc(m.downloadUrl || m.url)}" download>Download ${esc(kindLabel)}</a>` +
                    (m.sampleRate ? `<span class="text-text-secondary">${esc(String(m.sampleRate))} Hz${m.channels ? ` · ${esc(String(m.channels))} ch` : ''}</span>` : '') +
                    (m.bytes ? `<span class="text-text-secondary">${fmtBytes(m.bytes)}</span>` : '') +
                    `</div></div>`;
            }).join('');
        }
        const artifacts = Array.isArray(data.artifacts) ? data.artifacts : [];
        if (artifacts.length) {
            mediaHtml += artifacts.map(a => {
                const isAbc = (a.mime || '').includes('abc') || /score|abc/i.test(`${a.id} ${a.kind}`);
                const link = a.url ? `<a class="text-neon-cyan hover:underline" href="${esc(a.downloadUrl || a.url)}" download>Download ${isAbc ? 'ABC score' : 'artifact'}</a>` : '';
                const preview = a.preview ? `<pre class="mt-1 max-h-60 overflow-auto whitespace-pre-wrap font-mono text-[11px] text-text-secondary bg-black/20 p-2 rounded">${esc(a.preview)}</pre>` : '';
                const copyBtn = a.preview ? `<button type="button" class="pg-copy-artifact text-xs text-neon-cyan hover:underline" data-artifact-index="${artifacts.indexOf(a)}">Copy</button>` : '';
                const err = a.error ? `<span class="text-neon-red">${esc(a.error)}</span>` : '';
                if (isAbc || a.preview) {
                    return `<details class="rounded-lg border border-gray-700/50 bg-gray-900/20 p-2 text-xs" ${isAbc && a.preview ? 'open' : ''}>` +
                        `<summary class="cursor-pointer text-neon-cyan flex items-center justify-between gap-2"><span>${esc(a.id || a.kind || 'Artifact')}${a.mime ? ` · ${esc(a.mime)}` : ''}</span><span class="flex gap-2">${copyBtn}${link}</span></summary>${preview}</details>`;
                }
                return `<div class="flex items-center gap-2 text-xs text-text-secondary"><span>${esc(a.id || a.kind || 'artifact')}</span>${err}${link}</div>`;
            }).join('');
        }
        if (data.customSchemaOutput) {
            mediaHtml += `<details class="text-xs"><summary class="cursor-pointer text-neon-cyan">Custom output</summary><pre class="mt-1 max-h-60 overflow-auto whitespace-pre-wrap text-text-secondary">${esc(JSON.stringify(data.customSchemaOutput, null, 2))}</pre></details>`;
        }
        if (data.words?.length || data.segments?.length || data.speakerTurns?.length) {
            mediaHtml += `<details class="text-xs"><summary class="cursor-pointer text-neon-cyan">Transcript details</summary>` +
                `<div class="mt-1 max-h-64 overflow-auto text-text-secondary space-y-2">` +
                (data.segments?.length ? `<div><div class="font-semibold text-[11px] uppercase">Segments</div>${data.segments.map(s => `<div>${s.start != null ? `${Number(s.start).toFixed(2)}s` : `${s.start_sample}`}${s.end != null ? `–${Number(s.end).toFixed(2)}s` : ''}: ${esc(s.text || '')}</div>`).join('')}</div>` : '') +
                (data.speakerTurns?.length ? `<div><div class="font-semibold text-[11px] uppercase">Speakers</div><pre class="whitespace-pre-wrap">${esc(JSON.stringify(data.speakerTurns, null, 2))}</pre></div>` : '') +
                (data.words?.length ? `<details><summary class="cursor-pointer">${data.words.length} words</summary><pre class="whitespace-pre-wrap">${esc(JSON.stringify(data.words, null, 2))}</pre></details>` : '') +
                `</div></details>`;
        }
        if (data.kind === 'Transcription' && text) {
            mediaHtml += `<div class="flex flex-wrap gap-2 text-xs"><button type="button" class="pg-download-transcript text-neon-cyan hover:underline" data-ext="txt">Download transcript (.txt)</button>` +
                `<button type="button" class="pg-download-transcript text-neon-cyan hover:underline" data-ext="json">Download details (.json)</button></div>`;
        }
        if (mediaHtml) bubble.addMedia(mediaHtml);
        bubble._resultData = data;
        bubble._transcriptText = text;
        bubble.el.querySelectorAll('.pg-copy-artifact').forEach(btn => btn.addEventListener('click', e => {
            const a = artifacts[+btn.dataset.artifactIndex];
            copyText(a?.preview || '', btn);
        }));
        bubble.el.querySelectorAll('.pg-download-transcript').forEach(btn => btn.addEventListener('click', () => {
            const ext = btn.dataset.ext;
            if (ext === 'txt') downloadText('transcript.txt', text + '\n');
            else downloadText('transcript-details.json', JSON.stringify({ text, ...data }, null, 2), 'application/json');
        }));
        const stats = [];
        if (data.totalMs != null) stats.push(chip('Total', fmtMs(data.totalMs)));
        if (data.loadMs != null && data.coldStart) stats.push(chip('Load', fmtMs(data.loadMs)));
        if (data.timing?.audio_duration_ms != null) stats.push(chip('Audio', `${(data.timing.audio_duration_ms / 1000).toFixed(1)} s`));
        if (data.timing?.rtf != null) stats.push(chip('RTF', Number(data.timing.rtf).toFixed(2)));
        if (data.timing?.ttft_ms != null) stats.push(chip('TTFT', fmtMs(data.timing.ttft_ms)));
        if (data.coldStart) stats.push(`<span class="px-2 py-0.5 rounded-md border border-tint-magenta text-neon-magenta">cold start</span>`);
        bubble.setStats(stats.join(' '));
    }

    // ---------- Image / Video panel ----------
    let imageCapsFor = null;
    let imageCapsLoadingFor = null;

    function updateAudioRerunState() {
        const btn = $('pgAudioRerun'); if (!btn) return;
        btn.disabled = !!state.audioBusy || !state.lastAudio || state.lastAudio.presetId !== state.selected?.id;
    }

    function updateImageRerunState() {
        const btn = $('pgImageRerun'); if (!btn) return;
        btn.disabled = !!state.imageBusy || !state.lastImage || state.lastImage.presetId !== state.selected?.id;
    }

    async function updateImagePanel() {
        const p = state.selected;
        if (!p || state.mode !== 'image') return;
        syncImageKind();
        const hint = $('pgImageCapabilityHint');
        const defaults = p.image?.defaults || {};
        const setPlaceholder = (id, v) => { const el = $(id); if (el && v != null) el.placeholder = String(v); };
        setPlaceholder('pgImageWidth', defaults.width);
        setPlaceholder('pgImageHeight', defaults.height);
        setPlaceholder('pgImageSteps', defaults.sample_steps);
        setPlaceholder('pgImageCfg', defaults.txt_cfg);
        setPlaceholder('pgImageSampler', defaults.sample_method);
        setPlaceholder('pgImageScheduler', defaults.scheduler);
        setPlaceholder('pgImageSeed', defaults.seed);
        if (!$('pgImageNegative').value && defaults.negative_prompt) $('pgImageNegative').placeholder = String(defaults.negative_prompt);
        if (imageCapsFor?.presetId === p.id && imageCapsFor.caps) { renderImageCapabilities(imageCapsFor.caps); return; }
        imageCapsFor = null;
        if (!p.loaded) {
            hint.textContent = 'Model not loaded — inputs use preset defaults. Load the model to read its supported modes, samplers and limits.';
            return;
        }
        if (imageCapsLoadingFor === p.id) return;
        imageCapsLoadingFor = p.id;
        hint.textContent = 'Reading capabilities from the generation server…';
        try {
            const r = await fetch(`/api/playground/generation/capabilities?presetId=${encodeURIComponent(p.id)}`);
            const caps = await r.json();
            if (state.selected?.id !== p.id) return;
            imageCapsFor = { presetId: p.id, caps };
            if (!caps.loaded) { hint.textContent = 'Model not loaded — load it to read capabilities.'; return; }
            if (caps.error) { hint.textContent = caps.error; return; }
            renderImageCapabilities(caps);
        } catch (e) { hint.textContent = 'Capabilities unavailable: ' + e.message; }
        finally { if (imageCapsLoadingFor === p.id) imageCapsLoadingFor = null; }
    }

    function renderImageCapabilities(caps) {
        const hint = $('pgImageCapabilityHint');
        const samplers = Array.isArray(caps.samplers) ? caps.samplers : [];
        const schedulers = Array.isArray(caps.schedulers) ? caps.schedulers : [];
        $('pgImageSamplers').innerHTML = samplers.map(s => `<option value="${esc(s)}"></option>`).join('');
        $('pgImageSchedulers').innerHTML = schedulers.map(s => `<option value="${esc(s)}"></option>`).join('');
        const modes = Array.isArray(caps.supported_modes) ? caps.supported_modes : [];
        const kindSel = $('pgImageKind');
        const availableKinds = [];
        if (modes.includes('img_gen') || caps.defaults_by_mode?.img_gen) availableKinds.push(['image', 'Image']);
        if (modes.includes('vid_gen') || caps.defaults_by_mode?.vid_gen) availableKinds.push(['video', 'Video']);
        if (availableKinds.length && kindSel) {
            const cur = kindSel.value;
            kindSel.innerHTML = availableKinds.map(([v, l]) => `<option value="${v}">${l}</option>`).join('');
            kindSel.value = availableKinds.some(([v]) => v === cur) ? cur : availableKinds[0][0];
            syncImageKind();
        }
        const modeKey = kindSel?.value === 'video' ? 'vid_gen' : 'img_gen';
        const d = caps.defaults_by_mode?.[modeKey] || caps.defaults || {};
        const set = (id, v) => { const el = $(id); if (el && v != null && !el.value) el.placeholder = String(v); };
        set('pgImageWidth', d.width); set('pgImageHeight', d.height); set('pgImageSteps', d.sample_params?.sample_steps ?? d.steps);
        set('pgImageCfg', d.sample_params?.guidance?.txt_cfg ?? d.cfg_scale ?? d.guidance);
        set('pgImageSampler', d.sample_params?.sample_method ?? d.sampler);
        set('pgImageScheduler', d.sample_params?.scheduler ?? d.scheduler);
        set('pgImageSeed', d.seed);
        if (d.video_frames != null && $('pgImageFrames')) $('pgImageFrames').placeholder = String(d.video_frames);
        if (d.fps != null && $('pgImageFps')) $('pgImageFps').placeholder = String(d.fps);
        if (d.negative_prompt != null && $('pgImageNegative')) $('pgImageNegative').placeholder = String(d.negative_prompt);
        const features = caps.features_by_mode?.[modeKey] || {};
        const bits = [];
        if (modes.length) bits.push(`Modes: ${modes.join(', ')}`);
        bits.push(`Features: ${Object.entries(features).filter(([, v]) => v).map(([k]) => k).join(', ') || 'default'}`);
        const loras = Array.isArray(caps.loras) ? caps.loras : [];
        if (loras.length) bits.push(`LoRAs: ${loras.map(l => l.name || l.path).slice(0, 5).join(', ')}`);
        if (caps.limits?.max_generation_pixels) bits.push(`max ${caps.limits.max_generation_pixels.toLocaleString()} px`);
        hint.textContent = bits.join(' · ');
    }

    async function fileToDataUrl(file) {
        return new Promise((res, rej) => {
            const fr = new FileReader();
            fr.onload = () => res(fr.result);
            fr.onerror = () => rej(new Error(`Could not read ${file.name}`));
            fr.readAsDataURL(file);
        });
    }

    async function buildImageSnapshot() {
        const p = state.selected;
        if (!p) throw new Error('No model selected.');
        let extra = {};
        const adv = $('pgImageAdvanced').value.trim();
        if (adv) {
            try {
                const parsed = JSON.parse(adv);
                if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) throw new Error('must be a JSON object');
                extra = parsed;
            } catch (e) { throw new Error('Advanced request JSON: ' + e.message); }
        }
        const prompt = $('pgImagePrompt').value.trim();
        if (!prompt) throw new Error('Enter a prompt.');
        const kind = $('pgImageKind').value;
        const request = JSON.parse(JSON.stringify(extra));
        request.prompt = prompt;
        const put = (key, id, num = false) => {
            const el = $(id); if (!el) return;
            const raw = el.value.trim(); if (raw === '') return;
            request[key] = num ? Number(raw) : raw;
        };
        put('negative_prompt', 'pgImageNegative');
        put('width', 'pgImageWidth', true);
        put('height', 'pgImageHeight', true);
        put('seed', 'pgImageSeed', true);
        const sample = request.sample_params && typeof request.sample_params === 'object' && !Array.isArray(request.sample_params)
            ? { ...request.sample_params } : {};
        const s = (key, id, num = false) => {
            const el = $(id); if (!el) return;
            const raw = el.value.trim(); if (raw === '') return;
            sample[key] = num ? Number(raw) : raw;
        };
        s('sample_steps', 'pgImageSteps', true);
        s('sample_method', 'pgImageSampler');
        s('scheduler', 'pgImageScheduler');
        const cfgRaw = $('pgImageCfg').value.trim();
        if (cfgRaw !== '') {
            const guidance = sample.guidance && typeof sample.guidance === 'object' && !Array.isArray(sample.guidance)
                ? { ...sample.guidance } : {};
            sample.guidance = { ...guidance, txt_cfg: Number(cfgRaw) };
        }
        if (Object.keys(sample).length) request.sample_params = sample;
        if (kind === 'video') {
            delete request.batch_count;
            const frames = $('pgImageFrames').value.trim();
            if (frames !== '') request.video_frames = Number(frames);
            const fps = $('pgImageFps').value.trim();
            if (fps !== '') request.fps = Number(fps);
        } else {
            const batch = $('pgImageBatch').value.trim();
            if (batch !== '') request.batch_count = Number(batch);
            delete request.video_frames; delete request.fps;
        }
        const initFile = $('pgImageInit').files?.[0] || null;
        const endFile = kind === 'video' ? ($('pgImageEnd').files?.[0] || null) : null;
        if (initFile) request.init_image = await fileToDataUrl(initFile);
        if (endFile) request.end_image = await fileToDataUrl(endFile);
        return {
            presetId: p.id, kind, request,
            initFile, endFile,
            attachments: [
                initFile ? { kind: 'image', name: initFile.name, size: initFile.size } : null,
                endFile ? { kind: 'endImage', name: endFile.name, size: endFile.size } : null,
            ].filter(Boolean),
            label: $('pgLabel')?.value || '',
        };
    }

    function snapshotRequestForRecord(request) {
        const copy = { ...(request || {}) };
        for (const key of ['init_image', 'end_image']) {
            if (typeof copy[key] === 'string' && copy[key].length > 200) copy[key] = '<image omitted>';
        }
        return JSON.stringify(copy);
    }

    async function runImage(snapshot = null) {
        if (state.imageBusy || !state.selected) return;
        const p = state.selected;
        state.imageBusy = true;
        let snap;
        try { snap = snapshot || await buildImageSnapshot(); }
        catch (e) { state.imageBusy = false; alert(e.message); return; }
        if (snap.presetId !== p.id || state.selected?.id !== p.id) {
            state.imageBusy = false;
            alert('The selected model changed. Generate again.');
            return;
        }
        state.lastImage = null;
        $('pgImageRun').disabled = true;
        updateImageRerunState();
        $('pgImageStop').classList.remove('hidden');
        $('pgImageStatus').textContent = 'Submitting…';
        $('pgImageStatus').dataset.base = 'Submitting';
        const bubble = addAssistantBubble(`${p.name} · ${snap.kind}${request_count(snap) > 1 ? ` ×${request_count(snap)}` : ''}`);
        state.abort = new AbortController();
        const startedAt = performance.now();
        startBusyStatus('pgImageStatus', () => {
            const base = $('pgImageStatus').dataset.base || 'Generating';
            return `${base} · ${((performance.now() - startedAt) / 1000).toFixed(0)}s`;
        });
        try {
            await postSse('/api/playground/generation/run', {
                method: 'POST', headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ presetId: p.id, kind: snap.kind, request: snap.request }),
                signal: state.abort.signal,
            }, async (evt, data) => {
                if (evt === 'status') {
                    const parts = [data.phase];
                    if (data.step != null) parts.push(`${data.step}/${data.totalSteps || '?'}`);
                    const base = parts.filter(Boolean).join(' · ');
                    $('pgImageStatus').dataset.base = base;
                    $('pgImageStatus').textContent = base;
                } else if (evt === 'preview') {
                    if (data.b64) $('pgImagePreview').innerHTML = `<img src="data:image/png;base64,${esc(data.b64)}" class="h-16 rounded border border-gray-600" alt="preview" />`;
                } else if (evt === 'error') {
                    bubble.setError(data.message || 'Generation failed.');
                    $('pgImageStatus').dataset.base = 'Failed';
                    $('pgImageStatus').textContent = 'Failed';
                } else if (evt === 'cancelled') {
                    bubble.setError('Cancelled.');
                    $('pgImageStatus').dataset.base = 'Cancelled';
                    $('pgImageStatus').textContent = 'Cancelled';
                } else if (evt === 'result') {
                    renderImageResult(bubble, data);
                    setBubbleResult(bubble, 'image', sanitizeImageResultData(data));
                    persistCurrentConversation();
                    $('pgImageStatus').dataset.base = 'Done';
                    $('pgImageStatus').textContent = 'Done';
                    $('pgImagePreview').innerHTML = '';
                    state.lastImage = snap;
                    await recordRun({
                        presetId: p.id, sessionId: state.sessionId, label: snap.label,
                        coldStart: !!data.coldStart, messageCount: 1, requestParams: snapshotRequestForRecord(snap.request),
                        prompt: snap.request.prompt, response: '[image]', finishReason: 'stop', error: null, totalMs: data.totalMs,
                        promptTokens: 0, completionTokens: 0, modality: 'image', task: snap.kind,
                        mediaId: data.media?.[0]?.mediaId || null, mediaMime: data.media?.[0]?.mime || null,
                        attachments: snap.attachments.length ? JSON.stringify(snap.attachments) : null,
                    }, null);
                }
            });
        } catch (e) {
            if (e.name === 'AbortError') {
                bubble.setError('Stopped.');
                $('pgImageStatus').textContent = 'Stopped';
                $('pgImageStatus').dataset.base = 'Stopped';
            } else {
                bubble.setError(e.message || String(e));
                $('pgImageStatus').textContent = 'Failed';
                $('pgImageStatus').dataset.base = 'Failed';
            }
        } finally {
            stopBusyStatus();
            state.imageBusy = false;
            $('pgImageRun').disabled = false;
            $('pgImageStop').classList.add('hidden');
            state.abort = null;
            updateImageRerunState();
            persistCurrentConversation();
        }
    }

    function request_count(snap) { return snap.kind === 'image' ? (Number(snap.request?.batch_count) || 1) : 1; }

    function extractImages(value, out = [], seen = new Set()) {
        if (value == null) return out;
        if (typeof value === 'string') {
            if (value.startsWith('data:image/') && value.length > 100) { if (!seen.has(value)) { seen.add(value); out.push(value); } }
            else if (/^[A-Za-z0-9+/]{200,}={0,2}$/.test(value)) {
                if (!seen.has(value)) { seen.add(value); out.push('data:image/png;base64,' + value); }
            } else if (value.startsWith('/') || value.startsWith('http')) {
                if (!seen.has(value)) { seen.add(value); out.push(value); }
            }
            return out;
        }
        if (Array.isArray(value)) { value.forEach(v => extractImages(v, out, seen)); return out; }
        if (typeof value === 'object') {
            for (const [k, v] of Object.entries(value)) {
                if (['preview', 'thumbnail'].includes(k)) continue;
                if (k === 'b64_json' && typeof v === 'string') {
                    const url = v.startsWith('/') || v.startsWith('data:') || v.startsWith('http') ? v : 'data:image/png;base64,' + v;
                    if (!seen.has(url)) { seen.add(url); out.push(url); }
                } else extractImages(v, out, seen);
            }
        }
        return out;
    }

    function renderImageResult(bubble, data) {
        const media = Array.isArray(data.media) ? data.media : [];
        let html = '';
        if (media.length) {
            html = media.map((m, i) => {
                const isVideo = m.kind === 'video' || (m.mime || '').startsWith('video/');
                const src = esc(m.url);
                const download = esc(m.downloadUrl || m.url);
                if (isVideo) {
                    return `<div class="space-y-1"><video controls preload="metadata" class="max-w-full max-h-[30rem] rounded-lg border border-gray-700" src="${src}"></video>` +
                        `<a class="text-xs text-neon-cyan hover:underline" href="${download}" download>Download video ${i + 1}</a></div>`;
                }
                return `<div class="space-y-1"><img src="${src}" alt="Generated image ${i + 1}" class="max-w-full max-h-[30rem] rounded-lg border border-gray-700" />` +
                    `<a class="text-xs text-neon-cyan hover:underline" href="${download}" download>Download image ${i + 1}</a></div>`;
            }).join('');
        } else {
            const images = extractImages(data.result ?? data, [], new Set()).slice(0, 8);
            if (images.length) {
                html = images.map((src, i) =>
                    `<div class="space-y-1"><img src="${esc(src)}" alt="Generated image ${i + 1}" class="max-w-full max-h-[30rem] rounded-lg border border-gray-700" />` +
                    `<a class="text-xs text-neon-cyan hover:underline" href="${esc(src)}" download="generated-${i + 1}.png">Download image</a></div>`).join('');
            } else {
                bubble.setContent('```json\n' + JSON.stringify(data.result ?? data, null, 2) + '\n```');
            }
        }
        if (html) { bubble.clearContent(); bubble.addMedia(html); }
        const stats = [];
        if (data.totalMs != null) stats.push(chip('Total', fmtMs(data.totalMs)));
        if (data.generationMs != null) stats.push(chip('Generation', fmtMs(data.generationMs)));
        if (data.loadMs != null && data.coldStart) stats.push(chip('Load', fmtMs(data.loadMs)));
        if (data.coldStart) stats.push(`<span class="px-2 py-0.5 rounded-md border border-tint-magenta text-neon-magenta">cold start</span>`);
        bubble.setStats(stats.join(' '));
    }

    // ---------- Busy status timer ----------
    function setBusyStatus(id, text) {
        const el = $(id); if (!el) return;
        el.dataset.base = String(text || '').replace(/…$/, '');
        el.textContent = text;
    }

    function startBusyStatus(id, renderFn) {
        stopBusyStatus();
        state.busyTimer = setInterval(() => {
            const el = $(id); if (!el) return;
            el.textContent = renderFn();
        }, 500);
        const el = $(id); if (el) el.textContent = renderFn();
    }

    function stopBusyStatus() {
        if (state.busyTimer) clearInterval(state.busyTimer);
        state.busyTimer = null;
    }

    // ---------- Wiring ----------
    async function init() {
        loadSettings();
        await initBenchmarkControls();
        await fetchPresets();
        if (!state.presets.length) return;
        pickInitialPreset();
        refreshChatAttachments();
        syncOverrides();
        syncRepeatHint();
        syncChatSend();
        setChatBusy(false);
        updateSummary();
        renderEmptyState();
        bindCommonHtmlFilePreviews();

        // Model picker
        $('pgPresetButton')?.addEventListener('click', e => {
            e.stopPropagation();
            if ($('pgPresetMenu')?.classList.contains('hidden')) openPresetMenu(); else closePresetMenu();
        });
        $('pgPresetSearch')?.addEventListener('input', renderPresetMenu);
        $('pgPresetSearch')?.addEventListener('keydown', e => { if (e.key === 'Escape') closePresetMenu(); });
        presetSelect?.addEventListener('change', () => { if (state.byId.get(presetSelect.value)) selectPreset(presetSelect.value); });
        $('pgModes')?.addEventListener('click', e => { const b = e.target.closest?.('[data-mode]'); if (b) switchMode(b.dataset.mode); });
        $('pgLoad')?.addEventListener('click', loadModel);
        $('pgResetParams')?.addEventListener('click', () => {
            document.querySelectorAll('[data-param]').forEach(el => el.value = '');
            syncOverrides(); saveSettings();
        });
        document.querySelectorAll('aside input, aside select, aside textarea').forEach(el => {
            el.addEventListener('change', saveSettings);
            el.addEventListener('input', () => { syncOverrides(); syncRepeatHint(); saveSettings(); });
        });

        // Chat composer
        const input = $('pgInput');
        const autoGrow = () => { if (!input) return; input.style.height = 'auto'; input.style.height = input.scrollHeight + 'px'; syncChatSend(); };
        input?.addEventListener('input', autoGrow);
        input?.addEventListener('keydown', e => {
            if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) { e.preventDefault(); $('pgForm')?.requestSubmit(); }
        });
        $('pgForm')?.addEventListener('submit', e => {
            e.preventDefault();
            if (state.chatBusy || !input) return;
            const text = input.value;
            if (!text.trim() && !state.chatAttachments.length) return;
            input.value = ''; autoGrow();
            submitChat(text);
        });
        $('pgSend')?.addEventListener('click', () => { if (state.chatBusy) state.abort?.abort(); });
        $('pgClear')?.addEventListener('click', () => {
            state.abort?.abort();
            clearCurrentConversation();
            transcript.innerHTML = '';
            updateSummary();
            setChatBusy(false);
            resetComposerForNewChat();
            renderEmptyState();
            if (state.mode === 'image') $('pgImagePrompt')?.focus();
            else input?.focus();
        });
        $('pgRerun')?.addEventListener('click', () => {
            if (state.chatBusy) return;
            const idx = state.history.map(h => h.role).lastIndexOf('user');
            if (idx < 0) return;
            const user = state.history[idx];
            state.history = state.history.slice(0, idx + 1);
            addUserBubble(user.content || '', user.attachments || []);
            sendChatTurn(user.content || '');
        });
        $('pgAttach')?.addEventListener('click', () => $('pgChatFiles')?.click());
        $('pgChatFiles')?.addEventListener('change', e => handleChatFiles(Array.from(e.target.files || [])));
        $('pgForm')?.addEventListener('dragover', e => e.preventDefault());
        $('pgForm')?.addEventListener('drop', e => { e.preventDefault(); handleChatFiles(Array.from(e.dataTransfer?.files || [])); });
        input?.addEventListener('paste', e => {
            const files = Array.from(e.clipboardData?.files || []);
            if (files.length) { e.preventDefault(); handleChatFiles(files); }
        });
        document.addEventListener('keydown', function onEsc(e) {
            if (!document.body.contains(transcript)) { document.removeEventListener('keydown', onEsc); return; }
            if (e.key === 'Escape' && busy()) { e.preventDefault(); state.abort?.abort(); }
        });

        // Audio panel wiring
        $('pgAudioPanel')?.addEventListener('submit', e => { e.preventDefault(); runAudio(); });
        $('pgAudioStop')?.addEventListener('click', () => state.abort?.abort());
        $('pgAudioRerun')?.addEventListener('click', () => { if (state.lastAudio) runAudio(state.lastAudio); });
        $('pgAudioRandomSeed')?.addEventListener('click', () => { const el = $('pgAudioSeed'); if (el) el.value = randomSeed(); saveDraftFor(state.selected); });
        $('pgAudioResetDefaults')?.addEventListener('click', () => {
            document.querySelectorAll('#pgAudioPanel [data-audio-param]').forEach(el => el.value = '');
            if ($('pgAudioAdvanced')) $('pgAudioAdvanced').value = '';
            if ($('pgAudioCount')) $('pgAudioCount').value = '1';
            if ($('pgAudioOutput')) $('pgAudioOutput').value = 'audio';
            if (state.audioCaps) state.audioCaps.output = 'audio';
            if (state.selected) renderAudioParams();
            saveDraftFor(state.selected);
        });
        $('pgAudioOutput')?.addEventListener('change', () => {
            if (state.audioCaps) state.audioCaps.output = $('pgAudioOutput').value;
            state.pendingAudioOutput = null;
            if (state.selected) renderAudioParams();
            saveDraftFor(state.selected);
        });
        $('pgAudioInstrumental')?.addEventListener('change', () => { syncInstrumental(); saveDraftFor(state.selected); });
        document.querySelectorAll('[data-lyric-tag]').forEach(btn => btn.addEventListener('click', () => {
            if ($('pgAudioInstrumental')?.checked) $('pgAudioInstrumental').checked = false;
            syncInstrumental();
            const ta = $('pgAudioLyrics');
            if (!ta) return;
            const tag = btn.dataset.lyricTag;
            const start = ta.selectionStart ?? ta.value.length;
            const val = ta.value;
            const insert = (start > 0 && val[start - 1] !== '\n' ? '\n' : '') + tag + '\n';
            ta.value = val.slice(0, start) + insert + val.slice(ta.selectionEnd ?? start);
            ta.focus();
            ta.selectionStart = ta.selectionEnd = start + insert.length;
            saveDraftFor(state.selected);
        }));
        $('pgMusicExample')?.addEventListener('change', () => {
            const example = MUSIC_EXAMPLES[$('pgMusicExample').value];
            if (!example) return;
            if ($('pgAudioText')) $('pgAudioText').value = example.description;
            if ($('pgAudioInstrumental')) $('pgAudioInstrumental').checked = example.instrumental;
            if ($('pgAudioLyrics')) $('pgAudioLyrics').value = example.lyrics;
            syncInstrumental();
            const lang = $('pgAudioLanguage');
            if (lang) {
                if (example.instrumental) lang.value = 'zxx';
                else if (lang.value === 'zxx') lang.value = '';
            }
            saveDraftFor(state.selected);
        });
        $('pgMusicCopyInputs')?.addEventListener('click', () => {
            try {
                const snap = buildAudioSnapshot();
                copyText(JSON.stringify({ description: snap.payload.text, lyrics: snap.payload.lyrics, options: snap.payload.options, language: snap.payload.language }, null, 2), $('pgMusicCopyInputs'));
            } catch (e) { alert(e.message); }
        });
        $('pgAudioPanel')?.addEventListener('input', () => { if (!state.audioBusy) saveDraftFor(state.selected); });
        $('pgAudioPanel')?.addEventListener('change', () => { if (!state.audioBusy) saveDraftFor(state.selected); });
        bindAudioParamInputs($('pgAudioPanel'));

        // Image panel wiring
        $('pgImagePanel')?.addEventListener('submit', e => { e.preventDefault(); runImage(); });
        $('pgImageStop')?.addEventListener('click', () => state.abort?.abort());
        $('pgImageRerun')?.addEventListener('click', () => { if (state.lastImage) runImage(state.lastImage); });
        $('pgImageInitAttach')?.addEventListener('click', () => $('pgImageInit')?.click());
        $('pgImageEndAttach')?.addEventListener('click', () => $('pgImageEnd')?.click());
        $('pgImageRandomSeed')?.addEventListener('click', () => {
            const el = $('pgImageSeed'); if (el) el.value = '-1';
            state.lastImage = null;
            updateImageRerunState();
            saveDraftFor(state.selected);
        });
        $('pgImageKind')?.addEventListener('change', () => { syncImageKind(); saveDraftFor(state.selected); updateImagePanel(); });
        for (const panelId of ['pgImagePanel', 'pgImageSettings']) {
            const onImageInputChange = () => {
                if (state.imageBusy) return;
                // Any edit invalidates the old Re-run snapshot (prompt image/settings may have changed).
                state.lastImage = null;
                updateImageRerunState();
                saveDraftFor(state.selected);
            };
            $(panelId)?.addEventListener('input', onImageInputChange);
            $(panelId)?.addEventListener('change', onImageInputChange);
        }
        window.addEventListener('pagehide', () => {
            if (!document.body.contains(transcript)) return;
            persistCurrentConversation();
        });
        input?.focus();
    }

    function bindCommonHtmlFilePreviews() {
        const bind = (inputId, previewId, captionText) => {
            const input = $(inputId), preview = $(previewId);
            if (!input || !preview) return;
            const render = () => {
                const f = input.files?.[0];
                if (!f) {
                    preview.innerHTML = '';
                    preview.classList.add('hidden');
                    return;
                }
                preview.classList.remove('hidden');
                if (f.type.startsWith('image/')) {
                    const url = URL.createObjectURL(f);
                    preview.innerHTML =
                        `<div class="flex flex-col items-start gap-1">` +
                        `<div class="relative inline-block">` +
                        `<img src="${url}" class="h-20 w-20 rounded-lg border border-gray-600 object-cover" alt="${esc(captionText)} preview" title="${esc(f.name)}" />` +
                        `<button type="button" data-clear-file class="inline-flex items-center justify-center w-5 h-5 rounded-full bg-cyber-card border border-gray-600 text-text-secondary hover:text-neon-red hover:border-neon-red shadow-md" style="position:absolute;top:-6px;right:-6px" title="Remove ${esc(captionText)}" aria-label="Remove ${esc(captionText)}">` +
                        `<svg class="w-3.5 h-3.5" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true"><path stroke-linecap="round" stroke-linejoin="round" d="M3 6h18M8 6V4h8v2m-9 0 1 14h8l1-14M10 11v6M14 11v6"/></svg>` +
                        `</button>` +
                        `</div>` +
                        `<span class="text-[11px] text-text-secondary max-w-[10rem] truncate" title="${esc(f.name)}">${esc(f.name)}</span>` +
                        `</div>`;
                    preview.querySelector('[data-clear-file]')?.addEventListener('click', e => {
                        e.preventDefault();
                        e.stopPropagation();
                        input.value = '';
                        render();
                        state.lastImage = null;
                        updateImageRerunState();
                        saveDraftFor(state.selected);
                    });
                } else {
                    preview.innerHTML =
                        `<div class="flex flex-col items-start gap-1"><div class="relative inline-block">` +
                        `<span class="text-xs text-text-secondary">${esc(f.name)} (${fmtBytes(f.size)})</span>` +
                        `<button type="button" data-clear-file class="inline-flex items-center justify-center w-5 h-5 rounded-full bg-cyber-card border border-gray-600 text-text-secondary hover:text-neon-red hover:border-neon-red shadow-md" style="position:absolute;top:-6px;right:-6px" title="Remove ${esc(captionText)}" aria-label="Remove ${esc(captionText)}">` +
                        `<svg class="w-3.5 h-3.5" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true"><path stroke-linecap="round" stroke-linejoin="round" d="M3 6h18M8 6V4h8v2m-9 0 1 14h8l1-14M10 11v6M14 11v6"/></svg>` +
                        `</button></div>` +
                        `<span class="text-[11px] text-text-secondary">${esc(captionText)}</span></div>`;
                    preview.querySelector('[data-clear-file]')?.addEventListener('click', e => {
                        e.preventDefault();
                        e.stopPropagation();
                        input.value = '';
                        render();
                        state.lastImage = null;
                        updateImageRerunState();
                        saveDraftFor(state.selected);
                    });
                }
            };
            input.addEventListener('change', render);
            render();
        };
        bind('pgImageInit', 'pgImageInitPreview', 'Reference image');
        bind('pgImageEnd', 'pgImageEndPreview', 'End frame');
    }

    async function handleChatFiles(files) {
        for (const file of files) {
            if (!file) continue;
            const isImage = file.type.startsWith('image/');
            const isAudio = file.type.startsWith('audio/') || /\.(wav|mp3|flac|ogg|m4a|opus)$/i.test(file.name);
            if (!isImage && !isAudio) { alert(`${file.name}: only images and audio are supported`); continue; }
            if (file.size > 32 * 1024 * 1024) { alert(`${file.name}: file too large (max 32 MB)`); continue; }
            const dataUrl = await new Promise((res, rej) => { const fr = new FileReader(); fr.onload = () => res(fr.result); fr.onerror = rej; fr.readAsDataURL(file); });
            const ext = (file.name.split('.').pop() || '').toLowerCase();
            state.chatAttachments.push({ kind: isImage ? 'image' : 'audio', name: file.name, size: file.size, dataUrl, format: ext === 'mp3' ? 'mp3' : 'wav' });
        }
        $('pgChatFiles').value = '';
        refreshChatAttachments();
        syncChatSend();
    }

    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', init);
    else init();
})();
