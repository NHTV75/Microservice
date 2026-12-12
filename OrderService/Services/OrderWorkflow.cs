using Microsoft.EntityFrameworkCore;
using OrderService.Contracts;
using OrderService.Data;
using OrderService.Domain;
using OrderService.Infrastructure;

namespace OrderService.Services;

/// <summary>
/// Orchestrator của saga đặt hàng:
///   1. Giữ hàng ở user-service (inventory)  -> bù trừ: hoàn kho
///   2. Tạo đơn trong order DB
///   3. Tạo giao dịch + OTP ở payment-service -> bù trừ: hoàn tiền / hủy giao dịch
///   4. Xác nhận OTP -> đơn chuyển "Chờ xác nhận"
/// Mọi bước chuyển trạng thái dùng UPDATE có điều kiện (compare-and-set) để an toàn khi chạy đồng thời.
/// </summary>
public class OrderWorkflow(OrderDbContext db, IInventoryClient inventory, IPaymentClient payments, ILogger<OrderWorkflow> log)
{
    public const int MaxQuantityPerProduct = 100;

    // ------------------------------------------------------------------ TẠO ĐƠN
    public async Task<Result<Order>> CreateAsync(string email, CreateOrderRequest req, string? idempotencyKey)
    {
        if (idempotencyKey is not null)
        {
            var existing = await FindByKeyAsync(email, idempotencyKey);
            if (existing is not null) return Result<Order>.Success(existing); // gửi lại cùng key -> đơn cũ
        }

        var items = req.Items
            .GroupBy(i => (i.ProductId, Size: string.IsNullOrWhiteSpace(i.Size) ? null : i.Size.Trim()))
            .Select(g => (g.Key.ProductId, Quantity: g.Sum(x => x.Quantity), g.Key.Size))
            .ToList();
        if (items.GroupBy(i => i.ProductId).Any(g => g.Sum(x => x.Quantity) > MaxQuantityPerProduct))
            return Result<Order>.Fail(400, $"Mỗi sản phẩm tối đa {MaxQuantityPerProduct} cái/đơn");

        var reservationId = Guid.NewGuid().ToString("N");
        var reserved = await inventory.ReserveAsync(reservationId, items);
        if (!reserved.Ok)
        {
            // Timeout: không biết kho đã trừ hay chưa -> gửi lệnh hoàn kho (idempotent, có tombstone)
            if (reserved.Status is 502 or 503) _ = await inventory.ReleaseAsync(reservationId);
            return Result<Order>.Fail(reserved.Status, reserved.Error!);
        }

        // Giá lấy từ server (user-service), KHÔNG tin giá client gửi lên
        var order = new Order
        {
            UserEmail = email,
            ShippingAddress = req.ShippingAddress.Trim(),
            ReservationId = reservationId,
            IdempotencyKey = idempotencyKey,
            Items = reserved.Value!.Select(l => new OrderItem
            {
                ProductId = l.ProductId, ProductName = l.Name, Size = l.Size, UnitPrice = l.UnitPrice, Quantity = l.Quantity
            }).ToList()
        };
        order.TotalAmount = order.Items.Sum(i => i.UnitPrice * i.Quantity);

        db.Orders.Add(order);
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException ex)
        {
            // Bù trừ: lưu đơn thất bại -> trả hàng về kho
            await inventory.ReleaseAsync(reservationId);
            db.ChangeTracker.Clear();
            if (idempotencyKey is not null)
            {
                var dup = await FindByKeyAsync(email, idempotencyKey);
                if (dup is not null) return Result<Order>.Success(dup); // request song song cùng key đã thắng
            }
            log.LogError(ex, "Lưu đơn hàng thất bại, đã hoàn kho {ReservationId}", reservationId);
            return Result<Order>.Fail(500, "Không thể lưu đơn hàng, vui lòng thử lại");
        }

