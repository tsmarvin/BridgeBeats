using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BridgeBeats.Contracts.DTOs;
using BridgeBeats.Contracts.Enums;
using BridgeBeats.Contracts.Interfaces;
using BridgeBeats.Core.Domain.Utilities;
using BridgeBeats.Core.Infrastructure.Logging;
using BridgeBeats.Core.Infrastructure.Storage;
using BridgeBeats.Core.Infrastructure.Utilities;
using StackExchange.Redis;

namespace BridgeBeats.Core.Infrastructure.Cache;

/// <summary>
/// Redis-backed implementation of <see cref="IMediaLinkCacheRepository"/> that uses Redis for lookup
/// indices and the ATProto PDS for persistent storage. Redis stores only the RecordUri pointers and
/// metadata; the actual <see cref="MediaLinkResult"/> body is retrieved from the PDS, which is the
/// source of truth.
/// </summary>
/// <remarks>
/// Each lookup key (<c>lookup:isrc:</c>, <c>lookup:upc:</c>, <c>lookup:url:</c>, <c>lookup:card:</c>,
/// <c>lookup:provider:</c>, <c>lookup:metadata:</c>) maps to a PDS record URI; the result body is
/// fetched from the PDS on a hit. Per-entry bookkeeping lives under <c>meta:{rkey}</c>
/// (JSON with CreatedAt, LastLookedUpAt, CardId, RecordUri, IndexVersion), and the full set of keys
/// owned by an entry is tracked under <c>keys:{rkey}</c> so they can be refreshed or removed together.
/// Because Redis stores only derived pointers, it can be rebuilt from the PDS at any time; the PDS is
/// the source of truth. Lookups return an <c>isStale</c> flag driven by the configured cache window.
/// </remarks>
public sealed partial class RedisMediaLinkCache : IMediaLinkCacheRepository {

    /// <summary>Redis connection used for all pointer operations.</summary>
    private readonly IConnectionMultiplexer _redis;

    /// <summary>ATProto storage used to read and write the durable result bodies.</summary>
    private readonly IATProtoStorageService _atprotoStorage;

    /// <summary>Logger for cache diagnostics.</summary>
    private readonly ILogger<RedisMediaLinkCache> _logger;

    /// <summary>Number of days a cached pointer lives and within which a record is considered fresh.</summary>
    private readonly int _cacheDays;

    /// <summary>The user's ATProto DID, used to build record URIs.</summary>
    private readonly string _userDID;

    /// <summary>Camel-case options used to serialize and deserialize cache metadata.</summary>
    private readonly JsonSerializerOptions _jsonOptions;

    // Key prefixes

    /// <summary>Pointer prefix keyed by ISRC. Literal value: <c>"lookup:isrc:"</c>.</summary>
    private const string LookupIsrcPrefix = "lookup:isrc:";

    /// <summary>Pointer prefix keyed by UPC. Literal value: <c>"lookup:upc:"</c>.</summary>
    private const string LookupUpcPrefix = "lookup:upc:";

    /// <summary>Pointer prefix keyed by hashed input URL. Literal value: <c>"lookup:url:"</c>.</summary>
    private const string LookupUrlPrefix = "lookup:url:";

    /// <summary>Pointer prefix keyed by card id. Literal value: <c>"lookup:card:"</c>.</summary>
    private const string LookupCardPrefix = "lookup:card:";

    /// <summary>Pointer prefix keyed by provider and provider id. Literal value: <c>"lookup:provider:"</c>.</summary>
    private const string LookupProviderPrefix = "lookup:provider:";

    /// <summary>Pointer prefix keyed by hashed title/artist metadata. Literal value: <c>"lookup:metadata:"</c>.</summary>
    private const string LookupMetadataPrefix = "lookup:metadata:";

    /// <summary>Prefix for per-entry metadata records. Literal value: <c>"meta:"</c>.</summary>
    private const string MetaPrefix = "meta:";

    /// <summary>Prefix for the set tracking all keys written for an entry. Literal value: <c>"keys:"</c>.</summary>
    private const string KeysPrefix = "keys:";

    /// <summary>Maximum permitted ATProto record-key length.</summary>
    private const int MaxAtProtoRkeyLength = 512;

    /// <summary>
    /// Schema version stamped into <c>meta:{rkey}</c> (<see cref="CacheEntryMetadata.IndexVersion"/>)
    /// so periodic bootstrap passes detect and migrate legacy pre-v2 Redis index entries once.
    /// </summary>
    internal const int CurrentIndexVersion = 2;

    /// <summary>Minimum per-record TTL refresh threshold as a fraction of configured cache expiry (40%).</summary>
    public const double MinRefreshThresholdFraction = 0.40;

    /// <summary>Maximum per-record TTL refresh threshold as a fraction of configured cache expiry (60%).</summary>
    internal const double MaxRefreshThresholdFraction = 0.60;

    /// <summary>
    /// Atomic Lua script used during non-forced bootstrap/repair indexing to write or refresh a
    /// secondary lookup pointer only when the key is currently absent or already points to the
    /// same <c>recordUri</c>, preventing older records from hijacking shared pointers owned by
    /// newer records.
    /// </summary>
    private const string SetPointerIfUnownedOrSameScript = """
        local cur = redis.call('get', KEYS[1])
        if not cur or cur == ARGV[1] then
            redis.call('set', KEYS[1], ARGV[1], 'PX', tonumber(ARGV[2]))
            return 1
        end
        return 0
        """;

    /// <summary>
    /// Atomic Lua script used during non-forced <see cref="CurrentIndexVersion"/> migration to
    /// write or refresh a secondary lookup pointer only when <c>meta:{rkey}</c> still matches the
    /// raw metadata snapshot read when migration began (returning <c>-1</c> if a concurrent write
    /// upgraded or deleted <c>meta:{rkey}</c>) AND the pointer is currently absent or already
    /// points to the same <c>recordUri</c>.
    /// </summary>
    private const string SetPointerIfUnownedOrSameAndMetaUnchangedScript = """
        if redis.call('get', KEYS[2]) ~= ARGV[3] then
            return -1
        end
        local cur = redis.call('get', KEYS[1])
        if not cur or cur == ARGV[1] then
            redis.call('set', KEYS[1], ARGV[1], 'PX', tonumber(ARGV[2]))
            return 1
        end
        return 0
        """;

    /// <summary>
    /// Atomic Lua script used during forced PDS-fallback repair to delete an obsolete secondary
    /// lookup key from a previous <c>keys:{rkey}</c> set only when the key still points to the
    /// repaired <c>recordUri</c>.
    /// </summary>
    private const string DeletePointerIfOwnedScript = """
        if redis.call('get', KEYS[1]) == ARGV[1] then
            return redis.call('del', KEYS[1])
        end
        return 0
        """;

    /// <summary>
    /// Atomic Lua script used during non-forced <see cref="CurrentIndexVersion"/> migration to
    /// delete an obsolete secondary lookup key from a previous <c>keys:{rkey}</c> set only when
    /// the key still points to the migrating <c>recordUri</c> AND <c>meta:{rkey}</c> still matches
    /// the raw metadata snapshot read when migration began (returning <c>-1</c> if a concurrent
    /// write already upgraded or removed <c>meta:{rkey}</c>).
    /// </summary>
    private const string DeletePointerIfOwnedAndMetaUnchangedScript = """
        if redis.call('get', KEYS[2]) ~= ARGV[2] then
            return -1
        end
        if redis.call('get', KEYS[1]) == ARGV[1] then
            return redis.call('del', KEYS[1])
        end
        return 0
        """;

