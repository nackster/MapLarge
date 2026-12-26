// Thin client for the C# Web API. Every function returns a Promise of parsed JSON or throws ApiError.
// URLs are relative ("api/...") so the app also works when hosted under a sub-path.

const READ_TIMEOUT_MS = 30_000;

export class ApiError extends Error {
  constructor(status, message) {
    super(message);
    this.name = 'ApiError';
    this.status = status;
  }
}

/** Build a query string, leaving out empty values so URLs stay short ("" path = home). */
function query(params) {
  const search = new URLSearchParams();
  for (const [key, value] of Object.entries(params)) {
    if (value !== undefined && value !== null && value !== '' && value !== false) search.set(key, value);
  }
  return search.toString();
}

/** Turn a failed response (ProblemDetails JSON or plain text) into a readable message. */
function errorMessage(status, body, fallback) {
  if (body && typeof body === 'object') {
    if (body.errors) return Object.values(body.errors).flat().join(' '); // model validation errors
    return body.detail || body.title || fallback;
  }
  return status === 429 ? 'The server is busy, please try again.' : fallback;
}

async function request(url, { method = 'GET', body, signal } = {}) {
  // Reads give up after a while, so a stuck server never leaves the page waiting. Changes (copying a big
  // folder, say) may rightly take longer.
  const timeout = method === 'GET' ? AbortSignal.timeout(READ_TIMEOUT_MS) : null;
  const init = {
    method,
    headers: { Accept: 'application/json' },
    signal: AbortSignal.any([signal, timeout].filter(Boolean)),
  };
  if (body !== undefined) {
    init.body = JSON.stringify(body);
    init.headers['Content-Type'] = 'application/json';
  }

  const response = await fetch(url, init).catch(err => {
    if (signal?.aborted) throw err; // cancelled by us, not a problem
    throw new ApiError(0, timeout?.aborted
      ? 'The server is taking too long. Click Refresh to try again.'
      : 'Cannot reach the server. Check that it is running, then click Refresh.');
  });
  const isJson = response.headers.get('Content-Type')?.includes('json');
  const data = isJson ? await response.json() : null;
  if (!response.ok) throw new ApiError(response.status, errorMessage(response.status, data, response.statusText));
  return data;
}

// ---- Reading ---------------------------------------------------------------------------------

export const browse = ({ path, sort, desc, skip, take }, signal) =>
  request(`api/browse?${query({ path, sort, desc, skip, take })}`, { signal });

export const search = ({ path, q, sort, desc }, signal) =>
  request(`api/search?${query({ path, q, sort, desc })}`, { signal });

export const folderStats = (path, signal) => request(`api/stats?${query({ path })}`, { signal });

/** Plain link target: the browser downloads the file itself, streaming straight to disk. */
export const downloadUrl = path => `api/download?${query({ path })}`;

// ---- Changing --------------------------------------------------------------------------------

export const createFolder = (path, name) => request('api/folder', { method: 'POST', body: { path, name } });
export const rename = (path, newName) => request('api/rename', { method: 'POST', body: { path, newName } });
export const move = (sources, destination) => request('api/move', { method: 'POST', body: { sources, destination } });
export const copy = (sources, destination) => request('api/copy', { method: 'POST', body: { sources, destination } });
export const remove = paths => request('api/delete', { method: 'POST', body: { paths } });

/**
 * Upload one file as multipart/form-data. Uses XMLHttpRequest instead of fetch because only XHR reports
 * upload progress. onProgress receives a fraction 0..1.
 */
export function upload(path, file, { overwrite = false, onProgress } = {}) {
  return new Promise((resolve, reject) => {
    const form = new FormData();
    form.append('files', file, file.name);

    const xhr = new XMLHttpRequest();
    xhr.open('POST', `api/upload?${query({ path, overwrite })}`);
    xhr.responseType = 'json';
    xhr.upload.onprogress = e => { if (e.lengthComputable) onProgress?.(e.loaded / e.total); };
    xhr.onload = () => xhr.status >= 200 && xhr.status < 300
      ? resolve(xhr.response)
      : reject(new ApiError(xhr.status, errorMessage(xhr.status, xhr.response, xhr.statusText || 'Upload failed')));
    xhr.onerror = () => reject(new ApiError(0, 'Network error during upload (is the file larger than the server limit?)'));
    xhr.send(form);
  });
}
