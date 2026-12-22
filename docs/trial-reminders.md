# Avisos de vencimento de testes locais

O painel da equipe lê `trialReminderDays` de `GET /auth/clinic-access`. A API calcula o tempo restante em UTC. Cada aviso dura até 24 horas, a partir de 7 dias, 3 dias ou 24 horas antes do vencimento. Fora dessas janelas o campo é nulo. A data e a hora aparecem no horário de São Paulo. Uma prorrogação ou reativação passa a usar o novo vencimento.

Os avisos dependem de clínica ativa, teste local identificado pelos dois marcadores, estado `trialing` e vencimento futuro. Eles não modificam o acesso, o cancelamento ou a cobrança.

## Histórico no PlatformAdmin

Abra **Assinaturas**, escolha **Ver detalhes** em um teste local e selecione **Histórico de avisos**. Cada linha identifica o prazo, o vencimento e o administrador por e-mail mascarado. O endereço apresentado corresponde ao cadastro atual na mesma clínica. As tentativas automáticas ficam agrupadas. Um envio aceito pelo servidor SMTP não comprova leitura ou entrega na caixa de entrada.

O botão **Reenviar aviso** fica disponível apenas na última linha desse administrador, vencimento e marco, após o envio ou a falha definitiva e o intervalo de 15 minutos. Confirme para colocar um único e-mail na fila. O botão fica indisponível se o Worker não publicar um sinal recente de disponibilidade. O Worker usa o mesmo SMTP e valida novamente o administrador, a clínica, o status e o vencimento. A API não aceita endereço alternativo. Ao perder a elegibilidade antes do SMTP, o Worker grava o descarte definitivo do pedido, mesmo quando o envio está desativado, sem contabilizar tentativa nem retomar o pedido após restaurar a elegibilidade.

Cada reenvio tem registro próprio com o autor e uma entrada de auditoria. Em caso de interrupção durante uma tentativa manual, a linha pode ficar sem confirmação. Confira o provedor antes de qualquer intervenção. A migração preserva os registros antigos com sequência zero. Após o primeiro reenvio, mantenha o esquema novo em uma reversão de aplicação, pois o índice antigo não acomoda os reenvios.

## E-mail no Worker

O envio fica desativado por padrão. Nessa condição não há fila de avisos retroativos nem registros novos em `TrialReminderDeliveries`. O Worker invalida o sinal global de disponibilidade ao iniciar nesse modo e atualiza o sinal a cada cinco minutos. O sinal vale por dez minutos quando habilitado. Ausência, data futura, validade inválida ou expiração impedem novos pedidos sem registrar auditoria nem fila. A API não recebe configurações SMTP. A mensagem de inicialização é `Trial reminder email disabled.`.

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

Quando habilitado, o Worker consulta até 25 destinatários por janela a cada cinco minutos. Apenas administradores ativos da própria clínica recebem mensagens individuais. O banco registra a reserva por assinatura, vencimento, marco e usuário. Uma falha libera nova tentativa em 15 minutos, até cinco tentativas e somente na janela válida. Uma reserva automática interrompida pode ser retomada após cinco minutos. Uma reserva manual sem resultado permanece sem confirmação. Se o processo parar após o aceite do SMTP e antes de salvar o sucesso, pode ocorrer reenvio. O log de falhas indica o tipo do erro sem o endereço do destinatário.
