// === Notes ===
window.goToNoteSlide = function (index) {
    const list = document.getElementById('notes-slide-list');
    const editor = document.getElementById('notes-slide-editor');
    if (!list || !editor) return;
    if (index === 1) {
        list.style.transform = 'translateY(-100%)';
        editor.style.transform = 'translateY(0)';
    } else {
        list.style.transform = 'translateY(0)';
        editor.style.transform = 'translateY(100%)';
    }
};

function filterNotes(query) {
    const q = (query || '').toLowerCase();
    document.querySelectorAll('.note-item').forEach(note => {
        const title = (note.querySelector('.font-bold') || note.querySelector('.font-semibold'))?.textContent.toLowerCase() || '';
        note.classList.toggle('hidden', !title.includes(q));
    });
}

function renderNotePreview(encodedContent) {
    const container = document.getElementById('note-preview-pane') || document.getElementById('markdown-render-area');
    if (!container) return;
    try {
        let content = '';
        if (encodedContent && typeof encodedContent === 'string') {
            try {
                const binaryString = window.atob(encodedContent);
                const bytes = new Uint8Array(binaryString.length);
                for (let i = 0; i < binaryString.length; i++) bytes[i] = binaryString.charCodeAt(i);
                content = new TextDecoder().decode(bytes);
            } catch {
                content = encodedContent;
            }
        } else {
            const textarea = document.getElementById('note-content-edit');
            content = textarea ? textarea.value : '';
        }
        container.innerHTML = typeof marked !== 'undefined' ? marked.parse(content || '*No content*') : escapeHtml(content || 'No content');
        if (window.hljs) {
            container.querySelectorAll('pre code').forEach(el => hljs.highlightElement(el));
        }
    } catch (e) {
        console.error('Failed to render note preview:', e);
        container.innerHTML = '<div class="alert alert-error text-xs">Failed to render preview.</div>';
    }
}

function switchNoteTab(btn, mode) {
    if (window.toggleNoteLayout) {
        window.toggleNoteLayout(mode);
        return;
    }
    const editPane = document.getElementById('note-edit-pane');
    const previewPane = document.getElementById('note-preview-pane');
    const tabs = btn.parentElement.querySelectorAll('.btn, .tab');
    tabs.forEach(t => t.classList.remove('tab-active', 'tab-active-bg', 'bg-primary', 'text-primary-content'));
    btn.classList.add('tab-active', 'tab-active-bg');
    if (mode === 'edit') {
        editPane?.classList.remove('hidden');
        previewPane?.classList.add('hidden');
    } else {
        editPane?.classList.add('hidden');
        previewPane?.classList.remove('hidden');
        renderNotePreview();
    }
}

async function copyNoteContent() {
    const content = document.getElementById('note-content-edit')?.value ?? '';
    try {
        await navigator.clipboard.writeText(content);
        const toastArea = document.getElementById('notes-toast-area');
        if (toastArea) {
            toastArea.innerHTML = "<div class='alert alert-info py-2 shadow-lg'><span class='text-sm'>Copied!</span></div>";
            setTimeout(() => { toastArea.innerHTML = ''; }, 2000);
        }
    } catch (e) {
        console.error('Copy failed', e);
    }
}

async function saveNote(noteId) {
    const title = document.getElementById('note-title-edit')?.value ?? '';
    const content = document.getElementById('note-content-edit')?.value ?? '';
    const btn = document.querySelector(`[data-note-save="${noteId}"]`);
    if (btn) {
        btn.disabled = true;
        btn.classList.add('loading');
    }
    try {
        const body = new URLSearchParams({ title, content });
        const res = await fetch(`/api/notes/${noteId}`, { method: 'PUT', body });
        if (res.ok) {
            const toastArea = document.getElementById('notes-toast-area');
            if (toastArea) {
                toastArea.innerHTML = "<div class='alert alert-success py-2 shadow-lg'><span class='text-sm'>Saved!</span></div>";
                setTimeout(() => { toastArea.innerHTML = ''; }, 2000);
            }
            htmx.trigger('#notes-list', 'refreshNoteList');
        }
    } catch (e) {
        console.error('Save failed', e);
    } finally {
        if (btn) {
            btn.disabled = false;
            btn.classList.remove('loading');
        }
    }
}

