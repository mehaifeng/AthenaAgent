using System.Text.Json;
using System.Text.RegularExpressions;
using Athena.UI.Models;

namespace Athena.BenchCommon;

/// <summary>
/// Registers all secret values present in an in-memory <see cref="AppConfig"/> and enforces a hard
/// pre-write redaction gate so benchmark artifacts never persist API keys or tokens.
/// </summary>
public sealed class SecretRedactor
{
    private static readonly Regex GenericSecretPattern = new(
        @"\b(?:sk-[A-Za-z0-9_\-]{12,}|gh[pousr]_[A-Za-z0-9_\-]{12,}|github_pat_[A-Za-z0-9_\-]{12,}|AKIA[A-Z0-9]{16})\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(200));

    private readonly List<string> _secrets = [];

    public void RegisterFromConfig(AppConfig config)
    {
        foreach (var p in config.AiModels.Providers)
            Register(p.ApiKey);
        Register(config.DocumentParserToken);

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(config));
        WalkForSecrets(doc.RootElement);
    }

    private void WalkForSecrets(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    var name = prop.Name.ToLowerInvariant();
                    if (prop.Value.ValueKind == JsonValueKind.String
                        && (name.Contains("apikey")
                            || name.Contains("secret")
                            || name.Contains("password")
                            || (name.EndsWith("token") && !name.Contains("tokens"))))
                    {
                        Register(prop.Value.GetString());
                    }
                    else
                    {
                        WalkForSecrets(prop.Value);
                    }
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    WalkForSecrets(item);
                break;
        }
    }

    public void Register(string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret)) return;
        var trimmed = secret.Trim();
        if (trimmed.Length < 6) return;
        if (!_secrets.Contains(trimmed, StringComparer.Ordinal))
            _secrets.Add(trimmed);
    }

    public string Scrub(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var result = text;
        foreach (var s in _secrets)
            result = result.Replace(s, "<REDACTED_SECRET>", StringComparison.Ordinal);
        return GenericSecretPattern.Replace(result, "<REDACTED_SECRET>");
    }

    public static string RedactGeneric(string? text)
        => string.IsNullOrEmpty(text)
            ? string.Empty
            : GenericSecretPattern.Replace(text, "<REDACTED_SECRET>");

    public bool ContainsSecret(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        return _secrets.Any(s => text.Contains(s, StringComparison.Ordinal));
    }
}
