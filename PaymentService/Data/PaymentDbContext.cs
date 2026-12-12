using Microsoft.EntityFrameworkCore;
using PaymentService.Domain;

namespace PaymentService.Data;

public class PaymentDbContext(DbContextOptions<PaymentDbContext> options) : DbContext(options)
{
    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<Wallet> Wallets => Set<Wallet>();
    public DbSet<WalletTransaction> WalletTransactions => Set<WalletTransaction>();
    public DbSet<PaymentSetting> PaymentSettings => Set<PaymentSetting>();
    public DbSet<TopUpRequestEntity> TopUpRequests => Set<TopUpRequestEntity>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Payment>(e =>
        {
            e.Property(p => p.Method).HasConversion<string>().HasMaxLength(16);
            e.Property(p => p.Status).HasConversion<string>().HasMaxLength(16);
            e.HasIndex(p => p.UserEmail);
            e.HasIndex(p => p.TransactionCode).IsUnique();

            // CHỐNG THANH TOÁN TRÙNG Ở MỨC DATABASE:
            // mỗi OrderId chỉ có 1 giao dịch ở trạng thái AwaitingOtp/Pending/Succeeded.
            // 2 request song song tạo giao dịch cho cùng 1 đơn -> request sau vi phạm unique index.
            e.HasIndex(p => p.OrderId)
                .IsUnique()
                .HasFilter("\"Status\" IN ('AwaitingOtp', 'Pending', 'Succeeded')")
                .HasDatabaseName("UX_Payments_ActiveOrder");
        });

        b.Entity<WalletTransaction>(e =>
        {
            e.Property(t => t.Type).HasConversion<string>().HasMaxLength(16);
            e.HasIndex(t => t.UserEmail);
        });

        b.Entity<TopUpRequestEntity>(e =>
        {
            e.Property(t => t.Status).HasConversion<string>().HasMaxLength(16);
            e.HasIndex(t => t.RequestCode).IsUnique();
            e.HasIndex(t => t.UserEmail);
            e.HasIndex(t => t.Status);
        });
    }
}