function toggleNoteMode(mode) {
    const editorView = document.getElementById('note-editor-view');
    const previewView = document.getElementById('note-preview-view');
    const viewActions = document.getElementById('note-view-actions');
    const editActions = document.getElementById('note-edit-actions');
    const titleInput = document.getElementById('note-title-edit');
    const viewTitle = document.getElementById('note-view-title');
    const textarea = document.getElementById('note-content-edit');

    if (mode === 'view') {
        editorView?.classList.add('hidden');
        previewView?.classList.remove('hidden');
        viewActions?.classList.remove('hidden');
        editActions?.classList.add('hidden');
        viewTitle?.classList.remove('hidden');
        titleInput?.classList.add('hidden');
        if (viewTitle && titleInput) viewTitle.textContent = titleInput.value || 'Untitled Note';
        if (textarea) renderNotePreview();
    } else {
        editorView?.classList.remove('hidden');
        previewView?.classList.add('hidden');
        viewActions?.classList.add('hidden');
        editActions?.classList.remove('hidden');
        viewTitle?.classList.add('hidden');
        titleInput?.classList.remove('hidden');
        textarea?.focus();
    }
}

function selectNote(el) {
    document.querySelectorAll('.note-item').forEach(item =>
        item.classList.remove('active', 'bg-primary/10', 'text-primary', 'shadow-sm', 'ring-1', 'ring-primary/20')
    );
    el.classList.add('active', 'bg-primary/10', 'text-primary', 'shadow-sm', 'ring-1', 'ring-primary/20');
    setTimeout(() => window.goToNoteSlide(1), 50);
}

function onNoteCreated(event) {
    if (event.detail.successful) {
        setTimeout(() => window.goToNoteSlide(1), 100);
    }
}

// === File Manager ===
let fileRoot = localStorage.getItem('fileRoot') || '';
window.getCurrentFilesRoot = function () { return fileRoot; };
var currentFilesPath = '';

function getCurrentFilesPath() {
    return currentFilesPath;
}

function browsePath(path) {
    currentFilesPath = path || '';
    window.currentFilesPath = currentFilesPath;
    const params = new URLSearchParams();
    if (path) params.set('path', path);
    if (fileRoot) params.set('root', fileRoot);
    htmx.ajax('GET', `/api/files?${params.toString()}`, '#files-content');
}

function filterCurrentFileList(query) {
    const q = (query || '').trim().toLowerCase();
    document.querySelectorAll('#file-items-container .file-item-row').forEach(row => {
        const name = (row.getAttribute('data-filename') || '').toLowerCase();
        row.style.display = (!q || name.includes(q)) ? '' : 'none';
    });
}
window.filterCurrentFileList = filterCurrentFileList;

function enablePathEdit() {
    const wrapper = document.getElementById('breadcrumbs-wrapper');
    const input = document.getElementById('path-input');
    if (wrapper && input) {
        wrapper.classList.add('hidden');
        input.classList.remove('hidden');
        input.focus();
        input.select();
    }
}

function disablePathEdit() {
    const wrapper = document.getElementById('breadcrumbs-wrapper');
    const input = document.getElementById('path-input');
    if (wrapper && input) {
        wrapper.classList.remove('hidden');
        input.classList.add('hidden');
        input.value = currentFilesPath;
    }
}

document.addEventListener('keydown', (e) => {
    const filesSlide = document.getElementById('files-slide');
    if (!filesSlide || (!filesSlide.classList.contains('swiper-slide-active') && filesSlide.style.display === 'none')) {
        return;
    }
    const activeEl = document.activeElement;
    if (activeEl && (activeEl.tagName === 'INPUT' || activeEl.tagName === 'TEXTAREA' || activeEl.isContentEditable)) {
        return;
    }
    if (e.key === 'Backspace' || (e.altKey && e.key === 'ArrowUp')) {
        e.preventDefault();
        if (currentFilesPath) {
            const parts = currentFilesPath.split('/');
            parts.pop();
            browsePath(parts.join('/'));
        }
    }
});

