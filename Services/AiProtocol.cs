using System.IO;
using System.Text;
using System.Text.Json;
using StarcraftCommand.Hardware;
using StarcraftCommand.Models;

namespace StarcraftCommand.Services;

internal enum AiVerb { GetTelemetry, ListProfiles, GetStatus, ApplyProfile, SetFanOverride, ClearFanOverride }

internal sealed record AiRequest(AiVerb Verb, Guid? ProfileId = null, FanMode? Mode = null, int? Rpm = null, string? Client = null)
{
    public bool IsWrite => Verb >= AiVerb.ApplyProfile;
}

/// <summary>
/// Wire format of the local AI bridge: one UTF-8 JSON object per line, one request per connection, e.g.
/// <c>{"verb":"apply_profile","profileId":"…"}</c>. The pipe client is less trusted than this elevated process,
/// so everything is checked here: size cap, strict UTF-8, fixed verbs, no unknown fields, ranges.
/// </summary>
internal static class AiProtocol
{
    public const string PipeName = "StarcraftCommand.Ai";
    public const int MaxRequestBytes = 1024;
    public const int MaxClientLength = 40;

    private static readonly Dictionary<string, (AiVerb Verb, string[] Fields)> Verbs = new()
    {
        ["get_telemetry"] = (AiVerb.GetTelemetry, []),
        ["list_profiles"] = (AiVerb.ListProfiles, []),
        ["get_status"] = (AiVerb.GetStatus, []),
        ["apply_profile"] = (AiVerb.ApplyProfile, ["profileId"]),
        ["set_fan_override"] = (AiVerb.SetFanOverride, ["mode", "rpm"]),
        ["clear_fan_override"] = (AiVerb.ClearFanOverride, []),
    };

    // Curve mode is left out: it would let the client pick arbitrary curve ids
    private static readonly Dictionary<string, FanMode> FanModes = new()
    {
        ["auto"] = FanMode.Auto,
        ["max"] = FanMode.Max,
        ["fixed"] = FanMode.Fixed,
    };

    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    /// <summary>Reads one newline-terminated request. Null if it is over the cap or the stream ends first.</summary>
    public static async Task<string?> ReadRequestAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[MaxRequestBytes];
        var one = new byte[1];
        for (var n = 0; n < MaxRequestBytes; n++)
        {
            if (await stream.ReadAsync(one, ct) == 0) return null;
            if (one[0] == (byte)'\n')
            {
                try { return StrictUtf8.GetString(buffer, 0, n); }
                catch (DecoderFallbackException) { return null; }
            }
            buffer[n] = one[0];
        }
        return null;
    }

    /// <summary>Parses and validates a request; throws <see cref="FormatException"/> with a client-safe message.</summary>
    public static AiRequest Parse(string line)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 2 }); }
        catch (JsonException) { throw new FormatException("Request is not valid JSON"); }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new FormatException("Request must be a JSON object");
            if (!root.TryGetProperty("verb", out var verbEl) || verbEl.ValueKind != JsonValueKind.String ||
                !Verbs.TryGetValue(verbEl.GetString()!, out var spec))
                throw new FormatException($"Unknown verb. Allowed: {string.Join(", ", Verbs.Keys)}");

            var seen = new HashSet<string>();
            foreach (var p in root.EnumerateObject())
            {
                if (!seen.Add(p.Name)) throw new FormatException($"Duplicate field '{p.Name}'");
                if (p.Name is not ("verb" or "client") && !spec.Fields.Contains(p.Name)) throw new FormatException($"Unexpected field '{p.Name}'");
            }

            string? client = null;
            if (root.TryGetProperty("client", out var clientEl))
            {
                // Shown in a notification, so only a short plain name: no control or look-alike characters
                client = clientEl.ValueKind == JsonValueKind.String ? clientEl.GetString() : null;
                if (client is null || client.Length is 0 or > MaxClientLength ||
                    !client.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '.' or '-' or '_' or '(' or ')'))
                    throw new FormatException($"client must be a plain name of at most {MaxClientLength} characters");
            }

            switch (spec.Verb)
            {
                case AiVerb.ApplyProfile:
                    if (!root.TryGetProperty("profileId", out var idEl) || idEl.ValueKind != JsonValueKind.String ||
                        !Guid.TryParse(idEl.GetString(), out var id))
                        throw new FormatException("profileId must be a profile id from list_profiles");
                    return new AiRequest(spec.Verb, ProfileId: id, Client: client);

                case AiVerb.SetFanOverride:
                    if (!root.TryGetProperty("mode", out var modeEl) || modeEl.ValueKind != JsonValueKind.String ||
                        !FanModes.TryGetValue(modeEl.GetString()!, out var mode))
                        throw new FormatException("mode must be auto, max or fixed");
                    int? rpm = null;
                    if (root.TryGetProperty("rpm", out var rpmEl))
                    {
                        if (mode != FanMode.Fixed) throw new FormatException("rpm is only used with mode fixed");
                        if (rpmEl.ValueKind != JsonValueKind.Number || !rpmEl.TryGetInt32(out var r) || r < EcMap.MinRpm || r > EcMap.MaxRpm)
                            throw new FormatException($"rpm must be a whole number from {EcMap.MinRpm} to {EcMap.MaxRpm}");
                        rpm = r;
                    }
                    if (mode == FanMode.Fixed && rpm is null) throw new FormatException("mode fixed needs rpm");
                    return new AiRequest(spec.Verb, Mode: mode, Rpm: rpm, Client: client);

                default:
                    return new AiRequest(spec.Verb, Client: client);
            }
        }
    }

    public static string Ok(object? result) => JsonSerializer.Serialize(new { ok = true, result });
    public static string Error(string message) => JsonSerializer.Serialize(new { ok = false, error = message });
}
