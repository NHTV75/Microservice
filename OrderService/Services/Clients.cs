using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OrderService.Infrastructure;

namespace OrderService.Services;

// ===================== Hợp đồng gọi sang service khác =====================

public record ReservedLine(
    [property: JsonPropertyName("product_id")] int ProductId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("unit_price")] long UnitPrice,
    [property: JsonPropertyName("quantity")] int Quantity,
    [property: JsonPropertyName("size")] string? Size = null);

public record PaymentInfo(
    int Id, int OrderId, string UserEmail, long Amount, string Method, string Status,
    string TransactionCode, string? FailureReason, DateTime? OtpExpiresAt, string? OtpSentTo, int OtpAttemptsLeft);

/// <summary>Inventory nằm trong product-service (Python/FastAPI) - nơi sở hữu bảng products.</summary>
public interface IInventoryClient
{
    Task<Result<List<ReservedLine>>> ReserveAsync(string reservationId, IReadOnlyList<(int ProductId, int Quantity, string? Size)> items);
    Task<bool> ReleaseAsync(string reservationId);
}

public interface IPaymentClient
{
    Task<Result<PaymentInfo>> CreateAsync(int orderId, string userEmail, long amount, string method);
    Task<Result<PaymentInfo>> ConfirmAsync(int paymentId, string userEmail, string otp);
    Task<Result<PaymentInfo>> ResendOtpAsync(int paymentId, string userEmail);
    Task<Result<PaymentInfo>> RefundAsync(int paymentId, string reason);
    Task<Result<PaymentInfo>> CaptureAsync(int paymentId);
}

// ===================== Hiện thực REST =====================

internal static class Downstream
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Đọc thông điệp lỗi từ ProblemDetails (.NET) hoặc {"detail": ...} (FastAPI).</summary>
    public static async Task<string> ReadErrorAsync(HttpResponseMessage res)
    {
        try
        {
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            if (doc.RootElement.TryGetProperty("detail", out var d))
                return d.ValueKind == JsonValueKind.String ? d.GetString()! : d.ToString();
            if (doc.RootElement.TryGetProperty("title", out var t)) return t.GetString() ?? "";
        }
        catch (JsonException) { }
        return $"Lỗi từ service phụ thuộc (HTTP {(int)res.StatusCode})";
    }

    public static async Task<Result<T>> SendAsync<T>(HttpClient http, HttpMethod method, string url, object? body,
        string serviceName, ILogger log)
    {
        try
        {
            using var req = new HttpRequestMessage(method, url);
            if (body is not null) req.Content = JsonContent.Create(body, options: Json);
            using var res = await http.SendAsync(req);
            if (res.IsSuccessStatusCode)
                return Result<T>.Success((await res.Content.ReadFromJsonAsync<T>(Json))!, (int)res.StatusCode);

            var error = await ReadErrorAsync(res);
            // 5xx của service phụ thuộc -> trả về 502 cho client
            var status = (int)res.StatusCode >= 500 ? 502 : (int)res.StatusCode;
            return Result<T>.Fail(status, error);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            log.LogError(ex, "Không gọi được {Service}: {Method} {Url}", serviceName, method, url);
            return Result<T>.Fail(503, $"{serviceName} tạm thời không khả dụng, vui lòng thử lại sau");
        }
    }
}

public class InventoryClient(HttpClient http, ILogger<InventoryClient> log) : IInventoryClient
{
    public Task<Result<List<ReservedLine>>> ReserveAsync(string reservationId, IReadOnlyList<(int ProductId, int Quantity, string? Size)> items) =>
        Downstream.SendAsync<List<ReservedLine>>(http, HttpMethod.Post, "internal/inventory/reserve", new
        {
            reservation_id = reservationId,
            items = items.Select(i => new { product_id = i.ProductId, quantity = i.Quantity, size = i.Size ?? "" })
        }, "Product service (kho hàng)", log);

    public async Task<bool> ReleaseAsync(string reservationId)
    {
        var r = await Downstream.SendAsync<JsonElement>(http, HttpMethod.Post, "internal/inventory/release",
            new { reservation_id = reservationId }, "Product service (kho hàng)", log);
        return r.Ok;
    }
}

public class PaymentClient(HttpClient http, ILogger<PaymentClient> log) : IPaymentClient
{
    private const string Name = "Payment service";

    public Task<Result<PaymentInfo>> CreateAsync(int orderId, string userEmail, long amount, string method) =>
        Downstream.SendAsync<PaymentInfo>(http, HttpMethod.Post, "internal/payments",
            new { orderId, userEmail, amount, method }, Name, log);

    public Task<Result<PaymentInfo>> ConfirmAsync(int paymentId, string userEmail, string otp) =>
        Downstream.SendAsync<PaymentInfo>(http, HttpMethod.Post, $"internal/payments/{paymentId}/confirm",
            new { userEmail, otp }, Name, log);

    public Task<Result<PaymentInfo>> ResendOtpAsync(int paymentId, string userEmail) =>
        Downstream.SendAsync<PaymentInfo>(http, HttpMethod.Post, $"internal/payments/{paymentId}/resend-otp",
            new { userEmail }, Name, log);

    public Task<Result<PaymentInfo>> RefundAsync(int paymentId, string reason) =>
        Downstream.SendAsync<PaymentInfo>(http, HttpMethod.Post, $"internal/payments/{paymentId}/refund",
            new { reason }, Name, log);

    public Task<Result<PaymentInfo>> CaptureAsync(int paymentId) =>
        Downstream.SendAsync<PaymentInfo>(http, HttpMethod.Post, $"internal/payments/{paymentId}/capture",
            null, Name, log);
}

/// <summary>Gắn X-Internal-Key và chuyển tiếp X-Request-ID cho mọi lời gọi nội bộ (tracing).</summary>
public class InternalCallHandler(IHttpContextAccessor accessor, IConfiguration cfg) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        request.Headers.TryAddWithoutValidation(InternalOnlyAttribute.Header, cfg["Internal:ApiKey"]);
        var rid = accessor.HttpContext?.TraceIdentifier;
        if (!string.IsNullOrEmpty(rid)) request.Headers.TryAddWithoutValidation(RequestIdMiddleware.Header, rid);
        return base.SendAsync(request, ct);
    }
}
