using System.Security.Cryptography;
using System.Text;
using BridgeBeats.Contracts.DTOs;

namespace BridgeBeats.Core.Infrastructure.Storage;

/// <summary>
/// Generates deterministic record keys (rkeys) and card identifiers for media-link records, to
/// ensure consistent mapping and prevent duplication.
/// </summary>
/// <remarks>
/// Determinism is the point: the same input always produces the same rkey, so writes are idempotent
/// and the same logical record naturally deduplicates. The first external id that survives
/// sanitization gets an <c>album:</c> or <c>track:</c> prefix. The fallback uses a SHA-256 hash
/// of the title, artist, and album/track kind, encoded as RFC 4648 base32.
/// </remarks>
public static class RecordKeyGenerator {

    /// <summary>
    /// Retains ASCII letters, digits, and hyphens from a provider's external id and uppercases
    /// the letters so case variants produce the same record key.
    /// </summary>
    /// <param name="externalId">The raw ISRC or UPC, or <see langword="null"/> when missing.</param>
    /// <param name="sanitizedId">The usable id without a prefix, or an empty string on failure.</param>
    /// <returns>
    /// <see langword="true"/> when the sanitized id contains an ASCII letter or digit and fits in
    /// the 506 characters available after the <c>track:</c> or <c>album:</c> prefix.
    /// </returns>
    public static bool TrySanitizeExternalId( string? externalId, out string sanitizedId )
        => TrySanitizeExternalIdCore( externalId, out sanitizedId, preserveCase: false );

    /// <summary>
    /// Applies the same rules as <see cref="TrySanitizeExternalId"/> while preserving ASCII
    /// letter case for lookups of historical record keys.
    /// </summary>
    /// <param name="externalId">The raw ISRC or UPC, or <see langword="null"/> when missing.</param>
    /// <param name="sanitizedId">The case-preserved id without a prefix, or an empty string on failure.</param>
    /// <returns><see langword="true"/> if the filtered id has an ASCII letter or digit and at most 506 characters.</returns>
    public static bool TrySanitizeExternalIdPreservingCase( string? externalId, out string sanitizedId )
        => TrySanitizeExternalIdCore( externalId, out sanitizedId, preserveCase: true );

    /// <summary>Filters and bounds external ids for both canonical keys and historical lookups.</summary>
    /// <param name="externalId">The raw external id.</param>
    /// <param name="sanitizedId">The filtered id, or an empty string on failure.</param>
    /// <param name="preserveCase">Whether to keep the original case of ASCII letters.</param>
    /// <returns><see langword="true"/> when the id is usable in a record key.</returns>
    private static bool TrySanitizeExternalIdCore( string? externalId, out string sanitizedId, bool preserveCase ) {
        sanitizedId = string.Empty;
        if (string.IsNullOrWhiteSpace( externalId )) { return false; }

        // Both prefixes occupy six characters of the 512-character record key.
        const int MaxSanitizedIdLength = 512 - 6;
        StringBuilder sb = new( );
        bool hasLetterOrDigit = false;
        foreach (char c in externalId) {
            if (char.IsAsciiLetterOrDigit( c )) {
                hasLetterOrDigit = true;
            } else if (c != '-') {
                continue;
            }

            if (sb.Length == MaxSanitizedIdLength) { return false; }
            _ = sb.Append( preserveCase ? c : char.ToUpperInvariant( c ) );
        }

        if (!hasLetterOrDigit) { return false; }
        sanitizedId = sb.ToString( );
        return true;
    }

    /// <summary>Checks whether a provider result can identify a media-link record.</summary>
    /// <param name="result">The mapped provider result, or <see langword="null"/> for a miss.</param>
    /// <returns><see langword="true"/> when the result has a usable external id or a nonblank title or artist.</returns>
    public static bool HasUsableIdentity( MusicLookupResult? result )
        => result is not null && (HasMetadata( result ) || TrySanitizeExternalId( result.ExternalId, out _ ));

