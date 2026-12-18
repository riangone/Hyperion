// === Unified Model Catalog (/api/models?provider=...) ===
const _modelCatalogCache = {};

function _normalizeProviderKey(prov) {
    const p = (prov || '').toLowerCase();
    return p === 'gemini' ? 'antigravity' : p;
}

async function fetchModelsForProvider(prov, forceRefresh = false) {
    const key = _normalizeProviderKey(prov);
    if (!key || key === 'copilot') return [];
    if (!forceRefresh && Array.isArray(_modelCatalogCache[key]) && key !== 'lmstudio' && key !== 'llamacpp') {
        return _modelCatalogCache[key];
    }
    try {
        const r = await fetch(`/api/models?provider=${encodeURIComponent(key)}`);
        if (!r.ok) return _modelCatalogCache[key] || [];
        const list = await r.json();
        if (!Array.isArray(list)) return [];
        const normalized = list.map(m => {
            const val = typeof m === 'object' ? (m.value || '') : String(m);
            const rawLabel = typeof m === 'object' ? (m.label || val) : String(m);
            const isAvailable = typeof m === 'object' ? (m.available !== false) : true;
            const isDefault = typeof m === 'object' ? !!m.isDefault : false;
            const label = rawLabel
                + (isDefault && !rawLabel.includes('★') ? ' ★' : '')
                + (!isAvailable && !rawLabel.includes('配额用尽') ? ' (配额用尽)' : '');
            return {
                value: val,
                label,
                available: isAvailable,
                isDefault,
                variants: (typeof m === 'object' && Array.isArray(m.variants)) ? m.variants : [],
                capabilities: (typeof m === 'object' && m.capabilities) ? m.capabilities : { streaming: true, thinking: false }
            };
        });
        _modelCatalogCache[key] = normalized;
        return normalized;
    } catch {
        return _modelCatalogCache[key] || [];
    }
}

function _getCachedModelObj(prov, modelVal) {
    const list = _modelCatalogCache[_normalizeProviderKey(prov)] || [];
    if (modelVal) return list.find(m => m.value === modelVal);
    return list.find(m => m.isDefault) || list[0];
}

function _fillModelSelect(sel, models, preserveValue, prov) {
    if (!sel) return;
    if (!models || models.length === 0) {
        sel.classList.add('hidden');
        sel.innerHTML = '';
        return;
    }
    const curProv = prov || document.getElementById('provider-select')?.value || 'antigravity';
    let cur = preserveValue !== undefined ? preserveValue : sel.value;
    if (cur && !models.some(m => m.value === cur)) cur = '';

    const targetModel = cur
        ? models.find(m => m.value === cur)
        : models.find(m => m.isDefault);
    if (targetModel && targetModel.available === false) {
        const firstAvailable = models.find(m => m.available !== false);
        if (firstAvailable) {
            cur = firstAvailable.value;
            localStorage.setItem('aichat_model_' + curProv, cur);
        }
    }

    sel.innerHTML = '<option value="">Default</option>' + models.map(m =>
        `<option value="${escapeHtml(m.value)}">${escapeHtml(m.label)}</option>`
    ).join('');
    sel.value = cur || '';
    sel.classList.remove('hidden');
}

function _updateVariantAndThinking(modelVal, presetVariant, presetThinking) {
    const varSel = document.getElementById('variant-select');
    const thinkingCont = document.getElementById('thinking-toggle-container');
    const thinkingChk = document.getElementById('thinking-toggle');
    const thinkingHid = document.getElementById('thinking-hidden');
    if (!varSel || !thinkingCont) return;

    const curProv = document.getElementById('provider-select')?.value || 'antigravity';
    const modelObj = _getCachedModelObj(curProv, modelVal);

    const variants = modelObj?.variants;
    if (variants && variants.length > 0) {
        varSel.innerHTML = '<option value="">Default</option>' + variants.map(v => {
            const label = v.charAt(0).toUpperCase() + v.slice(1);
            return `<option value="${escapeHtml(v)}">${escapeHtml(label)}</option>`;
        }).join('');
        varSel.classList.remove('hidden');
        if (presetVariant !== undefined && presetVariant !== null && variants.includes(presetVariant)) {
            varSel.value = presetVariant;
        }
    } else {
        varSel.innerHTML = '';
        varSel.classList.add('hidden');
    }

    const canThink = !!(modelObj && modelObj.capabilities && modelObj.capabilities.thinking);
    const thinkingLbl = document.getElementById('thinking-toggle-label');
    if (canThink) {
        thinkingCont.classList.remove('hidden');
        const storageKey = `aichat_thinking_${curProv}_${modelVal || 'default'}`;
        const isEnabled = presetThinking !== undefined && presetThinking !== null
            ? !!presetThinking
            : localStorage.getItem(storageKey) === 'true';
        if (thinkingChk) thinkingChk.checked = isEnabled;
        if (thinkingHid) thinkingHid.value = isEnabled ? 'true' : '';
        if (thinkingLbl) {
            thinkingLbl.textContent = isEnabled ? 'Think*' : 'Think';
            thinkingLbl.classList.toggle('opacity-90', isEnabled);
            thinkingLbl.classList.toggle('opacity-40', !isEnabled);
        }
    } else {
        thinkingCont.classList.add('hidden');
        if (thinkingChk) thinkingChk.checked = false;
        if (thinkingHid) thinkingHid.value = '';
        if (thinkingLbl) {
            thinkingLbl.textContent = 'Think';
            thinkingLbl.classList.remove('opacity-90');
            thinkingLbl.classList.add('opacity-40');
        }
    }
}

async function populateModelSelect(prov, presetModel, presetVariant, presetThinking) {
    const sel = document.getElementById('model-select');
    if (!sel) return;
    const key = _normalizeProviderKey(prov);
    const saved = localStorage.getItem('aichat_model_' + prov);
    const desiredVal = presetModel !== undefined && presetModel !== null
        ? presetModel
        : (saved !== null ? saved : '');

    if (_modelCatalogCache[key]) {
        _fillModelSelect(sel, _modelCatalogCache[key], desiredVal, prov);
        _updateVariantAndThinking(sel.value, presetVariant, presetThinking);
    }
    const models = await fetchModelsForProvider(prov, key === 'lmstudio' || key === 'llamacpp');
    const currentProv = document.getElementById('provider-select')?.value || prov;
    if (_normalizeProviderKey(currentProv) !== key) return;
    const latestSaved = localStorage.getItem('aichat_model_' + prov);
    const finalDesired = presetModel !== undefined && presetModel !== null
        ? presetModel
        : (latestSaved !== null ? latestSaved : sel.value);
    _fillModelSelect(sel, models, finalDesired, prov);
    _updateVariantAndThinking(sel.value, presetVariant, presetThinking);
}

function onProviderChange(prov) {
    const tab = (typeof _chatWorkspace !== 'undefined') ? _chatWorkspace.getActiveTab() : null;
    if (tab) {
        tab.provider = prov || '';
        tab.model = '';
        tab.variant = '';
    }
    changeSessionProvider(prov);
    populateModelSelect(prov);
}

function onModelChange(val) {
    const curProv = document.getElementById('provider-select')?.value || 'antigravity';
    localStorage.setItem('aichat_model_' + curProv, val || '');
    const tab = (typeof _chatWorkspace !== 'undefined') ? _chatWorkspace.getActiveTab() : null;
    if (tab) {
        tab.model = val || '';
        tab.variant = '';
    }
    _updateVariantAndThinking(val);
}

function onVariantChange(val) {
    const tab = (typeof _chatWorkspace !== 'undefined') ? _chatWorkspace.getActiveTab() : null;
    if (tab) tab.variant = val || '';
}

function onThinkingToggle(checked) {
    const curProv = document.getElementById('provider-select')?.value || 'antigravity';
    const modelVal = document.getElementById('model-select')?.value || '';
    const thinkingHid = document.getElementById('thinking-hidden');
    const thinkingLbl = document.getElementById('thinking-toggle-label');
    if (thinkingHid) thinkingHid.value = checked ? 'true' : '';
    if (thinkingLbl) {
        thinkingLbl.textContent = checked ? 'Think*' : 'Think';
        thinkingLbl.classList.toggle('opacity-90', checked);
        thinkingLbl.classList.toggle('opacity-40', !checked);
    }
    const tab = (typeof _chatWorkspace !== 'undefined') ? _chatWorkspace.getActiveTab() : null;
    if (tab) tab.thinking = !!checked;
    localStorage.setItem(`aichat_thinking_${curProv}_${modelVal || 'default'}`, checked ? 'true' : 'false');
}

