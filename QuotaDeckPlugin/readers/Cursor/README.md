# Cursor reader

Port of Codenotch's Cursor data path (`Sources/Providers/CursorLocalProvider.swift`,
`CursorUsage.swift`, `CursorCredentials.swift`) to the QuotaDeck reader contract.

- ProviderId `cursor`, display name Cursor, palette `E3E3E3` (Codenotch draws Cursor in its neutral
  text colour; this is the near-white the plugin's Cursor action symbol already uses).
- Registered by `CursorModule`, which the plugin's assembly scan picks up like every other module;
  no plugin code changes were needed.

## What it reads

The reader borrows the session Cursor already has on this Mac. It never signs in, refreshes or
writes anything. Codenotch dropped its own cursor.com sign-in because it created a second, empty
account and reported zero usage for it.

- **Editor session** (`CursorCredentials.cs`), first and re-read on every fetch:
  `~/Library/Application Support/Cursor/User/globalStorage/state.vscdb`, table `ItemTable`, keys
  `cursorAuth/accessToken` and `cursorAuth/stripeMembershipAuthId`. When the cached auth id is
  missing or empty (recent Auth0 / enterprise builds), the access token's JWT `sub` is used instead.
  The store is opened through `Shared/SqliteReadOnly.cs`. It never writes beside the store, and it
  reads the write-ahead log whenever a running editor has one, so a rotated token is seen at once.
- **CLI session**, used only when the editor has nothing to lend (no store, signed out, no token or
  no account): the `cursor-agent login` JWT from the login keychain (service `cursor-access-token`,
  account `cursor-user`, newest item wins), paired with the account id from
  `~/.cursor/cli-config.json` (`authInfo.authId`, then `authInfo.userId`, then the JWT `sub`). The
  keychain read goes through the shared `MacKeychain` with interaction off, so it can never prompt.
  The token is held in `CredentialCache<T>`, the in-memory sign-in cache, and read again only when
  the item's modification date moves or the server rejects the session. An expired JWT `exp` reads
  as `CredentialExpired`: the last reading is kept and aged.
- **Usage** (`CursorUsage.cs`): `GET https://cursor.com/api/usage-summary` with
  `Cookie: WorkosCursorSessionToken={accountId}::{accessToken}` and `Accept: application/json`, 15 s
  budget. Windows:
  - `auto` ("Auto usage", from `individualUsage.plan.autoPercentUsed`) is the headline. 0% is
    a real reading and is shown.
  - `api` ("API usage", `apiPercentUsed`) appears only when it is above zero.
  - `on_demand` (`individualUsage.onDemand`) appears when it is switched on with a positive limit.
  - `included` ("Included usage", `individualUsage.overall`) is the enterprise/team ceiling, used
    only when none of the above exist, and then it is the headline.
  - `team_on_demand` appears only once it has been touched.

  `totalPercentUsed` (a blend of Auto and API) is never a row. Every window resets at
  `billingCycleEnd` and lasts `billingCycleEnd - billingCycleStart`. There is no weekly window.
- **Plan and label**: the plan is the response's `membershipType`, else the editor's cached
  `cursorAuth/stripeMembershipType`. The account label is the editor's `cursorAuth/cachedEmail`,
  else the CLI config's `authInfo.email`. Neither is ever logged.

## Status mapping

| Situation | Reader error | Key shows |
| --- | --- | --- |
| No editor session and no CLI token | `NeedsAuth` | sign-in needed, reading cleared |
| Keychain refused the CLI token | `AccessDenied` | refused, reading kept |
| Keychain in dark wake / no UI possible | `CredentialExpired` | stale |
| CLI token's `exp` passed | `CredentialExpired` | stale |
| HTTP 401 / 403 | `NeedsAuth` (and the held CLI token is dropped) | sign-in needed |
| Any other non-2xx, 429 included | `BadResponse(status)` | `HTTP <status>` |
| Body is not a JSON object | `BadResponse(0)` | `HTTP 0` |
| Nothing metered | `NothingMetered` ("The free plan has nothing for Cursor to meter yet", or "Unlimited on the … plan — nothing to meter") | unsupported |

**Backoff**: Codenotch's Cursor has no 429 branch and no backoff of its own, so a 429 is an
ordinary `HTTP 429` error, exactly as there, and no hold-off deadline is written.
`RateLimitBackoffStyle` is not pinned. The configured `rateLimitBackoff` setting stands, as for
Claude and Antigravity, but this reader never raises `RateLimited`, so the setting has no effect
today.

**Presence**: the key says "not installed" unless one of these exists: the editor store, the CLI
config, `Cursor.app` in `/Applications` or `~/Applications`, `cursor-agent` on `PATH`, or a
`cursor-access-token` keychain item. The keychain check reads attributes only and never the secret.

## Differences from Codenotch

- No `/usr/bin/security` rescue for the keychain read. Codenotch's Cursor read has none either.
  There the read can prompt, but here interaction is always off, so a CLI-only machine whose
  keychain item does not trust this app shows "refused". The editor session, which most machines
  use, needs no keychain at all.
- No sign-in route (`Open Cursor` / `cursor-agent login` guidance): QuotaDeck has no sign-in
  button.
- `HttpClientTransport` does not follow redirects; Codenotch's `URLSession` does. If
  `cursor.com/api/usage-summary` ever starts redirecting, it shows as `HTTP 30x` here.
- Not verified against the live endpoint in this port. Every test runs on fixtures.

## Tests

`tests-readers/Cursor/` ports Codenotch's `Tests/CursorUsageTests.swift` (`CursorUsageTests`,
`CursorZeroUsageTests`, `CursorEnterpriseUsageTests`, `CursorCredentialsTests`; the fixtures are
verbatim) and adds reader, keychain and module tests on `FakeTransport`, `FakeClock`, the shared
`FakeKeychain` and a synthetic `state.vscdb` in a temp home.

The live test is skipped unless `QUOTADECK_LIVE_CURSOR=1`:

```bash
QUOTADECK_LIVE_CURSOR=1 dotnet test QuotaDeckPlugin/tests-readers/QuotaDeck.Readers.Tests.csproj \
  --filter FullyQualifiedName~CursorLiveTests
```

It asserts only that an `Ok` snapshot came back holding its headline window, and it prints only the
session source, status and window ids.