    /// <summary>
    /// Atomic Lua script used at the end of a non-forced <see cref="CurrentIndexVersion"/>
    /// migration to replace <c>keys:{rkey}</c> and commit the upgraded <c>meta:{rkey}</c> JSON
    /// only when <c>meta:{rkey}</c> still matches the raw metadata snapshot read when migration
    /// began, ensuring a concurrent <see cref="IndexResultAsync"/> strictly wins.
    /// </summary>
    private const string CommitMigratedIndexScript = """
        if redis.call('get', KEYS[1]) ~= ARGV[1] then
            return 0
        end
        local ttlMs = tonumber(ARGV[3])
        redis.call('del', KEYS[2])
        for i = 4, #ARGV do
            redis.call('sadd', KEYS[2], ARGV[i])
        end
        redis.call('pexpire', KEYS[2], ttlMs)
        redis.call('set', KEYS[1], ARGV[2], 'PX', ttlMs)
        return 1
        """;

    /// <summary>
    /// Initializes a new instance of the <see cref="RedisMediaLinkCache"/> class.
    /// </summary>
    /// <param name="redis">The Redis connection multiplexer, used for pointer operations.</param>
    /// <param name="atprotoStorage">Service for storing and retrieving result bodies on the ATProto PDS.</param>
    /// <param name="logger">Logger for cache diagnostics.</param>
    /// <param name="cacheDays">Pointer lifetime and freshness window, in days. Must be positive.</param>
    /// <param name="userDID">The user DID (Decentralized Identifier) that posts the records to the PDS, used to build record URIs.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="redis"/>, <paramref name="atprotoStorage"/>, <paramref name="logger"/>, or <paramref name="userDID"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="cacheDays"/> is zero or negative.</exception>
    public RedisMediaLinkCache(
        IConnectionMultiplexer redis,
        IATProtoStorageService atprotoStorage,
        ILogger<RedisMediaLinkCache> logger,
        int cacheDays,
        string userDID
    ) {
        _redis = redis ?? throw new ArgumentNullException( nameof( redis ) );
        _atprotoStorage = atprotoStorage ?? throw new ArgumentNullException( nameof( atprotoStorage ) );
        _logger = logger ?? throw new ArgumentNullException( nameof( logger ) );
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual( cacheDays, 0 );
        _cacheDays = cacheDays;
        _userDID = userDID ?? throw new ArgumentNullException( nameof( userDID ) );
        _jsonOptions = new JsonSerializerOptions {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };
    }

    /// <summary>
    /// Looks up a cached result by input URL.
    /// </summary>
    /// <param name="inputLink">The input link to look up.</param>
    /// <returns>
    /// The result, its PDS record URI, and a staleness flag, or null when no pointer exists or the
    /// link is blank.
    /// </returns>
    /// <remarks>The URL is hashed to form the pointer key <c>lookup:url:{hash}</c>.</remarks>
    public async Task<(MediaLinkResult result, string recordUri, bool isStale)?> TryGetCachedResultAsync( string inputLink ) {
        if (string.IsNullOrWhiteSpace( inputLink )) { return null; }

        IDatabase db = _redis.GetDatabase( );
        string urlHash = HashUtility.HashUrl( inputLink );
        string key = $"{LookupUrlPrefix}{urlHash}";

        RedisValue recordUri = await db.StringGetAsync( key );
        return recordUri.IsNullOrEmpty
            ? null
            : await GetResultFromPdsAsync( recordUri.ToString( ) );
    }

    /// <summary>
    /// Looks up a cached result by ISRC (track code).
    /// </summary>
    /// <param name="isrc">The ISRC to look up; sanitized to canonical uppercase for the key.</param>
    /// <returns>The result, its record URI, and a staleness flag, or null when not found or unusable.</returns>
    /// <remarks>
    /// On a Redis pointer miss this falls back to querying the PDS directly by canonical uppercase
    /// external id first and legacy lowercase/original-case rkeys second, re-indexing the record under
    /// its canonical uppercase Redis pointer on hit.
    /// </remarks>
    public async Task<(MediaLinkResult result, string recordUri, bool isStale)?> TryGetCachedResultByISRCAsync( string isrc ) {
        if (!RecordKeyGenerator.TrySanitizeExternalId( isrc, out string canonicalId )) { return null; }

        IDatabase db = _redis.GetDatabase( );
        string key = $"{LookupIsrcPrefix}{canonicalId}";

        RedisValue recordUri = await db.StringGetAsync( key );

        // If not in Redis, probe the PDS using canonical uppercase first and legacy case fallbacks second
        return recordUri.IsNullOrEmpty
            ? await TryGetFromPdsByExternalIdAsync( canonicalId, isrc, isAlbum: false )
            : await GetResultFromPdsAsync( recordUri.ToString( ) );
    }

    /// <summary>
    /// Looks up a cached result by UPC (album code).
    /// </summary>
    /// <param name="upc">The UPC to look up; sanitized to canonical uppercase for the key.</param>
    /// <returns>The result, its record URI, and a staleness flag, or null when not found or unusable.</returns>
    /// <remarks>
    /// On a Redis pointer miss this falls back to querying the PDS directly by canonical uppercase
    /// external id first and legacy lowercase/original-case rkeys second, treating the lookup as an album.
    /// </remarks>
    public async Task<(MediaLinkResult result, string recordUri, bool isStale)?> TryGetCachedResultByUPCAsync( string upc ) {
        if (!RecordKeyGenerator.TrySanitizeExternalId( upc, out string canonicalId )) { return null; }

        IDatabase db = _redis.GetDatabase( );
        string key = $"{LookupUpcPrefix}{canonicalId}";

        RedisValue recordUri = await db.StringGetAsync( key );

        // If not in Redis, probe the PDS using canonical uppercase first and legacy case fallbacks second
        return recordUri.IsNullOrEmpty
            ? await TryGetFromPdsByExternalIdAsync( canonicalId, upc, isAlbum: true )
            : await GetResultFromPdsAsync( recordUri.ToString( ) );
    }

    /// <summary>
    /// Looks up a cached result by title and artist metadata.
    /// </summary>
    /// <param name="title">The title component (may be blank if artist is supplied).</param>
    /// <param name="artist">The artist component (may be blank if title is supplied).</param>
    /// <returns>The result, its record URI, and a staleness flag, or null when not found or both inputs are blank.</returns>
    /// <remarks>
    /// The title and artist are lower-cased, trimmed, joined with a pipe, and SHA-256/Base32-hashed
    /// to form the pointer key <c>lookup:metadata:{hash}</c>.
    /// </remarks>
    public async Task<(MediaLinkResult result, string recordUri, bool isStale)?> TryGetCachedResultByMetadataAsync( string title, string artist ) {
        if (string.IsNullOrWhiteSpace( title ) && string.IsNullOrWhiteSpace( artist )) { return null; }

        IDatabase db = _redis.GetDatabase( );
        string metadataKey = $"{title?.Trim().ToLowerInvariant() ?? ""}|{artist?.Trim().ToLowerInvariant() ?? ""}";
        string metadataHash = HashUtility.ComputeSha256Base32( metadataKey );
        string key = $"{LookupMetadataPrefix}{metadataHash}";

        RedisValue recordUri = await db.StringGetAsync( key );
        return recordUri.IsNullOrEmpty
            ? null
            : await GetResultFromPdsAsync( recordUri.ToString( ) );
    }

    /// <summary>
    /// Looks up a cached result by a provider's own id.
    /// </summary>
    /// <param name="providerId">The provider-specific id; trimmed for the key.</param>
    /// <param name="provider">The provider that owns the id.</param>
    /// <param name="isAlbum">Whether the id refers to an album. Currently informational only.</param>
    /// <returns>The result, its record URI, and a staleness flag, or null when not found.</returns>
    /// <remarks>The pointer key is <c>lookup:provider:{provider}:{providerId}</c>.</remarks>
    public async Task<(MediaLinkResult result, string recordUri, bool isStale)?> TryGetCachedResultByProviderIdAsync(
        string providerId,
        SupportedProviders provider,
        bool isAlbum
    ) {
        if (string.IsNullOrWhiteSpace( providerId )) { return null; }

        IDatabase db = _redis.GetDatabase( );
        string key = $"{LookupProviderPrefix}{provider}:{providerId.Trim()}";

        RedisValue recordUri = await db.StringGetAsync( key );
        return recordUri.IsNullOrEmpty
            ? null
            : await GetResultFromPdsAsync( recordUri.ToString( ) );
    }