        log.LogInformation("Tạo đơn #{OrderId} cho {Email}: {Total}đ", order.Id, email, order.TotalAmount);
        return Result<Order>.Success(order, 201);
    }

    // ------------------------------------------------------------------ THANH TOÁN
    public async Task<Result<CheckoutResponse>> CheckoutAsync(string email, int orderId, string method)
    {
        var order = await db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == orderId);
        if (order is null || order.UserEmail != email) return Result<CheckoutResponse>.Fail(404, "Không tìm thấy đơn hàng");
        if (order.Status != OrderStatus.PendingPayment)
            return Result<CheckoutResponse>.Fail(409, order.Status == OrderStatus.Cancelled
                ? "Đơn hàng đã bị hủy" : "Đơn hàng đã được thanh toán hoặc xác nhận");

        var pay = await payments.CreateAsync(order.Id, email, order.TotalAmount, method);
        if (!pay.Ok) return Result<CheckoutResponse>.Fail(pay.Status, pay.Error!);
        var p = pay.Value!;

        int rows;
        if (p.Status == "Pending") // COD: không cần OTP, đơn chuyển sang chờ shop xác nhận
        {
            rows = await db.Orders
                .Where(o => o.Id == orderId && o.Status == OrderStatus.PendingPayment)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(o => o.Status, OrderStatus.Pending)
                    .SetProperty(o => o.PaymentId, p.Id)
                    .SetProperty(o => o.PaymentMethod, p.Method)
                    .SetProperty(o => o.PaymentState, PaymentState.CodPending)
                    .SetProperty(o => o.UpdatedAt, DateTime.UtcNow));
        }
        else
        {
            rows = await db.Orders
                .Where(o => o.Id == orderId && o.Status == OrderStatus.PendingPayment)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(o => o.PaymentId, p.Id)
                    .SetProperty(o => o.PaymentMethod, p.Method)
                    .SetProperty(o => o.PaymentState, p.Status == "Succeeded" ? PaymentState.Paid : PaymentState.AwaitingOtp)
                    .SetProperty(o => o.UpdatedAt, DateTime.UtcNow));
        }

        if (rows == 0)
        {
            // Đơn vừa bị hủy (người dùng / hết hạn) trong lúc tạo giao dịch -> hủy giao dịch
            await payments.RefundAsync(p.Id, "Đơn hàng đã bị hủy");
            return Result<CheckoutResponse>.Fail(409, "Đơn hàng vừa bị hủy");
        }

        var updated = await LoadAsync(orderId);
        return Result<CheckoutResponse>.Success(new CheckoutResponse(OrderDto.From(updated!), p));
    }

    public async Task<Result<CheckoutResponse>> ConfirmPaymentAsync(string email, int orderId, string otp)
    {
        var order = await db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == orderId);
        if (order is null || order.UserEmail != email) return Result<CheckoutResponse>.Fail(404, "Không tìm thấy đơn hàng");
        if (order.PaymentId is null) return Result<CheckoutResponse>.Fail(400, "Đơn hàng chưa khởi tạo thanh toán");
        if (order.Status == OrderStatus.Cancelled) return Result<CheckoutResponse>.Fail(409, "Đơn hàng đã bị hủy");

        var res = await payments.ConfirmAsync(order.PaymentId.Value, email, otp);
        if (!res.Ok) return Result<CheckoutResponse>.Fail(res.Status, res.Error!);

        var rows = await db.Orders
            .Where(o => o.Id == orderId && o.Status == OrderStatus.PendingPayment)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.Status, OrderStatus.Pending)
                .SetProperty(o => o.PaymentState, PaymentState.Paid)
                .SetProperty(o => o.UpdatedAt, DateTime.UtcNow));

        var current = (await LoadAsync(orderId))!;
        if (rows == 0 && current.Status == OrderStatus.Cancelled)
        {
            // Race: đơn bị hủy trong lúc người dùng đang nhập OTP -> tiền đã trừ phải hoàn lại
            var refund = await payments.RefundAsync(order.PaymentId.Value, "Đơn hàng đã bị hủy trước khi thanh toán hoàn tất");
            await db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s
                .SetProperty(o => o.PaymentState, refund.Ok ? PaymentState.Refunded : PaymentState.Paid)
                .SetProperty(o => o.CompensationPending, !refund.Ok));
            return Result<CheckoutResponse>.Fail(409, "Đơn hàng đã bị hủy trước khi thanh toán hoàn tất, tiền sẽ được hoàn về ví");
        }

        log.LogInformation("Đơn #{OrderId} đã thanh toán (payment #{PaymentId})", orderId, order.PaymentId);
        return Result<CheckoutResponse>.Success(new CheckoutResponse(OrderDto.From(current), res.Value!));
    }

    public async Task<Result<CheckoutResponse>> ResendOtpAsync(string email, int orderId)
    {
        var order = await db.Orders.AsNoTracking().Include(o => o.Items).FirstOrDefaultAsync(o => o.Id == orderId);
        if (order is null || order.UserEmail != email) return Result<CheckoutResponse>.Fail(404, "Không tìm thấy đơn hàng");
        if (order.PaymentId is null || order.Status != OrderStatus.PendingPayment)
            return Result<CheckoutResponse>.Fail(409, "Đơn hàng không ở trạng thái chờ xác nhận OTP");

        var res = await payments.ResendOtpAsync(order.PaymentId.Value, email);
        return res.Ok
            ? Result<CheckoutResponse>.Success(new CheckoutResponse(OrderDto.From(order), res.Value!))
            : Result<CheckoutResponse>.Fail(res.Status, res.Error!);
    }

    // ------------------------------------------------------------------ HỦY ĐƠN
    public async Task<Result<Order>> CancelAsync(int orderId, string actorEmail, bool isAdmin, string reason)
    {
        var order = await db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == orderId);
        if (order is null || (!isAdmin && order.UserEmail != actorEmail))
            return Result<Order>.Fail(404, "Không tìm thấy đơn hàng");

        var allowed = isAdmin ? OrderStatus.AdminCancellable : OrderStatus.UserCancellable;
        var rows = await db.Orders
            .Where(o => o.Id == orderId && allowed.Contains(o.Status))
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.Status, OrderStatus.Cancelled)
                .SetProperty(o => o.CancelReason, reason)
                .SetProperty(o => o.CompensationPending, true)
                .SetProperty(o => o.UpdatedAt, DateTime.UtcNow));

        if (rows == 0)
        {
            var cur = await LoadAsync(orderId);
            return cur!.Status == OrderStatus.Cancelled
                ? Result<Order>.Success(cur) // hủy lặp lại -> idempotent
                : Result<Order>.Fail(409, $"Không thể hủy đơn ở trạng thái '{cur.Status}'");
        }

        log.LogInformation("Đơn #{OrderId} bị hủy bởi {Actor}: {Reason}", orderId, actorEmail, reason);
        await CompensateAsync(orderId);
        return Result<Order>.Success((await LoadAsync(orderId))!);
    }

    /// <summary>Bù trừ cho đơn đã hủy: hoàn kho + hoàn tiền. Cả 2 lời gọi đều idempotent nên retry an toàn.</summary>
    public async Task CompensateAsync(int orderId)
    {
        var order = await db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == orderId);
        if (order is null || !order.CompensationPending) return;

        var released = await inventory.ReleaseAsync(order.ReservationId);
        var paymentState = order.PaymentState;
        var refunded = true;
        if (order.PaymentId is not null)
        {
            var r = await payments.RefundAsync(order.PaymentId.Value, order.CancelReason ?? "Hủy đơn hàng");
            refunded = r.Ok;
            if (r.Ok) paymentState = r.Value!.Status == "Refunded" ? PaymentState.Refunded : PaymentState.Cancelled;
        }

        var done = released && refunded;
        await db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s
            .SetProperty(o => o.CompensationPending, !done)
            .SetProperty(o => o.PaymentState, paymentState));
        if (!done) log.LogWarning("Bù trừ đơn #{OrderId} chưa xong (kho={Released}, tiền={Refunded}), sẽ thử lại", orderId, released, refunded);
    }

    // ------------------------------------------------------------------ ADMIN
    public async Task<Result<Order>> AdminUpdateStatusAsync(int orderId, string newStatus, string adminEmail)
    {
        if (!OrderStatus.All.Contains(newStatus))
            return Result<Order>.Fail(400, $"Trạng thái hợp lệ: {string.Join(", ", OrderStatus.All)}");
        if (newStatus == OrderStatus.Cancelled)
            return await CancelAsync(orderId, adminEmail, true, "Shop hủy đơn");

        var order = await db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == orderId);
        if (order is null) return Result<Order>.Fail(404, "Không tìm thấy đơn hàng");
        if (!OrderStatus.CanAdminTransition(order.Status, newStatus))
            return Result<Order>.Fail(409, $"Không thể chuyển đơn từ '{order.Status}' sang '{newStatus}'");

        // Optimistic concurrency: chỉ cập nhật nếu trạng thái chưa bị ai đổi
        var rows = await db.Orders
            .Where(o => o.Id == orderId && o.Status == order.Status)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.Status, newStatus)
                .SetProperty(o => o.UpdatedAt, DateTime.UtcNow));
        if (rows == 0) return Result<Order>.Fail(409, "Đơn hàng vừa được cập nhật bởi người khác, vui lòng tải lại");

        if (newStatus == OrderStatus.Completed && order.PaymentState == PaymentState.CodPending)
            await CaptureCodAsync(orderId);

        return Result<Order>.Success((await LoadAsync(orderId))!);
    }

    public async Task CaptureCodAsync(int orderId)
    {
        var order = await db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == orderId);
        if (order?.PaymentId is null || order.PaymentState != PaymentState.CodPending) return;
        var r = await payments.CaptureAsync(order.PaymentId.Value);
        if (r.Ok)
            await db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.PaymentState, PaymentState.Paid));
    }

    public Task<Order?> LoadAsync(int id) =>
        db.Orders.AsNoTracking().Include(o => o.Items).FirstOrDefaultAsync(o => o.Id == id);

    private Task<Order?> FindByKeyAsync(string email, string key) =>
        db.Orders.AsNoTracking().Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.UserEmail == email && o.IdempotencyKey == key);
}