document.addEventListener('DOMContentLoaded', () => {
    const panel = document.getElementById('files-panel');
    if (!panel) return;
    let overlay = document.getElementById('files-drag-overlay');
    if (!overlay) {
        overlay = document.createElement('div');
        overlay.id = 'files-drag-overlay';
        overlay.className = 'hidden absolute inset-0 z-50 bg-base-300/80 backdrop-blur-sm flex flex-col items-center justify-center border-4 border-dashed border-primary m-4 rounded-3xl animate-pulse pointer-events-none';
        overlay.innerHTML = `
            <svg xmlns="http://www.w3.org/2000/svg" fill="none" viewBox="0 0 24 24" stroke-width="1.5" stroke="currentColor" class="w-12 h-12 text-primary mb-2"><path stroke-linecap="round" stroke-linejoin="round" d="M12 16.5V9.75m0 0 3 3m-3-3-3 3M6.75 19.5a4.5 4.5 0 0 1-1.41-8.775 5.25 5.25 0 0 1 10.233-2.33 3 3 0 0 1 3.758 3.848A3.752 3.752 0 0 1 18 19.5H6.75Z" /></svg>
            <p class="text-xs font-black uppercase tracking-widest text-primary">Drop files here to upload</p>
        `;
        panel.appendChild(overlay);
    }

    let dragCounter = 0;
    panel.addEventListener('dragenter', e => { e.preventDefault(); dragCounter++; overlay.classList.remove('hidden'); });
    panel.addEventListener('dragover', e => { e.preventDefault(); });
    panel.addEventListener('dragleave', e => { e.preventDefault(); dragCounter--; if (dragCounter <= 0) { dragCounter = 0; overlay.classList.add('hidden'); } });
    panel.addEventListener('drop', e => {
        e.preventDefault();
        dragCounter = 0;
        overlay.classList.add('hidden');
        if (e.dataTransfer?.files?.length) uploadFiles(e.dataTransfer.files);
    });
});

function viewFile(path) {
    const params = new URLSearchParams({ path });
    if (fileRoot) params.set('root', fileRoot);
    htmx.ajax('GET', `/api/files/content?${params.toString()}`, '#files-content');
}

function showRootSettings() {
    const newRoot = prompt('Enter the absolute path for the File Manager root (leave empty for default):', fileRoot);
    if (newRoot !== null) {
        fileRoot = newRoot.trim();
        localStorage.setItem('fileRoot', fileRoot);
        browsePath('');
    }
}

function createFile() {
    const name = prompt('Enter file name:');
    if (!name) return;
    const path = currentFilesPath ? `${currentFilesPath}/${name}` : name;
    const fd = new FormData();
    fd.append('path', path);
    if (fileRoot) fd.append('root', fileRoot);
    fd.append('isDirectory', 'false');
    fd.append('content', '');
    fetch('/api/files', { method: 'POST', body: fd })
        .then(r => { if (r.ok) browsePath(currentFilesPath); else alert('Failed to create file'); })
        .catch(console.error);
}

function createFolder() {
    const name = prompt('Enter folder name:');
    if (!name) return;
    const path = currentFilesPath ? `${currentFilesPath}/${name}` : name;
    const fd = new FormData();
    fd.append('path', path);
    if (fileRoot) fd.append('root', fileRoot);
    fd.append('isDirectory', 'true');
    fetch('/api/files', { method: 'POST', body: fd })
        .then(r => { if (r.ok) browsePath(currentFilesPath); else alert('Failed to create folder'); })
        .catch(console.error);
}

function uploadFiles(files) {
    if (!files || files.length === 0) return;
    const fd = new FormData();
    fd.append('path', currentFilesPath);
    if (fileRoot) fd.append('root', fileRoot);
    for (const f of files) fd.append('files', f);
    fetch('/api/files/upload', { method: 'POST', body: fd })
        .then(r => { if (r.ok) browsePath(currentFilesPath); else alert('Upload failed'); })
        .catch(console.error);
}

function deleteEntry(path, isDirectory) {
    if (!confirm(`Delete ${isDirectory ? 'directory' : 'file'} "${path}"?`)) return;
    const params = new URLSearchParams({ path });
    if (fileRoot) params.set('root', fileRoot);
    fetch(`/api/files?${params.toString()}`, { method: 'DELETE' })
        .then(r => { if (r.ok) browsePath(currentFilesPath); })
        .catch(console.error);
}

