using BridgeBeats.Contracts.DTOs;
using BridgeBeats.Contracts.Enums;
using BridgeBeats.Core.Domain.Services.Cards;

namespace BridgeBeats.Tests.Unit;

/// <summary>
/// Tests <see cref="OpenGraphCardService"/>, the in-memory store of cross-provider results addressable by a
/// generated card id for social-preview (OpenGraph) pages. Covers the <c>Domain</c> and feature-flag
/// <c>IsEnabled</c> (gated on a non-empty domain), the card URL returned by <c>StoreResult</c>, and the
/// constructor's range guards on the expiration-hours and cleanup-interval arguments.
/// </summary>
[TestClass]
public class OpenGraphCardServiceTests {
    /// <summary>
    /// Verifies <see cref="OpenGraphCardService.Domain"/> returns the configured base domain.
    /// </summary>
    [TestMethod]
    public void Domain_WhenSet_ReturnsDomain( ) {
        // Arrange
        string domain = "bridgebeats.link";
        OpenGraphCardService service = new(domain, 1, 500, 10000);

        // Act
        string result = service.Domain;

        // Assert
        Assert.AreEqual( domain, result );
    }

    /// <summary>
    /// Verifies <see cref="OpenGraphCardService.IsEnabled"/> is true when a domain is configured.
    /// </summary>
    [TestMethod]
    public void IsEnabled_WhenDomainIsNotEmpty_ReturnsTrue( ) {
        // Arrange
        string domain = "bridgebeats.link";
        OpenGraphCardService service = new(domain, 1, 500, 10000);

        // Act
        bool result = service.IsEnabled;

        // Assert
        Assert.IsTrue( result );
    }

    /// <summary>
    /// Verifies <see cref="OpenGraphCardService.IsEnabled"/> is false when the domain is empty (the feature is off).
    /// </summary>
    [TestMethod]
    public void IsEnabled_WhenDomainIsEmpty_ReturnsFalse( ) {
        // Arrange
        string domain = string.Empty;
        OpenGraphCardService service = new(domain, 1, 500, 10000);

        // Act
        bool result = service.IsEnabled;

        // Assert
        Assert.IsFalse( result );
    }

    /// <summary>
    /// Verifies <see cref="OpenGraphCardService.StoreResult(MediaLinkResult)"/> stores a result and returns a card URL of the form
    /// <c>https://{domain}/card/{id}</c>.
    /// </summary>
    [TestMethod]
    public void StoreResult_WhenCalled_ReturnsUrlWithDomain( ) {
        // Arrange
        string domain = "bridgebeats.link";
        OpenGraphCardService service = new(domain, 1, 500, 10000);
        MediaLinkResult result = new( ) {
            Results = new Dictionary<SupportedProviders, MusicLookupResult> {
                {
                    SupportedProviders.AppleMusic, new MusicLookupResult {
                        Title = "Test Track",
                        Artist = "Test Artist",
                        URL = "https://music.apple.com/us/album/test/123",
                        IsAlbum = false,
                        IsPrimary = true
                    }
                }
            }
        };

        // Act
        string cardUrl = service.StoreResult( result );

        // Assert
        Assert.StartsWith( $"https://{domain}/card/", cardUrl, "Card URL should start with base URL" );
    }

    /// <summary>Restoring a historical card preserves its id even when no new record key can be generated.</summary>
    [TestMethod]
    public void StoreResult_ExplicitCardId_RestoresBlankMetadataUnderOriginalId( ) {
        const string RecordUri = "at://did:plc:test/link.bridgebeats.lookup/track:---";
        OpenGraphCardService service = new( "bridgebeats.link/", 1, 500, 10 );
        MediaLinkResult result = new( );
        result.Results[SupportedProviders.Spotify] = new MusicLookupResult { ExternalId = "---" };

        string url = service.StoreResult( result, "original-card", RecordUri );

        Assert.AreEqual( "https://bridgebeats.link/card/original-card", url );
        Assert.AreSame( result, service.GetResult( "original-card" ) );
        Assert.AreEqual( RecordUri, service.GetRecordUri( "original-card" ) );
    }

