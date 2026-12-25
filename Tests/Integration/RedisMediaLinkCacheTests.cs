using BridgeBeats.Contracts.DTOs;
using BridgeBeats.Contracts.Enums;
using BridgeBeats.Contracts.Interfaces;
using BridgeBeats.Core.Infrastructure.Cache;
using BridgeBeats.Core.Infrastructure.Storage;
using BridgeBeats.Core.Infrastructure.Utilities;
using Microsoft.Extensions.Logging;
using Moq;
using StackExchange.Redis;

namespace BridgeBeats.Tests.Integration;

/// <summary>
/// Integration tests for <see cref="RedisMediaLinkCache"/> against a real Redis instance (the shared
/// Testcontainers Redis) with the AT Protocol storage service mocked. Verifies that caching a result
/// writes the ISRC, UPC, URL, card-id, and provider-id index keys; that lookups by each of those keys
/// return the cached record URI; that refreshing cleans up stale URL keys; and that freshness is
/// computed from record age and partial status. Requires Docker to be running on the host machine.
/// </summary>
[TestClass]
[TestCategory( "Integration" )]
[TestCategory( "Docker" )]
public class RedisMediaLinkCacheTests {

    /// <summary>The shared Redis connection used by the cache under test.</summary>
    private static IConnectionMultiplexer? s_redis;

    /// <summary>Mock AT Protocol storage service backing the cache's record persistence.</summary>
    private Mock<IATProtoStorageService> _mockAtProto = null!;
    /// <summary>Mock logger captured for the cache under test.</summary>
    private Mock<ILogger<RedisMediaLinkCache>> _mockLogger = null!;
    /// <summary>The cache under test, recreated for each test.</summary>
    private RedisMediaLinkCache _cache = null!;

    /// <summary>The cache freshness window, in days, configured for the cache under test.</summary>
    private const int CacheDays = 7;
    /// <summary>The user DID used to build the AT Protocol record URIs in the tests.</summary>
    private const string UserDID = "did:plc:testuser123";

    /// <summary>The MSTest-injected test context.</summary>
    public TestContext TestContext { get; set; } = null!;

    /// <summary>
    /// Requires the shared Redis container and opens a connection to it for the test class.
    /// </summary>
    /// <param name="_">The MSTest class context (unused).</param>
    [ClassInitialize]
    public static async Task ClassInitialize( TestContext _ ) {
        SharedTestInfrastructure.RequireRedis( );
        s_redis = await ConnectionMultiplexer.ConnectAsync( SharedTestInfrastructure.RedisConnectionString );
    }

    /// <summary>
    /// Closes and disposes the Redis connection after the class completes.
    /// </summary>
    [ClassCleanup]
    public static async Task ClassCleanup( ) {
        if (s_redis is not null) {
            await s_redis.CloseAsync( );
            s_redis.Dispose( );
        }
    }

    /// <summary>
    /// Clears leftover <c>lookup:*</c> keys and constructs a fresh cache with mocked storage before each
    /// test.
    /// </summary>
    [TestInitialize]
    public async Task TestInitialize( ) {
        // Clear only cache-related keys before each test
        IDatabase db = s_redis!.GetDatabase( );
        IServer server = s_redis.GetServer( s_redis.GetEndPoints( )[0] );
        await foreach (RedisKey key in server.KeysAsync( pattern: "lookup:*" )) {
            _ = await db.KeyDeleteAsync( key );
        }

        _mockAtProto = new Mock<IATProtoStorageService>( );
        _mockLogger = new Mock<ILogger<RedisMediaLinkCache>>( );

        _cache = new RedisMediaLinkCache(
            s_redis,
            _mockAtProto.Object,
            _mockLogger.Object,
            CacheDays,
            UserDID
        );
    }

    /// <summary>
    /// Verifies indexing a track result writes the ISRC index key in Redis pointing at the record URI.
    /// </summary>
    [TestMethod]
    [Timeout( 30000, CooperativeCancellation = true )]
    public async Task IndexResultAsync_StoresLookupKeys_InRedis( ) {
        // Arrange
        MediaLinkResult result = CreateTestResult( "USRC12345678", false );
        string recordUri = $"at://{UserDID}/link.bridgebeats.lookup/track:USRC12345678";

        _ = _mockAtProto
            .Setup( s => s.GetMediaLinkResultAsync( recordUri ) )
            .ReturnsAsync( result );

        // Act
        await _cache.IndexResultAsync( result, recordUri, TestContext.CancellationToken );

        // Assert — body not re-stored inside the cache method
        _mockAtProto.Verify( s => s.StoreMediaLinkResultAsync( It.IsAny<MediaLinkResult>( ), It.IsAny<CancellationToken>( ) ), Times.Never );

        // Verify ISRC key exists
        IDatabase db = s_redis!.GetDatabase( );
        RedisValue isrcValue = await db.StringGetAsync( "lookup:isrc:USRC12345678" );
        Assert.IsFalse( isrcValue.IsNullOrEmpty );
        Assert.AreEqual( recordUri, isrcValue.ToString( ) );
    }

    /// <summary>
    /// Verifies a cached track can be retrieved by ISRC, returning the record URI and a fresh (non-stale)
    /// marker.
    /// </summary>
    [TestMethod]
    [Timeout( 30000, CooperativeCancellation = true )]
    public async Task TryGetCachedResultByISRCAsync_ReturnsResult_WhenCached( ) {
        // Arrange
        MediaLinkResult result = CreateTestResult( "ISRC999888777", false );
        string recordUri = $"at://{UserDID}/link.bridgebeats.lookup/track:ISRC999888777";

        _ = _mockAtProto
            .Setup( s => s.GetMediaLinkResultAsync( recordUri ) )
            .ReturnsAsync( result );

        await _cache.IndexResultAsync( result, recordUri, TestContext.CancellationToken );

        // Act
        (MediaLinkResult cachedResult, string cachedUri, bool isStale)? lookupResult =
            await _cache.TryGetCachedResultByISRCAsync( "ISRC999888777" );

        // Assert
        Assert.IsNotNull( lookupResult );
        Assert.AreEqual( recordUri, lookupResult.Value.cachedUri );
        Assert.IsFalse( lookupResult.Value.isStale );
    }

