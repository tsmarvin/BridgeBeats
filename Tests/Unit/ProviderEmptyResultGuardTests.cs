using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BridgeBeats.Contracts.DTOs;
using BridgeBeats.Contracts.Enums;
using BridgeBeats.Contracts.Interfaces;
using BridgeBeats.Core.Domain.Providers.AppleMusic;
using BridgeBeats.Core.Domain.Providers.Spotify;
using BridgeBeats.Core.Domain.Providers.Tidal;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace BridgeBeats.Tests.Unit;

/// <summary>
/// Exercises the provider parsers through offline HTTP responses. A catalog id or URL alone
/// cannot identify a result for storage. A usable external id, title, or artist is sufficient.
/// </summary>
[TestClass]
public sealed class ProviderEmptyResultGuardTests {
    private const string TokenResponse = """{"access_token":"token","expires_in":3600,"token_type":"Bearer"}""";

    /// <summary>Empty Tidal resources are misses and trigger no album lookup or genre cache write.</summary>
    /// <param name="isAlbum">Whether to request an album.</param>
    /// <param name="attributes">The resource's attributes as JSON.</param>
    /// <returns>A task that completes after the lookup and side effects have been checked.</returns>
    [TestMethod]
    [DataRow( false, "null" )]
    [DataRow( false, "{}" )]
    [DataRow( false, """{"title":"  ","isrc":" ","externalLinks":[{"href":"https://tidal.com/track/12345"}]}""" )]
    [DataRow( false, """{"isrc":"---"}""" )]
    [DataRow( true, """{"title":" ","barcodeId":" "}""" )]
    [DataRow( true, """{"barcodeId":"é音１２"}""" )]
    public async Task TidalLookup_EmptyResource_ReturnsNullWithoutEnrichment( bool isAlbum, string attributes ) {
        string type = isAlbum ? "albums" : "tracks";
        string body = $$$"""
            {
              "data": {
                "type": "{{{type}}}",
                "id": "12345",
                "attributes": {{{attributes}}},
                "relationships": {
                  "genres": {"data":[{"id":"1","type":"genres"}]}
                }
              },
              "included": [
                {"id":"67890","type":"albums"},
                {"id":"1","type":"genres","attributes":{"genreName":"Dance"}}
              ]
            }
            """;
        Mock<IHttpClientFactory> factory = CreateFactory( "tidal-api", body );
        Mock<IGenreCacheService> genreCache = new( );
        TidalLookupService service = CreateTidalService( factory.Object, genreCache.Object );

        MusicLookupResult? result = await service.GetInfoByIDAsync( "12345", isAlbum );

        Assert.IsNull( result );
        factory.Verify( item => item.CreateClient( "tidal-api" ), Times.Once( ) );
        genreCache.VerifyNoOtherCalls( );
    }

    /// <summary>Unresolved artist ids cannot identify a blank Tidal track or trigger enrichment.</summary>
    /// <returns>A task that completes after the lookup and side effects have been checked.</returns>
    [TestMethod]
    public async Task TidalTrackLookup_UnresolvedArtists_ReturnsNullWithoutEnrichment( ) {
        const string Body = """
            {
              "data": {
                "type": "tracks",
                "id": "12345",
                "attributes": {"title":" ","isrc":""},
                "relationships": {
                  "artists": {"data":[{"id":"missing","type":"artists"},{"id":"blank","type":"artists"}]},
                  "genres": {"data":[{"id":"1","type":"genres"}]}
                }
              },
              "included": [
                {"id":"blank","type":"artists","attributes":{"name":" "}},
                {"id":"other","type":"artists","attributes":{"name":"Unrelated Artist"}},
                {"id":"67890","type":"albums"},
                {"id":"1","type":"genres","attributes":{"genreName":"Dance"}}
              ]
            }
            """;
        Mock<IHttpClientFactory> factory = CreateFactory( "tidal-api", Body );
        Mock<IGenreCacheService> genreCache = new( );
        TidalLookupService service = CreateTidalService( factory.Object, genreCache.Object );

        MusicLookupResult? result = await service.GetInfoByIDAsync( "12345", false );

        Assert.IsNull( result );
        factory.Verify( item => item.CreateClient( "tidal-api" ), Times.Once( ) );
        genreCache.VerifyNoOtherCalls( );
    }

