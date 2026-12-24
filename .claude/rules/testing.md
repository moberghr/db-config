---
paths:
  - "src/tests/**"
  - "ui/e2e/**"
axes:
  decision: process
  topic: testing
  scope: project
---

# Testing Standards

> Tests live in `src/tests/DbConfig.Tests/` (xUnit v3 `xunit.v3.mtp-v2` + Shouldly + Moq + Respawn +
> Testcontainers MsSql/PostgreSql + `Microsoft.AspNetCore.TestHost`). Container-backed tests need a
> running Docker daemon.

## Structure

- **§4.1** Tests are organised by **feature folder** (`Core/`, `Ui/`, `Http/`, …), not by a unit-vs-integration split.
- **§4.2** Dual-engine coverage is explicit, not generated. Every new behavior that can differ by engine — anything reaching the store, the schema, the migrators, or SQL generation — gets a SQL Server class AND a PostgreSQL class, each carrying the matching collection attribute:
  ```csharp
  [Collection(SqlServerFixture.CollectionName)]    // on the SQL Server class
  [Collection(PostgreSqlFixture.CollectionName)]   // on the PostgreSQL class
  ```
  There is no source generator in this repo — write both classes by hand. `[CONVENTION]`
- **§4.3** Test categories: `Unit` (no container, `InMemoryConfigStore`), `SqlServer`, `PostgreSql`, `E2E` (full host via `TestHost`, `EndToEndFixture` / `EndToEndPostgreSqlFixture` / `IncludeScopesE2EFixture`).

- **§4.14** Every test class MUST carry `[Trait("Category", "Unit"|"SqlServer"|"PostgreSql"|"E2E")]`. CI (`.github/workflows/test.yml`) only runs `--filter-trait "Category=..."`, so a class without the trait never runs there.

## Timing & Determinism

- **§4.4** Use `[TimedFact]`. It carries a 10 s default budget so deadlocks and hangs surface immediately; tests exercising genuinely slow behavior opt in explicitly with a larger budget. **NEVER raise the budget to fix a flake** — root-cause it.
- **§4.5** Production code uses `TimeProvider` (`data-layer.md` §5.6) so tests advance time instead of sleeping. Avoid `Task.Delay` in tests.
- **§4.6** Prefer deterministic reload triggers (`IDbConfigReloadSignal.Trigger()` after a write) over waiting out a real polling interval. `Trigger()` always reloads, so it also covers a delete; a polling tick does not (`project-specific.md` §8.6).

## Test Construction

- **§4.7** Each test calls one public method on one class. Arrange via direct store/DB writes; use a fresh context for arrange / act / assert so no change tracking leaks between phases.
- **§4.8** Test naming: `MethodName_Scenario_ExpectedResult`.
- **§4.9** Use Shouldly: `entry.Value.ShouldBe("expected")`, `result.ShouldNotBeNull()`.
- **§4.10** Test code may use `DateTime.UtcNow` directly; production code may not.

## Running

- **§4.11** Build with `dotnet build src/DbConfig.slnx`, then run the test executable directly (§8.5 below).
- **§4.12** Packages and tests multi-target — a green run on one TFM is not a green run on both. Check the framework you built against (`bin/Debug/net8.0` vs `bin/Debug/net10.0`).
- **§4.13** `ui/` has Playwright screenshot tests only (`ui/e2e/screenshots.spec.ts`, `npm run screenshots`) and no unit-test runner. UI logic that needs unit coverage belongs behind the HTTP API where the C# suite can reach it.

## §8.4 — Dual-Database Testing

Every test that touches `IConfigStore`, `EfCoreConfigStore`, or any HTTP endpoint that calls
the store MUST have coverage on both SQL Server and PostgreSQL. Use the Testcontainers
fixtures:

```csharp
[Collection("SqlServer")]
public class MyStoreSqlServerTests(SqlServerFixture db) { ... }

[Collection("PostgreSql")]
public class MyStorePgTests(PostgreSqlFixture db) { ... }
```

Test categories:

| Category | What it covers |
|---|---|
| `Unit` | Pure logic, `InMemoryConfigStore`, no containers required |
| `SqlServer` | `EfCoreConfigStore` + endpoints against a real MSSQL Testcontainer |
| `PostgreSql` | `EfCoreConfigStore` + endpoints against a real PG Testcontainer |
| `E2E` | Full host pipeline via `Microsoft.AspNetCore.TestHost` |

Never add a SQL Server-only test for behavior that is equally applicable to PostgreSQL. The
`IUniqueConstraintDetector` implementations are engine-specific — unit-test each detector in
isolation, then use the shared store tests to verify the integration.

## §8.5 — xUnit v3 MTP Runner Quirk

The test project uses `UseMicrosoftTestingPlatformRunner=true` (xUnit v3 MTP runner). Running
via `dotnet test` may exit with code 5 ("zero tests ran") even when tests exist. This is a
known xUnit v3 / MTP interop issue.

Always run tests by invoking the test executable directly:

```bash
cd src/tests/DbConfig.Tests/bin/Debug/net8.0
./DbConfig.Tests            # ./DbConfig.Tests.exe on Windows
```

Or with a filter:

```bash
./DbConfig.Tests --filter-trait "Category=Unit"
./DbConfig.Tests --filter-trait "Category=SqlServer"
./DbConfig.Tests --filter-trait "Category=PostgreSql"
```

Packages and tests multi-target, so pick the `bin/Debug/net8.0` or `bin/Debug/net10.0`
executable deliberately. Any new behavior requires at least one test. Any new store-touching
behavior requires tests on both engines.
