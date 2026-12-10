using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;

namespace HealthManager.Application;

public sealed record AssistantChatMessage(
    [Required, RegularExpression("^(user|assistant)$")] string Role,
    [Required, StringLength(ReportAssistantService.MaxMessageChars, MinimumLength = 1)] string Content);
public sealed record AssistantChatRequest([Required, MinLength(1), MaxLength(ReportAssistantService.MaxMessages)] List<AssistantChatMessage> Messages);
public sealed record AssistantReport(string ReportId, string Title, DateOnly From, DateOnly To, IReadOnlyList<ReportRow> Rows);
public sealed record AssistantSuggestion(string ReportId, string Title, string Reason);
public sealed record AssistantChatResponse(string Reply, IReadOnlyList<AssistantReport> Reports, IReadOnlyList<AssistantSuggestion> Suggestions);
public sealed record AssistantStatus(bool Enabled);

/// <summary>Raised when the assistant has no model configured; the API maps it to 503.</summary>
public sealed class AssistantUnavailableException() : Exception("O assistente de relatórios não está habilitado.");

/// <summary>Raised when the model provider fails; the API maps it to 502 without exposing provider details.</summary>
public sealed class AssistantProviderException(Exception inner) : Exception("O assistente está indisponível no momento. Tente novamente em instantes.", inner);

// SDK-neutral boundary to the language model, implemented in Infrastructure.
public sealed record AssistantToolDefinition(string Name, string Description, IReadOnlyDictionary<string, JsonElement> Properties, IReadOnlyList<string> Required);
public sealed record AssistantToolCall(string Id, string Name, IReadOnlyDictionary<string, JsonElement> Input);
public sealed record AssistantToolResult(string ToolCallId, string Content, bool IsError);
public enum AssistantStop { EndTurn, ToolUse, MaxTokens, Refusal, Other }
public sealed record AssistantTurn(string Text, IReadOnlyList<AssistantToolCall> ToolCalls, AssistantStop Stop);

public interface IReportAssistantModel
{
    bool Enabled { get; }
    IReportAssistantConversation Start(string system, IReadOnlyList<AssistantToolDefinition> tools, IReadOnlyList<AssistantChatMessage> history);
}

/// <summary>Keeps the provider's own message history so model output is echoed back unchanged.</summary>
public interface IReportAssistantConversation
{
    Task<AssistantTurn> NextAsync(CancellationToken ct);
    void AddToolResults(IReadOnlyList<AssistantToolResult> results);
}

public sealed class ReportAssistantService(ReportsService reports, IReportAssistantModel model)
{
    public const int MaxMessages = 20;
    public const int MaxMessageChars = 2000;
    public const int MaxTotalChars = 20000;
    public const int MaxModelCalls = 6;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    private const int MaxRowsForModel = 60;

    /// <summary>
    /// Reports whose row labels never identify a patient (Total, doctor, appointment type, product, service,
    /// programme, modality, treatment, prescriber or collaborator). Every other report is redacted for the model.
    /// A report added to the catalogue stays redacted until it is reviewed and listed here.
    /// </summary>
    public static readonly IReadOnlySet<string> NonPersonalLabelReports = new HashSet<string>
    {
        "ocupacao", "no-show", "cancelamento", "remarcacao", "confirmacao", "produtividade", "receita-hora", "ociosidade",
        "antecedencia", "demanda", "perfil", "pontualidade", "recuperacao", "conversao-consulta", "carteira", "programas-vendidos",
        "renovacao", "abandono-programa", "servicos", "consultas-pendentes", "avaliacoes-pendentes", "receita-futura", "obrigacoes",
        "custo-programa", "margem-modalidade", "vendas-injetavel", "vendas-protocolo", "vendas-prescritor", "vendas-colaborador",
        "conversao-prescricoes", "margem-injetavel", "margem-protocolo", "aplicacoes-vendidas", "aplicacoes-realizadas",
        "aplicacoes-pendentes", "adesao",
    };

    /// <summary>Reports reviewed and kept redacted because their labels carry patient identity or free-text references.</summary>
    public static readonly IReadOnlySet<string> PersonalLabelReports = new HashSet<string>
    {
        "novos-agendamentos", "sinais-reserva-60", "ltv", "vencimentos", "recompra", "abandono-tratamento", "insumos",
    };

