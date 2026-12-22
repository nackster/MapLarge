# Code walkthrough

This document explains how the app works, file by file, and why it is built the way it is.
Read it top to bottom once; after that, use the headings as a map during the code review.

- [1. The big picture](#1-the-big-picture)
- [2. What happens on a request](#2-what-happens-on-a-request)
- [3. Server, file by file](#3-server-file-by-file)
- [4. Client, file by file](#4-client-file-by-file)
- [5. Performance](#performance)
- [6. Security](#6-security)
- [7. Tests](#7-tests)
- [8. Trade-offs and what I would do next](#8-trade-offs-and-what-i-would-do-next)
- [9. Likely interview questions](#9-likely-interview-questions)

---

## 1. The big picture

```
 Browser                                               Server (ASP.NET Core, .NET 10)
 ─────────────────────────────────────────             ─────────────────────────────────────────────
 index.html  (static shell, served as-is)              Program.cs        wiring: config, DI, middleware
   └ js/main.js   creates the component                FilesController   HTTP in/out, nothing else
       └ app.js   controller / glue      ── fetch ──▶     └ FileSystemService   all disk work
           ├ router.js  URL hash ⇄ state  ◀── JSON ──         └ PathResolver    path ⇄ disk path + sandbox
           ├ view.js    state+data → HTML                 ApiExceptionFilter exceptions → HTTP errors
           ├ api.js     fetch/XHR wrapper                 Dtos.cs           JSON shapes
           └ format.js  bytes, dates, escaping
```

Three rules shape everything:

1. **The server only speaks JSON** (and raw file bytes for downloads). It never builds HTML.
2. **The URL is the UI state.** Folder, search text, sort and page live in the hash
   (`#/docs/2024?q=budget&sort=size&desc=1&page=2`). Change the URL → the UI follows.
3. **Every path from the client goes through `PathResolver`** before touching the disk. That class is the
   single place that guarantees nobody escapes the home directory.

Layers on the server are deliberately few: controller (HTTP) → service (logic) → `System.IO` (disk).
No repository layer, no interfaces with a single implementation, no AutoMapper: there is only one
data source (the file system), so those would be boilerplate without benefit.

---

## 2. What happens on a request

### Opening a folder

1. User clicks the folder link `<a href="#/docs">`. It is a real link: no click handler.
2. The browser changes the hash and fires `hashchange`. `Router` parses the hash into
   `{ path: 'docs', q: '', sort: 'name', desc: false, page: 1 }` and calls `FileBrowser.#onRoute`.
3. `#onRoute` opens the dialog if needed and calls `#load()`, which aborts any previous in-flight
   request and calls `api.browse(...)` → `GET api/browse?path=docs&sort=name&skip=0&take=200`.
4. ASP.NET routes it to `FilesController.Browse`, which calls `FileSystemService.Browse`.
5. The service resolves `docs` via `PathResolver.ToFullPath` (rejects `../..` etc.), reads the folder in one
   pass, counts files/folders/bytes, sorts, cuts out the requested page and returns a `DirectoryListing`.
6. MVC serializes it to camelCase JSON; the response-compression middleware gzips/brotlis it.
7. Back in the browser, `#render()` asks `view.js` for HTML strings and assigns them with `innerHTML`.

### An error

`FileSystemService` throws `ApiException.NotFound("Folder 'x' was not found.")`.
`ApiExceptionFilter` catches it and returns `404` with
`{"title":"Not Found","status":404,"detail":"Folder 'x' was not found."}` (`application/problem+json`).
`api.js` turns that into an `ApiError`, and the status line shows the `detail` text.

### Search while typing

Each keystroke restarts a 300 ms debounce timer. When it fires, the router updates `q` in the URL
(first time: new history entry; after that: replace, so Back doesn't replay every letter).
`#load()` aborts the previous `fetch`; the server sees the aborted request through its
`CancellationToken` and stops walking the disk for it.

---

## 3. Server, file by file

All paths below are under `src/MapLarge.FileBrowser/`.

### `MapLarge.FileBrowser.csproj`

Web SDK, `net10.0` (current LTS), nullable reference types on, **warnings are errors**.
The `data\**` excludes stop the default home folder (user uploads) from being compiled, published, or
triggering hot-reload restarts.

### `Program.cs` (composition root)

Top to bottom:

| Lines | What | Why |
|---|---|---|
| `Configure<FileBrowserOptions>(section)` | Binds the `FileBrowser` config section to a typed class. | Standard .NET config: appsettings, env vars (`FileBrowser__HomeDirectory`) and command line all work with no extra code. |
| `ConfigureKestrel(... MaxRequestBodySize)` | Upload size limit from config. | Kestrel's default is ~28 MB. |
| `AddSingleton(PathResolver)` | Built with a factory because its constructor takes a plain string (the home dir). | Keeps `PathResolver` free of DI/config types, which makes it trivial to unit-test. |
| `AddSingleton<FileSystemService>()` | One instance for the whole app. | It holds no per-request state, so a singleton is safe and avoids per-request allocations. |
| `AddMemoryCache()` | In-process cache used for folder sizes. | |
| `AddControllers(... ApiExceptionFilter)` | MVC controllers + global error mapping. | |
| `AddResponseCompression` (Brotli, Gzip, `Fastest`) | Compresses JSON. | A 10,000-entry listing is ~1 MB of JSON → ~100 KB on the wire. `Fastest` keeps CPU low under load. |
| `AddRateLimiter` → concurrency limiter `disk-scan` | At most `ProcessorCount` searches/size scans run at once, 100 queue, then `429`. | Searches are the only expensive calls. Without a cap, a burst could tie up thread-pool threads and slow down everything else. |
| `UseWhen(!/api/download, UseResponseCompression)` | Compression for everything except downloads. | Downloads are often already compressed (zip, jpg) and compression would break HTTP range requests. |
| `UseDefaultFiles` / `UseStaticFiles` | Serves `wwwroot/index.html` for `/`, plus JS/CSS. | The SPA is static files only. |
| `UseRouting` / `UseRateLimiter` / `MapControllers` | Endpoint routing; limiter must run after routing to see the `[EnableRateLimiting]` metadata. | |
| `public partial class Program { }` | Makes `Program` visible to `WebApplicationFactory<Program>` in tests. | |

### `Configuration/FileBrowserOptions.cs`

Plain settings class with defaults. `SectionName = "FileBrowser"` avoids a magic string in two places.

### `Models/Dtos.cs`

`record` types for everything that crosses the wire. Records are immutable, have value equality and a
one-line declaration; `with` expressions are used once (`cached with { Cached = true }`).

- `FileEntry(Name, Path, IsDirectory, Size, Modified)` – `Path` is home-relative with `/`, so the client
  never sees or sends real server paths.
- `DirectoryListing` – one page **plus totals for the whole folder** (`Total`, `FileCount`, `FolderCount`,
  `TotalSize`). That is the "counts and sizes for the current view" requirement.
- `SearchResult` – also has `Truncated`/`TimedOut` so the UI can say "showing first results only".
- `FolderStats` – recursive totals; `Cached` tells the UI whether it came from the cache.
- `OperationResult(Succeeded, Failed)` – batch operations report per item. One locked file does not
  abort deleting 499 others, and the user sees exactly what failed.
- Request records (`CreateFolderRequest`, `RenameRequest`, `TransferRequest`, `DeleteRequest`).
- `SortField` enum – binding is case-insensitive, so `?sort=size` and `?sort=Size` both work.

### `Controllers/FilesController.cs`

Thin on purpose: read the request, call the service, return the result. No try/catch (the filter does
that), no validation logic (the service and `PathResolver` do that).

- `[ApiController]` gives automatic 400s for missing required params (e.g. `q` on search), infers
  `[FromBody]` for the request records and `[FromQuery]` for simple parameters.
- Primary constructor `FilesController(FileSystemService files)` – C# 12 DI-friendly constructor.
- **Browse** – defaults `sort=Name, take=200`.
- **Search / Stats** – take a `CancellationToken` (bound to `HttpContext.RequestAborted`) and use the
  `disk-scan` rate-limit policy.
- **Download** – `PhysicalFile(..., enableRangeProcessing: true)`: the file is streamed from disk in chunks,
  never loaded into memory; range support lets
  browsers resume downloads and seek in videos. Content type from the file extension.
- **Upload** – streams instead of using `IFormFile`:
  - `IFormFile` buffers each file (memory up to 64 KB, then a temp file) *before* your code runs, so
    every byte is written to disk twice.
  - Here `MultipartReader` walks the body section by section, and each file section's stream is copied
    straight into the destination file. A 1 GB upload uses an ~80 KB buffer.
  - `filename*` (RFC 5987) is preferred over `filename` so non-ASCII names survive.
  - `Path.GetFileName` drops any directory part a client might send (`../../x`, `C:\fakepath\x`).
  - `[DisableFormValueModelBinding]` is required, see below.
- **Folder / Rename / Move / Copy / Delete** – JSON bodies. Delete is `POST api/delete` because it takes
  a list, and request bodies on `DELETE` are unreliable through proxies.

### `Services/PathResolver.cs` (security boundary)

- **Constructor**: makes the home dir absolute, creates it if missing, stores `Root` (no trailing
  separator, except for drive roots like `C:\`) and `_rootWithSeparator` (for fast slicing).
- **`ResolveHomeDirectory`**: empty config → `./data`; relative → against the content root;
  `%VARS%` expanded.
- **`ToFullPath(relative)`**:
  1. Normalize `\` → `/`, trim slashes. Empty → `Root`.
  2. Reject rooted input (`C:/x`, `C:x`).
  3. `Path.Combine(Root, rel)` then `Path.GetFullPath` – this collapses `.` and `..`, so the check
     below sees the *real* target.
  4. `IsSameOrDescendant(full, Root)` or 400.
- **`IsSameOrDescendant`**: segment-aware prefix check. A naive `StartsWith` would accept
  `C:\data2` as inside `C:\data`; we also require the next character to be a separator.
  Comparison is case-insensitive on Windows, case-sensitive on Linux.
- **`ToRelativePath`**: slices the root prefix off and converts to `/`.
- **`EnsureNotRoot`**: you can't delete/rename/move the home directory.
- **`ValidateName`**: for names users type (new folder, rename, uploaded file name): no separators,
  no `.`/`..`, no OS-invalid characters.

### `Services/FileSystemService.cs` (all disk work)

**`Browse`**
- Uses `FileSystemEnumerable<FileEntry>` with a *transform* delegate. The OS directory API already
  returns name, size, timestamps and attributes for each entry while listing; the transform turns that
  raw `FileSystemEntry` (a `ref struct`, no heap allocation) directly into our DTO.
  `DirectoryInfo.GetFileSystemInfos()` would allocate a `FileInfo`/`DirectoryInfo` object per entry
  first.
- One pass both collects entries and accumulates counts/size.
- `List.Sort` with `FileEntryComparer` – O(n log n). It has to sort everything because any entry could
  belong on page 1; then `GetRange` cuts the page (no LINQ allocations).
- `skip`/`take` are clamped (`take` ≤ `MaxPageSize`) so a client can't ask for 10 million rows.

**`Search`**
- Recursive `FileSystemEnumerable` with `ShouldIncludePredicate`. The predicate runs on the raw name
  span: `e.FileName.Contains(term, OrdinalIgnoreCase)` or, if the query has `*`/`?`,
  `FileSystemName.MatchesSimpleExpression` (the same wildcard matcher .NET uses internally).
  **No string is created for non-matching files**; the transform (which allocates) only runs for matches.
- Stops early at `MaxSearchResults` (`break` stops the OS enumeration).
- A linked `CancellationTokenSource` combines the client's token and a time budget (`SearchTimeoutSeconds`).
  The predicate checks it per entry, so cancellation is near-instant even mid-scan.
  - Client went away → `OperationCanceledException` propagates → 499, no work wasted.
  - Our time budget fired → caught by `catch ... when (!cancellationToken.IsCancellationRequested)` →
    return partial results with `TimedOut = true`.
- `RecursiveOptions` skip hidden/system entries and **reparse points** (symlinks/junctions): avoids
  infinite loops and links that point outside the home directory. `IgnoreInaccessible` skips folders we
  can't read instead of failing the whole search.

**`GetFolderStats`**
- Same enumerator, but the transform reduces each entry to one `long` (`-1` folder, else size), so there
  are zero allocations per entry.
- **Cache with instant invalidation**: results are cached for `StatsCacheSeconds`. Every cache entry also
  gets a `CancellationChangeToken` from `_cacheGeneration`. Any write through the service calls
  `InvalidateCaches()`, which swaps in a new `CancellationTokenSource` (atomically, `Interlocked.Exchange`)
  and cancels the old one → every cached size expires at once, in O(1), without knowing the keys.
  The generation token is captured *before* the scan, so a change that happens during the scan
  expires the result we are about to store.
  (Changes made to the disk *outside* the app are picked up when the TTL expires.)

**`SaveFileAsync` (upload)**
- Validates the name, checks for conflicts (409 unless `overwrite=true`).
- Writes to a temp file `.<guid>.uploading` in the **same folder**, then `File.Move` into place.
  Same folder = same volume = atomic rename: other users never see a half-written file, and a failed or
  cancelled upload is cleaned up in `catch`.
- `FileOptions.Asynchronous | SequentialScan`, 80 KB buffer (just under the 85 KB large-object-heap limit,
  so the buffer doesn't trigger expensive Gen 2 collections).

**`CreateFolder`, `Rename`** – straightforward; rename allows case-only changes (`a.txt` → `A.txt`) which
Windows would otherwise report as "already exists".

**`Transfer` (move/copy) and `Delete`** go through `RunBatch`:
- Per item: success → add to `Succeeded`; *expected* failure (`ApiException`, `IOException`,
  `UnauthorizedAccessException`, `ArgumentException`) → add to `Failed`. Unexpected exceptions still bubble
  up (they are bugs, not user errors).
- `Distinct` removes duplicate paths; `finally` invalidates caches if anything changed, even if cancelled.
- A folder cannot be moved/copied into itself or a descendant (would recurse forever).
- `CopyDirectory` uses an explicit `Stack` instead of recursion, so a very deep tree can't overflow the
  call stack.

### `Services/FileEntryComparer.cs`

Folders first (regardless of direction) → chosen column → natural name → ordinal path.
The final tie-breaker makes the order **total and deterministic**, which matters for paging: with ties,
an unstable sort could show one entry on two pages and skip another. The `Type` column compares
extensions using span overloads (`Path.GetExtension(ReadOnlySpan<char>)`), so sorting allocates nothing.

### `Services/NaturalStringComparer.cs`

"file2" before "file10". Walks both strings once with two indexes; for digit runs it skips leading zeros,
compares run lengths (more digits = bigger), then compares digits as text. No `int.Parse`, so a
40-digit number can't overflow, and no substrings, so no allocations, important because a sort calls the
comparer n·log₂(n) times (≈ 1.3 million calls for 100k entries).

### `Infrastructure/ApiException.cs`

An exception that carries an HTTP status, with `BadRequest/NotFound/Conflict` factory methods. Lets the
service report "expected" problems without depending on MVC types (`IActionResult`), and keeps
controllers free of `try/catch`.

### `Infrastructure/ApiExceptionFilter.cs`

Global MVC exception filter → RFC 7807 ProblemDetails:

| Exception | Status |
|---|---|
| `ApiException` | its own status |
| `BadHttpRequestException` | its own status (e.g. 413 body too large). Must come before `IOException` because it inherits from it. |
| `OperationCanceledException` | 499 (client closed request) |
| `FileNotFound` / `DirectoryNotFound` | 404 |
| `UnauthorizedAccessException` | 403 |
| `ArgumentException` | 400 |
| other `IOException` | 409 (file in use, already exists, …) |
| anything else | not handled → 500 (it's a bug and should look like one) |

### `Infrastructure/DisableFormValueModelBindingAttribute.cs`

Before an action runs, MVC creates "value providers" for model binding. The form value provider reads the
whole multipart body as soon as the request is a form, even if the action never binds from the form.
That would consume the stream before `MultipartReader` sees it (this was a real bug caught by the
upload integration test: "Unexpected end of Stream"). This resource filter removes the form-based value
providers for the upload action only.

### `Infrastructure/RateLimitPolicies.cs`

The policy name as a constant, shared by `Program.cs` and the `[EnableRateLimiting]` attributes.

### `appsettings.json`, `Properties/launchSettings.json`

Default settings (table in the README) and the `http://localhost:5080` dev profile used by F5 / `dotnet run`.

---

## 4. Client, file by file

All under `src/MapLarge.FileBrowser/wwwroot/`. Plain ES modules: no bundler, no framework, no build step.

### `index.html`

Static shell: an "Open file browser" button and a native `<dialog>` containing empty containers
(`#fb-crumbs`, `#fb-table`, …). `<script type="module">` is deferred automatically, so the DOM exists when
the script runs. The native `<dialog>` gives us a modal, focus trapping, `Escape` to close and a backdrop
for free.

### `js/main.js`

Two lines: import the component, create it. Keeps the component reusable (`new FileBrowser(rootElement)`).

### `js/router.js` (deep linking)

- `parseHash('#/a/b?q=x&sort=size&desc=1&page=2')` → `{ path, q, sort, desc, page }` with validation
  (unknown sort → `name`, bad page → 1, bad `%` escapes tolerated). No hash → `null` → dialog closed.
- `toHash(state)` is the inverse; path segments are `encodeURIComponent`-ed individually (so `/` stays a
  separator but `#`, `?`, `&`, spaces in names are safe); default values are omitted so URLs are short and
  canonical. The round trip is exact.
- `Router.go(changes, { replace })` merges changes into the current state and navigates.
  `replace` uses `history.replaceState`, which doesn't fire `hashchange`, so it notifies listeners itself.
- `Router.clear()` (dialog closed) uses `pushState` without a hash, so **Back reopens the dialog** where
  you were.

Why the hash and not `/browse/docs` paths? The server serves one static file for `/`, needs no fallback
routing, and a deep link can never collide with an API route.

### `js/api.js`

- `request()` – `fetch` wrapper: JSON in/out, throws `ApiError(status, message)` using the ProblemDetails
  `detail` (or the list of validation errors).
- One small function per endpoint. URLs are relative (`api/...`) so the app works under a sub-path too.
- `query()` drops empty/false values (`path=''` means home).
- `upload()` uses `XMLHttpRequest` instead of `fetch` because only XHR exposes **upload progress**
  events (`xhr.upload.onprogress`).
- `downloadUrl()` – downloads are plain `<a href download>` links: the browser streams the file to disk
  itself, with its own progress UI and no JS memory use.

### `js/view.js` (pure rendering)

Functions that take state + data and return HTML strings. No DOM access, no fetching, no globals, easy
to reason about and test (I ran it under Node to check the escaping).

- `breadcrumbs`, `summary`, `table`, `pager`.
- Navigation is **links, not handlers**: folder names, breadcrumbs, column headers (sort) and pager are
  `<a href="#/...">`. Middle-click/"open in new tab"/copy link all work, and there's less JS.
- Column header link toggles direction if the column is already active.
- Folder sizes show a `size?` button (computed on demand, since it's recursive).
- **XSS**: file names are user-controlled (`<img src=x onerror=alert(1)>.txt` is a legal file name), so
  every name/path goes through `escapeHtml` before entering markup, including attributes.
- **Why strings + `innerHTML`?** One assignment per region lets the browser parse and lay out the whole
  table in a single pass, much faster than creating and appending 1,000 rows' worth of nodes one by one.

### `js/app.js` (the component / controller)

`FileBrowser` class with four private fields: `#router`, `#el` (DOM elements), `#state` (what the URL says
to show) and `#request` (the running list/search request, so it can be cancelled).

- **Constructor** – looks up DOM elements once, binds events, subscribes to the router, and renders the
  current URL immediately (that is what makes a pasted deep link open the dialog on page load).
- **`#bindEvents`**
  - Open button → `router.go({})`; close button/`Escape` → dialog `close` event → `router.clear()`.
  - Search box → debounced `router.go({ q })`.
  - **Event delegation**: one `click` listener on the dialog serves every `data-action` button, and one
    `change` listener serves every checkbox. Rows are replaced on every render; delegated listeners never
    need re-attaching.
  - Drag-and-drop anywhere on the dialog → upload.
- **`#onRoute(state)`** – opens/closes the dialog, syncs the search box (but not while the user is typing
  in it), clears stale status, then `#load()`.
- **`#load()`** – aborts the previous request (`AbortController`), fetches browse or search, renders.
  Errors from an aborted request are ignored (a newer one replaced it). A page number past the end (e.g.
  after a delete) redirects to the last page. `aria-busy` dims the table while loading.
- **`#render(data)`** – writes the four regions. `null` means the folder is missing: only the breadcrumbs stay.
- **`#selected`** – reads the ticked checkboxes. There is no second copy of the selection to keep in sync,
  so a re-render clears it automatically.
- **`#onAction(button)`** – one `switch` for every button. Row buttons carry their own path; toolbar buttons
  act on the ticked rows. Simple `prompt`/`confirm` dialogs keep the UI code small.
- **`#upload`** – shows progress; on `409` asks whether to overwrite and retries with `overwrite=true`.
- **`#mutate(label, op)`** – shared wrapper for every change: status message, per-item failure
  report for batch results, then reload the view.

### `js/format.js`

`formatBytes` (1024-based, "1.5 KB"), `formatDate` (one cached `Intl.DateTimeFormat`, since creating
formatters is slow), `parentPath`, `plural`, `escapeHtml`, `debounce`.

### `css/app.css`

Minimal layout: flex column dialog, sticky table header, scrollable table, drop-target outline, error color.

---

## Performance

What was done, and the reason for each:

| Concern | Technique | Where |
|---|---|---|
| Listing big folders | Single OS enumeration pass; transform raw entries directly to DTOs (no `FileInfo` per entry); counts computed in the same pass | `FileSystemService.Browse` |
| Sending big folders | Server-side paging (default 200, max 1000) + Brotli/Gzip compression | `Browse`, `Program.cs` |
| Sorting | O(n log n) `List.Sort`, allocation-free comparers (spans, no substrings, no parsing) | `FileEntryComparer`, `NaturalStringComparer` |
| Searching huge trees | Filter on name spans before allocating; early exit at result limit; time budget with partial results | `Search` |
| Wasted work | Cancellation end to end: browser aborts old request → server `CancellationToken` → enumeration stops | `app.js #load`, `Search`, `GetFolderStats` |
| Fewer requests | 300 ms debounce on search | `app.js` |
| Repeated expensive scans | Folder sizes cached; O(1) invalidation of all entries on any change | `GetFolderStats`, `InvalidateCaches` |
| Bursts of heavy requests | Concurrency limiter (queue, then 429) on search and stats only | `Program.cs` |
| Uploads | Streamed multipart, nothing buffered; 80 KB buffer below LOH threshold; atomic rename | `Upload`, `SaveFileAsync` |
| Downloads | Streamed `PhysicalFile` with range support; not compressed | `Download`, `Program.cs` |
| Rendering | One `innerHTML` per region; event delegation; links instead of handlers | `view.js`, `app.js` |
| Server scalability | Stateless singletons; no session; any number of instances could serve the same folder | `Program.cs` |

Complexity: browse is O(n log n) in the folder size; search is O(entries visited) and bounded by the
result limit and time budget; folder stats is O(entries in subtree), amortized by the cache.

---

## 6. Security

- **Path traversal**: every client path → `PathResolver.ToFullPath` (normalize, reject rooted,
  `GetFullPath`, segment-aware containment check). Unit-tested with `..`, `..\..`, `docs/../../x`,
  drive paths and the `C:\data` vs `C:\data2` prefix trap.
- **Symlinks/junctions** are skipped during recursive scans (no loops, no escaping via links).
- **Names** from users are validated (`ValidateName`); uploaded file names are reduced to the file name.
- **XSS**: all user-controlled text escaped in `view.js`; server returns JSON only.
- **Resource limits**: page size, search result limit, search timeout, upload size, concurrency limit.
- **Not done (would be next for production)**: authentication/authorization (anyone who can reach the
  port can modify files), CSRF protection for the POST endpoints once cookies/auth exist, HTTPS
  redirection, audit logging.

---

## 7. Tests

`tests/MapLarge.FileBrowser.Tests` (xUnit), 59 tests, run on Windows and Linux by GitHub Actions
(`.github/workflows/build.yml`).

- `PathResolverTests` – traversal attacks, absolute paths, prefix trap, round-tripping, name validation.
- `NaturalStringComparerTests` – ordering, overflow-proof digit runs.
- `FileSystemServiceTests` – real temp folders: folders-first, natural sort, size sort, paging totals,
  404/400, recursive + wildcard search, folder matches, result limit, cancellation, stats + cache
  invalidation, upload conflict/overwrite and no leftover temp files, create/rename, copy tree,
  move, per-item batch failures, "can't move into itself", "can't delete home".
- `ApiTests` – the whole app in memory via `WebApplicationFactory<Program>`, pointed at a temp home dir
  through the same config key used in production: static SPA served, JSON shape, case-insensitive sort,
  traversal → `problem+json`, 404, search, missing `q` → 400, upload → download byte-for-byte round trip,
  HTTP range (206), and a create/rename/copy/move/delete scenario.

---

## 8. Trade-offs and what I would do next

| Decision | Why | Alternative / next step |
|---|---|---|
| Sort the whole folder per request | Simple, correct, fast up to ~100k entries | Cache sorted listings keyed by (path, mtime) or a `FileSystemWatcher` |
| Search walks the disk each time | No index to keep in sync; cancellable and bounded | A background index (trie / inverted index) updated by `FileSystemWatcher` for instant search |
| Folder sizes on demand | Recursive scans are expensive | Precompute in the background, show progressively |
| `prompt()`/`confirm()` for input | Minimal UI code; styling wasn't the goal | Small custom form inside the dialog |
| No virtual scrolling | Paging keeps the DOM ≤ 200 rows | Virtualized list if pages were very large |
| Copy is synchronous per file | Simple; runs inside a request | Background job + progress for very large copies |
| Hash routing | Works with a static server, no fallback routes | History API paths with a server fallback to `index.html` |
| No auth | Out of scope for the exercise | Cookie/JWT auth, per-user home directories |

---

## 9. Likely interview questions

**How do you stop someone reading `C:\Windows\win.ini`?**
All client paths are relative; `PathResolver.ToFullPath` rejects rooted paths, normalizes `..` with
`GetFullPath`, and then checks the result is the home dir or *inside* it (segment-aware, so `data2`
doesn't pass for `data`). Symlinks are skipped in recursive scans.

**Why `FileSystemEnumerable` instead of `Directory.GetFiles` / `DirectoryInfo`?**
It lets me filter and project on the raw OS entry (a `ref struct`) before anything is allocated. For search
that means non-matching files cost no allocations at all; for listings, no `FileInfo` object per entry.

**What happens if a user searches the whole disk?**
The scan is bounded three ways: result limit (early `break`), time budget (partial results flagged
`TimedOut`), and the client's cancellation (typing again aborts it). The concurrency limiter caps how many
run at once.

**Why is upload not using `IFormFile`?**
`IFormFile` buffers the file before the action runs (writes it twice). Streaming with `MultipartReader`
writes once and keeps memory flat. The catch: MVC's form value provider would read the body first, hence
`[DisableFormValueModelBinding]`.

**Why write uploads to a temp file first?**
Atomic replace: readers never see a partial file, and cancelled uploads leave nothing behind.

**How is UI state kept in the URL?**
`router.js`: the hash encodes folder, search, sort, direction and page. Every action changes the URL; the
`hashchange` event triggers the render. Back/forward, refresh and shared links restore exactly the same view.

**Why are there so few event listeners?**
Event delegation: one listener on the table handles every row's buttons and checkboxes, so re-rendering
rows never requires re-binding.

**How would you scale this to many servers?**
The app is stateless; put several instances behind a load balancer pointing at shared storage. The only
per-instance state is the folder-size cache, which is safe to have per instance (it's a short-TTL hint);
for cross-instance invalidation use a distributed cache or pub/sub.

**What's the complexity of the natural sort comparer?**
O(len) per comparison, no allocations; the sort is O(n log n) comparisons.
