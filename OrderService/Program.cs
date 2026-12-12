using System.Reflection;
using System.Threading.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi;
using OrderService.Data;
using OrderService.Infrastructure;
using OrderService.Services;

var builder = WebApplication.CreateBuilder(args);
var cfg = builder.Configuration;

builder.Logging.AddSimpleConsole(o =>
{
    o.IncludeScopes = true;
    o.SingleLine = true;
    o.TimestampFormat = "HH:mm:ss ";
});

builder.Services.AddDbContext<OrderDbContext>((sp, o) =>
    o.UseSqlite(sp.GetRequiredService<IConfiguration>().GetConnectionString("Default")));

// ---- Giao tiếp REST giữa các service (kèm X-Internal-Key + X-Request-ID) ----
builder.Services.AddHttpContextAccessor();
builder.Services.AddTransient<InternalCallHandler>();
builder.Services.AddHttpClient<IInventoryClient, InventoryClient>((sp, c) =>
{
    c.BaseAddress = new Uri(sp.GetRequiredService<IConfiguration>()["Services:ProductServiceUrl"]!.TrimEnd('/') + "/");
    c.Timeout = TimeSpan.FromSeconds(10);
}).AddHttpMessageHandler<InternalCallHandler>();
builder.Services.AddHttpClient<IPaymentClient, PaymentClient>((sp, c) =>
{
    c.BaseAddress = new Uri(sp.GetRequiredService<IConfiguration>()["Services:PaymentServiceUrl"]!.TrimEnd('/') + "/");
    c.Timeout = TimeSpan.FromSeconds(15);
}).AddHttpMessageHandler<InternalCallHandler>();

builder.Services.AddScoped<OrderWorkflow>();
builder.Services.AddHostedService<OrderMaintenanceWorker>();

builder.Services.AddControllers();
builder.Services.AddProblemDetails();
builder.Services.AddJwtAuth(builder.Configuration);
builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
    p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod().WithExposedHeaders(RequestIdMiddleware.Header)));

// Chống dò OTP: tối đa 10 lần xác nhận / gửi lại OTP mỗi phút cho mỗi người dùng
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("otp", ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.User.Email() is { Length: > 0 } e ? e : ctx.Connection.RemoteIpAddress?.ToString() ?? "anon",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Order Service API",
        Version = "v1",
        Description = "Đặt hàng (saga orchestrator): giữ hàng ở product-service, thanh toán qua payment-service, " +
                      "hủy đơn có bù trừ (hoàn kho + hoàn tiền)."
    });
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        Description = "JWT lấy từ user-service (POST /login)"
    });
    c.AddSecurityRequirement(doc => new OpenApiSecurityRequirement
    {
        [new OpenApiSecuritySchemeReference("Bearer", doc)] = []
    });
    var xml = Path.Combine(AppContext.BaseDirectory, $"{Assembly.GetExecutingAssembly().GetName().Name}.xml");
    if (File.Exists(xml)) c.IncludeXmlComments(xml);
});

var app = builder.Build();

app.UseMiddleware<RequestIdMiddleware>();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.InitDatabase<OrderDbContext>();
// Tự bổ sung cột Size nếu DB cũ đã tồn tại trong Docker volume
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<OrderDbContext>();
    using var cmd = db.Database.GetDbConnection().CreateCommand();
    cmd.CommandText = "PRAGMA table_info(OrderItems);";
    await db.Database.OpenConnectionAsync();
    var hasSize = false;
    using (var reader = await cmd.ExecuteReaderAsync())
        while (await reader.ReadAsync())
            if (reader.GetString(1).Equals("Size", StringComparison.OrdinalIgnoreCase)) hasSize = true;
    if (!hasSize)
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE OrderItems ADD COLUMN Size TEXT NULL;");
}

app.UseSwagger();
app.UseSwaggerUI(o => o.DocumentTitle = "Order Service API");

app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.MapControllers();
app.MapGet("/health", () => Results.Ok(new { service = "order-service", status = "ok" }));

app.Run();

public partial class Program;
