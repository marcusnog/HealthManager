# HealthManager (backend)

## Spec-driven development

Canonical specs in `spec/` — read before making changes to any domain entity, state machine, business rule, or API endpoint.

| Spec | Content |
|------|---------|
| `spec/entities.yaml` | Entity definitions (all fields, types, constraints) |
| `spec/state-machines.yaml` | State transitions for Appointment, Receivable, ConfirmationStatus, ClinicalRecord, PaymentIntent |
| `spec/business-rules.yaml` | Tenant isolation, auth, authorization, scheduling, finance, documents, outbox |
| `spec/auth-flow.yaml` | Login, refresh, logout, change-password, patient-portal auth, JWT structure |
| `spec/api-endpoints.yaml` | Every API route with method, auth policy, request/response summary |

Update the spec first, then code to match. When spec and code disagree, the spec is the bug.

.NET 10 (`net10.0`) modular monolith — CRM médico multi-tenant, Brazil-first (`pt-BR`, CPF/phone BR, BRL, clinic timezone).

Detailed architecture, data flows, dependencies, gotchas, and navigation are documented in `docs/CODEBASE_MAP.md`.

## Two repos

| Repo | Path |
|------|------|
| Backend (this one) | `.` |
| Frontend | `..\healthmanager-web` |

OpenAPI contract at `docs/openapi.json` — update it when changing request/response, then regenerate frontend client (`npm run generate:api` in frontend repo). Manual testing via `src/HealthManager.Api/HealthManager.Api.http`.

## Commands

```powershell
dotnet restore HealthManager.sln
dotnet build HealthManager.sln
dotnet test HealthManager.sln
dotnet test HealthManager.sln --filter "FullyQualifiedName~AppointmentsEndpoints"
docker compose up --build                                                                   # API at :8080, Swagger at /swagger
dotnet test HealthManager.sln --collect:"XPlat Code Coverage" --results-directory ./TestResults
dotnet tool run reportgenerator -reports:"TestResults/**/coverage.cobertura.xml" -targetdir:"CoverageReport" -reporttypes:"Html;Cobertura;MarkdownSummaryGithub"
dotnet tool run dotnet-ef migrations add <Nome> --project src/HealthManager.Infrastructure --startup-project src/HealthManager.Api --context HealthManager.Infrastructure.Persistence.AppDbContext --output-dir Persistence/Migrations
dotnet tool run dotnet-ef migrations has-pending-model-changes --project src/HealthManager.Infrastructure --startup-project src/HealthManager.Api --context HealthManager.Infrastructure.Persistence.AppDbContext --no-build
```

`dotnet` may not be in PATH — fallback: `C:\Program Files\dotnet\dotnet.exe`.

Run `dotnet tool restore` before any `dotnet tool run` command (EF, reportgenerator).

Local tools in `.config/dotnet-tools.json`: `dotnet-ef` (v10.0.9), `reportgenerator` (v5.5.10).

**CI migration snapshot check**: CI runs `dotnet-ef migrations has-pending-model-changes` after build. If you change an entity, regenerate the migration AND verify `has-pending-model-changes` passes before pushing.

## Projects

| Project | Role | References |
|---------|------|-----------|
| **Api** | REST, auth, Swagger, middlewares | Application, Infrastructure |
| **Worker** | Outbox processing, notifications | Application, Infrastructure |
| **Lambda** | Outbox processing for AWS deploy (`AssemblyName=bootstrap`, custom runtime) | Application, Infrastructure |
| **Application** | Use cases, DTOs, validations, rules | Domain |
| **Infrastructure** | EF Core, JWT, storage, integrations | Application, Domain |
| **Domain** | Entities, enums, core interfaces | — |

## Architecture

