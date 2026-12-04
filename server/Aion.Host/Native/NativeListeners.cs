using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Aion.Application.Authentication;
using Aion.Application.Chat;
using Aion.Host.Diagnostics;
using Aion.Application.Characters;
using Aion.Application.Gameplay;
using Aion.Core.Accounts;
using Aion.Protocol.Native;
using Aion.Host;
using Aion.Host.Debug;
using Aion.Host.Platform;
using Aion.Core;
using Aion.World;

namespace Aion.Host.Native;

/// <summary>Configuration of the native client ports (all off unless a port is set).</summary>
public sealed record NativeOptions
{
    /// <summary>Login port the client's policy LoginServerIP names (the dev chain uses 3700).</summary>
    public int? LoginPort { get; init; }
    /// <summary>Game port the login redirect (0x390f) names (13328).</summary>
    public int? GamePort { get; init; }
    /// <summary>
    /// "accounts": tickets are checked and characters stored (needs the account databases).
    /// "development": any client is accepted with a local account; characters are not saved.
    /// </summary>
    public string Logins { get; init; } = "accounts";
    public int WorldId { get; init; } = DevelopmentDefaults.WorldId;
    /// <summary>
    /// Multi-world is on (Aion:Worlds:Enabled, or this host runs in world role): the login port lists the registry's
    /// worlds and game sessions use WorldId as their wire server id. Off (default): one world, as before.
    /// </summary>
    public bool MultiWorld { get; init; }
    /// <summary>Development only: seed the '$' placeholder so the client skips character creation.</summary>
    public bool IntroCharacter { get; init; }
    public int CharacterLevel { get; init; } = 1;
    /// <summary>Development logins only: the map characters enter at its start point (tools/load_test.py --map).</summary>
    public int? DevelopmentStartMap { get; init; }
    /// <summary>Development logins only: spawn the training dummy (key 1000) for tools/load_test.py --combat.</summary>
    public bool TrainingDummy { get; init; }
    /// <summary>Refuse dungeon entries without their entry ticket (ContentsTicket.dat counts; default off: counted only).</summary>
    public bool EnforceContentTickets { get; init; }
    /// <summary>Clamp Daeva Pass EXP gains to the group's weekly limit (Aion:BattlePass:EnforceWeeklyCap; default off).</summary>
    public bool EnforceBattlePassWeeklyCap { get; init; }
    /// <summary>Answer the live Black Cloud Merchants (0x5691-0x5699) and Arcana (0x564f-0x5658) requests (default on, as official;
    /// false turns both off).</summary>
    public bool ExperimentalRandomShopArcana { get; init; } = true;
    /// <summary>Development logins only: character names allowed to use the /gm chat commands.</summary>
    public string[] DevelopmentGmNames { get; init; } = [];
    /// <summary>When true (default), Login_RS _is_admin is set for staff lobby accounts and 0x362e is handled.</summary>
    public bool ClientGmPanel { get; init; } = true;
    /// <summary>Ground grids (tools/TerrainProbe: &lt;dir&gt;/&lt;map id&gt;/terrain.bin); unset: research/local/terrain above the host, if any.</summary>
    public string? TerrainDirectory { get; init; }
    /// <summary>Navigation meshes (tools/NavProbe: &lt;dir&gt;/&lt;map id&gt;/nav.bin); unset: research/local/navmesh above the host, if any.</summary>
    public string? NavMeshDirectory { get; init; }
    /// <summary>Maps whose terrain and navmesh load in the background at startup (world maps take seconds).</summary>
    public int[] PreloadMaps { get; init; } = [1000];
    /// <summary>Research: write each game connection's client message trace here (ClientTrace); unset: off.</summary>
    public string? TraceDirectory { get; init; }
    public int MaxConnections { get; init; } = 16;
    /// <summary>Per-player outbound queue limit in packets (a game connection past it sheds movement, then closes); 0 or less: the default.</summary>
    public int MaxOutboxPackets { get; init; } = WorldPlayer.DefaultMaxOutboxPackets;
    /// <summary>Per-player outbound queue limit in bytes; 0 or less: the default.</summary>
    public long MaxOutboxBytes { get; init; } = WorldPlayer.DefaultMaxOutboxBytes;
    /// <summary>
    /// A connection without client data for this long is closed. Dead peers are found by TCP keepalive (ServeAsync) well
    /// before it; the limit only drops a live client that stays silent, as one may on the character screen (live
    /// 2026-10-19: a player waiting on the pre-login screens for 47 minutes), so it is generous.
    /// </summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromHours(1);
    /// <summary>Bind and advertised addresses (Aion:Network, set by the host at startup).</summary>
    public NetworkOptions Network { get; init; } = new();
    /// <summary>Resolved at host startup from <c>Aion:World</c> and <c>Aion:Debug:Enabled</c>.</summary>
    public bool MapEventAskNpcProximityFallback { get; init; }
    /// <summary>Server client protocol (handshake, framing, login layouts).</summary>
    public ClientProtocolSettings ClientProtocol { get; init; } = ClientProtocolSettings.Default;

    public bool Development => string.Equals(Logins, "development", StringComparison.OrdinalIgnoreCase);

    /// <summary>Env <c>AION_CLIENT_GM_PANEL</c> overrides <paramref name="fromConfig"/> when set.</summary>
    public static bool ResolveClientGmPanel(bool? fromConfig = null)
    {
        var raw = Environment.GetEnvironmentVariable("AION_CLIENT_GM_PANEL");
        if (!string.IsNullOrWhiteSpace(raw))
            return raw.Trim() is not ("0" or "false" or "False" or "off" or "no");
        return fromConfig ?? true;
    }
}

/// <summary>
/// Shared TCP listener for the native ports (Aion:Network bind address; a loopback host accepts
/// loopback peers only): reads the
/// plaintext greeting (RSA public key), answers with the RC4 session key, then runs one session
/// per connection. No key material, credentials or packet bodies are logged.
/// </summary>
public abstract class NativeListener(int port, ushort greetingTag, NativeOptions options, ILogger logger) : BackgroundService
{
    protected NativeOptions Options { get; } = options;
    protected ILogger Logger { get; } = logger;
    readonly SemaphoreSlim slots = new(options.MaxConnections, options.MaxConnections);

