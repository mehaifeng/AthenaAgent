using System;
using System.Collections.Generic;
using System.Linq;

namespace Athena.UI.Models.Skills;

/// <summary>
/// 将 Skill（内置 / ClawHub / 本地 / 工作区）统一映射到 Athena 的单色线性矢量图标契约键（Styles/AppIcons.axaml）。
/// 市场列表、市场详情与已安装列表共享同一套解析规则，保证装前装后图标完全一致。
/// </summary>
public static class SkillIconResolver
{
    public const string DefaultIconKey = "AthenaIconSkills";

    public static string ResolveIconKey(
        string? nameOrSlug,
        string? description = null,
        IReadOnlyList<string>? categories = null,
        string? remoteIconHint = null,
        IReadOnlyList<string>? topics = null)
    {
        var slug = (nameOrSlug ?? string.Empty).Trim().ToLowerInvariant();

        // 1. 内置与明确专用 Skill 精确匹配
        var exact = slug switch
        {
            "docx" => "AthenaIconFileDocument",
            "xlsx" => "AthenaIconFileSpreadsheet",
            "pptx" => "AthenaIconFilePresentation",
            "documentation" => "AthenaIconKnowledgeBase",
            "skill-creator" => "AthenaIconGenerate",
            _ => null
        };
        if (exact != null) return exact;

        // 2. 平台显式图标名（如 ClawHub 的 lucide:Brain）
        var fromHint = MapRemoteIconHint(remoteIconHint);
        if (fromHint != null) return fromHint;

        // 3. 名称 / 主题 / 简介关键词语义匹配（让同一大类下的常见工具也有辨识度）
        var corpus = BuildKeywordCorpus(slug, topics, description);
        var fromKeyword = MapByKeywords(corpus);
        if (fromKeyword != null) return fromKeyword;

        // 4. ClawHub 标准分类兜底
        if (categories != null)
        {
            foreach (var category in categories)
            {
                var fromCategory = MapCategory(category);
                if (fromCategory != null) return fromCategory;
            }
        }

        return DefaultIconKey;
    }

    private static string? MapRemoteIconHint(string? hint)
    {
        if (string.IsNullOrWhiteSpace(hint)) return null;
        var token = hint.Trim();
        var colon = token.LastIndexOf(':');
        if (colon >= 0 && colon + 1 < token.Length)
            token = token[(colon + 1)..];
        var lower = token.Replace("-", string.Empty).Replace("_", string.Empty).ToLowerInvariant();

        return lower switch
        {
            "brain" or "braincircuit" or "sparkles" => "AthenaIconMemoryRecall",
            "terminal" or "squareterminal" or "command" => "AthenaIconTerminal",
            "code" or "code2" or "filecode" or "braces" => "AthenaIconFileCode",
            "globe" or "compass" or "earth" => "AthenaIconFileWeb",
            "search" or "scansearch" or "telescope" => "AthenaIconWebSearch",
            "shield" or "shieldcheck" or "shieldalert" or "lock" => "AthenaIconToolApproval",
            "filetext" or "files" or "file" or "newspaper" => "AthenaIconFileDocument",
            "table" or "sheet" or "filespreadsheet" => "AthenaIconFileSpreadsheet",
            "presentation" or "projector" => "AthenaIconFilePresentation",
            "database" or "server" or "harddrive" => "AthenaIconFileDatabase",
            "book" or "bookopen" or "library" or "notebook" => "AthenaIconKnowledgeBase",
            "messagecircle" or "messagesquare" or "mail" or "send" => "AthenaIconConversation",
            "calendar" or "calendardays" or "alarmclock" => "AthenaIconScheduledMessages",
            "clock" or "timer" => "AthenaIconClock",
            "image" or "palette" or "brush" or "paintbrush" => "AthenaIconFileImage",
            "video" or "film" or "clapperboard" => "AthenaIconFileVideo",
            "music" or "headphones" or "mic" or "volume2" => "AthenaIconFileAudio",
            "gitbranch" or "gitpullrequest" or "gitcommit" or "github" => "AthenaIconBranch",
            "plug" or "webhook" or "link" or "puzzle" => "AthenaIconConnectors",
            "wrench" or "hammer" or "cog" or "settings" or "workflow" => "AthenaIconToolGeneric",
            "bot" or "users" or "cpu" => "AthenaIconSubAgents",
            "wand" or "wand2" or "wandsparkles" => "AthenaIconGenerate",
            "folder" or "folderopen" => "AthenaIconFolder",
            _ => null
        };
    }