    /// <summary>Case and whitespace variants share a single entry even when the store is full.</summary>
    [TestMethod]
    public void StoreResult_CardIdVariants_UpdateWithoutEvictingAnotherCard( ) {
        const string RecordUri = "at://did:plc:test/link.bridgebeats.lookup/track:usRc12345678";
        OpenGraphCardService service = new( "bridgebeats.link", 1, 500, 2 );
        MediaLinkResult other = MakeResult( "OTHER" );
        MediaLinkResult replacement = MakeResult( "USRC12345678" );
        _ = service.StoreResult( other, "other-card" );
        string originalUrl = service.StoreResult( MakeResult( "usRc12345678" ), "  Original-Card ", RecordUri );

        string updatedUrl = service.StoreResult( replacement, "ORIGINAL-CARD" );

        Assert.AreEqual( "https://bridgebeats.link/card/original-card", originalUrl );
        Assert.AreEqual( originalUrl, updatedUrl );
        Assert.AreEqual( 2, service.Count );
        Assert.AreSame( other, service.GetResult( "other-card" ) );
        Assert.AreSame( replacement, service.GetResult( " original-CARD " ) );
        Assert.AreEqual( RecordUri, service.GetRecordUri( " ORIGINAL-card " ) );
    }

    /// <summary>A generated-id write preserves an existing URI until another explicit recovery replaces it.</summary>
    [TestMethod]
    public void StoreResult_GeneratedId_PreservesRecoveredUriUntilExplicitlyUpdated( ) {
        const string LegacyUri = "at://did:plc:test/link.bridgebeats.lookup/track:usRc12345678";
        const string CanonicalUri = "at://did:plc:test/link.bridgebeats.lookup/track:USRC12345678";
        OpenGraphCardService service = new( "bridgebeats.link", 1, 500, 10 );
        MediaLinkResult original = MakeResult( "usRc12345678" );
        string url = service.StoreResult( original );
        string cardId = url.Split( '/' ).Last( );
        Assert.IsNull( service.GetRecordUri( cardId ) );
        _ = service.StoreResult( original, cardId, LegacyUri );

        MediaLinkResult replacement = MakeResult( "USRC12345678" );
        Assert.AreEqual( url, service.StoreResult( replacement ) );
        Assert.AreSame( replacement, service.GetResult( cardId ) );
        Assert.AreEqual( LegacyUri, service.GetRecordUri( cardId ) );

        _ = service.StoreResult( replacement, cardId, CanonicalUri );
        Assert.AreEqual( CanonicalUri, service.GetRecordUri( cardId ) );
        Assert.AreEqual( 1, service.Count );
    }

    /// <summary>Missing and blank card ids have neither a stored result nor a record URI.</summary>
    /// <param name="id">A missing or invalid card id.</param>
    [TestMethod]
    [DataRow( (string?)null )]
    [DataRow( "" )]
    [DataRow( "  " )]
    [DataRow( "unknown" )]
    public void GetResultAndRecordUri_MissingOrBlankId_ReturnNull( string? id ) {
        OpenGraphCardService service = new( "bridgebeats.link", 1, 500, 10 );

        Assert.IsNull( service.GetResult( id! ) );
        Assert.IsNull( service.GetRecordUri( id! ) );
    }

    /// <summary>Generated and explicit ids share the same capacity limit and replacement behavior.</summary>
    [TestMethod]
    public void StoreResult_ExplicitCardId_EvictsAndReplacesInSharedStore( ) {
        const string RecordUri = "at://did:plc:test/link.bridgebeats.lookup/track:USRC12345678";
        OpenGraphCardService service = new( "bridgebeats.link", 1, 500, 1 );
        MediaLinkResult original = MakeResult( "USRC12345678" );
        string generatedId = service.StoreResult( original ).Split( '/' ).Last( );
        _ = service.StoreResult( original, generatedId, RecordUri );
        MediaLinkResult replacement = MakeResult( "USRC12345679" );

        _ = service.StoreResult( MakeResult( "USRC12345678" ), "original-card" );
        _ = service.StoreResult( replacement, "original-card" );

        Assert.IsNull( service.GetResult( generatedId ) );
        Assert.IsNull( service.GetRecordUri( generatedId ) );
        Assert.AreSame( replacement, service.GetResult( "original-card" ) );
        Assert.AreEqual( 1, service.Count );
    }