    protected abstract string Name { get; }
    protected abstract byte[] HandshakeReply(RsaPublicKey key, byte[] sessionKey);
    /// <summary>2.0.12+ uses a different game greeting and reply; the login port keeps the legacy one.</summary>
    protected virtual bool IsModernGreeting(byte[] body) => false;
    protected abstract Task RunAsync(NetworkStream stream, Rc4 cipher, FrameBuffer buffer, IPAddress? clientAddress, CancellationToken ct, bool clearOpcodeFraming);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var listener = new TcpListener(Options.Network.Bind, port);
        listener.Start();
        Logger.LogInformation("{Name} listening on {Address}:{Port}", Name, Options.Network.Bind, port);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(stoppingToken);
                if (client.Client.RemoteEndPoint is not IPEndPoint { Address: var address } || (Options.Network.LoopbackOnly && !IPAddress.IsLoopback(address))
                    || !await slots.WaitAsync(0, stoppingToken))
                {
                    client.Dispose();
                    continue;
                }
                _ = Task.Run(async () =>
                {
                    try { await ServeAsync(client, stoppingToken); }
                    finally { slots.Release(); client.Dispose(); }
                }, stoppingToken);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            listener.Stop();
        }
    }

    protected Task RunWithFraming(NetworkStream stream, Rc4 cipher, FrameBuffer buffer, IPAddress? clientAddress, CancellationToken ct, bool clearOpcodeFraming) =>
        RunAsync(stream, cipher, buffer, clientAddress, ct, clearOpcodeFraming);

    async Task ServeAsync(TcpClient client, CancellationToken stoppingToken)
    {
        client.NoDelay = true;
        KeepAlive(client);
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var stream = client.GetStream();
        var clientAddress = client.Client.RemoteEndPoint is IPEndPoint ep ? ep.Address : null;
        FlowLog.Attach($"{Name.Replace(' ', '-').ToLowerInvariant()}-{DateTimeOffset.Now:yyyyMMdd-HHmmss}-{RandomNumberGenerator.GetInt32(0x10000):x4}");
        FlowLog.Event("connected", clientAddress?.ToString());
        var buffer = new FrameBuffer();
        try
        {
            // The greeting is plaintext: one complete frame within five seconds.
            using var greetingWindow = CancellationTokenSource.CreateLinkedTokenSource(connection.Token);
            greetingWindow.CancelAfter(TimeSpan.FromSeconds(5));
            var chunk = new byte[8192];
            List<byte[]> frames;
            do
            {
                var read = await stream.ReadAsync(chunk, greetingWindow.Token);
                if (read == 0) return;
                buffer.Append(chunk.AsSpan(0, read));
                if (buffer.Length > 65536) throw new ProtocolException("Greeting too large");
                frames = buffer.Drain();
            } while (frames.Count == 0);
            // A pinned Aion:ClientProtocol enforces its game greeting; auto follows the client.
            var greetingTagRead = frames[0].Length >= 2 ? frames[0][0] | frames[0][1] << 8 : 0;
            if (greetingTagRead is NativeHandshake.GameGreeting or NativeHandshake.WorldGreeting or NativeHandshake.WorldGreetingV13
                or NativeHandshake.WorldGreeting27137957)
            {
                var pinned = NativeProtocolGate.RequiredGameGreeting(Options.ClientProtocol.Kind);
                // Steam build 27137957 speaks the 2.0.13 gameplay wire, so a 2.0.13 pin accepts its greeting too.
                var pinnedAlias = pinned == NativeHandshake.WorldGreetingV13 && greetingTagRead == NativeHandshake.WorldGreeting27137957;
                if (pinned is { } expected && greetingTagRead != expected && !pinnedAlias)
                {
                    Logger.LogWarning("{Name} greeting 0x{Greeting:x4} rejected: Aion:ClientProtocol={Kind} requires 0x{Expected:x4}",
                        Name, greetingTagRead, Options.ClientProtocol.Kind, expected);
                    throw new ProtocolException($"Greeting 0x{greetingTagRead:x4} rejected by Aion:ClientProtocol");
                }
            }
            var modern = IsModernGreeting(frames[0]);
            var v13 = false;
            var steam27137957 = false;
            var key = modern
                ? NativeHandshake.ReadWorldGreeting(frames[0], out v13, out steam27137957)
                : NativeHandshake.ReadGreeting(frames[0], greetingTag);
            var sessionKey = RandomNumberGenerator.GetBytes(32);
            byte[] reply;
            var clearOpcodeFraming = modern;
            if (modern)
            {
                var replyOpcode = v13 ? NativeHandshake.WorldReplyOpcodeV13 : NativeHandshake.WorldReplyOpcode;
                reply = steam27137957
                    ? NativeHandshake.WorldReply27137957(key, sessionKey)
                    : NativeHandshake.WorldReply(key, sessionKey, v13: v13, replyOpcode: replyOpcode);
                WireContext.Current = v13 ? WireVersion.V213 : WireVersion.V212;
                WireContext.Steam27137957 = steam27137957;
                if (steam27137957) FlowLog.Event("client_build", "steam 27137957 (2.0.13 wire, new login opcodes)");
            }
            else
            {
                reply = HandshakeReply(key, sessionKey);
                WireContext.Current = WireVersion.V209;
                WireContext.Steam27137957 = false;
            }
            await stream.WriteAsync(reply, connection.Token);
            var cipher = new Rc4(sessionKey);
            CryptographicOperations.ZeroMemory(sessionKey);
            // The client waits for the reply before its first encrypted body; like the Python
            // server, anything framed alongside the greeting is ignored.
            await RunWithFraming(stream, cipher, buffer, clientAddress, connection.Token, clearOpcodeFraming);
        }
        catch (Exception error) when (error is ProtocolException or IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            FlowLog.Error("connection_ended", error);
            Logger.LogInformation("{Name} connection ended: {Reason}", Name, error.GetType().Name);
        }
        catch (Exception error)
        {
            // Anything else ended the connection without a trace before (live 2026-10-16).
            FlowLog.Error("connection_ended", error);
            Logger.LogWarning(error, "{Name} connection ended by an unexpected error", Name);
        }
    }

    /// <summary>TCP keepalive: a peer that vanished (crash, link down) is detected within about two minutes instead of at the idle limit.</summary>
    internal static void KeepAlive(TcpClient client)
    {
        try
        {
            var socket = client.Client;
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 60);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 10);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 5);
        }
        catch (SocketException) { }   // an OS without the per-socket settings keeps the defaults
    }

    /// <summary>
    /// Frames the bodies (the 0xffff envelope is framed too) and writes them in one go: with NoDelay a write per
    /// frame was a TCP segment and a system call per message (a crowd's movement relays are thousands a second).
    /// </summary>
    protected static Task SendAsync(NetworkStream stream, IEnumerable<byte[]> bodies, CancellationToken ct) =>
        SendFramesAsync(stream, bodies, WireContext.IsModern ? ProtocolTranslation.ToClient : null, ct);

    /// <summary>
    /// Translates each body once (when <paramref name="translate"/> is set), then frames the translated bodies with their own
    /// lengths and writes them in one go. A translation may change a body's length, so the buffer is sized from the translated bodies.
    /// </summary>
    internal static async Task SendFramesAsync(Stream stream, IEnumerable<byte[]> bodies, Func<byte[], byte[]>? translate, CancellationToken ct)
    {
        var list = bodies as IReadOnlyList<byte[]> ?? bodies.ToList();
        if (list.Count == 0) return;
        if (list.Count == 1)
        {
            var single = Translate(list[0], translate);
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(FramedLength(single));
            try
            {
                var at = WriteFrame(buffer, 0, single);
                await stream.WriteAsync(buffer.AsMemory(0, at), ct);
            }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
            return;
        }
        var translated = System.Buffers.ArrayPool<byte[]>.Shared.Rent(list.Count);
        try
        {
            var size = 0;
            for (var i = 0; i < list.Count; i++)
            {
                translated[i] = Translate(list[i], translate);
                size += FramedLength(translated[i]);
            }
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(size);
            try
            {
                var at = 0;
                for (var i = 0; i < list.Count; i++) at = WriteFrame(buffer, at, translated[i]);
                await stream.WriteAsync(buffer.AsMemory(0, at), ct);
            }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
        }
        finally
        {
            Array.Clear(translated, 0, list.Count);
            System.Buffers.ArrayPool<byte[]>.Shared.Return(translated);
        }
    }

    static byte[] Translate(byte[] body, Func<byte[], byte[]>? translate)
    {
        if (body.Length == 0) throw new ArgumentException("Body must be non-empty", "bodies");
        var output = translate is null ? body : translate(body);
        if (output.Length == 0) throw new ArgumentException("Translated body must be non-empty", "bodies");
        return output;
    }

    static int FramedLength(byte[] body) => NativeVarint.EncodedLength((uint)(body.Length + 4)) + body.Length;

    static int WriteFrame(byte[] buffer, int at, byte[] body)
    {
        if (body.Length >= 2) FlowLog.Packet("S2C", (ushort)(body[0] | body[1] << 8), body.Length);
        at += NativeVarint.Write(buffer.AsSpan(at), (uint)(body.Length + 4));
        body.CopyTo(buffer, at);
        return at + body.Length;
    }
}

