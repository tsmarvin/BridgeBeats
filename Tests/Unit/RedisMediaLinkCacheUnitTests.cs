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
/// <c>recordUri</c>, <c>forceRebuild</c> pointer repair on PDS fallback, per-provider external-ID
/// sanitization/prefix selection, pipelined <see cref="IBatch"/> expiration ordering with
/// <c>meta:{rkey}</c> as the commit marker, and fallback to full pointer rebuilds.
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

        string existingMetaJson = $$"""{"rkey":"track:USRC12345678","cardId":"abc","recordUri":"{{RecordUri}}"}""";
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
        string existingMetaJson = $$"""{"rkey":"track:USRC12345678","cardId":"abc","recordUri":"{{RecordUri}}"}""";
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

        string existingMetaJson = $$"""{"rkey":"track:USRC12345678","cardId":"abc","recordUri":"{{RecordUri}}"}""";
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

        string existingMetaJson = $$"""{"rkey":"track:USRC12345678","cardId":"abc","recordUri":"{{RecordUri}}"}""";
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
        string existingMetaJson = $$"""{"rkey":"track:USRC12345678","cardId":"abc","recordUri":"{{RecordUri}}"}""";
        _ = db.Setup( d => d.StringGetWithExpiryAsync( "meta:track:USRC12345678", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( new RedisValueWithExpiry( existingMetaJson, TimeSpan.FromDays( 2 ) ) );
        _ = db.Setup( d => d.SetMembersAsync( "keys:track:USRC12345678", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( [] );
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
        db.Verify( d => d.CreateBatch( It.IsAny<object?>( ) ), Times.Never );
        Assert.AreEqual( "set:meta:track:USRC12345678", writeSteps[^1],
            "meta:{rkey} must be written strictly last after all secondary pointers and keys:{rkey}" );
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
                "lookup:provider:Spotify:abc123",
                RecordUri,
                expectedExpiration,
                ValueCondition.Always,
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

        string existingMetaJson = $$"""{"rkey":"track:USRC12345678","cardId":"abc","recordUri":"{{RecordUri}}"}""";
        _ = db.Setup( d => d.StringGetWithExpiryAsync( "meta:track:USRC12345678", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( new RedisValueWithExpiry( existingMetaJson, TimeSpan.FromDays( 2 ) ) );
        _ = db.Setup( d => d.SetMembersAsync( "keys:track:USRC12345678", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( ["meta:track:USRC12345678", "lookup:isrc:USRC12345678"] );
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
                It.IsAny<RedisValue>( ),
                expectedExpiration,
                ValueCondition.Always,
                CommandFlags.None
            ),
            Times.Once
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
    /// <c>track:---</c> preserves that exact rkey and derived card ID rather than recomputing a
    /// metadata-hash rkey from the result body.
    /// </summary>
    [TestMethod]
    [Timeout( 10000, CooperativeCancellation = true )]
    public async Task IndexResultAsync_WithHistoricalAtUriRkey_PreservesUriRkeyAndCardId( ) {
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
                $"meta:{HistoricalRkey}",
                It.Is<RedisValue>( json => json.ToString( ).Contains( $"\"cardId\":\"{expectedCardId}\"", StringComparison.Ordinal ) ),
                expectedExpiration,
                ValueCondition.Always,
                CommandFlags.None
            ),
            Times.Once
        );
        db.Verify(
            d => d.SetAddAsync(
                $"keys:{HistoricalRkey}",
                It.IsAny<RedisValue[]>( ),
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
    /// value rather than applying the first provider's album flag to every entry.
    /// </summary>
    [TestMethod]
    [Timeout( 10000, CooperativeCancellation = true )]
    public async Task AddInputLinksAsync_WithInvalidAndMixedKindExternalIds_SkipsInvalidIdsAndUsesPerProviderPrefix( ) {
        const string MixedUri = $"at://{UserDid}/link.bridgebeats.lookup/album:012345678905";
        Mock<IConnectionMultiplexer> redis = new( );
        Mock<IDatabase> db = new( );
        _ = redis.Setup( r => r.GetDatabase( It.IsAny<int>( ), It.IsAny<object?>( ) ) ).Returns( db.Object );
        _ = db.Setup( d => d.StringGetWithExpiryAsync( "meta:album:012345678905", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( new RedisValueWithExpiry( RedisValue.Null, null ) );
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
            Title = "Mixed Album",
            ExternalId = "012345678905",
            URL = "https://open.spotify.com/album/alb123",
            IsAlbum = true
        };
        mixedResult.Results[SupportedProviders.Tidal] = new MusicLookupResult {
            Artist = "Mixed Artist",
            Title = "Mixed Track",
            ExternalId = "us-rc1-2345678!@#",
            URL = "https://tidal.com/browse/track/999",
            IsAlbum = null
        };
        mixedResult.Results[SupportedProviders.AppleMusic] = new MusicLookupResult {
            Artist = "Mixed Artist",
            Title = "Invalid ExternalId Entry",
            ExternalId = "---!!!",
            URL = "https://music.apple.com/us/album/mixed/12345",
            IsAlbum = false
        };

        RedisMediaLinkCache cache = new(
            redis.Object,
            Mock.Of<IATProtoStorageService>( ),
            Mock.Of<ILogger<RedisMediaLinkCache>>( ),
            cacheDays: CacheDays,
            userDID: UserDid
        );

        await cache.AddInputLinksAsync( MixedUri, mixedResult ).WaitAsync( TestContext.CancellationToken );

        Expiration expectedExpiration = new( TimeSpan.FromDays( CacheDays ) );
        db.Verify(
            d => d.StringSetAsync(
                "lookup:upc:012345678905",
                MixedUri,
                expectedExpiration,
                ValueCondition.Always,
                CommandFlags.None
            ),
            Times.Once
        );
        db.Verify(
            d => d.StringSetAsync(
                "lookup:isrc:US-RC1-2345678",
                MixedUri,
                expectedExpiration,
                ValueCondition.Always,
                CommandFlags.None
            ),
            Times.Once
        );
        db.Verify(
            d => d.StringSetAsync(
                "lookup:upc:US-RC1-2345678",
                It.IsAny<RedisValue>( ),
                It.IsAny<Expiration>( ),
                It.IsAny<ValueCondition>( ),
                It.IsAny<CommandFlags>( )
            ),
            Times.Never
        );
        db.Verify(
            d => d.StringSetAsync(
                It.Is<RedisKey>( k => k.ToString( ).Contains( "---", StringComparison.Ordinal )
                    || k.ToString( ).Contains( "!!!", StringComparison.Ordinal ) ),
                It.IsAny<RedisValue>( ),
                It.IsAny<Expiration>( ),
                It.IsAny<ValueCondition>( ),
                It.IsAny<CommandFlags>( )
            ),
            Times.Never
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
