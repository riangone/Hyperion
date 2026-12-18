// === Ops & Workspace Sub-tab Switcher ===
window.currentOpsTab = 'cli';

function switchOpsTab(tab) {
    const validTabs = ['cli', 'quota', 'skills'];
    if (!validTabs.includes(tab)) tab = 'cli';
    window.currentOpsTab = tab;

    document.querySelectorAll('[data-ops-tab]').forEach(btn => {
        const isActive = btn.dataset.opsTab === tab;
        btn.classList.toggle('tab-active', isActive);
        btn.classList.toggle('bg-primary', isActive);
        btn.classList.toggle('text-primary-content', isActive);
    });

    validTabs.forEach(t => {
        const pane = document.getElementById(`ops-tab-${t}`);
        if (pane) pane.classList.toggle('hidden', t !== tab);
    });

    if (tab === 'cli') {
        const cliContainer = document.getElementById('cli-list-container');
        if (cliContainer && !cliContainer.dataset.loaded) {
            htmx.trigger(cliContainer, 'loadCli');
            cliContainer.dataset.loaded = 'true';
        }
        loadCliProcesses();
        startCliProcessPolling();
    } else {
        stopCliProcessPolling();
    }

    if (tab === 'quota') {
        const quotaContainer = document.getElementById('cli-quota-container');
        if (quotaContainer && !quotaContainer.dataset.loaded) {
            htmx.trigger(quotaContainer, 'loadCliQuota');
            quotaContainer.dataset.loaded = 'true';
        }
    } else if (tab === 'skills') {
        const skillsContainer = document.getElementById('skills-list-container');
        if (skillsContainer && !skillsContainer.dataset.loaded) {
            htmx.trigger(skillsContainer, 'loadSkills');
            skillsContainer.dataset.loaded = 'true';
        }
    }
}

// === OS Running CLI Processes Monitor & Sessions ===
let _cliProcTimer = null;

function formatElapsedSeconds(sec) {
    const s = Math.max(0, Number(sec) || 0);
    const h = Math.floor(s / 3600);
    const m = Math.floor((s % 3600) / 60);
    const r = s % 60;
    if (h > 0) return `${h}h ${m}m ${r}s`;
    if (m > 0) return `${m}m ${r}s`;
    return `${r}s`;
}

function escapeCliHtml(str) {
    return escapeHtml(str);
}