    /// <summary>
    /// Verifies a cached album can be retrieved by UPC, returning the record URI.
    /// </summary>
    [TestMethod]
    [Timeout( 30000, CooperativeCancellation = true )]
    public async Task TryGetCachedResultByUPCAsync_ReturnsResult_WhenCached( ) {
        // Arrange
        MediaLinkResult result = CreateTestResult( "123456789012", true );
        string recordUri = $"at://{UserDID}/link.bridgebeats.lookup/album:123456789012";

        _ = _mockAtProto
            .Setup( s => s.GetMediaLinkResultAsync( recordUri ) )
            .ReturnsAsync( result );

        await _cache.IndexResultAsync( result, recordUri, TestContext.CancellationToken );

        // Act
        (MediaLinkResult cachedResult, string cachedUri, bool isStale)? lookupResult =
            await _cache.TryGetCachedResultByUPCAsync( "123456789012" );

        // Assert
        Assert.IsNotNull( lookupResult );
        Assert.AreEqual( recordUri, lookupResult.Value.cachedUri );
    }

    /// <summary>
    /// Verifies a cached result can be retrieved by one of its input URLs, returning the record URI.
    /// </summary>
    [TestMethod]
    [Timeout( 30000, CooperativeCancellation = true )]
    public async Task TryGetCachedResultAsync_ReturnsResult_WhenUrlCached( ) {
        // Arrange
        string inputUrl = "https://open.spotify.com/track/abc123";
        MediaLinkResult result = CreateTestResult( "TESTISRC001", false );
        result.InputLinks.Add( inputUrl );

        string recordUri = $"at://{UserDID}/link.bridgebeats.lookup/track:TESTISRC001";

        _ = _mockAtProto
            .Setup( s => s.GetMediaLinkResultAsync( recordUri ) )
            .ReturnsAsync( result );

        await _cache.IndexResultAsync( result, recordUri, TestContext.CancellationToken );

        // Act
        (MediaLinkResult cachedResult, string cachedUri, bool isStale)? lookupResult =
            await _cache.TryGetCachedResultAsync( inputUrl );

        // Assert
        Assert.IsNotNull( lookupResult );
        Assert.AreEqual( recordUri, lookupResult.Value.cachedUri );
    }

    /// <summary>
    /// Verifies a cached result can be retrieved by the card id derived from its record key, returning
    /// the record URI.
    /// </summary>
    [TestMethod]
    [Timeout( 30000, CooperativeCancellation = true )]
    public async Task TryGetCachedResultByCardIdAsync_ReturnsResult_WhenCached( ) {
        // Arrange
        MediaLinkResult result = CreateTestResult( "CARDTEST123", false );
        string recordUri = $"at://{UserDID}/link.bridgebeats.lookup/track:CARDTEST123";

        _ = _mockAtProto
            .Setup( s => s.GetMediaLinkResultAsync( recordUri ) )
            .ReturnsAsync( result );

        await _cache.IndexResultAsync( result, recordUri, TestContext.CancellationToken );

        // Get the card ID from the result
        string rkey = RecordKeyGenerator.GenerateRkey( result );
        string cardId = RecordKeyGenerator.GenerateCardId( rkey );

        // Act
        (MediaLinkResult cachedResult, string cachedUri, bool isStale)? lookupResult =
            await _cache.TryGetCachedResultByCardIdAsync( cardId );

        // Assert
        Assert.IsNotNull( lookupResult );
        Assert.AreEqual( recordUri, lookupResult.Value.cachedUri );
    }

    /// <summary>
    /// Verifies a cached result can be retrieved by provider, provider-specific id, and album flag,
    /// returning the record URI.
    /// </summary>
    [TestMethod]
    [Timeout( 30000, CooperativeCancellation = true )]
    public async Task TryGetCachedResultByProviderIdAsync_ReturnsResult_WhenCached( ) {
        // Arrange
        MediaLinkResult result = CreateTestResult( "PROVIDERTEST", false );
        string recordUri = $"at://{UserDID}/link.bridgebeats.lookup/track:PROVIDERTEST";

        _ = _mockAtProto
            .Setup( s => s.GetMediaLinkResultAsync( recordUri ) )
            .ReturnsAsync( result );

        await _cache.IndexResultAsync( result, recordUri, TestContext.CancellationToken );

        // Act
        (MediaLinkResult cachedResult, string cachedUri, bool isStale)? lookupResult =
            await _cache.TryGetCachedResultByProviderIdAsync( "abc123", SupportedProviders.Spotify, false );

        // Assert
        Assert.IsNotNull( lookupResult );
        Assert.AreEqual( recordUri, lookupResult.Value.cachedUri );
    }

