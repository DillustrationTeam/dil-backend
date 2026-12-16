namespace ArtCommission.Application.Payment.Common;

/// <summary>Tài khoản ngân hàng nhận tiền của Creator (UC49).</summary>
public record BankAccountDto(
    Guid BankAccountId,
    string BankName,
    string? BankBin,
    string? BankCode,
    /// <summary>Số tài khoản ĐÃ CHE — chỉ lộ 4 số cuối.</summary>
    string AccountNumberMasked,
    string AccountHolder,
    bool IsDefault,
    bool IsVerified
);

/// <summary>Giao dịch ví gần nhất phục vụ đối soát rút tiền cho Admin.</summary>
public record PayoutWalletTransactionDto(
    Guid WalletTransactionId,
    string Type,
    string Direction,
    decimal Amount,
    string? Note,
    string? RefType,
    Guid? RefId,
    DateTimeOffset CreatedAt
);

/// <summary>Yêu cầu rút tiền (UC49).</summary>
public record PayoutRequestDto(
    Guid PayoutRequestId,
    decimal Amount,
    string PayoutStatus,
    string? PayoutNote,
    Guid? ProcessedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ProcessedAt,
    string? TransactionRef,
    string? RejectReason,
    BankAccountDto? BankAccount,
    string? RequesterName = null,
    string? RequesterAvatarUrl = null,
    decimal? WalletBalance = null,
    decimal? WalletLockedBalance = null,
    IReadOnlyList<PayoutWalletTransactionDto>? RecentWalletTransactions = null
);
