using KafkaFlow;
using KafkaFlow.Consumers;
using OpenTelemetry.Resources;
using Prometheus;
using OpenTelemetry.Trace;
using PaymentService.Infrastructure;
using Serilog;
using Serilog.Sinks.Grafana.Loki;

var builder = WebApplication.CreateBuilder(args);

var lokiUrl = builder.Configuration["Loki:Url"]
    ?? throw new InvalidOperationException("Loki URL configuration not found.");

builder.Host.UseSerilog((context, configuration) =>
{
    configuration
        .MinimumLevel.Information()
        .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
        .Enrich.FromLogContext()
        .Enrich.With(new ActivityEnricher())
        .Enrich.WithProperty("Application", "payment-service")
        .Enrich.WithProperty("Instance", Environment.MachineName)
        .WriteTo.Console(outputTemplate:
            "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj} {TraceId} {SpanId}{NewLine}{Exception}")
        .WriteTo.GrafanaLoki(lokiUrl, labels:
        [
            new LokiLabel { Key = "app", Value = "payment-service" },
            new LokiLabel { Key = "instance", Value = Environment.MachineName }
        ], textFormatter: new LokiFormatter());
});

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");

var kafkaBrokers = builder.Configuration["Kafka:Brokers"]
    ?? throw new InvalidOperationException("Kafka brokers configuration not found.");

var tempoEndpoint = builder.Configuration["Otel:TempoEndpoint"]
    ?? "http://localhost:4317";

builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService("payment-service", serviceInstanceId: Environment.MachineName))
    .WithTracing(tracing => tracing
        .AddAspNetCoreInstrumentation()
        .AddSource("PaymentService.Kafka")
        .AddOtlpExporter(options => options.Endpoint = new Uri(tempoEndpoint)));

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddInfrastructure(connectionString, kafkaBrokers,
    builder.Configuration.GetValue("Kafka:ConsumersCount", 1),
    builder.Configuration.GetValue("Kafka:WorkersCount", 3));

var app = builder.Build();

var pathBase = builder.Configuration["PathBase"] ?? "";
if (!string.IsNullOrEmpty(pathBase))
    app.UsePathBase(pathBase);

var migrateOnly = builder.Configuration.GetValue("Database:MigrateOnly", false);
if (migrateOnly || builder.Configuration.GetValue("Database:MigrateOnStartup", true))
    DependencyInjection.ApplyMigrations(app.Services);

if (migrateOnly)
    return;

var kafkaBus = app.Services.CreateKafkaBus();
await kafkaBus.StartAsync();

app.UseSerilogRequestLogging();

app.UseSwagger();
app.UseSwaggerUI();

app.MapControllers();
var runningConsumers = Metrics.CreateGauge("kafka_consumers_running", "Running KafkaFlow consumers, including partially running consumers.");
var busyWorkers = Metrics.CreateGauge("app_threadpool_busy_workers", "Busy .NET worker threads, including blocked workers.");
var queuedWork = Metrics.CreateGauge("app_threadpool_pending_items", "Work items waiting in the .NET thread pool.");
Metrics.DefaultRegistry.AddBeforeCollectCallback(() =>
{
    runningConsumers.Set(kafkaBus.Consumers.All.Count(c =>
        c.Status is ConsumerStatus.Running or ConsumerStatus.PartiallyRunning));
    ThreadPool.GetMaxThreads(out var max, out _);
    ThreadPool.GetAvailableThreads(out var available, out _);
    busyWorkers.Set(max - available);
    queuedWork.Set(ThreadPool.PendingWorkItemCount);
});
app.MapMetrics();

app.Run();
