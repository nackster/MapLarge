// Deep linking: the URL hash is the single source of truth for what the UI shows.
//
//   #/docs/2024%20reports?q=budget&sort=size&desc=1&page=2
//    └──── folder ──────┘ └──────── view options ────────┘
//
// No hash        -> dialog closed.
// Any hash       -> dialog open, showing that state.
// Every UI action changes the URL; the hashchange event then drives the re-render. So back/forward,
// refresh, bookmarks and shared links all "just work", and links can be plain <a href="#/...">.

export const SORT_FIELDS = new Set(['name', 'type', 'size', 'modified']);

export const DEFAULT_STATE = Object.freeze({ path: '', q: '', sort: 'name', desc: false, page: 1 });

function decodeSegment(segment) {
  try { return decodeURIComponent(segment); } catch { return segment; } // tolerate hand-edited URLs
}

/** "#/a/b?q=x" -> { path: 'a/b', q: 'x', ... }, or null when there is no route (dialog closed). */
export function parseHash(hash) {
  const raw = hash.startsWith('#') ? hash.slice(1) : hash;
  if (!raw) return null;

  const queryStart = raw.indexOf('?');
  const pathPart = queryStart < 0 ? raw : raw.slice(0, queryStart);
  const params = new URLSearchParams(queryStart < 0 ? '' : raw.slice(queryStart + 1));
  const sort = params.get('sort');

  return {
    path: pathPart.split('/').filter(Boolean).map(decodeSegment).join('/'),
    q: params.get('q') ?? '',
    sort: SORT_FIELDS.has(sort) ? sort : DEFAULT_STATE.sort,
    desc: params.get('desc') === '1',
    page: Math.max(1, Number.parseInt(params.get('page'), 10) || 1),
  };
}

/** Inverse of parseHash. Default values are left out so URLs stay short and canonical. */
export function toHash(state) {
  const s = { ...DEFAULT_STATE, ...state };
  const path = s.path ? s.path.split('/').map(encodeURIComponent).join('/') : '';

  const params = new URLSearchParams();
  if (s.q) params.set('q', s.q);
  if (s.sort !== DEFAULT_STATE.sort) params.set('sort', s.sort);
  if (s.desc) params.set('desc', '1');
  if (s.page > 1) params.set('page', String(s.page));

  const query = params.toString();
  return `#/${path}${query ? `?${query}` : ''}`;
}

export class Router {
  #listeners = [];

  constructor() {
    window.addEventListener('hashchange', () => this.#emit());
  }

  /** Current state from the address bar, or null if no route. */
  get current() {
    return parseHash(location.hash);
  }

  onChange(listener) {
    this.#listeners.push(listener);
  }

  /**
   * Merge `changes` into the current state and navigate.
   * replace=true rewrites the current history entry (used while typing a search, so Back doesn't step
   * through every keystroke).
   */
  go(changes, { replace = false } = {}) {
    const next = toHash({ ...(this.current ?? DEFAULT_STATE), ...changes });
    if (next === location.hash) return;
    if (replace) {
      history.replaceState(null, '', next); // does not fire hashchange...
      this.#emit();                          // ...so notify listeners ourselves
    } else {
      location.hash = next;                  // fires hashchange -> #emit
    }
  }

  /** Remove the route (dialog closed) while keeping a history entry, so Back reopens it. */
  clear() {
    history.pushState(null, '', location.pathname + location.search);
    this.#emit();
  }

  #emit() {
    const state = this.current;
    for (const listener of this.#listeners) listener(state);
  }
}