function initFooterModels() {
    const provSel = document.getElementById('provider-select');
    if (provSel) populateModelSelect(provSel.value);
}

function syncProjectProviders() {
    const m = document.querySelector('select[name="provider"]');
    const a = document.getElementById('edit-project-provider');
    if (!a) return;
    if (m && m.options.length > 0) {
        a.innerHTML = '<option value="">Default (Global)</option>' +
            Array.from(m.options).map(o => `<option value="${o.value}">${o.textContent}</option>`).join('');
    } else if (a.options.length === 0) {
        const defaults = [
            { value: '', text: 'Default (Global)' },
            { value: 'antigravity', text: 'Antigravity' },
            { value: 'copilot', text: 'GitHub Copilot' },
            { value: 'claude', text: 'Claude Code' },
            { value: 'codex', text: 'Codex' },
            { value: 'opencode', text: 'OpenCode' },
            { value: 'dsh', text: 'DeepSeek (DSH)' },
            { value: 'deepseek', text: 'DeepSeek (API)' },
            { value: 'lmstudio', text: 'LM Studio' },
            { value: 'llamacpp', text: 'llama.cpp' }
        ];
        a.innerHTML = defaults.map(o => `<option value="${o.value}">${o.text}</option>`).join('');
    }
}

function _updateProjectVariant(prov, modelVal, varSel, presetVariant) {
    if (!varSel) return;
    const modelObj = _getCachedModelObj(prov, modelVal);
    const variants = modelObj?.variants;
    if (variants && variants.length > 0) {
        varSel.innerHTML = '<option value="">Default</option>' + variants.map(v =>
            `<option value="${escapeHtml(v)}">${escapeHtml(v.charAt(0).toUpperCase() + v.slice(1))}</option>`
        ).join('');
        varSel.classList.remove('hidden');
        if (presetVariant) varSel.value = presetVariant;
    } else {
        varSel.innerHTML = '<option value="">Default</option>';
        varSel.classList.add('hidden');
    }
}

async function onProjectProviderChange(prov, presetModel, presetVariant) {
    const modelSel = document.getElementById('edit-project-model');
    const varSel = document.getElementById('edit-project-variant');
    if (!modelSel) return;
    if (!prov) {
        modelSel.innerHTML = '<option value="">Default Model</option>';
        modelSel.classList.add('hidden');
        if (varSel) {
            varSel.innerHTML = '<option value="">Default</option>';
            varSel.classList.add('hidden');
        }
        return;
    }
    const models = await fetchModelsForProvider(prov);
    if (models.length > 0) {
        modelSel.innerHTML = '<option value="">Default Model</option>' + models.map(m =>
            `<option value="${escapeHtml(m.value)}">${escapeHtml(m.label)}</option>`
        ).join('');
        modelSel.classList.remove('hidden');
        if (presetModel) modelSel.value = presetModel;
        modelSel.onchange = function () { _updateProjectVariant(prov, this.value, varSel, null); };
        _updateProjectVariant(prov, presetModel || modelSel.value || '', varSel, presetVariant);
    } else {
        modelSel.innerHTML = '<option value="">Default Model</option>';
        modelSel.classList.add('hidden');
        if (varSel) {
            varSel.innerHTML = '<option value="">Default</option>';
            varSel.classList.add('hidden');
        }
    }
}

// === Multi-Chat Workspace (Tabs) ===
class WorkspaceTab {
    constructor(id, sessionId = null, title = null) {
        this.id = id;
        this.sessionId = sessionId ? Number(sessionId) : null;
        this.title = title || '';
        this.provider = '';
        this.model = null;
        this.variant = null;
        this.thinking = null;
        this.projectId = null;
        this.projectName = '';
        this.projectPath = '';
        this.agentId = null;
        this.agentName = '';
        this.draft = '';
        this.attachments = [];
        this.isStreaming = false;
        this.isBgRunning = false;
        this.isCompletedUnread = false;
    }
}

