using DatabaseMigrations.ApiModel;
using DatabaseMigrations.MigrationService;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

var builder = Host.CreateApplicationBuilder(args);

builder.AddServiceDefaults();

builder.Services.AddSingleton<MigrationTelemetry>();
builder.Services.AddSingleton<MigrationTracker>();
builder.Services.AddHostedService<ClinicDbInitializer>();

builder.Services.AddDbContextPool<ClinicDbContext>((services, options) => options
    .UseSqlServer(builder.Configuration.GetConnectionString("clinicdb"), sqlOptions =>
        sqlOptions.MigrationsAssembly(typeof(Program).Assembly))
    // EF Core raises MigrationApplying just before it applies each migration; MigrationTracker gives each one its own span
    .LogTo(
        (eventId, _) => eventId == RelationalEventId.MigrationApplying,
        services.GetRequiredService<MigrationTracker>().OnMigrationApplying));
builder.EnrichSqlServerDbContext<ClinicDbContext>();

var app = builder.Build();

app.Run();
