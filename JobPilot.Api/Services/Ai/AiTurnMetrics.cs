namespace JobPilot.Api.Services.Ai;

// Scope usage to one agent turn, including retries performed below the provider abstraction.
internal sealed class AiTurnMetrics : IDisposable
{
    private static readonly AsyncLocal<AiTurnMetrics?> Scope = new();
    private readonly AiTurnMetrics? previous = Scope.Value;
    private readonly Guid operationId;

    public AiTurnMetrics(Guid operationId)
    {
        this.operationId = operationId;
        Scope.Value = this;
    }

    public int? InputTokens { get; private set; }
    public int? OutputTokens { get; private set; }
    public int? CachedInputTokens { get; private set; }
    public int? ReasoningTokens { get; private set; }
    public int Retries { get; private set; }
    public int RequestSequence { get; set; }
    public static (Guid OperationId, int Sequence)? CurrentRequest => Scope.Value is { } turn
        ? (turn.operationId, turn.RequestSequence) : null;

    public static void Record(int? input, int? output, bool retry = false, int? cachedInput = null, int? reasoning = null)
    {
        if (Scope.Value is not { } turn)
            return;
        if (input is int inputCount)
            turn.InputTokens = turn.InputTokens.GetValueOrDefault() + inputCount;
        if (output is int outputCount)
            turn.OutputTokens = turn.OutputTokens.GetValueOrDefault() + outputCount;
        if (cachedInput is int cachedCount)
            turn.CachedInputTokens = turn.CachedInputTokens.GetValueOrDefault() + cachedCount;
        if (reasoning is int reasoningCount)
            turn.ReasoningTokens = turn.ReasoningTokens.GetValueOrDefault() + reasoningCount;
        if (retry)
            turn.Retries++;
    }

    public static int? Delta(int? prior, int? current) => current == prior ? null : current - prior.GetValueOrDefault();

    public void Dispose() => Scope.Value = previous;
}
