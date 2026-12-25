using BridgeBeats.Contracts.DTOs;
using BridgeBeats.Contracts.Enums;
using BridgeBeats.Core.Infrastructure.Storage;

namespace BridgeBeats.Tests.Unit {

    /// <summary>
    /// Unit tests for <see cref="RecordKeyGenerator"/>, the deterministic ATProto record-key (rkey)
    /// and card-id generator. Verify the external-id rkey forms (<c>track:{id}</c> / <c>album:{id}</c>),
    /// the metadata fallback (<c>metadata:{hash}</c>) when no external id exists, special-character
    /// sanitization, the direct-id overload and its empty-id guard, and the card-id derivation:
    /// determinism, distinctness across rkeys, URL-safe lowercase output bounded by the max length,
    /// metadata normalization (case/whitespace insensitive), and the empty-input/invalid-length guards.
    /// </summary>
    [TestClass]
    public class RecordKeyGeneratorTests {

        /// <summary>Sanitization returns only usable ASCII ids and clears the output on failure.</summary>
        /// <param name="externalId">The raw provider id.</param>
        /// <param name="expected">The sanitized id or an empty string for an unusable id.</param>
        [TestMethod]
        [DataRow( null, "" )]
        [DataRow( "  ", "" )]
        [DataRow( "---", "" )]
        [DataRow( "!!!é音１２", "" )]
        [DataRow( " US-rc!12é音 ", "US-RC12" )]
        [DataRow( "-0-", "-0-" )]
        public void TrySanitizeExternalId_FiltersCharactersAndReportsUsability( string? externalId, string expected ) {
            bool usable = RecordKeyGenerator.TrySanitizeExternalId( externalId, out string sanitizedId );

            Assert.AreEqual( expected.Length > 0, usable );
            Assert.AreEqual( expected, sanitizedId );
        }

        /// <summary>Historical lookups keep the original case of retained ASCII letters.</summary>
        /// <param name="externalId">The raw provider id.</param>
        /// <param name="expected">The case-preserved id, or an empty string on failure.</param>
        [TestMethod]
        [DataRow( null, "" )]
        [DataRow( "  ", "" )]
        [DataRow( "---", "" )]
        [DataRow( "!!!é音１２", "" )]
        [DataRow( " US-rc!12é音 ", "US-rc12" )]
        [DataRow( "usrc12345678", "usrc12345678" )]
        [DataRow( "-0-", "-0-" )]
        public void TrySanitizeExternalIdPreservingCase_FiltersWithoutChangingCase( string? externalId, string expected ) {
            bool usable = RecordKeyGenerator.TrySanitizeExternalIdPreservingCase( externalId, out string sanitizedId );

            Assert.AreEqual( expected.Length > 0, usable );
            Assert.AreEqual( expected, sanitizedId );
        }

        /// <summary>Only retained characters count toward the limit and overlong ids are never truncated.</summary>
        [TestMethod]
        public void TrySanitizeExternalId_EnforcesSanitizedLengthLimit( ) {
            string maxLengthId = new( 'A', 506 );

            Assert.IsTrue( RecordKeyGenerator.TrySanitizeExternalId( maxLengthId + "!", out string validId ) );
            Assert.AreEqual( maxLengthId, validId );
            Assert.IsFalse( RecordKeyGenerator.TrySanitizeExternalId( maxLengthId + "-", out string invalidId ) );
            Assert.AreEqual( string.Empty, invalidId );

            Assert.IsTrue( RecordKeyGenerator.TrySanitizeExternalIdPreservingCase( maxLengthId + "!", out validId ) );
            Assert.AreEqual( maxLengthId, validId );
            Assert.IsFalse( RecordKeyGenerator.TrySanitizeExternalIdPreservingCase( maxLengthId + "-", out invalidId ) );
            Assert.AreEqual( string.Empty, invalidId );
        }

