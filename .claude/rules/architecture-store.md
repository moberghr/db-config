---
paths:
  - "src/core/DbConfig.EntityFrameworkCore/**"
  - "src/core/providers/**"
  - "src/core/DbConfig.Core/I*.cs"
  - "src/core/DbConfig.Core/InMemory*.cs"
  - "src/core/DbConfig.Core/*Record.cs"
  - "src/core/DbConfig.Core/DbConfigBuilder.cs"
  - "src/**/*.csproj"
---

# Architecture — Registration, Store, Schema, Audit

## §2.1 — Single-Call Registration

`AddDbConfig` is one extension on `IHostApplicationBuilder` — works for
`WebApplicationBuilder` (ASP.NET Core) and `HostApplicationBuilder` (worker / generic
host). It does NOT call `BuildServiceProvider()`; it wires services, configuration
source, and reload signal in one shot.

```csharp
builder.AddDbConfig(b =>
{
    b.Options.Scope = "MyApp";
    b.Options.Environment = builder.Environment.EnvironmentName;
    b.Options.ReloadInterval = TimeSpan.FromSeconds(30);
    b.Options.IncludeScopes = ["PlatformDefaults", "Shared"]; // optional; see §2.11
    b.UseSqlServer(connStr);   // or b.UsePostgreSql(connStr)
});
```

What this does internally:

1. Runs the user's lambda. `UseSqlServer`/`UsePostgreSql` capture the EF Core
   `Action<DbContextOptionsBuilder>`, an `IUniqueConstraintDetector` and a schema-migrator
   callback on the `DbConfigBuilder`, and `UseEntityFrameworkCore` adds Data Protection and
   `EfCoreConfigAuditStore` to `builder.Services`.
2. Picks the encryptor (§2.12), then registers the HTTP-side stack into host DI:
   `DbConfigOptions`, `TimeProvider`, `IUniqueConstraintDetector`,
   `IDbContextFactory<DbConfigDbContext>`, `IConfigStore` (as `EfCoreConfigStore`),
   `DbConfigRegistrationMarker`, `IDbConfigReloadSignal`, `ITenantConfigReader` and the
   activator hosted services.
3. When `Options.SchemaMode == CreateIfMissing` (the default), runs the migrator synchronously,
   so the app's database identity needs DDL rights. `SchemaMode.None` skips it.
4. Constructs the polling-side store DIRECTLY (no DI lookup): a private
   `DirectDbContextFactory`, `TimeProvider.System` and no encryptor, so it returns ciphertext
   and the provider decrypts on read.
5. Creates `DbConfigConfigurationSource` with `NullLoggerFactory.Instance` and adds it to
   `builder.Configuration`, which runs the first `Load()` immediately.

**Two stores, same DB.** The polling provider's store and the HTTP layer's store are
distinct `EfCoreConfigStore` instances. They share nothing in-process — the DB is the
source of truth, and the `IDbConfigReloadSignal` (fired by HTTP write endpoints) asks the
provider to poll early (§2.4). A consumer-registered `IConfigStore` or `TimeProvider` replaces
only the HTTP/DI side; the polling side does not see it.

**Guards:** calling `AddDbConfig` twice on the same host throws (single-scope, §2.10).
The lambda MUST call a provider extension (`UseSqlServer` / `UsePostgreSql`) — if it
doesn't, `AddDbConfig` throws `InvalidOperationException` after the lambda runs.

## §2.2 — `IConfigStore` Abstraction

`IConfigStore` (in `DbConfig.Core`) is a composite of narrow interfaces. Depend on the narrowest
one that does the job:

| Interface | Used for |
|---|---|
| `IConfigReader` | explicit (scope, environment, tenant) reads |
| `IConfigSnapshotReader` + `IConfigWatermark` = `IConfigPollingStore` | all the polling provider needs |
| `IConfigWriter` | upsert and delete |
| `IConfigQuery` | the admin UI's filtered flat scan |
| `IAmbientConfigReader` | current-tenant convenience reads |

