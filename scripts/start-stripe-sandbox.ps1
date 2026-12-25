[CmdletBinding()]
param(
    [string] $StripePath,
    [ValidateRange(1024, 65535)] [int] $ApiPort = 8080,
    [ValidateRange(1024, 65535)] [int] $FrontendPort = 3019,
    [switch] $PrepareCatalog
)

$ErrorActionPreference = 'Stop'
if ($ApiPort -eq $FrontendPort) { throw 'As portas da API e do frontend precisam ser diferentes.' }
try { $Host.UI.RawUI.WindowTitle = "HealthManager - Stripe sandbox | API $ApiPort | Frontend $FrontendPort" } catch { }

$repo = Split-Path -Parent $PSScriptRoot
$apiDirectory = Join-Path $repo 'src/HealthManager.Api'
$localDirectory = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'HealthManager'
$buildArtifacts = Join-Path $localDirectory "stripe-build-$ApiPort"
$mailbox = Join-Path $localDirectory 'stripe-mailbox'
$apiOrigin = "http://127.0.0.1:$ApiPort"
$frontendOrigin = "http://127.0.0.1:$FrontendPort"
$events = 'checkout.session.completed,checkout.session.expired,invoice.paid,invoice.payment_failed,customer.subscription.updated,customer.subscription.deleted,customer.subscription.trial_will_end'
$smtpNames = @('SUBSCRIPTION_SMTP_HOST', 'SUBSCRIPTION_SMTP_PORT', 'SUBSCRIPTION_SMTP_FROM', 'SUBSCRIPTION_SMTP_USERNAME', 'SUBSCRIPTION_SMTP_PASSWORD')
$databaseNames = @('DATABASE_URL', 'ConnectionStrings__DefaultConnection', 'USE_INMEMORY_DATABASE', 'INMEMORY_DATABASE_NAME', 'PGPASSWORD', 'PGPASSFILE', 'PGUSER', 'PGHOST', 'PGPORT', 'PGDATABASE', 'PGSERVICE', 'PGSERVICEFILE')

function New-ChildProcess([string] $file, [string[]] $arguments, [string] $workingDirectory, [hashtable] $variables) {
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $file
    $info.WorkingDirectory = $workingDirectory
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    foreach ($argument in $arguments) { $info.ArgumentList.Add($argument) }
    foreach ($name in (@('STRIPE_API_KEY', 'STRIPE_SANDBOX_SECRET_KEY', 'STRIPE_SUBSCRIPTIONS_WEBHOOK_SECRET', 'STRIPE_SUBSCRIPTIONS_FRONTEND_ORIGIN', 'HEALTHMANAGER_GMAIL_SENDER') + $smtpNames + $databaseNames)) {
        $null = $info.Environment.Remove($name)
    }
    foreach ($name in $variables.Keys) { $info.Environment[$name] = $variables[$name] }
    try { return [Diagnostics.Process]::Start($info) }
    finally {
        foreach ($name in $variables.Keys) { $null = $info.Environment.Remove($name) }
    }
}

function New-StreamReaders([Diagnostics.Process] $process) {
    return @(
        @{ Stream = $process.StandardOutput; Pending = $process.StandardOutput.ReadLineAsync() }
        @{ Stream = $process.StandardError; Pending = $process.StandardError.ReadLineAsync() }
    )
}

function Read-CompletedLines($readers) {
    foreach ($reader in $readers) {
        # Poll both pipes without waiting on either. Consume at most 100 lines per pass.
        for ($i = 0; $i -lt 100 -and $null -ne $reader.Pending -and $reader.Pending.IsCompleted; $i++) {
            $line = $reader.Pending.GetAwaiter().GetResult()
            if ($null -eq $line) { $reader.Pending = $null; break }
            $reader.Pending = $reader.Stream.ReadLineAsync()
            $line
        }
    }
}