- Modular monolith — wired via `AddApplication()` + `AddInfrastructure()` in `Program.cs`
- Tenant isolation via `clinic_id` on `TenantEntity` — EF Core query filters on every tenant entity. PlatformAdmin bypasses via `BypassTenantFilter`.
- Soft delete via `DeletedAt` — global query filter on every entity
- Finance uses `receivables + payments`; partial payments tracked via `ReceivedAmount` on `Receivable`. Separate `ExpenseService`. Professional/owner settlements via `/financial/professional-settlements` and `/financial/owner-settlements`; professional settlements may target selected `paymentIds` (omitting them preserves settle-through-date behavior).
- Checkout: `CheckoutService` + `IPaymentGatewayClient` (defaults to `MockPaymentGatewayClient`); gateway handlers registered as `Asaas|MercadoPago|Stripe`. Gateway webhooks (`POST /webhooks/payments/{provider}`, HMAC-verified) update `PaymentIntent` and push `PaymentStatusChanged` over SignalR hub `/hubs/payments`; `PaymentStatusWorker` polls statuses every 30s.
- Catalog modules: AppointmentTypes, ExpenseCategories, Products, Packages, HealthInsurances, Specialties, DoctorAvailabilities (weekly grid, informational only), DoctorScheduleBlocks (one-off per-doctor agenda closures at `/doctor-schedule-blocks`; enforced by `AppointmentService.EnsureDoctorScheduleOpenAsync` on create/group/reschedule/reactivation). PatientApplications tracks package/individual balances and consumes applications FIFO (or from a selected balance); grants are `ClinicAdminOrSecretary`, records are `DoctorOnly`. Plus ClinicalRecords (create/update is `ClinicAdminOrDoctor`; finalize/addendum is `DoctorOnly`), TenantSettings, TenantIntegration (per-clinic WhatsApp / payment-gateway / notification / branding config), PatientPortal.
- WhatsApp atendimento exposes tenant-isolated conversations to Admin and Secretary; outbound delivery uses the clinic's Meta Cloud API configuration.
- Outbox: `OutboxEvent` entity, `OutboxProcessor` batch size 25 (infra `Services.cs`), `OutboxWorker` polls every 15s
- Database auto-migrates on startup (or `EnsureCreatedAsync` for InMemory)
- `Program.cs` is `partial class Program` — required for `WebApplicationFactory<Program>` in integration tests
- Error handling maps exceptions to HTTP status: `InvalidOperationException` → 400, `UnauthorizedAccessException` → 401, `KeyNotFoundException` → 404, `DbUpdateConcurrencyException` → 409, Postgres unique violation → 409, foreign key violation → 400, else 500
- `Directory.Build.props`: `TreatWarningsAsErrors=false`, nullable enabled, implicit usings, central TFM `net10.0`. Individual `.csproj` files must NOT set `<TargetFramework>`.
- `global.json` pins SDK `10.0.301` with `rollForward: latestMajor`
- Roles: `PlatformAdmin`, `Admin`, `Secretary`, `Doctor`, `Patient`. Auth policies: `PlatformAdminOnly`, `ClinicAdminOrSecretary`, `ClinicAdmin`, `ClinicStaff`, `DoctorOnly`, `PatientPortal`. Financial module uses granular permission policies (`FinanceCategoriesView/Manage`, `FinanceReceivablesView/Manage`, `FinancePayablesView/Manage`, `FinanceSummaryView`, `FinanceSettlements`) enforced via `permission` JWT claims resolved from `Permissions.ForRole(role)` (`src/HealthManager.Domain/Model.cs`); `UserResponse.Permissions` exposes them to the frontend. Always update `Permissions.ForRole` + the spec's `finance_screens` when changing finance access.
- PatientPortal auth: login via `CPF + PatientAccessToken` (separate JWT, 7-day, no refresh tokens); also serves `/portal/checkout` and `/portal/documents`
- Tenant resolution has a known spec/code mismatch: `spec/business-rules.yaml` requires `X-Clinic-Id` before the JWT `clinic_id`, while `RequestTenantProvider` currently gives the JWT claim precedence. Treat the spec as canonical and resolve this deliberately with tenant-isolation tests before changing behavior.
- No Serilog, no FluentValidation — `Microsoft.Extensions.Logging` + `System.ComponentModel.DataAnnotations`. Boundary interfaces: `IApplicationDbContext`, `IPasswordHasher`, `IJwtTokenService`, `IOutboxService`, `IStorageService`, `IPaymentGatewayClient`, `IPaymentGatewayHandler`, `IMetaCloudApiClient`. Services registered as concrete classes.
- Worker has its own `appsettings.json` / `appsettings.Production.json` and runs both `OutboxWorker` and `PaymentStatusWorker`
- Lambda publishes with `InvariantGlobalization=true` because the custom runtime does not include ICU; preserve this unless ICU is added to the deployment artifact.
- No `.env.*` files. Settings via env vars or `appsettings.json`. `README.md` is stale (says .NET 9 / Supabase / `.env.*` files) — ignore it.

