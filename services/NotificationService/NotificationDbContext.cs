using Microsoft.EntityFrameworkCore;

namespace NotificationService;

public class NotificationDbContext(DbContextOptions<NotificationDbContext> options) : DbContext(options)
{
    public DbSet<Notification> Notifications => Set<Notification>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // GET /notifications?memberId=1 and the MemberDeleted handler both search by member.
        modelBuilder.Entity<Notification>().HasIndex(n => n.MemberId);
    }
}
