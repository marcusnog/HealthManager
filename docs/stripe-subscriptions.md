# Painel administrativo de assinaturas

Esta versão de produção disponibiliza a página institucional e a consulta administrativa do inventário de assinaturas. Sem as variáveis descritas em "Cobrança real (live)", as cobranças de assinatura, o checkout e a emissão de convites ficam desabilitados. O fluxo operacional e o acesso atual às clínicas continuam regidos pelas permissões existentes.

## Acesso e consulta

Após iniciar a API e o frontend atualizados, abra a raiz do frontend e entre com uma conta de perfil `PlatformAdmin`. A página Assinaturas oferece os estágios Todas, Aguardando cadastro e Cadastradas, a busca por nome da clínica, os filtros de plano, status e ciclo, os indicadores de assinaturas ativas, cadastros pendentes e problemas de pagamento e a consulta de detalhes dos registros. O botão Atualizar recarrega o estado registrado no banco local.

A rota `GET /platform/subscriptions` requer `PlatformAdminOnly` e não utiliza a Stripe. Os filtros opcionais são `stage=pending|registered`, `plan=essencial|profissional|clinica`, `status` e `cycle=monthly|annual`. A busca `search` aceita até 100 caracteres após remover espaços nas extremidades e considera somente o nome da clínica cadastrada, sem distinção entre maiúsculas e minúsculas. Os filtros são combinados. Os indicadores contabilizam todos os registros filtrados antes da paginação: status `active` para ativas, estágio `pending` para cadastros pendentes e status `past_due` ou `unpaid` para problemas de pagamento. A consulta usa `page=1` e `pageSize=20` por padrão, com até 100 registros por página e ordenação por data decrescente e identificação local.

Os pagamentos confirmados e ainda abertos exibem o e-mail mascarado e a situação do convite. As assinaturas cadastradas exibem o nome da clínica. Nos detalhes, `recordedAt` representa o pagamento registrado no estágio pendente e a criação da assinatura no estágio cadastrado. Os cadastros pendentes incluem `signupCreatedAt`, `invitationSentAt` (último envio bem-sucedido registrado, sem garantia de entrega) e `invitationExpiresAt` quando disponíveis. Esses três campos são nulos nos registros cadastrados. A resposta omite credenciais, tokens, e-mails completos e identificadores da Stripe; utiliza `Cache-Control: no-store`.

## Compatibilidade do banco de dados

As migrações EF `20261220170017_SaasSubscriptions` e `20261220200007_SubscriptionInvitationOnboarding` reservam o modelo de dados compatível com a implementação sandbox. A implantação do painel não vincula os tenants existentes a assinaturas. O inventário vazio é um estado normal quando o banco ainda não tem registros SaaS.

A migração `SubscriptionLivemode` acrescenta a coluna anulável `ClinicSubscriptions.StripeLivemode` (verdadeiro para vínculo live; falso ou nulo para teste, legado e testes locais). Ela é só aditiva.

## Teste gratuito de 7 dias com cartão

A primeira contratação ganha `SubscriptionCatalog.TrialDays` (7) dias, nos três planos e nos dois ciclos, com cartão obrigatório. Na tela e nos registros há dois testes diferentes, que nunca se misturam: o **teste local** (marcadores `local_test_*`, sem cartão e sem cobrança) e o **teste com cartão** (assinatura `sub_` em `trialing`, `stripeTrial` no JSON).

- Tem direito: cadastro novo sem contratação confirmada com o mesmo e-mail e modo; clínica em teste local (vigente ou vencido), uma única vez. Os dias restantes do teste local não se somam. Quem já contratou paga na hora, após nova confirmação na tela.
- A API calcula o direito; o cliente envia `expectedTrialDays` e qualquer diferença volta como 409 `trial_changed`.
- Sem cartão no fim do teste, a assinatura é cancelada (`missing_payment_method=cancel`), sem fatura.
- Pausar vendas não interrompe testes em andamento: eles serão cobrados. Mudar a constante para 0 só encerra a oferta.
- Sem migração: durante o teste, `CurrentPeriodEnd` guarda o fim do teste.
- Um job de 15 minutos relê na Stripe os testes que já deveriam ter terminado (webhook perdido) e as contratações sem confirmação. Ele não cobre renovações.
- Riscos aceitos: repetir o teste com outro e-mail; enquanto uma sessão de cadastro não paga estiver aberta (até 2 horas), criar um usuário com o mesmo e-mail e iniciar o teste também pela clínica resulta em duas sessões com teste; o 409 indica que um e-mail pode já ter contratado; após falha de cobrança há uso em `past_due` até o fim das tentativas.

