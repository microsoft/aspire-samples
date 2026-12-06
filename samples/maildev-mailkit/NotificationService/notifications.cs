#!/usr/bin/env dotnet
#:sdk Microsoft.NET.Sdk.Web
#:package Microsoft.AspNetCore.OpenApi@11.0.0
#:package Microsoft.OpenApi@3.11.1
#:package Scalar.AspNetCore@2.16.18
#:project ../MailKit.Client/MailKit.Client.csproj
#:project ../ServiceDefaults/ServiceDefaults.csproj
#:include EmailApi.cs
#:include EmailContracts.cs
#:include EmailSender.cs
#:include EmailTemplates.cs
#:include Log.cs
#:include NotificationTelemetry.cs
#:include SampleEmails.cs
#:property TargetFramework=net11.0
#:property PublishAot=false

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using NotificationService;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.AddMailKitClient("maildev");

builder.Services.AddProblemDetails();
builder.Services.AddValidation();
builder.Services.ConfigureHttpJsonOptions(options =>
{
    // Carriers and templates are names in the API; reject numbers so undefined values can't slip through.
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower, allowIntegerValues: false));
    options.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
});

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<NotificationTelemetry>();
builder.Services.AddScoped<EmailSender>();

builder.Services.AddOpenApi(options =>
{
    options.AddDocumentTransformer((document, _, _) =>
    {
        document.Info = new()
        {
            Title = "Contoso Outfitters Notifications API",
            Version = "v1",
            Description = """
                Sends Contoso Outfitters' transactional email (order confirmations, password resets, and shipping
                notifications) through the MailKit client integration. In development, messages land in the
                MailDev inbox linked from the Aspire dashboard.
                """
        };
        document.Tags = new HashSet<OpenApiTag>
        {
            new() { Name = "Emails", Description = "Render a branded HTML + plain-text email and hand it to the SMTP server." },
            new() { Name = "Templates", Description = "Browse and preview the email templates without sending anything." }
        };
        return Task.CompletedTask;
    });

    // Show realistic request bodies in the API reference.
    options.AddSchemaTransformer((schema, context, _) =>
    {
        object? example = context.JsonTypeInfo.Type switch
        {
            var t when t == typeof(OrderConfirmationRequest) => SampleEmails.Order,
            var t when t == typeof(PasswordResetRequest) => SampleEmails.PasswordReset,
            var t when t == typeof(ShippingNotificationRequest) => SampleEmails.Shipment,
            _ => null
        };
        if (example is not null)
        {
            var json = context.ApplicationServices.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
            if (JsonSerializer.SerializeToNode(example, example.GetType(), json) is { } node)
            {
                schema.Examples = [node];
            }
        }
        return Task.CompletedTask;
    });
});

var app = builder.Build();

// In Development the developer exception page reports malformed request bodies as 400 with details.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler();
}

app.UseStatusCodePages();

app.MapDefaultEndpoints();

app.MapEmailApi();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference(options => options
        .WithTitle("Contoso Outfitters Notifications API")
        .SortTagsAlphabetically());
    app.MapSampleEmailsEndpoint();
}

app.Run();
