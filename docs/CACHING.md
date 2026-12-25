# Caching and storage

This guide explains how BridgeBeats caches and stores lookup results, and how the separate genre
cache behaves. It is grounded in the current implementations
(`src/BridgeBeats.Core/Infrastructure/Cache/RedisMediaLinkCache.cs`,
`RedisGenreCache.cs`, and `src/BridgeBeats.Core/Infrastructure/Queue/RedisRequestDeduplicator.cs`).

## Two caches, different rules

BridgeBeats runs two distinct Redis-backed caches with different lifetime rules. Keep them straight:

- **Media-link cache** (`RedisMediaLinkCache`): indexes lookup results. Redis holds pointer keys to
  the durable record; the result body lives on the ATProto PDS. These keys expire on a TTL.
- **Genre cache** (`RedisGenreCache`): caches track and artist genres plus an artist-refresh queue.
  These keys have **no TTL** — they persist until overwritten.

## Media-link cache

### Architecture

The media-link cache is a two-tier system:

1. **Redis** holds derived lookup pointers (key → PDS record URI) and per-entry bookkeeping. It can
   be rebuilt from the PDS at any time.
2. **ATProto PDS** holds the durable `MediaLinkResult` body and is the source of truth.

On a hit, Redis resolves a lookup key to a record URI, and the body is fetched from the PDS.

### Configuration

The relevant settings live under the `BridgeBeats` configuration section:

| Setting | Default | Effect |
|---|---|---|
| `ATProtoIdentifier` | — | The ATProto handle or DID that posts records. |
| `ATProtoPassword` | — | The ATProto password or app password. Use an app password. |
| `CacheDays` | `7` (Web) / `30` (Maintenance) | Pointer lifetime and freshness window, in days. |
| `BootstrapIntervalHours` | `6` (Maintenance) | Hours between Maintenance PDS-to-Redis cache bootstrap/TTL-refresh passes. Must be positive and strictly less than `0.40 * CacheDays * 24`. |
| `RedisConnectionString` | — | Redis connection (supplied by Aspire in development). |
| `RefreshIntervalHours` | `6` (Maintenance) | Hours between stale-cache refresh sweeps in the Maintenance worker. |
| `MaxRecordsPerRun` | `500` (Maintenance) | Maximum stale records re-enqueued per refresh sweep in the Maintenance worker. |

`CacheDays` defaults to `7` in `src/BridgeBeats.Web/Configuration/AppSettings.cs` and `30` in
`src/BridgeBeats.Worker.Maintenance/Program.cs`; `BootstrapIntervalHours`, `RefreshIntervalHours`,
and `MaxRecordsPerRun` are Maintenance worker settings defined in
`src/BridgeBeats.Worker.Maintenance/Program.cs`. At Maintenance startup, `BootstrapIntervalHours` is
validated to be positive and strictly below `0.40 * CacheDays * 24` (the minimum per-record jittered
TTL refresh threshold) so the configured timer period does not exceed the shortest `40%`
remaining-TTL window (leave extra margin in practice for pass runtime and transient failures). Use an
ATProto app password rather than your main account password.

### Stale-cache refresh sweep

The `StaleCacheRefreshBackgroundService` (in `BridgeBeats.Worker.Maintenance`) runs on a
periodic timer, defaulting to every 6 hours (`RefreshIntervalHours`). Each run queries Redis for
the oldest stale or expired media-link records and re-enqueues up to `MaxRecordsPerRun` of them at
bulk priority. The provider workers process these lookups and write refreshed records back to the
PDS, after which the cache pointer TTLs are renewed. This sweep causes the cache to converge toward
fresh data without requiring a lookup request to trigger revalidation.

Set `REFRESH_INTERVAL_HOURS` and `MAX_RECORDS_PER_RUN` in `.env` (or the corresponding
`BridgeBeats:RefreshIntervalHours` / `BridgeBeats:MaxRecordsPerRun` configuration keys) to tune
throughput and frequency for your deployment volume.

