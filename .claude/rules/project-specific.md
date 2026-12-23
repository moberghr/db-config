---
paths:
  - "src/core/DbConfig.Core/**"
  - "src/core/DbConfig.EntityFrameworkCore/**"
  - "src/core/providers/**"
  - "src/core/DbConfig.Http/**"
axes:
  decision: structure
  topic: project
  scope: project
---

# Project-Specific Patterns — Data Model and Scoping

§8.4 and §8.5 are in `testing.md`, §8.9 and §8.12 in `encryption.md`, §8.13 in `ui-demo.md`, §8.7 in `samples/PaymentsApi/CLAUDE.md`, §8.10 and §8.11 in `.claude/references/audit-retention.md`.

## §8.1 — `Scope` + `Environment` Scoping

Every entry is identified by `(Scope, Environment, TenantId, Key)`, the unique constraint on the
entries table. `GetAllAsync` returns global (`TenantId = ""`) entries only; tenant entries come
from the `...ForTenant...` and `...AllTenants...` methods.

- `Scope` — logical application name (e.g. `"MyApp"`). Set once in `DbConfigOptions`.
- `Environment` — deployment environment (e.g. `"Production"`, `"Staging"`). Typically bound
  to `builder.Environment.EnvironmentName`.
- `Key` — hierarchical key using `:` as the separator (matches `IConfiguration` convention).
  `Section:Sub` stores as `"Section:Sub"` and round-trips as `IConfiguration["Section:Sub"]`
  or `IConfiguration.GetSection("Section")["Sub"]`.

The watermark index is `(Scope, Environment, TenantId, ModifiedUtc DESC)`. Never
add a secondary index on `Key` alone — the composite unique constraint is already indexed.

## §8.2 — `IsSecret` Flag

`IsSecret` drives **both UI masking and at-rest encryption**. When `true`:

- The React editor masks the value on screen (shows `•••••`)
- `EfCoreConfigStore.UpsertAsync` calls `IConfigEncryptor.Protect()` before writing to DB
- `EfCoreConfigStore.GetAsync` / `GetAllAsync` call `IConfigEncryptor.Unprotect()` on read

When `false`, values flow verbatim — no encrypt/decrypt overhead. This is intentional for
debuggability (feature flags, log levels, polling intervals, etc. stay readable in DB tools).

**HTTP GET responses return plaintext** (the store decrypts before returning to the
HTTP layer). Callers do not see ciphertext.

**Exception — `IsWriteOnly`:** a write-only entry is stored with `IsSecret` forced to `true`, and
every value-serializing endpoint passes it through `WriteOnlyRedaction` (`DbConfig.Http`), which
nulls `Value` (and `OldValue`/`NewValue` on audit rows flagged `IsWriteOnly`). Audit stores set
that flag for rows written while the entry was write-only **and** for rows whose key is
write-only at read time (EF: correlated `EXISTS`). `UpsertEntryRequest.IsWriteOnly` is `bool?`:
omitted keeps the current flag; `PUT` rejects a `null` value over a write-only entry (400) and
fails (500) if the store did not persist the flag. Redaction lives in
the HTTP layer only. Stores and the configuration provider keep returning plaintext, because the
host reads the value in-process. Any new endpoint that serializes entries or audit rows MUST call
`WriteOnlyRedaction.Redact`. Like `IsSecret`, write-only is not an authorization boundary (§8.8).

**Audit rows** store OldValue/NewValue in the same form as the main column (ciphertext when
IsSecret=true). The audit read endpoint decrypts before returning to callers.

**Post-hoc flag flip:** flipping `IsSecret` after a row exists produces undefined behavior.
See `encryption.md` §2.12 for the edge case details. Document this to consumers; the package
intentionally does not silently re-encrypt.

## §8.3 — Hand-Written SQL Schema (no EF Core migrations)

There are **no EF Core migrations in this repo** — no `Migrations/` folder, no `Designer.cs`, no
`ModelSnapshot.cs`, no `MigrationsAssembly` configuration. `DbConfigDbContext.OnModelCreating`
deliberately carries no table-name literals; names derive from the entity sets plus the configured
schema.

Schema is created by hand-written SQL, one script per provider, executed by that provider's migrator:

- `src/core/providers/DbConfig.Provider.SqlServer/Sql/InitialCreate.sql` — run by
  `SqlServerDbConfigMigrator` (tables `[ConfigEntries]`, `[AuditEntries]`)
- `src/core/providers/DbConfig.Provider.PostgreSql/Sql/InitialCreate.sql` — run by
  `PostgreSqlDbConfigMigrator` (tables `"config_entries"`, `"audit_entries"`, snake_case via
  `EFCore.NamingConventions`)

To change the schema:

- Edit the entity (`ConfigEntry` / `AuditEntry`) in `DbConfig.EntityFrameworkCore`.
- Edit **both** `InitialCreate.sql` scripts — missing one silently breaks that engine only.
- Run the tests on both engines to verify the schema applies cleanly (§8.4).

To add a column to an existing table, append a guarded `ALTER TABLE ... ADD` after the
`CREATE TABLE` in both scripts (decision D8; `IsWriteOnly` is the reference example). On
PostgreSQL guard it with an `information_schema` check in a `DO` block, not
`ADD COLUMN IF NOT EXISTS`, which takes an ACCESS EXCLUSIVE lock on every host start.

A new field also has to be added to every `new ConfigEntryRecord(...)` projection and mapping
in the stores. Optional record parameters default silently, so a missed projection for a flag
like `IsWriteOnly` compiles and leaks the value.