    /// <summary>
    /// Looks up a cached result by shareable card id.
    /// </summary>
    /// <param name="cardId">The card id; trimmed and lower-cased for the key.</param>
    /// <returns>The result, its record URI, and a staleness flag, or null when not found.</returns>
    /// <remarks>The pointer key is <c>lookup:card:{cardId}</c>.</remarks>
    public async Task<(MediaLinkResult result, string recordUri, bool isStale)?> TryGetCachedResultByCardIdAsync( string cardId ) {
        if (string.IsNullOrWhiteSpace( cardId )) { return null; }

        IDatabase db = _redis.GetDatabase( );
        string key = $"{LookupCardPrefix}{cardId.Trim().ToLowerInvariant()}";

        RedisValue recordUri = await db.StringGetAsync( key );
        return recordUri.IsNullOrEmpty
            ? null
            : await GetResultFromPdsAsync( recordUri.ToString( ) );
    }

    /// <summary>
    /// Indexes an already-stored result by its <paramref name="recordUri"/>, (re)building all
    /// Redis lookup pointers. Does NOT write the result body to the PDS.
    /// </summary>
    /// <param name="result">The result whose lookup keys are indexed.</param>
    /// <param name="recordUri">The AT-URI of the already-stored PDS record.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>A task that completes when the Redis pointers have been (re)built.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="result"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="recordUri"/> is null, empty, or whitespace, or when <paramref name="result"/> has no provider results.</exception>
    public async Task IndexResultAsync( MediaLinkResult result, string recordUri, CancellationToken cancellationToken = default ) {
        ArgumentNullException.ThrowIfNull( result );
        ArgumentException.ThrowIfNullOrWhiteSpace( recordUri );
        if (result.Results.Count == 0) {
            throw new ArgumentException( "MediaLinkResult must contain at least one provider result", nameof( result ) );
        }

        try {
            string rkey = ResolveRkey( recordUri, result );

            // Remove old lookup keys before adding new ones (explicit cleanup on refresh)
            await RemoveExistingLookupKeysAsync( rkey );

            // Add lookup indices to Redis, bypassing meta TTL gating on explicit re-index
            await AddInputLinksCoreAsync( recordUri, result, forceRebuild: true );

            if (_logger.IsEnabled( LogLevel.Information )) {
                string sanitizedRkey = rkey.SanitizeForLogging( );
                string sanitizedRecordUri = recordUri.SanitizeForLogging( );
                LogCachedResult( _logger, sanitizedRkey, sanitizedRecordUri );
            }
        } catch (Exception ex) {
            LogCacheError( _logger, ex );
            throw;
        }
    }

    /// <summary>
    /// Builds the full set of Redis lookup pointers for a result, all pointing at one PDS record URI.
    /// </summary>
    /// <param name="recordUri">The PDS record URI the pointers should reference.</param>
    /// <param name="result">The result whose links, ids, and metadata become pointers.</param>
    /// <returns>A task that completes once all pointers and bookkeeping keys are written.</returns>
    /// <remarks>
    /// Extracts the authoritative <c>rkey</c> from three-segment <c>at://{did}/{collection}/{rkey}</c>
    /// URIs (falling back to <see cref="RecordKeyGenerator.GenerateRkey(MediaLinkResult)"/> otherwise),
    /// then conditionally writes a <c>lookup:card:</c> pointer for the URI <c>rkey</c> (plus a second
    /// <c>lookup:card:</c> pointer for <see cref="RecordKeyGenerator.TryGenerateRkey"/> when a
    /// historical URI <c>rkey</c> differs from the canonical generated key), URL pointers for every
    /// input and provider URL, canonical uppercase ISRC/UPC pointers using each provider's album flag
    /// (falling back to the record's <c>album:</c>/<c>track:</c> kind when <c>IsAlbum</c> is null),
    /// title/artist metadata pointers, provider-id pointers, the <c>keys:{rkey}</c> tracking set of
    /// owned keys, and finally the <c>meta:{rkey}</c> bookkeeping record (stamped with
    /// <see cref="CurrentIndexVersion"/>) as the commit marker. During non-forced bootstrap/repair
    /// passes, secondary pointers are written only when unowned or already owned by
    /// <paramref name="recordUri"/>, and legacy entries with <c>IndexVersion &lt; CurrentIndexVersion</c>
    /// migrate once and clean up obsolete keys still pointing to <paramref name="recordUri"/>.
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="result"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="recordUri"/> is blank or the result has no provider results.</exception>
    public Task AddInputLinksAsync( string recordUri, MediaLinkResult result )
        => AddInputLinksCoreAsync( recordUri, result, forceRebuild: false );

