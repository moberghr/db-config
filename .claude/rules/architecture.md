---
paths:
  - "src/core/DbConfig.Core/**"
  - "src/core/DbConfig.EntityFrameworkCore/HostApplicationBuilderExtensions.cs"
  - "src/core/DbConfig.EntityFrameworkCore/DbConfig*Activator.cs"
  - "samples/**/*.cs"
axes:
  decision: structure
  topic: architecture
  scope: project
---

# Architecture — Provider, Reload, Tenancy

Store, schema and audit are in `architecture-store.md` (§2.1, §2.2, §2.5–§2.7, §2.13); HTTP and UI in `architecture-web.md` (§2.8, §2.9, §2.14); encryption in `encryption.md` (§2.12).

## §2.3 — Polling Provider

`DbConfigConfigurationProvider` drives the polling loop:

1. First `Load()`: fetch every (scope × tenant) entry with `GetAllScopedForAllTenantsAsync`,
   build the dictionaries, then start the timer. It runs synchronously inside `AddDbConfig`;
   a failure surfaces as `InvalidOperationException` (AGENTS.md §0.2).
2. Each tick: call `GetLatestModifiedUtcScopedAcrossAllTenantsAsync`. Only if the watermark
   advanced, reload and `OnReload()` (fires `IChangeToken`, so `IOptionsMonitor` callbacks run).
3. Failure during reload: log a warning; keep previous values; retry on next tick. Never throw
   from the timer callback.

**The warning is not visible in real hosts today:** `AddDbConfig` builds the source with
`NullLoggerFactory.Instance` (`HostApplicationBuilderExtensions.cs`). A provider that stops
reloading is silent, so do not rely on logs to rule that out.

`TimeProvider` is a constructor argument so tests can advance time without wall-clock delays:
they build `DbConfigConfigurationSource` directly. Registering a fake `TimeProvider` in host DI
does not change the polling clock.

## §2.4 — `IDbConfigReloadSignal`

`IDbConfigReloadSignal.Trigger()` asks the provider to reload now instead of at the next tick.
`PUT`, `DELETE` and `POST /reload` call it.

**`Trigger()` is a forced reload.** Unlike a timer tick it skips the watermark check, because a
delete never advances `MAX(ModifiedUtc)`. Do not add the check back. It reaches only the
process that handled the call (§8.6).

The concrete implementation is the provider itself, handed out by a DI factory that throws if
the configuration source was never built. Resolve it in a request handler or background
service, not while registering services.

## §2.10 — Single-Scope Constraint

The package supports exactly one `AddDbConfig` call per host. Calling it twice on the same
`IServiceCollection` throws immediately. This constraint exists because
`IDbConfigReloadSignal` resolution walks the registered marker to reach the first (and only)
provider instance.

Multi-scope support (multiple `(Scope, Environment)` pairs from different DB connections in
a single host) is not supported. Track it separately if required.

## §2.11 — Scope Merging and Precedence

When `DbConfigOptions.IncludeScopes` is non-empty, the polling provider reads from multiple
Scopes in one query and merges entries with explicit precedence.

**Scope ordering:** `[..IncludeScopes, Scope]` — own Scope always last (wins ties).

**Server contract:** the scoped reader methods (`GetAllScopedAsync`,
`GetAllScopedForAllTenantsAsync`) return entries ordered by their Scope's position in the input
list. The polling provider iterates that sequence and applies last-writer-wins to its
dictionaries. The store does NOT merge.

**Watermark:** `GetLatestModifiedUtcScopedAcrossAllTenantsAsync(scopes, env, ct)` issues
`MAX(ModifiedUtc)` over the IN set. A change in any included scope advances the watermark.

**Authorization:** `MapDbConfigHttp(scopeFilter: "X")` enforces `path.scope == X` at the
group level. Use multiple groups with different filters + policies for app-team vs
platform-team auth separation. The `/reload` endpoint has no scope route value and is
always allowed (any group's reload affects only that host's in-process configuration).

## §2.15 — Multi-Tenant Architecture

v0.9.0 adds tenant-aware reads to the existing `IConfigStore` and `IConfiguration` pipeline. The design is deliberately thin: one consumer-implemented interface, no custom options API.

### The single abstraction: `ITenantResolver`

```
ITenantResolver.Resolve()
  ↓ (consumer-implemented; called on every IConfiguration[key] read)
DbConfigConfigurationProvider.TryGet
  ↓ (if resolver returns non-empty tenantId: check _tenantData[tenantId][key])
  ↓ (if not found or tenantId is empty: check global Data[key])
IConfiguration / IOptionsSnapshot<T>
  ↓ (standard ASP.NET Core pipeline; no custom options type needed)
Application code
```

**`ITenantResolver`** is a consumer-implemented interface with one method: `string? Resolve()`. The consumer reads tenant identity from whatever source fits their auth model — JWT claim, request header, route value, subdomain. db-config does not ship a resolver. Registered via `b.AddTenantResolver<TResolver>()` inside `AddDbConfig`; resolved as a singleton from host DI. If no resolver is registered, `NullTenantResolver.Instance` (returns null — global-only) is used. The resolver is also not consulted until host start (an activator hands the provider the service provider), so earlier reads are global-only.