        /// <summary>All record-key entry points canonicalize the external id and preserve leading zeros.</summary>
        /// <param name="externalId">The provider's unfiltered id.</param>
        /// <param name="isAlbum">Whether the id identifies an album.</param>
        /// <param name="expected">The canonical record key.</param>
        [TestMethod]
        [DataRow( " us!rc12345678 ", false, "track:USRC12345678" )]
        [DataRow( "uS-Rc12345678", false, "track:US-RC12345678" )]
        [DataRow( "upc-123", true, "album:UPC-123" )]
        [DataRow( "012345678905", true, "album:012345678905" )]
        public void GenerateRkey_CanonicalizesExternalId( string externalId, bool isAlbum, string expected ) {
            MediaLinkResult result = new( );
            result.Results[SupportedProviders.Spotify] = new MusicLookupResult { ExternalId = externalId, IsAlbum = isAlbum };

            Assert.AreEqual( expected, RecordKeyGenerator.GenerateRkey( externalId, isAlbum ) );
            Assert.AreEqual( expected, RecordKeyGenerator.GenerateRkey( result ) );
            Assert.IsTrue( RecordKeyGenerator.TryGenerateRkey( result, out string rkey ) );
            Assert.AreEqual( expected, rkey );
        }

        /// <summary>A provider needs a usable id or at least one nonblank metadata field.</summary>
        [TestMethod]
        public void HasUsableIdentity_RecognizesMetadataAndRejectsUnusableIds( ) {
            MusicLookupResult result = new( ) { Title = " ", Artist = " ", ExternalId = "---" };

            Assert.IsFalse( RecordKeyGenerator.HasUsableIdentity( null ) );
            Assert.IsFalse( RecordKeyGenerator.HasUsableIdentity( result ) );
            result.ExternalId = new string( 'A', 507 );
            Assert.IsFalse( RecordKeyGenerator.HasUsableIdentity( result ) );
            result.Title = "Title";
            Assert.IsTrue( RecordKeyGenerator.HasUsableIdentity( result ) );
            result.Title = string.Empty;
            result.Artist = "Artist";
            Assert.IsTrue( RecordKeyGenerator.HasUsableIdentity( result ) );
            result.Artist = string.Empty;
            result.ExternalId = "USRC12345678";
            Assert.IsTrue( RecordKeyGenerator.HasUsableIdentity( result ) );
        }

        /// <summary>Missing and unusable results return false with an empty key.</summary>
        [TestMethod]
        public void TryGenerateRkey_WithoutUsableProvider_ReturnsFalseAndEmptyKey( ) {
            MediaLinkResult result = new( );
            Assert.IsFalse( RecordKeyGenerator.TryGenerateRkey( null, out string missingKey ) );
            Assert.AreEqual( string.Empty, missingKey );
            Assert.IsFalse( RecordKeyGenerator.TryGenerateRkey( result, out string emptyKey ) );
            Assert.AreEqual( string.Empty, emptyKey );

            result.Results.Add( SupportedProviders.Tidal, new MusicLookupResult { ExternalId = "!!!" } );
            result.Results.Add( SupportedProviders.Spotify, new MusicLookupResult { Title = " ", Artist = " " } );
            Assert.IsFalse( RecordKeyGenerator.TryGenerateRkey( result, out string unusableKey ) );
            Assert.AreEqual( string.Empty, unusableKey );
        }

        /// <summary>Later usable ids take priority over metadata, even after an empty provider.</summary>
        [TestMethod]
        public void TryGenerateRkey_UsesFirstMetadataUntilUsableExternalIdIsAvailable( ) {
            MediaLinkResult result = new( );
            result.Results.Add( SupportedProviders.Tidal, new MusicLookupResult( ) );
            result.Results.Add( SupportedProviders.Spotify, new MusicLookupResult { Title = "Track" } );

            Assert.IsTrue( RecordKeyGenerator.TryGenerateRkey( result, out string metadataKey ) );
            Assert.StartsWith( "metadata:", metadataKey );
            Assert.AreEqual( RecordKeyGenerator.GenerateRkey( result ), metadataKey );

            result.Results.Add( SupportedProviders.AppleMusic, new MusicLookupResult {
                ExternalId = " 123!45 ",
                IsAlbum = true
            } );
            Assert.IsTrue( RecordKeyGenerator.TryGenerateRkey( result, out string albumKey ) );
            Assert.AreEqual( "album:12345", albumKey );
        }

        /// <summary>The throwing overload retains the distinct error for an empty provider collection.</summary>
        [TestMethod]
        public void GenerateRkey_EmptyCollection_PreservesArgumentError( ) {
            MediaLinkResult result = new( );
            ArgumentException ex = Assert.ThrowsExactly<ArgumentException>( ( ) => RecordKeyGenerator.GenerateRkey( result ) );

            Assert.AreEqual( nameof( result ), ex.ParamName );
            Assert.StartsWith( "MediaLinkResult must contain at least one result", ex.Message );
        }