    /// <summary>
    /// Verifies re-caching a result with changed input links removes the stale URL index key and writes
    /// the new one.
    /// </summary>
    [TestMethod]
    [Timeout( 30000, CooperativeCancellation = true )]
    public async Task IndexResultAsync_CleansUpOldKeys_OnRefresh( ) {
        // Arrange
        MediaLinkResult result1 = CreateTestResult( "REFRESHTEST1", false );
        result1.InputLinks.Add( "https://old.url/track1" );

        string recordUri = $"at://{UserDID}/link.bridgebeats.lookup/track:REFRESHTEST1";

        _ = _mockAtProto
            .Setup( s => s.GetMediaLinkResultAsync( recordUri ) )
            .ReturnsAsync( result1 );

        await _cache.IndexResultAsync( result1, recordUri, TestContext.CancellationToken );

        // Verify old URL is cached
        IDatabase db = s_redis!.GetDatabase( );
        string oldUrlHash = HashUtility.HashUrl( "https://old.url/track1" );
        RedisValue oldValue = await db.StringGetAsync( $"lookup:url:{oldUrlHash}" );
        Assert.IsFalse( oldValue.IsNullOrEmpty, "Old URL should be cached" );

        // Now index the same result with a different URL (simulating refresh)
        MediaLinkResult result2 = CreateTestResult( "REFRESHTEST1", false );
        result2.InputLinks.Add( "https://new.url/track1" );

        _ = _mockAtProto
            .Setup( s => s.GetMediaLinkResultAsync( recordUri ) )
            .ReturnsAsync( result2 );

        await _cache.IndexResultAsync( result2, recordUri, TestContext.CancellationToken );

        // Assert — body not re-stored inside the cache method
        _mockAtProto.Verify( s => s.StoreMediaLinkResultAsync( It.IsAny<MediaLinkResult>( ), It.IsAny<CancellationToken>( ) ), Times.Never );

        // Assert: Old URL key should be removed
        RedisValue oldValueAfterRefresh = await db.StringGetAsync( $"lookup:url:{oldUrlHash}" );
        Assert.IsTrue( oldValueAfterRefresh.IsNullOrEmpty, "Old URL key should be cleaned up on refresh" );

        // Assert: New URL key should exist
        string newUrlHash = HashUtility.HashUrl( "https://new.url/track1" );
        RedisValue newValue = await db.StringGetAsync( $"lookup:url:{newUrlHash}" );
        Assert.IsFalse( newValue.IsNullOrEmpty, "New URL should be cached" );
    }

    /// <summary>
    /// Verifies a lookup by ISRC for an uncached value returns null.
    /// </summary>
    [TestMethod]
    [Timeout( 30000, CooperativeCancellation = true )]
    public async Task TryGetCachedResultByISRCAsync_ReturnsNull_WhenNotCached( ) {
        // Act
        (MediaLinkResult cachedResult, string cachedUri, bool isStale)? lookupResult =
            await _cache.TryGetCachedResultByISRCAsync( "NONEXISTENT123" );

        // Assert
        Assert.IsNull( lookupResult );
    }

    /// <summary>
    /// Verifies a cached record older than the cache window is reported as stale on retrieval.
    /// </summary>
    [TestMethod]
    [Timeout( 30000, CooperativeCancellation = true )]
    public async Task CheckRecordFreshness_ReturnsStale_WhenOlderThanCacheDays( ) {
        // Arrange
        // Create a result with LookedUpAt set to 8 days ago (older than CacheDays=7)
        MediaLinkResult result = CreateTestResultWithDate( "STALETEST123", false, DateTime.UtcNow.AddDays( -8 ) );

        string recordUri = $"at://{UserDID}/link.bridgebeats.lookup/track:STALETEST123";

        _ = _mockAtProto
            .Setup( s => s.GetMediaLinkResultAsync( recordUri ) )
            .ReturnsAsync( result );

        await _cache.IndexResultAsync( result, recordUri, TestContext.CancellationToken );

        // Act
        (MediaLinkResult cachedResult, string cachedUri, bool isStale)? lookupResult =
            await _cache.TryGetCachedResultByISRCAsync( "STALETEST123" );

        // Assert
        Assert.IsNotNull( lookupResult );
        Assert.IsTrue( lookupResult.Value.isStale, "Result should be marked as stale" );
    }

    /// <summary>
    /// Verifies a recent cached record that represents a provider subset is reported as FRESH.
    /// Staleness is age-only; partiality is owned by the saga and does not drive cache freshness.
    /// The sibling test above (aged record) remains the positive control for the stale path.
    /// </summary>
    [TestMethod]
    [Timeout( 30000, CooperativeCancellation = true )]
    public async Task CheckRecordFreshness_ReturnsFresh_WhenResultIsRecentButSubset( ) {
        // Arrange — a freshly looked-up result where only Spotify responded
        MediaLinkResult result = CreateTestResult( "PARTIALTEST123", false );

        string recordUri = $"at://{UserDID}/link.bridgebeats.lookup/track:PARTIALTEST123";

        _ = _mockAtProto
            .Setup( s => s.GetMediaLinkResultAsync( recordUri ) )
            .ReturnsAsync( result );

        await _cache.IndexResultAsync( result, recordUri, TestContext.CancellationToken );

        // Act
        (MediaLinkResult cachedResult, string cachedUri, bool isStale)? lookupResult =
            await _cache.TryGetCachedResultByISRCAsync( "PARTIALTEST123" );

        // Assert — age-only freshness: a recent subset record must be fresh
        Assert.IsNotNull( lookupResult );
        Assert.IsFalse(
            lookupResult.Value.isStale,
            "A recent subset record must be fresh. Staleness is age-only; partiality does not drive freshness."
        );
    }

