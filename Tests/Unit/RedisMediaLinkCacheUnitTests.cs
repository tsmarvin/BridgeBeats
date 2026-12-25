using BridgeBeats.Contracts.DTOs;
using BridgeBeats.Contracts.Enums;
using BridgeBeats.Contracts.Interfaces;
using BridgeBeats.Core.Infrastructure.Cache;
using BridgeBeats.Core.Infrastructure.Storage;
using Microsoft.Extensions.Logging;
using Moq;
using StackExchange.Redis;

namespace BridgeBeats.Tests.Unit;

/// <summary>
/// Unit tests for <see cref="RedisMediaLinkCache"/> verifying constructor validation, deterministic
/// 40%–60% per-record TTL refresh-threshold jitter, authoritative <c>rkey</c> extraction from
/// <c>recordUri</c>, dual card-ID indexing for historical URIs, canonical uppercase external-ID
/// lookups with legacy lowercase/original-case PDS fallback, ownership-safe conditional pointer
/// writes during bootstrap repair, one-time <c>IndexVersion</c> migration with ownership-checked
/// obsolete-key cleanup, per-provider external-ID prefix selection with <c>IsAlbum == null</c>
/// inheriting record kind, and pipelined <see cref="IBatch"/> expiration ordering.
/// </summary>
[TestClass]
public sealed class RedisMediaLinkCacheUnitTests {

    /// <summary>The test ATProto user DID used to construct record URIs.</summary>
    private const string UserDid = "did:plc:testuser1234567890abcd";

    /// <summary>The canonical ATProto record key for the default test track result.</summary>
    private const string DefaultRkey = "track:USRC12345678";

    /// <summary>The canonical ATProto record URI for the test track result.</summary>
    private const string RecordUri = $"at://{UserDid}/link.bridgebeats.lookup/{DefaultRkey}";

    /// <summary>The configured cache lifetime, in days, used across test cases.</summary>
    private const int CacheDays = 7;

    /// <summary>Gets or sets the MSTest context used for cooperative timeouts and cancellation.</summary>
    public TestContext TestContext { get; set; } = null!;

    /// <summary>
    /// Verifies the constructor rejects zero or negative <c>cacheDays</c> values with
    /// <see cref="ArgumentOutOfRangeException"/>.
    /// </summary>
    /// <param name="invalidCacheDays">The non-positive cache window to test.</param>
    [TestMethod]
    [DataRow( 0 )]
    [DataRow( -1 )]
    [DataRow( -30 )]
    public void Constructor_WhenCacheDaysIsZeroOrNegative_ThrowsArgumentOutOfRangeException( int invalidCacheDays ) {
        ArgumentOutOfRangeException ex = Assert.ThrowsExactly<ArgumentOutOfRangeException>( ( ) =>
            _ = new RedisMediaLinkCache(
                Mock.Of<IConnectionMultiplexer>( ),
                Mock.Of<IATProtoStorageService>( ),
                Mock.Of<ILogger<RedisMediaLinkCache>>( ),
                cacheDays: invalidCacheDays,
                userDID: UserDid
            ) );

        Assert.AreEqual( "cacheDays", ex.ParamName );
    }

    /// <summary>
    /// Verifies <see cref="RedisMediaLinkCache.ComputeRefreshThreshold"/> is deterministic for a
    /// given <c>rkey</c>, always stays within <c>[0.40 * expiry, 0.60 * expiry]</c>, and spreads
    /// values across both halves of that window for distinct record keys.
    /// </summary>
    [TestMethod]
    public void ComputeRefreshThreshold_StaysWithinFortyToSixtyPercentWindowAndVariesAcrossRkeys( ) {
        TimeSpan expiry = TimeSpan.FromDays( CacheDays );
        TimeSpan minThreshold = TimeSpan.FromTicks( (long)(expiry.Ticks * RedisMediaLinkCache.MinRefreshThresholdFraction) );
        TimeSpan maxThreshold = TimeSpan.FromTicks( (long)(expiry.Ticks * RedisMediaLinkCache.MaxRefreshThresholdFraction) );
        TimeSpan midpoint = TimeSpan.FromTicks( expiry.Ticks / 2 );

        HashSet<long> distinctTicks = [];
        bool sawBelowMidpoint = false;
        bool sawAboveMidpoint = false;

        for (int i = 0; i < 64; i++) {
            string rkey = $"track:USRC{i:D8}";
            TimeSpan first = RedisMediaLinkCache.ComputeRefreshThreshold( rkey, expiry );
            TimeSpan second = RedisMediaLinkCache.ComputeRefreshThreshold( rkey, expiry );

            Assert.AreEqual( first, second, "Refresh threshold must be deterministic for the same rkey" );
            Assert.IsGreaterThanOrEqualTo( minThreshold, first );
            Assert.IsLessThanOrEqualTo( maxThreshold, first );

            _ = distinctTicks.Add( first.Ticks );
            if (first < midpoint) {
                sawBelowMidpoint = true;
            } else if (first > midpoint) {
                sawAboveMidpoint = true;
            }
        }

        Assert.IsGreaterThan( 32, distinctTicks.Count, "Distinct rkeys should jitter across distinct thresholds" );
        Assert.IsTrue( sawBelowMidpoint, "Thresholds should populate the [40%, 50%) half of the jitter window" );
        Assert.IsTrue( sawAboveMidpoint, "Thresholds should populate the (50%, 60%] half of the jitter window" );
    }