`EfCoreConfigStore` and `InMemoryConfigStore` implement all of them. The entry type is
`ConfigEntryRecord`; `ConfigEntry` is the internal EF entity.

Rules:
- `GetAsync` MUST issue a single-row targeted query (`WHERE Key = @k`) — never call
  `GetAllAsync` and filter in memory for single-key HTTP endpoints.
- The watermark query the polling loop runs
  (`GetLatestModifiedUtcScopedAcrossAllTenantsAsync`) is the only query when nothing has
  changed. It MUST be cheap.
- Reader methods never fall back from a tenant to the global entry; fallback belongs to the
  provider (§8.14).
- `UpsertAsync` is last-writer-wins. Concurrent upserts to the same key must not throw; they
  resolve to one winner silently.
- `InMemoryConfigStore` locks internally but has no persistence; it is test-only by design.

## §2.5 — Package Boundaries

```
Moberg.DbConfig.Core
  └─ IConfigStore and its narrow interfaces, ConfigEntryRecord, DbConfigOptions, DbConfigBuilder
     DbConfigConfigurationSource, DbConfigConfigurationProvider
     InMemoryConfigStore (test helper), ITenantResolver, ITenantConfigReader
     IDbConfigReloadSignal, DbConfigRegistrationMarker
     (no public DI extension lives here — see DbConfig.EntityFrameworkCore for AddDbConfig)

Moberg.DbConfig.EntityFrameworkCore   [TRANSITIVE PACKAGE — consumers don't install directly]
  └─ DbConfigDbContext, ConfigEntry, AuditEntry, EfCoreConfigStore, EfCoreConfigAuditStore
     DataProtectionConfigEncryptor, IUniqueConstraintDetector
     HostApplicationBuilderExtensions (the single-call AddDbConfig entry point)
     ← references Core

Moberg.DbConfig.Provider.SqlServer
  └─ UseSqlServer, SqlServerUniqueConstraintDetector, SqlServerDbConfigMigrator
     ← references EntityFrameworkCore (transitively Core)

Moberg.DbConfig.Provider.PostgreSql
  └─ UsePostgreSql, PostgreSqlUniqueConstraintDetector, PostgreSqlDbConfigMigrator
     ← references EntityFrameworkCore (transitively Core)

Moberg.DbConfig.Http
  └─ MapDbConfigHttp (returns RouteGroupBuilder), endpoint handlers
     IDbConfigAuthorizationFilter, IDbConfigCredentialValidator, DbConfigHttpOptions
     ← references Core

Moberg.DbConfig.Ui
  └─ MapDbConfigUi, MapDbConfigAdmin (unified UI + API mount)
     EmbeddedStaticFileMiddleware, built-in cookie login
     ← references Core + Http
```

**Why `EntityFrameworkCore` is its own package** (the v0.3.0 extraction): it holds the
EF Core plumbing (DbContext, EfCoreConfigStore, audit store, default encryptor, detector
abstraction, the AddDbConfig extension) that BOTH provider packages need. Without this
intermediate layer either (a) Core would have to carry the EF Core transitive dep onto
every consumer including those writing custom non-EF stores, OR (b) the same plumbing would
be duplicated across both provider packages with bug-fix drift risk. The csproj `<Title>`
and `<Description>` mark this package as `[TRANSITIVE — do not install directly]` so the
NuGet.org listing makes the role obvious.

Strict rule: **Core does NOT reference any other db-config package.** The dependency arrow
always points towards Core: providers → EntityFrameworkCore → Core, and `Http`/`Ui` → Core
without EF Core. Circular references are build errors and must never be introduced.

## §2.6 — `IUniqueConstraintDetector` Strategy

`EfCoreConfigStore.UpsertAsync` catches `DbUpdateException` and delegates the "is this a
unique-constraint violation?" question to `IUniqueConstraintDetector`. The store treats a
detected violation as last-writer-wins (re-read, merge, re-save). The store does NOT contain
any provider-specific exception inspection code.

