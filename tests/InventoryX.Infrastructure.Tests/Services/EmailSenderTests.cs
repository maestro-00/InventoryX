using System.Net;
using FluentAssertions;
using InventoryX.Application.Options;
using InventoryX.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using SendGrid;
using SendGrid.Helpers.Mail;

namespace InventoryX.Infrastructure.Tests.Services;

public sealed class EmailSenderTests
{
    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Rejection_throws_safe_error_instead_of_reporting_delivery(HttpStatusCode status)
    {
        var provider = new Mock<ISendGridClient>();
        provider.Setup(x => x.SendEmailAsync(It.IsAny<SendGridMessage>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Response(status, new StringContent("private provider payload"), null));
        var sender = new EmailSender(Options.Create(new AuthMessageSenderOptions { SendGridKey = "test-key" }),
            NullLogger<EmailSender>.Instance, provider.Object);

        var send = () => sender.SendEmailAsync("owner@example.com", "Warning", "Export retained data");

        var failure = await send.Should().ThrowAsync<InvalidOperationException>();
        failure.Which.Message.Should().Contain(((int)status).ToString()).And.NotContain("private").And.NotContain("test-key");
    }

    [Fact]
    public async Task Accepted_mail_returns_success_and_disables_tracking()
    {
        var provider = new Mock<ISendGridClient>();
        SendGridMessage? sent = null;
        provider.Setup(x => x.SendEmailAsync(It.IsAny<SendGridMessage>(), It.IsAny<CancellationToken>()))
            .Callback<SendGridMessage, CancellationToken>((message, _) => sent = message)
            .ReturnsAsync(new Response(HttpStatusCode.Accepted, new StringContent(""), null));
        var sender = new EmailSender(Options.Create(new AuthMessageSenderOptions { SendGridKey = "test-key" }),
            NullLogger<EmailSender>.Instance, provider.Object);

        await sender.SendEmailAsync("owner@example.com", "Warning", "Export retained data");

        sent.Should().NotBeNull();
        sent!.TrackingSettings.ClickTracking.Enable.Should().BeFalse();
    }
}
