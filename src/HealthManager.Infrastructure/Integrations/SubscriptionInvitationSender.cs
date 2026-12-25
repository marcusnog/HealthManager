using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Net.Mime;
using System.Text;
using HealthManager.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HealthManager.Infrastructure.Integrations;

public static class SubscriptionInvitationRegistration
{
    public static IServiceCollection AddSubscriptionInvitationSender(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        services.AddSingleton(SubscriptionInvitationOptions.FromConfiguration(configuration, environment.EnvironmentName));
        services.AddSingleton<ISubscriptionInvitationSender, SubscriptionInvitationSender>();
        return services;
    }
}

public sealed class SubscriptionInvitationOptions
{
    public string? FrontendOrigin { get; init; }
    public string? SmtpHost { get; init; }
    public string? SmtpPort { get; init; }
    public string? SmtpFrom { get; init; }
    public string? SmtpUsername { get; init; }
    public string? SmtpPassword { get; init; }
    public bool AllowLocalPickup { get; init; }
    public bool SenderOnly { get; init; }

    public bool StagingReady => SenderOnly && SmtpReady;
    /// <summary>Complete external SMTP with STARTTLS and no local mailbox.</summary>
    public bool SmtpReady => !AllowLocalPickup && !InvalidSmtpVariables().Any();

