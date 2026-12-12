using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PaymentService.Data;
using PaymentService.Domain;

namespace PaymentService.Services;

/// <summary>
/// Thao tác số dư ví. Mọi thay đổi số dư dùng câu UPDATE có điều kiện (atomic),
/// không dùng kiểu "đọc - tính - ghi" để tránh lost update khi nhiều request đồng thời.
/// </summary>
public class WalletService(PaymentDbContext db, IOptions<PaymentOptions> options)
{
    /// <summary>Lấy ví, tạo mới (kèm số dư khởi tạo) nếu chưa có. INSERT OR IGNORE an toàn khi chạy song song.</summary>
    public async Task<Wallet> EnsureAsync(string email)
    {
        var now = DateTime.UtcNow;
        var initial = options.Value.InitialWalletBalance;
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT OR IGNORE INTO Wallets (UserEmail, Balance, UpdatedAt) VALUES ({email}, {initial}, {now})");
        if (inserted == 1 && initial > 0)
        {
            db.WalletTransactions.Add(new WalletTransaction
            {
                UserEmail = email, Type = LedgerType.Initial, Amount = initial, BalanceAfter = initial,
                Note = "Số dư khởi tạo ví"
            });
            await db.SaveChangesAsync();
        }
        return await db.Wallets.AsNoTracking().FirstAsync(w => w.UserEmail == email);
    }

    /// <summary>Trừ tiền nếu đủ số dư. Trả về false nếu không đủ (không bao giờ âm).</summary>
    public async Task<bool> TryDebitAsync(string email, long amount, int paymentId, string note)
    {
        var rows = await db.Wallets
            .Where(w => w.UserEmail == email && w.Balance >= amount)
            .ExecuteUpdateAsync(s => s
                .SetProperty(w => w.Balance, w => w.Balance - amount)
                .SetProperty(w => w.UpdatedAt, DateTime.UtcNow));
        if (rows == 0) return false;

        await AppendLedgerAsync(email, -amount, LedgerType.Debit, paymentId, note);
        return true;
    }

    public async Task CreditAsync(string email, long amount, LedgerType type, int? paymentId, string note)
    {
        await EnsureAsync(email);
        await db.Wallets
            .Where(w => w.UserEmail == email)
            .ExecuteUpdateAsync(s => s
                .SetProperty(w => w.Balance, w => w.Balance + amount)
                .SetProperty(w => w.UpdatedAt, DateTime.UtcNow));
        await AppendLedgerAsync(email, amount, type, paymentId, note);
    }

    private async Task AppendLedgerAsync(string email, long delta, LedgerType type, int? paymentId, string note)
    {
        var balance = await db.Wallets.Where(w => w.UserEmail == email).Select(w => w.Balance).FirstAsync();
        db.WalletTransactions.Add(new WalletTransaction
        {
            UserEmail = email, PaymentId = paymentId, Type = type, Amount = delta, BalanceAfter = balance, Note = note
        });
        await db.SaveChangesAsync();
    }
}
