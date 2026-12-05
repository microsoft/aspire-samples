using System.Diagnostics;
using System.Reflection;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Migrations;

namespace DatabaseMigrations.MigrationService;

/// <summary>
/// Gives each EF Core migration its own span, log entry, and duration measurement while a single MigrateAsync call applies
/// them all. Program.cs routes EF Core's <see cref="RelationalEventId.MigrationApplying"/> event, which EF Core raises just
/// before it runs each migration's commands, to <see cref="OnMigrationApplying"/>.
/// </summary>
public sealed class MigrationTracker(MigrationTelemetry telemetry, ILogger<ClinicDbInitializer> logger)
{
    private string? _databaseName;
    private string? _migrationId;
    private string? _migrationName;
    private Activity? _activity;
    private long _startedAt;

    public void Begin(string databaseName) => _databaseName = databaseName;

    public void OnMigrationApplying(EventData eventData)
    {
        var migrationId = ((MigrationEventData)eventData).Migration.GetType().GetCustomAttribute<MigrationAttribute>()!.Id;

        // EF Core commits each migration before it starts the next one. Seeing the same migration again means EF Core rolled
        // it back after a transient error and is retrying it.
        End(succeeded: migrationId != _migrationId);

        _migrationId = migrationId;
        _migrationName = migrationId[(migrationId.IndexOf('_') + 1)..];
        _startedAt = Stopwatch.GetTimestamp();

        // This runs inside MigrateAsync, so the new span becomes the current activity for the migration's commands and
        // their SQL spans nest under it
        _activity = MigrationTelemetry.ActivitySource.StartActivity($"apply migration {_migrationName}");
        _activity?.SetTag("db.namespace", _databaseName);
        _activity?.SetTag("clinic.migration.id", migrationId);
        _activity?.SetTag("clinic.migration.name", _migrationName);
    }

    /// <summary>Ends the span for the migration in progress, if any, once MigrateAsync returns or throws.</summary>
    public void End(bool succeeded, Exception? exception = null)
    {
        if (_migrationId is null || _migrationName is null)
        {
            return;
        }

        var elapsed = Stopwatch.GetElapsedTime(_startedAt);
        telemetry.MigrationApplied(_migrationName, elapsed, succeeded);

        if (succeeded)
        {
            _activity?.AddEvent(new("clinic.migration.applied"));
            logger.MigrationApplied(_migrationId, elapsed.TotalMilliseconds);
        }
        else
        {
            if (exception is not null)
            {
                _activity?.AddException(exception);
            }

            _activity?.SetStatus(ActivityStatusCode.Error);
            logger.MigrationFailed(exception, _migrationId);
        }

        _activity?.Dispose();
        _activity = null;
        _migrationId = null;
        _migrationName = null;
    }
}