    /// <summary>Tidal keeps resolved artists in relationship order even when track attributes are absent.</summary>
    /// <returns>A task that completes after the artist has been resolved and checked.</returns>
    [TestMethod]
    public async Task TidalTrackLookup_OnlyRelatedArtists_JoinsResolvedNamesInOrder( ) {
        const string Body = """
            {
              "data": {
                "type": "tracks",
                "id": "12345",
                "relationships": {
                  "artists": {"data":[
                    {"id":"2","type":"artists"},
                    {"id":"missing","type":"artists"},
                    {"id":"1","type":"artists"}
                  ]}
                }
              },
              "included": [
                {"id":"1","type":"artists","attributes":{"name":"Guest"}},
                {"id":"2","type":"artists","attributes":{"name":"Lead"}}
              ]
            }
            """;
        Mock<IHttpClientFactory> factory = CreateFactory( "tidal-api", Body );
        TidalLookupService service = CreateTidalService( factory.Object, Mock.Of<IGenreCacheService>( ) );

        MusicLookupResult? result = await service.GetInfoByIDAsync( "12345", false );

        Assert.IsNotNull( result );
        Assert.AreEqual( "Lead & Guest", result.Artist );
    }

    /// <summary>Tidal accepts a title or a kind-specific external id without an artist.</summary>
    /// <param name="isAlbum">Whether the response describes an album.</param>
    /// <param name="attributes">The resource's single identifying attribute as JSON.</param>
    /// <param name="title">The expected title.</param>
    /// <param name="externalId">The expected ISRC or UPC.</param>
    /// <returns>A task that completes after checking the mapped fields.</returns>
    [TestMethod]
    [DataRow( false, """{"title":"Track"}""", "Track", "" )]
    [DataRow( false, """{"isrc":"USAAA0000001"}""", "", "USAAA0000001" )]
    [DataRow( true, """{"barcodeId":"123456789012"}""", "", "123456789012" )]
    public async Task TidalLookup_OneIdentifyingAttribute_ReturnsResult(
        bool isAlbum, string attributes, string title, string externalId
    ) {
        string body = $$"""{"data":{"id":"12345","attributes":{{attributes}}},"included":[]}""";
        Mock<IHttpClientFactory> factory = CreateFactory( "tidal-api", body );
        TidalLookupService service = CreateTidalService( factory.Object, Mock.Of<IGenreCacheService>( ) );

        MusicLookupResult? result = await service.GetInfoByIDAsync( "12345", isAlbum );

        Assert.IsNotNull( result );
        Assert.AreEqual( title, result.Title );
        Assert.AreEqual( externalId, result.ExternalId );
    }

    /// <summary>Apple Music songs and albums with blank metadata need a usable external id.</summary>
    /// <param name="isAlbum">Whether to parse the response as an album.</param>
    /// <param name="externalId">An ISRC or UPC without any ASCII letters or digits.</param>
    /// <returns>A task that completes after the lookup and cache checks.</returns>
    [TestMethod]
    [DataRow( false, " " )]
    [DataRow( true, " " )]
    [DataRow( false, "---" )]
    [DataRow( true, "é音１２" )]
    public async Task AppleMusicLookup_BlankFields_ReturnsNull( bool isAlbum, string externalId ) {
        string body = $$$"""
            {"data":[{"id":"12345","attributes":{
              "name":" ", "artistName":"  ", "isrc":"{{{externalId}}}", "upc":"{{{externalId}}}", "url":"https://music.apple.com/us/12345"
            }}]}
            """;
        Mock<IGenreCacheService> genreCache = new( );
        AppleMusicLookupService service = CreateAppleMusicService( body, genreCache.Object );

        MusicLookupResult? result = await service.GetInfoByIDAsync( "12345", isAlbum );

        Assert.IsNull( result );
        genreCache.VerifyNoOtherCalls( );
    }

    /// <summary>Any single identifying field is enough to retain an Apple Music song or album.</summary>
    /// <param name="isAlbum">Whether to parse the response as an album.</param>
    /// <param name="attributes">The item's single identifying attribute as JSON.</param>
    /// <param name="title">The expected title.</param>
    /// <param name="artist">The expected artist.</param>
    /// <param name="externalId">The expected ISRC or UPC.</param>
    /// <returns>A task that completes after checking the mapped fields.</returns>
    [TestMethod]
    [DataRow( false, """{"name":"Track"}""", "Track", "", "" )]
    [DataRow( true, """{"name":"Album"}""", "Album", "", "" )]
    [DataRow( false, """{"artistName":"Artist"}""", "", "Artist", "" )]
    [DataRow( true, """{"artistName":"Artist"}""", "", "Artist", "" )]
    [DataRow( false, """{"isrc":"USAAA0000001"}""", "", "", "USAAA0000001" )]
    [DataRow( true, """{"upc":"123456789012"}""", "", "", "123456789012" )]
    public async Task AppleMusicLookup_OneIdentifyingAttribute_ReturnsResult(
        bool isAlbum, string attributes, string title, string artist, string externalId
    ) {
        string body = $$"""{"data":[{"id":"12345","attributes":{{attributes}}}]}""";
        AppleMusicLookupService service = CreateAppleMusicService( body, Mock.Of<IGenreCacheService>( ) );

        MusicLookupResult? result = await service.GetInfoByIDAsync( "12345", isAlbum );

        Assert.IsNotNull( result );
        Assert.AreEqual( title, result.Title );
        Assert.AreEqual( artist, result.Artist );
        Assert.AreEqual( externalId, result.ExternalId );
    }

