using ArtCommission.Application.Auction.Common;
using ArtCommission.Application.Auction.DTOs;
using ArtCommission.Application.Auction.Risk;
using ArtCommission.Application.Common.Interfaces;
using ArtCommission.Application.Notifications.Common;
using ArtCommission.Application.Payment.Common;
using ArtCommission.Domain.Entities.Auction;
using ArtCommission.Domain.Enums;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using INotificationPublisher = ArtCommission.Application.Notifications.Common.INotificationPublisher;

namespace ArtCommission.Application.Auction.Commands.PlaceBid;

/// <summary>UC32 — đặt giá thường hoặc đăng ký/thay trần proxy-bid trong một transaction.</summary>
public record PlaceBidCommand(
    Guid UserId,
    Guid AuctionId,
    decimal Amount,
    bool IsAuto = false,
    decimal? MaxAutoBid = null
) : IRequest<(bool Success, PlaceBidResultDto? Data, string[] Errors, AuctionBidConflictDto? Conflict)>;

public class PlaceBidCommandValidator : AbstractValidator<PlaceBidCommand>
{
    public PlaceBidCommandValidator()
    {
        RuleFor(x => x.AuctionId).NotEmpty().WithMessage("Thiếu mã phiên đấu giá.");
        RuleFor(x => x.Amount)
            .GreaterThan(0)
            .When(x => !x.IsAuto)
            .WithMessage("Số tiền đặt giá phải lớn hơn 0.");
        RuleFor(x => x.MaxAutoBid)
            .NotNull()
            .GreaterThan(0)
            .When(x => x.IsAuto)
            .WithMessage("Đặt giá tự động phải kèm trần giá lớn hơn 0.");
    }
}

