using System.Collections.Concurrent;
using BridgeBeats.Contracts.DTOs;
using BridgeBeats.Contracts.Interfaces;
using BridgeBeats.Core.Infrastructure.Storage;

namespace BridgeBeats.Core.Domain.Services.Cards {

    /// <summary>
    /// In-memory store of resolved <see cref="MediaLinkResult"/>s addressable by a generated or historical card
    /// id, used to back share/social-preview (OpenGraph) pages. Stored cards expire after a
    /// configured lifetime; expired entries are swept lazily during store operations rather than on
    /// a timer.
    /// </summary>
    /// <param name="domain">
    /// The public domain used to build card URLs. When null/empty the service is disabled
    /// (see <see cref="IsEnabled"/>).
    /// </param>
    /// <param name="expirationHours">How long, in hours, a stored card remains retrievable. Must be greater than zero.</param>
    /// <param name="cleanupInterval">
    /// How many store operations elapse between lazy expiry sweeps. Must be greater than zero.
    /// </param>
    /// <param name="maxEntries">
    /// The maximum number of entries retained in the store before nearest-expiry eviction begins. Must be greater than zero.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="expirationHours"/>, <paramref name="cleanupInterval"/>, or <paramref name="maxEntries"/> is not greater than zero.
    /// </exception>
    public class OpenGraphCardService( string domain, int expirationHours, int cleanupInterval, int maxEntries ) : IOpenGraphCardService {

        /// <summary>Gets a value indicating whether card generation is enabled, that is, whether a public domain is configured.</summary>
        public bool IsEnabled => string.IsNullOrWhiteSpace( domain ) == false;

        /// <summary>Gets the public domain used to build card URLs.</summary>
        public string Domain => domain;

        /// <summary>Maps a normalized card id to its result, expiry and optional historical ATProto URI.</summary>
        private readonly ConcurrentDictionary<string, (MediaLinkResult Result, DateTime Expiry, string? RecordUri)> _store = new( );
        /// <summary>The lifetime applied to each stored card, derived from the configured expiration hours.</summary>
        private readonly TimeSpan _expirationTime = expirationHours > 0
            ? TimeSpan.FromHours( expirationHours )
            : throw new ArgumentOutOfRangeException( nameof( expirationHours ), expirationHours, "Expiration hours must be greater than zero." );
        /// <summary>Running count of store operations, used to decide when to run a lazy expiry sweep.</summary>
        private int _operationCounter;
        /// <summary>The number of store operations between lazy expiry sweeps.</summary>
        private readonly int _cleanupInterval = cleanupInterval > 0
            ? cleanupInterval
            : throw new ArgumentOutOfRangeException( nameof( cleanupInterval ), cleanupInterval, "Cleanup interval must be greater than zero." );
        /// <summary>The maximum number of entries retained before nearest-expiry eviction kicks in.</summary>
        private readonly int _maxEntries = maxEntries > 0
            ? maxEntries
            : throw new ArgumentOutOfRangeException( nameof( maxEntries ), maxEntries, "Max entries must be greater than zero." );
        /// <summary>
        /// Guards the at-capacity evict-then-add critical section. The cap is soft: a concurrent
        /// distinct-id writer that passes the outer count check before eviction completes can cause the
        /// count to transiently exceed <c>maxEntries</c> by up to (concurrent writers − 1). The store
        /// is self-correcting — subsequent writes and lazy sweeps reclaim the overshoot — and cannot
        /// grow without bound.
        /// </summary>
        private readonly Lock _evictionLock = new();

        /// <summary>Returns the number of entries currently in the store. Exposed for testability.</summary>
        internal int Count => _store.Count;

