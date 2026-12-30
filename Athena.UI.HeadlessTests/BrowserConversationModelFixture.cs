using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;

internal sealed class BrowserConversationModelFixture : HttpMessageHandler
{
    private int _chatRequests;
    private int _browserRequests;
    private int _browserRetryRequests;
    private string? _retryObservation;

    public const string NextBrowserModel = "test-vision-replacement";
    public string StartingUrl { get; set; } = "";
    public string Destination { get; set; } = "";
    public bool WaitForStop { get; set; }
    public int ChatRequests => Volatile.Read(ref _chatRequests);
    public int BrowserRetryRequests => Volatile.Read(ref _browserRetryRequests);
    public PixelSize ViewportBeforeResize { get; private set; }
    public PixelSize ViewportAfterResize { get; private set; }
    public TaskCompletionSource WaitingToSubmit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource AllowSubmit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource WaitingForResizedSubmit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource AllowResizedSubmit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource WaitingToStop { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource DecisionCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var input = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
        var browser = request.RequestUri!.Host == "api.deepseek.com";
        var body = browser
            ? await ReplyToBrowserAsync(input.RootElement, cancellationToken)
            : ReplyToConversation(input.RootElement);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, browser ? "application/json" : "text/event-stream")
        };
    }

    private string ReplyToConversation(JsonElement request)
    {
        var round = Interlocked.Increment(ref _chatRequests);
        if (round == 3)
        {
            var output = request.GetProperty("input").EnumerateArray().Last();
            Check(output.GetProperty("type").GetString() == "function_call_output"
                && output.GetProperty("call_id").GetString() == "call_browser_2", "result must be paired in the next model request");
            using var result = JsonDocument.Parse(output.GetProperty("output").GetString()!);
            Check(result.RootElement.GetProperty("success").GetBoolean()
                && result.RootElement.GetProperty("message").GetString() == "Received 苏州",
                "the main model receives the result confirmed by the next page");
            return ResponsesSseHandler.FinalRoundBody;
        }

        var declaredToolNames = request.GetProperty("tools").EnumerateArray()
            .Select(tool => tool.TryGetProperty("name", out var name) ? name.GetString() : null)
            .Where(name => !string.IsNullOrEmpty(name))
            .ToHashSet(StringComparer.Ordinal);
        Check(declaredToolNames.Contains("search_tools")
              && declaredToolNames.Contains("get_tool_schema")
              && declaredToolNames.Contains("invoke_tool"),
            "the main model receives the unified deferred tool catalog meta-tools");

        if (round == 1)
        {
            var instructions = request.GetProperty("instructions").GetString() ?? string.Empty;
            Check(instructions.Contains("desktop (", StringComparison.Ordinal),
                "the deferred tool catalog summary advertises the desktop category");
            return EmitFunctionCallSse(round, "call_schema_1", "fc_schema_1", "get_tool_schema",
                JsonSerializer.Serialize(new { names = new[] { "run_computer_task" } }));
        }

        if (round == 2)
        {
            var output = request.GetProperty("input").EnumerateArray().Last();
            Check(output.GetProperty("type").GetString() == "function_call_output"
                && output.GetProperty("call_id").GetString() == "call_schema_1",
                "get_tool_schema output must be paired before invoking the browser tool");
            using var schemaPayload = JsonDocument.Parse(output.GetProperty("output").GetString()!);
            var root = schemaPayload.RootElement;
            Check(root.GetProperty("success").GetBoolean()
                && root.GetProperty("data").GetProperty("schemas").EnumerateArray().Any(schema =>
                    schema.TryGetProperty("name", out var name) && name.GetString() == "run_computer_task"
                    && schema.GetProperty("inputSchema").GetProperty("properties").TryGetProperty("startingUrl", out _)),
                "the main model receives the actual browser tool declaration via get_tool_schema");
        }
        else
        {
            Check(round == 4, "only schema discovery and the completed task may resume the model loop");
        }

        var invokeArgs = JsonSerializer.Serialize(new
        {
            name = "run_computer_task",
            arguments = new { instruction = "Click the address bar and navigate to " + Destination, startingUrl = StartingUrl }
        });
        return EmitFunctionCallSse(round, $"call_browser_{round}", $"fc_browser_{round}", "invoke_tool", invokeArgs);
    }

    private static string EmitFunctionCallSse(int round, string callId, string itemId, string name, string arguments)
    {
        var item = new { id = itemId, type = "function_call", status = "completed", call_id = callId, name, arguments };
        return Sse(new { type = "response.created", sequence_number = 0,
            response = new { id = $"resp_browser_{round}", @object = "response", created_at = 1785580000, status = "in_progress", model = "test-main", output = Array.Empty<object>() } })
            + Sse(new { type = "response.output_item.added", sequence_number = 1, output_index = 0,
                item = new { id = itemId, type = "function_call", status = "in_progress", call_id = callId, name, arguments = "" } })
            + Sse(new { type = "response.function_call_arguments.delta", sequence_number = 2, item_id = itemId, output_index = 0, delta = arguments })
            + Sse(new { type = "response.function_call_arguments.done", sequence_number = 3, item_id = itemId, output_index = 0, arguments })
            + Sse(new { type = "response.output_item.done", sequence_number = 4, output_index = 0, item })
            + Sse(new { type = "response.completed", sequence_number = 5,
                response = new { id = $"resp_browser_{round}", @object = "response", created_at = 1785580000, status = "completed", model = "test-main",
                    output = new[] { item }, usage = new { input_tokens = 40, output_tokens = 5, total_tokens = 45 } } });
    }

    private async Task<string> ReplyToBrowserAsync(JsonElement request, CancellationToken token)
    {
        var inputItems = request.GetProperty("input").EnumerateArray().ToArray();
        var latestUserItem = inputItems.Last(item =>
            item.TryGetProperty("role", out var role) && role.GetString() == "user");
        var content = latestUserItem.GetProperty("content");

        if (WaitForStop)
        {
            Check(request.GetProperty("model").GetString() == NextBrowserModel
                && content[1].GetProperty("type").GetString() == "input_image",
                "the next browser task in the same chat must send its observation to the newly selected model");
            WaitingToStop.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                DecisionCancelled.TrySetResult();
                throw;
            }
        }

        var instructions = request.GetProperty("instructions").GetString()!;
        Check(instructions.Contains("Ctrl+L", StringComparison.Ordinal) && instructions.Contains("navigate", StringComparison.Ordinal),
            "the browser planner understands address bar instructions");
        var tools = request.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToArray();
        Check(tools.Contains("browser_act") && tools.Contains("browser_handoff") && tools.Contains("browser_finish"),
            "the browser planner exposes function tools for batch actions, handoff, and finish");

        var effort = request.GetProperty("reasoning").GetProperty("effort").GetString();
        var retry = instructions.Contains("Previous response could not be executed:", StringComparison.Ordinal);
        Check(request.GetProperty("max_output_tokens").GetInt32() == 16384,
            "the browser planner uses the 16384 output token floor for ComputerUse");

        var observation = content[0].GetProperty("text").GetString()!;
        var imageUrl = content[1].GetProperty("image_url").GetString()!;
        var screenshot = Convert.FromBase64String(imageUrl[(imageUrl.IndexOf(',') + 1)..]);
        var viewport = new PixelSize(BinaryPrimitives.ReadInt32BigEndian(screenshot.AsSpan(16, 4)),
            BinaryPrimitives.ReadInt32BigEndian(screenshot.AsSpan(20, 4)));
        Check(observation.Contains($"screenshot size {viewport.Width} × {viewport.Height}", StringComparison.Ordinal),
            "the model receives the actual capture dimensions");

        var step = retry ? Volatile.Read(ref _browserRequests) : Interlocked.Increment(ref _browserRequests);
        if (retry)
        {
            var retryNumber = Interlocked.Increment(ref _browserRetryRequests);
            var expectedEffort = step == 1 && retryNumber == 2 ? "none" : "low";
            Check(effort == expectedEffort,
                $"only the second consecutive retry turns off DeepSeek reasoning (step {step}, retry #{retryNumber}, got '{effort}')");
            var correction = step switch
            {
                1 when retryNumber == 1 => "reached its output limit",
                1 or 2 => "returned no action text",
                3 => "requires 'ref', 'selector', 'target_text', or finite 'x' and 'y'",
                _ => throw new InvalidOperationException("Unexpected browser retry.")
            };
            Check(instructions.Contains(correction, StringComparison.Ordinal),
                $"the retry corrects the failure ({correction})");
            if (step == 1 && retryNumber == 1)
                return CompletedText(" ");
            _retryObservation = null;
        }
        else
        {
            Check(effort == "low", "initial browser turns keep low reasoning effort");
            if (step is >= 1 and <= 3)
            {
                _retryObservation = observation;
                return step switch
                {
                    1 => JsonSerializer.Serialize(new
                    {
                        id = "resp_browser_truncated", @object = "response", created_at = 1785580000, status = "incomplete", model = "deepseek-flash",
                        incomplete_details = new { reason = "max_output_tokens" }, output = Array.Empty<object>()
                    }),
                    2 => CompletedText(" "),
                    _ => CompletedToolCall("browser_act", """{"intention":"bad click","steps":[{"action":"click"}]}""")
                };
            }
        }

        if (step == 1)
            Check(observation.Contains("Starting page", StringComparison.Ordinal), "startingUrl overrides the browsing tab");
        if (step == 2)
            Check(observation.Contains("No navigation occurred", StringComparison.Ordinal)
                && observation.Contains("Starting page", StringComparison.Ordinal), "a non-web address was rejected without navigation");
        if (step == 3)
            Check(observation.Contains("[e1] text field Title", StringComparison.Ordinal), "the destination was observed after navigating");
        if (step == 4)
            Check(observation.Contains("[e2] button 苏州", StringComparison.Ordinal),
                "sequential trusted key events opened the station suggestions before the model moved focus");
        if (step == 5)
        {
            // Multi-turn history must retain prior tool call + execution output in the input list
            Check(inputItems.Any(i => i.TryGetProperty("type", out var t) && t.GetString() == "function_call_output"),
                "multi-turn browser planner retains prior tool call history for prompt caching");
            ViewportBeforeResize = viewport;
            WaitingToSubmit.TrySetResult();
            await AllowSubmit.Task.WaitAsync(token);
        }
        if (step == 6)
        {
            Check(observation.Contains("The browser viewport changed.", StringComparison.Ordinal),
                "a raw-pixel click selected before the resize was discarded safely");
            var button = Regex.Match(observation, @"\[e?2\] button Submit at \(\d+, (\d+)\)");
            Check(button.Success && int.Parse(button.Groups[1].Value, CultureInfo.InvariantCulture) > 720,
                "the new observation reaches the button below the former fixed viewport");
            ViewportAfterResize = viewport;
            WaitingForResizedSubmit.TrySetResult();
            await AllowResizedSubmit.Task.WaitAsync(token);
        }
        if (step == 7)
        {
            Check(viewport == ViewportAfterResize && observation.Contains("Received 苏州", StringComparison.Ordinal),
                "the selected station survived losing focus and the hidden task submitted it");
            return CompletedToolCall("browser_finish", """{"success":true,"summary":"Received 苏州"}""");
        }

        return step switch
        {
            1 => CompletedToolCall("browser_act", """{"intention":"invalid scheme","steps":[{"action":"navigate","url":"file:///tmp/athena-browser-test"}]}"""),
            2 => CompletedToolCall("browser_act", JsonSerializer.Serialize(new
            {
                intention = "open task page",
                steps = new[] { new { action = "navigate", url = Destination } }
            })),
            3 => CompletedToolCall("browser_act", """{"intention":"type 苏州","steps":[{"action":"type_text","ref":"e1","text":"苏州"}]}"""),
            4 => CompletedToolCall("browser_act", """{"intention":"select 苏州","notes":"candidate: 苏州","steps":[{"action":"click","ref":"e2"}]}"""),
            // Step 5 intentionally sends a raw-pixel click (no ref/selector) to verify raw-pixel resize protection.
            5 => CompletedToolCall("browser_act", """{"intention":"raw click before resize","steps":[{"action":"click","x":40,"y":600}]}"""),
            // Step 6 uses semantic ref e2 to click Submit.
            6 => CompletedToolCall("browser_act", """{"intention":"submit form","steps":[{"action":"click","ref":"e2"}]}"""),
            _ => throw new InvalidOperationException("Unexpected browser decision.")
        };
    }

    private static string CompletedToolCall(string name, string argumentsJson)
    {
        var callId = $"call_cu_{Guid.NewGuid():N}"[..16];
        return JsonSerializer.Serialize(new
        {
            id = "resp_browser_tool",
            @object = "response",
            created_at = 1785580000,
            status = "completed",
            model = "deepseek-flash",
            output = new object[]
            {
                new
                {
                    id = "fc_" + callId,
                    type = "function_call",
                    status = "completed",
                    call_id = callId,
                    name,
                    arguments = argumentsJson
                }
            }
        });
    }

    private static string CompletedText(string answer) =>
        JsonSerializer.Serialize(new
        {
            id = "resp_browser_decision",
            @object = "response",
            created_at = 1785580000,
            status = "completed",
            model = "deepseek-flash",
            output = new[]
            {
                new
                {
                    id = "msg_browser_decision",
                    type = "message",
                    role = "assistant",
                    status = "completed",
                    content = new[] { new { type = "output_text", text = answer, annotations = Array.Empty<object>() } }
                }
            }
        });

    private static string Sse(object value) => "data: " + JsonSerializer.Serialize(value) + "\n\n";

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Computer Use test: " + message);
    }
}
