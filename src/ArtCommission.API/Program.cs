using ArtCommission.Infrastructure.ExternalServices.ArtworkAi;
using Microsoft.EntityFrameworkCore.Diagnostics;
using ArtCommission.Application.ArtistStudio.Ai;
using ArtCommission.API.Services;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using System.Text;
using System.Security.Claims;
using System.Net.Mail;
using ArtCommission.API.BackgroundWorkers;
using ArtCommission.API.Common;
using ArtCommission.API.Hubs;
using ArtCommission.Application.Ai.Common;
using ArtCommission.Application.Ai.ReferenceSketch;
using ArtCommission.Application.ArtTrade.Common;
using ArtCommission.Application.Auth.Commands.Register;
using ArtCommission.Application.Auction.Common;
using ArtCommission.Application.Auction.Risk;
using ArtCommission.Application.Auction.Risk.Rules;
using ArtCommission.Application.Auction.Recommendation;
using ArtCommission.Application.Chat.Common;
using ArtCommission.Application.Common.Interfaces;
using ArtCommission.Application.Commission.Interfaces;
using ArtCommission.Application.Notifications.Common;
using ArtCommission.Application.Payment.Common;
using ArtCommission.Application.Revenue.Common;
using ArtCommission.Application.ArtistStudio.Moderation;
using ArtCommission.Domain.Entities.Identity;
using ArtCommission.Infrastructure.BackgroundJobs;
using ArtCommission.Infrastructure.ExternalServices.Cloudinary;
using ArtCommission.Infrastructure.ExternalServices.Common;
using ArtCommission.Infrastructure.ExternalServices.Gemini;
using ArtCommission.Infrastructure.ExternalServices.Google;
using ArtCommission.Infrastructure.ExternalServices.OpenAi;
using ArtCommission.Infrastructure.ExternalServices.PayOs;
using ArtCommission.Infrastructure.ExternalServices.R2;
using ArtCommission.Infrastructure.ExternalServices.Watermark;
using ArtCommission.Infrastructure.Identity;
using ArtCommission.Infrastructure.Persistence;
using ArtCommission.Infrastructure.Services;
using FluentValidation;
using Hangfire;
using Microsoft.Data.SqlClient;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using Scalar.AspNetCore;
using PayOS;
using PayOsOptions = ArtCommission.Infrastructure.ExternalServices.PayOs.PayOsOptions;

var builder = WebApplication.CreateBuilder(args);
var isGeneratingOpenApi = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name == "GetDocument.Insider";

// Fallback cổng mặc định 5075 khi chạy trực tiếp binary / `dotnet run --no-launch-profile`
// (không đọc launchSettings.json), giúp API luôn khớp với NEXT_PUBLIC_API_URL (localhost:5075)
// thay vì rơi về cổng mặc định 5000 của Kestrel. Giữ nguyên nếu người dùng/host đã chỉ định URL.
var hasExplicitServerUrls =
    !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS"))
    || !string.IsNullOrWhiteSpace(builder.Configuration[WebHostDefaults.ServerUrlsKey])
    || args.Any(a => a.StartsWith("--urls", StringComparison.OrdinalIgnoreCase))
    || builder.Configuration.GetSection("Kestrel:Endpoints").GetChildren().Any();

if (!isGeneratingOpenApi && !hasExplicitServerUrls)
{
    builder.WebHost.UseUrls("http://localhost:5075");
}

// ---------------------------------------------------------------------------
// Nạp khoá Gemini từ .env ở thư mục cha của repo Code.
//
// VÌ SAO phải tự nạp: ASP.NET Core KHÔNG đọc file .env. Cả nhóm để khoá dịch vụ
// ngoài (payOS, Gemini) trong một .env chung ở D:\SEP490_Dillustration\.env, nên
// app phải tự tìm và đọc file đó thì khoá mới có hiệu lực.
//
// PHẠM VI CỐ Ý HẸP: chỉ lấy khoá Gemini. Các khoá payOS vẫn đọc từ User Secrets /
// biến môi trường như trước — nạp thêm .env cho payOS sẽ âm thầm đổi hành vi module
// thanh toán của người khác, không nằm trong phạm vi task này.
//
// Ưu tiên: nếu Gemini:ApiKey đã có từ User Secrets / biến môi trường thì GIỮ NGUYÊN,
// không ghi đè bằng .env.
// ---------------------------------------------------------------------------
var geminiApiKeyFromEnv = ReadGeminiApiKeyFromEnvFile(builder.Environment.ContentRootPath);

if (!string.IsNullOrWhiteSpace(geminiApiKeyFromEnv)
    && string.IsNullOrWhiteSpace(builder.Configuration[$"{GeminiOptions.SectionName}:ApiKey"])
    && string.IsNullOrWhiteSpace(builder.Configuration[$"{GeminiOptions.SectionName}:ApiKeysCsv"]))
{
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
    {
        [$"{GeminiOptions.SectionName}:ApiKey"] = geminiApiKeyFromEnv
    });
}

// 1. Add Infrastructure Persistence & DbContext
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection") 
    ?? "Server=(localdb)\\mssqllocaldb;Database=ArtCommissionDb;Trusted_Connection=True;MultipleActiveResultSets=true";

