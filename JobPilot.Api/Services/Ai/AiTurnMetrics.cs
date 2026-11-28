namespace JobPilot.Api.Services.Ai;

// Scope usage to one agent turn, including retries performed below the provider abstraction.
internal sealed class AiTurnMetrics : IDisposable
{
    private static readonly AsyncLocal<AiTurnMetrics?> Scope = new();
    private readonly AiTurnMetrics? previous = Scope.Value;

    public AiTurnMetrics() => Scope.Value = this;

    public int? InputTokens { get; private set; }
    public int? OutputTokens { get; private set; }
    public int Retries { get; private set; }

    public static void Record(int? input, int? output, bool retry = false)
    {
        if (Scope.Value is not { } turn)
            return;
        if (input is int inputCount)
            turn.InputTokens = turn.InputTokens.GetValueOrDefault() + inputCount;
        if (output is int outputCount)
            turn.OutputTokens = turn.OutputTokens.GetValueOrDefault() + outputCount;
        if (retry)
            turn.Retries++;
    }

    public void Dispose() => Scope.Value = previous;
}
