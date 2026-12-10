using System.Text.Json;
using Anthropic;
using Anthropic.Models.Beta.Messages;
using HealthManager.Application;

namespace HealthManager.Infrastructure.Integrations;

/// <summary>Disabled when ANTHROPIC_API_KEY is not configured.</summary>
public sealed class AnthropicReportAssistantModel(AnthropicClient? client, string model) : IReportAssistantModel
{
    public const string DefaultModel = "claude-opus-5-5";
    public bool Enabled => client != null;

    public IReportAssistantConversation Start(string system, IReadOnlyList<AssistantToolDefinition> tools, IReadOnlyList<AssistantChatMessage> history) =>
        new Conversation(client ?? throw new AssistantUnavailableException(), model, system, tools, history);

    private sealed class Conversation : IReportAssistantConversation
    {
        private readonly AnthropicClient client;
        private readonly string model;
        private readonly string system;
        private readonly List<BetaToolUnion> tools;
        private readonly List<BetaMessageParam> messages;

        public Conversation(AnthropicClient client, string model, string system, IReadOnlyList<AssistantToolDefinition> tools, IReadOnlyList<AssistantChatMessage> history)
        {
            this.client = client;
            this.model = model;
            this.system = system;
            this.tools = tools.Select(t => (BetaToolUnion)new BetaTool
            {
                Name = t.Name,
                Description = t.Description,
                InputSchema = new() { Properties = t.Properties.ToDictionary(), Required = [.. t.Required] },
            }).ToList();
            messages = history.Select(m => m.Role == "user"
                ? (BetaMessageParam)new BetaUserMessageParam { Content = m.Content }
                : new BetaAssistantMessageParam { Content = m.Content }).ToList();
        }

        public async Task<AssistantTurn> NextAsync(CancellationToken ct)
        {
            BetaMessage response;
            try
            {
                response = await Send(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new AssistantProviderException(ex);
            }
            return Read(response);
        }

        private Task<BetaMessage> Send(CancellationToken ct) =>
            client.Beta.Messages.Create(new MessageCreateParams
            {
                Model = model,
                MaxTokens = 4096,
                System = system,
                Tools = tools,
                Messages = messages,
                OutputConfig = new() { Effort = Effort.Medium },
                // Re-serve refused requests on the recommended fallback model.
                Betas = ["server-side-fallback-2026-07-01"],
                Fallbacks = new Default(),
            }, ct);

        private AssistantTurn Read(BetaMessage response)
        {
            // Echo every block unchanged (thinking blocks must keep their signature).
            messages.Add(new BetaAssistantMessageParam { Content = response.Content.Select(b => new BetaContentBlockParam(b.Json)).ToList() });

            var text = new List<string>();
            var calls = new List<AssistantToolCall>();
            foreach (var block in response.Content)
            {
                if (block.TryPickText(out var t)) text.Add(t.Text);
                else if (block.TryPickToolUse(out var use))
                    calls.Add(new(use.ID, use.Name, use.Input.ToDictionary(x => x.Key, x => x.Value)));
            }
            var stop = response.StopReason?.Raw() switch
            {
                "end_turn" => AssistantStop.EndTurn,
                "tool_use" => AssistantStop.ToolUse,
                "max_tokens" => AssistantStop.MaxTokens,
                "refusal" => AssistantStop.Refusal,
                _ => AssistantStop.Other,
            };
            return new(string.Join("\n\n", text), calls, stop);
        }

        public void AddToolResults(IReadOnlyList<AssistantToolResult> results) =>
            // All results of one turn go back in a single user message.
            messages.Add(new BetaUserMessageParam
            {
                Content = results.Select(r => (BetaContentBlockParam)new BetaToolResultBlockParam
                {
                    ToolUseID = r.ToolCallId,
                    Content = r.Content,
                    IsError = r.IsError,
                }).ToList(),
            });
    }
}