const _chatWorkspace = {
    activeTabId: null,
    tabs: [],
    tabStages: new Map(),

    init() {
        if (this.tabs.length === 0) {
            const initialTab = new WorkspaceTab('tab_1');
            this.tabs.push(initialTab);
            this.activeTabId = initialTab.id;

            const initialBox = document.querySelector('#pane-primary-stage > #chat-box');
            if (initialBox) {
                const stage = document.createElement('div');
                stage.id = 'chat-stage-' + initialTab.id;
                stage.className = 'chat-session-stage';
                initialBox.parentNode.insertBefore(stage, initialBox);
                stage.appendChild(initialBox);
                this.tabStages.set(initialTab.id, stage);
            }
        }
        this.renderTabs();
        this.syncDisplay();
    },

    getTab(tabId) {
        return this.tabs.find(t => t.id === tabId) || null;
    },

    getActiveTab() {
        return this.getTab(this.activeTabId);
    },

    saveComposerState(tab = null) {
        const t = tab || this.getActiveTab();
        if (!t) return;
        const inputEl = document.getElementById('chat-input');
        if (inputEl) t.draft = inputEl.value || '';
        if (Array.isArray(pendingAttachments)) {
            t.attachments = pendingAttachments.slice();
        }
        const provSel = document.getElementById('provider-select');
        if (provSel && provSel.value) t.provider = provSel.value;
        const modSel = document.getElementById('model-select');
        if (modSel && !modSel.classList.contains('hidden')) t.model = modSel.value || '';
        const varSel = document.getElementById('variant-select');
        if (varSel && !varSel.classList.contains('hidden')) t.variant = varSel.value || '';
        const thinkChk = document.getElementById('thinking-toggle');
        const thinkCont = document.getElementById('thinking-toggle-container');
        if (thinkChk && thinkCont && !thinkCont.classList.contains('hidden')) {
            t.thinking = !!thinkChk.checked;
        }
        t.projectId = selectedProjectId || null;
        t.agentId = selectedAgentId || null;
    },

    restoreComposerState(tab) {
        if (!tab) return;

        // 1. Draft text
        const inputEl = document.getElementById('chat-input');
        if (inputEl) {
            inputEl.value = tab.draft || '';
            if (tab.draft) autoExpand(inputEl);
            else resetInputHeight('chat-input');
        }

        // 2. Pending attachments
        pendingAttachments = Array.isArray(tab.attachments) ? tab.attachments.slice() : [];
        renderAttachmentPreview();

        // 3. Project context
        const banner = document.getElementById('project-context-banner');
        const bannerName = document.getElementById('project-banner-name');
        const providerContainer = document.getElementById('provider-selector-container');
        if (providerContainer) providerContainer.classList.remove('hidden');

        if (tab.projectId) {
            selectedProjectId = tab.projectId;
            if (banner) banner.classList.remove('hidden');
            if (bannerName) bannerName.textContent = tab.projectName || `Project #${tab.projectId}`;
            applyProjectDefaults(tab.projectId);
        } else {
            selectedProjectId = null;
            if (banner) banner.classList.add('hidden');
        }
        syncProjectContext();

        // 4. Engine (Provider) / Model / Variant / Thinking
        const targetProvider = tab.provider || currentUser?.defaultProvider || 'antigravity';
        const sel = document.getElementById('provider-select');
        if (sel) {
            if (sel.value !== targetProvider) sel.value = targetProvider;
            populateModelSelect(targetProvider, tab.model, tab.variant, tab.thinking);
        }
        updateChatProviderBadge(targetProvider);
    },

    tabLabel(tab) {
        if (tab.title) return tab.title;
        const cached = tab.sessionId && typeof _sidebarSessions !== 'undefined'
            ? _sidebarSessions.find(s => Number(s.id) === tab.sessionId)
            : null;
        if (cached?.title) return cached.title;
        return tab.sessionId ? i18n('loading') : i18n('tab-new-chat');
    },

    setTabTitle(sessionId, title) {
        if (!sessionId || !title) return;
        let changed = false;
        this.tabs.forEach(t => {
            if (t.sessionId === Number(sessionId) && t.title !== title) {
                t.title = title;
                changed = true;
            }
        });
        if (changed) this.renderTabs();
    },

    syncTitlesFromSessions(sessions) {
        if (!Array.isArray(sessions)) return;
        const byId = new Map(sessions.map(s => [Number(s.id), s.title]));
        let changed = false;
        this.tabs.forEach(t => {
            const title = t.sessionId ? byId.get(t.sessionId) : null;
            if (title && t.title !== title) {
                t.title = title;
                changed = true;
            }
        });
        if (changed) this.renderTabs();
    },

    ensureStageForTab(tab) {
        let stage = this.tabStages.get(tab.id);
        if (!stage) {
            stage = document.createElement('div');
            stage.id = 'chat-stage-' + tab.id;
            stage.className = 'chat-session-stage stage-hidden';
            stage.innerHTML = `<div class="chat-box-scroll flex-1 overflow-y-auto p-4 md:p-6 space-y-8 custom-scrollbar" data-session-id="${tab.sessionId || ''}">
                <div id="welcome-message" class="h-full flex flex-col items-center justify-center text-base-content/20 gap-3">
                    <svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="1" stroke="currentColor" class="w-16 h-16 opacity-30"><path stroke-linecap="round" stroke-linejoin="round" d="M7.5 8.25h9m-9 3H12m-9.75 1.51c0 1.6 1.123 2.994 2.707 3.227 1.129.166 2.27.293 3.423.379.35.026.67.21.865.501L12 21l2.755-4.133a1.14 1.14 0 0 1 .865-.501 48.172 48.172 0 0 0 3.423-.379c1.584-.233 2.707-1.626 2.707-3.228V6.741c0-1.602-1.123-2.995-2.707-3.228A48.394 48.394 0 0 0 12 3c-2.392 0-4.744.051-7.043.151-1.584.233-2.707 1.626-2.707 3.228V12.74Z" /></svg>
                    <p class="text-sm font-semibold" data-i18n="welcome-message">Start a new conversation</p>
                </div>
            </div>`;
            this.tabStages.set(tab.id, stage);
        }
        return stage;
    },

    createTab(sessionId = null, initialTitle = null, options = null) {
        if (sessionId) {
            const existing = this.tabs.find(t => t.sessionId === Number(sessionId));
            if (existing) {
                this.selectTab(existing.id);
                openSlide('chat');
                return existing;
            }
        }

        this.saveComposerState();

        const tabId = 'tab_' + Date.now() + '_' + Math.random().toString(36).slice(2, 6);
        const tab = new WorkspaceTab(tabId, sessionId, initialTitle);
        if (!sessionId) {
            tab.provider = currentUser?.defaultProvider || 'antigravity';
        }
        if (options && options.projectId) {
            tab.projectId = Number(options.projectId);
            tab.projectName = options.projectName || '';
            tab.projectPath = options.projectPath || '';
        }
        this.tabs.push(tab);
        this.activeTabId = tab.id;

        this.ensureStageForTab(tab);
        this.syncDisplay();
        if (sessionId) this.loadSessionContent(tab, sessionId);

        this.renderTabs();
        openSlide('chat');
        return tab;
    },

    async loadSessionContent(tab, sessionId) {
        const stage = this.ensureStageForTab(tab);
        stage.innerHTML = emptyPanelMarkup(i18n('loading'));
        try {
            const response = await fetch(`/api/chat/load/${sessionId}`, { headers: { 'HX-Request': 'true' } });
            const html = await response.text();
            stage.innerHTML = html;
            if (window.htmx) htmx.process(stage);
            renderMarkdown();

            const box = stage.querySelector('[data-session-id]');
            if (box?.dataset.title) {
                tab.title = box.dataset.title;
                this.renderTabs();
            }
            const prov = box?.dataset.provider || '';
            if (prov) tab.provider = prov;
            const pid = box?.dataset.projectId ? Number(box.dataset.projectId) : null;
            tab.projectId = pid || null;
            tab.projectName = box?.dataset.projectName || '';
            tab.projectPath = box?.dataset.projectPath || '';
            if (box?.dataset.agentName) tab.agentName = box.dataset.agentName;

            if (this.activeTabId === tab.id) {
                const inputEl = document.getElementById('chat-input');
                if (inputEl && inputEl.value) tab.draft = inputEl.value;
                this.syncDisplay();
                scrollToBottom();
            }
        } catch {
            stage.innerHTML = emptyPanelMarkup(i18n('loading-failed'));
        }
    },

    selectTab(tabId) {
        const tab = this.getTab(tabId);
        if (!tab) return;
        if (this.activeTabId && this.activeTabId !== tab.id) {
            this.saveComposerState();
        }
        tab.isCompletedUnread = false;
        this.activeTabId = tab.id;
        this.syncDisplay();
        this.renderTabs();
        scrollToBottom();
    },

    closeTab(tabId) {
        const idx = this.tabs.findIndex(t => t.id === tabId);
        if (idx < 0) return;

        const stage = this.tabStages.get(tabId);
        if (stage) {
            stage.remove();
            this.tabStages.delete(tabId);
        }
        this.tabs.splice(idx, 1);

        if (this.tabs.length === 0) {
            this.activeTabId = null;
            this.createTab();
            return;
        }
        if (this.activeTabId === tabId) {
            this.activeTabId = (this.tabs[idx] || this.tabs[idx - 1]).id;
        }
        this.syncDisplay();
        this.renderTabs();
    },

    syncDisplay() {
        const tab = this.getActiveTab();
        const stageContainer = document.getElementById('pane-primary-stage');
        if (!stageContainer || !tab) return;

        const stage = this.ensureStageForTab(tab);
        Array.from(stageContainer.children).forEach(c => {
            if (c !== stage) c.classList.add('stage-hidden');
        });
        if (stage.parentNode !== stageContainer) stageContainer.appendChild(stage);
        stage.classList.remove('stage-hidden');
        if (typeof applyRequestUi === 'function') applyRequestUi();

        const sidInput = document.getElementById('session-id-input');
        if (sidInput) sidInput.value = tab.sessionId ? String(tab.sessionId) : '';
        document.getElementById('delete-current-chat-btn')?.classList.toggle('hidden', !tab.sessionId);
        this.restoreComposerState(tab);
    },

    renderTabs() {
        const container = document.getElementById('chat-tabs-container');
        if (!container) return;

        container.innerHTML = this.tabs.map(tab => {
            const isActive = this.activeTabId === tab.id;
            const isRunning = tab.isStreaming || tab.isBgRunning;
            const label = escapeHtml(this.tabLabel(tab));

            const iconHtml = isRunning
                ? '<span class="tab-running-dot shrink-0" title="Running task..."></span>'
                : (tab.isCompletedUnread ? '<span class="w-2 h-2 shrink-0 rounded-full bg-success animate-ping"></span>' : '');

            const closeHtml = this.tabs.length > 1
                ? `<span onclick="event.stopPropagation(); _chatWorkspace.closeTab('${tab.id}')" class="tab-close shrink-0" title="${i18n('close-tab')}">&times;</span>`
                : '';

            return `<button type="button" class="chat-tab-item ${isActive ? 'active' : ''}" aria-selected="${isActive}" onclick="_chatWorkspace.selectTab('${tab.id}')" title="${label}">
                ${iconHtml}
                <span class="tab-title">${label}</span>
                ${closeHtml}
            </button>`;
        }).join('');

        container.querySelector('.chat-tab-item.active')?.scrollIntoView({ block: 'nearest', inline: 'nearest' });
    }
};

function initChatWorkspace() {
    _chatWorkspace.init();
}

function createChatTab(sessionId = null) {
    return _chatWorkspace.createTab(sessionId);
}

// === Session & Provider Sync ===
function setRequestState(requesting, targetTab = null) {
    const tab = targetTab || _chatWorkspace.getActiveTab();
    if (tab) tab.isStreaming = requesting;
    applyRequestUi();
    _chatWorkspace.renderTabs();
}

// The input bar is shared by all tabs: reflect the streaming state of the visible tab.
function applyRequestUi() {
    const requesting = !!_chatWorkspace.getActiveTab()?.isStreaming;
    isSending = requesting;
    document.getElementById('chat-form')?.classList.toggle('requesting', requesting);
    document.getElementById('loading-spinner')?.classList.toggle('hidden', !requesting);
    document.getElementById('send-btn')?.toggleAttribute('disabled', requesting);
    document.getElementById('chat-input')?.toggleAttribute('disabled', requesting);
}