let _mermaidLoadPromise = null;
function loadMermaid() {
    if (typeof window.mermaid !== 'undefined') return Promise.resolve(window.mermaid);
    if (_mermaidLoadPromise) return _mermaidLoadPromise;
    _mermaidLoadPromise = new Promise((resolve, reject) => {
        const script = document.createElement('script');
        script.src = '/lib/mermaid.min.js';
        script.async = true;
        script.onload = () => resolve(window.mermaid);
        script.onerror = (err) => {
            _mermaidLoadPromise = null;
            reject(err);
        };
        document.head.appendChild(script);
    });
    return _mermaidLoadPromise;
}

function isDarkThemeActive() {
    const theme = (document.documentElement.getAttribute('data-theme') || '').toLowerCase();
    return ['dark', 'synthwave', 'halloween', 'forest', 'black', 'luxury', 'dracula', 'night', 'coffee', 'dim', 'sunset', 'business'].includes(theme);
}

let _mermaidRenderSeq = 0;
async function renderMermaidBlocks(container) {
    const codeBlocks = container.querySelectorAll('pre > code.language-mermaid');
    if (!codeBlocks.length) return;

    let mermaid;
    try {
        mermaid = await loadMermaid();
    } catch (e) {
        console.error('Failed to load mermaid.js:', e);
        return;
    }

    mermaid.initialize({
        startOnLoad: false,
        theme: isDarkThemeActive() ? 'dark' : 'default',
        securityLevel: 'loose',
        fontFamily: 'inherit'
    });

    for (const codeEl of codeBlocks) {
        const preEl = codeEl.parentElement;
        if (!preEl) continue;
        const graphDef = (codeEl.textContent || '').trim();
        if (!graphDef) continue;

        const wrapper = document.createElement('div');
        wrapper.className = 'mermaid-diagram';
        const id = `file-mermaid-${Date.now()}-${++_mermaidRenderSeq}`;

        try {
            const { svg, bindFunctions } = await mermaid.render(id, graphDef);
            wrapper.innerHTML = svg;
            if (typeof bindFunctions === 'function') bindFunctions(wrapper);
            preEl.replaceWith(wrapper);
        } catch (err) {
            console.warn('Mermaid render failed, keeping source:', err);
            const errNote = document.createElement('div');
            errNote.className = 'text-[11px] text-warning mb-1 font-sans';
            errNote.textContent = 'Mermaid syntax could not be rendered; showing source:';
            preEl.parentElement?.insertBefore(errNote, preEl);
        }
    }
}

function renderFileMarkdownPreview() {
    const previewEl = document.getElementById('file-md-preview');
    const codeEl = document.getElementById('file-code-element');
    if (!previewEl || !codeEl) return;
    const raw = codeEl.textContent || '';
    try {
        previewEl.innerHTML = typeof marked !== 'undefined'
            ? marked.parse(raw || '*Empty file*')
            : escapeHtml(raw || '');
        if (window.hljs) {
            previewEl.querySelectorAll('pre code:not(.language-mermaid)').forEach(el => hljs.highlightElement(el));
        }
        renderMermaidBlocks(previewEl);
    } catch (e) {
        console.error('Failed to render markdown preview:', e);
        previewEl.innerHTML = '<div class="alert alert-error text-xs">Failed to render Markdown preview.</div>';
    }
}

function toggleFileMarkdownPreview() {
    const previewEl = document.getElementById('file-md-preview');
    const preEl = document.getElementById('file-pre-element');
    const labelEl = document.getElementById('file-md-toggle-label');
    if (!previewEl || !preEl) return;
    const showingPreview = !previewEl.classList.contains('hidden');
    if (showingPreview) {
        previewEl.classList.add('hidden');
        preEl.classList.remove('hidden');
        if (labelEl) labelEl.textContent = 'Preview';
    } else {
        renderFileMarkdownPreview();
        previewEl.classList.remove('hidden');
        preEl.classList.add('hidden');
        if (labelEl) labelEl.textContent = 'Source';
    }
}
window.toggleFileMarkdownPreview = toggleFileMarkdownPreview;

