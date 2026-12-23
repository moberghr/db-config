---
paths:
  - "ui/**"
---

# UI Demo Mode and Screenshots

## §8.13 — Demo mode and screenshot tests

The UI ships with a demo mode that replaces the Axios HTTP client with an in-memory
adapter for deterministic screenshots and offline browsing.

**Activation:**
- Vite startup: `npm run dev -- --mode demo` sets `import.meta.env.MODE === 'demo'`
- Runtime query string: `?demo` appended to any URL
- Either trigger sets `isDemoMode` (`ui/src/api/client.ts`); `api/entries.ts` and
  `api/audit.ts` then lazily import `ui/src/demo/adapter.ts`

**Demo data location:** `ui/src/demo/data.ts` — entries across 3 scopes
(`PaymentService`, `Shared`, `PlatformDefaults`) with realistic audit history.

**Bundle size guard:** the demo adapter is in a lazy chunk. Production
builds without `?demo` triggers do NOT load it. NEVER import demo files from production
code paths — always go through the runtime-gated dynamic import.

**Screenshot tests (`ui/e2e/screenshots.spec.ts`):** Playwright starts Vite in
`--mode demo` on port 5179. Each test navigates to `/?demo`, drives the UI to a known
state, and captures to `website/static/img/screenshots/{NN-name}.png`. Tests use
- `await page.locator('h2').filter({hasText: dialogTitle})` for dialog detection (the
  custom Dialog component lacks `role='dialog'`)
- `await page.emulateMedia({reducedMotion: 'reduce'})` for animation determinism

**Run:** `cd ui && npm run screenshots` (after `npm run screenshots:install` once).
