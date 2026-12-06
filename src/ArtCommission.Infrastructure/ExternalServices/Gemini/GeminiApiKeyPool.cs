using System.Collections.Concurrent;
using Microsoft.Extensions.Options;

namespace ArtCommission.Infrastructure.ExternalServices.Gemini;

/// <summary>
/// Quản lý xoay vòng nhiều Gemini API Key (Round-Robin + Cooldown khi dính 429).
///
/// VÌ SAO CẦN:
/// - Gói Gemini Free Tier giới hạn RPM/RPD rất thấp theo từng Google Cloud Project (~10–15 RPM).
/// - Toàn bộ Chatbot (có multi-round tool calling), Dịch dự phòng, Quét tranh kiểm duyệt và
///   Gợi ý metadata đều gọi Gemini. Khi gom nhiều key từ các project khác nhau vào pool:
///   1. Lượt gọi bình thường được rải đều (Round-Robin) qua các key khỏe mạnh.
///   2. Hễ 1 key chạm 429 (TooManyRequests), key đó bị tạm cách ly (cooldown 60s hoặc theo
///      Retry-After header) và request hiện tại lập tức nhảy sang key tiếp theo mà không phải chờ.
/// </summary>
public sealed class GeminiApiKeyPool
{
    private readonly GeminiOptions _options;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _cooldownUntil = new(StringComparer.Ordinal);
    private int _cursor = -1;

    public GeminiApiKeyPool(IOptions<GeminiOptions> options)
    {
        _options = options.Value;
    }

    public int KeyCount => _options.ResolveApiKeys().Count;

    /// <summary>
    /// Trả về danh sách các key theo thứ tự ưu tiên cho 1 lượt gọi:
    /// - Các key đang khỏe mạnh đứng đầu (xoay vòng Round-Robin giữa các request).
    /// - Các key đang trong thời gian cooldown 429 xếp cuối (ưu tiên key sắp hết hạn phạt trước)
    ///   làm phương án vét cạn nếu tất cả key đều đang bị giới hạn.
    /// </summary>
    public IReadOnlyList<string> GetOrderedKeys()
    {
        var keys = _options.ResolveApiKeys();
        if (keys.Count <= 1)
        {
            return keys;
        }

        var now = DateTimeOffset.UtcNow;
        var start = (int)((uint)Interlocked.Increment(ref _cursor) % (uint)keys.Count);

        var healthy = new List<string>(keys.Count);
        List<(string Key, DateTimeOffset Until)>? cooling = null;

        for (var i = 0; i < keys.Count; i++)
        {
            var key = keys[(start + i) % keys.Count];

            if (_cooldownUntil.TryGetValue(key, out var until))
            {
                if (until > now)
                {
                    cooling ??= [];
                    cooling.Add((key, until));
                    continue;
                }

                _cooldownUntil.TryRemove(key, out _);
            }

            healthy.Add(key);
        }

        if (cooling is { Count: > 0 })
        {
            cooling.Sort(static (a, b) => a.Until.CompareTo(b.Until));
            foreach (var item in cooling)
            {
                healthy.Add(item.Key);
            }
        }

        return healthy;
    }

    public void MarkRateLimited(string apiKey, TimeSpan? retryAfter = null)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return;
        }

        var defaultCooldown = TimeSpan.FromSeconds(Math.Clamp(_options.RateLimitCooldownSeconds, 5, 300));
        var duration = retryAfter is { TotalSeconds: > 0 }
            ? TimeSpan.FromSeconds(Math.Clamp(retryAfter.Value.TotalSeconds, 5, 300))
            : defaultCooldown;

        _cooldownUntil[apiKey] = DateTimeOffset.UtcNow.Add(duration);
    }

    public void MarkHealthy(string apiKey)
    {
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            _cooldownUntil.TryRemove(apiKey, out _);
        }
    }

    /// <summary>Che khoá trước khi ghi log (chỉ giữ 4 ký tự cuối để biết đang xoay sang key nào).</summary>
    public static string Mask(string apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Length <= 6)
        {
            return "***";
        }

        return $"***{apiKey[^4..]}";
    }
}
