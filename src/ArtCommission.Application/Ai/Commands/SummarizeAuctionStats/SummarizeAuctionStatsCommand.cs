using ArtCommission.Application.Ai.Common;
using MediatR;
using Microsoft.Extensions.Logging;

namespace ArtCommission.Application.Ai.Commands.SummarizeAuctionStats;

/// <summary>Bản tóm tắt & nhận xét của AI về số liệu đấu giá toàn hệ thống (admin).</summary>
public sealed record AuctionAiSummaryDto(
    string Summary,
    string? ModelVersion,
    DateTimeOffset GeneratedAt
);

/// <summary>
/// Nhờ AI tóm tắt + nhận xét bảng số liệu đấu giá của admin.
/// Phía client chỉ gọi endpoint này 1 lần mỗi ngày (cache localStorage theo ngày).
/// </summary>
public sealed record SummarizeAuctionStatsCommand(string StatsText)
    : IRequest<(bool Success, AuctionAiSummaryDto? Data, string[] Errors)>;

public sealed class SummarizeAuctionStatsCommandHandler
    : IRequestHandler<SummarizeAuctionStatsCommand, (bool, AuctionAiSummaryDto?, string[])>
{
    private const int MinStatsLength = 20;
    private const int MaxStatsLength = 6000;
    private const int MaxOutputTokens = 900;

    private const string SystemInstruction =
        "Bạn là trợ lý phân tích vận hành sàn đấu giá tranh Dillustration. " +
        "Bạn nhận được bảng số liệu tổng hợp toàn hệ thống (phiên đấu giá, doanh thu, lượt đặt giá, " +
        "phiên ế, khiếu nại giao nhận, ký quỹ đóng băng...). " +
        "Hãy trả lời bằng tiếng Việt, ngắn gọn (tối đa ~200 từ), chỉ dùng số liệu được cung cấp, không bịa thêm. " +
        "Cấu trúc bắt buộc:\n" +
        "TÓM TẮT: 2-3 câu nêu bức tranh chung.\n" +
        "NHẬN XÉT:\n" +
        "- 3-5 gạch đầu dòng nêu điểm đáng chú ý (phiên không ai đấu, tỉ lệ bán được, khiếu nại/ký quỹ đóng băng, " +
        "xu hướng doanh thu theo tháng) kèm gợi ý hành động cụ thể cho admin.";

    private readonly IAiChatClient _aiChatClient;
    private readonly ILogger<SummarizeAuctionStatsCommandHandler> _logger;

    public SummarizeAuctionStatsCommandHandler(
        IAiChatClient aiChatClient,
        ILogger<SummarizeAuctionStatsCommandHandler> logger)
    {
        _aiChatClient = aiChatClient;
        _logger = logger;
    }

    public async Task<(bool, AuctionAiSummaryDto?, string[])> Handle(
        SummarizeAuctionStatsCommand request,
        CancellationToken cancellationToken)
    {
        var statsText = (request.StatsText ?? string.Empty).Trim();
        if (statsText.Length < MinStatsLength)
        {
            return (false, null, ["Chưa có đủ số liệu để AI phân tích."]);
        }
        if (statsText.Length > MaxStatsLength)
        {
            statsText = statsText[..MaxStatsLength];
        }

        var result = await _aiChatClient.CompleteAsync(
            systemInstruction: SystemInstruction,
            history: [],
            userMessage: statsText,
            cancellationToken: cancellationToken,
            maxOutputTokens: MaxOutputTokens);

        if (!result.Success || string.IsNullOrWhiteSpace(result.Content))
        {
            _logger.LogWarning(
                "AI không tóm tắt được số liệu đấu giá: {Error}",
                result.Error ?? "empty response");
            return (false, null, [result.Error ?? "AI tạm thời không khả dụng, thử lại sau nhé."]);
        }

        return (true, new AuctionAiSummaryDto(
            Summary: result.Content.Trim(),
            ModelVersion: result.ModelVersion,
            GeneratedAt: DateTimeOffset.UtcNow), []);
    }
}
