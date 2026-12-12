# Muse reader

Port of Codenotch's Muse data path (`Sources/Providers/MuseLocalProvider.swift`,
`MuseUsage.swift`, `MuseCredentials.swift`) to the QuotaDeck reader contract.

- ProviderId `muse`, display name Muse, palette `0866FF` (Codenotch's `ProviderGlyph.meta`).
  `MuseModule` is found by the reader host's assembly scan; nothing else registers it.
- **Present** when `~/.local/share/muse/sessions` or `~/.config/muse/auth.json` exists
  (`MuseCredentials.anySourceExists`). Otherwise the key says "not installed". The probe never
  touches the keychain.

## What it reads

- **Credential** (`MuseCredentials.cs`): the API key the Muse CLI mints into the login keychain
  item `ai.meta.dev.credentials` / account `meta` (the item's JSON `api_key`). The newest item is
  enumerated without prompting and read by persistent reference with interaction off; a refusal is
  retried through `/usr/bin/security find-generic-password -a meta -s ai.meta.dev.credentials -w`,
  as the Claude and Antigravity readers do. The key is held in `CredentialCache<T>`, the in-memory
  sign-in cache (it never expires on a clock), until the server rejects it. QuotaDeck never
  signs in, refreshes or writes the key, and never logs it.
- **Quota** (`MuseReader.cs`, `MuseUsage.cs`): Meta publishes the 5-hour and weekly percentages in
  one place only, a `response.subscription_usage` frame inside a `/v1/responses` SSE stream. Each
  fetch sends `POST https://api.meta.ai/v1/responses` (`Accept: text/event-stream`, 15 s budget)
  with a one-word prompt, `max_output_tokens: 16`, `reasoning.effort: minimal`, model
  `muse-spark-1.3`, and keeps only that frame. **Each fetch spends one small metered request
  (~30 tokens).** Codenotch accepts that so the ring stays current, and QuotaDeck polls on the same
  default schedule. Windows: `window` (headline, "5-hour", its own duration) and `weekly` (7 days),
  percentages verbatim (over 100 stays over 100). A window at 99% used or more reads as 100%: the
  account already refuses calls there. A spent week blocks the headline through the base's
  `BlockingSpentWeek()`.
- **Account label**: `~/.config/muse/auth.json`, the `meta` provider's `user_email`, else its
  `user_full_name`. No other field of that file is read.
- **Not read**: the session logs. Codenotch adds them up into token activity under the quota, and
  `ProviderSnapshot` has no field for that, so the reader does not scan them. The parser and the
  incremental scanner (`MuseUsage.Samples`, `DailyBuckets`, `Summary`, `Windows`, `MuseUsageLog`)
  are ported and tested for the follow-up, the way the Codex reader keeps its reset-credit parser.

## HTTP mapping

401 → the held key is forgotten and the reading ages (`CredentialExpired` → stale); the next fetch
re-reads the CLI's re-minted key. 429 → `RateLimited`. Any other non-2xx → `BadResponse(status)`
(`HTTP 403` and so on). A 2xx stream without a decodable frame → `ApiError("unrecognized
subscription payload")`. Keychain: no item or an unreadable secret → `NeedsAuth`; a refusal the
rescue cannot get past → `AccessDenied` (not asked again while the item is unchanged); dark wake →
`CredentialExpired`.

## Rate-limit wait

Muse pins `RateLimitBackoffStyle` to `RateLimitBackoff.Flat`, whatever `config.json` says: every
429 waits `max(60 s, Retry-After)` with no doubling, matching `MuseLocalProvider.swift:106-108` on
current Codenotch `main` (the plugin README and core comments cite the same lines). As in Swift, the
hint is read as a plain number of seconds: an HTTP date is not a number there and falls to 60 s,
and a non-finite hint waits 60 s. The hold-off covers the whole read, so no request is spent while
it stands.

## Deliberate differences

- Codenotch's "Allow access…" machinery (`PromptPermission`, `KeychainRefusal`) is not ported: it
  exists for a button, and the keypad has none. The Claude reader leaves it out for the same reason.
- `SubscriptionPayload` splits the stream on `\n` and drops a trailing `\r`, as the Swift comment
  intends. Swift's own `String.split(separator: "\n")` treats `\r\n` as one character and would
  find no frame in a CRLF stream.
- Swift's day arithmetic takes a `Calendar`; the C# log aggregation takes a `TimeZoneInfo`, the
  only variable of a Gregorian calendar in those rules.

## Tests

`tests-readers/Muse/` ports Codenotch's `Tests/MuseUsageTests.swift` (log parsing, the incremental
scan on a temp directory, aggregation, SSE and quota parsing, secret and account parsing, the
keychain cache and the fetch) on the shared `FakeKeychain`, `FakeProcessRunner` and `FakeClock`,
with `MuseEndpoint` standing in for Swift's URLProtocol stub. Nothing touches the network or the
real keychain.

The live test is skipped unless `QUOTADECK_LIVE_MUSE=1`. It reads the real login keychain and
spends one metered request:

```bash
QUOTADECK_LIVE_MUSE=1 dotnet test QuotaDeckPlugin/tests-readers/QuotaDeck.Readers.Tests.csproj \
  --filter FullyQualifiedName~MuseLiveTests
```

It asserts only that both percentages came back. It prints nothing about the account.
