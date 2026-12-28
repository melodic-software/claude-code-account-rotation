using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Cli;
using ClaudeCodeAccountRotation.Core;

namespace ClaudeCodeAccountRotation.App.Mcp;

internal sealed class McpStdioServer(
    HttpClient client,
    Func<(string Url, string Token)?> instanceResolver)
{
    public const string ProtocolVersion = "2025-11-25";

    internal static readonly IReadOnlyList<string> SupportedProtocolVersions =
    [
        ProtocolVersion,
        "2025-06-18",
        "2025-03-26",
        "2024-11-05",
    ];

    private static readonly string[] _telemetryStreams =
    [
        "diagnostics",
        "actions",
        "traces",
        "logs",
        "events",
        "ui_snapshot",
    ];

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
        string? method = JsonText.ReadString(request, "method");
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
            "initialize" => SuccessResponse(id, BuildInitializeResult(parameters)),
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
        string? name = JsonText.ReadString(parameters, "name");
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

        CliCommands.CliRequest mcpRequest = built.Value with { Actor = AppHeaders.McpClientHeaderValue };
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
            "get_status" => ReadRequest(CliCommands.BuildStatusPath(JsonText.ReadString(args, "machine")), JsonText.ReadString(args, "ifNoneMatch")),
            "get_burn_plan" => ReadRequest("/api/recommendations"),
            "get_telemetry" => BuildTelemetryToolRequest(args),
            "refresh_account" => BuildRefreshToolRequest(args),
            "smart_rotate_ci" => BuildSmartRotateToolRequest(args),
            "switch_side" => BuildSwitchToolRequest(args),
            "get_automation_policy" => ReadRequest(CliCommands.AutomationPath),
            "update_automation_policy" => BuildPolicyToolRequest(args),
            _ => Result<CliCommands.CliRequest, string>.Failure("Unknown tool: " + toolName),
        };

    private static Result<CliCommands.CliRequest, string> BuildTelemetryToolRequest(JsonObject args)
    {
        string? stream = JsonText.ReadString(args, "stream");
        if (string.IsNullOrWhiteSpace(stream))
        {
            return Result<CliCommands.CliRequest, string>.Failure(
                "get_telemetry requires stream (" + string.Join(", ", _telemetryStreams) + ")");
        }

        return stream switch
        {
            "diagnostics" => ReadRequest(CliCommands.BuildDiagnosticsPath(JsonText.ReadString(args, "machine"), JsonText.ReadInt32(args, "limit"))),
            "actions" => ReadRequest(CliCommands.BuildQueryPath("/api/actions", LimitOf(args), ("traceId", JsonText.ReadString(args, "traceId")))),
            "traces" => ReadRequest(CliCommands.BuildQueryPath("/api/traces", LimitOf(args), ("traceId", JsonText.ReadString(args, "traceId")))),
            "logs" => ReadRequest(CliCommands.BuildQueryPath(
                "/api/logs/recent",
                LimitOf(args),
                ("level", JsonText.ReadString(args, "level")),
                ("minLevel", JsonText.ReadString(args, "minLevel")),
                ("traceId", JsonText.ReadString(args, "traceId")),
                ("category", JsonText.ReadString(args, "category")))),
            "events" => ReadRequest(CliCommands.BuildQueryPath("/api/events/recent", LimitOf(args))),
            "ui_snapshot" => ReadRequest("/api/ui/state"),
            _ => Result<CliCommands.CliRequest, string>.Failure(
                "Unknown telemetry stream: " + stream + ". Expected one of: " + string.Join(", ", _telemetryStreams) + "."),
        };
    }

    private static Result<CliCommands.CliRequest, string> ReadRequest(string path, string? ifNoneMatch = null) =>
        Result<CliCommands.CliRequest, string>.Success(new CliCommands.CliRequest(HttpMethod.Get, path, null, ifNoneMatch));

    private static (string Key, string? Value) LimitOf(JsonObject args) =>
        ("limit", CliCommands.FormatPositiveInt(JsonText.ReadInt32(args, "limit")));

    private static Result<CliCommands.CliRequest, string> BuildSwitchToolRequest(JsonObject args)
    {
        JsonObject body = new() { ["dryRun"] = true };
        foreach ((string key, JsonNode? node) in args)
        {
            if (key == "dryRun" && node is JsonValue flag && flag.TryGetValue(out bool dryRun))
            {
                body[key] = dryRun;
            }
            else if (key is "machine" or "side" or "email" && node is JsonValue value
                && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text))
            {
                body[key == "email" ? "targetAccount" : key] = text;
            }
            else
            {
                return Result<CliCommands.CliRequest, string>.Failure("Invalid switch_side argument: " + key);
            }
        }

        return Result<CliCommands.CliRequest, string>.Success(new CliCommands.CliRequest(
            HttpMethod.Post, CliCommands.SmartSwitchPath, body, ClientSource: AppHeaders.McpClientHeaderValue));
    }

    private static Result<CliCommands.CliRequest, string> BuildPolicyToolRequest(JsonObject args)
    {
        JsonObject sections = PolicySections();
        if (args.Count == 0 || args.Any(pair => pair.Value is not JsonObject patch
            || sections[pair.Key]?["properties"] is not JsonObject fields
            || patch.Any(field => !fields.ContainsKey(field.Key))))
        {
            return Result<CliCommands.CliRequest, string>.Failure("Pass ciAutomation or localAutomation as a policy patch.");
        }

        return Result<CliCommands.CliRequest, string>.Success(new CliCommands.CliRequest(
            HttpMethod.Put, CliCommands.AutomationPath, args, ClientSource: AppHeaders.McpClientHeaderValue));
    }

    private static Result<CliCommands.CliRequest, string> BuildSmartRotateToolRequest(JsonObject args)
    {
        JsonObject allowed = [];
        CopyIfPresent("roles");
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

        CopyIfPresent("avoidLiveHolders");
        CopyIfPresent("requeueFailedRuns");
        CopyIfPresent("force");

        return Result<CliCommands.CliRequest, string>.Success(
            new CliCommands.CliRequest(
                HttpMethod.Post,
                "/api/ci/smart-rotate",
                allowed,
                ClientSource: AppHeaders.McpClientHeaderValue));

        void CopyIfPresent(string key)
        {
            if (args[key] is JsonNode node)
            {
                allowed[key] = node.DeepClone();
            }
        }
    }

    private static Result<CliCommands.CliRequest, string> BuildRefreshToolRequest(JsonObject args)
    {
        string? email = JsonText.ReadString(args, "email");
        string? machine = JsonText.ReadString(args, "machine");
        bool wait = JsonText.Bool(args, "wait") ?? false;
        string path = CliCommands.BuildRefreshPath(machine, email, wait);
        return Result<CliCommands.CliRequest, string>.Success(new CliCommands.CliRequest(HttpMethod.Post, path, null));
    }

    private static string NegotiateProtocolVersion(JsonObject parameters)
    {
        string? requested = JsonText.ReadString(parameters, "protocolVersion");
        return !string.IsNullOrWhiteSpace(requested)
            && SupportedProtocolVersions.Contains(requested, StringComparer.Ordinal)
                ? requested
                : ProtocolVersion;
    }

    private static JsonObject BuildInitializeResult(JsonObject parameters) => new()
    {
        ["protocolVersion"] = NegotiateProtocolVersion(parameters),
        ["capabilities"] = new JsonObject
        {
            ["tools"] = new JsonObject(),
        },
        ["serverInfo"] = new JsonObject
        {
            ["name"] = "claude-code-account-rotation",
            ["version"] = AppVersion.Current,
        },
    };

    private static JsonArray BuildToolsList() =>
    [
        ToolDef(
            "get_status",
            "Returns compact high-signal fleet status (active sides, peers, alerts, burnNow, stale accounts, nextCiPick, 7d attribution). Pass machine to query a remote peer on demand.",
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
            "get_burn_plan",
            "Returns the authoritative burn-order queue plus disjoint local and CI account recommendations.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject(),
            },
            annotations: ReadOnlyAnnotations()),
        ToolDef(
            "get_telemetry",
            "Reads one loopback observability stream: diagnostics (warnings/errors/409 refusals, log retention, health; optional machine), actions (operator action ring buffer), traces (in-process OTel spans), logs (rolling JSONL log entries), events (SSE event ring buffer), or ui_snapshot (latest browser UI telemetry).",
            new JsonObject
            {
                ["type"] = "object",
                ["required"] = new JsonArray("stream"),
                ["properties"] = new JsonObject
                {
                    ["stream"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray([.. _telemetryStreams.Select(static s => (JsonNode)s)]),
                        ["description"] = "Telemetry stream to read: diagnostics, actions, traces, logs, events, or ui_snapshot.",
                    },
                    ["limit"] = new JsonObject { ["type"] = "integer", ["description"] = "Maximum entries to return (applies to diagnostics, actions, traces, logs, events)." },
                    ["machine"] = new JsonObject { ["type"] = "string", ["description"] = "Optional machine id (local or peer id) to query on demand (diagnostics stream)." },
                    ["traceId"] = new JsonObject { ["type"] = "string", ["description"] = "Optional W3C traceId filter (actions, traces, logs streams)." },
                    ["level"] = new JsonObject { ["type"] = "string", ["description"] = "Optional exact log level filter: trace, debug, info, warning, error, critical (logs stream)." },
                    ["minLevel"] = new JsonObject { ["type"] = "string", ["description"] = "Optional minimum log severity threshold: trace, debug, info, warning, error, critical (logs stream)." },
                    ["category"] = new JsonObject { ["type"] = "string", ["description"] = "Optional logger category substring filter (logs stream)." },
                },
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
            },
            annotations: new JsonObject
            {
                ["readOnlyHint"] = false,
                ["destructiveHint"] = false,
                ["idempotentHint"] = false,
                ["openWorldHint"] = true,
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
            annotations: WriteAnnotations(),
            meta: InteractionRequired()),
        ToolDef(
            "switch_side",
            "Preview or switch the native side, a WSL side or an authorized peer to an eligible spare. Execution requires localAutomation.allowMcpLocalSwitch.",
            new JsonObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["properties"] = new JsonObject
                {
                    ["machine"] = new JsonObject { ["type"] = "string", ["description"] = "Machine id. Defaults to this leader." },
                    ["side"] = new JsonObject { ["type"] = "string", ["description"] = "Side name. Defaults to the native side." },
                    ["email"] = new JsonObject { ["type"] = "string", ["description"] = "Target account. Defaults to burn order." },
                    ["dryRun"] = new JsonObject { ["type"] = "boolean", ["default"] = true },
                },
            },
            annotations: WriteAnnotations(),
            meta: InteractionRequired()),
        ToolDef(
            "get_automation_policy",
            "Read CI and local rotation settings with webhook details redacted.",
            new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
            annotations: ReadOnlyAnnotations()),
        ToolDef(
            "update_automation_policy",
            "Patch only the supplied CI or local settings. Requires localAutomation.allowMcpPolicyUpdates to be enabled beforehand.",
            new JsonObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["minProperties"] = 1,
                ["properties"] = PolicySections(),
            },
            annotations: WriteAnnotations(),
            meta: InteractionRequired()),
    ];

    private static JsonObject PolicySections() => new()
    {
        ["ciAutomation"] = PolicySchema(
            ["apiKeyAutoRotationEnabled", "oauthCiAutoRotationEnabled", "avoidLocalLiveHolders",
                "requeueLimitFailedRuns", "allowMcpSmartRotate", "allowOverlapFallback", "activeRefreshEnabled"],
            ["rotateThresholdPercent", "overlapMaxUsedPercent", "staleThresholdMinutes", "burnNowWindowHours"],
            nullableThresholds: true),
        ["localAutomation"] = PolicySchema(
            ["enabled", "includeRemotePeers", "allowMcpLocalSwitch", "allowMcpPolicyUpdates"],
            ["cooldownMinutes"],
            nullableThresholds: false),
    };

    private static JsonObject PolicySchema(string[] flags, string[] numbers, bool nullableThresholds)
    {
        JsonObject properties = [];
        foreach (string name in flags)
        {
            properties[name] = new JsonObject { ["type"] = "boolean" };
        }

        foreach (string name in numbers.Append("activeRefreshIntervalMinutes"))
        {
            properties[name] = new JsonObject { ["type"] = "integer" };
        }

        foreach (string name in new[] { "fiveHourThresholdPercent", "sevenDayThresholdPercent" })
        {
            properties[name] = new JsonObject { ["type"] = nullableThresholds ? new JsonArray("integer", "null") : "integer" };
        }

        return new JsonObject { ["type"] = "object", ["properties"] = properties, ["additionalProperties"] = false };
    }

    private static JsonObject WriteAnnotations() => new()
    {
        ["destructiveHint"] = true,
        ["readOnlyHint"] = false,
    };

    private static JsonObject InteractionRequired() => new() { ["anthropic/requiresUserInteraction"] = true };

    private static JsonObject ReadOnlyAnnotations() => new()
    {
        ["readOnlyHint"] = true,
        ["destructiveHint"] = false,
    };

    private static JsonObject ToolDef(
        string name,
        string description,
        JsonObject inputSchema,
        JsonObject? annotations = null,
        JsonObject? meta = null)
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

        if (meta is not null)
        {
            def["_meta"] = meta;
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
}
