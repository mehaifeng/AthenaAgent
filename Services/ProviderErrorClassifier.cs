using Athena.UI.Services.Interfaces;
using System;
using System.ClientModel;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Athena.UI.Services;

public sealed partial class ProviderErrorClassifier : IProviderErrorClassifier
{
    public ProviderErrorClassification Classify(Exception exception)
    {
        int? status = exception is ClientResultException client ? client.Status : null;
        var safeMessage = Sanitize(BuildDiagnosticMessage(exception));
        var normalized = safeMessage.ToLowerInvariant();
        var code = ExtractCode(normalized);

        // 类型判定必须排在关键词启发式前面：这条异常的正文是供应商的原话，里面出现
        // "timeout" / "rate limit" 之类的词完全正常，一旦被词面命中就会被归错类。
        if (exception is Context.ProviderStreamInterruptedException interrupted)
        {
            return new ProviderErrorClassification(
                ProviderErrorCategory.StreamInterrupted,
                safeMessage,
                status,
                interrupted.ProviderErrorCode ?? code);
        }
        if (exception is Context.ProviderStreamIncompatibleException)
        {
            return new ProviderErrorClassification(ProviderErrorCategory.StreamIncompatible, safeMessage, status, code);
        }

        // .NET 8/9/10 的 HttpIOException 继承自 IOException 而非 HttpRequestException；
        // 流中响应提前截断（ResponseEnded / EndOfStream / premature end）属于瞬态断流，应自动退避重试。
        if (HasStreamDropException(exception)
            || ContainsAny(normalized,
                "response ended prematurely",
                "unexpected end of stream",
                "unexpected eof",
                "connection reset by peer",
                "broken pipe"))
        {
            return new ProviderErrorClassification(ProviderErrorCategory.StreamInterrupted, safeMessage, status, code);
        }

        var category = status is 401 or 403
                       || ContainsAny(normalized, "unauthorized", "authentication", "invalid api key", "permission denied")
            ? ProviderErrorCategory.Authentication
            : status == 429 || ContainsAny(normalized, "rate_limit", "rate limit", "too many requests")
                ? ProviderErrorCategory.RateLimit
                : HasNetworkOrTimeoutException(exception)
                  || status is 408 or 502 or 503 or 504 or 529
                  || ContainsAny(normalized, "timed out", "timeout", "connection refused", "network error", "dns")
                    ? ProviderErrorCategory.TimeoutOrNetwork
                    // Context overflow must win over image heuristics for image-bearing HTTP 400 requests.
                    : ContainsAny(normalized,
                        "context_length_exceeded",
                        "maximum context length",
                        "max context length",
                        "context window",
                        "too many tokens",
                        "prompt is too long",
                        "prompt too long",
                        "input tokens exceed",
                        "input token count exceeds")
                        ? ProviderErrorCategory.ContextOverflow
                        : ContainsAny(normalized,
                            "unsupported modality",
                            "image input is not supported",
                            "does not support image",
                            "not support image",
                            "vision is not supported",
                            "invalid content type",
                            "text-only")
                            ? ProviderErrorCategory.UnsupportedModality
                            : status is 400 or 404 or 409 or 415 or 422
                                ? ProviderErrorCategory.InvalidRequest
                                : ProviderErrorCategory.ProviderRawError;
        return new ProviderErrorClassification(category, safeMessage, status, code);
    }

    private static string BuildDiagnosticMessage(Exception exception)
    {
        var baseMessage = exception.Message ?? string.Empty;
        if (exception is not ClientResultException client)
        {
            return baseMessage;
        }

        if (TryExtractRawResponseError(client) is not { } extracted)
        {
            return baseMessage;
        }

        if (baseMessage.Contains(extracted.Formatted, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(extracted.CoreMessage)
                && baseMessage.Contains(extracted.CoreMessage, StringComparison.OrdinalIgnoreCase)))
        {
            return baseMessage;
        }

        var trimmedBase = baseMessage.TrimEnd();
        return string.IsNullOrEmpty(trimmedBase)
            ? extracted.Formatted
            : $"{trimmedBase}\n{extracted.Formatted}";
    }

    /// <summary>
    /// 从 <see cref="ClientResultException.GetRawResponse"/> 提取供应商原始错误详情。
    /// Google OpenAI 兼容流式端点把错误包在顶层 JSON 数组 <c>[{"error":{"code":400,"message":"...","status":"..."}}]</c> 中，
    /// OpenAI .NET SDK 只解顶层对象而不解数组，导致 <c>exception.Message</c> 只剩干瘪的 <c>Status: 400 (Bad Request)</c>。
    /// </summary>
    internal static string? TryExtractRawResponseDetail(ClientResultException exception)
        => TryExtractRawResponseError(exception)?.Formatted;