## Testing

- Integration: each test creates `new ApiTestFactory()` — EF Core InMemory, `FakeStorageService` singleton, seeded DB per test. Sets `USE_INMEMORY_DATABASE=true` + `SENTRY_DSN=""` + `Testing` env (bypasses HTTPS redirect).
- Unit: use `FakeTenantProvider`, `FakeStorageService` from `TestDoubles.cs` + `TestHelpers.CreateDbContext()` (fresh InMemory DB per test).
- Stack: xUnit + FluentAssertions + `Microsoft.AspNetCore.Mvc.Testing` + EF Core InMemory + `coverlet.collector`
- `ApiTestFactory` exposes `LoginAsync()`, `LoginWithSessionAsync()`, `CreateAuthenticatedClientAsync()`, `WithDbContextAsync()`, `SeedSecondClinicPatientAsync()`
- Integration tests: `tests/HealthManager.Tests/Integration/` — 17 endpoint test classes (and `ApiTestFactory.cs`); focused service tests live beside them in `tests/HealthManager.Tests/`

## Seed data

| Credential | Email | Password |
|-----------|-------|----------|
| PlatformAdmin | `platform@healthmanager.local` | `ChangeMe123!` |
| Clinic Admin | `admin@clinicaaurora.com` | `ChangeMe123!` |
| Doctor | `henrique.lima@clinicaaurora.com` | `ChangeMe123!` |

Seed IDs: `clinicId=11111111-1111-1111-1111-111111111111`, `platformAdminId=aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa`, `clinicAdminId=bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb`, `doctorId=cccccccc-cccc-cccc-cccc-cccccccccccc`, `patientId=dddddddd-dddd-dddd-dddd-dddddddddddd`, `appointmentId=eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee`, `receivableId=ffffffff-ffff-ffff-ffff-ffffffffffff`.

Integration tests reference these GUIDs directly. Seeded `patientAccessToken` is `00000000-0000-0000-0000-000000000001`.

## CI / Deploy

- CI triggers on `master`, `main`, and `develop` pushes + all PRs
- CI builds `--configuration Release`, runs EF snapshot check, tests with coverage, uploads artifacts
- Deploy (master/main pushes only): extracts each release into `/opt/healthmanager-releases/<sha>` on the production VPS. When the HealthManager K3s workloads exist, it builds/imports versioned API and Worker images, updates their deployments, verifies rollout and API health, and rolls back failed rollouts. Otherwise it uses `docker-compose.vps.yml` with the existing `healthmanager` project. Existing release directories are preserved.
- VPS access uses repository secrets `VPS_SSH_KEY` and `VPS_KNOWN_HOSTS`; production settings remain in `/opt/healthmanager/.env`
- Terraform in `infra/` targets AWS (ECS Fargate + RDS + CloudFront + Lambda). Modules: `network`, `database`, `storage`, `compute`. State in S3.

## Other instruction files

- `CLAUDE.md` is a concise orientation file that links back here and to `docs/CODEBASE_MAP.md`; this file remains the source of truth for agent instructions.
