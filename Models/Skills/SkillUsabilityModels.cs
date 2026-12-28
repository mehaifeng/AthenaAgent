using System;
using System.Collections.Generic;

namespace Athena.UI.Models.Skills;

public enum SkillUsabilityStatus
{
    NotChecked,
    Checking,
    Ready,
    MissingRequirements,
    NeedsConfirmation,
    Incompatible,
    CheckFailed
}

public enum SkillRequirementStatus
{
    Satisfied,
    Missing,
    NeedsConfirmation,
    Unsupported
}

public sealed class SkillSoftwareRequirement
{
    public string Name { get; set; } = string.Empty;
    public string Kind { get; set; } = "cli"; // cli | runtime | package | app
    public List<string> BinaryNames { get; set; } = new();
    public string? MinVersion { get; set; }
    public bool Required { get; set; } = true;
    public string PurposeZh { get; set; } = string.Empty;
    public string PurposeEn { get; set; } = string.Empty;
    public SkillRequirementStatus Status { get; set; } = SkillRequirementStatus.NeedsConfirmation;
    public bool UserConfirmed { get; set; }
    public string? DetectedVersion { get; set; }
    public string? DetectedPath { get; set; }

    public string GetPurpose(bool isChinese) => isChinese
        ? (!string.IsNullOrWhiteSpace(PurposeZh) ? PurposeZh : PurposeEn)
        : (!string.IsNullOrWhiteSpace(PurposeEn) ? PurposeEn : PurposeZh);

    public SkillSoftwareRequirement Clone() => new()
    {
        Name = Name,
        Kind = Kind,
        BinaryNames = new List<string>(BinaryNames),
        MinVersion = MinVersion,
        Required = Required,
        PurposeZh = PurposeZh,
        PurposeEn = PurposeEn,
        Status = Status,
        UserConfirmed = UserConfirmed,
        DetectedVersion = DetectedVersion,
        DetectedPath = DetectedPath
    };
}

public sealed class SkillCredentialRequirement
{
    public string Name { get; set; } = string.Empty;
    public string Kind { get; set; } = "env_var"; // env_var | cli_login | api_key | oauth_or_account | config_file
    public List<string> EnvVars { get; set; } = new();
    public string? CliTool { get; set; }
    public bool Required { get; set; } = true;
    public string PurposeZh { get; set; } = string.Empty;
    public string PurposeEn { get; set; } = string.Empty;
    public string HintZh { get; set; } = string.Empty;
    public string HintEn { get; set; } = string.Empty;
    public SkillRequirementStatus Status { get; set; } = SkillRequirementStatus.NeedsConfirmation;
    public bool UserConfirmed { get; set; }

    public string GetPurpose(bool isChinese) => isChinese
        ? (!string.IsNullOrWhiteSpace(PurposeZh) ? PurposeZh : PurposeEn)
        : (!string.IsNullOrWhiteSpace(PurposeEn) ? PurposeEn : PurposeZh);

    public string GetHint(bool isChinese) => isChinese
        ? (!string.IsNullOrWhiteSpace(HintZh) ? HintZh : HintEn)
        : (!string.IsNullOrWhiteSpace(HintEn) ? HintEn : HintZh);

    public SkillCredentialRequirement Clone() => new()
    {
        Name = Name,
        Kind = Kind,
        EnvVars = new List<string>(EnvVars),
        CliTool = CliTool,
        Required = Required,
        PurposeZh = PurposeZh,
        PurposeEn = PurposeEn,
        HintZh = HintZh,
        HintEn = HintEn,
        Status = Status,
        UserConfirmed = UserConfirmed
    };
}

public sealed class SkillCapabilityRequirement
{
    public string Kind { get; set; } = "mcp_server"; // mcp_server | builtin_tool | external_client_specific
    public string Name { get; set; } = string.Empty;
    public bool Required { get; set; } = true;
    public string NoteZh { get; set; } = string.Empty;
    public string NoteEn { get; set; } = string.Empty;
    public SkillRequirementStatus Status { get; set; } = SkillRequirementStatus.NeedsConfirmation;
    public bool UserConfirmed { get; set; }