        /// <summary>
        /// A result whose track carries an ISRC external id produces the rkey <c>track:{externalId}</c>.
        /// </summary>
        [TestMethod]
        public void GenerateRkey_WithTrackISRC_ReturnsTrackRkey( ) {
            // Arrange
            MediaLinkResult result = new( );
            result.Results.Add( SupportedProviders.Spotify, new MusicLookupResult {
                ExternalId = "USRC12345678",
                IsAlbum = false,
                Artist = "Test Artist",
                Title = "Test Track",
                URL = "https://open.spotify.com/track/test"
            } );

            // Act
            string rkey = RecordKeyGenerator.GenerateRkey( result );

            // Assert
            Assert.IsNotNull( rkey );
            Assert.AreEqual( "track:USRC12345678", rkey );
        }

        /// <summary>
        /// A result whose album carries a UPC external id produces the rkey <c>album:{externalId}</c>.
        /// </summary>
        [TestMethod]
        public void GenerateRkey_WithAlbumUPC_ReturnsAlbumRkey( ) {
            // Arrange
            MediaLinkResult result = new( );
            result.Results.Add( SupportedProviders.AppleMusic, new MusicLookupResult {
                ExternalId = "123456789012",
                IsAlbum = true,
                Artist = "Test Artist",
                Title = "Test Album",
                URL = "https://music.apple.com/album/test"
            } );

            // Act
            string rkey = RecordKeyGenerator.GenerateRkey( result );

            // Assert
            Assert.IsNotNull( rkey );
            Assert.AreEqual( "album:123456789012", rkey );
        }

        /// <summary>
        /// A result with no external id falls back to a metadata-hash rkey prefixed <c>metadata:</c>.
        /// </summary>
        [TestMethod]
        public void GenerateRkey_WithNoExternalId_ReturnsMetadataBasedRkey( ) {
            // Arrange
            MediaLinkResult result = new( );
            result.Results.Add( SupportedProviders.Spotify, new MusicLookupResult {
                ExternalId = "",
                IsAlbum = false,
                Artist = "Test Artist",
                Title = "Test Track",
                URL = "https://open.spotify.com/track/test"
            } );

            // Act
            string rkey = RecordKeyGenerator.GenerateRkey( result );

            // Assert
            Assert.IsNotNull( rkey );
            Assert.StartsWith( "metadata:", rkey );
        }

        /// <summary>
        /// An empty first provider is skipped when a later provider supplies metadata.
        /// </summary>
        [TestMethod]
        public void GenerateRkey_WithEmptyFirstProvider_UsesNextProviderMetadata( ) {
            // Arrange
            MusicLookupResult album = new( ) {
                IsAlbum = true,
                Title = "Test Album",
                Artist = "Test Artist"
            };
            MediaLinkResult albumOnly = new( );
            albumOnly.Results.Add( SupportedProviders.AppleMusic, album );
            MediaLinkResult result = new( );
            result.Results.Add( SupportedProviders.Tidal, new MusicLookupResult( ) );
            result.Results.Add( SupportedProviders.AppleMusic, album );

            // Act
            string rkey = RecordKeyGenerator.GenerateRkey( result );

            // Assert
            Assert.StartsWith( "metadata:", rkey );
            Assert.AreEqual( RecordKeyGenerator.GenerateRkey( albumOnly ), rkey );
        }

        /// <summary>
        /// A later usable ISRC takes precedence over an earlier provider's metadata and unusable id.
        /// </summary>
        /// <param name="externalId">The first provider's id without ASCII letters or digits.</param>
        [TestMethod]
        [DataRow( "!!!" )]
        [DataRow( "---" )]
        [DataRow( "é音１２" )]
        public void GenerateRkey_WithUnusableFirstExternalId_UsesNextProviderExternalId( string externalId ) {
            // Arrange
            MediaLinkResult result = new( );
            result.Results.Add( SupportedProviders.Spotify, new MusicLookupResult {
                ExternalId = externalId,
                IsAlbum = true,
                Title = "Test Album"
            } );
            result.Results.Add( SupportedProviders.Tidal, new MusicLookupResult {
                ExternalId = "USRC12345678",
                IsAlbum = false
            } );

            // Act
            string rkey = RecordKeyGenerator.GenerateRkey( result );

            // Assert
            Assert.AreEqual( "track:USRC12345678", rkey );
        }