    /// <summary>
    /// When an entry is already cached under the same URI and its remaining TTL is above the
    /// record's refresh threshold (6 days on a 7-day cache, &gt; 60%),
    /// <see cref="RedisMediaLinkCache.AddInputLinksAsync"/> performs no key-set lookup, opens no
    /// batch, and issues no TTL refresh or pointer writes.
    /// </summary>
    [TestMethod]
    [Timeout( 10000, CooperativeCancellation = true )]
    public async Task AddInputLinksAsync_WhenExistingTtlAboveRefreshThreshold_SkipsTtlRefreshWrites( ) {
        Mock<IConnectionMultiplexer> redis = new( );
        Mock<IDatabase> db = new( );
        _ = redis.Setup( r => r.GetDatabase( It.IsAny<int>( ), It.IsAny<object?>( ) ) ).Returns( db.Object );

        string existingMetaJson = $$"""{"rkey":"track:USRC12345678","cardId":"abc","recordUri":"{{RecordUri}}","indexVersion":2}""";
        _ = db.Setup( d => d.StringGetWithExpiryAsync( "meta:track:USRC12345678", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( new RedisValueWithExpiry( existingMetaJson, TimeSpan.FromDays( 6 ) ) );

        RedisMediaLinkCache cache = new(
            redis.Object,
            Mock.Of<IATProtoStorageService>( ),
            Mock.Of<ILogger<RedisMediaLinkCache>>( ),
            cacheDays: CacheDays,
            userDID: UserDid
        );

        await cache.AddInputLinksAsync( RecordUri, CreateResult( ) ).WaitAsync( TestContext.CancellationToken );

        db.Verify( d => d.SetMembersAsync( It.IsAny<RedisKey>( ), It.IsAny<CommandFlags>( ) ), Times.Never );
        db.Verify( d => d.CreateBatch( It.IsAny<object?>( ) ), Times.Never );
        db.Verify(
            d => d.ScriptEvaluateAsync(
                It.IsAny<string>( ),
                It.IsAny<RedisKey[]?>( ),
                It.IsAny<RedisValue[]?>( ),
                It.IsAny<CommandFlags>( )
            ),
            Times.Never
        );
        db.Verify(
            d => d.StringSetAsync(
                It.IsAny<RedisKey>( ),
                It.IsAny<RedisValue>( ),
                It.IsAny<Expiration>( ),
                It.IsAny<ValueCondition>( ),
                It.IsAny<CommandFlags>( )
            ),
            Times.Never
        );
        db.Verify(
            d => d.KeyExpireAsync(
                It.IsAny<RedisKey>( ),
                It.IsAny<TimeSpan?>( ),
                It.IsAny<ExpireWhen>( ),
                It.IsAny<CommandFlags>( )
            ),
            Times.Never
        );
        db.Verify(
            d => d.KeyExpireAsync(
                It.IsAny<RedisKey>( ),
                It.IsAny<TimeSpan?>( ),
                It.IsAny<CommandFlags>( )
            ),
            Times.Never
        );
    }

    /// <summary>
    /// When an entry is already cached under the same URI and its remaining TTL equals the exact
    /// per-record threshold returned by <see cref="RedisMediaLinkCache.ComputeRefreshThreshold"/>,
    /// <see cref="RedisMediaLinkCache.AddInputLinksAsync"/> still skips TTL refresh writes.
    /// </summary>
    [TestMethod]
    [Timeout( 10000, CooperativeCancellation = true )]
    public async Task AddInputLinksAsync_WhenExistingTtlAtExactRefreshThreshold_SkipsTtlRefreshWrites( ) {
        Mock<IConnectionMultiplexer> redis = new( );
        Mock<IDatabase> db = new( );
        _ = redis.Setup( r => r.GetDatabase( It.IsAny<int>( ), It.IsAny<object?>( ) ) ).Returns( db.Object );

        TimeSpan exactThreshold = RedisMediaLinkCache.ComputeRefreshThreshold(
            DefaultRkey,
            TimeSpan.FromDays( CacheDays )
        );
        string existingMetaJson = $$"""{"rkey":"track:USRC12345678","cardId":"abc","recordUri":"{{RecordUri}}","indexVersion":2}""";
        _ = db.Setup( d => d.StringGetWithExpiryAsync( "meta:track:USRC12345678", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( new RedisValueWithExpiry( existingMetaJson, exactThreshold ) );

        RedisMediaLinkCache cache = new(
            redis.Object,
            Mock.Of<IATProtoStorageService>( ),
            Mock.Of<ILogger<RedisMediaLinkCache>>( ),
            cacheDays: CacheDays,
            userDID: UserDid
        );

        await cache.AddInputLinksAsync( RecordUri, CreateResult( ) ).WaitAsync( TestContext.CancellationToken );

        db.Verify( d => d.SetMembersAsync( It.IsAny<RedisKey>( ), It.IsAny<CommandFlags>( ) ), Times.Never );
        db.Verify( d => d.CreateBatch( It.IsAny<object?>( ) ), Times.Never );
        db.Verify(
            d => d.ScriptEvaluateAsync(
                It.IsAny<string>( ),
                It.IsAny<RedisKey[]?>( ),
                It.IsAny<RedisValue[]?>( ),
                It.IsAny<CommandFlags>( )
            ),
            Times.Never
        );
        db.Verify(
            d => d.StringSetAsync(
                It.IsAny<RedisKey>( ),
                It.IsAny<RedisValue>( ),
                It.IsAny<Expiration>( ),
                It.IsAny<ValueCondition>( ),
                It.IsAny<CommandFlags>( )
            ),
            Times.Never
        );
        db.Verify(
            d => d.KeyExpireAsync(
                It.IsAny<RedisKey>( ),
                It.IsAny<TimeSpan?>( ),
                It.IsAny<ExpireWhen>( ),
                It.IsAny<CommandFlags>( )
            ),
            Times.Never
        );
        db.Verify(
            d => d.KeyExpireAsync(
                It.IsAny<RedisKey>( ),
                It.IsAny<TimeSpan?>( ),
                It.IsAny<CommandFlags>( )
            ),
            Times.Never
        );
    }

    /// <summary>
    /// When an entry is already cached under the same URI and its remaining TTL has dropped below
    /// the record's refresh threshold (2 days on a 7-day cache, &lt; 40%),
    /// <see cref="RedisMediaLinkCache.AddInputLinksAsync"/> refreshes all secondary keys plus
    /// <c>keys:{rkey}</c> in a single <see cref="IBatch"/> first, and refreshes <c>meta:{rkey}</c>
    /// last as the commit marker after the batch succeeds.
    /// </summary>
    [TestMethod]
    [Timeout( 10000, CooperativeCancellation = true )]
    public async Task AddInputLinksAsync_WhenExistingTtlBelowRefreshThreshold_RefreshesSecondaryTtlsInBatchThenMetaLast( ) {
        Mock<IConnectionMultiplexer> redis = new( );
        Mock<IDatabase> db = new( );
        Mock<IBatch> batch = new( );
        _ = redis.Setup( r => r.GetDatabase( It.IsAny<int>( ), It.IsAny<object?>( ) ) ).Returns( db.Object );
        _ = db.Setup( d => d.CreateBatch( It.IsAny<object?>( ) ) ).Returns( batch.Object );

        TimeSpan expectedExpiry = TimeSpan.FromDays( CacheDays );
        List<(TaskCompletionSource<bool> Tcs, bool Result)> pendingBatchOperations = [];
        int queuedCountAtExecute = 0;
        bool batchCompletedBeforeMetaExpire = false;

        _ = batch.Setup( b => b.KeyExpireAsync(
                It.IsAny<RedisKey>( ), It.IsAny<TimeSpan?>( ), It.IsAny<ExpireWhen>( ), It.IsAny<CommandFlags>( ) ) )
            .Returns( ( ) => {
                TaskCompletionSource<bool> tcs = new( TaskCreationOptions.RunContinuationsAsynchronously );
                pendingBatchOperations.Add( (tcs, true) );
                return tcs.Task;
            } );
        _ = batch.Setup( b => b.Execute( ) )
            .Callback( ( ) => {
                queuedCountAtExecute = pendingBatchOperations.Count;
                foreach ((TaskCompletionSource<bool> tcs, bool result) in pendingBatchOperations) {
                    tcs.SetResult( result );
                }
            } );

        _ = db.Setup( d => d.KeyExpireAsync(
                "meta:track:USRC12345678", expectedExpiry, ExpireWhen.Always, CommandFlags.None ) )
            .Callback( ( ) => batchCompletedBeforeMetaExpire =
                queuedCountAtExecute == 3 && pendingBatchOperations.All( static op => op.Tcs.Task.IsCompletedSuccessfully ) )
            .ReturnsAsync( true );

        string existingMetaJson = $$"""{"rkey":"track:USRC12345678","cardId":"abc","recordUri":"{{RecordUri}}","indexVersion":2}""";
        _ = db.Setup( d => d.StringGetWithExpiryAsync( "meta:track:USRC12345678", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( new RedisValueWithExpiry( existingMetaJson, TimeSpan.FromDays( 2 ) ) );
        _ = db.Setup( d => d.SetMembersAsync( "keys:track:USRC12345678", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( ["meta:track:USRC12345678", "lookup:isrc:USRC12345678", "lookup:card:abc"] );

        RedisMediaLinkCache cache = new(
            redis.Object,
            Mock.Of<IATProtoStorageService>( ),
            Mock.Of<ILogger<RedisMediaLinkCache>>( ),
            cacheDays: CacheDays,
            userDID: UserDid
        );

        await cache.AddInputLinksAsync( RecordUri, CreateResult( ) ).WaitAsync( TestContext.CancellationToken );

        Assert.AreEqual( 3, queuedCountAtExecute, "All 3 non-meta KeyExpireAsync tasks must be queued before batch.Execute() runs" );
        Assert.IsTrue( batchCompletedBeforeMetaExpire, "meta:{rkey} must be refreshed only after the secondary-key batch completes" );
        db.Verify( d => d.CreateBatch( It.IsAny<object?>( ) ), Times.Once );
        batch.Verify( b => b.Execute( ), Times.Once );
        batch.Verify(
            b => b.KeyExpireAsync(
                It.IsAny<RedisKey>( ),
                expectedExpiry,
                ExpireWhen.Always,
                CommandFlags.None
            ),
            Times.Exactly( 3 )
        );
        batch.Verify(
            b => b.KeyExpireAsync(
                "meta:track:USRC12345678",
                It.IsAny<TimeSpan?>( ),
                It.IsAny<ExpireWhen>( ),
                It.IsAny<CommandFlags>( )
            ),
            Times.Never
        );
        batch.Verify(
            b => b.KeyExpireAsync(
                "lookup:isrc:USRC12345678",
                expectedExpiry,
                ExpireWhen.Always,
                CommandFlags.None
            ),
            Times.Once
        );
        batch.Verify(
            b => b.KeyExpireAsync(
                "lookup:card:abc",
                expectedExpiry,
                ExpireWhen.Always,
                CommandFlags.None
            ),
            Times.Once
        );
        batch.Verify(
            b => b.KeyExpireAsync(
                "keys:track:USRC12345678",
                expectedExpiry,
                ExpireWhen.Always,
                CommandFlags.None
            ),
            Times.Once
        );
        db.Verify(
            d => d.KeyExpireAsync(
                "meta:track:USRC12345678",
                expectedExpiry,
                ExpireWhen.Always,
                CommandFlags.None
            ),
            Times.Once
        );
        db.Verify(
            d => d.StringSetAsync(
                It.IsAny<RedisKey>( ),
                It.IsAny<RedisValue>( ),
                It.IsAny<Expiration>( ),
                It.IsAny<ValueCondition>( ),
                It.IsAny<CommandFlags>( )
            ),
            Times.Never
        );
    }

    /// <summary>
    /// When an entry is already cached under the same URI and <c>meta:{rkey}</c> has no TTL set
    /// (<see cref="RedisValueWithExpiry.Expiry"/> is <see langword="null"/>),
    /// <see cref="RedisMediaLinkCache.AddInputLinksAsync"/> refreshes secondary keys plus
    /// <c>keys:{rkey}</c> in a single pipelined <see cref="IBatch"/> and then sets the TTL on
    /// <c>meta:{rkey}</c> last.
    /// </summary>
    [TestMethod]
    [Timeout( 10000, CooperativeCancellation = true )]
    public async Task AddInputLinksAsync_WhenExistingExpiryIsNull_RefreshesSecondaryTtlsInBatchThenMetaLast( ) {
        Mock<IConnectionMultiplexer> redis = new( );
        Mock<IDatabase> db = new( );
        Mock<IBatch> batch = new( );
        _ = redis.Setup( r => r.GetDatabase( It.IsAny<int>( ), It.IsAny<object?>( ) ) ).Returns( db.Object );
        _ = db.Setup( d => d.CreateBatch( It.IsAny<object?>( ) ) ).Returns( batch.Object );

        TimeSpan expectedExpiry = TimeSpan.FromDays( CacheDays );
        List<(TaskCompletionSource<bool> Tcs, bool Result)> pendingBatchOperations = [];
        int queuedCountAtExecute = 0;

        _ = batch.Setup( b => b.KeyExpireAsync(
                It.IsAny<RedisKey>( ), It.IsAny<TimeSpan?>( ), It.IsAny<ExpireWhen>( ), It.IsAny<CommandFlags>( ) ) )
            .Returns( ( ) => {
                TaskCompletionSource<bool> tcs = new( TaskCreationOptions.RunContinuationsAsynchronously );
                pendingBatchOperations.Add( (tcs, true) );
                return tcs.Task;
            } );
        _ = batch.Setup( b => b.Execute( ) )
            .Callback( ( ) => {
                queuedCountAtExecute = pendingBatchOperations.Count;
                foreach ((TaskCompletionSource<bool> tcs, bool result) in pendingBatchOperations) {
                    tcs.SetResult( result );
                }
            } );
        _ = db.Setup( d => d.KeyExpireAsync(
                "meta:track:USRC12345678", expectedExpiry, ExpireWhen.Always, CommandFlags.None ) )
            .ReturnsAsync( true );

        string existingMetaJson = $$"""{"rkey":"track:USRC12345678","cardId":"abc","recordUri":"{{RecordUri}}","indexVersion":2}""";
        _ = db.Setup( d => d.StringGetWithExpiryAsync( "meta:track:USRC12345678", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( new RedisValueWithExpiry( existingMetaJson, null ) );
        _ = db.Setup( d => d.SetMembersAsync( "keys:track:USRC12345678", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( ["meta:track:USRC12345678", "lookup:isrc:USRC12345678"] );

        RedisMediaLinkCache cache = new(
            redis.Object,
            Mock.Of<IATProtoStorageService>( ),
            Mock.Of<ILogger<RedisMediaLinkCache>>( ),
            cacheDays: CacheDays,
            userDID: UserDid
        );

        await cache.AddInputLinksAsync( RecordUri, CreateResult( ) ).WaitAsync( TestContext.CancellationToken );

        Assert.AreEqual( 2, queuedCountAtExecute, "Secondary key and keys:{rkey} must be queued before batch.Execute() runs" );
        db.Verify( d => d.CreateBatch( It.IsAny<object?>( ) ), Times.Once );
        batch.Verify( b => b.Execute( ), Times.Once );
        batch.Verify(
            b => b.KeyExpireAsync(
                It.IsAny<RedisKey>( ),
                expectedExpiry,
                ExpireWhen.Always,
                CommandFlags.None
            ),
            Times.Exactly( 2 )
        );
        db.Verify(
            d => d.KeyExpireAsync(
                "meta:track:USRC12345678",
                expectedExpiry,
                ExpireWhen.Always,
                CommandFlags.None
            ),
            Times.Once
        );
        db.Verify(
            d => d.StringSetAsync(
                It.IsAny<RedisKey>( ),
                It.IsAny<RedisValue>( ),
                It.IsAny<Expiration>( ),
                It.IsAny<ValueCondition>( ),
                It.IsAny<CommandFlags>( )
            ),
            Times.Never
        );
    }

    /// <summary>
    /// When <c>meta:{rkey}</c> exists below its refresh threshold but the <c>keys:{rkey}</c>
    /// tracking set is missing or empty, <see cref="RedisMediaLinkCache.AddInputLinksAsync"/> falls
    /// back to a full pointer and tracking-set rebuild and writes <c>meta:{rkey}</c> last as the
    /// commit marker.
    /// </summary>
    [TestMethod]
    [Timeout( 10000, CooperativeCancellation = true )]
    public async Task AddInputLinksAsync_WhenTrackingSetIsMissing_FallsBackToFullRebuildWithMetaWrittenLast( ) {
        Mock<IConnectionMultiplexer> redis = new( );
        Mock<IDatabase> db = new( );
        _ = redis.Setup( r => r.GetDatabase( It.IsAny<int>( ), It.IsAny<object?>( ) ) ).Returns( db.Object );

        List<string> writeSteps = [];
        string existingMetaJson = $$"""{"rkey":"track:USRC12345678","cardId":"abc","recordUri":"{{RecordUri}}","indexVersion":2}""";
        _ = db.Setup( d => d.StringGetWithExpiryAsync( "meta:track:USRC12345678", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( new RedisValueWithExpiry( existingMetaJson, TimeSpan.FromDays( 2 ) ) );
        _ = db.Setup( d => d.SetMembersAsync( "keys:track:USRC12345678", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( [] );
        _ = db.Setup( d => d.ScriptEvaluateAsync(
                It.IsAny<string>( ),
                It.IsAny<RedisKey[]?>( ),
                It.IsAny<RedisValue[]?>( ),
                It.IsAny<CommandFlags>( ) ) )
            .Callback<string, RedisKey[]?, RedisValue[]?, CommandFlags>( ( _, keys, _, _ ) =>
                writeSteps.Add( $"eval:{keys![0]}" ) )
            .ReturnsAsync( (RedisResult)RedisResult.Create( (RedisValue)1 ) );
        _ = db.Setup( d => d.StringSetAsync(
                It.IsAny<RedisKey>( ),
                It.IsAny<RedisValue>( ),
                It.IsAny<Expiration>( ),
                It.IsAny<ValueCondition>( ),
                It.IsAny<CommandFlags>( ) ) )
            .Callback<RedisKey, RedisValue, Expiration, ValueCondition, CommandFlags>( ( key, _, _, _, _ ) =>
                writeSteps.Add( $"set:{key}" ) )
            .ReturnsAsync( true );
        _ = db.Setup( d => d.SetAddAsync(
                "keys:track:USRC12345678",
                It.IsAny<RedisValue[]>( ),
                It.IsAny<CommandFlags>( ) ) )
            .Callback( ( ) => writeSteps.Add( "sadd:keys:track:USRC12345678" ) )
            .ReturnsAsync( 6 );
        _ = db.Setup( d => d.KeyExpireAsync(
                "keys:track:USRC12345678",
                It.IsAny<TimeSpan?>( ),
                It.IsAny<ExpireWhen>( ),
                It.IsAny<CommandFlags>( ) ) )
            .Callback( ( ) => writeSteps.Add( "expire:keys:track:USRC12345678" ) )
            .ReturnsAsync( true );
        _ = db.Setup( d => d.StringGetAsync( "meta:track:USRC12345678", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( existingMetaJson );

        RedisMediaLinkCache cache = new(
            redis.Object,
            Mock.Of<IATProtoStorageService>( ),
            Mock.Of<ILogger<RedisMediaLinkCache>>( ),
            cacheDays: CacheDays,
            userDID: UserDid
        );

        await cache.AddInputLinksAsync( RecordUri, CreateResult( ) ).WaitAsync( TestContext.CancellationToken );

        Expiration expectedExpiration = new( TimeSpan.FromDays( CacheDays ) );
        long expectedTtlMs = (long)TimeSpan.FromDays( CacheDays ).TotalMilliseconds;
        db.Verify( d => d.CreateBatch( It.IsAny<object?>( ) ), Times.Never );
        Assert.AreEqual( "set:meta:track:USRC12345678", writeSteps[^1],
            "meta:{rkey} must be written strictly last after all secondary pointers and keys:{rkey}" );
        db.Verify(
            d => d.StringSetAsync(
                "meta:track:USRC12345678",
                It.Is<RedisValue>( json => json.ToString( ).Contains( "\"indexVersion\":2", StringComparison.Ordinal ) ),
                expectedExpiration,
                ValueCondition.Always,
                CommandFlags.None
            ),
            Times.Once
        );
        db.Verify(
            d => d.ScriptEvaluateAsync(
                It.IsAny<string>( ),
                It.Is<RedisKey[]?>( keys => keys != null && keys.Length == 1 && keys[0] == "lookup:isrc:USRC12345678" ),
                It.Is<RedisValue[]?>( vals => vals != null && vals.Length == 2 && vals[0] == RecordUri && vals[1] == expectedTtlMs ),
                CommandFlags.None
            ),
            Times.Once
        );
        db.Verify(
            d => d.ScriptEvaluateAsync(
                It.IsAny<string>( ),
                It.Is<RedisKey[]?>( keys => keys != null && keys.Length == 1 && keys[0] == "lookup:provider:Spotify:abc123" ),
                It.Is<RedisValue[]?>( vals => vals != null && vals.Length == 2 && vals[0] == RecordUri && vals[1] == expectedTtlMs ),
                CommandFlags.None
            ),
            Times.Once
        );
        db.Verify(
            d => d.KeyDeleteAsync( "keys:track:USRC12345678", CommandFlags.None ),
            Times.Once
        );
        db.Verify(
            d => d.SetAddAsync(
                "keys:track:USRC12345678",
                It.Is<RedisValue[]>( keys => keys.Length >= 5 && keys.Contains( (RedisValue)"meta:track:USRC12345678" ) ),
                CommandFlags.None
            ),
            Times.Once
        );
        db.Verify(
            d => d.KeyExpireAsync(
                "keys:track:USRC12345678",
                TimeSpan.FromDays( CacheDays ),
                ExpireWhen.Always,
                CommandFlags.None
            ),
            Times.Once
        );
    }

    /// <summary>
    /// When <c>meta:{rkey}</c> exists below its refresh threshold and any tracked secondary key
    /// returns <see langword="false"/> from batched <c>KeyExpireAsync</c> (expired or evicted),
    /// <see cref="RedisMediaLinkCache.AddInputLinksAsync"/> leaves <c>meta:{rkey}</c> unrefreshed
    /// during the failed refresh attempt and falls through to a full index rebuild.
    /// </summary>
    [TestMethod]
    [Timeout( 10000, CooperativeCancellation = true )]
    public async Task AddInputLinksAsync_WhenAnySecondaryKeyExpireReturnsFalse_SkipsMetaExpireAndFallsBackToFullRebuild( ) {
        Mock<IConnectionMultiplexer> redis = new( );
        Mock<IDatabase> db = new( );
        Mock<IBatch> batch = new( );
        _ = redis.Setup( r => r.GetDatabase( It.IsAny<int>( ), It.IsAny<object?>( ) ) ).Returns( db.Object );
        _ = db.Setup( d => d.CreateBatch( It.IsAny<object?>( ) ) ).Returns( batch.Object );

        List<(TaskCompletionSource<bool> Tcs, bool Result)> pendingBatchOperations = [];
        _ = batch.Setup( b => b.KeyExpireAsync(
                It.IsAny<RedisKey>( ), It.IsAny<TimeSpan?>( ), It.IsAny<ExpireWhen>( ), It.IsAny<CommandFlags>( ) ) )
            .Returns<RedisKey, TimeSpan?, ExpireWhen, CommandFlags>( ( key, _, _, _ ) => {
                TaskCompletionSource<bool> tcs = new( TaskCreationOptions.RunContinuationsAsynchronously );
                bool exists = key != "lookup:isrc:USRC12345678";
                pendingBatchOperations.Add( (tcs, exists) );
                return tcs.Task;
            } );
        _ = batch.Setup( b => b.Execute( ) )
            .Callback( ( ) => {
                foreach ((TaskCompletionSource<bool> tcs, bool result) in pendingBatchOperations) {
                    tcs.SetResult( result );
                }
            } );

        string existingMetaJson = $$"""{"rkey":"track:USRC12345678","cardId":"abc","recordUri":"{{RecordUri}}","indexVersion":2}""";
        _ = db.Setup( d => d.StringGetWithExpiryAsync( "meta:track:USRC12345678", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( new RedisValueWithExpiry( existingMetaJson, TimeSpan.FromDays( 2 ) ) );
        _ = db.Setup( d => d.SetMembersAsync( "keys:track:USRC12345678", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( ["meta:track:USRC12345678", "lookup:isrc:USRC12345678"] );
        _ = db.Setup( d => d.ScriptEvaluateAsync(
                It.IsAny<string>( ),
                It.IsAny<RedisKey[]?>( ),
                It.IsAny<RedisValue[]?>( ),
                It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( (RedisResult)RedisResult.Create( (RedisValue)1 ) );
        _ = db.Setup( d => d.StringSetAsync(
                It.IsAny<RedisKey>( ),
                It.IsAny<RedisValue>( ),
                It.IsAny<Expiration>( ),
                It.IsAny<ValueCondition>( ),
                It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( true );
        _ = db.Setup( d => d.StringGetAsync( "meta:track:USRC12345678", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( existingMetaJson );

        RedisMediaLinkCache cache = new(
            redis.Object,
            Mock.Of<IATProtoStorageService>( ),
            Mock.Of<ILogger<RedisMediaLinkCache>>( ),
            cacheDays: CacheDays,
            userDID: UserDid
        );

        await cache.AddInputLinksAsync( RecordUri, CreateResult( ) ).WaitAsync( TestContext.CancellationToken );

        Expiration expectedExpiration = new( TimeSpan.FromDays( CacheDays ) );
        long expectedTtlMs = (long)TimeSpan.FromDays( CacheDays ).TotalMilliseconds;
        batch.Verify( b => b.Execute( ), Times.Once );
        db.Verify(
            d => d.KeyExpireAsync(
                "meta:track:USRC12345678",
                It.IsAny<TimeSpan?>( ),
                It.IsAny<ExpireWhen>( ),
                It.IsAny<CommandFlags>( )
            ),
            Times.Never
        );
        db.Verify(
            d => d.StringSetAsync(
                "meta:track:USRC12345678",
                It.Is<RedisValue>( json => json.ToString( ).Contains( "\"indexVersion\":2", StringComparison.Ordinal ) ),
                expectedExpiration,
                ValueCondition.Always,
                CommandFlags.None
            ),
            Times.Once
        );
        db.Verify(
            d => d.ScriptEvaluateAsync(
                It.IsAny<string>( ),
                It.Is<RedisKey[]?>( keys => keys != null && keys.Length == 1 && keys[0] == "lookup:isrc:USRC12345678" ),
                It.Is<RedisValue[]?>( vals => vals != null && vals.Length == 2 && vals[0] == RecordUri && vals[1] == expectedTtlMs ),
                CommandFlags.None
            ),
            Times.Once
        );
        db.Verify(
            d => d.SetAddAsync(
                "keys:track:USRC12345678",
                It.Is<RedisValue[]>( keys => keys.Length >= 5 && keys.Contains( (RedisValue)"meta:track:USRC12345678" ) ),
                CommandFlags.None
            ),
            Times.Once
        );
    }

    /// <summary>
    /// Verifies that indexing a historical PDS record whose AT-URI contains a legacy rkey such as
    /// <c>track:---</c> preserves that exact rkey and URI-derived card ID in <c>meta:{rkey}</c> AND
    /// writes dual <c>lookup:card:</c> pointers for both the URI-derived card ID and the canonical
    /// <c>metadata:</c> card ID produced by <see cref="RecordKeyGenerator.GenerateRkey(MediaLinkResult)"/>.
    /// </summary>
    [TestMethod]
    [Timeout( 10000, CooperativeCancellation = true )]
    public async Task IndexResultAsync_WithHistoricalAtUriRkey_PreservesUriRkeyAndIndexesDualCardIds( ) {
        const string HistoricalRkey = "track:---";
        string historicalUri = $"at://{UserDid}/link.bridgebeats.lookup/{HistoricalRkey}";
        string expectedCardId = RecordKeyGenerator.GenerateCardId( HistoricalRkey );

        Mock<IConnectionMultiplexer> redis = new( );
        Mock<IDatabase> db = new( );
        _ = redis.Setup( r => r.GetDatabase( It.IsAny<int>( ), It.IsAny<object?>( ) ) ).Returns( db.Object );
        _ = db.Setup( d => d.SetMembersAsync( $"keys:{HistoricalRkey}", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( [] );
        _ = db.Setup( d => d.StringSetAsync(
                It.IsAny<RedisKey>( ),
                It.IsAny<RedisValue>( ),
                It.IsAny<Expiration>( ),
                It.IsAny<ValueCondition>( ),
                It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( true );
        _ = db.Setup( d => d.StringGetAsync( $"meta:{HistoricalRkey}", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( "{}" );

        MediaLinkResult historicalResult = new( );
        historicalResult.Results[SupportedProviders.Spotify] = new MusicLookupResult {
            Artist = "Legacy Artist",
            Title = "Legacy Track",
            ExternalId = "---",
            URL = "https://open.spotify.com/track/legacy123",
            IsAlbum = false
        };
        string generatedRkey = RecordKeyGenerator.GenerateRkey( historicalResult );
        string expectedGeneratedCardId = RecordKeyGenerator.GenerateCardId( generatedRkey );
        Assert.AreNotEqual( HistoricalRkey, generatedRkey );
        Assert.AreNotEqual( expectedCardId, expectedGeneratedCardId );

        RedisMediaLinkCache cache = new(
            redis.Object,
            Mock.Of<IATProtoStorageService>( ),
            Mock.Of<ILogger<RedisMediaLinkCache>>( ),
            cacheDays: CacheDays,
            userDID: UserDid
        );

        await cache.IndexResultAsync( historicalResult, historicalUri, TestContext.CancellationToken )
            .WaitAsync( TestContext.CancellationToken );

        Expiration expectedExpiration = new( TimeSpan.FromDays( CacheDays ) );
        db.Verify(
            d => d.StringGetWithExpiryAsync( It.IsAny<RedisKey>( ), It.IsAny<CommandFlags>( ) ),
            Times.Never
        );
        db.Verify(
            d => d.SetMembersAsync( $"keys:{HistoricalRkey}", CommandFlags.None ),
            Times.Once
        );
        db.Verify(
            d => d.StringSetAsync(
                $"lookup:card:{expectedCardId}",
                historicalUri,
                expectedExpiration,
                ValueCondition.Always,
                CommandFlags.None
            ),
            Times.Once
        );
        db.Verify(
            d => d.StringSetAsync(
                $"lookup:card:{expectedGeneratedCardId}",
                historicalUri,
                expectedExpiration,
                ValueCondition.Always,
                CommandFlags.None
            ),
            Times.Once
        );
        db.Verify(
            d => d.StringSetAsync(
                $"meta:{HistoricalRkey}",
                It.Is<RedisValue>( json => json.ToString( ).Contains( $"\"cardId\":\"{expectedCardId}\"", StringComparison.Ordinal )
                    && json.ToString( ).Contains( "\"indexVersion\":2", StringComparison.Ordinal ) ),
                expectedExpiration,
                ValueCondition.Always,
                CommandFlags.None
            ),
            Times.Once
        );
        db.Verify(
            d => d.SetAddAsync(
                $"keys:{HistoricalRkey}",
                It.Is<RedisValue[]>( keys => keys.Contains( (RedisValue)$"lookup:card:{expectedCardId}" )
                    && keys.Contains( (RedisValue)$"lookup:card:{expectedGeneratedCardId}" ) ),
                CommandFlags.None
            ),
            Times.Once
        );
    }

    /// <summary>
    /// Verifies that on a Redis <c>lookup:isrc:</c> miss followed by a PDS fallback hit,
    /// <see cref="RedisMediaLinkCache.TryGetCachedResultByISRCAsync"/> forces a full pointer rebuild
    /// so the missing <c>lookup:isrc:</c> pointer is repaired even when <c>meta:{rkey}</c> still has
    /// remaining TTL above its refresh threshold.
    /// </summary>
    [TestMethod]
    [Timeout( 10000, CooperativeCancellation = true )]
    public async Task TryGetCachedResultByISRCAsync_OnRedisMissWithPdsHit_ForceRebuildsPointersAboveThreshold( ) {
        Mock<IConnectionMultiplexer> redis = new( );
        Mock<IDatabase> db = new( );
        Mock<IATProtoStorageService> atProtoStorage = new( );
        _ = redis.Setup( r => r.GetDatabase( It.IsAny<int>( ), It.IsAny<object?>( ) ) ).Returns( db.Object );

        // lookup:isrc: misses in Redis, even though meta:track: exists with 6 days remaining TTL (> 60%)
        string existingMetaJson = $$"""{"rkey":"track:USRC12345678","cardId":"abc","recordUri":"{{RecordUri}}"}""";
        _ = db.Setup( d => d.StringGetAsync( "lookup:isrc:USRC12345678", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( RedisValue.Null );
        _ = db.Setup( d => d.StringGetWithExpiryAsync( "meta:track:USRC12345678", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( new RedisValueWithExpiry( existingMetaJson, TimeSpan.FromDays( 6 ) ) );
        _ = db.Setup( d => d.StringSetAsync(
                It.IsAny<RedisKey>( ),
                It.IsAny<RedisValue>( ),
                It.IsAny<Expiration>( ),
                It.IsAny<ValueCondition>( ),
                It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( true );
        _ = db.Setup( d => d.StringGetAsync( "meta:track:USRC12345678", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( existingMetaJson );
        _ = atProtoStorage.Setup( s => s.GetMediaLinkResultAsync( RecordUri ) )
            .ReturnsAsync( CreateResult( ) );

        RedisMediaLinkCache cache = new(
            redis.Object,
            atProtoStorage.Object,
            Mock.Of<ILogger<RedisMediaLinkCache>>( ),
            cacheDays: CacheDays,
            userDID: UserDid
        );

        (MediaLinkResult result, string recordUri, bool isStale)? hit =
            await cache.TryGetCachedResultByISRCAsync( "USRC12345678" ).WaitAsync( TestContext.CancellationToken );

        Assert.IsNotNull( hit );
        Assert.AreEqual( RecordUri, hit.Value.recordUri );

        Expiration expectedExpiration = new( TimeSpan.FromDays( CacheDays ) );
        db.Verify(
            d => d.StringGetWithExpiryAsync( It.IsAny<RedisKey>( ), It.IsAny<CommandFlags>( ) ),
            Times.Never
        );
        db.Verify(
            d => d.StringSetAsync(
                "lookup:isrc:USRC12345678",
                RecordUri,
                expectedExpiration,
                ValueCondition.Always,
                CommandFlags.None
            ),
            Times.Once
        );
        db.Verify(
            d => d.StringSetAsync(
                "meta:track:USRC12345678",
                It.IsAny<RedisValue>( ),
                expectedExpiration,
                ValueCondition.Always,
                CommandFlags.None
            ),
            Times.Once
        );
    }

    /// <summary>
    /// Verifies that <see cref="RedisMediaLinkCache.AddInputLinksAsync"/> skips unsanitizable
    /// external IDs (<c>"!!!"</c>, <c>"---"</c>) and chooses <c>lookup:upc:</c> versus
    /// <c>lookup:isrc:</c> using each provider entry's own <see cref="MusicLookupResult.IsAlbum"/>
    /// value, inheriting the record's own <c>album:</c>/<c>track:</c> kind when
    /// <see cref="MusicLookupResult.IsAlbum"/> is <see langword="null"/> while still honoring
    /// explicit <see langword="false"/>/<see langword="true"/> per provider.
    /// </summary>
    [TestMethod]
    [Timeout( 10000, CooperativeCancellation = true )]
    public async Task AddInputLinksAsync_WithInvalidAndMixedKindExternalIds_SkipsInvalidIdsAndInheritsRecordKindForNullIsAlbum( ) {
        const string MixedUri = $"at://{UserDid}/link.bridgebeats.lookup/album:012345678905";
        HashSet<string> conditionallyWrittenKeys = new( StringComparer.Ordinal );
        Mock<IConnectionMultiplexer> redis = new( );
        Mock<IDatabase> db = new( );
        _ = redis.Setup( r => r.GetDatabase( It.IsAny<int>( ), It.IsAny<object?>( ) ) ).Returns( db.Object );
        _ = db.Setup( d => d.StringGetWithExpiryAsync( "meta:album:012345678905", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( new RedisValueWithExpiry( RedisValue.Null, null ) );
        _ = db.Setup( d => d.ScriptEvaluateAsync(
                It.IsAny<string>( ),
                It.IsAny<RedisKey[]?>( ),
                It.IsAny<RedisValue[]?>( ),
                It.IsAny<CommandFlags>( ) ) )
            .Callback<string, RedisKey[]?, RedisValue[]?, CommandFlags>( ( _, keys, _, _ ) => {
                _ = conditionallyWrittenKeys.Add( keys![0].ToString( ) );
            } )
            .ReturnsAsync( (RedisResult)RedisResult.Create( (RedisValue)1 ) );
        _ = db.Setup( d => d.StringSetAsync(
                It.IsAny<RedisKey>( ),
                It.IsAny<RedisValue>( ),
                It.IsAny<Expiration>( ),
                It.IsAny<ValueCondition>( ),
                It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( true );
        _ = db.Setup( d => d.StringGetAsync( "meta:album:012345678905", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( "{}" );

        MediaLinkResult mixedResult = new( );
        mixedResult.Results[SupportedProviders.Spotify] = new MusicLookupResult {
            Artist = "Mixed Artist",
            Title = "Null IsAlbum Album Entry",
            ExternalId = "012345678905!@#",
            URL = "https://open.spotify.com/album/alb123",
            IsAlbum = null
        };
        mixedResult.Results[SupportedProviders.Tidal] = new MusicLookupResult {
            Artist = "Mixed Artist",
            Title = "Explicit Track Override Entry",
            ExternalId = "us-rc1-2345678!@#",
            URL = "https://tidal.com/browse/track/999",
            IsAlbum = false
        };
        mixedResult.Results[SupportedProviders.AppleMusic] = new MusicLookupResult {
            Artist = "Mixed Artist",
            Title = "Invalid ExternalId Entry",
            ExternalId = "---!!!",
            URL = "https://music.apple.com/us/album/mixed/12345",
            IsAlbum = true
        };

        RedisMediaLinkCache cache = new(
            redis.Object,
            Mock.Of<IATProtoStorageService>( ),
            Mock.Of<ILogger<RedisMediaLinkCache>>( ),
            cacheDays: CacheDays,
            userDID: UserDid
        );

        await cache.AddInputLinksAsync( MixedUri, mixedResult ).WaitAsync( TestContext.CancellationToken );

        // IsAlbum == null on an album: record inherits album kind -> lookup:upc:
        Assert.Contains( "lookup:upc:012345678905", conditionallyWrittenKeys );
        Assert.DoesNotContain( "lookup:isrc:012345678905", conditionallyWrittenKeys );

        // Explicit IsAlbum == false on an album: record still wins -> lookup:isrc:
        Assert.Contains( "lookup:isrc:US-RC1-2345678", conditionallyWrittenKeys );
        Assert.DoesNotContain( "lookup:upc:US-RC1-2345678", conditionallyWrittenKeys );

        // Unsanitizable external IDs are never indexed
        Assert.DoesNotContain(
            static k => k.Contains( "---", StringComparison.Ordinal ) || k.Contains( "!!!", StringComparison.Ordinal ),
            conditionallyWrittenKeys
        );
    }

    /// <summary>
    /// Verifies that malformed or non-three-segment <c>recordUri</c> values (query/fragment
    /// delimiters, internal whitespace, wrong segment count, non-<c>at://</c> scheme, or rkeys
    /// exceeding 512 characters) fall back to <see cref="RecordKeyGenerator.GenerateRkey(MediaLinkResult)"/>.
    /// </summary>
    /// <param name="malformedUri">The malformed URI to test; <c>{long}</c> expands to 513 characters.</param>
    [TestMethod]
    [DataRow( "https://bridgebeats.link/record/track:OTHER" )]
    [DataRow( "at://did:plc:testuser1234567890abcd/track:OTHER" )]
    [DataRow( "at://did:plc:testuser1234567890abcd/link.bridgebeats.lookup/track:OTHER/extra" )]
    [DataRow( "at://did:plc:testuser1234567890abcd/link.bridgebeats.lookup/track:OTHER?foo=bar" )]
    [DataRow( "at://did:plc:testuser1234567890abcd/link.bridgebeats.lookup/track:OTHER#frag" )]
    [DataRow( "at://did:plc:testuser1234567890abcd/link.bridgebeats.lookup/track: OTHER" )]
    [DataRow( "at://did:plc:testuser1234567890abcd/link.bridgebeats.lookup/{long}" )]
    [Timeout( 10000, CooperativeCancellation = true )]
    public async Task AddInputLinksAsync_WithMalformedRecordUri_FallsBackToGeneratedRkey( string malformedUri ) {
        string uri = malformedUri.Replace( "{long}", new string( 'a', 513 ), StringComparison.Ordinal );
        Mock<IConnectionMultiplexer> redis = new( );
        Mock<IDatabase> db = new( );
        _ = redis.Setup( r => r.GetDatabase( It.IsAny<int>( ), It.IsAny<object?>( ) ) ).Returns( db.Object );
        _ = db.Setup( d => d.StringGetWithExpiryAsync( $"meta:{DefaultRkey}", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( new RedisValueWithExpiry( RedisValue.Null, null ) );
        _ = db.Setup( d => d.ScriptEvaluateAsync(
                It.IsAny<string>( ),
                It.IsAny<RedisKey[]?>( ),
                It.IsAny<RedisValue[]?>( ),
                It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( (RedisResult)RedisResult.Create( (RedisValue)1 ) );
        _ = db.Setup( d => d.StringSetAsync(
                It.IsAny<RedisKey>( ),
                It.IsAny<RedisValue>( ),
                It.IsAny<Expiration>( ),
                It.IsAny<ValueCondition>( ),
                It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( true );
        _ = db.Setup( d => d.StringGetAsync( $"meta:{DefaultRkey}", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( "{}" );

        RedisMediaLinkCache cache = new(
            redis.Object,
            Mock.Of<IATProtoStorageService>( ),
            Mock.Of<ILogger<RedisMediaLinkCache>>( ),
            cacheDays: CacheDays,
            userDID: UserDid
        );

        await cache.AddInputLinksAsync( uri, CreateResult( ) ).WaitAsync( TestContext.CancellationToken );

        db.Verify(
            d => d.StringSetAsync(
                $"meta:{DefaultRkey}",
                It.IsAny<RedisValue>( ),
                new Expiration( TimeSpan.FromDays( CacheDays ) ),
                ValueCondition.Always,
                CommandFlags.None
            ),
            Times.Once
        );
    }

    /// <summary>
    /// Verifies ISRC and UPC write/read symmetry when external IDs contain stripped punctuation
    /// (for example <c>"us!rc12345678"</c> and <c>"0123!45678905"</c>), and confirms unusable IDs
    /// (<c>"!!!"</c>, <c>"---"</c>) return <see langword="null"/> without querying Redis or the PDS.
    /// </summary>
    [TestMethod]
    [Timeout( 10000, CooperativeCancellation = true )]
    public async Task ExternalIdReadAndWrite_SanitizeConsistentlyAndShortCircuitUnusableIds( ) {
        Dictionary<string, string> stringStore = new( StringComparer.Ordinal );
        Mock<IConnectionMultiplexer> redis = new( );
        Mock<IDatabase> db = new( );
        Mock<IATProtoStorageService> atProtoStorage = new( );
        _ = redis.Setup( r => r.GetDatabase( It.IsAny<int>( ), It.IsAny<object?>( ) ) ).Returns( db.Object );
        _ = db.Setup( d => d.StringGetWithExpiryAsync( It.IsAny<RedisKey>( ), It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( new RedisValueWithExpiry( RedisValue.Null, null ) );
        _ = db.Setup( d => d.ScriptEvaluateAsync(
                It.IsAny<string>( ),
                It.IsAny<RedisKey[]?>( ),
                It.IsAny<RedisValue[]?>( ),
                It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( ( string _, RedisKey[]? keys, RedisValue[]? values, CommandFlags _ ) => {
                string key = keys![0].ToString( );
                string targetUri = values![0].ToString( );
                if (!stringStore.TryGetValue( key, out string? existing ) || existing == targetUri) {
                    stringStore[key] = targetUri;
                    return RedisResult.Create( (RedisValue)1 );
                }
                return RedisResult.Create( (RedisValue)0 );
            } );
        _ = db.Setup( d => d.StringSetAsync(
                It.IsAny<RedisKey>( ),
                It.IsAny<RedisValue>( ),
                It.IsAny<Expiration>( ),
                It.IsAny<ValueCondition>( ),
                It.IsAny<CommandFlags>( ) ) )
            .Callback<RedisKey, RedisValue, Expiration, ValueCondition, CommandFlags>( ( key, value, _, _, _ ) =>
                stringStore[key.ToString( )] = value.ToString( ) )
            .ReturnsAsync( true );
        _ = db.Setup( d => d.StringGetAsync( It.IsAny<RedisKey>( ), It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( ( RedisKey key, CommandFlags _ ) =>
                stringStore.TryGetValue( key.ToString( ), out string? val ) ? (RedisValue)val : RedisValue.Null );

        MediaLinkResult trackResult = new( );
        trackResult.Results[SupportedProviders.Spotify] = new MusicLookupResult {
            Artist = "Track Artist",
            Title = "Track Title",
            ExternalId = "us!rc12345678",
            URL = "https://open.spotify.com/track/abc123",
            IsAlbum = false
        };

        const string AlbumUri = $"at://{UserDid}/link.bridgebeats.lookup/album:012345678905";
        MediaLinkResult albumResult = new( );
        albumResult.Results[SupportedProviders.Spotify] = new MusicLookupResult {
            Artist = "Album Artist",
            Title = "Album Title",
            ExternalId = "0123!45678905",
            URL = "https://open.spotify.com/album/alb123",
            IsAlbum = true
        };

        _ = atProtoStorage.Setup( s => s.GetMediaLinkResultAsync( RecordUri ) ).ReturnsAsync( trackResult );
        _ = atProtoStorage.Setup( s => s.GetMediaLinkResultAsync( AlbumUri ) ).ReturnsAsync( albumResult );

        RedisMediaLinkCache cache = new(
            redis.Object,
            atProtoStorage.Object,
            Mock.Of<ILogger<RedisMediaLinkCache>>( ),
            cacheDays: CacheDays,
            userDID: UserDid
        );

        // Write with punctuation-containing external IDs, then read back using punctuated inputs
        await cache.AddInputLinksAsync( RecordUri, trackResult ).WaitAsync( TestContext.CancellationToken );
        await cache.AddInputLinksAsync( AlbumUri, albumResult ).WaitAsync( TestContext.CancellationToken );

        Assert.IsTrue( stringStore.ContainsKey( "lookup:isrc:USRC12345678" ) );
        Assert.IsTrue( stringStore.ContainsKey( "lookup:upc:012345678905" ) );
        db.Invocations.Clear( );

        (MediaLinkResult result, string recordUri, bool isStale)? trackHit =
            await cache.TryGetCachedResultByISRCAsync( "us!rc12345678" ).WaitAsync( TestContext.CancellationToken );
        (MediaLinkResult result, string recordUri, bool isStale)? albumHit =
            await cache.TryGetCachedResultByUPCAsync( "0123!45678905" ).WaitAsync( TestContext.CancellationToken );

        Assert.IsNotNull( trackHit );
        Assert.AreEqual( RecordUri, trackHit.Value.recordUri );
        Assert.IsNotNull( albumHit );
        Assert.AreEqual( AlbumUri, albumHit.Value.recordUri );
        db.Verify( d => d.StringGetAsync( "lookup:isrc:USRC12345678", It.IsAny<CommandFlags>( ) ), Times.Once );
        db.Verify( d => d.StringGetAsync( "lookup:upc:012345678905", It.IsAny<CommandFlags>( ) ), Times.Once );
        db.Verify(
            d => d.StringSetAsync(
                It.IsAny<RedisKey>( ),
                It.IsAny<RedisValue>( ),
                It.IsAny<Expiration>( ),
                It.IsAny<ValueCondition>( ),
                It.IsAny<CommandFlags>( )
            ),
            Times.Never
        );
        db.Verify(
            d => d.ScriptEvaluateAsync(
                It.IsAny<string>( ),
                It.IsAny<RedisKey[]?>( ),
                It.IsAny<RedisValue[]?>( ),
                It.IsAny<CommandFlags>( )
            ),
            Times.Never
        );

        // Unusable external IDs short-circuit before touching Redis or the PDS
        Mock<IConnectionMultiplexer> strictRedis = new( MockBehavior.Strict );
        Mock<IATProtoStorageService> strictPds = new( MockBehavior.Strict );
        RedisMediaLinkCache strictCache = new(
            strictRedis.Object,
            strictPds.Object,
            Mock.Of<ILogger<RedisMediaLinkCache>>( ),
            cacheDays: CacheDays,
            userDID: UserDid
        );

        Assert.IsNull( await strictCache.TryGetCachedResultByISRCAsync( "!!!" ).WaitAsync( TestContext.CancellationToken ) );
        Assert.IsNull( await strictCache.TryGetCachedResultByISRCAsync( "---" ).WaitAsync( TestContext.CancellationToken ) );
        Assert.IsNull( await strictCache.TryGetCachedResultByUPCAsync( "!!!" ).WaitAsync( TestContext.CancellationToken ) );
        Assert.IsNull( await strictCache.TryGetCachedResultByUPCAsync( "---" ).WaitAsync( TestContext.CancellationToken ) );
    }

    /// <summary>
    /// Verifies that on a Redis <c>lookup:isrc:</c> or <c>lookup:upc:</c> miss, PDS fallback probes
    /// canonical uppercase first, then distinct legacy lowercase and preserved-case candidates in
    /// order, re-indexing a legacy hit under its historical URI <c>rkey</c> with canonical uppercase
    /// <c>lookup:isrc:</c> and dual card IDs while avoiding duplicate probes for numeric-only UPCs.
    /// </summary>
    [TestMethod]
    [Timeout( 10000, CooperativeCancellation = true )]
    public async Task ExternalIdPdsFallback_ProbesCanonicalThenLegacyLowercaseAndPreservedCaseInOrder( ) {
        Dictionary<string, string> stringStore = new( StringComparer.Ordinal );
        List<string> pdsProbes = [];

        Mock<IConnectionMultiplexer> redis = new( );
        Mock<IDatabase> db = new( );
        Mock<IATProtoStorageService> atProtoStorage = new( );
        _ = redis.Setup( r => r.GetDatabase( It.IsAny<int>( ), It.IsAny<object?>( ) ) ).Returns( db.Object );
        _ = db.Setup( d => d.StringGetAsync( It.IsAny<RedisKey>( ), It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( ( RedisKey key, CommandFlags _ ) =>
                stringStore.TryGetValue( key.ToString( ), out string? val ) ? (RedisValue)val : RedisValue.Null );
        _ = db.Setup( d => d.StringSetAsync(
                It.IsAny<RedisKey>( ),
                It.IsAny<RedisValue>( ),
                It.IsAny<Expiration>( ),
                It.IsAny<ValueCondition>( ),
                It.IsAny<CommandFlags>( ) ) )
            .Callback<RedisKey, RedisValue, Expiration, ValueCondition, CommandFlags>( ( key, value, _, _, _ ) =>
                stringStore[key.ToString( )] = value.ToString( ) )
            .ReturnsAsync( true );

        const string LegacyLowerRkey = "track:usrc12345678";
        string legacyLowerUri = $"at://{UserDid}/link.bridgebeats.lookup/{LegacyLowerRkey}";
        MediaLinkResult legacyLowerResult = new( );
        legacyLowerResult.Results[SupportedProviders.Spotify] = new MusicLookupResult {
            Artist = "Legacy Lower Artist",
            Title = "Legacy Lower Track",
            ExternalId = "usrc12345678",
            URL = "https://open.spotify.com/track/low123",
            IsAlbum = false
        };

        const string LegacyMixedRkey = "track:UsRc87654321";
        string legacyMixedUri = $"at://{UserDid}/link.bridgebeats.lookup/{LegacyMixedRkey}";
        MediaLinkResult legacyMixedResult = new( );
        legacyMixedResult.Results[SupportedProviders.Spotify] = new MusicLookupResult {
            Artist = "Legacy Mixed Artist",
            Title = "Legacy Mixed Track",
            ExternalId = "UsRc87654321",
            URL = "https://open.spotify.com/track/mix456",
            IsAlbum = false
        };

        _ = atProtoStorage.Setup( s => s.GetMediaLinkResultAsync( It.IsAny<string>( ) ) )
            .ReturnsAsync( ( string uri ) => {
                pdsProbes.Add( uri );
                if (uri == legacyLowerUri) { return legacyLowerResult; }
                if (uri == legacyMixedUri) { return legacyMixedResult; }
                return null;
            } );

        RedisMediaLinkCache cache = new(
            redis.Object,
            atProtoStorage.Object,
            Mock.Of<ILogger<RedisMediaLinkCache>>( ),
            cacheDays: CacheDays,
            userDID: UserDid
        );

        // 1. Uppercase input misses canonical track:USRC12345678 on PDS, hits legacy track:usrc12345678
        (MediaLinkResult result, string recordUri, bool isStale)? lowerHit =
            await cache.TryGetCachedResultByISRCAsync( "USRC12345678" ).WaitAsync( TestContext.CancellationToken );

        Assert.IsNotNull( lowerHit );
        Assert.AreEqual( legacyLowerUri, lowerHit.Value.recordUri );
        CollectionAssert.AreEqual(
            new[] {
                $"at://{UserDid}/link.bridgebeats.lookup/track:USRC12345678",
                legacyLowerUri
            },
            pdsProbes
        );
        Assert.AreEqual( legacyLowerUri, stringStore["lookup:isrc:USRC12345678"] );
        Assert.IsTrue( stringStore.ContainsKey( $"meta:{LegacyLowerRkey}" ) );
        Assert.IsFalse( stringStore.ContainsKey( "meta:track:USRC12345678" ) );
        Assert.AreEqual( legacyLowerUri, stringStore[$"lookup:card:{RecordKeyGenerator.GenerateCardId( LegacyLowerRkey )}"] );
        Assert.AreEqual( legacyLowerUri, stringStore[$"lookup:card:{RecordKeyGenerator.GenerateCardId( "track:USRC12345678" )}"] );

        // Subsequent lookup hits Redis directly via lookup:isrc:USRC12345678 with only 1 PDS body fetch
        pdsProbes.Clear( );
        (MediaLinkResult result, string recordUri, bool isStale)? cachedHit =
            await cache.TryGetCachedResultByISRCAsync( "usrc12345678" ).WaitAsync( TestContext.CancellationToken );
        Assert.IsNotNull( cachedHit );
        Assert.AreEqual( legacyLowerUri, cachedHit.Value.recordUri );
        CollectionAssert.AreEqual( new[] { legacyLowerUri }, pdsProbes );

        // 2. Mixed-case input probes uppercase -> lowercase -> preserved original case in order
        pdsProbes.Clear( );
        (MediaLinkResult result, string recordUri, bool isStale)? mixedHit =
            await cache.TryGetCachedResultByISRCAsync( "Us!Rc87654321" ).WaitAsync( TestContext.CancellationToken );

        Assert.IsNotNull( mixedHit );
        Assert.AreEqual( legacyMixedUri, mixedHit.Value.recordUri );
        CollectionAssert.AreEqual(
            new[] {
                $"at://{UserDid}/link.bridgebeats.lookup/track:USRC87654321",
                $"at://{UserDid}/link.bridgebeats.lookup/track:usrc87654321",
                legacyMixedUri
            },
            pdsProbes
        );
        Assert.AreEqual( legacyMixedUri, stringStore["lookup:isrc:USRC87654321"] );

        // 3. Numeric-only UPC has identical uppercase/lowercase/preserved-case -> probes PDS only once
        pdsProbes.Clear( );
        (MediaLinkResult result, string recordUri, bool isStale)? numericMiss =
            await cache.TryGetCachedResultByUPCAsync( "012345678905" ).WaitAsync( TestContext.CancellationToken );

        Assert.IsNull( numericMiss );
        CollectionAssert.AreEqual(
            new[] { $"at://{UserDid}/link.bridgebeats.lookup/album:012345678905" },
            pdsProbes
        );
    }

    /// <summary>
    /// Verifies that during a non-forced bootstrap repair (<c>forceRebuild: false</c>), repairing an
    /// older record A that shares a provider URL with a newer record B never overwrites record B's
    /// <c>lookup:url:</c> or <c>lookup:provider:</c> pointer and omits unowned keys from
    /// <c>keys:{rkeyA}</c>.
    /// </summary>
    [TestMethod]
    [Timeout( 10000, CooperativeCancellation = true )]
    public async Task AddInputLinksAsync_OnBootstrapRepair_PreservesSharedPointerOwnedByNewerRecord( ) {
        const string RkeyA = "track:SHAREA111111";
        const string RkeyB = "track:SHAREB222222";
        string recordUriA = $"at://{UserDid}/link.bridgebeats.lookup/{RkeyA}";
        string recordUriB = $"at://{UserDid}/link.bridgebeats.lookup/{RkeyB}";
        const string SharedUrl = "https://open.spotify.com/track/sharedtrack99";

        Dictionary<string, string> stringStore = new( StringComparer.Ordinal ) {
            ["lookup:provider:Spotify:sharedtrack99"] = recordUriB
        };
        RedisValue[]? trackedKeysForA = null;

        Mock<IConnectionMultiplexer> redis = new( );
        Mock<IDatabase> db = new( );
        Mock<IBatch> batch = new( );
        _ = redis.Setup( r => r.GetDatabase( It.IsAny<int>( ), It.IsAny<object?>( ) ) ).Returns( db.Object );
        _ = db.Setup( d => d.CreateBatch( It.IsAny<object?>( ) ) ).Returns( batch.Object );

        // Simulate Record A below refresh threshold with missing card key so RefreshTtlForRkeyAsync returns false
        string metaAJson = $$"""{"rkey":"{{RkeyA}}","cardId":"abc","recordUri":"{{recordUriA}}","indexVersion":2}""";
        _ = db.Setup( d => d.StringGetWithExpiryAsync( $"meta:{RkeyA}", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( new RedisValueWithExpiry( metaAJson, TimeSpan.FromDays( 1 ) ) );
        _ = db.Setup( d => d.SetMembersAsync( $"keys:{RkeyA}", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( [$"meta:{RkeyA}", $"lookup:card:{RecordKeyGenerator.GenerateCardId( RkeyA )}"] );

        List<TaskCompletionSource<bool>> batchTasks = [];
        _ = batch.Setup( b => b.KeyExpireAsync(
                It.IsAny<RedisKey>( ), It.IsAny<TimeSpan?>( ), It.IsAny<ExpireWhen>( ), It.IsAny<CommandFlags>( ) ) )
            .Returns( ( ) => {
                TaskCompletionSource<bool> tcs = new( TaskCreationOptions.RunContinuationsAsynchronously );
                batchTasks.Add( tcs );
                return tcs.Task;
            } );
        _ = batch.Setup( b => b.Execute( ) )
            .Callback( ( ) => {
                // First task (missing card key) returns false to trigger bootstrap repair
                for (int i = 0; i < batchTasks.Count; i++) {
                    batchTasks[i].SetResult( i != 0 );
                }
            } );

        _ = db.Setup( d => d.ScriptEvaluateAsync(
                It.IsAny<string>( ),
                It.IsAny<RedisKey[]?>( ),
                It.IsAny<RedisValue[]?>( ),
                It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( ( string _, RedisKey[]? keys, RedisValue[]? values, CommandFlags _ ) => {
                string key = keys![0].ToString( );
                string targetUri = values![0].ToString( );
                if (!stringStore.TryGetValue( key, out string? existing ) || existing == targetUri) {
                    stringStore[key] = targetUri;
                    return RedisResult.Create( (RedisValue)1 );
                }
                return RedisResult.Create( (RedisValue)0 );
            } );
        _ = db.Setup( d => d.StringSetAsync(
                It.IsAny<RedisKey>( ),
                It.IsAny<RedisValue>( ),
                It.IsAny<Expiration>( ),
                It.IsAny<ValueCondition>( ),
                It.IsAny<CommandFlags>( ) ) )
            .Callback<RedisKey, RedisValue, Expiration, ValueCondition, CommandFlags>( ( key, value, _, _, _ ) =>
                stringStore[key.ToString( )] = value.ToString( ) )
            .ReturnsAsync( true );
        _ = db.Setup( d => d.SetAddAsync(
                $"keys:{RkeyA}",
                It.IsAny<RedisValue[]>( ),
                It.IsAny<CommandFlags>( ) ) )
            .Callback<RedisKey, RedisValue[], CommandFlags>( ( _, members, _ ) => trackedKeysForA = members )
            .ReturnsAsync( ( RedisKey _, RedisValue[] members, CommandFlags _ ) => members.Length );
        _ = db.Setup( d => d.StringGetAsync( $"meta:{RkeyA}", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( "{}" );

        MediaLinkResult resultA = new( );
        resultA.InputLinks.Add( SharedUrl );
        resultA.Results[SupportedProviders.Spotify] = new MusicLookupResult {
            Artist = "Artist A",
            Title = "Track A",
            ExternalId = "SHAREA111111",
            URL = SharedUrl,
            IsAlbum = false
        };

        RedisMediaLinkCache cache = new(
            redis.Object,
            Mock.Of<IATProtoStorageService>( ),
            Mock.Of<ILogger<RedisMediaLinkCache>>( ),
            cacheDays: CacheDays,
            userDID: UserDid
        );

        // First let Record B claim the shared URL pointer cleanly via IndexResultAsync
        MediaLinkResult resultB = new( );
        resultB.InputLinks.Add( SharedUrl );
        resultB.Results[SupportedProviders.Spotify] = new MusicLookupResult {
            Artist = "Artist B",
            Title = "Track B",
            ExternalId = "SHAREB222222",
            URL = SharedUrl,
            IsAlbum = false
        };
        _ = db.Setup( d => d.SetMembersAsync( $"keys:{RkeyB}", It.IsAny<CommandFlags>( ) ) ).ReturnsAsync( [] );
        _ = db.Setup( d => d.StringGetAsync( $"meta:{RkeyB}", It.IsAny<CommandFlags>( ) ) ).ReturnsAsync( "{}" );
        await cache.IndexResultAsync( resultB, recordUriB, TestContext.CancellationToken )
            .WaitAsync( TestContext.CancellationToken );

        string sharedUrlKey = stringStore.Keys.Single( static k => k.StartsWith( "lookup:url:", StringComparison.Ordinal ) );
        Assert.AreEqual( recordUriB, stringStore[sharedUrlKey] );

        // Now run bootstrap repair on older Record A
        await cache.AddInputLinksAsync( recordUriA, resultA ).WaitAsync( TestContext.CancellationToken );

        // Shared URL and provider pointers remain owned by newer Record B
        Assert.AreEqual( recordUriB, stringStore[sharedUrlKey] );
        Assert.AreEqual( recordUriB, stringStore["lookup:provider:Spotify:sharedtrack99"] );

        // Record A's own card and ISRC pointers are repaired
        string cardKeyA = $"lookup:card:{RecordKeyGenerator.GenerateCardId( RkeyA )}";
        Assert.AreEqual( recordUriA, stringStore[cardKeyA] );
        Assert.AreEqual( recordUriA, stringStore["lookup:isrc:SHAREA111111"] );

        // keys:{rkeyA} tracks only keys owned by Record A, never Record B's shared keys
        Assert.IsNotNull( trackedKeysForA );
        HashSet<string> trackedSetA = [.. trackedKeysForA.Select( static v => v.ToString( ) )];
        Assert.Contains( cardKeyA, trackedSetA );
        Assert.Contains( "lookup:isrc:SHAREA111111", trackedSetA );
        Assert.DoesNotContain( sharedUrlKey, trackedSetA );
        Assert.DoesNotContain( "lookup:provider:Spotify:sharedtrack99", trackedSetA );
    }

    /// <summary>
    /// Verifies that a legacy <c>IndexVersion == 0</c> cache entry (pre-PR JSON without
    /// <c>indexVersion</c>) migrates on bootstrap even when its remaining TTL is above the refresh
    /// threshold, creating canonical uppercase pointers, deleting obsolete pointers still owned by
    /// the migrating record while leaving pointers owned by other records untouched, and stamping
    /// <c>indexVersion: 2</c> into <c>meta:{rkey}</c>.
    /// </summary>
    [TestMethod]
    [Timeout( 10000, CooperativeCancellation = true )]
    public async Task AddInputLinksAsync_WhenLegacyIndexVersionZeroAboveThreshold_MigratesAndCleansUpOnlyOwnedObsoleteKeys( ) {
        const string LegacyRkey = "track:USRC55443322";
        string legacyRecordUri = $"at://{UserDid}/link.bridgebeats.lookup/{LegacyRkey}";
        string otherRecordUri = $"at://{UserDid}/link.bridgebeats.lookup/track:OTHER99999999";

        Dictionary<string, string> stringStore = new( StringComparer.Ordinal ) {
            ["lookup:isrc:US!RC55443322"] = legacyRecordUri,
            ["lookup:url:obsoleteOwnedByOther"] = otherRecordUri
        };
        RedisValue[]? migratedTrackedKeys = null;

        Mock<IConnectionMultiplexer> redis = new( );
        Mock<IDatabase> db = new( );
        _ = redis.Setup( r => r.GetDatabase( It.IsAny<int>( ), It.IsAny<object?>( ) ) ).Returns( db.Object );

        // Legacy metadata JSON has NO indexVersion property -> deserializes to IndexVersion == 0, with 6d TTL (> 60%)
        string legacyMetaJson = $$"""{"rkey":"{{LegacyRkey}}","cardId":"legacycard","recordUri":"{{legacyRecordUri}}"}""";
        stringStore[$"meta:{LegacyRkey}"] = legacyMetaJson;
        _ = db.Setup( d => d.StringGetWithExpiryAsync( $"meta:{LegacyRkey}", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( new RedisValueWithExpiry( legacyMetaJson, TimeSpan.FromDays( 6 ) ) );
        _ = db.Setup( d => d.SetMembersAsync( $"keys:{LegacyRkey}", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( [
                $"meta:{LegacyRkey}",
                "lookup:isrc:US!RC55443322",
                "lookup:url:obsoleteOwnedByOther"
            ] );

        _ = db.Setup( d => d.ScriptEvaluateAsync(
                It.IsAny<string>( ),
                It.IsAny<RedisKey[]?>( ),
                It.IsAny<RedisValue[]?>( ),
                It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( ( string script, RedisKey[]? keys, RedisValue[]? values, CommandFlags flags ) => {
                _ = flags;
                if (script.Contains( "sadd", StringComparison.Ordinal )) {
                    string commitMetaKey = keys![0].ToString( );
                    string expectedRawMeta = values![0].ToString( );
                    if (!stringStore.TryGetValue( commitMetaKey, out string? currentMeta ) || currentMeta != expectedRawMeta) {
                        return RedisResult.Create( (RedisValue)0 );
                    }

                    migratedTrackedKeys = values[3..];
                    stringStore[commitMetaKey] = values[1].ToString( );
                    return RedisResult.Create( (RedisValue)1 );
                }

                if (script.Contains( "del", StringComparison.Ordinal )) {
                    string key = keys![0].ToString( );
                    string guardMetaKey = keys[1].ToString( );
                    string expectedUri = values![0].ToString( );
                    string expectedRawMeta = values[1].ToString( );
                    if (!stringStore.TryGetValue( guardMetaKey, out string? currentMeta ) || currentMeta != expectedRawMeta) {
                        return RedisResult.Create( (RedisValue)(-1) );
                    }

                    if (stringStore.TryGetValue( key, out string? owner ) && owner == expectedUri) {
                        _ = stringStore.Remove( key );
                        return RedisResult.Create( (RedisValue)1 );
                    }
                    return RedisResult.Create( (RedisValue)0 );
                }

                string targetKey = keys![0].ToString( );
                string targetUri = values![0].ToString( );
                if (keys.Length == 2) {
                    string guardMetaKey = keys[1].ToString( );
                    string expectedRawMeta = values[2].ToString( );
                    if (!stringStore.TryGetValue( guardMetaKey, out string? currentMeta ) || currentMeta != expectedRawMeta) {
                        return RedisResult.Create( (RedisValue)(-1) );
                    }
                }
                if (!stringStore.TryGetValue( targetKey, out string? current ) || current == targetUri) {
                    stringStore[targetKey] = targetUri;
                    return RedisResult.Create( (RedisValue)1 );
                }
                return RedisResult.Create( (RedisValue)0 );
            } );
        _ = db.Setup( d => d.StringSetAsync(
                It.IsAny<RedisKey>( ),
                It.IsAny<RedisValue>( ),
                It.IsAny<Expiration>( ),
                It.IsAny<ValueCondition>( ),
                It.IsAny<CommandFlags>( ) ) )
            .Callback<RedisKey, RedisValue, Expiration, ValueCondition, CommandFlags>( ( key, value, _, _, _ ) =>
                stringStore[key.ToString( )] = value.ToString( ) )
            .ReturnsAsync( true );
        _ = db.Setup( d => d.SetAddAsync(
                $"keys:{LegacyRkey}",
                It.IsAny<RedisValue[]>( ),
                It.IsAny<CommandFlags>( ) ) )
            .Callback<RedisKey, RedisValue[], CommandFlags>( ( _, members, _ ) => migratedTrackedKeys = members )
            .ReturnsAsync( ( RedisKey _, RedisValue[] members, CommandFlags _ ) => members.Length );
        _ = db.Setup( d => d.StringGetAsync( $"meta:{LegacyRkey}", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( ( RedisKey key, CommandFlags _ ) =>
                stringStore.TryGetValue( key.ToString( ), out string? val ) ? (RedisValue)val : RedisValue.Null );

        MediaLinkResult result = new( );
        result.Results[SupportedProviders.Spotify] = new MusicLookupResult {
            Artist = "Migrated Artist",
            Title = "Migrated Track",
            ExternalId = "US!RC55443322",
            URL = "https://open.spotify.com/track/mig5544",
            IsAlbum = false
        };

        RedisMediaLinkCache cache = new(
            redis.Object,
            Mock.Of<IATProtoStorageService>( ),
            Mock.Of<ILogger<RedisMediaLinkCache>>( ),
            cacheDays: CacheDays,
            userDID: UserDid
        );

        await cache.AddInputLinksAsync( legacyRecordUri, result ).WaitAsync( TestContext.CancellationToken );

        // Canonical sanitized uppercase key created; obsolete unsanitized key owned by legacyRecordUri deleted
        Assert.AreEqual( legacyRecordUri, stringStore["lookup:isrc:USRC55443322"] );
        Assert.IsFalse( stringStore.ContainsKey( "lookup:isrc:US!RC55443322" ) );

        // Obsolete key currently owned by another record is NOT deleted
        Assert.AreEqual( otherRecordUri, stringStore["lookup:url:obsoleteOwnedByOther"] );

        // meta:{rkey} is updated to indexVersion: 2
        Assert.Contains( "\"indexVersion\":2", stringStore[$"meta:{LegacyRkey}"], StringComparison.Ordinal );

        // keys:{rkey} tracks only the migrated v2 owned keys
        Assert.IsNotNull( migratedTrackedKeys );
        HashSet<string> trackedSet = [.. migratedTrackedKeys.Select( static v => v.ToString( ) )];
        Assert.Contains( "lookup:isrc:USRC55443322", trackedSet );
        Assert.DoesNotContain( "lookup:isrc:US!RC55443322", trackedSet );
        Assert.DoesNotContain( "lookup:url:obsoleteOwnedByOther", trackedSet );
    }

    /// <summary>
    /// Verifies that during bootstrap (<c>forceRebuild: false</c>), a historical <c>track:---</c>
    /// record conditionally writes both its URI-derived card ID and its canonical <c>metadata:</c>
    /// card ID via <c>ScriptEvaluateAsync</c>,
    /// without overwriting the <c>metadata:</c> card pointer if a newer canonical record already
    /// owns it.
    /// </summary>
    [TestMethod]
    [Timeout( 10000, CooperativeCancellation = true )]
    public async Task AddInputLinksAsync_WithHistoricalAtUriRkey_ConditionallyIndexesDualCardIds( ) {
        const string HistoricalRkey = "track:---";
        string historicalUri = $"at://{UserDid}/link.bridgebeats.lookup/{HistoricalRkey}";

        MediaLinkResult historicalResult = new( );
        historicalResult.Results[SupportedProviders.Spotify] = new MusicLookupResult {
            Artist = "Dual Card Artist",
            Title = "Dual Card Track",
            ExternalId = "---",
            URL = "https://open.spotify.com/track/dualcard1",
            IsAlbum = false
        };

        string uriCardKey = $"lookup:card:{RecordKeyGenerator.GenerateCardId( HistoricalRkey )}";
        string canonicalMetadataRkey = RecordKeyGenerator.GenerateRkey( historicalResult );
        string canonicalMetadataUri = $"at://{UserDid}/link.bridgebeats.lookup/{canonicalMetadataRkey}";
        string generatedCardKey = $"lookup:card:{RecordKeyGenerator.GenerateCardId( canonicalMetadataRkey )}";

        Dictionary<string, string> stringStore = new( StringComparer.Ordinal );
        RedisValue[]? trackedKeys = null;

        Mock<IConnectionMultiplexer> redis = new( );
        Mock<IDatabase> db = new( );
        _ = redis.Setup( r => r.GetDatabase( It.IsAny<int>( ), It.IsAny<object?>( ) ) ).Returns( db.Object );
        _ = db.Setup( d => d.StringGetWithExpiryAsync( $"meta:{HistoricalRkey}", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( new RedisValueWithExpiry( RedisValue.Null, null ) );
        _ = db.Setup( d => d.ScriptEvaluateAsync(
                It.IsAny<string>( ),
                It.IsAny<RedisKey[]?>( ),
                It.IsAny<RedisValue[]?>( ),
                It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( ( string _, RedisKey[]? keys, RedisValue[]? values, CommandFlags _ ) => {
                string key = keys![0].ToString( );
                string targetUri = values![0].ToString( );
                if (!stringStore.TryGetValue( key, out string? existing ) || existing == targetUri) {
                    stringStore[key] = targetUri;
                    return RedisResult.Create( (RedisValue)1 );
                }
                return RedisResult.Create( (RedisValue)0 );
            } );
        _ = db.Setup( d => d.StringSetAsync(
                It.IsAny<RedisKey>( ),
                It.IsAny<RedisValue>( ),
                It.IsAny<Expiration>( ),
                It.IsAny<ValueCondition>( ),
                It.IsAny<CommandFlags>( ) ) )
            .Callback<RedisKey, RedisValue, Expiration, ValueCondition, CommandFlags>( ( key, value, _, _, _ ) =>
                stringStore[key.ToString( )] = value.ToString( ) )
            .ReturnsAsync( true );
        _ = db.Setup( d => d.SetAddAsync(
                $"keys:{HistoricalRkey}",
                It.IsAny<RedisValue[]>( ),
                It.IsAny<CommandFlags>( ) ) )
            .Callback<RedisKey, RedisValue[], CommandFlags>( ( _, members, _ ) => trackedKeys = members )
            .ReturnsAsync( ( RedisKey _, RedisValue[] members, CommandFlags _ ) => members.Length );
        _ = db.Setup( d => d.StringGetAsync( $"meta:{HistoricalRkey}", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( "{}" );

        RedisMediaLinkCache cache = new(
            redis.Object,
            Mock.Of<IATProtoStorageService>( ),
            Mock.Of<ILogger<RedisMediaLinkCache>>( ),
            cacheDays: CacheDays,
            userDID: UserDid
        );

        // 1. When both card pointers are unowned, both resolve to historicalUri and are tracked
        await cache.AddInputLinksAsync( historicalUri, historicalResult ).WaitAsync( TestContext.CancellationToken );

        Assert.AreEqual( historicalUri, stringStore[uriCardKey] );
        Assert.AreEqual( historicalUri, stringStore[generatedCardKey] );
        Assert.IsNotNull( trackedKeys );
        HashSet<string> firstTracked = [.. trackedKeys.Select( static v => v.ToString( ) )];
        Assert.Contains( uriCardKey, firstTracked );
        Assert.Contains( generatedCardKey, firstTracked );

        // 2. When a newer canonical metadata:... record owns generatedCardKey, bootstrap preserves it
        stringStore.Clear( );
        stringStore[generatedCardKey] = canonicalMetadataUri;
        await cache.AddInputLinksAsync( historicalUri, historicalResult ).WaitAsync( TestContext.CancellationToken );

        Assert.AreEqual( historicalUri, stringStore[uriCardKey] );
        Assert.AreEqual( canonicalMetadataUri, stringStore[generatedCardKey] );
        HashSet<string> secondTracked = [.. trackedKeys!.Select( static v => v.ToString( ) )];
        Assert.Contains( uriCardKey, secondTracked );
        Assert.DoesNotContain( generatedCardKey, secondTracked );
    }

    /// <summary>
    /// Verifies that a forced PDS-fallback hit on a legacy pre-v2 entry cleans up obsolete owned
    /// keys from the previous <c>keys:{rkey}</c> set without disturbing another record's pointers,
    /// and repairs <c>lookup:isrc:{canonicalId}</c> even when the stored PDS record body omits the
    /// queried external ID.
    /// </summary>
    [TestMethod]
    [Timeout( 10000, CooperativeCancellation = true )]
    public async Task TryGetCachedResultByISRCAsync_OnPdsFallbackHit_CleansUpLegacyObsoleteKeysAndRepairsMissingBodyExternalId( ) {
        const string LegacyRkey = "track:USRC55443322";
        string legacyRecordUri = $"at://{UserDid}/link.bridgebeats.lookup/{LegacyRkey}";
        string otherRecordUri = $"at://{UserDid}/link.bridgebeats.lookup/track:OTHER88888888";

        Dictionary<string, string> stringStore = new( StringComparer.Ordinal ) {
            ["lookup:isrc:US!RC55443322"] = legacyRecordUri,
            ["lookup:url:otherRecordKey"] = otherRecordUri
        };
        Dictionary<string, RedisValue[]> setStore = new( StringComparer.Ordinal ) {
            [$"keys:{LegacyRkey}"] = [
                $"meta:{LegacyRkey}",
                "lookup:isrc:US!RC55443322",
                "lookup:url:otherRecordKey"
            ]
        };

        Mock<IConnectionMultiplexer> redis = new( );
        Mock<IDatabase> db = new( );
        Mock<IATProtoStorageService> atProtoStorage = new( );
        _ = redis.Setup( r => r.GetDatabase( It.IsAny<int>( ), It.IsAny<object?>( ) ) ).Returns( db.Object );
        _ = db.Setup( d => d.StringGetAsync( It.IsAny<RedisKey>( ), It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( ( RedisKey key, CommandFlags _ ) =>
                stringStore.TryGetValue( key.ToString( ), out string? val ) ? (RedisValue)val : RedisValue.Null );
        _ = db.Setup( d => d.StringSetAsync(
                It.IsAny<RedisKey>( ),
                It.IsAny<RedisValue>( ),
                It.IsAny<Expiration>( ),
                It.IsAny<ValueCondition>( ),
                It.IsAny<CommandFlags>( ) ) )
            .Callback<RedisKey, RedisValue, Expiration, ValueCondition, CommandFlags>( ( key, value, _, _, _ ) =>
                stringStore[key.ToString( )] = value.ToString( ) )
            .ReturnsAsync( true );
        _ = db.Setup( d => d.SetMembersAsync( It.IsAny<RedisKey>( ), It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( ( RedisKey key, CommandFlags _ ) =>
                setStore.TryGetValue( key.ToString( ), out RedisValue[]? members ) ? members : [] );
        _ = db.Setup( d => d.KeyDeleteAsync( It.IsAny<RedisKey>( ), It.IsAny<CommandFlags>( ) ) )
            .Callback<RedisKey, CommandFlags>( ( key, flags ) => {
                _ = flags;
                _ = setStore.Remove( key.ToString( ) );
            } )
            .ReturnsAsync( true );
        _ = db.Setup( d => d.SetAddAsync( It.IsAny<RedisKey>( ), It.IsAny<RedisValue[]>( ), It.IsAny<CommandFlags>( ) ) )
            .Callback<RedisKey, RedisValue[], CommandFlags>( ( key, members, _ ) => setStore[key.ToString( )] = members )
            .ReturnsAsync( ( RedisKey _, RedisValue[] members, CommandFlags _ ) => members.Length );
        _ = db.Setup( d => d.ScriptEvaluateAsync(
                It.IsAny<string>( ),
                It.IsAny<RedisKey[]?>( ),
                It.IsAny<RedisValue[]?>( ),
                It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( ( string script, RedisKey[]? keys, RedisValue[]? values, CommandFlags flags ) => {
                _ = flags;
                if (script.Contains( "del", StringComparison.Ordinal )) {
                    string key = keys![0].ToString( );
                    string expectedUri = values![0].ToString( );
                    if (stringStore.TryGetValue( key, out string? owner ) && owner == expectedUri) {
                        _ = stringStore.Remove( key );
                        return RedisResult.Create( (RedisValue)1 );
                    }
                    return RedisResult.Create( (RedisValue)0 );
                }
                return RedisResult.Create( (RedisValue)0 );
            } );

        // PDS record body intentionally omits ExternalId (empty string) to test guaranteedExternalIdKey repair
        MediaLinkResult bodyWithoutExternalId = new( );
        bodyWithoutExternalId.Results[SupportedProviders.Spotify] = new MusicLookupResult {
            Artist = "Body Missing Id Artist",
            Title = "Body Missing Id Track",
            ExternalId = string.Empty,
            URL = "https://open.spotify.com/track/missingid1",
            IsAlbum = false
        };
        _ = atProtoStorage.Setup( s => s.GetMediaLinkResultAsync( legacyRecordUri ) )
            .ReturnsAsync( bodyWithoutExternalId );

        RedisMediaLinkCache cache = new(
            redis.Object,
            atProtoStorage.Object,
            Mock.Of<ILogger<RedisMediaLinkCache>>( ),
            cacheDays: CacheDays,
            userDID: UserDid
        );

        (MediaLinkResult result, string recordUri, bool isStale)? hit =
            await cache.TryGetCachedResultByISRCAsync( "US!RC55443322" ).WaitAsync( TestContext.CancellationToken );

        Assert.IsNotNull( hit );
        Assert.AreEqual( legacyRecordUri, hit.Value.recordUri );

        // Queried canonical ISRC key is repaired even though ExternalId was null in the PDS body
        Assert.AreEqual( legacyRecordUri, stringStore["lookup:isrc:USRC55443322"] );

        // Obsolete unsanitized key owned by legacyRecordUri was cleaned up; other record's key survived
        Assert.IsFalse( stringStore.ContainsKey( "lookup:isrc:US!RC55443322" ) );
        Assert.AreEqual( otherRecordUri, stringStore["lookup:url:otherRecordKey"] );

        HashSet<string> tracked = [.. setStore[$"keys:{LegacyRkey}"].Select( static v => v.ToString( ) )];
        Assert.Contains( "lookup:isrc:USRC55443322", tracked );
        Assert.DoesNotContain( "lookup:isrc:US!RC55443322", tracked );
        Assert.DoesNotContain( "lookup:url:otherRecordKey", tracked );
    }

    /// <summary>
    /// Verifies that if a concurrent <see cref="RedisMediaLinkCache.IndexResultAsync"/> upgrades or
    /// deletes <c>meta:{rkey}</c> while a non-forced legacy migration is in flight (during pointer
    /// writes, before obsolete-key deletion, or right before commit), the stale migration aborts
    /// cleanly without recreating removed pointers, deleting newly added pointers, or overwriting
    /// the upgraded <c>keys:{rkey}</c> and <c>meta:{rkey}</c>.
    /// </summary>
    /// <param name="racePhase">
    /// <c>0</c> = concurrent upgrade before migration pointer writes (must not recreate removed URL);
    /// <c>1</c> = concurrent upgrade after pointer writes, before obsolete-key deletion;
    /// <c>2</c> = concurrent upgrade right before migration commit.
    /// </param>
    [TestMethod]
    [DataRow( 0 )]
    [DataRow( 1 )]
    [DataRow( 2 )]
    [Timeout( 10000, CooperativeCancellation = true )]
    public async Task AddInputLinksAsync_WhenConcurrentWriteUpgradesMetaMidMigration_AbortsWithoutClobberingNewIndex(
        int racePhase
    ) {
        const string Rkey = "track:RACE55443322";
        string recordUri = $"at://{UserDid}/link.bridgebeats.lookup/{Rkey}";
        string metaKey = $"meta:{Rkey}";
        string keysSetKey = $"keys:{Rkey}";
        const string ConcurrentNewPointer = "lookup:url:newlyAddedByConcurrentRefresh";
        const string StaleOldUrl = "https://old.example/removed-by-refresh";

        string legacyMetaJson = $$"""{"rkey":"{{Rkey}}","cardId":"oldcard","recordUri":"{{recordUri}}"}""";
        string upgradedMetaJson = $$"""{"rkey":"{{Rkey}}","cardId":"newcard","recordUri":"{{recordUri}}","indexVersion":2}""";

        Dictionary<string, string> stringStore = new( StringComparer.Ordinal ) {
            [metaKey] = legacyMetaJson,
            [ConcurrentNewPointer] = recordUri
        };
        RedisValue[] upgradedTrackedSet = [metaKey, ConcurrentNewPointer, "lookup:isrc:RACE55443322"];
        RedisValue[] currentTrackedSet = [metaKey, ConcurrentNewPointer];

        Mock<IConnectionMultiplexer> redis = new( );
        Mock<IDatabase> db = new( );
        _ = redis.Setup( r => r.GetDatabase( It.IsAny<int>( ), It.IsAny<object?>( ) ) ).Returns( db.Object );

        // Migration initially observes the v0 meta entry
        _ = db.Setup( d => d.StringGetWithExpiryAsync( metaKey, It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( new RedisValueWithExpiry( legacyMetaJson, TimeSpan.FromDays( 6 ) ) );

        _ = db.Setup( d => d.SetMembersAsync( keysSetKey, It.IsAny<CommandFlags>( ) ) )
            .Callback( ( ) => {
                if (racePhase == 0) {
                    // Concurrent IndexResultAsync already upgraded meta:{rkey} and removed StaleOldUrl
                    // before the migration writes any secondary pointers.
                    stringStore[metaKey] = upgradedMetaJson;
                    currentTrackedSet = upgradedTrackedSet;
                }
            } )
            .ReturnsAsync( ( ) => racePhase <= 1 ? currentTrackedSet : [metaKey] );

        _ = db.Setup( d => d.ScriptEvaluateAsync(
                It.IsAny<string>( ),
                It.IsAny<RedisKey[]?>( ),
                It.IsAny<RedisValue[]?>( ),
                It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( ( string script, RedisKey[]? keys, RedisValue[]? values, CommandFlags flags ) => {
                _ = flags;
                if (script.Contains( "sadd", StringComparison.Ordinal )) {
                    if (racePhase == 2) {
                        // Concurrent upgrade lands right before CommitMigratedIndexScript executes
                        stringStore[metaKey] = upgradedMetaJson;
                        currentTrackedSet = upgradedTrackedSet;
                    }

                    string commitMetaKey = keys![0].ToString( );
                    string expectedRawMeta = values![0].ToString( );
                    if (!stringStore.TryGetValue( commitMetaKey, out string? currentMeta ) || currentMeta != expectedRawMeta) {
                        return RedisResult.Create( (RedisValue)0 );
                    }

                    currentTrackedSet = values[3..];
                    stringStore[commitMetaKey] = values[1].ToString( );
                    return RedisResult.Create( (RedisValue)1 );
                }

                if (script.Contains( "del", StringComparison.Ordinal )) {
                    if (racePhase == 1) {
                        // Concurrent upgrade lands right before obsolete-key deletion runs
                        stringStore[metaKey] = upgradedMetaJson;
                        currentTrackedSet = upgradedTrackedSet;
                    }

                    string key = keys![0].ToString( );
                    string guardMetaKey = keys[1].ToString( );
                    string expectedUri = values![0].ToString( );
                    string expectedRawMeta = values[1].ToString( );
                    if (!stringStore.TryGetValue( guardMetaKey, out string? currentMeta ) || currentMeta != expectedRawMeta) {
                        return RedisResult.Create( (RedisValue)(-1) );
                    }

                    if (stringStore.TryGetValue( key, out string? owner ) && owner == expectedUri) {
                        _ = stringStore.Remove( key );
                        return RedisResult.Create( (RedisValue)1 );
                    }
                    return RedisResult.Create( (RedisValue)0 );
                }

                string targetKey = keys![0].ToString( );
                string targetUri = values![0].ToString( );
                if (keys.Length == 2) {
                    string guardMetaKey = keys[1].ToString( );
                    string expectedRawMeta = values![2].ToString( );
                    if (!stringStore.TryGetValue( guardMetaKey, out string? currentMeta ) || currentMeta != expectedRawMeta) {
                        return RedisResult.Create( (RedisValue)(-1) );
                    }
                }
                if (!stringStore.TryGetValue( targetKey, out string? existing ) || existing == targetUri) {
                    stringStore[targetKey] = targetUri;
                    return RedisResult.Create( (RedisValue)1 );
                }
                return RedisResult.Create( (RedisValue)0 );
            } );

        MediaLinkResult staleMigrationResult = new( );
        staleMigrationResult.InputLinks.Add( StaleOldUrl );
        staleMigrationResult.Results[SupportedProviders.Spotify] = new MusicLookupResult {
            Artist = "Race Artist",
            Title = "Race Track",
            ExternalId = "RACE!55443322",
            URL = "https://open.spotify.com/track/race123",
            IsAlbum = false
        };

        RedisMediaLinkCache cache = new(
            redis.Object,
            Mock.Of<IATProtoStorageService>( ),
            Mock.Of<ILogger<RedisMediaLinkCache>>( ),
            cacheDays: CacheDays,
            userDID: UserDid
        );

        await cache.AddInputLinksAsync( recordUri, staleMigrationResult ).WaitAsync( TestContext.CancellationToken );

        // When concurrent refresh beat pointer writes (phase 0), the removed StaleOldUrl pointer is NEVER recreated
        if (racePhase == 0) {
            Assert.DoesNotContain(
                static k => k.StartsWith( "lookup:url:", StringComparison.Ordinal ) && k != ConcurrentNewPointer,
                stringStore.Keys
            );
        }

        // Concurrent refresh's new pointer, keys:{rkey}, and upgraded meta:{rkey} remain untouched
        Assert.AreEqual( recordUri, stringStore[ConcurrentNewPointer] );
        Assert.AreEqual( upgradedMetaJson, stringStore[metaKey] );
        CollectionAssert.AreEqual( upgradedTrackedSet, currentTrackedSet );
        db.Verify(
            d => d.StringSetAsync(
                metaKey,
                It.IsAny<RedisValue>( ),
                It.IsAny<Expiration>( ),
                It.IsAny<ValueCondition>( ),
                It.IsAny<CommandFlags>( )
            ),
            Times.Never
        );
    }

    /// <summary>
    /// Verifies that indexing a historical <c>track:---</c> record whose body has neither a
    /// sanitizable external ID nor non-blank title/artist metadata succeeds without throwing and
    /// indexes its URI-derived card ID cleanly.
    /// </summary>
    [TestMethod]
    [Timeout( 10000, CooperativeCancellation = true )]
    public async Task AddInputLinksAsync_WithHistoricalRkeyAndBlankMetadata_IndexesUriCardIdWithoutThrowing( ) {
        const string HistoricalRkey = "track:---";
        string historicalUri = $"at://{UserDid}/link.bridgebeats.lookup/{HistoricalRkey}";
        string expectedUriCardKey = $"lookup:card:{RecordKeyGenerator.GenerateCardId( HistoricalRkey )}";

        Dictionary<string, string> stringStore = new( StringComparer.Ordinal );
        Mock<IConnectionMultiplexer> redis = new( );
        Mock<IDatabase> db = new( );
        _ = redis.Setup( r => r.GetDatabase( It.IsAny<int>( ), It.IsAny<object?>( ) ) ).Returns( db.Object );
        _ = db.Setup( d => d.StringGetWithExpiryAsync( $"meta:{HistoricalRkey}", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( new RedisValueWithExpiry( RedisValue.Null, null ) );
        _ = db.Setup( d => d.ScriptEvaluateAsync(
                It.IsAny<string>( ),
                It.IsAny<RedisKey[]?>( ),
                It.IsAny<RedisValue[]?>( ),
                It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( ( string _, RedisKey[]? keys, RedisValue[]? values, CommandFlags _ ) => {
                stringStore[keys![0].ToString( )] = values![0].ToString( );
                return RedisResult.Create( (RedisValue)1 );
            } );
        _ = db.Setup( d => d.StringSetAsync(
                It.IsAny<RedisKey>( ),
                It.IsAny<RedisValue>( ),
                It.IsAny<Expiration>( ),
                It.IsAny<ValueCondition>( ),
                It.IsAny<CommandFlags>( ) ) )
            .Callback<RedisKey, RedisValue, Expiration, ValueCondition, CommandFlags>( ( key, value, _, _, _ ) =>
                stringStore[key.ToString( )] = value.ToString( ) )
            .ReturnsAsync( true );
        _ = db.Setup( d => d.StringGetAsync( $"meta:{HistoricalRkey}", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( "{}" );

        MediaLinkResult blankIdentityResult = new( );
        blankIdentityResult.Results[SupportedProviders.Spotify] = new MusicLookupResult {
            Artist = "",
            Title = "   ",
            ExternalId = "---",
            URL = "https://open.spotify.com/track/blankmeta1",
            IsAlbum = false
        };

        RedisMediaLinkCache cache = new(
            redis.Object,
            Mock.Of<IATProtoStorageService>( ),
            Mock.Of<ILogger<RedisMediaLinkCache>>( ),
            cacheDays: CacheDays,
            userDID: UserDid
        );

        await cache.AddInputLinksAsync( historicalUri, blankIdentityResult ).WaitAsync( TestContext.CancellationToken );

        Assert.AreEqual( historicalUri, stringStore[expectedUriCardKey] );
        Assert.HasCount( 1, stringStore.Keys.Where( static k => k.StartsWith( "lookup:card:", StringComparison.Ordinal ) ).ToList( ) );
        Assert.IsTrue( stringStore.ContainsKey( $"meta:{HistoricalRkey}" ) );
    }

    /// <summary>
    /// Verifies that <see cref="RedisMediaLinkCache.IndexResultAsync"/> deletes <c>meta:{rkey}</c>
    /// unconditionally up front during cleanup even when <c>keys:{rkey}</c> is empty or omits
    /// <c>meta:{rkey}</c>, causing an interleaved non-forced legacy migration to observe a missing
    /// (<c>nil</c>) <c>meta:{rkey}</c> and abort immediately on its first pointer-write guard.
    /// </summary>
    /// <param name="keysSetHasLegacyMemberWithoutMeta">
    /// <see langword="false"/> when <c>keys:{rkey}</c> is completely empty;
    /// <see langword="true"/> when <c>keys:{rkey}</c> is non-empty but omits <c>meta:{rkey}</c>.
    /// </param>
    [TestMethod]
    [DataRow( false )]
    [DataRow( true )]
    [Timeout( 10000, CooperativeCancellation = true )]
    public async Task IndexResultAsync_WhenKeysSetEmptyOrOmitsMeta_DeletesMetaUpFrontAndFencesInFlightMigration(
        bool keysSetHasLegacyMemberWithoutMeta
    ) {
        const string Rkey = "track:FENCE55443322";
        string recordUri = $"at://{UserDid}/link.bridgebeats.lookup/{Rkey}";
        string metaKey = $"meta:{Rkey}";
        string keysSetKey = $"keys:{Rkey}";
        const string LegacyPointer = "lookup:url:legacyWithoutMetaInSet";

        string legacyMetaJson = $$"""{"rkey":"{{Rkey}}","cardId":"oldcard","recordUri":"{{recordUri}}"}""";
        Dictionary<string, string> stringStore = new( StringComparer.Ordinal ) {
            [metaKey] = legacyMetaJson
        };
        if (keysSetHasLegacyMemberWithoutMeta) {
            stringStore[LegacyPointer] = recordUri;
        }
        List<string> events = [];

        Mock<IConnectionMultiplexer> redis = new( );
        Mock<IDatabase> db = new( );
        _ = redis.Setup( r => r.GetDatabase( It.IsAny<int>( ), It.IsAny<object?>( ) ) ).Returns( db.Object );

        _ = db.Setup( d => d.SetMembersAsync( keysSetKey, It.IsAny<CommandFlags>( ) ) )
            .Callback<RedisKey, CommandFlags>( ( key, flags ) => {
                _ = flags;
                events.Add( $"smembers:{key}" );
            } )
            .ReturnsAsync( keysSetHasLegacyMemberWithoutMeta ? [LegacyPointer] : [] );

        // Single-key delete (used when keys:{rkey} is empty and when clearing keys:{rkey})
        _ = db.Setup( d => d.KeyDeleteAsync( It.IsAny<RedisKey>( ), It.IsAny<CommandFlags>( ) ) )
            .Callback<RedisKey, CommandFlags>( ( key, flags ) => {
                _ = flags;
                string keyStr = key.ToString( );
                events.Add( $"del:{keyStr}" );
                _ = stringStore.Remove( keyStr );
            } )
            .ReturnsAsync( true );

        // Multi-key delete (used when keys:{rkey} is non-empty; must include metaKey even if omitted from set)
        _ = db.Setup( d => d.KeyDeleteAsync( It.IsAny<RedisKey[]>( ), It.IsAny<CommandFlags>( ) ) )
            .Callback<RedisKey[], CommandFlags>( ( keys, flags ) => {
                _ = flags;
                foreach (RedisKey key in keys) {
                    string keyStr = key.ToString( );
                    events.Add( $"del:{keyStr}" );
                    _ = stringStore.Remove( keyStr );
                }
            } )
            .ReturnsAsync( ( RedisKey[] keys, CommandFlags _ ) => keys.Length );

        bool migrationCheckedDuringWindow = false;
        bool migrationAbortedOnNilMeta = false;

        MediaLinkResult staleMigrationResult = new( );
        staleMigrationResult.InputLinks.Add( "https://stale.example/should-not-recreate" );
        staleMigrationResult.Results[SupportedProviders.Spotify] = new MusicLookupResult {
            Artist = "Fence Artist",
            Title = "Fence Track",
            ExternalId = "FENCE55443322",
            URL = "https://open.spotify.com/track/fence123",
            IsAlbum = false
        };

        RedisMediaLinkCache cache = new(
            redis.Object,
            Mock.Of<IATProtoStorageService>( ),
            Mock.Of<ILogger<RedisMediaLinkCache>>( ),
            cacheDays: CacheDays,
            userDID: UserDid
        );

        _ = db.Setup( d => d.StringGetWithExpiryAsync( metaKey, It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( new RedisValueWithExpiry( legacyMetaJson, TimeSpan.FromDays( 6 ) ) );

        _ = db.Setup( d => d.ScriptEvaluateAsync(
                It.IsAny<string>( ),
                It.IsAny<RedisKey[]?>( ),
                It.IsAny<RedisValue[]?>( ),
                It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( ( string _, RedisKey[]? keys, RedisValue[]? values, CommandFlags _ ) => {
                if (keys!.Length == 2) {
                    string guardMetaKey = keys[1].ToString( );
                    string expectedRawMeta = values![2].ToString( );
                    if (!stringStore.TryGetValue( guardMetaKey, out string? curMeta ) || curMeta != expectedRawMeta) {
                        migrationAbortedOnNilMeta = !stringStore.ContainsKey( guardMetaKey );
                        return RedisResult.Create( (RedisValue)(-1) );
                    }
                }
                stringStore[keys[0].ToString( )] = values![0].ToString( );
                return RedisResult.Create( (RedisValue)1 );
            } );

        // On the very first StringSetAsync inside IndexResultAsync (right after RemoveExistingLookupKeysAsync),
        // meta:{rkey} must ALREADY be absent from stringStore, causing an interleaved migration to abort!
        _ = db.Setup( d => d.StringSetAsync(
                It.IsAny<RedisKey>( ),
                It.IsAny<RedisValue>( ),
                It.IsAny<Expiration>( ),
                It.IsAny<ValueCondition>( ),
                It.IsAny<CommandFlags>( ) ) )
            .Returns<RedisKey, RedisValue, Expiration, ValueCondition, CommandFlags>(
                async ( key, value, _, _, _ ) => {
                    if (!migrationCheckedDuringWindow) {
                        migrationCheckedDuringWindow = true;
                        Assert.IsFalse( stringStore.ContainsKey( metaKey ),
                            "meta:{rkey} must already be deleted before IndexResultAsync writes any new pointers" );
                        await cache.AddInputLinksAsync( recordUri, staleMigrationResult )
                            .WaitAsync( TestContext.CancellationToken );
                    }
                    events.Add( $"set:{key}" );
                    stringStore[key.ToString( )] = value.ToString( );
                    return true;
                } );
        _ = db.Setup( d => d.StringGetAsync( metaKey, It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( ( RedisKey key, CommandFlags _ ) =>
                stringStore.TryGetValue( key.ToString( ), out string? val ) ? (RedisValue)val : RedisValue.Null );

        MediaLinkResult freshResult = new( );
        freshResult.Results[SupportedProviders.Spotify] = new MusicLookupResult {
            Artist = "Fence Artist",
            Title = "Fence Track",
            ExternalId = "FENCE55443322",
            URL = "https://open.spotify.com/track/fence123",
            IsAlbum = false
        };

        await cache.IndexResultAsync( freshResult, recordUri, TestContext.CancellationToken )
            .WaitAsync( TestContext.CancellationToken );

        Assert.IsTrue( migrationCheckedDuringWindow );
        Assert.IsTrue( migrationAbortedOnNilMeta, "In-flight migration must abort immediately when meta:{rkey} is nil" );
        Assert.AreEqual( $"del:{metaKey}", events.First( e => e.StartsWith( "del:meta:", StringComparison.Ordinal ) ) );
        int firstSetIndex = events.FindIndex( static e => e.StartsWith( "set:", StringComparison.Ordinal ) );
        int firstSetMembersIndex = events.IndexOf( $"smembers:{keysSetKey}" );
        int metaDelIndex = events.IndexOf( $"del:{metaKey}" );
        Assert.IsGreaterThanOrEqualTo( 0, metaDelIndex );
        Assert.IsGreaterThanOrEqualTo( 0, firstSetMembersIndex );
        Assert.IsLessThan( firstSetMembersIndex, metaDelIndex, "del:meta:{rkey} must precede SMEMBERS keys:{rkey}" );
        Assert.IsLessThan( firstSetIndex, metaDelIndex, "del:meta:{rkey} must precede every set:* in IndexResultAsync" );
        Assert.DoesNotContain( LegacyPointer, stringStore.Keys );
        Assert.HasCount(
            1,
            stringStore.Keys.Where( static k => k.StartsWith( "lookup:url:", StringComparison.Ordinal ) ).ToList( ),
            "Only freshResult's single Spotify URL pointer should exist; stale migration URL must never be written"
        );
    }

    /// <summary>
    /// Creates a minimal Spotify track <see cref="MediaLinkResult"/> matching <see cref="RecordUri"/>.
    /// </summary>
    /// <returns>A populated test <see cref="MediaLinkResult"/>.</returns>
    private static MediaLinkResult CreateResult( ) {
        MediaLinkResult result = new( );
        result.Results[SupportedProviders.Spotify] = new MusicLookupResult {
            Artist = "Test Artist",
            Title = "Test Track",
            ExternalId = "USRC12345678",
            URL = "https://open.spotify.com/track/abc123",
            IsAlbum = false
        };
        return result;
    }
}
