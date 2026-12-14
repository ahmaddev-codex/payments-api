using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using Payments.Api.Background;
using Payments.Api.Contracts;
using Payments.Api.Data;
using Payments.Api.Infrastructure;
using Payments.Api.Providers;
using Payments.Api.Services;
using Payments.Api.Webhooks;
using Polly;

var builder = WebApplication.CreateBuilder(args);

// ---- Configuration (secrets come from user-secrets locally, Key Vault / env vars in production) ----
builder.Services.AddOptions<PaymentProviderOptions>()
    .Bind(builder.Configuration.GetSection(PaymentProviderOptions.Section))
    .Validate(o => !string.IsNullOrWhiteSpace(o.WebhookSecret), "PaymentProvider:WebhookSecret is required.")
    .Validate(o => o.UseFake || !string.IsNullOrWhiteSpace(o.ApiKey), "PaymentProvider:ApiKey is required unless UseFake is true.")
    .ValidateOnStart();
builder.Services.Configure<ReconciliationOptions>(builder.Configuration.GetSection(ReconciliationOptions.Section));

// ---- Persistence ----
builder.Services.AddDbContext<PaymentsDbContext>(o =>
    o.UseSqlite(builder.Configuration.GetConnectionString("Payments") ?? "Data Source=payments.db"));

// ---- Application ----
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<PaymentService>();
builder.Services.AddScoped<TransactionQueryService>();
builder.Services.AddScoped<WebhookProcessor>();
builder.Services.AddSingleton<WebhookSignatureVerifier>();
builder.Services.AddValidatorsFromAssemblyContaining<CreatePaymentRequestValidator>();

// ---- Payment provider: typed HttpClient with a resilience pipeline ----
if (builder.Configuration.GetValue<bool>($"{PaymentProviderOptions.Section}:UseFake"))
{
    builder.Services.AddSingleton<IPaymentProvider, FakePaymentProvider>();
}
else
{
    builder.Services
        .AddHttpClient<IPaymentProvider, HttpPaymentProvider>((sp, client) =>
        {
            var options = sp.GetRequiredService<IOptions<PaymentProviderOptions>>().Value;
            client.BaseAddress = new Uri(options.BaseUrl);
            client.DefaultRequestHeaders.Authorization = new("Bearer", options.ApiKey);
            client.Timeout = Timeout.InfiniteTimeSpan; // the pipeline below owns timeouts
        })
        .AddResilienceHandler("payment-provider", pipeline =>
        {
            // Order matters: total timeout > retry > circuit breaker > per-attempt timeout.
            pipeline.AddTimeout(TimeSpan.FromSeconds(30));
            pipeline.AddRetry(new HttpRetryStrategyOptions
            {
                // Default ShouldHandle covers 5xx, 408, 429 and network errors.
                // Retrying a POST is only safe here because every charge carries an idempotency key.
                MaxRetryAttempts = 3,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                Delay = TimeSpan.FromMilliseconds(500)
            });
            pipeline.AddCircuitBreaker(new HttpCircuitBreakerStrategyOptions
            {
                FailureRatio = 0.5,
                MinimumThroughput = 10,
                SamplingDuration = TimeSpan.FromSeconds(30),
                BreakDuration = TimeSpan.FromSeconds(15)
            });
            pipeline.AddTimeout(TimeSpan.FromSeconds(8));
        });
}

// ---- Background jobs ----
builder.Services.AddSingleton<ReconciliationService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ReconciliationService>());
builder.Services.AddHostedService<OutboxDispatcher>();

// ---- HTTP ----
builder.Services.AddControllers();
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddHealthChecks().AddDbContextCheck<PaymentsDbContext>();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

// Demo convenience. A real deployment runs EF migrations in the release pipeline instead.
using (var scope = app.Services.CreateScope())
{
    scope.ServiceProvider.GetRequiredService<PaymentsDbContext>().Database.EnsureCreated();
}

app.UseMiddleware<CorrelationIdMiddleware>();
app.UseExceptionHandler();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.MapControllers();
app.MapHealthChecks("/health");

app.Run();

public partial class Program { }