    /// <summary>A null result or null card id is rejected before storage.</summary>
    [TestMethod]
    public void StoreResult_ExplicitCardId_RejectsNullArguments( ) {
        OpenGraphCardService service = new( "bridgebeats.link", 1, 500, 10 );

        ArgumentNullException missingResult = Assert.ThrowsExactly<ArgumentNullException>(
            ( ) => service.StoreResult( null!, "original-card" ) );
        ArgumentNullException missingId = Assert.ThrowsExactly<ArgumentNullException>(
            ( ) => service.StoreResult( new MediaLinkResult( ), null! ) );

        Assert.AreEqual( "result", missingResult.ParamName );
        Assert.AreEqual( "cardId", missingId.ParamName );
        Assert.AreEqual( 0, service.Count );
    }

    /// <summary>An empty or whitespace card id is rejected before storage.</summary>
    /// <param name="cardId">The invalid id.</param>
    [TestMethod]
    [DataRow( "" )]
    [DataRow( "  " )]
    public void StoreResult_ExplicitCardId_RejectsBlankId( string cardId ) {
        OpenGraphCardService service = new( "bridgebeats.link", 1, 500, 10 );

        ArgumentException error = Assert.ThrowsExactly<ArgumentException>(
            ( ) => service.StoreResult( new MediaLinkResult( ), cardId ) );

        Assert.AreEqual( "cardId", error.ParamName );
        Assert.AreEqual( 0, service.Count );
    }

