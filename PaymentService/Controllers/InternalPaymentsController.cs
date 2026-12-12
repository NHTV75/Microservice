using Microsoft.AspNetCore.Mvc;
using PaymentService.Contracts;
using PaymentService.Infrastructure;
using PaymentService.Services;

namespace PaymentService.Controllers;

/// <summary>
/// API nội bộ - chỉ order-service (orchestrator của saga đặt hàng) được gọi.
/// Gateway không định tuyến /internal/* ra ngoài.
/// </summary>
[ApiController]
[Route("internal/payments")]
[InternalOnly]
[Produces("application/json")]
public class InternalPaymentsController(PaymentProcessor processor) : ControllerBase
{
    /// <summary>Tạo giao dịch cho đơn hàng. Ví: gửi OTP email. COD: chờ thu tiền.</summary>
    /// <response code="201">Tạo mới</response>
    /// <response code="200">Đã có giao dịch tương ứng (idempotent)</response>
    /// <response code="402">Số dư ví không đủ</response>
    /// <response code="409">Đơn đã thanh toán / đang có giao dịch khác</response>
    [HttpPost]
    public async Task<IActionResult> Create(CreatePaymentRequest req) =>
        Map(await processor.CreateAsync(new CreatePaymentCommand(req.OrderId, req.UserEmail, req.Amount, req.Method)));

    /// <summary>Xác nhận OTP và trừ tiền ví (transaction nguyên tử).</summary>
    [HttpPost("{id:int}/confirm")]
    public async Task<IActionResult> Confirm(int id, ConfirmPaymentRequest req) =>
        Map(await processor.ConfirmAsync(id, req.UserEmail, req.Otp));

    /// <summary>Gửi lại OTP (tối đa 5 lần).</summary>
    [HttpPost("{id:int}/resend-otp")]
    public async Task<IActionResult> ResendOtp(int id, UserActionRequest req) =>
        Map(await processor.ResendOtpAsync(id, req.UserEmail));

    /// <summary>Hoàn tiền (nếu đã thanh toán) hoặc hủy giao dịch đang chờ. Idempotent.</summary>
    [HttpPost("{id:int}/refund")]
    public async Task<IActionResult> Refund(int id, RefundRequest req) =>
        Map(await processor.RefundAsync(id, req.Reason ?? "Hủy đơn hàng"));

    /// <summary>Xác nhận đã thu tiền COD.</summary>
    [HttpPost("{id:int}/capture")]
    public async Task<IActionResult> Capture(int id) => Map(await processor.CaptureAsync(id));

    private IActionResult Map(Result<Domain.Payment> r) =>
        this.ToActionResult(r.Ok ? Result<PaymentDto>.Success(PaymentDto.From(r.Value!), r.Status)
                                 : Result<PaymentDto>.Fail(r.Status, r.Error!));
}
