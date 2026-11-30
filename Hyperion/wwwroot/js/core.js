const themes = ["light", "dark", "cupcake", "bumblebee", "emerald", "corporate", "synthwave", "retro", "cyberpunk", "valentine", "halloween", "garden", "forest", "aqua", "lofi", "pastel", "fantasy", "wireframe", "black", "luxury", "dracula", "cmyk", "autumn", "business", "acid", "lemonade", "night", "coffee", "winter"];
let currentUser = null;
let mainSwiper = null;
let swiper = null;
let selectedProjectId = null;
let browsingProjectId = null;
let selectedAgentId = null;
let editingAgentId = null;
let isSending = false;
let currentLang = localStorage.getItem('lang') || 'en';

function escapeHtml(str) {
    return String(str ?? '')
        .replace(/&/g, '&amp;')
        .replace(/</g, '&lt;')
        .replace(/>/g, '&gt;')
        .replace(/"/g, '&quot;')
        .replace(/'/g, '&#39;');
}

function setTheme(t) {
    document.documentElement.setAttribute('data-theme', t);
    localStorage.setItem('theme', t);
}

function initTheme() {
    const s = localStorage.getItem('theme') || 'light';
    setTheme(s);
    const grid = document.getElementById('settings-theme-grid');
    if (grid) {
        grid.innerHTML = themes.map(t => `
            <label class="label cursor-pointer settings-theme-item btn btn-ghost border border-base-content/10 rounded-2xl px-4">
                <input type="radio" name="theme-settings" class="theme-controller sr-only" value="${t}" aria-label="${t}" ${t === s ? 'checked' : ''} />
                <span class="label-text font-semibold">${t}</span>
            </label>
        `).join('');
    }
    document.querySelectorAll('.theme-controller').forEach(c => {
        c.addEventListener('change', e => setTheme(e.target.value));
    });
}

function updateThemeSwitcher() {
    const g = document.querySelector('.settings-theme-grid');
    if (g) initTheme();
}

function setLanguage(l) {
    currentLang = l;
    localStorage.setItem('lang', l);
    updateUI();
}

function i18n(k) {
    return (typeof translations !== 'undefined' && translations[currentLang] && translations[currentLang][k]) || k;
}

function renderLanguageButtons(compact = false) {
    if (typeof translations === 'undefined') return '';
    return Object.keys(translations).map(l =>
        `<button onclick="setLanguage('${l}')" class="${compact ? 'btn btn-xs rounded-full ' : 'btn btn-sm rounded-xl '}font-bold ${currentLang === l ? 'btn-primary' : 'btn-ghost'}">${l.toUpperCase()}</button>`
    ).join(compact ? '<span>|</span>' : '');
}

function updateLanguageSwitcher() {
    const c = document.getElementById('language-switcher');
    if (c) c.innerHTML = renderLanguageButtons(true);
    const s = document.getElementById('settings-language-switcher');
    if (s) s.innerHTML = renderLanguageButtons(false);
}

function updateUI() {
    document.querySelectorAll('[data-i18n]').forEach(el => {
        const k = el.getAttribute('data-i18n');
        const t = i18n(k);
        if (el.tagName === 'INPUT' || el.tagName === 'TEXTAREA') el.placeholder = t;
        else el.innerHTML = t;
    });
    document.querySelectorAll('[data-i18n-title]').forEach(el => {
        const k = el.getAttribute('data-i18n-title');
        el.setAttribute('title', i18n(k));
    });
    document.title = i18n('app-title');
    updateLanguageSwitcher();
    updateThemeSwitcher();
    if (typeof updatePresetDropdown === 'function') updatePresetDropdown();
    if (typeof syncProviders === 'function') syncProviders();
    renderUserProfile();
}

// === Slide Navigation ===
const SLIDE_DEFS = {
    'chat':     { label: 'Chat',     sidebarIdx: 0, alwaysOpen: true },
    'sessions': { label: 'Sessions', sidebarIdx: 1, i18nKey: 'sessions' },
    'todo':     { label: 'TODO',     sidebarIdx: 2 },
    'notes':    { label: 'Notes',    sidebarIdx: 3 },
    'files':    { label: 'Files',    sidebarIdx: 4 },
    'memory':   { label: 'Memory',   sidebarIdx: 5 },
    'projects': { label: 'Projects', sidebarIdx: 6, i18nKey: 'projects' },
    'ops':      { label: 'Ops',      sidebarIdx: 7, adminOnly: true },
    'settings': { label: 'Settings', sidebarIdx: 8 }
};
const SLIDE_ORDER = ['chat', 'sessions', 'todo', 'notes', 'files', 'memory', 'projects', 'ops', 'settings'];
let openSlideIds = ['chat'];

function isAdminUser() {
    if (!currentUser) return false;
    return !!(currentUser.isAdmin || currentUser.username === 'admin');
}

function applyMenuVisibility() {
    if (!currentUser) return;
    const isAdmin = isAdminUser();
    document.querySelectorAll('[data-admin-only="true"]').forEach(el => {
        if (!isAdmin) {
            el.style.setProperty('display', 'none', 'important');
            el.classList.add('hidden');
        } else {
            el.style.removeProperty('display');
            el.classList.remove('hidden');
        }
    });
}

function initSlidePool() {
    let pool = document.getElementById('slide-pool');
    if (!pool) {
        pool = document.createElement('div');
        pool.id = 'slide-pool';
        pool.style.cssText = 'display:none!important;position:absolute;visibility:hidden;pointer-events:none;';
        document.body.appendChild(pool);
    }
    const wrapper = document.querySelector('.swiper-wrapper');
    if (!wrapper) return;
    const slides = Array.from(wrapper.querySelectorAll(':scope > .swiper-slide'));
    slides.forEach((slide, i) => {
        const id = slide.dataset.slideId || SLIDE_ORDER[i] || ('slide-' + i);
        slide.dataset.slideId = id;
        if (!openSlideIds.includes(id)) {
            pool.appendChild(slide);
        }
    });
}

function updateFooterVisibility(slideId) {
    const footer = document.getElementById('global-footer');
    if (!footer) return;
    footer.style.display = (slideId === 'chat') ? 'block' : 'none';
}

function updateSidebarActiveState(slideId) {
    const def = SLIDE_DEFS[slideId];
    const sidebarIdx = def?.sidebarIdx ?? -1;
    document.querySelectorAll('.sidebar-item').forEach((item, i) => {
        const itemSlide = item.getAttribute('data-slide');
        const active = itemSlide ? itemSlide === slideId : i === sidebarIdx;
        item.classList.toggle('active', active);
    });
}

function openSlide(slideId) {
    const def = SLIDE_DEFS[slideId];
    if (!def) return;
    if (def.adminOnly && !isAdminUser()) {
        console.warn('Unauthorized slide access:', slideId);
        return;
    }

    const wrapper = document.querySelector('.swiper-wrapper');
    if (!wrapper) return;
    let slideEl = wrapper.querySelector(`[data-slide-id="${slideId}"]`);
    if (!slideEl) {
        const pool = document.getElementById('slide-pool');
        if (!pool) return;
        slideEl = pool.querySelector(`[data-slide-id="${slideId}"]`);
        if (!slideEl) return;
        wrapper.appendChild(slideEl);
        if (!openSlideIds.includes(slideId)) openSlideIds.push(slideId);
        if (mainSwiper) mainSwiper.update();
    }

    if (slideId !== 'ops' && typeof stopCliProcessPolling === 'function') {
        stopCliProcessPolling();
    }

    ensureSlideDataLoaded(slideId);
    const slides = Array.from(wrapper.querySelectorAll(':scope > .swiper-slide'));
    const idx = slides.findIndex(s => s.dataset.slideId === slideId);
    if (idx >= 0 && mainSwiper) mainSwiper.slideTo(idx, 0);

    updateSidebarActiveState(slideId);
    updateFooterVisibility(slideId);
    updateSlideTabBar();
    closeDrawer();
}

function closeSlide(slideId) {
    if (slideId === 'chat') return;
    const wrapper = document.querySelector('.swiper-wrapper');
    if (!wrapper) return;
    const slideEl = wrapper.querySelector(`[data-slide-id="${slideId}"]`);
    if (!slideEl) return;
    const pool = document.getElementById('slide-pool');
    if (!pool) return;

    if (slideId === 'ops' && typeof stopCliProcessPolling === 'function') {
        stopCliProcessPolling();
    }

    const slides = Array.from(wrapper.querySelectorAll(':scope > .swiper-slide'));
    const idx = slides.findIndex(s => s.dataset.slideId === slideId);
    pool.appendChild(slideEl);
    openSlideIds = openSlideIds.filter(id => id !== slideId);

    if (mainSwiper) {
        mainSwiper.update();
        const remaining = Array.from(wrapper.querySelectorAll(':scope > .swiper-slide'));
        const nextIdx = Math.min(Math.max(0, idx - 1), remaining.length - 1);
        mainSwiper.slideTo(nextIdx, 0);
        const nextId = remaining[nextIdx]?.dataset.slideId || 'chat';
        updateSidebarActiveState(nextId);
        updateFooterVisibility(nextId);
    }
    updateSlideTabBar();
}

function updateSlideTabBar() {
    const bar = document.getElementById('slide-tab-bar');
    if (!bar) return;
    const wrapper = document.querySelector('.swiper-wrapper');
    const activeSlide = wrapper?.querySelector('.swiper-slide-active');
    const activeId = activeSlide?.dataset.slideId || 'chat';
    bar.style.display = openSlideIds.length > 1 ? 'flex' : 'none';
    bar.innerHTML = openSlideIds.map(id => {
        const def = SLIDE_DEFS[id] || { label: id };
        const label = def.i18nKey ? (i18n(def.i18nKey) || def.label) : def.label;
        const isActive = id === activeId;
        const closeBtn = id !== 'chat'
            ? `<span onclick="event.stopPropagation();closeSlide('${id}')" class="ml-0.5 text-sm leading-none opacity-50 hover:opacity-100 hover:text-error cursor-pointer">&times;</span>`
            : '';
        return `<button onclick="openSlide('${id}')" class="flex items-center gap-1 px-3 py-1 rounded-full text-xs font-bold whitespace-nowrap transition-all ${isActive ? 'bg-primary text-primary-content shadow-sm' : 'bg-base-200 hover:bg-base-300 text-base-content/60 hover:text-base-content'}">${label}${closeBtn}</button>`;
    }).join('');
}

function ensureSlideDataLoaded(slideId) {
    const loaders = {
        'sessions': () => loadSidebarSessions(),
        'todo': () => {
            const el = document.getElementById('todo-list');
            if (el && !el.dataset.loaded) {
                htmx.trigger(el, 'refreshTodoList');
                el.dataset.loaded = 'true';
            }
        },
        'notes': () => {
            const el = document.getElementById('notes-list');
            if (el && !el.dataset.loaded) {
                htmx.trigger(document.body, 'refreshNoteList');
                el.dataset.loaded = 'true';
            }
        },
        'files': () => {
            const f = document.getElementById('files-content');
            if (f && !f.dataset.loaded && typeof browsePath === 'function') {
                browsePath(window.currentFilesPath || '');
                f.dataset.loaded = 'true';
            }
        },
        'memory': () => {
            const el = document.getElementById('memory-list-container');
            if (el && !el.dataset.loaded) {
                htmx.trigger(el, 'loadMemories');
                el.dataset.loaded = 'true';
            }
        },
        'projects': () => {
            const el = document.getElementById('projects-list-container');
            if (el && !el.dataset.loaded) {
                htmx.trigger(el, 'loadProjects');
                el.dataset.loaded = 'true';
            }
        },
        'ops': () => {
            if (typeof switchOpsTab === 'function') {
                switchOpsTab(window.currentOpsTab || 'cli');
            }
        },
        'settings': () => {
            loadUserPasskeys();
            if (window.PushNotifications) {
                PushNotifications.fetchStatus().then(() => {
                    if (typeof Notification !== 'undefined') {
                        PushNotifications.updateUI(
                            PushNotifications.isIosNotStandalone() ? 'IosNotStandalone' :
                            (Notification.permission === 'granted' ? 'Subscribed' : Notification.permission)
                        );
                    }
                });
            }
        }
    };
    const fn = loaders[slideId];
    if (fn) fn();
}

function toggleDrawer() {
    document.querySelector('.app-container')?.classList.toggle('drawer-open');
}

function closeDrawer() {
    document.querySelector('.app-container')?.classList.remove('drawer-open');
}

function emptyPanelMarkup(message) {
    return `<div class="flex items-center justify-center min-h-[12rem] text-sm opacity-40 text-center">${message}</div>`;
}

async function loadPanelData(id) {
    const routeMap = {
        'projects-panel': { url: '/api/projects/list-html', target: '#projects-list', emptyText: i18n('empty-projects') },
        'skills-panel':   { url: '/api/skills', target: '#skills-list', emptyText: i18n('empty-skills') },
        'memory-panel':   { url: '/api/memories', target: '#memory-list', emptyText: i18n('empty-memories') },
        'cli-panel':      { url: '/api/cli/sessions', target: '#cli-list', emptyText: i18n('empty-cli') }
    };
    const config = routeMap[id];
    if (!config) return;
    const target = document.querySelector(config.target);
    if (!target) return;
    target.innerHTML = emptyPanelMarkup(i18n('loading'));
    try {
        const response = await fetch(config.url, { headers: { 'HX-Request': 'true' } });
        const html = await response.text();
        target.innerHTML = html && html.trim().length > 0 ? html : emptyPanelMarkup(config.emptyText);
        if (html && html.trim().length > 0 && window.htmx) htmx.process(target);
        wirePanelNavigation();
    } catch {
        target.innerHTML = emptyPanelMarkup(i18n('loading-failed'));
    }
}

function wirePanelNavigation() {
    const c = document.getElementById('cli-list');
    if (c && !c.dataset.wired) {
        c.dataset.wired = 'true';
        c.addEventListener('click', (e) => {
            const t = e.target.closest('[onclick*="loadCliSession"], [hx-get^="/api/cli/load"]');
            if (!t) return;
            e.preventDefault();
            e.stopPropagation();
            const hx = t.getAttribute('hx-get');
            if (hx && hx.startsWith('/api/cli/load') && typeof loadCliSession === 'function') {
                const u = new URL(hx, window.location.origin);
                loadCliSession(u.searchParams.get('source') || '', u.searchParams.get('path') || '');
                return;
            }
            const oc = t.getAttribute('onclick') || '';
            const m = oc.match(/loadCliSession\("([^"]*)",(\s*)"([^"]*)"\)/);
            if (m && typeof loadCliSession === 'function') loadCliSession(m[1], m[3]);
        });
    }
}

// === Auth & User Profile ===
function renderUserProfile() {
    const u = currentUser?.username || '...';
    const i = currentUser?.id ?? '--';
    const init = u && u !== '...' ? u[0].toUpperCase() : '?';

    const sa = document.getElementById('sidebar-avatar');
    const sun = document.getElementById('sidebar-username');
    const sn = document.getElementById('settings-user-display-name');
    const si = document.getElementById('settings-user-id');
    const ss = document.getElementById('settings-auth-status');
    const hn = document.getElementById('settings-hero-name');
    const ha = document.getElementById('settings-hero-avatar');

    if (sa) sa.textContent = init;
    if (sun) sun.textContent = u;
    if (sn) sn.textContent = u;
    if (si) si.textContent = i;
    if (ss) ss.textContent = currentUser ? i18n('authenticated') : i18n('loading');
    if (hn) hn.textContent = u;
    if (ha) ha.textContent = init;

    const dp = document.getElementById('default-provider-select');
    if (dp && currentUser?.defaultProvider) dp.value = currentUser.defaultProvider;

    const emailInput = document.getElementById('settings-email-input');
    if (emailInput) emailInput.value = currentUser?.email || '';
    const tfaToggle = document.getElementById('settings-2fa-toggle');
    if (tfaToggle) tfaToggle.checked = !!currentUser?.twoFactorEnabled;

    applyMenuVisibility();
    loadUserPasskeys();
}

async function saveTwoFactorSettings() {
    const emailInput = document.getElementById('settings-email-input');
    const tfaToggle = document.getElementById('settings-2fa-toggle');
    const statusEl = document.getElementById('settings-2fa-status');
    const btn = document.getElementById('settings-2fa-save-btn');
    if (!emailInput || !tfaToggle) return;

    if (btn) btn.disabled = true;
    if (statusEl) {
        statusEl.classList.add('hidden');
        statusEl.classList.remove('text-error', 'text-success');
    }

    try {
        const res = await fetch('/api/auth/2fa/settings', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                email: emailInput.value.trim(),
                twoFactorEnabled: tfaToggle.checked
            })
        });
        const contentType = res.headers.get('content-type') || '';
        const data = contentType.includes('application/json') ? await res.json().catch(() => null) : null;
        if (!res.ok || !data) {
            if (statusEl) {
                if (res.status === 401 || res.redirected) {
                    statusEl.textContent = 'Session expired. Please refresh and sign in again.';
                } else {
                    statusEl.textContent = data?.error || `Failed to save 2FA settings (HTTP ${res.status}).`;
                }
                statusEl.classList.add('text-error');
                statusEl.classList.remove('hidden');
            }
            return;
        }
        if (currentUser) {
            currentUser.email = data.email;
            currentUser.twoFactorEnabled = data.twoFactorEnabled;
        }
        if (statusEl) {
            statusEl.textContent = data.twoFactorEnabled ? 'Email 2FA is enabled.' : 'Settings saved.';
            statusEl.classList.add('text-success');
            statusEl.classList.remove('hidden');
        }
    } catch {
        if (statusEl) {
            statusEl.textContent = 'Network error while saving settings.';
            statusEl.classList.add('text-error');
            statusEl.classList.remove('hidden');
        }
    } finally {
        if (btn) btn.disabled = false;
    }
}