    /// <summary>Spotify tracks and albums with blank metadata need a usable external id.</summary>
    /// <param name="isAlbum">Whether to parse the response as an album.</param>
    /// <param name="externalId">An ISRC or UPC without any ASCII letters or digits.</param>
    /// <returns>A task that completes after the lookup has been checked.</returns>
    [TestMethod]
    [DataRow( false, " " )]
    [DataRow( true, " " )]
    [DataRow( false, "---" )]
    [DataRow( true, "é音１２" )]
    public async Task SpotifyLookup_BlankFields_ReturnsNull( bool isAlbum, string externalId ) {
        string body = $$$"""
            {"id":"empty","name":" ","artists":[{"id":"artist","name":" "}],"external_ids":{"isrc":"{{{externalId}}}","upc":"{{{externalId}}}"}}
            """;
        Mock<IGenreCacheService> genreCache = new( );
        SpotifyLookupService service = CreateSpotifyService( CreateFactory( "spotify-api", body ).Object, genreCache.Object );

        Assert.IsNull( await service.GetInfoByIDAsync( "empty", isAlbum ) );
        VerifyEmptyTrackNotCached( genreCache );
    }

    /// <summary>A Spotify track or album can be identified by any single field.</summary>
    /// <param name="isAlbum">Whether to parse the response as an album.</param>
    /// <param name="body">The Spotify response with one identifying field.</param>
    /// <param name="title">The expected title.</param>
    /// <param name="artist">The expected artist.</param>
    /// <param name="externalId">The expected ISRC or UPC.</param>
    /// <returns>A task that completes after checking the mapped fields.</returns>
    [TestMethod]
    [DataRow( false, """{"name":"Track"}""", "Track", "", "" )]
    [DataRow( false, """{"id":"valid","name":"Track","artists":null,"external_ids":{"isrc":"---"}}""", "Track", "", "---" )]
    [DataRow( true, """{"name":"Album"}""", "Album", "", "" )]
    [DataRow( false, """{"artists":[{"name":"Artist"}]}""", "", "Artist", "" )]
    [DataRow( true, """{"artists":[{"name":"Artist"}]}""", "", "Artist", "" )]
    [DataRow( false, """{"external_ids":{"isrc":"USAAA0000001"}}""", "", "", "USAAA0000001" )]
    [DataRow( true, """{"external_ids":{"upc":"123456789012"}}""", "", "", "123456789012" )]
    public async Task SpotifyLookup_OneIdentifyingField_ReturnsResult(
        bool isAlbum, string body, string title, string artist, string externalId
    ) {
        Mock<IHttpClientFactory> factory = CreateFactory( "spotify-api", body );
        SpotifyLookupService service = CreateSpotifyService( factory.Object, Mock.Of<IGenreCacheService>( ) );

        MusicLookupResult? result = await service.GetInfoByIDAsync( "item", isAlbum );

        Assert.IsNotNull( result );
        Assert.AreEqual( title, result.Title );
        Assert.AreEqual( artist, result.Artist );
        Assert.AreEqual( externalId, result.ExternalId );
    }

    /// <summary>Spotify bulk responses preserve the positions of empty, valid, and missing items.</summary>
    /// <param name="isAlbum">Whether to request albums instead of tracks.</param>
    /// <returns>A task that completes after all three requested ids have been checked.</returns>
    [TestMethod]
    [DataRow( false )]
    [DataRow( true )]
    public async Task SpotifyBulkLookup_EmptyItem_ReturnsNullForItsId( bool isAlbum ) {
        const string Items = """
            [
              {"id":"empty","name":" ","artists":[{"id":"artist","name":" "}]},
              {"id":"valid","artists":[{"id":"artist","name":"Test Artist"}]},
              null
            ]
            """;
        string collection = isAlbum ? "albums" : "tracks";
        Mock<IHttpClientFactory> factory = CreateFactory( "spotify-api", $$"""{"{{collection}}":{{Items}}}""" );
        Mock<IGenreCacheService> genreCache = new( );
        SpotifyLookupService service = CreateSpotifyService( factory.Object, genreCache.Object );
        string[] ids = ["empty", "valid", "missing"];

        Dictionary<string, MusicLookupResult?> results = isAlbum
            ? await service.GetAlbumsByIdsAsync( ids )
            : await service.GetTracksByIdsAsync( ids );

        Assert.IsNull( results["empty"] );
        Assert.AreEqual( "Test Artist", results["valid"]?.Artist );
        Assert.IsNull( results["missing"] );
        VerifyEmptyTrackNotCached( genreCache );
        genreCache.Verify( cache => cache.SetTrackArtistMappingAsync(
            SupportedProviders.Spotify, "valid", It.IsAny<IEnumerable<string>>( ), It.IsAny<CancellationToken>( ) ),
            isAlbum ? Times.Never( ) : Times.Once( ) );
    }