public sealed class PlaceBidCommandHandler
    : IRequestHandler<PlaceBidCommand, (bool Success, PlaceBidResultDto? Data, string[] Errors, AuctionBidConflictDto? Conflict)>
{
    private static readonly TimeSpan AntiSnipeWindow = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Trần thời lượng của một phiên, phải khớp <c>CreateAuctionCommand.MaximumDurationDays</c>.
    /// Dùng làm mốc chặn trên cho việc gia hạn anti-snipe.
    /// </summary>
    private const int MaxAuctionDurationDays = 30;
    private const int MaxLimit = 100;

    private readonly IApplicationDbContext _db;
    private readonly IAuctionMoneyService _moneyService;
    private readonly INotificationPublisher _notifications;
    private readonly IAuctionRealtimePublisher _realtime;
    private readonly IAuctionLifecycleNotifier _lifecycleNotifier;
    private readonly IAuctionSettlementService _settlementService;
    private readonly IWalletService _walletService;
    private readonly IRiskEngine _riskEngine;
    private readonly Recommendation.IInterestProfileBuilder _interestProfiles;
    private readonly ILogger<PlaceBidCommandHandler> _logger;

    public PlaceBidCommandHandler(
        IApplicationDbContext db,
        IAuctionMoneyService moneyService,
        INotificationPublisher notifications,
        IAuctionRealtimePublisher realtime,
        IAuctionLifecycleNotifier lifecycleNotifier,
        IAuctionSettlementService settlementService,
        IWalletService walletService,
        IRiskEngine riskEngine,
        Recommendation.IInterestProfileBuilder interestProfiles,
        ILogger<PlaceBidCommandHandler> logger)
    {
        _db = db;
        _moneyService = moneyService;
        _notifications = notifications;
        _realtime = realtime;
        _lifecycleNotifier = lifecycleNotifier;
        _settlementService = settlementService;
        _walletService = walletService;
        _riskEngine = riskEngine;
        _interestProfiles = interestProfiles;
        _logger = logger;
    }

    public async Task<(bool Success, PlaceBidResultDto? Data, string[] Errors, AuctionBidConflictDto? Conflict)> Handle(
        PlaceBidCommand request,
        CancellationToken cancellationToken)
    {
        var validation = new PlaceBidCommandValidator().Validate(request);
        if (!validation.IsValid)
        {
            return (false, null, validation.Errors.Select(e => e.ErrorMessage).ToArray(), null);
        }

        // Buy-now is a hard ceiling, and it is handled BEFORE the bid transaction opens:
        // touching the ceiling is not a bid, it is an immediate purchase, and the settlement
        // must commit on its own. Keeping it inside the bid transaction rolled the purchase back.
        var ceilingProbe = await _db.Auctions.FirstOrDefaultAsync(
            a => a.Id == request.AuctionId && !a.IsDeleted, cancellationToken);

        // Auto-bid chỉ đăng ký trần, chưa đặt giá — trần chạm giá mua ngay cũng chưa chốt
        // buy-now; chỉ lượt đặt giá thường bằng/qua giá mua ngay mới mua ngay.
        if (!request.IsAuto
            && ceilingProbe is { Status: AuctionStatus.Active, BuyNowPrice: { } ceilingPrice }
            && ceilingPrice > 0m
            && ceilingProbe.EndAt > DateTimeOffset.UtcNow
            && ceilingProbe.SellerId != request.UserId)
        {
            var ceilingRequest = request.Amount;

            if (ceilingRequest >= ceilingPrice)
            {
                // Transaction RIÊNG bao trọn việc chốt phiên: SettleBuyNowAsync ghi ví người
                // mua, ví người bán, escrow và quyền sở hữu bằng nhiều SaveChanges độc lập.
                // Không bọc transaction thì lỗi giữa đường để lại trạng thái "tiền đã trừ mà
                // tranh chưa chuyển chủ". (Vẫn tách khỏi transaction của nhánh bid thường vì
                // gộp vào đó thì lệnh mua bị rollback.)
                await using var ceilingTx = await _db.Database.BeginTransactionAsync(cancellationToken);

                var (settled, settleResult, settleErrors) = await _settlementService.SettleBuyNowAsync(
                    ceilingProbe, request.UserId, ceilingPrice, cancellationToken);

                if (!settled || settleResult is null)
                {
                    await ceilingTx.RollbackAsync(cancellationToken);
                    return (false, null, settleErrors, null);
                }

                await ceilingTx.CommitAsync(cancellationToken);

                _logger.LogInformation(
                    "Bid reached the buy-now ceiling of auction {AuctionId}: settled at {Price} for bidder {BidderId}.",
                    ceilingProbe.Id, ceilingPrice, request.UserId);

                // The purchase already moved money out of the buyer wallet: report the real
                // balance, an empty snapshot made the UI show a zero balance after a successful buy.
                var buyerWallet = await _walletService.FindWalletAsync(request.UserId, cancellationToken);

                return (true,
                    new PlaceBidResultDto(
                        new BidDto(
                            BidId: Guid.Empty,
                            AuctionId: settleResult.AuctionId,
                            BidderId: request.UserId,
                            BidderFullName: null,
                            Bidder: null,
                            Amount: ceilingPrice,
                            HoldAmount: 0m,
                            BidStatus: BidStatus.Leading.ToString(),
                            HoldStatus: HoldStatus.Released.ToString(),
                            PlacedAt: settleResult.SettledAt),
                        new WalletSnapshotDto(buyerWallet?.Balance ?? 0m, buyerWallet?.LockedBalance ?? 0m)),
                    [],
                    null);
            }
        }

        try
        {
            await using var tx = await _db.Database.BeginTransactionAsync(cancellationToken);
            var auction = await _db.Auctions.FirstOrDefaultAsync(
                a => a.Id == request.AuctionId && !a.IsDeleted,
                cancellationToken);

            if (auction is null)
            {
                return (false, null, ["Không tìm thấy phiên đấu giá."], null);
            }

            var now = DateTimeOffset.UtcNow;
            if (auction.Status == AuctionStatus.Active && auction.EndAt <= now)
            {
                auction.Status = AuctionStatus.Ended;
                auction.UpdatedAt = now;
                await _db.SaveChangesAsync(cancellationToken);
            }

            if (auction.Status != AuctionStatus.Active || auction.StartAt > now)
            {
                return (false, null,
                    [$"Phiên không nhận đặt giá (trạng thái: {AuctionMapper.DescribeStatus(auction.Status)})."], null);
            }

            // Kiểm duyệt đã xác nhận gian lận ⇒ chặn nhận giá mới (hold không bị treo thêm).
            var fraudConfirmed = await _db.AuctionRiskAssessments.AsNoTracking()
                .AnyAsync(a => a.AuctionId == auction.Id
                               && !a.IsDeleted
                               && a.Status == AuctionRiskAssessmentStatus.Confirmed,
                    cancellationToken);

            if (fraudConfirmed)
            {
                return (false, null,
                    ["Phiên đang tạm dừng nhận giá do kiểm duyệt xác nhận có dấu hiệu gian lận."], null);
            }

            if (auction.SellerId == request.UserId)
            {
                return (false, null, ["Người bán không thể tự đặt giá cho phiên của mình."], null);
            }

            var oldLeading = await _db.Bids.FirstOrDefaultAsync(
                b => b.AuctionId == auction.Id && b.Status == BidStatus.Leading && !b.IsDeleted,
                cancellationToken);
            var minimumNextBid = auction.BidCount == 0
                ? auction.StartPrice
                : auction.CurrentPrice + auction.BidStep;
            var requestedCap = request.IsAuto ? request.MaxAutoBid!.Value : request.Amount;

            if (requestedCap < minimumNextBid)
            {
                // Request dùng mức giá vừa thắng nhưng đến sau commit khác: coi đây là
                // xung đột stale-price và trả snapshot mới, không gộp thành lỗi validation.
                if (!request.IsAuto && oldLeading is not null && requestedCap <= auction.CurrentPrice)
                {
                    return (false, null,
                        ["Phiên đấu giá vừa được cập nhật bởi một thao tác khác. Hãy kiểm tra giá mới."],
                        new AuctionBidConflictDto(
                            auction.CurrentPrice,
                            minimumNextBid,
                            auction.EndAt,
                            auction.Status.ToString()));
                }

                return (false, null,
                    [$"Giá đặt tối thiểu là {minimumNextBid:N0} VND."], null);
            }

            // Trần auto-bid phải thấp hơn giá Mua ngay: proxy khớp giá tối đa bằng trần, nên
            // trần ≥ giá mua ngay sẽ đẩy CurrentPrice chạm/vượt giá mua ngay mà không chốt
            // buy-now (nút Mua ngay biến mất oan khi phiên vẫn Active).
            if (request.IsAuto && auction.BuyNowPrice is { } buyNowCeiling && buyNowCeiling > 0m
                && requestedCap >= buyNowCeiling)
            {
                return (false, null,
                    [$"Giá trần tự động phải thấp hơn giá mua ngay ({buyNowCeiling:N0} VND)."], null);
            }

            var autoBids = await _db.AuctionAutoBids
                .Where(x => x.AuctionId == auction.Id && !x.IsDeleted)
                .ToListAsync(cancellationToken);

            var ownAutoBid = autoBids.FirstOrDefault(x => x.BidderId == request.UserId);
            if (request.IsAuto)
            {
                if (ownAutoBid is null)
                {
                    // Unique index UX_AuctionAutoBids_Auction_Bidder KHÔNG lọc IsDeleted, nên sau khi
                    // người dùng huỷ auto-bid (soft-delete) mà đăng ký lại thì insert mới sẽ vỡ khoá
                    // unique ⇒ 409 "phiên vừa được cập nhật". Hồi sinh bản ghi cũ thay vì insert.
                    var cancelledAutoBid = await _db.AuctionAutoBids.FirstOrDefaultAsync(
                        x => x.AuctionId == auction.Id && x.BidderId == request.UserId,
                        cancellationToken);

                    if (cancelledAutoBid is not null)
                    {
                        cancelledAutoBid.IsDeleted = false;
                        cancelledAutoBid.MaxAmount = requestedCap;
                        cancelledAutoBid.RegisteredAt = now;
                        cancelledAutoBid.UpdatedAt = now;
                        ownAutoBid = cancelledAutoBid;
                        autoBids.Add(cancelledAutoBid);
                    }
                    else
                    {
                        ownAutoBid = new AuctionAutoBid
                        {
                            AuctionId = auction.Id,
                            BidderId = request.UserId,
                            MaxAmount = requestedCap,
                            RegisteredAt = now
                        };
                        autoBids.Add(ownAutoBid);
                        _db.AuctionAutoBids.Add(ownAutoBid);
                    }
                }
                else
                {
                    ownAutoBid.MaxAmount = requestedCap;
                    ownAutoBid.UpdatedAt = now;
                }

                // Chính người này đã có lượt đặt giá trong phiên: chỉ đăng ký/cập nhật trần,
                // KHÔNG đặt thêm và không khoá cọc — proxy chỉ phản đòn khi có lượt đặt giá
                // khác vào phiên (xem nhánh IsAuto = false).
                // Chưa từng đặt (phiên trống hoặc chỉ có giá của người khác): đi tiếp xuống
                // luồng tính giá để đặt ngay một lượt vượt lên giá hiện tại.
                var hasOwnBid = await _db.Bids.AnyAsync(
                    b => b.AuctionId == auction.Id && b.BidderId == request.UserId && !b.IsDeleted,
                    cancellationToken);
                if (hasOwnBid)
                {
                await _db.SaveChangesAsync(cancellationToken);
                await tx.CommitAsync(cancellationToken);

                var ownBid = await _db.Bids.AsNoTracking()
                    .Where(b => b.AuctionId == auction.Id && b.BidderId == request.UserId && !b.IsDeleted)
                    .OrderByDescending(b => b.PlacedAt)
                    .FirstOrDefaultAsync(cancellationToken);
                var ownWallet = await _db.Wallets.AsNoTracking()
                    .FirstOrDefaultAsync(w => w.UserId == request.UserId && !w.IsDeleted, cancellationToken);

                _logger.LogInformation(
                    "Đăng ký auto-bid: auctionId={AuctionId}, bidderId={BidderId}, maxAutoBid={MaxAutoBid}.",
                    auction.Id, request.UserId, requestedCap);

                return (true,
                    new PlaceBidResultDto(
                        ownBid is null ? null : AuctionMapper.ToDto(ownBid),
                        new WalletSnapshotDto(ownWallet?.Balance ?? 0m, ownWallet?.LockedBalance ?? 0m),
                        requestedCap),
                    [],
                    null);
                }
            }

            var candidates = new Dictionary<Guid, ProxyCandidate>();
            foreach (var autoBid in autoBids)
            {
                candidates[autoBid.BidderId] = new ProxyCandidate(
                    autoBid.BidderId,
                    autoBid.MaxAmount,
                    autoBid.RegisteredAt,
                    true);
            }

            if (oldLeading is not null)
            {
                var leaderCap = candidates.TryGetValue(oldLeading.BidderId, out var savedCap)
                    ? Math.Max(oldLeading.Amount, savedCap.MaxAmount)
                    : oldLeading.Amount;
                candidates[oldLeading.BidderId] = new ProxyCandidate(
                    oldLeading.BidderId,
                    leaderCap,
                    savedCap?.RegisteredAt ?? oldLeading.PlacedAt,
                    savedCap?.IsAuto ?? oldLeading.IsAuto);
            }

            var ownRegistration = ownAutoBid?.RegisteredAt ?? now;
            if (candidates.TryGetValue(request.UserId, out var ownCandidate))
            {
                candidates[request.UserId] = ownCandidate with
                {
                    MaxAmount = Math.Max(ownCandidate.MaxAmount, requestedCap),
                    RegisteredAt = ownCandidate.RegisteredAt
                };
            }
            else
            {
                candidates[request.UserId] = new ProxyCandidate(
                    request.UserId,
                    requestedCap,
                    ownRegistration,
                    request.IsAuto);
            }

            var ranked = candidates.Values
                .OrderByDescending(x => x.MaxAmount)
                .ThenBy(x => x.RegisteredAt)
                .ThenBy(x => x.BidderId)
                .ToList();

            // Giá khớp lệnh = trần của người về nhì + bước giá, nhưng không thấp hơn mức tối
            // thiểu của phiên.
            //
            // VÌ SAO phải tính cả khi phiên CHƯA có bid dẫn đầu: trước đây nhánh "chưa có ai
            // dẫn đầu" rơi về giá khởi điểm, nên khi một proxy-bid của người khác đăng ký sẵn
            // mà người dùng đặt giá thường, hệ thống tạo bid dẫn đầu ở giá khởi điểm (500.000)
            // trong khi lượt vừa đặt (550.000) bị đánh Outbid — bid dẫn đầu thấp hơn bid thua.
            decimal ComputeClearingPrice(ProxyCandidate w, ProxyCandidate? runner)
            {
                if (w.BidderId == request.UserId && !request.IsAuto)
                {
                    // Bid thường là giá người dùng chọn trả; proxy-bid mới dùng giá vừa đủ thắng.
                    return decimal.Round(request.Amount, 2, MidpointRounding.AwayFromZero);
                }

                var rivalCap = runner?.MaxAmount
                    ?? (oldLeading is not null ? oldLeading.Amount : minimumNextBid);
                var proxyPrice = runner is null && oldLeading is null
                    ? minimumNextBid
                    : rivalCap + auction.BidStep;
                return decimal.Round(Math.Min(w.MaxAmount, Math.Max(minimumNextBid, proxyPrice)),
                    2, MidpointRounding.AwayFromZero);
            }

            ProxyCandidate winner;
            ProxyCandidate? runnerUp;
            decimal clearingPrice;
            var disabled = new HashSet<Guid>();

            while (true)
            {
                var alive = ranked.Where(c => !disabled.Contains(c.BidderId)).ToList();
                if (alive.Count == 0)
                {
                    return (false, null, ["Không còn người đặt giá hợp lệ cho phiên này."], null);
                }

                winner = alive[0];
                runnerUp = alive.Count > 1 ? alive[1] : null;
                clearingPrice = ComputeClearingPrice(winner, runnerUp);

                if (clearingPrice > winner.MaxAmount)
                {
                    return (false, null, ["Trần giá không đủ để vượt lượt đặt giá hiện tại."], null);
                }

                if (winner.BidderId == request.UserId)
                {
                    break;   // ví người gửi request được kiểm tra ngay khi khoá cọc
                }

                // Proxy của người khác phải đủ tiền khoá cọc ở đúng mức giá khớp lệnh. Nếu không
                // đủ thì vô hiệu hoá đăng ký đó và xét người kế tiếp, thay vì chặn lượt đặt giá
                // của người dùng bằng một proxy "rỗng ví".
                var proxyWallet = await _db.Wallets
                    .AsNoTracking()
                    .FirstOrDefaultAsync(w => w.UserId == winner.BidderId && !w.IsDeleted, cancellationToken);

                if (proxyWallet is not null && proxyWallet.Balance >= clearingPrice)
                {
                    break;
                }

                var deadAutoBid = await _db.AuctionAutoBids.FirstOrDefaultAsync(
                    x => x.AuctionId == auction.Id && x.BidderId == winner.BidderId && !x.IsDeleted,
                    cancellationToken);
                if (deadAutoBid is not null)
                {
                    deadAutoBid.IsDeleted = true;
                    deadAutoBid.UpdatedAt = now;
                }

                disabled.Add(winner.BidderId);
            }

            var leaderChanged = oldLeading is null
                || winner.BidderId != oldLeading.BidderId
                || clearingPrice > oldLeading.Amount
                || oldLeading.BidderId == request.UserId;

            var oldEndAt = auction.EndAt;
            Bid requestBid;
            if (leaderChanged)
            {
                if (oldLeading is not null)
                {
                    oldLeading.Status = BidStatus.Outbid;
                    oldLeading.UpdatedAt = now;
                    await RefundOldLeaderTolerantlyAsync(oldLeading, now, cancellationToken);
                    // Rời filtered unique index trước khi chèn bid dẫn đầu kế tiếp.
                    await _db.SaveChangesAsync(cancellationToken);
                }

                var winnerBid = CreateBid(auction.Id, winner, clearingPrice, now, request);
                var (held, _) = await _moneyService.HoldDepositAsync(
                    winner.BidderId, winnerBid.Id, clearingPrice, cancellationToken);
                if (!held.Success)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return (false, null, held.Errors, null);
                }

                winnerBid.HoldAmount = clearingPrice;
                winnerBid.HoldStatus = HoldStatus.Held;
                _db.Bids.Add(winnerBid);
                requestBid = winner.BidderId == request.UserId
                    ? winnerBid
                    : CreateBid(auction.Id, CandidateForRequest(request, requestedCap, ownRegistration), RequestBidAmount(request, requestedCap, minimumNextBid), now, request, BidStatus.Outbid);

                if (winner.BidderId != request.UserId)
                {
                    _db.Bids.Add(requestBid);
                }

                auction.CurrentPrice = clearingPrice;
            }
            else
            {
                requestBid = CreateBid(
                    auction.Id,
                    CandidateForRequest(request, requestedCap, ownRegistration),
                    RequestBidAmount(request, requestedCap, minimumNextBid),
                    now,
                    request,
                    BidStatus.Outbid);
                _db.Bids.Add(requestBid);
            }

            auction.BidCount += leaderChanged && winner.BidderId != request.UserId ? 2 : 1;
            auction.UpdatedAt = now;

            // Chống gia hạn vô tận: mỗi lượt sát giờ chỉ cộng thêm 1 cửa sổ, và tổng thời gian
            // không được vượt quá trần thời lượng của phiên (StartAt + 30 ngày, cùng hằng số
            // với CreateAuctionCommand).
            //
            // Trước đây mốc neo là StartAt + 7 ngày: phiên dài hơn 7 ngày KHÔNG BAO GIỜ được
            // gia hạn (mất bảo vệ đặt giá phút chót), còn phiên ngắn có thể bị kéo tới ~7 ngày.
            var maxAllowedEndAt = auction.StartAt.AddDays(MaxAuctionDurationDays);
            var extended = auction.EndAt > now
                && auction.EndAt - now <= AntiSnipeWindow
                && auction.EndAt.Add(AntiSnipeWindow) <= maxAllowedEndAt;
            if (extended)
            {
                auction.EndAt = auction.EndAt.Add(AntiSnipeWindow);
            }

            await _db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);

            // Snapshot luôn thuộc người gọi. Proxy-bid có thể tự nâng một bidder khác;
            // tuyệt đối không trả số dư của người đang/được dẫn đầu cho requestor.
            var requestWallet = await _db.Wallets.AsNoTracking()
                .FirstOrDefaultAsync(w => w.UserId == request.UserId && !w.IsDeleted, cancellationToken);
            var bidDto = AuctionMapper.ToDto(requestBid);
            var result = new PlaceBidResultDto(
                bidDto,
                new WalletSnapshotDto(requestWallet?.Balance ?? 0m, requestWallet?.LockedBalance ?? 0m));

            _logger.LogInformation(
                "Đặt giá thành công: auctionId={AuctionId}, bidId={BidId}, bidderId={BidderId}, amount={Amount}, leaderId={LeaderId}, currentPrice={CurrentPrice}.",
                auction.Id, requestBid.Id, request.UserId, requestBid.Amount, winner.BidderId, auction.CurrentPrice);

            if (extended)
            {
                _logger.LogInformation(
                    "Auction anti-snipe extension: auctionId={AuctionId}, bidId={BidId}, oldEndAt={OldEndAt}, newEndAt={NewEndAt}.",
                    auction.Id, requestBid.Id, oldEndAt, auction.EndAt);
                await _lifecycleNotifier.NotifyParticipantsAsync(
                    auction.Id, AuctionLifecycleEvent.Extended, requestBid.Id, cancellationToken);
            }

            try
            {
                await _realtime.PublishBidPlacedAsync(
                    auction.Id, result, auction.CurrentPrice,
                    auction.BidCount == 0 ? auction.StartPrice : auction.CurrentPrice + auction.BidStep,
                    auction.EndAt, cancellationToken,
                    auctionStatus: auction.Status.ToString(),
                    leadingBidderId: auction.Status == AuctionStatus.Active ? winner.BidderId : null);
                if (extended)
                {
                    await _realtime.PublishAuctionExtendedAsync(
                        auction.Id, requestBid.Id, oldEndAt, auction.EndAt, cancellationToken);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Không broadcast được bid đã commit cho auctionId={AuctionId}.", auction.Id);
            }

            if (oldLeading is not null && oldLeading.BidderId != winner.BidderId)
            {
                await PublishOutbidNotificationAsync(oldLeading, winnerBidderName: null, auction, requestBid.Id, cancellationToken);
            }

            // Fraud detection, hot path: only rules that need data already in memory. Runs after the
            // commit so a detector failure can never roll back a legitimate bid.
            try
            {
                await _riskEngine.EvaluateAsync(auction.Id, hotPathOnly: true, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Risk hot-path evaluation failed for auctionId={AuctionId}.", auction.Id);
            }

            // A bid is the strongest taste signal there is: expire the cached interest profile so the
            // recommendation rail reflects it on the next read instead of waiting for the 12h TTL.
            try
            {
                await _interestProfiles.InvalidateAsync(request.UserId, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Interest profile invalidation failed for userId={UserId}.", request.UserId);
            }

            return (true, result, [], null);
        }
        catch (Exception ex) when (AuctionConcurrency.IsExpectedConflict(ex))
        {
            _logger.LogInformation(ex, "Bid cạnh tranh bị từ chối: auctionId={AuctionId}, bidderId={BidderId}.", request.AuctionId, request.UserId);
            var latest = await _db.Auctions.AsNoTracking()
                .FirstOrDefaultAsync(a => a.Id == request.AuctionId && !a.IsDeleted, cancellationToken);
            if (latest is null)
            {
                return (false, null, ["Phiên đấu giá đã thay đổi hoặc không còn tồn tại."], null);
            }

            return (false, null, ["Phiên đấu giá vừa được cập nhật bởi một thao tác khác. Hãy kiểm tra giá mới."],
                new AuctionBidConflictDto(
                    latest.CurrentPrice,
                    latest.BidCount == 0 ? latest.StartPrice : latest.CurrentPrice + latest.BidStep,
                    latest.EndAt,
                    latest.Status.ToString()));
        }
    }

    /// <summary>
    /// Nhả cọc của người vừa bị đè giá, chịu lỗi dữ liệu cũ.
    ///
    /// VÌ SAO không gọi thẳng <see cref="IAuctionMoneyService.RefundDepositAsync"/>: hàm đó ném
    /// InvalidOperationException khi ví không còn giữ đủ tiền (dòng bid mang cờ Held nhưng tiền đã
    /// được nhả ở một đường khác, ví dụ dữ liệu demo/đối soát tay). Trước đây lỗi này làm CẢ lượt
    /// đặt giá mới thất bại với "Số tiền đang giữ không đủ để hoàn lại" — người dùng không thể đè
    /// giá một phiên đang dẫn đầu bởi một dòng cọc "ma", dù ví của CHÍNH HỌ đủ tiền.
    ///
    /// Nay: không có tiền để hoàn thì đóng cờ lại rồi đi tiếp; lượt đặt giá mới không bị chặn.
    /// </summary>
    private async Task RefundOldLeaderTolerantlyAsync(
        Bid oldLeading,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        try
        {
            await _moneyService.RefundDepositAsync(
                oldLeading, "Bị đè giá bởi lượt đặt giá cao hơn.", cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            oldLeading.HoldStatus = HoldStatus.Refunded;
            oldLeading.UpdatedAt = now;
            _logger.LogWarning(ex,
                "Cọc bidId={BidId} auctionId={AuctionId} mang cờ Held nhưng ví không giữ tiền; đóng cờ và cho lượt đặt giá mới đi tiếp.",
                oldLeading.Id, oldLeading.AuctionId);
        }
    }

    private async Task PublishOutbidNotificationAsync(
        Bid oldLeading,
        string? winnerBidderName,
        Domain.Entities.Auction.Auction auction,
        Guid bidId,
        CancellationToken cancellationToken)
    {
        try
        {
            await _notifications.PublishAsync(
                oldLeading.BidderId,
                NotificationType.OutbidAlert,
                "Bạn vừa bị đè giá",
                "Có người đặt giá cao hơn cho phiên bạn đang dẫn đầu. Tiền cọc đã được hoàn về ví.",
                nameof(Domain.Entities.Auction.Auction),
                auction.Id,
                NotificationChannel.InApp,
                $"Outbid:{auction.Id}:{oldLeading.BidderId}:{bidId}",
                cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Không gửi được thông báo đè giá auctionId={AuctionId}, userId={UserId}.", auction.Id, oldLeading.BidderId);
        }
    }

    private static ProxyCandidate CandidateForRequest(PlaceBidCommand request, decimal cap, DateTimeOffset registeredAt) =>
        new(request.UserId, cap, registeredAt, request.IsAuto);

    private static decimal RequestBidAmount(PlaceBidCommand request, decimal cap, decimal minimumNextBid) =>
        request.IsAuto ? Math.Min(cap, minimumNextBid) : request.Amount;

    private static Bid CreateBid(
        Guid auctionId,
        ProxyCandidate candidate,
        decimal amount,
        DateTimeOffset now,
        PlaceBidCommand request,
        BidStatus status = BidStatus.Leading) => new()
    {
        AuctionId = auctionId,
        BidderId = candidate.BidderId,
        Amount = amount,
        HoldAmount = status == BidStatus.Leading ? amount : 0m,
        Status = status,
        HoldStatus = HoldStatus.None,
        IsAuto = candidate.IsAuto,
        MaxAutoBid = candidate.IsAuto ? candidate.MaxAmount : request.IsAuto && candidate.BidderId == request.UserId ? request.MaxAutoBid : null,
        PlacedAt = now
    };

    private sealed record ProxyCandidate(Guid BidderId, decimal MaxAmount, DateTimeOffset RegisteredAt, bool IsAuto);
}
