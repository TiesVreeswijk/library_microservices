namespace NotificationService;

// A message the library sent to a member, e.g. "your book is due tomorrow".
// MemberId points to a member in the Member Service, but there is no foreign key: that member lives
// in another database. Recipient (an e-mail address) is personal data, so all notifications of a
// member are deleted when the member is deleted (see MemberDeletedConsumer.cs).
public class Notification
{
    public int Id { get; set; }
    public int MemberId { get; set; }
    public string Recipient { get; set; } = "";
    public string Message { get; set; } = "";
    public DateTime SentAt { get; set; }
}