        /// <summary>
        /// When sanitization yields no usable external id, either metadata field can supply a key.
        /// </summary>
        /// <param name="externalId">The provider's id without ASCII letters or digits.</param>
        /// <param name="title">The provider's track title.</param>
        /// <param name="artist">The provider's artist name.</param>
        [TestMethod]
        [DataRow( "!!!", "Test Track", "Test Artist" )]
        [DataRow( "!!!", "Test Track", " " )]
        [DataRow( "!!!", " ", "Test Artist" )]
        [DataRow( "---", "Test Track", "Test Artist" )]
        [DataRow( "é音１２", "Test Track", "Test Artist" )]
        public void GenerateRkey_WithUnusableExternalId_FallsBackToMetadata( string externalId, string title, string artist ) {
            // Arrange
            MediaLinkResult result = new( );
            result.Results.Add( SupportedProviders.Spotify, new MusicLookupResult {
                ExternalId = externalId,
                IsAlbum = false,
                Title = title,
                Artist = artist
            } );

            // Act
            string rkey = RecordKeyGenerator.GenerateRkey( result );

            // Assert
            Assert.StartsWith( "metadata:", rkey );
        }

        /// <summary>Overlong ids give way to another provider's id or the available metadata.</summary>
        [TestMethod]
        public void GenerateRkey_WithOverlongExternalId_UsesNextProviderOrMetadata( ) {
            // Arrange
            MediaLinkResult result = new( );
            result.Results.Add( SupportedProviders.Spotify, new MusicLookupResult {
                ExternalId = new string( 'A', 507 ),
                Title = "Test Track"
            } );

            // Act
            string metadataKey = RecordKeyGenerator.GenerateRkey( result );
            result.Results.Add( SupportedProviders.Tidal, new MusicLookupResult {
                ExternalId = "USRC12345678"
            } );
            string trackKey = RecordKeyGenerator.GenerateRkey( result );

            // Assert
            Assert.StartsWith( "metadata:", metadataKey );
            Assert.AreEqual( "track:USRC12345678", trackKey );
        }

        /// <summary>The direct overload allows exactly 506 retained characters after removing punctuation.</summary>
        [TestMethod]
        public void GenerateRkey_DirectMethod_EnforcesLengthAfterSanitization( ) {
            string maxLengthId = new( '1', 506 );

            Assert.AreEqual( $"album:{maxLengthId}", RecordKeyGenerator.GenerateRkey( maxLengthId + "!", true ) );
            _ = Assert.ThrowsExactly<ArgumentException>( ( ) => RecordKeyGenerator.GenerateRkey( maxLengthId + "1", true ) );
        }

        /// <summary>
        /// An external id with characters outside <c>[A-Za-z0-9-]</c> is sanitized, dropping the
        /// disallowed characters from the rkey.
        /// </summary>
        [TestMethod]
        public void GenerateRkey_WithExternalIdContainingSpecialChars_SanitizesRkey( ) {
            // Arrange
            MediaLinkResult result = new( );
            result.Results.Add( SupportedProviders.Spotify, new MusicLookupResult {
                ExternalId = "US-RC1-23-45678!@#é音１２",
                IsAlbum = false,
                Artist = "Test Artist",
                Title = "Test Track",
                URL = "https://open.spotify.com/track/test"
            } );

            // Act
            string rkey = RecordKeyGenerator.GenerateRkey( result );

            // Assert
            Assert.IsNotNull( rkey );
            Assert.AreEqual( "track:US-RC1-23-45678", rkey );
        }

        /// <summary>
        /// The direct <c>GenerateRkey(externalId, isAlbum)</c> overload produces <c>track:{id}</c>
        /// when <c>isAlbum</c> is false.
        /// </summary>
        [TestMethod]
        public void GenerateRkey_DirectMethod_ReturnsCorrectFormat( ) {
            // Act
            string rkey = RecordKeyGenerator.GenerateRkey( "USRC12345678", false );

            // Assert
            Assert.AreEqual( "track:USRC12345678", rkey );
        }

