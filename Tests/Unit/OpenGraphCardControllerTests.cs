using BridgeBeats.Contracts.DTOs;
using BridgeBeats.Contracts.Enums;
using BridgeBeats.Contracts.Interfaces;
using BridgeBeats.Core.Domain.Services.Cards;
using BridgeBeats.Core.Infrastructure.Storage;
using BridgeBeats.Web.Controllers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Moq;

namespace BridgeBeats.Tests.Unit;

/// <summary>Tests recovery of shared card and embed links whose original record keys are historical.</summary>
[TestClass]
public sealed class OpenGraphCardControllerTests {
    private const string Domain = "bridgebeats.link";
    private const string RecordPrefix = "at://did:plc:test/link.bridgebeats.lookup/track:";

    /// <summary>Successive card requests retain the historical URI with a single repository lookup.</summary>
    /// <param name="externalId">The historical track id in the stored record key.</param>
    /// <param name="title">The stored title, which may be blank.</param>
    /// <returns>A task that completes after checking the card view and in-memory entry.</returns>
    [TestMethod]
    [DataRow( "---", "" )]
    [DataRow( "---", "Legacy Track" )]
    [DataRow( "usRc12345678", "Track" )]
    public async Task Card_HistoricalRecord_ReusesOriginalUriOnSecondRequest( string externalId, string title ) {
        string cardId = RecordKeyGenerator.GenerateCardId( $"track:{externalId}" );
        string recordUri = RecordPrefix + externalId;
        MediaLinkResult result = new( );
        result.Results[SupportedProviders.Spotify] = new MusicLookupResult { ExternalId = externalId, Title = title };
        OpenGraphCardService cards = new( Domain, 1, 500, 10 );
        Mock<IMediaLinkCacheRepository> cache = new( MockBehavior.Strict );
        _ = cache.Setup( repository => repository.TryGetCachedResultByCardIdAsync( cardId ) )
            .ReturnsAsync( (result, recordUri, false) );

        for (int request = 0; request < 2; request++) {
            using OpenGraphCardController controller = new( cards, Mock.Of<IQrCodeService>( ), cache.Object );
            ViewResult view = Assert.IsInstanceOfType<ViewResult>( await controller.Card( cardId ) );

            Assert.AreSame( result, view.Model );
            Assert.AreEqual( recordUri, view.ViewData["ATProtoUri"] );
        }

        Assert.AreSame( result, cards.GetResult( cardId ) );
        Assert.AreEqual( recordUri, cards.GetRecordUri( cardId ) );
        cache.Verify( repository => repository.TryGetCachedResultByCardIdAsync( cardId ), Times.Once( ) );
        cache.VerifyNoOtherCalls( );
    }

    /// <summary>Both embed variants retain the historical URI and card link across requests after one recovery.</summary>
    /// <param name="useQrCode">Whether to request the QR variant.</param>
    /// <param name="externalId">The historical track id, including its original casing.</param>
    /// <returns>A task that completes after checking the embed model and cache calls.</returns>
    [TestMethod]
    [DataRow( false, "---" )]
    [DataRow( true, "---" )]
    [DataRow( false, "usRc12345678" )]
    [DataRow( true, "usRc12345678" )]
    public async Task Embed_HistoricalRecord_ReusesOriginalUriOnSecondRequest( bool useQrCode, string externalId ) {
        const string QrDataUri = "data:image/png;base64,AAAA";
        string recordUri = RecordPrefix + externalId;
        string cardId = RecordKeyGenerator.GenerateCardId( $"track:{externalId}" );
        string cardUrl = $"https://{Domain}/card/{cardId}";
        MediaLinkResult result = new( );
        result.Results[SupportedProviders.Spotify] = new MusicLookupResult { ExternalId = externalId };
        OpenGraphCardService cards = new( Domain, 1, 500, 10 );
        Mock<IMediaLinkCacheRepository> cache = new( MockBehavior.Strict );
        _ = cache.Setup( repository => repository.TryGetCachedResultByCardIdAsync( cardId ) )
            .ReturnsAsync( (result, recordUri, true) );
        Mock<IQrCodeService> qrCode = new( MockBehavior.Strict );
        _ = qrCode.Setup( service => service.GenerateQrCodeDataUri( cardUrl, It.IsAny<int>( ) ) ).Returns( QrDataUri );

        for (int request = 0; request < 2; request++) {
            using OpenGraphCardController controller = new( cards, qrCode.Object, cache.Object );
            IActionResult response = useQrCode ? await controller.EmbedQr( cardId ) : await controller.Embed( cardId );

            ViewResult view = Assert.IsInstanceOfType<ViewResult>( response );
            Assert.AreEqual( "Embed", view.ViewName );
            RouteValueDictionary model = new( view.Model );
            Assert.AreSame( result, model["Result"] );
            Assert.AreEqual( cardUrl, model["CardUrl"] );
            Assert.AreEqual( recordUri, model["ATProtoUri"] );
            Assert.AreEqual( useQrCode ? QrDataUri : null, model["QrCodeDataUri"] );
        }

        Assert.AreSame( result, cards.GetResult( cardId ) );
        Assert.AreEqual( recordUri, cards.GetRecordUri( cardId ) );
        qrCode.Verify( service => service.GenerateQrCodeDataUri( cardUrl, It.IsAny<int>( ) ),
            useQrCode ? Times.Exactly( 2 ) : Times.Never( ) );
        cache.Verify( repository => repository.TryGetCachedResultByCardIdAsync( cardId ), Times.Once( ) );
        cache.VerifyNoOtherCalls( );
    }

    /// <summary>A card already in memory resolves its URI through the provider id without recovering the card again.</summary>
    /// <returns>A task that completes after checking the URI lookup.</returns>
    [TestMethod]
    public async Task Card_InMemory_ResolvesUriByExternalId( ) {
        const string Isrc = "USRC12345678";
        const string RecordUri = RecordPrefix + Isrc;
        MediaLinkResult result = new( );
        result.Results[SupportedProviders.Spotify] = new MusicLookupResult { ExternalId = Isrc };
        OpenGraphCardService cards = new( Domain, 1, 500, 10 );
        string cardId = cards.StoreResult( result ).Split( '/' ).Last( );
        Mock<IMediaLinkCacheRepository> cache = new( MockBehavior.Strict );
        _ = cache.Setup( repository => repository.TryGetCachedResultByISRCAsync( Isrc ) )
            .ReturnsAsync( (result, RecordUri, false) );
        using OpenGraphCardController controller = new( cards, Mock.Of<IQrCodeService>( ), cache.Object );

        ViewResult view = Assert.IsInstanceOfType<ViewResult>( await controller.Card( cardId ) );

        Assert.AreSame( result, view.Model );
        Assert.AreEqual( RecordUri, view.ViewData["ATProtoUri"] );
        cache.Verify( repository => repository.TryGetCachedResultByISRCAsync( Isrc ), Times.Once( ) );
        cache.VerifyNoOtherCalls( );
    }
}
