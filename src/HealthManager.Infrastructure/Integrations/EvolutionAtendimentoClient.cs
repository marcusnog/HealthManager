using System.Net.Http.Json;
using System.Text.Json;
using HealthManager.Application;
using Microsoft.Extensions.Configuration;

namespace HealthManager.Infrastructure.Integrations;

public sealed class EvolutionAtendimentoClient(HttpClient httpClient, IConfiguration configuration) : IEvolutionAtendimentoClient
{
    public Guid? ClinicId => GetClinicId(configuration);

    public static Guid? GetClinicId(IConfiguration configuration) =>
        Guid.TryParse(configuration["EVOLUTION_ATENDIMENTO_CLINIC_ID"], out var clinicId) && clinicId != Guid.Empty
        && Uri.TryCreate(configuration["EVOLUTION_ATENDIMENTO_URL"], UriKind.Absolute, out var url)
        && url.Scheme is "http" or "https"
        && !string.IsNullOrWhiteSpace(configuration["EVOLUTION_ATENDIMENTO_INSTANCE"])
        && !string.IsNullOrWhiteSpace(configuration["EVOLUTION_ATENDIMENTO_API_KEY"])
        && !string.IsNullOrWhiteSpace(configuration["EVOLUTION_ATENDIMENTO_WEBHOOK_TOKEN"])
            ? clinicId : null;

    public async Task<MetaMessageResponse> SendTextAsync(string phone, string text, CancellationToken cancellationToken)
    {
        var url = configuration["EVOLUTION_ATENDIMENTO_URL"]!.TrimEnd('/');
        var instance = Uri.EscapeDataString(configuration["EVOLUTION_ATENDIMENTO_INSTANCE"]!);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{url}/message/sendText/{instance}")
        {
            Content = JsonContent.Create(new { number = phone, text })
        };
        request.Headers.Add("apikey", configuration["EVOLUTION_ATENDIMENTO_API_KEY"]);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            return new MetaMessageResponse { DeliveryUncertain = (int)response.StatusCode >= 500 || (int)response.StatusCode == 408 };

        try
        {
            using var json = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken);
            if (json?.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("key", out var key)
                && key.ValueKind == JsonValueKind.Object && key.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(id.GetString()))
                return new MetaMessageResponse { Success = true, MessageId = id.GetString() };
        }
        catch (JsonException)
        {
            return new MetaMessageResponse { DeliveryUncertain = true };
        }
        return new MetaMessageResponse { DeliveryUncertain = true };
    }
}
