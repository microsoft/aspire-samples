using Microsoft.EntityFrameworkCore;
using Api.Models;

namespace Api.Data;

public class ServiceDeskDbContext(DbContextOptions<ServiceDeskDbContext> options) : DbContext(options)
{
    public const string RequestsTable = "ServiceRequests";

    public DbSet<ServiceRequest> Requests => Set<ServiceRequest>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ServiceRequest>(entity =>
        {
            entity.ToTable(RequestsTable);
            entity.HasKey(e => e.Id);
            // Ticket numbers start at SR-1001.
            entity.Property(e => e.Id).HasIdentityOptions(startValue: 1001);
            entity.Property(e => e.Title).IsRequired().HasMaxLength(ServiceRequest.MaxTitleLength);
            entity.Property(e => e.RequestedBy).IsRequired().HasMaxLength(ServiceRequest.MaxPersonNameLength);
            entity.Property(e => e.AssignedTo).HasMaxLength(ServiceRequest.MaxPersonNameLength);
            // Maps to PostgreSQL's xmin system column (no schema change). EF Core adds it to every UPDATE and DELETE,
            // so a change someone else saved in the meantime raises DbUpdateConcurrencyException instead of being overwritten.
            entity.Property(e => e.Version).IsRowVersion();
            entity.Ignore(e => e.IsOpen);
            entity.HasIndex(e => new { e.Status, e.Priority, e.DueAt });
        });
    }
}