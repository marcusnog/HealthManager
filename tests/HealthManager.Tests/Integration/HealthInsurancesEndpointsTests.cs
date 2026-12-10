using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using HealthManager.Domain;
using Microsoft.EntityFrameworkCore;

namespace HealthManager.Tests.Integration;

public sealed class HealthInsurancesEndpointsTests
{
    [Fact]
    public async Task UpdatingPatient_KeepsInsuranceTextUntilTheLinkChanges()
    {
        await using var factory = new ApiTestFactory();
        using var client = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", "ChangeMe123!");
        var insurance = await ReadAsync(await client.PostAsJsonAsync("/health-insurances", new { name = "Convenio Novo" }));
        var patient = await ReadAsync(await client.PostAsJsonAsync("/patients", new { name = "Paciente Legado", healthInsurance = "SulAmerica" }));
        var url = "/patients/" + patient.GetProperty("id").GetString();
        var id = insurance.GetProperty("id").GetString();

        async Task<string?> UpdateAsync(string? healthInsuranceId)
            => (await ReadAsync(await client.PatchAsJsonAsync(url, new { name = "Paciente Legado", healthInsuranceId })))
                .GetProperty("healthInsurance").GetString();

        (await UpdateAsync(null)).Should().Be("SulAmerica");
        (await UpdateAsync(id)).Should().Be("Convenio Novo");
        (await UpdateAsync(id)).Should().Be("Convenio Novo");
        (await UpdateAsync(null)).Should().BeNull();
    }

    [Fact]
    public async Task LinkedInsuranceName_IsShownFilteredAndSorted()
    {
        await using var factory = new ApiTestFactory();
        using var client = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", "ChangeMe123!");
        var insurance = await ReadAsync(await client.PostAsJsonAsync("/health-insurances", new { name = "Zeta Saude" }));
        var created = await ReadAsync(await client.PostAsJsonAsync("/patients",
            new { name = "Paciente Vinculado", cpf = "93541134780", healthInsuranceId = insurance.GetProperty("id").GetString() }));
        created.GetProperty("healthInsurance").GetString().Should().Be("Zeta Saude");

        var filtered = await ReadAsync(await client.GetAsync("/patients?healthInsurance=zeta"));
        filtered.GetProperty("items").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("healthInsurance").GetString().Should().Be("Zeta Saude");
        var sorted = await ReadAsync(await client.GetAsync("/patients?sortBy=healthInsurance&sortDirection=desc"));
        sorted.GetProperty("items")[0].GetProperty("name").GetString().Should().Be("Paciente Vinculado");

        using var portal = factory.CreateClient();
        var session = await ReadAsync(await portal.PostAsJsonAsync("/portal/auth",
            new { cpf = "93541134780", accessToken = created.GetProperty("patientAccessToken").GetString() }));
        session.GetProperty("patient").GetProperty("healthInsurance").GetString().Should().Be("Zeta Saude");
        portal.DefaultRequestHeaders.Authorization = new("Bearer", session.GetProperty("accessToken").GetString());
        (await ReadAsync(await portal.GetAsync("/portal/me"))).GetProperty("healthInsurance").GetString().Should().Be("Zeta Saude");
    }

    [Fact]
    public async Task BlankText_ClearsLegacyInsurance_AndForeignLinksAreRejected()
    {
        await using var factory = new ApiTestFactory();
        using var client = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", "ChangeMe123!");
        await factory.SeedSecondClinicPatientAsync();
        var foreign = Guid.NewGuid();
        await factory.WithDbContextAsync(async db =>
        {
            db.HealthInsurances.Add(new HealthInsurance { Id = foreign, ClinicId = Guid.Parse("22222222-2222-2222-2222-222222222222"), Name = "Outra Clinica" });
            await db.SaveChangesAsync();
        });
        var insurance = await ReadAsync(await client.PostAsJsonAsync("/health-insurances", new { name = "Convenio Temporario" }));
        var id = insurance.GetProperty("id").GetString();
        var patient = await ReadAsync(await client.PostAsJsonAsync("/patients", new { name = "Paciente Legado", healthInsurance = "SulAmerica" }));
        var url = "/patients/" + patient.GetProperty("id").GetString();
        object Body(object? healthInsuranceId, string? healthInsurance = null) => new { name = "Paciente Legado", healthInsuranceId, healthInsurance };

        (await client.PostAsJsonAsync("/patients", new { name = "Invalido", healthInsuranceId = foreign })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PatchAsJsonAsync(url, Body(foreign))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadAsync(await client.PatchAsJsonAsync(url, Body(null, "")))).GetProperty("healthInsurance").GetString().Should().BeNull();

        (await client.PatchAsJsonAsync(url, Body(id))).EnsureSuccessStatusCode();
        (await client.DeleteAsync("/health-insurances/" + id)).EnsureSuccessStatusCode();
        (await ReadAsync(await client.PatchAsJsonAsync(url, Body(id)))).GetProperty("healthInsurance").GetString().Should().Be("Convenio Temporario");
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task Doctor_CanReadButNotWrite()
    {
        await using var factory = new ApiTestFactory();
        await factory.WithDbContextAsync(async db =>
        {
            var user = await db.Users.IgnoreQueryFilters().SingleAsync(x => x.Email == "henrique.lima@clinicaaurora.com");
            user.Role = UserRole.Doctor;
            await db.SaveChangesAsync();
        });
        using var client = await factory.CreateAuthenticatedClientAsync("henrique.lima@clinicaaurora.com", "ChangeMe123!");
        var url = $"/health-insurances/{Guid.NewGuid()}";
        var body = new { name = "Convenio Teste" };

        (await client.GetAsync("/health-insurances")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/health-insurances", body)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PutAsJsonAsync(url, body)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.DeleteAsync(url)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