    /// <summary>A matching track in an album list cannot turn an empty full response into a hit.</summary>
    /// <returns>A task that completes after the artist, album, and track lookups.</returns>
    [TestMethod]
    public async Task SpotifyTitleSearch_EmptyFullTrack_ReturnsNull( ) {
        string[] responses = [
            """{"artists":{"items":[{"id":"artist","name":"Artist"}]}}""",
            """{"items":[{"id":"album","name":"Album"}]}""",
            """{"items":[{"id":"track","name":"Track"}]}""",
            """{"id":"track"}"""
        ];
        Mock<IHttpClientFactory> factory = CreateFactory( "spotify-api", responses );
        SpotifyLookupService service = CreateSpotifyService( factory.Object, Mock.Of<IGenreCacheService>( ) );

        Assert.IsNull( await service.GetInfoAsync( "Track", "Artist" ) );
        // Each API client dequeues exactly one response, including the full track at the end.
        factory.Verify( item => item.CreateClient( "spotify-api" ), Times.Exactly( responses.Length ) );
    }

    private static void VerifyEmptyTrackNotCached( Mock<IGenreCacheService> genreCache )
        => genreCache.Verify( cache => cache.SetTrackArtistMappingAsync(
            SupportedProviders.Spotify, "empty", It.IsAny<IEnumerable<string>>( ), It.IsAny<CancellationToken>( ) ),
            Times.Never( ) );

    private static TidalLookupService CreateTidalService( IHttpClientFactory factory, IGenreCacheService genreCache ) {
        TidalTokenHandler handler = new(
            new TidalCredentials( "client", "secret" ), factory, NullLogger<TidalTokenHandler>.Instance );
        return new TidalLookupService(
            handler, factory, NullLogger<TidalLookupService>.Instance, JsonSerializerOptions.Default, genreCache );
    }

    private static AppleMusicLookupService CreateAppleMusicService( string body, IGenreCacheService genreCache ) {
        using ECDsa key = ECDsa.Create( ECCurve.NamedCurves.nistP256 );
        AppleJwtHandler handler = new( "team", "key", key.ExportPkcs8PrivateKeyPem( ) );
        Mock<IHttpClientFactory> factory = CreateFactory( "musickit-api", body );
        return new AppleMusicLookupService(
            handler, factory.Object, NullLogger<AppleMusicLookupService>.Instance, JsonSerializerOptions.Default, genreCache );
    }

    private static SpotifyLookupService CreateSpotifyService( IHttpClientFactory factory, IGenreCacheService genreCache ) {
        SpotifyTokenHandler handler = new(
            new SpotifyCredentials( "client", "secret" ), factory, NullLogger<SpotifyTokenHandler>.Instance );
        return new SpotifyLookupService(
            handler, factory, NullLogger<SpotifyLookupService>.Instance, JsonSerializerOptions.Default, genreCache );
    }

    private static Mock<IHttpClientFactory> CreateFactory( string apiName, params string[] bodies ) {
        Queue<string> responses = new( bodies );
        Mock<IHttpClientFactory> factory = new( MockBehavior.Strict );
        _ = factory.Setup( item => item.CreateClient( "tidal-auth" ) ).Returns( ( ) => CreateClient( TokenResponse ) );
        _ = factory.Setup( item => item.CreateClient( "spotify-auth" ) ).Returns( ( ) => CreateClient( TokenResponse ) );
        _ = factory.Setup( item => item.CreateClient( apiName ) ).Returns( ( ) => CreateClient( responses.Dequeue( ) ) );
        return factory;
    }

    private static HttpClient CreateClient( string body ) {
        HttpResponseMessage response = new( HttpStatusCode.OK ) {
            Content = new StringContent( body, Encoding.UTF8, "application/json" )
        };
        return new HttpClient( new FakeHttpMessageHandler( response ) ) { BaseAddress = new Uri( "https://provider.test/" ) };
    }
}
