using System.Diagnostics;
using DatabaseMigrations.ApiModel;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace DatabaseMigrations.MigrationService;

/// <summary>
/// Creates the clinic database, applies pending EF Core migrations, seeds reference data, and then stops so the AppHost can
/// start the API (which uses WaitForCompletion on this worker). It exits with code 1 if any step fails.
/// </summary>
public sealed class ClinicDbInitializer(
    IServiceProvider serviceProvider,
    MigrationTelemetry telemetry,
    MigrationTracker migrationTracker,
    ILogger<ClinicDbInitializer> logger,
    IHostApplicationLifetime hostApplicationLifetime) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        var startedAt = Stopwatch.GetTimestamp();

        using var scope = serviceProvider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ClinicDbContext>();
        var databaseName = dbContext.Database.GetDbConnection().Database;

        using var activity = MigrationTelemetry.ActivitySource.StartActivity($"migrate {databaseName}");
        activity?.SetTag("db.system.name", "microsoft.sql_server");
        activity?.SetTag("db.namespace", databaseName);

        try
        {
            await EnsureDatabaseAsync(dbContext, databaseName, cancellationToken);
            await ApplyMigrationsAsync(dbContext, databaseName, cancellationToken);
            await SeedAsync(dbContext, cancellationToken);
            logger.MigrationCompleted(Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);
        }
        catch (Exception ex)
        {
            activity?.AddException(ex);
            activity?.SetStatus(ActivityStatusCode.Error);
            logger.InitializationFailed(ex);

            // A BackgroundService that throws stops the host, but the process still exits with code 0. Set a non-zero exit code
            // so the AppHost sees the failure and WaitForCompletion keeps the API from starting.
            Environment.ExitCode = 1;
        }

        hostApplicationLifetime.StopApplication();
    }

    private async Task EnsureDatabaseAsync(ClinicDbContext dbContext, string databaseName, CancellationToken cancellationToken)
    {
        using var activity = MigrationTelemetry.ActivitySource.StartActivity($"ensure database {databaseName}");
        activity?.SetTag("db.namespace", databaseName);

        var dbCreator = dbContext.GetService<IRelationalDatabaseCreator>();
        var strategy = dbContext.Database.CreateExecutionStrategy();

        var created = await strategy.ExecuteAsync(async () =>
        {
            if (await dbCreator.ExistsAsync(cancellationToken))
            {
                return false;
            }

            await dbCreator.CreateAsync(cancellationToken);
            return true;
        });

        activity?.SetTag("clinic.database.created", created);

        if (created)
        {
            activity?.AddEvent(new("clinic.database.created"));
            logger.DatabaseCreated(databaseName, dbContext.Database.GetDbConnection().DataSource);
        }
    }

    private async Task ApplyMigrationsAsync(ClinicDbContext dbContext, string databaseName, CancellationToken cancellationToken)
    {
        // For logs and metrics only: MigrateAsync reads the history again once it holds EF Core's migration lock
        var applied = (await dbContext.Database.GetAppliedMigrationsAsync(cancellationToken)).ToList();
        var pending = (await dbContext.Database.GetPendingMigrationsAsync(cancellationToken)).ToList();

        telemetry.MigrationsDiscovered(pending.Count);
        logger.MigrationsDiscovered(pending.Count, applied.Count, databaseName);

        Activity.Current?.SetTag("clinic.migrations.pending", pending.Count);
        Activity.Current?.SetTag("clinic.migrations.already_applied", applied.Count);

        // A single MigrateAsync with no target migration takes EF Core's migration lock, applies whatever is still pending
        // (so it never reverts migrations that another worker applied first), and fails if the model has changes that no
        // migration captures. MigrationTracker turns its per-migration events into spans, logs, and metrics.
        migrationTracker.Begin(databaseName);
        try
        {
            await dbContext.Database.MigrateAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            migrationTracker.End(succeeded: false, ex);
            throw;
        }

        migrationTracker.End(succeeded: true);
        logger.SchemaUpToDate(databaseName, dbContext.Database.GetMigrations().LastOrDefault());
    }

    private async Task SeedAsync(ClinicDbContext dbContext, CancellationToken cancellationToken)
    {
        using var activity = MigrationTelemetry.ActivitySource.StartActivity("seed clinic data");

        var strategy = dbContext.Database.CreateExecutionStrategy();
        var (existingClinicians, seed) = await strategy.ExecuteAsync(async Task<(int, ClinicSeed?)> () =>
        {
            // Every attempt starts over: a commit that failed with a transient error may still have gone through, and the
            // previous attempt's entities already have database-generated keys, so re-check the data and build a new graph
            dbContext.ChangeTracker.Clear();

            var existing = await dbContext.Clinicians.CountAsync(cancellationToken);
            if (existing > 0)
            {
                return (existing, null);
            }

            var seed = ClinicSeedData.Create(DateTimeOffset.UtcNow);

            // Seed atomically so a failure never leaves a half-seeded database behind
            await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
            dbContext.Clinicians.AddRange(seed.Clinicians);
            dbContext.Patients.AddRange(seed.Patients);
            dbContext.Appointments.AddRange(seed.Appointments);
            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return (0, seed);
        });

        if (seed is null)
        {
            activity?.SetTag("clinic.seed.skipped", true);
            activity?.AddEvent(new("clinic.seed.skipped"));
            logger.SeedSkipped(existingClinicians);
            return;
        }

        telemetry.RowsSeeded("clinician", seed.Clinicians.Count);
        telemetry.RowsSeeded("patient", seed.Patients.Count);
        telemetry.RowsSeeded("appointment", seed.Appointments.Count);

        activity?.SetTag("clinic.seed.clinicians", seed.Clinicians.Count);
        activity?.SetTag("clinic.seed.patients", seed.Patients.Count);
        activity?.SetTag("clinic.seed.appointments", seed.Appointments.Count);
        logger.DataSeeded(seed.Clinicians.Count, seed.Patients.Count, seed.Appointments.Count);
    }
}
