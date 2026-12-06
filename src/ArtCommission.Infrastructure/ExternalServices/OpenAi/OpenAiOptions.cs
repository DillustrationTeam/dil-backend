namespace ArtCommission.Infrastructure.ExternalServices.OpenAi;

/// <summary>
/// Cấu hình OpenAI Images API. Bind từ section "OpenAi" trong configuration.
///
/// Key KHÔNG để trong appsettings.json — đọc từ biến môi trường <c>OpenAi__ApiKey</c>
/// (Render) hoặc <c>dotnet user-secrets</c> (local). Không có key ⇒ <see cref="FakeAiImageClient"/>
/// được đăng ký thay thế, không gọi OpenAI thật.
/// </summary>
public class OpenAiOptions
{
    public const string SectionName = "OpenAi";

    /// <summary>Khoá API OpenAI (dạng sk-...).</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Model sinh ảnh. OpenAI đã tắt gpt-image-1-mini ngày 01/12/2026 (request trả lỗi
    /// "does not exist"); thay bằng gpt-image-2.6-flare — bản "fast image generation"
    /// theo trang Deprecations của OpenAI. Đổi qua biến môi trường <c>OpenAi__ImageModel</c>.
    /// </summary>
    public string ImageModel { get; set; } = "gpt-image-2.6-flare";

    /// <summary>
    /// Tham số <c>complexity</c> của dòng gpt-image-2.6 (low | medium | high; bỏ trống thì
    /// OpenAI mặc định high). Ảnh phác thảo bố cục chỉ cần nét thô nên dùng low cho nhanh.
    /// Để trống (<c>OpenAi__ImageComplexity=</c>) thì không gửi tham số này.
    /// </summary>
    public string? ImageComplexity { get; set; } = "low";

    public string BaseUrl { get; set; } = "https://api.openai.com/v1";

    public int TimeoutSeconds { get; set; } = 90;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey);
}
