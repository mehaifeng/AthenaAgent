using System.ClientModel;
using System.ClientModel.Primitives;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.ComputerUse;
using Athena.UI.ViewModels;
using SkiaSharp;

internal static class ModelRoleProbeTests
{
    public static async Task RunAsync()
    {
        await VerifyMigrationAsync();
        var config = new AppConfig();
        var provider = new OpenAiProviderConfiguration { BaseUrl = "https://role-test.invalid", ApiKey = "role-test" };
        var vision = new ProviderModelDescriptor { Id = "vision" };
        var text = new ProviderModelDescriptor
        {
            Id = "text-only", Capability = ModelCapability.Text,
            Reported = new() { InputModalities = ["text"] }
        };
        provider.Models.Add(vision);
        provider.Models.Add(text);
        config.AiModels.Providers.Add(provider);
        foreach (var role in Enum.GetValues<AiModelRole>())
        {
            var settings = OpenAiModelRuntimeFactory.GetRoleSettings(config, role);
            settings.ProviderId = provider.Id;
            settings.Model = role is AiModelRole.ComputerUse or AiModelRole.ImageRecognition ? "vision" : "text-only";
        }
        var service = new ModelRoleProbeService();
        var computerUse = service.Resolve(config, AiModelRole.ComputerUse);
        Check(service.Vision(config, provider, text) == CapabilitySupport.Unsupported
            && service.NeedsVisionProof(computerUse), "Known text-only models must be excluded and unknown vision models must be proved.");

        using var endpoint = new ProbeEndpoint();
        using var http = new HttpClient(endpoint, disposeHandler: false);
        using var transport = new HttpClientPipelineTransport(http);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await service.TestAsync(service.Resolve(config, AiModelRole.TitleGeneration), timeout.Token, transport);
        await service.TestAsync(service.Resolve(config, AiModelRole.Embedding), timeout.Token, transport);
        await service.TestAsync(service.Resolve(config, AiModelRole.ImageRecognition), timeout.Token, transport);
        await service.TestAsync(computerUse, timeout.Token, transport);
        Check(!service.NeedsVisionProof(computerUse), "A successful image action must unlock the exact model selection.");

        provider.Protocol = ProviderProtocol.Responses;
        var responses = service.Resolve(config, AiModelRole.ComputerUse);
        Check(service.NeedsVisionProof(responses), "A protocol change invalidates the previous vision proof.");
        await service.TestAsync(responses, timeout.Token, transport);
        await service.TestAsync(service.Resolve(config, AiModelRole.Companion), timeout.Token, transport);
        Check(endpoint.Requests == 6 && endpoint.ImagesRead == 3 && !service.NeedsVisionProof(responses),
            "Role probes must send real image bytes, embeddings and selected-protocol requests.");

        provider.BaseUrl = "https://another-probe.invalid";
        endpoint.BreakImage = true;
        var broken = service.Resolve(config, AiModelRole.ComputerUse);
        try
        {
            await service.TestAsync(broken, timeout.Token, transport);
            throw new InvalidOperationException("A wrong visual answer passed the role test.");
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("expected Computer Use action", StringComparison.Ordinal)) { }
        Check(service.NeedsVisionProof(broken), "A visually incorrect answer cannot authorize Computer Use.");
        Console.WriteLine("[PASS] Role model tests use Chat Completions, Responses, real synthetic image codes and finite embeddings");
        VerifyActionSchemasPortable();
        await VerifyStructuredOutputFallbackAsync();
        await VerifyReasoningEffortProbesAsync();
        await VerifyRowStateAsync();
    }