async function loadCurrentUser() {
    try {
        const r = await fetch('/api/auth/me');
        if (!r.ok) return;
        currentUser = await r.json();
        renderUserProfile();
        if (typeof syncBackgroundJobs === 'function') syncBackgroundJobs();
    } catch {}
}

async function changeDefaultProvider(provider) {
    const fd = new FormData();
    fd.append('provider', provider);
    try {
        await fetch('/api/user/settings/provider', { method: 'POST', body: fd });
        if (currentUser) currentUser.defaultProvider = provider;
    } catch (e) {
        console.error(e);
    }
    if (typeof updateChatProviderBadge === 'function') updateChatProviderBadge(provider);
}

async function handlePasswordChange(form) {
    const fd = new FormData(form);
    try {
        const r = await fetch('/api/auth/change-password', { method: 'POST', body: fd });
        const text = await r.text();
        alert(text);
        if (r.ok) form.reset();
    } catch {
        alert('Failed to update password.');
    }
}

// === WebAuthn / Passkey Helpers ===
function bufferDecode(value) {
    if (!value) return null;
    let base64 = value.replace(/-/g, '+').replace(/_/g, '/');
    while (base64.length % 4) base64 += '=';
    const raw = window.atob(base64);
    const binary = new Uint8Array(raw.length);
    for (let i = 0; i < raw.length; i++) binary[i] = raw.charCodeAt(i);
    return binary.buffer;
}