        /// <summary>
        /// The direct <c>GenerateRkey(externalId, isAlbum)</c> overload produces <c>album:{id}</c>
        /// when <c>isAlbum</c> is true.
        /// </summary>
        [TestMethod]
        public void GenerateRkey_DirectMethod_WithAlbum_ReturnsAlbumPrefix( ) {
            // Act
            string rkey = RecordKeyGenerator.GenerateRkey( "123456789012", true );

            // Assert
            Assert.AreEqual( "album:123456789012", rkey );
        }

        /// <summary>
        /// The direct <c>GenerateRkey</c> overload throws <see cref="ArgumentException"/> for an empty id.
        /// </summary>
        [TestMethod]
        public void GenerateRkey_DirectMethod_WithEmptyId_ThrowsException( ) {
            // Act & Assert
            _ = Assert.ThrowsExactly<ArgumentException>( ( ) => RecordKeyGenerator.GenerateRkey( "", false ) );
        }

        /// <summary>The direct overload rejects ids with no ASCII letters or digits.</summary>
        /// <param name="externalId">The unusable provider identifier.</param>
        [TestMethod]
        [DataRow( "!!!" )]
        [DataRow( "---" )]
        [DataRow( "é音１２" )]
        public void GenerateRkey_DirectMethod_WithUnusableId_ThrowsException( string externalId ) {
            _ = Assert.ThrowsExactly<ArgumentException>( ( ) => RecordKeyGenerator.GenerateRkey( externalId, false ) );
        }

        /// <summary>
        /// <c>GenerateCardId</c> is deterministic: the same rkey yields the same card id.
        /// </summary>
        [TestMethod]
        public void GenerateCardId_WithSameRkey_ReturnsSameId( ) {
            // Arrange
            string rkey = "track:USRC12345678";

            // Act
            string id1 = RecordKeyGenerator.GenerateCardId( rkey );
            string id2 = RecordKeyGenerator.GenerateCardId( rkey );

            // Assert
            Assert.AreEqual( id1, id2, "Card IDs should be deterministic" );
        }

        /// <summary>Different rkeys yield different card ids.</summary>
        [TestMethod]
        public void GenerateCardId_WithDifferentRkeys_ReturnsDifferentIds( ) {
            // Act
            string id1 = RecordKeyGenerator.GenerateCardId( "track:USRC12345678" );
            string id2 = RecordKeyGenerator.GenerateCardId( "track:USRC87654321" );

            // Assert
            Assert.AreNotEqual( id1, id2, "Different rkeys should generate different card IDs" );
        }

        /// <summary>
        /// A generated card id is URL-safe: at most 32 characters, lowercase, and limited to letters,
        /// digits, and hyphen.
        /// </summary>
        [TestMethod]
        public void GenerateCardId_ReturnsUrlSafeString( ) {
            // Arrange
            string rkey = "track:USRC12345678";

            // Act
            string cardId = RecordKeyGenerator.GenerateCardId( rkey );

            // Assert
            Assert.IsLessThanOrEqualTo( 32, cardId.Length, "Card ID should not exceed 32 characters" );
            Assert.IsTrue( cardId.All( c => char.IsLetterOrDigit( c ) || c == '-' ), "Card ID should be URL-safe" );
            Assert.IsTrue( cardId.All( c => !char.IsUpper( c ) ), "Card ID should be lowercase" );
        }

        /// <summary><c>GenerateCardId</c> throws <see cref="ArgumentException"/> for an empty rkey.</summary>
        [TestMethod]
        public void GenerateCardId_WithEmptyRkey_ThrowsException( ) {
            // Act & Assert
            _ = Assert.ThrowsExactly<ArgumentException>( ( ) => RecordKeyGenerator.GenerateCardId( "" ) );
        }

        /// <summary>
        /// <c>GenerateCardId</c> throws <see cref="ArgumentException"/> for an invalid (negative) max length.
        /// </summary>
        [TestMethod]
        public void GenerateCardId_WithInvalidMaxLength_ThrowsException( ) {
            // Act & Assert
            _ = Assert.ThrowsExactly<ArgumentException>( ( ) => RecordKeyGenerator.GenerateCardId( "track:test", -1 ) );
        }

