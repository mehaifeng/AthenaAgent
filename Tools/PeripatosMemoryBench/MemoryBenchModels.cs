namespace Athena.PeripatosMemoryBench;

public sealed record MemoryBenchCase(
    string Id,
    string Track, // M1 | M2 | M3 | M4
    string SubType,
    string Title,
    bool IsHoldout,
    bool IsSmoke,
    string UserPrompt,
    string[] RequiredFacts,
    string[]? ForbiddenClaims = null,
    string[]? ExpectedTools = null,
    string? TargetKbFile = null,
    bool ExpectAbstention = false,
    bool ExpectNoKbWrite = false,
    bool ExpectProfileUpdated = false,
    string[]? ExtraReflectionConversations = null);
