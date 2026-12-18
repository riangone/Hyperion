// Git Worktree & Inline Diff Review UI (P0 + P1)
let _gitReviewState = {
    sessionId: null,
    projectId: null,
    worktreePath: '',
    worktreeBranch: '',
    diffData: null,
    comments: [] // { id, filePath, lineNo, lineType, codeLine, comment }
};

function _escapeHtmlGit(str) {
    if (str == null) return '';
    return String(str)
        .replace(/&/g, '&amp;')
        .replace(/</g, '&lt;')
        .replace(/>/g, '&gt;')
        .replace(/"/g, '&quot;')
        .replace(/'/g, '&#39;');
}

function updateChatGitToolbar(sessionId, projectId, worktreePath, branchName) {
    _gitReviewState.sessionId = sessionId ? Number(sessionId) : null;
    _gitReviewState.projectId = projectId ? Number(projectId) : null;
    _gitReviewState.worktreePath = worktreePath || '';
    _gitReviewState.worktreeBranch = branchName || '';

    const toolbar = document.getElementById('chat-git-toolbar');
    const wtBtn = document.getElementById('chat-worktree-btn');
    const wtLabel = document.getElementById('chat-worktree-label');
    if (!toolbar) return;

    const show = Boolean(_gitReviewState.sessionId && _gitReviewState.projectId);
    toolbar.classList.toggle('hidden', !show);
    toolbar.classList.toggle('flex', show);
    if (!show) return;

    if (_gitReviewState.worktreeBranch) {
        if (wtLabel) wtLabel.textContent = _gitReviewState.worktreeBranch;
        if (wtBtn) {
            wtBtn.classList.add('btn-success', 'btn-outline');
            wtBtn.classList.remove('btn-ghost');
            wtBtn.title = `独立 Worktree: ${_gitReviewState.worktreePath} (点击查看 Diff / 管理)`;
        }
    } else {
        if (wtLabel) wtLabel.textContent = 'Worktree';
        if (wtBtn) {
            wtBtn.classList.remove('btn-success', 'btn-outline');
            wtBtn.classList.add('btn-ghost');
            wtBtn.title = '为当前会话创建独立 Git Worktree';
        }
    }
}

async function onWorktreeButtonClick() {
    if (!_gitReviewState.sessionId) return;
    if (_gitReviewState.worktreeBranch) {
        openGitReviewModal();
        return;
    }
    if (!confirm('为当前会话创建独立的 Git Worktree？\n后续本会话的代码修改将在独立分支与目录中执行，不干扰主工作区。')) {
        return;
    }
    await createSessionWorktree();
}

async function createSessionWorktree() {
    const sid = _gitReviewState.sessionId;
    if (!sid) return;
    const wtBtn = document.getElementById('chat-worktree-btn');
    if (wtBtn) wtBtn.disabled = true;
    try {
        const res = await fetch(`/api/git/sessions/${sid}/worktree`, { method: 'POST' });
        const data = await res.json().catch(() => ({}));
        if (!res.ok) {
            alert(data.error || `创建 Worktree 失败 (${res.status})`);
            return;
        }
        const activeChatBox = document.querySelector('#chat-pane-primary #chat-box, .chat-box-scroll');
        if (activeChatBox) {
            activeChatBox.dataset.worktreePath = data.worktreePath || '';
            activeChatBox.dataset.worktreeBranch = data.branchName || '';
        }
        updateChatGitToolbar(sid, _gitReviewState.projectId, data.worktreePath, data.branchName);
        if (typeof showToast === 'function') {
            showToast(`已创建独立 Worktree: ${data.branchName}`, 'success');
        }
    } catch (e) {
        alert(`创建 Worktree 出错: ${e.message}`);
    } finally {
        if (wtBtn) wtBtn.disabled = false;
    }
}

async function mergeSessionWorktree() {
    const sid = _gitReviewState.sessionId;
    if (!sid || !_gitReviewState.worktreeBranch) return;
    if (!confirm(`确定将分支 ${_gitReviewState.worktreeBranch} 合并回项目主分支？\n（请确保主工作区没有未提交的修改）`)) {
        return;
    }
    try {
        const res = await fetch(`/api/git/sessions/${sid}/worktree/merge`, { method: 'POST' });
        const data = await res.json().catch(() => ({}));
        if (!res.ok) {
            alert(data.error || `合并失败 (${res.status})`);
            return;
        }
        if (typeof showToast === 'function') {
            showToast(`已合并分支 ${_gitReviewState.worktreeBranch}`, 'success');
        } else {
            alert(`已合并分支 ${_gitReviewState.worktreeBranch}`);
        }
        await refreshGitReviewDiff();
    } catch (e) {
        alert(`合并出错: ${e.message}`);
    }
}

async function removeSessionWorktree() {
    const sid = _gitReviewState.sessionId;
    if (!sid || !_gitReviewState.worktreeBranch) return;
    if (!confirm(`确定清理当前会话的 Worktree (${_gitReviewState.worktreeBranch})？\n未提交的修改将会丢失。`)) {
        return;
    }
    try {
        const res = await fetch(`/api/git/sessions/${sid}/worktree?deleteBranch=false`, { method: 'DELETE' });
        const data = await res.json().catch(() => ({}));
        if (!res.ok) {
            alert(data.error || `清理失败 (${res.status})`);
            return;
        }
        const activeChatBox = document.querySelector('#chat-pane-primary #chat-box, .chat-box-scroll');
        if (activeChatBox) {
            activeChatBox.dataset.worktreePath = '';
            activeChatBox.dataset.worktreeBranch = '';
        }
        updateChatGitToolbar(sid, _gitReviewState.projectId, '', '');
        document.getElementById('git_review_modal')?.close();
        if (typeof showToast === 'function') {
            showToast('已清理 Worktree', 'info');
        }
    } catch (e) {
        alert(`清理出错: ${e.message}`);
    }
}

async function openGitReviewModal() {
    if (!_gitReviewState.sessionId) return;
    const modal = document.getElementById('git_review_modal');
    if (!modal) return;
    modal.showModal();
    await refreshGitReviewDiff();
}

async function refreshGitReviewDiff() {
    const sid = _gitReviewState.sessionId;
    const contentEl = document.getElementById('git-review-content');
    const branchEl = document.getElementById('git-review-branch-badge');
    const statsEl = document.getElementById('git-review-stats');
    const mergeBtn = document.getElementById('git-review-merge-btn');
    const cleanupBtn = document.getElementById('git-review-cleanup-btn');
    if (!sid || !contentEl) return;

    contentEl.innerHTML = `<div class="flex items-center justify-center py-12 opacity-40"><span class="loading loading-spinner loading-md"></span></div>`;

    try {
        const res = await fetch(`/api/git/sessions/${sid}/diff`);
        const data = await res.json().catch(() => ({}));
        if (!res.ok) {
            contentEl.innerHTML = `<div class="alert alert-error text-sm">${_escapeHtmlGit(data.error || '加载 Diff 失败')}</div>`;
            return;
        }

        _gitReviewState.diffData = data;
        if (branchEl) {
            branchEl.textContent = data.branch ? (data.isWorktree ? `worktree: ${data.branch}` : data.branch) : 'no-branch';
        }
        if (mergeBtn) mergeBtn.classList.toggle('hidden', !data.isWorktree);
        if (cleanupBtn) cleanupBtn.classList.toggle('hidden', !data.isWorktree);

        if (!data.isGitRepo) {
            if (statsEl) statsEl.textContent = '';
            contentEl.innerHTML = `<div class="alert alert-warning text-sm">${_escapeHtmlGit(data.error || '当前目录不是 Git 仓库')}</div>`;
            return;
        }

        const files = data.files || [];
        const totalAdd = files.reduce((s, f) => s + (f.additions || 0), 0);
        const totalDel = files.reduce((s, f) => s + (f.deletions || 0), 0);
        if (statsEl) {
            statsEl.textContent = `${files.length} 个文件  +${totalAdd} / -${totalDel}`;
        }

        if (files.length === 0) {
            contentEl.innerHTML = `<div class="text-center py-16 opacity-50 text-sm">当前工作区没有未提交的变更</div>`;
            updateGitReviewFooter();
            return;
        }

        contentEl.innerHTML = files.map((file, fileIdx) => renderGitFileDiff(file, fileIdx)).join('');
        renderExistingInlineComments();
        updateGitReviewFooter();
    } catch (e) {
        contentEl.innerHTML = `<div class="alert alert-error text-sm">加载 Diff 出错: ${_escapeHtmlGit(e.message)}</div>`;
    }
}

function renderGitFileDiff(file, fileIdx) {
    const statusBadgeClass = file.status === 'A'
        ? 'badge-success'
        : file.status === 'D'
            ? 'badge-error'
            : 'badge-warning';

    const linesHtml = (file.lines || []).map((line, lineIdx) => {
        const lineKey = `f${fileIdx}-l${lineIdx}`;
        if (line.type === 'hunk') {
            return `<tr class="bg-base-200/70 text-base-content/60 text-[11px] font-mono">
                <td class="px-2 py-0.5 text-right select-none w-10">...</td>
                <td class="px-2 py-0.5 text-right select-none w-10">...</td>
                <td class="px-2 py-0.5 whitespace-pre-wrap break-all">${_escapeHtmlGit(line.content)}</td>
            </tr>`;
        }

        const rowBg = line.type === 'add'
            ? 'bg-success/15 hover:bg-success/25'
            : line.type === 'del'
                ? 'bg-error/15 hover:bg-error/25'
                : 'hover:bg-base-200/60';
        const prefix = line.type === 'add' ? '+' : line.type === 'del' ? '-' : ' ';
        const displayLineNo = line.newLine ?? line.oldLine ?? '';

        return `<tr class="${rowBg} text-xs font-mono cursor-pointer group" data-line-key="${lineKey}" onclick="openInlineCommentEditor('${lineKey}', ${fileIdx}, ${lineIdx})">
            <td class="px-2 py-0.5 text-right opacity-40 select-none w-10 border-r border-base-content/5">${line.oldLine ?? ''}</td>
            <td class="px-2 py-0.5 text-right opacity-40 select-none w-10 border-r border-base-content/5">${line.newLine ?? ''}</td>
            <td class="px-2 py-0.5 whitespace-pre-wrap break-all relative">
                <span class="select-none opacity-50 mr-1">${prefix}</span>${_escapeHtmlGit(line.content)}
                <span class="hidden group-hover:inline-block ml-2 badge badge-xs badge-primary">+ 批注</span>
            </td>
        </tr>
        <tr id="comment-slot-${lineKey}" class="hidden"><td colspan="3" class="p-0"></td></tr>`;
    }).join('');

    return `<div class="border border-base-content/15 rounded-xl overflow-hidden">
        <div class="flex items-center justify-between px-3 py-2 bg-base-200/80 border-b border-base-content/10 text-xs font-mono">
            <div class="flex items-center gap-2 min-w-0">
                <span class="badge badge-xs ${statusBadgeClass} font-bold">${_escapeHtmlGit(file.status)}</span>
                <span class="font-semibold truncate">${_escapeHtmlGit(file.path)}</span>
            </div>
            <div class="flex items-center gap-2 shrink-0 text-[11px]">
                <span class="text-success">+${file.additions || 0}</span>
                <span class="text-error">-${file.deletions || 0}</span>
            </div>
        </div>
        <div class="overflow-x-auto">
            <table class="w-full border-collapse">
                <tbody>${linesHtml}</tbody>
            </table>
        </div>
    </div>`;
}

function openInlineCommentEditor(lineKey, fileIdx, lineIdx) {
    const slotRow = document.getElementById(`comment-slot-${lineKey}`);
    if (!slotRow) return;
    const cell = slotRow.querySelector('td');
    if (!cell) return;

    // If editor is already open, just focus it
    const existingInput = cell.querySelector('textarea');
    if (existingInput) {
        existingInput.focus();
        return;
    }

    slotRow.classList.remove('hidden');
    const editorDiv = document.createElement('div');
    editorDiv.className = 'p-2.5 bg-base-200/90 border-t border-b border-primary/30 flex flex-col gap-2';
    editorDiv.dataset.editorFor = lineKey;
    editorDiv.innerHTML = `
        <textarea rows="2" class="textarea textarea-bordered textarea-xs w-full text-xs" placeholder="输入针对该行的修改意见..."></textarea>
        <div class="flex justify-end gap-1.5">
            <button type="button" class="btn btn-xs btn-ghost" onclick="cancelInlineCommentEditor('${lineKey}')">取消</button>
            <button type="button" class="btn btn-xs btn-primary" onclick="saveInlineComment('${lineKey}', ${fileIdx}, ${lineIdx})">添加批注</button>
        </div>
    `;
    cell.appendChild(editorDiv);
    editorDiv.querySelector('textarea')?.focus();
}

function cancelInlineCommentEditor(lineKey) {
    const slotRow = document.getElementById(`comment-slot-${lineKey}`);
    if (!slotRow) return;
    const editor = slotRow.querySelector(`[data-editor-for="${lineKey}"]`);
    if (editor) editor.remove();
    if (!slotRow.querySelector('[data-comment-id]')) {
        slotRow.classList.add('hidden');
    }
}

function saveInlineComment(lineKey, fileIdx, lineIdx) {
    const slotRow = document.getElementById(`comment-slot-${lineKey}`);
    if (!slotRow) return;
    const textarea = slotRow.querySelector(`[data-editor-for="${lineKey}"] textarea`);
    const text = textarea?.value?.trim();
    if (!text) return;

    const file = _gitReviewState.diffData?.files?.[fileIdx];
    const line = file?.lines?.[lineIdx];
    if (!file || !line) return;

    const commentObj = {
        id: `${Date.now()}-${Math.random().toString(36).slice(2, 7)}`,
        lineKey,
        filePath: file.path,
        lineNo: line.newLine ?? line.oldLine ?? 0,
        lineType: line.type,
        codeLine: line.content,
        comment: text
    };
    _gitReviewState.comments.push(commentObj);

    cancelInlineCommentEditor(lineKey);
    renderCommentChip(slotRow, commentObj);
    updateGitReviewFooter();
}

function renderCommentChip(slotRow, commentObj) {
    const cell = slotRow.querySelector('td');
    if (!cell) return;
    slotRow.classList.remove('hidden');
    const chip = document.createElement('div');
    chip.className = 'px-3 py-1.5 bg-primary/10 border-t border-primary/20 flex items-start justify-between gap-2 text-xs';
    chip.dataset.commentId = commentObj.id;
    chip.innerHTML = `
        <div class="min-w-0">
            <span class="badge badge-xs badge-primary mr-1">批注</span>
            <span class="whitespace-pre-wrap break-words">${_escapeHtmlGit(commentObj.comment)}</span>
        </div>
        <button type="button" class="btn btn-ghost btn-xs text-error px-1" onclick="deleteGitReviewComment('${commentObj.id}', '${commentObj.lineKey}')">删除</button>
    `;
    cell.appendChild(chip);
}

function renderExistingInlineComments() {
    for (const c of _gitReviewState.comments) {
        const slotRow = document.getElementById(`comment-slot-${c.lineKey}`);
        if (slotRow) renderCommentChip(slotRow, c);
    }
}

function deleteGitReviewComment(commentId, lineKey) {
    _gitReviewState.comments = _gitReviewState.comments.filter(c => c.id !== commentId);
    const chip = document.querySelector(`[data-comment-id="${commentId}"]`);
    if (chip) chip.remove();
    const slotRow = document.getElementById(`comment-slot-${lineKey}`);
    if (slotRow && !slotRow.querySelector('[data-comment-id]') && !slotRow.querySelector('[data-editor-for]')) {
        slotRow.classList.add('hidden');
    }
    updateGitReviewFooter();
}

function clearGitReviewComments() {
    _gitReviewState.comments = [];
    document.querySelectorAll('#git-review-content [data-comment-id]').forEach(el => {
        const row = el.closest('tr');
        el.remove();
        if (row && !row.querySelector('[data-editor-for]')) row.classList.add('hidden');
    });
    updateGitReviewFooter();
}

function updateGitReviewFooter() {
    const countEl = document.getElementById('git-review-comment-count');
    const clearBtn = document.getElementById('git-review-clear-comments-btn');
    const sendBtn = document.getElementById('git-review-send-btn');
    const count = _gitReviewState.comments.length;

    if (countEl) {
        countEl.textContent = count > 0
            ? `已添加 ${count} 条行内批注`
            : '点击任意代码行添加行内批注';
    }
    if (clearBtn) clearBtn.classList.toggle('hidden', count === 0);
    if (sendBtn) sendBtn.disabled = count === 0;
}

function sendGitReviewCommentsToAgent() {
    if (_gitReviewState.comments.length === 0) return;

    const lines = [
        '请根据以下针对当前 Git Diff 的代码审查批注进行修改：',
        ''
    ];
    _gitReviewState.comments.forEach((c, idx) => {
        const loc = c.lineNo ? `${c.filePath}:${c.lineNo}` : c.filePath;
        lines.push(`${idx + 1}. **\`${loc}\`**`);
        if (c.codeLine !== undefined && c.codeLine !== null) {
            lines.push(`   - 代码行: \`${c.codeLine.trim()}\``);
        }
        lines.push(`   - 修改意见: ${c.comment}`);
    });

    const promptText = lines.join('\n');
    const input = document.getElementById('chat-input');
    if (input) {
        input.value = input.value ? `${input.value}\n\n${promptText}` : promptText;
        input.dispatchEvent(new Event('input', { bubbles: true }));
        input.focus();
    }

    clearGitReviewComments();
    document.getElementById('git_review_modal')?.close();
    if (typeof showToast === 'function') {
        showToast('已将批注填入聊天输入框，按回车发送给 Agent', 'success');
    }
}
