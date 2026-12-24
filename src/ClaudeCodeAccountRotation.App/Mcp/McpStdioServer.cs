using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Cli;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.Core;

namespace ClaudeCodeAccountRotation.App.Mcp;

internal sealed class McpStdioServer(
    HttpClient client,
    Func<(string Url, string Token)?> instanceResolver)
{
    public const string ProtocolVersion = "2024-11-05";

    private const int ParseErrorCode = -32700;
    private const int InvalidRequestCode = -32600;
    private const int MethodNotFoundCode = -32601;
    private const int InvalidParamsCode = -32602;

    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        while (!cancellationToken.IsCancellationRequested)
        {
            string? line = await input.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            JsonObject? response = await HandleLineAsync(line, cancellationToken);
            if (response is not null)
            {
                await output.WriteLineAsync(response.ToJsonString().AsMemory(), cancellationToken);
                await output.FlushAsync(cancellationToken);
            }
        }
    }

    internal async Task<JsonObject?> HandleLineAsync(string line, CancellationToken cancellationToken)
    {
        JsonObject? request;
        try
        {
            request = JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException)
        {
            return ErrorResponse(null, ParseErrorCode, "Invalid JSON");
        }

        if (request is null)
        {
            return ErrorResponse(null, InvalidRequestCode, "Request must be a JSON object");
        }

        JsonNode? id = request["id"]?.DeepClone();
        string? method = request["method"] is JsonValue m && m.TryGetValue(out string? text) ? text : null;
        if (string.IsNullOrWhiteSpace(method))
        {
            return ErrorResponse(id, InvalidRequestCode, "Missing method");
        }

        if (method.StartsWith("notifications/", StringComparison.Ordinal))
        {
            return null;
        }

        JsonObject parameters = request["params"] as JsonObject ?? [];
        return method switch
        {
            "initialize" => SuccessResponse(id, BuildInitializeResult()),
            "ping" => SuccessResponse(id, []),
            "tools/list" => SuccessResponse(id, new JsonObject { ["tools"] = BuildToolsList() }),
            "tools/call" => await HandleToolCallAsync(id, parameters, cancellationToken),
            _ => ErrorResponse(id, MethodNotFoundCode, "Unknown method: " + method),
        };
    }

    private async Task<JsonObject> HandleToolCallAsync(
        JsonNode? id,
        JsonObject parameters,
        CancellationToken cancellationToken)
    {
        string? name = parameters["name"] is JsonValue n && n.TryGetValue(out string? toolName) ? toolName : null;
        if (string.IsNullOrWhiteSpace(name))
        {
            return ErrorResponse(id, InvalidParamsCode, "tools/call requires a tool name");
        }

        JsonObject arguments = parameters["arguments"] as JsonObject ?? [];
        (string Url, string Token)? running = instanceResolver();
        if (running is not var (url, token))
        {
            return SuccessResponse(id, ToolResult(
                new JsonObject { ["error"] = "No running leader instance found (instance.url missing or stale)." }.ToJsonString(),
                isError: true));
        }

        Result<CliCommands.CliRequest, string> built = BuildToolRequest(name, arguments);
        if (built.IsFailure)
        {
            return ErrorResponse(id, InvalidParamsCode, built.Error);
        }

        CliCommands.CliRequest mcpRequest = built.Value with { Actor = AssignEndpoints.McpClientHeaderValue };
        Result<CliCommands.CliResponse, string> answer = await CliCommands.SendAsync(client, url, token, mcpRequest, cancellationToken);
        if (answer.IsFailure)
        {
            return SuccessResponse(id, ToolResult(
                new JsonObject { ["error"] = answer.Error }.ToJsonString(),
                isError: true));
        }

        string text = answer.Value.StatusCode == 304
            ? new JsonObject { ["notModified"] = true, ["etag"] = answer.Value.ETag }.ToJsonString()
            : answer.Value.Body;
        return SuccessResponse(id, ToolResult(text, isError: !answer.Value.IsSuccess));
    }

    private static Result<CliCommands.CliRequest, string> BuildToolRequest(string toolName, JsonObject args) =>
        toolName switch
        {
            "get_status" => Result<CliCommands.CliRequest, string>.Success(
                new CliCommands.CliRequest(
                    HttpMethod.Get,
                    CliCommands.BuildStatusPath(ReadString(args, "machine")),
                    null,
                    ReadString(args, "ifNoneMatch"))),
            "get_diagnostics" => Result<CliCommands.CliRequest, string>.Success(
                new CliCommands.CliRequest(
                    HttpMethod.Get,
                    CliCommands.BuildDiagnosticsPath(ReadString(args, "machine"), ReadInt(args, "limit")),
                    null)),
            "get_burn_plan" => Result<CliCommands.CliRequest, string>.Success(
                new CliCommands.CliRequest(HttpMethod.Get, "/api/recommendations", null)),
            "get_recent_actions" => Result<CliCommands.CliRequest, string>.Success(
                new CliCommands.CliRequest(
                    HttpMethod.Get,
                    BuildQueryPath("/api/actions", ("limit", FormatPositiveInt(ReadInt(args, "limit"))), ("traceId", ReadString(args, "traceId"))),
                    null)),
            "get_traces" => Result<CliCommands.CliRequest, string>.Success(
                new CliCommands.CliRequest(
                    HttpMethod.Get,
                    BuildQueryPath("/api/traces", ("limit", FormatPositiveInt(ReadInt(args, "limit"))), ("traceId", ReadString(args, "traceId"))),
                    null)),
            "get_recent_logs" => Result<CliCommands.CliRequest, string>.Success(
                new CliCommands.CliRequest(
                    HttpMethod.Get,
                    BuildQueryPath(
                        "/api/logs/recent",
                        ("limit", FormatPositiveInt(ReadInt(args, "limit"))),
                        ("level", ReadString(args, "level")),
                        ("minLevel", ReadString(args, "minLevel")),
                        ("traceId", ReadString(args, "traceId")),
                        ("category", ReadString(args, "category"))),
                    null)),
            "get_recent_events" => Result<CliCommands.CliRequest, string>.Success(
                new CliCommands.CliRequest(
                    HttpMethod.Get,
                    BuildQueryPath("/api/events/recent", ("limit", FormatPositiveInt(ReadInt(args, "limit")))),
                    null)),
            "get_ui_snapshot" => Result<CliCommands.CliRequest, string>.Success(
                new CliCommands.CliRequest(HttpMethod.Get, "/api/ui/state", null)),
            "refresh_account" => BuildRefreshToolRequest(args),
            "smart_rotate_ci" => BuildSmartRotateToolRequest(args),
            _ => Result<CliCommands.CliRequest, string>.Failure("Unknown tool: " + toolName),
        };

    private static Result<CliCommands.CliRequest, string> BuildSmartRotateToolRequest(JsonObject args)
    {
        JsonObject allowed = [];
        if (args.TryGetPropertyValue("roles", out JsonNode? roles) && roles is not null)
        {
            allowed["roles"] = roles.DeepClone();
        }

        if (args.TryGetPropertyValue("dryRun", out JsonNode? dryRunNode) && dryRunNode is not null)
        {
            if (dryRunNode is not JsonValue dryVal || !dryVal.TryGetValue(out bool parsedDryRun))
            {
                return Result<CliCommands.CliRequest, string>.Failure("dryRun must be a boolean");
            }

            allowed["dryRun"] = parsedDryRun;
        }
        else
        {
            allowed["dryRun"] = true;
        }

        if (args.TryGetPropertyValue("avoidLiveHolders", out JsonNode? avoidLive) && avoidLive is not null)
        {
            allowed["avoidLiveHolders"] = avoidLive.DeepClone();
        }

        if (args.TryGetPropertyValue("requeueFailedRuns", out JsonNode? requeue) && requeue is not null)
        {
            allowed["requeueFailedRuns"] = requeue.DeepClone();
        }

        if (args.TryGetPropertyValue("force", out JsonNode? force) && force is not null)
        {
            allowed["force"] = force.DeepClone();
        }

        return Result<CliCommands.CliRequest, string>.Success(
            new CliCommands.CliRequest(
                HttpMethod.Post,
                "/api/ci/smart-rotate",
                allowed,
                ClientSource: AssignEndpoints.McpClientHeaderValue));
    }

    private static Result<CliCommands.CliRequest, string> BuildRefreshToolRequest(JsonObject args)
    {
        string? email = ReadString(args, "email");
        string? machine = ReadString(args, "machine");
        bool wait = args["wait"] is JsonValue w && w.TryGetValue(out bool parsedWait) && parsedWait;
        string path = CliCommands.BuildRefreshPath(machine, email, wait);
        return Result<CliCommands.CliRequest, string>.Success(new CliCommands.CliRequest(HttpMethod.Post, path, null));
    }

    private static JsonObject BuildInitializeResult() => new()
    {
        ["protocolVersion"] = ProtocolVersion,
        ["capabilities"] = new JsonObject
        {
            ["tools"] = new JsonObject(),
        },
        ["serverInfo"] = new JsonObject
        {
            ["name"] = "claude-code-account-rotation",
            ["version"] = AppComposition.Version,
        },
    };

    private static JsonArray BuildToolsList() =>
    [
        ToolDef(
            "get_status",
            "Returns compact high-signal fleet status (active lanes, peers, alerts, burnNow, stale accounts, nextCiPick, 7d attribution). Pass machine to query a remote peer on demand.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["machine"] = new JsonObject { ["type"] = "string", ["description"] = "Optional machine id (local or peer id) to query on demand." },
                    ["ifNoneMatch"] = new JsonObject { ["type"] = "string", ["description"] = "Optional ETag for 304 Not Modified conditional check." },
                },
            },
            annotations: ReadOnlyAnnotations()),
        ToolDef(
            "get_diagnostics",
            "Returns recent warning/error/409 refusal ring-buffer entries, rolling JSONL log retention stats, and health status. Pass machine to query a remote peer on demand.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["machine"] = new JsonObject { ["type"] = "string", ["description"] = "Optional machine id (local or peer id) to query on demand." },
                    ["limit"] = new JsonObject { ["type"] = "integer", ["description"] = "Maximum diagnostic entries to return." },
                },
            },
            annotations: ReadOnlyAnnotations()),
        ToolDef(
            "get_burn_plan",
            "Returns the authoritative burn-order queue plus disjoint local and CI account recommendations.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject(),
            },
            annotations: ReadOnlyAnnotations()),
        ToolDef(
            "refresh_account",
            "Triggers a budget-safe quota refresh for one account, one machine, or all accounts.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["email"] = new JsonObject { ["type"] = "string", ["description"] = "Optional account email to refresh." },
                    ["machine"] = new JsonObject { ["type"] = "string", ["description"] = "Optional machine id (local or peer id)." },
                    ["wait"] = new JsonObject { ["type"] = "boolean", ["description"] = "Wait up to 45s for the refresh pass to finish." },
                },
            }),
        ToolDef(
            "smart_rotate_ci",
            "Previews (dryRun=true by default) or rotates exhausted/named CI roles to the next eligible non-local burn-order account. Non-dry-run MCP writes require ciAutomation.allowMcpSmartRotate=true.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["roles"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject { ["type"] = "string" },
                        ["description"] = "Optional CI role prefixes to rotate.",
                    },
                    ["dryRun"] = new JsonObject { ["type"] = "boolean", ["description"] = "Preview planned rotation without writing secrets (defaults to true for MCP calls)." },
                    ["avoidLiveHolders"] = new JsonObject { ["type"] = "boolean", ["description"] = "Avoid accounts currently live on any online side (default true)." },
                    ["requeueFailedRuns"] = new JsonObject { ["type"] = "boolean", ["description"] = "Requeue recently failed rate-limit GitHub Actions runs after rotation." },
                    ["force"] = new JsonObject { ["type"] = "boolean", ["description"] = "Rotate even when below threshold." },
                },
            },
            annotations: new JsonObject
            {
                ["destructiveHint"] = true,
                ["readOnlyHint"] = false,
            }),
        ToolDef(
            "get_recent_actions",
            "Returns the recent operator action ring buffer (mutations and failures across UI, CLI, MCP, peer, and automation) with optional traceId correlation.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["limit"] = new JsonObject { ["type"] = "integer", ["description"] = "Maximum action entries to return." },
                    ["traceId"] = new JsonObject { ["type"] = "string", ["description"] = "Optional W3C traceId filter." },
                },
            },
            annotations: ReadOnlyAnnotations()),
        ToolDef(
            "get_traces",
            "Returns recent in-process OpenTelemetry spans recorded by the local span ring buffer, optionally filtered by traceId.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["limit"] = new JsonObject { ["type"] = "integer", ["description"] = "Maximum span records to return." },
                    ["traceId"] = new JsonObject { ["type"] = "string", ["description"] = "Optional W3C traceId filter." },
                },
            },
            annotations: ReadOnlyAnnotations()),
        ToolDef(
            "get_recent_logs",
            "Returns recent structured JSONL log entries from the rolling log store with optional level, minLevel, traceId, and category filters.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["limit"] = new JsonObject { ["type"] = "integer", ["description"] = "Maximum log entries to return." },
                    ["level"] = new JsonObject { ["type"] = "string", ["description"] = "Optional exact log level filter (trace, debug, info, warning, error, critical)." },
                    ["minLevel"] = new JsonObject { ["type"] = "string", ["description"] = "Optional minimum log severity threshold (trace, debug, info, warning, error, critical)." },
                    ["traceId"] = new JsonObject { ["type"] = "string", ["description"] = "Optional W3C traceId filter." },
                    ["category"] = new JsonObject { ["type"] = "string", ["description"] = "Optional logger category substring filter." },
                },
            },
            annotations: ReadOnlyAnnotations()),
        ToolDef(
            "get_recent_events",
            "Returns recent events from the in-memory SSE event bus ring buffer.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["limit"] = new JsonObject { ["type"] = "integer", ["description"] = "Maximum SSE events to return." },
                },
            },
            annotations: ReadOnlyAnnotations()),
        ToolDef(
            "get_ui_snapshot",
            "Returns the latest browser UI telemetry snapshot (active view, open overlays, recent UI errors, and recent user actions).",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject(),
            },
            annotations: ReadOnlyAnnotations()),
    ];

    private static JsonObject ReadOnlyAnnotations() => new()
    {
        ["readOnlyHint"] = true,
        ["destructiveHint"] = false,
    };

    private static string? FormatPositiveInt(int? value) =>
        value is int parsed && parsed > 0 ? parsed.ToString(CultureInfo.InvariantCulture) : null;

    private static string BuildQueryPath(string basePath, params (string Key, string? Value)[] parameters)
    {
        List<string> parts = [];
        foreach ((string key, string? value) in parameters)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                parts.Add(key + "=" + Uri.EscapeDataString(value.Trim()));
            }
        }

        return parts.Count == 0 ? basePath : basePath + "?" + string.Join('&', parts);
    }

    private static JsonObject ToolDef(string name, string description, JsonObject inputSchema, JsonObject? annotations = null)
    {
        JsonObject def = new()
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = inputSchema,
        };
        if (annotations is not null)
        {
            def["annotations"] = annotations;
        }

        return def;
    }

    private static JsonObject ToolResult(string text, bool isError) => new()
    {
        ["content"] = new JsonArray(new JsonObject
        {
            ["type"] = "text",
            ["text"] = text,
        }),
        ["isError"] = isError,
    };

    private static JsonObject SuccessResponse(JsonNode? id, JsonObject result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["result"] = result,
    };

    private static JsonObject ErrorResponse(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message,
        },
    };

    private static string? ReadString(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    private static int? ReadInt(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue(out int number) ? number : null;
}