    /// <summary>Checks whether a provider supplies enough metadata for a fallback key.</summary>
    /// <param name="result">The provider result to check.</param>
    /// <returns><see langword="true"/> when the title or artist is nonblank.</returns>
    private static bool HasMetadata( MusicLookupResult result )
        => !string.IsNullOrWhiteSpace( result.Title ) || !string.IsNullOrWhiteSpace( result.Artist );

    /// <summary>
    /// Tries the first usable external id across providers, falling back to the first provider
    /// with a nonblank title or artist when no external id is usable.
    /// </summary>
    /// <param name="result">The media-link result to inspect, or <see langword="null"/> for a miss.</param>
    /// <param name="rkey">The generated record key, or an empty string on failure.</param>
    /// <returns><see langword="true"/> when at least one provider supplies a usable identity.</returns>
    public static bool TryGenerateRkey( MediaLinkResult? result, out string rkey ) {
        rkey = string.Empty;
        if (result?.Results is not { Count: > 0 }) { return false; }

        MusicLookupResult? metadata = null;
        foreach (MusicLookupResult? providerResult in result.Results.Values) {
            if (providerResult is null) { continue; }

            string? externalKey = GenerateExternalIdRkey( providerResult.ExternalId, providerResult.IsAlbum == true );
            if (externalKey is not null) {
                rkey = externalKey;
                return true;
            }

            if (metadata is null && HasMetadata( providerResult )) {
                metadata = providerResult;
            }
        }

        if (metadata is null) { return false; }
        rkey = GenerateMetadataBasedRkey( metadata );
        return true;
    }

    /// <summary>
    /// Generates the rkey for a media-link result, preferring an external-id-based key and falling
    /// back to a metadata-based key.
    /// </summary>
    /// <param name="result">The media-link result; must contain at least one provider result.</param>
    /// <returns>
    /// An external-id-based rkey (<c>album:{id}</c> or <c>track:{id}</c>) when any result carries an
    /// external id (ISRC/UPC) that survives sanitization; otherwise a metadata-based rkey.
    /// </returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="result"/> has no results, or when no usable external id or metadata is available.</exception>
    public static string GenerateRkey( MediaLinkResult result ) {
        if (TryGenerateRkey( result, out string rkey )) { return rkey; }

        if (result?.Results is not { Count: > 0 }) {
            throw new ArgumentException( "MediaLinkResult must contain at least one result", nameof( result ) );
        }

        throw new ArgumentException( "Cannot generate metadata-based rkey: both Title and Artist are empty" );
    }

    /// <summary>
    /// Generates a metadata-based rkey of the form <c>metadata:{hash}</c> from the first provider
    /// result with a title or artist, using that result's album/track kind.
    /// </summary>
    /// <param name="firstResult">The first provider result with a nonblank title or artist.</param>
    /// <returns>
    /// An rkey <c>metadata:{hash}</c>, where the hash is the first 16 characters of the lowercase
    /// base32 encoding of the SHA-256 of the normalized <c>title|artist|kind</c> string.
    /// </returns>
    private static string GenerateMetadataBasedRkey( MusicLookupResult firstResult ) {
        // Create a stable string from normalized metadata (lowercase, trimmed)
        string metadataString = $"{firstResult.Title?.Trim().ToLowerInvariant() ?? ""}|{firstResult.Artist?.Trim().ToLowerInvariant() ?? ""}|{(firstResult.IsAlbum == true ? "album" : "track")}";

        // Compute SHA-256 hash
        byte[] hashBytes = SHA256.HashData( Encoding.UTF8.GetBytes( metadataString ) );

        // Convert to base32 and truncate to reasonable length (16 chars for metadata-based keys)
        string base32Hash = ToBase32( hashBytes )[..16].ToLowerInvariant( );

        return $"metadata:{base32Hash}";
    }

