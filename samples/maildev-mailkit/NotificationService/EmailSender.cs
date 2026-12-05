using System.Diagnostics;
using MailKit.Client;
using MailKit.Net.Smtp;
using MimeKit;

namespace NotificationService;

/// <summary>A rendered email ready to send.</summary>
public sealed record RenderedEmail(
    EmailTemplate Template,
    MailboxAddress To,
    string Subject,
    string Html,
    string Text,
    string? OrderNumber = null);

/// <summary>What a failed send means for the caller, which decides whether retrying is safe.</summary>
public enum EmailDeliveryFailure
{
    /// <summary>The message wasn't sent: the server was unreachable or temporarily refused it (SMTP 4xx).</summary>
    NotSent,

    /// <summary>The server permanently rejected the message (SMTP 5xx).</summary>
    Rejected,

    /// <summary>The connection failed mid-send, so the server may have accepted the message.</summary>
    Unknown
}

/// <summary>Thrown when an email couldn't be handed to the SMTP server.</summary>
public sealed class EmailDeliveryException(EmailDeliveryFailure failure, string errorType, Exception innerException)
    : Exception($"Email delivery failed ({failure}).", innerException)
{
    public EmailDeliveryFailure Failure { get; } = failure;

    public string ErrorType { get; } = errorType;
}

/// <summary>Hands rendered emails to the SMTP server through the MailKit client integration.</summary>
public sealed class EmailSender(
    MailKitClientFactory mailKit,
    NotificationTelemetry telemetry,
    TimeProvider timeProvider,
    ILogger<EmailSender> logger)
{
    private static readonly MailboxAddress From = new("Contoso Outfitters", "orders@contoso-outfitters.example");

    public async Task<EmailReceipt> SendAsync(RenderedEmail email, CancellationToken cancellationToken)
    {
        var template = email.Template.ToSlug();
        var recipient = EmailMasking.Mask(email.To.Address);

        // MailKit's own "MailKit.Net.SmtpClient" spans (connect, authenticate, send) nest under this one.
        using var activity = NotificationTelemetry.ActivitySource.StartActivity($"send {template} email");
        activity?.SetTag("email.template", template);
        activity?.SetTag("email.recipient", recipient);
        activity?.SetTag("email.subject", email.Subject);
        activity?.SetTag("contoso.order.number", email.OrderNumber);

        var message = new MimeMessage();
        message.From.Add(From);
        message.To.Add(email.To);
        message.Subject = email.Subject;
        message.Headers.Add("X-Contoso-Template", template);
        message.Body = new BodyBuilder { HtmlBody = email.Html, TextBody = email.Text }.ToMessageBody();
        message.MessageId = MimeKit.Utils.MimeUtils.GenerateMessageId("contoso-outfitters.example");

        var size = MeasureSize(message);
        activity?.SetTag("email.message_id", message.MessageId);
        activity?.SetTag("email.size", size);
        activity?.AddEvent(new ActivityEvent("email.rendered", tags: new()
        {
            ["email.size"] = size,
            ["email.parts"] = message.BodyParts.Count()
        }));

        telemetry.SendStarted();
        var start = timeProvider.GetTimestamp();
        var sending = false;
        try
        {
            var client = await mailKit.GetSmtpClientAsync(cancellationToken);
            sending = true;
            var response = await client.SendAsync(message, cancellationToken);
            var elapsed = timeProvider.GetElapsedTime(start);

            telemetry.Sent(email.Template, elapsed, size);
            activity?.AddEvent(new ActivityEvent("smtp.accepted", tags: new() { ["smtp.response"] = response }));
            logger.EmailSent(template, message.MessageId, recipient, elapsed.TotalMilliseconds);

            return new EmailReceipt(message.MessageId, email.Template, recipient, email.Subject, timeProvider.GetUtcNow());
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // SMTP error replies can echo the full recipient address, so record the error type and
            // SMTP status code instead of the exception message.
            var errorType = exception.GetType().Name;
            telemetry.Failed(email.Template, timeProvider.GetElapsedTime(start), errorType);
            activity?.SetStatus(ActivityStatusCode.Error, errorType);
            activity?.SetTag("error.type", errorType);
            if (exception is SmtpCommandException smtp)
            {
                activity?.SetTag("smtp.status_code", (int)smtp.StatusCode);
            }
            logger.EmailSendFailed(template, recipient, errorType);

            // Connecting and authenticating happen before the message leaves, and an SMTP error reply means the
            // server refused it. Any other failure while sending can happen after the server accepted the message.
            var failure = exception switch
            {
                _ when !sending => EmailDeliveryFailure.NotSent,
                SmtpCommandException command when (int)command.StatusCode < 500 => EmailDeliveryFailure.NotSent,
                SmtpCommandException => EmailDeliveryFailure.Rejected,
                _ => EmailDeliveryFailure.Unknown
            };
            throw new EmailDeliveryException(failure, errorType, exception);
        }
        finally
        {
            telemetry.SendFinished();
        }
    }

    private static long MeasureSize(MimeMessage message)
    {
        using var stream = new MimeKit.IO.MeasuringStream();
        message.WriteTo(stream);
        return stream.Length;
    }
}

public static class EmailMasking
{
    /// <summary>Masks the local part of an address so logs and spans never hold the full email.</summary>
    /// <example><c>maya.chen@example.com</c> becomes <c>m***@example.com</c>.</example>
    public static string Mask(string address)
    {
        var at = address.LastIndexOf('@');
        return at <= 0 ? "***" : $"{address[0]}***{address[at..]}";
    }
}

public static class EmailTemplateExtensions
{
    public static string ToSlug(this EmailTemplate template) => template switch
    {
        EmailTemplate.OrderConfirmation => "order-confirmation",
        EmailTemplate.PasswordReset => "password-reset",
        EmailTemplate.ShippingNotification => "shipping-notification",
        _ => throw new ArgumentOutOfRangeException(nameof(template))
    };
}