    private static readonly IReadOnlyList<AssistantToolDefinition> Tools =
    [
        new("list_reports",
            "Lista o catálogo de relatórios da clínica (id, grupo, título, finalidade e regra de cálculo). Não retorna dados. Use para escolher o relatório certo.",
            new Dictionary<string, JsonElement>(), []),
        new("run_report",
            "Executa um relatório do catálogo para um período e devolve os resultados agregados. O período é inclusivo, no fuso da clínica, com no máximo 366 dias. O resultado completo também é mostrado ao administrador no painel do chat.",
            new Dictionary<string, JsonElement>
            {
                ["report_id"] = Schema(new { type = "string", description = "Id do relatório, exatamente como em list_reports." }),
                ["from"] = Schema(new { type = "string", description = "Data inicial AAAA-MM-DD." }),
                ["to"] = Schema(new { type = "string", description = "Data final AAAA-MM-DD." }),
            },
            ["report_id", "from", "to"]),
        new("suggest_reports",
            "Sugere ao administrador relatórios do catálogo que ajudam a responder a pergunta ou a aprofundar a análise. Eles aparecem como atalhos no chat.",
            new Dictionary<string, JsonElement>
            {
                ["suggestions"] = Schema(new
                {
                    type = "array",
                    maxItems = 5,
                    items = new
                    {
                        type = "object",
                        properties = new
                        {
                            report_id = new { type = "string" },
                            reason = new { type = "string", description = "Uma frase curta explicando por que o relatório ajuda." },
                        },
                        required = new[] { "report_id", "reason" },
                    },
                }),
            },
            ["suggestions"]),
    ];

    public AssistantStatus Status() => new(model.Enabled);