    private static void VerifyActionSchemasPortable()
    {
        foreach (var (name, raw) in new[]
        {
            ("BrowserActionSchema", ComputerUsePlanner.BrowserActionSchema),
            ("DesktopActionSchema", ComputerUsePlanner.DesktopActionSchema)
        })
        {
            using var doc = JsonDocument.Parse(raw.ToMemory());
            var root = doc.RootElement;
            Check(root.GetProperty("additionalProperties").ValueKind == JsonValueKind.False,
                $"{name} must keep additionalProperties=false.");
            var propNames = root.GetProperty("properties").EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
            var requiredNames = root.GetProperty("required").EnumerateArray().Select(e => e.GetString()!).ToHashSet(StringComparer.Ordinal);
            Check(propNames.SetEquals(requiredNames), $"{name} must require every declared property for strict structured outputs.");
            AssertPortableSchemaNode(name, root, "$");
        }

        // Inline <think> blocks (MiniMax Chat Completions) must be stripped without breaking valid JSON containing </think>.
        var fromThink = ComputerUsePlanner.ReadScreenAction(
            "<think>Maybe {\"action\":\"click\",\"x\":1,\"y\":1}</think>\n{\"action\":\"finish\",\"success\":true,\"summary\":\"654321\"}", false);
        Check(fromThink is { Action: "finish", Success: true, Summary: "654321" },
            "ReadScreenAction must ignore JSON snippets inside leading <think> blocks.");
        var literalCloseTag = ComputerUsePlanner.ReadScreenAction(
            "{\"action\":\"finish\",\"success\":true,\"summary\":\"literal </think> tag\"}", false);
        Check(literalCloseTag.Summary == "literal </think> tag",
            "ReadScreenAction must preserve literal </think> text inside a JSON string.");
        bool unclosedRejected = false;
        try { ComputerUsePlanner.ReadScreenAction("<think>unfinished {\"action\":\"finish\",\"success\":true,\"summary\":\"1\"}", false); }
        catch (JsonException) { unclosedRejected = true; }
        Check(unclosedRejected, "An unclosed <think> block must not execute draft JSON inside the thought.");
        Console.WriteLine("[PASS] Computer Use action schemas use single-string types with strict-safe anyOf and strip inline <think> blocks");
    }

    private static void AssertPortableSchemaNode(string schemaName, JsonElement node, string path)
    {
        if (node.ValueKind == JsonValueKind.Array)
        {
            var i = 0;
            foreach (var item in node.EnumerateArray())
                AssertPortableSchemaNode(schemaName, item, $"{path}[{i++}]");
            return;
        }
        if (node.ValueKind != JsonValueKind.Object) return;

        var properties = node.EnumerateObject().ToArray();
        if (properties.Any(p => p.NameEquals("anyOf")))
        {
            Check(properties.Length == 1,
                $"{schemaName} at {path}: OpenAI strict mode rejects sibling keywords alongside anyOf.");
            var anyOf = node.GetProperty("anyOf");
            Check(anyOf.ValueKind == JsonValueKind.Array && anyOf.GetArrayLength() >= 2,
                $"{schemaName} at {path}: anyOf must list at least two branches.");
        }
        foreach (var property in properties)
        {
            if (property.NameEquals("type"))
            {
                Check(property.Value.ValueKind == JsonValueKind.String,
                    $"{schemaName} at {path}.type must be a single string, not an array (rejected by MiniMax 2013).");
            }
            AssertPortableSchemaNode(schemaName, property.Value, $"{path}.{property.Name}");
        }
    }