builder.Services.AddDbContext<AppDbContext>(options =>
{
    options.UseSqlServer(connectionString);
    options.ConfigureWarnings(w => w.Ignore(SqlServerEventId.SavepointsDisabledBecauseOfMARS));
});

// Hangfire lưu recurring job trong cùng SQL Server theo tài liệu kiến trúc.
builder.Services.AddHangfire(configuration => configuration
    .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
    .UseSimpleAssemblyNameTypeSerializer()
    .UseRecommendedSerializerSettings()
    .UseSqlServerStorage(connectionString));
builder.Services.AddHangfireServer();

// 2. Add ASP.NET Core Identity
builder.Services.AddIdentity<ApplicationUser, IdentityRole<Guid>>(options =>
{
    options.Password.RequireDigit = false;
    options.Password.RequiredLength = 6;
    options.Password.RequireNonAlphanumeric = false;
    options.Password.RequireUppercase = false;
    options.User.RequireUniqueEmail = true;
})
.AddEntityFrameworkStores<AppDbContext>()
.AddDefaultTokenProviders();

// 3. Add Custom Services
builder.Services.AddScoped<IIdentityService, IdentityService>();
builder.Services.AddScoped<IJwtTokenGenerator, JwtTokenGenerator>();
builder.Services.AddScoped<IEmailService, EmailService>();
builder.Services.AddScoped<IEmailVerificationService, EmailVerificationService>();
builder.Services.AddScoped<IExternalRegistrationTicketService, ExternalRegistrationTicketService>();

// 3b. Payment module — DbContext exposed qua interface cho tầng Application
builder.Services.AddScoped<IApplicationDbContext>(sp => sp.GetRequiredService<AppDbContext>());
builder.Services.AddScoped<IWalletService, WalletService>();
builder.Services.AddScoped<IPaymentSettlementService, PaymentSettlementService>();
builder.Services.AddScoped<IPaymentReconciliationService, PaymentReconciliationService>();

// 3d. Job nền đối soát thanh toán (bù trường hợp webhook không tới)
builder.Services.Configure<PaymentReconciliationSettings>(
    builder.Configuration.GetSection(PaymentReconciliationSettings.SectionName));
builder.Services.AddHostedService<PaymentReconciliationWorker>();

// 3d-2. Job nền quét lời mời giám khảo đã hết hạn
builder.Services.Configure<InvitationExpirationSettings>(
    builder.Configuration.GetSection(InvitationExpirationSettings.SectionName));
builder.Services.AddHostedService<InvitationExpirationWorker>();
builder.Services.AddHostedService<EventLifecycleWorker>();

// 3d-3. Job nền tự động hoàn tất đơn giao tranh vật lý sau 48h nếu người mua không xác nhận
builder.Services.AddHostedService<DeliveryAutoConfirmWorker>();

builder.Services.Configure<PhysicalChoiceExpirySettings>(
    builder.Configuration.GetSection("PhysicalChoiceExpiry"));
builder.Services.AddHostedService<PhysicalChoiceExpiryWorker>();

// 3d-4. Job nền huỷ đơn giao tranh vật lý khi NGƯỜI BÁN không gửi hàng trong hạn
builder.Services.Configure<ShipmentOverdueSettings>(
    builder.Configuration.GetSection("PhysicalShipment"));
builder.Services.AddHostedService<ShipmentOverdueWorker>();

// 3d-5. Job nhắc người theo dõi khi phiên đấu giá sắp kết thúc (mặc định trước 15 phút)
builder.Services.Configure<AuctionEndingSoonSettings>(
    builder.Configuration.GetSection("AuctionEndingSoon"));
builder.Services.AddHostedService<AuctionEndingSoonWorker>();

// 3d-6. Job nhắc NGƯỜI BÁN gửi bằng chứng kháng cáo mỗi giờ trong 24h kể từ khi người mua khiếu nại
builder.Services.Configure<SellerAppealReminderSettings>(
    builder.Configuration.GetSection("SellerAppealReminder"));
builder.Services.AddHostedService<SellerAppealReminderWorker>();

// 3c. Cổng thanh toán payOS
// Secret lấy từ User Secrets (dev) hoặc biến môi trường PayOS__ClientId / PayOS__ApiKey / PayOS__ChecksumKey.
builder.Services.Configure<PayOsOptions>(builder.Configuration.GetSection(PayOsOptions.SectionName));

builder.Services.AddSingleton<PayOSClient>(sp =>
{
    var payOsOptions = sp.GetRequiredService<IOptions<PayOsOptions>>().Value;
    if (!payOsOptions.IsConfigured)
    {
        // Không ném lỗi ở đây để app vẫn khởi động được khi chưa cấu hình payOS
        // (VD: chạy migration, chạy các module khác). Lỗi sẽ lộ ra khi gọi API thanh toán.
        var startupLogger = sp.GetRequiredService<ILogger<Program>>();
        startupLogger.LogWarning(
            "payOS chưa được cấu hình đủ (PayOS:ClientId / PayOS:ApiKey / PayOS:ChecksumKey). " +
            "Các endpoint thanh toán sẽ báo lỗi cho tới khi cấu hình xong.");
    }

    return new PayOSClient(new PayOSOptions
    {
        ClientId = payOsOptions.ClientId,
        ApiKey = payOsOptions.ApiKey,
        ChecksumKey = payOsOptions.ChecksumKey,
        TimeoutMs = payOsOptions.TimeoutMs,
        MaxRetries = payOsOptions.MaxRetries,
        Logger = sp.GetService<ILogger<PayOSClient>>()
    });
});

