// Pure rendering: state + API data in, HTML string out. No DOM access, no fetching, no side effects,
// which keeps this file easy to reason about (and to unit test).
//
// Why HTML strings? One innerHTML assignment per region lets the browser parse and lay out the whole
// table in a single pass, which is faster than appending 1000 rows one DOM node at a time.
// Every user-controlled value goes through escapeHtml (h) first.

import { toHash } from './router.js';
import { downloadUrl } from './api.js';
import { escapeHtml as h, formatBytes, formatDate, plural } from './format.js';

const COLUMNS = [
  { key: 'name', label: 'Name' },
  { key: 'type', label: 'Type' },
  { key: 'size', label: 'Size', className: 'num' },
  { key: 'modified', label: 'Modified' },
];

/** Home / docs / 2024 — each part is a link to that folder. */
export function breadcrumbs(state) {
  const parts = state.path ? state.path.split('/') : [];
  const link = (path, label) =>
    `<a href="${h(toHash({ path, sort: state.sort, desc: state.desc }))}">${h(label)}</a>`;

  const crumbs = [link('', 'Home')];
  parts.forEach((name, i) => crumbs.push(link(parts.slice(0, i + 1).join('/'), name)));
  if (state.q) crumbs.push(`<span>search: “${h(state.q)}”</span>`);
  return crumbs.join(' / ');
}

/** Counts and sizes for the current view (whole folder, or all search matches). */
export function summary(data, isSearch) {
  const counts = `${plural(data.folderCount, 'folder')}, ${plural(data.fileCount, 'file')}, ${formatBytes(data.totalSize)}`;
  if (!isSearch) return `${counts} in this folder`;

  let text = `${counts} matching “${h(data.query)}” (searched in ${data.elapsedMs.toLocaleString()} ms)`;
  if (data.truncated) {
    text += data.timedOut
      ? ' — stopped at the time limit, refine the search to see everything'
      : ' — showing the first results only, refine the search to see everything';
  }
  return text;
}

export function table(entries, state, isSearch) {
  const headers = COLUMNS.map(col => headerCell(col, state)).join('');
  const head = `<thead><tr>
    <th class="sel"><input type="checkbox" name="select-all" aria-label="Select all"></th>
    ${headers}${isSearch ? '<th>Location</th>' : ''}<th>Actions</th>
  </tr></thead>`;

  if (entries.length === 0) {
    const colspan = COLUMNS.length + (isSearch ? 3 : 2);
    const message = isSearch ? 'No matches.' : 'This folder is empty. Drop files here to upload.';
    return `${head}<tbody><tr><td class="empty" colspan="${colspan}">${message}</td></tr></tbody>`;
  }
  return `${head}<tbody>${entries.map(entry => row(entry, state, isSearch)).join('')}</tbody>`;
}

/** Sortable header: a link to the same view sorted by this column (click again to flip direction). */
function headerCell(column, state) {
  const active = state.sort === column.key;
  const href = toHash({ ...state, sort: column.key, desc: active ? !state.desc : false, page: 1 });
  const arrow = active ? (state.desc ? ' ▼' : ' ▲') : '';
  const cls = column.className ? ` class="${column.className}"` : '';
  return `<th${cls}><a href="${h(href)}">${column.label}${arrow}</a></th>`;
}

function row(entry, state, isSearch) {
  const path = h(entry.path);
  const name = entry.isDirectory
    ? `<a href="${h(toHash({ path: entry.path, sort: state.sort, desc: state.desc }))}">📁 ${h(entry.name)}</a>`
    : `<a href="${h(downloadUrl(entry.path))}" download>📄 ${h(entry.name)}</a>`;

  // Folder sizes need a recursive scan, so they are computed on demand only.
  const size = entry.isDirectory
    ? `<button type="button" data-action="size" data-path="${path}" title="Calculate total size of this folder">size?</button>`
    : formatBytes(entry.size);

  const location = isSearch ? `<td>${parentLink(entry.path, state)}</td>` : '';

  return `<tr>
    <td class="sel"><input type="checkbox" name="select" value="${path}" aria-label="Select ${h(entry.name)}"></td>
    <td>${name}</td>
    <td>${h(typeLabel(entry))}</td>
    <td class="num">${size}</td>
    <td>${formatDate(entry.modified)}</td>
    ${location}
    <td class="actions">
      <button type="button" data-action="rename" data-path="${path}">Rename</button>
      <button type="button" data-action="delete" data-path="${path}">Delete</button>
    </td>
  </tr>`;
}

/** In search results: link to the folder that contains the match. */
function parentLink(path, state) {
  const parent = path.includes('/') ? path.slice(0, path.lastIndexOf('/')) : '';
  return `<a href="${h(toHash({ path: parent, sort: state.sort, desc: state.desc }))}">/${h(parent)}</a>`;
}

function typeLabel(entry) {
  if (entry.isDirectory) return 'Folder';
  const dot = entry.name.lastIndexOf('.');
  return dot > 0 ? `${entry.name.slice(dot + 1).toUpperCase()} file` : 'File';
}

/** "‹ Prev   Page 2 of 7 (201–400 of 1,234)   Next ›" — prev/next are plain links. */
export function pager(data, state, pageSize) {
  const pages = Math.max(1, Math.ceil(data.total / pageSize));
  if (pages === 1) return '';

  const link = (page, label) => `<a href="${h(toHash({ ...state, page }))}">${label}</a>`;
  const first = data.skip + 1;
  const last = data.skip + data.entries.length;
  return [
    state.page > 1 ? link(state.page - 1, '‹ Prev') : '<span></span>',
    `<span>Page ${state.page} of ${pages} (${first.toLocaleString()}–${last.toLocaleString()} of ${data.total.toLocaleString()})</span>`,
    state.page < pages ? link(state.page + 1, 'Next ›') : '',
  ].join('');
}