function Read-SandboxKey {
    while ($true) {
        $secure = Read-Host -Prompt 'Cole a chave secreta Stripe de teste (sk_test_ ou rk_test_) com clique direito ou Ctrl+Shift+V e pressione Enter. Ctrl+C encerra' -AsSecureString
        $buffer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
        try {
            $candidate = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($buffer).Trim()
        }
        finally {
            [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($buffer)
            $secure.Dispose()
        }

        $candidate = $candidate.Trim([char[]] @('"', "'", [char]0x2018, [char]0x2019, [char]0x201C, [char]0x201D)).Trim()
        if (-not $candidate -or $candidate -match '[\x00-\x1F\x7F]') {
            Write-Host 'Nenhuma chave completa foi inserida. Tente colar com clique direito ou Ctrl+Shift+V.'
            $candidate = $null
            continue
        }
        if ($candidate -cmatch '\A(?:sk|rk)_test_[A-Za-z0-9]+\z') { return $candidate }

        $message = if ($candidate -cmatch '\A(?:sk|rk|pk)_live_') {
            'Foi informada uma chave de produção. Selecione o sandbox Stripe e copie uma chave de teste.'
        } elseif ($candidate -cmatch '\Apk_test_') {
            'Foi informada a chave pública de teste. Copie a chave secreta sk_test_ ou a restrita rk_test_.'
        } elseif ($candidate -cmatch '\Awhsec_') {
            'Foi informado o segredo de webhook. O listener obtém esse segredo automaticamente. Copie a chave de API de teste.'
        } elseif ($candidate -match '\.\.\.|[\u2026\u2022*]' -or $candidate -cmatch '\A(?:sk|rk)_test_\z') {
            'A chave parece mascarada ou incompleta. Revele e copie a chave completa no sandbox Stripe.'
        } else {
            'Formato de chave inválido. Use uma chave completa que comece com sk_test_ ou rk_test_.'
        }
        Write-Host $message
        $candidate = $null
    }
}

if (-not $StripePath) {
    $stripeCommand = Get-Command stripe.exe -ErrorAction SilentlyContinue
    if ($stripeCommand) { $StripePath = $stripeCommand.Source }
}
if (-not $StripePath) {
    $cliDirectory = Join-Path $env:LOCALAPPDATA 'HealthManager/stripe-cli/node_modules'
    if (Test-Path -LiteralPath $cliDirectory) {
        $StripePath = Get-ChildItem -LiteralPath $cliDirectory -Filter stripe.exe -File -Recurse |
            Select-Object -First 1 -ExpandProperty FullName
    }
}
if (-not $StripePath -or -not (Test-Path -LiteralPath $StripePath -PathType Leaf)) {
    throw 'Stripe CLI ausente. Forneça o executável oficial com -StripePath.'
}
$StripePath = (Resolve-Path -LiteralPath $StripePath).Path
$dotnet = Get-Command dotnet.exe -ErrorAction SilentlyContinue
$dotnetPath = if ($dotnet) { $dotnet.Source } else { 'C:\Program Files\dotnet\dotnet.exe' }
if (-not (Test-Path -LiteralPath $dotnetPath -PathType Leaf)) { throw 'Executável dotnet.exe ausente.' }

$portCheck = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $ApiPort)
try {
    $portCheck.ExclusiveAddressUse = $true
    $portCheck.Start()
}
catch { throw "Porta $ApiPort já ocupada. Escolha outra porta da API ou libere-a antes de iniciar o sandbox." }
finally { $portCheck.Stop() }

Write-Host 'Compilando a versão atual da API em pasta isolada...'
$build = New-ChildProcess $dotnetPath @('build', (Join-Path $apiDirectory 'HealthManager.Api.csproj'), '--configuration', 'Debug', '--artifacts-path', $buildArtifacts, '-m:1', '--disable-build-servers') $repo @{}
try {
    $buildReaders = New-StreamReaders $build
    while (-not $build.HasExited) {
        Read-CompletedLines $buildReaders | ForEach-Object { Write-Host $_ }
        Start-Sleep -Milliseconds 150
    }
    Read-CompletedLines $buildReaders | ForEach-Object { Write-Host $_ }
    if ($build.ExitCode -ne 0) { throw 'Falha na compilação. Corrija os erros antes de iniciar o sandbox.' }
}
finally {
    if (-not $build.HasExited) { $build.Kill($true) }
    $build.Dispose()
}
$apiDll = Join-Path $buildArtifacts 'bin/HealthManager.Api/debug/HealthManager.Api.dll'
if (-not (Test-Path -LiteralPath $apiDll -PathType Leaf)) { throw 'Não foi possível localizar a API recém-compilada.' }

