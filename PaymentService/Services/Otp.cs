using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;

namespace PaymentService.Services;

public class PaymentOptions
{
    /// <summary>Số dư khởi tạo khi ví được tạo lần đầu (mặc định 0đ; nạp thêm qua QR + Admin duyệt).</summary>
    public long InitialWalletBalance { get; set; } = 0;
    public int OtpTtlSeconds { get; set; } = 300;
    public int OtpMaxAttempts { get; set; } = 5;
    public int OtpMaxResends { get; set; } = 5;
    public long MaxTopUp { get; set; } = 100_000_000;
}

/// <summary>Sinh và kiểm tra OTP. Chỉ lưu HMAC-SHA256(transactionCode:otp) trong DB.</summary>
public class OtpService(IConfiguration cfg)
{
    private readonly byte[] _key = Encoding.UTF8.GetBytes(cfg["Otp:Secret"] ?? cfg["Jwt:Secret"] ?? "otp-dev-secret");

    public string Generate() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    public string Hash(string transactionCode, string otp) =>
        Convert.ToHexString(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes($"{transactionCode}:{otp}")));

    public bool Verify(string transactionCode, string otp, string? storedHash)
    {
        if (storedHash is null || otp.Length != 6 || !otp.All(char.IsDigit)) return false;
        return CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(Hash(transactionCode, otp)), Convert.FromHexString(storedHash));
    }

    public static string MaskEmail(string email)
    {
        var at = email.IndexOf('@');
        if (at <= 1) return email;
        return email[0] + new string('*', Math.Min(at - 1, 5)) + email[at..];
    }
}

public interface IEmailSender
{
    Task SendAsync(string to, string subject, string body, CancellationToken ct = default);
}

/// <summary>Gửi email qua SMTP (docker-compose dùng Mailpit). Không cấu hình Smtp:Host -> ghi log.</summary>
public class SmtpEmailSender(IConfiguration cfg, ILogger<SmtpEmailSender> log) : IEmailSender
{
    public async Task SendAsync(string to, string subject, string body, CancellationToken ct = default)
    {
        var host = cfg["Smtp:Host"];
        if (string.IsNullOrWhiteSpace(host))
        {
            log.LogWarning("[MAIL-CONSOLE] Chưa cấu hình SMTP. To={To} Subject={Subject} Body={Body}", to, subject, body);
            return;
        }

        try
        {
            using var client = new SmtpClient(host, int.TryParse(cfg["Smtp:Port"], out var p) ? p : 25)
            {
                EnableSsl = bool.TryParse(cfg["Smtp:EnableSsl"], out var ssl) && ssl,
                Timeout = 10_000
            };
            var user = cfg["Smtp:User"];
            if (!string.IsNullOrEmpty(user)) client.Credentials = new NetworkCredential(user, cfg["Smtp:Password"]);

            using var msg = new MailMessage(cfg["Smtp:From"] ?? "payment@shop.local", to, subject, body);
            await client.SendMailAsync(msg, ct);
            log.LogInformation("Đã gửi email '{Subject}' tới {To}", subject, OtpService.MaskEmail(to));
        }
        catch (Exception ex)
        {
            // Lỗi gửi mail không làm hỏng giao dịch; người dùng có thể bấm "Gửi lại OTP"
            log.LogError(ex, "Gửi email tới {To} thất bại", OtpService.MaskEmail(to));
        }
    }
}
