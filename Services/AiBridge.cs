using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using StarcraftCommand.Models;

namespace StarcraftCommand.Services;

/// <summary>
/// Local named-pipe bridge for the MCP server (StarcraftCommand.Mcp). This process is elevated and the MCP
/// server is not, so the bridge only offers what the tray UI already does: read telemetry and profiles, switch
/// to a visible profile, set or clear the fan override. Writes need "Allow AI control" in Settings, are rate
/// limited, logged and shown as a tray notification. All hardware access goes through <see cref="HardwareService"/>,
/// so its clamps, failsafe and fan hand-back still apply.
/// </summary>
internal sealed class AiBridge : IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    private const long MinWriteIntervalMs = 2_000;

    private readonly HardwareService _hw;
    private readonly Action<string, string> _notify;
    private readonly CancellationTokenSource _cts = new();
    private long _lastWriteMs = long.MinValue / 2;

    /// <param name="notify">Shows a notification: title, then text.</param>
    public AiBridge(HardwareService hw, Action<string, string> notify)
    {
        _hw = hw;
        _notify = notify;
    }

    public void Start() => _ = Task.Run(RunAsync);

    /// <summary>
    /// Not PipeOptions.CurrentUserOnly: in an elevated process that grants and hands ownership to the
    /// Administrators group, which the user's normal (filtered) token can't use. Instead: the user's own SID
    /// only, owned by that SID, network logons denied, and a single instance created first so no other
    /// process can hold the name.
    /// </summary>
    private static NamedPipeServerStream CreatePipe()
    {
        var user = WindowsIdentity.GetCurrent().User!;
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.SetOwner(user);
        return NamedPipeServerStreamAcl.Create(AiProtocol.PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, security);
    }

    private async Task RunAsync()
    {
        NamedPipeServerStream pipe;
        try { pipe = CreatePipe(); }
        catch (Exception e)
        {
            // Name already taken (another instance, or a squatter): don't share it
            AppLog.Write($"AI bridge not started: {e.Message}");
            return;
        }

        using (pipe)
        {
            var ct = _cts.Token;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await pipe.WaitForConnectionAsync(ct);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(RequestTimeout);
                    var line = await AiProtocol.ReadRequestAsync(pipe, timeout.Token);
                    // Hardware calls block (WMI), so they run off the pipe's async path
                    var reply = await Task.Run(() => Handle(line), ct);
                    await pipe.WriteAsync(System.Text.Encoding.UTF8.GetBytes(reply + "\n"), timeout.Token);
                    await pipe.FlushAsync(timeout.Token);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception e) when (e is IOException or OperationCanceledException)
                {
                    // Client went away or was too slow; drop it and wait for the next one
                }
                catch (Exception e)
                {
                    AppLog.Write($"AI bridge error: {e.Message}");
                }
                finally
                {
                    if (pipe.IsConnected) pipe.Disconnect();
                }
            }
        }
    }

    internal string Handle(string? line)
    {
        if (line is null) return AiProtocol.Error($"Send one JSON request of at most {AiProtocol.MaxRequestBytes} bytes, ending in a newline");

        AiRequest req;
        try { req = AiProtocol.Parse(line); }
        catch (FormatException e) { return AiProtocol.Error(e.Message); }

        if (req.IsWrite)
        {
            if (!_hw.ReadSettings(s => s.AllowAiControl))
                return AiProtocol.Error("AI control is off. The user can turn on 'Allow AI control' in Starcraft Command settings (General).");
            var now = Environment.TickCount64;
            if (now - _lastWriteMs < MinWriteIntervalMs) return AiProtocol.Error("Too many changes; wait 2 seconds between them");
            _lastWriteMs = now;
        }

        try
        {
            return req.Verb switch
            {
                AiVerb.GetTelemetry => AiProtocol.Ok(Telemetry()),
                AiVerb.ListProfiles => AiProtocol.Ok(Profiles()),
                AiVerb.GetStatus => AiProtocol.Ok(Status()),
                AiVerb.ApplyProfile => ApplyProfile(req.ProfileId!.Value, req.Client),
                AiVerb.SetFanOverride => SetFan(new FanSetting { Mode = req.Mode!.Value, FixedRpm = req.Rpm ?? 3000 }, req.Client),
                AiVerb.ClearFanOverride => SetFan(null, req.Client),
                _ => AiProtocol.Error("Unsupported verb"),
            };
        }
        catch (Exception e)
        {
            AppLog.Write($"AI request {req.Verb} failed: {e.Message}");
            return AiProtocol.Error($"Failed: {e.Message}");
        }
    }

    private object Telemetry()
    {
        var t = _hw.Latest;
        var pm = t.Pm;
        return new
        {
            time = t.Time,
            cpuC = t.CpuC,
            fanRpm = t.FanRpm,
            fanManual = t.FanManual,
            fanTargetRpm = t.FanTargetRpm,
            onAc = t.OnAc,
            profileId = t.ProfileId,
            profile = _hw.ReadSettings(s => s.FindProfile(t.ProfileId)?.Name),
            fanOverride = t.FanOverride?.Mode.ToString(),
            failsafeActive = t.FailsafeActive,
            smu = pm is null ? null : new
            {
                packageW = Math.Round(pm.FastValue, 1),
                stapmLimitW = Math.Round(pm.StapmLimit, 1),
                slowLimitW = Math.Round(pm.SlowLimit, 1),
                fastLimitW = Math.Round(pm.FastLimit, 1),
                tctlC = Math.Round(pm.TctlValue, 1),
                tctlLimitC = Math.Round(pm.TctlLimit, 1),
                skinC = Math.Round(pm.SkinValue, 1),
                skinLimitC = Math.Round(pm.SkinLimit, 1),
            },
        };
    }

    private object Profiles() => _hw.ReadSettings(s => s.Profiles
        .Where(p => p.Visible)
        .Select(p => new
        {
            id = p.Id,
            name = p.Name,
            description = p.Description,
            hpBase = p.Base.ToString(),
            preset = p.IsPreset,
            active = p.Id == s.ActiveProfileId,
        })
        .ToList());

    private object Status()
    {
        var t = _hw.Latest;
        return new
        {
            aiControlAllowed = _hw.ReadSettings(s => s.AllowAiControl),
            ecError = t.EcError,
            smuError = t.SmuError,
            smu = _hw.SmuInfo,
            smuDrift = t.SmuDrift,
            autoSwitchPaused = t.AutoSwitchPaused,
            otherFanControlRunning = t.FanControlRunning,
            fanRpmRange = new[] { Hardware.EcMap.MinRpm, Hardware.EcMap.MaxRpm },
        };
    }

    private string ApplyProfile(Guid id, string? client)
    {
        // Only profiles the flyout shows: hidden ones aren't a choice the user offers
        var name = _hw.ReadSettings(s => s.FindProfile(id) is { Visible: true } p ? p.Name : null);
        if (name is null) return AiProtocol.Error("No such profile; use list_profiles");
        _hw.ApplyProfile(id);
        Report(client, $"switched to profile '{name}'", $"Switched to {name}.");
        return AiProtocol.Ok(new { profile = name });
    }

    private string SetFan(FanSetting? fan, string? client)
    {
        _hw.SetFanOverride(fan);
        var text = fan is null ? "follow profile" : fan.Mode == FanMode.Fixed ? $"fixed {fan.FixedRpm} RPM" : fan.Mode.ToString().ToLowerInvariant();
        var body = fan?.Mode switch
        {
            null => _hw.ReadSettings(s => s.FindProfile(s.ActiveProfileId)?.Name) is { } profile
                ? $"Fan back on the {profile} profile."
                : "Fan back on the active profile.",
            FanMode.Max => "Fan at full speed.",
            FanMode.Fixed => $"Fan held at {fan!.FixedRpm:N0} RPM.",
            _ => "Fan under HP's automatic control.",
        };
        Report(client, $"set the fan to {text}", body);
        return AiProtocol.Ok(new { fan = text });
    }

    private void Report(string? client, string logText, string body)
    {
        AppLog.Write(client is null ? $"AI {logText}" : $"AI ({client}) {logText}");
        _notify($"Changed by {client ?? "your AI assistant"}", body);
    }

    // Not disposing _cts: the listener may still be reading its token as it winds down
    public void Dispose() => _cts.Cancel();
}
