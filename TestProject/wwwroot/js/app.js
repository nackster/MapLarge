// The file browser component: connects the URL (router), the server (api) and the HTML (view).
//
// Flow:  user action -> router.go(...) changes the URL -> #onRoute(state) -> #load() fetches JSON
//        -> #render() writes HTML.   Changes (upload, delete, ...) go through #mutate(), then #load().

import * as api from './api.js';
import { Router } from './router.js';
import * as view from './view.js';
import { debounce, formatBytes, parentPath, plural } from './format.js';

const PAGE_SIZE = 200;
const SEARCH_DELAY_MS = 300;

export class FileBrowser {
  #router = new Router();
  #el;              // DOM elements, looked up once
  #state = null;    // what the URL says to show
  #lastGood = null; // the last state that loaded, to return to if the next one fails
  #request = null;  // AbortController of the latest list/search request

  constructor(root) {
    const $ = name => root.querySelector(`#fb-${name}`);
    this.#el = {
      open: $('open'), dialog: $('dialog'), close: $('close'),
      crumbs: $('crumbs'), toolbar: $('toolbar'), search: $('search'), fileInput: $('file-input'),
      summary: $('summary'), table: $('table'), pager: $('pager'), status: $('status'),
    };
    this.#bindEvents();
    this.#router.onChange(state => this.#onRoute(state));
    this.#onRoute(this.#router.current); // honour a deep link on first page load
  }

  // ---- Events --------------------------------------------------------------------------------

  #bindEvents() {
    const { open, dialog, close, search, fileInput, table } = this.#el;

    open.addEventListener('click', () => this.#router.go({}));
    close.addEventListener('click', () => dialog.close());
    // Fires for the close button AND the Escape key: drop the route so the URL matches the UI.
    // It can arrive late, so check that the dialog has not been reopened (e.g. with Back) meanwhile.
    dialog.addEventListener('close', () => { if (!dialog.open && this.#router.current) this.#router.clear(); });

    // One listener for every button, including table rows that do not exist yet (event delegation).
    dialog.addEventListener('click', e => {
      const button = e.target.closest('button[data-action]');
      if (button) this.#onAction(button);
    });

    table.addEventListener('change', e => {
      if (e.target.name === 'select-all') {
        for (const box of table.querySelectorAll('input[name="select"]')) box.checked = e.target.checked;
      }
      this.#updateToolbar();
    });

    // Search as you type. The first keystroke pushes a history entry (Back returns to the folder);
    // later ones replace it.
    search.addEventListener('input', debounce(() => {
      const q = search.value.trim();
      if (!dialog.open || q === this.#state.q) return; // closed while waiting, or nothing changed
      this.#router.go({ q, page: 1 }, { replace: Boolean(this.#state.q) });
    }, SEARCH_DELAY_MS));

    fileInput.addEventListener('change', () => {
      this.#upload([...fileInput.files]);
      fileInput.value = ''; // allow picking the same file again
    });

    // Drag-and-drop upload anywhere on the dialog.
    const highlight = on => dialog.classList.toggle('dropping', on);
    dialog.addEventListener('dragover', e => {
      if (!e.dataTransfer?.types.includes('Files')) return;
      e.preventDefault(); // required to allow a drop
      highlight(true);
    });
    dialog.addEventListener('dragleave', e => { if (!dialog.contains(e.relatedTarget)) highlight(false); });
    dialog.addEventListener('drop', e => {
      e.preventDefault();
      highlight(false);
      this.#upload([...e.dataTransfer.files]);
    });
  }

  // ---- Showing a view ------------------------------------------------------------------------

  #onRoute(state) {
    const { dialog, search } = this.#el;
    if (!state) {
      this.#request?.abort();
      return dialog.close(); // does nothing if already closed
    }
    if (!dialog.open) dialog.showModal();

    // Keep the search box in step with the URL (but let the user type a trailing space).
    if (search.value.trim() !== state.q) search.value = state.q;

    this.#showStatus(''); // messages belong to the view they were shown in
    this.#state = state;
    this.#load();
  }

  /** Fetch the folder (or search results) for the current state and render it. */
  async #load() {
    // Only the latest request matters: cancel the previous one. For searches this also stops the
    // server-side disk scan, because the server watches the request's cancellation token.
    this.#request?.abort();
    const { signal } = this.#request = new AbortController();
    const { path, q, sort, desc, page } = this.#state;
    this.#el.dialog.setAttribute('aria-busy', 'true');

    try {
      const data = q
        ? await api.search({ path, q, sort, desc }, signal)
        : await api.browse({ path, sort, desc, skip: (page - 1) * PAGE_SIZE, take: PAGE_SIZE }, signal);

      // A page number past the end (e.g. after deleting items): jump to the last real page.
      if (!q && page > 1 && data.entries.length === 0) {
        this.#router.go({ page: Math.max(1, Math.ceil(data.total / PAGE_SIZE)) }, { replace: true });
      } else {
        this.#render(data);
        this.#lastGood = this.#state;
      }
    } catch (err) {
      if (signal.aborted) return; // replaced by a newer request: not an error
      const failed = this.#state;
      const previous = this.#lastGood;
      this.#lastGood = null; // if going back fails too, stop there instead of looping
      if (previous) this.#router.go(previous, { replace: true }); // stay where the user was
      if (this.#state === failed) this.#render(null); // nowhere to go back to: show an empty view
      this.#showStatus(err.message, true);
    } finally {
      if (!signal.aborted) this.#el.dialog.removeAttribute('aria-busy');
    }
  }

  /** Draw the current view. No data = loading failed: only the breadcrumbs stay. */
  #render(data) {
    const { crumbs, summary, table, pager } = this.#el;
    const state = this.#state;
    const isSearch = Boolean(state.q);

    crumbs.innerHTML = view.breadcrumbs(state);
    summary.innerHTML = data ? view.summary(data, isSearch) : '';
    table.innerHTML = data ? view.table(data.entries, state, isSearch) : '';
    pager.innerHTML = data && !isSearch ? view.pager(data, state, PAGE_SIZE) : '';
    this.#updateToolbar();
    this.#fillFolderSizes();
  }

  /**
   * A folder's size needs a scan of everything inside it, so the list is shown first and the sizes follow.
   * One at a time, so one user never runs many scans at once. Leaving the view stops the rest.
   */
  async #fillFolderSizes() {
    const { signal } = this.#request;
    for (const cell of this.#el.table.querySelectorAll('[data-size-of]')) {
      try {
        const stats = await api.folderStats(cell.dataset.sizeOf, signal);
        const more = stats.timedOut ? 'more than ' : ''; // too big to count in time
        cell.textContent = more + formatBytes(stats.totalSize);
        cell.title = `${more}${plural(stats.fileCount, 'file')}, ${plural(stats.folderCount, 'folder')} inside`;
      } catch (err) {
        if (signal.aborted) return;
        cell.textContent = '—';
        cell.title = err.message;
      }
    }
  }

  /** Paths of the ticked rows. The checkboxes themselves are the only record of the selection. */
  get #selected() {
    return [...this.#el.table.querySelectorAll('input[name="select"]:checked')].map(box => box.value);
  }

  #updateToolbar() {
    const { toolbar } = this.#el;
    const nothingSelected = this.#selected.length === 0;
    for (const button of toolbar.querySelectorAll('[data-needs-selection]')) button.disabled = nothingSelected;
    toolbar.querySelector('[data-action="up"]').disabled = !this.#state.path;
  }

  #showStatus(message, isError = false) {
    this.#el.status.textContent = message;
    this.#el.status.classList.toggle('error', isError);
  }

  // ---- User actions --------------------------------------------------------------------------

  /** Every button lands here. Row buttons carry their own path; toolbar buttons use the ticked rows. */
  #onAction(button) {
    const { action, path } = button.dataset;
    const paths = path ? [path] : this.#selected;
    const folder = this.#state.path;

    switch (action) {
      case 'up':      return this.#router.go({ path: parentPath(folder), q: '', page: 1 });
      case 'refresh': return this.#onRoute(this.#state);
      case 'upload':  return this.#el.fileInput.click();

      case 'mkdir': {
        const name = prompt('New folder name:')?.trim();
        if (name) this.#mutate('Create folder', () => api.createFolder(folder, name));
        return;
      }
      case 'rename': {
        const current = path.split('/').pop();
        const name = prompt('Rename to:', current)?.trim();
        if (name && name !== current) this.#mutate('Rename', () => api.rename(path, name));
        return;
      }
      case 'copy':
      case 'move': {
        const verb = action === 'copy' ? 'Copy' : 'Move';
        const answer = prompt(
          `${verb} ${plural(paths.length, 'item')} to which folder?\n(path from Home, e.g. "docs/archive"; empty = Home)`,
          folder);
        if (answer === null) return; // cancelled ("" is a real answer: Home)
        const destination = answer.trim().replace(/^\/+|\/+$/g, '');
        return this.#mutate(verb, () => api[action](paths, destination));
      }
      case 'delete': {
        const what = paths.length === 1 ? `"${paths[0]}"` : plural(paths.length, 'item');
        if (confirm(`Delete ${what}? Folders are deleted with everything inside. This cannot be undone.`)) {
          this.#mutate('Delete', () => api.remove(paths));
        }
      }
    }
  }

  /** Send the files one by one, then ask once about the ones that already exist. */
  #upload(files) {
    if (files.length === 0) return;
    const { path } = this.#state;
    const size = formatBytes(files.reduce((sum, file) => sum + file.size, 0));

    const sendAll = async (batch, overwrite) => {
      const failed = [];
      for (const file of batch) {
        const onProgress = fraction => this.#showStatus(`Uploading ${file.name}… ${Math.round(fraction * 100)}%`);
        try {
          await api.upload(path, file, { overwrite, onProgress });
        } catch (err) {
          failed.push({ file, path: file.name, error: err.message, exists: err.status === 409 });
        }
      }
      return failed;
    };

    this.#mutate(`Upload of ${plural(files.length, 'file')} (${size})`, async () => {
      const failed = await sendAll(files, false);
      const existing = failed.filter(f => f.exists);
      const names = existing.slice(0, 5).map(f => `"${f.path}"`).join(', ');
      const others = existing.length > 5 ? ` and ${existing.length - 5} more` : '';
      if (existing.length === 0 || !confirm(`Overwrite ${names}${others}?`)) return { failed };

      const stillFailed = await sendAll(existing.map(f => f.file), true);
      return { failed: [...failed.filter(f => !f.exists), ...stillFailed] };
    });
  }

  /** Run a change on the server, report the outcome, then reload the current view. */
  async #mutate(label, operation) {
    this.#request.abort(); // stop scanning folders that are about to change; the view is reloaded below
    this.#showStatus(`${label}…`);
    try {
      const { failed = [] } = await operation(); // batch actions list the items that failed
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