async function loadCliProcesses(showSpinner = false) {
    const listEl = document.getElementById('cli-processes-list');
    const countEl = document.getElementById('cli-proc-count');
    const updatedEl = document.getElementById('cli-proc-updated');
    const dotEl = document.getElementById('cli-proc-dot');
    if (!listEl) return;

    if (showSpinner) {
        listEl.innerHTML = '<div class="text-center py-6 text-xs opacity-50"><span class="loading loading-spinner loading-xs mr-2"></span>正在扫描 OS 进程...</div>';
    }

    try {
        const res = await fetch('/api/cli/processes', { cache: 'no-store' });
        if (!res.ok) throw new Error(`HTTP ${res.status}`);
        const data = await res.json();
        const procs = Array.isArray(data.processes) ? data.processes : [];

        if (countEl) countEl.textContent = String(procs.length);
        if (updatedEl) updatedEl.textContent = new Date().toLocaleTimeString();
        if (dotEl) {
            dotEl.className = procs.length > 0
                ? 'w-2 h-2 rounded-full bg-success animate-pulse'
                : 'w-2 h-2 rounded-full bg-base-content/30';
        }

        if (procs.length === 0) {
            listEl.innerHTML = '<div class="text-center py-6 text-xs opacity-50">当前 OS 中没有正在执行任务的 CLI 进程</div>';
            return;
        }

        const cliBadgeMap = {
            Antigravity: 'badge-primary',
            Gemini: 'badge-primary',
            Claude: 'badge-secondary',
            Codex: 'badge-accent',
            Copilot: 'badge-info',
            OpenCode: 'badge-warning',
            Dsh: 'badge-neutral'
        };
        const stateBadgeMap = {
            Running: 'badge-success',
            Sleeping: 'badge-info',
            'Disk Wait': 'badge-warning',
            Stopped: 'badge-warning',
            Zombie: 'badge-error'
        };

        listEl.innerHTML = procs.map(p => {
            const cliBadge = cliBadgeMap[p.cli] || 'badge-ghost';
            const stateBadge = stateBadgeMap[p.stateLabel] || 'badge-ghost';
            const sourceBadge = p.isManagedByApp
                ? '<span class="badge badge-xs badge-outline badge-primary">App</span>'
                : '<span class="badge badge-xs badge-outline opacity-60">OS</span>';
            const cwdHtml = p.cwd
                ? `<div class="text-[11px] opacity-60 font-mono truncate" title="${escapeCliHtml(p.cwd)}">📁 ${escapeCliHtml(p.cwd)}</div>`
                : '';
            return `
                <div class="p-3 rounded-xl bg-base-200/50 border border-base-content/10 hover:border-primary/30 transition-colors space-y-1.5">
                    <div class="flex flex-wrap items-center justify-between gap-2">
                        <div class="flex items-center gap-2 flex-wrap">
                            <span class="badge badge-sm ${cliBadge} font-bold">${escapeCliHtml(p.cli)}</span>
                            ${sourceBadge}
                            <span class="badge badge-xs ${stateBadge}">${escapeCliHtml(p.stateLabel)} (${escapeCliHtml(p.stat)})</span>
                            <span class="text-xs font-mono opacity-70">PID ${p.pid}</span>
                        </div>
                        <div class="flex items-center gap-3 text-xs font-mono">
                            <span title="运行时长" class="opacity-70">⏱ ${formatElapsedSeconds(p.elapsedSeconds)}</span>
                            <span title="CPU 占用" class="${p.cpu > 50 ? 'text-warning font-bold' : 'opacity-70'}">CPU ${Number(p.cpu).toFixed(1)}%</span>
                            <span title="内存占用" class="opacity-70">MEM ${Number(p.mem).toFixed(1)}%</span>
                            <button onclick="killCliProcess(${p.pid}, '${escapeCliHtml(p.cli)}')" class="btn btn-error btn-outline btn-xs" title="终止进程">停止</button>
                        </div>
                    </div>
                    ${cwdHtml}
                    <div class="text-[11px] font-mono bg-base-300/60 px-2.5 py-1.5 rounded-lg break-all opacity-80 max-h-16 overflow-y-auto custom-scrollbar" title="${escapeCliHtml(p.args)}">${escapeCliHtml(p.args)}</div>
                </div>
            `;
        }).join('');
    } catch (err) {
        listEl.innerHTML = `<div class="text-center py-4 text-xs text-error">获取进程状态失败: ${escapeCliHtml(err.message)}</div>`;
    }
}

function startCliProcessPolling() {
    stopCliProcessPolling();
    const toggle = document.getElementById('cli-proc-autorefresh');
    if (toggle && !toggle.checked) return;
    _cliProcTimer = setInterval(() => {
        if (document.hidden) return;
        const pane = document.getElementById('ops-tab-cli');
        if (!pane || pane.classList.contains('hidden') || pane.offsetParent === null) return;
        loadCliProcesses(false);
    }, 5000);
}

function stopCliProcessPolling() {
    if (_cliProcTimer) {
        clearInterval(_cliProcTimer);
        _cliProcTimer = null;
    }
}

function toggleCliProcessAutoRefresh(enabled) {
    if (enabled) {
        loadCliProcesses(false);
        startCliProcessPolling();
    } else {
        stopCliProcessPolling();
    }
}

async function killCliProcess(pid, cliName) {
    if (!confirm(`确定要终止 ${cliName} 进程 (PID ${pid}) 吗？`)) return;
    try {
        const res = await fetch(`/api/cli/processes/${pid}/kill`, { method: 'POST' });
        if (!res.ok) {
            const err = await res.json().catch(() => ({}));
            throw new Error(err.error || `HTTP ${res.status}`);
        }
        await loadCliProcesses(false);
    } catch (err) {
        alert(`终止进程失败: ${err.message}`);
    }
}

