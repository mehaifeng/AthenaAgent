using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Athena.UI.Models;

/// <summary>ask_user 工具入参中的单个选项。</summary>
public sealed class UserClarificationOptionInput
{
    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("recommended")]
    public bool Recommended { get; set; }
}

/// <summary>ask_user 工具入参中的单个问题。</summary>
public sealed class UserClarificationQuestionInput
{
    [JsonPropertyName("header")]
    public string? Header { get; set; }

    [JsonPropertyName("question")]
    public string Question { get; set; } = string.Empty;

    [JsonPropertyName("options")]
    public UserClarificationOptionInput[] Options { get; set; } = [];

    [JsonPropertyName("allowMultiple")]
    public bool AllowMultiple { get; set; }

    // 兼容模型偶发输出 snake_case / 别名字段（例如 allow_multiple）。
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    internal bool ResolveAllowMultiple()
    {
        if (AllowMultiple) return true;
        if (ExtensionData == null) return false;
        foreach (var (key, value) in ExtensionData)
        {
            var canonical = key.Replace("_", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
            if (canonical is "allowmultiple" or "multiselect" or "ismultiselect"
                && value.ValueKind == JsonValueKind.True)
            {
                return true;
            }
        }
        return false;
    }
}

public sealed record UserClarificationOption(
    string RawLabel,
    string DisplayLabel,
    string? Description,
    bool IsRecommended);

public sealed record UserClarificationQuestion(
    int Index,
    string? Header,
    string Question,
    bool AllowMultiple,
    IReadOnlyList<UserClarificationOption> Options);

public sealed record UserClarificationRequest(
    string RequestId,
    string? ConversationId,
    string? Title,
    IReadOnlyList<UserClarificationQuestion> Questions);

public enum UserClarificationOutcome
{
    Answered,
    Skipped,
    Cancelled
}

public sealed record UserClarificationAnswer(
    int QuestionIndex,
    string? Header,
    string Question,
    IReadOnlyList<string> SelectedOptions,
    string? CustomText);

public sealed record UserClarificationResponse(
    UserClarificationOutcome Outcome,
    IReadOnlyList<UserClarificationAnswer> Answers,
    string? Note = null);

/// <summary>
/// ask_user 入参语义归一化与纯文本摘要格式化（无 UI 依赖）。
/// </summary>
public static partial class UserClarificationNormalizer
{
    public const int MinQuestions = 1;
    public const int MaxQuestions = 4;
    public const int MinOptions = 2;
    public const int MaxOptions = 5;
    public const int MaxTitleLength = 80;
    public const int MaxHeaderLength = 24;
    public const int MaxQuestionLength = 400;
    public const int MaxOptionLabelLength = 100;
    public const int MaxOptionDescriptionLength = 200;