builder.Services.AddScoped<IPaymentGateway, PayOsPaymentGateway>();
builder.Services.AddScoped<IPayOsPayoutService, PayOsPayoutService>();

// 3d-2. Cloudinary Signed Upload — client tự upload file thẳng lên Cloudinary, server chỉ ký.
// Secret lấy từ User Secrets (dev) hoặc biến môi trường Cloudinary__ApiSecret.
builder.Services.Configure<CloudinaryOptions>(builder.Configuration.GetSection(CloudinaryOptions.SectionName));
builder.Services.AddScoped<ICloudinarySignatureService, CloudinarySignatureService>();

// 3d-3. Google OAuth (custom button, access-token flow) — server verifies token via Google's
// tokeninfo (aud check) + userinfo endpoints. No Client Secret required for this flow.
builder.Services.Configure<GoogleAuthOptions>(builder.Configuration.GetSection(GoogleAuthOptions.SectionName));
builder.Services.AddHttpClient<IGoogleUserInfoService, GoogleUserInfoService>();

// 3e. UC45 — Notification: ghi DB + đẩy SignalR real-time
builder.Services.AddScoped<INotificationPublisher, SignalRNotificationPublisher>();
builder.Services.AddScoped<IEventSubmissionRealtimePublisher, SignalREventSubmissionRealtimePublisher>();
builder.Services.AddScoped<ArtCommission.Application.Common.Services.ITrustScoreService, ArtCommission.Application.Common.Services.TrustScoreService>();

// 3f. UC50 — Voucher: kiểm tra mã dùng chung (checkout, redeem)
builder.Services.AddScoped<IVoucherCheckService, VoucherCheckService>();

// 3g. UC32–UC35 — Auction: cọc đấu giá + chốt phiên (dùng chung IWalletService)
builder.Services.AddScoped<IAuctionMoneyService, AuctionMoneyService>();
builder.Services.AddScoped<IAuctionSettlementService, AuctionSettlementService>();
 builder.Services.AddScoped<IAuctionPenaltyService, AuctionPenaltyService>();
builder.Services.AddScoped<IAuctionRealtimePublisher, AuctionRealtimePublisher>();
builder.Services.AddScoped<IAuctionLifecycleNotifier, AuctionLifecycleNotifier>();

// 3g-bis. AI Bid Fraud Detection — rule engine, scorer và 10 rule (hot path + sweep dùng chung)
builder.Services.AddScoped<AuctionRiskScorer>();
builder.Services.AddScoped<IRiskEngine, AuctionRiskEngine>();
builder.Services.AddScoped<IRiskRule, SharedDeviceRule>();
builder.Services.AddScoped<IRiskRule, SellerLinkedBidderRule>();
builder.Services.AddScoped<IRiskRule, BidVelocityRule>();
builder.Services.AddScoped<IRiskRule, BidBurstClusterRule>();
builder.Services.AddScoped<IRiskRule, PriceJumpRule>();
builder.Services.AddScoped<IRiskRule, PriceLadderRule>();
builder.Services.AddScoped<IRiskRule, AutoBidWallRule>();
builder.Services.AddScoped<IRiskRule, NonPaymentHistoryRule>();
builder.Services.AddScoped<IRiskRule, WinNoPaymentRateRule>();
builder.Services.AddScoped<IRiskRule, SelfOutbidLoopRule>();
builder.Services.AddScoped<IRiskRule, NewAccountBurstRule>();

// 3g-ter. Personalized Auction Recommendation — hồ sơ sở thích dùng chung cho rail gợi ý
builder.Services.AddScoped<IInterestProfileBuilder, InterestProfileBuilder>();

// 3h. UC43 — Workroom Chat: phân giải phòng, kiểm quyền thành viên & auto-reply
builder.Services.AddScoped<IChatRoomService, ChatRoomService>();
builder.Services.AddScoped<ICreatorAutoReplyService, CreatorAutoReplyService>();

// 3i. Lưu file: chat attachment + link tải file gốc có hạn
builder.Services.Configure<StorageOptions>(builder.Configuration.GetSection(StorageOptions.SectionName));

// Chuẩn hoá đường dẫn lưu file thành ABSOLUTE ngay lúc cấu hình.
// VÌ SAO: middleware static files và FileStorageService phải trỏ vào CÙNG một thư mục.
// Nếu mỗi bên tự ghép đường dẫn tương đối theo một gốc khác nhau (ContentRootPath so với
// CurrentDirectory) thì file ghi vào chỗ này nhưng được phục vụ ở chỗ khác ⇒ link 404.
builder.Services.PostConfigure<StorageOptions>(options =>
{
    if (!Path.IsPathRooted(options.LocalRootPath))
    {
        options.LocalRootPath = Path.Combine(
            builder.Environment.ContentRootPath, options.LocalRootPath);
    }
});

