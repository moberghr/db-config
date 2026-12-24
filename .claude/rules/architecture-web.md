---
paths:
  - "src/core/DbConfig.Http/**"
  - "src/core/DbConfig.Ui/**"
  - "ui/**"
  - "samples/**/*.cs"
---

# Architecture — HTTP API and UI

## §2.8 — Authorization Composition

The packages ship NO `[Authorize]` attributes, NO hard-coded policies, NO authentication
middleware. The host owns identity and policy entirely. This mirrors `security.md` §1.6.
Hosts have three composition shapes.

### Option A (common case, v0.10.0+) — Unified `MapDbConfigAdmin`

```csharp
builder.Services.AddScoped<IDbConfigCredentialValidator, MyValidator>();
app.MapDbConfigAdmin("/admin/dbconfig", opts =>
{
    opts.UseBuiltInLogin<MyValidator>();
});
// → UI at  /admin/dbconfig
// → API at /admin/dbconfig/api
```

One call mounts both surfaces under one prefix. The same cookie filter that gates the UI
also gates the API; the cookie `Path` defaults to the unified prefix so the React app can
call its own backend (`/admin/dbconfig/api/*`) right after sign-in. Returns a
`DbConfigAdminEndpoints(Ui, Api)` record exposing both `RouteGroupBuilder`s for further
composition.

### Option B — Compose with the host's existing pipeline

```csharp
app.MapDbConfigHttp("/api/dbconfig").RequireAuthorization("DbConfigAdmin");
app.MapDbConfigUi("/admin/dbconfig", "/api/dbconfig").RequireAuthorization("DbConfigAdmin");
```

The canonical pattern when the host already has an identity story (OIDC, Windows Auth,
JWT). Both endpoints surface as endpoint metadata so `RequireAuthorization` composes
exactly as it does on any other minimal-API route group. Use this shape when the UI and
HTTP API live at different prefixes (e.g. UI behind a CDN, API on a different subdomain).

### Option C — Built-in UI auth (split prefixes)

When the unified mount doesn't fit but you still want the built-in login form:

```csharp
builder.Services.AddScoped<IDbConfigCredentialValidator, MyValidator>();

app.MapDbConfigUi("/admin/dbconfig", "/api/dbconfig", opts =>
{
    opts.UseBuiltInLogin<MyValidator>();
});

// Share the same cookie filter with the HTTP API at its own prefix:
app.MapDbConfigHttp("/api/dbconfig", http =>
{
    http.Authorization = uiOpts.Authorization;   // uiOpts = the options instance saved in the UI callback
});
```

With split prefixes also set `opts.CookiePath = "/"`: the cookie path defaults to the UI
prefix, so the browser would not send it to `/api/dbconfig`.

Internally `UseBuiltInLogin` :
1. Auto-wires a `CookieAuthorizationFilter` (signed via `IDataProtectionProvider`,
   purpose `Moberg.DbConfig.Ui.Auth`).
   Changing the purpose string signs every user out.
2. Registers `GET /api/auth/status`, `POST /api/auth/login`, `POST /api/auth/logout` inside
   the UI route group. The React app renders the login page.
3. Attaches a `DbConfigUiAuthFilter` endpoint filter: unauthorized browser requests get the
   SPA shell (or `UnauthorizedRedirectUrl` when built-in login is off), other callers get 401.

Alternative shapes on the same `DbConfigUiOptions` surface:
- `opts.Authorization = new MyFilter()` — any `IDbConfigAuthorizationFilter` (e.g.
  the shipped `LocalRequestsOnlyAuthorizationFilter` for dev).
- `opts.UnauthorizedRedirectUrl = "/my-login"` — redirect browser requests to the
  consumer's own login page; combine with an authorization filter that inspects
  the consumer's auth state.
- `opts.CookiePath = "/"` — broaden cookie scope (e.g. when UI and API are siblings
  outside the same prefix). `MapDbConfigAdmin` sets this to its prefix automatically.

**Interface ownership:** `IDbConfigAuthorizationFilter` and `IDbConfigCredentialValidator`
live in `Moberg.DbConfig.Http` (not `Moberg.DbConfig.Ui`). They are auth contracts shared
by the unified mount, the UI built-in login, and any consumer that wants to attach a
filter directly to `MapDbConfigHttp` via the new
`MapDbConfigHttp(prefix, Action<DbConfigHttpOptions>)` overload without taking a UI
dependency.

### What the built-in pieces do not do

- A host that configures no filter and no policy serves the whole API open, secrets included.
- `MapDbConfigUi` authorization protects the UI group only, never a separately mapped API.
- `scopeFilter` compares ordinally against the `{scope}` route value. Endpoints at the group
  root (`GET /`, `GET /audit`) have no route value, so each enforces the filter itself from
  `capturedScopeFilter`. A new endpoint without `{scope}` in its route must do the same.
- The cookie filter does not set `HttpContext.User`, so under built-in login `ModifiedBy` in
  entries and audit rows is null.
- `LocalRequestsOnlyAuthorizationFilter` is for local development only. Never use it as the access
  check of a deployment, least of all behind a reverse proxy.

## §2.9 — UI Embedding Pipeline

```
ui/ (React + Vite + TypeScript + Tailwind + shadcn)
  → npm run build
  → src/core/DbConfig.Ui/dist/   (ui/vite.config.ts outDir; gitignored)
  → embedded as resources by DbConfig.Ui.csproj
  → served by EmbeddedStaticFileMiddleware at runtime
```

- `dotnet build` runs `npm run build` (and `npm install` if `node_modules` is missing), so it
  needs Node.
- The `BuildUI` target hooks the outer multi-target build. A single-framework build
  (`-f net10.0`) skips it and embeds whatever `dist/` already holds.
- Keep `base: './'` in `vite.config.ts`: the middleware rewrites `./` asset paths to the UI
  prefix.
- The API prefix is injected at serve time (`<meta name="db-config-api-prefix">` and
  `window.dbConfig`), so it is never hard-coded into the bundle.
- `npm run dev` proxies `/api` to `http://localhost:5000` and defaults to `/api/dbconfig`, so
  it needs a host that maps the API there; override with `VITE_API_PREFIX`.

## §2.14 — Read Auditing

When `DbConfigOptions.AuditReads = true`, the entry GET and the flat list `GET /` write
**fire-and-forget** audit rows with `Action=Read`. Old/New values are null — the read itself isn't a state
change; the audit captures only WHO accessed WHAT WHEN.

**Why fire-and-forget instead of in-transaction:** read auditing should not double the
read latency. Every GET would otherwise acquire a DB write transaction. The trade is
"slight chance of missing audit rows on process crash" vs "GET latency stays small".
For compliance posture this is documented; consumers needing zero-loss audit reads
must layer their own middleware in front of `MapDbConfigHttp`.

**Recursion guard:** the audit endpoints (`GET /audit` and
`GET /{scope}/{environment}/audit/{**key}`) are excluded from read auditing. Reading the audit
log doesn't itself generate audit entries.

**Known gap:** single-entry read audits are written with `TenantId = ""` even when the request
carried `?tenantId=`.

**Key sentinel:** read audits for the flat list `GET /` use `Key="*"` to indicate
"the entire scope was listed". This is a sentinel value — no real config key may use
literal `*` because of route normalization in the catch-all endpoints.

**Failure mode:** if `IConfigAuditStore.WriteAsync` throws, the failure is caught and
logged at Warning level via `ILogger<TEndpoint>`. The GET response is unaffected. This
is acceptable because the alternative — failing the GET due to a back-end audit
infrastructure problem — would mean a single misconfigured audit store could brick
the entire read path.