document.addEventListener('htmx:afterSwap', (e) => {
    if (e.detail && e.detail.target && e.detail.target.id === 'files-content') {
        renderFileMarkdownPreview();
    }
});

function enterEditMode(safeRelPath, safeParentDir) {
    const pre = document.getElementById('file-pre-element');
    if (!pre) return;
    const codeEl = document.getElementById('file-code-element');
    const text = codeEl ? codeEl.textContent : pre.textContent;

    const previewEl = document.getElementById('file-md-preview');
    if (previewEl) previewEl.classList.add('hidden');
    const mdToggleBtn = document.getElementById('file-md-toggle-btn');
    if (mdToggleBtn) mdToggleBtn.style.display = 'none';

    const textarea = document.createElement('textarea');
    textarea.id = 'file-edit-textarea';
    textarea.className = 'w-full h-[65vh] text-[11px] font-mono p-5 rounded-2xl border border-base-content/10 bg-base-300/50 focus:outline-none focus:border-primary/50 resize-y leading-relaxed flex-1 custom-scrollbar';
    textarea.value = text;
    pre.parentElement.replaceChild(textarea, pre);

    const rightActions = document.getElementById('file-viewer-actions-right');
    const editBtn = document.getElementById('file-edit-btn');
    if (editBtn) editBtn.style.display = 'none';

    const cancelBtn = document.createElement('button');
    cancelBtn.id = 'file-cancel-btn';
    cancelBtn.className = 'btn btn-ghost btn-xs text-xs font-bold';
    cancelBtn.textContent = 'Cancel';
    cancelBtn.onclick = () => exitEditMode(safeRelPath);

    const saveBtn = document.createElement('button');
    saveBtn.id = 'file-save-btn';
    saveBtn.className = 'btn btn-primary btn-xs text-xs font-bold rounded-lg px-3';
    saveBtn.textContent = 'Save';
    saveBtn.onclick = () => saveFile(safeRelPath, textarea.value);

    rightActions?.insertBefore(cancelBtn, editBtn);
    rightActions?.insertBefore(saveBtn, editBtn);

    const backBtn = document.getElementById('file-back-btn');
    if (backBtn) {
        backBtn.onclick = () => {
            if (confirm('Discard changes?')) browsePath(safeParentDir);
        };
    }
}

function exitEditMode(safeRelPath) {
    viewFile(safeRelPath);
}

function saveFile(path, newContent) {
    const saveBtn = document.getElementById('file-save-btn');
    if (saveBtn) {
        saveBtn.disabled = true;
        saveBtn.textContent = 'Saving...';
    }
    const fd = new FormData();
    fd.append('path', path);
    if (fileRoot) fd.append('root', fileRoot);
    fd.append('content', newContent);
    fd.append('isDirectory', 'false');
    fetch('/api/files', { method: 'POST', body: fd })
        .then(async r => {
            if (r.ok) {
                viewFile(path);
            } else {
                let errMsg = `HTTP ${r.status}`;
                const txt = await r.text().catch(() => '');
                try {
                    const data = JSON.parse(txt);
                    if (data?.detail || data?.title) errMsg = data.detail || data.title;
                } catch {
                    if (txt) errMsg = txt;
                }
                alert(`Failed to save file: ${errMsg}`);
                if (saveBtn) {
                    saveBtn.disabled = false;
                    saveBtn.textContent = 'Save';
                }
            }
        })
        .catch(err => {
            console.error(err);
            alert('Error saving file');
            if (saveBtn) {
                saveBtn.disabled = false;
                saveBtn.textContent = 'Save';
            }
        });
}

// === Memory ===
function openSaveMemoryModal(source) {
    const contentEl = document.getElementById('memory-content');
    if (contentEl) {
        if (typeof source === 'string') {
            contentEl.value = source;
        } else if (source && typeof source.closest === 'function') {
            const chat = source.closest('.chat');
            const body = chat?.querySelector('.content-body') || chat?.querySelector('.markdown') || chat?.querySelector('.chat-bubble');
            contentEl.value = body?.innerText || '';
        }
    }
    if (typeof memory_modal !== 'undefined') memory_modal.showModal();
}