    /// <summary>
    /// Core implementation of <see cref="AddInputLinksAsync"/> with an optional
    /// <paramref name="forceRebuild"/> flag that bypasses the <c>meta:{rkey}</c> TTL short-circuit and
    /// unconditionally claims ownership of secondary pointers when repairing a missed pointer from the
    /// PDS or explicitly re-indexing a freshly stored record.
    /// </summary>
    /// <param name="recordUri">The PDS record URI the pointers should reference.</param>
    /// <param name="result">The result whose links, ids, and metadata become pointers.</param>
    /// <param name="forceRebuild">
    /// <see langword="true"/> to unconditionally write all pointers even if <c>meta:{rkey}</c> already
    /// exists above its refresh threshold; <see langword="false"/> to apply bootstrap TTL gating,
    /// <see cref="CurrentIndexVersion"/> migration, and ownership-safe conditional pointer writes.
    /// </param>
    /// <param name="cleanObsoleteTrackedKeys">
    /// When <see langword="true"/> alongside <paramref name="forceRebuild"/>, snapshots any existing
    /// <c>keys:{rkey}</c> set before writing and removes obsolete pointers still owned by
    /// <paramref name="recordUri"/> (used by PDS-fallback repair where
    /// <see cref="RemoveExistingLookupKeysAsync"/> has not already cleared <c>keys:{rkey}</c>).
    /// </param>
    /// <param name="guaranteedExternalIdKey">
    /// Optional canonical <c>lookup:isrc:</c> or <c>lookup:upc:</c> pointer key that triggered a
    /// PDS-fallback hit and must be written and tracked even if the stored PDS record body omits
    /// that external ID.
    /// </param>
    /// <returns>A task that completes once all pointers and bookkeeping keys are written or refreshed.</returns>
    private async Task AddInputLinksCoreAsync(
        string recordUri,
        MediaLinkResult result,
        bool forceRebuild,
        bool cleanObsoleteTrackedKeys = false,
        string? guaranteedExternalIdKey = null
    ) {
        ArgumentNullException.ThrowIfNull( result );
        if (string.IsNullOrWhiteSpace( recordUri )) {
            throw new ArgumentException( "Record URI cannot be null or empty", nameof( recordUri ) );
        }

        if (result.Results.Count == 0) {
            throw new ArgumentException( "MediaLinkResult must contain at least one provider result", nameof( result ) );
        }

        try {
            IDatabase db = _redis.GetDatabase( );
            string rkey = ResolveRkey( recordUri, result );
            string cardId = RecordKeyGenerator.GenerateCardId( rkey );
            TimeSpan expiry = TimeSpan.FromDays( _cacheDays );
            string metaKey = $"{MetaPrefix}{rkey}";
            string keysSetKey = $"{KeysPrefix}{rkey}";
            string? expectedMigrationMetaRaw = null;
            RedisValue[] priorTrackedKeys = [];

            if (!forceRebuild) {
                // Check if this record already exists in cache with the same RecordUri and current
                // index schema version. Legacy entries (IndexVersion < CurrentIndexVersion) bypass
                // the TTL skip/refresh fast path so they migrate once via ownership-safe rebuild.
                RedisValueWithExpiry existingMetaEntry = await db.StringGetWithExpiryAsync( metaKey );
                if (!existingMetaEntry.Value.IsNullOrEmpty) {
                    string rawExistingMeta = existingMetaEntry.Value.ToString( );
                    CacheEntryMetadata? existingMeta = JsonSerializer.Deserialize<CacheEntryMetadata>(
                        rawExistingMeta,
                        _jsonOptions
                    );

                    if (existingMeta?.RecordUri == recordUri) {
                        if (existingMeta.IndexVersion >= CurrentIndexVersion) {
                            TimeSpan refreshThreshold = ComputeRefreshThreshold( rkey, expiry );
                            if (existingMetaEntry.Expiry is { } remaining && remaining >= refreshThreshold) {
                                return;
                            }

                            bool allRefreshed = await RefreshTtlForRkeyAsync( db, rkey, metaKey, expiry );
                            if (allRefreshed) {
                                if (_logger.IsEnabled( LogLevel.Debug )) {
                                    string sanitizedRkey = rkey.SanitizeForLogging( );
                                    LogCacheEntryExists( _logger, sanitizedRkey );
                                }
                                return;
                            }
                        } else {
                            expectedMigrationMetaRaw = rawExistingMeta;
                            priorTrackedKeys = await db.SetMembersAsync( keysSetKey ) ?? [];
                        }
                    }
                }
            } else if (cleanObsoleteTrackedKeys) {
                priorTrackedKeys = await db.SetMembersAsync( keysSetKey ) ?? [];
            }

            // Track all keys we create/own for this rkey (for cleanup on refresh).
            // Include metaKey in the tracked set, but write metaKey last as the commit marker.
            List<string> allKeys = [metaKey];
            HashSet<string> ownedKeys = new( StringComparer.Ordinal ) { metaKey };
            HashSet<string> attemptedLookupKeys = new( StringComparer.Ordinal );

            // Store URI-derived card ID lookup, plus canonical generated card ID when historical
            // record URIs use a legacy rkey that differs from RecordKeyGenerator.TryGenerateRkey.
            if (!await TryWriteAndTrackLookupPointerAsync(
                db, $"{LookupCardPrefix}{cardId}", recordUri, expiry, forceRebuild,
                metaKey, expectedMigrationMetaRaw, attemptedLookupKeys, ownedKeys, allKeys )) {
                return;
            }

            if (RecordKeyGenerator.TryGenerateRkey( result, out string generatedRkey )
                && !string.Equals( generatedRkey, rkey, StringComparison.Ordinal )) {
                string generatedCardId = RecordKeyGenerator.GenerateCardId( generatedRkey );
                if (!await TryWriteAndTrackLookupPointerAsync(
                    db, $"{LookupCardPrefix}{generatedCardId}", recordUri, expiry, forceRebuild,
                    metaKey, expectedMigrationMetaRaw, attemptedLookupKeys, ownedKeys, allKeys )) {
                    return;
                }
            }

            // Store URL lookups (input links + service URLs)
            List<string> allUrls = [.. result.InputLinks];
            allUrls.AddRange( result.Results.Values
                .Where( static r => !string.IsNullOrWhiteSpace( r.URL ) )
                .Select( static r => r.URL ) );

            foreach (string url in allUrls.Where( static u => !string.IsNullOrWhiteSpace( u ) ).Distinct( )) {
                string urlHash = HashUtility.HashUrl( url );
                string urlKey = $"{LookupUrlPrefix}{urlHash}";
                if (!await TryWriteAndTrackLookupPointerAsync(
                    db, urlKey, recordUri, expiry, forceRebuild,
                    metaKey, expectedMigrationMetaRaw, attemptedLookupKeys, ownedKeys, allKeys )) {
                    return;
                }
            }

            // Store external ID lookups and metadata lookups.
            // Provider entries with IsAlbum == null inherit the record's own album/track kind.
            bool recordIsAlbum = rkey.StartsWith( "album:", StringComparison.Ordinal );
            foreach (MusicLookupResult lookupResult in result.Results.Values) {
                // External ID (ISRC or UPC) - skip unsanitizable IDs and honor per-provider album kind
                if (RecordKeyGenerator.TrySanitizeExternalId( lookupResult.ExternalId, out string sanitizedExternalId )) {
                    bool entryIsAlbum = lookupResult.IsAlbum ?? recordIsAlbum;
                    string prefix = entryIsAlbum ? LookupUpcPrefix : LookupIsrcPrefix;
                    string externalIdKey = $"{prefix}{sanitizedExternalId}";
                    if (!await TryWriteAndTrackLookupPointerAsync(
                        db, externalIdKey, recordUri, expiry, forceRebuild,
                        metaKey, expectedMigrationMetaRaw, attemptedLookupKeys, ownedKeys, allKeys )) {
                        return;
                    }
                }

                // Metadata lookup
                if (!string.IsNullOrWhiteSpace( lookupResult.Title ) || !string.IsNullOrWhiteSpace( lookupResult.Artist )) {
                    string metadataValue = $"{lookupResult.Title?.Trim( ).ToLowerInvariant( ) ?? ""}|{lookupResult.Artist?.Trim( ).ToLowerInvariant( ) ?? ""}";
                    if (metadataValue != "|") {
                        string metadataHash = HashUtility.ComputeSha256Base32( metadataValue );
                        string metadataLookupKey = $"{LookupMetadataPrefix}{metadataHash}";
                        if (!await TryWriteAndTrackLookupPointerAsync(
                            db, metadataLookupKey, recordUri, expiry, forceRebuild,
                            metaKey, expectedMigrationMetaRaw, attemptedLookupKeys, ownedKeys, allKeys )) {
                            return;
                        }
                    }
                }
            }

            // Ensure a PDS-fallback external-ID lookup always repairs the queried canonical pointer
            // even if the stored PDS record body omitted or changed that external ID.
            if (!string.IsNullOrEmpty( guaranteedExternalIdKey )) {
                if (!await TryWriteAndTrackLookupPointerAsync(
                    db, guaranteedExternalIdKey, recordUri, expiry, forceRebuild,
                    metaKey, expectedMigrationMetaRaw, attemptedLookupKeys, ownedKeys, allKeys )) {
                    return;
                }
            }

            // Store provider ID lookups
            foreach ((SupportedProviders provider, MusicLookupResult dto) in result.Results) {
                string? providerId = ExtractProviderIdFromUrl( provider, dto.URL );
                if (!string.IsNullOrWhiteSpace( providerId )) {
                    string providerKey = $"{LookupProviderPrefix}{provider}:{providerId}";
                    if (!await TryWriteAndTrackLookupPointerAsync(
                        db, providerKey, recordUri, expiry, forceRebuild,
                        metaKey, expectedMigrationMetaRaw, attemptedLookupKeys, ownedKeys, allKeys )) {
                        return;
                    }
                }
            }

            // Clean up obsolete keys from the prior tracking set (on non-forced IndexVersion
            // migration or forced PDS-fallback repair), deleting a key only if it still points to
            // recordUri (and, on non-forced migration, only if meta:{rkey} has not changed).
            if (priorTrackedKeys.Length > 0) {
                foreach (RedisValue previousKeyValue in priorTrackedKeys) {
                    string previousKey = previousKeyValue.ToString( );
                    if (string.IsNullOrEmpty( previousKey )
                        || ownedKeys.Contains( previousKey )
                        || attemptedLookupKeys.Contains( previousKey )
                        || string.Equals( previousKey, keysSetKey, StringComparison.Ordinal )) {
                        continue;
                    }

                    if (expectedMigrationMetaRaw is not null) {
                        RedisResult deleteResult = await db.ScriptEvaluateAsync(
                            DeletePointerIfOwnedAndMetaUnchangedScript,
                            [(RedisKey)previousKey, (RedisKey)metaKey],
                            [(RedisValue)recordUri, (RedisValue)expectedMigrationMetaRaw]
                        );
                        if (deleteResult is not null && !deleteResult.IsNull && (int)deleteResult == -1) {
                            // A concurrent write already upgraded or replaced meta:{rkey}; abort migration.
                            return;
                        }
                    } else {
                        _ = await db.ScriptEvaluateAsync(
                            DeletePointerIfOwnedScript,
                            [(RedisKey)previousKey],
                            [(RedisValue)recordUri]
                        );
                    }
                }
            }

            CacheEntryMetadata metadata = new( ) {
                Rkey = rkey,
                CardId = cardId,
                RecordUri = recordUri,
                IndexVersion = CurrentIndexVersion,
                CreatedAt = DateTime.UtcNow,
                LastLookedUpAt = DateTime.UtcNow
            };
            string serializedMetadata = JsonSerializer.Serialize( metadata, _jsonOptions );

            if (expectedMigrationMetaRaw is not null) {
                long ttlMilliseconds = Math.Max( 1L, (long)expiry.TotalMilliseconds );
                RedisValue[] commitArgs = new RedisValue[3 + allKeys.Count];
                commitArgs[0] = expectedMigrationMetaRaw;
                commitArgs[1] = serializedMetadata;
                commitArgs[2] = ttlMilliseconds;
                for (int i = 0; i < allKeys.Count; i++) {
                    commitArgs[3 + i] = allKeys[i];
                }

                RedisResult commitResult = await db.ScriptEvaluateAsync(
                    CommitMigratedIndexScript,
                    [(RedisKey)metaKey, (RedisKey)keysSetKey],
                    commitArgs
                );
                if (commitResult is null || commitResult.IsNull || (int)commitResult != 1) {
                    // A concurrent write already upgraded or replaced meta:{rkey}; leave its index intact.
                    return;
                }
            } else {
                // Store the set of all owned keys for this rkey (for cleanup on refresh)
                _ = await db.KeyDeleteAsync( keysSetKey );
                if (allKeys.Count > 0) {
                    RedisValue[] keyValues = [.. allKeys.Select( static k => (RedisValue)k )];
                    _ = await db.SetAddAsync( keysSetKey, keyValues );
                    _ = await db.KeyExpireAsync( keysSetKey, expiry );
                }

                // Store metadata last as the commit marker so meta:{rkey} never carries a fresh TTL
                // or CurrentIndexVersion unless all secondary lookup pointers and keys:{rkey} have
                // already been written.
                _ = await db.StringSetAsync( metaKey, serializedMetadata, expiry );
            }

            // Verify the meta key was actually written (spot check)
            RedisValue verifyValue = await db.StringGetAsync( metaKey );
            if (verifyValue.IsNullOrEmpty) {
                if (_logger.IsEnabled( LogLevel.Warning )) {
                    string sanitizedRkey = rkey.SanitizeForLogging( );
                    LogWriteVerificationFailed( _logger, sanitizedRkey );
                }
            }

            if (_logger.IsEnabled( LogLevel.Information )) {
                string sanitizedRkey = rkey.SanitizeForLogging( );
                string sanitizedCardId = cardId.SanitizeForLogging( );
                LogCreatedLookupEntries( _logger, sanitizedRkey, sanitizedCardId, allKeys.Count );
            }
        } catch (Exception ex) {
            LogAddInputLinksError( _logger, ex );
            throw;
        }
    }