    public string GetNote(bool isChinese) => isChinese
        ? (!string.IsNullOrWhiteSpace(NoteZh) ? NoteZh : NoteEn)
        : (!string.IsNullOrWhiteSpace(NoteEn) ? NoteEn : NoteZh);

    public SkillCapabilityRequirement Clone() => new()
    {
        Kind = Kind,
        Name = Name,
        Required = Required,
        NoteZh = NoteZh,
        NoteEn = NoteEn,
        Status = Status,
        UserConfirmed = UserConfirmed
    };
}

public sealed class SkillUsabilityReport
{
    public string StableKey { get; set; } = string.Empty;
    public string SkillName { get; set; } = string.Empty;
    public string ContentSha256 { get; set; } = string.Empty;
    public DateTimeOffset CheckedAtUtc { get; set; }
    public string? ModelUsed { get; set; }
    public List<string> SupportedOs { get; set; } = new();
    public bool CurrentOsCompatible { get; set; } = true;
    public string OsNoteZh { get; set; } = string.Empty;
    public string OsNoteEn { get; set; } = string.Empty;
    public List<SkillSoftwareRequirement> SoftwareDependencies { get; set; } = new();
    public List<SkillCredentialRequirement> Credentials { get; set; } = new();
    public List<SkillCapabilityRequirement> Capabilities { get; set; } = new();
    public List<string> ConfirmedItemKeys { get; set; } = new();
    public string SummaryZh { get; set; } = string.Empty;
    public string SummaryEn { get; set; } = string.Empty;
    public SkillUsabilityStatus OverallStatus { get; set; } = SkillUsabilityStatus.NotChecked;
    public string? ErrorMessage { get; set; }

    public string GetSummary(bool isChinese) => isChinese
        ? (!string.IsNullOrWhiteSpace(SummaryZh) ? SummaryZh : SummaryEn)
        : (!string.IsNullOrWhiteSpace(SummaryEn) ? SummaryEn : SummaryZh);

    public string GetOsNote(bool isChinese) => isChinese
        ? (!string.IsNullOrWhiteSpace(OsNoteZh) ? OsNoteZh : OsNoteEn)
        : (!string.IsNullOrWhiteSpace(OsNoteEn) ? OsNoteEn : OsNoteZh);

    public static string MakeSoftwareKey(string name) => $"sw:{(name ?? string.Empty).Trim().ToLowerInvariant()}";
    public static string MakeCredentialKey(string name) => $"cred:{(name ?? string.Empty).Trim().ToLowerInvariant()}";
    public static string MakeCapabilityKey(string name) => $"cap:{(name ?? string.Empty).Trim().ToLowerInvariant()}";

    public SkillUsabilityReport Clone() => new()
    {
        StableKey = StableKey,
        SkillName = SkillName,
        ContentSha256 = ContentSha256,
        CheckedAtUtc = CheckedAtUtc,
        ModelUsed = ModelUsed,
        SupportedOs = new List<string>(SupportedOs),
        CurrentOsCompatible = CurrentOsCompatible,
        OsNoteZh = OsNoteZh,
        OsNoteEn = OsNoteEn,
        SoftwareDependencies = SoftwareDependencies.ConvertAll(item => item.Clone()),
        Credentials = Credentials.ConvertAll(item => item.Clone()),
        Capabilities = Capabilities.ConvertAll(item => item.Clone()),
        ConfirmedItemKeys = new List<string>(ConfirmedItemKeys),
        SummaryZh = SummaryZh,
        SummaryEn = SummaryEn,
        OverallStatus = OverallStatus,
        ErrorMessage = ErrorMessage
    };
}
