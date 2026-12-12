using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PaymentService.Data;
using PaymentService.Domain;
using PaymentService.Infrastructure;

namespace PaymentService.Services;

public record CreatePaymentCommand(int OrderId, string UserEmail, long Amount, PaymentMethod Method);

/// <summary>Nghiệp vụ thanh toán: tạo giao dịch, gửi/kiểm tra OTP, trừ tiền, hoàn tiền.</summary>
public class PaymentProcessor(
    PaymentDbContext db,
    WalletService wallets,
    OtpService otp,
    IEmailSender email,
    IOptions<PaymentOptions> options,
    ILogger<PaymentProcessor> log)
{
    private PaymentOptions Opt => options.Value;

    public async Task<Result<Payment>> CreateAsync(CreatePaymentCommand cmd)
    {
        if (cmd.Amount <= 0) return Result<Payment>.Fail(400, "Số tiền thanh toán không hợp lệ");

        var active = await FindActiveAsync(cmd.OrderId);
        if (active is not null)
        {
            if (active.UserEmail != cmd.UserEmail) return Result<Payment>.Fail(403, "Đơn hàng không thuộc về bạn");
            if (active.Status == PaymentStatus.Succeeded) return Result<Payment>.Fail(409, "Đơn hàng đã được thanh toán");
            if (active.Method == cmd.Method) return Result<Payment>.Success(active); // gọi lặp lại -> idempotent

            // Đổi phương thức: hủy giao dịch cũ (chỉ khi nó vẫn chưa thành công)
            await db.Payments
                .Where(p => p.Id == active.Id && (p.Status == PaymentStatus.AwaitingOtp || p.Status == PaymentStatus.Pending))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.Status, PaymentStatus.Cancelled)
                    .SetProperty(p => p.FailureReason, "Người dùng đổi phương thức thanh toán")
                    .SetProperty(p => p.OtpHash, (string?)null)
                    .SetProperty(p => p.UpdatedAt, DateTime.UtcNow));
        }

        var payment = new Payment
        {
            OrderId = cmd.OrderId,
            UserEmail = cmd.UserEmail,
            Amount = cmd.Amount,
            Method = cmd.Method,
            TransactionCode = $"TXN{DateTime.UtcNow:yyyyMMddHHmmss}{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}"
        };

        string? code = null;
        if (cmd.Method == PaymentMethod.Wallet)
        {
            var wallet = await wallets.EnsureAsync(cmd.UserEmail);
            if (wallet.Balance < cmd.Amount)
                return Result<Payment>.Fail(402, $"Số dư ví không đủ (hiện có {wallet.Balance:N0}đ, cần {cmd.Amount:N0}đ)");

            code = otp.Generate();
            payment.Status = PaymentStatus.AwaitingOtp;
            payment.OtpHash = otp.Hash(payment.TransactionCode, code);
            payment.OtpExpiresAt = DateTime.UtcNow.AddSeconds(Opt.OtpTtlSeconds);
            payment.OtpSentCount = 1;
        }
        else
        {
            payment.Status = PaymentStatus.Pending;
        }

        db.Payments.Add(payment);
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // Vi phạm UX_Payments_ActiveOrder: 1 request song song khác đã tạo giao dịch cho đơn này
            db.ChangeTracker.Clear();
            var winner = await FindActiveAsync(cmd.OrderId);
            if (winner is not null && winner.UserEmail == cmd.UserEmail && winner.Method == cmd.Method
                && winner.Status != PaymentStatus.Succeeded)
                return Result<Payment>.Success(winner);
            return Result<Payment>.Fail(409, "Đơn hàng đang có một giao dịch khác được xử lý");
        }

        log.LogInformation("Tạo giao dịch {Txn} cho đơn #{OrderId}, {Method}, {Amount}đ",
            payment.TransactionCode, payment.OrderId, payment.Method, payment.Amount);

        if (code is not null) await SendOtpEmailAsync(payment, code);
        return Result<Payment>.Success(payment, 201);
    }

    public async Task<Result<Payment>> ConfirmAsync(int paymentId, string userEmail, string code)
    {
        var p = await db.Payments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == paymentId);
        if (p is null) return Result<Payment>.Fail(404, "Không tìm thấy giao dịch");
        if (p.UserEmail != userEmail) return Result<Payment>.Fail(403, "Giao dịch không thuộc về bạn");
        if (p.Status == PaymentStatus.Succeeded) return Result<Payment>.Success(p); // idempotent
        if (p.Status != PaymentStatus.AwaitingOtp)
            return Result<Payment>.Fail(409, $"Giao dịch đang ở trạng thái {p.Status}, không thể xác nhận");
        if (p.OtpExpiresAt < DateTime.UtcNow)
            return Result<Payment>.Fail(400, "Mã OTP đã hết hạn, vui lòng bấm gửi lại mã");

        if (!otp.Verify(p.TransactionCode, code, p.OtpHash))
            return await RegisterWrongOtpAsync(p.Id);

        // ===== TRANSACTION: chốt giao dịch + trừ tiền + ghi sổ cái là 1 khối nguyên tử =====
        await using var tx = await db.Database.BeginTransactionAsync();

        // (1) "Claim" giao dịch: chỉ 1 request chuyển được AwaitingOtp -> Succeeded
        var claimed = await db.Payments
            .Where(x => x.Id == paymentId && x.Status == PaymentStatus.AwaitingOtp)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Status, PaymentStatus.Succeeded)
                .SetProperty(x => x.OtpHash, (string?)null)
                .SetProperty(x => x.UpdatedAt, DateTime.UtcNow));
        if (claimed == 0)
        {
            await tx.RollbackAsync();
            var current = await db.Payments.AsNoTracking().FirstAsync(x => x.Id == paymentId);
            return current.Status == PaymentStatus.Succeeded
                ? Result<Payment>.Success(current)
                : Result<Payment>.Fail(409, $"Giao dịch đang ở trạng thái {current.Status}");
        }

        // (2) Trừ tiền có điều kiện Balance >= Amount -> không bao giờ âm dù nhiều đơn thanh toán cùng lúc
        var debited = await wallets.TryDebitAsync(userEmail, p.Amount, p.Id, $"Thanh toán đơn hàng #{p.OrderId}");
        if (!debited)
        {
            await tx.RollbackAsync(); // hoàn tác bước (1)
            await db.Payments
                .Where(x => x.Id == paymentId && x.Status == PaymentStatus.AwaitingOtp)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, PaymentStatus.Failed)
                    .SetProperty(x => x.FailureReason, "Số dư ví không đủ")
                    .SetProperty(x => x.OtpHash, (string?)null)
                    .SetProperty(x => x.UpdatedAt, DateTime.UtcNow));
            return Result<Payment>.Fail(402, "Số dư ví không đủ để thanh toán. Vui lòng nạp thêm rồi thanh toán lại");
        }

        await tx.CommitAsync();
        log.LogInformation("Thanh toán thành công {Txn} đơn #{OrderId}", p.TransactionCode, p.OrderId);

        var done = await db.Payments.AsNoTracking().FirstAsync(x => x.Id == paymentId);
        _ = email.SendAsync(userEmail, $"Thanh toán thành công đơn hàng #{p.OrderId}",
            $"Bạn đã thanh toán {p.Amount:N0}đ cho đơn hàng #{p.OrderId}. Mã giao dịch: {p.TransactionCode}.");
        return Result<Payment>.Success(done);
    }

    private async Task<Result<Payment>> RegisterWrongOtpAsync(int paymentId)
    {
        await db.Payments
            .Where(x => x.Id == paymentId && x.Status == PaymentStatus.AwaitingOtp)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.OtpAttempts, x => x.OtpAttempts + 1));

        var attempts = await db.Payments.Where(x => x.Id == paymentId).Select(x => x.OtpAttempts).FirstAsync();
        if (attempts >= Opt.OtpMaxAttempts)
        {
            await db.Payments
                .Where(x => x.Id == paymentId && x.Status == PaymentStatus.AwaitingOtp)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, PaymentStatus.Failed)
                    .SetProperty(x => x.FailureReason, "Nhập sai OTP quá số lần cho phép")
                    .SetProperty(x => x.OtpHash, (string?)null)
                    .SetProperty(x => x.UpdatedAt, DateTime.UtcNow));
            return Result<Payment>.Fail(400, "Nhập sai OTP quá số lần cho phép. Giao dịch đã bị hủy, vui lòng thanh toán lại");
        }
        return Result<Payment>.Fail(400, $"Mã OTP không đúng. Bạn còn {Opt.OtpMaxAttempts - attempts} lần thử");
    }

    public async Task<Result<Payment>> ResendOtpAsync(int paymentId, string userEmail)
    {
        var p = await db.Payments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == paymentId);
        if (p is null) return Result<Payment>.Fail(404, "Không tìm thấy giao dịch");
        if (p.UserEmail != userEmail) return Result<Payment>.Fail(403, "Giao dịch không thuộc về bạn");
        if (p.Status != PaymentStatus.AwaitingOtp) return Result<Payment>.Fail(409, "Giao dịch không ở trạng thái chờ OTP");
        if (p.OtpSentCount >= Opt.OtpMaxResends) return Result<Payment>.Fail(429, "Đã gửi OTP quá số lần cho phép");

        var code = otp.Generate();
        var hash = otp.Hash(p.TransactionCode, code);
        var expires = DateTime.UtcNow.AddSeconds(Opt.OtpTtlSeconds);
        var rows = await db.Payments
            .Where(x => x.Id == paymentId && x.Status == PaymentStatus.AwaitingOtp)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.OtpHash, hash)
                .SetProperty(x => x.OtpExpiresAt, expires)
                .SetProperty(x => x.OtpAttempts, 0)
                .SetProperty(x => x.OtpSentCount, x => x.OtpSentCount + 1)
                .SetProperty(x => x.UpdatedAt, DateTime.UtcNow));
        if (rows == 0) return Result<Payment>.Fail(409, "Giao dịch không còn ở trạng thái chờ OTP");

        var updated = await db.Payments.AsNoTracking().FirstAsync(x => x.Id == paymentId);
        await SendOtpEmailAsync(updated, code);
        return Result<Payment>.Success(updated);
    }

    /// <summary>Hoàn tiền / hủy giao dịch (compensation của saga). Idempotent.</summary>
    public async Task<Result<Payment>> RefundAsync(int paymentId, string reason)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var p = await db.Payments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == paymentId);
            if (p is null) return Result<Payment>.Fail(404, "Không tìm thấy giao dịch");

            switch (p.Status)
            {
                case PaymentStatus.Refunded or PaymentStatus.Cancelled or PaymentStatus.Failed:
                    return Result<Payment>.Success(p);

                case PaymentStatus.AwaitingOtp or PaymentStatus.Pending:
                {
                    var rows = await db.Payments
                        .Where(x => x.Id == paymentId && x.Status == p.Status)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(x => x.Status, PaymentStatus.Cancelled)
                            .SetProperty(x => x.FailureReason, reason)
                            .SetProperty(x => x.OtpHash, (string?)null)
                            .SetProperty(x => x.UpdatedAt, DateTime.UtcNow));
                    if (rows == 1) return Result<Payment>.Success(await db.Payments.AsNoTracking().FirstAsync(x => x.Id == paymentId));
                    continue; // trạng thái vừa đổi do request khác -> thử lại
                }

                case PaymentStatus.Succeeded:
                {
                    await using var tx = await db.Database.BeginTransactionAsync();
                    var rows = await db.Payments
                        .Where(x => x.Id == paymentId && x.Status == PaymentStatus.Succeeded)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(x => x.Status, PaymentStatus.Refunded)
                            .SetProperty(x => x.FailureReason, reason)
                            .SetProperty(x => x.UpdatedAt, DateTime.UtcNow));
                    if (rows == 0) { await tx.RollbackAsync(); continue; }

                    if (p.Method == PaymentMethod.Wallet)
                        await wallets.CreditAsync(p.UserEmail, p.Amount, LedgerType.Refund, p.Id, $"Hoàn tiền đơn hàng #{p.OrderId}");
                    await tx.CommitAsync();
                    log.LogInformation("Hoàn tiền giao dịch {Txn} ({Amount}đ)", p.TransactionCode, p.Amount);
                    return Result<Payment>.Success(await db.Payments.AsNoTracking().FirstAsync(x => x.Id == paymentId));
                }
            }
        }
        return Result<Payment>.Fail(409, "Giao dịch đang được xử lý đồng thời, vui lòng thử lại");
    }

    /// <summary>Xác nhận đã thu tiền COD khi giao hàng thành công. Idempotent.</summary>
    public async Task<Result<Payment>> CaptureAsync(int paymentId)
    {
        var rows = await db.Payments
            .Where(x => x.Id == paymentId && x.Status == PaymentStatus.Pending && x.Method == PaymentMethod.COD)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Status, PaymentStatus.Succeeded)
                .SetProperty(x => x.UpdatedAt, DateTime.UtcNow));
        var p = await db.Payments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == paymentId);
        if (p is null) return Result<Payment>.Fail(404, "Không tìm thấy giao dịch");
        if (rows == 0 && p.Status != PaymentStatus.Succeeded)
            return Result<Payment>.Fail(409, $"Không thể xác nhận thu tiền ở trạng thái {p.Status}");
        return Result<Payment>.Success(p);
    }

    private Task<Payment?> FindActiveAsync(int orderId) =>
        db.Payments.AsNoTracking()
            .Where(p => p.OrderId == orderId && Payment.ActiveStatuses.Contains(p.Status))
            .FirstOrDefaultAsync();

    private Task SendOtpEmailAsync(Payment p, string code) =>
        email.SendAsync(p.UserEmail, $"Mã OTP xác nhận thanh toán đơn hàng #{p.OrderId}",
            $"Mã OTP của bạn là: {code}\n" +
            $"Số tiền: {p.Amount:N0}đ - Mã giao dịch: {p.TransactionCode}\n" +
            $"Mã có hiệu lực trong {Opt.OtpTtlSeconds / 60} phút. Không chia sẻ mã này cho bất kỳ ai.");
}
