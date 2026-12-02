using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization;
using LumaPaper.Core.Engines;
using LumaPaper.Core.Interfaces;
using LumaPaper.Core.Models;

namespace LumaPaper.Core.Ipc;

public enum UiIntentKind { Show, Toggle, Calibrate, Inspect, Quit }
public sealed record UiIntent(UiIntentKind Kind, string? DisplayId = null);

internal enum PacketKind { Request, Response, Update, Intent, IntentAck, Cancel }
internal enum Operation
{
    Hello, Refresh, Brightness, Adjust, Reset, Mode, Paper, SavePaper, DeletePaper, SaveConfig,
    Language, Schedule, Evaluate, Select, Exit, Detach, DisplayMode, WhitePoint
}

internal sealed record SessionRequest(Operation Operation, string? DisplayId = null, int Number = 0,
    bool Flag = false, string? Text = null, AdaptationMode Mode = default, AppConfig? Config = null,
    PaperWhiteProfile? Paper = null, TimeOnly Sunrise = default, TimeOnly Sunset = default);
internal sealed record ScreenRuntime(string Id, CoordinatorState State, int? Kelvin, bool LastApplyFailed, GammaSample[]? Gamma);
internal sealed record SessionSnapshot(long Revision, AppConfig Config, CoordinatorState State, DisplayIdentity[] Displays,
    DisplayProfile[] Profiles, PaperWhiteProfile[] Papers, ScreenRuntime[] Screens);
internal sealed record HostInfo(string? SelectedDisplayId, bool HotkeysAvailable, Guid TrayIconGuid, long TrayOwnerHwnd, uint TrayIconId,
    HotkeyBinding[]? HotkeyBindings = null);
internal sealed record Packet(PacketKind Kind, long Id = 0, SessionRequest? Request = null, UiIntent? Intent = null,
    SessionSnapshot? Snapshot = null, HostInfo? Host = null, bool Result = false, bool Cancelled = false, string? Error = null);

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(Packet))]
internal sealed partial class SessionJson : JsonSerializerContext;

internal sealed class SessionWire(PipeStream pipe) : IDisposable
{
    private const int Limit = 2 * 1024 * 1024;
    private readonly SemaphoreSlim _writer = new(1, 1);

    public async Task<Packet> ReadAsync(CancellationToken token)
    {
        var header = new byte[4];
        await pipe.ReadExactlyAsync(header, token).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > Limit) throw new InvalidDataException("Invalid session message length.");
        var bytes = new byte[length];
        await pipe.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize(bytes, SessionJson.Default.Packet) ?? throw new InvalidDataException("Missing session message.");
    }

    public async Task WriteAsync(Packet packet, CancellationToken token = default)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(packet, SessionJson.Default.Packet);
        if (payload.Length > Limit) throw new InvalidDataException("Session message is too large.");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await _writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // A caller can cancel before the frame. Once the first byte is written the entire frame must follow.
            await pipe.WriteAsync(header).ConfigureAwait(false);
            await pipe.WriteAsync(payload).ConfigureAwait(false);
            await pipe.FlushAsync().ConfigureAwait(false);
        }
        catch { pipe.Dispose(); throw; }
        finally { _writer.Release(); }
    }

    public void Dispose() => pipe.Dispose();
}