builder.Services.AddScoped<IFileStorageService, FileStorageService>();

// 3j. UC44/UC46 — AI Assistant dùng Google AI Studio (Gemini)
// Key lấy từ biến môi trường Gemini__ApiKey (hỗ trợ nhiều key cách nhau dấu phẩy) hoặc User Secrets.
builder.Services.Configure<GeminiOptions>(builder.Configuration.GetSection(GeminiOptions.SectionName));
builder.Services.AddSingleton<GeminiApiKeyPool>();

// Một instance GeminiAiClient phục vụ CẢ chatbot và dịch tin nhắn: cùng một endpoint,
// cùng một key. Đăng ký typed client để HttpClient được quản lý vòng đời đúng cách.
builder.Services.AddHttpClient<GeminiAiClient>(client =>
{
    var timeoutSeconds = builder.Configuration.GetValue<int?>($"{GeminiOptions.SectionName}:TimeoutSeconds") ?? 45;
    client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
});

builder.Services.AddScoped<IAiChatClient>(sp => sp.GetRequiredService<GeminiAiClient>());

// 3j-ter. Quét nội dung tranh bằng Gemini Multimodal Vision API (SCR-20 / UC28)
builder.Services.AddHttpClient<GeminiArtworkScanService>(client =>
{
    var timeoutSeconds = builder.Configuration.GetValue<int?>($"{GeminiOptions.SectionName}:TimeoutSeconds") ?? 60;
    client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
});
builder.Services.AddScoped<IArtworkScanService, GeminiArtworkScanService>();
builder.Services.AddScoped<IArtworkScanJob, ArtworkScanJob>();
builder.Services.AddScoped<IArtworkScanQueue, HangfireArtworkScanQueue>();

// 3j-bis. UC43 — DỊCH TIN NHẮN dùng Google Translate, KHÔNG dùng mô hình sinh văn bản:
// nhanh hơn, rẻ hơn và không tự đổi ngôn ngữ đích. Có GoogleTranslate:ApiKey thì gọi
// Cloud Translation v2 chính thức; không có key thì dùng endpoint công khai.
// Gemini giữ làm DỰ PHÒNG khi Google lỗi/bị chặn mạng.
builder.Services.Configure<GoogleTranslateOptions>(
    builder.Configuration.GetSection(GoogleTranslateOptions.SectionName));

builder.Services.AddHttpClient<GoogleTranslateClient>(client =>
{
    var timeoutSeconds = builder.Configuration.GetValue<int?>($"{GoogleTranslateOptions.SectionName}:TimeoutSeconds") ?? 20;
    client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
});

builder.Services.AddScoped<ITranslationClient>(sp => new FallbackTranslationClient(
    sp.GetRequiredService<GoogleTranslateClient>(),
    sp.GetRequiredService<GeminiAiClient>(),
    sp.GetRequiredService<ILogger<FallbackTranslationClient>>()));

builder.Services.AddScoped<IAiContextBuilder, AiContextBuilder>();
builder.Services.AddScoped<IAiTool, ArtCommission.Application.Ai.Tools.SearchEventsTool>();
builder.Services.AddScoped<IAiTool, ArtCommission.Application.Ai.Tools.GetEventDetailsTool>();
builder.Services.AddScoped<IAiTool, ArtCommission.Application.Ai.Tools.SearchCreatorsTool>();
builder.Services.AddScoped<IAiTool, ArtCommission.Application.Ai.Tools.SearchCommissionServicesTool>();
builder.Services.AddScoped<IAiTool, ArtCommission.Application.Ai.Tools.GetCreatorServicesTool>();
builder.Services.AddScoped<IAiTool, ArtCommission.Application.Ai.Tools.SearchArtworksTool>();
builder.Services.AddScoped<IAiTool, ArtCommission.Application.Ai.Tools.SearchArtworkCategoriesTool>();
builder.Services.AddScoped<IAiTool, ArtCommission.Application.Ai.Tools.SearchAuctionsTool>();
builder.Services.AddScoped<IAiTool, ArtCommission.Application.Ai.Tools.SearchPublicVouchersTool>();
builder.Services.AddScoped<IAiTool, ArtCommission.Application.Ai.Tools.GetPlatformConfigValuesTool>();
builder.Services.AddScoped<IDeadlineRiskPredictor, DeadlineRiskPredictor>();

// 3j-quater. AI phác thảo bố cục reference — OpenAI Images (mặc định gpt-image-2.6-flare).
// Key lấy từ biến môi trường OpenAi__ApiKey hoặc User Secrets; KHÔNG để trong appsettings.json.
// Không cấu hình key ⇒ dùng FakeAiImageClient (dev/e2e/demo), không gọi OpenAI thật.
builder.Services.Configure<OpenAiOptions>(builder.Configuration.GetSection(OpenAiOptions.SectionName));

var openAiApiKey = builder.Configuration[$"{OpenAiOptions.SectionName}:ApiKey"];