    /// <summary>
    /// Generates an external-id-based rkey of the form <c>album:{id}</c> or <c>track:{id}</c>.
    /// </summary>
    /// <param name="externalId">The provider UPC or ISRC. ASCII letters are uppercased, digits and hyphens retained, and other characters removed.</param>
    /// <param name="isAlbum">When <see langword="true"/>, the key uses the <c>album</c> prefix (UPC); otherwise <c>track</c> (ISRC).</param>
    /// <returns>The rkey <c>{album|track}:{sanitizedId}</c>.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="externalId"/> is null, contains no ASCII letter or digit, or exceeds 506 characters after sanitization.</exception>
    public static string GenerateRkey( string externalId, bool isAlbum ) {
        if (string.IsNullOrWhiteSpace( externalId )) {
            throw new ArgumentException( "ExternalId cannot be null or empty", nameof( externalId ) );
        }

        return GenerateExternalIdRkey( externalId, isAlbum )
            ?? throw new ArgumentException( "ExternalId must contain valid characters after sanitization", nameof( externalId ) );
    }

    /// <summary>Builds an rkey when the external id survives sanitization.</summary>
    /// <param name="externalId">The raw ISRC or UPC.</param>
    /// <param name="isAlbum">Whether to use the album prefix.</param>
    /// <returns>The prefixed id, or <see langword="null"/> if the sanitized id is unusable or too long.</returns>
    private static string? GenerateExternalIdRkey( string? externalId, bool isAlbum ) {
        if (!TrySanitizeExternalId( externalId, out string sanitizedId )) { return null; }

        string prefix = isAlbum ? "album" : "track";
        return $"{prefix}:{sanitizedId}";
    }

    /// <summary>
    /// Generates a deterministic, URL-safe card identifier from an rkey by hashing it and encoding the
    /// hash as base32.
    /// </summary>
    /// <param name="rkey">The record key to derive the card id from; must be non-empty.</param>
    /// <param name="maxLength">The maximum length of the returned id (default 32). Must be positive.</param>
    /// <returns>
    /// The lowercase base32 encoding of <c>SHA-256(rkey)</c>, truncated to at most
    /// <paramref name="maxLength"/> characters. Base32 keeps the id URL-safe and case-insensitive.
    /// </returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="rkey"/> is null, empty, or whitespace, or when <paramref name="maxLength"/> is not positive.</exception>
    public static string GenerateCardId( string rkey, int maxLength = 32 ) {
        if (string.IsNullOrWhiteSpace( rkey )) {
            throw new ArgumentException( "Rkey cannot be null or empty", nameof( rkey ) );
        }

        if (maxLength <= 0) {
            throw new ArgumentException( "Max length must be positive", nameof( maxLength ) );
        }

        // Compute SHA-256 hash of the rkey
        byte[] hashBytes = SHA256.HashData( Encoding.UTF8.GetBytes( rkey ) );

        // Convert to base32 (using a standard base32 alphabet)
        string base32Hash = ToBase32( hashBytes );

        // Truncate to maxLength and return lowercase for consistency
        return base32Hash[..Math.Min( maxLength, base32Hash.Length )].ToLowerInvariant( );
    }

    /// <summary>
    /// Encodes bytes as RFC 4648 base32 using the uppercase alphabet, then trims the <c>=</c> padding
    /// for URL safety.
    /// </summary>
    /// <param name="input">The bytes to encode.</param>
    /// <returns>The unpadded base32 string, or an empty string when <paramref name="input"/> is null or empty.</returns>
    private static string ToBase32( byte[] input ) {
        if (input == null || input.Length == 0) {
            return string.Empty;
        }

        // Base32 alphabet (RFC 4648)
        const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

        StringBuilder result = new( );
        int bits = 0;
        int value = 0;

        foreach (byte b in input) {
            value = (value << 8) | b;
            bits += 8;

            while (bits >= 5) {
                bits -= 5;
                int index = (value >> bits) & 0x1F;
                _ = result.Append( Base32Alphabet[index] );
            }
        }

        if (bits > 0) {
            int index = (value << (5 - bits)) & 0x1F;
            _ = result.Append( Base32Alphabet[index] );
        }

        // RFC 4648: Pad output to a multiple of 8 characters with '='
        while (result.Length % 8 != 0) {
            _ = result.Append( '=' );
        }

        // Remove padding ('=') for URL safety
        return result.ToString( ).TrimEnd( '=' );
    }
}