    /// <summary>
    /// Verifies a zero expiration-hours argument is rejected with an <see cref="ArgumentOutOfRangeException"/> naming
    /// <c>expirationHours</c>.
    /// </summary>
    [TestMethod]
    public void Constructor_WithZeroExpirationHours_ThrowsArgumentOutOfRangeException( ) {
        // Arrange
        string domain = "bridgebeats.link";

        // Act & Assert
        ArgumentOutOfRangeException exception = Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => new OpenGraphCardService(domain, 0, 500, 10000)
        );
        Assert.AreEqual( "expirationHours", exception.ParamName );
    }

    /// <summary>
    /// Verifies a negative expiration-hours argument is rejected with an <see cref="ArgumentOutOfRangeException"/>
    /// naming <c>expirationHours</c>.
    /// </summary>
    [TestMethod]
    public void Constructor_WithNegativeExpirationHours_ThrowsArgumentOutOfRangeException( ) {
        // Arrange
        string domain = "bridgebeats.link";

        // Act & Assert
        ArgumentOutOfRangeException exception = Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => new OpenGraphCardService(domain, -1, 500, 10000)
        );
        Assert.AreEqual( "expirationHours", exception.ParamName );
    }

    /// <summary>
    /// Verifies a zero cleanup-interval argument is rejected with an <see cref="ArgumentOutOfRangeException"/> naming
    /// <c>cleanupInterval</c>.
    /// </summary>
    [TestMethod]
    public void Constructor_WithZeroCleanupInterval_ThrowsArgumentOutOfRangeException( ) {
        // Arrange
        string domain = "bridgebeats.link";

        // Act & Assert
        ArgumentOutOfRangeException exception = Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => new OpenGraphCardService(domain, 1, 0, 10000)
        );
        Assert.AreEqual( "cleanupInterval", exception.ParamName );
    }

    /// <summary>
    /// Verifies a negative cleanup-interval argument is rejected with an <see cref="ArgumentOutOfRangeException"/>
    /// naming <c>cleanupInterval</c>.
    /// </summary>
    [TestMethod]
    public void Constructor_WithNegativeCleanupInterval_ThrowsArgumentOutOfRangeException( ) {
        // Arrange
        string domain = "bridgebeats.link";

        // Act & Assert
        ArgumentOutOfRangeException exception = Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => new OpenGraphCardService(domain, 1, -1, 10000)
        );
        Assert.AreEqual( "cleanupInterval", exception.ParamName );
    }

    /// <summary>
    /// Verifies a zero max-entries argument is rejected with an <see cref="ArgumentOutOfRangeException"/>
    /// naming <c>maxEntries</c>.
    /// </summary>
    [TestMethod]
    public void Constructor_WithZeroMaxEntries_ThrowsArgumentOutOfRangeException( ) {
        // Arrange
        string domain = "bridgebeats.link";

        // Act & Assert
        ArgumentOutOfRangeException exception = Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => new OpenGraphCardService(domain, 1, 500, 0)
        );
        Assert.AreEqual( "maxEntries", exception.ParamName );
    }

    /// <summary>
    /// Verifies a negative max-entries argument is rejected with an <see cref="ArgumentOutOfRangeException"/>
    /// naming <c>maxEntries</c>.
    /// </summary>
    [TestMethod]
    public void Constructor_WithNegativeMaxEntries_ThrowsArgumentOutOfRangeException( ) {
        // Arrange
        string domain = "bridgebeats.link";

        // Act & Assert
        ArgumentOutOfRangeException exception = Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => new OpenGraphCardService(domain, 1, 500, -1)
        );
        Assert.AreEqual( "maxEntries", exception.ParamName );
    }

    /// <summary>
    /// Verifies that storing exactly cap distinct entries retains all of them and every entry resolves
    /// via GetResult.
    /// </summary>
    [TestMethod]
    public void Store_WithinCap_RetainsAllEntries( ) {
        // Arrange
        const int Cap = 10;
        OpenGraphCardService service = new("bridgebeats.link", 1, 500, Cap);

        // Act — store up to the cap with distinct entries
        List<string> storedIds = [];
        for (int i = 0; i < Cap; i++) {
            MediaLinkResult result = MakeResult( $"isrc{i:D6}" );
            string url = service.StoreResult( result );
            string id = url.Split( '/' ).Last( );
            storedIds.Add( id );
        }

        // Assert — store is at the cap and every entry resolves
        Assert.AreEqual( Cap, service.Count );
        foreach (string id in storedIds) {
            Assert.IsNotNull( service.GetResult( id ), $"Entry for id {id} should still be retrievable." );
        }
    }

    /// <summary>
    /// Verifies that storing many more distinct entries than the cap never allows the count to exceed
    /// the cap (nearest-expiry eviction keeps the store bounded under sustained writes).
    /// </summary>
    [TestMethod]
    public void Store_UnderSustainedDistinctWrites_StaysBounded( ) {
        // Arrange
        const int Cap = 10;
        OpenGraphCardService service = new("bridgebeats.link", 1, 500, Cap);

        // Act — store 100 distinct entries; count must never exceed the cap.
        // The Count <= Cap invariant is exact here because writes are sequential. In production the
        // cap is soft: a concurrent distinct-id writer can transiently push the count above maxEntries
        // by up to (concurrent writers − 1) before the lock-guarded eviction path catches up.
        for (int i = 0; i < 100; i++) {
            MediaLinkResult result = MakeResult( $"isrc{i:D6}" );
            _ = service.StoreResult( result );
            Assert.IsLessThanOrEqualTo( Cap, service.Count, $"Count {service.Count} exceeded cap {Cap} after {i + 1} writes." );
        }
    }

    /// <summary>
    /// Verifies that after writing cap entries then 5 more distinct ones, the 5 most-recently-written
    /// entries are still resolvable and the count stays bounded.
    /// </summary>
    [TestMethod]
    public void Store_AfterEviction_StillValidEntriesRetained( ) {
        // Arrange
        const int Cap = 10;
        OpenGraphCardService service = new("bridgebeats.link", 1, 500, Cap);

        // Act — fill to the cap, then write 5 more distinct entries
        for (int i = 0; i < Cap; i++) {
            _ = service.StoreResult( MakeResult( $"isrc{i:D6}" ) );
        }

        List<string> recentIds = [];
        for (int i = Cap; i < Cap + 5; i++) {
            MediaLinkResult result = MakeResult( $"isrc{i:D6}" );
            string url = service.StoreResult( result );
            string id = url.Split( '/' ).Last( );
            recentIds.Add( id );
        }

        // Assert — count is still bounded and the 5 recently-written entries resolve
        Assert.IsLessThanOrEqualTo( Cap, service.Count, $"Count {service.Count} exceeded cap {Cap}." );
        foreach (string id in recentIds) {
            Assert.IsNotNull( service.GetResult( id ), $"Recently written entry {id} should still be retrievable after eviction." );
        }
    }

    /// <summary>
    /// Builds a <see cref="MediaLinkResult"/> with a single Spotify entry carrying the given ISRC,
    /// so that each distinct ISRC produces a distinct rkey and therefore a distinct card id.
    /// </summary>
    /// <param name="isrc">The ISRC to embed as the external id.</param>
    private static MediaLinkResult MakeResult( string isrc ) {
        return new MediaLinkResult {
            Results = new Dictionary<SupportedProviders, MusicLookupResult> {
                {
                    SupportedProviders.Spotify, new MusicLookupResult {
                        ExternalId = isrc,
                        IsAlbum = false,
                        Title = "Track",
                        Artist = "Artist",
                        URL = $"https://open.spotify.com/track/{isrc}"
                    }
                }
            }
        };
    }
}