if (!string.IsNullOrWhiteSpace(openAiApiKey))
{
    builder.Services.AddHttpClient<OpenAiImageClient>(client =>
    {
        var timeoutSeconds = builder.Configuration.GetValue<int?>($"{OpenAiOptions.SectionName}:TimeoutSeconds") ?? 90;
        client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
    });
    builder.Services.AddScoped<IAiImageClient, OpenAiImageClient>();
}
else
{
    builder.Services.AddScoped<IAiImageClient, FakeAiImageClient>();
}

builder.Services.AddScoped<ReferenceSketchPromptService>();
builder.Services.AddScoped<ArtCommission.Infrastructure.Services.ReferenceSketchImageProtector>();
builder.Services.AddScoped<IReferenceSketchGenerationJob, ReferenceSketchGenerationJob>();
builder.Services.AddScoped<IReferenceSketchGenerationQueue, HangfireReferenceSketchGenerationQueue>();
builder.Services.AddScoped<IReferenceSketchProgressPublisher, SignalRReferenceSketchProgressPublisher>();

// 3k. UC51 — Creator Revenue Analytics: đọc sổ cái ví
builder.Services.AddScoped<IRevenueQueryService, RevenueQueryService>();

// 4. Add MediatR & FluentValidation
builder.Services.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(typeof(RegisterCommand).Assembly));
builder.Services.AddValidatorsFromAssembly(typeof(RegisterCommand).Assembly);

// 5. Add JWT Bearer Authentication
var secretKey = builder.Configuration["Jwt:SecretKey"] ?? "Default_Secret_Key_For_Development_Only_Must_Be_Long_256_Bits";
var issuer = builder.Configuration["Jwt:Issuer"] ?? "ArtCommissionAPI";
var audience = builder.Configuration["Jwt:Audience"] ?? "ArtCommissionClient";

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true,
        ValidIssuer = issuer,
        ValidAudience = audience,
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secretKey)),
        ClockSkew = TimeSpan.Zero
    };

    // SignalR handshake qua WebSocket KHÔNG gửi được header Authorization,
    // nên client phải truyền token qua query-string: /hubs/notifications?access_token=...
    // Chỉ đọc từ query-string cho đúng route hub, không nới lỏng cho REST.
    options.Events = new JwtBearerEvents
    {
        OnTokenValidated = async context =>
        {
            var userIdStr = context.Principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value
                ?? context.Principal?.FindFirst("sub")?.Value;

            if (string.IsNullOrEmpty(userIdStr) || !Guid.TryParse(userIdStr, out var userId))
            {
                context.Fail("Invalid token credentials.");
                return;
            }

            var db = context.HttpContext.RequestServices.GetRequiredService<IApplicationDbContext>();
            var userStatus = await db.Users
                .AsNoTracking()
                .Where(u => u.Id == userId)
                .Select(u => new { u.IsDeleted, u.LockoutEnd })
                .FirstOrDefaultAsync();

            if (userStatus == null || userStatus.IsDeleted)
            {
                const string message = "Tài khoản không tồn tại hoặc đã bị vô hiệu hóa.";
                context.Fail(message);
                context.HttpContext.Items["AuthFailureMessage"] = message;
                return;
            }

            if (userStatus.LockoutEnd.HasValue && userStatus.LockoutEnd.Value > DateTimeOffset.UtcNow)
            {
                var isBanned = userStatus.LockoutEnd.Value >= DateTimeOffset.MaxValue.AddDays(-365);
                var message = isBanned
                    ? "Tài khoản của bạn đã bị khóa vĩnh viễn do vi phạm chính sách."
                    : $"Tài khoản của bạn đã bị đình chỉ hoạt động đến {userStatus.LockoutEnd.Value.ToLocalTime():dd/MM/yyyy HH:mm}.";

                context.Fail(message);
                context.HttpContext.Items["AuthFailureMessage"] = message;
                return;
            }
        },
        OnChallenge = async context =>
        {
            if (context.Response.HasStarted)
            {
                return;
            }

            context.HandleResponse();
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;

            var message = context.HttpContext.Items["AuthFailureMessage"] as string;
            if (string.IsNullOrEmpty(message))
            {
                var authFailure = context.AuthenticateFailure?.Message;
                if (!string.IsNullOrEmpty(authFailure) && !authFailure.Contains("signature", StringComparison.OrdinalIgnoreCase))
                {
                    message = authFailure;
                }
                else
                {
                    message = "A valid access token is required.";
                }
            }

            await context.Response.WriteAsJsonAsync(ApiErrors.Create(401, "Unauthorized",
                message, context.HttpContext.TraceIdentifier));
        },
        OnForbidden = async context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(ApiErrors.Create(403, "Forbidden",
                "You do not have permission to access this resource.", context.HttpContext.TraceIdentifier));
        },
        OnMessageReceived = context =>
        {
            var accessToken = context.Request.Query["access_token"];
            var path = context.HttpContext.Request.Path;

            if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments("/hubs"))
            {
                context.Token = accessToken;
            }

            return Task.CompletedTask;
        }
    };
});