    /// <summary>
    /// Writes a single secondary lookup pointer once per indexing pass and adds it to the record's
    /// tracked key set only when ownership is established (unconditionally when
    /// <paramref name="forceRebuild"/> is <see langword="true"/>, or conditionally via
    /// <see cref="SetPointerIfUnownedOrSameScript"/> /
    /// <see cref="SetPointerIfUnownedOrSameAndMetaUnchangedScript"/> when <see langword="false"/>).
    /// </summary>
    /// <param name="db">The Redis database to write to.</param>
    /// <param name="lookupKey">The secondary lookup pointer key to write.</param>
    /// <param name="recordUri">The PDS record URI being indexed.</param>
    /// <param name="expiry">The configured pointer TTL.</param>
    /// <param name="forceRebuild">Whether to overwrite an existing pointer owned by another record.</param>
    /// <param name="metaKey">The <c>meta:{rkey}</c> key used to guard concurrent migrations.</param>
    /// <param name="expectedMigrationMetaRaw">
    /// Raw <c>meta:{rkey}</c> JSON observed when a non-forced legacy migration began, or
    /// <see langword="null"/> outside migration.
    /// </param>
    /// <param name="attemptedLookupKeys">Set of secondary lookup keys already processed in this pass.</param>
    /// <param name="ownedKeys">Set of keys owned by <paramref name="recordUri"/> in this pass.</param>
    /// <param name="allKeys">Ordered list of keys to record under <c>keys:{rkey}</c>.</param>
    /// <returns>
    /// <see langword="true"/> when indexing may continue; <see langword="false"/> when a guarded
    /// migration detected that <paramref name="metaKey"/> changed concurrently and must abort.
    /// </returns>
    private static async Task<bool> TryWriteAndTrackLookupPointerAsync(
        IDatabase db,
        string lookupKey,
        string recordUri,
        TimeSpan expiry,
        bool forceRebuild,
        string metaKey,
        string? expectedMigrationMetaRaw,
        HashSet<string> attemptedLookupKeys,
        HashSet<string> ownedKeys,
        List<string> allKeys
    ) {
        if (!attemptedLookupKeys.Add( lookupKey )) {
            return true;
        }

        bool owned;
        if (forceRebuild) {
            _ = await db.StringSetAsync( lookupKey, recordUri, expiry );
            owned = true;
        } else if (expectedMigrationMetaRaw is not null) {
            long ttlMilliseconds = Math.Max( 1L, (long)expiry.TotalMilliseconds );
            RedisResult scriptResult = await db.ScriptEvaluateAsync(
                SetPointerIfUnownedOrSameAndMetaUnchangedScript,
                [(RedisKey)lookupKey, (RedisKey)metaKey],
                [(RedisValue)recordUri, (RedisValue)ttlMilliseconds, (RedisValue)expectedMigrationMetaRaw]
            );
            if (scriptResult is not null && !scriptResult.IsNull && (int)scriptResult == -1) {
                return false;
            }
            owned = scriptResult is not null && !scriptResult.IsNull && (int)scriptResult == 1;
        } else {
            long ttlMilliseconds = Math.Max( 1L, (long)expiry.TotalMilliseconds );
            RedisResult scriptResult = await db.ScriptEvaluateAsync(
                SetPointerIfUnownedOrSameScript,
                [(RedisKey)lookupKey],
                [(RedisValue)recordUri, (RedisValue)ttlMilliseconds]
            );
            owned = scriptResult is not null && !scriptResult.IsNull && (int)scriptResult == 1;
        }

        if (owned && ownedKeys.Add( lookupKey )) {
            allKeys.Add( lookupKey );
        }

        return true;
    }

