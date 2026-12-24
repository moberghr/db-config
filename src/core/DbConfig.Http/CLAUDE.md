# DbConfig.Http — Local Context

> This package lives in a monorepo. See root `AGENTS.md` for team-wide standards.
> This file only documents what's specific to this package.

## What this is

The JSON CRUD surface over config entries: `MapDbConfigHttp` (returns a `RouteGroupBuilder`), the
endpoint handlers, and the auth contracts `IDbConfigAuthorizationFilter` /
`IDbConfigCredentialValidator`.

## Local conventions

- **The auth contracts live here, not in `Ui`** — they are shared by the unified admin mount, the
  UI's built-in login, and consumers attaching a filter to `MapDbConfigHttp` without taking a UI
  dependency.
- **Ships no `[Authorize]` attributes, no policies, no authentication middleware.** The host owns
  identity. Composition patterns are in `.claude/rules/architecture-web.md` §2.8.
- Write endpoints (`PUT`, `DELETE`, `POST /reload`) call `IDbConfigReloadSignal.Trigger()`,
  so in-process consumers don't wait out the polling interval. Other instances do not see a
  delete that way (`.claude/rules/project-specific.md` §8.6).
- `scopeFilter`: the group filter checks only the `{scope}` route value (outside it: 403, root
  `AGENTS.md` §0.4). `GET /` and `GET /audit` have none and enforce it in the handler; any new
  endpoint without `{scope}` must do the same.
- GET responses return plaintext; the store decrypts before the HTTP layer sees a value. The
  exception is write-only entries and audit rows: every value-serializing endpoint passes its
  result through `Endpoints/WriteOnlyRedaction`, and any new endpoint must do the same.

## Dependencies / boundaries

- References `DbConfig.Core` only — never EF Core or a provider package.
