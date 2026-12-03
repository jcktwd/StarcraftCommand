using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using StarcraftCommand.Models;
using StarcraftCommand.Services;
using Xunit;

namespace StarcraftCommand.Tests;

public sealed class AiProtocolTests
{
    [Theory]
    [InlineData("""{"verb":"get_telemetry"}""", "GetTelemetry")]
    [InlineData("""{"verb":"list_profiles"}""", "ListProfiles")]
    [InlineData("""{"verb":"get_status"}""", "GetStatus")]
    [InlineData("""{"verb":"clear_fan_override"}""", "ClearFanOverride")]
    public void Parse_AcceptsReadVerbsAndClear(string json, string verb) =>
        Assert.Equal(verb, AiProtocol.Parse(json).Verb.ToString());

    [Fact]
    public void Parse_ApplyProfile_ReadsId()
    {
        var id = Guid.NewGuid();
        var req = AiProtocol.Parse($$"""{"verb":"apply_profile","profileId":"{{id}}"}""");
        Assert.Equal(AiVerb.ApplyProfile, req.Verb);
        Assert.Equal(id, req.ProfileId);
        Assert.True(req.IsWrite);
    }

    [Fact]
    public void Parse_FixedFan_ReadsRpm()
    {
        var req = AiProtocol.Parse("""{"verb":"set_fan_override","mode":"fixed","rpm":3000}""");
        Assert.Equal(FanMode.Fixed, req.Mode);
        Assert.Equal(3000, req.Rpm);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("""{"verb":"write_ec","addr":15}""")]                                   // not an allowed verb
    [InlineData("""{"verb":"get_status","extra":1}""")]                                  // unknown field
    [InlineData("""{"verb":"get_status","verb":"get_status"}""")]                        // duplicate field
    [InlineData("""{"verb":"apply_profile"}""")]                                         // missing id
    [InlineData("""{"verb":"apply_profile","profileId":"Quiet"}""")]                     // not a GUID
    [InlineData("""{"verb":"set_fan_override","mode":"curve"}""")]                       // curve not offered
    [InlineData("""{"verb":"set_fan_override","mode":"fixed"}""")]                       // fixed needs rpm
    [InlineData("""{"verb":"set_fan_override","mode":"fixed","rpm":900}""")]             // below the stall floor
    [InlineData("""{"verb":"set_fan_override","mode":"fixed","rpm":10000}""")]           // above the max
    [InlineData("""{"verb":"set_fan_override","mode":"fixed","rpm":3000.5}""")]          // not whole
    [InlineData("""{"verb":"set_fan_override","mode":"fixed","rpm":"3000"}""")]          // wrong type
    [InlineData("""{"verb":"set_fan_override","mode":"max","rpm":3000}""")]              // rpm without fixed
    [InlineData("""{"verb":"get_status","x":{"y":{"z":1}}}""")]                          // too deep
    [InlineData("""{"verb":"get_status","client":""}""")]                                // empty client
    [InlineData("""{"verb":"get_status","client":"Claude\nCode"}""")]                    // control character
    [InlineData("""{"verb":"get_status","client":"Clаude"}""")]                     // look-alike letter
    [InlineData("""{"verb":"get_status","client":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}""")] // over 40
    [InlineData("""{"verb":"get_status","client":3}""")]                                 // not a string
    public void Parse_RejectsInvalidRequests(string json) =>
        Assert.Throws<FormatException>(() => AiProtocol.Parse(json));

    [Fact]
    public async Task ReadRequest_ReturnsLineWithoutNewline()
    {
        using var s = new MemoryStream(Encoding.UTF8.GetBytes("{\"verb\":\"get_status\"}\nrest"));
        Assert.Equal("{\"verb\":\"get_status\"}", await AiProtocol.ReadRequestAsync(s, CancellationToken.None));
    }

    [Fact]
    public async Task ReadRequest_RejectsOversizedUnterminatedAndBadUtf8()
    {
        using var big = new MemoryStream(Encoding.UTF8.GetBytes(new string('a', AiProtocol.MaxRequestBytes) + "\n"));
        Assert.Null(await AiProtocol.ReadRequestAsync(big, CancellationToken.None));

        using var open = new MemoryStream(Encoding.UTF8.GetBytes("{\"verb\":\"get_status\"}"));
        Assert.Null(await AiProtocol.ReadRequestAsync(open, CancellationToken.None));

        using var bad = new MemoryStream([0xFF, 0xFE, (byte)'\n']);
        Assert.Null(await AiProtocol.ReadRequestAsync(bad, CancellationToken.None));
    }