        /// <summary>
        /// Stores a resolved result under a deterministically generated card id and returns the
        /// public card URL. A live entry retains its original expiry and any recovered record URI.
        /// Triggers a lazy expiry sweep.
        /// </summary>
        /// <param name="result">The resolved multi-provider result to store.</param>
        /// <returns>The public <c>https://{domain}/card/{id}</c> URL for the stored card.</returns>
        public string StoreResult( MediaLinkResult result ) {
            string rkey = RecordKeyGenerator.GenerateRkey( result );
            return StoreResult( result, RecordKeyGenerator.GenerateCardId( rkey ) );
        }

        /// <inheritdoc/>
        public string StoreResult( MediaLinkResult result, string cardId, string? recordUri = null ) {
            ArgumentNullException.ThrowIfNull( result );
            ArgumentException.ThrowIfNullOrWhiteSpace( cardId );
            cardId = NormalizeCardId( cardId );
            CleanExpiredEntries( );

            // When at capacity and this id is new, evict the nearest-expiry entry under a lock so the store stays bounded.
            if (_store.Count >= _maxEntries && !_store.ContainsKey( cardId )) {
                lock (_evictionLock) {
                    while (_store.Count >= _maxEntries && !_store.ContainsKey( cardId )) {
                        string? evictKey = _store.MinBy( kv => kv.Value.Expiry ).Key;
                        if (evictKey is null) {
                            break;
                        }
                        _ = _store.TryRemove( evictKey, out _ );
                    }
                }
            }

            // An expired entry cannot supply the URI for a new card.
            _ = _store.AddOrUpdate(
                cardId,
                (result, DateTime.UtcNow.Add( _expirationTime ), recordUri),
                ( _, existing ) => existing.Expiry > DateTime.UtcNow
                    ? (result, existing.Expiry, recordUri ?? existing.RecordUri)
                    : (result, DateTime.UtcNow.Add( _expirationTime ), recordUri)
            );

            // Generate the OpenGraph card URL
            return $"https://{domain.TrimEnd( '/' )}/card/{cardId}";
        }

        /// <inheritdoc/>
        public MediaLinkResult? GetResult( string id ) => GetEntry( id )?.Result;

        /// <inheritdoc/>
        public string? GetRecordUri( string id ) => GetEntry( id )?.RecordUri;

        /// <summary>Matches the persistent card lookup's normalization without changing the record URI.</summary>
        /// <param name="cardId">A nonblank card id.</param>
        /// <returns>The trimmed, lowercase id.</returns>
        private static string NormalizeCardId( string cardId ) => cardId.Trim( ).ToLowerInvariant( );

        /// <summary>Looks up a live card and removes an expired entry only if it has not been replaced.</summary>
        /// <param name="id">The requested card id.</param>
        /// <returns>The live entry, or <see langword="null"/> for a blank, unknown or expired id.</returns>
        private (MediaLinkResult Result, DateTime Expiry, string? RecordUri)? GetEntry( string id ) {
            if (string.IsNullOrWhiteSpace( id )) { return null; }

            id = NormalizeCardId( id );
            if (!_store.TryGetValue( id, out (MediaLinkResult Result, DateTime Expiry, string? RecordUri) entry )) { return null; }
            if (entry.Expiry > DateTime.UtcNow) { return entry; }

            _ = _store.TryRemove( new( id, entry ) );
            return null;
        }

        /// <summary>
        /// Lazily sweeps expired entries from the store. Increments the operation counter and, only
        /// on every <see cref="_cleanupInterval"/>-th call, removes all entries whose expiry has
        /// passed. This amortizes cleanup across store operations instead of using a timer.
        /// </summary>
        private void CleanExpiredEntries( ) {
            // Clean every Nth operation for predictable memory management
            if (Interlocked.Increment( ref _operationCounter ) % _cleanupInterval == 0) {
                DateTime now = DateTime.UtcNow;
                List<string> expiredKeys = [.. _store
                    .Where( kv => kv.Value.Expiry <= now )
                    .Select( kv => kv.Key )];

                foreach (string? key in expiredKeys) {
                    _ = _store.TryRemove( key, out _ );
                }
            }
        }
    }
}
