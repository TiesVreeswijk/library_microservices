using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using NotificationService;

var builder = WebApplication.CreateBuilder(args);

// Comes from the environment variable ConnectionStrings__NotificationDb.
var connectionString = builder.Configuration.GetConnectionString("NotificationDb")
    ?? throw new InvalidOperationException("Set the environment variable ConnectionStrings__NotificationDb.");

builder.Services.AddDbContext<NotificationDbContext>(options => options.UseNpgsql(connectionString));
builder.Services.AddOpenApi();

// Listens to RabbitMQ for MemberDeleted events (RabbitMq__Host, RabbitMq__User, RabbitMq__Password).
builder.Services.AddHostedService<MemberDeletedConsumer>();

// Health Check API: /health reports Unhealthy (503) when the database cannot be reached.
// RabbitMQ is deliberately not part of it: without RabbitMQ the API still works, only the
// cleanup after a deleted member waits until RabbitMQ is back.
builder.Services.AddHealthChecks().AddDbContextCheck<NotificationDbContext>("database");

var app = builder.Build();

// Create/update the database schema and insert seed data on startup.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<NotificationDbContext>();
    db.Database.Migrate();
    SeedData.Seed(db);
}

// API description at /openapi/v1.json, browsable at /swagger.
app.MapOpenApi();
app.UseSwaggerUI(options => options.SwaggerEndpoint("/openapi/v1.json", "Notification Service"));

app.MapHealthChecks("/health");

var notifications = app.MapGroup("/notifications").WithTags("Notifications");

// GET /notifications returns everything, GET /notifications?memberId=2 only that member's notifications.
notifications.MapGet("/", async (int? memberId, NotificationDbContext db) =>
    await db.Notifications
        .Where(n => memberId == null || n.MemberId == memberId)
        .OrderBy(n => n.Id)
        .ToListAsync());

notifications.MapGet("/{id:int}", async Task<Results<Ok<Notification>, NotFound>> (int id, NotificationDbContext db) =>
    await db.Notifications.FindAsync(id) is Notification notification
        ? TypedResults.Ok(notification)
        : TypedResults.NotFound());

// "Send" a notification. Nothing is really e-mailed; it is only stored, which is enough to show
// that this service keeps personal data about members that has to go when the member goes.
// The member id is not checked with the Member Service: this service does not depend on it.
notifications.MapPost("/", async Task<Results<Created<Notification>, ValidationProblem>> (NotificationRequest request, NotificationDbContext db) =>
{
    var errors = request.Validate();
    if (errors.Count > 0)
        return TypedResults.ValidationProblem(errors);

    var notification = new Notification
    {
        MemberId = request.MemberId!.Value,
        Recipient = request.Recipient!.Trim(),
        Message = request.Message!.Trim(),
        SentAt = DateTime.UtcNow,
    };
    db.Notifications.Add(notification);
    await db.SaveChangesAsync();

    return TypedResults.Created($"/notifications/{notification.Id}", notification);
});

app.Run();