// 6. Add CORS Policy
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowFrontend", policy =>
    {
        policy.WithOrigins(
                "http://localhost:3000",
                "https://localhost:3000",
                "https://dillustration-api.netlify.app", "https://dil-frontend.onrender.com"
            )
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials();
    });

    // Policy riêng cho Scalar docs page fetch openapi.json (không cần credentials)
    options.AddPolicy("AllowScalarDocs", policy =>
    {
        policy.WithOrigins(
                "https://dillustration-api.netlify.app", "https://dil-frontend.onrender.com"
            )
              .AllowAnyHeader()
              .WithMethods("GET")
              .SetIsOriginAllowedToAllowWildcardSubdomains();
    });
});

// 7. Add Controllers & OpenAPI (Swashbuckle + Scalar)
builder.Services.AddControllers().ConfigureApiBehaviorOptions(options =>
{
    options.InvalidModelStateResponseFactory = context =>
    {
        var errors = context.ModelState
            .Where(entry => entry.Value?.Errors.Count > 0)
            .ToDictionary(entry => entry.Key,
                entry => entry.Value!.Errors.Select(error => error.ErrorMessage).ToArray());
        return new BadRequestObjectResult(ApiErrors.Create(400, "Bad Request",
            "One or more validation errors occurred.", context.HttpContext.TraceIdentifier, errors));
    };
});
builder.Services.AddEndpointsApiExplorer();

// 7b. UC45 — SignalR cho Notification Center (hub ở API/Hubs/NotificationHub.cs)
builder.Services.AddSignalR();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "ArtCommission (Dillustration) API",
        Version = "v1",
        Description = "REST API for the Dillustration art commission platform. " +
                      "JWT Bearer authentication required for protected endpoints.",
        Contact = new OpenApiContact
        {
            Name = "Dillustration Team",
            Email = "support@dillustration.art"
        }
    });

    // Dùng Http scheme chuẩn (bearer) thay vì ApiKey — Scalar hiểu đúng hơn
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = "JWT Authorization. Nhập token vào ô bên dưới (không cần prefix \"Bearer \").",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT"
    });

    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            Array.Empty<string>()
        }
    });
});

