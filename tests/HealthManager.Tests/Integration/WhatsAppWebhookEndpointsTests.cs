using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using HealthManager.Application;
using HealthManager.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace HealthManager.Tests.Integration;

public sealed class WhatsAppWebhookEndpointsTests
{
    [Fact]
    public async Task Evolution_AcceptsOnlyBoundInstanceAndSendsReplyThroughEvolution()
    {
        var clinic = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var evolution = new TestEvolution(clinic);
        await using var factory = new ApiTestFactory();
        await using var configured = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EVOLUTION_ATENDIMENTO_CLINIC_ID"] = clinic.ToString(),
                ["EVOLUTION_ATENDIMENTO_INSTANCE"] = "demo",
                ["EVOLUTION_ATENDIMENTO_URL"] = "http://evolution.internal",
                ["EVOLUTION_ATENDIMENTO_API_KEY"] = "test-api-key",
                ["EVOLUTION_ATENDIMENTO_WEBHOOK_TOKEN"] = "test-webhook-token"
            }));
            builder.ConfigureServices(services => services.Replace(ServiceDescriptor.Singleton<IEvolutionAtendimentoClient>(evolution)));
        });
        using var webhook = configured.CreateClient();
        webhook.DefaultRequestHeaders.Add("X-Clinic-Id", Guid.NewGuid().ToString());
        var data = new
        {
            key = new { id = "received-123", fromMe = false, remoteJid = "1234@lid", remoteJidAlt = "558587049663@s.whatsapp.net" },
            message = new { conversation = "Olá" },
            messageTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };
        Task<HttpResponseMessage> PostAsync(string instance) => webhook.PostAsJsonAsync("/whatsapp/webhook/evolution", new { @event = "messages.upsert", instance, data });
        (await PostAsync("demo")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        webhook.DefaultRequestHeaders.Authorization = new("Bearer", "test-webhook-token");
        (await PostAsync("wrong-instance")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await PostAsync("demo")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PostAsync("demo")).StatusCode.Should().Be(HttpStatusCode.OK);

        using var staff = configured.CreateClient();
        var login = await staff.PostAsJsonAsync("/auth/login", new { email = "admin@clinicaaurora.com", password = "ChangeMe123!" });
        login.EnsureSuccessStatusCode();
        var session = await login.Content.ReadFromJsonAsync<JsonElement>();
        staff.DefaultRequestHeaders.Authorization = new("Bearer", session.GetProperty("accessToken").GetString());
        const string conversation = "/whatsapp/conversations/5585987049663/messages";
        var history = await staff.GetFromJsonAsync<JsonElement>(conversation);
        history.GetArrayLength().Should().Be(1);
        history[0].GetProperty("message").GetString().Should().Be("Olá");
        var reply = await staff.PostAsJsonAsync(conversation, new { message = "Como posso ajudar?", clientRequestId = Guid.NewGuid() });
        reply.StatusCode.Should().Be(HttpStatusCode.OK);
        evolution.Reply.Should().Be(("5585987049663", "Como posso ajudar?"));
    }

    private sealed class TestEvolution(Guid clinicId) : IEvolutionAtendimentoClient
    {
        public Guid? ClinicId => clinicId;
        public (string Phone, string Text)? Reply { get; private set; }

        public Task<MetaMessageResponse> SendTextAsync(string phone, string text, CancellationToken cancellationToken)
        {
            Reply = (phone, text);
            return Task.FromResult(new MetaMessageResponse { Success = true, MessageId = "reply-123" });
        }
    }

    [Fact]
    public async Task History_PreservesLegacyArray_AndReturnsPagesForNewClient()
    {
        await using var factory = new ApiTestFactory();
        using var client = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", "ChangeMe123!");
        await factory.WithDbContextAsync(async db => {
            for (var i = 0; i < 55; i++) db.WhatsAppMessages.Add(new WhatsAppMessage {
                ClinicId = Guid.Parse("11111111-1111-1111-1111-111111111111"), Phone = "5511999998888", Message = i.ToString()
            });
            db.WhatsAppMessages.Add(new WhatsAppMessage { ClinicId = Guid.NewGuid(), Phone = "5511999998888", Message = "foreign" });
            await db.SaveChangesAsync();
        });
        var legacy = await client.GetFromJsonAsync<JsonElement>("/whatsapp/conversations/5511999998888/messages");
        legacy.ValueKind.Should().Be(JsonValueKind.Array);
        legacy.GetArrayLength().Should().Be(50);
        var paged = await client.GetFromJsonAsync<JsonElement>("/whatsapp/conversations/5511999998888/messages?page=1&pageSize=50");
        paged.GetProperty("total").GetInt32().Should().Be(55);
        legacy.EnumerateArray().Select(x => x.GetProperty("id").GetGuid()).Should()
            .Equal(paged.GetProperty("items").EnumerateArray().Reverse().Select(x => x.GetProperty("id").GetGuid()));
    }

    [Fact]
    public async Task MissingAppSecret_FailsClosed()
    {
        await using var factory = new ApiTestFactory(whatsAppSecret: "");
        using var client = factory.CreateClient();
        using var request = Signed("{}");
        (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("sha256=invalid")]
    [InlineData("sha256=0000000000000000000000000000000000000000000000000000000000000000")]
    public async Task UnsignedOrTamperedWebhook_DoesNotPersist(string? signature)
    {
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/whatsapp/webhook") { Content = JsonContent.Create(new { clinicId = Guid.NewGuid(), message = "CONFIRM" }) };
        if (signature != null) request.Headers.Add("X-Hub-Signature-256", signature);
        (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        await factory.WithDbContextAsync(async db => (await db.WhatsAppMessages.IgnoreQueryFilters().CountAsync()).Should().Be(0));
    }

    [Fact]
    public async Task SignedWebhook_PersistsOnce_WithoutChangingAppointment()
    {
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();
        var clinic = Guid.Parse("11111111-1111-1111-1111-111111111111");
        await factory.WithDbContextAsync(async db => {
            db.ClinicWhatsAppConfigs.Add(new ClinicWhatsAppConfig { ClinicId = clinic, PhoneNumberOfId = "number", IsEnabled = true });
            await db.SaveChangesAsync();
        });
        var body = JsonSerializer.Serialize(WhatsAppWebhookServiceTests.Payload("number"));
        client.DefaultRequestHeaders.Add("X-Clinic-Id", Guid.NewGuid().ToString());
        for (var i = 0; i < 2; i++)
        {
            using var request = Signed(body);
            (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        await factory.WithDbContextAsync(async db => {
            var message = await db.WhatsAppMessages.IgnoreQueryFilters().SingleAsync();
            message.ClinicId.Should().Be(clinic);
            var appointment = await db.Appointments.IgnoreQueryFilters().SingleAsync(x => x.Id == Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee"));
            appointment.ConfirmationStatus.Should().Be(ConfirmationStatus.Pending);
        });
    }

    [Fact]
    public async Task SignedLegacyBody_IsRejected()
    {
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();
        using var request = Signed("{\"clinicId\":\"11111111-1111-1111-1111-111111111111\",\"message\":\"CONFIRM\"}");
        (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Challenge_RequiresModeAndReturnsPlainText()
    {
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();
        var response = await client.GetAsync("/whatsapp/webhook?hub.mode=subscribe&hub.verify_token=test-meta-verify-token&hub.challenge=12345");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/plain");
        (await response.Content.ReadAsStringAsync()).Should().Be("12345");
        (await client.GetAsync("/whatsapp/webhook?hub.verify_token=test-meta-verify-token&hub.challenge=12345")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private static HttpRequestMessage Signed(string body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/whatsapp/webhook") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        var digest = HMACSHA256.HashData(Encoding.UTF8.GetBytes("test-meta-app-secret"), Encoding.UTF8.GetBytes(body));
        request.Headers.Add("X-Hub-Signature-256", "sha256=" + Convert.ToHexString(digest).ToLowerInvariant());
        return request;
    }
}