    public async Task<AssistantChatResponse> ChatAsync(AssistantChatRequest request, CancellationToken ct)
    {
        if (!model.Enabled) throw new AssistantUnavailableException();
        Validate(request.Messages);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        var directory = await reports.DirectoryAsync(timeout.Token);
        var run = new Run(reports);
        var conversation = model.Start(SystemPrompt(directory.Today), Tools, request.Messages);
        var reply = "";
        try
        {
            for (var call = 0; call < MaxModelCalls; call++)
            {
                var turn = await conversation.NextAsync(timeout.Token);
                if (!string.IsNullOrWhiteSpace(turn.Text)) reply = turn.Text.Trim();
                if (turn.Stop == AssistantStop.Refusal)
                {
                    reply = "Não posso ajudar com esse pedido. Tente reformular a pergunta sobre os relatórios da clínica.";
                    break;
                }
                // A tool input cut off by max_tokens may still parse; never run it.
                if (turn.Stop != AssistantStop.ToolUse || turn.ToolCalls.Count == 0) break;
                var results = new List<AssistantToolResult>();
                // Sequential on purpose: the scoped DbContext is not thread-safe.
                foreach (var tool in turn.ToolCalls) results.Add(await run.ExecuteAsync(tool, timeout.Token));
                conversation.AddToolResults(results);
                if (call == MaxModelCalls - 1 && reply == "")
                    reply = "Executei os relatórios abaixo, mas não consegui concluir a análise. Tente uma pergunta mais específica.";
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            reply = "A análise demorou mais que o esperado. Confira os relatórios já executados ou tente uma pergunta mais específica.";
        }
        if (reply == "") reply = run.Reports.Count > 0 ? "Confira os relatórios abaixo." : "Não consegui responder. Tente reformular a pergunta.";
        return new(reply, run.Reports, run.Suggestions);
    }

    private static void Validate(IReadOnlyList<AssistantChatMessage> messages)
    {
        if (messages.Count is 0 or > MaxMessages) throw new InvalidOperationException($"Envie de 1 a {MaxMessages} mensagens.");
        if (messages.Sum(x => x.Content?.Length ?? 0) > MaxTotalChars) throw new InvalidOperationException("A conversa ficou longa demais. Inicie uma nova conversa.");
        for (var i = 0; i < messages.Count; i++)
        {
            var expected = i % 2 == 0 ? "user" : "assistant";
            if (messages[i].Role != expected) throw new InvalidOperationException("A conversa deve alternar mensagens do administrador e do assistente, começando pelo administrador.");
            if (string.IsNullOrWhiteSpace(messages[i].Content) || messages[i].Content.Length > MaxMessageChars)
                throw new InvalidOperationException($"Cada mensagem deve ter de 1 a {MaxMessageChars} caracteres.");
        }
        if (messages[^1].Role != "user") throw new InvalidOperationException("A última mensagem deve ser do administrador.");
    }

    private static string SystemPrompt(DateOnly today) => $"""
        Você é o assistente de relatórios do administrador de uma clínica no HealthManager, um CRM médico brasileiro.
        Hoje é {today:yyyy-MM-dd} no fuso da clínica.

        Seu trabalho é entender o que o administrador quer saber, escolher os relatórios do catálogo que respondem a isso, executá-los e explicar os resultados.
        - Consulte list_reports para conhecer o catálogo antes de escolher. Use apenas ids do catálogo.
        - Quando o período não for informado, use o mês corrente até hoje e diga qual período usou. Para comparar períodos, execute o mesmo relatório em cada um.
        - Combine vários relatórios quando a pergunta pedir uma visão mais ampla, como o desempenho da agenda ou a saúde financeira.
        - Quando o pedido for vago ou o catálogo não tiver o relatório exato, chame suggest_reports com as opções mais próximas e explique o que cada uma mostra.
        - Ao final, use suggest_reports para indicar até três relatórios que aprofundem a análise.
        - Nunca invente números. Cite apenas valores retornados por run_report. Uma taxa ou margem nula significa indefinida por falta de base ou de custo.
        - Alguns relatórios omitem as linhas individuais de pacientes. Você recebe apenas a contagem e os totais. O administrador vê os detalhes no painel do chat, então indique isso quando for útil.
        - Você só lê relatórios. Não pode alterar dados, agendar, cobrar nem enviar mensagens.
        - Responda em português do Brasil, de forma direta e curta, em texto simples com listas quando ajudar. Valores monetários em R$.
        """;

    private static JsonElement Schema(object value) => JsonSerializer.SerializeToElement(value);

    internal static object ForModel(string id, ReportResult result)
    {
        if (NonPersonalLabelReports.Contains(id))
            return new
            {
                rowCount = result.Rows.Count,
                truncated = result.Rows.Count > MaxRowsForModel,
                rows = result.Rows.Take(MaxRowsForModel).Select(row => new { label = row.Label, metrics = Metrics(row.Metrics) }),
            };
        var total = result.Rows.FirstOrDefault(x => x.Label == "Total");
        var detail = result.Rows.Where(x => x.Label != "Total").ToList();
        return new
        {
            note = "Linhas individuais omitidas por conterem dados de pacientes. O administrador as vê no painel.",
            detailRowCount = detail.Count,
            total = total == null ? null : Metrics(total.Metrics),
            detailMetrics = total != null ? null : detail.SelectMany(x => x.Metrics)
                .Where(m => m.Unit is "brl" or "numero")
                .GroupBy(m => (m.Label, m.Unit))
                .Select(g => new
                {
                    label = g.Key.Label,
                    unit = g.Key.Unit,
                    sum = g.Sum(m => m.Value ?? 0),
                    min = g.Min(m => m.Value),
                    max = g.Max(m => m.Value),
                    undefinedCount = g.Count(m => m.Value == null),
                }),
        };
    }

    private static object Metrics(IEnumerable<ReportMetric> metrics) =>
        metrics.Select(m => new { label = m.Label, value = m.Value, unit = m.Unit });

    private sealed class Run(ReportsService reports)
    {
        private readonly Dictionary<(string, DateOnly, DateOnly), AssistantToolResult> cache = [];
        public List<AssistantReport> Reports { get; } = [];
        public List<AssistantSuggestion> Suggestions { get; } = [];

        public async Task<AssistantToolResult> ExecuteAsync(AssistantToolCall call, CancellationToken ct)
        {
            try
            {
                return call.Name switch
                {
                    "list_reports" => Ok(call, ReportCatalog.Instance.Reports.Select(r => new { id = r.Id, group = r.Group, title = r.Title, purpose = r.Purpose, calculation = r.Calculation })),
                    "run_report" => await RunReportAsync(call, ct),
                    "suggest_reports" => Suggest(call),
                    _ => Error(call, "Ferramenta desconhecida."),
                };
            }
            catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException)
            {
                return Error(call, ex is FormatException or ArgumentException ? "Parâmetros inválidos. Use report_id do catálogo e datas AAAA-MM-DD." : ex.Message);
            }
        }

        private async Task<AssistantToolResult> RunReportAsync(AssistantToolCall call, CancellationToken ct)
        {
            var id = Text(call, "report_id");
            var from = Day(call, "from");
            var to = Day(call, "to");
            if (cache.TryGetValue((id, from, to), out var cached)) return cached with { ToolCallId = call.Id };
            var report = ReportCatalog.Instance.Reports.FirstOrDefault(x => x.Id == id) ?? throw new KeyNotFoundException($"Relatório '{id}' não existe no catálogo.");
            var result = await reports.RunAsync(id, from, to, ct);
            Reports.Add(new(id, report.Title, from, to, result.Rows));
            var output = Ok(call, new { report = report.Title, from = from.ToString("yyyy-MM-dd"), to = to.ToString("yyyy-MM-dd"), result = ForModel(id, result) });
            cache[(id, from, to)] = output;
            return output;
        }

        private AssistantToolResult Suggest(AssistantToolCall call)
        {
            if (!call.Input.TryGetValue("suggestions", out var list) || list.ValueKind != JsonValueKind.Array) throw new FormatException();
            var accepted = 0;
            foreach (var item in list.EnumerateArray().Take(5))
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("report_id", out var idValue) || idValue.ValueKind != JsonValueKind.String) continue;
                var report = ReportCatalog.Instance.Reports.FirstOrDefault(x => x.Id == idValue.GetString());
                if (report == null || Suggestions.Any(x => x.ReportId == report.Id)) continue;
                var reason = item.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString()!.Trim() : "";
                Suggestions.Add(new(report.Id, report.Title, reason.Length > 300 ? reason[..300] : reason));
                accepted++;
            }
            return Ok(call, new { accepted });
        }

        private static string Text(AssistantToolCall call, string key) =>
            call.Input.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : throw new FormatException();
        private static DateOnly Day(AssistantToolCall call, string key) =>
            DateOnly.ParseExact(Text(call, key), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        private static AssistantToolResult Ok(AssistantToolCall call, object value) =>
            new(call.Id, JsonSerializer.Serialize(value, JsonSerializerOptions.Web), false);
        private static AssistantToolResult Error(AssistantToolCall call, string message) => new(call.Id, message, true);
    }
}