    private static async Task VerifyStructuredOutputFallbackAsync()
    {
        var config = new AppConfig();
        var provider = new OpenAiProviderConfiguration
        {
            DisplayName = "Minimax",
            ProviderPreset = "Minimax",
            BaseUrl = "https://api.minimaxi.invalid/v1",
            ApiKey = "minimax-test-key"
        };
        provider.Models.Add(new() { Id = "MiniMax-M3.1-Flash", Capability = ModelCapability.Text });
        config.AiModels.Providers.Add(provider);
        config.AiModels.ModelMetadataProfiles.Add(new()
        {
            ProviderId = provider.Id,
            ExternalModelId = "MiniMax-M3.1-Flash",
            Overrides = new() { SupportsStructuredOutput = true }
        });
        config.AiModels.ComputerUse.ProviderId = provider.Id;
        config.AiModels.ComputerUse.Model = "MiniMax-M3.1-Flash";
        config.AiModels.ImageRecognition.ProviderId = provider.Id;
        config.AiModels.ImageRecognition.Model = "MiniMax-M3.1-Flash";

        var service = new ModelRoleProbeService();
        using var endpoint = new ProbeEndpoint
        {
            RejectStructuredOutput = true,
            WrapInThinkBlock = true
        };
        using var http = new HttpClient(endpoint, disposeHandler: false);
        using var transport = new HttpClientPipelineTransport(http);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // 1. Chat Completions rejects response_format with MiniMax 400 (2013), retries without it, succeeds and caches.
        var initial = service.Resolve(config, AiModelRole.ComputerUse);
        Check(initial.StructuredOutput, "Explicitly supported model must start with structured output enabled.");
        await service.TestAsync(initial, timeout.Token, transport);
        Check(endpoint.Requests == 2 && endpoint.StructuredRejections == 1,
            "A structured-output 400 must fall back once without response_format and succeed.");
        var afterFallback = service.Resolve(config, AiModelRole.ComputerUse);
        Check(!afterFallback.StructuredOutput && !service.NeedsVisionProof(afterFallback),
            "After proven structured-output rejection, Resolve must disable it and preserve the verified vision proof.");
        await service.TestAsync(afterFallback, timeout.Token, transport);
        Check(endpoint.Requests == 3 && endpoint.StructuredRejections == 1,
            "Cached structured-output rejection must skip response_format on subsequent calls.");

        // 2. ImageRecognition also tolerates inline <think>...</think> before the six digits.
        await service.TestAsync(service.Resolve(config, AiModelRole.ImageRecognition), timeout.Token, transport);
        Check(endpoint.Requests == 4, "ImageRecognition probe must accept digits preceded by a <think> block.");

        // 3. Switching to Responses resets the per-protocol structured-output key and also falls back cleanly.
        provider.Protocol = ProviderProtocol.Responses;
        var responsesRequest = service.Resolve(config, AiModelRole.ComputerUse);
        Check(responsesRequest.StructuredOutput, "Protocol changes must not inherit a Chat Completions structured-output rejection.");
        await service.TestAsync(responsesRequest, timeout.Token, transport);
        Check(endpoint.Requests == 6 && endpoint.StructuredRejections == 2
            && !service.Resolve(config, AiModelRole.ComputerUse).StructuredOutput,
            "Responses API structured-output 400 must also fall back cleanly and cache per protocol.");

        // 4. UnsupportedModality 400 must NOT retry without structured output or poison the cache.
        var modalityConfig = new AppConfig();
        var modalityProvider = new OpenAiProviderConfiguration { BaseUrl = "https://modality.invalid/v1", ApiKey = "k" };
        modalityProvider.Models.Add(new() { Id = "text-model" });
        modalityConfig.AiModels.Providers.Add(modalityProvider);
        modalityConfig.AiModels.ModelMetadataProfiles.Add(new()
        {
            ProviderId = modalityProvider.Id, ExternalModelId = "text-model",
            Overrides = new() { SupportsStructuredOutput = true }
        });
        modalityConfig.AiModels.ComputerUse = new() { ProviderId = modalityProvider.Id, Model = "text-model" };
        var modalityService = new ModelRoleProbeService();
        using var modalityEndpoint = new ProbeEndpoint { AlwaysRejectStatus = 400, AlwaysRejectMessage = "This model does not support image input." };
        using var modalityHttp = new HttpClient(modalityEndpoint, disposeHandler: false);
        using var modalityTransport = new HttpClientPipelineTransport(modalityHttp);
        bool modalityFailed = false;
        try { await modalityService.TestAsync(modalityService.Resolve(modalityConfig, AiModelRole.ComputerUse), timeout.Token, modalityTransport); }
        catch (ClientResultException) { modalityFailed = true; }
        Check(modalityFailed && modalityEndpoint.Requests == 1 && modalityService.Resolve(modalityConfig, AiModelRole.ComputerUse).StructuredOutput,
            "UnsupportedModality 400 must surface immediately without retrying or disabling structured output.");

        // 5. An unrelated InvalidRequest 400 that still fails without response_format must NOT poison the cache.
        var badModelService = new ModelRoleProbeService();
        using var badModelEndpoint = new ProbeEndpoint { AlwaysRejectStatus = 400, AlwaysRejectMessage = "model 'text-model' not found" };
        using var badModelHttp = new HttpClient(badModelEndpoint, disposeHandler: false);
        using var badModelTransport = new HttpClientPipelineTransport(badModelHttp);
        bool badModelFailed = false;
        try { await badModelService.TestAsync(badModelService.Resolve(modalityConfig, AiModelRole.ComputerUse), timeout.Token, badModelTransport); }
        catch (ClientResultException) { badModelFailed = true; }
        Check(badModelFailed && badModelEndpoint.Requests == 2 && badModelService.Resolve(modalityConfig, AiModelRole.ComputerUse).StructuredOutput,
            "A 400 that still fails without response_format must not disable structured output in the cache.");

        Console.WriteLine("[PASS] Computer Use falls back cleanly from structured-output 400s without masking modality or unrelated errors");
    }

