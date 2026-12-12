extern alias PaymentSvc;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using PaymentDto = PaymentSvc::PaymentService.Contracts.PaymentDto;
using WalletDto = PaymentSvc::PaymentService.Contracts.WalletDto;
using QrConfigDto = PaymentSvc::PaymentService.Contracts.QrConfigDto;
using TopUpRequestDto = PaymentSvc::PaymentService.Contracts.TopUpRequestDto;

namespace Microservices.Tests;

public class PaymentServiceTests
{
    private static readonly JsonSerializerOptions JsonOpt = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static HttpClient CreateInternalClient(PaymentServiceFactory factory)
    {
        var c = factory.CreateClient();
        c.DefaultRequestHeaders.Add("X-Internal-Key", TestConfig.InternalKey);
        return c;
    }

    private static HttpClient CreateUserClient(PaymentServiceFactory factory, string email, string role = "user")
    {
        var c = factory.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestConfig.IssueJwt(email, role));
        return c;
    }

    [Fact]
    public async Task InternalApi_RejectsMissingOrWrongKey()
    {
        using var factory = new PaymentServiceFactory();
        using var raw = factory.CreateClient();

        var res = await raw.PostAsJsonAsync("/internal/payments", new { orderId = 1, userEmail = "a@test.com", amount = 10000, method = "COD" });
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);

        raw.DefaultRequestHeaders.Add("X-Internal-Key", "wrong-key");
        var res2 = await raw.PostAsJsonAsync("/internal/payments", new { orderId = 1, userEmail = "a@test.com", amount = 10000, method = "COD" });
        Assert.Equal(HttpStatusCode.Forbidden, res2.StatusCode);
    }

    [Fact]
    public async Task WalletPayment_OtpFlow_HappyPath()
    {
        using var factory = new PaymentServiceFactory();
        using var internalClient = CreateInternalClient(factory);
        using var userClient = CreateUserClient(factory, "alice@test.com");

        // 1. Tạo thanh toán bằng ví -> AwaitingOtp + gửi OTP qua email
        var createRes = await internalClient.PostAsJsonAsync("/internal/payments", new
        {
            orderId = 101, userEmail = "alice@test.com", amount = 350_000, method = "Wallet"
        });
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        var payment = (await createRes.Content.ReadFromJsonAsync<PaymentDto>(JsonOpt))!;
        Assert.Equal("AwaitingOtp", payment.Status);
        Assert.NotNull(payment.OtpExpiresAt);

        // 2. Lấy OTP từ email giả lập và xác nhận
        var otp = factory.EmailSender.LastOtpFor("alice@test.com");
        var confirmRes = await internalClient.PostAsJsonAsync($"/internal/payments/{payment.Id}/confirm", new
        {
            userEmail = "alice@test.com", otp
        });
        Assert.Equal(HttpStatusCode.OK, confirmRes.StatusCode);
        var done = (await confirmRes.Content.ReadFromJsonAsync<PaymentDto>(JsonOpt))!;
        Assert.Equal("Succeeded", done.Status);

        // 3. Kiểm tra số dư ví và sổ cái
        var wallet = (await userClient.GetFromJsonAsync<WalletDto>("/api/payments/wallet", JsonOpt))!;
        Assert.Equal(1_650_000, wallet.Balance); // 2,000,000 - 350,000
        Assert.Equal(2, wallet.Transactions.Count); // Initial + Debit
    }

    [Fact]
    public async Task WalletPayment_WrongOtp_ExceedsMaxAttempts_FailsPayment()
    {
        using var factory = new PaymentServiceFactory();
        using var internalClient = CreateInternalClient(factory);
        using var userClient = CreateUserClient(factory, "bob@test.com");

        var createRes = await internalClient.PostAsJsonAsync("/internal/payments", new
        {
            orderId = 102, userEmail = "bob@test.com", amount = 200_000, method = "Wallet"
        });
        var payment = (await createRes.Content.ReadFromJsonAsync<PaymentDto>(JsonOpt))!;

        var realOtp = factory.EmailSender.LastOtpFor("bob@test.com");
        var wrongOtp = realOtp == "000000" ? "111111" : "000000";

        for (var i = 0; i < 5; i++)
        {
            var r = await internalClient.PostAsJsonAsync($"/internal/payments/{payment.Id}/confirm", new
            {
                userEmail = "bob@test.com", otp = wrongOtp
            });
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        }

        // Lần thứ 6 dùng OTP đúng cũng bị từ chối vì giao dịch đã Failed
        var afterRes = await internalClient.PostAsJsonAsync($"/internal/payments/{payment.Id}/confirm", new
        {
            userEmail = "bob@test.com", otp = realOtp
        });
        Assert.Equal(HttpStatusCode.Conflict, afterRes.StatusCode);

        // Ví không bị trừ tiền
        var wallet = (await userClient.GetFromJsonAsync<WalletDto>("/api/payments/wallet", JsonOpt))!;
        Assert.Equal(2_000_000, wallet.Balance);
    }

    [Fact]
    public async Task WalletPayment_InsufficientBalance_Returns402()
    {
        using var factory = new PaymentServiceFactory();
        using var internalClient = CreateInternalClient(factory);

        var res = await internalClient.PostAsJsonAsync("/internal/payments", new
        {
            orderId = 103, userEmail = "poor@test.com", amount = 5_000_000, method = "Wallet"
        });
        Assert.Equal(HttpStatusCode.PaymentRequired, res.StatusCode);
    }

    [Fact]
    public async Task Concurrency_Scenario1_ConfirmSamePaymentInParallel_DebitsWalletStrictlyOnce()
    {
        using var factory = new PaymentServiceFactory();
        using var internalClient = CreateInternalClient(factory);
        using var userClient = CreateUserClient(factory, "doublepay@test.com");

        // Tạo 1 giao dịch 500,000đ
        var createRes = await internalClient.PostAsJsonAsync("/internal/payments", new
        {
            orderId = 201, userEmail = "doublepay@test.com", amount = 500_000, method = "Wallet"
        });
        var payment = (await createRes.Content.ReadFromJsonAsync<PaymentDto>(JsonOpt))!;
        var otp = factory.EmailSender.LastOtpFor("doublepay@test.com");

        // Gửi 10 request xác nhận OTP CÙNG LÚC cho CÙNG 1 giao dịch
        var tasks = Enumerable.Range(0, 10).Select(_ =>
            internalClient.PostAsJsonAsync($"/internal/payments/{payment.Id}/confirm", new
            {
                userEmail = "doublepay@test.com", otp
            }));
        var responses = await Task.WhenAll(tasks);

        // Tất cả đều trả về 200 (idempotent) và số tiền CHỈ BỊ TRỪ ĐÚNG 1 LẦN
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));

        var wallet = (await userClient.GetFromJsonAsync<WalletDto>("/api/payments/wallet", JsonOpt))!;
        Assert.Equal(1_500_000, wallet.Balance); // 2,000,000 - 500,000 (KHÔNG bị trừ 10 lần!)
        Assert.Equal(1, wallet.Transactions.Count(t => t.Type.ToString() == "Debit"));
    }

    [Fact]
    public async Task Concurrency_Scenario1b_CreatePaymentSameOrderInParallel_OnlyOneActivePayment()
    {
        using var factory = new PaymentServiceFactory();
        using var internalClient = CreateInternalClient(factory);

        var tasks = Enumerable.Range(0, 10).Select(_ =>
            internalClient.PostAsJsonAsync("/internal/payments", new
            {
                orderId = 202, userEmail = "racecreate@test.com", amount = 100_000, method = "Wallet"
            }));
        var responses = await Task.WhenAll(tasks);

        var dtos = new List<PaymentDto>();
        foreach (var r in responses)
        {
            Assert.True(r.IsSuccessStatusCode, $"Expected 2xx, got {r.StatusCode}");
            dtos.Add((await r.Content.ReadFromJsonAsync<PaymentDto>(JsonOpt))!);
        }
        // Mọi request đều nhận về CÙNG 1 payment Id (unique index UX_Payments_ActiveOrder bảo vệ)
        Assert.Single(dtos.Select(d => d.Id).Distinct());
    }

    [Fact]
    public async Task Concurrency_Scenario2_MultipleOrdersExceedingWalletBalance_NeverOverdrafts()
    {
        using var factory = new PaymentServiceFactory();
        using var internalClient = CreateInternalClient(factory);
        using var userClient = CreateUserClient(factory, "overdraft@test.com");

        // Ví có 2,000,000đ. Tạo 5 đơn hàng khác nhau, mỗi đơn 1,200,000đ (chỉ đủ tiền trả tối đa 1 đơn!)
        var items = new List<(int PaymentId, string Otp)>();
        for (var i = 1; i <= 5; i++)
        {
            var r = await internalClient.PostAsJsonAsync("/internal/payments", new
            {
                orderId = 300 + i, userEmail = "overdraft@test.com", amount = 1_200_000, method = "Wallet"
            });
            Assert.Equal(HttpStatusCode.Created, r.StatusCode);
            var p = (await r.Content.ReadFromJsonAsync<PaymentDto>(JsonOpt))!;
            items.Add((p.Id, factory.EmailSender.LastOtpFor("overdraft@test.com")));
        }

        // Xác nhận OTP của cả 5 đơn CÙNG LÚC
        var responses = await Task.WhenAll(items.Select(x =>
            internalClient.PostAsJsonAsync($"/internal/payments/{x.PaymentId}/confirm", new
            {
                userEmail = "overdraft@test.com", otp = x.Otp
            })));

        var okCount = responses.Count(r => r.StatusCode == HttpStatusCode.OK);
        var insufficientCount = responses.Count(r => r.StatusCode == HttpStatusCode.PaymentRequired);

        // ĐÚNG 1 đơn thành công, 4 đơn bị từ chối 402, ví còn 800,000đ (KHÔNG BAO GIỜ ÂM!)
        Assert.Equal(1, okCount);
        Assert.Equal(4, insufficientCount);

        var wallet = (await userClient.GetFromJsonAsync<WalletDto>("/api/payments/wallet", JsonOpt))!;
        Assert.Equal(800_000, wallet.Balance);
        Assert.Equal(1, wallet.Transactions.Count(t => t.Type.ToString() == "Debit"));
    }

    [Fact]
    public async Task Refund_InParallel_CreditsWalletStrictlyOnce()
    {
        using var factory = new PaymentServiceFactory();
        using var internalClient = CreateInternalClient(factory);
        using var userClient = CreateUserClient(factory, "refund@test.com");

        var createRes = await internalClient.PostAsJsonAsync("/internal/payments", new
        {
            orderId = 401, userEmail = "refund@test.com", amount = 600_000, method = "Wallet"
        });
        var payment = (await createRes.Content.ReadFromJsonAsync<PaymentDto>(JsonOpt))!;
        var otp = factory.EmailSender.LastOtpFor("refund@test.com");
        var confirmRes = await internalClient.PostAsJsonAsync($"/internal/payments/{payment.Id}/confirm", new
        {
            userEmail = "refund@test.com", otp
        });
        Assert.Equal(HttpStatusCode.OK, confirmRes.StatusCode);

        // Gửi 8 request hoàn tiền song song -> chỉ cộng tiền về ví ĐÚNG 1 LẦN
        var refunds = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            internalClient.PostAsJsonAsync($"/internal/payments/{payment.Id}/refund", new { reason = "Hủy đơn" })));
        Assert.All(refunds, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));

        var wallet = (await userClient.GetFromJsonAsync<WalletDto>("/api/payments/wallet", JsonOpt))!;
        Assert.Equal(2_000_000, wallet.Balance);
        Assert.Equal(1, wallet.Transactions.Count(t => t.Type.ToString() == "Refund"));
    }

    [Fact]
    public async Task QrTopUp_PendingDoesNotCredit_ParallelAdminApproveCreditsStrictlyOnce()
    {
        using var factory = new PaymentServiceFactory();
        using var admin = CreateUserClient(factory, "admin@test.com", "admin");
        using var user = CreateUserClient(factory, "topup@test.com");

        // 1. Chưa có QR -> không cho tạo yêu cầu nạp
        var beforeQr = await user.PostAsJsonAsync("/api/payments/topup-requests", new { amount = 500_000 });
        Assert.Equal(HttpStatusCode.BadRequest, beforeQr.StatusCode);

        // 2. Admin tải ảnh QR (base64 PNG 1x1)
        var tinyPng = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=";
        var saveRes = await admin.PutAsJsonAsync("/api/payments/admin/topup/qr", new
        {
            qrImageData = tinyPng, bankName = "Vietcombank", accountNumber = "0123456789", accountName = "SHOP MICRO", note = "Ghi đúng mã NAP"
        });
        Assert.Equal(HttpStatusCode.OK, saveRes.StatusCode);

        var qr = (await user.GetFromJsonAsync<QrConfigDto>("/api/payments/topup/qr", JsonOpt))!;
        Assert.True(qr.Configured);
        Assert.Equal("Vietcombank", qr.BankName);

        // 3. Khách tạo yêu cầu nạp 500,000đ -> Pending, CHƯA cộng tiền vào ví
        var reqRes = await user.PostAsJsonAsync("/api/payments/topup-requests", new { amount = 500_000, userNote = "Đã CK" });
        Assert.Equal(HttpStatusCode.Created, reqRes.StatusCode);
        var topUp = (await reqRes.Content.ReadFromJsonAsync<TopUpRequestDto>(JsonOpt))!;
        Assert.Equal("Pending", topUp.Status);
        Assert.StartsWith("NAP", topUp.RequestCode);

        var walletBefore = (await user.GetFromJsonAsync<WalletDto>("/api/payments/wallet", JsonOpt))!;
        Assert.Equal(2_000_000, walletBefore.Balance);

        // 4. Concurrency: 10 request Admin duyệt CÙNG LÚC -> chỉ 1 duyệt thành công (200), 9 bị 409, ví cộng ĐÚNG 1 LẦN
        var approvals = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ =>
            admin.PostAsJsonAsync($"/api/payments/admin/topup-requests/{topUp.Id}/approve", new { adminNote = "Đã nhận" })));
        Assert.Equal(1, approvals.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(9, approvals.Count(r => r.StatusCode == HttpStatusCode.Conflict));

        var walletAfter = (await user.GetFromJsonAsync<WalletDto>("/api/payments/wallet", JsonOpt))!;
        Assert.Equal(2_500_000, walletAfter.Balance);
        Assert.Equal(1, walletAfter.Transactions.Count(t => t.Type.ToString() == "TopUp"));
    }

    [Fact]
    public async Task QrTopUp_AdminReject_DoesNotCreditWallet()
    {
        using var factory = new PaymentServiceFactory();
        using var admin = CreateUserClient(factory, "admin@test.com", "admin");
        using var user = CreateUserClient(factory, "reject@test.com");

        await admin.PutAsJsonAsync("/api/payments/admin/topup/qr", new
        {
            qrImageData = "https://example.com/qr.png", bankName = "MB", accountNumber = "9999", accountName = "SHOP"
        });
        var topUp = (await (await user.PostAsJsonAsync("/api/payments/topup-requests", new { amount = 300_000 }))
            .Content.ReadFromJsonAsync<TopUpRequestDto>(JsonOpt))!;

        var rejectRes = await admin.PostAsJsonAsync($"/api/payments/admin/topup-requests/{topUp.Id}/reject", new { adminNote = "Không thấy giao dịch" });
        Assert.Equal(HttpStatusCode.OK, rejectRes.StatusCode);

        // Duyệt sau khi đã từ chối phải trả 409
        var approveAfter = await admin.PostAsJsonAsync($"/api/payments/admin/topup-requests/{topUp.Id}/approve", new { });
        Assert.Equal(HttpStatusCode.Conflict, approveAfter.StatusCode);

        var wallet = (await user.GetFromJsonAsync<WalletDto>("/api/payments/wallet", JsonOpt))!;
        Assert.Equal(2_000_000, wallet.Balance);
    }

    private sealed class StubUserStatusChecker(bool isActive) : PaymentSvc::PaymentService.Infrastructure.IUserStatusChecker
    {
        public bool IsActive { get; set; } = isActive;
        public Task<PaymentSvc::PaymentService.Infrastructure.UserStatusInfo?> CheckAsync(string email, CancellationToken ct = default) =>
            Task.FromResult<PaymentSvc::PaymentService.Infrastructure.UserStatusInfo?>(new(true, IsActive, "user"));
    }

    [Fact]
    public async Task LockedUser_ExistingJwtImmediatelyRejectedWith401()
    {
        var checker = new StubUserStatusChecker(isActive: true);
        using var baseFactory = new PaymentServiceFactory();
        using var factory = baseFactory.WithWebHostBuilder(b => b.ConfigureServices(s =>
        {
            s.AddSingleton<PaymentSvc::PaymentService.Infrastructure.IUserStatusChecker>(checker);
        }));
        using var user = factory.CreateClient();
        user.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestConfig.IssueJwt("online@test.com"));

        // Đang hoạt động -> gọi API bình thường (200)
        Assert.Equal(HttpStatusCode.OK, (await user.GetAsync("/api/payments/wallet")).StatusCode);

        // Admin khóa tài khoản -> cùng JWT đó lập tức bị chặn 401
        checker.IsActive = false;
        var res = await user.GetAsync("/api/payments/wallet");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        var body = await res.Content.ReadAsStringAsync();
        Assert.Contains("bị khóa", body);
    }
}
