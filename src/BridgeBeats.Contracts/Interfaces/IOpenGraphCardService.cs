using BridgeBeats.Contracts.DTOs;

namespace BridgeBeats.Contracts.Interfaces;

/// <summary>
/// Produces and serves OpenGraph cards for lookup results: temporarily stores a result under a
/// card id and retrieves it later when the card is requested.
/// </summary>
/// <remarks>
/// Implemented in <c>BridgeBeats.Core</c> by <c>OpenGraphCardService</c>
/// (<c>Domain/Services/Cards/OpenGraphCardService.cs</c>). Stored results expire after a
/// configured interval and are evicted on access or during periodic cleanup.
/// <see cref="IsEnabled"/> is the feature flag and <see cref="Domain"/> the public base domain
/// used to build card links.
/// </remarks>
public interface IOpenGraphCardService {

    /// <summary>
    /// Whether the OpenGraph card feature is enabled.
    /// </summary>
    bool IsEnabled { get; }

    /// <summary>
    /// The public base domain used to build card links (for example <c>bridgebeats.link</c>).
    /// </summary>
    string Domain { get; }

    /// <summary>
    /// Stores a result for card rendering, preserving any recovered record URI on a live entry.
    /// </summary>
    /// <param name="result">The <see cref="MediaLinkResult"/> to back the card.</param>
    /// <returns>A link to the stored card, embedding the card id that <see cref="GetResult"/> reads back.</returns>
    string StoreResult( MediaLinkResult result );

    /// <summary>
    /// Restores a result under an existing card id without deriving a new id from its metadata.
    /// </summary>
    /// <param name="result">The recovered result to back the card.</param>
    /// <param name="cardId">The original id in the shared card link, trimmed and stored in lowercase.</param>
    /// <param name="recordUri">The exact ATProto URI from recovery. When omitted, a live entry retains its URI.</param>
    /// <returns>The public link to the restored card.</returns>
    /// <exception cref="ArgumentNullException">The result or card id is null.</exception>
    /// <exception cref="ArgumentException">The card id is empty or whitespace.</exception>
    string StoreResult( MediaLinkResult result, string cardId, string? recordUri = null );

    /// <summary>
    /// Retrieves a previously stored result by its card id.
    /// </summary>
    /// <param name="id">The card id, matched without regard to case or surrounding whitespace.</param>
    /// <returns>
    /// The stored <see cref="MediaLinkResult"/>, or <see langword="null"/> when no result is
    /// stored under the given id or the entry has expired.
    /// </returns>
    MediaLinkResult? GetResult( string id );

    /// <summary>Retrieves the exact ATProto record URI recovered for a card.</summary>
    /// <param name="id">The card id, matched without regard to case or surrounding whitespace.</param>
    /// <returns>The stored URI, or <see langword="null"/> for a missing or expired card or a card without a URI.</returns>
    string? GetRecordUri( string id );
}
