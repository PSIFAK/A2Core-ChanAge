namespace Aion.Protocol.Native;

/// <summary>The client wire generation a native connection negotiated with its greeting.</summary>
public enum WireVersion
{
    V209 = 0,
    V212 = 1,
    V213 = 2,
}

/// <summary>
/// Per-connection wire version. The native listener sets it from the greeting before the first
/// encrypted frame; everything else reads it from the same async flow.
/// </summary>
public static class WireContext
{
    static readonly AsyncLocal<WireVersion> CurrentVersion = new();

    public static WireVersion Current
    {
        get => CurrentVersion.Value;
        set => CurrentVersion.Value = value;
    }

    public static bool IsModern => Current != WireVersion.V209;

    static readonly AsyncLocal<bool> CurrentSteam27137957 = new();

    /// <summary>
    /// Steam build 27137957 (2026-12-04): the 2.0.13 gameplay wire (<see cref="WireVersion.V213"/>) with a
    /// reshuffled login set — Handshake 0x4628/0xB2D2, NPLogin 0xBC27, SelectCharacter 0x2420/0x90CA and
    /// LoadComplete 0x9A1E/0x36C8, each in a new field order (client DevPacketData_GameServer_* reflection).
    /// </summary>
    public static bool Steam27137957
    {
        get => CurrentSteam27137957.Value;
        set => CurrentSteam27137957.Value = value;
    }

    public static string Name(WireVersion version) => version switch
    {
        WireVersion.V212 => "2.0.12",
        WireVersion.V213 => "2.0.13",
        _ => "2.0.9",
    };
}