// Register Application Services
builder.Services.AddScoped<ICommissionService, CommissionService>();
builder.Services.AddScoped<IAddonService, AddonService>();
builder.Services.AddScoped<IWatermarkService, WatermarkService>();
builder.Services.Configure<C2paOptions>(builder.Configuration.GetSection(C2paOptions.SectionName));
builder.Services.AddSingleton<IC2paProvenanceService, C2paProvenanceService>();
builder.Services.AddScoped<IArtworkWatermarkService, ArtworkWatermarkService>();
var r2AccountId = builder.Configuration["CloudflareR2:AccountId"];
var r2Domain = builder.Configuration["CloudflareR2:PublicDomain"];
if (string.IsNullOrWhiteSpace(r2AccountId) || r2Domain?.Contains("pub-xxxx") == true || r2AccountId.StartsWith("REPLACE", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddScoped<IStorageService, LocalFileStorageService>();
}
else
{
    builder.Services.AddScoped<IStorageService, CloudflareR2StorageService>();

}
builder.Services.AddScoped<ITradeSlotService, TradeSlotService>();


builder.Services.Configure<ArtworkAiOptions>(builder.Configuration.GetSection("ArtworkAi"));
builder.Services.AddHttpClient<IArtworkMetadataService, GeminiArtworkMetadataService>(client => client.Timeout = TimeSpan.FromSeconds(60));
builder.Services.AddHttpClient<IArtworkAiDetector, SightengineArtworkDetector>(client => client.Timeout = TimeSpan.FromSeconds(45));
builder.Services.AddScoped<ArtworkAiScanService>();
builder.Services.AddHostedService<ArtworkAiScanWorker>();
builder.Services.AddMemoryCache();
builder.Services.AddRateLimiter(options => {
    options.RejectionStatusCode = 429;
    options.AddPolicy("artwork-ai", context => RateLimitPartition.GetFixedWindowLimiter(
        context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? context.Connection.RemoteIpAddress?.ToString() ?? "anonymous",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 6, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.AddPolicy("ai-reference", context => RateLimitPartition.GetFixedWindowLimiter(
        context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? context.Connection.RemoteIpAddress?.ToString() ?? "anonymous",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.AddPolicy("ai-layout-hint", context => RateLimitPartition.GetFixedWindowLimiter(
        context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? context.Connection.RemoteIpAddress?.ToString() ?? "anonymous",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.AddPolicy("forensic-view", context => RateLimitPartition.GetFixedWindowLimiter(
        context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? context.Connection.RemoteIpAddress?.ToString() ?? "anonymous",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
});

var app = builder.Build();

app.UseForwardedHeaders();

// Chuẩn hoá đường dẫn bị lặp tiền tố (/api/v1/api/v1/... hoặc /api/v1/hubs/...) khi biến
// NEXT_PUBLIC_API_URL phía Frontend dính ký tự xuống dòng (\n) hoặc khoảng trắng ở cuối.
app.Use(async (context, next) =>
{
    var rawPath = context.Request.Path.Value;
    if (!string.IsNullOrEmpty(rawPath))
    {
        if (rawPath.StartsWith("/api/v1/api/v1/", StringComparison.OrdinalIgnoreCase))
        {
            context.Request.Path = "/api/v1/" + rawPath["/api/v1/api/v1/".Length..];
        }
        else if (rawPath.StartsWith("/api/v1/hubs/", StringComparison.OrdinalIgnoreCase))
        {
            context.Request.Path = "/hubs/" + rawPath["/api/v1/hubs/".Length..];
        }
    }

    await next();
});

app.UseRouting();

// Configure HTTP request pipeline
app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
{
    var exception = context.Features.Get<IExceptionHandlerPathFeature>()?.Error;
    var (status, title, detail) = exception switch
    {
        DbUpdateConcurrencyException => (409, "Xung đột", "Dữ liệu vừa được cập nhật bởi thao tác khác. Vui lòng tải lại và thử lại."),
        DbUpdateException { InnerException: SqlException { Number: 1205 or 2601 or 2627 or 3960 } } => (409, "Xung đột", "Dữ liệu vừa được cập nhật bởi thao tác khác. Vui lòng tải lại và thử lại."),
        SqlException { Number: 1205 or 2601 or 2627 or 3960 } => (409, "Xung đột", "Dữ liệu vừa được cập nhật bởi thao tác khác. Vui lòng tải lại và thử lại."),
        KeyNotFoundException => (404, "Not Found", exception.Message),
        UnauthorizedAccessException => (403, "Forbidden", exception.Message),
        ArgumentException => (400, "Bad Request", exception.Message),
        InvalidOperationException => (400, "Bad Request", exception.Message),
        _ => (500, "Lỗi máy chủ", app.Environment.IsDevelopment() ? $"{exception?.GetType().Name}: {exception?.Message} | {exception?.InnerException?.Message}" : "Đã xảy ra lỗi không mong muốn.")
    };
    app.Logger.LogError(exception, "API request failed with status {StatusCode}", status);
    context.Response.StatusCode = status;
    await context.Response.WriteAsJsonAsync(ApiErrors.Create(status, title, detail, context.TraceIdentifier));
}));

var entryAssemblyName = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name;
var isDocumentGeneration = string.Equals(entryAssemblyName, "GetDocument.Insider", StringComparison.OrdinalIgnoreCase)
    || entryAssemblyName?.StartsWith("GetDocument", StringComparison.OrdinalIgnoreCase) == true
    || string.Equals(entryAssemblyName, "ef", StringComparison.OrdinalIgnoreCase);

if (!isDocumentGeneration)
{
    using (var scope = app.Services.CreateScope())
    {
        var services = scope.ServiceProvider;
        var logger = services.GetRequiredService<ILogger<Program>>();
        try
        {
            var dbContext = services.GetRequiredService<AppDbContext>();
            await dbContext.Database.MigrateAsync();

            await DatabaseSeeder.SeedAsync(services);

            var userManager = services.GetRequiredService<UserManager<ApplicationUser>>();
            var roleManager = services.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
            await DevelopmentDemoSeeder.SeedAsync(dbContext, userManager, roleManager);

            logger.LogInformation("Database initialized successfully.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An error occurred while initializing the database.");
        }
    }
}

if (!isDocumentGeneration)
{
    try
    {
        using var recurringJobScope = app.Services.CreateScope();
        var recurringJobManager = recurringJobScope.ServiceProvider.GetRequiredService<IRecurringJobManager>();
        recurringJobManager.AddOrUpdate<AuctionLifecycleJob>(
            "auction-lifecycle",
            job => job.RunAsync(CancellationToken.None),
            Cron.Minutely);
        recurringJobManager.AddOrUpdate<CommissionCancellationJob>(
            "commission-cancellation-lifecycle",
            job => job.RunAsync(CancellationToken.None),
            Cron.Minutely);
        recurringJobManager.AddOrUpdate<MilestoneAutoAcceptJob>(
            "milestone-auto-accept",
            job => job.RunAsync(CancellationToken.None),
            Cron.Minutely);
        recurringJobManager.AddOrUpdate<CommissionDeliveryAutoCompleteJob>(
            "commission-delivery-auto-complete",
            job => job.RunAsync(CancellationToken.None),
            Cron.Minutely);
        recurringJobManager.AddOrUpdate<AiReferenceTempCleanupJob>(
            "ai-reference-temp-cleanup",
            job => job.RunAsync(CancellationToken.None),
            Cron.Hourly);
        recurringJobManager.AddOrUpdate<AuctionRiskSweepJob>(
            "auction-risk-sweep",
            job => job.RunAsync(CancellationToken.None),
            Cron.MinuteInterval(5));
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Không đăng ký được recurring job auction-lifecycle.");
    }
}

// Configure HTTP request pipeline
// openapi/v1.json luôn public (cả Production) để GitHub Actions export & Scalar Netlify fetch được
app.UseSwagger(options =>
{
    options.RouteTemplate = "openapi/{documentName}.json";
});

if (app.Environment.IsDevelopment())
{
    // Swagger UI giữ nguyên cho dev
    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/openapi/v1.json", "ArtCommission API v1");
        c.RoutePrefix = "swagger";
    });

    // Scalar UI — UI đẹp hơn cho dev local
    app.MapScalarApiReference(options =>
    {
        options
            .WithTitle("Dillustration API Docs")
            .WithTheme(ScalarTheme.Purple)
            .WithDefaultHttpClient(ScalarTarget.CSharp, ScalarClient.HttpClient)
            .WithOpenApiRoutePattern("/openapi/{documentName}.json");
    });
}

app.UseHttpsRedirection();

app.UseCors("AllowFrontend");

// Local private files use expiring signed URLs, matching R2 presigned-download behavior.
app.Use(async (context, next) =>
{
    const string privatePrefix = "/demo-uploads/private";
    if (!context.Request.Path.StartsWithSegments(privatePrefix, out var remaining))
    {
        await next();
        return;
    }

    var rawKey = remaining.Value?.TrimStart('/') ?? string.Empty;
    var unescapedKey = Uri.UnescapeDataString(rawKey);
    var signingKey = ArtCommission.Infrastructure.ExternalServices.R2.LocalPresignedUrlSigner
        .GetSigningKey(context.RequestServices.GetRequiredService<IConfiguration>());
    var expires = context.Request.Query["expires"];
    var signature = context.Request.Query["signature"];
    var isValid = ArtCommission.Infrastructure.ExternalServices.R2.LocalPresignedUrlSigner.IsValid(
            rawKey, expires, signature, signingKey)
        || ArtCommission.Infrastructure.ExternalServices.R2.LocalPresignedUrlSigner.IsValid(
            unescapedKey, expires, signature, signingKey);

    if (!isValid)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }

    var fileName = Path.GetFileName(unescapedKey);
    if (!string.IsNullOrEmpty(fileName))
    {
        context.Response.Headers["Content-Disposition"] = $"attachment; filename=\"{Uri.EscapeDataString(fileName)}\"";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    }

    await next();
});

app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers["X-Robots-Tag"] = "noindex, noai, noimageai";
    }
});

// File đính kèm chat và file bàn giao được phục vụ từ thư mục Storage:LocalRootPath,
// KHÔNG phụ thuộc wwwroot (thư mục này có thể không tồn tại trong repo).
// Dùng PhysicalFileProvider trỏ thẳng vào thư mục upload đã chuẩn hoá absolute:
//  - tạo thư mục nếu chưa có, tránh lỗi khởi động ở máy mới clone;
//  - không bật directory browsing nên chỉ truy cập được file có đường dẫn chính xác.
var storageOptions = app.Services.GetRequiredService<IOptions<StorageOptions>>().Value;

if (!string.IsNullOrWhiteSpace(storageOptions.LocalRootPath))
{
    Directory.CreateDirectory(storageOptions.LocalRootPath);

    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new PhysicalFileProvider(storageOptions.LocalRootPath),
        RequestPath = storageOptions.PublicBasePath,
        OnPrepareResponse = ctx =>
        {
            ctx.Context.Response.Headers["X-Robots-Tag"] = "noindex, noai, noimageai";
        }
    });
}

