# Avisos de vencimento de testes locais

O painel da equipe lê `trialReminderDays` de `GET /auth/clinic-access`. A API calcula o tempo restante em UTC. Cada aviso dura até 24 horas, a partir de 7 dias, 3 dias ou 24 horas antes do vencimento. Fora dessas janelas o campo é nulo. A data e a hora aparecem no horário de São Paulo. Uma prorrogação ou reativação passa a usar o novo vencimento.

Os avisos dependem de clínica ativa, teste local identificado pelos dois marcadores, estado `trialing` e vencimento futuro. Eles não modificam o acesso, o cancelamento ou a cobrança.

## E-mail no Worker

O envio fica desativado por padrão. Nessa condição não há fila de avisos retroativos nem registros novos em `TrialReminderDeliveries`. A mensagem de inicialização é `Trial reminder email disabled.`.

Para uma ativação futura, configure no Worker um remetente autorizado e as credenciais do servidor de produção pelo gerenciador de segredos. As opções são independentes do SMTP dos convites.

| Variável | Uso |
| --- | --- |
| `TrialReminders__SmtpHost` | Servidor com STARTTLS |
| `TrialReminders__SmtpPort` | Porta TCP, padrão 587 |
| `TrialReminders__From` | Remetente autorizado |
| `TrialReminders__Username` | Usuário SMTP |
| `TrialReminders__Password` | Senha SMTP |
| `TrialReminders__EmailEnabled` | Habilitação explícita, padrão `false` |

Valide a entrega em ambiente de teste antes de habilitar o envio em produção. Reinicie o Worker para aplicar alterações. Com configuração incompleta ele mantém o envio desativado. Para interromper o envio, defina o sinalizador como `false` e reinicie o Worker.

Quando habilitado, o Worker consulta até 25 destinatários por janela a cada cinco minutos. Apenas administradores ativos da própria clínica recebem mensagens individuais. O banco registra a reserva por assinatura, vencimento, marco e usuário. Uma falha libera nova tentativa em 15 minutos, até cinco tentativas e somente na janela válida. Uma reserva interrompida pode ser retomada após cinco minutos. Se o processo parar após o aceite do SMTP e antes de salvar o sucesso, pode ocorrer reenvio. O log de falhas indica o tipo do erro sem o endereço do destinatário.
