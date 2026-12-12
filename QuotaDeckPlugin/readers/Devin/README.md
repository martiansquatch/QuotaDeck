# Devin reader

Port of Codenotch's Devin data path (`Sources/Providers/DevinLocalProvider.swift`,
`DevinUsage.swift`, `DevinCredentials.swift`) to the QuotaDeck reader contract.

- ProviderId `devin`, display name Devin, palette `7B61FF` (QuotaDeck's own choice: Codenotch draws
  Devin as a template glyph with no colour). Present — so not "not installed" — when Devin
  Desktop's store or Devin CLI's credentials file exists; neither file is opened by the probe.

## What it reads

- **Session** (`DevinCredentials.cs`), re-read on every fetch, first hit wins, never written or
  refreshed:
  1. Devin Desktop (formerly Windsurf): `~/Library/Application Support/Devin/User/globalStorage/state.vscdb`,
     `ItemTable.value` for key `windsurfAuthStatus`, decoded as `{"apiKey": …, "email": …}`. Opened
     read-only through `readers/Shared/SqliteReadOnly.cs`, so no `-wal`/`-shm` sidecar is created.
  2. Devin CLI: `~/.local/share/devin/credentials.toml`, the first line starting with
     `windsurf_api_key`, the text between its first pair of quotes. Only reached when the Desktop
     store is missing or has no sign-in, so a machine with both never flips between accounts.

  The Desktop `email` becomes the snapshot's account label; it is never logged. The cached plan
  info in the Desktop store can lag behind the account and is never read.
- **Usage** (`DevinUsage.cs`): `POST https://server.self-serve.windsurf.com/exa.seat_management_pb.SeatManagementService/GetUserStatus`
  with `Content-Type: application/json`, `Connect-Protocol-Version: 1` and the body
  `{"metadata":{"apiKey":…,"ideName":"windsurf","ideVersion":"1.108.2","extensionName":"windsurf","extensionVersion":"1.108.2","locale":"en"}}`,
  15 s budget, no redirects (the shared transport's `AllowAutoRedirect = false` is Codenotch's
  `DevinRedirectPolicy`). From `userStatus.planStatus`:
  - `daily` ("Daily quota") and `weekly` ("Weekly quota"), group "Usage", unless
    `hideDailyQuota`/`hideWeeklyQuota` is true. `*QuotaRemainingPercent` is what is *left* (0-100,
    fractional allowed, number or string); used = `(100 - remaining) / 100`.
    `*QuotaResetAtUnix` (string or number, > 0) is kept exactly as reported, even in the past. A
    missing (or out-of-range) percent beside a reset is fully used — the service drops the percent
    at 0 — and with neither the window is skipped.
  - `overage` ("Extra usage balance", group "Extra usage") from `overageBalanceMicros` >= 0, as
    whole cents (half away from zero) with the text `$14.28`. A balance past `int.MaxValue` cents
    is dropped (Swift's limit is `Int.max`; `LimitWindow.Used` is 32-bit). An invalid balance never
    discards the quotas.
  - Headline: the first window (daily, or weekly when daily is hidden); weekly figure: `weekly`.

## HTTP mapping

401 → `NeedsAuth`; 403 → `AccessDenied`; 429 → `RateLimited` with `max(60 s, Retry-After)`, where
the hint is a plain number of seconds only (an HTTP date, a missing or a non-finite value counts as
60 s); other non-2xx, 3xx included → `BadResponse(status)`; a body that is not the expected shape or
carries no window at all → `BadResponse(0)` (Codenotch's `badResponse(status: 0)`, not "nothing
metered"). Neither source signed in → `NeedsAuth` with no request made.

## Rate-limit wait

Devin pins `RateLimitBackoffStyle` to `RateLimitBackoff.Flat` like Codex: every 429 waits
`max(60 s, hint)` with no doubling (`DevinLocalProvider.swift:62-66`). The Swift actor's in-memory
`retryNoEarlierThan` is the reader base's persisted per-reader deadline here, so a relaunch cannot
walk back into the limit; a success clears it.

## Not ported

- `signInRoute` (open Devin Desktop, or "Run `devin auth login`") — no counterpart in the module
  contract.
- The glyph, the archive migration and the SwiftUI rendering tests.
- `account()`'s source line ("Devin Desktop" / "Devin CLI") and manage URL.

## Tests

`tests-readers/Devin/` ports `Tests/DevinUsageTests.swift`: the recorded `GetUserStatus` fixture and
its variants, the Desktop store (a synthetic `ItemTable` with the auth row and a stale
cached-plan-info row) and the CLI file in a temp home, and the URLProtocol stub as `DevinEndpoint`,
which also captures the request body. Nothing reads the real home directory.

The live test is skipped unless `QUOTADECK_LIVE_DEVIN=1`:

```bash
QUOTADECK_LIVE_DEVIN=1 dotnet test QuotaDeckPlugin/tests-readers/QuotaDeck.Readers.Tests.csproj \
  --filter FullyQualifiedName~DevinLiveTests
```

It asserts only that an Ok snapshot with a headline came back and prints the window ids — never
percentages, dates, balances, addresses or keys.

## Wiring

The reader host discovers `DevinModule` by reflection over the readers assembly; no registration
line or plugin-project change is needed.
