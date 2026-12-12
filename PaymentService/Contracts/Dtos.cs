using System.ComponentModel.DataAnnotations;
using PaymentService.Domain;
using PaymentService.Services;

namespace PaymentService.Contracts;

public record PaymentDto(
    int Id, int OrderId, string UserEmail, long Amount, string Method, string Status,
    string TransactionCode, string? FailureReason, DateTime? OtpExpiresAt, string? OtpSentTo,
    int OtpAttemptsLeft, DateTime CreatedAt, DateTime? UpdatedAt)
{
    public static PaymentDto From(Payment p, int maxAttempts = 5) => new(
        p.Id, p.OrderId, p.UserEmail, p.Amount, p.Method.ToString(), p.Status.ToString(),
        p.TransactionCode, p.FailureReason,
        p.Status == PaymentStatus.AwaitingOtp ? p.OtpExpiresAt : null,
        p.Status == PaymentStatus.AwaitingOtp ? OtpService.MaskEmail(p.UserEmail) : null,
        Math.Max(0, maxAttempts - p.OtpAttempts), p.CreatedAt, p.UpdatedAt);
}

public record WalletDto(string UserEmail, long Balance, List<WalletTransaction> Transactions);

// ----- Request nội bộ (order-service gọi) -----
public record CreatePaymentRequest(
    [Range(1, int.MaxValue)] int OrderId,
    [Required, EmailAddress, MaxLength(256)] string UserEmail,
    [Range(1, 10_000_000_000)] long Amount,
    [Required] PaymentMethod Method);

public record ConfirmPaymentRequest(
    [Required, EmailAddress] string UserEmail,
    [Required, RegularExpression(@"^\d{6}$", ErrorMessage = "Mã OTP gồm đúng 6 chữ số")] string Otp);

public record UserActionRequest([Required, EmailAddress] string UserEmail);

public record RefundRequest([MaxLength(256)] string? Reason);

// ----- Request admin -----
public record TopUpRequest(
    [Required, EmailAddress] string UserEmail,
    [Range(1_000, 100_000_000, ErrorMessage = "Số tiền nạp từ 1.000đ đến 100.000.000đ")] long Amount);

// ----- Nạp tiền qua QR (khách tạo yêu cầu -> Admin xác nhận mới cộng tiền) -----
public record QrConfigDto(
    bool Configured, string QrImageData, string BankName, string AccountNumber,
    string AccountName, string Note, string UpdatedBy, DateTime? UpdatedAt);

public record SaveQrRequest(
    [Required(ErrorMessage = "Vui lòng tải ảnh QR hoặc nhập URL ảnh")] string QrImageData,
    [MaxLength(128)] string? BankName,
    [MaxLength(64)] string? AccountNumber,
    [MaxLength(128)] string? AccountName,
    [MaxLength(500)] string? Note);

public record CreateTopUpRequestDto(
    [Range(10_000, 100_000_000, ErrorMessage = "Số tiền nạp từ 10.000đ đến 100.000.000đ")] long Amount,
    [MaxLength(256)] string? UserNote);

public record ReviewTopUpRequest([MaxLength(256)] string? AdminNote);

public record TopUpRequestDto(
    int Id, string RequestCode, string UserEmail, long Amount, string Status,
    string? UserNote, string? AdminNote, string? ReviewedBy, DateTime CreatedAt, DateTime? ReviewedAt)
{
    public static TopUpRequestDto From(TopUpRequestEntity r) => new(
        r.Id, r.RequestCode, r.UserEmail, r.Amount, r.Status.ToString(),
        r.UserNote, r.AdminNote, r.ReviewedBy, r.CreatedAt, r.ReviewedAt);
}