app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapControllers();

// UC45 — SignalR hub. Client kết nối: /hubs/notifications?access_token={jwt}
app.MapHub<NotificationHub>("/hubs/notifications");

// UC32–UC36 — hub giá và trạng thái auction.
app.MapHub<AuctionHub>("/hubs/auctions");

// UC43 — SignalR hub chat. Client kết nối: /hubs/chat?access_token={jwt}
app.MapHub<ChatHub>("/hubs/chat");

app.Run();

/// <summary>
/// Tìm file .env ở thư mục cha và đọc giá trị khoá <c>Gemini-Ai-Key</c>.
///
/// Tìm ngược lên tối đa 6 cấp từ thư mục chạy. Con số này không tuỳ tiện:
/// .env nằm ở gốc workspace, cách ContentRootPath (src/ArtCommission.API) ĐÚNG 5 cấp
///   ArtCommission.API → src → dil-backend → Code → SEP490_Dillustration.
/// Để 6 để còn dư một cấp khi repo được đặt sâu hơn, mà vẫn không quét ngược ra
/// ngoài workspace.
///
/// Trả về null nếu không có file / không có khoá. KHÔNG log giá trị khoá.
/// </summary>
static string? ReadGeminiApiKeyFromEnvFile(string startDirectory)
{
    const int maxDepth = 6;

    var directory = new DirectoryInfo(startDirectory);

    for (var depth = 0; depth < maxDepth && directory is not null; depth++)
    {
        var candidate = Path.Combine(directory.FullName, ".env");

        if (File.Exists(candidate))
        {
            var collected = new List<string>();
            foreach (var rawLine in File.ReadAllLines(candidate))
            {
                var line = rawLine.Trim();

                if (line.Length == 0 || line.StartsWith('#'))
                {
                    continue;
                }

                var separator = line.IndexOf('=');
                if (separator <= 0)
                {
                    continue;
                }

                var name = line[..separator].Trim();
                if (!string.Equals(name, "Gemini-Ai-Key", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(name, "Gemini-Ai-Keys", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(name, "GEMINI_API_KEYS", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(name, "GEMINI_API_KEY", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var value = line[(separator + 1)..].Trim().Trim('"', '\'');
                if (!string.IsNullOrWhiteSpace(value))
                {
                    collected.Add(value);
                }
            }

            if (collected.Count > 0)
            {
                return string.Join(',', collected);
            }
        }

        directory = directory.Parent;
    }

    return null;
}