    private static async Task VerifyReasoningEffortProbesAsync()
    {
        var config = new AppConfig();
        var provider = new OpenAiProviderConfiguration
        {
            DisplayName = "EffortProvider",
            ProviderPreset = "OpenAI",
            BaseUrl = "https://effort-probe.invalid/v1",
            ApiKey = "effort-probe-key",
            Protocol = ProviderProtocol.ChatCompletions
        };
        provider.Models.Add(new() { Id = "reasoning-model", Capability = ModelCapability.Text });
        provider.Models.Add(new() { Id = "embed-model", Capability = ModelCapability.Embedding });
        config.AiModels.Providers.Add(provider);
        config.AiModels.MainConversation = new() { ProviderId = provider.Id, Model = "reasoning-model", ReasoningEffort = ReasoningEffort.High };
        config.AiModels.Embedding = new() { ProviderId = provider.Id, Model = "embed-model" };

        var service = new ModelRoleProbeService();
        using var endpoint = new ProbeEndpoint();
        using var http = new HttpClient(endpoint, disposeHandler: false);
        using var transport = new HttpClientPipelineTransport(http);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // 1. Chat Completions sends reasoning_effort for MainConversation when configured, omits on Auto.
        await service.TestAsync(service.Resolve(config, AiModelRole.MainConversation), timeout.Token, transport);
        Check(endpoint.LastReasoningEffort == "high",
            $"Chat Completions role probe must send configured reasoning_effort=high, got '{endpoint.LastReasoningEffort ?? "(omitted)"}'.");

        config.AiModels.MainConversation.ReasoningEffort = ReasoningEffort.Auto;
        await service.TestAsync(service.Resolve(config, AiModelRole.MainConversation), timeout.Token, transport);
        Check(endpoint.LastReasoningEffort == null,
            $"Chat Completions role probe must omit reasoning_effort for Auto, got '{endpoint.LastReasoningEffort}'.");

        // 2. Responses API sends reasoning.effort for MainConversation when configured, omits on Auto.
        provider.Protocol = ProviderProtocol.Responses;
        config.AiModels.MainConversation.ReasoningEffort = ReasoningEffort.XHigh;
        await service.TestAsync(service.Resolve(config, AiModelRole.MainConversation), timeout.Token, transport);
        Check(endpoint.LastReasoningEffort == "xhigh",
            $"Responses role probe must send configured reasoning.effort=xhigh, got '{endpoint.LastReasoningEffort ?? "(omitted)"}'.");

        config.AiModels.MainConversation.ReasoningEffort = null;
        await service.TestAsync(service.Resolve(config, AiModelRole.MainConversation), timeout.Token, transport);
        Check(endpoint.LastReasoningEffort == null,
            $"Responses role probe must omit reasoning.effort when unset/Auto, got '{endpoint.LastReasoningEffort}'.");

        // 3. ProviderRoleSelectionViewModel exposes reasoning effort for MainConversation and hides it for Embedding,
        //    and always renders English effort option labels regardless of localization.
        using var mainRow = new ProviderRoleSelectionViewModel("Main conversation", AiModelRole.MainConversation, config,
            service, (_, _) => "中文占位");
        using var embedRow = new ProviderRoleSelectionViewModel("Embedding", AiModelRole.Embedding, config,
            service, (_, fallback) => fallback);
        Check(mainRow.ShowReasoningEffort && !embedRow.ShowReasoningEffort,
            "MainConversation role must expose reasoning effort picker while Embedding hides it.");
        Check(mainRow.ReasoningEffortOptions.Select(o => o.Label).SequenceEqual(
                ["Model default", "Auto", "None", "Minimal", "Low", "Medium", "High", "X-High", "Max"]),
            $"Role reasoning effort labels must stay English, got: {string.Join(", ", mainRow.ReasoningEffortOptions.Select(o => o.Label))}");
        var lowOption = mainRow.ReasoningEffortOptions.Single(option => option.Value == ReasoningEffort.Low);
        mainRow.SelectedReasoningEffort = lowOption;
        Check(config.AiModels.MainConversation.ReasoningEffort == ReasoningEffort.Low,
            "Selecting effort on MainConversation role row must write Settings.ReasoningEffort.");
        config.AiModels.MainConversation.ReasoningEffort = ReasoningEffort.High;
        Check(mainRow.SelectedReasoningEffort.Value == ReasoningEffort.High,
            "External changes to MainConversation.ReasoningEffort must sync back to the role row selection.");

        Console.WriteLine("[PASS] Model role probes carry reasoning effort on both Chat Completions and Responses, and MainConversation role exposes effort selection");
    }

