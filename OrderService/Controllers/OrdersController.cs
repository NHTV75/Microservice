using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using OrderService.Contracts;
using OrderService.Data;
using OrderService.Domain;
using OrderService.Infrastructure;
using OrderService.Services;

namespace OrderService.Controllers;

[ApiController]
[Route("api/orders")]
[Authorize]
[Produces("application/json")]
public class OrdersController(OrderWorkflow workflow, OrderDbContext db) : ControllerBase
{
    /// <summary>Tạo đơn hàng: giữ hàng ở kho (user-service) với giá từ server.</summary>
    /// <param name="req">Danh sách sản phẩm + địa chỉ giao hàng</param>
    /// <param name="idempotencyKey">Khóa chống tạo trùng đơn khi client gửi lại request (khuyến nghị: UUID)</param>
    /// <response code="201">Tạo đơn thành công</response>
    /// <response code="200">Đã tồn tại đơn với Idempotency-Key này</response>
    /// <response code="409">Không đủ tồn kho</response>
    [HttpPost]
    public async Task<IActionResult> Create(CreateOrderRequest req,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey)
    {
        if (idempotencyKey is { Length: > 64 })
            return Problem(detail: "Idempotency-Key tối đa 64 ký tự", statusCode: 400);
        var r = await workflow.CreateAsync(User.Email(), req, string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey);
        return this.ToActionResult(Map(r));
    }

    /// <summary>Đơn hàng của tôi.</summary>
    [HttpGet("me")]
    public async Task<ActionResult<List<OrderDto>>> Mine()
    {
        var email = User.Email();
        var orders = await db.Orders.AsNoTracking().Include(o => o.Items)
            .Where(o => o.UserEmail == email).OrderByDescending(o => o.Id).Take(100).ToListAsync();
        return orders.Select(OrderDto.From).ToList();
    }

    /// <summary>Chi tiết đơn (chủ đơn hoặc admin).</summary>
    [HttpGet("{id:int}")]
    public async Task<IActionResult> GetById(int id)
    {
        var o = await workflow.LoadAsync(id);
        if (o is null || (!User.IsAdmin() && o.UserEmail != User.Email()))
            return Problem(detail: "Không tìm thấy đơn hàng", statusCode: 404);
        return Ok(OrderDto.From(o));
    }

    /// <summary>Bắt đầu thanh toán. Wallet: OTP gửi qua email. COD: đơn chuyển "Chờ xác nhận".</summary>
    /// <response code="402">Số dư ví không đủ</response>
    [HttpPost("{id:int}/checkout")]
    public async Task<IActionResult> Checkout(int id, CheckoutRequest req) =>
        this.ToActionResult(await workflow.CheckoutAsync(User.Email(), id, req.Method));

    /// <summary>Xác nhận OTP để hoàn tất thanh toán bằng ví.</summary>
    [HttpPost("{id:int}/checkout/confirm")]
    [EnableRateLimiting("otp")]
    public async Task<IActionResult> Confirm(int id, ConfirmOtpRequest req) =>
        this.ToActionResult(await workflow.ConfirmPaymentAsync(User.Email(), id, req.Otp));

    /// <summary>Gửi lại mã OTP.</summary>
    [HttpPost("{id:int}/checkout/resend-otp")]
    [EnableRateLimiting("otp")]
    public async Task<IActionResult> ResendOtp(int id) =>
        this.ToActionResult(await workflow.ResendOtpAsync(User.Email(), id));

    /// <summary>Hủy đơn (khi chưa giao). Tự động hoàn kho và hoàn tiền.</summary>
    [HttpPost("{id:int}/cancel")]
    public async Task<IActionResult> Cancel(int id, CancelOrderRequest? req) =>
        this.ToActionResult(Map(await workflow.CancelAsync(id, User.Email(), false, req?.Reason ?? "Khách hàng hủy đơn")));

    // ================= ADMIN =================

    /// <summary>[Admin] Tất cả đơn hàng, lọc theo trạng thái.</summary>
    [HttpGet("admin")]
    [Authorize(Roles = "admin")]
    public async Task<ActionResult<List<OrderDto>>> All([FromQuery] string? status)
    {
        var q = db.Orders.AsNoTracking().Include(o => o.Items).AsQueryable();
        if (!string.IsNullOrEmpty(status)) q = q.Where(o => o.Status == status);
        var orders = await q.OrderByDescending(o => o.Id).Take(500).ToListAsync();
        return orders.Select(OrderDto.From).ToList();
    }

    /// <summary>[Admin] Đổi trạng thái theo máy trạng thái (Chờ xác nhận → Đang giao → Hoàn thành).</summary>
    [HttpPut("admin/{id:int}/status")]
    [Authorize(Roles = "admin")]
    public async Task<IActionResult> UpdateStatus(int id, UpdateStatusRequest req) =>
        this.ToActionResult(Map(await workflow.AdminUpdateStatusAsync(id, req.Status, User.Email())));

    /// <summary>[Admin] Thống kê doanh thu 7 ngày gần nhất (chỉ tính đơn đã thanh toán, chưa hủy).</summary>
    [HttpGet("admin/stats")]
    [Authorize(Roles = "admin")]
    public async Task<ActionResult<OrderStats>> Stats()
    {
        var since = DateTime.UtcNow.Date.AddDays(-6);
        var byStatus = await db.Orders.GroupBy(o => o.Status)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count);
        var paid = await db.Orders.AsNoTracking()
            .Where(o => o.PaymentState == PaymentState.Paid && o.Status != OrderStatus.Cancelled)
            .Select(o => new { o.CreatedDate, o.TotalAmount }).ToListAsync();

        var days = Enumerable.Range(0, 7).Select(i => since.AddDays(i)).Select(d =>
        {
            var inDay = paid.Where(o => o.CreatedDate.Date == d).ToList();
            return new DailyRevenue(d.ToString("yyyy-MM-dd"), inDay.Sum(o => o.TotalAmount), inDay.Count);
        }).ToList();

        return new OrderStats(paid.Sum(o => o.TotalAmount), byStatus.Values.Sum(), byStatus, days);
    }

    private static Result<OrderDto> Map(Result<Order> r) =>
        r.Ok ? Result<OrderDto>.Success(OrderDto.From(r.Value!), r.Status) : Result<OrderDto>.Fail(r.Status, r.Error!);
}