Write-Host "Dados em memória e convites em arquivos .eml na caixa local $mailbox"
while ($true) {
    $key = Read-SandboxKey
    if ($PrepareCatalog) {
        $catalog = Join-Path $repo '../healthmanager-web/scripts/stripe-sandbox.mjs'
        if (!(Test-Path -LiteralPath $catalog -PathType Leaf)) { throw 'Catálogo local ausente.' }
        $node = (Get-Command node.exe -ErrorAction Stop).Source
        $job = New-ChildProcess $node @($catalog, '--apply') $repo @{ STRIPE_SANDBOX_SECRET_KEY = $key }
        try {
            if (!$job.WaitForExit(120000)) { $job.Kill($true); throw 'Tempo de preparação do catálogo esgotado.' }
            if ($job.ExitCode -ne 0) { Write-Host 'Não foi possível validar os produtos e preços de teste. Revise a chave, as permissões e o catálogo.'; $key = $null; continue }
            Write-Host 'Produtos e preços de teste validados.'
        }
        finally { $job.Dispose() }
    }
    $stripe = $null
    $api = $null
    $webhookSecret = $null
    $failureMessage = 'Não foi possível iniciar o listener Stripe.'
    try {

        Write-Host 'Conectando listener Stripe ao sandbox...'
        $stripe = New-ChildProcess $StripePath @('listen', '--events', $events, '--forward-to', "$apiOrigin/webhooks/stripe/subscriptions") $repo @{ STRIPE_API_KEY = $key }
        $stripeReaders = New-StreamReaders $stripe
        $deadline = [DateTimeOffset]::UtcNow.AddSeconds(45)
        do {
            if ($stripe.HasExited) {
                $failureMessage = 'O listener Stripe encerrou antes de se conectar. Verifique se a chave é completa, válida, tem as permissões necessárias e se a conexão está disponível.'
                throw 'Falha do listener'
            }
            foreach ($line in (Read-CompletedLines $stripeReaders)) {
                if ($line -match 'whsec_[A-Za-z0-9]+') { $webhookSecret = $Matches[0] }
            }
            if (-not $webhookSecret) { Start-Sleep -Milliseconds 100 }
        } until ($webhookSecret -or [DateTimeOffset]::UtcNow -ge $deadline)
        $line = $null
        $Matches = $null
        if (-not $webhookSecret) {
            $failureMessage = 'O listener Stripe não ficou pronto em 45 segundos. Verifique a conexão e tente novamente.'
            throw 'Tempo do listener esgotado'
        }

        $failureMessage = "Não foi possível iniciar a API local. Verifique a porta $ApiPort e tente novamente."
        Write-Host 'Iniciando API local...'
        $apiSettings = @{
            STRIPE_SANDBOX_SECRET_KEY = $key
            STRIPE_SUBSCRIPTIONS_WEBHOOK_SECRET = $webhookSecret
            STRIPE_SUBSCRIPTIONS_FRONTEND_ORIGIN = $frontendOrigin
            ASPNETCORE_ENVIRONMENT = 'Development'
            DOTNET_ENVIRONMENT = 'Development'
            ASPNETCORE_URLS = $apiOrigin
            CORS_ORIGINS = $frontendOrigin
            SENTRY_DSN = ''
            USE_INMEMORY_DATABASE = 'true'
            INMEMORY_DATABASE_NAME = "hm-signup-sandbox-$ApiPort"
            SUBSCRIPTION_LOCAL_MAILBOX_ONLY = 'true'
        }
        $api = New-ChildProcess $dotnetPath @($apiDll) $apiDirectory $apiSettings
        $apiSettings.Clear()
        $key = $null
        $webhookSecret = $null
        $apiReaders = New-StreamReaders $api
        $deadline = [DateTimeOffset]::UtcNow.AddSeconds(45)
        $available = $false
        do {
            if ($stripe.HasExited -or $api.HasExited) {
                $failureMessage = "O listener ou a API encerrou durante a inicialização. Verifique a conexão e a porta $ApiPort."
                throw 'Falha na inicialização'
            }
            $null = Read-CompletedLines $stripeReaders
            $null = Read-CompletedLines $apiReaders
            try {
                $status = Invoke-RestMethod -Uri "$apiOrigin/subscriptions/availability" -NoProxy -TimeoutSec 2
                $available = $status.enabled -eq $true -and $status.registrationByEmail -eq $true
            }
            catch { $available = $false }
            if (-not $available) { Start-Sleep -Milliseconds 250 }
        } until ($available -or [DateTimeOffset]::UtcNow -ge $deadline)
        if (-not $available) {
            $failureMessage = 'A API local não confirmou as assinaturas de teste com cadastro por e-mail. Verifique a configuração e tente novamente.'
            throw 'API indisponível'
        }

        Write-Host "Sandbox conectado, cadastro por e-mail habilitado. Abra $frontendOrigin/institucional no frontend local."
        Write-Host 'Mantenha esta janela aberta. Pressione Ctrl+C para encerrar o sandbox.'
        while (-not $stripe.HasExited -and -not $api.HasExited) {
            $null = Read-CompletedLines $stripeReaders
            $null = Read-CompletedLines $apiReaders
            Start-Sleep -Milliseconds 250
        }
        $failureMessage = 'O listener ou a API local encerrou. É possível tentar reconectar.'
        throw 'Sandbox desconectado'
    }
    catch {
        Write-Host $failureMessage
    }
    finally {
        $key = $null
        $webhookSecret = $null
        if ($apiSettings) { $apiSettings.Clear() }
        $line = $null
        $Matches = $null
        foreach ($process in @($api, $stripe)) {
            if ($null -eq $process) { continue }
            try {
                if (-not $process.HasExited) {
                    $process.Kill($true)
                    $null = $process.WaitForExit(5000)
                }
            }
            catch { Write-Host 'Não foi possível confirmar o encerramento de um dos processos iniciados.' }
            finally { $process.Dispose() }
        }
    }
}
