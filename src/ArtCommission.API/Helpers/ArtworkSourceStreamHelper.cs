using System.Net;
using System.Net.Sockets;
using Amazon.S3;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace ArtCommission.API.Helpers;

internal static class ArtworkSourceStreamHelper
{
    private static readonly HttpClient IpV4HttpClient = CreateIpV4HttpClient();

    private static HttpClient CreateIpV4HttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(8),
            ConnectCallback = async (context, cancellationToken) =>
            {
                var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken);
                var ordered = addresses
                    .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
                    .ToArray();

                Exception? lastEx = null;
                foreach (var addr in ordered)
                {
                    var socket = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                    {
                        NoDelay = true
                    };
                    try
                    {
                        await socket.ConnectAsync(new IPEndPoint(addr, context.DnsEndPoint.Port), cancellationToken);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception ex)
                    {
                        socket.Dispose();
                        lastEx = ex;
                    }
                }

                throw lastEx ?? new SocketException((int)SocketError.HostNotFound);
            }
        };

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; DillustrationAPI/1.0)");
        return client;
    }
    public static async Task<Stream?> LoadSourceImageStreamAsync(
        string sourceUrl,
        IHttpClientFactory httpClientFactory,
        IWebHostEnvironment env,
        IConfiguration config,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sourceUrl)) return null;

        if (sourceUrl.StartsWith("/", StringComparison.Ordinal))
        {
            var trimmed = sourceUrl.TrimStart('/');
            if (trimmed.StartsWith("demo-uploads/public/", StringComparison.OrdinalIgnoreCase))
            {
                var relKey = trimmed["demo-uploads/public/".Length..];
                var localFile = ResolveDemoUploadPublicFile(relKey, config);
                if (localFile is not null) return File.OpenRead(localFile);
            }

            var publicBase = (config["Storage:PublicBasePath"] ?? "/uploads").Trim('/');
            if (!string.IsNullOrEmpty(publicBase) && trimmed.StartsWith(publicBase + "/", StringComparison.OrdinalIgnoreCase))
            {
                var localRoot = config["Storage:LocalRootPath"] ?? Path.Combine(env.ContentRootPath, "uploads");
                var relUpload = trimmed[(publicBase.Length + 1)..];
                var fullRoot = Path.GetFullPath(localRoot) + Path.DirectorySeparatorChar;
                var uploadFile = Path.GetFullPath(Path.Combine(fullRoot, relUpload.Replace('/', Path.DirectorySeparatorChar)));
                if (uploadFile.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(uploadFile))
                    return File.OpenRead(uploadFile);
            }

            var wwwrootPath = Path.Combine(env.ContentRootPath, "wwwroot", trimmed.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(wwwrootPath)) return File.OpenRead(wwwrootPath);

            var frontendPublic = Path.GetFullPath(Path.Combine(
                env.ContentRootPath, "..", "..", "..", "dil-frontend", "public", trimmed.Replace('/', Path.DirectorySeparatorChar)));
            if (File.Exists(frontendPublic)) return File.OpenRead(frontendPublic);

            // Trong Docker/VPS không có thư mục ../dil-frontend/public cục bộ: thử tải từ origin Frontend đã cấu hình.
            var frontendOrigin = (config["Cors:AllowedOrigins"] ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault(o => o.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    && !o.Contains("sslip.io", StringComparison.OrdinalIgnoreCase)
                    && !o.Contains("nip.io", StringComparison.OrdinalIgnoreCase))
                ?? "https://dil-frontend.onrender.com";

            sourceUrl = $"{frontendOrigin.TrimEnd('/')}/{trimmed}";
        }

        if (!Uri.TryCreate(sourceUrl, UriKind.Absolute, out var uri))
        {
            // Private storage key (vd: artworks-master/{userId}/{masterId}.png) -> đọc từ local private hoặc R2 PrivateBucket.
            var localPrivate = ResolveDemoUploadPrivateFile(sourceUrl, config);
            if (localPrivate is not null) return File.OpenRead(localPrivate);

            var r2PrivateStream = await TryLoadFromR2PrivateBucketAsync(sourceUrl, config, ct);
            if (r2PrivateStream is not null) return r2PrivateStream;

            return null;
        }

        if (uri is not null)
        {
            if (uri.AbsolutePath.StartsWith("/demo-uploads/public/", StringComparison.OrdinalIgnoreCase))
            {
                var relKey = Uri.UnescapeDataString(uri.AbsolutePath["/demo-uploads/public/".Length..]);
                var localFile = ResolveDemoUploadPublicFile(relKey, config);
                if (localFile is not null) return File.OpenRead(localFile);
            }

            // Đọc thẳng từ Cloudflare R2 qua S3 API nội bộ (vượt qua lỗi chặn tên miền *.r2.dev ở một số nhà mạng VN / IPv6 VPS)
            if (uri.Host.EndsWith(".r2.dev", StringComparison.OrdinalIgnoreCase))
            {
                var r2Stream = await TryLoadFromR2BucketAsync(uri, config, ct);
                if (r2Stream is not null) return r2Stream;
            }

            try
            {
                using var resp = await IpV4HttpClient.GetAsync(uri, ct);
                if (!resp.IsSuccessStatusCode) return null;
                var ms = new MemoryStream();
                await resp.Content.CopyToAsync(ms, ct);
                ms.Position = 0;
                return ms;
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    private static async Task<Stream?> TryLoadFromR2BucketAsync(Uri uri, IConfiguration config, CancellationToken ct)
    {
        var accountId = config["CloudflareR2:AccountId"];
        var accessKey = config["CloudflareR2:AccessKeyId"];
        var secretKey = config["CloudflareR2:SecretAccessKey"];
        var publicBucket = config["CloudflareR2:PublicBucket"] ?? "dil-art-public";

        if (string.IsNullOrWhiteSpace(accountId)
            || accountId.StartsWith("REPLACE", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(accessKey)
            || string.IsNullOrWhiteSpace(secretKey))
        {
            return null;
        }

        var objectKey = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
        if (string.IsNullOrWhiteSpace(objectKey))
        {
            return null;
        }

        try
        {
            var s3Config = new AmazonS3Config
            {
                ServiceURL = $"https://{accountId}.r2.cloudflarestorage.com",
                AuthenticationRegion = "auto",
                Timeout = TimeSpan.FromSeconds(15)
            };
            using var s3 = new AmazonS3Client(accessKey, secretKey, s3Config);
            using var response = await s3.GetObjectAsync(publicBucket, objectKey, ct);
            var ms = new MemoryStream();
            await response.ResponseStream.CopyToAsync(ms, ct);
            ms.Position = 0;
            return ms;
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveDemoUploadPublicFile(string relativeKey, IConfiguration config)
    {
        var root = config["LocalStorage:RootPath"]
            ?? Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "demo-uploads");
        var publicRoot = Path.GetFullPath(Path.Combine(root, "public")) + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(Path.Combine(publicRoot, relativeKey.Replace('/', Path.DirectorySeparatorChar)));
        if (candidate.StartsWith(publicRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(candidate))
        {
            return candidate;
        }
        return null;
    }

    private static string? ResolveDemoUploadPrivateFile(string relativeKey, IConfiguration config)
    {
        var root = config["LocalStorage:RootPath"]
            ?? Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "demo-uploads");
        var privateRoot = Path.GetFullPath(Path.Combine(root, "private")) + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(Path.Combine(privateRoot, relativeKey.Replace('/', Path.DirectorySeparatorChar)));
        if (candidate.StartsWith(privateRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(candidate))
        {
            return candidate;
        }
        return null;
    }

    private static async Task<Stream?> TryLoadFromR2PrivateBucketAsync(string objectKey, IConfiguration config, CancellationToken ct)
    {
        var accountId = config["CloudflareR2:AccountId"];
        var accessKey = config["CloudflareR2:AccessKeyId"];
        var secretKey = config["CloudflareR2:SecretAccessKey"];
        var privateBucket = config["CloudflareR2:PrivateBucket"] ?? "dil-art-private-vault";

        if (string.IsNullOrWhiteSpace(accountId)
            || accountId.StartsWith("REPLACE", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(accessKey)
            || string.IsNullOrWhiteSpace(secretKey)
            || string.IsNullOrWhiteSpace(objectKey))
        {
            return null;
        }

        try
        {
            var s3Config = new AmazonS3Config
            {
                ServiceURL = $"https://{accountId}.r2.cloudflarestorage.com",
                AuthenticationRegion = "auto",
                Timeout = TimeSpan.FromSeconds(15)
            };
            using var s3 = new AmazonS3Client(accessKey, secretKey, s3Config);
            using var response = await s3.GetObjectAsync(privateBucket, objectKey.TrimStart('/'), ct);
            var ms = new MemoryStream();
            await response.ResponseStream.CopyToAsync(ms, ct);
            ms.Position = 0;
            return ms;
        }
        catch
        {
            return null;
        }
    }
}
