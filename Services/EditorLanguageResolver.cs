using System;
using System.Collections.Generic;
using System.IO;

namespace Athena.UI.Services;

/// <summary>
/// 将文件路径或扩展名映射到 <c>TKCode.Arc.CodeEditor</c> / <c>DiffEditor</c>
/// 内置 Monarch 词法器的 <c>LanguageId</c>（纯静态表，无反射/IO 开销）。
/// </summary>
public static class EditorLanguageResolver
{
    public const string PlainText = "plaintext";

    private static readonly Dictionary<string, string> ExtensionMap = new(StringComparer.OrdinalIgnoreCase)
    {
        [".cs"] = "csharp",
        [".csx"] = "csharp",
        [".cake"] = "csharp",
        [".fs"] = "fsharp",
        [".fsi"] = "fsharp",
        [".fsx"] = "fsharp",
        [".vb"] = "vb",
        [".axaml"] = "xml",
        [".xaml"] = "xml",
        [".xml"] = "xml",
        [".csproj"] = "xml",
        [".fsproj"] = "xml",
        [".vbproj"] = "xml",
        [".props"] = "xml",
        [".targets"] = "xml",
        [".config"] = "xml",
        [".xsd"] = "xml",
        [".svg"] = "xml",
        [".plist"] = "xml",
        [".nuspec"] = "xml",
        [".csproj.user"] = "xml",
        [".cshtml"] = "razor",
        [".razor"] = "razor",
        [".json"] = "json",
        [".jsonc"] = "json",
        [".sln"] = "ini",
        [".slnx"] = "xml",
        [".md"] = "markdown",
        [".markdown"] = "markdown",
        [".mdx"] = "mdx",
        [".ts"] = "typescript",
        [".tsx"] = "typescript",
        [".mts"] = "typescript",
        [".cts"] = "typescript",
        [".js"] = "javascript",
        [".jsx"] = "javascript",
        [".mjs"] = "javascript",
        [".cjs"] = "javascript",
        [".html"] = "html",
        [".htm"] = "html",
        [".xhtml"] = "html",
        [".css"] = "css",
        [".scss"] = "scss",
        [".less"] = "less",
        [".py"] = "python",
        [".pyi"] = "python",
        [".pyw"] = "python",
        [".c"] = "c",
        [".h"] = "c",
        [".cpp"] = "cpp",
        [".cc"] = "cpp",
        [".cxx"] = "cpp",
        [".hpp"] = "cpp",
        [".hh"] = "cpp",
        [".hxx"] = "cpp",
        [".go"] = "go",
        [".rs"] = "rust",
        [".java"] = "java",
        [".kt"] = "kotlin",
        [".kts"] = "kotlin",
        [".swift"] = "swift",
        [".m"] = "objective-c",
        [".mm"] = "cpp",
        [".rb"] = "ruby",
        [".php"] = "php",
        [".lua"] = "lua",
        [".pl"] = "perl",
        [".pm"] = "perl",
        [".r"] = "r",
        [".dart"] = "dart",
        [".scala"] = "scala",
        [".ex"] = "elixir",
        [".exs"] = "elixir",
        [".clj"] = "clojure",
        [".cljs"] = "clojure",
        [".sql"] = "sql",
        [".graphql"] = "graphql",
        [".gql"] = "graphql",
        [".proto"] = "proto",
        [".yaml"] = "yaml",
        [".yml"] = "yaml",
        [".ini"] = "ini",
        [".cfg"] = "ini",
        [".conf"] = "ini",
        [".toml"] = "ini",
        [".env"] = "ini",
        [".properties"] = "ini",
        [".sh"] = "shell",
        [".bash"] = "shell",
        [".zsh"] = "shell",
        [".ps1"] = "powershell",
        [".psm1"] = "powershell",
        [".psd1"] = "powershell",
        [".bat"] = "bat",
        [".cmd"] = "bat",
        [".dockerfile"] = "dockerfile",
        [".bicep"] = "bicep",
        [".tf"] = "hcl",
        [".tfvars"] = "hcl",
        [".hcl"] = "hcl",
        [".rst"] = "restructuredtext",
        [".wgsl"] = "wgsl"
    };

    private static readonly Dictionary<string, string> FileNameMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Dockerfile"] = "dockerfile",
        ["Containerfile"] = "dockerfile",
        [".editorconfig"] = "ini",
        [".gitconfig"] = "ini",
        [".gitattributes"] = "ini",
        [".gitignore"] = "ini",
        ["Gemfile"] = "ruby",
        ["Rakefile"] = "ruby",
        ["Makefile"] = "shell",
        ["GNUmakefile"] = "shell"
    };

    public static string FromPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return PlainText;

        var fileName = Path.GetFileName(path);
        if (!string.IsNullOrEmpty(fileName) && FileNameMap.TryGetValue(fileName, out var byName))
            return byName;

        var ext = Path.GetExtension(path);
        if (!string.IsNullOrEmpty(ext) && ExtensionMap.TryGetValue(ext, out var byExt))
            return byExt;

        return PlainText;
    }
}
