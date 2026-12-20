// The file browser component: connects the URL (router), the server (api) and the HTML (view).
//
// Flow:  user action -> router.go(...) changes the URL -> #onRoute(state) -> #load() fetches JSON
//        -> #render() writes HTML.   Mutations (upload, delete, ...) call the API, then #load() again.

import * as api from './api.js';
import { Router } from './router.js';
import * as view from './view.js';
import { debounce, formatBytes, plural } from './format.js';

const PAGE_SIZE = 200;
const SEARCH_DELAY_MS = 300;

export class FileBrowser {
  #router = new Router();
  #el;                    // DOM elements, looked up once
  #state = null;          // route state currently on screen
  #data = null;           // last API response for that state
  #loading = null;        // AbortController of the in-flight list/search request
  #selection = new Set(); // relative paths of checked rows

  constructor(root) {
    const $ = selector => root.querySelector(selector);
    this.#el = {
      open: $('#fb-open'),
      dialog: $('#fb-dialog'),
      close: $('#fb-close'),
      crumbs: $('#fb-crumbs'),
      toolbar: $('#fb-toolbar'),
      search: $('#fb-search'),
      fileInput: $('#fb-file-input'),
      summary: $('#fb-summary'),
      table: $('#fb-table'),
      pager: $('#fb-pager'),
      status: $('#fb-status'),
    };
    this.#bindEvents();
    this.#router.onChange(state => this.#onRoute(state));
    this.#onRoute(this.#router.current); // honour a deep link on first page load
  }

  // ---- Wiring --------------------------------------------------------------------------------

  #bindEvents() {
    const el = this.#el;

    el.open.addEventListener('click', () => this.#router.go({}));
    el.close.addEventListener('click', () => el.dialog.close());
    // Fires for the close button AND the Escape key: drop the route so the URL matches the UI.
    el.dialog.addEventListener('close', () => { if (this.#router.current) this.#router.clear(); });

    // Search as you type. The first keystroke pushes a history entry (Back returns to the folder);
    // refinements replace it. Clearing the box returns to the normal folder view.
    const runSearch = debounce(q => {
      if (q !== this.#state?.q) this.#router.go({ q, page: 1 }, { replace: Boolean(this.#state?.q) });
    }, SEARCH_DELAY_MS);
    el.search.addEventListener('input', () => runSearch(el.search.value.trim()));

    // Event delegation: one listener per container instead of one per button/row. Rows are re-rendered
    // constantly, and delegated listeners never need re-attaching.
    el.toolbar.addEventListener('click', e => {
      const action = e.target.closest('button[data-action]')?.dataset.action;
      if (action) this.#onToolbarAction(action);
    });
    el.table.addEventListener('click', e => this.#onRowAction(e));
    el.table.addEventListener('change', e => this.#onSelectionChange(e));

    el.fileInput.addEventListener('change', () => {
      this.#upload([...el.fileInput.files]);
      el.fileInput.value = ''; // allow picking the same file again
    });

    // Drag-and-drop upload anywhere on the dialog.
    el.dialog.addEventListener('dragover', e => {
      if (!e.dataTransfer?.types.includes('Files')) return;
      e.preventDefault(); // required to allow a drop
      el.dialog.classList.add('dropping');
    });
    el.dialog.addEventListener('dragleave', e => {
      if (!el.dialog.contains(e.relatedTarget)) el.dialog.classList.remove('dropping');
    });
    el.dialog.addEventListener('drop', e => {
      e.preventDefault();
      el.dialog.classList.remove('dropping');
      if (e.dataTransfer?.files.length) this.#upload([...e.dataTransfer.files]);
    });
  }

  // ---- Routing & loading ---------------------------------------------------------------------

  #onRoute(state) {
    const { dialog, search } = this.#el;
    if (!state) {
      if (dialog.open) dialog.close();
      return;
    }
    if (!dialog.open) dialog.showModal();

    // Keep the search box in step with the URL (Back/Forward, deep links) but never overwrite what
    // the user is in the middle of typing.
    if (document.activeElement !== search) search.value = state.q;

    this.#showStatus(''); // messages belong to the view they were shown in
    this.#state = state;
    this.#load();
  }

  /** Fetch the listing (or search results) for the current state and render it. */
  async #load() {
    // Only the latest request matters: cancel the previous one. For searches this also stops the
    // server-side disk scan, because the server watches the request's cancellation token.
    this.#loading?.abort();
    const controller = this.#loading = new AbortController();
    const state = this.#state;
    this.#el.dialog.setAttribute('aria-busy', 'true');

    try {
      const data = state.q
        ? await api.search({ path: state.path, q: state.q, sort: state.sort, desc: state.desc }, controller.signal)
        : await api.browse({
            path: state.path, sort: state.sort, desc: state.desc,
            skip: (state.page - 1) * PAGE_SIZE, take: PAGE_SIZE,
          }, controller.signal);

      // A page number past the end (e.g. after deleting items): jump to the last real page.
      if (!state.q && data.entries.length === 0 && state.page > 1) {
        this.#router.go({ page: Math.max(1, Math.ceil(data.total / PAGE_SIZE)) }, { replace: true });
        return;
      }

      this.#data = data;
      this.#render();
    } catch (err) {
      if (err.name === 'AbortError') return; // superseded by a newer request: not an error
      this.#showStatus(err.message, true);
      if (err.status === 404 && state.path) this.#renderMissingFolder();
    } finally {
      if (this.#loading === controller) {
        this.#loading = null;
        this.#el.dialog.removeAttribute('aria-busy');
      }
    }
  }

  #render() {
    const { crumbs, summary, table, pager } = this.#el;
    const state = this.#state;
    const data = this.#data;
    const isSearch = Boolean(state.q);

    this.#selection.clear();
    crumbs.innerHTML = view.breadcrumbs(state);
    summary.innerHTML = view.summary(data, isSearch);
    table.innerHTML = view.table(data.entries, state, isSearch);
    pager.innerHTML = isSearch ? '' : view.pager(data, state, PAGE_SIZE);
    this.#updateToolbar();
  }

  #renderMissingFolder() {
    this.#el.crumbs.innerHTML = view.breadcrumbs(this.#state);
    this.#el.summary.textContent = '';
    this.#el.table.innerHTML = '';
    this.#el.pager.innerHTML = '';
  }

  #updateToolbar() {
    const { toolbar } = this.#el;
    for (const button of toolbar.querySelectorAll('[data-needs-selection]')) {
      button.disabled = this.#selection.size === 0;
    }
    toolbar.querySelector('[data-action="up"]').disabled = !this.#state?.path;
  }

  #showStatus(message, isError = false) {
    this.#el.status.textContent = message;
    this.#el.status.classList.toggle('error', isError);
  }

  // ---- User actions --------------------------------------------------------------------------

  #onToolbarAction(action) {
    const state = this.#state;
    const selected = [...this.#selection];

    switch (action) {
      case 'up': {
        const parent = state.path.includes('/') ? state.path.slice(0, state.path.lastIndexOf('/')) : '';
        this.#router.go({ path: parent, q: '', page: 1 });
        break;
      }
      case 'refresh':
        this.#load();
        break;
      case 'upload':
        this.#el.fileInput.click();
        break;
      case 'mkdir': {
        const name = prompt('New folder name:');
        if (name?.trim()) this.#mutate('Create folder', () => api.createFolder(state.path, name.trim()));
        break;
      }
      case 'copy':
      case 'move': {
        const verb = action === 'copy' ? 'Copy' : 'Move';
        const destination = prompt(
          `${verb} ${plural(selected.length, 'item')} to which folder?\n(path from Home, e.g. "docs/archive"; empty = Home)`,
          state.path);
        if (destination === null) break; // cancelled
        const target = destination.trim().replace(/^\/+|\/+$/g, '');
        this.#mutate(verb, () => api[action](selected, target));
        break;
      }
      case 'delete':
        this.#confirmDelete(selected);
        break;
    }
  }

  #onRowAction(event) {
    const button = event.target.closest('button[data-action]');
    if (!button) return;
    const { action, path } = button.dataset;

    if (action === 'size') this.#showFolderSize(button, path);
    else if (action === 'delete') this.#confirmDelete([path]);
    else if (action === 'rename') {
      const current = path.slice(path.lastIndexOf('/') + 1);
      const name = prompt('Rename to:', current);
      if (name?.trim() && name.trim() !== current) this.#mutate('Rename', () => api.rename(path, name.trim()));
    }
  }

  #onSelectionChange(event) {
    const box = event.target;
    if (box.name === 'select-all') {
      for (const row of this.#el.table.querySelectorAll('input[name="select"]')) {
        row.checked = box.checked;
        if (box.checked) this.#selection.add(row.value); else this.#selection.delete(row.value);
      }
    } else if (box.name === 'select') {
      if (box.checked) this.#selection.add(box.value); else this.#selection.delete(box.value);
    }
    this.#updateToolbar();
  }

  #confirmDelete(paths) {
    if (paths.length === 0) return;
    const what = paths.length === 1 ? `"${paths[0]}"` : plural(paths.length, 'item');
    if (confirm(`Delete ${what}? Folders are deleted with everything inside. This cannot be undone.`)) {
      this.#mutate('Delete', () => api.remove(paths));
    }
  }

  async #showFolderSize(button, path) {
    button.disabled = true;
    button.textContent = '…';
    try {
      const stats = await api.folderStats(path);
      const result = document.createElement('span');
      result.textContent = formatBytes(stats.totalSize);
      result.title = `${plural(stats.fileCount, 'file')}, ${plural(stats.folderCount, 'folder')} (${stats.elapsedMs} ms${stats.cached ? ', cached' : ''})`;
      button.replaceWith(result);
    } catch (err) {
      button.disabled = false;
      button.textContent = 'size?';
      this.#showStatus(err.message, true);
    }
  }

  async #upload(files) {
    if (files.length === 0) return;
    const path = this.#state.path;
    const total = files.reduce((sum, file) => sum + file.size, 0);
    const label = `Upload of ${plural(files.length, 'file')} (${formatBytes(total)})`;
    const onProgress = fraction => this.#showStatus(`Uploading ${plural(files.length, 'file')}… ${Math.round(fraction * 100)}%`);

    await this.#mutate(label, async () => {
      try {
        return await api.upload(path, files, { onProgress });
      } catch (err) {
        // 409 = a file with that name exists. Ask, then retry the whole batch with overwrite on.
        if (err.status === 409 && confirm(`${err.message}\nOverwrite existing files?`)) {
          return api.upload(path, files, { overwrite: true, onProgress });
        }
        throw err;
      }
    });
  }

  /** Run a change on the server, report the outcome, then reload the current view. */
  async #mutate(label, operation) {
    this.#showStatus(`${label}…`);
    try {
      const result = await operation();
      const failed = result?.failed ?? [];
      if (failed.length > 0) {
        const details = failed.slice(0, 3).map(f => `${f.path}: ${f.error}`).join('; ');
        this.#showStatus(`${label}: ${failed.length} failed — ${details}${failed.length > 3 ? '; …' : ''}`, true);
      } else {
        this.#showStatus(`${label} done.`);
      }
    } catch (err) {
      this.#showStatus(`${label} failed: ${err.message}`, true);
    }
    await this.#load();
  }
}
