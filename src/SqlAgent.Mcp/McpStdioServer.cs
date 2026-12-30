using System.Text.Json;
using System.Text.Json.Nodes;
using SqlAgent.Core.Configuration;

namespace SqlAgent.Mcp;

/// <summary>
/// Minimal, zero-dependency MCP JSON-RPC 2.0 server over stdio.
/// Strictly writes ONLY JSON-RPC messages to stdout; diagnostics go to stderr.
/// </summary>
public sealed class McpStdioServer
{
    private const string ServerName = "LocalSqlAgent";
    private const string ServerVersion = "3.0.0";
    private const string DefaultProtocolVersion = "2024-11-05";

    private readonly McpToolHandler _tools;
    private readonly GovernanceOptions _governance;
    private readonly TextReader _input;
    private readonly TextWriter _output;
    private readonly TextWriter _log;

    public McpStdioServer(
        McpToolHandler tools,
        GovernanceOptions governance,
        TextReader input,
        TextWriter output,
        TextWriter log)
    {
        _tools = tools;
        _governance = governance;
        _input = input;
        _output = output;
        _log = log;
    }

    public async Task RunAsync(CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            var line = await _input.ReadLineAsync(ct);
            if (line is null)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var response = await ProcessLineAsync(line, ct);
            if (response is not null)
            {
                await _output.WriteLineAsync(response);
                await _output.FlushAsync(ct);
            }
        }
    }

    public async Task<string?> ProcessLineAsync(string line, CancellationToken ct = default)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(line);
        }
        catch (JsonException ex)
        {
            return FormatError(null, -32700, $"Parse error: {ex.Message}");
        }

        if (root is not JsonObject req)
        {
            return FormatError(null, -32600, "Invalid JSON-RPC request.");
        }

        var id = req["id"]?.DeepClone();
        var method = req["method"]?.GetValue<string>();
        var @params = req["params"] as JsonObject;

        // Notifications have no id and expect no response
        if (id is null)
        {
            if (string.Equals(method, "notifications/initialized", StringComparison.Ordinal))
            {
                _log.WriteLine("[LocalSqlAgent.Mcp] Client initialized.");
            }
            return null;
        }

        if (string.IsNullOrWhiteSpace(method))
        {
            return FormatError(id, -32600, "Missing method.");
        }

        try
        {
            return method switch
            {
                "initialize" => HandleInitialize(id, @params),
                "ping" => FormatResult(id, new JsonObject()),
                "tools/list" => FormatResult(id, new JsonObject
                {
                    ["tools"] = McpToolHandler.GetToolDefinitions(_governance.Mode == AgentMode.DmlConfirm)
                }),
                "tools/call" => await HandleToolCallAsync(id, @params, ct),
                _ => FormatError(id, -32601, $"Method not found: '{method}'.")
            };
        }
        catch (KeyNotFoundException ex)
        {
            return FormatError(id, -32602, ex.Message);
        }
        catch (Exception ex)
        {
            _log.WriteLine($"[LocalSqlAgent.Mcp] Error handling '{method}': {ex.Message}");
            return FormatError(id, -32603, ex.Message);
        }
    }

    private static string HandleInitialize(JsonNode id, JsonObject? @params)
    {
        var requested = @params?["protocolVersion"]?.GetValue<string>();
        var protocolVersion = string.IsNullOrWhiteSpace(requested) ? DefaultProtocolVersion : requested;

        var result = new JsonObject
        {
            ["protocolVersion"] = protocolVersion,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject { ["listChanged"] = false }
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = ServerName,
                ["version"] = ServerVersion
            }
        };

        return FormatResult(id, result);
    }

    private async Task<string> HandleToolCallAsync(JsonNode id, JsonObject? @params, CancellationToken ct)
    {
        var name = @params?["name"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(name))
        {
            return FormatError(id, -32602, "Missing tool name.");
        }

        var arguments = @params?["arguments"] as JsonObject;
        var (isError, payload) = await _tools.CallToolAsync(name, arguments, ct);
        var text = JsonSerializer.Serialize(payload, McpJson.Options);

        var result = new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = text
                }
            },
            ["isError"] = isError
        };

        return FormatResult(id, result);
    }

    private static string FormatResult(JsonNode id, JsonObject result)
    {
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = result
        };
        return envelope.ToJsonString(McpJson.Options);
    }

    private static string FormatError(JsonNode? id, int code, string message)
    {
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        };
        return envelope.ToJsonString(McpJson.Options);
    }
}