function updateChatProviderBadge(provider) {
    const badge = document.getElementById('chat-provider-badge');
    const nameEl = document.getElementById('chat-provider-name');
    if (!badge || !nameEl) return;
    const labels = {
        antigravity: 'Gemini', gemini: 'Gemini', claude: 'Claude', copilot: 'Copilot',
        codex: 'Codex', opencode: 'OpenCode', dsh: 'DeepSeek (DSH)', deepseek: 'DeepSeek (API)',
        lmstudio: 'LM Studio', llamacpp: 'llama.cpp'
    };
    nameEl.textContent = labels[provider] || provider || '';
    badge.classList.toggle('hidden', !provider);
    badge.classList.toggle('flex', !!provider);
}

function syncActiveSessionFromDom() {
    const activeTab = _chatWorkspace.getActiveTab();
    if (!activeTab) return;
    const stage = _chatWorkspace.ensureStageForTab(activeTab);
    const activeChatBox = stage?.querySelector('.chat-box-scroll, #chat-box');
    const sessionInput = document.getElementById('session-id-input');
    const sid = activeChatBox?.dataset.sessionId || (activeTab.sessionId ? String(activeTab.sessionId) : '');
    const prov = activeChatBox?.dataset.provider || activeTab.provider || '';
    if (sessionInput) sessionInput.value = sid;
    const delBtn = document.getElementById('delete-current-chat-btn');
    if (delBtn) delBtn.classList.toggle('hidden', !sid);

    const sel = document.querySelector('select[name="provider"]');
    if (prov && sel) {
        sel.value = prov;
        populateModelSelect(prov);
        updateChatProviderBadge(prov);
    } else if (!sid && sel && currentUser?.defaultProvider) {
        sel.value = currentUser.defaultProvider;
        populateModelSelect(currentUser.defaultProvider);
        updateChatProviderBadge(currentUser.defaultProvider);
    } else if (prov) {
        updateChatProviderBadge(prov);
    }

    if (typeof updateChatGitToolbar === 'function') {
        const pid = activeChatBox?.dataset.projectId || '';
        const wtPath = activeChatBox?.dataset.worktreePath || '';
        const wtBranch = activeChatBox?.dataset.worktreeBranch || '';
        updateChatGitToolbar(sid, pid, wtPath, wtBranch);
    }
}

async function changeSessionProvider(provider) {
    const sid = document.getElementById('session-id-input')?.value;
    if (!sid) return changeDefaultProvider(provider);
    const fd = new FormData();
    fd.append('id', sid);
    fd.append('provider', provider);
    try {
        await fetch('/api/chat/settings/provider', { method: 'POST', body: fd });
    } catch (e) {
        console.error(e);
    }
    updateChatProviderBadge(provider);
}

function newChatSession() {
    _chatWorkspace.createTab();
}

function loadChatSession(id, title = null) {
    return _chatWorkspace.createTab(id, title);
}

async function startChatFromTodo(todoId) {
    try {
        const response = await fetch(`/api/todos/${todoId}/chat`, {
            method: 'POST',
            headers: { 'HX-Request': 'true' }
        });
        if (response.ok) {
            const data = await response.json();
            if (typeof loadSidebarSessions === 'function') loadSidebarSessions();
            openSlide('chat');
            loadChatSession(data.sessionId);
        } else {
            alert('Failed to start chat from this task.');
        }
    } catch (e) {
        console.error(e);
        alert('An error occurred while creating chat.');
    }
}

// === Markdown & Message Rendering ===
function formatThinkingBlocks(html) {
    if (!html || !html.includes('[Thinking]')) return html;
    return html.replace(/<blockquote>\s*<p>\[Thinking\]\s*([\s\S]*?)<\/blockquote>/gi, (_, inner) => {
        const cleaned = inner.replace(/^<br\s*\/?>/i, '');
        return `<details class="thinking-collapse mb-3 rounded-xl bg-base-300/50 border border-base-content/10 px-3 py-2 text-xs opacity-80"><summary class="cursor-pointer font-bold text-info select-none">💭 Thinking Process</summary><div class="mt-2 pt-2 border-t border-base-content/10 whitespace-pre-wrap"><p>${cleaned}</div></details>`;
    });
}

function renderMarkdown() {
    if (typeof marked === 'undefined') return;
    document.querySelectorAll('.markdown .content-body').forEach(el => {
        if (el.dataset.rendered === 'true') return;
        const raw = el.textContent || '';
        if (raw.trim().length > 0) {
            el.innerHTML = formatThinkingBlocks(marked.parse(raw));
        }
        el.dataset.rendered = 'true';
    });
}

function scrollToBottom() {
    const tab = (typeof _chatWorkspace !== 'undefined') ? _chatWorkspace.getActiveTab() : null;
    const stage = tab ? _chatWorkspace.tabStages.get(tab.id) : null;
    const b = stage?.querySelector('[data-session-id], .chat-box-scroll, #chat-box') || document.getElementById('chat-box');
    if (b) b.scrollTop = b.scrollHeight;
}

function autoExpand(el) {
    el.style.height = 'auto';
    el.style.height = el.scrollHeight + 'px';
    if (el && el.id === 'chat-input' && typeof _chatWorkspace !== 'undefined') {
        const tab = _chatWorkspace.getActiveTab();
        if (tab) tab.draft = el.value || '';
    }
}

function resetInputHeight(inputId = 'chat-input') {
    const i = document.getElementById(inputId);
    if (i) i.style.height = '44px';
}

