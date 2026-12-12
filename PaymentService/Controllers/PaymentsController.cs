using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PaymentService.Contracts;
using PaymentService.Data;
using PaymentService.Domain;
using PaymentService.Infrastructure;
using PaymentService.Services;

namespace PaymentService.Controllers;

/// <summary>API cho người dùng/admin: ví, lịch sử giao dịch.</summary>
[ApiController]
[Route("api/payments")]
[Authorize]
[Produces("application/json")]
public class PaymentsController(PaymentDbContext db, WalletService wallets, TopUpService topUps) : ControllerBase
{
    /// <summary>Lịch sử giao dịch thanh toán của tôi.</summary>
    [HttpGet("me")]
    public async Task<ActionResult<List<PaymentDto>>> Mine()
    {
        var email = User.Email();
        var list = await db.Payments.AsNoTracking().Where(p => p.UserEmail == email)
            .OrderByDescending(p => p.Id).Take(100).ToListAsync();
        return list.Select(p => PaymentDto.From(p)).ToList();
    }

    /// <summary>Ví của tôi: số dư + biến động số dư gần đây.</summary>
    [HttpGet("wallet")]
    public async Task<ActionResult<WalletDto>> Wallet()
    {
        var email = User.Email();
        var wallet = await wallets.EnsureAsync(email);
        var tx = await db.WalletTransactions.AsNoTracking().Where(t => t.UserEmail == email)
            .OrderByDescending(t => t.Id).Take(50).ToListAsync();
        return new WalletDto(wallet.UserEmail, wallet.Balance, tx);
    }

    /// <summary>Chi tiết giao dịch (chủ giao dịch hoặc admin).</summary>
    [HttpGet("{id:int}")]
    public async Task<ActionResult<PaymentDto>> GetById(int id)
    {
        var p = await db.Payments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
        if (p is null) return Problem(detail: "Không tìm thấy giao dịch", statusCode: 404);
        if (!User.IsAdmin() && p.UserEmail != User.Email()) return Problem(detail: "Không có quyền xem giao dịch này", statusCode: 403);
        return PaymentDto.From(p);
    }

    // ================= ADMIN =================

    /// <summary>[Admin] Danh sách giao dịch, lọc theo trạng thái.</summary>
    [HttpGet("admin")]
    [Authorize(Roles = "admin")]
    public async Task<ActionResult<List<PaymentDto>>> All([FromQuery] string? status)
    {
        var q = db.Payments.AsNoTracking();
        if (!string.IsNullOrEmpty(status))
        {
            if (!Enum.TryParse<PaymentStatus>(status, true, out var st))
                return Problem(detail: "Trạng thái không hợp lệ", statusCode: 400);
            q = q.Where(p => p.Status == st);
        }
        var list = await q.OrderByDescending(p => p.Id).Take(500).ToListAsync();
        return list.Select(p => PaymentDto.From(p)).ToList();
    }

    /// <summary>[Admin] Danh sách ví.</summary>
    [HttpGet("admin/wallets")]
    [Authorize(Roles = "admin")]
    public async Task<ActionResult<List<Wallet>>> Wallets() =>
        await db.Wallets.AsNoTracking().OrderBy(w => w.UserEmail).ToListAsync();

    /// <summary>[Admin] Nạp tiền trực tiếp vào ví người dùng.</summary>
    [HttpPost("admin/wallets/topup")]
    [Authorize(Roles = "admin")]
    public async Task<ActionResult<Wallet>> TopUp(TopUpRequest req)
    {
        await wallets.CreditAsync(req.UserEmail, req.Amount, LedgerType.TopUp, null, $"Admin {User.Email()} nạp tiền");
        return await db.Wallets.AsNoTracking().FirstAsync(w => w.UserEmail == req.UserEmail);
    }

    // ================= NẠP TIỀN QUA QR (KHÁCH TẠO YÊU CẦU -> ADMIN XÁC NHẬN) =================

    /// <summary>Lấy ảnh QR và thông tin chuyển khoản do Admin tải lên.</summary>
    [HttpGet("topup/qr")]
    public Task<QrConfigDto> GetTopUpQr() => topUps.GetQrAsync();

    /// <summary>Khách tạo yêu cầu nạp tiền qua QR (trạng thái Pending, chưa cộng tiền).</summary>
    [HttpPost("topup-requests")]
    public async Task<IActionResult> CreateTopUpRequest(CreateTopUpRequestDto req) =>
        this.ToActionResult(await topUps.CreateRequestAsync(User.Email(), req));

    /// <summary>Danh sách yêu cầu nạp tiền của tôi.</summary>
    [HttpGet("topup-requests/me")]
    public async Task<ActionResult<List<TopUpRequestDto>>> MyTopUpRequests()
    {
        var email = User.Email();
        var list = await db.TopUpRequests.AsNoTracking()
            .Where(r => r.UserEmail == email)
            .OrderByDescending(r => r.Id).Take(50).ToListAsync();
        return list.Select(TopUpRequestDto.From).ToList();
    }

    /// <summary>[Admin] Tải lên / cập nhật ảnh QR và thông tin tài khoản nhận tiền.</summary>
    [HttpPut("admin/topup/qr")]
    [Authorize(Roles = "admin")]
    public async Task<IActionResult> SaveTopUpQr(SaveQrRequest req) =>
        this.ToActionResult(await topUps.SaveQrAsync(req, User.Email()));

    /// <summary>[Admin] Danh sách yêu cầu nạp tiền của khách, lọc theo trạng thái.</summary>
    [HttpGet("admin/topup-requests")]
    [Authorize(Roles = "admin")]
    public async Task<ActionResult<List<TopUpRequestDto>>> AllTopUpRequests([FromQuery] string? status)
    {
        var q = db.TopUpRequests.AsNoTracking();
        if (!string.IsNullOrEmpty(status))
        {
            if (!Enum.TryParse<TopUpStatus>(status, true, out var st))
                return Problem(detail: "Trạng thái không hợp lệ", statusCode: 400);
            q = q.Where(r => r.Status == st);
        }
        var list = await q.OrderByDescending(r => r.Id).Take(200).ToListAsync();
        return list.Select(TopUpRequestDto.From).ToList();
    }

    /// <summary>[Admin] Xác nhận đã nhận tiền chuyển khoản -> cộng tiền vào ví khách (nguyên tử, chống duyệt trùng).</summary>
    [HttpPost("admin/topup-requests/{id:int}/approve")]
    [Authorize(Roles = "admin")]
    public async Task<IActionResult> ApproveTopUp(int id, [FromBody] ReviewTopUpRequest? req) =>
        this.ToActionResult(await topUps.ApproveAsync(id, User.Email(), req?.AdminNote));

    /// <summary>[Admin] Từ chối yêu cầu nạp tiền.</summary>
    [HttpPost("admin/topup-requests/{id:int}/reject")]
    [Authorize(Roles = "admin")]
    public async Task<IActionResult> RejectTopUp(int id, [FromBody] ReviewTopUpRequest? req) =>
        this.ToActionResult(await topUps.RejectAsync(id, User.Email(), req?.AdminNote));
}
