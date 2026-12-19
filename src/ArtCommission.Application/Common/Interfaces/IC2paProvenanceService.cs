using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace ArtCommission.Application.Common.Interfaces;

/// <summary>
/// Ownership, copyright, and AI-training restriction metadata embedded into exported artwork
/// as XMP/IPTC/PLUS metadata and (when configured) a cryptographically signed C2PA manifest.
/// </summary>
public sealed record ArtworkProvenanceInfo(
    string? Title = null,
    string? CreatorName = null,
    string? ArtworkId = null,
    string? CopyrightNotice = null,
    string? WebStatementUrl = null,
    bool ProhibitAiTraining = true
);

/// <summary>
/// Provenance metadata extracted from an uploaded image (C2PA manifest and/or XMP/IPTC/PNG chunks).
/// </summary>
public sealed record ArtworkProvenanceReadResult(
    bool HasC2paManifest,
    bool HasXmpOrPngProvenance,
    string? CreatorName,
    string? Title,
    string? CopyrightNotice,
    string? ReceiptToken,
    string? DwtPayloadHex,
    bool AiTrainingProhibited,
    string? C2paValidationStatus,
    string? RawC2paSummaryJson = null
);

public interface IC2paProvenanceService
{
    /// <summary>
    /// Builds an XMP XML packet containing Dublin Core ownership, IPTC DigitalSourceType,
    /// PLUS AI/ML DataMining opt-out, and Dillustration forensic receipt identifiers.
    /// </summary>
    byte[] BuildXmpPacket(
        ArtworkProvenanceInfo? provenance,
        ulong dwtPayload,
        string receiptToken);

    /// <summary>
    /// Signs a PNG/JPEG/WebP stream with a C2PA JUMBF Content Credentials manifest via c2patool
    /// when enabled and available. Falls back gracefully to returning the original bytes if c2patool
    /// is not installed or signing fails.
    /// </summary>
    Task<byte[]> TrySignWithC2paAsync(
        byte[] imageBytes,
        string fileExtension,
        ArtworkProvenanceInfo? provenance,
        ulong dwtPayload,
        string receiptToken,
        CancellationToken ct = default);

    /// <summary>
    /// Reads C2PA and XMP/IPTC/PNG ownership & forensic metadata from an image stream.
    /// </summary>
    Task<ArtworkProvenanceReadResult> ReadProvenanceAsync(
        Stream imageStream,
        string? fileExtension = null,
        CancellationToken ct = default);
}