    private static string BuildKeywordCorpus(string slug, IReadOnlyList<string>? topics, string? description)
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrEmpty(slug)) parts.Add(slug);
        if (topics is { Count: > 0 }) parts.Add(string.Join(' ', topics.Take(8)));
        if (!string.IsNullOrWhiteSpace(description))
            parts.Add(description.Length <= 160 ? description : description[..160]);
        return string.Join(' ', parts).ToLowerInvariant();
    }

    private static string? MapByKeywords(string corpus)
    {
        if (string.IsNullOrWhiteSpace(corpus)) return null;

        if (ContainsAny(corpus, "github", "gitlab", "git-pr", "pull request", "git ", "branch"))
            return "AthenaIconBranch";
        if (ContainsAny(corpus, "pdf", "docx", "word ", "markdown", "resume", "contract", "文档", "报告"))
            return "AthenaIconFileDocument";
        if (ContainsAny(corpus, "xlsx", "excel", "spreadsheet", "csv", "表格"))
            return "AthenaIconFileSpreadsheet";
        if (ContainsAny(corpus, "pptx", "powerpoint", "slides", "presentation", "幻灯片"))
            return "AthenaIconFilePresentation";
        if (ContainsAny(corpus, "postgres", "sqlite", "mysql", "mongodb", "redis", "supabase", "database", "sql"))
            return "AthenaIconFileDatabase";
        if (ContainsAny(corpus, "terminal", "shell", "bash", "powershell", "docker", "kubernetes", "kubectl", "ssh"))
            return "AthenaIconTerminal";
        if (ContainsAny(corpus, "playwright", "puppeteer", "browser", "scrape", "crawl", "webpage", "网页", "浏览器"))
            return "AthenaIconFileWeb";
        if (ContainsAny(corpus, "ffmpeg", "youtube", "video", "视频", "抖音"))
            return "AthenaIconFileVideo";
        if (ContainsAny(corpus, "audio", "speech", "voice", "tts", "whisper", "podcast", "music", "语音", "音频"))
            return "AthenaIconFileAudio";
        if (ContainsAny(corpus, "image", "figma", "canva", "svg", "photo", "diagram", "mermaid", "图像", "绘图"))
            return "AthenaIconFileImage";
        if (ContainsAny(corpus, "gmail", "email", "mail", "slack", "discord", "telegram", "wechat", "feishu", "lark", "邮件", "飞书"))
            return "AthenaIconConversation";
        if (ContainsAny(corpus, "calendar", "schedule", "cron", "meeting", "reminder", "日程", "定时"))
            return "AthenaIconScheduledMessages";
        if (ContainsAny(corpus, "self-improv", "memory", "reflect", "ontology", "brain", "记忆", "反思"))
            return "AthenaIconMemoryRecall";
        if (ContainsAny(corpus, "notion", "obsidian", "wiki", "knowledge", "notes", "知识库", "笔记"))
            return "AthenaIconKnowledgeBase";
        if (ContainsAny(corpus, "security", "vetter", "skillscan", "audit", "vulnerability", "安全", "审计"))
            return "AthenaIconToolApproval";
        if (ContainsAny(corpus, "search", "research", "arxiv", "scholar", "weather", "搜索", "调研"))
            return "AthenaIconWebSearch";
        if (ContainsAny(corpus, "mcp", "webhook", "connector", "zapier", "api "))
            return "AthenaIconConnectors";
        if (ContainsAny(corpus, "code", "debug", "refactor", "lint", "pytest", "typescript", "python", "rust", "dotnet"))
            return "AthenaIconFileCode";

        return null;
    }

    private static string? MapCategory(string? category) => (category ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "agents" => "AthenaIconSubAgents",
        "automation" => "AthenaIconToolGeneric",
        "communication" => "AthenaIconConversation",
        "creative" => "AthenaIconImageGeneration",
        "integrations" => "AthenaIconConnectors",
        "knowledge" => "AthenaIconKnowledgeBase",
        "lifestyle" => "AthenaIconClock",
        "productivity" => "AthenaIconTaskList",
        "research" => "AthenaIconWebSearch",
        "security" => "AthenaIconToolApproval",
        "other" => DefaultIconKey,
        _ => null
    };

    private static bool ContainsAny(string haystack, params string[] needles)
    {
        foreach (var needle in needles)
        {
            if (haystack.Contains(needle, StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}