### Regras comerciais (política recomendada, ainda sujeita à validação jurídica e contábil)

- Preços mensais de R$ 99, R$ 199 e R$ 399, com 20% de desconto no anual.
- Sem fidelidade e sem multa. O cancelamento mantém o acesso até o fim do período já pago ou do teste.
- Reembolso integral quando pedido até 7 dias após a primeira cobrança, feito manualmente na Stripe, cancelando também a assinatura (o reembolso sozinho não altera o acesso).
- Nota fiscal por cobrança, emitida manualmente no início.
- Quem iniciou o teste e não concluiu o cadastro também é cobrado, após os avisos; reembolso caso a caso.
- Publicar os termos de uso antes de divulgar; o aceite obrigatório no checkout (`consent_collection`) fica para depois que a URL existir.

### Homologação do teste (chaves de teste)

- Registrar o que a documentação não confirma: `payment_status` e `amount_total` da sessão com teste, envio de `invoice.paid` de R$ 0, status após falha no fim do teste e o campo usado pelo cancelamento no portal (`cancel_at_period_end` ou `cancel_at`).
- Test clock: cobrança com sucesso, cartão recusado, exigência de autenticação, cancelamento e cartão removido.
- Staging aceita um único e-mail: cada novo teste de direito exige banco limpo.

### Compra real do dono (teste)

- Iniciar o teste com cartão real e confirmar que o e-mail de fim de teste da Stripe **chegou** (ele não sai em sandbox).
- Cancelar esse teste e confirmar cobrança zero.
- A cobrança do 7º dia só se comprova esperando: manter um segundo teste até o fim antes de divulgar.

## Cobrança real (live)

O código é publicado desligado. Sem variáveis novas, Production responde exatamente como antes: sem jobs, sem bloqueio por assinatura e sem chamada à Stripe. O modo (`Off`, `Test` ou `Live`) é calculado na inicialização da API; qualquer configuração incompleta resulta em `Off`, com um erro no log que cita apenas os nomes das variáveis. Nada disso vai para o Worker.

### Variáveis (somente na API)

| Variável | Condição para live |
|---|---|
| `ASPNETCORE_ENVIRONMENT` | exatamente `Production` |
| `STRIPE_SUBSCRIPTIONS_LIVE_ENABLED` | exatamente `true` |
| `STRIPE_LIVE_SECRET_KEY` | chave secreta ou restrita live |
| `STRIPE_LIVE_WEBHOOK_SECRET` | segredo do endpoint live |
| `STRIPE_SUBSCRIPTIONS_FRONTEND_ORIGIN` | origem https pública, sem caminho |
| `SUBSCRIPTION_SMTP_HOST`, `SUBSCRIPTION_SMTP_PORT`, `SUBSCRIPTION_SMTP_FROM`, `SUBSCRIPTION_SMTP_USERNAME`, `SUBSCRIPTION_SMTP_PASSWORD` | SMTP completo com STARTTLS; porta diferente de 465 |
| `SUBSCRIPTION_LOCAL_MAILBOX_ONLY` | vazia ou falsa |
| `SUBSCRIPTION_KEY_DIRECTORY` | diretório absoluto, existente e gravável |
| `DATABASE_URL` | banco relacional; `USE_INMEMORY_DATABASE` vazia |
| `STRIPE_SANDBOX_SECRET_KEY`, `STRIPE_SUBSCRIPTIONS_STAGING_ENABLED` | vazias |
| `STRIPE_SUBSCRIPTIONS_SALES_ENABLED` | `true` libera novas contratações (só em live) |
| `FORWARDED_HEADERS_KNOWN_NETWORKS` | opcional: redes CIDR dos proxies confiáveis, separadas por vírgula |

Sem `FORWARDED_HEADERS_KNOWN_NETWORKS`, o limite por IP enxerga o endereço do proxy e vale para todos os visitantes juntos. Informe somente a rede do proxy; apenas `X-Forwarded-For` é processado, e entradas inválidas ou `/0` são ignoradas.

### Verificações antes de ligar