    [GeneratedRegex(@"^\s*(?:\(\s*(?:recommended|推荐)\s*\)|（\s*推荐\s*）|\[\s*(?:recommended|推荐)\s*\])\s*", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingRecommendedRegex();

    [GeneratedRegex(@"\s*(?:\(\s*(?:recommended|推荐)\s*\)|（\s*推荐\s*）|\[\s*(?:recommended|推荐)\s*\])\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingRecommendedRegex();

    public static bool TryBuildRequest(
        UserClarificationQuestionInput[]? questions,
        string? title,
        string? conversationId,
        out UserClarificationRequest? request,
        out string? error)
    {
        request = null;
        error = null;

        if (questions == null || questions.Length < MinQuestions || questions.Length > MaxQuestions)
        {
            error = $"ask_user requires between {MinQuestions} and {MaxQuestions} questions.";
            return false;
        }

        string? normalizedTitle = null;
        if (!string.IsNullOrWhiteSpace(title))
        {
            normalizedTitle = CollapseWhitespace(title);
            if (normalizedTitle.Length > MaxTitleLength)
            {
                error = $"title must contain at most {MaxTitleLength} characters.";
                return false;
            }
        }

        var normalizedQuestions = new List<UserClarificationQuestion>(questions.Length);
        for (int qIndex = 0; qIndex < questions.Length; qIndex++)
        {
            var qInput = questions[qIndex];
            if (qInput == null)
            {
                error = $"Question #{qIndex + 1} cannot be null.";
                return false;
            }

            var questionText = qInput.Question?.Trim() ?? string.Empty;
            if (questionText.Length == 0)
            {
                error = $"Question #{qIndex + 1} must have non-empty question text.";
                return false;
            }
            if (questionText.Length > MaxQuestionLength)
            {
                error = $"Question #{qIndex + 1} exceeds {MaxQuestionLength} characters.";
                return false;
            }

            string? header = null;
            if (!string.IsNullOrWhiteSpace(qInput.Header))
            {
                header = CollapseWhitespace(qInput.Header);
                if (header.Length > MaxHeaderLength)
                {
                    error = $"Question #{qIndex + 1} header exceeds {MaxHeaderLength} characters.";
                    return false;
                }
            }

            if (qInput.Options == null || qInput.Options.Length < MinOptions || qInput.Options.Length > MaxOptions)
            {
                error = $"Question #{qIndex + 1} must provide between {MinOptions} and {MaxOptions} options.";
                return false;
            }

            var seenLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var options = new List<UserClarificationOption>(qInput.Options.Length);
            var hasRecommended = false;

            for (int oIndex = 0; oIndex < qInput.Options.Length; oIndex++)
            {
                var oInput = qInput.Options[oIndex];
                if (oInput == null)
                {
                    error = $"Question #{qIndex + 1}, option #{oIndex + 1} cannot be null.";
                    return false;
                }

                var rawLabel = CollapseWhitespace(oInput.Label ?? string.Empty);
                if (rawLabel.Length == 0)
                {
                    error = $"Question #{qIndex + 1}, option #{oIndex + 1} must have a non-empty label.";
                    return false;
                }
                if (rawLabel.Length > MaxOptionLabelLength)
                {
                    error = $"Question #{qIndex + 1}, option #{oIndex + 1} label exceeds {MaxOptionLabelLength} characters.";
                    return false;
                }

                string? description = null;
                if (!string.IsNullOrWhiteSpace(oInput.Description))
                {
                    description = CollapseWhitespace(oInput.Description);
                    if (description.Length > MaxOptionDescriptionLength)
                    {
                        error = $"Question #{qIndex + 1}, option #{oIndex + 1} description exceeds {MaxOptionDescriptionLength} characters.";
                        return false;
                    }
                }

                var (displayLabel, markerFound) = StripRecommendedMarker(rawLabel);
                var isRecommended = !hasRecommended && (oInput.Recommended || markerFound);
                if (isRecommended) hasRecommended = true;

                // 以展示名去重，防止出现 "SQLite" 与 "SQLite (Recommended)" 两条重复选项。
                if (!seenLabels.Add(displayLabel))
                {
                    error = $"Question #{qIndex + 1} contains duplicate option label '{displayLabel}'.";
                    return false;
                }

                options.Add(new UserClarificationOption(rawLabel, displayLabel, description, isRecommended));
            }

            normalizedQuestions.Add(new UserClarificationQuestion(
                qIndex,
                header,
                questionText,
                qInput.ResolveAllowMultiple(),
                options));
        }

        request = new UserClarificationRequest(
            Guid.NewGuid().ToString("N"),
            string.IsNullOrWhiteSpace(conversationId) ? null : conversationId,
            normalizedTitle,
            normalizedQuestions);
        return true;
    }

    public static (string DisplayLabel, bool HadRecommendedMarker) StripRecommendedMarker(string rawLabel)
    {
        var stripped = LeadingRecommendedRegex().Replace(rawLabel, string.Empty);
        var hadLeading = !string.Equals(stripped, rawLabel, StringComparison.Ordinal);
        var afterTrailing = TrailingRecommendedRegex().Replace(stripped, string.Empty);
        var hadTrailing = !string.Equals(afterTrailing, stripped, StringComparison.Ordinal);

        var cleaned = afterTrailing.Trim();
        if (cleaned.Length == 0) cleaned = rawLabel.Trim();
        return (cleaned, hadLeading || hadTrailing);
    }

    public static string FormatAnsweredMessage(UserClarificationResponse response)
    {
        var sb = new StringBuilder();
        sb.AppendLine("User answered the clarification questions:");
        foreach (var answer in response.Answers)
        {
            var prefix = string.IsNullOrWhiteSpace(answer.Header)
                ? $"Q{answer.QuestionIndex + 1}: {answer.Question}"
                : $"Q{answer.QuestionIndex + 1} [{answer.Header}]: {answer.Question}";
            sb.AppendLine(prefix);

            var parts = new List<string>();
            if (answer.SelectedOptions.Count > 0)
            {
                parts.Add(string.Join(", ", answer.SelectedOptions));
            }
            if (!string.IsNullOrWhiteSpace(answer.CustomText))
            {
                parts.Add($"Custom: {answer.CustomText.Trim()}");
            }
            sb.Append("-> ").AppendLine(parts.Count > 0 ? string.Join(" | ", parts) : "(no selection)");
        }
        return sb.ToString().TrimEnd();
    }

    public static string FormatSkippedMessage(string? note)
    {
        var baseText = "User skipped clarification. Proceed using your recommended defaults, state key assumptions briefly, and do not re-ask the same questions.";
        return string.IsNullOrWhiteSpace(note)
            ? baseText
            : $"{baseText} User note: {note.Trim()}";
    }

    private static string CollapseWhitespace(string value)
        => string.IsNullOrEmpty(value)
            ? string.Empty
            : Regex.Replace(value, @"\s+", " ").Trim();
}
