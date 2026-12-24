---
paths:
  - "src/core/DbConfig.EntityFrameworkCore/*Encryptor*.cs"
  - "src/core/DbConfig.EntityFrameworkCore/HostApplicationBuilderExtensions.cs"
  - "src/core/DbConfig.EntityFrameworkCore/EfCoreConfigStore.cs"
  - "src/core/DbConfig.EntityFrameworkCore/EfCoreConfigAuditStore.cs"
  - "src/core/DbConfig.Core/*Encryptor*.cs"
  - "src/core/DbConfig.Core/SecretDecryptionView.cs"
---

# Encryption

## §2.12 — Encryption Strategy

Per-entry encryption tied to `IsSecret` flag. `IConfigEncryptor.Protect()` is called on
Upsert when `entry.IsSecret == true`; `Unprotect()` on read paths. `IsWriteOnly` forces
`IsSecret = true` at write time (both stores and `UpsertEntryEndpoint`), so encryption keeps a
single driver; see `project-specific.md` §8.2 for the HTTP redaction rule. Non-secret values
flow through verbatim.

Default impl `DataProtectionConfigEncryptor` wraps `IDataProtectionProvider` from
`Microsoft.AspNetCore.DataProtection`. With no registration of your own, `AddDbConfig` creates
one instance, registers it for the HTTP side and hands the same instance to the polling
provider (`SetEncryptor`). The polling store itself has no encryptor.

The protector purpose is `DbConfig.SecretValue.v1`. Changing it, or the `"DbConfig"`
application name, makes every stored secret undecryptable.

**Custom encryptor:** register `services.AddSingleton<IConfigEncryptor>(myCustomImpl)` BEFORE
`builder.AddDbConfig` (or on `b.Services` inside its lambda). `AddDbConfig` then adds no
default. Registering AFTER `AddDbConfig` overrides the HTTP side only, so the two sides encrypt
and decrypt with different keys.

**Edge case:** change `IsSecret` only through the store or API, which re-encodes the value in
the same write. Flipping the column directly in the database is undefined behavior: true→false
leaves ciphertext in a plaintext-shaped slot (the package skips decrypt when IsSecret=false),
false→true on a plaintext value throws on `Unprotect`. This is defensible — auditable tampering
is preferable to silent corruption. Known gap: an API update from secret to non-secret writes
an audit row flagged `IsSecret=false` whose `OldValue` is still ciphertext.

Audit rows store OldValue/NewValue in the same encrypted form as the main store's Value
column. The audit reader (`EfCoreConfigAuditStore`) decrypts via the DI-registered encryptor.

### Type-mapped registrations and deferred decryption (v0.6.0+)

Two encryptor registration shapes are supported:

1. **Instance-registered:** `services.AddSingleton<IConfigEncryptor>(myInstance)` — the
   instance is shared synchronously between the polling provider and the HTTP-side
   store via `AddDbConfig`'s inspection of `ImplementationInstance`. Encryption works
   immediately on first `Load()`.
2. **Type-mapped or factory-registered:** `services.AddSingleton<IConfigEncryptor, MyImpl>()`
   — DI resolves the encryptor (and its dependencies) after the host is built. A
   `DbConfigEncryptorActivator` hosted service runs `StartAsync` to resolve the
   encryptor and call `provider.SetEncryptor(...)`. Until then, the polling provider
   stores raw ciphertext in its dictionary.

**Pre-build secret reads:** with type-mapped registration, reading a secret config value
before `host.StartAsync` (which fires the hosted services) throws
`InvalidOperationException` with a clear message. Non-secret reads are unaffected.
This is intentional — pre-build secret reads are rare (most code reads config in
request handlers) and a clear error is preferable to silently returning ciphertext.

**Provider side:** `SecretDecryptionView` holds the secret flags and the encryptor; `TryGet` decrypts
through it. Setting a second, different encryptor instance throws.

## §8.9 — Encryption: what to mark IsSecret

**Mark IsSecret=true:** connection strings, API keys, OAuth client secrets, JWT signing
keys, passwords, encryption keys, third-party tokens.

**Leave IsSecret=false (plaintext):** feature flags, log levels, polling intervals,
URLs, tenant/scope names, public OAuth client IDs, numeric tuning parameters.

**Why the split:** non-secret values stay readable in DB tools (psql, SSMS, EF Core
LINQpad scripts). Operations gets debug-friendly visibility for ~80% of config; the
20% that's actually sensitive gets protected.

**Key persistence:** the default encryptor uses its own
`DataProtectionProvider.Create("DbConfig")`. It ignores `builder.Services.AddDataProtection()`
settings, and whether its key ring survives a restart depends on the platform. For
multi-instance or restart-stable deployments, register the encryptor yourself so it uses the
host's configured ring:

```csharp
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(keyDirectory))
    .ProtectKeysWithCertificate(certThumbprint);
builder.Services.AddSingleton<IConfigEncryptor, DataProtectionConfigEncryptor>();
builder.AddDbConfig(b => { ... });
```

This is a type-mapped registration, so §8.12 applies.

**Switching an existing deployment:** the default encryptor and the host's ring use different
application names and usually different key rings, so secrets that are already stored can no longer be
decrypted. Plan to enter them again after the switch. Also set `.SetApplicationName("...")` on the
host's ring when several instances or install paths share it.

**Key rotation:** with a persisted ring, Data Protection handles this automatically — new keys roll every 90
days; old keys retained for decryption indefinitely until you explicitly revoke them.

## §8.12 — Pre-build secret reads with type-mapped encryptor

When using a type-mapped `IConfigEncryptor` registration (the common case for KMS
or Vault integrations with DI-injected dependencies), the polling provider can only
decrypt AFTER `host.StartAsync` has run the `DbConfigEncryptorActivator` hosted
service.

If a piece of code reads a secret config value while services are being registered or
inside another extension's bootstrap (before the host starts), it gets a clear
`InvalidOperationException`. The message instructs the developer to move the read
to a request handler, hosted service, or `OnStarted` callback.

**Why this is fine in practice:** ASP.NET Core configuration values are typically
read in three places:
1. `IOptions<T>` registrations (deferred — read lazily by consumers post-build) ✓ works
2. Request handlers (post-build) ✓ works
3. Hosted services registered after `AddDbConfig` ✓ works. One registered before it starts before
   the activator, so a secret read in its `StartAsync` throws

The pattern that DOESN'T work is reading `builder.Configuration["MySecret"]` directly
during `ConfigureServices` to pass to another extension method as a value. If you need
that pattern, use instance-registered encryption (no deferred decryption).
