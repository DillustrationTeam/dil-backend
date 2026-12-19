using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using ArtCommission.Application.Common.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;

namespace ArtCommission.Infrastructure.Services;

/// <summary>
/// Embeds and reads machine-readable ownership &amp; AI-training opt-out provenance:
/// 1) Always embeds standard XMP (Dublin Core, IPTC DigitalSourceType, PLUS DataMining Do-Not-Train, xmpRights)
///    and PNG text metadata directly via ImageSharp (zero external dependencies).
/// 2) When <c>c2patool</c> is installed and enabled, cryptographically signs a C2PA JUMBF Content Credentials
///    manifest (<c>c2pa.training-mining</c>, <c>stds.schema-org.CreativeWork</c>, <c>c2pa.actions</c>,
///    <c>org.dillustration.forensic</c>) into the exported image.
/// </summary>
public sealed class C2paProvenanceService : IC2paProvenanceService
{
    private const string PlusDataMiningProhibitedAiMl = "http://ns.useplus.org/ldf/vocab/DMI-PROHIBITED-AIML-TRAIN";
    private const string PlusDataMiningUnspecified = "http://ns.useplus.org/ldf/vocab/DMI-UNSPECIFIED";
    private const string IptcDigitalCreation = "http://cv.iptc.org/newscodes/digitalsourcetype/digitalCreation";

    private readonly C2paOptions _options;
    private readonly ILogger<C2paProvenanceService> _logger;

    private static readonly object CertLock = new();
    private static string? _devCertPath;
    private static string? _devKeyPath;
    private static int _missingToolLogged;