function bufferEncode(value) {
    let bytes;
    if (value instanceof ArrayBuffer) bytes = new Uint8Array(value);
    else if (ArrayBuffer.isView(value)) bytes = new Uint8Array(value.buffer, value.byteOffset, value.byteLength);
    else return null;
    let binary = '';
    for (let i = 0; i < bytes.byteLength; i++) binary += String.fromCharCode(bytes[i]);
    return window.btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=/g, '');
}

async function loadUserPasskeys() {
    const container = document.getElementById('passkeys-list-container');
    if (!container) return;
    try {
        const res = await fetch('/api/auth/passkey/list');
        if (!res.ok) {
            container.innerHTML = '<div class="text-xs opacity-50 py-1">Failed to load passkeys.</div>';
            return;
        }
        const list = await res.json();
        if (!Array.isArray(list) || list.length === 0) {
            container.innerHTML = '<div class="text-xs opacity-50 py-2">No passkeys registered yet. Click "Add Passkey" to register this device.</div>';
            return;
        }
        container.innerHTML = list.map(item => `
            <div class="flex items-center justify-between p-2.5 rounded-xl bg-base-200 border border-base-300">
                <div class="flex items-center gap-3">
                    <div class="p-2 rounded-lg bg-primary/10 text-primary">
                        <svg xmlns="http://www.w3.org/2000/svg" class="w-4 h-4" fill="none" viewBox="0 0 24 24" stroke="currentColor">
                            <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M15 7a2 2 0 012 2m4 0a6 6 0 01-7.743 5.743L11 17H9v2H7v2H4a1 1 0 01-1-1v-2.586a1 1 0 01.293-.707l5.964-5.964A6 6 0 1121 9z" />
                        </svg>
                    </div>
                    <div>
                        <div class="text-xs font-bold">${escapeHtml(item.deviceName || 'Passkey')}</div>
                        <div class="text-[10px] opacity-50">Added ${new Date(item.createdAt).toLocaleDateString()} ${item.lastUsedAt ? '· Last used ' + new Date(item.lastUsedAt).toLocaleDateString() : ''}</div>
                    </div>
                </div>
                <button onclick="deletePasskey(${item.id})" class="btn btn-ghost btn-xs text-error" title="Delete Passkey">
                    <svg xmlns="http://www.w3.org/2000/svg" class="w-4 h-4" fill="none" viewBox="0 0 24 24" stroke="currentColor">
                        <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M19 7l-.867 12.142A2 2 0 0116.138 21H7.862a2 2 0 01-1.995-1.858L5 7m5 4v6m4-6v6m1-10V4a1 1 0 00-1-1h-4a1 1 0 00-1 1v3M4 7h16" />
                    </svg>
                </button>
            </div>
        `).join('');
    } catch {
        container.innerHTML = '<div class="text-xs opacity-50 py-1">Error loading passkeys.</div>';
    }
}

