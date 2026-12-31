using Athena.UI.Models;
using Athena.UI.Services.Interfaces;
using Athena.UI.Services.Media;
using Athena.UI.Services.SubAgents;
using Serilog;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Athena.UI.Services.Functions;

/// <summary>
/// 系统文件控制相关工具函数
/// </summary>
public class FileSystemFunctions
{
    private static readonly HashSet<string> BinaryDocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".doc", ".docx", ".ppt", ".pptx", ".xls", ".xlsx"
    };
    private readonly IFileSystemService _fileSystemService;
    private readonly IKnowledgeBaseService _knowledgeBaseService;
    private readonly IWorkspaceService? _workspaceService;
    private readonly IDocumentParserService? _documentParserService;
    private readonly IUserProfileService? _userProfileService;
    private readonly ILogger _logger;

    public FileSystemFunctions(
        IFileSystemService fileSystemService,
        IKnowledgeBaseService knowledgeBaseService,
        ILogger logger,
        IWorkspaceService? workspaceService = null,
        IDocumentParserService? documentParserService = null,
        IUserProfileService? userProfileService = null)
    {
        _fileSystemService = fileSystemService;
        _knowledgeBaseService = knowledgeBaseService;
        _logger = logger.ForContext<FileSystemFunctions>();
        _workspaceService = workspaceService;
        _documentParserService = documentParserService;
        _userProfileService = userProfileService;
    }

    private async Task TryUpdateKnowledgeBaseVectorsAsync(string path)
    {
        try
        {
            // 使用文件系统的路径解析引擎，将相对路径或模糊路径还原为物理全路径
            var absolutePath = _fileSystemService.GetAbsoluteSecurePath(path);
            var kbRoot = _knowledgeBaseService.KnowledgeBasePath;

            // 严谨判断：解析后的路径是否以知识库根目录开头
            if (absolutePath.StartsWith(kbRoot, StringComparison.OrdinalIgnoreCase))
            {
                await _knowledgeBaseService.RefreshVectorCacheAsync();
                _logger.Information("Knowledge base file change detected, vector sync flag triggered: {Path}", absolutePath);
            }

            // 工作区知识可由 modify_system_file / write_system_file 直接更新，
            // 因此在所有成功写入路径后统一检查目标文件预算。
            if (_workspaceService != null)
            {
                await _workspaceService.EnforceKnowledgeFileBudgetAsync(absolutePath);
            }

            if (_userProfileService != null && _userProfileService.IsUserProfileFile(absolutePath))
            {
                await _userProfileService.EnforceBudgetAsync(absolutePath);
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Post-write knowledge base sync or workspace knowledge budget check failed");
        }
    }

    public async Task<FunctionResult> GetFileInfoAsync(string path, bool includeTextStatistics = false)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return FunctionResult.FailureResult("Error: the 'path' parameter is required.");
            var info = await _fileSystemService.GetFileInfoAsync(path, includeTextStatistics);
            if (info == null) return FunctionResult.FailureResult($"Error: file not found ({path})");
            return FunctionResult.SuccessResult("File metadata retrieved successfully.", info);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Function GetFileInfo failed: {Stage}", "fetch metadata");
            return FunctionResult.FailureResult($"Failed to fetch file metadata: {ex.Message}");
        }
    }

    public async Task<FunctionResult> SearchInFileAsync(string path, string pattern, int contextLines = 3, int maxMatches = 10)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(pattern))
                return FunctionResult.FailureResult("Error: both 'path' and 'pattern' parameters are required.");
            if (IsBinaryDocument(path))
                return FunctionResult.FailureResult("search_in_file only supports text files; use get_document_outline or parse_office_document for Office/PDF files.");
            if (contextLines is < 0 or > 50)
                return FunctionResult.FailureResult("contextLines must be between 0 and 50.");
            if (maxMatches is < 1 or > 100)
                return FunctionResult.FailureResult("maxMatches must be between 1 and 100.");
            var result = await _fileSystemService.SearchInFileAsync(path, pattern, contextLines, maxMatches);
            return FunctionResult.SuccessResult("Search completed.", result);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Function SearchInFile failed: {Stage}", "search file content");
            return FunctionResult.FailureResult($"Search failed: {ex.Message}");
        }
    }

    public async Task<FunctionResult> SearchInDirectoryAsync(
        string path,
        string pattern,
        string? filePattern = null,
        bool recursive = true,
        int contextLines = 2,
        int maxMatchesPerFile = 5,
        int maxTotalMatches = 100,
        bool includeGeneratedDirectories = false,
        string? outputMode = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(pattern))
                return FunctionResult.FailureResult("Error: both 'path' and 'pattern' parameters are required.");
            if (contextLines is < 0 or > 20)
                return FunctionResult.FailureResult("contextLines must be between 0 and 20.");
            if (maxMatchesPerFile is < 1 or > 50)
                return FunctionResult.FailureResult("maxMatchesPerFile must be between 1 and 50.");
            if (maxTotalMatches is < 1 or > 500)
                return FunctionResult.FailureResult("maxTotalMatches must be between 1 and 500.");

            var parsedMode = ParseSearchOutputMode(outputMode);
            if (parsedMode == null)
                return FunctionResult.FailureResult("outputMode must be one of 'content', 'files_with_matches', or 'count'.");

            var options = new DirectorySearchOptions
            {
                FilePattern = filePattern,
                Recursive = recursive,
                ContextLines = contextLines,
                MaxMatchesPerFile = maxMatchesPerFile,
                MaxTotalMatches = maxTotalMatches,
                IncludeGeneratedDirectories = includeGeneratedDirectories,
                OutputMode = parsedMode.Value
            };

            var result = await _fileSystemService.SearchInDirectoryAsync(
                path, pattern, options,
                Athena.UI.Services.SubAgents.ToolExecutionContext.CurrentCancellationToken);

            var explicitOutputMode = !string.IsNullOrWhiteSpace(outputMode);
            var effectiveMode = parsedMode.Value;
            var autoDowngraded = false;
            var estimatedContentChars = 0;

            if (effectiveMode == DirectorySearchOutputMode.Content && result.Files.Count > 0)
            {
                estimatedContentChars = EstimateDirectorySearchContentChars(result.Files);
                // 防止宽松正则在默认 content 模式下产生 200KB–500KB 上下文炸弹触发落盘压缩：
                // - 未显式指定 outputMode 时：超过 20 KB 或跨 15+ 文件且 40+ 命中，自动降级为每文件精确计数 + 首命中行号；
                // - 显式指定 content 但跨 10+ 文件且超 48 KB 时同样自动降级保护上下文预算（少量目标文件仍保留片段）。
                var shouldAutoDowngrade = (!explicitOutputMode && (estimatedContentChars > 20_000 || (result.Files.Count > 15 && result.TotalMatches > 40)))
                    || (explicitOutputMode && result.Files.Count >= 10 && estimatedContentChars > 48_000);
                if (shouldAutoDowngrade)
                {
                    effectiveMode = DirectorySearchOutputMode.Count;
                    autoDowngraded = true;
                }
            }

            var modeLabel = effectiveMode switch
            {
                DirectorySearchOutputMode.FilesWithMatches => "files_with_matches",
                DirectorySearchOutputMode.Count => "count",
                _ => "content"
            };

            var message = result.Files.Count == 0
                ? $"No matches for '{pattern}' in {result.FilesScanned} scanned file(s)."
                : effectiveMode == DirectorySearchOutputMode.FilesWithMatches
                    ? $"Matched {result.Files.Count} file(s); scanned {result.FilesScanned}."
                    : $"Found {result.TotalMatches} match(es) across {result.Files.Count} file(s); scanned {result.FilesScanned}.";
            if (autoDowngraded)
            {
                message += $" Auto-downgraded outputMode from 'content' (~{estimatedContentChars:N0} chars) to compact per-file 'count' summary with firstMatchLine to protect context budget — narrow 'path'/'filePattern' or call search_in_file / search_in_directory(..., outputMode='content') on specific files for line snippets.";
            }
            if (result.Truncated) message += " Results are incomplete — narrow the search and retry.";
            if (result.SkippedIgnoredDirectories.Count > 0 && result.Files.Count == 0)
            {
                message += $" Skipped ignored/generated dirs: {string.Join(", ", result.SkippedIgnoredDirectories.Take(8))} (pass that path directly or set includeGeneratedDirectories=true if the target lives there).";
            }

            object filesPayload = effectiveMode switch
            {
                DirectorySearchOutputMode.FilesWithMatches => result.Files.Select(group => group.Path).ToList(),
                DirectorySearchOutputMode.Count => result.Files.Select(group => new
                {
                    path = group.Path,
                    totalMatches = group.TotalMatches,
                    firstMatchLine = group.Matches.Count > 0 ? group.Matches[0].LineNumber : (int?)null
                }).ToList(),
                _ => result.Files.Select(group => new
                {
                    path = group.Path,
                    totalMatches = group.TotalMatches,
                    returnedMatches = group.Matches.Count,
                    matches = group.Matches.Select(m => new
                    {
                        lineNumber = m.LineNumber,
                        content = ClampSearchSnippet(m.Content, 400),
                        contextBefore = ClampSearchSnippet(m.ContextBefore, 400),
                        contextAfter = ClampSearchSnippet(m.ContextAfter, 400)
                    }).ToList()
                }).ToList()
            };

            return FunctionResult.SuccessResult(message, new
            {
                root = path,
                outputMode = modeLabel,
                autoDowngraded = autoDowngraded ? (bool?)true : null,
                totalMatches = effectiveMode == DirectorySearchOutputMode.FilesWithMatches ? (int?)null : result.TotalMatches,
                filesMatched = result.Files.Count,
                filesScanned = result.FilesScanned,
                filesSkipped = result.FilesSkipped,
                directoriesVisited = result.DirectoriesVisited,
                truncated = result.Truncated,
                skippedIgnoredDirectories = result.SkippedIgnoredDirectories.Count > 0 ? result.SkippedIgnoredDirectories : null,
                warnings = result.Warnings,
                files = filesPayload
            });
        }
        catch (DirectorySearchCancelledException ex)
        {
            var partial = ex.PartialResult;
            var msg = partial.TotalMatches > 0
                ? $"Directory search was interrupted by the user after scanning {partial.FilesScanned} file(s); found {partial.TotalMatches} match(es) across {partial.Files.Count} file(s) so far. Partial matches are preserved in data."
                : $"Directory search was interrupted by the user after scanning {partial.FilesScanned} file(s) (0 matches found so far).";
            return FunctionResult.FailureResult(msg, new
            {
                partialProgress = true,
                stopReason = "user_stopped",
                root = path,
                totalMatches = partial.TotalMatches,
                filesMatched = partial.Files.Count,
                filesScanned = partial.FilesScanned,
                filesSkipped = partial.FilesSkipped,
                directoriesVisited = partial.DirectoriesVisited,
                truncated = true,
                warnings = partial.Warnings,
                files = partial.Files.Select(group => new
                {
                    path = group.Path,
                    totalMatches = group.TotalMatches,
                    returnedMatches = group.Matches.Count,
                    matches = group.Matches
                })
            });
        }
        catch (OperationCanceledException)
        {
            return FunctionResult.FailureResult("Directory search was interrupted by the user.");
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.Warning("Function SearchInDirectory denied: {Message}", ex.Message);
            return FunctionResult.FailureResult($"Security blocked: {ex.Message}");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Function SearchInDirectory failed: {Stage}", "search directory");
            return FunctionResult.FailureResult($"Directory search failed: {ex.Message}");
        }
    }

    public async Task<FunctionResult> GetDocumentOutlineAsync(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return FunctionResult.FailureResult("Error: the 'path' parameter is required.");
            var fullPath = _fileSystemService.GetAbsoluteSecurePath(
                path,
                enforceReadSizeLimit: !DocumentOutlineExtractor.RequiresRemoteParser(path));
            DocumentOutline outline;
            if (DocumentOutlineExtractor.RequiresRemoteParser(fullPath))
            {
                if (_documentParserService?.IsEnabled != true)
                {
                    return FunctionResult.FailureResult(
                        $"Legacy Office format '{Path.GetExtension(fullPath)}' requires remote document parsing. Enable Document Parsing in Settings, or convert the file to an OOXML format such as .docx first.");
                }

                var parsed = await _documentParserService.ParseAsync(
                    fullPath,
                    Path.GetFileName(fullPath),
                    Athena.UI.Services.SubAgents.ToolExecutionContext.CurrentCancellationToken);
                if (!parsed.Success)
                    return FunctionResult.FailureResult(parsed.ErrorMessage ?? "Remote document outline parsing failed.");

                outline = DocumentOutlineExtractor.FromMarkdown(
                    parsed.Markdown,
                    Path.GetExtension(fullPath).ToLowerInvariant(),
                    "remote_mineru");
                outline.OutlineType = "LegacyOffice";
                outline.Warnings.Insert(0, "Legacy Office content was uploaded to the configured MinerU service and converted to Markdown before outline extraction.");
            }
            else
            {
                outline = await _fileSystemService.GetDocumentOutlineAsync(fullPath);
            }
            return FunctionResult.SuccessResult("Document outline retrieved successfully.", outline);
        }
        catch (OperationCanceledException)
        {
            return FunctionResult.FailureResult($"Document outline parsing for '{Path.GetFileName(path)}' was interrupted by the user.");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Function GetDocumentOutline failed: {Stage}", "parse outline");
            return FunctionResult.FailureResult($"Failed to get document outline: {ex.Message}");
        }
    }

    public async Task<FunctionResult> ReadSystemFileAsync(string path, int? startLine = null, int? endLine = null, string? sectionTitle = null, int? chunkIndex = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return FunctionResult.FailureResult("Error: the 'path' parameter is required.");
            if (IsBinaryDocument(path))
                return FunctionResult.FailureResult("read_system_file only supports text files and images; use get_document_outline or parse_office_document for Office/PDF files.");
            if (startLine is < 1 || endLine is < 1)
                return FunctionResult.FailureResult("startLine and endLine are 1-based and must be positive.");
            if (chunkIndex is < 0)
                return FunctionResult.FailureResult("chunkIndex is 0-based and cannot be negative.");
            var hasLineRange = startLine.HasValue || endLine.HasValue;
            var selectors = (hasLineRange ? 1 : 0) + (!string.IsNullOrWhiteSpace(sectionTitle) ? 1 : 0) + (chunkIndex.HasValue ? 1 : 0);
            if (selectors > 1)
                return FunctionResult.FailureResult("Use at most one read selector: startLine/endLine, sectionTitle, or chunkIndex.");
            if (endLine.HasValue && !startLine.HasValue)
                startLine = 1;
            if (startLine.HasValue && endLine.HasValue && endLine < startLine)
                return FunctionResult.FailureResult("endLine must be greater than or equal to startLine.");

            // 图片文件分支：先走完整的安全路径校验与常规文件检查，再按后缀/魔数识别为图片。
            var securePath = _fileSystemService.GetAbsoluteSecurePath(path, enforceReadSizeLimit: false);
            if (!File.Exists(securePath))
                return FunctionResult.FailureResult($"Error: file not found ({path})");
            if (PosixFileTypeProbe.IsNonRegularSpecialFile(securePath, out var specialKind))
                return FunctionResult.FailureResult($"Operation denied: Cannot read non-regular file ({PosixFileTypeProbe.DescribeKind(specialKind)}): '{securePath}'. Only regular files are supported.");

            if (ImageMediaNormalizer.IsImageFile(securePath, out _))
            {
                if (selectors > 0)
                    return FunctionResult.FailureResult("read_system_file does not accept startLine, endLine, sectionTitle, or chunkIndex for image files; call read_system_file with only 'path' to inspect an image.");

                return await ReadImageFileAsync(securePath).ConfigureAwait(false);
            }

            var content = await _fileSystemService.ReadFileAsync(path, startLine, endLine, sectionTitle, chunkIndex, includeLineNumbers: true);
            if (content == null) return FunctionResult.FailureResult($"Error: file not found ({path})");

            // 分块元数据只在按块读取时有意义。行范围/章节选择器返回的就是被点名的那一段，
            // 此时报 truncated=true 反而在骗模型「内容不全」，让它去做多余的续读；
            // 顺带省掉一次完整的路径安全校验 + stat（读一次文件曾要走两遍）。
            var usedRangeSelector = startLine.HasValue || !string.IsNullOrWhiteSpace(sectionTitle);
            if (usedRangeSelector)
            {
                return FunctionResult.SuccessResult("Read succeeded.", new { content, startLine, endLine, sectionTitle });
            }

            var info = await _fileSystemService.GetFileInfoAsync(path);
            var totalChunks = info?.ChunkCount ?? 1;
            return FunctionResult.SuccessResult("Read succeeded.", new
            {
                content,
                chunkIndex = chunkIndex ?? 0,
                totalChunks,
                truncated = totalChunks > 1
            });
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.Warning("Function ReadSystemFile denied: {Message}", ex.Message);
            return FunctionResult.FailureResult($"Security blocked: {ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            _logger.Warning("Function ReadSystemFile quota/limit: {Message}", ex.Message);
            return FunctionResult.FailureResult($"Operation denied: {ex.Message}");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Function ReadSystemFile failed: {Stage}", "read file");
            return FunctionResult.FailureResult($"Failed to read file: {ex.Message}");
        }
    }

    private async Task<FunctionResult> ReadImageFileAsync(string fullPath)
    {
        if (ToolExecutionContext.CurrentMediaContext is { AllowImageAccess: false })
        {
            return FunctionResult.FailureResult(
                "Image inspection is unavailable because the current request is running in degraded no-image mode.");
        }

        var cancellationToken = ToolExecutionContext.CurrentCancellationToken;
        var (ok, normalized, error, sourceFileBytes) = await Task.Run(() =>
        {
            long fileSize = 0;
            try { fileSize = new FileInfo(fullPath).Length; } catch { }
            var success = ImageMediaNormalizer.TryNormalizeFileForModel(
                fullPath,
                out var payload,
                out var err,
                maxDimension: ImageMediaNormalizer.DefaultToolInspectionMaxDimension);
            return (success, payload, err, fileSize);
        }, cancellationToken).ConfigureAwait(false);

        if (!ok || normalized is null)
        {
            return FunctionResult.FailureResult(error ?? $"Failed to decode image file: {Path.GetFileName(fullPath)}");
        }

        var metadata = new
        {
            path = fullPath,
            fileName = Path.GetFileName(fullPath),
            kind = "image",
            originalFormat = normalized.OriginalFormat,
            sentMimeType = normalized.MimeType,
            originalWidth = normalized.OriginalWidth,
            originalHeight = normalized.OriginalHeight,
            sentWidth = normalized.Width,
            sentHeight = normalized.Height,
            sizeBytes = sourceFileBytes,
            wasTranscoded = normalized.WasTranscoded,
            wasResized = normalized.WasResized
        };

        if (ToolExecutionContext.AreVisualToolOutputsSuppressed)
        {
            return FunctionResult.SuccessResult(
                "Image metadata retrieved. Visual pixel inspection is unavailable inside execute_program; call read_system_file directly in the conversation to inspect this image.",
                metadata);
        }

        var visualOutput = new ToolVisualOutput(
            Path: fullPath,
            Label: normalized.Label,
            MimeType: normalized.MimeType,
            ImageBytes: normalized.ImageBytes,
            Width: normalized.Width,
            Height: normalized.Height,
            OriginalWidth: normalized.OriginalWidth,
            OriginalHeight: normalized.OriginalHeight);

        return FunctionResult.SuccessResult(
            "Image loaded for visual inspection.",
            metadata,
            visualOutputs: [visualOutput]);
    }
    public async Task<FunctionResult> WriteSystemFileAsync(string path, string content)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return FunctionResult.FailureResult("Error: the 'path' parameter is required.");
            if (IsBinaryDocument(path))
                return FunctionResult.FailureResult("write_system_file writes text and cannot create or overwrite binary Office/PDF files.");
            var success = await _fileSystemService.WriteFileAsync(path, content ?? string.Empty);
            if (!success) return FunctionResult.FailureResult($"Write failed: {path}");

            await TryUpdateKnowledgeBaseVectorsAsync(path);

            return FunctionResult.SuccessResult("File written successfully.");
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.Warning("Function WriteSystemFile denied: {Message}", ex.Message);
            return FunctionResult.FailureResult($"Security blocked: {ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            _logger.Warning("Function WriteSystemFile quota/limit: {Message}", ex.Message);
            return FunctionResult.FailureResult($"Operation denied: {ex.Message}");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Function WriteSystemFile failed: {Stage}", "write file");
            return FunctionResult.FailureResult($"Failed to write file: {ex.Message}");
        }
    }

    public async Task<FunctionResult> ModifySystemFileAsync(
        string path,
        string? oldString = null,
        string? newString = null,
        JsonElement? edits = null,
        bool fuzzyMatch = true,
        bool replaceAll = false)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path))
                return FunctionResult.FailureResult("Error: the 'path' parameter is required.");
            if (IsBinaryDocument(path))
                return FunctionResult.FailureResult("modify_system_file only edits text files and cannot modify binary Office/PDF files.");

            if (!TryBuildEditOperations(oldString, newString, edits, out var operations, out var parseError))
                return FunctionResult.FailureResult(parseError!);

            var result = await _fileSystemService.ModifyFileAsync(path, operations, fuzzyMatch, replaceAll);
            if (result.Success)
            {
                await TryUpdateKnowledgeBaseVectorsAsync(path);
                return FunctionResult.SuccessResult(result.Message,
                    new { path, appliedEdits = result.AppliedBlocks, matchTier = result.MatchTier.ToString(), editedRegions = result.RegionPreview });
            }

            var sb = new StringBuilder(result.Message);
            if (result.FailedBlockIndex is int editIndex)
            {
                sb.Append($"\nFailed edit: #{editIndex}");
                if (operations.Count > 1)
                {
                    // 批量编辑全有全无：任何一项失败整个文件均未落盘，修正失败项后重发整个 edits 列表。
                    sb.Append($"\nRetry hint: no edits were written (all-or-nothing). Fix edit #{editIndex}'s oldString (or add surrounding context) and retry.");
                }
            }
            if (!string.IsNullOrEmpty(result.NearestHint)) sb.Append('\n').Append(result.NearestHint);
            if (result.MultipleMatches != null && result.MultipleMatches.Any())
                sb.Append("\nConflicting matches (add more context to make oldString unique, or set replaceAll=true):\n")
                  .Append(string.Join("\n", result.MultipleMatches.Select(m => $"- {m}")));

            return FunctionResult.FailureResult(sb.ToString());
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.Warning("Function ModifySystemFile denied: {Message}", ex.Message);
            return FunctionResult.FailureResult($"Security blocked: {ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            _logger.Warning("Function ModifySystemFile quota/limit: {Message}", ex.Message);
            return FunctionResult.FailureResult($"Operation denied: {ex.Message}");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Function ModifySystemFile failed: {Stage}", "apply edits");
            return FunctionResult.FailureResult($"Failed to modify file: {ex.Message}");
        }
    }

    private static bool TryBuildEditOperations(
        string? oldString,
        string? newString,
        JsonElement? edits,
        out List<TextEditOperation> operations,
        out string? error)
    {
        operations = new List<TextEditOperation>();
        error = null;

        var hasSingle = oldString != null || newString != null;
        var hasBatch = edits is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined };
        if (hasSingle == hasBatch)
        {
            error = "Error: provide either ('oldString' and 'newString') or a non-empty 'edits' array, but not both.";
            return false;
        }

        if (hasSingle)
        {
            if (string.IsNullOrEmpty(oldString) || newString == null)
            {
                error = "Error: single-edit mode requires non-empty 'oldString' and string 'newString' (use \"\" to delete).";
                return false;
            }
            operations.Add(new TextEditOperation(oldString, newString));
            return true;
        }

        var editsElement = edits!.Value;
        if (editsElement.ValueKind != JsonValueKind.Array || editsElement.GetArrayLength() == 0)
        {
            error = "Error: 'edits' must be a non-empty JSON array of { oldString, newString } objects.";
            return false;
        }

        int index = 0;
        foreach (var item in editsElement.EnumerateArray())
        {
            index++;
            if (item.ValueKind != JsonValueKind.Object)
            {
                error = $"Error: edits[{index}] must be an object with 'oldString' and 'newString'.";
                return false;
            }

            string? itemOld = null;
            string? itemNew = null;
            bool? itemReplaceAll = null;

            foreach (var prop in item.EnumerateObject())
            {
                var key = prop.Name.Replace("_", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
                switch (key)
                {
                    case "oldstring":
                        if (prop.Value.ValueKind != JsonValueKind.String)
                        {
                            error = $"Error: edits[{index}].oldString must be a string.";
                            return false;
                        }
                        itemOld = prop.Value.GetString();
                        break;
                    case "newstring":
                        if (prop.Value.ValueKind != JsonValueKind.String)
                        {
                            error = $"Error: edits[{index}].newString must be a string.";
                            return false;
                        }
                        itemNew = prop.Value.GetString();
                        break;
                    case "replaceall":
                        if (prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        {
                            itemReplaceAll = prop.Value.GetBoolean();
                        }
                        else if (prop.Value.ValueKind != JsonValueKind.Null)
                        {
                            error = $"Error: edits[{index}].replaceAll must be a boolean.";
                            return false;
                        }
                        break;
                }
            }

            if (string.IsNullOrEmpty(itemOld) || itemNew == null)
            {
                error = $"Error: edits[{index}] requires non-empty 'oldString' and string 'newString'.";
                return false;
            }

            operations.Add(new TextEditOperation(itemOld, itemNew, itemReplaceAll));
        }

        return true;
    }

    public async Task<FunctionResult> DeleteSystemFileAsync(string path, bool recursive = false)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return FunctionResult.FailureResult("Error: the 'path' parameter is required.");
            var success = await _fileSystemService.DeleteFileAsync(path, recursive);
            if (success)
            {
                await TryUpdateKnowledgeBaseVectorsAsync(path);
                return FunctionResult.SuccessResult($"Success: file deleted ({path})");
            }
            return FunctionResult.FailureResult($"Error: file not found ({path})");
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.Warning("Function DeleteSystemFile denied: {Message}", ex.Message);
            return FunctionResult.FailureResult($"Security blocked: {ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            _logger.Warning("Function DeleteSystemFile quota/limit: {Message}", ex.Message);
            return FunctionResult.FailureResult($"Operation denied: {ex.Message}");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Function DeleteSystemFile failed: {Stage}", "delete file");
            return FunctionResult.FailureResult($"Failed to delete: {ex.Message}");
        }
    }

    private static DirectorySearchOutputMode? ParseSearchOutputMode(string? outputMode)
    {
        if (string.IsNullOrWhiteSpace(outputMode)) return DirectorySearchOutputMode.Content;
        return outputMode.Trim().ToLowerInvariant() switch
        {
            "content" => DirectorySearchOutputMode.Content,
            "files_with_matches" => DirectorySearchOutputMode.FilesWithMatches,
            "count" => DirectorySearchOutputMode.Count,
            _ => null
        };
    }

    public async Task<FunctionResult> ListSystemDirectoryAsync(
        string path,
        bool recursive = false,
        string? filter = null,
        int? maxDepth = null,
        bool includeIgnoredDirectories = false)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return FunctionResult.FailureResult("Error: the 'path' parameter is required.");
            if (maxDepth is < 1 or > 20)
                return FunctionResult.FailureResult("maxDepth must be between 1 and 20.");

            // 无过滤条件开启递归浏览时默认收敛到 2 层（避免整仓大树一次吐出十万字符）；
            // 带通配过滤（如 **/*Glaux*.cs）时默认给到 8 层，兼顾全局按路径找文件。
            var effectiveMaxDepth = !recursive
                ? 1
                : maxDepth ?? (string.IsNullOrWhiteSpace(filter) ? 2 : 8);

            var listing = await _fileSystemService.ListDirectoryAsync(
                path,
                recursive,
                filter,
                effectiveMaxDepth,
                includeIgnoredDirectories,
                Athena.UI.Services.SubAgents.ToolExecutionContext.CurrentCancellationToken);
            var formatted = listing.Entries.Select(e => new { e.Name, e.FullPath, e.Type, e.SizeBytes, lastModified = e.LastModified.ToString("yyyy-MM-dd HH:mm:ss") }).ToList();

            var message = $"Directory contents ({path})";
            if (listing.Truncated)
            {
                var reason = string.IsNullOrWhiteSpace(listing.TruncationReason)
                    ? "results truncated to the first 1000 entries; use a more specific path or filter"
                    : listing.TruncationReason;
                message += $" [Note: {reason}]";
            }
            else if (recursive && listing.MaxDepthApplied.HasValue && string.IsNullOrWhiteSpace(filter))
            {
                message += $" [depth <= {listing.MaxDepthApplied.Value}; pass higher maxDepth or filter/glob to descend further]";
            }

            return FunctionResult.SuccessResult(message, new
            {
                path,
                entries = formatted,
                truncated = listing.Truncated,
                directoriesVisited = listing.DirectoriesVisited,
                maxDepthApplied = listing.MaxDepthApplied,
                skippedIgnoredDirectories = listing.SkippedIgnoredDirectories.Count > 0 ? listing.SkippedIgnoredDirectories : null
            });
        }
        catch (OperationCanceledException)
        {
            return FunctionResult.FailureResult("Directory listing was interrupted by the user.");
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.Warning("Function ListSystemDirectory denied: {Message}", ex.Message);
            return FunctionResult.FailureResult($"Security blocked: {ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            _logger.Warning("Function ListSystemDirectory quota/limit: {Message}", ex.Message);
            return FunctionResult.FailureResult($"Operation denied: {ex.Message}");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Function ListSystemDirectory failed: {Stage}", "list directory");
            return FunctionResult.FailureResult($"Failed to list directory: {ex.Message}");
        }
    }

    public async Task<FunctionResult> CreateDirectoryAsync(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return FunctionResult.FailureResult("Error: the 'path' parameter is required.");
            // 幂等（mkdir -p 语义）：本工具的后置条件是「该目录存在」。目录已存在时后置条件
            // 已经满足，报成功。此前它返回失败，且把「已存在」和「创建失败」揉进同一句话——
            // 模型既无法判断该不该重试，也拿不到任何可改的东西，只能原样重发，从而陷入死循环。
            var outcome = await _fileSystemService.CreateDirectoryAsync(path);
            return FunctionResult.SuccessResult(
                outcome == DirectoryCreateOutcome.Created
                    ? $"Directory created: {path}"
                    : $"Directory already exists, nothing to do: {path}",
                new { path, created = outcome == DirectoryCreateOutcome.Created });
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.Warning("Function CreateDirectory denied: {Message}", ex.Message);
            return FunctionResult.FailureResult($"Security blocked: {ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            _logger.Warning("Function CreateDirectory quota/limit: {Message}", ex.Message);
            return FunctionResult.FailureResult($"Operation denied: {ex.Message}");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Function CreateDirectory failed: {Stage}", "create directory");
            return FunctionResult.FailureResult($"Failed to create directory: {ex.Message}");
        }
    }

    public async Task<FunctionResult> MoveSystemFileAsync(string sourcePath, string destinationPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(destinationPath))
                return FunctionResult.FailureResult("Error: both 'sourcePath' and 'destinationPath' parameters are required.");
            var success = await _fileSystemService.MoveFileAsync(sourcePath, destinationPath);
            if (success)
            {
                await TryUpdateKnowledgeBaseVectorsAsync(sourcePath);
                await TryUpdateKnowledgeBaseVectorsAsync(destinationPath);
                return FunctionResult.SuccessResult($"Move succeeded: {sourcePath} -> {destinationPath}");
            }
            return FunctionResult.FailureResult($"Move failed: source path does not exist ({sourcePath})");
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.Warning("Function MoveSystemFile denied: {Message}", ex.Message);
            return FunctionResult.FailureResult($"Security blocked: {ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            _logger.Warning("Function MoveSystemFile quota/limit: {Message}", ex.Message);
            return FunctionResult.FailureResult($"Operation denied: {ex.Message}");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Function MoveSystemFile failed: {Stage}", "move file");
            return FunctionResult.FailureResult($"Failed to move: {ex.Message}");
        }
    }

    public async Task<FunctionResult> CopySystemFileAsync(string sourcePath, string destinationPath, bool overwrite = false)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(destinationPath))
                return FunctionResult.FailureResult("Error: both 'sourcePath' and 'destinationPath' parameters are required.");
            var success = await _fileSystemService.CopyFileAsync(sourcePath, destinationPath, overwrite);
            if (success)
            {
                await TryUpdateKnowledgeBaseVectorsAsync(destinationPath);
                return FunctionResult.SuccessResult($"Copy succeeded: {sourcePath} -> {destinationPath}");
            }
            return FunctionResult.FailureResult($"Copy failed: source path does not exist ({sourcePath})");
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.Warning("Function CopySystemFile denied: {Message}", ex.Message);
            return FunctionResult.FailureResult($"Security blocked: {ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            _logger.Warning("Function CopySystemFile quota/limit: {Message}", ex.Message);
            return FunctionResult.FailureResult($"Operation denied: {ex.Message}");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Function CopySystemFile failed: {Stage}", "copy file");
            return FunctionResult.FailureResult($"Failed to copy: {ex.Message}");
        }
    }

    private static int EstimateDirectorySearchContentChars(IReadOnlyList<FileSearchGroup> groups)
    {
        var total = 256;
        foreach (var group in groups)
        {
            total += (group.Path?.Length ?? 0) + 64;
            foreach (var match in group.Matches)
            {
                total += 48
                    + Math.Min(400, match.Content?.Length ?? 0)
                    + Math.Min(400, match.ContextBefore?.Length ?? 0)
                    + Math.Min(400, match.ContextAfter?.Length ?? 0);
            }
        }
        return total;
    }

    private static string ClampSearchSnippet(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars) return text ?? string.Empty;
        return text[..maxChars] + "… (truncated; use read_system_file or search_in_file for full line)";
    }

    private static bool IsBinaryDocument(string path) => BinaryDocumentExtensions.Contains(Path.GetExtension(path));
}