1. Confirmar onde a produção roda (K3s ou Compose) e se existe um domínio HTTPS público alcançável pela Stripe.
2. O frontend publicado precisa ser a versão que libera o `POST` exato de `/backend/webhooks/stripe/subscriptions`. Em `Off`, a rota responde 404 tanto no proxy antigo quanto na API; por isso, confira depois de ligar live que um `POST` sem assinatura é recusado com outro código.
3. A porta `8080` do Compose publica a API em HTTP. Fechar essa porta ao público (firewall) antes de ligar, pois ela contorna o site e permite forjar `X-Forwarded-For`.
4. Um banco vazio em Production recebe os usuários de demonstração do seed, com senha conhecida. Confirmar que eles não existem ou que as senhas foram trocadas (consulta abaixo).
5. Criar o diretório do chaveiro no servidor, manualmente: `install -d -o 1654 -g 1654 -m 700 /opt/healthmanager-keys`. O deploy não faz isso; se o Docker criar o diretório como root, a API permanece em `Off`. No Compose, o diretório aparece como `/var/lib/healthmanager-keys`, que é o valor de `SUBSCRIPTION_KEY_DIRECTORY`. As chaves não são cifradas em repouso: restrinja o acesso e inclua o diretório no backup.
6. Backup do banco, dos documentos e do chaveiro, com restauração testada. Ver [backup.md](backup.md).
7. Conta Stripe ativada, preços finais e textos legais aprovados; SMTP com SPF e DKIM testado em provedores comuns.
8. Homologar em Staging com chaves de teste: contratação nova, trial, recontratação, cancelamento, cartão recusado, 3DS, webhook perdido, reinício com convite pendente, renovação, `past_due`, `unpaid` e recuperação pelo portal (test clock).

#### Resultados da homologação (Stripe de teste, 25/12/2026)

Execução local com dados fictícios, API em modo `Test` e teste gratuito de 7 dias. Para o fim do teste, `trial_end` foi adiantado e a cobrança da fatura foi pedida manualmente; a Stripe cobra sozinha cerca de 1 hora depois de emitir a fatura.

| Cenário | Cartão de teste | Resultado |
|---|---|---|
| Recusa na contratação | final 0002 | Checkout avisa e pede outro cartão; nenhuma assinatura criada |
| Recusa no fim do teste | final 0341 | `past_due`; painel mostra "Pagamento pendente" e o acesso continua |
| Recuperação pelo portal | final 4242 | "Pagar agora" quita a fatura; painel volta para "Ativa" pelo webhook |
| 3DS na contratação, falha e nova tentativa | final 3184 | A falha mantém o cliente no checkout; ao autenticar, o teste começa e o convite é enviado |
| 3DS na cobrança do fim do teste | final 3184 | `past_due`; o portal oferece "Confirmar", o cliente autentica e o painel volta para "Ativa" |
| Cancelamento imediato na Stripe | — | Webhook bloqueia o acesso; a tela de suspensão oferece nova contratação |
| Recontratação com troca de plano | final 4242 | Mesmo cliente Stripe, sem novo teste grátis, cobrança no ato; Profissional "Ativa" pelo webhook |
| Novas tentativas (Smart Retries, relógio de teste) | `pm_card_chargeCustomerFail` | `past_due` na primeira recusa; após mais 8 tentativas em 2 semanas, `canceled` |
| Webhook perdido na contratação | final 4242 | Com a API parada, o cadastro fica sem confirmação e sem convite, mesmo após religar; reenviar `checkout.session.completed` pela Stripe confirma e envia o convite |
| Webhook perdido na contratação, com a recuperação automática | final 4242 | Pago com a API parada; religada após 10 minutos, com o encaminhamento de eventos desligado, a rotina confirma o teste em segundos e envia um único convite; cadastro e login concluídos |
| Reinício com convite pendente | — | Com PostgreSQL, o convite enviado antes do reinício conclui o cadastro; login e assinatura "em teste" corretos |
| Webhook de cancelamento perdido | — | O painel segue "em teste" até "Atualizar status", que lê `canceled` na Stripe e suspende o acesso |

As novas tentativas foram verificadas só na Stripe: o relógio de teste usa um cliente próprio, sem vínculo com uma clínica do sistema. O bloqueio por `canceled` foi verificado na clínica vinculada. Configuração da área restrita: até 8 tentativas em 2 semanas e, no fim, cancelar a assinatura; com ela, `unpaid` não ocorre (o bloqueio nesse estado tem teste automatizado).

