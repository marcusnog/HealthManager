using System.Text;
using System.Text.RegularExpressions;
using HealthManager.Infrastructure.Integrations;
using Xunit;

namespace HealthManager.Tests;

public sealed class SubscriptionInvitationSenderTests
{
    [Fact]
    public void LocalMailboxOverridesExternalSmtpSettingsInSandboxOnly()
    {
        var settings = new Microsoft.Extensions.Configuration.ConfigurationManager
        {
            ["SUBSCRIPTION_LOCAL_MAILBOX_ONLY"] = "true",
            ["SUBSCRIPTION_SMTP_HOST"] = "smtp.example.invalid",
            ["SUBSCRIPTION_SMTP_PASSWORD"] = "unused",
            ["SUBSCRIPTION_SMTP_FROM"] = "fixture@example.invalid"
        };
        var local = SubscriptionInvitationOptions.FromConfiguration(settings, "Development");
        Assert.True(local.AllowLocalPickup);
        Assert.False(local.SmtpRequested);
        Assert.False(SubscriptionInvitationOptions.FromConfiguration(settings, "Production").AllowLocalPickup);
    }

    private static readonly DateTimeOffset Expiration = new(2026, 12, 21, 15, 30, 0, TimeSpan.Zero);
    private const string Recipient = "demo@example.invalid";
    private const string Token = "invalid-demo+&token";

    [Fact]
    public async Task LocalPickupProducesMultipartInvitationWithEncodedLinkAndNoPassword()
    {
        var directory = Path.Combine(Path.GetTempPath(), "hm-subscription-mail-test-" + Guid.NewGuid());
        try
        {
            var sender = new SubscriptionInvitationSender(new()
            {
                FrontendOrigin = "http://127.0.0.1:3019",
                AllowLocalPickup = true,
                PickupDirectory = directory
            });
            await sender.SendAsync(Recipient, "clinica", "annual", Token, Expiration, null, default);

            var path = Assert.Single(Directory.GetFiles(directory, "*.eml"));
            var mail = (await File.ReadAllTextAsync(path)).Replace("\r\n", "\n");
            Assert.Contains($"To: {Recipient}", mail);
            Assert.Contains("convites@healthmanager.invalid", mail);
            Assert.Contains("multipart/alternative", mail);
            Assert.DoesNotContain(Recipient, Path.GetFileName(path));
            Assert.DoesNotContain(Token, Path.GetFileName(path));

            var text = DecodePart(mail, "plain");
            var html = DecodePart(mail, "html");
            var link = "http://127.0.0.1:3019/institucional/cadastro#token=invalid-demo%2B%26token";
            foreach (var part in new[] { text, html })
            {
                Assert.Contains("Sua assinatura foi confirmada!", part);
                Assert.Contains("Clínica", part);
                Assert.Contains("Anual", part);
                Assert.Contains("21/12/2026 às 12:30", part);
                Assert.Contains(link, part);
                Assert.DoesNotContain("senha", part, StringComparison.OrdinalIgnoreCase);
            }
            Assert.Contains($"href=\"{link}\"", html);
            Assert.Contains("Concluir cadastro da clínica", text);
            Assert.Contains("Concluir cadastro da clínica", html);
            Assert.Contains("Plano Clínica · Anual", html);
            Assert.Contains("href=\"http://127.0.0.1:3019/institucional/cadastro\"", html);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(false, "Seu teste gratuito vai até 28/12/2026 às 12:30 (horário de Brasília). Nessa data, R$ 1.910,40 será cobrado no cartão cadastrado")]
    [InlineData(true, "Seu teste vai até 28/12/2026 e nada será cobrado.")]
    public async Task TrialInvitationStatesWhatWillBeCharged(bool cancels, string expected)
    {
        var directory = Path.Combine(Path.GetTempPath(), "hm-subscription-mail-test-" + Guid.NewGuid());
        try
        {
            var sender = new SubscriptionInvitationSender(new() { FrontendOrigin = "http://127.0.0.1:3019", AllowLocalPickup = true, PickupDirectory = directory });
            await sender.SendAsync(Recipient, "profissional", "annual", Token, Expiration, new(Expiration.AddDays(7), 191040, cancels), default);
            var mail = (await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(directory, "*.eml")))).Replace("\r\n", "\n");
            foreach (var part in new[] { DecodePart(mail, "plain"), System.Net.WebUtility.HtmlDecode(DecodePart(mail, "html")) })
            {
                Assert.Contains(expected, part);
                Assert.Contains("Seu teste gratuito começou!", part);
                Assert.DoesNotContain("Sua assinatura foi confirmada", part);
                Assert.Equal(!cancels, part.Contains("cobrado no cartão cadastrado"));
            }
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(null, null, null, null, null, false)]
    [InlineData("smtp.example.invalid", null, null, null, null, true)]
    [InlineData(null, null, "sender@example.invalid", null, null, true)]
    [InlineData("smtp.example.invalid", "465", "sender@example.invalid", null, null, true)]
    [InlineData("smtp.example.invalid", "invalid", "sender@example.invalid", null, null, true)]
    [InlineData("smtp.example.invalid", "587", "sender@example.invalid", "fixture-user", null, true)]
    public async Task RefusesMissingOrInvalidSmtpWithoutFallingBackToPickup(string? host, string? port, string? from, string? username, string? password, bool allowPickup)
    {
        var directory = Path.Combine(Path.GetTempPath(), "hm-subscription-mail-test-" + Guid.NewGuid());
        var sender = new SubscriptionInvitationSender(new()
        {
            FrontendOrigin = "https://demo.example.invalid",
            SmtpHost = host,
            SmtpPort = port,
            SmtpFrom = from,
            SmtpUsername = username,
            SmtpPassword = password,
            AllowLocalPickup = allowPickup,
            PickupDirectory = directory
        });
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => sender.SendAsync(Recipient, "essencial", "monthly", Token, Expiration, null, default));
        Assert.DoesNotContain(Recipient, error.Message);
        Assert.DoesNotContain(Token, error.Message);
        Assert.False(Directory.Exists(directory));
    }

    [Theory]
    [InlineData("http://example.invalid")]
    [InlineData("https://example.invalid/path")]
    [InlineData("https://user@example.invalid")]
    [InlineData("https://example.invalid/?next=malicious")]
    public async Task RejectsUntrustedInvitationOrigin(string origin)
    {
        var sender = new SubscriptionInvitationSender(new() { FrontendOrigin = origin, AllowLocalPickup = true });
        await Assert.ThrowsAsync<InvalidOperationException>(() => sender.SendAsync(Recipient, "essencial", "monthly", Token, Expiration, null, default));
    }

    internal static string DecodePart(string message, string subtype)
    {
        var part = Assert.Single(Regex.Split(message, @"(?m)^--[^\r\n]+$"), section => section.Contains($"Content-Type: text/{subtype};"));
        var bodyIndex = part.IndexOf("\n\n", StringComparison.Ordinal);
        Assert.True(bodyIndex >= 0);
        return Encoding.UTF8.GetString(Convert.FromBase64String(part[(bodyIndex + 2)..]));
    }
}