/// <summary>A pinned Aion:ClientProtocol requires its game greeting; auto accepts any.</summary>
internal static class NativeProtocolGate
{
    internal static ushort? RequiredGameGreeting(ClientProtocolKind kind) => kind switch
    {
        ClientProtocolKind.V209 => NativeHandshake.GameGreeting,
        ClientProtocolKind.V2012 => NativeHandshake.WorldGreeting,
        ClientProtocolKind.V2013 => NativeHandshake.WorldGreetingV13,
        _ => null,
    };
}

/// <summary>The login port (port of tools/login_server.py), answering in plaintext after the handshake.</summary>
public sealed class NativeLoginListener(NativeOptions options, IServiceProvider services, HeadlessClientAuth headless, ILogger<NativeLoginListener> logger)
    : NativeListener(options.LoginPort ?? 0, NativeHandshake.LoginGreeting, options, logger)
{
    protected override string Name => "Native login";
    protected override byte[] HandshakeReply(RsaPublicKey key, byte[] sessionKey) => NativeHandshake.LoginReply(key, sessionKey);

    protected override async Task RunAsync(NetworkStream stream, Rc4 cipher, FrameBuffer buffer, IPAddress? clientAddress, CancellationToken ct, bool clearOpcodeFraming)
    {
        _ = clearOpcodeFraming;
        // Multi-world: the registered worlds that are up now (null without a registry: the single world on GamePort).
        var worldList = services.GetService<Aion.Host.Worlds.LoginWorldList>();
        var directory = worldList is not null && Options.MultiWorld ? await worldList.DirectoryAsync(ct) : null;
        // Single world: the built-in rows, named as the dashboard's primary world.
        var singleRows = worldList is not null && !Options.MultiWorld ? await worldList.SingleWorldRowsAsync(ct) : null;
        var handoff = services.GetService<IClientHandoff>();
        var session = new LoginSession(new LoginSessionOptions
        {
            Directory = directory,
            Worlds = singleRows ?? LoginPackets.DefaultWorlds,
            Route = handoff is null || directory is null ? null : (wire, grant, world, race, token) =>
                long.TryParse(wire, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var wireId)
                    ? handoff.RouteLoginAsync(grant.ToString("D"), wireId, world, race, token) : Task.FromResult(false),
            RedirectHost = Options.Network.PublicAddress,
            RedirectPort = Options.GamePort ?? 13328,
            Characters = Options.Development && Options.IntroCharacter
                ? [LoginPackets.PreGeneratedIntro(LoginPackets.DefaultWorlds[0].Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())] : [],
            WorldPicked = services.GetService<WorldChoices>() is { } choices ? choices.Pick : null,
            LastPickedRace = services.GetService<WorldChoices>() is { } picks ? picks.Race : null,
            NpLoginObserved = (fields, authnIndex) =>
            {
                foreach (var (index, name, shape) in fields)
                    Logger.LogInformation("NPLogin field {Index} ({Name}) {Shape}", index, name, shape);
                Logger.LogInformation("NPLogin selected authn_token field index {AuthnIndex}", authnIndex);
            },
        }, Options.Development ? null : (identity, token) => AuthenticateAsync(identity, clientAddress, token));
        var chunk = new byte[8192];
        var diagnostics = services.GetService<HostDiagnostics>();
        diagnostics?.LoginConnected();
        try
        {
            while (true)
            {
                foreach (var body in buffer.Drain())
                {
                    var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    var plain = cipher.Crypt(body);
                    NativePlaytestDebug.LogLoginPacket(outbound: false, plain, nowMs);
                    var step = await session.HandleAsync(plain, nowMs, ct);
                    foreach (var reply in step.Replies) NativePlaytestDebug.LogLoginPacket(outbound: true, reply, nowMs);
                    await SendAsync(stream, step.Replies, ct);
                    if (step.Close is { } reason)
                    {
                        Logger.LogInformation("Native login closed: {Reason}", reason);
                        if (step.WarningDetail is { } detail) Logger.LogWarning("Native login rejected: {Detail}", detail);
                        else if (reason is "unknown_world" or "route_failed") Logger.LogWarning("Native login could not route a world pick: {Reason}", reason);
                        return;
                    }
                }
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                idle.CancelAfter(Options.IdleTimeout);
                var read = await stream.ReadAsync(chunk, idle.Token);
                if (read == 0) return;
                buffer.Append(chunk.AsSpan(0, read));
            }
        }
        finally { diagnostics?.LoginDisconnected(); }
    }

    /// <summary>The ticket check with its outcome counted for the diagnostics API (the check itself is unchanged).</summary>
    async Task<LoginGrant?> AuthenticateAsync(ClientIdentity identity, IPAddress? clientAddress, CancellationToken ct)
    {
        if (headless.TryLoginGrant(identity, clientAddress, out var synthetic) && synthetic is not null)
        {
            services.GetService<HostDiagnostics>()?.Login(HostDiagnostics.NativeLogin, HostDiagnostics.Outcome.Succeeded);
            return synthetic;
        }
        var (grant, outcome) = await CheckTicketAsync(identity, clientAddress, ct);
        services.GetService<HostDiagnostics>()?.Login(HostDiagnostics.NativeLogin, outcome);
        return grant;
    }

    async Task<(LoginGrant?, HostDiagnostics.Outcome)> CheckTicketAsync(ClientIdentity identity, IPAddress? clientAddress, CancellationToken ct)
    {
        var handoff = services.GetService<IClientHandoff>();
        var characters = services.GetService<CharacterService>();
        if (handoff is null || characters is null)
        {
            Logger.LogWarning("Native login rejected: handoff or character service not configured");
            return (null, HostDiagnostics.Outcome.Failed);
        }
        Logger.LogInformation("Native login ticket resolve client address {ClientAddress}", clientAddress?.ToString() ?? "(null)");
        var launch = services.GetService<LaunchPairing>()?.Resolve(clientAddress);
        var ticket = await handoff.ResolveLoginTicketAsync(identity.AuthnToken, Options.WorldId, launch, clientAddress, Options.Development, ct);
        if (ticket is null || !ClientIdentity.IsGameTicket(ticket))
        {
            Logger.LogWarning("Native login rejected: could not resolve game ticket from wire credential ({Shape})", ClientIdentity.DescribeCredentialShape(identity.AuthnToken));
            return (null, HostDiagnostics.Outcome.Failed);
        }
        var grant = await handoff.BeginLoginAsync(ticket, Options.WorldId, ct);
        if (grant is null)
        {
            Logger.LogWarning("Native login rejected: game ticket not found, expired, or not valid for world {WorldId} (resolved {Shape})", Options.WorldId, ClientIdentity.DescribeCredentialShape(ticket));
            return (null, HostDiagnostics.Outcome.Failed);
        }
        if (!Guid.TryParse(grant.Grant, out var grantId))
        {
            Logger.LogWarning("Native login rejected: handoff grant id was malformed");
            return (null, HostDiagnostics.Outcome.Failed);
        }
        // Banned accounts, and everyone but staff during maintenance, are turned away (the client shows a failed login).
        if (services.GetService<Aion.Host.Authentication.ServerControl>() is { } control && await control.LoginBlockedAsync(grant.AccountId, ct) is { } blocked)
        {
            Logger.LogWarning("Native login refused: {Reason}", blocked);
            return (null, HostDiagnostics.Outcome.Refused);
        }
        // The login port's character list (0x390b) shows a per-server character count: each character on its own world
        // (the login session leaves out worlds that are not listed now).
        // Single world (multi-world off): only this world's characters, as before.
        var owned = (await characters.ListAsync(new VerifiedAccount(grant.AccountId), ct)).Where(c => Options.MultiWorld || c.WorldId == grant.WorldId)
            .Select(c => (c.Name, c.Level, c.Race, (ulong)Math.Max(0, c.LastPlayedUnixMs), c.WorldId)).ToList();
        return (new LoginGrant(grant.WireAccountId.ToString(System.Globalization.CultureInfo.InvariantCulture), grantId, owned), HostDiagnostics.Outcome.Succeeded);
    }
}