No primeiro teste de webhook perdido na contratação, o reenvio foi manual porque o Stripe CLI não repete entregas e o sistema ainda não recuperava uma contratação com o aviso perdido. Depois dele, o job de 15 minutos passou a reler na Stripe as contratações sem confirmação criadas entre 10 minutos e 7 dias antes, inclusive as já encerradas pelo prazo de 24 horas, e a confirmar as pagas ou em teste. Essa recuperação tem testes automatizados e foi repetida na Stripe de teste, sem reenvio. A releitura de um cadastro já encerrado pelo prazo de 24 horas tem só teste automatizado. Contratações iniciadas antes dessa versão não têm a sessão guardada e continuam dependendo do reenvio.

Encerrar o teste com `trial_end=now` ou pelo painel devolve erro e desfaz a alteração quando o cartão é recusado. Para reproduzir a recusa, use um horário poucos minutos à frente.

Os preços ficam em `SubscriptionCatalog.cs` e são iguais em teste e live. Definir o valor final antes da primeira venda: alterar depois impede a leitura das assinaturas antigas sem um catálogo `v2`.

### K3s

**Estado em 25/12/2026:** o deployment já tem o diretório de chaves montado, a origem pública e o SMTP dos convites, que reaproveita o Secret dos avisos de fim de teste. O Secret `healthmanager-subscriptions` está referenciado como opcional e ainda não existe, por isso o modo é `Off`. Para ligar, o dono cria esse Secret com `STRIPE_SUBSCRIPTIONS_LIVE_ENABLED`, `STRIPE_LIVE_SECRET_KEY` e `STRIPE_LIVE_WEBHOOK_SECRET` e reinicia a API; `STRIPE_SUBSCRIPTIONS_SALES_ENABLED` só entra depois da conferência com vendas pausadas.

O exemplo abaixo mostra a estrutura mínima.

Os manifests não estão no repositório. Exemplo de patch para o deployment `api` (namespace `healthmanager`), com as variáveis em um Secret `healthmanager-subscriptions` criado pelo dono:

```yaml
spec:
  replicas: 1
  template:
    spec:
      containers:
        - name: api
          envFrom:
            - secretRef:
                name: healthmanager-subscriptions
          volumeMounts:
            - name: subscription-keys
              mountPath: /var/lib/healthmanager-keys
      volumes:
        - name: subscription-keys
          hostPath:
            path: /opt/healthmanager-keys
            type: Directory
```

O `fsGroup` não se aplica a `hostPath`; o dono 1654 e o modo 700 vêm do passo 5. Mantenha uma réplica.

### Ativação

1. Publicar primeiro a API e depois o frontend, que só oferece contratação quando a API informa o `mode`. Confirmar no log da API `Subscription billing mode: Off`.
2. Criar o catálogo live (produtos `prod_hm_saas_live_*`, preços com lookup `hm_saas_live_v1_*` e metadado `hm_catalog=healthmanager-saas-live-v1`), executado pelo dono, no repositório do frontend. Conferir antes com `node scripts/stripe-sandbox.mjs --live --dry-run`, que não lê chave nem chama a Stripe. Depois, definir `STRIPE_LIVE_CATALOG_KEY` só na sessão do terminal e executar `node scripts/stripe-sandbox.mjs --live --apply --confirm-live`. Use uma chave restrita com escrita em Produtos e Preços e revogue-a em seguida; ela não é a chave da API.
3. Criar o webhook com a versão de API `2025-03-31.basil`, na URL `https://<domínio>/backend/webhooks/stripe/subscriptions`, com os **7 eventos** `checkout.session.completed`, `checkout.session.expired`, `invoice.paid`, `invoice.payment_failed`, `customer.subscription.updated`, `customer.subscription.deleted` e `customer.subscription.trial_will_end`.
4. Configurar:
   - Portal com cancelamento **ao fim do período** e troca de plano **desligada** (ela encerraria o teste).
   - Smart Retries por 2 semanas, com estado final recomendado `canceled` (libera a recontratação e não prende cadastro incompleto; vale também para renovações). O código também funciona com `unpaid`.
   - E-mail de fim de teste ligado, com a política e o **link de cancelamento**: quem não concluiu o cadastro não tem o portal do sistema.
   - Impostos e cupons desligados; "Limitar a uma assinatura" desligado, para não competir com a regra da API.
   - Conferir o nome na fatura do cartão e os requisitos das bandeiras para teste gratuito.

   A chave restrita precisa de escrita em Checkout e Portal e leitura em Preços e Assinaturas; o teste não exige permissão nova.