    private static async Task VerifyMigrationAsync()
    {
        var directory = Directory.CreateTempSubdirectory("athena-computer-role-");
        try
        {
            var paths = new TemporaryPathService(directory.FullName);
            var config = new AppConfig();
            var provider = new OpenAiProviderConfiguration { BaseUrl = "https://api.deepseek.com", ApiKey = "fixture" };
            config.AiModels.Providers.Add(provider);
            var legacy = JsonSerializer.SerializeToNode(config, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            legacy["aiModels"]!.AsObject().Remove("computerUse");
            await File.WriteAllTextAsync(paths.GetConfigFilePath(), legacy.ToJsonString());
            var store = new ConfigService(paths);
            var migrated = store.Load();
            Check(migrated.AiModels.ComputerUse.ProviderId == provider.Id
                && migrated.AiModels.ComputerUse.Model == "deepseek-flash", "The missing role must be seeded using the former browser assignment.");
            migrated.AiModels.ComputerUse = new();
            await store.SaveAsync(migrated);
            Check(new ConfigService(paths).Load().AiModels.ComputerUse.Model.Length == 0,
                "Reloading an explicitly cleared role must not seed it a second time.");
            Console.WriteLine("[PASS] Existing browser models migrate once and explicitly empty Computer Use choices survive reload");
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task VerifyRowStateAsync()
    {
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        var origin = $"http://127.0.0.1:{((IPEndPoint)port.LocalEndpoint).Port}/";
        port.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add(origin);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var config = new AppConfig();
        var provider = new OpenAiProviderConfiguration { BaseUrl = origin, ApiKey = "role-test-secret" };
        provider.Models.Add(new() { Id = "first" });
        provider.Models.Add(new() { Id = "second" });
        config.AiModels.Providers.Add(provider);
        config.AiModels.TitleGeneration.ProviderId = provider.Id;
        config.AiModels.TitleGeneration.Model = "first";
        using var row = new ProviderRoleSelectionViewModel("Title", AiModelRole.TitleGeneration, config,
            new ModelRoleProbeService(), (_, fallback) => fallback);
        var pending = row.TestCommand.ExecuteAsync(null);
        var first = await listener.GetContextAsync().WaitAsync(timeout.Token);
        Check(row.IsTesting, "A running probe must render its busy state.");
        row.SelectedModel = provider.Models[1];
        await RespondAsync(first, "first", 200, timeout.Token);
        await pending.WaitAsync(timeout.Token);
        Check(!row.IsTesting && !row.TestFailed && row.TestLatency == null,
            "The old response must not update the changed model's row.");

        var success = row.TestCommand.ExecuteAsync(null);
        await RespondAsync(await listener.GetContextAsync().WaitAsync(timeout.Token), "second", 200, timeout.Token);
        await success.WaitAsync(timeout.Token);
        Check(row.TestLatency != null && !row.ShowTestIcon && row.TestTooltip.Contains("succeeded", StringComparison.Ordinal),
            "A successful test must expose a compact latency and success tooltip.");

        provider.ApiKey = "second-secret";
        Check(row.TestLatency == null, "Editing credentials must clear the prior test state.");
        var failure = row.TestCommand.ExecuteAsync(null);
        await RespondAsync(await listener.GetContextAsync().WaitAsync(timeout.Token), "second", 401, timeout.Token);
        await failure.WaitAsync(timeout.Token);
        Check(row.TestFailed && row.TestIcon == "AthenaIconFailure" && !row.TestTooltip.Contains(provider.ApiKey, StringComparison.Ordinal),
            "An error must appear as an icon with a credential-free tooltip.");
        Console.WriteLine("[PASS] Provider-role rows show loading, latency and safe errors without accepting stale results");
    }

    private static async Task RespondAsync(HttpListenerContext context, string model, int status, CancellationToken token)
    {
        var body = status == 200 ? JsonSerializer.Serialize(new
        {
            id = "chat_model_rows", @object = "chat.completion", model,
            choices = new[] { new { index = 0, message = new { role = "assistant", content = "OK" }, finish_reason = "stop" } }
        }) : "{\"error\":{\"message\":\"Rejected key second-secret\"}}";
        try
        {
            using var response = context.Response;
            response.StatusCode = status;
            response.ContentType = "application/json";
            await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(body), token);
        }
        catch (HttpListenerException) { /* Settings changes may have cancelled the old request (including on Windows HTTP.sys Dispose). */ }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class ProbeEndpoint : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public int ImagesRead { get; private set; }
        public int StructuredRejections { get; private set; }
        public string? LastReasoningEffort { get; private set; }
        public bool BreakImage { get; set; }
        public bool RejectStructuredOutput { get; set; }
        public bool WrapInThinkBlock { get; set; }
        public int? AlwaysRejectStatus { get; set; }
        public string? AlwaysRejectMessage { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            using var incoming = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var root = incoming.RootElement;
            if (AlwaysRejectStatus is { } rejectStatus)
            {
                return ErrorReply((HttpStatusCode)rejectStatus, AlwaysRejectMessage ?? "invalid params");
            }
            var model = root.GetProperty("model").GetString()!;
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/embeddings", StringComparison.Ordinal))
            {
                Check(root.GetProperty("encoding_format").GetString() == "float", "The embedding probe must use the shipped wire format.");
                return Reply(new { data = new[] { new { index = 0, embedding = new[] { 0.5, 0.25 } } } });
            }

            var responses = path.EndsWith("/responses", StringComparison.Ordinal);
            LastReasoningEffort = responses
                ? (root.TryGetProperty("reasoning", out var reasoningNode) && reasoningNode.TryGetProperty("effort", out var effortNode)
                    ? effortNode.GetString()
                    : null)
                : (root.TryGetProperty("reasoning_effort", out var chatEffortNode) ? chatEffortNode.GetString() : null);
            if (RejectStructuredOutput)
            {
                var hasStructured = responses
                    ? root.TryGetProperty("text", out var textNode) && textNode.TryGetProperty("format", out _)
                    : root.TryGetProperty("response_format", out _);
                if (hasStructured)
                {
                    StructuredRejections++;
                    return ErrorReply(HttpStatusCode.BadRequest,
                        "invalid params, structured output json_schema rejected (2013)");
                }
            }
            var messages = root.GetProperty(responses ? "input" : "messages").EnumerateArray().ToArray();
            var code = "OK";
            var isVisionRequest = model == "vision" || model == "MiniMax-M3.1-Flash";
            if (isVisionRequest)
            {
                var image = messages.Last().GetProperty("content").EnumerateArray().Last().GetProperty("image_url");
                var uri = image.ValueKind == JsonValueKind.Object ? image.GetProperty("url").GetString()! : image.GetString()!;
                Check(uri.StartsWith("data:image/png;base64,", StringComparison.Ordinal), "The vision challenge must carry a PNG.");
                var png = Convert.FromBase64String(uri[(uri.IndexOf(',') + 1)..]);
                code = Decode(png);
                Check(code.Length == 6, "The transmitted image must contain a random six-digit code.");
                ImagesRead++;
                if (BreakImage) code = "000000";
                if (responses && root.GetProperty("instructions").GetString()?.Contains("Computer Use", StringComparison.OrdinalIgnoreCase) == true
                    || responses && root.GetProperty("instructions").GetString()?.Contains("Operate the user's", StringComparison.Ordinal) == true
                    || !responses && messages.Length > 1)
                    code = JsonSerializer.Serialize(new { action = "finish", success = true, summary = code });
                if (WrapInThinkBlock)
                    code = "<think>Draft {\"action\":\"click\",\"x\":1,\"y\":1}</think>\n" + code;
            }

            return responses ? Reply(new
            {
                id = "resp_model_test", @object = "response", status = "completed", model,
                output = new[] { new { id = "msg_model_test", type = "message", role = "assistant", status = "completed",
                    content = new[] { new { type = "output_text", text = code, annotations = Array.Empty<object>() } } } }
            }) : Reply(new
            {
                id = "chat_model_test", @object = "chat.completion", model,
                choices = new[] { new { index = 0, message = new { role = "assistant", content = code }, finish_reason = "stop" } }
            });
        }

        private static string Decode(byte[] png)
        {
            using var bitmap = SKBitmap.Decode(png);
            var result = new StringBuilder();
            (int X, int Y)[] sample = [(13, 3), (3, 14), (38, 14), (13, 36), (3, 46), (38, 46), (13, 69)];
            for (var digit = 0; digit < 6; digit++)
            {
                var lit = string.Concat(sample.Select((pixel, index) => bitmap.GetPixel(
                    13 + digit * 52 + pixel.X, 11 + pixel.Y).Red < 128 ? index.ToString(CultureInfo.InvariantCulture) : ""));
                var value = Array.IndexOf(new[] { "012456", "25", "02346", "02356", "1235", "01356", "013456", "025", "0123456", "012356" }, lit);
                Check(value >= 0, "Every challenge glyph must be legible.");
                result.Append(value);
            }
            return result.ToString();
        }

        private static HttpResponseMessage Reply(object body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };

        private static HttpResponseMessage ErrorReply(HttpStatusCode status, string message) => new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { error = new { type = "bad_request_error", message } }),
                Encoding.UTF8, "application/json")
        };
    }
}