Each provider package ships its own detector (`SqlException.Number` 2627/2601,
`PostgresException.SqlState` `23505`). `UseSqlServer` / `UsePostgreSql` hand it to the builder,
`AddDbConfig` registers it, and `EfCoreConfigStore` takes it as a constructor argument. This
keeps all provider-specific knowledge inside the provider packages.

## §2.7 — `DbConfigDbContext` and Migrations

`DbConfigDbContext` lives in `Moberg.DbConfig.EntityFrameworkCore` (shared across both
providers). It owns the entries model — `[ConfigEntries]` on SQL Server, `"config_entries"` on
PostgreSQL — with its composite unique constraint on `(Scope, Environment, TenantId, Key)` and the
polling index on `(Scope, Environment, TenantId, ModifiedUtc)`.

Schema creation lives in each provider package as a hand-written SQL script, not as EF Core
migrations. There is no `MigrationsAssembly` configuration and no `Migrations/` folder anywhere:

```
Provider.SqlServer/Sql/InitialCreate.sql   → run by SqlServerDbConfigMigrator
Provider.PostgreSql/Sql/InitialCreate.sql  → run by PostgreSqlDbConfigMigrator
```

The schema name is concatenated into raw DDL, so both migrators validate it against an
identifier regex first (PostgreSQL also requires snake_case). Do not loosen that check.

Each migrator executes its script through `DbCommand.CommandText` / `ExecuteNonQueryAsync` — one of
the few sanctioned uses of provider-native SQL (`data-layer.md` §5.1). Schema changes edit the entity
plus BOTH scripts; see `project-specific.md` §8.3.

Never put `DbConfigDbContext` back into `Core` — the package would pull
`Microsoft.EntityFrameworkCore.Relational` transitively onto all consumers, including those
who write custom non-EF stores.

## §2.13 — Audit Log Integration

The audit table (`AuditEntries` / `audit_entries`) is a sibling to the entries table. No foreign key (entries may be deleted; audit rows must survive).

**In-transaction writes:** `EfCoreConfigStore.UpsertAsync` and `DeleteAsync` capture the
old row state, perform the mutation, then add an `AuditEntry` to the same
`DbContext` tracker (via `IConfigAuditAppender`), then call `SaveChangesAsync` once. Both rows commit atomically;
either both succeed or both roll back.

**Action enum:** stored as a `nvarchar(16)` string column for migration friendliness. Values:
`Insert`, `Update`, `Delete`.

**Encryption:** OldValue and NewValue carry the same form as the source entry's Value column
(ciphertext when IsSecret=true). The audit reader decrypts before returning to the caller.
When an update turns a plain entry secret, the store encrypts the old value for the audit row
too, so the row's `IsSecret` describes both values. It does not do this the other way round
(secret to plain): see the known gap under "Edge case" in `encryption.md`.

**Write-only:** `IsWriteOnly` on an audit row is set when the entry was write-only before or
after the change, and the audit reader also sets it for rows whose key is write-only now. The
HTTP layer redacts on that flag alone.

**Read API:** `IConfigAuditStore.GetHistoryAsync(scope, env, key, take, ct)` issues a
targeted query on the composite index `(Scope, Environment, TenantId, Key, ModifiedUtc DESC)` and
returns up to `take` rows ordered most-recent-first. The HTTP endpoint
`GET /{scope}/{environment}/audit/{**key}?take=N` defaults to 50 and rejects `take` above 500
with 400. `GET /audit` (global query) defaults to 1000 and clamps to 1–10000.

**Disable per-host (does not work through `AddDbConfig`):** `DbConfigOptions.EnableAuditLog`
is documented as the opt-out, but `AddDbConfig` passes `enableAuditLog: true` to both stores,
so audit rows are still written. Only a store constructed by hand honours `false`.

**Audit action semantics:** the `Action` field reflects the database state transition at the
moment of `SaveChangesAsync`. Under concurrent inserts, the losing writer's audit row is
`Update` (not `Insert`) — by the time it commits, the row exists and the operation is
semantically an update. This is the correct behavior; do not "fix" it to reflect caller intent.

**Retention:** the package ships no pruner. Read `.claude/references/audit-retention.md`
before writing retention SQL or changing audit queries.