function loadCliSession(source, path) {
    const params = new URLSearchParams({ source, path });
    return loadIntoChatPanel(`/api/cli/load?${params.toString()}`);
}

// === Project Settings Modal ===
async function openProjectEditModal(id, name, path) {
    const modal = document.getElementById('project_edit_modal');
    if (!modal) {
        console.error('project_edit_modal not found in DOM');
        return;
    }
    const idEl = document.getElementById('edit-project-id');
    const nameEl = document.getElementById('edit-project-name');
    const pathEl = document.getElementById('edit-project-path');
    const promptEl = document.getElementById('edit-project-prompt');
    const provEl = document.getElementById('edit-project-provider');

    if (idEl) idEl.value = id;
    if (nameEl) nameEl.value = name || '';
    if (pathEl) pathEl.value = path || '';
    if (promptEl) promptEl.value = '';
    if (typeof syncProjectProviders === 'function') syncProjectProviders();

    modal.showModal();

    try {
        const res = await fetch('/api/projects');
        if (res.ok) {
            const projects = await res.json();
            const proj = projects.find(p => Number(p.id) === Number(id));
            if (proj && String(document.getElementById('edit-project-id')?.value) === String(id)) {
                if (nameEl) nameEl.value = proj.name || name || '';
                if (pathEl) pathEl.value = proj.rootPath || path || '';
                if (promptEl) promptEl.value = proj.systemPrompt || '';
                const prov = proj.preferredProvider === 'gemini' ? 'antigravity' : (proj.preferredProvider || '');
                if (provEl) provEl.value = prov;
                if (typeof onProjectProviderChange === 'function') {
                    await onProjectProviderChange(prov, proj.preferredModel || '', proj.preferredVariant || '');
                }
            }
        }
    } catch (e) {
        console.error('Failed to load project settings:', e);
    }
}

function openCurrentProjectSettings() {
    const targetPid = browsingProjectId || selectedProjectId;
    if (!targetPid) return;
    const curName = document.getElementById('current-project-name')?.textContent || '';
    const curPath = document.getElementById('current-project-path')?.textContent || '';
    openProjectEditModal(targetPid, curName, curPath);
}
window.openCurrentProjectSettings = openCurrentProjectSettings;

async function saveProjectEdit() {
    const id = document.getElementById('edit-project-id').value;
    const name = document.getElementById('edit-project-name').value.trim();
    const path = document.getElementById('edit-project-path').value.trim();
    if (!name || !path) return;
    const form = new FormData();
    form.append('name', name);
    form.append('rootPath', path);
    form.append('systemPrompt', document.getElementById('edit-project-prompt')?.value || '');
    form.append('preferredProvider', document.getElementById('edit-project-provider')?.value || '');
    form.append('preferredModel', document.getElementById('edit-project-model')?.value || '');
    form.append('preferredVariant', document.getElementById('edit-project-variant')?.value || '');
    const res = await fetch(`/api/projects/${id}`, { method: 'PUT', body: form });
    if (res.ok) {
        if (typeof project_edit_modal !== 'undefined') project_edit_modal.close();
        const container = document.getElementById('projects-list');
        if (container) htmx.ajax('GET', '/api/projects/list-html', '#projects-list');
        if (browsingProjectId == id) {
            const curName = document.getElementById('current-project-name');
            const curPath = document.getElementById('current-project-path');
            if (curName) curName.textContent = name;
            if (curPath) curPath.textContent = path;
        }
        if (selectedProjectId == id) {
            const bannerName = document.getElementById('project-banner-name');
            if (bannerName) bannerName.textContent = name;
            if (typeof applyProjectDefaults === 'function') applyProjectDefaults(Number(id));
        }
    }
}

function updatePresetDropdown() {
    const d = document.getElementById('preset-dropdown');
    if (!d || typeof translations === 'undefined') return;
    const p = translations[currentLang]?.presets || {};
    d.innerHTML = Object.keys(p).map(n => `<li><a onclick="applyAgentPreset('${n}')">${escapeHtml(n)}</a></li>`).join('');
}

