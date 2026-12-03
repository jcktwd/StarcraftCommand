using System.ComponentModel;
using System.Diagnostics;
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
    public static Task<string> GetTelemetry(McpServer server, CancellationToken ct) => Bridge.Send(server, new() { ["verb"] = "get_telemetry" }, ct);

    [McpServerTool(Name = "list_profiles", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("The profiles the user can pick from (id, name, description, HP base mode, which one is active).")]
    public static Task<string> ListProfiles(McpServer server, CancellationToken ct) => Bridge.Send(server, new() { ["verb"] = "list_profiles" }, ct);

    [McpServerTool(Name = "get_status", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Whether AI control is allowed, hardware access errors, SMU firmware info, and the allowed fan RPM range.")]
    public static Task<string> GetStatus(McpServer server, CancellationToken ct) => Bridge.Send(server, new() { ["verb"] = "get_status" }, ct);

    [McpServerTool(Name = "apply_profile", Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Switch to one of the user's profiles. Needs 'Allow AI control' turned on in Starcraft Command; the user sees a notification.")]
    public static Task<string> ApplyProfile(McpServer server, [Description("Profile id from list_profiles")] string profileId, CancellationToken ct) =>
        Bridge.Send(server, new() { ["verb"] = "apply_profile", ["profileId"] = profileId }, ct);

    [McpServerTool(Name = "set_fan_override", Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Temporarily override the fan until the next profile change: 'auto' (HP firmware), 'max' (full speed) or 'fixed' with rpm. The overheat failsafe still applies. Needs 'Allow AI control'.")]
    public static Task<string> SetFanOverride(
        McpServer server,
        [Description("auto, max or fixed")] string mode,
        [Description("Target speed for mode fixed, 1700 to 6100 RPM")] int? rpm,
        CancellationToken ct)
    {
        var req = new JsonObject { ["verb"] = "set_fan_override", ["mode"] = mode };
        if (rpm is int r) req["rpm"] = r;
        return Bridge.Send(server, req, ct);
    }

    [McpServerTool(Name = "clear_fan_override", Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Remove the fan override so the fan follows the active profile again. Needs 'Allow AI control'.")]
    public static Task<string> ClearFanOverride(McpServer server, CancellationToken ct) => Bridge.Send(server, new() { ["verb"] = "clear_fan_override" }, ct);
}

internal static class Bridge
{
    private const string PipeName = "StarcraftCommand.Ai";
    private const string TrayProcess = "StarcraftCommand";
    private const string StartupTaskName = "StarcraftCommand";
    private const int MaxReplyBytes = 64 * 1024;
    private const int MaxClientLength = 40;
    private static readonly SemaphoreSlim LaunchLock = new(1, 1);

    // clientInfo ids of common clients that don't send a display title
    private static readonly Dictionary<string, string> KnownClients = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude-code"] = "Claude Code",
        ["claude-ai"] = "Claude Desktop",
    };

    /// <summary>One request per connection. Errors from the tray app come back as MCP tool errors.</summary>
    public static async Task<string> Send(McpServer server, JsonObject request, CancellationToken ct)
    {
        if (ClientName(server) is { } client) request["client"] = client;

        using var pipe = await ConnectAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));

        var reply = new MemoryStream();
        try
        {
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(request.ToJsonString() + "\n"), timeout.Token);
            await pipe.FlushAsync(timeout.Token);

            var buffer = new byte[4096];
            int n;
            while ((n = await pipe.ReadAsync(buffer, timeout.Token)) > 0)
            {
                reply.Write(buffer, 0, n);
                if (reply.Length > MaxReplyBytes) throw new McpException("Reply from Starcraft Command was too large");
                if (buffer[n - 1] == (byte)'\n') break;
            }
        }
        catch (IOException)
        {
            throw new McpException("Lost the connection to Starcraft Command; it may have closed. Nothing was confirmed as changed.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new McpException("Starcraft Command did not answer in time.");
        }

        return ReadReply(reply.ToArray());
    }

    /// <summary>The tray app's reply as the tool result, or an <see cref="McpException"/> for anything else.</summary>
    internal static string ReadReply(byte[] reply)
    {
        if (reply.Length == 0)
            throw new McpException("Starcraft Command closed the connection without answering; it may have exited. Nothing was confirmed as changed.");
        try
        {
            using var doc = JsonDocument.Parse(reply);
            var root = doc.RootElement;
            if (root.GetProperty("ok").GetBoolean()) return root.GetProperty("result").GetRawText();
            throw new McpException(root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString()! : "Request refused");
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new McpException("Starcraft Command sent a reply this MCP server can't read; the two may be different versions.");
        }
    }

    /// <summary>Display name for the notification: the client's title, a known name, or its raw id, cut to what the tray app accepts.</summary>
    internal static string? ClientName(McpServer server)
    {
        var info = server.ClientInfo;
        if (info is null) return null;
        return ClientName(info.Title, info.Name);
    }

    internal static string? ClientName(string? title, string? id)
    {
        var raw = !string.IsNullOrWhiteSpace(title) ? title
            : id is not null && KnownClients.TryGetValue(id, out var known) ? known
            : id;
        if (raw is null) return null;
        var clean = new string(raw.Where(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '.' or '-' or '_' or '(' or ')').ToArray()).Trim();
        if (clean.Length > MaxClientLength) clean = clean[..MaxClientLength].TrimEnd();
        return clean.Length == 0 ? null : clean;
    }

    private static async Task<NamedPipeClientStream> ConnectAsync(CancellationToken ct)
    {
        if (await TryConnectAsync(2000, ct) is { } pipe) return pipe;

        if (Process.GetProcessesByName(TrayProcess).Length > 0)
        {
            // Running but slow to answer (busy, or still starting): give it longer, never start a second copy
            return await TryConnectAsync(10_000, ct)
                ?? throw new McpException("Starcraft Command is running but its AI bridge isn't answering. It may be an older version without the bridge; try restarting it.");
        }

        await LaunchLock.WaitAsync(ct);
        try
        {
            // Another tool call may have started it while this one waited
            if (Process.GetProcessesByName(TrayProcess).Length == 0) Launch();
        }
        finally { LaunchLock.Release(); }

        return await TryConnectAsync(30_000, ct)
            ?? throw new McpException("Started Starcraft Command, but its AI bridge didn't come up within 30 seconds.");
    }

    private static async Task<NamedPipeClientStream?> TryConnectAsync(int timeoutMs, CancellationToken ct)
    {
        // Not PipeOptions.CurrentUserOnly: it compares against this token's default owner, which is the
        // Administrators group when the client itself runs elevated. The user's SID is what the tray app sets.
        var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(timeoutMs, ct);
        }
        catch (TimeoutException)
        {
            pipe.Dispose();
            return null;
        }
        if (!IsOwnedByCurrentUser(pipe))
        {
            pipe.Dispose();
            throw new McpException("The Starcraft Command pipe is owned by another account; refusing to use it.");
        }
        return pipe;
    }

    /// <summary>
    /// Starts the tray app the way the user set it up: their elevated logon task if there is one (no prompt),
    /// otherwise the installed exe next to this folder, which shows the Windows admin prompt for the user to accept.
    /// </summary>
    private static void Launch()
    {
        var schtasks = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
        using (var task = Process.Start(new ProcessStartInfo(schtasks, ["/run", "/tn", StartupTaskName])
               { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true }))
        {
            if (task is not null && task.WaitForExit(5000) && task.ExitCode == 0) return;
        }

        // Installed layout: <install dir>\StarcraftCommand.exe and <install dir>\Mcp\ (this exe)
        var exe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "StarcraftCommand.exe"));
        if (!File.Exists(exe))
            throw new McpException("Starcraft Command is not running, and it isn't installed next to this MCP server, so it can't be started from here.");
        try
        {
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true })?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            throw new McpException("Starcraft Command is not running, and starting it was cancelled at the Windows admin prompt.");
        }
    }

    private static bool IsOwnedByCurrentUser(NamedPipeClientStream pipe) =>
        pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner &&
        owner == WindowsIdentity.GetCurrent().User;
}
