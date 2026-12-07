namespace HealthManager.Application;

public interface IEvolutionAtendimentoClient
{
    Guid? ClinicId { get; }

    Task<MetaMessageResponse> SendTextAsync(string phone, string text, CancellationToken cancellationToken);
}
