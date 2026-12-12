using System.ComponentModel.DataAnnotations;
using OrderService.Domain;
using OrderService.Services;

namespace OrderService.Contracts;

public record CreateOrderItem(
    [Range(1, int.MaxValue, ErrorMessage = "Mã sản phẩm không hợp lệ")] int ProductId,
    [Range(1, 100, ErrorMessage = "Số lượng từ 1 đến 100")] int Quantity,
    [MaxLength(32)] string? Size = null);

public record CreateOrderRequest(
    [Required(ErrorMessage = "Vui lòng nhập địa chỉ giao hàng")]
    [StringLength(500, MinimumLength = 5, ErrorMessage = "Địa chỉ giao hàng từ 5 đến 500 ký tự")]
    string ShippingAddress,
    [Required, MinLength(1, ErrorMessage = "Giỏ hàng trống"), MaxLength(20, ErrorMessage = "Tối đa 20 dòng sản phẩm")]
    List<CreateOrderItem> Items);

public record CheckoutRequest(
    [Required, RegularExpression("^(Wallet|COD)$", ErrorMessage = "Phương thức thanh toán phải là Wallet hoặc COD")]
    string Method);

public record ConfirmOtpRequest(
    [Required(ErrorMessage = "Vui lòng nhập mã OTP")]
    [RegularExpression(@"^\d{6}$", ErrorMessage = "Mã OTP gồm đúng 6 chữ số")]
    string Otp);

public record CancelOrderRequest([MaxLength(256)] string? Reason);

public record UpdateStatusRequest([Required] string Status);

public record OrderItemDto(int ProductId, string ProductName, string? Size, long UnitPrice, int Quantity, long LineTotal);

public record OrderDto(
    int Id, string UserEmail, string Status, long TotalAmount, string ShippingAddress,
    int? PaymentId, string? PaymentMethod, string PaymentState, string? CancelReason,
    bool CompensationPending, string[] NextStatuses, bool CanCancel, bool CanPay,
    DateTime CreatedDate, DateTime? UpdatedAt, List<OrderItemDto> Items)
{
    public static OrderDto From(Order o) => new(
        o.Id, o.UserEmail, o.Status, o.TotalAmount, o.ShippingAddress,
        o.PaymentId, o.PaymentMethod, o.PaymentState, o.CancelReason, o.CompensationPending,
        OrderStatus.NextOf(o.Status),
        OrderStatus.UserCancellable.Contains(o.Status),
        o.Status == OrderStatus.PendingPayment,
        DateTime.SpecifyKind(o.CreatedDate, DateTimeKind.Utc),
        o.UpdatedAt is null ? null : DateTime.SpecifyKind(o.UpdatedAt.Value, DateTimeKind.Utc),
        o.Items.Select(i => new OrderItemDto(i.ProductId, i.ProductName, i.Size, i.UnitPrice, i.Quantity, i.UnitPrice * i.Quantity)).ToList());
}

public record CheckoutResponse(OrderDto Order, PaymentInfo Payment);

public record DailyRevenue(string Date, long Revenue, int Orders);

public record OrderStats(long TotalRevenue, int TotalOrders, Dictionary<string, int> ByStatus, List<DailyRevenue> Last7Days);
