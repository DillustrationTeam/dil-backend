namespace ArtCommission.Domain.Enums;

/// <summary>
/// Nguồn gốc của một hồ sơ khiếu nại bài dự thi sự kiện.
/// <para>
/// <see cref="User"/>   - hồ sơ do người dùng (thí sinh / họa sĩ / giám khảo) gửi qua form khiếu nại.
/// <para>
/// <see cref="System"/> - hồ sơ do hệ thống tự sinh khi phát hiện chênh lệch điểm chấm
/// giữa các giám khảo vượt ngưỡng cho phép. Hồ sơ này KHÔNG mang tính vi phạm
/// thể lệ / AI / bản quyền, nên không được phép dẫn tới truất quyền bài dự thi.
/// </summary>
public static class SubmissionDisputeSource
{
    /// <summary>Hồ sơ do người dùng gửi.</summary>
    public const string User = "User";

    /// <summary>Hồ sơ do hệ thống tự phát hiện (chênh lệch điểm chấm).</summary>
    public const string System = "System";

    public static readonly string[] All = [User, System];

    /// <summary>
    /// Chuẩn hóa giá trị nguồn, mặc định là <see cref="User"/>.
    /// </summary>
    public static string Normalize(string? source) =>
        string.Equals(source?.Trim(), System, StringComparison.OrdinalIgnoreCase)
            ? System
            : User;

    /// <summary>
    /// Kiểm tra hồ sơ có phải do hệ thống tự sinh hay không.
    /// </summary>
    public static bool IsSystem(string? source) =>
        string.Equals(source?.Trim(), System, StringComparison.OrdinalIgnoreCase);
}
