extern alias OrderSvc;
extern alias PaymentSvc;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using OrderDto = OrderSvc::OrderService.Contracts.OrderDto;
using CheckoutResponse = OrderSvc::OrderService.Contracts.CheckoutResponse;
using OrderStats = OrderSvc::OrderService.Contracts.OrderStats;
using WalletDto = PaymentSvc::PaymentService.Contracts.WalletDto;

namespace Microservices.Tests;

/// <summary>
/// Integration + E2E + Concurrency tests xuyên suốt OrderService -> PaymentService -> Inventory.
/// </summary>
public class OrderPaymentE2ETests
{
    private static readonly JsonSerializerOptions JsonOpt = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static HttpClient AsUser(OrderServiceFactory factory, string email, string role = "user")
    {
        var c = factory.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestConfig.IssueJwt(email, role));
        return c;
    }

    private static HttpClient AsPaymentUser(PaymentServiceFactory factory, string email, string role = "user")
    {
        var c = factory.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestConfig.IssueJwt(email, role));
        return c;
    }

    [Fact]
    public async Task E2E_WalletCheckoutWithOtp_AndCancelWithCompensation()
    {
        using var payFactory = new PaymentServiceFactory();
        var inventory = new FakeInventoryClient();
        inventory.Seed(1, "Áo thun basic", 150_000, 10);
        using var orderFactory = new OrderServiceFactory(payFactory, inventory);

        using var user = AsUser(orderFactory, "buyer@test.com");
        using var payUser = AsPaymentUser(payFactory, "buyer@test.com");

        // 1. Tạo đơn (mua 2 áo = 300,000đ) -> giữ hàng còn 8
        var createRes = await user.PostAsJsonAsync("/api/orders", new
        {
            shippingAddress = "123 Lê Lợi, Q1, TP.HCM",
            items = new[] { new { productId = 1, quantity = 2 } }
        });
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        var order = (await createRes.Content.ReadFromJsonAsync<OrderDto>(JsonOpt))!;
        Assert.Equal(300_000, order.TotalAmount);
        Assert.Equal("Chờ thanh toán", order.Status);
        Assert.Equal(8, inventory.GetStock(1));

        // 2. Chọn thanh toán Ví -> nhận OTP qua email
        var checkoutRes = await user.PostAsJsonAsync($"/api/orders/{order.Id}/checkout", new { method = "Wallet" });
        Assert.Equal(HttpStatusCode.OK, checkoutRes.StatusCode);
        var checkout = (await checkoutRes.Content.ReadFromJsonAsync<CheckoutResponse>(JsonOpt))!;
        Assert.Equal("AwaitingOtp", checkout.Payment.Status);

        // 3. Xác nhận OTP -> đơn chuyển "Chờ xác nhận", ví bị trừ 300,000đ
        var otp = payFactory.EmailSender.LastOtpFor("buyer@test.com");
        var confirmRes = await user.PostAsJsonAsync($"/api/orders/{order.Id}/checkout/confirm", new { otp });
        Assert.Equal(HttpStatusCode.OK, confirmRes.StatusCode);
        var confirmed = (await confirmRes.Content.ReadFromJsonAsync<CheckoutResponse>(JsonOpt))!;
        Assert.Equal("Chờ xác nhận", confirmed.Order.Status);
        Assert.Equal("Paid", confirmed.Order.PaymentState);

        var walletAfterPay = (await payUser.GetFromJsonAsync<WalletDto>("/api/payments/wallet", JsonOpt))!;
        Assert.Equal(1_700_000, walletAfterPay.Balance);

        // 4. Hủy đơn -> bù trừ Saga: hoàn kho về 10 VÀ hoàn 300,000đ về ví!
        var cancelRes = await user.PostAsJsonAsync($"/api/orders/{order.Id}/cancel", new { reason = "Đổi ý" });
        Assert.Equal(HttpStatusCode.OK, cancelRes.StatusCode);
        var cancelled = (await cancelRes.Content.ReadFromJsonAsync<OrderDto>(JsonOpt))!;
        Assert.Equal("Đã hủy", cancelled.Status);
        Assert.Equal("Refunded", cancelled.PaymentState);
        Assert.False(cancelled.CompensationPending);
        Assert.Equal(10, inventory.GetStock(1));

        var walletAfterRefund = (await payUser.GetFromJsonAsync<WalletDto>("/api/payments/wallet", JsonOpt))!;
        Assert.Equal(2_000_000, walletAfterRefund.Balance);
    }

    [Fact]
    public async Task E2E_CodLifecycle_AdminTransitions_AndRevenueStats()
    {
        using var payFactory = new PaymentServiceFactory();
        var inventory = new FakeInventoryClient();
        inventory.Seed(2, "Giày sneaker", 890_000, 5);
        using var orderFactory = new OrderServiceFactory(payFactory, inventory);

        using var user = AsUser(orderFactory, "cod@test.com");
        using var admin = AsUser(orderFactory, "admin@test.com", "admin");

        // Tạo đơn & chọn COD
        var order = (await (await user.PostAsJsonAsync("/api/orders", new
        {
            shippingAddress = "45 Nguyễn Huệ, Q1",
            items = new[] { new { productId = 2, quantity = 1 } }
        })).Content.ReadFromJsonAsync<OrderDto>(JsonOpt))!;

        var codRes = await user.PostAsJsonAsync($"/api/orders/{order.Id}/checkout", new { method = "COD" });
        Assert.Equal(HttpStatusCode.OK, codRes.StatusCode);
        var cod = (await codRes.Content.ReadFromJsonAsync<CheckoutResponse>(JsonOpt))!;
        Assert.Equal("Chờ xác nhận", cod.Order.Status);
        Assert.Equal("CodPending", cod.Order.PaymentState);

        // Nhảy cóc từ "Chờ xác nhận" sang "Hoàn thành" bị từ chối (409)
        var badSkip = await admin.PutAsJsonAsync($"/api/orders/admin/{order.Id}/status", new { status = "Hoàn thành" });
        Assert.Equal(HttpStatusCode.Conflict, badSkip.StatusCode);

        // Chuyển đúng quy trình: Chờ xác nhận -> Đang giao -> Hoàn thành (tự thu tiền COD)
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/orders/admin/{order.Id}/status", new { status = "Đang giao" })).StatusCode);
        var doneRes = await admin.PutAsJsonAsync($"/api/orders/admin/{order.Id}/status", new { status = "Hoàn thành" });
        Assert.Equal(HttpStatusCode.OK, doneRes.StatusCode);
        var done = (await doneRes.Content.ReadFromJsonAsync<OrderDto>(JsonOpt))!;
        Assert.Equal("Hoàn thành", done.Status);
        Assert.Equal("Paid", done.PaymentState);

        // Thống kê doanh thu ghi nhận đúng 890,000đ
        var stats = (await admin.GetFromJsonAsync<OrderStats>("/api/orders/admin/stats", JsonOpt))!;
        Assert.Equal(890_000, stats.TotalRevenue);
        Assert.Equal(1, stats.TotalOrders);
    }

    [Fact]
    public async Task E2E_IdempotencyKey_ParallelCreateOrder_CreatesStrictlyOneOrder()
    {
        using var payFactory = new PaymentServiceFactory();
        var inventory = new FakeInventoryClient();
        inventory.Seed(1, "Áo thun", 100_000, 20);
        using var orderFactory = new OrderServiceFactory(payFactory, inventory);

        using var user = AsUser(orderFactory, "idem@test.com");
        var key = Guid.NewGuid().ToString("N");

        var tasks = Enumerable.Range(0, 8).Select(_ =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/api/orders")
            {
                Content = JsonContent.Create(new
                {
                    shippingAddress = "10 Trần Hưng Đạo",
                    items = new[] { new { productId = 1, quantity = 2 } }
                })
            };
            req.Headers.Add("Idempotency-Key", key);
            return user.SendAsync(req);
        });

        var responses = await Task.WhenAll(tasks);
        var orderIds = new List<int>();
        foreach (var r in responses)
        {
            Assert.True(r.IsSuccessStatusCode, $"Expected 2xx, got {r.StatusCode}");
            var dto = (await r.Content.ReadFromJsonAsync<OrderDto>(JsonOpt))!;
            orderIds.Add(dto.Id);
        }

        // Chỉ tạo ĐÚNG 1 đơn hàng và chỉ trừ kho ĐÚNG 2 cái (20 -> 18)
        Assert.Single(orderIds.Distinct());
        Assert.Equal(18, inventory.GetStock(1));
    }

    [Fact]
    public async Task Concurrency_Scenario_MultipleUsersBuyingLastStock_NoOverselling()
    {
        using var payFactory = new PaymentServiceFactory();
        var inventory = new FakeInventoryClient();
        inventory.Seed(9, "Sản phẩm giới hạn", 500_000, 3); // chỉ còn đúng 3 cái!
        using var orderFactory = new OrderServiceFactory(payFactory, inventory);

        // 10 người dùng khác nhau cùng đặt mua 1 cái CÙNG LÚC
        var tasks = Enumerable.Range(1, 10).Select(async i =>
        {
            using var client = AsUser(orderFactory, $"user{i}@test.com");
            return await client.PostAsJsonAsync("/api/orders", new
            {
                shippingAddress = $"Số {i} Đường ABC, TP.HCM",
                items = new[] { new { productId = 9, quantity = 1 } }
            });
        });

        var responses = await Task.WhenAll(tasks);
        Assert.Equal(3, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(7, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal(0, inventory.GetStock(9)); // Không bao giờ âm!
    }

    [Fact]
    public async Task E2E_Security_AndTracingHeader()
    {
        using var payFactory = new PaymentServiceFactory();
        var inventory = new FakeInventoryClient();
        inventory.Seed(1, "Áo thun", 100_000, 10);
        using var orderFactory = new OrderServiceFactory(payFactory, inventory);

        using var userA = AsUser(orderFactory, "a@test.com");
        using var userB = AsUser(orderFactory, "b@test.com");

        // X-Request-ID được giữ nguyên trả về client
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/orders")
        {
            Content = JsonContent.Create(new
            {
                shippingAddress = "100 Hai Bà Trưng",
                items = new[] { new { productId = 1, quantity = 1 } }
            })
        };
        req.Headers.Add("X-Request-ID", "trace-demo-12345");
        var res = await userA.SendAsync(req);
        Assert.Equal("trace-demo-12345", res.Headers.GetValues("X-Request-ID").Single());
        var order = (await res.Content.ReadFromJsonAsync<OrderDto>(JsonOpt))!;

        // User B không xem được đơn của User A, không vào được API admin
        Assert.Equal(HttpStatusCode.NotFound, (await userB.GetAsync($"/api/orders/{order.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await userB.GetAsync("/api/orders/admin")).StatusCode);
    }

    [Fact]
    public async Task E2E_MaintenanceWorker_CancelsExpiredUnpaidOrder_AndReleasesStock()
    {
        using var payFactory = new PaymentServiceFactory();
        var inventory = new FakeInventoryClient();
        inventory.Seed(1, "Áo thun", 100_000, 10);
        using var orderFactory = new OrderServiceFactory(payFactory, inventory);

        using var user = AsUser(orderFactory, "timeout@test.com");
        var order = (await (await user.PostAsJsonAsync("/api/orders", new
        {
            shippingAddress = "77 Võ Văn Tần",
            items = new[] { new { productId = 1, quantity = 4 } }
        })).Content.ReadFromJsonAsync<OrderDto>(JsonOpt))!;
        Assert.Equal(6, inventory.GetStock(1));

        // Đẩy thời gian tạo đơn lùi 30 phút để mô phỏng quá hạn thanh toán
        using (var scope = orderFactory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrderSvc::OrderService.Data.OrderDbContext>();
            await db.Orders.Where(o => o.Id == order.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.CreatedDate, DateTime.UtcNow.AddMinutes(-30)));
        }

        // Chạy worker bảo trì 1 lượt
        var worker = new OrderSvc::OrderService.Services.OrderMaintenanceWorker(
            orderFactory.Services.GetRequiredService<IServiceScopeFactory>(),
            orderFactory.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>(),
            orderFactory.Services.GetRequiredService<Microsoft.Extensions.Logging.ILogger<OrderSvc::OrderService.Services.OrderMaintenanceWorker>>());
        await worker.RunOnceAsync(new OrderSvc::OrderService.Services.MaintenanceOptions { UnpaidOrderTimeoutMinutes = 15 });

        var reloaded = (await user.GetFromJsonAsync<OrderDto>($"/api/orders/{order.Id}", JsonOpt))!;
        Assert.Equal("Đã hủy", reloaded.Status);
        Assert.Equal("Quá hạn thanh toán", reloaded.CancelReason);
        Assert.Equal(10, inventory.GetStock(1)); // Đã hoàn đủ 4 cái về kho
    }

    [Fact]
    public async Task E2E_OrderWithMultipleSizes_PersistsDistinctSizeLines()
    {
        using var payFactory = new PaymentServiceFactory();
        var inventory = new FakeInventoryClient();
        inventory.Seed(10, "Giày sân cỏ TF", 890_000, 10);
        using var orderFactory = new OrderServiceFactory(payFactory, inventory);

        using var user = AsUser(orderFactory, "sizes@test.com");
        var res = await user.PostAsJsonAsync("/api/orders", new
        {
            shippingAddress = "12 Nguyễn Trãi, Q5",
            items = new[]
            {
                new { productId = 10, quantity = 1, size = "41" },
                new { productId = 10, quantity = 2, size = "42" }
            }
        });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var order = (await res.Content.ReadFromJsonAsync<OrderDto>(JsonOpt))!;

        Assert.Equal(2, order.Items.Count);
        Assert.Contains(order.Items, i => i.Size == "41" && i.Quantity == 1);
        Assert.Contains(order.Items, i => i.Size == "42" && i.Quantity == 2);
        Assert.Equal(890_000 * 3, order.TotalAmount);
        Assert.Equal(7, inventory.GetStock(10));
    }
}