### Redis key patterns

`RedisMediaLinkCache` writes these pointer and bookkeeping keys (the literal prefixes are constants
in the class):

| Key pattern | Holds | Example |
|---|---|---|
| `lookup:isrc:{ISRC}` | Record URI, keyed by sanitized canonical uppercase ISRC | `lookup:isrc:USRC17607839` |
| `lookup:upc:{UPC}` | Record URI, keyed by sanitized canonical uppercase UPC | `lookup:upc:00602537518357` |
| `lookup:url:{urlHash}` | Record URI, keyed by hashed input URL | `lookup:url:abc123...` |
| `lookup:card:{cardId}` | Record URI, keyed by URI-derived card id (plus canonical generated card id for historical URIs) | `lookup:card:xyz789` |
| `lookup:provider:{provider}:{id}` | Record URI, keyed by provider and provider id | `lookup:provider:Spotify:track123` |
| `lookup:metadata:{metadataHash}` | Record URI, keyed by hashed title/artist | `lookup:metadata:def456...` |
| `meta:{rkey}` | Per-entry bookkeeping (JSON: rkey, cardId, recordUri, indexVersion, createdAt, lastLookedUpAt) | `meta:track:USRC17607839` |
| `keys:{rkey}` | Set of all keys owned by an entry, for refresh and cleanup | `keys:track:USRC17607839` |

Every key owned by an entry shares a TTL of `CacheDays` and is recorded in the entry's
`keys:{rkey}` set so the whole set can be refreshed or removed together.

### Lookup flow

`RedisMediaLinkCache` exposes one method per lookup strategy
(`TryGetCachedResultByISRCAsync`, `...ByUPCAsync`, `...ByMetadataAsync`,
`...ByProviderIdAsync`, `...ByCardIdAsync`, and `TryGetCachedResultAsync` for the input URL). Each:

1. Hashes or normalizes the input into the matching pointer key.
2. Reads the pointer from Redis. On a hit, fetches the body from the PDS.
3. Returns the result, its record URI, and an `isStale` flag.

The ISRC and UPC lookups normalize external IDs to canonical uppercase ASCII (`[A-Z0-9-]`) via
`RecordKeyGenerator.TrySanitizeExternalId` before reading `lookup:isrc:{canonicalId}` or
`lookup:upc:{canonicalId}`. On a Redis pointer miss they fall back to probing the PDS directly in
order:

1. Canonical uppercase rkey first (`{track|album}:{canonicalId}`).
2. Only if the canonical probe returns null, distinct legacy rkey candidates in order: lowercase
   (`{track|album}:{canonicalId.ToLowerInvariant()}`) when different from `canonicalId`, followed by
   the case-preserved sanitized input (`RecordKeyGenerator.TrySanitizeExternalIdPreservingCase`) when
   different from both uppercase and lowercase.
3. When any candidate hits on the PDS, `AddInputLinksCoreAsync(recordUri, result, forceRebuild: true)`
   force-rebuilds all Redis lookup pointers for the matched `recordUri` (even if `meta:{rkey}` still
   has remaining TTL above its refresh threshold). That preserves any historical PDS URI `rkey` while
   writing the canonical uppercase `lookup:isrc:{canonicalId}` / `lookup:upc:{canonicalId}` pointer
   so subsequent lookups resolve directly in Redis without repeating the PDS fallback.

### Staleness

`CheckRecordFreshness` marks a record stale on age alone: the record is stale when its `lookedUpAt`
timestamp is older than `CacheDays`. Nothing else drives the freshness check.

Partiality does not affect cache freshness. Interactive lookups may publish an interim PDS result
while secondary provider legs are outstanding so their synchronous waiters can receive available
links. The terminal write replaces that interim body once every leg reaches a terminal state.