    /// <summary>
    /// Extracts the authoritative record key (<c>rkey</c>) from a well-formed AT-URI
    /// (<c>at://{did}/{collection}/{rkey}</c>), falling back to
    /// <see cref="RecordKeyGenerator.GenerateRkey(MediaLinkResult)"/> when the URI does not match
    /// that three-segment shape or the extracted rkey exceeds 512 characters or contains
    /// whitespace, <c>'?'</c>, or <c>'#'</c>.
    /// </summary>
    /// <param name="recordUri">The PDS record URI being indexed.</param>
    /// <param name="result">The media-link result used as fallback when <paramref name="recordUri"/> is not a valid three-segment AT-URI.</param>
    /// <returns>The extracted or generated record key.</returns>
    private static string ResolveRkey( string recordUri, MediaLinkResult result ) {
        const string AtUriPrefix = "at://";
        string trimmedUri = recordUri.Trim( );
        if (trimmedUri.StartsWith( AtUriPrefix, StringComparison.Ordinal )) {
            string[] segments = trimmedUri[AtUriPrefix.Length..].Split( '/' );
            if (segments.Length == 3
                && IsValidUriSegment( segments[0] )
                && IsValidUriSegment( segments[1] )
                && IsValidExtractedRkey( segments[2] )) {
                return segments[2];
            }
        }

        return RecordKeyGenerator.GenerateRkey( result );
    }

    /// <summary>
    /// Checks that an AT-URI authority or collection segment is non-empty and contains no
    /// whitespace, query (<c>'?'</c>), or fragment (<c>'#'</c>) delimiters.
    /// </summary>
    /// <param name="segment">The URI segment to inspect.</param>
    /// <returns><see langword="true"/> when the segment is non-empty and delimiter-free.</returns>
    private static bool IsValidUriSegment( string segment )
        => segment.Length > 0 && !segment.Any( static c => char.IsWhiteSpace( c ) || c is '?' or '#' );

    /// <summary>
    /// Checks that an extracted AT-URI record key fits within 512 characters and contains no
    /// whitespace, query (<c>'?'</c>), or fragment (<c>'#'</c>) delimiters.
    /// </summary>
    /// <param name="rkey">The candidate rkey segment.</param>
    /// <returns><see langword="true"/> when <paramref name="rkey"/> has length 1..512 and is delimiter-free.</returns>
    private static bool IsValidExtractedRkey( string rkey )
        => rkey.Length is > 0 and <= MaxAtProtoRkeyLength
            && !rkey.Any( static c => char.IsWhiteSpace( c ) || c is '?' or '#' );

    /// <summary>
    /// Computes a deterministic per-record TTL refresh threshold uniformly distributed across
    /// <c>[0.40 * expiry, 0.60 * expiry]</c> using a SHA-256 hash of <paramref name="rkey"/>, so
    /// periodic bootstrap passes spread <c>EXPIRE</c> refreshes evenly across runs instead of
    /// synchronizing every entry onto a single pass.
    /// </summary>
    /// <param name="rkey">The record key to hash.</param>
    /// <param name="expiry">The full configured cache TTL.</param>
    /// <returns>The remaining-TTL threshold below which the entry should be refreshed.</returns>
    internal static TimeSpan ComputeRefreshThreshold( string rkey, TimeSpan expiry ) {
        ArgumentNullException.ThrowIfNull( rkey );

        long minTicks = (long)Math.Ceiling( expiry.Ticks * MinRefreshThresholdFraction );
        long maxTicks = (long)Math.Floor( expiry.Ticks * MaxRefreshThresholdFraction );
        if (maxTicks <= minTicks) {
            return TimeSpan.FromTicks( minTicks );
        }

        byte[] hash = SHA256.HashData( Encoding.UTF8.GetBytes( rkey ) );
        uint sample = BinaryPrimitives.ReadUInt32LittleEndian( hash );
        double ratio = sample / (double)uint.MaxValue;
        double fraction = MinRefreshThresholdFraction + ((MaxRefreshThresholdFraction - MinRefreshThresholdFraction) * ratio);
        long thresholdTicks = Math.Clamp( (long)Math.Round( expiry.Ticks * fraction ), minTicks, maxTicks );
        return TimeSpan.FromTicks( thresholdTicks );
    }

    /// <summary>
    /// Removes all existing lookup keys and <c>meta:{rkey}</c> for an rkey before adding new ones.
    /// Deleting <c>meta:{rkey}</c> unconditionally up front ensures any concurrent non-forced
    /// migration observes a changed/missing <c>meta:{rkey}</c> and aborts cleanly even when a
    /// legacy <c>keys:{rkey}</c> set was missing or omitted <c>meta:{rkey}</c>.
    /// </summary>
    /// <param name="rkey">The record key whose pointers should be removed.</param>
    /// <returns>A task that completes once the keys are deleted.</returns>
    /// <remarks>Reads the <c>keys:{rkey}</c> set to find every key written for the record, then deletes them all alongside <c>meta:{rkey}</c>.</remarks>
    private async Task RemoveExistingLookupKeysAsync( string rkey ) {
        IDatabase db = _redis.GetDatabase( );
        string keysSetKey = $"{KeysPrefix}{rkey}";
        string metaKey = $"{MetaPrefix}{rkey}";

        // Delete meta:{rkey} BEFORE reading keys:{rkey} so no concurrent non-forced migration can
        // write pointers or commit a new keys:{rkey} set between our snapshot and cleanup.
        _ = await db.KeyDeleteAsync( metaKey );

        RedisValue[] existingKeys = await db.SetMembersAsync( keysSetKey ) ?? [];
        if (existingKeys.Length > 0) {
            HashSet<string> uniqueKeys = new( StringComparer.Ordinal );
            foreach (RedisValue existingKey in existingKeys) {
                string keyStr = existingKey.ToString( );
                if (!string.IsNullOrEmpty( keyStr ) && !string.Equals( keyStr, metaKey, StringComparison.Ordinal )) {
                    _ = uniqueKeys.Add( keyStr );
                }
            }

            if (uniqueKeys.Count > 0) {
                RedisKey[] keysToDelete = [.. uniqueKeys.Select( static k => (RedisKey)k )];
                _ = await db.KeyDeleteAsync( keysToDelete );
            }
            _ = await db.KeyDeleteAsync( keysSetKey );

            if (_logger.IsEnabled( LogLevel.Debug )) {
                string sanitizedRkey = rkey.SanitizeForLogging( );
                LogRemovedLookupKeys( _logger, uniqueKeys.Count + 1, sanitizedRkey );
            }
        }
    }

    /// <summary>
    /// Refreshes the TTL for all secondary lookup keys associated with an rkey and the tracking set
    /// in a single pipelined Redis batch, then refreshes <paramref name="metaKey"/> last as the
    /// commit marker.
    /// </summary>
    /// <param name="db">The Redis database to operate on.</param>
    /// <param name="rkey">The record key whose pointers should have their TTL extended.</param>
    /// <param name="metaKey">The metadata key (<c>meta:{rkey}</c>) refreshed last after all secondary keys succeed.</param>
    /// <param name="expiry">The new TTL to apply.</param>
    /// <returns>
    /// <see langword="true"/> when at least one secondary key existed in the tracking set and every
    /// secondary key, the tracking set itself, and <paramref name="metaKey"/> had their TTLs
    /// refreshed; <see langword="false"/> when the tracking set was missing or any key had already
    /// expired or been evicted.
    /// </returns>
    private static async Task<bool> RefreshTtlForRkeyAsync(
        IDatabase db,
        string rkey,
        string metaKey,
        TimeSpan expiry
    ) {
        string keysSetKey = $"{KeysPrefix}{rkey}";
        RedisValue[] existingKeys = await db.SetMembersAsync( keysSetKey );

        if (existingKeys.Length == 0) {
            return false;
        }

        List<string> secondaryKeys = new( existingKeys.Length );
        foreach (RedisValue key in existingKeys) {
            string keyStr = key.ToString( );
            if (!string.Equals( keyStr, metaKey, StringComparison.Ordinal )) {
                secondaryKeys.Add( keyStr );
            }
        }

        if (secondaryKeys.Count == 0) {
            return false;
        }

        IBatch batch = db.CreateBatch( );
        Task<bool>[] expireTasks = new Task<bool>[secondaryKeys.Count + 1];

        for (int i = 0; i < secondaryKeys.Count; i++) {
            expireTasks[i] = batch.KeyExpireAsync( secondaryKeys[i], expiry );
        }

        // Also refresh TTL on the keys set itself before touching the meta commit marker
        expireTasks[secondaryKeys.Count] = batch.KeyExpireAsync( keysSetKey, expiry );

        batch.Execute( );
        bool[] results = await Task.WhenAll( expireTasks );
        if (!results.All( static refreshed => refreshed )) {
            return false;
        }

        return await db.KeyExpireAsync( metaKey, expiry );
    }

