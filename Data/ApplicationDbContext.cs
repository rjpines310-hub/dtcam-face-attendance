using FaceAttendanceSystem.Models;
using Microsoft.EntityFrameworkCore;

namespace FaceAttendanceSystem.Data;

public class ApplicationDbContext : DbContext
{
    public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
        : base(options)
    {
    }

    public DbSet<Employee> Employees { get; set; }

    public DbSet<Attendance> Attendances { get; set; }
    public DbSet<Schedule> Schedules { get; set; }
    public DbSet<ScheduleEmployeeAssignment> ScheduleEmployeeAssignments { get; set; }

    public DbSet<Admin> Admins { get; set; }
    public DbSet<AdminSession> AdminSessions { get; set; }
    public DbSet<Department> Departments { get; set; }

    public DbSet<Location> Locations { get; set; }

    public DbSet<EmployeeDeletionAudit> EmployeeDeletionAudits { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<AdminSession>()
            .HasOne(s => s.Admin)
            .WithMany()
            .HasForeignKey(s => s.AdminId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<AdminSession>()
            .HasIndex(s => s.SessionId)
            .IsUnique();

        modelBuilder.Entity<ScheduleEmployeeAssignment>()
            .HasOne(a => a.Schedule)
            .WithMany(s => s.EmployeeAssignments)
            .HasForeignKey(a => a.ScheduleId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<ScheduleEmployeeAssignment>()
            .HasOne(a => a.Employee)
            .WithMany()
            .HasForeignKey(a => a.EmployeeId)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<ScheduleEmployeeAssignment>()
            .HasIndex(a => new { a.ScheduleId, a.EmployeeId })
            .IsUnique();

        // Enforce one-to-one: each EmployeeId must be unique.
        modelBuilder.Entity<Employee>()
            .HasIndex(p => p.EmployeeId)
            .IsUnique();
    }
}
