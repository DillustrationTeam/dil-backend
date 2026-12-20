using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ArtCommission.Application.Common.Interfaces;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using SixLabors.Fonts;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Png.Chunks;
using SixLabors.ImageSharp.Metadata.Profiles.Xmp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace ArtCommission.Infrastructure.Services;

/// <summary>
/// Dịch vụ xử lý thuỷ vân số (Digital Watermarking) bằng SixLabors.ImageSharp.
/// Triển khai thuật toán biến đổi dải tần DWT (Discrete Wavelet Transform - Haar Wavelet)
/// và lớp phủ Moiré Anti-capture chống chụp ảnh màn hình vật lý.
/// </summary>
public class ArtworkWatermarkService : IArtworkWatermarkService
{
    private readonly ILogger<ArtworkWatermarkService> _logger;
    private readonly IC2paProvenanceService? _c2paProvenance;
    private const int PayloadBits = 64;
    private const float EmbeddingStrength = 16.0f; // Cường độ nhúng dải trung tần trên Luminance
    private const int QuadrantSize = 6; // Mỗi patch DWT 12x12 px (lớn hơn block 8x8 DCT của JPEG)
    private const int LegacyQuadrantSize = 4; // Tương thích ngược DWT kênh Blue cũ (8x8 px)

    private static readonly HashSet<string> RasterExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp"
    };
    private const long MaxZipRasterProcessBytes = 80L * 1024 * 1024;

    public ArtworkWatermarkService(
        ILogger<ArtworkWatermarkService> logger,
        IC2paProvenanceService? c2paProvenance = null)
    {
        _logger = logger;
        _c2paProvenance = c2paProvenance;
    }

    public async Task<WatermarkResult> EmbedInvisibleWatermarkAsync(
        Stream sourceImageStream,
        ulong payload,
        string receiptToken,
        CancellationToken ct = default,
        ArtworkProvenanceInfo? provenance = null)
    {
        sourceImageStream.Position = 0;
        using var image = await Image.LoadAsync<Rgba32>(sourceImageStream, ct);
        ApplyDwtPayload(image, payload);
        return await EncodeWatermarkResultAsync(image, payload, receiptToken, "DWT Watermark", ct, provenance);
    }

    public async Task<WatermarkResult> CreateReducedMarketplacePreviewAsync(
        Stream sourceImageStream,
        ulong payload,
        string receiptToken,
        int maxDimension = 1200,
        CancellationToken ct = default,
        ArtworkProvenanceInfo? provenance = null)
    {
        sourceImageStream.Position = 0;
        using var image = await Image.LoadAsync<Rgba32>(sourceImageStream, ct);

        int longest = Math.Max(image.Width, image.Height);
        if (longest > maxDimension)
        {
            image.Mutate(x => x.Resize(new ResizeOptions
            {
                Size = new SixLabors.ImageSharp.Size(maxDimension, maxDimension),
                Mode = ResizeMode.Max
            }));
        }
        else if (longest > 760)
        {
            // Thu nhỏ nhẹ (~75%) khi ảnh nhỏ hơn maxDimension để tranh trưng bày luôn thấp hơn bản gốc
            int targetW = Math.Max(480, (int)Math.Round(image.Width * 0.75));
            int targetH = Math.Max(480, (int)Math.Round(image.Height * 0.75));
            image.Mutate(x => x.Resize(new ResizeOptions
            {
                Size = new SixLabors.ImageSharp.Size(targetW, targetH),
                Mode = ResizeMode.Max
            }));
        }

        ApplyDwtPayload(image, payload);
        return await EncodeWatermarkResultAsync(image, payload, receiptToken, "Marketplace Reduced Preview", ct, provenance);
    }

    public async Task<DeliverableWatermarkOutput> ProcessDeliverableWatermarkAsync(
        Stream sourceStream,
        string fileName,
        string contentType,
        ulong payload,
        string receiptToken,
        string receiptSummaryText,
        CancellationToken ct = default,
        ArtworkProvenanceInfo? provenance = null)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (RasterExtensions.Contains(ext))
        {
            sourceStream.Position = 0;
            var result = await EmbedInvisibleWatermarkAsync(sourceStream, payload, receiptToken, ct, provenance);
            var outName = result.ContentType == "image/gif"
                ? Path.ChangeExtension(fileName, ".gif")
                : Path.ChangeExtension(fileName, ".png");
            result.ProcessedStream.Position = 0;
            var sha256 = await ComputeSha256HexAsync(result.ProcessedStream, ct);
            result.ProcessedStream.Position = 0;
            return new DeliverableWatermarkOutput(
                result.ProcessedStream,
                outName,
                result.ContentType,
                sha256,
                result.ProcessedStream.Length,
                new[] { new ProtectedFileRecord(outName, sha256, HasDwtWatermark: true) });
        }

        if (ext == ".zip")
        {
            return await ProcessZipDeliverableAsync(sourceStream, fileName, payload, receiptToken, receiptSummaryText, ct, provenance);
        }

        // File kỹ thuật số có layer/vector (.psd, .psb, .clip, .ai, .pdf): giữ nguyên nhị phân để không hỏng layer, ghi dấu SHA-256 truy vết
        sourceStream.Position = 0;
        var passthrough = new MemoryStream();
        await sourceStream.CopyToAsync(passthrough, ct);
        passthrough.Position = 0;
        var fileSha = await ComputeSha256HexAsync(passthrough, ct);
        passthrough.Position = 0;
        return new DeliverableWatermarkOutput(
            passthrough,
            fileName,
            contentType,
            fileSha,
            passthrough.Length,
            new[] { new ProtectedFileRecord(fileName, fileSha, HasDwtWatermark: false) });
    }

    private async Task<DeliverableWatermarkOutput> ProcessZipDeliverableAsync(
        Stream sourceStream,
        string zipFileName,
        ulong payload,
        string receiptToken,
        string receiptSummaryText,
        CancellationToken ct,
        ArtworkProvenanceInfo? provenance = null)
    {
        sourceStream.Position = 0;
        var tempOutPath = Path.Combine(Path.GetTempPath(), $"dil-wm-zip-{Guid.NewGuid():N}.zip");
        var outStream = new FileStream(
            tempOutPath,
            FileMode.Create,
            FileAccess.ReadWrite,
            FileShare.None,
            81920,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);

        var records = new List<ProtectedFileRecord>();
        var usedEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var inArchive = new ZipArchive(sourceStream, ZipArchiveMode.Read, leaveOpen: true);
            using (var outArchive = new ZipArchive(outStream, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var entry in inArchive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        continue;
                    }

                    var entryExt = Path.GetExtension(entry.Name).ToLowerInvariant();
                    await using var entryIn = entry.Open();

                    if (RasterExtensions.Contains(entryExt) && entry.Length <= MaxZipRasterProcessBytes)
                    {
                        using var buffered = new MemoryStream();
                        await entryIn.CopyToAsync(buffered, ct);
                        buffered.Position = 0;

                        try
                        {
                            var wm = await EmbedInvisibleWatermarkAsync(buffered, payload, receiptToken, ct, provenance);
                            await using var wmStream = wm.ProcessedStream;
                            wmStream.Position = 0;
                            var entrySha = await ComputeSha256HexAsync(wmStream, ct);
                            wmStream.Position = 0;

                            var newExt = wm.ContentType == "image/gif" ? ".gif" : ".png";
                            var targetName = EnsureUniqueArchivePath(Path.ChangeExtension(entry.FullName, newExt), usedEntries);
                            var outEntry = outArchive.CreateEntry(targetName, CompressionLevel.Fastest);
                            await using var entryOut = outEntry.Open();
                            await wmStream.CopyToAsync(entryOut, ct);

                            records.Add(new ProtectedFileRecord(targetName, entrySha, HasDwtWatermark: true));
                            continue;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Không thể nhúng DWT cho ảnh '{Entry}' trong ZIP, giữ nguyên bản gốc kèm SHA-256.", entry.FullName);
                            buffered.Position = 0;
                            var rawSha = await ComputeSha256HexAsync(buffered, ct);
                            buffered.Position = 0;
                            var fallbackName = EnsureUniqueArchivePath(entry.FullName, usedEntries);
                            var outEntry = outArchive.CreateEntry(fallbackName, CompressionLevel.Fastest);
                            await using var entryOut = outEntry.Open();
                            await buffered.CopyToAsync(entryOut, ct);
                            records.Add(new ProtectedFileRecord(fallbackName, rawSha, HasDwtWatermark: false));
                            continue;
                        }
                    }

                    var tempEntryPath = Path.Combine(Path.GetTempPath(), $"dil-entry-{Guid.NewGuid():N}");
                    string nonRasterSha;
                    try
                    {
                        await using var entryCopyFs = new FileStream(tempEntryPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, useAsync: true);
                        await entryIn.CopyToAsync(entryCopyFs, ct);
                        await entryCopyFs.FlushAsync(ct);
                        entryCopyFs.Position = 0;
                        nonRasterSha = await ComputeSha256HexAsync(entryCopyFs, ct);
                        entryCopyFs.Position = 0;

                        var intactName = EnsureUniqueArchivePath(entry.FullName, usedEntries);
                        var outEntry = outArchive.CreateEntry(intactName, CompressionLevel.Fastest);
                        await using var entryOut = outEntry.Open();
                        await entryCopyFs.CopyToAsync(entryOut, ct);
                        records.Add(new ProtectedFileRecord(intactName, nonRasterSha, HasDwtWatermark: false));
                    }
                    finally
                    {
                        try { if (File.Exists(tempEntryPath)) File.Delete(tempEntryPath); } catch { }
                    }
                }

                // Thêm biên lai xác thực nguồn gốc số vào bên trong file ZIP bàn giao
                var receiptEntryName = EnsureUniqueArchivePath("DIL-FORENSIC-RECEIPT.txt", usedEntries);
                var receiptEntry = outArchive.CreateEntry(receiptEntryName, CompressionLevel.Fastest);
                await using var receiptStream = receiptEntry.Open();
                var receiptBuilder = new StringBuilder();
                receiptBuilder.AppendLine("DILLUSTRATION DIGITAL FORENSIC WATERMARK RECEIPT");
                receiptBuilder.AppendLine($"ReceiptToken : {receiptToken}");
                receiptBuilder.AppendLine($"DwtPayload   : 0x{payload:X16}");
                receiptBuilder.AppendLine($"Summary      : {receiptSummaryText}");
                receiptBuilder.AppendLine($"GeneratedUtc : {DateTimeOffset.UtcNow:O}");
                receiptBuilder.AppendLine();
                receiptBuilder.AppendLine("PROTECTED FILES (DWT + SHA-256):");
                foreach (var rec in records)
                {
                    receiptBuilder.AppendLine($"- {rec.FileName} | {(rec.HasDwtWatermark ? "DWT+SHA256" : "SHA256")} | {rec.Sha256}");
                }
                var receiptBytes = Encoding.UTF8.GetBytes(receiptBuilder.ToString());
                await receiptStream.WriteAsync(receiptBytes, ct);
            }

            await outStream.FlushAsync(ct);
            outStream.Position = 0;
            var outerSha = await ComputeSha256HexAsync(outStream, ct);
            outStream.Position = 0;

            return new DeliverableWatermarkOutput(
                outStream,
                zipFileName,
                "application/zip",
                outerSha,
                outStream.Length,
                records);
        }
        catch
        {
            await outStream.DisposeAsync();
            throw;
        }
    }

    private static string EnsureUniqueArchivePath(string path, HashSet<string> used)
    {
        var normalized = path.Replace('\\', '/').TrimStart('/');
        if (used.Add(normalized)) return normalized;
        var dir = Path.GetDirectoryName(normalized)?.Replace('\\', '/');
        var stem = Path.GetFileNameWithoutExtension(normalized);
        var ext = Path.GetExtension(normalized);
        var idx = 1;
        while (true)
        {
            var candidate = string.IsNullOrEmpty(dir) ? $"{stem}_{idx}{ext}" : $"{dir}/{stem}_{idx}{ext}";
            if (used.Add(candidate)) return candidate;
            idx++;
        }
    }

    private static async Task<string> ComputeSha256HexAsync(Stream stream, CancellationToken ct)
    {
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static List<(int StartX, int StartY)> GetBitPatchOrigins(int row, int col, int blockW, int blockH, int patchSpan, int width, int height)
    {
        var origins = new List<(int StartX, int StartY)>(3);
        int cellX = col * blockW;
        int cellY = row * blockH;

        if (blockW >= patchSpan * 3 + 6 && blockH >= patchSpan * 3 + 6)
        {
            var fractions = new (float Fx, float Fy)[] { (0.25f, 0.25f), (0.50f, 0.50f), (0.75f, 0.75f) };
            foreach (var (fx, fy) in fractions)
            {
                int sx = cellX + Math.Clamp((int)(blockW * fx) - patchSpan / 2, 0, Math.Max(0, blockW - patchSpan));
                int sy = cellY + Math.Clamp((int)(blockH * fy) - patchSpan / 2, 0, Math.Max(0, blockH - patchSpan));
                if (sx + patchSpan <= width && sy + patchSpan <= height)
                {
                    origins.Add((sx, sy));
                }
            }
        }
        else
        {
            int sx = cellX + Math.Max(0, (blockW - patchSpan) / 2);
            int sy = cellY + Math.Max(0, (blockH - patchSpan) / 2);
            if (sx + patchSpan <= width && sy + patchSpan <= height)
            {
                origins.Add((sx, sy));
            }
        }

        return origins;
    }

    private static float PixelLuminance(Rgba32 p) =>
        0.299f * p.R + 0.587f * p.G + 0.114f * p.B;

    private void ApplyDwtPayload(Image<Rgba32> image, ulong payload)
    {
        int width = image.Width;
        int height = image.Height;

        if (width < 128 || height < 128)
        {
            _logger.LogWarning("Kích thước ảnh quá nhỏ ({Width}x{Height}) để nhúng DWT, bỏ qua.", width, height);
            return;
        }

        int blockW = width / 8;
        int blockH = height / 8;
        int patchSpan = QuadrantSize * 2;
        int count = QuadrantSize * QuadrantSize;

        image.ProcessPixelRows(accessor =>
        {
            for (int bitIndex = 0; bitIndex < PayloadBits; bitIndex++)
            {
                int row = bitIndex / 8;
                int col = bitIndex % 8;
                bool bit = ((payload >> bitIndex) & 1UL) == 1UL;

                var origins = GetBitPatchOrigins(row, col, blockW, blockH, patchSpan, width, height);
                foreach (var (startX, startY) in origins)
                {
                    float sumB = 0;
                    float sumC = 0;

                    for (int dy = 0; dy < QuadrantSize; dy++)
                    {
                        var rowTop = accessor.GetRowSpan(startY + dy);
                        var rowBot = accessor.GetRowSpan(startY + QuadrantSize + dy);
                        for (int dx = 0; dx < QuadrantSize; dx++)
                        {
                            sumB += PixelLuminance(rowTop[startX + QuadrantSize + dx]);
                            sumC += PixelLuminance(rowBot[startX + dx]);
                        }
                    }

                    float avgB = sumB / count;
                    float avgC = sumC / count;
                    float diff = avgB - avgC;

                    float delta = 0;
                    if (bit && diff < EmbeddingStrength)
                    {
                        delta = (EmbeddingStrength - diff) / 2.0f;
                    }
                    else if (!bit && -diff < EmbeddingStrength)
                    {
                        delta = -(EmbeddingStrength + diff) / 2.0f;
                    }

                    if (Math.Abs(delta) < 0.01f)
                        continue;

                    int dInt = (int)Math.Round(delta);
                    for (int dy = 0; dy < QuadrantSize; dy++)
                    {
                        var rowTop = accessor.GetRowSpan(startY + dy);
                        var rowBot = accessor.GetRowSpan(startY + QuadrantSize + dy);
                        for (int dx = 0; dx < QuadrantSize; dx++)
                        {
                            ref var pxB = ref rowTop[startX + QuadrantSize + dx];
                            pxB.R = (byte)Math.Clamp(pxB.R + dInt, 0, 255);
                            pxB.G = (byte)Math.Clamp(pxB.G + dInt, 0, 255);
                            pxB.B = (byte)Math.Clamp(pxB.B + dInt, 0, 255);

                            ref var pxC = ref rowBot[startX + dx];
                            pxC.R = (byte)Math.Clamp(pxC.R - dInt, 0, 255);
                            pxC.G = (byte)Math.Clamp(pxC.G - dInt, 0, 255);
                            pxC.B = (byte)Math.Clamp(pxC.B - dInt, 0, 255);
                        }
                    }
                }
            }
        });
    }

    private async Task<WatermarkResult> EncodeWatermarkResultAsync(
        Image<Rgba32> image,
        ulong payload,
        string receiptToken,
        string tag,
        CancellationToken ct,
        ArtworkProvenanceInfo? provenance = null)
    {
        var outputStream = new MemoryStream();
        if (image.Frames.Count > 1)
        {
            await image.SaveAsGifAsync(outputStream, ct);
            outputStream.Position = 0;
            _logger.LogInformation("Nhúng {Tag} GIF Token {ReceiptToken}, Payload: {Payload:X}", tag, receiptToken, payload);
            return new WatermarkResult(outputStream, "image/gif", (long)payload, receiptToken);
        }

        ApplyOwnershipMetadata(image, payload, receiptToken, provenance);

        await image.SaveAsPngAsync(outputStream, ct);

        if (_c2paProvenance is not null)
        {
            var rawPng = outputStream.ToArray();
            var signedPng = await _c2paProvenance.TrySignWithC2paAsync(rawPng, ".png", provenance, payload, receiptToken, ct);
            if (!ReferenceEquals(signedPng, rawPng))
            {
                await outputStream.DisposeAsync();
                outputStream = new MemoryStream(signedPng);
            }
        }

        outputStream.Position = 0;

        _logger.LogInformation("Nhúng {Tag} PNG Token {ReceiptToken}, Payload: {Payload:X}", tag, receiptToken, payload);
        return new WatermarkResult(outputStream, "image/png", (long)payload, receiptToken);
    }

    private void ApplyOwnershipMetadata(
        Image<Rgba32> image,
        ulong payload,
        string receiptToken,
        ArtworkProvenanceInfo? provenance)
    {
        var creator = string.IsNullOrWhiteSpace(provenance?.CreatorName) ? "Dillustration Creator" : provenance!.CreatorName!.Trim();
        var title = string.IsNullOrWhiteSpace(provenance?.Title) ? $"Protected Artwork ({receiptToken})" : provenance!.Title!.Trim();
        var prohibitAi = provenance?.ProhibitAiTraining ?? true;
        var year = DateTimeOffset.UtcNow.Year;
        var copyright = string.IsNullOrWhiteSpace(provenance?.CopyrightNotice)
            ? $"© {year} {creator}. All rights reserved. Protected by Dillustration Content Credentials.{(prohibitAi ? " AI/ML training and data mining prohibited." : string.Empty)}"
            : provenance!.CopyrightNotice!.Trim();

        var pngMeta = image.Metadata.GetPngMetadata();
        for (int i = pngMeta.TextData.Count - 1; i >= 0; i--)
        {
            var kw = pngMeta.TextData[i].Keyword;
            if (kw.Equals("Author", StringComparison.OrdinalIgnoreCase)
                || kw.Equals("Title", StringComparison.OrdinalIgnoreCase)
                || kw.Equals("Copyright", StringComparison.OrdinalIgnoreCase)
                || kw.Equals("Software", StringComparison.OrdinalIgnoreCase)
                || kw.Equals("AI-Training", StringComparison.OrdinalIgnoreCase)
                || kw.Equals("Dillustration-Receipt", StringComparison.OrdinalIgnoreCase)
                || kw.Equals("Dillustration-DwtPayload", StringComparison.OrdinalIgnoreCase))
            {
                pngMeta.TextData.RemoveAt(i);
            }
        }

        pngMeta.TextData.Add(new PngTextData("Author", creator, "en", "Author"));
        pngMeta.TextData.Add(new PngTextData("Title", title, "en", "Title"));
        pngMeta.TextData.Add(new PngTextData("Copyright", copyright, "en", "Copyright"));
        pngMeta.TextData.Add(new PngTextData("Software", "Dillustration Forensic Watermark & Content Credentials", "en", "Software"));
        pngMeta.TextData.Add(new PngTextData("AI-Training", prohibitAi ? "disallow" : "allow", "en", "AI-Training"));
        pngMeta.TextData.Add(new PngTextData("Dillustration-Receipt", receiptToken, "en", "Dillustration-Receipt"));
        pngMeta.TextData.Add(new PngTextData("Dillustration-DwtPayload", $"0x{payload:X16}", "en", "Dillustration-DwtPayload"));

        if (_c2paProvenance is not null)
        {
            var xmpBytes = _c2paProvenance.BuildXmpPacket(provenance, payload, receiptToken);
            image.Metadata.XmpProfile = new XmpProfile(xmpBytes);
        }
    }

    /// <summary>
    /// Trích xuất mã số 64-bit từ ảnh nghi vấn
    /// </summary>
    public async Task<ulong?> ExtractInvisibleWatermarkAsync(
        Stream imageStream,
        CancellationToken ct = default)
    {
        var candidates = await ExtractInvisibleWatermarkCandidatesAsync(imageStream, ct);
        return candidates.Count > 0 ? candidates[0] : null;
    }

    public async Task<IReadOnlyList<ulong>> ExtractInvisibleWatermarkCandidatesAsync(
        Stream imageStream,
        CancellationToken ct = default)
    {
        imageStream.Position = 0;
        using var image = await Image.LoadAsync<Rgba32>(imageStream, ct);
        var results = new List<ulong>(2);

        var lumPayload = ExtractDwtFromImage(image);
        if (lumPayload.HasValue && lumPayload.Value != 0)
        {
            _logger.LogInformation("Trích xuất Luminance DWT thành công: {Payload:X}", lumPayload.Value);
            results.Add(lumPayload.Value);
        }

        var legacyPayload = ExtractLegacyBlueDwtFromImage(image);
        if (legacyPayload.HasValue && legacyPayload.Value != 0 && !results.Contains(legacyPayload.Value))
        {
            results.Add(legacyPayload.Value);
        }

        return results;
    }

    public async Task<long?> ComputeVisualHashAsync(
        Stream imageStream,
        bool trimBorders = false,
        CancellationToken ct = default)
    {
        imageStream.Position = 0;
        using var image = await Image.LoadAsync<Rgba32>(imageStream, ct);
        if (trimBorders)
        {
            using var trimmed = TrimUniformBorders(image);
            return ComputeDHash(trimmed ?? image);
        }
        return ComputeDHash(image);
    }

    public async Task<(ulong? TrimmedDwtPayload, IReadOnlyList<long> VisualHashes)> AnalyzeScreenshotVariantsAsync(
        Stream imageStream,
        CancellationToken ct = default)
    {
        imageStream.Position = 0;
        using var image = await Image.LoadAsync<Rgba32>(imageStream, ct);

        var hashes = new List<long>();

        ulong? trimmedDwt = null;
        using var trimmed = TrimUniformBorders(image);
        if (trimmed is not null)
        {
            trimmedDwt = ExtractDwtFromImage(trimmed);
            var tHash = ComputeDHash(trimmed);
            if (tHash.HasValue && !hashes.Contains(tHash.Value)) hashes.Add(tHash.Value);

            // Second-pass trim: khi ảnh chụp chứa cả nền ngoài + khung modal có padding/viền bên trong
            using var innerTrimmed = TrimUniformBorders(trimmed);
            if (innerTrimmed is not null)
            {
                trimmedDwt ??= ExtractDwtFromImage(innerTrimmed);
                var innerHash = ComputeDHash(innerTrimmed);
                if (innerHash.HasValue && !hashes.Contains(innerHash.Value)) hashes.Add(innerHash.Value);
            }

            // Cắt nhẹ thêm 4% rìa để tránh icon badge / bo góc card ảnh hưởng độ tương phản cạnh
            if (trimmed.Width >= 100 && trimmed.Height >= 100)
            {
                int mx = Math.Max(2, trimmed.Width / 25);
                int my = Math.Max(2, trimmed.Height / 25);
                if (trimmed.Width - 2 * mx >= 64 && trimmed.Height - 2 * my >= 64)
                {
                    using var inset = trimmed.Clone(ctx => ctx.Crop(new Rectangle(mx, my, trimmed.Width - 2 * mx, trimmed.Height - 2 * my)));
                    var iHash = ComputeDHash(inset);
                    if (iHash.HasValue && !hashes.Contains(iHash.Value)) hashes.Add(iHash.Value);
                }
            }
        }

        // Thử bỏ phần thanh tiêu đề modal ở mép trên (~10% chiều cao) rồi cắt lại viền UI
        var baseForHeaderStrip = trimmed ?? image;
        if (baseForHeaderStrip.Height >= 160 && baseForHeaderStrip.Width >= 100)
        {
            int headerCut = Math.Max(24, (int)Math.Round(baseForHeaderStrip.Height * 0.10));
            if (baseForHeaderStrip.Height - headerCut >= 80)
            {
                using var noHeader = baseForHeaderStrip.Clone(ctx => ctx.Crop(new Rectangle(0, headerCut, baseForHeaderStrip.Width, baseForHeaderStrip.Height - headerCut)));
                using var noHeaderTrimmed = TrimUniformBorders(noHeader);
                var target = noHeaderTrimmed ?? noHeader;
                trimmedDwt ??= ExtractDwtFromImage(target);
                var nhHash = ComputeDHash(target);
                if (nhHash.HasValue && !hashes.Contains(nhHash.Value)) hashes.Add(nhHash.Value);
            }
        }

        var rawHash = ComputeDHash(image);
        if (rawHash.HasValue && !hashes.Contains(rawHash.Value)) hashes.Add(rawHash.Value);

        return (trimmedDwt, hashes);
    }

    private static ulong? ExtractDwtFromImage(Image<Rgba32> image)
    {
        int width = image.Width;
        int height = image.Height;

        if (width < 128 || height < 128)
        {
            return null;
        }

        int blockW = width / 8;
        int blockH = height / 8;
        int patchSpan = QuadrantSize * 2;
        ulong extractedPayload = 0;

        image.ProcessPixelRows(accessor =>
        {
            for (int bitIndex = 0; bitIndex < PayloadBits; bitIndex++)
            {
                int row = bitIndex / 8;
                int col = bitIndex % 8;
                var origins = GetBitPatchOrigins(row, col, blockW, blockH, patchSpan, width, height);
                if (origins.Count == 0) continue;

                int votes = 0;
                foreach (var (startX, startY) in origins)
                {
                    float sumB = 0;
                    float sumC = 0;
                    for (int dy = 0; dy < QuadrantSize; dy++)
                    {
                        var rowTop = accessor.GetRowSpan(startY + dy);
                        var rowBot = accessor.GetRowSpan(startY + QuadrantSize + dy);
                        for (int dx = 0; dx < QuadrantSize; dx++)
                        {
                            sumB += PixelLuminance(rowTop[startX + QuadrantSize + dx]);
                            sumC += PixelLuminance(rowBot[startX + dx]);
                        }
                    }

                    if (sumB > sumC) votes++;
                }

                if (votes * 2 > origins.Count)
                {
                    extractedPayload |= (1UL << bitIndex);
                }
            }
        });

        return extractedPayload;
    }

    private static ulong? ExtractLegacyBlueDwtFromImage(Image<Rgba32> image)
    {
        int width = image.Width;
        int height = image.Height;

        if (width < 128 || height < 128)
        {
            return null;
        }

        int blockW = width / 8;
        int blockH = height / 8;
        int patchSpan = LegacyQuadrantSize * 2;
        ulong extractedPayload = 0;

        image.ProcessPixelRows(accessor =>
        {
            for (int bitIndex = 0; bitIndex < PayloadBits; bitIndex++)
            {
                int row = bitIndex / 8;
                int col = bitIndex % 8;

                int startX = col * blockW + Math.Max(0, (blockW - patchSpan) / 2);
                int startY = row * blockH + Math.Max(0, (blockH - patchSpan) / 2);

                if (startX + patchSpan > width || startY + patchSpan > height)
                    continue;

                float sumB = 0;
                float sumC = 0;
                for (int dy = 0; dy < LegacyQuadrantSize; dy++)
                {
                    var rowTop = accessor.GetRowSpan(startY + dy);
                    var rowBot = accessor.GetRowSpan(startY + LegacyQuadrantSize + dy);
                    for (int dx = 0; dx < LegacyQuadrantSize; dx++)
                    {
                        sumB += rowTop[startX + LegacyQuadrantSize + dx].B;
                        sumC += rowBot[startX + dx].B;
                    }
                }

                if (sumB > sumC)
                {
                    extractedPayload |= (1UL << bitIndex);
                }
            }
        });

        return extractedPayload;
    }

    private static long? ComputeDHash(Image<Rgba32> source)
    {
        if (source.Width < 32 || source.Height < 32) return null;

        using var tiny = source.Clone(ctx => ctx.Resize(new ResizeOptions
        {
            Size = new SixLabors.ImageSharp.Size(9, 8),
            Mode = ResizeMode.Stretch,
            Sampler = KnownResamplers.Bicubic
        }));

        float minLum = 255f, maxLum = 0f;
        var lum = new float[8, 9];
        tiny.ProcessPixelRows(accessor =>
        {
            for (int y = 0; y < 8; y++)
            {
                var row = accessor.GetRowSpan(y);
                for (int x = 0; x < 9; x++)
                {
                    var p = row[x];
                    float l = 0.299f * p.R + 0.587f * p.G + 0.114f * p.B;
                    lum[y, x] = l;
                    if (l < minLum) minLum = l;
                    if (l > maxLum) maxLum = l;
                }
            }
        });

        // Bỏ qua ảnh màu đơn sắc / trống không có chi tiết
        if (maxLum - minLum < 10f) return null;

        ulong hash = 0;
        int bit = 0;
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++)
            {
                if (lum[y, x] > lum[y, x + 1])
                {
                    hash |= 1UL << bit;
                }
                bit++;
            }
        }

        int ones = BitOperations.PopCount(hash);
        if (ones < 5 || ones > 59) return null;
        return (long)hash;
    }

    private static bool NearColor(Rgba32 a, Rgba32 b, int tol) =>
        Math.Abs(a.R - b.R) <= tol && Math.Abs(a.G - b.G) <= tol && Math.Abs(a.B - b.B) <= tol;

    private static Image<Rgba32>? TrimUniformBorders(Image<Rgba32> image)
    {
        int w = image.Width;
        int h = image.Height;
        if (w < 80 || h < 80) return null;

        // Cắt từ 4 mép ngoài vào trong miễn >= 88% pixel của hàng/cột khớp màu nền góc UI (hoặc khung tối card)
        int top = 0, bottom = h - 1, left = 0, right = w - 1;
        image.ProcessPixelRows(accessor =>
        {
            var cTL = accessor.GetRowSpan(0)[0];
            var cTR = accessor.GetRowSpan(0)[w - 1];
            var cBL = accessor.GetRowSpan(h - 1)[0];
            var cBR = accessor.GetRowSpan(h - 1)[w - 1];
            var cML = accessor.GetRowSpan(h / 2)[Math.Min(w - 1, Math.Max(0, w / 20))];
            var cMR = accessor.GetRowSpan(h / 2)[Math.Max(0, w - 1 - w / 20)];

            bool IsUiBg(Rgba32 p) =>
                NearColor(p, cTL, 24) || NearColor(p, cTR, 24) || NearColor(p, cBL, 24) || NearColor(p, cBR, 24)
                || NearColor(p, cML, 24) || NearColor(p, cMR, 24);

            var rowUniform = new bool[h];
            for (int y = 0; y < h; y++)
            {
                var r = accessor.GetRowSpan(y);
                int flat = 0;
                for (int x = 0; x < w; x++)
                {
                    if (IsUiBg(r[x])) flat++;
                }
                rowUniform[y] = flat >= w * 0.85;
            }

            // Cho phép nhảy qua tối đa 3px đường viền mỏng (border/divider) trước khi dừng
            for (int y = 0; y < h - 48; y++)
            {
                if (rowUniform[y])
                {
                    top = y + 1;
                }
                else if (y + 3 < h - 48 && (rowUniform[y + 1] || rowUniform[y + 2] || rowUniform[y + 3]))
                {
                    continue;
                }
                else
                {
                    break;
                }
            }

            for (int y = h - 1; y > top + 48; y--)
            {
                if (rowUniform[y])
                {
                    bottom = y - 1;
                }
                else if (y - 3 > top + 48 && (rowUniform[y - 1] || rowUniform[y - 2] || rowUniform[y - 3]))
                {
                    continue;
                }
                else
                {
                    break;
                }
            }

            int yBandStart = Math.Max(top, h / 5);
            int yBandEnd = Math.Min(bottom, h - h / 5);
            if (yBandEnd - yBandStart < 32)
            {
                yBandStart = top;
                yBandEnd = bottom;
            }
            int spanLen = yBandEnd - yBandStart + 1;
            var colUniform = new bool[w];
            for (int x = 0; x < w; x++)
            {
                int flat = 0;
                for (int y = yBandStart; y <= yBandEnd; y++)
                {
                    if (IsUiBg(accessor.GetRowSpan(y)[x])) flat++;
                }
                colUniform[x] = flat >= spanLen * 0.85;
            }

            for (int x = 0; x < w - 48; x++)
            {
                if (colUniform[x])
                {
                    left = x + 1;
                }
                else if (x + 3 < w - 48 && (colUniform[x + 1] || colUniform[x + 2] || colUniform[x + 3]))
                {
                    continue;
                }
                else
                {
                    break;
                }
            }

            for (int x = w - 1; x > left + 48; x--)
            {
                if (colUniform[x])
                {
                    right = x - 1;
                }
                else if (x - 3 > left + 48 && (colUniform[x - 1] || colUniform[x - 2] || colUniform[x - 3]))
                {
                    continue;
                }
                else
                {
                    break;
                }
            }
        });

        int cropW = right - left + 1;
        int cropH = bottom - top + 1;

        if ((left == 0 && top == 0 && right == w - 1 && bottom == h - 1)
            || cropW < 48 || cropH < 48
            || cropW < w / 5 || cropH < h / 5)
        {
            return null;
        }

        return image.Clone(ctx => ctx.Crop(new Rectangle(left, top, cropW, cropH)));
    }

    /// <summary>
    /// Tạo lớp bảo vệ Moiré Anti-capture và watermark mờ định danh
    /// </summary>
    public async Task<Stream> ApplyVisibleSecurityOverlayAsync(
        Stream sourceImageStream,
        string creatorName,
        string receiptToken,
        bool applyMoirePattern = true,
        CancellationToken ct = default)
    {
        sourceImageStream.Position = 0;
        using var image = await Image.LoadAsync<Rgba32>(sourceImageStream, ct);

        int width = image.Width;
        int height = image.Height;

        // 1. Nếu bật Moiré Pattern: tạo lưới điểm vi mô sub-pixel can thiệp ống kính camera
        if (applyMoirePattern)
        {
            image.ProcessPixelRows(accessor =>
            {
                for (int y = 0; y < height; y += 4)
                {
                    var row = accessor.GetRowSpan(y);
                    for (int x = 0; x < width; x += 4)
                    {
                        // Thay đổi vi mô mức sáng rất nhẹ (không thấy bằng mắt, nhưng gây nhiễu camera CMOS)
                        ref var pixel = ref row[x];
                        pixel.R = (byte)Math.Clamp(pixel.R ^ 0x03, 0, 255);
                        pixel.G = (byte)Math.Clamp(pixel.G ^ 0x03, 0, 255);
                        pixel.B = (byte)Math.Clamp(pixel.B ^ 0x03, 0, 255);
                    }
                }
            });
        }

        // 2. Vẽ chữ watermark mờ lặp lại trên ảnh (tự đo chiều rộng chữ để không đè nhau, bóng nhẹ đọc được trên cả nền trắng và tối)
        float fontSize = Math.Clamp(Math.Min(width, height) / 42f, 12f, 19f);
        FontFamily? selectedFamily = null;
        if (SystemFonts.TryGet("Arial", out var arialFamily))
        {
            selectedFamily = arialFamily;
        }
        else
        {
            foreach (var family in SystemFonts.Collection.Families)
            {
                selectedFamily = family;
                break;
            }
        }

        if (selectedFamily is { } familyRef)
        {
            string watermarkText = creatorName.StartsWith("Dillustration", StringComparison.OrdinalIgnoreCase)
                ? creatorName
                : $"Dillustration • © {creatorName}";

            var font = familyRef.CreateFont(fontSize, FontStyle.Bold);
            var measured = TextMeasurer.MeasureSize(watermarkText, new TextOptions(font));
            float maxLabelWidth = Math.Max(width, height) * 0.65f;
            if (measured.Width > maxLabelWidth && measured.Width > 0)
            {
                fontSize = Math.Max(10f, fontSize * (maxLabelWidth / measured.Width));
                font = familyRef.CreateFont(fontSize, FontStyle.Bold);
                measured = TextMeasurer.MeasureSize(watermarkText, new TextOptions(font));
            }

            int stepX = Math.Max(260, (int)Math.Ceiling(measured.Width + fontSize * 5.5f));
            int stepY = Math.Max(130, (int)Math.Ceiling(fontSize * 7.5f));

            var shadowColor = new Color(new Rgba32(0, 0, 0, 30));
            var textColor = new Color(new Rgba32(255, 255, 255, 42));

            image.Mutate(ctx =>
            {
                int row = 0;
                for (int y = -height / 4; y < height + stepY; y += stepY, row++)
                {
                    int xOffset = (row % 2 == 0) ? -stepX / 2 : 0;
                    for (int x = xOffset; x < width + stepX; x += stepX)
                    {
                        var options = new DrawingOptions
                        {
                            Transform = Matrix3x2.CreateRotation((float)(-24 * Math.PI / 180), new Vector2(x, y))
                        };
                        ctx.DrawText(options, watermarkText, font, shadowColor, new PointF(x + 1f, y + 1f));
                        ctx.DrawText(options, watermarkText, font, textColor, new PointF(x, y));
                    }
                }
            });
        }

        var outputStream = new MemoryStream();
        await image.SaveAsPngAsync(outputStream, ct);
        outputStream.Position = 0;
        return outputStream;
    }

    public async Task<OrbFeatureProfile?> ExtractOrbProfileAsync(
        Stream imageStream,
        CancellationToken ct = default)
    {
        if (imageStream.CanSeek)
        {
            imageStream.Position = 0;
        }
        using var ms = new MemoryStream();
        await imageStream.CopyToAsync(ms, ct);
        var bytes = ms.ToArray();
        if (bytes.Length == 0) return null;

        using var decoded = Cv2.ImDecode(bytes, ImreadModes.Grayscale);
        Mat? gray = null;
        try
        {
            if (!decoded.Empty())
            {
                gray = decoded.Clone();
            }
            else
            {
                ms.Position = 0;
                using var img = await Image.LoadAsync<Rgba32>(ms, ct);
                using var pngStream = new MemoryStream();
                await img.SaveAsPngAsync(pngStream, ct);
                gray = Cv2.ImDecode(pngStream.ToArray(), ImreadModes.Grayscale);
            }

            if (gray is null || gray.Empty() || gray.Width < 48 || gray.Height < 48)
                return null;

            int longest = Math.Max(gray.Width, gray.Height);
            if (longest > 1024)
            {
                double scale = 1024.0 / longest;
                using var resized = new Mat();
                Cv2.Resize(gray, resized, new OpenCvSharp.Size(
                    Math.Max(48, (int)Math.Round(gray.Width * scale)),
                    Math.Max(48, (int)Math.Round(gray.Height * scale))), 0, 0, InterpolationFlags.Area);
                gray.Dispose();
                gray = resized.Clone();
            }

            using var sift = OpenCvSharp.Features2D.SIFT.Create(nFeatures: 1600, contrastThreshold: 0.025, edgeThreshold: 12);
            using var descriptors = new Mat();
            sift.DetectAndCompute(gray, null, out var keypoints, descriptors);

            if (keypoints.Length < 8 || descriptors.Empty())
                return null;

            int rows = descriptors.Rows;
            int cols = descriptors.Cols;
            var descData = new float[rows * cols];
            System.Runtime.InteropServices.Marshal.Copy(descriptors.Data, descData, 0, descData.Length);

            var kpXy = new float[keypoints.Length * 2];
            for (int i = 0; i < keypoints.Length; i++)
            {
                kpXy[i * 2] = keypoints[i].Pt.X;
                kpXy[i * 2 + 1] = keypoints[i].Pt.Y;
            }

            // Tính lược đồ màu 24-bin từ MemoryStream đã buffer (tránh seek trên stream không hỗ trợ CanSeek)
            ms.Position = 0;
            using var imgForColor = await Image.LoadAsync<Rgba32>(ms, ct);
            var colorHist = ComputeColorHistogram(imgForColor);

            return new OrbFeatureProfile(descData, rows, cols, kpXy, colorHist);
        }
        finally
        {
            gray?.Dispose();
        }
    }

    public (bool IsMatch, int Inliers, int GoodMatches) MatchOrbProfiles(
        OrbFeatureProfile query,
        OrbFeatureProfile candidate)
    {
        if (query.KeypointCount < 8 || candidate.KeypointCount < 8 || query.DescriptorCols != candidate.DescriptorCols)
            return (false, 0, 0);

        // Không chặn cứng bằng colorSim trước khi chạy SIFT vì ảnh chụp màn hình qua điện thoại
        // thường dính viền trắng trình duyệt, ánh sáng lóa hoặc lệch cân bằng trắng khiến lược đồ màu toàn ảnh khác xa tranh gốc.
        float colorSim = CosineSimilarity(query.ColorHistogram, candidate.ColorHistogram);

        using var queryDesc = Mat.FromPixelData(query.KeypointCount, query.DescriptorCols, MatType.CV_32FC1, query.DescriptorData);
        using var candDesc = Mat.FromPixelData(candidate.KeypointCount, candidate.DescriptorCols, MatType.CV_32FC1, candidate.DescriptorData);
        using var matcher = new BFMatcher(NormTypes.L2, crossCheck: false);

        var knnMatches = matcher.KnnMatch(queryDesc, candDesc, k: 2);
        var goodMatches = new List<DMatch>();
        foreach (var pair in knnMatches)
        {
            if (pair.Length >= 2 && pair[0].Distance < 0.76f * pair[1].Distance)
            {
                goodMatches.Add(pair[0]);
            }
        }

        if (goodMatches.Count < 8)
            return (false, 0, goodMatches.Count);

        var srcPts = new Point2f[goodMatches.Count];
        var dstPts = new Point2f[goodMatches.Count];
        for (int i = 0; i < goodMatches.Count; i++)
        {
            var m = goodMatches[i];
            srcPts[i] = new Point2f(query.KeypointXY[m.QueryIdx * 2], query.KeypointXY[m.QueryIdx * 2 + 1]);
            dstPts[i] = new Point2f(candidate.KeypointXY[m.TrainIdx * 2], candidate.KeypointXY[m.TrainIdx * 2 + 1]);
        }

        using var srcMat = InputArray.Create(srcPts);
        using var dstMat = InputArray.Create(dstPts);
        using var mask = new Mat();
        using var homography = Cv2.FindHomography(srcMat, dstMat, HomographyMethods.Ransac, 5.0, mask);

        if (homography.Empty() || mask.Empty() || homography.Rows != 3 || homography.Cols != 3)
            return (false, 0, goodMatches.Count);

        double h00 = homography.At<double>(0, 0);
        double h01 = homography.At<double>(0, 1);
        double h10 = homography.At<double>(1, 0);
        double h11 = homography.At<double>(1, 1);
        double det2x2 = h00 * h11 - h01 * h10;
        if (det2x2 < 0.02 || det2x2 > 50.0)
            return (false, 0, goodMatches.Count);

        float minDstX = float.MaxValue, maxDstX = float.MinValue;
        float minDstY = float.MaxValue, maxDstY = float.MinValue;
        int inliers = 0;
        for (int i = 0; i < mask.Rows; i++)
        {
            if (mask.At<byte>(i) != 0)
            {
                inliers++;
                var p = dstPts[i];
                if (p.X < minDstX) minDstX = p.X;
                if (p.X > maxDstX) maxDstX = p.X;
                if (p.Y < minDstY) minDstY = p.Y;
                if (p.Y > maxDstY) maxDstY = p.Y;
            }
        }

        if (inliers < 8)
            return (false, inliers, goodMatches.Count);

        float spread = MathF.Max(maxDstX - minDstX, maxDstY - minDstY);
        if (spread < 24f)
            return (false, inliers, goodMatches.Count);

        double inlierRatio = (double)inliers / goodMatches.Count;
        bool isMatch = inliers >= 14
            || (inliers >= 9 && inlierRatio >= 0.35)
            || (inliers >= 8 && inlierRatio >= 0.50 && colorSim >= 0.40f);
        return (isMatch, inliers, goodMatches.Count);
    }

    private static float[] ComputeColorHistogram(Image<Rgba32> source)
    {
        using var thumb = source.Clone(ctx => ctx.Resize(new SixLabors.ImageSharp.Size(48, 48)));
        var bins = new float[24];
        int total = 48 * 48;
        thumb.ProcessPixelRows(accessor =>
        {
            for (int y = 0; y < 48; y++)
            {
                var row = accessor.GetRowSpan(y);
                for (int x = 0; x < 48; x++)
                {
                    var p = row[x];
                    bins[p.R / 32] += 1f;
                    bins[8 + p.G / 32] += 1f;
                    bins[16 + p.B / 32] += 1f;
                }
            }
        });
        for (int i = 0; i < bins.Length; i++) bins[i] /= total;
        return bins;
    }

    private static float CosineSimilarity(float[] a, float[] b)
    {
        if (a.Length != b.Length || a.Length == 0) return 0f;
        float dot = 0f, normA = 0f, normB = 0f;
        for (int i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            normA += a[i] * a[i];
            normB += b[i] * b[i];
        }
        float denom = MathF.Sqrt(normA) * MathF.Sqrt(normB);
        return denom > 1e-6f ? dot / denom : 0f;
    }
}