    /// <summary>
    /// Attempts to retrieve a result from the PDS by probing the canonical uppercase record URI
    /// first and distinct legacy lowercase/original-case record URIs second, force-rebuilding all
    /// Redis pointers for the matched record URI on hit.
    /// </summary>
    /// <param name="canonicalId">The canonical uppercase sanitized ISRC or UPC.</param>
    /// <param name="rawExternalId">The caller's raw ISRC or UPC input used to derive an original-case fallback candidate.</param>
    /// <param name="isAlbum">Whether the external id is a UPC (album) rather than an ISRC (track).</param>
    /// <returns>The result, record URI, and staleness flag, or null when the PDS has no matching record or an error occurs.</returns>
    private async Task<(MediaLinkResult result, string recordUri, bool isStale)?> TryGetFromPdsByExternalIdAsync(
        string canonicalId,
        string rawExternalId,
        bool isAlbum
    ) {
        try {
            string kindPrefix = isAlbum ? "album" : "track";
            string guaranteedLookupKey = $"{(isAlbum ? LookupUpcPrefix : LookupIsrcPrefix)}{canonicalId}";
            string canonicalUri = ATProtoUriHelper.BuildLookupRecordUri( _userDID, $"{kindPrefix}:{canonicalId}" );

            MediaLinkResult? pdsResult = await _atprotoStorage.GetMediaLinkResultAsync( canonicalUri );
            if (pdsResult != null) {
                // Populate Redis cache for future lookups, forcing a full pointer write so the
                // missed lookup:isrc: or lookup:upc: pointer is repaired and any legacy obsolete
                // pointers tracked under keys:{rkey} are cleaned up.
                await AddInputLinksCoreAsync(
                    canonicalUri,
                    pdsResult,
                    forceRebuild: true,
                    cleanObsoleteTrackedKeys: true,
                    guaranteedExternalIdKey: guaranteedLookupKey
                );
                return CheckRecordFreshness( pdsResult, canonicalUri );
            }

            // Only on canonical miss, probe distinct legacy rkey candidates in order:
            // (1) lowercase external ID, then (2) sanitized original-case external ID.
            List<string> legacyCandidateIds = new( 2 );
            string lowerId = canonicalId.ToLowerInvariant( );
            if (!string.Equals( lowerId, canonicalId, StringComparison.Ordinal )) {
                legacyCandidateIds.Add( lowerId );
            }

            if (RecordKeyGenerator.TrySanitizeExternalIdPreservingCase( rawExternalId, out string preservedCaseId )
                && !string.Equals( preservedCaseId, canonicalId, StringComparison.Ordinal )
                && !string.Equals( preservedCaseId, lowerId, StringComparison.Ordinal )) {
                legacyCandidateIds.Add( preservedCaseId );
            }

            foreach (string candidateId in legacyCandidateIds) {
                string candidateUri = ATProtoUriHelper.BuildLookupRecordUri( _userDID, $"{kindPrefix}:{candidateId}" );
                pdsResult = await _atprotoStorage.GetMediaLinkResultAsync( candidateUri );
                if (pdsResult != null) {
                    await AddInputLinksCoreAsync(
                        candidateUri,
                        pdsResult,
                        forceRebuild: true,
                        cleanObsoleteTrackedKeys: true,
                        guaranteedExternalIdKey: guaranteedLookupKey
                    );
                    return CheckRecordFreshness( pdsResult, candidateUri );
                }
            }
        } catch (Exception ex) {
            if (_logger.IsEnabled( LogLevel.Warning )) {
                string sanitizedExternalId = canonicalId.SanitizeForLogging( );
                LogPdsLookupFailed( _logger, ex, sanitizedExternalId );
            }
        }

        return null;
    }

    /// <summary>
    /// Retrieves a result body from the ATProto PDS by record URI and checks its freshness.
    /// </summary>
    /// <param name="recordUri">The PDS record URI to fetch.</param>
    /// <returns>
    /// The result, its record URI, and a staleness flag, or null when the record is absent on the
    /// PDS (it will be cleaned up on TTL expiry) or a fetch error occurs.
    /// </returns>
    private async Task<(MediaLinkResult result, string recordUri, bool isStale)?> GetResultFromPdsAsync( string recordUri ) {
        try {
            MediaLinkResult? result = await _atprotoStorage.GetMediaLinkResultAsync( recordUri );
            if (result != null) {
                if (_logger.IsEnabled( LogLevel.Debug )) {
                    string sanitizedRecordUri = recordUri.SanitizeForLogging( );
                    LogCacheHit( _logger, sanitizedRecordUri );
                }
                return CheckRecordFreshness( result, recordUri );
            }

            // Record not found on PDS - remove from Redis
            if (_logger.IsEnabled( LogLevel.Information )) {
                string sanitizedRecordUri = recordUri.SanitizeForLogging( );
                LogRecordNotFound( _logger, sanitizedRecordUri );
            }
        } catch (HttpRequestException ex) {
            LogHttpError( _logger, ex, ex.StatusCode );
        } catch (Exception ex) {
            LogPdsError( _logger, ex );
        }

        return null;
    }

    /// <summary>
    /// Checks if a result is stale based on the cache days configuration.
    /// </summary>
    /// <param name="result">The fetched result.</param>
    /// <param name="recordUri">The record URI it came from.</param>
    /// <returns>The result, its URI, and a staleness flag.</returns>
    /// <remarks>A record is stale when its last-looked-up time is older than the configured cache window.</remarks>
    private (MediaLinkResult result, string recordUri, bool isStale) CheckRecordFreshness(
        MediaLinkResult result,
        string recordUri
    ) {
        DateTime expirationDate = DateTime.UtcNow.AddDays( -_cacheDays );
        bool isStale = result.LookedUpAt < expirationDate;
        return (result, recordUri, isStale);
    }

    /// <summary>
    /// Extracts the provider-specific ID from a service URL using the shared parser utility,
    /// returning null on any parse failure.
    /// </summary>
    /// <param name="provider">The provider whose URL format to parse.</param>
    /// <param name="url">The URL to extract the id from.</param>
    /// <returns>The provider id, or null if it could not be extracted.</returns>
    private string? ExtractProviderIdFromUrl( SupportedProviders provider, string url ) {
        try {
            return ProviderUrlParser.ExtractId( provider, url );
        } catch (Exception ex) {
            LogExtractProviderIdFailed( _logger, ex, provider );
            return null;
        }
    }

    /// <summary>
    /// Metadata stored in Redis for a cache entry under <c>meta:{rkey}</c>, linking a record key and
    /// card id to a PDS record URI with timestamps.
    /// </summary>
    private sealed class CacheEntryMetadata {
        /// <summary>The record key this metadata describes.</summary>
        public string Rkey { get; set; } = string.Empty;

        /// <summary>The shareable card id for the entry.</summary>
        public string CardId { get; set; } = string.Empty;

        /// <summary>The PDS record URI the entry's pointers reference.</summary>
        public string RecordUri { get; set; } = string.Empty;

