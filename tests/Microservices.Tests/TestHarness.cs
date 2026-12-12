extern alias OrderSvc;
extern alias PaymentSvc;

using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;

namespace Microservices.Tests;

public static class TestConfig
{
    public const string JwtSecret = "test_secret_key_for_automated_tests_32chars!";
    public const string InternalKey = "test-internal-key";

    public static string IssueJwt(string email, string role = "user")
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtSecret));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            claims: [new Claim("sub", email), new Claim("role", role)],
            expires: DateTime.UtcNow.AddHours(1),
            signingCredentials: creds);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}

/// <summary>Bắt toàn bộ email OTP mà payment-service gửi ra để test kiểm chứng.</summary>
public sealed class FakeEmailSender : PaymentSvc::PaymentService.Services.IEmailSender
{
    public record SentEmail(string To, string Subject, string Body);
    public ConcurrentQueue<SentEmail> Inbox { get; } = new();

    public Task SendAsync(string to, string subject, string body, CancellationToken ct = default)
    {
        Inbox.Enqueue(new SentEmail(to, subject, body));
        return Task.CompletedTask;
    }

    public string LastOtpFor(string email)
    {
        var mail = Inbox.Reverse().FirstOrDefault(m => m.To == email && m.Body.Contains("OTP"));
        if (mail is null) throw new InvalidOperationException($"Không tìm thấy email OTP cho {email}");
        var match = Regex.Match(mail.Body, @"\b(\d{6})\b");
        if (!match.Success) throw new InvalidOperationException($"Không trích xuất được mã OTP từ: {mail.Body}");
        return match.Groups[1].Value;
    }
}

/// <summary>Giả lập kho hàng (user-service) với thao tác trừ/hoàn kho nguyên tử và idempotent giống hệt bản Python.</summary>
public sealed class FakeInventoryClient : OrderSvc::OrderService.Services.IInventoryClient
{
    private readonly object _lock = new();
    private readonly Dictionary<int, (string Name, long Price, int Stock)> _products = new();
    private readonly Dictionary<string, (string Status, List<OrderSvc::OrderService.Services.ReservedLine> Lines)> _reservations = new();

    public void Seed(int productId, string name, long price, int stock)
    {
        lock (_lock) _products[productId] = (name, price, stock);
    }

    public int GetStock(int productId)
    {
        lock (_lock) return _products[productId].Stock;
    }

    public Task<OrderSvc::OrderService.Infrastructure.Result<List<OrderSvc::OrderService.Services.ReservedLine>>> ReserveAsync(
        string reservationId, IReadOnlyList<(int ProductId, int Quantity, string? Size)> items)
    {
        lock (_lock)
        {
            if (_reservations.TryGetValue(reservationId, out var existing))
            {
                return Task.FromResult(existing.Status == "reserved"
                    ? OrderSvc::OrderService.Infrastructure.Result<List<OrderSvc::OrderService.Services.ReservedLine>>.Success(existing.Lines)
                    : OrderSvc::OrderService.Infrastructure.Result<List<OrderSvc::OrderService.Services.ReservedLine>>.Fail(409, "Reservation đã được giải phóng"));
            }

            foreach (var g in items.GroupBy(i => i.ProductId))
            {
                if (!_products.TryGetValue(g.Key, out var p))
                    return Task.FromResult(OrderSvc::OrderService.Infrastructure.Result<List<OrderSvc::OrderService.Services.ReservedLine>>.Fail(404, $"Không tìm thấy sản phẩm #{g.Key}"));
                if (p.Stock < g.Sum(x => x.Quantity))
                    return Task.FromResult(OrderSvc::OrderService.Infrastructure.Result<List<OrderSvc::OrderService.Services.ReservedLine>>.Fail(409, $"Sản phẩm '{p.Name}' không đủ tồn kho"));
            }

            var lines = new List<OrderSvc::OrderService.Services.ReservedLine>();
            foreach (var (pid, qty, size) in items)
            {
                var p = _products[pid];
                _products[pid] = (p.Name, p.Price, p.Stock - qty);
                lines.Add(new OrderSvc::OrderService.Services.ReservedLine(pid, p.Name, p.Price, qty, size));
            }
            _reservations[reservationId] = ("reserved", lines);
            return Task.FromResult(OrderSvc::OrderService.Infrastructure.Result<List<OrderSvc::OrderService.Services.ReservedLine>>.Success(lines));
        }
    }

    public Task<bool> ReleaseAsync(string reservationId)
    {
        lock (_lock)
        {
            if (!_reservations.TryGetValue(reservationId, out var existing))
            {
                _reservations[reservationId] = ("released", []);
                return Task.FromResult(true);
            }
            if (existing.Status == "reserved")
            {
                foreach (var l in existing.Lines)
                {
                    var p = _products[l.ProductId];
                    _products[l.ProductId] = (p.Name, p.Price, p.Stock + l.Quantity);
                }
                _reservations[reservationId] = ("released", existing.Lines);
            }
            return Task.FromResult(true);
        }
    }
}

public sealed class PaymentServiceFactory : WebApplicationFactory<PaymentSvc::Program>
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"payment_test_{Guid.NewGuid():N}.db");
    public FakeEmailSender EmailSender { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, cfg) =>
        {
            cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = $"Data Source={_dbPath};Default Timeout=30",
                ["Jwt:Secret"] = TestConfig.JwtSecret,
                ["Internal:ApiKey"] = TestConfig.InternalKey,
                ["Services:UserServiceUrl"] = "",
                ["Payment:InitialWalletBalance"] = "2000000",
                ["Payment:OtpTtlSeconds"] = "300",
                ["Payment:OtpMaxAttempts"] = "5"
            });
        });

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<PaymentSvc::PaymentService.Services.IEmailSender>();
            services.AddSingleton<PaymentSvc::PaymentService.Services.IEmailSender>(EmailSender);
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) TryDeleteDb(_dbPath);
    }

    internal static void TryDeleteDb(string path)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try { if (File.Exists(path + suffix)) File.Delete(path + suffix); } catch { }
        }
    }
}

public sealed class OrderServiceFactory(PaymentServiceFactory paymentFactory, FakeInventoryClient inventory)
    : WebApplicationFactory<OrderSvc::Program>
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"order_test_{Guid.NewGuid():N}.db");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, cfg) =>
        {
            cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = $"Data Source={_dbPath};Default Timeout=30",
                ["Jwt:Secret"] = TestConfig.JwtSecret,
                ["Internal:ApiKey"] = TestConfig.InternalKey,
                ["Services:UserServiceUrl"] = "",
                ["Services:ProductServiceUrl"] = "http://product-service.test",
                ["Services:PaymentServiceUrl"] = paymentFactory.Server.BaseAddress.ToString(),
                ["Maintenance:Enabled"] = "false",
                ["Maintenance:UnpaidOrderTimeoutMinutes"] = "15"
            });
        });

        builder.ConfigureServices(services =>
        {
            // Thay InventoryClient bằng FakeInventoryClient (đồng bộ nguyên tử)
            services.RemoveAll<OrderSvc::OrderService.Services.IInventoryClient>();
            services.AddSingleton<OrderSvc::OrderService.Services.IInventoryClient>(inventory);

            // Đấu nối thẳng HttpClient của PaymentClient vào TestServer thật của PaymentService
            services.AddHttpClient<OrderSvc::OrderService.Services.IPaymentClient, OrderSvc::OrderService.Services.PaymentClient>()
                .ConfigurePrimaryHttpMessageHandler(() => paymentFactory.Server.CreateHandler());
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) PaymentServiceFactory.TryDeleteDb(_dbPath);
    }
}