    /// <summary>
    /// Verifies adding input links for a record already cached under the same URI skips both pointer
    /// rewrites and TTL refreshes while <c>meta:{rkey}</c> is at or above its 40%–60% refresh
    /// threshold, refreshes TTLs back near <see cref="CacheDays"/> once <c>meta:{rkey}</c> drops
    /// below the threshold, rebuilds missing pointers below the threshold, and force-repairs a
    /// deleted <c>lookup:isrc:</c> pointer on a PDS fallback lookup even above the threshold.
    /// </summary>
    [TestMethod]
    [Timeout( 30000, CooperativeCancellation = true )]
    public async Task AddInputLinksAsync_SkipsWrite_WhenRecordAlreadyExistsWithSameUri( ) {
        // Arrange
        MediaLinkResult result = CreateTestResult( "SKIPTEST123", false );
        string recordUri = $"at://{UserDID}/link.bridgebeats.lookup/track:SKIPTEST123";
        const string MetaKey = "meta:track:SKIPTEST123";
        const string IsrcKey = "lookup:isrc:SKIPTEST123";

        _ = _mockAtProto
            .Setup( s => s.GetMediaLinkResultAsync( recordUri ) )
            .ReturnsAsync( result );

        // First call - writes meta, pointers, and tracking set with full CacheDays (7d) TTL
        await _cache.IndexResultAsync( result, recordUri, TestContext.CancellationToken );

        IDatabase db = s_redis!.GetDatabase( );
        RedisValue metaBefore = await db.StringGetAsync( MetaKey );
        Assert.IsFalse( metaBefore.IsNullOrEmpty, "Meta key should exist after first write" );

        // Lower only the ISRC key TTL to 5d while meta:{rkey} remains near 7d (> 60% max threshold = 4.2d)
        _ = await db.KeyExpireAsync( IsrcKey, TimeSpan.FromDays( 5 ) );

        // Act 1 - Above refresh threshold: must skip both pointer rewrite and TTL refresh
        await _cache.AddInputLinksAsync( recordUri, result );

        // Assert 1 - Metadata JSON is untouched and ISRC key TTL was not refreshed back above 5d
        RedisValue metaAfterAboveThreshold = await db.StringGetAsync( MetaKey );
        Assert.AreEqual( metaBefore.ToString( ), metaAfterAboveThreshold.ToString( ),
            "Metadata JSON must remain unchanged when skipping rewrite above refresh threshold" );
        TimeSpan? ttlAboveThreshold = await db.KeyTimeToLiveAsync( IsrcKey );
        Assert.IsNotNull( ttlAboveThreshold, "ISRC key should still exist after above-threshold skip" );
        Assert.IsLessThanOrEqualTo( TimeSpan.FromDays( 5 ), ttlAboveThreshold.Value,
            "ISRC TTL should not be refreshed while meta TTL is at or above refresh threshold" );

        // Act 2 - Shorten meta:{rkey} and ISRC key below refresh threshold (1d < 40% min threshold = 2.8d)
        _ = await db.KeyExpireAsync( MetaKey, TimeSpan.FromDays( 1 ) );
        _ = await db.KeyExpireAsync( IsrcKey, TimeSpan.FromDays( 1 ) );
        await _cache.AddInputLinksAsync( recordUri, result );

        // Assert 2 - Metadata JSON is still not rewritten, while TTLs are refreshed back near CacheDays (7d)
        RedisValue metaAfterBelowThreshold = await db.StringGetAsync( MetaKey );
        Assert.AreEqual( metaBefore.ToString( ), metaAfterBelowThreshold.ToString( ),
            "Metadata JSON must remain unchanged when refreshing TTLs below refresh threshold" );
        TimeSpan? ttlRefreshed = await db.KeyTimeToLiveAsync( IsrcKey );
        Assert.IsNotNull( ttlRefreshed, "ISRC key should exist after below-threshold refresh" );
        Assert.IsGreaterThan( TimeSpan.FromDays( CacheDays - 1 ), ttlRefreshed.Value,
            "ISRC key TTL should be refreshed back near CacheDays when meta TTL is below refresh threshold" );

        // Act 3 - Delete a secondary key while meta:{rkey} is below refresh threshold: batch EXPIRE
        // detects the missing key and falls back to rebuilding the pointers
        _ = await db.KeyDeleteAsync( IsrcKey );
        _ = await db.KeyExpireAsync( MetaKey, TimeSpan.FromDays( 1 ) );
        await _cache.AddInputLinksAsync( recordUri, result );

        // Assert 3 - Missing ISRC key is restored with full TTL
        RedisValue rebuiltIsrcValue = await db.StringGetAsync( IsrcKey );
        Assert.AreEqual( recordUri, rebuiltIsrcValue.ToString( ), "Missing secondary key should be rebuilt" );
        TimeSpan? rebuiltTtl = await db.KeyTimeToLiveAsync( IsrcKey );
        Assert.IsNotNull( rebuiltTtl );
        Assert.IsGreaterThan( TimeSpan.FromDays( CacheDays - 1 ), rebuiltTtl.Value,
            "Rebuilt secondary key should carry a fresh CacheDays TTL" );

        // Act 4 - Delete ISRC key while meta:{rkey} still has ~7d TTL (> 60% threshold): PDS fallback
        // lookup must force-rebuild and repair the missing lookup:isrc: pointer
        _ = await db.KeyDeleteAsync( IsrcKey );
        (MediaLinkResult cachedResult, string cachedUri, bool isStale)? fallbackLookup =
            await _cache.TryGetCachedResultByISRCAsync( "SKIPTEST123" );

        // Assert 4 - Fallback succeeded and repaired lookup:isrc:SKIPTEST123 in Redis
        Assert.IsNotNull( fallbackLookup );
        Assert.AreEqual( recordUri, fallbackLookup.Value.cachedUri );
        RedisValue repairedIsrcValue = await db.StringGetAsync( IsrcKey );
        Assert.AreEqual( recordUri, repairedIsrcValue.ToString( ),
            "PDS fallback must repair missing ISRC pointer even when meta TTL is above refresh threshold" );
    }

