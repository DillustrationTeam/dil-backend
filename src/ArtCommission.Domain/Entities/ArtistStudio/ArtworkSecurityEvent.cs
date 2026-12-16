using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using ArtCommission.Domain.Common;

namespace ArtCommission.Domain.Entities.ArtistStudio;

/// <summary>
/// Nhật ký sự kiện bảo mật tách riêng cho các hành vi nghi vấn chụp màn hình,
/// chuột phải lưu ảnh hoặc mở DevTools khi đang xem tác phẩm có bảo vệ.
/// </summary>
public class ArtworkSecurityEvent : BaseEntity
{
    public Guid? ArtworkId { get; set; }

    public Guid TargetId { get; set; }

    [MaxLength(64)]
    public string? ReceiptToken { get; set; }

    public Guid? UserId { get; set; }

    [MaxLength(256)]
    public string? UserEmail { get; set; }

    [MaxLength(256)]
    public string? UserName { get; set; }

    [Required]
    [MaxLength(64)]
    public string EventType { get; set; } = string.Empty;

    [MaxLength(64)]
    public string Source { get; set; } = "marketplace";

    [Required]
    [MaxLength(64)]
    public string IpAddress { get; set; } = string.Empty;

    [MaxLength(500)]
    public string? UserAgent { get; set; }

    [MaxLength(500)]
    public string? Details { get; set; }

    [ForeignKey(nameof(ArtworkId))]
    public Artwork? Artwork { get; set; }
}