Maintenance refreshes are different: a pending refresh context suppresses all interim PDS writes.
The saga still records each provider leg independently, and only failed legs are retried. Once all
legs are terminal, one refresh write preserves every successful sibling result even if another
provider exhausted its retries. Only a refresh with no successful provider result is promoted to the
unresolved-review workflow. Thus one provider outage neither discards other providers nor causes an
incomplete refresh body to replace the currently served record.

### Storage flow

Storing and indexing a result proceeds in two stages:

1. The saga coordinator writes the result body to the ATProto PDS first via
   `ATProtoStorageService.StoreMediaLinkResultAsync`, using a deterministic rkey (the durable step).
2. The coordinator then calls `RedisMediaLinkCache.IndexResultAsync`, which removes any stale lookup
   keys recorded under `keys:{rkey}` and rebuilds the full pointer set (`forceRebuild: true`) using
   the authoritative `rkey` extracted from `at://{did}/{collection}/{rkey}` (falling back to
   `RecordKeyGenerator.GenerateRkey` if the URI is not a valid three-segment AT-URI):
   - **Dual `lookup:card:` indexing for historical URIs**: always writes `lookup:card:{GenerateCardId(rkey)}`
     for the URI `rkey`, and when `RecordKeyGenerator.TryGenerateRkey(result, out generatedRkey)`
     produces a canonical `rkey` that differs from the URI `rkey` (such as historical `track:---` or
     lowercase `track:usrc12345678` records), also writes `lookup:card:{GenerateCardId(generatedRkey)}`
     pointing to the same `recordUri` so both legacy card links and newly minted
     `OpenGraphCardService` share links resolve from Redis after restarts.
   - `lookup:url:` pointers for every input and provider URL.
   - Canonical uppercase ISRC or UPC pointers per provider (`lookupResult.IsAlbum ?? rkey.StartsWith("album:")`
     chooses `lookup:upc:` vs `lookup:isrc:`, so explicit `true`/`false` wins per provider while
     `IsAlbum == null` inherits the record's own `album:` or `track:` kind).
   - Title/artist metadata pointers and provider-id pointers.
   - The `keys:{rkey}` tracking set, and finally `meta:{rkey}` (stamped with `indexVersion: 2`) last
     as the commit marker.

During periodic cache bootstrap (`AddInputLinksAsync`, `forceRebuild: false`), extracting the
authoritative `rkey` directly from `recordUri` preserves historical PDS record keys and card IDs:

- **Steady-state jittered TTL refresh (`indexVersion >= 2`)**: when `meta:{rkey}` already exists with
  the same `recordUri` and current `indexVersion`, and its remaining TTL is at or above the record's
  deterministic refresh threshold—jittered uniformly across 40%–60% of `CacheDays` via a SHA-256 hash
  of `rkey` so bootstrap `EXPIRE` refreshes spread across runs instead of spiking on one
  pass—`AddInputLinksAsync` skips all writes and `EXPIRE` commands. Once the remaining TTL drops
  below that threshold (or if `meta:{rkey}` has no TTL), it refreshes the secondary keys and
  `keys:{rkey}` in a pipelined batch followed by `meta:{rkey}`, falling back to an ownership-safe
  pointer rebuild if the tracking set or any tracked key is missing.
- **Ownership-safe conditional pointer writes**: whenever a non-forced bootstrap or partial-repair
  pass (`forceRebuild: false`) writes secondary lookup pointers, each key is updated via an atomic
  Lua script that writes/refreshes the key only if it is currently absent or already points to the
  same `recordUri`. Keys owned by a different record URI are neither overwritten nor recorded in
  `keys:{rkey}`, preventing an older record's repair pass from hijacking a shared URL, metadata, or
  provider pointer owned by a newer record. Explicit writes (`IndexResultAsync` and PDS-fallback
  repair, `forceRebuild: true`) continue to use unconditional `SET` to take ownership.
- **One-time `IndexVersion` migration (`indexVersion < 2`)**: legacy pre-v2 `meta:{rkey}` entries
  (including JSON written before `indexVersion` existed, which deserializes as `0`) bypass the TTL
  skip/refresh fast path even above the refresh threshold, snapshot `keys:{rkey}` and the raw
  `meta:{rkey}` value before rebuilding pointers, atomically check-and-delete any obsolete keys that
  still point to `recordUri` while `meta:{rkey}` remains unchanged, and atomically commit the
  replaced `keys:{rkey}` set and `indexVersion: 2` `meta:{rkey}` only if no concurrent
  `IndexResultAsync` upgraded `meta:{rkey}` in the meantime. Forced PDS-fallback repairs also clean
  up obsolete owned pointers from any pre-existing `keys:{rkey}` set.

### Record key generation

Record keys (rkeys) are deterministic, so the same logical content always maps to the same PDS
record and writes are idempotent (`src/BridgeBeats.Core/Infrastructure/Storage/RecordKeyGenerator.cs`):

- **With an external id**: `album:{sanitizedUPC}` or `track:{sanitizedISRC}`. The id is sanitized to
  canonical uppercase ASCII letters, digits, and hyphen (`[A-Z0-9-]`, at least one letter or digit,
  up to 506 characters) and used directly — it is not hashed.
- **Without a usable external id**: `metadata:{hash}`, where the hash is the first 16 characters of the
  lowercase base32 encoding of `SHA-256(title|artist|kind)`.

The card id is the lowercase base32 encoding of `SHA-256(rkey)`, truncated to 32 characters, which
keeps it URL-safe and case-insensitive.

### URL hashing and privacy

Input URLs are not stored on the PDS. They are normalized
(`LinkNormalizer.Normalize`, which strips scheme, host casing, `www.`, fragments, and
non-significant query parameters) and then hashed with `SHA-256`, encoded as lowercase base32
(`HashUtility.HashUrl`). Only that hash appears in Redis, under `lookup:url:{urlHash}`.

This keeps tracking-laden query parameters out of both Redis and the public ATProto network: the
cache can recognize a URL it has seen before without retaining the URL itself.

### Stale-while-revalidate

When a stale record is found, the cache returns it immediately and the caller can enqueue a
background refresh. A refresh writes a new PDS record and rebuilds the Redis pointers for the rkey,
so later requests get the refreshed data. This serves fast responses while keeping data current.

## Request deduplication

`RedisRequestDeduplicator` collapses concurrent identical lookups into a single in-flight request and
lets the others wait for its result. It uses SETNX for the lock and Redis Pub/Sub for completion
notification.

The request key is canonical: `GenerateRequestKey(type, value)` produces `{type-lower}:{value-upper}`
so duplicate lookups collapse to the same key.

The flow:

1. **Acquire** (`TryAcquireAsync`): the first caller sets `inflight:{requestKey}` with `NX` and a TTL,
   storing this process instance's id as the holder. It gets `Acquired = true`. A caller that finds
   the lock held gets `AlreadyInFlight = true` and a deduplication metric is recorded.
2. **Wait** (`WaitForCompletionAsync` / `WaitForFinalCompletionAsync`): a waiter subscribes to
   `complete:{requestKey}`, then re-checks durable state to close the race where the result was
   published before the subscription became active. Empty completion messages are ignored.
3. **Release** (`ReleaseAsync`): the owner deletes the lock only if it still owns it, then publishes
   the result URI on `complete:{requestKey}` so all waiters wake. Completion is published even when
   the release is denied, so waiters are never stranded.

This is what turns the asynchronous saga pipeline into a synchronous response for interactive
callers.

## ATProto storage format

Results are stored as custom AT Protocol records under the `link.bridgebeats.lookup` lexicon.

### Lexicon

The lexicon is defined in `src/BridgeBeats.Web/wwwroot/.well-known/atproto-lexicon/link.bridgebeats.lookup`
and served at `https://<your-domain>/.well-known/atproto-lexicon/link.bridgebeats.lookup`. See
[ATPROTO_LEXICON.md](ATPROTO_LEXICON.md) for setup.

### Record structure

The record `results` field is an **array** of provider results (not a map), each carrying a
`provider` string (`appleMusic`, `spotify`, or `tidal`), and the record carries a `lookedUpAt`
timestamp. This is the persisted shape and differs from the API response shape, which keys results
by provider — see [API.md](API.md).

```json
{
  "results": [
    {
      "provider": "spotify",
      "artist": "Artist Name",
      "title": "Track Title",
      "externalId": "USRC12345678",
      "url": "https://open.spotify.com/track/...",
      "artUrl": "https://i.scdn.co/image/...",
      "marketRegion": "us",
      "isAlbum": false
    }
  ],
  "lookedUpAt": "2025-01-19T23:00:00Z"
}
```

The lexicon requires `results` and `lookedUpAt`, allows 1–10 provider results, and requires
`provider`, `artist`, `title`, `url`, and `marketRegion` on each provider result.

## Genre cache

`RedisGenreCache` is a separate cache for track and artist genres, plus a per-provider artist-refresh
queue. Its keys have **no TTL**: the class stores data until it is explicitly overwritten.

### Key patterns

| Key pattern | Type | Holds |
|---|---|---|
| `genre:{provider}:{id}` | hash | A track's genres (a `genres` JSON array and an ISO-8601 `cachedAt`) |
| `artist-genre:{provider}:{id}` | hash | An artist's genres (same shape) |
| `track-artists:{provider}:{trackId}` | list | A track's artist ids |
| `artist-refresh-queue:{provider}` | sorted set | Artists awaiting a genre refresh, scored by enqueue time |

### Behavior

- **Track genres** (`GetGenresAsync`): on a miss for a Spotify track, genres are resolved on demand
  by merging the genres of the track's artists (via the `track-artists` mapping) and back-filling the
  track entry. For other providers a miss returns null.
- **Artist refresh queue**: `EnqueueArtistsForRefreshAsync` adds artist ids to the sorted set only if
  not already present, so a queued artist keeps its original position. `DequeueArtistsForRefreshAsync`
  pops the oldest entries first (lowest score). The queue drains FIFO.

Because these entries have no TTL, they accumulate until overwritten. Track and artist genre writes
replace the prior hash; track-artist mappings are replaced atomically within a transaction.

## Performance and scaling

- A Redis pointer read is O(1). The result body fetch is a PDS API call, so a cache hit is one Redis
  read plus one PDS fetch.
- Redis stores only derived pointers and bookkeeping, not result bodies, so its footprint per entry
  is small.
- Multiple application instances share one Redis cache. Request deduplication prevents duplicate
  provider calls across instances, and stale-while-revalidate minimizes provider load.

Verification needed: the order-of-magnitude latency figures and ATProto PDS rate limits that appeared
in earlier revisions of this guide were not confirmed against the current code or an authoritative
ATProto specification. Measure against a running system, and cite the ATProto PDS limits from the
provider's documentation, before stating specific numbers.

## Maintenance

### Refresh

A stale media-link record is served immediately and refreshed in the background. The refresh writes a
new PDS record and rebuilds the rkey's Redis pointers (old keys removed via the `keys:{rkey}` set
before new ones are written).

### Manual invalidation

Media-link cache keys expire on their `CacheDays` TTL. To remove an entry early, read its
`keys:{rkey}` set and delete the listed keys along with the `keys:{rkey}` and `meta:{rkey}` keys:

```bash
redis-cli
SMEMBERS keys:track:USRC17607839
# delete the keys returned, then:
DEL keys:track:USRC17607839 meta:track:USRC17607839
```

Genre-cache entries have no TTL; remove them explicitly by key when needed.

## Security

- Use ATProto app passwords, not the main account password.
- Store credentials in environment variables or a secret manager.
- Secure Redis in production (password, network restrictions, TLS).
- Only URL hashes are stored, so tracking parameters in input URLs are not exposed.
</content>