        /// <summary>
        /// Schema version of the Redis index layout written for this entry (<c>0</c> for legacy
        /// entries serialized before <c>indexVersion</c> existed).
        /// </summary>
        public int IndexVersion { get; set; }

        /// <summary>When the entry was first created.</summary>
        public DateTime CreatedAt { get; set; }

        /// <summary>When the entry was last looked up.</summary>
        public DateTime LastLookedUpAt { get; set; }
    }

    #region LoggerMessage Methods

    /// <summary>Logs that a result was cached on the PDS and indexed in Redis.</summary>
    /// <param name="logger">The logger to write to.</param>
    /// <param name="rkey">The sanitized record key.</param>
    /// <param name="recordUri">The sanitized PDS record URI.</param>
    [LoggerMessage(
        EventId = LogEventIds.Infrastructure.Cache.RedisMediaLinkCacheCachedResult,
        Level = LogLevel.Information,
        Message = "Cached result with rkey: {Rkey}, recordUri: {RecordUri}" )]
    internal static partial void LogCachedResult( ILogger logger, string rkey, string recordUri );

    /// <summary>Logs an error raised while caching a result.</summary>
    /// <param name="logger">The logger to write to.</param>
    /// <param name="ex">The exception.</param>
    [LoggerMessage(
        EventId = LogEventIds.Infrastructure.Cache.RedisMediaLinkCacheCacheError,
        Level = LogLevel.Error,
        Message = "Error while caching result" )]
    internal static partial void LogCacheError( ILogger logger, Exception ex );

    /// <summary>Logs that an entry already existed for the record, so only its TTL was refreshed.</summary>
    /// <param name="logger">The logger to write to.</param>
    /// <param name="rkey">The sanitized record key.</param>
    [LoggerMessage(
        EventId = LogEventIds.Infrastructure.Cache.RedisMediaLinkCacheEntryExists,
        Level = LogLevel.Debug,
        Message = "Cache entry already exists for rkey: {Rkey}, refreshed TTL" )]
    internal static partial void LogCacheEntryExists( ILogger logger, string rkey );

    /// <summary>Logs that the post-write verification could not find the meta key.</summary>
    /// <param name="logger">The logger to write to.</param>
    /// <param name="rkey">The sanitized record key.</param>
    [LoggerMessage(
        EventId = LogEventIds.Infrastructure.Cache.RedisMediaLinkCacheWriteVerificationFailed,
        Level = LogLevel.Error,
        Message = "Redis write verification FAILED for rkey: {Rkey} - meta key not found after write!" )]
    internal static partial void LogWriteVerificationFailed( ILogger logger, string rkey );

    /// <summary>Logs that the lookup pointers for a record were created.</summary>
    /// <param name="logger">The logger to write to.</param>
    /// <param name="rkey">The sanitized record key.</param>
    /// <param name="cardId">The sanitized card id.</param>
    /// <param name="keyCount">Number of pointer keys written.</param>
    [LoggerMessage(
        EventId = LogEventIds.Infrastructure.Cache.RedisMediaLinkCacheCreatedLookupEntries,
        Level = LogLevel.Information,
        Message = "Created Redis lookup entries for rkey: {Rkey}, cardId: {CardId}, {KeyCount} keys" )]
    internal static partial void LogCreatedLookupEntries( ILogger logger, string rkey, string cardId, int keyCount );

    /// <summary>Logs an error raised while adding input-link pointers.</summary>
    /// <param name="logger">The logger to write to.</param>
    /// <param name="ex">The exception.</param>
    [LoggerMessage(
        EventId = LogEventIds.Infrastructure.Cache.RedisMediaLinkCacheAddInputLinksError,
        Level = LogLevel.Error,
        Message = "Error while adding input links to Redis cache" )]
    internal static partial void LogAddInputLinksError( ILogger logger, Exception ex );

    /// <summary>Logs that existing lookup keys were removed before re-indexing.</summary>
    /// <param name="logger">The logger to write to.</param>
    /// <param name="keyCount">Number of keys removed.</param>
    /// <param name="rkey">The sanitized record key.</param>
    [LoggerMessage(
        EventId = LogEventIds.Infrastructure.Cache.RedisMediaLinkCacheRemovedLookupKeys,
        Level = LogLevel.Information,
        Message = "Removed {KeyCount} existing lookup keys for rkey: {Rkey}" )]
    internal static partial void LogRemovedLookupKeys( ILogger logger, int keyCount, string rkey );

    /// <summary>Logs that the PDS fallback lookup by external id failed.</summary>
    /// <param name="logger">The logger to write to.</param>
    /// <param name="ex">The exception.</param>
    /// <param name="externalId">The sanitized external id.</param>
    [LoggerMessage(
        EventId = LogEventIds.Infrastructure.Cache.RedisMediaLinkCachePdsLookupFailed,
        Level = LogLevel.Warning,
        Message = "Failed to retrieve result from PDS by external ID: {ExternalId}" )]
    internal static partial void LogPdsLookupFailed( ILogger logger, Exception ex, string externalId );

    /// <summary>Logs a cache hit on a record URI.</summary>
    /// <param name="logger">The logger to write to.</param>
    /// <param name="recordUri">The sanitized record URI.</param>
    [LoggerMessage(
        EventId = LogEventIds.Infrastructure.Cache.RedisMediaLinkCacheCacheHit,
        Level = LogLevel.Information,
        Message = "Cache hit for RecordUri: {RecordUri}" )]
    internal static partial void LogCacheHit( ILogger logger, string recordUri );

    /// <summary>Logs that a pointed-to record was missing on the PDS (it will clear on TTL expiry).</summary>
    /// <param name="logger">The logger to write to.</param>
    /// <param name="recordUri">The sanitized record URI.</param>
    [LoggerMessage(
        EventId = LogEventIds.Infrastructure.Cache.RedisMediaLinkCacheRecordNotFound,
        Level = LogLevel.Warning,
        Message = "Record not found on PDS, will be cleaned up on TTL expiry: {RecordUri}" )]
    internal static partial void LogRecordNotFound( ILogger logger, string recordUri );

    /// <summary>Logs an HTTP error raised while fetching a cached result from the PDS.</summary>
    /// <param name="logger">The logger to write to.</param>
    /// <param name="ex">The exception.</param>
    /// <param name="statusCode">The HTTP status code, if available.</param>
    [LoggerMessage(
        EventId = LogEventIds.Infrastructure.Cache.RedisMediaLinkCacheHttpError,
        Level = LogLevel.Error,
        Message = "HTTP error while trying to get cached result, StatusCode: {StatusCode}" )]
    internal static partial void LogHttpError( ILogger logger, Exception ex, HttpStatusCode? statusCode );

    /// <summary>Logs a non-HTTP error raised while fetching a cached result from the PDS.</summary>
    /// <param name="logger">The logger to write to.</param>
    /// <param name="ex">The exception.</param>
    [LoggerMessage(
        EventId = LogEventIds.Infrastructure.Cache.RedisMediaLinkCachePdsError,
        Level = LogLevel.Error,
        Message = "Error while trying to get cached result from PDS" )]
    internal static partial void LogPdsError( ILogger logger, Exception ex );

    /// <summary>Logs that a provider id could not be extracted from a URL.</summary>
    /// <param name="logger">The logger to write to.</param>
    /// <param name="ex">The exception.</param>
    /// <param name="provider">The provider whose URL was being parsed.</param>
    [LoggerMessage(
        EventId = LogEventIds.Infrastructure.Cache.RedisMediaLinkCacheExtractProviderIdFailed,
        Level = LogLevel.Warning,
        Message = "Failed to extract provider ID from URL for {Provider}." )]
    internal static partial void LogExtractProviderIdFailed( ILogger logger, Exception ex, SupportedProviders provider );

    #endregion
}
