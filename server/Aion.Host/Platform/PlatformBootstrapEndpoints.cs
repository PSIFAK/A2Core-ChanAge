using System.Collections.Concurrent;
using Aion.Host.NcGuard;
using Microsoft.AspNetCore.Connections.Features;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using System.Text.Encodings.Web;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aion.Application.Authentication;
using Aion.Protocol.Native;
using Aion.World;

namespace Aion.Host.Platform;

/// <summary>
/// Configuration of the dev client's platform bootstrap (GamePlatform.ini
/// ConfigurationServerUrl points here). Port of the HTTP side of tools/probe_dev_bootstrap.py
/// and probe_local_bootstrap.py; editing GamePlatform.ini and launching stay in the launcher.
/// </summary>
public sealed record PlatformOptions
{
    public int? Port { get; init; }
    /// <summary>Directory with app-key.json, app-maintenance.json, local-test-key.json and the session/auth candidates.</summary>
    public string? FixtureDirectory { get; init; }
    /// <summary>Encrypted policy ({"value"}) served as-is; or use <see cref="PolicyPlaintextFile"/>.</summary>
    public string? PolicyFile { get; init; }
    /// <summary>Plain policy JSON, encrypted at startup with local-test-key.json (AES-128-CBC, IV = key).</summary>
    public string? PolicyPlaintextFile { get; init; }
    /// <summary>Our GET geolocations/v1.0/me body (region-screen distances).</summary>
    public string? GeolocationFile { get; init; }
    /// <summary>Account-page launch authorization file; its single-use token is redeemed for the authn_token.</summary>
    public string? LaunchAuthorizationFile { get; init; }
    /// <summary>Optional JSONL of requests (method, path, status; MobileAppConfigSdk queries and headers). Never bodies or Authorization/Cookie.</summary>
    public string? RequestLog { get; init; }
    /// <summary>
    /// Policy custom_data keys set (or overridden) on the served policy, by name: the game's own switches (the key table
    /// read from the client on 2026-10-18: SecondaryAuthCheckType, SteamShowOnlySteamLogin, CommunityUIEnable, the help
    /// and privacy URLs, ...). Configuration: Aion:Platform:CustomData:&lt;Key&gt;=&lt;value&gt;.
    /// </summary>
    public Dictionary<string, string>? CustomData { get; init; }
    /// <summary>
    /// When set (typically "api.g.nc.com" with the NCGuard TLS sink), the code-less policy's
    /// api_gate / login_web / login_api are https://{ConfigApiHost}/... so a Steam-patched client
    /// that ignores ConfigurationServerUrl stays on the MITM'd HTTPS hosts instead of plain HTTP.
    /// Launch-code policies (/c/&lt;code&gt;) keep the bootstrap http://address:port form.
    /// </summary>
    public string? ConfigApiHost { get; init; }
    /// <summary>
    /// How /cr/ (nccr-api) requests are answered: NotFound (404 text/plain, Addiboii rc1),
    /// Empty200 (empty 200), or Json (shaped official body). Default NotFound.
    /// Configuration: Aion:Platform:NccrMode.
    /// </summary>
    public string? NccrMode { get; init; }
}

/// <summary>How the nccr-api /cr/ stub answers boot-time properties and run-info requests.</summary>
public enum NccrMode
{
    NotFound,
    Empty200,
    Json,
}

/// <summary>The responses, validated once at startup like the Python fixture checks.</summary>
public sealed class PlatformResponses
{
    // Plain '+', '/' and non-ASCII, as Python's json.dumps writes them (no unicode escapes).
    internal static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public byte[]? Key { get; private init; }
    /// <summary>The policy for clients without a launch code (the fixture's own bytes when nothing needed re-addressing).</summary>
    public byte[]? Policy { get; private init; }
    public byte[]? Maintenance { get; private init; }
    public byte[]? Session { get; private init; }
    /// <summary>
    /// The Steam token login reply (POST sessions/v1.0/login_sessions;token): the session fields plus the shape the client's
    /// SDK reads around them (a user object, access_token / refresh_token / expires_in, the login type). CANDIDATE: the
    /// official reply is unrecorded; the plain session object was refused on 2026-10-18.
    /// </summary>
    public byte[]? SteamLogin { get; private init; }
    public string? SessionId { get; private init; }
    /// <summary>GET account/v1.0/me/user_credentials: the account's one credential (official capture), not an empty list.</summary>
    public byte[]? UserCredentials { get; private init; }
    public string? GameAccountId { get; private init; }

    /// <summary>The official external_account object of a Steam-linked account.</summary>
    public static JsonObject ExternalAccount(string accountKey, string name) => new()
    {
        ["auth_provider_code"] = "steam", ["external_account_key"] = accountKey, ["external_account_name"] = name,
        ["external_account_data"] = "", ["store_auth_provider_code"] = "steam", ["simple_signup"] = "1",
    };
    public byte[]? Authn { get; private init; }
    public byte[]? SecondaryStart { get; private init; }
    public byte[]? SecondaryFinish { get; private init; }
    public byte[]? Geolocation { get; private init; }
    public string? LaunchAuthorization { get; private init; }

    /// <summary>The launch-authorisation file path, re-read for every authn_token so the launcher can hand over a
    /// fresh code (the account host issues them per launch, and a code's game ticket is consumed by the login port).</summary>
    public string? LaunchAuthorizationFile { get; init; }

