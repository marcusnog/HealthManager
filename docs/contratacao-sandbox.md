# Contratação pelo institucional no sandbox

O fluxo fica disponível apenas em Development ou Testing com chave secreta de teste, segredo do webhook e origem válida. Production mantém o checkout e o envio de convites bloqueados, salvo com todas as condições de cobrança real descritas em [stripe-subscriptions.md](stripe-subscriptions.md). Qualquer variável `STRIPE_LIVE_*` ou o opt-in live preenchido desliga o sandbox. Os testes locais gerenciados pelo PlatformAdmin continuam independentes.

## Homologação privada

Em Staging, use PostgreSQL exclusivo em DATABASE_URL, JWT_SECRET próprio e um volume persistente em SUBSCRIPTION_KEY_DIRECTORY para os convites. A inicialização aplica as migrações e ignora os usuários de demonstração. O anel de chaves precisa de proteção no armazenamento e de backup junto com o banco.

Para liberar o checkout de teste, configure STRIPE_SUBSCRIPTIONS_STAGING_ENABLED=true, STRIPE_SANDBOX_SECRET_KEY, STRIPE_SUBSCRIPTIONS_WEBHOOK_SECRET, STRIPE_SUBSCRIPTIONS_FRONTEND_ORIGIN e os campos SUBSCRIPTION_SMTP_HOST, SUBSCRIPTION_SMTP_PORT, SUBSCRIPTION_SMTP_FROM, SUBSCRIPTION_SMTP_USERNAME e SUBSCRIPTION_SMTP_PASSWORD via Secrets. O SMTP usa STARTTLS. O único endereço permitido para contratação e convite é o remetente. Credenciais de teste nunca funcionam em Production.

O frontend privado usa API_PROXY_TARGET apontando para a API do mesmo ambiente. Encaminhe eventos de teste para /webhooks/stripe/subscriptions diretamente na API. O acesso ao site e ao convite requer o túnel SSH na porta correspondente à origem configurada. Nunca encaminhe o webhook de homologação para produção. Para suspender a contratação, desabilite o opt-in e reinicie a API de homologação.

## Validação offline

- Na API, execute `dotnet test HealthManager.sln --filter "FullyQualifiedName~Subscription"`. O teste de integração simula as respostas HTTP da Stripe, entrega uma mensagem em uma caixa temporária, consome o convite e verifica o login. Para incluir o teste de reinício, configure `HEALTHMANAGER_TEST_POSTGRES` apontando para uma instância isolada com permissão para criar e excluir o banco temporário.
- No frontend, execute `node scripts/stripe-sandbox.mjs --dry-run` para conferir o catálogo e `npx vitest run scripts/stripe-sandbox.test.mjs src/app/institucional src/services/subscriptions-api.test.ts src/proxy.test.ts`. Execute `npx playwright test tests/e2e/subscription-invitation.spec.ts` com Chromium instalado e a porta 3000 livre.

## Conexão opcional à Stripe de teste no Windows

Use os dois repositórios lado a lado, com dependências instaladas. Para manter a chave fora do histórico, use o prompt protegido no PowerShell 7. O inicializador usa a Stripe CLI e o .NET 10. Se necessário, indique o executável oficial com `-StripePath`.

1. No frontend, inicie `npm run dev -- --hostname 127.0.0.1 --port 3019`. O proxy padrão aponta para a API na porta 8080.
2. Na API, execute `pwsh -File scripts/start-stripe-sandbox.ps1`. Na primeira configuração, acrescente `-PrepareCatalog` para validar ou criar somente os três produtos e seis preços recorrentes **na conta de teste**. Essa opção exige Node e permissão de escrita no catálogo de teste. Sem ela, o inicializador não altera o catálogo.
3. Informe uma chave secreta ou restrita de teste na janela local. A CLI encaminha os eventos diretamente para a API. Mantenha a janela aberta. O banco deste inicializador é temporário e se perde ao encerrar o processo.
4. Abra [os planos](http://127.0.0.1:3019/institucional#planos), selecione o ciclo e use um e-mail fictício novo. Use somente dados de teste no Checkout. O retorno do navegador não libera o acesso. O checkout pode abrir o formulário em um iframe da Stripe. Verifique o indicador de ambiente de teste e o valor antes de confirmar.
5. A API valida a assinatura do webhook e consulta a sessão e a assinatura na Stripe. Quando o pagamento de teste estiver confirmado e a assinatura ativa, abra o arquivo `.eml` em `%LOCALAPPDATA%\HealthManager\stripe-mailbox`. O inicializador força a entrega local mesmo quando existem configurações SMTP externas.
6. Use o convite de uso único em até 24 horas, defina a clínica, o administrador e a senha e entre com o e-mail do checkout. A recuperação do convite em `/institucional/cadastro` respeita cinco minutos entre solicitações. Uma assinatura paga pendente não inicia outro checkout. Trate os arquivos de convite como privados.

A API também suporta PostgreSQL isolado por `DATABASE_URL` fora desse inicializador. Para preservar convites após reiniciar o processo, preserve também o chaveiro do ASP.NET Data Protection. Não use dados ou conexões de produção.