    /// <summary>
    /// Verifies against a real Redis instance that when a historical PDS record exists only under a
    /// legacy lowercase rkey (<c>track:usrc77889900</c>), an ISRC lookup misses canonical uppercase
    /// on the PDS, falls back to the lowercase PDS record, and re-indexes it under canonical
    /// <c>lookup:isrc:USRC77889900</c> and dual card IDs while preserving the historical URI rkey.
    /// </summary>
    [TestMethod]
    [Timeout( 30000, CooperativeCancellation = true )]
    public async Task TryGetCachedResultByISRCAsync_LegacyLowercasePdsRecord_ReIndexesCanonicalUppercaseAndPreservesHistoricalRkey( ) {
        const string LegacyRkey = "track:usrc77889900";
        string legacyRecordUri = $"at://{UserDID}/link.bridgebeats.lookup/{LegacyRkey}";
        string canonicalRecordUri = $"at://{UserDID}/link.bridgebeats.lookup/track:USRC77889900";

        MediaLinkResult legacyResult = CreateTestResult( "usrc77889900", false );
        _ = _mockAtProto.Setup( s => s.GetMediaLinkResultAsync( canonicalRecordUri ) )
            .ReturnsAsync( (MediaLinkResult?)null );
        _ = _mockAtProto.Setup( s => s.GetMediaLinkResultAsync( legacyRecordUri ) )
            .ReturnsAsync( legacyResult );

        // Act 1 - Redis miss falls back to PDS (canonical miss -> lowercase hit)
        (MediaLinkResult cachedResult, string cachedUri, bool isStale)? hit =
            await _cache.TryGetCachedResultByISRCAsync( "usrc77889900" );

        // Assert 1 - Historical record URI preserved; canonical uppercase Redis key populated
        Assert.IsNotNull( hit );
        Assert.AreEqual( legacyRecordUri, hit.Value.cachedUri );

        IDatabase db = s_redis!.GetDatabase( );
        RedisValue isrcPointer = await db.StringGetAsync( "lookup:isrc:USRC77889900" );
        Assert.AreEqual( legacyRecordUri, isrcPointer.ToString( ) );

        RedisValue historicalMeta = await db.StringGetAsync( $"meta:{LegacyRkey}" );
        Assert.IsFalse( historicalMeta.IsNullOrEmpty, "Historical URI rkey metadata must be preserved" );
        RedisValue canonicalMeta = await db.StringGetAsync( "meta:track:USRC77889900" );
        Assert.IsTrue( canonicalMeta.IsNullOrEmpty, "Must not create a separate meta entry under the recomputed rkey" );

        // Both historical URI-derived card ID and canonical generated card ID resolve from Redis
        string legacyCardId = RecordKeyGenerator.GenerateCardId( LegacyRkey );
        string canonicalCardId = RecordKeyGenerator.GenerateCardId( "track:USRC77889900" );
        (MediaLinkResult result, string recordUri, bool isStale)? legacyCardHit =
            await _cache.TryGetCachedResultByCardIdAsync( legacyCardId );
        (MediaLinkResult result, string recordUri, bool isStale)? canonicalCardHit =
            await _cache.TryGetCachedResultByCardIdAsync( canonicalCardId );
        Assert.IsNotNull( legacyCardHit );
        Assert.AreEqual( legacyRecordUri, legacyCardHit.Value.recordUri );
        Assert.IsNotNull( canonicalCardHit );
        Assert.AreEqual( legacyRecordUri, canonicalCardHit.Value.recordUri );

        // Act 2 - Subsequent lookup hits Redis directly without probing canonicalRecordUri on PDS again
        _mockAtProto.Invocations.Clear( );
        (MediaLinkResult cachedResult, string cachedUri, bool isStale)? directRedisHit =
            await _cache.TryGetCachedResultByISRCAsync( "USRC77889900" );
        Assert.IsNotNull( directRedisHit );
        Assert.AreEqual( legacyRecordUri, directRedisHit.Value.cachedUri );
        _mockAtProto.Verify( s => s.GetMediaLinkResultAsync( canonicalRecordUri ), Times.Never );
        _mockAtProto.Verify( s => s.GetMediaLinkResultAsync( legacyRecordUri ), Times.Once );
    }

    /// <summary>
    /// Verifies against a real Redis instance that bootstrapping a historical <c>track:---</c>
    /// record writes dual <c>lookup:card:</c> pointers so both legacy URI-derived card links and
    /// canonical <c>metadata:</c> card links resolve to the historical PDS record.
    /// </summary>
    [TestMethod]
    [Timeout( 30000, CooperativeCancellation = true )]
    public async Task AddInputLinksAsync_HistoricalPlaceholderRkey_IndexesBothUriAndGeneratedMetadataCardIds( ) {
        const string HistoricalRkey = "track:---";
        string historicalUri = $"at://{UserDID}/link.bridgebeats.lookup/{HistoricalRkey}";
        IDatabase db = s_redis!.GetDatabase( );
        _ = await db.KeyDeleteAsync( $"meta:{HistoricalRkey}" );
        _ = await db.KeyDeleteAsync( $"keys:{HistoricalRkey}" );

        MediaLinkResult historicalResult = new( ) {
            LookedUpAt = DateTime.UtcNow
        };
        historicalResult.Results[SupportedProviders.Spotify] = new MusicLookupResult {
            Artist = "Historical Placeholder Artist",
            Title = "Historical Placeholder Track",
            ExternalId = "---",
            URL = "https://open.spotify.com/track/histplaceholder1",
            IsAlbum = false
        };

        _ = _mockAtProto.Setup( s => s.GetMediaLinkResultAsync( historicalUri ) )
            .ReturnsAsync( historicalResult );

        await _cache.AddInputLinksAsync( historicalUri, historicalResult );

        string uriCardId = RecordKeyGenerator.GenerateCardId( HistoricalRkey );
        string generatedRkey = RecordKeyGenerator.GenerateRkey( historicalResult );
        string generatedCardId = RecordKeyGenerator.GenerateCardId( generatedRkey );
        Assert.AreNotEqual( uriCardId, generatedCardId );

        (MediaLinkResult result, string recordUri, bool isStale)? uriCardHit =
            await _cache.TryGetCachedResultByCardIdAsync( uriCardId );
        (MediaLinkResult result, string recordUri, bool isStale)? generatedCardHit =
            await _cache.TryGetCachedResultByCardIdAsync( generatedCardId );

        Assert.IsNotNull( uriCardHit );
        Assert.AreEqual( historicalUri, uriCardHit.Value.recordUri );
        Assert.IsNotNull( generatedCardHit );
        Assert.AreEqual( historicalUri, generatedCardHit.Value.recordUri );

        RedisValue[] trackedMembers = await db.SetMembersAsync( $"keys:{HistoricalRkey}" );
        HashSet<string> trackedSet = [.. trackedMembers.Select( static m => m.ToString( ) )];
        Assert.Contains( $"lookup:card:{uriCardId}", trackedSet );
        Assert.Contains( $"lookup:card:{generatedCardId}", trackedSet );
    }

