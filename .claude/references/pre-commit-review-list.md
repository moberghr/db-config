# Pre-Commit Review Checklist — db-config

Fast checks before every commit.

## Data and schema
- [ ] `AsNoTracking()` + `.Select()` on read paths, no `.Include(` (`data-layer.md` §5.2, §5.3)
- [ ] `CancellationToken` passed through async EF calls
- [ ] Schema change made in the entity AND both `Sql/InitialCreate.sql` scripts, with a guarded `ALTER` (`project-specific.md` §8.3)
- [ ] New entry field added to every `ConfigEntryRecord` projection and mapping (§8.3)

## Architecture and security
- [ ] Mutation and audit row in one `SaveChangesAsync` (AGENTS.md §0.5)
- [ ] No provider-specific code or raw SQL outside `src/core/providers/` (§5.1)
- [ ] No `DateTime.UtcNow` in production code; use `TimeProvider` (§5.6)
- [ ] New value-returning endpoint goes through `WriteOnlyRedaction`
- [ ] New endpoint without a `{scope}` route value enforces `scopeFilter` itself (`architecture-web.md` §2.8)
- [ ] Nothing added to the `TryGet` path that does I/O or locks (`performance.md` §6.2)
- [ ] No hardcoded secrets; no entry values or PII in logs (`security.md` §1.1, §1.2)

## Tests and build
- [ ] New store behavior tested on SQL Server AND PostgreSQL (`testing.md` §4.2)
- [ ] New test class has a `Category` trait (§4.14)
- [ ] No raised `[TimedFact]` budget to hide a flake (§4.4)
- [ ] Build passes with zero warnings on both target frameworks
