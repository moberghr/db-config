# PaymentsApi (sample) — Local Context

> This package lives in a monorepo. See root `AGENTS.md` for team-wide standards.
> This file only documents what's specific to this package.

## What this is

The demo host (PostgreSQL, port 55432 via the `docker-compose.yml` in this folder). Shows the unified
`MapDbConfigAdmin` mount with built-in cookie login
(`opts.UseBuiltInLogin<AppSettingsCredentialValidator>()`). One cookie covers the UI
(`/admin/dbconfig`) and the HTTP API (`/admin/dbconfig/api`).

CI builds only the test project, so build the sample yourself (`dotnet build src/DbConfig.slnx`)
after changing a public API.

## Local conventions

- **§8.7 — NOT production-grade auth.** `AppSettingsCredentialValidator` checks one shared password from
  `Auth:Password` in `appsettings.json`. Fine for a demo, wrong for a real deployment — never cite
  this file as the recommended pattern.
- A real deployment either keeps the built-in login with an `IDbConfigCredentialValidator` that
  verifies per-user credentials against a database or identity provider, or skips it and uses
  `.RequireAuthorization("DbConfigAdmin")` with an existing OIDC / Windows Auth / JWT scheme (on
  `MapDbConfigAdmin`, apply it to both returned groups, `Ui` and `Api`). The package never owns
  identity; the validator is the security boundary of the built-in flow (`security.md` §1.6).
- `appsettings.json` and `appsettings.Development.json` are BOTH tracked in git — neither is ignored.
  Real credentials go in `appsettings.Development.Local.json` (matched by `**/appsettings.*.Local.json`)
  or environment variables.
- This is sample code that consumers read and copy. Prefer the clearest form over the cleverest,
  and keep it in sync with the composition patterns in `.claude/rules/architecture-web.md` §2.8.

## Dependencies / boundaries

- Consumes the packages the way an external consumer would — via the single-call
  `builder.AddDbConfig(...)`. Don't reach past the public API to make the sample work.