function applyAgentPreset(n) {
    const p = (typeof translations !== 'undefined' && translations[currentLang]?.presets || {})[n];
    if (p) {
        document.getElementById('new-agent-role').value = n;
        document.getElementById('new-agent-prompt').value = p.prompt;
    }
}
const applyRolePreset = applyAgentPreset;

// === Skills ===
function editSkillPrompt(name) {
    const textarea = document.getElementById(`prompt-${name}`);
    const editBtn = document.getElementById(`btn-edit-${name}`);
    const saveBtn = document.getElementById(`btn-save-${name}`);
    if (textarea) { textarea.removeAttribute('readonly'); textarea.focus(); }
    if (editBtn) editBtn.classList.add('hidden');
    if (saveBtn) saveBtn.classList.remove('hidden');
}

async function saveSkillPrompt(name, isSystem) {
    const textarea = document.getElementById(`prompt-${name}`);
    const editBtn = document.getElementById(`btn-edit-${name}`);
    const saveBtn = document.getElementById(`btn-save-${name}`);
    const promptValue = textarea ? textarea.value : '';

    const fd = new FormData();
    fd.append('name', name);
    fd.append('prompt', promptValue);
    fd.append('isSystem', isSystem);

    try {
        const r = await fetch('/api/skills/save', { method: 'POST', body: fd });
        if (r.ok) {
            if (textarea) textarea.setAttribute('readonly', 'true');
            if (editBtn) editBtn.classList.remove('hidden');
            if (saveBtn) saveBtn.classList.add('hidden');
            if (!document.getElementById(`prompt-${name}`)) loadPanelData('skills-panel');
        }
    } catch (e) {
        console.error(e);
    }
}

async function createSkill() {
    const name = prompt('Skill Name (e.g. my-custom-skill):');
    if (!name) return;
    const promptValue = prompt('System Prompt:');
    if (!promptValue) return;

    const fd = new FormData();
    fd.append('name', name);
    fd.append('prompt', promptValue);
    fd.append('isSystem', 'false');

    try {
        const r = await fetch('/api/skills/save', { method: 'POST', body: fd });
        if (r.ok) loadPanelData('skills-panel');
    } catch (e) {
        console.error(e);
    }
}

function editDbSkill(id) {
    const kw = document.getElementById(`db-kw-${id}`);
    const desc = document.getElementById(`db-desc-${id}`);
    const editBtn = document.getElementById(`btn-db-edit-${id}`);
    const saveBtn = document.getElementById(`btn-db-save-${id}`);
    if (kw) kw.removeAttribute('readonly');
    if (desc) { desc.removeAttribute('readonly'); desc.focus(); }
    if (editBtn) editBtn.classList.add('hidden');
    if (saveBtn) saveBtn.classList.remove('hidden');
}

async function saveDbSkill(id) {
    const kw = document.getElementById(`db-kw-${id}`);
    const desc = document.getElementById(`db-desc-${id}`);
    const fd = new FormData();
    fd.append('triggerKeywords', kw ? kw.value : '');
    fd.append('description', desc ? desc.value : '');
    try {
        const r = await fetch(`/api/skills/db/${id}/update`, { method: 'POST', body: fd });
        if (r.ok) loadPanelData('skills-panel');
    } catch (e) { console.error(e); }
}

async function approveDbSkill(id) {
    try {
        const r = await fetch(`/api/skills/db/${id}/approve`, { method: 'POST' });
        if (r.ok) loadPanelData('skills-panel');
    } catch (e) { console.error(e); }
}

async function toggleDbSkill(id) {
    try {
        const r = await fetch(`/api/skills/db/${id}/toggle`, { method: 'POST' });
        if (r.ok) loadPanelData('skills-panel');
    } catch (e) { console.error(e); }
}

async function deleteDbSkill(id) {
    if (!confirm('Delete this skill?')) return;
    try {
        const r = await fetch(`/api/skills/db/${id}`, { method: 'DELETE' });
        if (r.ok) {
            const el = document.getElementById(`db-skill-${id}`);
            if (el) el.remove();
        }
    } catch (e) { console.error(e); }
}