async function registerNewPasskey() {
    if (!window.PublicKeyCredential) {
        alert('Your browser or platform does not support WebAuthn Passkeys.');
        return;
    }
    const ua = navigator.userAgent;
    const defaultName = ua.includes('Mac') ? 'Mac Passkey' :
        (ua.includes('iPhone') || ua.includes('iPad')) ? 'Apple Passkey' :
        ua.includes('Windows') ? 'Windows Hello' :
        ua.includes('Android') ? 'Android Passkey' : 'My Passkey';

    const deviceName = prompt('Enter a label for this Passkey:', defaultName);
    if (!deviceName) return;

    const btn = document.getElementById('add-passkey-btn');
    const origHtml = btn ? btn.innerHTML : '';
    if (btn) {
        btn.disabled = true;
        btn.innerHTML = '<span class="loading loading-spinner loading-xs"></span> Registering...';
    }

    try {
        const optRes = await fetch('/api/auth/passkey/register-options', { method: 'POST' });
        if (!optRes.ok) {
            const err = await optRes.json().catch(() => ({}));
            throw new Error(err.error || 'Failed to get registration options.');
        }
        const options = await optRes.json();
        options.challenge = bufferDecode(options.challenge);
        options.user.id = bufferDecode(options.user.id);
        if (options.excludeCredentials) {
            options.excludeCredentials.forEach(c => { c.id = bufferDecode(c.id); });
        }

        const credential = await navigator.credentials.create({ publicKey: options });
        if (!credential) throw new Error('Passkey creation cancelled.');

        const rawResponse = {
            id: credential.id,
            rawId: bufferEncode(credential.rawId),
            type: credential.type,
            response: {
                clientDataJSON: bufferEncode(credential.response.clientDataJSON),
                attestationObject: bufferEncode(credential.response.attestationObject)
            }
        };

        const completeRes = await fetch(`/api/auth/passkey/register-complete?deviceName=${encodeURIComponent(deviceName)}`, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(rawResponse)
        });
        if (!completeRes.ok) {
            const err = await completeRes.json().catch(() => ({}));
            throw new Error(err.error || 'Failed to complete registration.');
        }

        alert('Passkey registered successfully!');
        loadUserPasskeys();
    } catch (err) {
        console.error('Passkey registration failed:', err);
        alert(err.message || 'Failed to register Passkey.');
    } finally {
        if (btn) {
            btn.disabled = false;
            btn.innerHTML = origHtml;
        }
    }
}