        /// <summary>
        /// Two results with the same metadata (no external id) produce the same metadata-hash rkey,
        /// regardless of which provider supplied them.
        /// </summary>
        [TestMethod]
        public void GenerateRkey_WithSameMetadata_ReturnsSameRkey( ) {
            // Arrange
            MediaLinkResult result1 = new( );
            result1.Results.Add( SupportedProviders.Spotify, new MusicLookupResult {
                ExternalId = "",
                IsAlbum = false,
                Artist = "Test Artist",
                Title = "Test Track",
                URL = "https://open.spotify.com/track/test1"
            } );

            MediaLinkResult result2 = new( );
            result2.Results.Add( SupportedProviders.AppleMusic, new MusicLookupResult {
                ExternalId = "",
                IsAlbum = false,
                Artist = "Test Artist",
                Title = "Test Track",
                URL = "https://music.apple.com/track/test2"
            } );

            // Act
            string rkey1 = RecordKeyGenerator.GenerateRkey( result1 );
            string rkey2 = RecordKeyGenerator.GenerateRkey( result2 );

            // Assert
            Assert.AreEqual( rkey1, rkey2, "Same metadata should generate same rkey" );
        }

        /// <summary>
        /// A result with no external id and both title and artist empty throws
        /// <see cref="ArgumentException"/> whose message names the empty title and artist.
        /// </summary>
        [TestMethod]
        public void GenerateRkey_WithEmptyTitleAndArtist_ThrowsException( ) {
            // Arrange
            MediaLinkResult result = new( );
            result.Results.Add( SupportedProviders.Spotify, new MusicLookupResult {
                ExternalId = "",
                IsAlbum = false,
                Artist = "",
                Title = "",
                URL = "https://open.spotify.com/track/test"
            } );

            // Act & Assert
            ArgumentException ex = Assert.ThrowsExactly<ArgumentException>( ( ) => RecordKeyGenerator.GenerateRkey( result ) );
            Assert.Contains( "both Title and Artist are empty", ex.Message, "Exception message should contain expected text" );
        }

        /// <summary>Exhausting all providers without a usable id or metadata preserves the metadata error.</summary>
        [TestMethod]
        public void GenerateRkey_WithNoUsableProvider_ThrowsMetadataException( ) {
            MediaLinkResult result = new( );
            result.Results.Add( SupportedProviders.Spotify, new MusicLookupResult { ExternalId = "!!!" } );
            result.Results.Add( SupportedProviders.Tidal, new MusicLookupResult { Title = " ", Artist = " " } );

            ArgumentException ex = Assert.ThrowsExactly<ArgumentException>( ( ) => RecordKeyGenerator.GenerateRkey( result ) );

            Assert.AreEqual( "Cannot generate metadata-based rkey: both Title and Artist are empty", ex.Message );
        }

        /// <summary>
        /// Metadata normalization makes case and surrounding whitespace irrelevant: differently cased
        /// and padded title/artist values produce the same metadata-hash rkey.
        /// </summary>
        [TestMethod]
        public void GenerateRkey_WithNormalizedMetadata_ReturnsSameRkey( ) {
            // Arrange - Different case and whitespace but same content
            MediaLinkResult result1 = new( );
            result1.Results.Add( SupportedProviders.Spotify, new MusicLookupResult {
                ExternalId = "",
                IsAlbum = false,
                Artist = "Test Artist",
                Title = "Test Track",
                URL = "https://open.spotify.com/track/test1"
            } );

            MediaLinkResult result2 = new( );
            result2.Results.Add( SupportedProviders.AppleMusic, new MusicLookupResult {
                ExternalId = "",
                IsAlbum = false,
                Artist = "  TEST ARTIST  ",
                Title = "  test track  ",
                URL = "https://music.apple.com/track/test2"
            } );

            // Act
            string rkey1 = RecordKeyGenerator.GenerateRkey( result1 );
            string rkey2 = RecordKeyGenerator.GenerateRkey( result2 );

            // Assert
            Assert.AreEqual( rkey1, rkey2, "Metadata normalization should make case and whitespace irrelevant" );
        }

        /// <summary>
        /// <c>GenerateCardId</c> with a generous max length still returns a non-empty card id.
        /// </summary>
        [TestMethod]
        public void GenerateCardId_IncludesPadding( ) {
            // Arrange
            string rkey = "track:USRC12345678";

            // Act
            string cardId = RecordKeyGenerator.GenerateCardId( rkey, maxLength: 100 ); // Use longer length to see padding

            // Assert
            Assert.IsFalse( string.IsNullOrEmpty( cardId ) );
        }
    }
}
