using BridgeBeats.Contracts.Enums;
using BridgeBeats.Contracts.Exceptions;
using BridgeBeats.Contracts.Records;
using BridgeBeats.Core.Infrastructure.Queue;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using StackExchange.Redis;

namespace BridgeBeats.Tests.Unit;

/// <summary>
/// Guards the hot saga-read path against accidental token-adoption writes, and the finalize-claim and
/// write-generation fences against accidental TTL refreshes.
/// </summary>
[TestClass]
public sealed class RedisSagaStateManagerHotReadTests {
    /// <summary>Existing token reads use hash reads only; listener-on/off operation count is stable.</summary>
    [TestMethod]
    public async Task GetAsync_WithExistingInstanceToken_DoesNotEvaluateAdoptionScriptOrWrite( ) {
        Mock<IConnectionMultiplexer> redis = new( );
        Mock<IDatabase> db = new( );
        _ = redis.Setup( r => r.GetDatabase( It.IsAny<int>( ), It.IsAny<object>( ) ) ).Returns( db.Object );
        _ = db.Setup( d => d.HashGetAsync(
                It.IsAny<RedisKey>( ), It.IsAny<RedisValue>( ), It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( (RedisValue)"stable-token" );
        _ = db.Setup( d => d.HashGetAllAsync(
                It.IsAny<RedisKey>( ), It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( ( RedisKey key, CommandFlags _ ) => key.ToString( ).StartsWith( "saga:" ) && !key.ToString( ).Contains( ":provider:" )
                ? [
                    new HashEntry( "lookupKey", "isrc:HOT" ),
                    new HashEntry( "lookupType", "IsrcLookup" ),
                    new HashEntry( "lookupValue", "HOT" ),
                    new HashEntry( "instanceToken", "stable-token" ) ]
                : [] );

        RedisSagaStateManager manager = new(
            redis.Object,
            Mock.Of<ILogger<RedisSagaStateManager>>( ),
            Options.Create( new QueueSettings { JobExpirationMinutes = 60 } ) );

        LookupSagaState? result = await manager.GetAsync( "hot-saga", TestContext.CancellationToken );

        Assert.IsNotNull( result );
        db.Verify( d => d.ScriptEvaluateAsync(
            It.IsAny<string>( ), It.IsAny<RedisKey[]?>( ), It.IsAny<RedisValue[]?>( ), It.IsAny<CommandFlags>( ) ), Times.Never );
        db.Verify( d => d.HashSetAsync(
            It.IsAny<RedisKey>( ), It.IsAny<HashEntry[]>( ), It.IsAny<CommandFlags>( ) ), Times.Never );
    }

    /// <summary>A deletion after the create script cannot be followed by an origin-only zombie write.</summary>
    [TestMethod]
    public async Task GetOrCreate_WhenExistingSagaDisappearsAfterScript_DoesNotWriteAfterDeletion( ) {
        Mock<IConnectionMultiplexer> redis = new( );
        Mock<IDatabase> db = new( );
        _ = redis.Setup( r => r.GetDatabase( It.IsAny<int>( ), It.IsAny<object>( ) ) ).Returns( db.Object );
        _ = db.Setup( d => d.ScriptEvaluateAsync(
                It.IsAny<string>( ), It.IsAny<RedisKey[]?>( ), It.IsAny<RedisValue[]?>( ), It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( (RedisResult)RedisResult.Create( (RedisValue)0 ) );
        _ = db.Setup( d => d.HashGetAsync(
                It.IsAny<RedisKey>( ), It.IsAny<RedisValue>( ), It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( (RedisValue)"deleted-token" );
        _ = db.Setup( d => d.HashGetAllAsync(
                It.IsAny<RedisKey>( ), It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( [] );

        RedisSagaStateManager manager = new(
            redis.Object,
            Mock.Of<ILogger<RedisSagaStateManager>>( ),
            Options.Create( new QueueSettings { JobExpirationMinutes = 60 } ) );

        _ = await Assert.ThrowsExactlyAsync<UnreadableSagaStateException>( async ( ) => await manager.GetOrCreateAsync(
            "disappeared-saga",
            "isrc:DISAPPEARED",
            LookupRequestType.IsrcLookup,
            "DISAPPEARED",
            QueuePriority.Interactive,
            TestContext.CancellationToken ) );

        db.Verify( d => d.KeyExpireAsync(
            It.IsAny<RedisKey>( ), It.IsAny<TimeSpan?>( ), It.IsAny<CommandFlags>( ) ), Times.Never );
        db.Verify( d => d.HashSetAsync(
            It.IsAny<RedisKey>( ), It.IsAny<RedisValue>( ), It.IsAny<RedisValue>( ),
            It.IsAny<When>( ), It.IsAny<CommandFlags>( ) ), Times.Never );
    }

    /// <summary>
    /// Claiming or releasing finalization and advancing or resetting the write generation never refresh
    /// the saga TTL, so a saga whose final or partial write keeps failing still expires instead of
    /// being kept alive by its own retries. The claim and the advance only read the TTL, to refuse a
    /// saga with under a minute left.
    /// </summary>
    /// <returns>A task that completes when all four scripts have been inspected.</returns>
    [TestMethod]
    public async Task FinalizeAndWriteGenerationFences_DoNotRefreshSagaTtl( ) {
        Mock<IConnectionMultiplexer> redis = new( );
        Mock<IDatabase> db = new( );
        List<string> scripts = [];
        List<RedisValue[]> scriptArguments = [];
        _ = redis.Setup( r => r.GetDatabase( It.IsAny<int>( ), It.IsAny<object>( ) ) ).Returns( db.Object );
        _ = db.Setup( d => d.ScriptEvaluateAsync(
                It.IsAny<string>( ), It.IsAny<RedisKey[]?>( ), It.IsAny<RedisValue[]?>( ), It.IsAny<CommandFlags>( ) ) )
            .Callback<string, RedisKey[]?, RedisValue[]?, CommandFlags>( ( script, _, arguments, _ ) => {
                scripts.Add( script );
                scriptArguments.Add( arguments ?? [] );
            } )
            .ReturnsAsync( (RedisResult)RedisResult.Create( (RedisValue)1 ) );

        RedisSagaStateManager manager = new(
            redis.Object,
            Mock.Of<ILogger<RedisSagaStateManager>>( ),
            Options.Create( new QueueSettings { JobExpirationMinutes = 60 } ) );

        Assert.AreEqual( SagaWriteGuardOutcome.Acquired, await manager.TryClaimFinalizeAsync(
            "claimed-saga", "stable-token", TestContext.CancellationToken ) );
        Assert.IsTrue( await manager.TryReleaseFinalizeClaimAsync(
            "claimed-saga", "stable-token", TestContext.CancellationToken ) );
        Assert.AreEqual( SagaWriteGuardOutcome.Acquired, await manager.TryAdvanceWriteGenerationAsync(
            "claimed-saga", 1, "stable-token", TestContext.CancellationToken ) );
        Assert.IsTrue( await manager.TryResetWriteGenerationAsync(
            "claimed-saga", 1, 0, "stable-token", TestContext.CancellationToken ) );

        string[] operations = ["Claiming finalization", "Releasing the finalize claim",
            "Advancing the write generation", "Resetting the write generation"];
        Assert.HasCount( operations.Length, scripts );
        for (int i = 0; i < operations.Length; i++) {
            Assert.DoesNotContain( "expire", scripts[i], StringComparison.OrdinalIgnoreCase,
                $"{operations[i]} must not refresh the saga TTL" );
        }
        // The two guards that let a PDS write start also refuse a saga that is about to expire.
        foreach (int guard in new[] { 0, 2 }) {
            Assert.Contains( "redis.call('pttl', KEYS[1])", scripts[guard], StringComparison.Ordinal,
                $"{operations[guard]} must check the remaining saga TTL" );
            Assert.Contains( $"pttl < tonumber(ARGV[{scriptArguments[guard].Length}]) then return -1 end", scripts[guard], StringComparison.Ordinal,
                $"{operations[guard]} must report an expiring saga separately from a lost race" );
            Assert.AreEqual( 60_000L, (long)scriptArguments[guard][^1],
                $"{operations[guard]} must require at least a minute of remaining TTL" );
        }
        db.Verify( d => d.KeyExpireAsync(
            It.IsAny<RedisKey>( ), It.IsAny<TimeSpan?>( ), It.IsAny<CommandFlags>( ) ), Times.Never );
        db.Verify( d => d.KeyExpireAsync(
            It.IsAny<RedisKey>( ), It.IsAny<TimeSpan?>( ), It.IsAny<ExpireWhen>( ), It.IsAny<CommandFlags>( ) ), Times.Never );
    }

    /// <summary>
    /// The finalize claim and write-generation advance map each script reply to its own outcome. An
    /// unexpected reply is rejected, so it can never permit a write.
    /// </summary>
    /// <param name="reply">The integer the Lua script returns.</param>
    /// <param name="expected">The outcome both guards must report.</param>
    /// <returns>A task that completes when both guards have been checked.</returns>
    [TestMethod]
    [DataRow( 1, SagaWriteGuardOutcome.Acquired )]
    [DataRow( 0, SagaWriteGuardOutcome.Rejected )]
    [DataRow( -1, SagaWriteGuardOutcome.SkippedExpiring )]
    [DataRow( 2, SagaWriteGuardOutcome.Rejected )]
    public async Task WriteGuards_MapScriptReplyToOutcome( int reply, SagaWriteGuardOutcome expected ) {
        Mock<IConnectionMultiplexer> redis = new( );
        Mock<IDatabase> db = new( );
        _ = redis.Setup( r => r.GetDatabase( It.IsAny<int>( ), It.IsAny<object>( ) ) ).Returns( db.Object );
        _ = db.Setup( d => d.ScriptEvaluateAsync(
                It.IsAny<string>( ), It.IsAny<RedisKey[]?>( ), It.IsAny<RedisValue[]?>( ), It.IsAny<CommandFlags>( ) ) )
            .ReturnsAsync( (RedisResult)RedisResult.Create( (RedisValue)reply ) );

        RedisSagaStateManager manager = new(
            redis.Object,
            Mock.Of<ILogger<RedisSagaStateManager>>( ),
            Options.Create( new QueueSettings { JobExpirationMinutes = 60 } ) );

        Assert.AreEqual( expected, await manager.TryClaimFinalizeAsync(
            "guarded-saga", "stable-token", TestContext.CancellationToken ) );
        Assert.AreEqual( expected, await manager.TryAdvanceWriteGenerationAsync(
            "guarded-saga", 1, "stable-token", TestContext.CancellationToken ) );
    }

    /// <summary>
    /// Both write guards use the same remaining-TTL floor: a minute, or half the job expiration when
    /// that is shorter, so a saga with a very short configured lifetime can still be written.
    /// </summary>
    /// <param name="jobExpirationMinutes">The configured job expiration.</param>
    /// <param name="expectedFloorMs">The floor both scripts must receive, in milliseconds.</param>
    /// <returns>A task that completes when both guards have been checked.</returns>
    [TestMethod]
    [DataRow( 60, 60_000L )]
    [DataRow( 1, 30_000L )]
    [DataRow( 0, 60_000L )]
    public async Task WriteGuards_ShareRemainingTtlFloor( int jobExpirationMinutes, long expectedFloorMs ) {
        Mock<IConnectionMultiplexer> redis = new( );
        Mock<IDatabase> db = new( );
        List<RedisValue[]> scriptArguments = [];
        _ = redis.Setup( r => r.GetDatabase( It.IsAny<int>( ), It.IsAny<object>( ) ) ).Returns( db.Object );
        _ = db.Setup( d => d.ScriptEvaluateAsync(
                It.IsAny<string>( ), It.IsAny<RedisKey[]?>( ), It.IsAny<RedisValue[]?>( ), It.IsAny<CommandFlags>( ) ) )
            .Callback<string, RedisKey[]?, RedisValue[]?, CommandFlags>( ( _, _, arguments, _ ) =>
                scriptArguments.Add( arguments ?? [] ) )
            .ReturnsAsync( (RedisResult)RedisResult.Create( (RedisValue)1 ) );

        RedisSagaStateManager manager = new(
            redis.Object,
            Mock.Of<ILogger<RedisSagaStateManager>>( ),
            Options.Create( new QueueSettings { JobExpirationMinutes = jobExpirationMinutes } ) );

        _ = await manager.TryClaimFinalizeAsync( "guarded-saga", "stable-token", TestContext.CancellationToken );
        _ = await manager.TryAdvanceWriteGenerationAsync( "guarded-saga", 1, "stable-token", TestContext.CancellationToken );

        Assert.HasCount( 2, scriptArguments );
        Assert.AreEqual( expectedFloorMs, (long)scriptArguments[0][^1] );
        Assert.AreEqual( expectedFloorMs, (long)scriptArguments[1][^1] );
    }

    /// <summary>MSTest context used for cancellation-aware read verification.</summary>
    public TestContext TestContext { get; set; } = null!;
}