**`DbConfigConfigurationProvider.TryGet`** is tenant-aware. On every `IConfiguration[key]` read it:
1. Resolves `ITenantResolver` from host DI (cached after first call post-build).
2. Calls `Resolve()`. If null or empty, skips to step 4.
3. Looks up `_tenantData[tenantId][key]`. If found, returns it (decrypted if secret).
4. Falls back to the global (`TenantId = ""`) entry in the base `Data` dictionary.
5. Returns false if neither exists.

**`IOptionsSnapshot<T>`** is scoped per request. Its factory calls `IConfiguration.Bind(section, options)` once per scope, which drives `TryGet` calls. Because the resolver returns the current tenant at bind time, `IOptionsSnapshot<T>.Value` automatically reflects the current request's tenant. No custom options interface needed.

### Memory model

All tenants' entries are loaded eagerly at startup and on each reload via `GetAllScopedForAllTenantsAsync`. Two per-tenant structures are rebuilt each time:
- `_tenantData` (provider) — `tenantId → (key → rawValue)`
- `_isSecretByTenantKey` (`SecretDecryptionView`) — `tenantId → (key → isSecret)`

The base `Data` dictionary (used by the standard `ConfigurationProvider.TryGet` path) holds ONLY global (`TenantId = ""`) entries. This is a read-path shortcut — global-only consumers that registered no resolver hit the fast path without touching `_tenantData`.

Memory ceiling: ~10K tenants × 100 keys (~200 MB). Lazy per-tenant loading is not implemented.

### Defense-in-depth note

The OLD design (B52–B61) kept tenant data completely out of `IConfiguration` — the defense was "a bug in TenantAwareOptions cannot leak across tenants because IConfiguration never sees tenant entries."

The NEW design (B62+) exposes tenant data through `IConfiguration[key]` reads — `TryGet` selects the tenant-specific entry. The defense is now: **`ITenantResolver` IS the tenant context**. There is no cross-tenant leakage unless the resolver returns the wrong tenant id. The resolver is consumer-written, consumer-tested, and consumer-audited. A buggy resolver is the primary security risk; document this explicitly.

### IOptions&lt;T&gt; caveat

`IOptions<T>` is singleton-cached. Its factory runs once at first access, typically at app startup when no request scope exists. The resolver returns null. The bound `T` has global values and never changes. Consumers MUST use `IOptionsSnapshot<T>` for tenant-aware types. `IOptionsMonitor<T>` is cached too, and it is worse: its first bind can happen inside one tenant's request, and that tenant's values are then served to every caller. Do not use it for tenant-aware types. See also `project-specific.md` §8.14.

## §2.16 — Resolution Order

Every `IConfiguration[key]` read walks four scoping dimensions. Two are decided at host startup and frozen; two are decided per read.

| Dimension | DB filter | Composable? | Decided at |
|---|---|---|---|
| Environment | hard scalar `WHERE Environment = @env` | No | Startup (`DbConfigOptions.Environment`) |
| Scope | hard `WHERE Scope IN (own + IncludeScopes)` | Yes via `IncludeScopes` | Startup (`DbConfigOptions.Scope` + `IncludeScopes`) |
| TenantId | not in DB query — all tenants loaded into memory | Per-read | `ITenantResolver.Resolve()` on every `TryGet` |
| Key | dictionary lookup | n/a | The `IConfiguration[key]` argument |

**Load-time vs read-time split.** The polling provider issues ONE query per reload tick that fetches every row for this host's `(Scope ∪ IncludeScopes, Environment)` slice, across ALL tenants. The result is split into `Data` (global, `TenantId = ""`) and `_tenantData[tenantId][key]`. Reads then do pure in-memory dictionary lookups.

**Precedence walk** (pseudocode, called from `DbConfigConfigurationProvider.TryGet`):

```
tenantId = resolver?.Resolve()
if !string.IsNullOrEmpty(tenantId):
    if _tenantData[tenantId][key] from row where Scope == Options.Scope → return        # 1
    if _tenantData[tenantId][key] from row where Scope ∈ IncludeScopes    → return        # 2
if Data[key] from row where Scope == Options.Scope                      → return        # 3
if Data[key] from row where Scope ∈ IncludeScopes                         → return        # 4
return not-found
```

Steps 2 and 4 resolve in-memory at load time: the load walks scopes lowest-precedence-first, and later writes to the same key in the same tenant bag overwrite earlier ones. So by the time `TryGet` runs, the bag already holds the winning value for that bucket.

**Composition rule.** The tenant axis dominates the scope axis. A tenant-specific entry beats any global entry, regardless of whether the tenant entry came from the own Scope or an IncludeScope. Within a single bag, Scope beats IncludeScopes (matches §2.11).

**Sharp edges** (terse — long-form at `website/docs/configuration/resolution-order.md`):

- `IConfiguration.AsEnumerable()` / `GetChildren()` enumerate the keys in `Data`, so only global keys (their values still resolve through `TryGet`). Defense-in-depth.
- `IConfiguration.Bind` uses `GetChildKeys`, which today returns global keys only. Tenant-only keys are invisible to `Bind` unless a global skeleton exists. Recommend a global placeholder for every tenant-overridable key.
- Resolver exceptions propagate out of `TryGet`. Resolvers must be exception-safe.
- Tenant ids are case-sensitive (project-specific.md §8.14).
- Empty string from `Resolve()` is treated as null (no tenant context, global-only).
- `IOptions<T>` is singleton-cached and never sees a tenant; use `IOptionsSnapshot<T>` for any tenant-aware type (§2.15, `project-specific.md` §8.14).
- `IsSecret` post-hoc flag flip is undefined behavior (§2.12).
