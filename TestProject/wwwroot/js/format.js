// Small, dependency-free helpers shared by the view and the controller.

const UNITS = ['B', 'KB', 'MB', 'GB', 'TB', 'PB'];

/** 1536 -> "1.5 KB". Uses 1024 steps like file managers do. */
export function formatBytes(bytes) {
  if (!bytes) return '0 B';
  const unit = Math.min(Math.floor(Math.log(bytes) / Math.log(1024)), UNITS.length - 1);
  const value = bytes / 1024 ** unit;
  return `${unit === 0 || value >= 100 ? Math.round(value) : value.toFixed(1)} ${UNITS[unit]}`;
}

// Creating an Intl formatter is expensive; reuse one for every row.
const dateFormat = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' });

/** ISO-8601 UTC string from the API -> local date/time text. */
export const formatDate = iso => dateFormat.format(new Date(iso));

/** "1 file" / "3 files", with thousands separators. */
export const plural = (count, word) => `${count.toLocaleString()} ${word}${count === 1 ? '' : 's'}`;

/** "docs/2024/a.txt" -> "docs/2024"; a top-level item -> "" (Home). */
export const parentPath = path => path.slice(0, Math.max(0, path.lastIndexOf('/')));

const HTML_ESCAPES = { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' };

/**
 * Escape text before putting it in HTML. File names are user-controlled ("<img onerror=...>.txt" is a
 * legal name), so every name/path that goes into markup passes through here to prevent XSS.
 */
export const escapeHtml = value => String(value).replace(/[&<>"']/g, ch => HTML_ESCAPES[ch]);

/** Run fn only after `ms` of quiet: one request after the user stops typing, not one per key. */
export function debounce(fn, ms) {
  let timer;
  return (...args) => {
    clearTimeout(timer);
    timer = setTimeout(() => fn(...args), ms);
  };
}
