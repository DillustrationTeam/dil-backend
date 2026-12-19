namespace ArtCommission.Infrastructure.Services;

public sealed class C2paOptions
{
    public const string SectionName = "C2pa";

    /// <summary>
    /// Enables cryptographic C2PA JUMBF manifest signing via c2patool.
    /// XMP/IPTC/PNG ownership &amp; AI-training-prohibition metadata is always embedded regardless of this flag.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Path to the c2patool executable (defaults to "c2patool" on PATH).
    /// </summary>
    public string ToolPath { get; set; } = "c2patool";

    /// <summary>
    /// Path to the PEM-encoded X.509 signing certificate chain (ES256).
    /// </summary>
    public string? CertPath { get; set; }

    /// <summary>
    /// Path to the PEM-encoded private key matching CertPath.
    /// </summary>
    public string? PrivateKeyPath { get; set; }

    /// <summary>
    /// Optional RFC 3161 Timestamp Authority URL (e.g. http://timestamp.digicert.com).
    /// </summary>
    public string? TimestampAuthorityUrl { get; set; }

    /// <summary>
    /// When CertPath/PrivateKeyPath are not configured, automatically generate a local
    /// self-signed ES256 certificate for development/testing so c2patool can sign manifests.
    /// </summary>
    public bool AllowDevSelfSignedCert { get; set; } = true;

    /// <summary>
    /// Platform name recorded in C2PA claim_generator_info and XMP/PNG Software tags.
    /// </summary>
    public string PlatformName { get; set; } = "Dillustration";

    /// <summary>
    /// Base URL for ownership/rights statements embedded in metadata.
    /// </summary>
    public string PlatformUrl { get; set; } = "https://dillustration.app";
}
