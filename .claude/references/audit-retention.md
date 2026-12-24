# Audit retention and queries

Read this before writing retention SQL or changing how audit rows are queried.
Tables live in the configured schema (`DbConfigOptions.Schema`, default `configuration`); the SQL below assumes the default.

## §8.10 — Audit log: retention and queries

**Retention:** the package ships NO automatic pruner. Recommended pattern:

```sql
-- SQL Server (weekly job)
DELETE FROM configuration.AuditEntries
WHERE ModifiedUtc < DATEADD(day, -90, SYSUTCDATETIME());
```

```sql
-- PostgreSQL (weekly job)
DELETE FROM configuration."audit_entries"
WHERE "modified_utc" < (NOW() - INTERVAL '90 days');
```

90 days is a reasonable default for non-regulated workloads. Compliance scenarios (PCI,
HIPAA, SOX) may require longer; check your auditor.

**Cross-scope reads:** the audit HTTP endpoint honors `scopeFilter`. A consumer with
`scopeFilter: "MyApp"` can read audit history only for keys under `MyApp/*`. Cross-scope
reads from that host return 403.

**Direct DB mutations:** if someone runs a SQL `UPDATE` or `INSERT` directly on
the entries table (bypassing the store), NO audit row is written. The audit log is
only as good as your discipline about always going through the API.

**Audit values encrypted:** IsSecret old/new values are stored as ciphertext. Querying
the audit table directly with SSMS won't reveal secret values — only the package's
audit reader (which has the encryptor) can decrypt them.

## §8.11 — Read auditing retention

Read audits, when enabled, can dominate the audit table by row count — every GET
produces a row. Recommended retention is shorter than for mutations:

```sql
-- SQL Server: keep read audits for 30 days, mutation audits for 90
DELETE FROM configuration.AuditEntries
WHERE Action = 'Read' AND ModifiedUtc < DATEADD(day, -30, SYSUTCDATETIME());

DELETE FROM configuration.AuditEntries
WHERE Action IN ('Insert', 'Update', 'Delete')
  AND ModifiedUtc < DATEADD(day, -90, SYSUTCDATETIME());
```

PostgreSQL equivalent uses `INTERVAL '30 days'`. Tune per your compliance posture.
The package ships no automatic pruner; document your retention SQL alongside your
DB maintenance scripts.

**Tracking key sentinels:** read audits for list endpoints use `Key='*'`. Filter
these separately if you want to track "list accesses" vs "single-key accesses":

```sql
-- Single-key reads (compliance-relevant for secret accesses)
SELECT * FROM configuration.AuditEntries
WHERE Action = 'Read' AND Key != '*' AND ModifiedUtc > @since;
```