    /// <summary>Current launch authorisation from the file, or null when absent/invalid.</summary>
    public string? FreshLaunchAuthorization()
    {
        if (LaunchAuthorizationFile is not { Length: > 0 } path) return null;
        try
        {
            var raw = File.ReadAllBytes(path);
            var value = raw.Length <= 4096 ? JsonNode.Parse(raw)?.AsObject() : null;
            var authorization = value?["authorization"]?.GetValue<string>();
            if (authorization is { Length: 64 } && authorization.All(char.IsAsciiHexDigit)
                && value?["worldId"]?.GetValue<int>() == 1204)
                return authorization;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { }
        return null;
    }

    public static PlatformResponses Load(PlatformOptions options, int? loginPort, int? chatPort) =>
        Load(options, new NetworkOptions(), options.Port ?? 8087, loginPort, chatPort);

    /// <summary>
    /// custom_data every served policy carries unless configured otherwise. SecondaryAuthCheckType "None": a Steam account
    /// has no NC in-client secondary auth, and "OTP" makes the title screen (AionDialogWidget_Login_Logined) show the NC
    /// account menu (Security Settings "Unregistered", Manage Account, Credits) the official Steam title does not show.
    /// TOTP is enforced by the account login that creates the launch instead.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> SteamCustomData = new Dictionary<string, string>
    {
        ["SecondaryAuthCheckType"] = "None",
    };

    public static PlatformResponses Load(PlatformOptions options, NetworkOptions network, int platformPort, int? loginPort, int? chatPort)
    {
        var customData = new Dictionary<string, string>(SteamCustomData);
        foreach (var (key, value) in options.CustomData ?? []) customData[key] = value;
        options = options with { CustomData = customData };
        string? Fixture(string name) => options.FixtureDirectory is { } dir && File.Exists(Path.Combine(dir, name)) ? Path.Combine(dir, name) : null;
        byte[]? keyResponse = null, policy = null, maintenance = null;
        string? aesKey = null;
        if (Fixture("app-key.json") is { } keyPath)
        {
            var value = ValueFixture(keyPath);
            if (Convert.FromBase64String(value).Length != 256) throw new InvalidDataException("Expected a 256-byte RSA ciphertext in app-key.json");
            keyResponse = PythonJson("value", value);
            if (Fixture("local-test-key.json") is { } local)
                aesKey = JsonNode.Parse(File.ReadAllText(local))?["key"]?.GetValue<string>();
        }
        JsonObject? template = null;
        if (options.PolicyPlaintextFile is { } plainPath)
        {
            if (keyResponse is null || aesKey is null) throw new InvalidDataException("A plaintext policy needs app-key.json and local-test-key.json");
            template = JsonNode.Parse(File.ReadAllText(plainPath))?.AsObject() ?? throw new InvalidDataException("Policy must be a JSON object");
            // Point the client at this host's own address and ports.
            PointAtHost(template, network.PublicAddress, platformPort, loginPort, chatPort, null, options.CustomData, options.ConfigApiHost);
            policy = PythonJson("value", Convert.ToBase64String(Encrypt(aesKey, Encoding.UTF8.GetBytes(template.ToJsonString(Plain)))));
        }
        else if ((options.PolicyFile ?? Fixture("app-policy.json")) is { } policyPath)
        {
            if (keyResponse is null) throw new InvalidDataException("Policy response requires a matching key response");
            var cipher = BlockFixture(policyPath);
            policy = PythonJson("value", cipher);
            // With the settings key the policy can be re-addressed (public host, launch codes);
            // unchanged addresses keep the fixture's own bytes.
            if (aesKey is not null && Decrypt(aesKey, Convert.FromBase64String(cipher)) is { } decrypted)
            {
                template = decrypted;
                if (PointAtHost(template, network.PublicAddress, platformPort, loginPort, chatPort, null, options.CustomData, options.ConfigApiHost))
                    policy = PythonJson("value", Convert.ToBase64String(Encrypt(aesKey, Encoding.UTF8.GetBytes(template.ToJsonString(Plain)))));
            }
            else if (!network.LoopbackOnly)
                throw new InvalidDataException("A public host needs a policy it can re-address (local-test-key.json with the encrypted policy, or PolicyPlaintextFile)");
        }
        if (Fixture("app-maintenance.json") is { } maintenancePath && policy is not null)
            maintenance = PythonJson("value", BlockFixture(maintenancePath));
        byte[]? session = null, steamLogin = null, userCredentials = null;
        string? gameAccountId = null;
        string? sessionId = null;
        if (Fixture("session-response.candidate.json") is { } sessionPath && maintenance is not null)
        {
            var fields = JsonNode.Parse(File.ReadAllText(sessionPath))!.AsObject();
            string[] expected = ["session", "session_secret", "game_account_id", "login_name", "user_id", "user_name"];
            if (fields.Count != expected.Length || expected.Any(f => fields[f]?.GetValue<string>() is not { Length: >= 1 and <= 512 }))
                throw new InvalidDataException("Expected six nonempty session string fields");
            // Official sessions reply (capture 2026-10-30): the user's linked store account rides in external_account. The SDK
            // takes the Steam goods account (pg_account_key) from it; without it the client never asks for the Steam (pg 15) goods
            // (skins, weapons, Kuna, event tabs). Provider codes are sanitized in the capture; "steam" is the login's own code.
            var external = ExternalAccount(fields["user_id"]!.GetValue<string>(), fields["user_name"]!.GetValue<string>());
            var plain = Encoding.ASCII.GetString(PythonJson(expected.Select(f => (f, fields[f]!.GetValue<string>()))));
            session = Encoding.UTF8.GetBytes(plain[..^1] + ", \"external_account\": " + external.ToJsonString(Plain) + ", \"roles\": []}");
            gameAccountId = fields["game_account_id"]!.GetValue<string>();
            userCredentials = JsonSerializer.SerializeToUtf8Bytes(new
            {
                user_credentials = new[] { new { user_credential_code = fields["user_id"]!.GetValue<string>(), created = "2025-11-19T00:00:00+09:00", display_name = fields["user_name"]!.GetValue<string>() } },
            }, Plain);
            sessionId = fields["session"]!.GetValue<string>();
            var steam = new JsonObject();
            foreach (var f in expected) steam[f] = fields[f]!.GetValue<string>();
            steam["user"] = new JsonObject { ["user_id"] = fields["user_id"]!.GetValue<string>(), ["login_name"] = fields["login_name"]!.GetValue<string>(), ["user_name"] = fields["user_name"]!.GetValue<string>() };
            steam["access_token"] = fields["session"]!.GetValue<string>();
            steam["refresh_token"] = fields["session_secret"]!.GetValue<string>();
            steam["expires_in"] = 86400;
            steam["external_account"] = ExternalAccount(fields["user_id"]!.GetValue<string>(), fields["user_name"]!.GetValue<string>());
            steam["login_type"] = "steam";
            steam["auth_provider_code"] = "steam";
            // The token login parser requires both "session" and "login_session_id"; without the id the client
            // aborts with NP:1136:100109 ("Failed to get session or login_session_id field").
            steam["login_session_id"] = fields["session"]!.GetValue<string>();
            steamLogin = Encoding.UTF8.GetBytes(steam.ToJsonString(Plain));
        }
        var authn = session is null ? null : StringField(Fixture("authn-response.candidate.json"), "authn_token", 4096);
        var start = authn is null ? null : StringField(Fixture("secondary-start-response.candidate.json"), "session_id", 512);
        var finish = start is null ? null : StringField(Fixture("secondary-finish-response.candidate.json"), "token", 4096);
        string? launch = null;
        if (options.LaunchAuthorizationFile is { } launchPath)
        {
            // The launcher rewrites this file before every launch; an absent or half-written file must not keep the
            // host from starting (every authn_token re-reads it anyway).
            try
            {
                var raw = File.ReadAllBytes(launchPath);
                var value = raw.Length <= 4096 ? JsonNode.Parse(raw)?.AsObject() : null;
                launch = value?["authorization"]?.GetValue<string>();
                if (launch is not { Length: 64 } || !launch.All(char.IsAsciiHexDigit) || value?["worldId"]?.GetValue<int>() != 1204)
                    launch = null;
            }
            catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { launch = null; }
        }
        return new PlatformResponses
        {
            policyTemplate = template, policyKey = aesKey, policyCustomData = options.CustomData, publicAddress = network.PublicAddress, platformPort = platformPort,
            loginPort = loginPort, chatPort = chatPort,
            Key = keyResponse, Policy = policy, Maintenance = maintenance, Session = session, SessionId = sessionId, SteamLogin = steamLogin, UserCredentials = userCredentials, GameAccountId = gameAccountId,
            Authn = authn, SecondaryStart = start, SecondaryFinish = finish, LaunchAuthorization = launch,
            LaunchAuthorizationFile = options.LaunchAuthorizationFile,
            Geolocation = options.GeolocationFile is { } geo ? File.ReadAllBytes(geo) : null,
        };
    }

    JsonObject? policyTemplate;
    string? policyKey;
    IReadOnlyDictionary<string, string>? policyCustomData;
    string publicAddress = "127.0.0.1";
    int platformPort;
    int? loginPort, chatPort;
    readonly ConcurrentDictionary<string, byte[]> codePolicies = new();

    /// <summary>
    /// The policy for a client launched with a code (bootstrap URL /c/&lt;code&gt;): its api_gate,
    /// login_web and login_api keep the code, so the authn_token request names the launch.
    /// </summary>
    public byte[]? PolicyFor(string? code)
    {
        if (code is null) return Policy;
        if (policyTemplate is null || policyKey is null) return null;
        if (codePolicies.Count > 1024) codePolicies.Clear();
        return codePolicies.GetOrAdd(code, c =>
        {
            var copy = policyTemplate.DeepClone().AsObject();
            PointAtHost(copy, publicAddress, platformPort, loginPort, chatPort, c, policyCustomData);
            return PythonJson("value", Convert.ToBase64String(Encrypt(policyKey, Encoding.UTF8.GetBytes(copy.ToJsonString(Plain)))));
        });
    }

    /// <summary>
    /// Points a policy's addresses at this host: api_gate, login_web and login_api at the bootstrap port
    /// (path kept, launch code prefixed), LoginServerIP at the login port, ChatServerURL at the chat port.
    /// Returns whether anything changed.
    /// </summary>
    public static bool PointAtHost(JsonObject policy, string address, int platformPort, int? loginPort, int? chatPort, string? code,
        IReadOnlyDictionary<string, string>? customData = null, string? tlsHost = null)
    {
        var changed = false;
        void Set(JsonObject node, string key, string value)
        {
            if (node[key]?.GetValueKind() == JsonValueKind.String && node[key]!.GetValue<string>() == value) return;
            node[key] = value;
            changed = true;
        }
        foreach (var key in new[] { "api_gate", "login_web", "login_api" })
            if (policy[key]?.GetValueKind() == JsonValueKind.String && Uri.TryCreate(policy[key]!.GetValue<string>(), UriKind.Absolute, out var uri))
            {
                // Code-less + ConfigApiHost: keep the patched client on HTTPS SNI hosts we MITM.
                // With a launch code, keep the bootstrap http://address:port/c/<code> form.
                var target = tlsHost is not null && code is null
                    ? $"https://{tlsHost}{uri.AbsolutePath.TrimEnd('/')}"
                    : $"http://{address}:{platformPort}{(code is null ? "" : "/c/" + code)}{uri.AbsolutePath.TrimEnd('/')}";
                Set(policy, key, target);
            }
        var custom = policy["custom_data"] as JsonObject;
        if (custom is null && customData is { Count: > 0 })
        {
            policy["custom_data"] = custom = new JsonObject();
            changed = true;
        }
        if (custom is not null)
        {
            if (loginPort is { } login) Set(custom, "LoginServerIP", $"{address}:{login}");
            if (chatPort is { } chat) Set(custom, "ChatServerURL", $"http://{address}:{chat}");
            // The configured switches last: they override the fixture's values by design.
            foreach (var (key, value) in customData ?? new Dictionary<string, string>())
                if (key.Length > 0) Set(custom, key, value);
        }
        return changed;
    }

    static JsonObject? Decrypt(string key, byte[] cipher)
    {
        try
        {
            using var aes = Aes.Create();
            aes.Key = Encoding.ASCII.GetBytes(key);
            return JsonNode.Parse(aes.DecryptCbc(cipher, aes.Key, PaddingMode.PKCS7)) as JsonObject;
        }
        catch (Exception error) when (error is CryptographicException or JsonException or ArgumentException) { return null; }
    }

    static byte[] Json(object value) => JsonSerializer.SerializeToUtf8Bytes(value, Plain);

    /// <summary>A flat string object exactly as Python's json.dumps writes it (", "/": " separators, ASCII only).</summary>
    public static byte[] PythonJson(IEnumerable<(string Key, string Value)> fields)
    {
        static string Quote(string s)
        {
            var b = new StringBuilder("\"");
            foreach (var c in s)
                b.Append(c switch
                {
                    '"' => "\\\"", '\\' => "\\\\", '\n' => "\\n", '\r' => "\\r", '\t' => "\\t", '\b' => "\\b", '\f' => "\\f",
                    < ' ' or > '~' => $"\\u{(int)c:x4}",
                    _ => c.ToString(),
                });
            return b.Append('"').ToString();
        }
        return Encoding.ASCII.GetBytes("{" + string.Join(", ", fields.Select(f => Quote(f.Key) + ": " + Quote(f.Value))) + "}");
    }

    static byte[] PythonJson(string key, string value) => PythonJson([(key, value)]);

    static string ValueFixture(string path)
    {
        var node = JsonNode.Parse(File.ReadAllText(path))?.AsObject();
        if (node is not { Count: 1 } || node["value"]?.GetValueKind() != JsonValueKind.String)
            throw new InvalidDataException($"{Path.GetFileName(path)} must contain only a string value");
        return node["value"]!.GetValue<string>();
    }

    static string BlockFixture(string path)
    {
        var value = ValueFixture(path);
        var cipher = Convert.FromBase64String(value);
        if (cipher.Length == 0 || cipher.Length % 16 != 0 || cipher.Length > 1048576)
            throw new InvalidDataException($"{Path.GetFileName(path)} ciphertext must contain 1..65536 AES blocks");
        return value;
    }

    static byte[]? StringField(string? path, string field, int max)
    {
        if (path is null) return null;
        var node = JsonNode.Parse(File.ReadAllText(path))?.AsObject();
        if (node is not { Count: 1 } || node[field]?.GetValueKind() != JsonValueKind.String || node[field]!.GetValue<string>().Length is < 1 || node[field]!.GetValue<string>().Length > max)
            throw new InvalidDataException($"{Path.GetFileName(path)} must contain only a nonempty {field} string");
        return PythonJson(field, node[field]!.GetValue<string>());
    }

    /// <summary>The observed settings convention: AES-128-CBC, PKCS7, key = IV = 16 printable ASCII characters.</summary>
    public static byte[] Encrypt(string key, byte[] plain)
    {
        if (key.Length != 16 || key.Any(c => c is < ' ' or > '~')) throw new InvalidDataException("Expected exactly 16 printable ASCII key characters");
        using var aes = Aes.Create();
        aes.Key = Encoding.ASCII.GetBytes(key);
        return aes.EncryptCbc(plain, aes.Key, PaddingMode.PKCS7);
    }
}

/// <summary>
/// Launches awaiting their client, by the address that asked for them (POST /api/client-launches on
/// this host). A client started without a launch code in its bootstrap URL redeems the newest launch
/// of its own address. Codes in the URL are preferred: players behind one address can collide here.
/// </summary>
public sealed class LaunchPairing
{
    static readonly TimeSpan Remembered = TimeSpan.FromMinutes(15);
    readonly object gate = new();
    readonly TimeProvider clock;
    readonly string path;
    readonly string? publicAddress;
    readonly ILogger<LaunchPairing>? log;