    /// <summary>
    /// Verifies against a real Redis instance that repairing an older record A during bootstrap
    /// (<c>forceRebuild: false</c>) does not hijack a shared <c>lookup:url:</c> or
    /// <c>lookup:provider:</c> pointer owned by a newer record B and does not claim ownership of B's
    /// pointer in <c>keys:{rkeyA}</c>.
    /// </summary>
    [TestMethod]
    [Timeout( 30000, CooperativeCancellation = true )]
    public async Task AddInputLinksAsync_BootstrapRepair_DoesNotOverwriteSharedUrlPointerOwnedByNewerRecord( ) {
        const string RkeyA = "track:SHAREDRECORDA1";
        const string RkeyB = "track:SHAREDRECORDB2";
        string recordUriA = $"at://{UserDID}/link.bridgebeats.lookup/{RkeyA}";
        string recordUriB = $"at://{UserDID}/link.bridgebeats.lookup/{RkeyB}";
        const string SharedSpotifyUrl = "https://open.spotify.com/track/sharedboot777";

        MediaLinkResult resultA = new( ) { LookedUpAt = DateTime.UtcNow.AddDays( -2 ) };
        resultA.InputLinks.Add( SharedSpotifyUrl );
        resultA.Results[SupportedProviders.Spotify] = new MusicLookupResult {
            Artist = "Shared Artist A",
            Title = "Shared Track A",
            ExternalId = "SHAREDRECORDA1",
            URL = SharedSpotifyUrl,
            IsAlbum = false
        };

        MediaLinkResult resultB = new( ) { LookedUpAt = DateTime.UtcNow };
        resultB.InputLinks.Add( SharedSpotifyUrl );
        resultB.Results[SupportedProviders.Spotify] = new MusicLookupResult {
            Artist = "Shared Artist B",
            Title = "Shared Track B",
            ExternalId = "SHAREDRECORDB2",
            URL = SharedSpotifyUrl,
            IsAlbum = false
        };

        // Index older Record A, then newer Record B (which intentionally takes ownership of the shared URL)
        await _cache.IndexResultAsync( resultA, recordUriA, TestContext.CancellationToken );
        await _cache.IndexResultAsync( resultB, recordUriB, TestContext.CancellationToken );

        IDatabase db = s_redis!.GetDatabase( );
        string sharedUrlKey = $"lookup:url:{HashUtility.HashUrl( SharedSpotifyUrl )}";
        const string SharedProviderKey = "lookup:provider:Spotify:sharedboot777";
        Assert.AreEqual( recordUriB, (await db.StringGetAsync( sharedUrlKey )).ToString( ) );
        Assert.AreEqual( recordUriB, (await db.StringGetAsync( SharedProviderKey )).ToString( ) );

        // Evict Record A's card pointer and drop Record A's meta TTL below the 40% refresh threshold
        string cardKeyA = $"lookup:card:{RecordKeyGenerator.GenerateCardId( RkeyA )}";
        _ = await db.KeyDeleteAsync( cardKeyA );
        _ = await db.KeyExpireAsync( $"meta:{RkeyA}", TimeSpan.FromDays( 1 ) );

        // Act - Bootstrap repair runs on older Record A
        await _cache.AddInputLinksAsync( recordUriA, resultA );

        // Assert - Record A's missing card key is repaired, while Record B retains the shared pointers
        Assert.AreEqual( recordUriA, (await db.StringGetAsync( cardKeyA )).ToString( ) );
        Assert.AreEqual( recordUriB, (await db.StringGetAsync( sharedUrlKey )).ToString( ) );
        Assert.AreEqual( recordUriB, (await db.StringGetAsync( SharedProviderKey )).ToString( ) );

        RedisValue[] keysForA = await db.SetMembersAsync( $"keys:{RkeyA}" );
        HashSet<string> trackedByA = [.. keysForA.Select( static v => v.ToString( ) )];
        Assert.Contains( cardKeyA, trackedByA );
        Assert.DoesNotContain( sharedUrlKey, trackedByA, "keys:{rkeyA} must not claim Record B's shared URL key" );
        Assert.DoesNotContain( SharedProviderKey, trackedByA, "keys:{rkeyA} must not claim Record B's shared provider key" );
    }

