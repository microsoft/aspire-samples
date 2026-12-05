using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using MailKit.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using NotificationService;
using Xunit;

namespace MailKit.Client.Tests;

public sealed class PasswordResetTests
{
    [Theory]
    [InlineData("250 Message accepted", HttpStatusCode.Accepted)]
    [InlineData("451 Try again later", HttpStatusCode.ServiceUnavailable)]
    [InlineData("554 Message rejected", HttpStatusCode.UnprocessableEntity)]
    [InlineData(null, HttpStatusCode.BadGateway)] // The connection drops before the final reply.
    public async Task LogsIssuedOnlyAfterSmtpAcceptance(string? smtpReply, HttpStatusCode expected)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var cancellationToken = timeout.Token;
        using var smtp = new TcpListener(IPAddress.Loopback, 0);
        smtp.Start();
        var messageReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var smtpTask = ServeSmtpAsync(smtp, smtpReply, messageReceived, reply, cancellationToken);
        var logs = new CapturedLogs();
        await using var app = CreateApp((IPEndPoint)smtp.LocalEndpoint, logs);
        await app.StartAsync(cancellationToken);
        using var client = CreateClient(app);

        var sending = client.PostAsJsonAsync("/api/emails/password-resets", new
        {
            email = "maya.chen@example.com",
            customerName = "Maya Chen",
            expiresInMinutes = 30
        }, cancellationToken);

        await messageReceived.Task.WaitAsync(cancellationToken);
        var issuedBeforeAcceptance = logs.Entries.Any(entry => entry.Id == 1002);
        reply.SetResult();

        using var response = await sending;
        await smtpTask;
        Assert.False(issuedBeforeAcceptance);
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.Accepted)
        {
            var issued = Assert.Single(logs.Entries, entry => entry.Id == 1002);
            Assert.Contains("m***@example.com", issued.Message);
            Assert.DoesNotContain("maya.chen@example.com", issued.Message);
            Assert.Equal(new[] { 1000, 1002 }, logs.Entries.Where(entry => entry.Id is 1000 or 1002).Select(entry => entry.Id));
        }
        else
        {
            Assert.Contains(logs.Entries, entry => entry.Id == 1001);
            Assert.DoesNotContain(logs.Entries, entry => entry.Id == 1002);
        }
    }

    [Fact]
    public async Task UnreachableServerReturnsServiceUnavailable()
    {
        // Nothing listens on a stopped listener's port, so the connection is refused before anything is sent.
        var smtp = new TcpListener(IPAddress.Loopback, 0);
        smtp.Start();
        var endpoint = (IPEndPoint)smtp.LocalEndpoint;
        smtp.Stop();
        var logs = new CapturedLogs();
        await using var app = CreateApp(endpoint, logs);
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = CreateClient(app);

        using var response = await client.PostAsJsonAsync("/api/emails/password-resets", new
        {
            email = "maya.chen@example.com",
            customerName = "Maya Chen",
            expiresInMinutes = 30
        }, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.DoesNotContain(logs.Entries, entry => entry.Id == 1002);
    }

    [Fact]
    public async Task InvalidRecipientDoesNotLogIssued()
    {
        var logs = new CapturedLogs();
        await using var app = CreateApp(new IPEndPoint(IPAddress.Loopback, 1), logs);
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = CreateClient(app);

        using var response = await client.PostAsJsonAsync("/api/emails/password-resets", new
        {
            email = "maya@example.com,alex@example.com",
            customerName = "Maya Chen",
            expiresInMinutes = 30
        }, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain(logs.Entries, entry => entry.Id is 1000 or 1001 or 1002);
    }

    private static WebApplication CreateApp(IPEndPoint smtp, CapturedLogs logs)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<NotificationTelemetry>();
        builder.Services.AddScoped(_ => new MailKitClientFactory(new()
        {
            Endpoint = new Uri($"smtp://127.0.0.1:{smtp.Port}")
        }));
        builder.Services.AddScoped<EmailSender>();
        var app = builder.Build();
        app.MapEmailApi();
        return app;
    }

    private static HttpClient CreateClient(WebApplication app)
    {
        var server = app.Services.GetRequiredService<IServer>();
        var address = Assert.Single(server.Features.Get<IServerAddressesFeature>()!.Addresses);
        return new HttpClient { BaseAddress = new Uri(address) };
    }

    private static async Task ServeSmtpAsync(TcpListener listener, string? reply,
        TaskCompletionSource messageReceived, TaskCompletionSource replyAllowed, CancellationToken cancellationToken)
    {
        using var connection = await listener.AcceptTcpClientAsync(cancellationToken);
        await using var stream = connection.GetStream();
        using var reader = new StreamReader(stream);
        await using var writer = new StreamWriter(stream) { AutoFlush = true, NewLine = "\r\n" };
        await writer.WriteLineAsync("220 localhost SMTP");
        while (await reader.ReadLineAsync(cancellationToken) is { } command)
        {
            if (command == "DATA")
            {
                await writer.WriteLineAsync("354 Send message");
                while (await reader.ReadLineAsync(cancellationToken) is { } line && line != ".") { }
                messageReceived.SetResult();
                await replyAllowed.Task.WaitAsync(cancellationToken);
                if (reply is not null)
                {
                    await writer.WriteLineAsync(reply);
                }
                return;
            }

            await writer.WriteLineAsync("250 OK");
        }
    }

    private sealed class CapturedLogs : ILoggerProvider
    {
        public ConcurrentQueue<(int Id, string Message)> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CapturedLogger(this);
        public void Dispose() { }

        private sealed class CapturedLogger(CapturedLogs logs) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                logs.Entries.Enqueue((eventId.Id, formatter(state, exception)));
        }
    }
}