    sealed record Entry(string Authorization, DateTimeOffset Expires);
    sealed class State
    {
        public Dictionary<string, Entry> Pending { get; set; } = [];
        public Dictionary<string, Entry> Taken { get; set; } = [];
    }

    // The account host receives /api/client-launches and the native host answers authn_token; they are
    // separate processes (start-all), so the pairing lives in a small JSON file shared through the host
    // directory instead of a per-process dictionary.
    public LaunchPairing(TimeProvider clock, NetworkOptions? network = null, ILogger<LaunchPairing>? log = null)
    {
        this.clock = clock;
        this.log = log;
        publicAddress = network?.PublicAddress is { } advertised && !IPAddress.IsLoopback(IPAddress.Parse(advertised)) ? advertised : null;
        path = Path.Combine(AppContext.BaseDirectory, "platform-pairing.json");
    }

    public static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    IEnumerable<string> PairingKeys(IPAddress? from)
    {
        if (from is null) yield break;
        var normalized = Normalize(from).ToString();
        yield return normalized;
        if (normalized is "127.0.0.1" or "::1")
        {
            if (publicAddress is not null)
                yield return publicAddress;
            yield break;
        }
        // Single-host dev: launcher registers from the LAN URL while the game login socket is often loopback.
        yield return "127.0.0.1";
        if (publicAddress is not null && publicAddress != normalized)
            yield return publicAddress;
    }

