using BridgeBeats.Contracts.DTOs;
using BridgeBeats.Contracts.Enums;
using BridgeBeats.Contracts.Interfaces;
using BridgeBeats.Core.Infrastructure.Cache;
using Microsoft.Extensions.Logging;
using Moq;
using StackExchange.Redis;

namespace BridgeBeats.Tests.Unit;

/// <summary>
/// Unit tests for <see cref="RedisMediaLinkCache"/> verifying constructor validation, bootstrap
/// TTL-refresh half-life gating, pipelined <see cref="IBatch"/> expiration ordering with
/// <c>meta:{rkey}</c> as the last-written commit marker, and fallback to full pointer rebuilds when
/// tracking metadata or secondary keys are missing.
/// </summary>
[TestClass]
public sealed class RedisMediaLinkCacheUnitTests {

    /// <summary>The test ATProto user DID used to construct record URIs.</summary>
    private const string UserDid = "did:plc:testuser1234567890abcd";

    /// <summary>The canonical ATProto record URI for the test track result.</summary>
    private const string RecordUri = $"at://{UserDid}/link.bridgebeats.lookup/track:USRC12345678";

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
    /// When an entry is already cached under the same URI and its remaining TTL is above half of
    /// the configured cache lifetime, <see cref="RedisMediaLinkCache.AddInputLinksAsync"/> performs
    /// no key-set lookup, opens no batch, and issues no TTL refresh or pointer writes.
    /// </summary>
    [TestMethod]
    [Timeout( 10000, CooperativeCancellation = true )]
    public async Task AddInputLinksAsync_WhenExistingTtlAboveHalfLife_SkipsTtlRefreshWrites( ) {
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
    /// When an entry is already cached under the same URI and its remaining TTL equals exact half
    /// of the configured cache lifetime, <see cref="RedisMediaLinkCache.AddInputLinksAsync"/> still
    /// skips TTL refresh writes.
    /// </summary>
    [TestMethod]
    [Timeout( 10000, CooperativeCancellation = true )]
    public async Task AddInputLinksAsync_WhenExistingTtlAtExactHalfLife_SkipsTtlRefreshWrites( ) {
        Mock<IConnectionMultiplexer> redis = new( );
        Mock<IDatabase> db = new( );
        _ = redis.Setup( r => r.GetDatabase( It.IsAny<int>( ), It.IsAny<object?>( ) ) ).Returns( db.Object );

        TimeSpan exactHalfLife = TimeSpan.FromTicks( TimeSpan.FromDays( CacheDays ).Ticks / 2 );
        string existingMetaJson = $$"""{"rkey":"track:USRC12345678","cardId":"abc","recordUri":"{{RecordUri}}"}""";
        _ = db.Setup( d => d.StringGetWithExpiryAsync( "meta:track:USRC12345678", It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( new RedisValueWithExpiry( existingMetaJson, exactHalfLife ) );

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
    /// half of the configured cache lifetime, <see cref="RedisMediaLinkCache.AddInputLinksAsync"/>
    /// refreshes all secondary keys plus <c>keys:{rkey}</c> in a single <see cref="IBatch"/> first,
    /// and refreshes <c>meta:{rkey}</c> last as the commit marker after the batch succeeds.
    /// </summary>
    [TestMethod]
    [Timeout( 10000, CooperativeCancellation = true )]
    public async Task AddInputLinksAsync_WhenExistingTtlBelowHalfLife_RefreshesSecondaryTtlsInBatchThenMetaLast( ) {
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
    /// When <c>meta:{rkey}</c> exists below half-life but the <c>keys:{rkey}</c> tracking set is
    /// missing or empty, <see cref="RedisMediaLinkCache.AddInputLinksAsync"/> falls back to a full
    /// pointer and tracking-set rebuild and writes <c>meta:{rkey}</c> last as the commit marker.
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
    /// When <c>meta:{rkey}</c> exists below half-life and any tracked secondary key returns
    /// <see langword="false"/> from batched <c>KeyExpireAsync</c> (expired or evicted),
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