    /// <summary>
    /// Verifies against a real Redis instance that a legacy <c>IndexVersion == 0</c> entry (pre-PR
    /// JSON without <c>indexVersion</c> and with unsanitized <c>lookup:isrc:US!RC55443322</c>)
    /// migrates on bootstrap even above the refresh threshold, creating
    /// <c>lookup:isrc:USRC55443322</c>, deleting its obsolete unsanitized key, leaving another
    /// record's pointer untouched, and committing <c>indexVersion: 2</c>.
    /// </summary>
    [TestMethod]
    [Timeout( 30000, CooperativeCancellation = true )]
    public async Task AddInputLinksAsync_LegacyIndexVersionZero_MigratesAboveThresholdAndCleansUpObsoleteKeys( ) {
        const string Rkey = "track:USRC55443322";
        string recordUri = $"at://{UserDID}/link.bridgebeats.lookup/{Rkey}";
        string otherRecordUri = $"at://{UserDID}/link.bridgebeats.lookup/track:OTHERRECORD999";
        string metaKey = $"meta:{Rkey}";
        string keysSetKey = $"keys:{Rkey}";
        const string ObsoleteUnsanitizedKey = "lookup:isrc:US!RC55443322";
        const string ObsoleteOtherRecordKey = "lookup:url:legacykeyownedbyother";
        TimeSpan sixDays = TimeSpan.FromDays( 6 );

        IDatabase db = s_redis!.GetDatabase( );

        // Seed pre-PR v0 cache layout with 6d TTL (well above the 40%–60% refresh threshold)
        string legacyMetaJson = $$"""{"rkey":"{{Rkey}}","cardId":"{{RecordKeyGenerator.GenerateCardId( Rkey )}}","recordUri":"{{recordUri}}"}""";
        _ = await db.StringSetAsync( metaKey, legacyMetaJson, sixDays );
        _ = await db.StringSetAsync( ObsoleteUnsanitizedKey, recordUri, sixDays );
        _ = await db.StringSetAsync( ObsoleteOtherRecordKey, otherRecordUri, sixDays );
        _ = await db.KeyDeleteAsync( keysSetKey );
        _ = await db.SetAddAsync( keysSetKey, [metaKey, ObsoleteUnsanitizedKey, ObsoleteOtherRecordKey] );
        _ = await db.KeyExpireAsync( keysSetKey, sixDays );

        MediaLinkResult result = new( ) { LookedUpAt = DateTime.UtcNow };
        result.Results[SupportedProviders.Spotify] = new MusicLookupResult {
            Artist = "Migration Artist",
            Title = "Migration Track",
            ExternalId = "US!RC55443322",
            URL = "https://open.spotify.com/track/mig55443322",
            IsAlbum = false
        };

        // Act - Non-forced bootstrap pass migrates the v0 entry despite 6d remaining TTL
        await _cache.AddInputLinksAsync( recordUri, result );

        // Assert - Canonical key written, owned obsolete key deleted, other record's key untouched
        Assert.AreEqual( recordUri, (await db.StringGetAsync( "lookup:isrc:USRC55443322" )).ToString( ) );
        Assert.IsTrue( (await db.StringGetAsync( ObsoleteUnsanitizedKey )).IsNullOrEmpty,
            "Obsolete unsanitized key owned by the migrating record must be deleted" );
        Assert.AreEqual( otherRecordUri, (await db.StringGetAsync( ObsoleteOtherRecordKey )).ToString( ),
            "Pointer owned by a different record must never be deleted during migration" );

        string migratedMetaJson = (await db.StringGetAsync( metaKey )).ToString( );
        Assert.Contains( "\"indexVersion\":2", migratedMetaJson, StringComparison.Ordinal,
            "Migrated meta:{rkey} must commit indexVersion: 2" );

        RedisValue[] migratedKeys = await db.SetMembersAsync( keysSetKey );
        HashSet<string> trackedSet = [.. migratedKeys.Select( static v => v.ToString( ) )];
        Assert.Contains( "lookup:isrc:USRC55443322", trackedSet );
        Assert.DoesNotContain( ObsoleteUnsanitizedKey, trackedSet );
        Assert.DoesNotContain( ObsoleteOtherRecordKey, trackedSet );
    }

    /// <summary>
    /// Verifies against a real Redis instance that on an <c>album:</c> record, a provider entry
    /// with <c>IsAlbum = null</c> inherits album kind and indexes under <c>lookup:upc:</c>, while an
    /// explicit <c>IsAlbum = false</c> entry still indexes under <c>lookup:isrc:</c>.
    /// </summary>
    [TestMethod]
    [Timeout( 30000, CooperativeCancellation = true )]
    public async Task AddInputLinksAsync_NullIsAlbumOnAlbumRecord_IndexesUnderUpcWhileExplicitFalseIndexesUnderIsrc( ) {
        const string AlbumRkey = "album:00602537518357";
        string albumUri = $"at://{UserDID}/link.bridgebeats.lookup/{AlbumRkey}";
        IDatabase db = s_redis!.GetDatabase( );
        _ = await db.KeyDeleteAsync( $"meta:{AlbumRkey}" );
        _ = await db.KeyDeleteAsync( $"keys:{AlbumRkey}" );

        MediaLinkResult albumResult = new( ) { LookedUpAt = DateTime.UtcNow };
        albumResult.Results[SupportedProviders.Tidal] = new MusicLookupResult {
            Artist = "Album Inheritance Artist",
            Title = "Album Inheritance Title",
            ExternalId = "00602537518357",
            URL = "https://tidal.com/browse/album/775533",
            IsAlbum = null
        };
        albumResult.Results[SupportedProviders.AppleMusic] = new MusicLookupResult {
            Artist = "Album Inheritance Artist",
            Title = "Track Override Entry",
            ExternalId = "USRC11223344",
            URL = "https://music.apple.com/us/album/override/998877?i=998878",
            IsAlbum = false
        };

        await _cache.AddInputLinksAsync( albumUri, albumResult );

        Assert.AreEqual( albumUri, (await db.StringGetAsync( "lookup:upc:00602537518357" )).ToString( ) );
        Assert.IsTrue( (await db.StringGetAsync( "lookup:isrc:00602537518357" )).IsNullOrEmpty );

        Assert.AreEqual( albumUri, (await db.StringGetAsync( "lookup:isrc:USRC11223344" )).ToString( ) );
        Assert.IsTrue( (await db.StringGetAsync( "lookup:upc:USRC11223344" )).IsNullOrEmpty );
    }

