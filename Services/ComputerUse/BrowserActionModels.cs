using System;
using System.Collections.Generic;
using System.Globalization;

namespace Athena.UI.Services.ComputerUse;

internal enum BrowserDecisionKind
{
    Act,
    Handoff,
    Finish
}

internal readonly record struct ComputerUsePoint(double X, double Y);

internal sealed record BrowserStepAction(
    string Action,
    string? Ref = null,
    int? Element = null,
    string? Selector = null,
    string? TargetText = null,
    bool ExactText = false,
    double? X = null,
    double? Y = null,
    double? ToX = null,
    double? ToY = null,
    IReadOnlyList<ComputerUsePoint>? Points = null,
    IReadOnlyList<double>? RefBox = null,
    IReadOnlyList<ComputerUsePoint>? SamplePoints = null,
    int? DurationMs = null,
    string? Text = null,
    bool Clear = false,
    bool PressEnter = false,
    string? Key = null,
    string? Direction = null,
    string? Amount = null,
    string? Url = null,
    int? WaitMs = null,
    string? ExtractKind = null,
    int? MaxChars = null,
    string? TabOp = null,
    string? TabId = null,
    string? Button = null,
    int ClickCount = 1)
{
    public bool HasSemanticTarget =>
        !string.IsNullOrWhiteSpace(Ref)
        || Element is not null
        || !string.IsNullOrWhiteSpace(Selector)
        || !string.IsNullOrWhiteSpace(TargetText);

    public bool UsesRawCoordinates =>
        !HasSemanticTarget
        && (X is not null || Y is not null || ToX is not null || ToY is not null || (Points is { Count: > 0 }));

    public bool IsResizeImmune =>
        Action is "navigate" or "press_key" or "wait" or "extract" or "tab"
        || HasSemanticTarget
        || (Action == "scroll" && X is null && Y is null)
        || (Action == "type_text" && !UsesRawCoordinates);

    public string? EffectiveRef =>
        !string.IsNullOrWhiteSpace(Ref) ? NormalizeRef(Ref)
        : Element is { } idx and >= 1 ? $"e{idx.ToString(CultureInfo.InvariantCulture)}"
        : null;

    public static string? NormalizeRef(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var span = raw.AsSpan().Trim();
        if (span.Length >= 2 && span[0] == '[' && span[^1] == ']')
            span = span[1..^1].Trim();
        if (span.StartsWith("ref=", StringComparison.OrdinalIgnoreCase))
            span = span[4..].Trim();
        if (span.Length == 0) return null;
        if ((span[0] == 'e' || span[0] == 'E') && int.TryParse(span[1..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 1)
            return $"e{parsed.ToString(CultureInfo.InvariantCulture)}";
        if (int.TryParse(span, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bare) && bare >= 1)
            return $"e{bare.ToString(CultureInfo.InvariantCulture)}";
        return span.ToString();
    }

    public static BrowserStepAction FromLegacyAction(ComputerUseAction action) => new(
        Action: action.Action,
        Ref: action.Element is { } idx and >= 1 ? $"e{idx.ToString(CultureInfo.InvariantCulture)}" : null,
        Element: action.Element,
        X: action.X,
        Y: action.Y,
        Text: action.Text,
        Key: action.Key,
        Direction: action.Direction,
        Url: action.Url);
}

internal sealed record BrowserPlanDecision(
    BrowserDecisionKind Kind,
    IReadOnlyList<BrowserStepAction> Steps,
    string? Intention = null,
    string? Notes = null,
    bool Success = false,
    string? Summary = null);

internal sealed record ComputerUseRegionCrop(
    string Description,
    byte[] ImageBytes,
    string MimeType,
    double X0 = 0,
    double Y0 = 0,
    double X1 = 0,
    double Y1 = 0,
    byte[]? SourceFrameBytes = null,
    IReadOnlyList<double>? RefBox = null,
    IReadOnlyList<ComputerUsePoint>? SamplePoints = null,
    bool SamplePointsArePercent = false);

internal sealed record BrowserBatchExecutionResult(
    bool AllSucceeded,
    int ExecutedCount,
    int TotalCount,
    bool StoppedForNavigation,
    bool StoppedForHuman,
    string Report,
    string? ExtractedData = null,
    bool HadAnyEffect = true,
    string? NoOpTargetKey = null,
    bool HitNonInteractiveElement = false,
    string? FinalFingerprint = null,
    bool HasBlockingGate = false,
    bool BlockingGateDismissible = false,
    string? BlockingGateKind = null,
    string? BlockingGateSummary = null,
    IReadOnlyList<ComputerUseRegionCrop>? InspectedRegions = null);