    public IEnumerable<string> InvalidSmtpVariables()
    {
        if (!MailAddress.TryCreate(SmtpFrom, out var address) || address.Address != SmtpFrom) yield return "SUBSCRIPTION_SMTP_FROM";
        if (string.IsNullOrWhiteSpace(SmtpHost)) yield return "SUBSCRIPTION_SMTP_HOST";
        if (string.IsNullOrWhiteSpace(SmtpUsername)) yield return "SUBSCRIPTION_SMTP_USERNAME";
        if (string.IsNullOrWhiteSpace(SmtpPassword)) yield return "SUBSCRIPTION_SMTP_PASSWORD";
        if (!int.TryParse(SmtpPort ?? "587", NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is <= 0 or > 65535 or 465)
            yield return "SUBSCRIPTION_SMTP_PORT";
    }
    public string PickupDirectory { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HealthManager", "stripe-mailbox");

    public bool SmtpRequested => SmtpHost is not null || SmtpPort is not null || SmtpFrom is not null || SmtpUsername is not null || SmtpPassword is not null;

    private static bool LocalOnly(IConfiguration configuration) =>
        bool.TryParse(configuration["SUBSCRIPTION_LOCAL_MAILBOX_ONLY"], out var enabled) && enabled;

    public static SubscriptionInvitationOptions FromConfiguration(IConfiguration configuration, string environment) => new()
    {
        FrontendOrigin = configuration["STRIPE_SUBSCRIPTIONS_FRONTEND_ORIGIN"],
        SmtpHost = LocalOnly(configuration) ? null : configuration["SUBSCRIPTION_SMTP_HOST"],
        SmtpPort = LocalOnly(configuration) ? null : configuration["SUBSCRIPTION_SMTP_PORT"],
        SmtpFrom = LocalOnly(configuration) ? null : configuration["SUBSCRIPTION_SMTP_FROM"],
        SmtpUsername = LocalOnly(configuration) ? null : configuration["SUBSCRIPTION_SMTP_USERNAME"],
        SmtpPassword = LocalOnly(configuration) ? null : configuration["SUBSCRIPTION_SMTP_PASSWORD"],
        SenderOnly = environment.Equals(Environments.Staging, StringComparison.OrdinalIgnoreCase),
        AllowLocalPickup = environment.Equals(Environments.Development, StringComparison.OrdinalIgnoreCase) || environment.Equals("Testing", StringComparison.OrdinalIgnoreCase)
    };
}

public sealed class SubscriptionInvitationSender(SubscriptionInvitationOptions options) : ISubscriptionInvitationSender
{
    public bool AllowsRecipient(string email) => !options.SenderOnly ||
        options.StagingReady && string.Equals(email, options.SmtpFrom, StringComparison.OrdinalIgnoreCase);

    public async Task SendAsync(string recipient, string plan, string cycle, string token, DateTimeOffset expiresAt, InvitationTrial? trial, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!AllowsRecipient(recipient)) throw new InvalidOperationException("Destinatário de homologação não autorizado.");
        if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("Token do convite de cadastro inválido.");
        var registrationLink = CreateRegistrationLink();
        var link = $"{registrationLink}#token={Uri.EscapeDataString(token)}";
        var planName = plan switch
        {
            "essencial" => "Essencial",
            "profissional" => "Profissional",
            "clinica" => "Clínica",
            _ => throw new InvalidOperationException("Plano de assinatura inválido.")
        };
        var periodicity = cycle switch
        {
            "monthly" => "Mensal",
            "annual" => "Anual",
            _ => throw new InvalidOperationException("Periodicidade de assinatura inválida.")
        };
        var expiration = BrasiliaTime(expiresAt);
        var subject = trial is null ? "Sua assinatura HealthManager foi confirmada" : "Seu teste do HealthManager começou: conclua o cadastro";
        var heading = trial is null ? "Sua assinatura foi confirmada!" : "Seu teste gratuito começou!";
        var terms = trial is null ? null : trial.Cancels
            ? $"Seu teste vai até {trial.EndsAt.ToOffset(TimeSpan.FromHours(-3)).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)} e nada será cobrado."
            : $"Seu teste gratuito vai até {BrasiliaTime(trial.EndsAt)}. Nessa data, {SubscriptionCatalog.Money(trial.AmountCents)} será cobrado no cartão cadastrado, " +
              "mesmo que o cadastro da clínica não esteja concluído. Para cancelar, conclua o cadastro e abra Minha assinatura, ou use o link do e-mail enviado pela Stripe.";

        try
        {
            using var smtp = CreateClient(out var sender);
            using var message = new MailMessage
            {
                From = sender,
                Subject = subject,
                SubjectEncoding = Encoding.UTF8,
                BodyEncoding = Encoding.UTF8,
                HeadersEncoding = Encoding.UTF8
            };
            message.To.Add(new MailAddress(recipient));
            var plain = AlternateView.CreateAlternateViewFromString(PlainText(heading, terms, planName, periodicity, expiration, link, registrationLink), Encoding.UTF8, MediaTypeNames.Text.Plain);
            plain.TransferEncoding = TransferEncoding.Base64;
            message.AlternateViews.Add(plain);
            var html = AlternateView.CreateAlternateViewFromString(Html(heading, terms, planName, periodicity, expiration, link, registrationLink), Encoding.UTF8, MediaTypeNames.Text.Html);
            html.TransferEncoding = TransferEncoding.Base64;
            message.AlternateViews.Add(html);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await smtp.SendMailAsync(message, timeout.Token);
        }
        catch (Exception ex) when (ex is SmtpException or IOException or UnauthorizedAccessException or ArgumentException or FormatException or InvalidOperationException ||
                                   ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            // SMTP and filesystem exceptions may contain the recipient or message content.
            throw new HttpRequestException("Não foi possível entregar o convite de cadastro da assinatura.");
        }
    }

    private static string BrasiliaTime(DateTimeOffset value) =>
        value.ToOffset(TimeSpan.FromHours(-3)).ToString("dd/MM/yyyy 'às' HH:mm", CultureInfo.InvariantCulture) + " (horário de Brasília)";

    private string CreateRegistrationLink()
    {
        if (!Uri.TryCreate(options.FrontendOrigin, UriKind.Absolute, out var origin) ||
            (origin.Scheme != Uri.UriSchemeHttps && !(origin.Scheme == Uri.UriSchemeHttp && origin.IsLoopback)) ||
            origin.UserInfo.Length != 0 || origin.PathAndQuery != "/" || origin.Fragment.Length != 0)
            throw new InvalidOperationException("Origem do convite de cadastro inválida.");
        return $"{origin.GetLeftPart(UriPartial.Authority)}/institucional/cadastro";
    }

    private SmtpClient CreateClient(out MailAddress sender)
    {
        if (options.SmtpRequested)
        {
            if (string.IsNullOrWhiteSpace(options.SmtpHost) || !MailAddress.TryCreate(options.SmtpFrom, out sender!) ||
                !int.TryParse(options.SmtpPort ?? "587", NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535 or 465 ||
                string.IsNullOrWhiteSpace(options.SmtpUsername) != string.IsNullOrWhiteSpace(options.SmtpPassword) ||
                options.SmtpUsername is not null && string.IsNullOrWhiteSpace(options.SmtpUsername) ||
                options.SmtpPassword is not null && string.IsNullOrWhiteSpace(options.SmtpPassword))
                throw new InvalidOperationException("Configuração SMTP do convite incompleta.");

            var smtp = new SmtpClient(options.SmtpHost, port)
            {
                DeliveryMethod = SmtpDeliveryMethod.Network,
                EnableSsl = true, // STARTTLS; SmtpClient fails if the server does not advertise it.
                UseDefaultCredentials = false
            };
            if (options.SmtpUsername is not null) smtp.Credentials = new NetworkCredential(options.SmtpUsername, options.SmtpPassword);
            sender = new MailAddress(sender.Address, "HealthManager", Encoding.UTF8);
            return smtp;
        }

        if (!options.AllowLocalPickup || !Path.IsPathFullyQualified(options.PickupDirectory))
            throw new InvalidOperationException("Transporte de convites indisponível.");

        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(options.PickupDirectory);
        else
        {
            const UnixFileMode privateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(options.PickupDirectory, privateDirectory);
            File.SetUnixFileMode(options.PickupDirectory, privateDirectory);
        }
        sender = new MailAddress("convites@healthmanager.invalid", "HealthManager", Encoding.UTF8);
        return new SmtpClient
        {
            DeliveryMethod = SmtpDeliveryMethod.SpecifiedPickupDirectory,
            PickupDirectoryLocation = options.PickupDirectory,
            EnableSsl = false,
            UseDefaultCredentials = false
        };
    }

    private static string PlainText(string heading, string? terms, string plan, string cycle, string expiration, string link, string registrationLink) => $"""
        HealthManager

        {heading}
        {(terms is null ? "" : "\n" + terms + "\n")}
        Conclua o cadastro da sua clínica para começar a usar o HealthManager.

        Plano {plan} · {cycle}
        Convite válido até: {expiration}

        Concluir cadastro da clínica
        {link}

        Este link é pessoal e pode ser utilizado uma única vez. Se expirar, solicite um novo convite em:
        {registrationLink}
        """;

    private static string Html(string heading, string? terms, string plan, string cycle, string expiration, string link, string registrationLink)
    {
        var trialTerms = terms is null ? "" : $"""<p style="margin:0 0 16px;color:#404054;font-size:16px"><strong>{WebUtility.HtmlEncode(terms)}</strong></p>""";
        var encodedLink = WebUtility.HtmlEncode(link);
        var encodedRegistrationLink = WebUtility.HtmlEncode(registrationLink);
        return $"""
            <!doctype html>
            <html lang="pt-BR">
              <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>Convite HealthManager</title></head>
              <body style="margin:0;padding:24px 12px;background:#f5f4ff;color:#24233d;font-family:Arial,Helvetica,sans-serif;line-height:1.6">
                <table role="presentation" cellpadding="0" cellspacing="0" border="0" width="100%" style="max-width:600px;margin:0 auto;background:#ffffff;border:1px solid #e3e1f3;border-radius:16px">
                  <tr><td style="padding:28px 32px;border-bottom:1px solid #e3e1f3;color:#5145de;font-size:22px;font-weight:bold">HealthManager</td></tr>
                  <tr><td style="padding:30px 32px 34px">
                    <h1 style="margin:0 0 16px;color:#24233d;font-size:27px;line-height:1.25">{heading}</h1>
                    {trialTerms}
                    <p style="margin:0 0 24px;color:#404054;font-size:16px">Conclua o cadastro da sua clínica para começar a usar o HealthManager.</p>
                    <table role="presentation" cellpadding="0" cellspacing="0" width="100%" style="background:#f1efff;border-radius:10px">
                      <tr><td style="padding:16px 20px;color:#39315f;font-size:15px"><strong>Plano {plan} · {cycle}</strong><br>Convite válido até {expiration}</td></tr>
                    </table>
                    <p style="margin:26px 0 22px"><a href="{encodedLink}" style="display:inline-block;padding:14px 26px;border-radius:8px;background:#5145de;color:#ffffff;font-weight:bold;text-decoration:none;font-size:16px">Concluir cadastro da clínica</a></p>
                    <p style="margin:0 0 6px;font-size:14px;color:#404054">Se o botão não funcionar, copie e cole o endereço abaixo no navegador.</p>
                    <p style="margin:0 0 24px;overflow-wrap:anywhere;word-break:break-all;font-size:13px"><a href="{encodedLink}" style="color:#4233c7;text-decoration:underline">{encodedLink}</a></p>
                    <p style="margin:0;font-size:14px;color:#515165">Este link é pessoal e pode ser utilizado uma única vez. Se expirar, <a href="{encodedRegistrationLink}" style="color:#4233c7;text-decoration:underline">solicite um novo convite</a>.</p>
                  </td></tr>
                </table>
              </body>
            </html>
            """;
    }
}
