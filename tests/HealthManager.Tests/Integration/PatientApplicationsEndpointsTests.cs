using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using HealthManager.Domain;
using Microsoft.EntityFrameworkCore;

namespace HealthManager.Tests.Integration;

public sealed class PatientApplicationsEndpointsTests
{
    private static readonly Guid PatientId = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task InjectableSaleGrantsUnitsOnceAndCanBePaidLater(int quantity)
    {
        await using var factory = new ApiTestFactory();
        await factory.WithDbContextAsync(async db =>
        {
            var admin = await db.Users.SingleAsync(x => x.Email == "admin@clinicaaurora.com");
            db.Users.Add(new User
            {
                ClinicId = admin.ClinicId,
                Name = "Secretaria Aurora",
                Email = "secretaria@clinicaaurora.com",
                PasswordHash = admin.PasswordHash,
                Role = UserRole.Secretary,
                ScreenAccessJson = """["produtos-pacotes","financeiro"]"""
            });
            await db.SaveChangesAsync();
        });
        using var secretary = await factory.CreateAuthenticatedClientAsync("secretaria@clinicaaurora.com", "ChangeMe123!");
        using var doctor = await factory.CreateAuthenticatedClientAsync("henrique.lima@clinicaaurora.com", "ChangeMe123!");

        var createdProduct = await secretary.PostAsJsonAsync("/products", new { name = "Vitamina C", price = 120m, applicationCount = 3 });
        createdProduct.StatusCode.Should().Be(HttpStatusCode.Created);
        var product = (await createdProduct.Content.ReadFromJsonAsync<ProductDto>())!;
        var path = $"/patients/{PatientId}/applications/injectable-sales";
        var request = new HealthManager.Application.SellInjectableRequest(product.Id, new DateOnly(2027, 8, 20), Guid.NewGuid(), product.Price, product.ApplicationCount, quantity);
        (await secretary.PostAsJsonAsync(path, request with { Quantity = 0 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await secretary.PostAsJsonAsync(path, request with { Quantity = int.MaxValue })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await doctor.PostAsJsonAsync(path, request)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await secretary.PostAsJsonAsync(path, request with { ExpectedPrice = 100m })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await secretary.PostAsJsonAsync(path, request with { ExpectedApplicationCount = 2 })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var attempts = await Task.WhenAll(secretary.PostAsJsonAsync(path, request), secretary.PostAsJsonAsync(path, request));
        attempts.Should().OnlyContain(x => x.StatusCode == HttpStatusCode.Created);
        var id = (await attempts[0].Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        (await attempts[1].Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid().Should().Be(id);
        (await secretary.PostAsJsonAsync(path, request with { Quantity = quantity + 1 })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await secretary.PostAsJsonAsync(path, request with { DueDate = new DateOnly(2027, 8, 21) }))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);

        await factory.WithDbContextAsync(async db =>
        {
            var receivable = await db.Receivables.SingleAsync(x => x.Id == id);
            receivable.PatientId.Should().Be(PatientId);
            receivable.AppointmentId.Should().BeNull();
            receivable.OriginalAmount.Should().Be(120m * quantity);
            receivable.ReceivedAmount.Should().Be(0);
            receivable.Status.Should().Be(ReceivableStatus.Pending);
            receivable.DueDate.Should().Be(DateTimeOffset.Parse("2027-08-20T03:00:00Z"));
            (await db.Payments.CountAsync(x => x.ReceivableId == id)).Should().Be(0);
            var balance = await db.PatientProductBalances.SingleAsync(x => x.PatientId == PatientId && x.ProductId == product.Id);
            balance.PurchasedUnits.Should().Be(3 * quantity);
            balance.Source.Should().Be(ApplicationBalanceSource.Individual);
            var report = await db.ReportSourceRecords.IgnoreQueryFilters().SingleAsync(x => x.Id == id && x.Source == "vendas");
            using var fields = JsonDocument.Parse(report.ValuesJson);
            fields.RootElement.GetProperty("tipo").GetString().Should().Be("Injetavel");
            fields.RootElement.GetProperty("unidades").GetString().Should().Be((3 * quantity).ToString());
            fields.RootElement.GetProperty("receita").GetString().Should().Be((120 * quantity).ToString());
            var item = await db.Products.SingleAsync(x => x.Id == product.Id);
            item.Price = 135m;
            item.ApplicationCount = 4;
            await db.SaveChangesAsync();
        });

        (await secretary.PostAsJsonAsync("/financial/payments", new { receivableId = id, amount = 40m, paymentMethod = "Pix" }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        var replay = await secretary.PostAsJsonAsync(path, request);
        replay.StatusCode.Should().Be(HttpStatusCode.Created);
        (await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("receivedAmount").GetDecimal().Should().Be(40m);
        (await secretary.PostAsJsonAsync("/financial/payments", new { receivableId = id, amount = 120m * quantity - 40m, paymentMethod = "Pix" }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        await factory.WithDbContextAsync(async db =>
        {
            var receivable = await db.Receivables.SingleAsync(x => x.Id == id);
            receivable.Status.Should().Be(ReceivableStatus.Paid);
            receivable.ReceivedAmount.Should().Be(120m * quantity);
        });
    }

    [Fact]
    public async Task InjectableSaleRejectsOtherClinicAndInactiveCatalog()
    {
        await using var factory = new ApiTestFactory();
        await factory.SeedSecondClinicPatientAsync();
        using var admin = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", "ChangeMe123!");
        var otherClinic = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var otherPatient = Guid.Parse("99999999-9999-9999-9999-999999999999");
        var localProduct = new Product
        {
            ClinicId = Guid.Parse("11111111-1111-1111-1111-111111111111"), Name = "Produto local", Price = 50m
        };
        var otherProduct = new Product { ClinicId = otherClinic, Name = "Produto externo", Price = 75m };
        var inactive = new Product { ClinicId = localProduct.ClinicId, Name = "Produto inativo", Price = 90m, IsActive = false };
        await factory.WithDbContextAsync(async db =>
        {
            db.Products.AddRange(localProduct, otherProduct, inactive);
            await db.SaveChangesAsync();
        });

        async Task<HttpStatusCode> Sell(Guid patientId, Guid productId)
        {
            var response = await admin.PostAsJsonAsync($"/patients/{patientId}/applications/injectable-sales",
                new { productId, dueDate = "2027-08-20", saleId = Guid.NewGuid(), expectedPrice = 50m, expectedApplicationCount = 1 });
            return response.StatusCode;
        }

        (await Sell(otherPatient, localProduct.Id)).Should().Be(HttpStatusCode.NotFound);
        (await Sell(PatientId, otherProduct.Id)).Should().Be(HttpStatusCode.NotFound);
        (await Sell(PatientId, inactive.Id)).Should().Be(HttpStatusCode.NotFound);
        await factory.WithDbContextAsync(async db =>
        {
            (await db.PatientProductBalances.IgnoreQueryFilters().CountAsync()).Should().Be(0);
            (await db.ReportSourceRecords.IgnoreQueryFilters().CountAsync(x => x.Source == "vendas")).Should().Be(0);
            (await db.Receivables.IgnoreQueryFilters().CountAsync(x => x.AppointmentId == null)).Should().Be(0);
        });
    }

    [Fact]
    public async Task SaleGrantAndApplicationFlow_ShouldTrackPackageAndIndividualBalances()
    {
        await using var factory = new ApiTestFactory();
        using var admin = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", "ChangeMe123!");
        using var doctor = await factory.CreateAuthenticatedClientAsync("henrique.lima@clinicaaurora.com", "ChangeMe123!");

        var productResponse = await admin.PostAsJsonAsync("/products", new { name = "Vitamina D", price = 90m, applicationCount = 1 });
        productResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var product = await productResponse.Content.ReadFromJsonAsync<ProductDto>();
        var productId = product!.Id;

        var packageResponse = await admin.PostAsJsonAsync("/packages", new
        {
            name = "Plano Vitamina D",
            price = 320m,
            items = new[] { new { productId, applicationCount = 4 } }
        });
        var package = await packageResponse.Content.ReadFromJsonAsync<PackageDto>();

        var grant = await admin.PostAsJsonAsync($"/patients/{PatientId}/applications/balance", new { source = "package", packageId = package!.Id });
        grant.StatusCode.Should().Be(HttpStatusCode.Created);
        var balances = await grant.Content.ReadFromJsonAsync<List<BalanceDto>>();
        balances!.Should().ContainSingle(x => x.ProductId == productId && x.Source == "Package" && x.PurchasedUnits == 4 && x.RemainingUnits == 4);

        var apply = await doctor.PostAsJsonAsync($"/patients/{PatientId}/applications", new { productId, quantity = 1 });
        apply.StatusCode.Should().Be(HttpStatusCode.Created);
        await apply.Content.ReadFromJsonAsync<ApplicationDto>();

        (await admin.GetFromJsonAsync<List<BalanceDto>>($"/patients/{PatientId}/applications/balance"))!
            .Single(x => x.Source == "Package").RemainingUnits.Should().Be(3);

        var insufficient = await doctor.PostAsJsonAsync($"/patients/{PatientId}/applications", new { productId, quantity = 5 });
        insufficient.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var productSale = await admin.PostAsJsonAsync($"/patients/{PatientId}/applications/balance", new { source = "individual", productId });
        var balancesAfterSale = await productSale.Content.ReadFromJsonAsync<List<BalanceDto>>();
        var individualLine = balancesAfterSale!.Single(x => x.Source == "Individual");
        individualLine.PurchasedUnits.Should().Be(1);

        var targeted = await doctor.PostAsJsonAsync($"/patients/{PatientId}/applications", new { productId, quantity = 1, balanceId = individualLine.Id });
        targeted.StatusCode.Should().Be(HttpStatusCode.Created);

        (await admin.GetFromJsonAsync<List<BalanceDto>>($"/patients/{PatientId}/applications/balance"))!
            .Single(x => x.Source == "Individual").RemainingUnits.Should().Be(0);

        var sessions = await doctor.GetFromJsonAsync<List<ApplicationDto>>($"/patients/{PatientId}/applications");
        sessions!.Count.Should().Be(2);

        var denied = await doctor.PostAsJsonAsync($"/patients/{PatientId}/applications/balance", new { source = "individual", productId });
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ConcurrentApplications_ShouldNeverExceedGrantedBalance()
    {
        await using var factory = new ApiTestFactory();
        using var admin = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", "ChangeMe123!");
        using var doctor = await factory.CreateAuthenticatedClientAsync("henrique.lima@clinicaaurora.com", "ChangeMe123!");

        var productResponse = await admin.PostAsJsonAsync("/products", new { name = "Soro facial", price = 120m, applicationCount = 1 });
        productResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var product = (await productResponse.Content.ReadFromJsonAsync<ProductDto>())!;

        var sale = await admin.PostAsJsonAsync($"/patients/{PatientId}/applications/balance", new { source = "individual", productId = product.Id });
        sale.StatusCode.Should().Be(HttpStatusCode.Created);

        var attempts = Enumerable.Range(0, 5)
            .Select(_ => doctor.PostAsJsonAsync($"/patients/{PatientId}/applications", new { productId = product.Id, quantity = 1 }))
            .ToList();
        var statuses = await Task.WhenAll(attempts.Select(async a => (await a).StatusCode));

        statuses.Count(x => x == HttpStatusCode.Created).Should().Be(1);
        statuses.Count(x => x == HttpStatusCode.BadRequest).Should().Be(4);

        var balances = await admin.GetFromJsonAsync<List<BalanceDto>>($"/patients/{PatientId}/applications/balance");
        balances!.Single(x => x.Source == "Individual").RemainingUnits.Should().Be(0);

        var applications = await doctor.GetFromJsonAsync<List<ApplicationDto>>($"/patients/{PatientId}/applications");
        applications!.Count(x => x.ProductId == product.Id).Should().Be(1);
    }

    [Fact]
    public async Task SecretaryCannotRegisterApplication()
    {
        await using var factory = new ApiTestFactory();

        await factory.WithDbContextAsync(async dbContext =>
        {
            var doctor = await dbContext.Users.SingleAsync(x => x.Email == "henrique.lima@clinicaaurora.com");
            dbContext.Users.Add(new User
            {
                ClinicId = doctor.ClinicId,
                Name = "Secretaria Aurora",
                Email = "secretaria@clinicaaurora.com",
                PasswordHash = doctor.PasswordHash,
                Role = UserRole.Secretary
            });
            await dbContext.SaveChangesAsync();
        });

        using var admin = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", "ChangeMe123!");
        using var secretary = await factory.CreateAuthenticatedClientAsync("secretaria@clinicaaurora.com", "ChangeMe123!");

        var productResponse = await admin.PostAsJsonAsync("/products", new { name = "Alinhador", price = 80m, applicationCount = 1 });
        var product = (await productResponse.Content.ReadFromJsonAsync<ProductDto>())!;
        await admin.PostAsJsonAsync($"/patients/{PatientId}/applications/balance", new { source = "individual", productId = product.Id });

        var apply = await secretary.PostAsJsonAsync($"/patients/{PatientId}/applications", new { productId = product.Id, quantity = 1 });
        apply.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private sealed record ProductDto(Guid Id, string Name, decimal Price, int ApplicationCount, bool IsActive);
    private sealed record PackageItemDto(Guid ProductId, string ProductName, int ApplicationCount);
    private sealed record PackageDto(Guid Id, string Name, decimal Price, bool IsActive, List<PackageItemDto> Items);
    private sealed record BalanceDto(Guid Id, Guid ProductId, string ProductName, string Source, Guid? PackageId, string? PackageName, int PurchasedUnits, int UsedUnits, int RemainingUnits);
    private sealed record ApplicationDto(Guid Id, Guid ProductId, string ProductName, int Quantity, DateTimeOffset AppliedAt, Guid? DoctorId, string? DoctorName, string? Notes);
}