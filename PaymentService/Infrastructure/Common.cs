using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace PaymentService.Infrastructure;

/// <summary>Kết quả nghiệp vụ: thành công kèm dữ liệu, hoặc lỗi kèm HTTP status + thông điệp.</summary>
public record Result<T>(T? Value, int Status, string? Error)
{
    public bool Ok => Error is null;
    public static Result<T> Success(T value, int status = 200) => new(value, status, null);
    public static Result<T> Fail(int status, string error) => new(default, status, error);
}

public static class ResultExtensions
{
    public static IActionResult ToActionResult<T>(this ControllerBase c, Result<T> r) =>
        r.Ok ? c.StatusCode(r.Status, r.Value) : c.Problem(detail: r.Error, statusCode: r.Status);
}

public record UserStatusInfo(
    [property: JsonPropertyName("exists")] bool Exists,
    [property: JsonPropertyName("is_active")] bool IsActive,
    [property: JsonPropertyName("role")] string? Role);

/// <summary>Kiểm tra trạng thái khóa/quyền hiện tại của tài khoản từ user-service (chống dùng JWT cũ sau khi bị khóa).</summary>
public interface IUserStatusChecker
{
    Task<UserStatusInfo?> CheckAsync(string email, CancellationToken ct = default);
}

public class HttpUserStatusChecker(IHttpClientFactory httpFactory, IConfiguration cfg, ILogger<HttpUserStatusChecker> log)
    : IUserStatusChecker
{
    public async Task<UserStatusInfo?> CheckAsync(string email, CancellationToken ct = default)
    {
        var baseUrl = cfg["Services:UserServiceUrl"];
        if (string.IsNullOrWhiteSpace(baseUrl)) return null;

        try
        {
            var client = httpFactory.CreateClient("UserStatus");
            var url = $"{baseUrl.TrimEnd('/')}/internal/users/status?email={Uri.EscapeDataString(email)}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation(InternalOnlyAttribute.Header, cfg["Internal:ApiKey"]);
            using var res = await client.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
            {
                log.LogWarning("user-service /internal/users/status trả về {Status}", (int)res.StatusCode);
                return new UserStatusInfo(false, false, null);
            }
            return await res.Content.ReadFromJsonAsync<UserStatusInfo>(cancellationToken: ct);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Không kiểm tra được trạng thái tài khoản từ user-service");
            return new UserStatusInfo(false, false, null);
        }
    }
}

public static class AuthSetup
{
    private const string AuthErrorKey = "AuthErrorMessage";

    /// <summary>Xác thực JWT HS256 do user-service cấp + kiểm tra realtime xem tài khoản có bị khóa không.</summary>
    public static IServiceCollection AddJwtAuth(this IServiceCollection services, IConfiguration cfg)
    {
        services.AddHttpClient("UserStatus", c => c.Timeout = TimeSpan.FromSeconds(3));
        services.AddSingleton<IUserStatusChecker, HttpUserStatusChecker>();
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();

        // Đọc cấu hình lúc chạy (lazy) để môi trường/test có thể ghi đè Jwt:Secret
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IConfiguration>((o, config) =>
            {
                var secret = config["Jwt:Secret"];
                if (string.IsNullOrWhiteSpace(secret)) throw new InvalidOperationException("Thiếu cấu hình Jwt:Secret");
                o.MapInboundClaims = false;
                o.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = false,
                    ValidateAudience = false,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromSeconds(30),
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)),
                    ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
                    NameClaimType = "sub",
                    RoleClaimType = "role"
                };
                o.Events = new JwtBearerEvents
                {
                    OnTokenValidated = async ctx =>
                    {
                        var email = ctx.Principal?.Email();
                        if (string.IsNullOrWhiteSpace(email)) return;

                        var checker = ctx.HttpContext.RequestServices.GetRequiredService<IUserStatusChecker>();
                        var status = await checker.CheckAsync(email, ctx.HttpContext.RequestAborted);
                        if (status is null) return;

                        if (!status.Exists || !status.IsActive)
                        {
                            ctx.HttpContext.Items[AuthErrorKey] = "Tài khoản của bạn đã bị khóa. Vui lòng liên hệ shop!";
                            ctx.Fail("Account locked or deleted");
                            return;
                        }

                        // Đồng bộ role mới nhất từ DB (nếu admin bị hạ quyền thành user thì có hiệu lực ngay)
                        if (!string.IsNullOrEmpty(status.Role) && ctx.Principal?.Identity is ClaimsIdentity id)
                        {
                            foreach (var old in id.FindAll("role").ToList()) id.RemoveClaim(old);
                            id.AddClaim(new Claim("role", status.Role));
                        }
                    },
                    OnChallenge = async ctx =>
                    {
                        if (ctx.HttpContext.Items.TryGetValue(AuthErrorKey, out var err) && err is string msg)
                        {
                            ctx.HandleResponse();
                            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                            ctx.Response.ContentType = "application/problem+json";
                            await ctx.Response.WriteAsJsonAsync(new ProblemDetails
                            {
                                Status = 401,
                                Title = "Unauthorized",
                                Detail = msg
                            });
                        }
                    }
                };
            });
        services.AddAuthorization();
        return services;
    }

    public static string Email(this ClaimsPrincipal user) => user.FindFirstValue("sub") ?? "";
    public static bool IsAdmin(this ClaimsPrincipal user) => user.IsInRole("admin");
}

/// <summary>Chỉ cho phép service khác trong hệ thống gọi (header X-Internal-Key).</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class InternalOnlyAttribute : Attribute, IAuthorizationFilter
{
    public const string Header = "X-Internal-Key";

    public void OnAuthorization(AuthorizationFilterContext ctx)
    {
        var expected = ctx.HttpContext.RequestServices.GetRequiredService<IConfiguration>()["Internal:ApiKey"] ?? "";
        var provided = ctx.HttpContext.Request.Headers[Header].ToString();
        var ok = expected.Length > 0 && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(provided));
        if (!ok)
            ctx.Result = new ObjectResult(new ProblemDetails
            {
                Status = 403, Title = "Forbidden", Detail = "Endpoint nội bộ: thiếu hoặc sai X-Internal-Key"
            }) { StatusCode = 403 };
    }
}

/// <summary>Correlation id cho logging/tracing xuyên service (header X-Request-ID).</summary>
public class RequestIdMiddleware(RequestDelegate next, ILogger<RequestIdMiddleware> log)
{
    public const string Header = "X-Request-ID";

    public async Task InvokeAsync(HttpContext ctx)
    {
        var rid = ctx.Request.Headers[Header].ToString();
        if (string.IsNullOrWhiteSpace(rid) || rid.Length > 64) rid = Guid.NewGuid().ToString("N");
        ctx.TraceIdentifier = rid;
        ctx.Response.Headers[Header] = rid;

        using (log.BeginScope("RequestId:{RequestId}", rid))
        {
            var sw = Stopwatch.StartNew();
            await next(ctx);
            if (!ctx.Request.Path.StartsWithSegments("/health"))
                log.LogInformation("{Method} {Path} -> {Status} ({Elapsed} ms)",
                    ctx.Request.Method, ctx.Request.Path, ctx.Response.StatusCode, sw.ElapsedMilliseconds);
        }
    }
}

public static class DatabaseSetup
{
    /// <summary>Tạo schema + bật WAL để đọc/ghi đồng thời tốt hơn trên SQLite.</summary>
    public static void InitDatabase<TContext>(this WebApplication app) where TContext : DbContext
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TContext>();
        db.Database.EnsureCreated();
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
    }
}