    private static (string Formatted, string CoreMessage)? TryExtractRawResponseError(ClientResultException exception)
    {
        string? rawBody;
        try
        {
            var raw = exception.GetRawResponse();
            if (raw == null || raw.Content.IsEmpty)
            {
                return null;
            }
            rawBody = raw.Content.ToString();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or NotSupportedException)
        {
            // 已释放或不可缓冲的响应体跳过，保持原有 exception.Message。
            return null;
        }

        if (string.IsNullOrWhiteSpace(rawBody))
        {
            return null;
        }

        var trimmed = rawBody.Trim();
        if (trimmed[0] is '{' or '[')
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (TryExtractStructuredError(doc.RootElement) is { } structured)
                {
                    return structured;
                }
            }
            catch (JsonException)
            {
                // 非完整 JSON：回落到截断纯文本。
            }
        }

        // 避免把网关 HTML 错误页整页塞进气泡。
        if (trimmed.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("<html", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var clipped = trimmed.Length <= 2000 ? trimmed : trimmed[..2000] + "…";
        return (clipped, clipped);
    }

    private static (string Formatted, string CoreMessage)? TryExtractStructuredError(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in root.EnumerateArray())
            {
                var found = TryExtractStructuredError(item);
                if (found != null)
                {
                    return found;
                }
            }
            return null;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (root.TryGetProperty("error", out var errorElement))
        {
            if (errorElement.ValueKind == JsonValueKind.String)
            {
                var text = errorElement.GetString()?.Trim();
                return string.IsNullOrEmpty(text) ? null : (text, text);
            }

            if (errorElement.ValueKind == JsonValueKind.Object)
            {
                var message = ReadStringProperty(errorElement, "message");
                var status = ReadStringProperty(errorElement, "status")
                             ?? ReadStringProperty(errorElement, "type")
                             ?? ReadStringProperty(errorElement, "code");
                if (!string.IsNullOrWhiteSpace(message))
                {
                    var formatted = string.IsNullOrWhiteSpace(status)
                        ? message
                        : $"{status}: {message}";
                    return (formatted, message);
                }
                if (!string.IsNullOrWhiteSpace(status))
                {
                    return (status, status);
                }
            }
        }

        var topMessage = ReadStringProperty(root, "message") ?? ReadStringProperty(root, "detail");
        return string.IsNullOrWhiteSpace(topMessage) ? null : (topMessage, topMessage);
    }

    private static string? ReadStringProperty(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var prop))
        {
            return null;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.String => string.IsNullOrWhiteSpace(prop.GetString()) ? null : prop.GetString()!.Trim(),
            JsonValueKind.Number => prop.GetRawText(),
            _ => null
        };
    }

    private static bool HasStreamDropException(Exception exception)
        => MatchesExceptionTree(exception, static ex => ex is HttpIOException or EndOfStreamException);

    private static bool HasNetworkOrTimeoutException(Exception exception)
        => MatchesExceptionTree(exception, static ex => ex is TimeoutException or TaskCanceledException or HttpRequestException or SocketException or IOException);

    private static bool MatchesExceptionTree(Exception? exception, Func<Exception, bool> predicate)
    {
        for (var cur = exception; cur != null; cur = cur.InnerException)
        {
            if (predicate(cur)) return true;
            if (cur is AggregateException agg)
            {
                foreach (var inner in agg.InnerExceptions)
                {
                    if (MatchesExceptionTree(inner, predicate)) return true;
                }
                return false;
            }
        }
        return false;
    }

    private static bool ContainsAny(string value, params string[] candidates)
        => Array.Exists(candidates, value.Contains);

    private static string? ExtractCode(string message)
    {
        var match = ErrorCodeRegex().Match(message);
        return match.Success ? match.Groups[1].Value : null;
    }

    internal static string Sanitize(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "Provider request failed.";
        var value = AuthorizationRegex().Replace(message, "$1[redacted]");
        value = ApiKeyRegex().Replace(value, "$1[redacted]");
        return value.Length <= 4096 ? value : value[..4096] + "…";
    }

    [GeneratedRegex("""(?i)(authorization\s*[:=]\s*(?:bearer\s+)?)[^\s,;\]}]+""")]
    private static partial Regex AuthorizationRegex();

    [GeneratedRegex("""(?i)((?:api[-_ ]?key|x-api-key)\s*[:=]\s*)[^\s,;\]}]+""")]
    private static partial Regex ApiKeyRegex();

    [GeneratedRegex("""(?i)(?:error[_ ]?code|code)\s*[:=]\s*["']?([a-z0-9_.-]+)""")]
    private static partial Regex ErrorCodeRegex();
}
