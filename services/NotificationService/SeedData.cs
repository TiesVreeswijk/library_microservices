namespace NotificationService;

// Demo data, only inserted when the table is empty (so after `docker compose down -v`).
// The member ids match the members seeded by the Member Service (see docs/DEMO.md). Nothing checks
// that: the Notification Service never asks the Member Service anything.
public static class SeedData
{
    public static void Seed(NotificationDbContext db)
    {
        if (db.Notifications.Any())
            return;

        var now = DateTime.UtcNow;
        db.Notifications.AddRange(
            new Notification { MemberId = 1, Recipient = "anna@example.com", Message = "Welcome to the library!", SentAt = now.AddDays(-60) },
            new Notification { MemberId = 1, Recipient = "anna@example.com", Message = "Reminder: 'Domain-Driven Design' is due in 3 days.", SentAt = now.AddDays(-1) },
            new Notification { MemberId = 2, Recipient = "bram@example.com", Message = "Welcome to the library!", SentAt = now.AddDays(-40) },
            new Notification { MemberId = 2, Recipient = "bram@example.com", Message = "Thanks for returning 'Clean Code' on time.", SentAt = now.AddDays(-10) },
            new Notification { MemberId = 3, Recipient = "carla@example.com", Message = "Your card is blocked. Please contact the desk.", SentAt = now.AddDays(-5) },
            new Notification { MemberId = 4, Recipient = "daan@example.com", Message = "Welcome to the library!", SentAt = now.AddDays(-20) },
            new Notification { MemberId = 5, Recipient = "eva@example.com", Message = "Welcome to the library!", SentAt = now.AddDays(-2) }
        );
        db.SaveChanges();
    }
}
