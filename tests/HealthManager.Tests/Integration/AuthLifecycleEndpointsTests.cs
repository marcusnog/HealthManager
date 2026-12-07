using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace HealthManager.Tests.Integration;

public sealed class AuthLifecycleEndpointsTests
{
    [Fact]
    public async Task Refresh_ShouldIssueNewTokens_AndLogoutShouldRevokeThem()
    {
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();
        var session = await factory.LoginWithSessionAsync("admin@clinicaaurora.com", "ChangeMe123!");

        var refreshResponse = await client.PostAsJsonAsync("/auth/refresh", new
        {
            refreshToken = session.RefreshToken
        });

        refreshResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var refreshBody = await refreshResponse.Content.ReadAsStringAsync();
        using var refreshDocument = JsonDocument.Parse(refreshBody);
        var newAccessToken = refreshDocument.RootElement.GetProperty("accessToken").GetString();
        var newRefreshToken = refreshDocument.RootElement.GetProperty("refreshToken").GetString();

        newAccessToken.Should().NotBeNullOrWhiteSpace();
        newRefreshToken.Should().NotBeNullOrWhiteSpace();
        newRefreshToken.Should().NotBe(session.RefreshToken);

        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", newAccessToken);

        var logoutResponse = await client.PostAsJsonAsync("/auth/logout", new
        {
            refreshToken = newRefreshToken
        });

        logoutResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var reuseResponse = await client.PostAsJsonAsync("/auth/refresh", new { refreshToken = newRefreshToken });
        reuseResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        await factory.WithDbContextAsync(async dbContext =>
        {
            var revokedCount = await dbContext.RefreshTokens.IgnoreQueryFilters()
                .CountAsync(x => x.RevokedAt != null);

            revokedCount.Should().BeGreaterThanOrEqualTo(2);
        });
    }

    [Fact]
    public async Task Refresh_ShouldRotateAnExistingBcryptToken()
    {
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();
        var legacyToken = Convert.ToBase64String(Guid.NewGuid().ToByteArray()) +
                          Convert.ToBase64String(Guid.NewGuid().ToByteArray());
        await factory.WithDbContextAsync(async dbContext =>
        {
            dbContext.RefreshTokens.Add(new HealthManager.Domain.RefreshToken
            {
                ClinicId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
                UserId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
                TokenHash = BCrypt.Net.BCrypt.HashPassword(legacyToken),
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(1)
            });
            await dbContext.SaveChangesAsync();
        });

        var response = await client.PostAsJsonAsync("/auth/refresh", new { refreshToken = legacyToken });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("refreshToken").GetString().Should().StartWith("v2.");

        await factory.WithDbContextAsync(async dbContext =>
        {
            var tokens = await dbContext.RefreshTokens.IgnoreQueryFilters().ToListAsync();
            tokens.Should().ContainSingle(x => x.RevokedAt != null && x.LookupHash == null);
            tokens.Should().ContainSingle(x => x.RevokedAt == null && x.LookupHash != null);
        });
    }
}