function renderChatFooter(isAi = true, agentName = '') {
    const now = new Date();
    const dateStr = now.toLocaleDateString([], { year: 'numeric', month: '2-digit', day: '2-digit' }).replace(/\//g, '/');
    const timeStr = now.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', hour12: false });
    return `<div class="chat-footer flex items-center gap-3 pt-1 px-1">
        ${(isAi && agentName) ? `<span class="badge badge-ghost badge-xs opacity-50 font-bold uppercase tracking-wider">${escapeHtml(agentName)}</span>` : ''}
        <time class="text-[10px] opacity-40 font-mono">${dateStr} ${timeStr}</time>
        <div class="opacity-0 group-hover:opacity-100 transition-opacity flex gap-3">
            <button onclick="copyText(this)" class="hover:text-primary" title="Copy"><svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="1.5" stroke="currentColor" class="w-3.5 h-3.5"><path stroke-linecap="round" stroke-linejoin="round" d="M15.75 17.25v3.375c0 .621-.504 1.125-1.125 1.125h-9.75a1.125 1.125 0 0 1-1.125-1.125V7.875c0-.621.504-1.125 1.125-1.125H6.75a9.06 9.06 0 0 1 1.5 1.5h6.375a1.125 1.125 0 0 1 1.125 1.125v9.375Zm3 3V6.75a1.125 1.125 0 0 0-1.125-1.125h-1.5a3.375 3.375 0 0 1-3.375-3.375V2.125c0-.621-.504-1.125-1.125-1.125H9.75a1.125 1.125 0 0 0-1.125 1.125V4.5a9.06 9.06 0 0 1 1.5 1.5h6.75a1.125 1.125 0 0 1 1.125 1.125v13.125a1.125 1.125 0 0 1-1.125 1.125H15" /></svg></button>
            <button onclick="forwardText(this)" class="hover:text-primary" title="Forward"><svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="1.5" stroke="currentColor" class="w-3.5 h-3.5"><path stroke-linecap="round" stroke-linejoin="round" d="M9 15 3 9m0 0 6-6M3 9h12a6 6 0 0 1 0 12h-3" /></svg></button>
            ${isAi ? `<button onclick="saveToMemory(this)" class="hover:text-primary" title="Save to Memory"><svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="1.5" stroke="currentColor" class="w-3.5 h-3.5"><path stroke-linecap="round" stroke-linejoin="round" d="M12 18.75a6 6 0 0 0 6-6v-1.5m-6 7.5a6 6 0 0 1-6-6v-1.5m6 7.5v3.75m-3.75 0h7.5M12 15.75a3 3 0 0 1-3-3V4.5a3 3 0 1 1 6 0v8.25a3 3 0 0 1-3 3Z" /></svg></button>` : ''}
        </div>
    </div>`;
}

function addUserMessage(c, targetTab = null) {
    const tab = targetTab || _chatWorkspace.getActiveTab();
    const stage = tab ? _chatWorkspace.ensureStageForTab(tab) : null;
    const wb = stage ? stage.querySelector('#welcome-message') : document.getElementById('welcome-message');
    if (wb) wb.remove();

    const list = stage ? (stage.querySelector('#message-list') || stage.querySelector('.chat-box-scroll') || stage) : (document.getElementById('message-list') || document.getElementById('chat-box'));
    if (!list) return;

    const attHtml = pendingAttachments.map(a => {
        if (a.fileType === 'image') return `<a href="${a.url}" target="_blank" rel="noopener"><img src="${a.url}" class="max-h-32 rounded object-cover border border-base-300" loading="lazy"></a>`;
        return `<a href="${a.url}" target="_blank" rel="noopener" class="flex items-center gap-1 text-xs underline opacity-70">📎 ${escapeHtml(a.fileName)}</a>`;
    }).join('');
    const attSection = attHtml ? `<div class="flex flex-wrap gap-2 mt-2">${attHtml}</div>` : '';
    list.insertAdjacentHTML('beforeend', `<div class="chat chat-end group message-bubble-container"><div class="chat-bubble shadow-sm bg-primary text-primary-content markdown leading-relaxed p-3 md:p-4 rounded-[18px] rounded-tr-none"><div class="content-body">${escapeHtml(c)}</div>${attSection}</div>${renderChatFooter(false)}</div>`);
    renderMarkdown();
    scrollToBottom();
}

function renderAiBubbleId(c, id, agentName = '') {
    const dots = `<div class="typing-dots" data-start="${Date.now()}"><span class="typing-dot"></span><span class="typing-dot"></span><span class="typing-dot"></span><span class="elapsed-label"></span></div>`;
    return `<div id="${id}" class="chat chat-start group message-bubble-container"><div class="chat-bubble shadow-sm bg-base-200 text-base-content border border-base-300 markdown leading-relaxed p-3 md:p-4 rounded-[18px] rounded-bl-none"><div class="content-body">${c || dots}</div></div>${renderChatFooter(true, agentName)}</div>`;
}

function renderAiBubble(c, agentName = '') {
    return `<div class="chat chat-start group message-bubble-container"><div class="chat-bubble shadow-sm bg-base-200 text-base-content border border-base-300 markdown leading-relaxed p-3 md:p-4 rounded-[18px] rounded-bl-none"><div class="content-body">${c}</div></div>${renderChatFooter(true, agentName)}</div>`;
}

setInterval(() => {
    document.querySelectorAll('.typing-dots[data-start]').forEach(el => {
        const secs = Math.floor((Date.now() - Number(el.dataset.start)) / 1000);
        const label = el.querySelector('.elapsed-label');
        if (!label) return;
        label.textContent = `${i18n('thinking-elapsed')}... ${secs}s`;
        label.classList.toggle('elapsed-slow', secs >= 30);
    });
}, 1000);

function updateTokenInfo(bubbleId, p, c) {
    if (!p && !c) return;
    const el = document.getElementById(bubbleId);
    const footer = el?.querySelector('.chat-footer');
    if (!footer) return;
    const span = document.createElement('span');
    span.className = 'text-[10px] opacity-30 font-mono';
    span.textContent = `↑${p.toLocaleString()} ↓${c.toLocaleString()}`;
    const actionDiv = footer.querySelector('.opacity-0');
    if (actionDiv) footer.insertBefore(span, actionDiv);
    else footer.appendChild(span);
}

function copyText(b) {
    const chat = b.closest('.chat');
    const content = chat?.querySelector('.content-body') || chat?.querySelector('.markdown') || chat?.querySelector('.chat-bubble');
    navigator.clipboard.writeText(content?.innerText || '');
}
const copyMessage = copyText;

function forwardText(b) {
    const chat = b.closest('.chat');
    const content = chat?.querySelector('.content-body') || chat?.querySelector('.markdown') || chat?.querySelector('.chat-bubble');
    const i = document.getElementById('chat-input');
    if (!i) return;
    i.value = '> ' + (content?.innerText || '') + '\n\n';
    i.focus();
    autoExpand(i);
}
const forwardToInput = forwardText;

function saveToMemory(b) {
    const chat = b.closest('.chat');
    const content = chat?.querySelector('.content-body') || chat?.querySelector('.markdown') || chat?.querySelector('.chat-bubble');
    const area = document.getElementById('memory-content');
    if (area) area.value = content?.innerText || '';
    if (typeof memory_modal !== 'undefined') memory_modal.showModal();
}

// === Background Mode & Async Jobs ===
const _BG_MODE_STORAGE_KEY = 'aichat_bg_mode';
const _BG_HANDLED_JOBS_KEY = 'aichat_handled_bg_jobs';
const _trackedBgJobs = new Map();
let _bgPollTimer = null;
let _isSyncingBgJobs = false;
let _pendingBgSync = false;
let _isSubmittingBg = false;

const _handledBgJobs = (() => {
    try {
        const raw = sessionStorage.getItem(_BG_HANDLED_JOBS_KEY);
        const arr = raw ? JSON.parse(raw) : [];
        return new Set(Array.isArray(arr) ? arr : []);
    } catch {
        return new Set();
    }
})();

function _saveHandledBgJobs() {
    try {
        const arr = Array.from(_handledBgJobs).slice(-100);
        sessionStorage.setItem(_BG_HANDLED_JOBS_KEY, JSON.stringify(arr));
    } catch {}
}

function _markBgJobHandled(jobId) {
    if (!jobId) return;
    _handledBgJobs.add(jobId);
    _saveHandledBgJobs();
    fetch(`/api/chat/background/jobs/${encodeURIComponent(jobId)}/ack`, { method: 'POST' }).catch(() => {});
}

function isBackgroundModeEnabled() {
    const chk = document.getElementById('bg-mode-toggle');
    if (chk) return !!chk.checked;
    return localStorage.getItem(_BG_MODE_STORAGE_KEY) === 'true';
}

function _applyBackgroundModeUi(enabled) {
    const chk = document.getElementById('bg-mode-toggle');
    const lbl = document.getElementById('bg-mode-label');
    if (chk) chk.checked = !!enabled;
    if (lbl) {
        lbl.classList.toggle('opacity-90', !!enabled);
        lbl.classList.toggle('text-secondary', !!enabled);
        lbl.classList.toggle('opacity-50', !enabled);
    }
}

function initBackgroundModeToggle() {
    const enabled = localStorage.getItem(_BG_MODE_STORAGE_KEY) === 'true';
    _applyBackgroundModeUi(enabled);
    updateBgJobsBadge();
}

function onBackgroundModeToggle(checked) {
    localStorage.setItem(_BG_MODE_STORAGE_KEY, checked ? 'true' : 'false');
    _applyBackgroundModeUi(checked);
}

function _isChatSlideActive() {
    const activeSlide = document.querySelector('.swiper-wrapper > .swiper-slide-active');
    if (activeSlide) return activeSlide.dataset.slideId === 'chat';
    const footer = document.getElementById('global-footer');
    return !footer || footer.style.display !== 'none';
}

function renderBgJobBubble(job) {
    const parsedStart = job.startedAtUtc ? Date.parse(job.startedAtUtc) : NaN;
    const startedMs = Number.isFinite(parsedStart) ? Math.min(parsedStart, Date.now()) : Date.now();
    const agentName = job.agentName || job.provider || '';
    const dots = `<div class="typing-dots" data-start="${startedMs}"><span class="typing-dot"></span><span class="typing-dot"></span><span class="typing-dot"></span><span class="elapsed-label"></span></div>`
        + `<div class="text-[11px] opacity-60 mt-1 flex items-center gap-1.5"><span class="badge badge-secondary badge-xs font-bold">BG</span><span>${escapeHtml(i18n('bg-waiting-hint'))}</span></div>`;
    return `<div id="bg-job-${escapeHtml(job.jobId)}" data-bg-job-id="${escapeHtml(job.jobId)}" class="chat chat-start group message-bubble-container"><div class="chat-bubble shadow-sm bg-base-200 text-base-content border border-base-300 markdown leading-relaxed p-3 md:p-4 rounded-[18px] rounded-bl-none"><div class="content-body" data-rendered="true">${dots}</div></div>${renderChatFooter(true, agentName)}</div>`;
}

function _insertBgPlaceholderIfMissing(job) {
    if (!job || !job.jobId) return;
    if (document.querySelector(`[data-bg-job-id="${job.jobId}"]`)) return;
    const wb = document.getElementById('welcome-message');
    if (wb) wb.remove();
    const list = document.getElementById('message-list') || document.getElementById('chat-box');
    if (!list) return;
    list.insertAdjacentHTML('beforeend', renderBgJobBubble(job));
    scrollToBottom();
}

function updateBgJobsBadge() {
    const bar = document.getElementById('bg-jobs-bar');
    if (!bar) return;
    const running = Array.from(_trackedBgJobs.values()).filter(j => j.status === 'running');
    if (running.length === 0) {
        bar.classList.add('hidden');
        bar.innerHTML = '';
        return;
    }
    const targetSid = running[0].sessionId;
    const labelText = `${running.length} ${i18n('bg-running-badge')}`;
    bar.innerHTML = `<button type="button" onclick="loadChatSession(${Number(targetSid)})" class="btn btn-xs rounded-full bg-secondary/15 hover:bg-secondary/25 text-secondary border border-secondary/30 gap-1.5 shadow-sm backdrop-blur-sm"><span>⚡</span><span>${escapeHtml(labelText)}</span></button>`;
    bar.classList.remove('hidden');
}

function _getBgToastArea() {
    let area = document.getElementById('bg-job-toast-area');
    if (!area) {
        area = document.createElement('div');
        area.id = 'bg-job-toast-area';
        area.className = 'fixed top-4 right-4 z-[300] flex flex-col gap-2 max-w-sm pointer-events-auto';
        document.body.appendChild(area);
    }
    return area;
}

function showBgJobToast(job) {
    const area = _getBgToastArea();
    const toastId = `bg-toast-${job.jobId}`;
    if (document.getElementById(toastId)) return;

    const isSuccess = job.status === 'completed';
    const title = isSuccess ? i18n('bg-completed-toast') : i18n('bg-failed-toast');
    const agentBadge = job.agentName ? `<span class="badge badge-ghost badge-xs uppercase">${escapeHtml(job.agentName)}</span>` : '';

    const el = document.createElement('div');
    el.id = toastId;
    el.className = `alert ${isSuccess ? 'alert-success' : 'alert-error'} shadow-xl border border-base-content/10 py-2.5 px-3.5 rounded-2xl flex items-center justify-between gap-3 text-xs`;
    el.innerHTML = `
        <div class="flex flex-col gap-0.5 min-w-0">
            <div class="flex items-center gap-1.5 font-bold">${agentBadge}<span class="truncate">${escapeHtml(title)}</span></div>
        </div>
        <div class="flex items-center gap-1 shrink-0">
            <button type="button" class="btn btn-xs btn-neutral rounded-lg bg-toast-view">${escapeHtml(i18n('bg-view-reply'))}</button>
            <button type="button" class="btn btn-xs btn-ghost btn-circle bg-toast-close" aria-label="Close">✕</button>
        </div>`;

    el.querySelector('.bg-toast-view')?.addEventListener('click', () => {
        el.remove();
        loadChatSession(job.sessionId);
    });
    el.querySelector('.bg-toast-close')?.addEventListener('click', () => el.remove());

    area.appendChild(el);
    setTimeout(() => { el.remove(); }, 8000);
}

function ensureBgJobPolling() {
    if (_bgPollTimer) return;
    _bgPollTimer = setInterval(() => { syncBackgroundJobs(); }, 2500);
}

function stopBgJobPolling() {
    if (_bgPollTimer) {
        clearInterval(_bgPollTimer);
        _bgPollTimer = null;
    }
}

function _refreshAfterBgCompletion() {
    if (typeof loadSidebarSessions === 'function') loadSidebarSessions();
    if (selectedProjectId && typeof htmx !== 'undefined') {
        htmx.ajax('GET', `/api/chat/list?projectId=${selectedProjectId}`, '#project-chat-list');
    }
    setTimeout(() => {
        if (typeof htmx !== 'undefined') htmx.trigger('#memory-list-container', 'loadMemories');
    }, 20000);
}

async function _applyCompletedJobToBubble(job, placeholderEl) {
    _markBgJobHandled(job.jobId);
    let detail = job;
    try {
        const res = await fetch(`/api/chat/background/jobs/${encodeURIComponent(job.jobId)}`);
        if (res.ok) detail = await res.json();
    } catch {}

    const bodyEl = placeholderEl.querySelector('.content-body');
    if (bodyEl) {
        if (detail.status === 'completed') {
            const raw = detail.content || '';
            bodyEl.innerHTML = typeof marked !== 'undefined'
                ? formatThinkingBlocks(marked.parse(raw))
                : escapeHtml(raw);
            bodyEl.dataset.rendered = 'true';
            updateTokenInfo(placeholderEl.id, detail.promptTokens || 0, detail.completionTokens || 0);
        } else {
            const errText = detail.error || i18n('request-error');
            bodyEl.innerHTML = `<span class="text-error">${escapeHtml('[Error: ' + errText + ']')}</span>`;
            bodyEl.dataset.rendered = 'true';
        }
    }
    placeholderEl.removeAttribute('data-bg-job-id');
    scrollToBottom();
    _refreshAfterBgCompletion();
}

async function syncBackgroundJobs(options = {}) {
    if (_isSyncingBgJobs) {
        _pendingBgSync = true;
        return;
    }
    _isSyncingBgJobs = true;
    const fromSessionLoad = !!options.fromSessionLoad;

    try {
        const res = await fetch('/api/chat/background/jobs');
        if (!res.ok) return;
        const jobs = await res.json();
        if (!Array.isArray(jobs)) return;

        _trackedBgJobs.clear();
        for (const job of jobs) {
            _trackedBgJobs.set(job.jobId, job);
        }

        const activeChatBox = document.querySelector('#chat-box');
        const activeSid = activeChatBox?.dataset.sessionId || '';
        const onChatSlide = _isChatSlideActive();

        for (const job of jobs) {
            if (job.status === 'running') {
                if (activeSid && String(job.sessionId) === String(activeSid)) {
                    _insertBgPlaceholderIfMissing(job);
                }
                continue;
            }

            const placeholderEl = document.querySelector(`[data-bg-job-id="${job.jobId}"]`);
            if (placeholderEl) {
                await _applyCompletedJobToBubble(job, placeholderEl);
                continue;
            }

            if (_handledBgJobs.has(job.jobId) || job.acknowledged) continue;

            if (activeSid && String(job.sessionId) === String(activeSid) && onChatSlide) {
                _markBgJobHandled(job.jobId);
                const lastMsg = document.querySelector('#message-list > .message-bubble-container:last-child');
                const alreadyRenderedAiReply = fromSessionLoad && lastMsg && lastMsg.classList.contains('chat-start');
                if (!alreadyRenderedAiReply) {
                    await loadChatSession(job.sessionId);
                }
                _refreshAfterBgCompletion();
            } else {
                _markBgJobHandled(job.jobId);
                showBgJobToast(job);
                _refreshAfterBgCompletion();
            }
        }

        updateBgJobsBadge();
        if (jobs.some(j => j.status === 'running')) {
            ensureBgJobPolling();
        } else {
            stopBgJobPolling();
        }
    } catch {
        // Transient polling error; next tick or reload will recover.
    } finally {
        _isSyncingBgJobs = false;
        if (_pendingBgSync) {
            _pendingBgSync = false;
            setTimeout(() => syncBackgroundJobs(), 0);
        }
    }
}

async function sendMessageBackground(fd, targetTab = null) {
    _isSubmittingBg = true;
    const tab = targetTab || _chatWorkspace.getActiveTab();
    try {
        const r = await fetch('/api/chat/background', { method: 'POST', body: fd });
        if (!r.ok) {
            const errText = await r.text().catch(() => '');
            throw new Error(errText || 'background submit failed');
        }
        const job = await r.json();
        _trackedBgJobs.set(job.jobId, job);
        if (tab) {
            tab.isBgRunning = true;
            if (job.sessionId) {
                tab.sessionId = Number(job.sessionId);
                if (_chatWorkspace.activeTabId === tab.id) {
                    const sidInput = document.getElementById('session-id-input');
                    if (sidInput) sidInput.value = String(job.sessionId);
                }
            }
        }
        _chatWorkspace.renderTabs();

        const stage = tab ? _chatWorkspace.ensureStageForTab(tab) : null;
        if (stage) _insertBgPlaceholderIfMissing(job, stage);

        updateBgJobsBadge();
        ensureBgJobPolling();
    } catch (err) {
        console.error('Background submit error:', err);
        const stage = tab ? _chatWorkspace.ensureStageForTab(tab) : null;
        const list = stage ? (stage.querySelector('#message-list') || stage.querySelector('.chat-box-scroll') || stage) : (document.getElementById('message-list') || document.getElementById('chat-box'));
        if (list) {
            list.insertAdjacentHTML('beforeend', renderAiBubble(`<span class="text-error">${escapeHtml(i18n('request-error'))}</span>`));
            scrollToBottom();
        }
    } finally {
        _isSubmittingBg = false;
    }
}

// === SSE Chat Submission ===
let _lastFailedStream = null;

async function handleFormSubmit(e) {
    if (e) e.preventDefault();
    const form = document.getElementById('chat-form');
    if (!form) return false;

    const inputEl = document.getElementById('chat-input');
    const tab = _chatWorkspace.getActiveTab();
    if (!tab) return false;

    const bgModeChk = document.getElementById('bg-mode-toggle');
    const bgMode = bgModeChk ? !!bgModeChk.checked : isBackgroundModeEnabled();

    if (tab.isStreaming || (bgMode && tab.isBgRunning)) return false;

    const fd = new FormData(form);
    const content = (fd.get('content') || '').trim();
    if (!content && pendingAttachments.length === 0) return false;

    const hfd = new FormData();
    hfd.append('content', content);
    fetch('/api/input-history', { method: 'POST', body: hfd }).catch(console.error);

    if (selectedProjectId) fd.set('projectId', selectedProjectId);
    if (selectedAgentId) fd.set('agentId', selectedAgentId);
    if (pendingAttachments.length > 0) fd.set('attachmentIds', pendingAttachments.map(a => a.id).join(','));
    fd.set('clientRequestId', crypto.randomUUID ? crypto.randomUUID() : (Date.now().toString(36) + Math.random().toString(36).slice(2)));

    addUserMessage(content || '[attachment]', tab);
    tab.draft = '';
    tab.attachments = [];
    if (inputEl) inputEl.value = '';
    resetInputHeight('chat-input');
    clearAttachments();

    if (bgMode) {
        await sendMessageBackground(fd, tab);
        if (typeof loadSidebarSessions === 'function') loadSidebarSessions();
        if (selectedProjectId) htmx.ajax('GET', `/api/chat/list?projectId=${selectedProjectId}`, '#project-chat-list');
        return false;
    }

    setRequestState(true, tab);
    try {
        await sendMessageStream(fd, tab);
    } finally {
        setRequestState(false, tab);
        if (typeof loadSidebarSessions === 'function') loadSidebarSessions();
        if (selectedProjectId) htmx.ajax('GET', `/api/chat/list?projectId=${selectedProjectId}`, '#project-chat-list');
        setTimeout(() => htmx.trigger('#memory-list-container', 'loadMemories'), 20000);
    }
    return false;
}

async function retryLastStream(bubbleId) {
    if (!_lastFailedStream) return;
    const { fd, tab } = _lastFailedStream;
    if (!tab || tab.isStreaming || !_chatWorkspace.getTab(tab.id)) return;

    fd.set('clientRequestId', crypto.randomUUID ? crypto.randomUUID() : (Date.now().toString(36) + Math.random().toString(36).slice(2)));
    const el = document.getElementById(bubbleId);
    if (el) el.remove();
    setRequestState(true, tab);
    try {
        await sendMessageStream(fd, tab);
    } finally {
        setRequestState(false, tab);
        if (typeof loadSidebarSessions === 'function') loadSidebarSessions();
    }
}

async function sendMessageStream(fd, targetTab = null) {
    const tab = targetTab || _chatWorkspace.getActiveTab();
    let agentName = fd.get('provider') || '';
    const aid = fd.get('agentId');
    if (aid && window.currentProjectAgents) {
        const a = window.currentProjectAgents.find(x => x.id == aid);
        if (a) agentName = a.roleName;
    }

    const stage = tab ? _chatWorkspace.ensureStageForTab(tab) : null;
    const list = stage ? (stage.querySelector('#message-list') || stage.querySelector('.chat-box-scroll') || stage) : (document.getElementById('message-list') || document.getElementById('chat-box'));
    const id = 'ai-' + Date.now() + '-' + Math.random().toString(36).slice(2, 6);
    if (list) list.insertAdjacentHTML('beforeend', renderAiBubbleId('', id, agentName));
    scrollToBottom();

    const b = list?.querySelector('#' + id + ' .content-body') || document.getElementById(id)?.querySelector('.content-body');
    if (b) b.dataset.rendered = 'true';
    const rid = fd.get('clientRequestId') || '';
    let acc = '';
    let reconnecting = false;

    const render = () => {
        if (!b) return;
        let html = acc ? formatThinkingBlocks(marked.parse(acc)) : '';
        if (reconnecting) html += `<div class="flex items-center gap-2 text-xs opacity-70 mt-2"><span class="loading loading-dots loading-xs"></span><span>${escapeHtml(i18n('stream-reconnecting'))}</span></div>`;
        b.innerHTML = html;
    };

    const applySessionId = (sid) => {
        if (!sid || !tab) return;
        tab.sessionId = Number(sid);
        const stageBox = stage?.querySelector('[data-session-id]');
        if (stageBox) stageBox.dataset.sessionId = sid;
        if (_chatWorkspace.activeTabId === tab.id) {
            const sidInput = document.getElementById('session-id-input');
            if (sidInput) sidInput.value = sid;
            document.getElementById('delete-current-chat-btn')?.classList.remove('hidden');
        }
    };

    // Reads SSE frames. Returns 'done' / 'error' when the server sent a terminal frame,
    // 'eof' when the connection ended without one (cut by proxy / network). Throws on read failure.
    const consume = async (r) => {
        applySessionId(r.headers.get('X-Session-Id'));
        const re = r.body.getReader();
        const de = new TextDecoder();
        let buffer = '';
        while (true) {
            const { done, value } = await re.read();
            if (done) return 'eof';
            buffer += de.decode(value, { stream: true });
            const lines = buffer.split('\n');
            buffer = lines.pop() ?? '';
            for (const l of lines) {
                if (!l.startsWith('data: ')) continue;
                const d = l.slice(6);
                if (d.startsWith('[DONE')) {
                    const m = d.match(/^\[DONE:(\d+):(\d+):(\d+)\]$/);
                    if (m) updateTokenInfo(id, +m[1], +m[2]);
                    reconnecting = false;
                    render();
                    return 'done';
                } else if (d.startsWith('[ERROR:')) {
                    if (b) b.innerHTML = `<span class="text-error">${escapeHtml(d.slice(7, -1))}</span>`;
                    return 'error';
                } else {
                    acc += d.replace(/\\n/g, '\n').replace(/\\r/g, '\r');
                    reconnecting = false;
                    render();
                    if (_chatWorkspace.activeTabId === tab?.id) scrollToBottom();
                }
            }
        }
    };

    const showFatal = () => {
        _lastFailedStream = { fd, tab };
        if (b) b.innerHTML = `<div class="flex items-center gap-2 text-error"><span>${escapeHtml(i18n('request-error'))}</span><button type="button" onclick="retryLastStream('${id}')" class="btn btn-xs btn-outline btn-error">Retry</button></div>`;
    };

    let outcome = 'eof';
    let initialStatus = 0;
    try {
        const r = await fetch('/api/chat/stream', { method: 'POST', body: fd });
        initialStatus = r.status;
        if (r.ok && r.body) outcome = await consume(r);
    } catch (err) {
        console.warn('Stream interrupted, will try to resume:', err);
    }
    if (initialStatus === 401 || initialStatus === 403) { showFatal(); return; }

    // The server keeps generating after a disconnect. Reattach (replay-only, never re-runs) instead of failing.
    const deadline = Date.now() + 60 * 60 * 1000;
    let delay = 1000;
    while (outcome === 'eof' && rid && Date.now() < deadline) {
        if (tab && !_chatWorkspace.getTab(tab.id)) return; // tab closed
        reconnecting = true;
        render();
        await _waitForReconnectChance(delay);
        delay = Math.min(delay * 2, 15000);
        let r;
        try {
            r = await fetch(`/api/chat/stream/resume?rid=${encodeURIComponent(rid)}`, { cache: 'no-store' });
        } catch { continue; } // still offline
        if (r.status === 404) {
            // Nothing in flight: the reply finished (saved in DB) or the service restarted (saved with a notice).
            if (tab?.sessionId && _chatWorkspace.getTab(tab.id)) {
                await _chatWorkspace.loadSessionContent(tab, tab.sessionId);
                _lastFailedStream = null;
                return;
            }
            break;
        }
        if (r.status === 401 || r.status === 403) break;
        if (!r.ok || !r.body) continue;
        acc = '';
        delay = 1000;
        try {
            outcome = await consume(r);
        } catch (err) {
            console.warn('Resumed stream interrupted again:', err);
            outcome = 'eof';
        }
    }

    if (outcome === 'eof') { showFatal(); return; }
    _lastFailedStream = null;
}

// Resolve after `ms`, or earlier when the page becomes visible again / the network comes back.
function _waitForReconnectChance(ms) {
    return new Promise(resolve => {
        let timer;
        const finish = () => {
            clearTimeout(timer);
            document.removeEventListener('visibilitychange', onVis);
            window.removeEventListener('online', finish);
            resolve();
        };
        const onVis = () => { if (document.visibilityState === 'visible') finish(); };
        timer = setTimeout(finish, ms);
        document.addEventListener('visibilitychange', onVis);
        window.addEventListener('online', finish);
    });
}

// === Attachments ===
let pendingAttachments = [];

async function handleFileSelect(files) {
    if (!files || files.length === 0) return;
    const fd = new FormData();
    for (const f of files) fd.append('files', f);
    const fileInput = document.getElementById('file-upload-input');
    if (fileInput) fileInput.value = '';
    try {
        const r = await fetch('/api/attachments/upload', { method: 'POST', body: fd });
        if (!r.ok) {
            alert('Upload failed: ' + await r.text());
            return;
        }
        const { attachments, errors } = await r.json();
        if (errors && errors.length) console.warn('Attachment errors:', errors);
        for (const a of attachments) pendingAttachments.push(a);
        renderAttachmentPreview();
    } catch (err) {
        console.error('Upload error', err);
    }
}

function renderAttachmentPreview() {
    const strip = document.getElementById('attachment-preview');
    const idsInput = document.getElementById('attachment-ids-input');
    if (!strip) return;
    if (pendingAttachments.length === 0) {
        strip.classList.add('hidden');
        strip.innerHTML = '';
        if (idsInput) idsInput.value = '';
        return;
    }
    strip.classList.remove('hidden');
    strip.innerHTML = pendingAttachments.map(a => {
        const isImage = a.fileType === 'image';
        const thumb = isImage
            ? `<img src="${a.thumbnailUrl || a.url}" class="w-8 h-8 object-cover rounded" loading="lazy">`
            : `<svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="1.5" stroke="currentColor" class="w-5 h-5 opacity-60"><path stroke-linecap="round" stroke-linejoin="round" d="M19.5 14.25v-2.625a3.375 3.375 0 0 0-3.375-3.375h-1.5A1.125 1.125 0 0 1 13.5 7.125v-1.5a3.375 3.375 0 0 0-3.375-3.375H8.25m0 12.75h7.5m-7.5 3H12M10.5 2.25H5.625c-.621 0-1.125.504-1.125 1.125v17.25c0 .621.504 1.125 1.125 1.125h12.75c.621 0 1.125-.504 1.125-1.125V11.25a9 9 0 0 0-9-9Z" /></svg>`;
        return `<div class="flex items-center gap-1 bg-base-300 rounded-lg px-2 py-1 text-xs max-w-[140px]">
            ${thumb}
            <span class="truncate flex-1" title="${escapeHtml(a.fileName)}">${escapeHtml(a.fileName)}</span>
            <button type="button" onclick="removeAttachment(${a.id})" class="opacity-50 hover:opacity-100 ml-1 flex-shrink-0">&times;</button>
        </div>`;
    }).join('');
    if (idsInput) idsInput.value = pendingAttachments.map(a => a.id).join(',');
}

async function removeAttachment(id) {
    fetch(`/api/attachments/${id}`, { method: 'DELETE' }).catch(console.error);
    pendingAttachments = pendingAttachments.filter(a => a.id !== id);
    renderAttachmentPreview();
}

function clearAttachments() {
    pendingAttachments = [];
    renderAttachmentPreview();
}

function wireChatFormEvents() {
    const forms = [
        { el: document.getElementById('chat-form'), handler: handleFileSelect }
    ];
    forms.forEach(item => {
        const form = item.el;
        if (!form || form.dataset.dndWired === 'true') return;
        form.dataset.dndWired = 'true';
        form.addEventListener('dragover', e => { e.preventDefault(); form.classList.add('ring-2', 'ring-primary'); });
        form.addEventListener('dragleave', () => form.classList.remove('ring-2', 'ring-primary'));
        form.addEventListener('drop', e => {
            e.preventDefault();
            form.classList.remove('ring-2', 'ring-primary');
            if (e.dataTransfer?.files?.length) item.handler(e.dataTransfer.files);
        });
    });
}
document.addEventListener('DOMContentLoaded', () => {
    wireChatFormEvents();
    if (typeof _chatWorkspace !== 'undefined') _chatWorkspace.init();
});

// === Project & Agent Bar in Chat ===
function syncProjectContext() {
    const projectInput = document.getElementById('project-id-input');
    if (projectInput) projectInput.value = selectedProjectId || '';
    const agentInput = document.getElementById('selected-agent-id-input');
    if (agentInput) agentInput.value = selectedAgentId || '';
}

function selectProject(id, name, path) {
    browsingProjectId = id;
    const curName = document.getElementById('current-project-name');
    const curPath = document.getElementById('current-project-path');
    if (curName) curName.textContent = name;
    if (curPath) curPath.textContent = path;
    document.getElementById('selected-project-info')?.classList.remove('hidden');
    htmx.ajax('GET', `/api/chat/list?projectId=${id}`, '#project-chat-list');
}

function startProjectNewChat() {
    if (!browsingProjectId) return;
    const projectName = document.getElementById('current-project-name')?.textContent || '';
    const projectPath = document.getElementById('current-project-path')?.textContent || '';
    _chatWorkspace.createTab(null, null, {
        projectId: browsingProjectId,
        projectName,
        projectPath
    });
    const inputEl = document.getElementById('chat-input');
    if (inputEl) inputEl.focus();
}

function deselectProject() {
    browsingProjectId = null;
    editingAgentId = null;
    document.getElementById('selected-project-info')?.classList.add('hidden');
}

function clearChatProjectContext() {
    selectedProjectId = null;
    const activeTab = (typeof _chatWorkspace !== 'undefined') ? _chatWorkspace.getActiveTab() : null;
    if (activeTab) {
        activeTab.projectId = null;
        activeTab.projectName = '';
        activeTab.projectPath = '';
    }
    syncProjectContext();
    document.getElementById('project-context-banner')?.classList.add('hidden');
    document.getElementById('provider-selector-container')?.classList.remove('hidden');
}

async function applyProjectDefaults(pid) {
    try {
        const r = await fetch('/api/projects');
        if (r.redirected && r.url.includes('/login')) {
            window.location.href = '/login';
            return;
        }
        if (!r.ok) return;
        const projects = await r.json();
        const proj = projects.find(v => Number(v.id) === Number(pid));
        if (!proj || selectedProjectId !== pid) return;

        const activeTab = (typeof _chatWorkspace !== 'undefined') ? _chatWorkspace.getActiveTab() : null;
        const prov = proj.preferredProvider === 'gemini' ? 'antigravity' : proj.preferredProvider;
        if (prov) {
            const provSel = document.getElementById('provider-select');
            if (provSel && provSel.value !== prov) {
                provSel.value = prov;
                if (activeTab) activeTab.provider = prov;
            }
            await populateModelSelect(prov, proj.preferredModel || null, proj.preferredVariant || null);
            if (activeTab) {
                if (proj.preferredModel) activeTab.model = proj.preferredModel;
                if (proj.preferredVariant) activeTab.variant = proj.preferredVariant;
            }
            updateChatProviderBadge(prov);
        }
    } catch (err) {
        console.error('Failed to apply project defaults:', err);
    }
}
