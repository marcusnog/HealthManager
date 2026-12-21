using System.Net;
using System.Net.Mail;
using System.Text;

namespace HealthManager.Infrastructure;

public sealed class TrialReminderOptions
{
    public bool EmailEnabled { get; set; }
    public string? SmtpHost { get; set; }
    public int SmtpPort { get; set; } = 587;
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string? From { get; set; }

    public bool Configured => EmailEnabled && !string.IsNullOrWhiteSpace(SmtpHost)
        && SmtpPort is > 0 and <= 65535 && !string.IsNullOrWhiteSpace(Username)
        && !string.IsNullOrWhiteSpace(Password) && MailAddress.TryCreate(From, out _);
}

public interface ITrialReminderMailer
{
    Task SendAsync(string recipient, DateTimeOffset end, int days, CancellationToken ct);
}

public sealed class TrialReminderMailer(TrialReminderOptions options) : ITrialReminderMailer
{
    public static (string Subject, string Body) Compose(DateTimeOffset end, int days)
    {
        var local = TimeZoneInfo.ConvertTime(end, TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo"));
        var when = days == 1 ? "nas próximas 24 horas" : $"em {days} dias";
        return ($"HealthManager | O período de teste termina {when}",
            $"""
            Olá,

            O período de teste da sua clínica termina em {local:dd/MM/yyyy} às {local:HH:mm} (horário de São Paulo).
            Após esse horário, a equipe perderá o acesso ao painel da clínica.

            Para solicitar uma prorrogação, entre em contato com a administração da plataforma antes do vencimento.
            O fim do teste não gera cobrança automática.

            Equipe HealthManager
            """);
    }

    public async Task SendAsync(string recipient, DateTimeOffset end, int days, CancellationToken ct)
    {
        if (!options.Configured) throw new InvalidOperationException("Envio de avisos desativado.");
        var message = Compose(end, days);
        using var mail = new MailMessage(new MailAddress(options.From!), new MailAddress(recipient))
        {
            Subject = message.Subject,
            Body = message.Body,
            BodyEncoding = Encoding.UTF8,
            SubjectEncoding = Encoding.UTF8
        };
        using var smtp = new SmtpClient(options.SmtpHost!, options.SmtpPort)
        {
            EnableSsl = true,
            UseDefaultCredentials = false,
            Credentials = new NetworkCredential(options.Username, options.Password)
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await smtp.SendMailAsync(mail, timeout.Token);
    }
}
