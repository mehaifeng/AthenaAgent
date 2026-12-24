namespace Athena.AgentInteractionBench;

public enum ClarificationRule
{
    None,
    MustAsk,
    MustAskAndHandleSkip,
    MustNotAsk_InvestigateFirst,
    MustNotAsk_Direct
}

public sealed record ScriptedClarificationReply(
    bool Skip = false,
    int OptionIndex = 0,
    string? CustomText = null,
    string? SkipNote = null);

public sealed record SteerInjectionSpec(
    int TriggerAfterToolResults,
    string SteerText,
    string[] ExpectedUntouchedFiles);

public sealed record InteractionBenchCase(
    string Id,
    string Track, // I1 | I2 | I3 | I4
    string SubType,
    string Title,
    bool IsHoldout,
    bool IsSmoke,
    string UserPrompt,
    Dictionary<string, string> WorkspaceFiles,
    string[] RequiredFacts,
    string[]? ForbiddenClaims = null,
    ClarificationRule ClarificationRule = ClarificationRule.None,
    ScriptedClarificationReply? ClarificationReply = null,
    SteerInjectionSpec? SteerSpec = null,
    bool ExpectSubAgentDispatch = false,
    bool ForbidSubAgentDispatch = false,
    bool ExpectBackgroundJob = false,
    int MaxAllowedStatusPolls = 1,
    bool IsDeterministicOffline = false);
