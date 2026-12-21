# Painel administrativo de assinaturas

Esta versão de produção disponibiliza a página institucional e a consulta administrativa do inventário de assinaturas. As cobranças de assinatura, o checkout e a emissão de convites estão desabilitados. O fluxo operacional e o acesso atual às clínicas continuam regidos pelas permissões existentes.

## Acesso e consulta

Após iniciar a API e o frontend atualizados, abra a raiz do frontend e entre com uma conta de perfil `PlatformAdmin`. A página Assinaturas oferece as opções Todas, Aguardando cadastro e Cadastradas. O botão Atualizar recarrega o estado registrado no banco local.

A rota `GET /platform/subscriptions` requer `PlatformAdminOnly` e não utiliza a Stripe. O filtro opcional `stage=pending|registered` seleciona o estágio. A consulta usa `page=1` e `pageSize=20` por padrão, com até 100 registros por página e ordenação por data decrescente e identificação local.

Os pagamentos confirmados e ainda abertos exibem o e-mail mascarado e a situação do convite. As assinaturas cadastradas exibem o nome da clínica. A resposta omite credenciais, tokens, e-mails completos e identificadores da Stripe; utiliza `Cache-Control: no-store`.

## Compatibilidade do banco de dados

As migrações EF `20261220170017_SaasSubscriptions` e `20261220200007_SubscriptionInvitationOnboarding` reservam o modelo de dados compatível com a implementação sandbox. A implantação do painel não vincula os tenants existentes a assinaturas. O inventário vazio é um estado normal quando o banco ainda não tem registros SaaS.

A futura ativação de cobranças, convite e provisionamento depende de uma implantação específica com a configuração correspondente.
