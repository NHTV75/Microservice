using System.ComponentModel.DataAnnotations;

namespace PaymentService.Domain;

public enum PaymentMethod
{
    /// <summary>Thanh toán bằng ví nội bộ, bắt buộc xác thực OTP qua email.</summary>
    Wallet,
    /// <summary>Thanh toán khi nhận hàng.</summary>
    COD
}

public enum PaymentStatus
{
    AwaitingOtp,   // Ví: đã gửi OTP, chờ người dùng xác nhận
    Pending,       // COD: chờ thu tiền khi giao hàng
    Succeeded,
    Failed,
    Cancelled,
    Refunded
}

public enum LedgerType { Initial, TopUp, Debit, Refund }

public enum TopUpStatus { Pending, Approved, Rejected }

/// <summary>Giao dịch thanh toán của 1 đơn hàng. Mỗi đơn chỉ có tối đa 1 giao dịch "đang hoạt động".</summary>
public class Payment
{
    public int Id { get; set; }
    public int OrderId { get; set; }
    [MaxLength(256)] public string UserEmail { get; set; } = "";
    public long Amount { get; set; }
    public PaymentMethod Method { get; set; }
    public PaymentStatus Status { get; set; }
    [MaxLength(64)] public string TransactionCode { get; set; } = "";
    public string? FailureReason { get; set; }

    // OTP chỉ lưu dạng HMAC, không lưu mã gốc
    public string? OtpHash { get; set; }
    public DateTime? OtpExpiresAt { get; set; }
    public int OtpAttempts { get; set; }
    public int OtpSentCount { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }

    public static readonly PaymentStatus[] ActiveStatuses =
        { PaymentStatus.AwaitingOtp, PaymentStatus.Pending, PaymentStatus.Succeeded };
}

/// <summary>Ví điện tử của người dùng (payment-service sở hữu dữ liệu này).</summary>
public class Wallet
{
    [Key, MaxLength(256)] public string UserEmail { get; set; } = "";
    public long Balance { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Sổ cái biến động số dư (append-only) - lịch sử giao dịch.</summary>
public class WalletTransaction
{
    public int Id { get; set; }
    [MaxLength(256)] public string UserEmail { get; set; } = "";
    public int? PaymentId { get; set; }
    public LedgerType Type { get; set; }
    public long Amount { get; set; }          // + cộng tiền, - trừ tiền
    public long BalanceAfter { get; set; }
    public string Note { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Cấu hình ảnh QR chuyển khoản do Admin tải lên để khách nạp tiền vào ví.</summary>
public class PaymentSetting
{
    [Key, MaxLength(64)] public string Key { get; set; } = "TopUpQr";
    public string QrImageData { get; set; } = "";
    [MaxLength(128)] public string BankName { get; set; } = "";
    [MaxLength(64)] public string AccountNumber { get; set; } = "";
    [MaxLength(128)] public string AccountName { get; set; } = "";
    [MaxLength(500)] public string Note { get; set; } = "";
    [MaxLength(256)] public string UpdatedBy { get; set; } = "";
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Yêu cầu nạp tiền vào ví của khách: chỉ cộng tiền khi Admin duyệt (Pending -> Approved).</summary>
public class TopUpRequestEntity
{
    public int Id { get; set; }
    [MaxLength(64)] public string RequestCode { get; set; } = "";
    [MaxLength(256)] public string UserEmail { get; set; } = "";
    public long Amount { get; set; }
    public TopUpStatus Status { get; set; } = TopUpStatus.Pending;
    [MaxLength(256)] public string? UserNote { get; set; }
    [MaxLength(256)] public string? AdminNote { get; set; }
    [MaxLength(256)] public string? ReviewedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ReviewedAt { get; set; }
}