`Scope`, `Environment`, `TenantId` and `Key` use binary collations
(`Latin1_General_100_BIN2`, `"C"`); keep them on any new table. The scripts never alter an
existing column, so changing a collation or type on a populated table is a manual step: it takes
a `Sch-M` (SQL Server) or `ACCESS EXCLUSIVE` (PostgreSQL) lock, so quiesce the host first. SQL
Server does not support `ONLINE = ON` for collation changes.

If the entity set ever grows enough to warrant real EF migrations, that is a decision to record in
`.claude/references/decisions.md`, not an incremental change.

## §8.6 — Watermark-Based Polling + DELETE Caveat

The polling loop uses a `MAX(ModifiedUtc)` watermark as its change detector. It only sees a
change if some row's `ModifiedUtc` has advanced since the last poll.

**Caveat — deletes:** removing a row does not advance the watermark, so the provider keeps
serving the deleted key until another row in scope is written (or the host restarts). This is
true for direct SQL AND for the HTTP `DELETE` endpoint: it calls `DeleteAsync` /
`DeleteForTenantAsync` and then `IDbConfigReloadSignal.Trigger()`, which checks the same
watermark (§2.4). `E2E/FullRoundTripTests.cs` writes a sentinel entry after the delete for
exactly this reason.

So: do not assume a delete took effect in running hosts, and write tests for delete behavior
with a later upsert. Fixing it (forced reload, row count or soft delete) is a source change to
decide deliberately, not a side effect of other work.

Direct-SQL mutations (DBA tools, scripts) also skip the signal and the audit log. Document this
in any tooling that directly mutates the entries table.

## §8.8 — Shared Scopes: Conventions and Authorization

**Naming:** shared scopes are conventional, not reserved. Common names:
- `Shared` — config visible to all apps in an organization
- `PlatformDefaults` — defaults the platform team owns
- `OrgGlobals` — values that span tenants
Pick names that are obviously not real app names. Avoid `Default`, `Common`, `Base` — too easy to collide with a real app.

**Precedence convention:** list shared scopes lowest-precedence-first. The configured
`Scope` is always highest. Standard pattern:
```csharp
IncludeScopes = ["OrgGlobals", "PlatformDefaults", "Shared"];
```

**Auth pattern (NOT FOR PROD without adaptation):**
- App teams: `scopeFilter: <Scope>` + AppTeamAdmin policy
- Platform team: `scopeFilter: "Shared"` (or a dedicated platform scope) + PlatformAdmin policy
- Separate route prefixes for each group (e.g. `/api/dbconfig` and `/api/dbconfig-shared`)

**Never:** put real production secrets in a shared scope unless ALL apps that include it are
trusted to read them. `IsSecret` (and `IsWriteOnly`) protect the value at rest and from HTTP
readers, not from the apps — every app's process can read every byte (`security.md` §1.4).

**Testing:** when adding scoped behavior, include precedence tests with at least 3 scopes to
prove the ordering is stable (not just two-scope alternation).

## §8.14 — Multi-Tenant Conventions

v0.9.0 adds `TenantId` as a fourth scoping dimension on `ConfigEntry`. The following
conventions apply across all layers (store, provider, HTTP, UI):

**Empty string is the global default sentinel.**
`TenantId = ""` (empty string, not NULL) represents "applies to all tenants". This
is stored literally in the database column. `ConfigurationProvider.Data` (the base
`IConfiguration` dictionary) contains ONLY entries with `TenantId = ""` — these are
the fast-path global entries. Tenant-specific entries live in `_tenantData` and are
accessed via `TryGet` when `ITenantResolver.Resolve()` returns a non-empty id.

**Tenants are case-sensitive.**
Per the v0.5.0 collation fix, all four scope columns (`Scope`, `Environment`,
`TenantId`, `Key`) use case-sensitive collation. `"Acme"` and `"acme"` are distinct
tenant identifiers. Use consistent casing across all writes and reads. The resolver
implementation is responsible for normalizing casing — the package does not normalize.
Not every layer matches the database: the provider's per-tenant key dictionaries (and
`InMemoryConfigStore`) compare keys case-insensitively, so two rows that differ only in key
casing collapse into one value in `IConfiguration`.

**Host owns tenant resolution via `ITenantResolver`.**
The package ships `ITenantResolver` (interface) and `NullTenantResolver` (internal; returns
null). The host implements `ITenantResolver` and registers it via `b.AddTenantResolver<T>()`
inside the `AddDbConfig` block. The resolver reads from whatever source fits the host's
auth model (JWT claim, header, route, subdomain). This mirrors the §0.3 principle: the
package never owns identity or policy. The resolver is called on every `IConfiguration[key]`
read; it MUST be cheap — no I/O, no database calls.

**Fallback is in `TryGet`, not the store.**
`IConfigStore` does NOT fall back across tenant ids — it returns exactly the DB row for
the given `tenantId`, or null. Fallback (tenant-specific → global default → null) is
implemented in `DbConfigConfigurationProvider.TryGet`. Never duplicate fallback logic at
the store layer.

**`IOptions<T>` vs `IOptionsSnapshot<T>`.**
`IOptions<T>` is singleton-cached; the factory runs at startup with no request context;
the resolver returns null; the cached T has global values forever. Consumers MUST use
`IOptionsSnapshot<T>` (scoped per-request) for any tenant-aware type. Document this
constraint loudly. See AGENTS.md's tenancy pointer and `architecture.md` §2.15.

**Recommended memory ceiling: ~10K tenants × 100 keys (~200 MB).**
The polling provider loads ALL tenants into memory on each reload. Beyond this ceiling,
consider lazy per-tenant loading (not implemented). Document this limit explicitly
in any host that expects large tenant counts.