/// <summary>
/// The game port (port of tools/game_server.py): world entry, characters, casts, combat and
/// NPCs. Between client bodies it runs the session's timers every 50 ms and, like the Python
/// server, sends the 0x3600 clock whenever no client data arrived in that window.
/// </summary>
public sealed class NativeGameListener(NativeOptions options, IServiceProvider services, HeadlessClientAuth headless, WorldPresence presence, ILogger<NativeGameListener> logger)
    : NativeListener(options.GamePort ?? 0, NativeHandshake.GameGreeting, options, logger)
{
    static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(50);
    /// <summary>Client frames handled per tick; extra ones wait for the next tick (ClientFrameBacklog) instead of starving the loop.</summary>
    const int MaxClientFramesPerTick = 64;
    protected override string Name => "Native game";
    protected override byte[] HandshakeReply(RsaPublicKey key, byte[] sessionKey) => NativeHandshake.GameReply(key, sessionKey);
    protected override bool IsModernGreeting(byte[] body) => NativeHandshake.IsWorldGreeting(body);

    protected override async Task RunAsync(NetworkStream stream, Rc4 cipher, FrameBuffer buffer, IPAddress? clientAddress, CancellationToken ct, bool clearOpcodeFraming)
    {
        var intro = Options.Development && Options.IntroCharacter
            ? LoginPackets.PreGeneratedIntro(LoginPackets.DefaultWorlds[0].Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) : null;
        // Map event notes (unsupported directives, objectives finished by timeout) go to the host log.
        GameSession.MapEventLog ??= text => Logger.LogInformation("Map event: {Text}", text);
        var gameData = services.GetRequiredService<GameData>();
        string? present = null;
        GameSession session = null!;
        void SyncWorldPresence()
        {
            var name = session.CharacterName;
            if (name == present) return;
            if (present is not null) presence.Leave(present, session);
            present = name;
            if (present is not null) presence.Enter(present, session, session.Store?.AccountId);
        }
        session = new GameSession(gameData, new GameSessionOptions
        {
            CharacterLevel = Options.CharacterLevel, IntroCharacter = intro, WorldId = Options.WorldId,
            WireServerId = Options.MultiWorld ? Options.WorldId : null, LevelCap = gameData.MaxLevel,
            StaffRole = services.GetService<GmPolicy>()?.StaffRole,
            Builder = services.GetService<BuilderCommands>(),
            GmChat = services.GetService<IChatCommandHandler>() as GmCommands,
            Terrain = services.GetService<TerrainStore>(), Nav = services.GetService<NavMeshStore>(),
            World = services.GetService<SharedWorld>(), DevelopmentMap = Options.Development ? Options.DevelopmentStartMap : null,
            TrainingDummy = Options.Development && Options.TrainingDummy,
            EnforceContentTickets = Options.EnforceContentTickets,
            EnforceBattlePassWeeklyCap = Options.EnforceBattlePassWeeklyCap,
            ExperimentalRandomShopArcana = Options.ExperimentalRandomShopArcana,
            WorldRace = services.GetService<WorldChoices>() is { } choices ? choices.Race : null,
            AutoResurrectMsOverride = Options.Development ? GameSession.ReviveDelayMs : null,
            MapEventAskNpcProximityFallback = Options.MapEventAskNpcProximityFallback,
            Rates = services.GetService<ServerRates>() ?? ServerRates.Official,
            MaxOutboxPackets = Options.MaxOutboxPackets, MaxOutboxBytes = Options.MaxOutboxBytes,
            ClientGmPanel = Options.ClientGmPanel,
            SyncWorldPresence = SyncWorldPresence,
        }, new Random());
        session.ConnectionLog = text => Logger.LogInformation("Native game {Message}", text);
        // With a shared world, sessions take turns (WorldTurn): world work alone, map work in parallel per map;
        // storage calls run outside the turn (TurnStore).
        var world = services.GetService<SharedWorld>();
        var turn = world is null ? null : new WorldTurn(world);
        // Map work when the session is in a shared map and nothing world-wide is due; otherwise world work.
        async Task<List<byte[]>> InTurnAsync(Func<Task<List<byte[]>>> work, Func<bool> mapWork)
        {
            if (turn is null) return await work();
            if (session.SharedMap is { } map)
            {
                await turn.EnterMapAsync(map, ct);
                var handled = false;
                List<byte[]> done = [];
                try
                {
                    if (session.SharedMap == map && mapWork())
                    {
                        handled = true;
                        done = await work();
                    }
                }
                finally { turn.Exit(); }
                if (handled) return done;
            }
            await turn.EnterWorldAsync(ct);
            try { return await work(); }
            finally { turn.Exit(); }
        }
        var authenticated = Options.Development;
        var chunk = new byte[8192];
        var backlog = new ClientFrameBacklog(cipher, detectClearOpcodes: clearOpcodeFraming);
        using var tickTimer = new PeriodicTimer(TickInterval);
        Task<int>? pending = null;
        Task? wake = null;
        Task<bool>? tick = null;
        var lastData = DateTimeOffset.UtcNow;
        var unanswered = new HashSet<int>();
        var diagnostics = services.GetService<HostDiagnostics>();
        var trace = Options.TraceDirectory is { Length: > 0 } traceDir ? new ClientTrace(traceDir) : null;
        var traceWrittenAt = Environment.TickCount64;
        // The server frame clock 0x3600 (i64 ms): OBSERVED every 50 ms for the whole official session (26,964 in 1,348 s, map loads
        // included). It went out here only while the connection was idle, which a client pinging every 50 ms never is; live
        // 2026-10-20 the client's own dash movement never ended without it.
        long clockAt = 0;
        presence.Connected();
        try
        {
            while (true)
            {
                // A shutdown ends the loop here: live 2026-10-19 a connected player's loop ran on through the host's whole 30 s
                // shutdown timeout (the uncontended turn and the sends do not observe the token), so its end block never ran,
                // the trace was not written and the character not saved.
                ct.ThrowIfCancellationRequested();
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var ticked = await InTurnAsync(() => session.TickAsync(now, ct), () => !session.NeedsWorldTick(now));
                if (now - clockAt >= TickInterval.TotalMilliseconds && (authenticated || Options.Development))
                {
                    clockAt = now;
                    ticked = [.. ticked, GamePackets.Clock(now)];
                }
                if (trace is not null) foreach (var packet in ticked) trace.RecordReply(packet);
                session.RecordOutboundPackets(ticked, now);
                await SendAsync(stream, ticked, ct);
                // The trace every minute as well as at the end: a live session can be read while the player is still in.
                if (trace is not null && Environment.TickCount64 - traceWrittenAt > 60_000)
                {
                    traceWrittenAt = Environment.TickCount64;
                    try { trace.Write(); } catch (Exception error) { Logger.LogWarning("Client trace not written: {Error}", error.Message); }
                }
                // Staff kicked the player (dashboard): the kick notice is out, the connection ends.
                if (session.CloseReason is { } closing)
                {
                    Logger.LogInformation("Native game closed: {Reason}", closing);
                    return;
                }
                // Deciphered on arrival, all of them, so the keystream stays in step; past 64 per tick they wait for the next tick.
                var dropped = backlog.Add(buffer.Drain());
                if (dropped > 0)
                {
                    session.RecordPacketFrameBurst(backlog.Capacity + dropped, backlog.Capacity);
                    Logger.LogWarning("Native game dropped {Dropped} client frames: backlog full ({Capacity})", dropped, backlog.Capacity);
                }
                foreach (var plain in backlog.Take(MaxClientFramesPerTick))
                {
                    var header = plain.Length >= 2 ? plain[0] | plain[1] << 8 : -1;
                    if (header >= 0) FlowLog.Packet("C2S", (ushort)header, plain.Length);
                    if (!Options.Development)
                    {
                        if (header is 0x3613 or 0xD456 or 0x4BAF or 0x8CFD or 0xBC27)
                        {
                            if (authenticated) { Logger.LogInformation("Native game closed: replay_rejected"); return; }
                            var worldLogin = header is 0xD456 or 0x4BAF or 0x8CFD or 0xBC27;
                            ClientIdentity identity;
                            try { identity = header == 0x3613 ? ClientIdentity.Parse(plain, game: true) : ClientIdentity.ParseWorld(plain); }
                            catch (ProtocolException error)
                            {
                                Logger.LogInformation("Native game closed: rejected (parse: {Reason})", error.Message);
                                return;
                            }
                            if (headless.TryGameSession(identity, clientAddress))
                            {
                                authenticated = true;
                                services.GetService<HostDiagnostics>()?.Login(HostDiagnostics.NativeGame, HostDiagnostics.Outcome.Succeeded);
                            }
                            else
                            {
                                var (store, rejectStep) = await AuthenticateAsync(plain, ct, worldLogin, clientAddress);
                                session.Store = store;
                                if (session.Store is { } opened && turn is not null) session.Store = TurnStore.Wrap(opened, turn);
                                if (session.Store is null)
                                {
                                    Logger.LogInformation("Native game closed: rejected ({Step})", rejectStep ?? "open");
                                    return;
                                }
                            // Keep the address on the platform account lookup (auth.platform_client_context lasts 15 minutes)
                            // for the whole session: later balances calls (the client's Quna counter) still name this account.
                                if (clientAddress is not null && services.GetService<IPlatformSecondaryAuth>() is { } platformAuth)
                                    _ = KeepClientAddressAsync(platformAuth, clientAddress, session.Store.AccountId, ct);
                                authenticated = true;
                            }
                        }
                        else if (!authenticated && header != 0x3602) { Logger.LogInformation("Native game closed: required"); return; }
                    }
                    trace?.Record(plain);
                    var errorsBefore = session.PersistenceErrors.Count;
                    var mapRequest = GameSession.IsMapRequest(plain);
                    SyncWorldPresence();
                    var replies = await InTurnAsync(() => session.HandleClientPacketSafeAsync(plain, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ct), () => mapRequest);
                    SyncWorldPresence();
                    // A request the store refused (constraint, missing row): which one and why (it was silent before).
                    if (session.PersistenceErrors.Count > errorsBefore)
                    {
                        foreach (var err in session.PersistenceErrors.Skip(errorsBefore))
                        {
                            if (err.StartsWith("PostgresException ", StringComparison.Ordinal))
                            {
                                var parts = err.Split(' ', 3, StringSplitOptions.None);
                                Logger.LogWarning(
                                    "Native game request 0x{Opcode:x4} refused by the store: PostgresException SqlState={SqlState} MessageText={MessageText}",
                                    header, parts.Length > 1 ? parts[1] : "", parts.Length > 2 ? parts[2] : "");
                            }
                            else
                                Logger.LogWarning("Native game request 0x{Opcode:x4} refused by the store: {Errors}", header, err);
                        }
                    }
                    if (trace is not null) foreach (var packet in replies) trace.RecordReply(packet);
                    var handledAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    session.RecordOutboundPackets(replies, handledAt);
                    await SendAsync(stream, replies, ct);
                    if (header is >= RidePackets.RideInit and <= RidePackets.GetOffNt)
                    {
                        Logger.LogInformation("Native game ride request 0x{Opcode:x4} ({Length}B): {Body}", header, plain.Length,
                            Convert.ToHexString(plain));
                        foreach (var packet in replies)
                            if (packet.Length >= 2 && BitConverter.ToUInt16(packet, 0) is >= RidePackets.RideInit and <= RidePackets.GetOffNt)
                                Logger.LogInformation("Native game ride reply 0x{Opcode:x4} ({Length}B): {Body}",
                                    BitConverter.ToUInt16(packet, 0), packet.Length, Convert.ToHexString(packet));
                    }
                    if (header == session.EquipOpcode && unanswered.Add(-header))
                        Logger.LogInformation("Native game equip request opcode 0x{Opcode:x4} ({Length} bytes)", header, plain.Length);
                    if (header == 0x3613 && session.Store is not null)
                        Logger.LogInformation("Native game login: admin flag {Admin}", session.LobbyAdmin);
                    // GM research: the client's BuilderCmd_RQ (0x362E) in full, other unanswered opcodes once each.
                    // Quest and NPC-interaction requests (never seen from the client yet): log their bodies.
                    // Also the movement requests whose layouts are still unknown (wind paths 0x3712/0x3713) and the
                    // dungeon-room / unknown requests seen live (0x9100, 0x910b, 0x9700).
                    if (header is 0xe240 or 0xe242 or (>= 0x4000 and <= 0x40ff) or 0x8d0a or 0x8d0c or 0x8d0e or 0x8d2b or 0x8c02 or 0x8c04 or 0x9230 or 0x9236 or 0x5622 or 0x5624 or 0x3830 or 0xe28f or (>= 0x8a00 and <= 0x8ab6) or (>= 0x8d30 and <= 0x8d3f) or (>= 0x8d6e and <= 0x8d7d) or 0x3636
                        or 0x3712 or 0x3713 or 0x9700 or 0x383f or 0x3841 or 0x3843 or (>= 0xe030 and <= 0xe03f) && unanswered.Add(header + 0x10000))
                        Logger.LogInformation("Native game quest/NPC request 0x{Opcode:x4}: {Body}", header, Convert.ToHexString(plain.AsSpan(0, Math.Min(plain.Length, 64))));
                    if (header is >= 0x9000 and <= 0x91ff && replies.Count == 0 && !GameSession.IsSilentClientOpcode(header) && unanswered.Add(header + 0x30000))
                        Logger.LogInformation("Native game unhandled ride opcode 0x{Opcode:x4} ({Length} bytes): {Body}", header, plain.Length,
                            Convert.ToHexString(plain.AsSpan(0, Math.Min(plain.Length, 64))));
                    // Friends/party/trade/duel and object requests: layouts are usmap guesses, so the first of each is logged in full.
                    if ((GameSession.IsSocialRequest(header) || header is 0x3636 or 0x363d) && unanswered.Add(header + 0x20000))
                        Logger.LogInformation("Native game social/object request 0x{Opcode:x4} -> {Replies} replies: {Body}", header, replies.Count,
                            Convert.ToHexString(plain.AsSpan(0, Math.Min(plain.Length, 128))));
                    // Hotbar / Skill Order window (0x5601-0x560f QuickSlot* and ContextSkill* requests, 0x5607 stack edit, 0x5609 reset):
                    // every client request in the run is logged with its body, handled or not, as the layouts are still partly unseen.
                    if (header is >= 0x5601 and <= 0x560f)
                        Logger.LogInformation("Native game quick-slot request 0x{Opcode:x4} ({Length} bytes) -> {Replies} replies, request {Body}, first reply {Reply}", header, plain.Length, replies.Count,
                            Convert.ToHexString(plain.AsSpan(0, Math.Min(plain.Length, 64))),
                            replies.Count > 0 ? Convert.ToHexString(replies[0].AsSpan(0, Math.Min(replies[0].Length, 24))) : "none");
                    if (header == 0x362E)
                        Logger.LogInformation("Native game BuilderCmd_RQ ({Length} bytes): {Body}", plain.Length,
                            Convert.ToHexString(plain.AsSpan(0, Math.Min(plain.Length, 1024))));
                    if (header == 0xe259)
                    {
                        var meta = NcGuardPacketDiagnostics.Summarize(plain, (ushort)header);
                        Logger.LogInformation("Native NCGuardData_RQ {Length}B envelope={Envelope} outer_valid={Valid} payload_bytes={Payload}",
                            plain.Length, meta.GetValueOrDefault("envelope_shape"), meta.GetValueOrDefault("outer_length_valid"),
                            meta.GetValueOrDefault("payload_bytes"));
                    }
                    else if (replies.Count == 0 && header >= 0 && !GameSession.IsSilentClientOpcode(header) && GameSession.PositionReport(plain) is null)
                    {
                        session.PacketTrace.RecordUnansweredClient((ushort)header, handledAt);
                        var first = unanswered.Add(header);
                        diagnostics?.Unanswered(header, first);
                        if (first) Logger.LogInformation("Native game unanswered opcode 0x{Opcode:x4} ({Length} bytes): {Body}", header, plain.Length,
                            Convert.ToHexString(plain.AsSpan(0, Math.Min(plain.Length, 64))));
                    }
                }
                pending ??= stream.ReadAsync(chunk, ct).AsTask();
                wake ??= session.OutboxWaitAsync(ct);
                tick ??= tickTimer.WaitForNextTickAsync(ct).AsTask();
                var woken = await Task.WhenAny(pending, wake, tick);
                if (woken == tick)
                {
                    if (!await tick) return;
                    tick = null;
                    if (DateTimeOffset.UtcNow - lastData > Options.IdleTimeout) return;
                    continue;   // the loop's clock above keeps the connection alive
                }
                if (woken == wake)
                {
                    // Another session queued messages for this player: tick now (the tick drains the outbox) instead of in up to 50 ms.
                    wake = null;
                    continue;
                }
                var read = await pending;
                pending = null;
                if (read == 0) return;
                lastData = DateTimeOffset.UtcNow;
                buffer.Append(chunk.AsSpan(0, read));
            }
        }
        finally
        {
            presence.Disconnected();
            FlowLog.Event("disconnect");
            // The trace first: it is only a file, and a failure later in this block must not lose it (live 2026-10-19: no trace
            // was written at a logout or at the deploy restart, which took the host's whole 30 s shutdown timeout).
            try { if (trace?.Write() is { } written) Logger.LogInformation("Client trace written: {Path}", written); }
            catch (Exception error) { Logger.LogWarning("Client trace not written: {Error}", error.Message); }
            var disconnectMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Logger.LogInformation("Native game disconnect last packets: {Trace}", session.PacketTrace.FormatRecent());
            Logger.LogInformation("Native game disconnect unanswered in last 30s: {Opcodes}", session.PacketTrace.FormatUnansweredBefore(disconnectMs));
            try
            {
                if (present is not null) presence.Leave(present, session);
                if (turn is not null)
                {
                    await turn.EnterWorldAsync(CancellationToken.None);
                    try { session.ExitSharedWorld(); }
                    finally { turn.Exit(); }
                }
                session.Abandon();
            }
            catch (Exception error) { Logger.LogWarning(error, "Native game disconnect: leaving the world failed"); }
            // Save on disconnect, then close the world session.
            try
            {
                var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await session.FlushDeferredPersistenceAsync(nowMs, CancellationToken.None);
                await session.CheckpointAsync(nowMs, force: true, CancellationToken.None);
                if (session.PersistenceErrors.Count > 0)
                    Logger.LogWarning("Native game persistence errors: {Errors}", string.Join(",", session.PersistenceErrors));
            }
            catch (Exception error) { Logger.LogWarning(error, "Native game disconnect: the save failed"); }
            // The player's bots (docs/PLAYERBOTS.md) leave and save first: they use this player's store.
            if (services.GetService<PlayerBots>() is { } bots)
            {
                try { await bots.OwnerLeftAsync(session, CancellationToken.None); }
                catch (Exception error) { Logger.LogWarning(error, "Native game disconnect: the bots' leaving failed"); }
            }
            if (session.Store is { } store) await store.DisposeAsync();
            Logger.LogInformation("Native game connection ended");
        }
    }

    /// <summary>
    /// Keeps the client address on the platform account lookup while the session is open: now, then every 5 minutes
    /// (the lookup lasts 15), so later platform API calls (the Quna counter's balances answer after a credit) still
    /// name this account. Ends when the connection stops. Single-host: IPlatformSecondaryAuth is on this process
    /// (KiskEmu uses the realm link when a remote world has no platform auth of its own).
    /// </summary>
    async Task KeepClientAddressAsync(IPlatformSecondaryAuth platform, IPAddress address, Guid accountId, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                try { await platform.RememberClientAsync(address, accountId, ct); }
                catch (Exception error) when (error is not OperationCanceledException && !ct.IsCancellationRequested)
                { Logger.LogWarning("Did not keep the client address: {Error}", error.Message); }
                await Task.Delay(TimeSpan.FromMinutes(5), ct);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
    }

    /// <summary>The game login check with its outcome counted for the diagnostics API (the check itself is unchanged).</summary>
    async Task<(INativeCharacterStore? Store, string? RejectStep)> AuthenticateAsync(byte[] plain, CancellationToken ct, bool worldLogin, IPAddress? clientAddress)
    {
        var (store, outcome, step) = await OpenStoreAsync(plain, ct, worldLogin, clientAddress);
        services.GetService<HostDiagnostics>()?.Login(HostDiagnostics.NativeGame, outcome);
        return (store, step);
    }

    async Task<(INativeCharacterStore?, HostDiagnostics.Outcome, string? RejectStep)> OpenStoreAsync(byte[] plain, CancellationToken ct, bool worldLogin, IPAddress? clientAddress)
    {
        const HostDiagnostics.Outcome failed = HostDiagnostics.Outcome.Failed;
        var sessions = services.GetService<IWorldSessions>();
        if (sessions is null) return (null, failed, "sessions_unconfigured");
        ClientIdentity identity;
        try
        {
            var opcode = plain.Length >= 2 ? plain[0] | plain[1] << 8 : 0;
            identity = opcode == 0x3613 ? ClientIdentity.Parse(plain, game: true) : ClientIdentity.ParseWorld(plain);
        }
        catch (ProtocolException error)
        {
            Logger.LogInformation("Native game login rejected at parse: {Reason}", error.Message);
            return (null, failed, $"parse: {error.Message}");
        }
        var (wireAccount, grant) = identity.Session();
        var ticket = identity.AuthnToken;
        if (!worldLogin && services.GetService<IClientHandoff>() is { } handoff)
        {
            var launch = services.GetService<LaunchPairing>()?.Resolve(clientAddress);
            var resolved = await handoff.ResolveLoginTicketAsync(ticket, Options.WorldId, launch, clientAddress, Options.Development, ct);
            if (resolved is not null) ticket = resolved;
        }
        // 2.0.12's 0xD456 has the login grant but not the 64-hex ticket; open the world session
        // from the single-use grant. 2.0.6's 0x3613 keeps the strict ticket + grant path, with
        // a grant-only retry when ticket validation fails (handoff is still single-use).
        var opened = await NativeGameWorldSessionOpen.OpenAsync(
            sessions, worldLogin, ticket, wireAccount, grant, Options.WorldId, Logger, ct);
        if (opened is null)
        {
            Logger.LogInformation(
                "Native game login rejected at open: worldLogin={WorldLogin} wire={Wire} grant={GrantShape} ticket={TicketShape}",
                worldLogin, wireAccount, ClientIdentity.DescribeCredentialShape(grant),
                ClientIdentity.DescribeCredentialShape(ticket));
            return (null, failed, worldLogin ? "open_by_grant" : "open");
        }
        // The login port (maybe another process) recorded the picked row's race for this world's lobby.
        if (opened.Race is { } race && services.GetService<WorldChoices>() is { } choices)
            choices.Pick(wireAccount.ToString(System.Globalization.CultureInfo.InvariantCulture), race);
        var who = await sessions.ValidateAsync(opened.Token, ct);
        if (who is null)
        {
            Logger.LogInformation("Native game login rejected at validate");
            return (null, failed, "validate");
        }
        if (services.GetService<Aion.Host.Authentication.ServerControl>() is { } control && await control.LoginBlockedAsync(who.Account.AccountId, ct) is { } blocked)
        {
            Logger.LogInformation("Native game login refused: {Reason}", blocked);
            return (null, HostDiagnostics.Outcome.Refused, "refused");
        }
        return (new ServiceNativeCharacterStore(opened.Token, who, sessions, services.GetRequiredService<IWireCharacterRepository>(),
            services.GetRequiredService<IGameplayStore>(), services.GetRequiredService<CharacterPersistenceService>(),
            services.GetService<IQunaWallet>(), services.GetService<IMileageWallet>()), HostDiagnostics.Outcome.Succeeded, null);
    }
}