    public void Register(IPAddress? from, string authorization, DateTimeOffset expires)
    {
        if (from is null) return;
        var keys = PairingKeys(from).Distinct(StringComparer.Ordinal).ToArray();
        lock (gate)
        {
            var state = Load();
            Prune(state);
            foreach (var key in keys)
            {
                state.Pending[key] = new Entry(authorization, expires);
                state.Taken.Remove(key);
            }
            Save(state);
        }
        log?.LogInformation("Launch pairing registered keys [{Keys}] authorization shape {Shape}", string.Join(", ", keys),
            ClientIdentity.DescribeCredentialShape(authorization));
    }

    public string? Resolve(IPAddress? from)
    {
        if (from is null) return null;
        var keys = PairingKeys(from).Distinct(StringComparer.Ordinal).ToArray();
        lock (gate)
        {
            var state = Load();
            Prune(state);
            string? result = null;
            string? matchedKey = null;
            Entry? pending = null;
            foreach (var key in keys)
            {
                if (state.Pending.TryGetValue(key, out var launch))
                {
                    pending = launch;
                    matchedKey = key;
                    break;
                }
            }
            if (pending is not null)
            {
                foreach (var key in keys) state.Pending.Remove(key);
                var takenUntil = clock.GetUtcNow() + Remembered;
                foreach (var alias in keys) state.Taken[alias] = new Entry(pending.Authorization, takenUntil);
                result = pending.Authorization;
            }
            else
            {
                foreach (var key in keys)
                {
                    if (!state.Taken.TryGetValue(key, out var last)) continue;
                    result = last.Authorization;
                    matchedKey = key;
                    break;
                }
            }
            Save(state);
            log?.LogInformation("Launch pairing resolve lookup keys [{Keys}] match_key={MatchKey} result={Result}",
                string.Join(", ", keys), matchedKey ?? "(none)", result is null ? "miss" : ClientIdentity.DescribeCredentialShape(result));
            return result;
        }
    }

    void Prune(State state)
    {
        var now = clock.GetUtcNow();
        foreach (var key in state.Pending.Where(p => p.Value.Expires <= now).Select(p => p.Key).ToList()) state.Pending.Remove(key);
        foreach (var key in state.Taken.Where(p => p.Value.Expires <= now).Select(p => p.Key).ToList()) state.Taken.Remove(key);
    }