async function deletePasskey(id) {
    if (!confirm('Are you sure you want to remove this Passkey?')) return;
    try {
        const res = await fetch(`/api/auth/passkey/${id}`, { method: 'DELETE' });
        if (res.ok) loadUserPasskeys();
        else alert('Failed to delete Passkey.');
    } catch {
        alert('Error deleting Passkey.');
    }
}

// === Recent Sessions (swipe slide) ===
let _sidebarSessions = [];
let _sidebarSessionSearchQuery = '';

function renderSidebarSessions(sessions) {
    const inner = document.getElementById('sidebar-sessions-inner');
    if (!inner) return;
    const activeSid = document.getElementById('session-id-input')?.value || '';
    if (!sessions || !sessions.length) {
        inner.innerHTML = '<p class="text-sm opacity-30 text-center py-12">No sessions</p>';
        return;
    }
    inner.innerHTML = sessions.map(s => {
        const rawTitle = s.title || 'Untitled';
        const title = escapeHtml(rawTitle);
        const jsTitle = JSON.stringify(rawTitle).replace(/'/g, '&#39;');
        const provDot = s.provider ? '<span class="w-1.5 h-1.5 rounded-full bg-primary/50 shrink-0"></span>' : '';
        const isActive = String(s.id) === String(activeSid);
        return `<div class="flex items-center gap-2 px-3 py-2.5 rounded-2xl cursor-pointer bg-base-100 border border-base-content/5 hover:bg-base-300/60 transition-colors group sidebar-session-item ${isActive ? 'ring-1 ring-primary/40 bg-primary/10' : ''}" data-session-id="${s.id}" onclick="openSidebarSession(${s.id}, this)" title="${title}">
            ${provDot}
            <span class="text-sm font-medium opacity-80 group-hover:opacity-100 truncate flex-1">${title}</span>
            <div class="flex md:hidden md:group-hover:flex items-center gap-0.5 shrink-0" onclick="event.stopPropagation()">
                <button type="button" onclick='editTitle(${s.id}, ${jsTitle})' class="btn btn-ghost btn-xs px-1.5 text-primary opacity-70 hover:opacity-100" title="Rename">✎</button>
                <button type="button" onclick="deleteChat(${s.id})" class="btn btn-ghost btn-xs px-1.5 text-error opacity-70 hover:opacity-100" title="Delete">✕</button>
            </div>
        </div>`;
    }).join('');
}

async function loadSidebarSessions(force = false) {
    const inner = document.getElementById('sidebar-sessions-inner');
    if (!inner) return;
    if (force) {
        inner.innerHTML = '<div class="flex items-center justify-center py-12 opacity-30"><span class="loading loading-spinner loading-md"></span></div>';
    }
    try {
        const q = _sidebarSessionSearchQuery.trim();
        const url = q
            ? `/api/chat/sessions?limit=100&q=${encodeURIComponent(q)}`
            : '/api/chat/sessions?limit=100';
        const r = await fetch(url);
        if (!r.ok) throw new Error();
        const sessions = await r.json();
        _sidebarSessions = Array.isArray(sessions) ? sessions : [];
        if (typeof _chatWorkspace !== 'undefined') _chatWorkspace.syncTitlesFromSessions(_sidebarSessions);
        const filtered = q
            ? _sidebarSessions.filter(s => (s.title || 'Untitled').toLowerCase().includes(q.toLowerCase()))
            : _sidebarSessions;
        renderSidebarSessions(filtered);
    } catch {
        inner.innerHTML = '<p class="text-sm opacity-30 text-center py-12">Failed to load</p>';
    }
}

let _sessionSearchTimer = null;
function filterSidebarSessions(query) {
    _sidebarSessionSearchQuery = query || '';
    const q = _sidebarSessionSearchQuery.trim().toLowerCase();
    if (_sidebarSessions.length > 0) {
        const filtered = q
            ? _sidebarSessions.filter(s => (s.title || 'Untitled').toLowerCase().includes(q))
            : _sidebarSessions;
        renderSidebarSessions(filtered);
    }
    clearTimeout(_sessionSearchTimer);
    _sessionSearchTimer = setTimeout(() => {
        loadSidebarSessions(false);
    }, 250);
}

async function openSidebarSession(sessionId, el) {
    document.querySelectorAll('.sidebar-session-item').forEach(d => d.classList.remove('bg-primary/10'));
    el?.classList.add('bg-primary/10');
    if (typeof loadChatSession === 'function') {
        const cached = _sidebarSessions.find(s => Number(s.id) === Number(sessionId));
        await loadChatSession(sessionId, cached?.title || null);
    }
    openSlide('chat');
}

async function editTitle(id, oldTitle) {
    const n = prompt(i18n('rename-chat-prompt') || 'New title:', oldTitle);
    if (!n || n === oldTitle) return;
    const fd = new FormData();
    fd.append('id', id);
    fd.append('title', n);
    try {
        const r = await fetch('/api/chat/rename', { method: 'POST', body: fd });
        if (r.ok) loadSidebarSessions();
    } catch (e) {
        console.error(e);
    }
}

async function deleteChat(id) {
    if (id === undefined) {
        const activeChatBox = document.querySelector('#chat-box');
        id = activeChatBox?.dataset.sessionId;
    }
    if (!id) return;
    if (!confirm(i18n('delete-chat-confirm') || 'Delete?')) return;
    try {
        const r = await fetch(`/api/chat/${id}`, { method: 'DELETE' });
        if (r.ok) {
            loadSidebarSessions();
            const a = document.querySelector('#chat-box');
            if (a && a.dataset.sessionId == id) {
                const sidInput = document.getElementById('session-id-input');
                if (sidInput) sidInput.value = '';
                a.innerHTML = `<div id="welcome-message" class="h-full flex flex-col items-center justify-center text-base-content/20 gap-3"><p class="text-sm font-semibold" data-i18n="welcome-message">${i18n('welcome-message')}</p></div>`;
                a.dataset.sessionId = '';
                if (typeof syncActiveSessionFromDom === 'function') syncActiveSessionFromDom();
            }
        }
    } catch (e) {
        console.error(e);
    }
}

// === Global Init & HTMX Lifecycle ===
if (typeof marked !== 'undefined') {
    marked.setOptions({ gfm: true, breaks: true });
}
if (typeof htmx !== 'undefined') {
    htmx.config.timeout = 600000;
}

window.addEventListener('DOMContentLoaded', () => {
    initTheme();
    updateUI();
    renderUserProfile();
    if (typeof renderMarkdown === 'function') renderMarkdown();
    if (typeof syncActiveSessionFromDom === 'function') syncActiveSessionFromDom();
    if (typeof syncProjectContext === 'function') syncProjectContext();
    wirePanelNavigation();
    loadCurrentUser();

    if (window.PushNotifications) {
        PushNotifications.init();
    }

    // Deep-link ?session=ID support (e.g., from WebPush notification click)
    const urlParams = new URLSearchParams(window.location.search);
    const deepSessionId = urlParams.get('session');
    if (deepSessionId && /^\d+$/.test(deepSessionId) && typeof loadChatSession === 'function') {
        setTimeout(() => loadChatSession(Number(deepSessionId)), 100);
    }

    document.body.addEventListener('htmx:afterSwap', (e) => {
        updateUI();
        const reqPath = e.detail?.pathInfo?.requestPath || '';
        if (reqPath.includes('sidebar.html')) {
            loadSidebarSessions();
            const wrapper = document.querySelector('.swiper-wrapper');
            const activeId = wrapper?.querySelector('.swiper-slide-active')?.dataset.slideId || 'chat';
            updateSidebarActiveState(activeId);
        }
        if (reqPath.includes('footer.html')) {
            if (typeof initFooterModels === 'function') initFooterModels();
            if (typeof initBackgroundModeToggle === 'function') initBackgroundModeToggle();
            if (typeof wireChatFormEvents === 'function') wireChatFormEvents();
            if (typeof syncActiveSessionFromDom === 'function') syncActiveSessionFromDom();
            if (typeof initChatWorkspace === 'function') initChatWorkspace();
            const wrapper = document.querySelector('.swiper-wrapper');
            const activeSlide = wrapper?.querySelector('.swiper-slide-active');
            const activeSlideId = activeSlide?.dataset.slideId || 'chat';
            updateFooterVisibility(activeSlideId);
        }
        if (reqPath.includes('modals.html')) {
            if (typeof syncProjectProviders === 'function') syncProjectProviders();
        }
    });

    // Guard against HTMX components finishing before DOMContentLoaded listener attached
    if (document.getElementById('sidebar-sessions-inner')) loadSidebarSessions();
    if (document.getElementById('provider-select') && typeof initFooterModels === 'function') {
        initFooterModels();
        if (typeof initBackgroundModeToggle === 'function') initBackgroundModeToggle();
        if (typeof wireChatFormEvents === 'function') wireChatFormEvents();
        if (typeof initChatWorkspace === 'function') initChatWorkspace();
    }
    if (document.getElementById('preset-dropdown') && typeof updatePresetDropdown === 'function') {
        updatePresetDropdown();
        if (typeof syncProviders === 'function') syncProviders();
    }

    updateFooterVisibility('chat');
    initSlidePool();

    if (!window.swiper && typeof Swiper !== 'undefined') {
        mainSwiper = swiper = window.swiper = new Swiper('.content-swiper', {
            direction: 'horizontal',
            loop: false,
            grabCursor: true,
            slidesPerView: 1,
            allowTouchMove: true,
            simulateTouch: true,
            speed: 280,
            threshold: 8,
            touchAngle: 50,
            resistanceRatio: 0.65,
            longSwipesRatio: 0.3,
            edgeSwipeDetection: true,
            edgeSwipeThreshold: 20,
            touchReleaseOnEdges: true,
            watchSlidesProgress: true,
            noSwiping: true,
            noSwipingSelector: 'input, textarea, .no-swiping, [contenteditable], .markdown pre, .markdown table, .overflow-x-auto',
            navigation: {
                nextEl: '.swiper-button-next',
                prevEl: '.swiper-button-prev',
            },
            touchStartPreventDefault: false,
            observer: true,
            observeParents: true,
            on: {
                slideChange: function () {
                    const slides = Array.from(document.querySelectorAll('.swiper-wrapper > .swiper-slide'));
                    const slideId = slides[this.activeIndex]?.dataset.slideId || 'chat';
                    if (slideId !== 'ops' && typeof stopCliProcessPolling === 'function') {
                        stopCliProcessPolling();
                    }
                    updateFooterVisibility(slideId);
                    updateSidebarActiveState(slideId);
                    ensureSlideDataLoaded(slideId);
                    updateSlideTabBar();
                }
            }
        });
    }
    updateSlideTabBar();

    document.body.addEventListener('htmx:afterOnLoad', (evt) => {
        if (evt.detail.target?.id === 'chat-panel' || evt.detail.target?.id === 'chat-box') {
            if (typeof renderMarkdown === 'function') renderMarkdown();
            if (typeof syncActiveSessionFromDom === 'function') syncActiveSessionFromDom();
            openSlide('chat');
            if (typeof syncBackgroundJobs === 'function') syncBackgroundJobs({ fromSessionLoad: true });
        }
        if (currentUser) renderUserProfile();
        else applyMenuVisibility();
    });
});

document.addEventListener('htmx:afterSwap', (event) => {
    const el = event.detail.target;
    if (el && el.dataset.loaded === 'loading') el.dataset.loaded = 'true';
    if (el && (el.id === 'files-content' || el.id === 'notes-list' || el.id === 'chat-list')) {
        updateUI();
        if (el.id === 'files-content' && window.hljs) {
            const codeEl = document.getElementById('file-code-element');
            if (codeEl) hljs.highlightElement(codeEl);
        }
    }
});

function _resetLazyLoad(event) {
    const el = event.detail.elt || event.detail.target;
    if (el && el.dataset.loaded === 'loading') delete el.dataset.loaded;
}

function _showGlobalToast(html) {
    const toastArea = document.getElementById('notes-toast-area');
    if (!toastArea) return;
    toastArea.innerHTML = html;
    setTimeout(() => { toastArea.innerHTML = ''; }, 5000);
}

document.addEventListener('htmx:responseError', (event) => {
    _resetLazyLoad(event);
    console.error('HTMX Response Error:', event.detail);
    const status = event.detail.xhr?.status ?? 0;
    _showGlobalToast(`<div class='alert alert-error py-2 shadow-lg'><span class='text-xs font-bold'>Error ${status}: 请求失败</span></div>`);
});

document.addEventListener('htmx:sendError', (event) => {
    _resetLazyLoad(event);
    console.error('HTMX Send Error:', event.detail);
    _showGlobalToast(`<div class='alert alert-error py-2 shadow-lg'><span class='text-xs font-bold'>网络错误: 请检查连接</span></div>`);
});

document.addEventListener('htmx:timeout', (event) => {
    console.error('HTMX Timeout:', event.detail);
    _showGlobalToast(`<div class='alert alert-warning py-2 shadow-lg'><span class='text-xs font-bold'>请求超时: 服务器响应缓慢</span></div>`);
});
