using Microsoft.EntityFrameworkCore;
using PaymentService.Contracts;
using PaymentService.Data;
using PaymentService.Domain;
using PaymentService.Infrastructure;

namespace PaymentService.Services;

/// <summary>
/// Quản lý ảnh QR chuyển khoản (Admin cấu hình) và luồng yêu cầu nạp tiền vào ví:
/// Khách tạo yêu cầu (Pending) -> chuyển khoản theo QR -> Admin xác nhận (Approved) mới cộng tiền nguyên tử.
/// </summary>
public class TopUpService(
    PaymentDbContext db,
    WalletService wallets,
    IEmailSender email,
    ILogger<TopUpService> log)
{
    public const string QrKey = "TopUpQr";
    private const int MaxQrDataLength = 3_500_000; // ~2.5MB ảnh base64

    public async Task<QrConfigDto> GetQrAsync()
    {
        var s = await db.PaymentSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Key == QrKey);
        if (s is null || string.IsNullOrWhiteSpace(s.QrImageData))
            return new QrConfigDto(false, "", "", "", "", "", "", null);
        return new QrConfigDto(true, s.QrImageData, s.BankName, s.AccountNumber, s.AccountName, s.Note, s.UpdatedBy, s.UpdatedAt);
    }

    public async Task<Result<QrConfigDto>> SaveQrAsync(SaveQrRequest req, string adminEmail)
    {
        var data = req.QrImageData.Trim();
        if (data.Length > MaxQrDataLength)
            return Result<QrConfigDto>.Fail(400, "Ảnh QR quá lớn (tối đa ~2.5MB)");
        if (!data.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) &&
            !data.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
            !data.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return Result<QrConfigDto>.Fail(400, "Ảnh QR phải là file ảnh hợp lệ (data:image/...) hoặc đường dẫn http(s)://");

        var existing = await db.PaymentSettings.FirstOrDefaultAsync(x => x.Key == QrKey);
        if (existing is null)
        {
            existing = new PaymentSetting { Key = QrKey };
            db.PaymentSettings.Add(existing);
        }

        existing.QrImageData = data;
        existing.BankName = (req.BankName ?? "").Trim();
        existing.AccountNumber = (req.AccountNumber ?? "").Trim();
        existing.AccountName = (req.AccountName ?? "").Trim();
        existing.Note = (req.Note ?? "").Trim();
        existing.UpdatedBy = adminEmail;
        existing.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        log.LogInformation("Admin {Admin} đã cập nhật ảnh QR nạp tiền", adminEmail);
        return Result<QrConfigDto>.Success(await GetQrAsync());
    }

    public async Task<Result<TopUpRequestDto>> CreateRequestAsync(string userEmail, CreateTopUpRequestDto req)
    {
        var qr = await GetQrAsync();
        if (!qr.Configured)
            return Result<TopUpRequestDto>.Fail(400, "Admin chưa tải ảnh QR chuyển khoản, vui lòng liên hệ shop");

        var entity = new TopUpRequestEntity
        {
            RequestCode = $"NAP{DateTime.UtcNow:yyyyMMddHHmmss}{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}",
            UserEmail = userEmail,
            Amount = req.Amount,
            Status = TopUpStatus.Pending,
            UserNote = string.IsNullOrWhiteSpace(req.UserNote) ? null : req.UserNote.Trim(),
            CreatedAt = DateTime.UtcNow
        };
        db.TopUpRequests.Add(entity);
        await db.SaveChangesAsync();

        log.LogInformation("Khách {Email} tạo yêu cầu nạp {Amount}đ ({Code})", userEmail, req.Amount, entity.RequestCode);
        return Result<TopUpRequestDto>.Success(TopUpRequestDto.From(entity), 201);
    }

    /// <summary>Admin duyệt yêu cầu nạp tiền: CAS Pending -> Approved + cộng ví trong 1 DB transaction (chống duyệt trùng).</summary>
    public async Task<Result<TopUpRequestDto>> ApproveAsync(int id, string adminEmail, string? adminNote)
    {
        await using var tx = await db.Database.BeginTransactionAsync();

        var now = DateTime.UtcNow;
        var note = string.IsNullOrWhiteSpace(adminNote) ? null : adminNote.Trim();
        var claimed = await db.TopUpRequests
            .Where(r => r.Id == id && r.Status == TopUpStatus.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, TopUpStatus.Approved)
                .SetProperty(r => r.AdminNote, note)
                .SetProperty(r => r.ReviewedBy, adminEmail)
                .SetProperty(r => r.ReviewedAt, now));

        if (claimed == 0)
        {
            await tx.RollbackAsync();
            var cur = await db.TopUpRequests.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id);
            if (cur is null) return Result<TopUpRequestDto>.Fail(404, "Không tìm thấy yêu cầu nạp tiền");
            return Result<TopUpRequestDto>.Fail(409, $"Yêu cầu nạp tiền đã ở trạng thái {cur.Status}, không thể duyệt lại");
        }

        var approved = await db.TopUpRequests.AsNoTracking().FirstAsync(r => r.Id == id);
        await wallets.CreditAsync(
            approved.UserEmail,
            approved.Amount,
            LedgerType.TopUp,
            null,
            $"Nạp tiền qua QR ({approved.RequestCode}) - duyệt bởi {adminEmail}");

        await tx.CommitAsync();
        log.LogInformation("Admin {Admin} đã duyệt nạp {Amount}đ cho {Email} ({Code})",
            adminEmail, approved.Amount, approved.UserEmail, approved.RequestCode);

        _ = email.SendAsync(
            approved.UserEmail,
            $"Nạp tiền thành công {approved.Amount:N0}đ ({approved.RequestCode})",
            $"Yêu cầu nạp tiền {approved.RequestCode} với số tiền {approved.Amount:N0}đ đã được Admin xác nhận và cộng vào ví của bạn.");

        return Result<TopUpRequestDto>.Success(TopUpRequestDto.From(approved));
    }

    public async Task<Result<TopUpRequestDto>> RejectAsync(int id, string adminEmail, string? adminNote)
    {
        var now = DateTime.UtcNow;
        var note = string.IsNullOrWhiteSpace(adminNote) ? "Chưa nhận được chuyển khoản" : adminNote.Trim();
        var rows = await db.TopUpRequests
            .Where(r => r.Id == id && r.Status == TopUpStatus.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, TopUpStatus.Rejected)
                .SetProperty(r => r.AdminNote, note)
                .SetProperty(r => r.ReviewedBy, adminEmail)
                .SetProperty(r => r.ReviewedAt, now));

        if (rows == 0)
        {
            var cur = await db.TopUpRequests.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id);
            if (cur is null) return Result<TopUpRequestDto>.Fail(404, "Không tìm thấy yêu cầu nạp tiền");
            return Result<TopUpRequestDto>.Fail(409, $"Yêu cầu nạp tiền đã ở trạng thái {cur.Status}");
        }

        var rejected = await db.TopUpRequests.AsNoTracking().FirstAsync(r => r.Id == id);
        log.LogInformation("Admin {Admin} từ chối yêu cầu nạp {Code}: {Note}", adminEmail, rejected.RequestCode, note);

        _ = email.SendAsync(
            rejected.UserEmail,
            $"Yêu cầu nạp tiền {rejected.RequestCode} bị từ chối",
            $"Yêu cầu nạp {rejected.Amount:N0}đ ({rejected.RequestCode}) đã bị từ chối. Lý do: {note}");

        return Result<TopUpRequestDto>.Success(TopUpRequestDto.From(rejected));
    }
}