    State Load()
    {
        try { return JsonSerializer.Deserialize<State>(File.ReadAllText(path)) ?? new State(); }
        catch (Exception) { return new State(); }
    }

    void Save(State state)
    {
        try
        {
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(state));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception) { }
    }
}

public static partial class PlatformBootstrapEndpoints
{
    static bool TryJsonTokenShape(byte[] json, string field, out string shape)
    {
        shape = "missing";
        try
        {
            var value = JsonNode.Parse(json)?[field]?.GetValue<string>();
            if (value is null) return false;
            shape = ClientIdentity.DescribeCredentialShape(value);
            return true;
        }
        catch (JsonException) { return false; }
    }

    static readonly byte[] NotReady = """{"local_probe":true,"ready":false}"""u8.ToArray();

    /// <summary>Caps a traced request/response body so one large payload cannot flood the request log.</summary>
    static string? TraceTruncate(string? value, int max) =>
        value is null || value.Length <= max ? value : value[..max] + "…";
    static readonly string[] Known = ["/MobileAppConfigSdk/app/key", "/MobileAppConfigSdk/app/policy", "/local-api-gate", "/local-login-web", "/local-login-api"];

    /// <summary>
    /// Official NcPlatform config/login hostnames. A Steam-patched client ignores the GamePlatform.ini
    /// ConfigurationServerUrl override and reaches these directly over verified TLS; the TLS sink mints a
    /// certificate for them, and a request with one of these as its SNI on the NCGuard port is served by
    /// this same platform bootstrap handler (app/key, app/policy and the api_gate/login routes), so no
    /// /c/&lt;code&gt; is needed in the URL. The served policy re-addresses api_gate/login to the bootstrap
    /// port, and the later authn_token binds the launch by the client's address (LaunchPairing).
    /// </summary>
    public static readonly string[] ConfigHosts = ["mobileappconfig.g.nc.com", "mobileappconfig-ncus.g.nc.com", "api.g.nc.com", "nccr-api.global.nc.com"];

    public static NccrMode ParseNccrMode(string? value)
    {
        if (string.IsNullOrEmpty(value)) return NccrMode.Json;
        if (value.Equals(nameof(NccrMode.NotFound), StringComparison.OrdinalIgnoreCase)
            || value.Equals("notfound", StringComparison.OrdinalIgnoreCase)) return NccrMode.NotFound;
        if (value.Equals(nameof(NccrMode.Json), StringComparison.OrdinalIgnoreCase)) return NccrMode.Json;
        if (value.Equals(nameof(NccrMode.Empty200), StringComparison.OrdinalIgnoreCase)) return NccrMode.Empty200;
        return NccrMode.Json;
    }

    /// <summary>Status, content type and body for a /cr/ stub reply (HEAD uses the same body length except the caller omits the write).</summary>
    public static (int Status, string ContentType, byte[] Body) NccrReply(NccrMode mode, string path)
    {
        if (mode == NccrMode.NotFound) return (404, "text/plain", []);
        if (mode == NccrMode.Empty200) return (200, "text/plain", []);
        byte[] body;
        if (path.Contains("/run-info", StringComparison.Ordinal))
            body = """{"result":"success"}"""u8.ToArray();
        else if (path.Contains("/properties", StringComparison.Ordinal))
            body = """{"samplingRate":100,"handledExceptionSamplingRate":100,"isLive":true,"skipBadEmulators":true,"enableNetLog":false,"netLogSamplingRate":0,"disableNccr":false}"""u8.ToArray();
        else
            body = "{}"u8.ToArray();
        return (200, "application/json; charset=utf-8", body);
    }

    /// <summary>A TLS request on the NCGuard port whose SNI is an official config/login host.</summary>
    public static bool IsConfigHostRequest(HttpContext context, int? ncGuardPort)
    {
        if (ncGuardPort is not { } port || context.Connection.LocalPort != port) return false;
        var sni = context.Features.Get<ITlsHandshakeFeature>()?.HostName;
        return sni is not null && ConfigHosts.Contains(sni, StringComparer.OrdinalIgnoreCase);
    }

    // Session lookup by a stored ID (a UUID, or the session this server issued) or with none: a fresh
    // saved folder (the launcher's Saved_A2CorePrivate) asks GET .../sessions/v1.0/ (observed 2026-10-15).
    // The answer is the same placeholder session; identity comes from the launch code at authn_token.
    [GeneratedRegex(@"^/local-api-gate/sessions/v1\.0/(?:[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12})?$")]
    private static partial Regex SessionPath();

    /// <summary>A launch code prefix: /c/ and the 64 hex digits of a launch authorization.</summary>
    [GeneratedRegex(@"^/c/([0-9a-fA-F]{64})(/.*)?$")]
    private static partial Regex CodePrefix();

