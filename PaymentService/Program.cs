using System.Reflection;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi;
using PaymentService.Data;
using PaymentService.Infrastructure;
using PaymentService.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.AddSimpleConsole(o =>
{
    o.IncludeScopes = true;
    o.SingleLine = true;
    o.TimestampFormat = "HH:mm:ss ";
});

builder.Services.AddDbContext<PaymentDbContext>((sp, o) =>
    o.UseSqlite(sp.GetRequiredService<IConfiguration>().GetConnectionString("Default")));

builder.Services.Configure<PaymentOptions>(builder.Configuration.GetSection("Payment"));
builder.Services.AddSingleton<OtpService>();
builder.Services.AddSingleton<IEmailSender, SmtpEmailSender>();
builder.Services.AddScoped<WalletService>();
builder.Services.AddScoped<PaymentProcessor>();
builder.Services.AddScoped<TopUpService>();

builder.Services.AddControllers()
    .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddProblemDetails();
builder.Services.AddJwtAuth(builder.Configuration);
builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
    p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod().WithExposedHeaders(RequestIdMiddleware.Header)));

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Payment Service API",
        Version = "v1",
        Description = "Ví điện tử, thanh toán có xác thực OTP email, hoàn tiền. " +
                      "API /internal/* yêu cầu header X-Internal-Key (chỉ service nội bộ gọi)."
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
app.InitDatabase<PaymentDbContext>();
// Tự bổ sung 2 bảng mới nếu file payment_service.db cũ đã tồn tại trong Docker volume
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<PaymentDbContext>();
    db.Database.ExecuteSqlRaw("""
        CREATE TABLE IF NOT EXISTS PaymentSettings (
            Key TEXT NOT NULL CONSTRAINT PK_PaymentSettings PRIMARY KEY,
            QrImageData TEXT NOT NULL,
            BankName TEXT NOT NULL,
            AccountNumber TEXT NOT NULL,
            AccountName TEXT NOT NULL,
            Note TEXT NOT NULL,
            UpdatedBy TEXT NOT NULL,
            UpdatedAt TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS TopUpRequests (
            Id INTEGER NOT NULL CONSTRAINT PK_TopUpRequests PRIMARY KEY AUTOINCREMENT,
            RequestCode TEXT NOT NULL,
            UserEmail TEXT NOT NULL,
            Amount INTEGER NOT NULL,
            Status TEXT NOT NULL,
            UserNote TEXT NULL,
            AdminNote TEXT NULL,
            ReviewedBy TEXT NULL,
            CreatedAt TEXT NOT NULL,
            ReviewedAt TEXT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS IX_TopUpRequests_RequestCode ON TopUpRequests (RequestCode);
        CREATE INDEX IF NOT EXISTS IX_TopUpRequests_UserEmail ON TopUpRequests (UserEmail);
        CREATE INDEX IF NOT EXISTS IX_TopUpRequests_Status ON TopUpRequests (Status);
    """);
}

app.UseSwagger();
app.UseSwaggerUI(o => o.DocumentTitle = "Payment Service API");

app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapGet("/health", () => Results.Ok(new { service = "payment-service", status = "ok" }));

app.Run();

public partial class Program;