5. Ligar live com vendas pausadas. Conferir no log o modo `Live`, em `GET /subscriptions/availability` `mode=live` e `enabled=false`, e o acesso normal das clínicas.
6. Liberar vendas em horário calmo. O dono faz uma compra real do menor plano, conclui o cadastro, abre o portal, cancela e reembolsa.
7. Acompanhar erros e entregas de webhook por 48 horas. Os erros de pagamento usam os eventos 4701 (pago sem vínculo), 4702 (sessão travada) e 4703 (sessão perdida); com Sentry configurado, criar alerta para eles e confirmar que chegam.

### Operação

- Pago sem vínculo: localizar pelo identificador local do log, reembolsar e também cancelar a assinatura na Stripe, senão ela renova.
- Sessão travada: cancelar a assinatura na Stripe e pedir à clínica que use "Atualizar status".
- Reembolso ou contestação não alteram o acesso; só o cancelamento da assinatura altera.
- `trialing`, `active`, `past_due` e `incomplete` mantêm o acesso; `unpaid`, `canceled`, `incomplete_expired` e `paused` bloqueiam.
- Teste sem vínculo (evento 4701): cancelar a assinatura na Stripe **antes do fim do teste**.
- Clínicas sem assinatura continuam liberadas e ainda não conseguem contratar.

### Reversão

1. Problema nas vendas: `STRIPE_SUBSCRIPTIONS_SALES_ENABLED=false` e reiniciar, mantendo live ligado. Só cadastro e checkout respondem 404; webhook, portal, convites e bloqueios continuam. Sessões já abertas ainda podem ser pagas por até 2 horas e são honradas.
2. Problema no código: voltar apenas para uma imagem que já tenha suporte a live. A migração não precisa ser desfeita. Depois do primeiro teste com cartão, **não voltar para imagem anterior ao teste gratuito**: ela não conclui cadastros em `trialing`.
3. `Off` total somente sem clientes pagantes ou em emergência. Nunca use como pausa: os webhooks passam a receber 404 e a cobrança continua. Pause também a cobrança na Stripe e, na volta, reenvie os eventos perdidos pelo painel.
4. Chave exposta: revogar na Stripe, trocar e reiniciar.

### Consultas de conferência (somente leitura, PostgreSQL)

```sql
BEGIN TRANSACTION READ ONLY;

-- Antes de ligar: não deve haver vínculo Stripe de teste em produção.
SELECT "Id", "ClinicId", "Status", "StripeLivemode" FROM "ClinicSubscriptions"
 WHERE "DeletedAt" IS NULL AND ("StripeCustomerId" LIKE 'cus\_%' OR "StripeSubscriptionId" LIKE 'sub\_%');
SELECT "Id", "PaidAt", "ClosedAt" FROM "PendingSubscriptionSignups" WHERE "StripeCheckoutSessionId" LIKE 'cs\_test\_%';
SELECT "Id", "ClinicId", "ClosedAt" FROM "ClinicSubscriptionCheckouts" WHERE "StripeCheckoutSessionId" LIKE 'cs\_test\_%';

-- Usuários de demonstração do seed.
SELECT "Id", "Role", "IsActive" FROM "Users"
 WHERE "DeletedAt" IS NULL AND ("Email" LIKE '%@clinicaaurora.com' OR "Email" LIKE '%@healthmanager.local');

-- Depois de ligar: pagamentos que pedem análise e sessões abertas.
SELECT "CreatedAt", "Action", "EntityName", "EntityId", "ClinicId" FROM "AuditLogs"
 WHERE "Action" IN ('subscription.signup.unlinked', 'subscription.checkout.unlinked', 'subscription.checkout.abandoned')
 ORDER BY "CreatedAt" DESC;
SELECT "Id", "ClinicId", "ExpiresAt" FROM "ClinicSubscriptionCheckouts" WHERE "ClosedAt" IS NULL;

ROLLBACK;
```