    /// <summary>Answers every request on the bootstrap port in its own branch (no static files or other routes there).</summary>
    public static void UsePlatformBootstrap(this WebApplication app, int port, PlatformResponses responses, string? requestLog, NetworkOptions network, string accountPageBase, int? ncGuardPort = null, string? nccrMode = null)
    {
        var accountBase = accountPageBase.TrimEnd('/');
        var platformLog = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Aion.Platform");
        var issuedSession = responses.SessionId is { } id ? "/local-api-gate/sessions/v1.0/" + Uri.EscapeDataString(id) : null;
        // A launch authorization becomes a game ticket (12 h within the account session, like the launch itself). Repeated
        // authn_token requests of the same launch get the same ticket for 15 minutes; later ones mint another, which is fine.
        var redeemed = new ConcurrentDictionary<string, (Lazy<Task<byte[]?>> Ticket, DateTimeOffset At)>();
        Task<byte[]?> Redeem(string authorization)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var old in redeemed.Where(r => now - r.Value.At > TimeSpan.FromMinutes(15)).ToList()) redeemed.TryRemove(old);
            return redeemed.GetOrAdd(authorization, a => (new Lazy<Task<byte[]?>>(async () =>
            {
                var handoff = app.Services.GetService<IClientHandoff>();
                if (handoff is null) return null;
                var ticket = await handoff.RedeemLaunchAsync(a, CancellationToken.None);
                // Rejected codes are not remembered (anyone can send them).
                if (ticket is null) redeemed.TryRemove(a, out _);
                if (ticket is not null)
                    platformLog.LogInformation("authn_token redeemed launch pairing shape {Shape}", ClientIdentity.DescribeCredentialShape(ticket.Token));
                return ticket is null ? null : PlatformResponses.PythonJson([("authn_token", ticket.Token)]);
            }), now)).Ticket.Value;
        }
        var pairing = app.Services.GetService<LaunchPairing>();
        var ncGuardSink = app.Services.GetService<NcGuardSink>();
        var platformAuth = app.Services.GetService<IPlatformSecondaryAuth>();
        var qunaBalance = app.Services.GetService<ShopQunaBalanceService>();
        var logLock = new object();
        var resolvedNccrMode = ParseNccrMode(nccrMode);
        static Dictionary<string, string>? CaptureRequestHeaders(HttpRequest request)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in request.Headers)
            {
                if (header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                    || header.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                    || header.Key.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase))
                    continue;
                headers[header.Key] = header.Value.ToString();
            }
            return headers.Count == 0 ? null : headers;
        }
        void AppendBootstrapLog(string method, string path, string? code, int status, string? query, string? responseBody, string? nccr, Dictionary<string, string>? headers = null)
        {
            if (requestLog is null) return;
            var entry = JsonSerializer.Serialize(new
            {
                utc = DateTimeOffset.UtcNow, method, path,
                query,
                headers,
                launch_code = code is not null, response_status = status,
                response_body = responseBody,
                nccr_mode = nccr,
            });
            lock (logLock) File.AppendAllText(requestLog, entry + "\n");
        }
        app.MapWhen(context => context.Connection.LocalPort == port || IsConfigHostRequest(context, ncGuardPort), branch => branch.Run(async context =>
        {
            var request = context.Request;
            var path = request.Path.Value ?? "/";
            // /c/<code>/...: a launcher-made bootstrap URL; the code is the launch authorization.
            string? code = null;
            if (CodePrefix().Match(path) is { Success: true } prefixed)
            {
                code = prefixed.Groups[1].Value;
                path = prefixed.Groups[2].Success ? prefixed.Groups[2].Value : "/";
            }
            // The client appends a trailing slash to some MobileAppConfigSdk routes (/app/policy/), which the
            // exact-match bootstrap routes would miss and answer 503 — the client then stops at
            // "Failed to retrieve Settings Server value [NP:0:0]". No route needs the slash, so drop one.
            if (path.Length > 1 && path[^1] == '/') path = path.TrimEnd('/');
            var method = request.Method;
            // Trace-only instrumentation (reverted server + this block): record what the client sends so the
            // working Steam flow can be compared with the token flow. Buffers and rewinds the body for the
            // gate branches below.
            string? requestBody = null;
            if (method is "POST" or "PUT" or "PATCH" && request.ContentLength is > 0 and <= 262144)
            {
                request.EnableBuffering();
                using (var bodyReader = new StreamReader(request.Body, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true))
                    requestBody = await bodyReader.ReadToEndAsync();
                request.Body.Position = 0;
            }
            // The CA's CRL over plain HTTP: strict verifiers fetch it while validating the config-host
            // leaf, so the list must not require TLS (which would need the very certificate being checked).
            if (method == "GET" && path == "/pki/ca-root.crl" && ncGuardSink?.CrlDer is { } crlBytes)
            {
                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/pkix-crl";
                context.Response.ContentLength = crlBytes.Length;
                await context.Response.Body.WriteAsync(crlBytes);
                return;
            }
            // NC Crash Reporter (nccr-api.global.nc.com): the client fetches /cr/<ver>/<app>/properties
            // and posts /cr/<ver>/run-info at boot and blocks on the connection. Default Json is the official-shaped
            // 200 body; Empty200 is a bare 200; set NotFound to match Addiboii rc1 (no /cr/ stub; 404).
            if (path.StartsWith("/cr/", StringComparison.Ordinal)
                && (method == "GET" || method == "POST" || method == "HEAD"))
            {
                var (status, contentType, body) = NccrReply(resolvedNccrMode, path);
                var nccrSni = context.Features.Get<ITlsHandshakeFeature>()?.HostName;
                platformLog.LogInformation("NCGuard NCCR {Sni} {Method} {Path} -> {Status} mode={Mode} bytes={Bytes}",
                    nccrSni ?? "(none)", method, path, status, resolvedNccrMode, body.Length);
                if (status != 200)
                    platformLog.LogWarning("NCGuard NCCR {Sni} {Method} {Path} returned {Status} (mode={Mode}); client may stall NCGuard init",
                        nccrSni ?? "(none)", method, path, status, resolvedNccrMode);
                AppendBootstrapLog(method, path, code, status, request.QueryString.Value, null, resolvedNccrMode.ToString());
                context.Response.StatusCode = status;
                context.Response.ContentType = contentType;
                context.Response.Headers.Connection = "close";
                context.Response.ContentLength = method == "HEAD" ? 0 : body.Length;
                if (method != "HEAD") await context.Response.Body.WriteAsync(body);
                return;
            }
            (int Status, byte[] Body) reply = (503, NotReady);
            if (PlatformSynapseResponses.TryReply(method, path, out var synapseBody)) reply = (200, synapseBody);
            static string? BearerAuth(HttpRequest request)
            {
                var header = request.Headers.Authorization.ToString();
                if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return header[7..];
                return null;
            }
            static async Task<JsonObject?> ReadJson(HttpRequest request)
            {
                if (request.ContentLength is > 65536 or < 0) return null;
                using var reader = new StreamReader(request.Body);
                var text = await reader.ReadToEndAsync();
                if (text.Length == 0) return new JsonObject();
                return JsonNode.Parse(text) as JsonObject;
            }
            if (method == "GET" && path.StartsWith("/local-login-web", StringComparison.Ordinal))
            {
                var fragment = path.Contains("security", StringComparison.OrdinalIgnoreCase) ? "#totp" : "";
                context.Response.StatusCode = 302;
                context.Response.Headers.Location = accountBase + fragment;
                context.Response.Headers.Connection = "close";
                return;
            }
            if ((method == "GET" || method == "HEAD") && path == Known[0] && responses.Key is { } key) reply = (200, key);
            else if ((method == "GET" || method == "HEAD") && path == Known[1] && responses.PolicyFor(code) is { } policy) reply = (200, policy);
            else if (method == "POST" && path == "/MobileAppConfigSdk/app/policy/maintenance" && responses.Maintenance is { } maintenance) reply = (200, maintenance);
            else if (method == "POST" && path == "/local-api-gate/sessions/v1.0/sessions" && responses.Session is { } sessionFixture)
            {
                // Token login continues with a game-session creation (body: login_session_id from the token reply).
                // The stock host had no route here, so the client stopped with NP:1136:100128:503. Answer with the
                // session object the SDK expects, carrying the game ticket as authnToken like the token reply does.
                var body = await ReadJson(request);
                var loginSessionId = body?["login_session_id"]?.GetValue<string>();
                if (JsonNode.Parse(sessionFixture) is JsonObject sessionJson)
                {
                    if (loginSessionId is { Length: > 0 }) sessionJson["login_session_id"] = loginSessionId;
                    if (responses.FreshLaunchAuthorization() is { } authorization
                        && await Redeem(authorization) is { } ticket
                        && JsonNode.Parse(ticket)?["data"]?.GetValue<string>() is { Length: > 0 } ticketValue)
                        sessionJson["authnToken"] = ticketValue;
                    sessionJson["authProviderCode"] = "steam";
                    reply = (200, Encoding.UTF8.GetBytes(sessionJson.ToJsonString(PlatformResponses.Plain)));
                }
                else reply = (200, sessionFixture);
            }
            else if (method == "POST" && path == "/local-api-gate/sessions/v1.0/authn_token")
            {
                // The launch code, else the launcher's file (development), else this address's pending launch.
                // A launcher launch must win over the recorded fixture token: the fixture token is a placeholder
                // and is not in auth.game_tickets, so the login port rejects it.
                var launch = code ?? responses.FreshLaunchAuthorization() ?? responses.LaunchAuthorization ?? pairing?.Resolve(context.Connection.RemoteIpAddress);
                if (launch is not null)
                    reply = await Redeem(launch) is { } token ? (200, token) : (401, """{"error":"Launch authorization rejected"}"""u8.ToArray());
                else if (responses.Authn is { } authn) reply = (200, authn);
            }
            // Steam token login (the client's route when the policy says SteamShowOnlySteamLogin): answered with the same login
            // session object as a session lookup (CANDIDATE: the official reply is unrecorded; the Steam ticket in the body is not read).
            else if (method == "POST" && path == "/local-api-gate/sessions/v1.0/login_sessions;token" && responses.SteamLogin is { } steamSession)
            {
                // The token-login reply must carry the game ticket under "authnToken" (the client's parsers
                // sub_147C182E0 / sub_147C3BC20 read exactly that camelCase name) and "authProviderCode"; the SDK then
                // sends that ticket to the login port as its authn_token. The request's authn_token is this host's
                // launch authorization, so redeem it here exactly like the authn_token endpoint does.
                var body = await ReadJson(request);
                var authorization = body?["authn_token"]?.GetValue<string>();
                var ticket = authorization is { Length: 64 } ? await Redeem(authorization) : null;
                if (JsonNode.Parse(steamSession) is JsonObject sessionJson)
                {
                    if (ticket is not null && JsonNode.Parse(ticket)?["data"]?.GetValue<string>() is { Length: > 0 } ticketValue)
                        sessionJson["authnToken"] = ticketValue;
                    sessionJson["authProviderCode"] = "steam";
                    if (sessionJson["login_session_id"] is null && sessionJson["session"]?.GetValue<string>() is { Length: > 0 } sessionValue)
                        sessionJson["login_session_id"] = sessionValue;
                    reply = (200, Encoding.UTF8.GetBytes(sessionJson.ToJsonString(PlatformResponses.Plain)));
                }
                else reply = (200, steamSession);
            }
            else if (method == "POST" && path == "/local-login-api/account/private-id")
            {
                var gpaToken = request.Query["token"].ToString();
                if (gpaToken.Length == 0) gpaToken = null;
                var body = await PlatformLoginApiResponses.PrivateIdBodyAsync(
                    gpaToken, platformAuth, context.Connection.RemoteIpAddress, responses.SessionId ?? BearerAuth(request),
                    null, context.RequestAborted);
                reply = (200, body);
            }
            else if (method == "GET" && path == "/local-api-gate/backup_auth/v1.0/my/auth_types")
            {
                if (platformAuth is { } backup
                    && await backup.ResolveAccountAsync(context.Connection.RemoteIpAddress, responses.SessionId ?? BearerAuth(request), CancellationToken.None) is { } accountId
                    && await backup.AuthTypesAsync(accountId, CancellationToken.None) is { } authTypes)
                    reply = (200, authTypes);
                else reply = (200, PlatformLoginApiResponses.EmptyAuthTypes());
            }
            else if (method == "POST" && path == "/local-api-gate/secondary_auth/v1.0/my/auth;start")
            {
                var body = await ReadJson(request);
                var audience = body?["audience_app_id"]?.GetValue<string>();
                if (platformAuth is { } starter
                    && await starter.ResolveAccountAsync(context.Connection.RemoteIpAddress, responses.SessionId ?? BearerAuth(request), CancellationToken.None) is { } accountId
                    && await starter.StartAsync(accountId, audience, CancellationToken.None) is { } start)
                    reply = (200, start);
                else if (responses.SecondaryStart is { } fixtureStart) reply = (200, fixtureStart);
                else if (platformAuth is not null) reply = (200, PlatformLoginApiResponses.SecondaryAuthNotRegisteredStart());
            }
            else if (method == "POST" && path == "/local-api-gate/secondary_auth/v1.0/my/auth;finish" && platformAuth is { } finisher)
            {
                var body = await ReadJson(request);
                var sessionId = body?["session_id"]?.GetValue<string>();
                var otp = body?["code"]?.GetValue<string>() ?? body?["otp"]?.GetValue<string>()
                    ?? body?["auth_code"]?.GetValue<string>() ?? body?["verification_code"]?.GetValue<string>();
                if (sessionId is not null && await finisher.ResolveAccountAsync(context.Connection.RemoteIpAddress, responses.SessionId ?? BearerAuth(request), CancellationToken.None) is { } accountId
                    && await finisher.FinishAsync(accountId, sessionId, otp, body?["recovery_code"]?.GetValue<string>(), CancellationToken.None) is { } finish)
                {
                    await finisher.RememberClientAsync(context.Connection.RemoteIpAddress, accountId, CancellationToken.None);
                    if (TryJsonTokenShape(finish, "token", out var finishShape))
                        platformLog.LogInformation("secondary_auth finish token shape {Shape}", finishShape);
                    reply = (200, finish);
                }
                else if (responses.SecondaryFinish is { } fixtureFinish) reply = (200, fixtureFinish);
            }
            else if (method == "POST" && path == "/local-api-gate/secondary_auth/v1.0/my/auth;start" && responses.SecondaryStart is { } startOnly) reply = (200, startOnly);
            else if (method == "POST" && path == "/local-api-gate/secondary_auth/v1.0/my/auth;finish" && responses.SecondaryFinish is { } finishOnly) reply = (200, finishOnly);
            else if (method == "GET" && path == "/local-api-gate/geolocations/v1.0/me" && responses.Geolocation is { } geo) reply = (200, geo);
            else if (method == "GET" && responses.Session is { } session && (path == issuedSession || SessionPath().IsMatch(path))) reply = (200, session);
            else if (method == "GET" && path == "/local-api-gate/account/v1.0/me/user_credentials" && responses.UserCredentials is { } credentials) reply = (200, credentials);
            else if (method == "GET" && path == PlatformApiGateResponses.MeCountryPath)
                reply = (200, PlatformApiGateResponses.MeCountry(responses.Geolocation));
            else if (method == "GET" && path == "/local-api-gate/virtual_currency/v2.0/me/balances" && qunaBalance is not null)
            {
                var groupQuery = request.Query["currency_group_id"].FirstOrDefault();
                var groupId = int.TryParse(groupQuery, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : GameSession.QunaBmCurrencyGroupId;
                var balance = groupId == GameSession.MileageCurrencyGroupId
                    ? await qunaBalance.MileageBalanceAsync(
                        context.Connection.RemoteIpAddress,
                        responses.SessionId ?? BearerAuth(request),
                        request.Query["game_account_id"].FirstOrDefault(),
                        context.RequestAborted)
                    : await qunaBalance.BalanceAsync(
                        context.Connection.RemoteIpAddress,
                        responses.SessionId ?? BearerAuth(request),
                        request.Query["game_account_id"].FirstOrDefault(),
                        context.RequestAborted);
                var body = ShopQunaBalanceService.JsonBody(balance, groupId);
                var bodyText = System.Text.Encoding.UTF8.GetString(body);
                platformLog.LogInformation(
                    "virtual_currency balances currency_group_id={CurrencyGroupId} bytes={ByteCount} hex={Hex} body={Body}",
                    groupId, body.Length, Convert.ToHexString(body), bodyText);
                platformLog.LogDebug(
                    "virtual_currency balances currency_group_id={CurrencyGroupId} bytes={ByteCount} body={Body}",
                    groupId, body.Length, bodyText);
                reply = (200, body);
            }
            else if (method == "POST" && path == "/local-api-gate/mobile_warehouse/v1.0/my/items")
                reply = (200, PlatformApiGateResponses.Warehouse(await ReadJson(request), responses.GameAccountId));
            else if (path.StartsWith(PlatformApiGateResponses.StoragePrefix, StringComparison.Ordinal)
                && PlatformApiGateResponses.TryStorage(method, path, method == "GET" ? null : await ReadJson(request), out var storageBody))
                reply = (200, storageBody);            else if (PlatformApiGateResponses.TryReply(method, path, request.Query, platformLog, out var gateBody)) reply = (200, gateBody);
            else if (PlatformLoginApiResponses.TryReply(method, path, out var loginApiBody)) reply = loginApiBody;
            if (reply.Status == 503 && reply.Body.AsSpan().SequenceEqual(NotReady))
                platformLog.LogWarning("Unhandled platform bootstrap request {Method} {Path}", method, path);
            if (requestLog is not null)
            {
                var family = Known.Skip(2).FirstOrDefault(prefix => path == prefix || path.StartsWith(prefix + "/", StringComparison.Ordinal));
                var logPath = family is not null || path.StartsWith("/MobileAppConfigSdk", StringComparison.Ordinal) ? path : "<other>";
                if (path.StartsWith("/local-login-api", StringComparison.Ordinal) || path.StartsWith("/local-login-web", StringComparison.Ordinal))
                    logPath = path;
                string? responseBody = null;
                if (reply.Status == 503 && reply.Body.AsSpan().SequenceEqual(NotReady))
                    responseBody = System.Text.Encoding.UTF8.GetString(reply.Body);
                else if (path.StartsWith("/local-api-gate/", StringComparison.Ordinal) && reply.Status == 200)
                    responseBody = TraceTruncate(System.Text.Encoding.UTF8.GetString(reply.Body), 8000);
                else if (path.StartsWith("/local-api-gate/virtual_currency/", StringComparison.Ordinal) && reply.Status == 200)
                    responseBody = System.Text.Encoding.UTF8.GetString(reply.Body);
                var isMobileAppConfig = path.StartsWith("/MobileAppConfigSdk", StringComparison.Ordinal);
                var entry = JsonSerializer.Serialize(new
                {
                    utc = DateTimeOffset.UtcNow, method, path = logPath,
                    query = path.StartsWith("/local-api-gate", StringComparison.Ordinal) || isMobileAppConfig
                        ? request.QueryString.Value : null,
                    headers = isMobileAppConfig ? CaptureRequestHeaders(request) : null,
                    request_body = path.StartsWith("/local-api-gate", StringComparison.Ordinal) || isMobileAppConfig
                        ? TraceTruncate(requestBody, 8000) : null,
                    route_family = family, launch_code = code is not null, response_status = reply.Status,
                    response_body = responseBody,
                });
                lock (logLock) File.AppendAllText(requestLog, entry + "\n");
            }
            context.Response.StatusCode = reply.Status;
            context.Response.ContentType = "application/json";
            context.Response.Headers.Connection = "close";
            context.Response.ContentLength = reply.Body.Length;
            if (method != "HEAD") await context.Response.Body.WriteAsync(reply.Body);
        }));
    }
}
