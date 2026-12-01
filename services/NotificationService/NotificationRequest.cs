namespace NotificationService;

// The JSON body for POST /notifications. Fields are nullable so we can tell
// "missing" apart from "" and return a clear 400.
public record NotificationRequest(int? MemberId, string? Recipient, string? Message)
{
    public Dictionary<string, string[]> Validate()
    {
        var errors = new Dictionary<string, string[]>();

        if (MemberId is null or <= 0)
            errors["memberId"] = ["MemberId is required."];

        if (string.IsNullOrWhiteSpace(Recipient) || !Recipient.Contains('@'))
            errors["recipient"] = ["Recipient must be an e-mail address."];

        if (string.IsNullOrWhiteSpace(Message))
            errors["message"] = ["Message is required."];

        return errors;
    }
}
