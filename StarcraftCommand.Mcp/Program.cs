using System.ComponentModel;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;

// MCP server over stdio for Starcraft Command. No network listener: it only relays a fixed set of requests to
// the tray app's local named pipe, which validates them and decides what is allowed.
var builder = Host.CreateApplicationBuilder(args);
// stdout carries the MCP protocol, so logs go to stderr
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithToolsFromAssembly();
await builder.Build().RunAsync();

[McpServerToolType]
public static class StarcraftTools
{
    [McpServerTool(Name = "get_telemetry", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Live readings from the laptop: CPU temperature, fan speed, package power, SMU power and temperature limits, skin temperature, AC or battery, and the active profile.")]
    public static Task<string> GetTelemetry(CancellationToken ct) => Bridge.Send(new() { ["verb"] = "get_telemetry" }, ct);

    [McpServerTool(Name = "list_profiles", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("The profiles the user can pick from (id, name, description, HP base mode, which one is active).")]
    public static Task<string> ListProfiles(CancellationToken ct) => Bridge.Send(new() { ["verb"] = "list_profiles" }, ct);

    [McpServerTool(Name = "get_status", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Whether AI control is allowed, hardware access errors, SMU firmware info, and the allowed fan RPM range.")]
    public static Task<string> GetStatus(CancellationToken ct) => Bridge.Send(new() { ["verb"] = "get_status" }, ct);

    [McpServerTool(Name = "apply_profile", Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Switch to one of the user's profiles. Needs 'Allow AI control' turned on in Starcraft Command; the user sees a notification.")]
    public static Task<string> ApplyProfile([Description("Profile id from list_profiles")] string profileId, CancellationToken ct) =>
        Bridge.Send(new() { ["verb"] = "apply_profile", ["profileId"] = profileId }, ct);

    [McpServerTool(Name = "set_fan_override", Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Temporarily override the fan until the next profile change: 'auto' (HP firmware), 'max' (full speed) or 'fixed' with rpm. The overheat failsafe still applies. Needs 'Allow AI control'.")]
    public static Task<string> SetFanOverride(
        [Description("auto, max or fixed")] string mode,
        [Description("Target speed for mode fixed, 1700 to 6100 RPM")] int? rpm,
        CancellationToken ct)
    {
        var req = new JsonObject { ["verb"] = "set_fan_override", ["mode"] = mode };
        if (rpm is int r) req["rpm"] = r;
        return Bridge.Send(req, ct);
    }

    [McpServerTool(Name = "clear_fan_override", Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Remove the fan override so the fan follows the active profile again. Needs 'Allow AI control'.")]
    public static Task<string> ClearFanOverride(CancellationToken ct) => Bridge.Send(new() { ["verb"] = "clear_fan_override" }, ct);
}

internal static class Bridge
{
    private const string PipeName = "StarcraftCommand.Ai";
    private const int MaxReplyBytes = 64 * 1024;

    /// <summary>One request per connection. Errors from the tray app come back as MCP tool errors.</summary>
    public static async Task<string> Send(JsonObject request, CancellationToken ct)
    {
        // Not PipeOptions.CurrentUserOnly: it compares against this token's default owner, which is the
        // Administrators group when the client itself runs elevated. The user's SID is what the tray app sets.
        using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await pipe.ConnectAsync(2000, timeout.Token);
        }
        catch (TimeoutException)
        {
            throw new McpException("Starcraft Command is not running, or is too old to have the AI bridge.");
        }
        if (!IsOwnedByCurrentUser(pipe)) throw new McpException("The Starcraft Command pipe is owned by another account; refusing to use it.");

        await pipe.WriteAsync(Encoding.UTF8.GetBytes(request.ToJsonString() + "\n"), timeout.Token);
        await pipe.FlushAsync(timeout.Token);

        var reply = new MemoryStream();
        var buffer = new byte[4096];
        int n;
        while ((n = await pipe.ReadAsync(buffer, timeout.Token)) > 0)
        {
            reply.Write(buffer, 0, n);
            if (reply.Length > MaxReplyBytes) throw new McpException("Reply from Starcraft Command was too large");
            if (buffer[n - 1] == (byte)'\n') break;
        }

        using var doc = JsonDocument.Parse(reply.ToArray());
        var root = doc.RootElement;
        if (!root.GetProperty("ok").GetBoolean()) throw new McpException(root.GetProperty("error").GetString() ?? "Request refused");
        return root.GetProperty("result").GetRawText();
    }

    private static bool IsOwnedByCurrentUser(NamedPipeClientStream pipe) =>
        pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner &&
        owner == WindowsIdentity.GetCurrent().User;
}