    /// <summary>
    /// Verifies against a real Redis instance that a forced PDS-fallback hit cleans up obsolete
    /// owned keys from a legacy <c>keys:{rkey}</c> set without deleting another record's pointers,
    /// and repairs <c>lookup:isrc:{canonicalId}</c> even when the stored PDS record body omits the
    /// queried external ID.
    /// </summary>
    [TestMethod]
    [Timeout( 30000, CooperativeCancellation = true )]
    public async Task TryGetCachedResultByISRCAsync_PdsFallbackOnLegacyAndBodyOmittedId_CleansObsoleteKeysAndRepairsQueriedKey( ) {
        const string Rkey = "track:USRC66778899";
        string recordUri = $"at://{UserDID}/link.bridgebeats.lookup/{Rkey}";
        string otherRecordUri = $"at://{UserDID}/link.bridgebeats.lookup/track:OTHER66778899";
        string metaKey = $"meta:{Rkey}";
        string keysSetKey = $"keys:{Rkey}";
        const string ObsoleteUnsanitizedKey = "lookup:isrc:US!RC66778899";
        const string OtherRecordKey = "lookup:url:pdsfallbackotherowned";
        TimeSpan sixDays = TimeSpan.FromDays( 6 );

        IDatabase db = s_redis!.GetDatabase( );
        string legacyMetaJson = $$"""{"rkey":"{{Rkey}}","cardId":"{{RecordKeyGenerator.GenerateCardId( Rkey )}}","recordUri":"{{recordUri}}"}""";
        _ = await db.StringSetAsync( metaKey, legacyMetaJson, sixDays );
        _ = await db.StringSetAsync( ObsoleteUnsanitizedKey, recordUri, sixDays );
        _ = await db.StringSetAsync( OtherRecordKey, otherRecordUri, sixDays );
        _ = await db.KeyDeleteAsync( keysSetKey );
        _ = await db.SetAddAsync( keysSetKey, [metaKey, ObsoleteUnsanitizedKey, OtherRecordKey] );
        _ = await db.KeyExpireAsync( keysSetKey, sixDays );

        // PDS record body omits ExternalId altogether
        MediaLinkResult bodyWithoutExternalId = new( ) { LookedUpAt = DateTime.UtcNow };
        bodyWithoutExternalId.Results[SupportedProviders.Spotify] = new MusicLookupResult {
            Artist = "Omitted Body Id Artist",
            Title = "Omitted Body Id Track",
            ExternalId = string.Empty,
            URL = "https://open.spotify.com/track/omittedbodyid99",
            IsAlbum = false
        };
        _ = _mockAtProto.Setup( s => s.GetMediaLinkResultAsync( recordUri ) )
            .ReturnsAsync( bodyWithoutExternalId );

        (MediaLinkResult cachedResult, string cachedUri, bool isStale)? hit =
            await _cache.TryGetCachedResultByISRCAsync( "US!RC66778899" );

        Assert.IsNotNull( hit );
        Assert.AreEqual( recordUri, hit.Value.cachedUri );

        // Canonical queried key is repaired and tracked even though body omitted ExternalId
        Assert.AreEqual( recordUri, (await db.StringGetAsync( "lookup:isrc:USRC66778899" )).ToString( ) );
        Assert.IsTrue( (await db.StringGetAsync( ObsoleteUnsanitizedKey )).IsNullOrEmpty );
        Assert.AreEqual( otherRecordUri, (await db.StringGetAsync( OtherRecordKey )).ToString( ) );

        RedisValue[] tracked = await db.SetMembersAsync( keysSetKey );
        HashSet<string> trackedSet = [.. tracked.Select( static v => v.ToString( ) )];
        Assert.Contains( "lookup:isrc:USRC66778899", trackedSet );
        Assert.DoesNotContain( ObsoleteUnsanitizedKey, trackedSet );
        Assert.DoesNotContain( OtherRecordKey, trackedSet );
    }

    /// <summary>
    /// Verifies against a real Redis instance that a historical <c>track:---</c> record with blank
    /// title/artist metadata and an unsanitizable external ID indexes cleanly under its URI-derived
    /// card ID without throwing.
    /// </summary>
    [TestMethod]
    [Timeout( 30000, CooperativeCancellation = true )]
    public async Task AddInputLinksAsync_HistoricalBlankMetadataRecord_IndexesUriCardIdWithoutThrowing( ) {
        const string HistoricalRkey = "track:---";
        string historicalUri = $"at://{UserDID}/link.bridgebeats.lookup/{HistoricalRkey}";
        IDatabase db = s_redis!.GetDatabase( );
        _ = await db.KeyDeleteAsync( $"meta:{HistoricalRkey}" );
        _ = await db.KeyDeleteAsync( $"keys:{HistoricalRkey}" );

        MediaLinkResult blankMetadataResult = new( ) { LookedUpAt = DateTime.UtcNow };
        blankMetadataResult.Results[SupportedProviders.Spotify] = new MusicLookupResult {
            Artist = "",
            Title = "  ",
            ExternalId = "---",
            URL = "https://open.spotify.com/track/histblank999",
            IsAlbum = false
        };
        _ = _mockAtProto.Setup( s => s.GetMediaLinkResultAsync( historicalUri ) )
            .ReturnsAsync( blankMetadataResult );

        await _cache.AddInputLinksAsync( historicalUri, blankMetadataResult );

        string uriCardId = RecordKeyGenerator.GenerateCardId( HistoricalRkey );
        (MediaLinkResult result, string recordUri, bool isStale)? cardHit =
            await _cache.TryGetCachedResultByCardIdAsync( uriCardId );
        Assert.IsNotNull( cardHit );
        Assert.AreEqual( historicalUri, cardHit.Value.recordUri );
    }

    /// <summary>
    /// Builds a test result for the given external id and album flag, timestamped now.
    /// </summary>
    /// <param name="externalId">The provider external id (used as ISRC/UPC).</param>
    /// <param name="isAlbum">Whether the result represents an album.</param>
    /// <returns>A populated test <see cref="MediaLinkResult"/>.</returns>
    private static MediaLinkResult CreateTestResult( string externalId, bool isAlbum )
        => CreateTestResultWithDate( externalId, isAlbum, DateTime.UtcNow );

    /// <summary>
    /// Builds a test result with a single Spotify entry for the given external id, album flag, and
    /// lookup timestamp.
    /// </summary>
    /// <param name="externalId">The provider external id (used as ISRC/UPC).</param>
    /// <param name="isAlbum">Whether the result represents an album.</param>
    /// <param name="lookedUpAt">The lookup timestamp to stamp on the result.</param>
    /// <returns>A populated test <see cref="MediaLinkResult"/>.</returns>
    private static MediaLinkResult CreateTestResultWithDate( string externalId, bool isAlbum, DateTime lookedUpAt ) {
        MediaLinkResult result = new( ) {
            LookedUpAt = lookedUpAt
        };

        result.Results[SupportedProviders.Spotify] = new MusicLookupResult {
            Artist = "Test Artist",
            Title = isAlbum ? "Test Album" : "Test Track",
            ExternalId = externalId,
            URL = $"https://open.spotify.com/{(isAlbum ? "album" : "track")}/abc123",
            ArtUrl = "https://example.com/art.jpg",
            IsAlbum = isAlbum
        };

        return result;
    }
}