    public C2paProvenanceService(
        IOptions<C2paOptions> options,
        ILogger<C2paProvenanceService> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public byte[] BuildXmpPacket(
        ArtworkProvenanceInfo? provenance,
        ulong dwtPayload,
        string receiptToken)
    {
        var platformName = string.IsNullOrWhiteSpace(_options.PlatformName) ? "Dillustration" : _options.PlatformName.Trim();
        var platformUrl = string.IsNullOrWhiteSpace(_options.PlatformUrl) ? "https://dillustration.app" : _options.PlatformUrl.TrimEnd('/');
        var creator = string.IsNullOrWhiteSpace(provenance?.CreatorName) ? $"{platformName} Creator" : provenance!.CreatorName!.Trim();
        var title = string.IsNullOrWhiteSpace(provenance?.Title) ? $"Protected Artwork ({receiptToken})" : provenance!.Title!.Trim();
        var prohibitAi = provenance?.ProhibitAiTraining ?? true;
        var year = DateTimeOffset.UtcNow.Year;
        var copyright = string.IsNullOrWhiteSpace(provenance?.CopyrightNotice)
            ? $"© {year} {creator}. All rights reserved. Protected by {platformName} Content Credentials.{(prohibitAi ? " AI/ML training and data mining prohibited." : string.Empty)}"
            : provenance!.CopyrightNotice!.Trim();
        var webStatement = string.IsNullOrWhiteSpace(provenance?.WebStatementUrl)
            ? (!string.IsNullOrWhiteSpace(provenance?.ArtworkId)
                ? $"{platformUrl}/artworks/{provenance!.ArtworkId}"
                : platformUrl)
            : provenance!.WebStatementUrl!.Trim();
        var dwtHex = $"0x{dwtPayload:X16}";
        var dataMiningPolicy = prohibitAi ? PlusDataMiningProhibitedAiMl : PlusDataMiningUnspecified;

        XNamespace x = "adobe:ns:meta/";
        XNamespace rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
        XNamespace dc = "http://purl.org/dc/elements/1.1/";
        XNamespace xmp = "http://ns.adobe.com/xap/1.0/";
        XNamespace xmpRights = "http://ns.adobe.com/xap/1.0/rights/";
        XNamespace iptcExt = "http://iptc.org/std/Iptc4xmpExt/2008-02-29/";
        XNamespace plus = "http://ns.useplus.org/ldf/xmp/1.0/";
        XNamespace dil = "https://dillustration.app/ns/forensic/1.0/";

        var description = new XElement(rdf + "Description",
            new XAttribute(rdf + "about", string.Empty),
            new XAttribute(XNamespace.Xmlns + "dc", dc.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "xmp", xmp.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "xmpRights", xmpRights.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "Iptc4xmpExt", iptcExt.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "plus", plus.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "dil", dil.NamespaceName),
            new XElement(xmp + "CreatorTool", $"{platformName} Forensic Watermark & Content Credentials"),
            new XElement(xmp + "CreateDate", DateTimeOffset.UtcNow.ToString("O")),
            new XElement(xmpRights + "Marked", "True"),
            new XElement(xmpRights + "WebStatement", webStatement),
            new XElement(iptcExt + "DigitalSourceType", IptcDigitalCreation),
            new XElement(plus + "DataMining", new XAttribute(rdf + "resource", dataMiningPolicy)),
            new XElement(dc + "title",
                new XElement(rdf + "Alt",
                    new XElement(rdf + "li", new XAttribute(XNamespace.Xml + "lang", "x-default"), title))),
            new XElement(dc + "creator",
                new XElement(rdf + "Seq",
                    new XElement(rdf + "li", creator))),
            new XElement(dc + "rights",
                new XElement(rdf + "Alt",
                    new XElement(rdf + "li", new XAttribute(XNamespace.Xml + "lang", "x-default"), copyright))),
            new XElement(dc + "identifier", receiptToken),
            new XElement(dil + "ReceiptToken", receiptToken),
            new XElement(dil + "DwtPayload", dwtHex),
            new XElement(dil + "Platform", platformName),
            new XElement(dil + "AiTrainingPolicy", prohibitAi ? "notAllowed" : "allowed")
        );

        if (!string.IsNullOrWhiteSpace(provenance?.ArtworkId))
        {
            description.Add(new XElement(dil + "ArtworkId", provenance!.ArtworkId!.Trim()));
        }

        var doc = new XDocument(
            new XProcessingInstruction("xpacket", "begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\""),
            new XElement(x + "xmpmeta",
                new XAttribute(XNamespace.Xmlns + "x", x.NamespaceName),
                new XElement(rdf + "RDF",
                    new XAttribute(XNamespace.Xmlns + "rdf", rdf.NamespaceName),
                    description)),
            new XProcessingInstruction("xpacket", "end=\"w\"")
        );

        return Encoding.UTF8.GetBytes(doc.ToString(SaveOptions.DisableFormatting));
    }

    public async Task<byte[]> TrySignWithC2paAsync(
        byte[] imageBytes,
        string fileExtension,
        ArtworkProvenanceInfo? provenance,
        ulong dwtPayload,
        string receiptToken,
        CancellationToken ct = default)
    {
        if (!_options.Enabled || imageBytes.Length == 0)
        {
            return imageBytes;
        }

        var normalizedExt = NormalizeC2paExtension(fileExtension);
        if (normalizedExt is null)
        {
            return imageBytes;
        }

        var (certPath, keyPath) = ResolveSigningCredentials();
        if (string.IsNullOrWhiteSpace(certPath) || string.IsNullOrWhiteSpace(keyPath))
        {
            return imageBytes;
        }

        var tempDir = Path.Combine(Path.GetTempPath(), $"dil-c2pa-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var inputPath = Path.Combine(tempDir, $"input{normalizedExt}");
            var outputPath = Path.Combine(tempDir, $"output{normalizedExt}");
            var manifestPath = Path.Combine(tempDir, "manifest.json");

            await File.WriteAllBytesAsync(inputPath, imageBytes, ct);
            var manifestJson = BuildC2paManifestJson(provenance, dwtPayload, receiptToken, certPath, keyPath);
            await File.WriteAllTextAsync(manifestPath, manifestJson, Encoding.UTF8, ct);

            var psi = new ProcessStartInfo
            {
                FileName = string.IsNullOrWhiteSpace(_options.ToolPath) ? "c2patool" : _options.ToolPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = tempDir
            };
            psi.ArgumentList.Add(inputPath);
            psi.ArgumentList.Add("-m");
            psi.ArgumentList.Add(manifestPath);
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add(outputPath);
            psi.ArgumentList.Add("-f");

            using var process = Process.Start(psi);
            if (process is null)
            {
                return imageBytes;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

            var stdOutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stdErrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token);

            var stdErr = await stdErrTask;
            _ = await stdOutTask;

            if (process.ExitCode == 0 && File.Exists(outputPath))
            {
                var signedBytes = await File.ReadAllBytesAsync(outputPath, ct);
                if (signedBytes.Length > 0)
                {
                    _logger.LogDebug("Signed C2PA manifest for receipt {ReceiptToken} ({Bytes} bytes).", receiptToken, signedBytes.Length);
                    return signedBytes;
                }
            }

            _logger.LogWarning("c2patool exited with code {ExitCode} for receipt {ReceiptToken}: {StdErr}", process.ExitCode, receiptToken, stdErr);
            return imageBytes;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            if (Interlocked.Exchange(ref _missingToolLogged, 1) == 0)
            {
                _logger.LogInformation(
                    "c2patool binary ('{ToolPath}') not found on host. XMP/IPTC/PNG ownership & Do-Not-Train metadata is still embedded; install c2patool to enable cryptographic C2PA JUMBF signing.",
                    _options.ToolPath);
            }
            return imageBytes;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "C2PA signing failed for receipt {ReceiptToken}; falling back to XMP/IPTC/PNG metadata.", receiptToken);
            return imageBytes;
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    public async Task<ArtworkProvenanceReadResult> ReadProvenanceAsync(
        Stream imageStream,
        string? fileExtension = null,
        CancellationToken ct = default)
    {
        imageStream.Position = 0;
        using var copy = new MemoryStream();
        await imageStream.CopyToAsync(copy, ct);
        var bytes = copy.ToArray();
        imageStream.Position = 0;

        string? creator = null;
        string? title = null;
        string? copyright = null;
        string? receiptToken = null;
        string? dwtPayloadHex = null;
        bool aiProhibited = false;
        bool hasXmpOrPng = false;

        // 1) Pure-C# extraction from PNG text chunks & XMP profile via ImageSharp
        try
        {
            using var ms = new MemoryStream(bytes);
            var info = await Image.IdentifyAsync(ms, ct);
            if (info?.Metadata is not null)
            {
                var pngMeta = info.Metadata.GetPngMetadata();
                if (pngMeta?.TextData is { Count: > 0 })
                {
                    foreach (var td in pngMeta.TextData)
                    {
                        if (string.Equals(td.Keyword, "Author", StringComparison.OrdinalIgnoreCase))
                        {
                            creator ??= td.Value;
                            hasXmpOrPng = true;
                        }
                        else if (string.Equals(td.Keyword, "Title", StringComparison.OrdinalIgnoreCase))
                        {
                            title ??= td.Value;
                            hasXmpOrPng = true;
                        }
                        else if (string.Equals(td.Keyword, "Copyright", StringComparison.OrdinalIgnoreCase))
                        {
                            copyright ??= td.Value;
                            hasXmpOrPng = true;
                        }
                        else if (string.Equals(td.Keyword, "Dillustration-Receipt", StringComparison.OrdinalIgnoreCase))
                        {
                            receiptToken ??= td.Value;
                            hasXmpOrPng = true;
                        }
                        else if (string.Equals(td.Keyword, "Dillustration-DwtPayload", StringComparison.OrdinalIgnoreCase))
                        {
                            dwtPayloadHex ??= td.Value;
                            hasXmpOrPng = true;
                        }
                        else if (string.Equals(td.Keyword, "AI-Training", StringComparison.OrdinalIgnoreCase)
                                 && td.Value.Contains("disallow", StringComparison.OrdinalIgnoreCase))
                        {
                            aiProhibited = true;
                            hasXmpOrPng = true;
                        }
                    }
                }

                if (info.Metadata.XmpProfile is not null)
                {
                    var xmpBytes = info.Metadata.XmpProfile.ToByteArray();
                    var xmpText = Encoding.UTF8.GetString(xmpBytes);
                    if (!string.IsNullOrWhiteSpace(xmpText))
                    {
                        ParseXmpFields(xmpText, ref creator, ref title, ref copyright, ref receiptToken, ref dwtPayloadHex, ref aiProhibited, ref hasXmpOrPng);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Unable to parse ImageSharp XMP/PNG metadata.");
        }

        // 2) Optional C2PA JUMBF read via c2patool
        bool hasC2pa = false;
        string? c2paStatus = null;
        string? rawC2paJson = null;

        if (_options.Enabled)
        {
            var ext = NormalizeC2paExtension(fileExtension) ?? DetectExtensionFromMagicBytes(bytes);
            if (ext is not null)
            {
                var c2paResult = await TryReadC2paWithToolAsync(bytes, ext, ct);
                if (c2paResult is not null)
                {
                    hasC2pa = true;
                    rawC2paJson = c2paResult.RawJson;
                    c2paStatus = c2paResult.ValidationStatus;
                    creator ??= c2paResult.Creator;
                    title ??= c2paResult.Title;
                    receiptToken ??= c2paResult.ReceiptToken;
                    dwtPayloadHex ??= c2paResult.DwtPayloadHex;
                    if (c2paResult.AiProhibited) aiProhibited = true;
                }
            }
        }

        return new ArtworkProvenanceReadResult(
            HasC2paManifest: hasC2pa,
            HasXmpOrPngProvenance: hasXmpOrPng,
            CreatorName: creator,
            Title: title,
            CopyrightNotice: copyright,
            ReceiptToken: receiptToken,
            DwtPayloadHex: dwtPayloadHex,
            AiTrainingProhibited: aiProhibited,
            C2paValidationStatus: c2paStatus,
            RawC2paSummaryJson: rawC2paJson
        );
    }

    private static void ParseXmpFields(
        string xmpText,
        ref string? creator,
        ref string? title,
        ref string? copyright,
        ref string? receiptToken,
        ref string? dwtPayloadHex,
        ref bool aiProhibited,
        ref bool hasXmpOrPng)
    {
        try
        {
            var doc = XDocument.Parse(xmpText);
            XNamespace dc = "http://purl.org/dc/elements/1.1/";
            XNamespace rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
            XNamespace plus = "http://ns.useplus.org/ldf/xmp/1.0/";
            XNamespace dil = "https://dillustration.app/ns/forensic/1.0/";

            var xmpCreator = doc.Descendants(dc + "creator").Descendants(rdf + "li").FirstOrDefault()?.Value;
            var xmpTitle = doc.Descendants(dc + "title").Descendants(rdf + "li").FirstOrDefault()?.Value;
            var xmpRights = doc.Descendants(dc + "rights").Descendants(rdf + "li").FirstOrDefault()?.Value;
            var xmpReceipt = doc.Descendants(dil + "ReceiptToken").FirstOrDefault()?.Value
                             ?? doc.Descendants(dc + "identifier").FirstOrDefault()?.Value;
            var xmpDwt = doc.Descendants(dil + "DwtPayload").FirstOrDefault()?.Value;
            var dataMining = doc.Descendants(plus + "DataMining").FirstOrDefault()?.Attribute(rdf + "resource")?.Value;
            var dilAiPolicy = doc.Descendants(dil + "AiTrainingPolicy").FirstOrDefault()?.Value;

            if (!string.IsNullOrWhiteSpace(xmpCreator)) { creator ??= xmpCreator; hasXmpOrPng = true; }
            if (!string.IsNullOrWhiteSpace(xmpTitle)) { title ??= xmpTitle; hasXmpOrPng = true; }
            if (!string.IsNullOrWhiteSpace(xmpRights)) { copyright ??= xmpRights; hasXmpOrPng = true; }
            if (!string.IsNullOrWhiteSpace(xmpReceipt)) { receiptToken ??= xmpReceipt; hasXmpOrPng = true; }
            if (!string.IsNullOrWhiteSpace(xmpDwt)) { dwtPayloadHex ??= xmpDwt; hasXmpOrPng = true; }

            if ((!string.IsNullOrWhiteSpace(dataMining) && dataMining.Contains("PROHIBITED", StringComparison.OrdinalIgnoreCase))
                || string.Equals(dilAiPolicy, "notAllowed", StringComparison.OrdinalIgnoreCase))
            {
                aiProhibited = true;
                hasXmpOrPng = true;
            }
        }
        catch
        {
            // Ignore malformed external XMP
        }
    }

    private string BuildC2paManifestJson(
        ArtworkProvenanceInfo? provenance,
        ulong dwtPayload,
        string receiptToken,
        string certPath,
        string keyPath)
    {
        var platformName = string.IsNullOrWhiteSpace(_options.PlatformName) ? "Dillustration" : _options.PlatformName.Trim();
        var platformUrl = string.IsNullOrWhiteSpace(_options.PlatformUrl) ? "https://dillustration.app" : _options.PlatformUrl.TrimEnd('/');
        var creator = string.IsNullOrWhiteSpace(provenance?.CreatorName) ? $"{platformName} Creator" : provenance!.CreatorName!.Trim();
        var title = string.IsNullOrWhiteSpace(provenance?.Title) ? $"Protected Artwork ({receiptToken})" : provenance!.Title!.Trim();
        var prohibitAi = provenance?.ProhibitAiTraining ?? true;
        var trainingUse = prohibitAi ? "notAllowed" : "allowed";
        var webStatement = string.IsNullOrWhiteSpace(provenance?.WebStatementUrl)
            ? (!string.IsNullOrWhiteSpace(provenance?.ArtworkId)
                ? $"{platformUrl}/artworks/{provenance!.ArtworkId}"
                : platformUrl)
            : provenance!.WebStatementUrl!.Trim();

        var manifest = new Dictionary<string, object?>
        {
            ["alg"] = "es256",
            ["private_key"] = keyPath,
            ["sign_cert"] = certPath,
            ["claim_generator_info"] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["name"] = $"{platformName} Forensic Content Credentials",
                    ["version"] = "1.0"
                }
            },
            ["title"] = title,
            ["assertions"] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["label"] = "stds.schema-org.CreativeWork",
                    ["data"] = new Dictionary<string, object?>
                    {
                        ["@context"] = "https://schema.org",
                        ["@type"] = "CreativeWork",
                        ["author"] = new object[]
                        {
                            new Dictionary<string, object?>
                            {
                                ["@type"] = "Person",
                                ["name"] = creator
                            }
                        },
                        ["copyrightHolder"] = new Dictionary<string, object?>
                        {
                            ["@type"] = "Person",
                            ["name"] = creator
                        },
                        ["url"] = webStatement
                    }
                },
                new Dictionary<string, object?>
                {
                    ["label"] = "c2pa.actions",
                    ["data"] = new Dictionary<string, object?>
                    {
                        ["actions"] = new object[]
                        {
                            new Dictionary<string, object?>
                            {
                                ["action"] = "c2pa.published",
                                ["digitalSourceType"] = IptcDigitalCreation,
                                ["softwareAgent"] = $"{platformName} Platform"
                            }
                        }
                    }
                },
                new Dictionary<string, object?>
                {
                    ["label"] = "c2pa.training-mining",
                    ["data"] = new Dictionary<string, object?>
                    {
                        ["entries"] = new Dictionary<string, object?>
                        {
                            ["c2pa.ai_generative_training"] = new Dictionary<string, string> { ["use"] = trainingUse },
                            ["c2pa.ai_inference"] = new Dictionary<string, string> { ["use"] = trainingUse },
                            ["c2pa.ai_training"] = new Dictionary<string, string> { ["use"] = trainingUse },
                            ["c2pa.data_mining"] = new Dictionary<string, string> { ["use"] = trainingUse }
                        }
                    }
                },
                new Dictionary<string, object?>
                {
                    ["label"] = "org.dillustration.forensic",
                    ["data"] = new Dictionary<string, object?>
                    {
                        ["platform"] = platformName,
                        ["receipt_token"] = receiptToken,
                        ["dwt_payload_hex"] = $"0x{dwtPayload:X16}",
                        ["artwork_id"] = provenance?.ArtworkId,
                        ["issued_utc"] = DateTimeOffset.UtcNow.ToString("O")
                    }
                }
            }
        };

        if (!string.IsNullOrWhiteSpace(_options.TimestampAuthorityUrl))
        {
            manifest["ta_url"] = _options.TimestampAuthorityUrl.Trim();
        }

        return JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = false });
    }

    private (string? CertPath, string? KeyPath) ResolveSigningCredentials()
    {
        if (!string.IsNullOrWhiteSpace(_options.CertPath)
            && !string.IsNullOrWhiteSpace(_options.PrivateKeyPath)
            && File.Exists(_options.CertPath)
            && File.Exists(_options.PrivateKeyPath))
        {
            return (_options.CertPath, _options.PrivateKeyPath);
        }

        if (!_options.AllowDevSelfSignedCert)
        {
            return (null, null);
        }

        lock (CertLock)
        {
            if (!string.IsNullOrWhiteSpace(_devCertPath)
                && !string.IsNullOrWhiteSpace(_devKeyPath)
                && File.Exists(_devCertPath)
                && File.Exists(_devKeyPath))
            {
                return (_devCertPath, _devKeyPath);
            }

            try
            {
                var certDir = Path.Combine(Path.GetTempPath(), "dillustration-c2pa-dev-cert");
                Directory.CreateDirectory(certDir);
                var certPath = Path.Combine(certDir, "dev-es256.cert.pem");
                var keyPath = Path.Combine(certDir, "dev-es256.key.pem");

                if (!File.Exists(certPath) || !File.Exists(keyPath))
                {
                    using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                    var subject = new X500DistinguishedName($"CN={_options.PlatformName} Content Credentials Dev, O={_options.PlatformName}");
                    var req = new CertificateRequest(subject, ecdsa, HashAlgorithmName.SHA256);
                    req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
                    req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
                    // id-kp-emailProtection (1.3.6.1.5.5.7.3.4) is accepted by C2PA test/dev profiles
                    req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                        new OidCollection { new Oid("1.3.6.1.5.5.7.3.4") },
                        false));

                    using var cert = req.CreateSelfSigned(
                        DateTimeOffset.UtcNow.AddDays(-1),
                        DateTimeOffset.UtcNow.AddYears(2));

                    var certPem = cert.ExportCertificatePem();
                    var keyPem = ecdsa.ExportPkcs8PrivateKeyPem();

                    File.WriteAllText(certPath, certPem, Encoding.ASCII);
                    File.WriteAllText(keyPath, keyPem, Encoding.ASCII);
                }

                _devCertPath = certPath;
                _devKeyPath = keyPath;
                return (_devCertPath, _devKeyPath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to generate dev self-signed ES256 certificate for C2PA.");
                return (null, null);
            }
        }
    }

    private sealed record C2paToolReadSummary(
        string? Creator,
        string? Title,
        string? ReceiptToken,
        string? DwtPayloadHex,
        bool AiProhibited,
        string? ValidationStatus,
        string RawJson);

    private async Task<C2paToolReadSummary?> TryReadC2paWithToolAsync(byte[] imageBytes, string ext, CancellationToken ct)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dil-c2pa-read-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var inputPath = Path.Combine(tempDir, $"inspect{ext}");
            await File.WriteAllBytesAsync(inputPath, imageBytes, ct);

            var psi = new ProcessStartInfo
            {
                FileName = string.IsNullOrWhiteSpace(_options.ToolPath) ? "c2patool" : _options.ToolPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = tempDir
            };
            psi.ArgumentList.Add(inputPath);

            using var process = Process.Start(psi);
            if (process is null) return null;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

            var stdOutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stdErrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token);

            var stdOut = await stdOutTask;
            _ = await stdErrTask;

            if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(stdOut))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(stdOut);
            var root = doc.RootElement;
            if (!root.TryGetProperty("active_manifest", out var activeProp) || activeProp.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var activeId = activeProp.GetString();
            string? creator = null;
            string? title = null;
            string? receiptToken = null;
            string? dwtHex = null;
            bool aiProhibited = false;
            string validationStatus = "Valid";

            if (root.TryGetProperty("validation_status", out var valArr) && valArr.ValueKind == JsonValueKind.Array && valArr.GetArrayLength() > 0)
            {
                var codes = new List<string>();
                foreach (var item in valArr.EnumerateArray())
                {
                    if (item.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String)
                    {
                        codes.Add(c.GetString()!);
                    }
                }
                if (codes.Count > 0)
                {
                    validationStatus = string.Join(", ", codes);
                }
            }

            if (!string.IsNullOrWhiteSpace(activeId)
                && root.TryGetProperty("manifests", out var manifests)
                && manifests.TryGetProperty(activeId, out var manifest))
            {
                if (manifest.TryGetProperty("title", out var titleEl) && titleEl.ValueKind == JsonValueKind.String)
                {
                    title = titleEl.GetString();
                }

                if (manifest.TryGetProperty("assertions", out var assertions) && assertions.ValueKind == JsonValueKind.Array)
                {
                    foreach (var assertion in assertions.EnumerateArray())
                    {
                        var label = assertion.TryGetProperty("label", out var l) ? l.GetString() : null;
                        if (!assertion.TryGetProperty("data", out var data)) continue;

                        if (string.Equals(label, "stds.schema-org.CreativeWork", StringComparison.OrdinalIgnoreCase))
                        {
                            if (data.TryGetProperty("author", out var authors) && authors.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var a in authors.EnumerateArray())
                                {
                                    if (a.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                                    {
                                        creator ??= n.GetString();
                                    }
                                }
                            }
                        }
                        else if (string.Equals(label, "c2pa.training-mining", StringComparison.OrdinalIgnoreCase))
                        {
                            if (data.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Object)
                            {
                                foreach (var prop in entries.EnumerateObject())
                                {
                                    if (prop.Value.TryGetProperty("use", out var u)
                                        && string.Equals(u.GetString(), "notAllowed", StringComparison.OrdinalIgnoreCase))
                                    {
                                        aiProhibited = true;
                                    }
                                }
                            }
                        }
                        else if (string.Equals(label, "org.dillustration.forensic", StringComparison.OrdinalIgnoreCase))
                        {
                            if (data.TryGetProperty("receipt_token", out var rt) && rt.ValueKind == JsonValueKind.String)
                            {
                                receiptToken = rt.GetString();
                            }
                            if (data.TryGetProperty("dwt_payload_hex", out var dwt) && dwt.ValueKind == JsonValueKind.String)
                            {
                                dwtHex = dwt.GetString();
                            }
                        }
                    }
                }
            }

            return new C2paToolReadSummary(creator, title, receiptToken, dwtHex, aiProhibited, validationStatus, stdOut);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static string? NormalizeC2paExtension(string? ext)
    {
        if (string.IsNullOrWhiteSpace(ext)) return null;
        var clean = ext.StartsWith('.') ? ext.ToLowerInvariant() : "." + ext.ToLowerInvariant();
        return clean switch
        {
            ".png" => ".png",
            ".jpg" or ".jpeg" => ".jpg",
            ".webp" => ".webp",
            _ => null
        };
    }

    private static string? DetectExtensionFromMagicBytes(byte[] bytes)
    {
        if (bytes.Length >= 8
            && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            return ".png";
        if (bytes.Length >= 3
            && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return ".jpg";
        if (bytes.Length >= 12
            && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F'
            && bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P')
            return ".webp";
        return null;
    }
}
