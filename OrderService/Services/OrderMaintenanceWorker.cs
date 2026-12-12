using Microsoft.EntityFrameworkCore;
using OrderService.Data;
using OrderService.Domain;

namespace OrderService.Services;

public class MaintenanceOptions
{
    public bool Enabled { get; set; } = true;
    public int IntervalSeconds { get; set; } = 30;
    /// <summary>Đơn "Chờ thanh toán" quá thời hạn này sẽ tự hủy và trả hàng về kho.</summary>
    public int UnpaidOrderTimeoutMinutes { get; set; } = 15;
}

/// <summary>
/// Worker nền đảm bảo eventual consistency:
///  - Tự hủy đơn chưa thanh toán quá hạn (giải phóng tồn kho bị giữ)
///  - Thử lại bù trừ (hoàn kho/hoàn tiền) cho đơn hủy mà service khác từng lỗi
///  - Thử lại xác nhận thu tiền COD
/// </summary>
public class OrderMaintenanceWorker(IServiceScopeFactory scopes, IConfiguration cfg, ILogger<OrderMaintenanceWorker> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var opt = cfg.GetSection("Maintenance").Get<MaintenanceOptions>() ?? new MaintenanceOptions();
        if (!opt.Enabled) return;

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(5, opt.IntervalSeconds)));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await RunOnceAsync(opt); }
            catch (Exception ex) { log.LogError(ex, "Lỗi trong worker bảo trì đơn hàng"); }
        }
    }

    public async Task RunOnceAsync(MaintenanceOptions opt)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderDbContext>();
        var workflow = scope.ServiceProvider.GetRequiredService<OrderWorkflow>();

        var deadline = DateTime.UtcNow.AddMinutes(-opt.UnpaidOrderTimeoutMinutes);
        var expired = await db.Orders.AsNoTracking()
            .Where(o => o.Status == OrderStatus.PendingPayment && o.CreatedDate < deadline)
            .OrderBy(o => o.Id).Select(o => o.Id).Take(50).ToListAsync();
        foreach (var id in expired)
            await workflow.CancelAsync(id, "system", true, "Quá hạn thanh toán");

        var pending = await db.Orders.AsNoTracking()
            .Where(o => o.CompensationPending)
            .OrderBy(o => o.Id).Select(o => o.Id).Take(50).ToListAsync();
        foreach (var id in pending) await workflow.CompensateAsync(id);

        var cod = await db.Orders.AsNoTracking()
            .Where(o => o.Status == OrderStatus.Completed && o.PaymentState == PaymentState.CodPending)
            .OrderBy(o => o.Id).Select(o => o.Id).Take(50).ToListAsync();
        foreach (var id in cod) await workflow.CaptureCodAsync(id);

        if (expired.Count + pending.Count + cod.Count > 0)
            log.LogInformation("Worker: hủy {Expired} đơn quá hạn, bù trừ {Pending} đơn, thu COD {Cod} đơn",
                expired.Count, pending.Count, cod.Count);
    }
}