    [Fact]
    public async Task Bridge_PipeIsOwnedByTheUserAndAnswers()
    {
        // The tray app may already own the pipe on a dev machine
        if (File.Exists($@"\\.\pipe\{AiProtocol.PipeName}")) return;

        using var hw = new HardwareService();
        using var bridge = new AiBridge(hw, (_, _) => { });
        bridge.Start();

        using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", AiProtocol.PipeName, System.IO.Pipes.PipeDirection.InOut);
        await pipe.ConnectAsync(5000);
        // The MCP client refuses the pipe unless this holds, whether the test runs elevated (CI) or not
        Assert.Equal(System.Security.Principal.WindowsIdentity.GetCurrent().User,
            pipe.GetAccessControl().GetOwner(typeof(System.Security.Principal.SecurityIdentifier)));
        await pipe.WriteAsync(Encoding.UTF8.GetBytes("{\"verb\":\"get_status\"}\n"));
        using var reader = new StreamReader(pipe);
        var reply = JsonDocument.Parse(await reader.ReadLineAsync() ?? "").RootElement;
        Assert.True(reply.GetProperty("ok").GetBoolean());
        Assert.Equal(1700, reply.GetProperty("result").GetProperty("fanRpmRange")[0].GetInt32());
    }

    [Fact]
    public void Handle_RefusesWritesUntilAiControlIsAllowed()
    {
        // Never started, so no EC/SMU is opened
        using var hw = new HardwareService();
        hw.Settings.AllowAiControl = false;
        var bridge = new AiBridge(hw, (_, _) => throw new InvalidOperationException("must not notify"));
        var id = hw.Settings.Profiles[0].Id;

        var reply = JsonDocument.Parse(bridge.Handle($$"""{"verb":"apply_profile","profileId":"{{id}}"}""")).RootElement;
        Assert.False(reply.GetProperty("ok").GetBoolean());
        Assert.Contains("AI control is off", reply.GetProperty("error").GetString());

        var read = JsonDocument.Parse(bridge.Handle("""{"verb":"list_profiles"}""")).RootElement;
        Assert.True(read.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public void Parse_ReadsClientOnAnyVerb()
    {
        Assert.Equal("Claude Code", AiProtocol.Parse("""{"verb":"get_status","client":"Claude Code"}""").Client);
        Assert.Equal("Claude Code", AiProtocol.Parse("""{"verb":"set_fan_override","mode":"max","client":"Claude Code"}""").Client);
        Assert.Null(AiProtocol.Parse("""{"verb":"get_status"}""").Client);
    }

    [Fact]
    public void Handle_NotificationNamesTheClient()
    {
        // Never started, so the fan override is only recorded, not sent to the EC
        using var hw = new HardwareService();
        hw.Settings.AllowAiControl = true;
        var shown = new List<(string Title, string Text)>();
        var bridge = new AiBridge(hw, (title, text) => shown.Add((title, text)));

        Assert.Contains("\"ok\":true", bridge.Handle("""{"verb":"set_fan_override","mode":"max","client":"Claude Code"}"""));
        Assert.Equal(("Changed by Claude Code", "Fan at full speed."), shown[^1]);
    }

    [Fact]
    public void Handle_NotificationWithoutClientSaysAssistant()
    {
        using var hw = new HardwareService();
        hw.Settings.AllowAiControl = true;
        var shown = new List<(string Title, string Text)>();
        var bridge = new AiBridge(hw, (title, text) => shown.Add((title, text)));

        bridge.Handle("""{"verb":"clear_fan_override"}""");
        Assert.Equal("Changed by your AI assistant", shown[^1].Title);
        Assert.StartsWith("Fan back on the ", shown[^1].Text);
    }

    [Theory]
    [InlineData("Claude Code", "claude-code", "Claude Code")]  // title wins
    [InlineData(null, "claude-code", "Claude Code")]           // known id
    [InlineData(null, "claude-ai", "Claude Desktop")]
    [InlineData(null, "my-tool", "my-tool")]                   // unknown id as is
    [InlineData("Bad‮name\n", null, "Badname")]           // stripped to what the tray app accepts
    [InlineData(null, "\u0001", null)]                         // nothing left: no name sent
    [InlineData(null, null, null)]
    public void Mcp_ClientName(string? title, string? id, string? expected) =>
        Assert.Equal(expected, Bridge.ClientName(title, id));

    [Fact]
    public void Mcp_ClientNameFitsTheProtocol()
    {
        var name = Bridge.ClientName(new string('x', 100), null)!;
        Assert.Equal(40, AiProtocol.Parse($$"""{"verb":"get_status","client":"{{name}}"}""").Client!.Length);
    }

    [Fact]
    public void Mcp_ReadReply()
    {
        Assert.Equal("{\"a\":1}", Bridge.ReadReply(Encoding.UTF8.GetBytes("{\"ok\":true,\"result\":{\"a\":1}}\n")));

        var refused = Assert.Throws<ModelContextProtocol.McpException>(() => Bridge.ReadReply(Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"AI control is off\"}\n")));
        Assert.Equal("AI control is off", refused.Message);

        // Tray app exited mid-request, or sent something unexpected: a clear tool error, not a crash
        Assert.Contains("without answering", Assert.Throws<ModelContextProtocol.McpException>(() => Bridge.ReadReply([])).Message);
        Assert.Contains("can't read", Assert.Throws<ModelContextProtocol.McpException>(() => Bridge.ReadReply(Encoding.UTF8.GetBytes("{\"ok\":tr"))).Message);
        Assert.Contains("can't read", Assert.Throws<ModelContextProtocol.McpException>(() => Bridge.ReadReply(Encoding.UTF8.GetBytes("{\"result\":1}"))).Message);
    }
}
