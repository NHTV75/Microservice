using System.ComponentModel.DataAnnotations;

namespace OrderService.Domain;

/// <summary>Trạng thái đơn (giữ tiếng Việt cho đồng bộ với giao diện cũ) + máy trạng thái.</summary>
public static class OrderStatus
{
    public const string PendingPayment = "Chờ thanh toán";
    public const string Pending = "Chờ xác nhận";
    public const string Shipping = "Đang giao";
    public const string Completed = "Hoàn thành";
    public const string Cancelled = "Đã hủy";

    public static readonly string[] All = { PendingPayment, Pending, Shipping, Completed, Cancelled };

    /// <summary>Các chuyển trạng thái admin được phép thực hiện thủ công.
    /// "Chờ thanh toán" -> "Chờ xác nhận" chỉ xảy ra khi thanh toán thành công (không cho chuyển tay).</summary>
    private static readonly Dictionary<string, string[]> AdminTransitions = new()
    {
        [PendingPayment] = new[] { Cancelled },
        [Pending] = new[] { Shipping, Cancelled },
        [Shipping] = new[] { Completed, Cancelled },
        [Completed] = Array.Empty<string>(),
        [Cancelled] = Array.Empty<string>()
    };

    public static readonly string[] UserCancellable = { PendingPayment, Pending };
    public static readonly string[] AdminCancellable = { PendingPayment, Pending, Shipping };

    public static bool CanAdminTransition(string from, string to) =>
        AdminTransitions.TryGetValue(from, out var next) && next.Contains(to);

    public static string[] NextOf(string from) => AdminTransitions.GetValueOrDefault(from, Array.Empty<string>());
}

public static class PaymentState
{
    public const string Unpaid = "Unpaid";
    public const string AwaitingOtp = "AwaitingOtp";
    public const string CodPending = "CodPending";
    public const string Paid = "Paid";
    public const string Refunded = "Refunded";
    public const string Cancelled = "Cancelled";
}

public class Order
{
    public int Id { get; set; }
    [MaxLength(256)] public string UserEmail { get; set; } = "";
    [MaxLength(32)] public string Status { get; set; } = OrderStatus.PendingPayment;
    public long TotalAmount { get; set; }
    [MaxLength(500)] public string ShippingAddress { get; set; } = "";

    /// <summary>Mã giữ hàng bên user-service (inventory) - dùng để hoàn kho khi hủy.</summary>
    [MaxLength(64)] public string ReservationId { get; set; } = "";

    /// <summary>Header Idempotency-Key của client: gửi lại cùng key -> trả về đơn cũ, không tạo trùng.</summary>
    [MaxLength(64)] public string? IdempotencyKey { get; set; }

    public int? PaymentId { get; set; }
    [MaxLength(16)] public string? PaymentMethod { get; set; }
    [MaxLength(16)] public string PaymentState { get; set; } = Domain.PaymentState.Unpaid;

    /// <summary>Đơn đã hủy nhưng chưa hoàn kho/hoàn tiền xong (service khác lỗi) -> worker sẽ thử lại.</summary>
    public bool CompensationPending { get; set; }
    [MaxLength(256)] public string? CancelReason { get; set; }

    public DateTime CreatedDate { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }
    public List<OrderItem> Items { get; set; } = new();
}

public class OrderItem
{
    public int Id { get; set; }
    public int OrderId { get; set; }
    public int ProductId { get; set; }
    [MaxLength(256)] public string ProductName { get; set; } = "";
    [MaxLength(32)] public string? Size { get; set; }
    public long UnitPrice { get; set; }
    public int Quantity { get; set; }
}
