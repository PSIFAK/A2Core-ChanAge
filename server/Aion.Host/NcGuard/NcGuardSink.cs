using System.Net;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.Extensions.Logging;
using Aion.Host.Platform;
using Aion.World;

namespace Aion.Host.NcGuard;

public sealed record NcGuardOptions
{
    public int? Port { get; init; }
    public string? FixtureFile { get; init; }
    public string DataDirectory { get; init; } = "research/local";
    public string[] Hosts { get; init; } = [];
    public int BodyCap { get; init; } = 262144;
    public bool RewriteHosts { get; init; }
    public int? DurationSeconds { get; init; }
    public string? StopFile { get; init; }
    /// <summary>Record each request (headers and body) under DataDirectory. Research hosts only; a public host turns it off.</summary>
    public bool Capture { get; init; } = true;
    /// <summary>Listen address (Aion:Network:BindAddress; loopback by default).</summary>
    public string BindAddress { get; init; } = "127.0.0.1";
    /// <summary>HTTP URL where this server publishes its CA CRL; set, the minted leaves carry a CRL
    /// distribution point so strict verifiers (schannel/WinHTTP) can check revocation and accept the chain.</summary>
    public string? CrlDistributionUrl { get; init; }
    /// <summary>How <c>nccr-api.global.nc.com</c> /cr/ is answered on this TLS listener when platform bootstrap is not wired (elevated NCGuard host). Same as <see cref="PlatformOptions.NccrMode"/>.</summary>
    public string? NccrMode { get; init; }
}

/// <summary>Fixture server: no upstream traffic and no trust-store installation (clients accept its own certificates).</summary>
public sealed class NcGuardSink : BackgroundService
{
    private sealed record Rule(string Host, string? Method, string? Path, string[]? Prefixes,
        int Status, string ContentType, byte[] Body);
    private readonly NcGuardOptions options;
    private readonly IHostApplicationLifetime lifetime;
    private readonly ILogger<NcGuardSink> logger;
    private readonly Dictionary<string, X509Certificate2> certificates = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Rule> rules = [];
    private readonly SemaphoreSlim captureLock = new(1);
    private readonly X509Certificate2 authority;
    private readonly byte[]? crlDer;
    /// <summary>The DER-encoded CA CRL (empty revocation list), served over HTTP at CrlDistributionUrl. Null when no CRL URL is configured.</summary>
    public byte[]? CrlDer => crlDer;
    private readonly byte[] hostsBlock;
    private string? hostsPath;
    private int records;
    private readonly DateTimeOffset startedAt = DateTimeOffset.UtcNow;
    private readonly NccrMode nccrMode;
    public string RunDirectory { get; }

    public NcGuardSink(NcGuardOptions options, IHostApplicationLifetime lifetime, ILogger<NcGuardSink> logger)
    {
        this.logger = logger;
        this.options = options = options.Hosts.Length == 0 ? options with { Hosts =
            ["bladnoch.ncsoft.com", "lagavulin.ncsoft.com", "atp-json.ncsoft.com",
             "sdk.gpa.ncsoft.com", "stun.gpa.ncsoft.com", "nccr-api.global.nc.com",
             "lime-frankfurt-p4-api.plaync.com",
             // Official NcPlatform settings/config and login hosts: a Steam-patched client reaches
             // these directly (verified TLS), so the sink mints a certificate and accepts the SNI.
             "mobileappconfig.g.nc.com", "mobileappconfig-ncus.g.nc.com", "api.g.nc.com"] } : options;
        this.lifetime = lifetime;
        nccrMode = PlatformBootstrapEndpoints.ParseNccrMode(options.NccrMode);
        if (options.Port is not (>= 1 and <= 65535) || options.BodyCap is < 0 or > 16777216 ||
            options.DurationSeconds is < 1 or > 86400)
            throw new InvalidDataException("Invalid NCGuard port, capture cap or duration.");
        if (options.Hosts.Length == 0 || options.Hosts.Any(h => Uri.CheckHostName(h) != UriHostNameType.Dns ||
            h.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '.' && c != '-')))
            throw new InvalidDataException("NCGuard hosts must be DNS names.");
        if (options.FixtureFile is { } fixture)
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(fixture));
            foreach (var row in doc.RootElement.GetProperty("rules").EnumerateArray())
            {
                string? Value(string name) => row.TryGetProperty(name, out var value) ? value.GetString() : null;
                var host = Value("host") ?? throw new InvalidDataException("Fixture host missing.");
                if (!options.Hosts.Contains(host, StringComparer.OrdinalIgnoreCase))
                    throw new InvalidDataException("Fixture host is outside the configured hosts.");
                var status = row.TryGetProperty("status", out var code) ? code.GetInt32() : 200;
                var contentType = Value("content_type") ?? "application/json";
                if (status is < 200 or > 599 || contentType.Contains('\r') || contentType.Contains('\n'))
                    throw new InvalidDataException("Invalid fixture response metadata.");
                rules.Add(new(host, Value("method"), Value("path"),
                    row.TryGetProperty("paths", out var paths) ? paths.EnumerateArray().Select(p => p.GetString()!).ToArray() : null,
                    status, contentType, Value("body_base64") is { } encoded ? Convert.FromBase64String(encoded) :
                        Encoding.UTF8.GetBytes(Value("body") ?? "")));
            }
        }
        var dataDir = Path.GetFullPath(options.DataDirectory);
        Directory.CreateDirectory(dataDir);
        RunDirectory = Path.Combine(dataDir, $"tls-mitm-dotnet-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(RunDirectory);
        // Stable CA so the client machine trusts it once (install ca-root.pem into the
        // trusted roots on the client). Reused across restarts; regenerated only if
        // missing or expired. This file is the MITM root and must stay on the LAN.
        authority = LoadOrCreateAuthority(Path.Combine(dataDir, "ca-root.pfx"));
        File.WriteAllText(Path.Combine(dataDir, "ca-root.pem"), authority.ExportCertificatePem());
        File.WriteAllText(Path.Combine(RunDirectory, "ca.pem"), authority.ExportCertificatePem());
        // A CRL lets strict verifiers check revocation; without it schannel hard-fails the TLS handshake
        // (CRYPT_E_NO_REVOCATION_CHECK) before sending any request. The list is empty (nothing revoked).
        X509Extension? crlDistributionPoint = null;
        if (options.CrlDistributionUrl is { } crlUrl)
        {
            crlDer = new CertificateRevocationListBuilder().Build(authority, BigInteger.One,
                DateTimeOffset.UtcNow.AddDays(7), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1, DateTimeOffset.UtcNow.AddMinutes(-5));
            File.WriteAllBytes(Path.Combine(dataDir, "ca-root.crl"), crlDer);
            crlDistributionPoint = CertificateRevocationListBuilder.BuildCrlDistributionPointExtension([crlUrl]);
        }
        foreach (var host in options.Hosts.Append("localhost").Distinct(StringComparer.OrdinalIgnoreCase))
        {
            using var leafKey = RSA.Create(2048);
            var leaf = new CertificateRequest($"CN={host}", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder(); san.AddDnsName(host);
            leaf.CertificateExtensions.Add(san.Build());
            leaf.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            leaf.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
            leaf.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
            leaf.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(authority, true, false));
            if (crlDistributionPoint is not null) leaf.CertificateExtensions.Add(crlDistributionPoint);
            using var signed = leaf.Create(authority, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1), RandomNumberGenerator.GetBytes(16));
            using var withKey = signed.CopyWithPrivateKey(leafKey);
            // Schannel cannot use ephemeral private keys. Default temporary user-key
            // containers are removed on disposal; this does not install a trusted CA.
            certificates[host] = X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pfx), null,
                OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet);
            File.WriteAllText(Path.Combine(RunDirectory, host + ".pem"), signed.ExportCertificatePem());
        }
        var marker = Guid.NewGuid().ToString("N");
        hostsBlock = Encoding.UTF8.GetBytes("\n" + string.Join("\n", options.Hosts.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(h => $"127.0.0.1 {h} # aion-ncguard-{marker}")) + "\n");
        State("prepared");
    }

    private static X509Certificate2 LoadOrCreateAuthority(string pfxPath)
    {
        if (File.Exists(pfxPath))
        {
            try
            {
                var existing = X509CertificateLoader.LoadPkcs12(File.ReadAllBytes(pfxPath), null,
                    OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet);
                var usage = existing.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault();
                if (existing.HasPrivateKey && existing.NotAfter > DateTime.UtcNow.AddDays(1)
                    && usage is not null && usage.KeyUsages.HasFlag(X509KeyUsageFlags.CrlSign))
                    return existing;
                existing.Dispose();
            }
            catch (CryptographicException) { /* regenerate on unreadable CA */ }
        }
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=AionResearch loopback CA", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(5));
        var pfx = created.Export(X509ContentType.Pfx);
        var tmp = pfxPath + ".tmp";
        File.WriteAllBytes(tmp, pfx);
        File.Move(tmp, pfxPath, true);
        return X509CertificateLoader.LoadPkcs12(pfx, null,
            OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet);
    }

    public void Configure(KestrelServerOptions server) => server.Listen(IPAddress.Parse(options.BindAddress), options.Port!.Value, listener =>
    {
        // HTTP/1.1 only: the 2.0.13 mobileappconfig client aborts when the sink negotiates h2.
        listener.Protocols = HttpProtocols.Http1;
        NcGuardTlsTapMiddleware.Use(listener, logger);
        listener.Use(next => async context =>
        {
            var sni = context.Features.Get<ITlsHandshakeFeature>()?.HostName;
            var remote = context.RemoteEndPoint;
            var started = DateTimeOffset.UtcNow;
            try
            {
                await next(context);
                var tlsSni = context.Items.TryGetValue("ncguard.tls.sni", out var sniItem) ? sniItem as string : sni;
                var tlsCert = context.Items.TryGetValue("ncguard.tls.cert", out var certItem) ? certItem as string : null;
                var alpn = NcGuardTlsFeatureAccess.AlpnText(context.Features);
                if (context.Items.TryGetValue("ncguard.http", out var seen) && seen is true)
                    logger.LogInformation("NCGuard TLS handshake succeeded SNI={Sni} Remote={Remote}", sni ?? "(none)", remote);
                else
                {
                    logger.LogWarning(
                        "NCGuard TLS closed without a completed HTTP exchange SNI={Sni} Cert={Cert} Remote={Remote} ElapsedMs={ElapsedMs} Protocol={Protocol} ALPN={Alpn}",
                        tlsSni ?? "(none)", tlsCert ?? "(unknown)", remote, (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds,
                        NcGuardTlsFeatureAccess.HttpProtocol(context.Features), alpn);
                }
            }
            catch (Exception error)
            {
                var httpCompleted = context.Items.TryGetValue("ncguard.http", out var seen) && seen is true;
                if (httpCompleted)
                    logger.LogWarning(error, "NCGuard connection failed after HTTP SNI={Sni} Remote={Remote}", sni ?? "(none)", remote);
                else if (context.Features.Get<ITlsHandshakeFeature>() is not null)
                    logger.LogWarning(error, "NCGuard TLS/HTTP aborted before exchange SNI={Sni} Remote={Remote} ElapsedMs={ElapsedMs}",
                        sni ?? "(none)", remote, (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds);
                else
                    logger.LogWarning(error, "NCGuard TLS handshake failed SNI={Sni} Remote={Remote}", sni ?? "(none)", remote);
                if (!httpCompleted && NcGuardTlsFeatureAccess.IsBenignConnectionAbort(error))
                    return;
                throw;
            }
        });
        listener.UseHttps(https =>
        {
            https.ServerCertificateSelector = (context, name) =>
            {
                var certName = name is not null && certificates.TryGetValue(name, out var cert) ? name : "localhost-fallback";
                if (context?.Items is { } items)
                {
                    items["ncguard.tls.sni"] = name;
                    items["ncguard.tls.cert"] = certName;
                }
                if (name is not null && certificates.TryGetValue(name, out cert))
                {
                    logger.LogInformation("NCGuard TLS SNI requested {Sni} cert={Cert}", name, name);
                    return cert;
                }
                logger.LogInformation("NCGuard TLS SNI requested {Sni} cert={Cert}", name ?? "(none)", certName);
                return certificates["localhost"];
            };
        });
    });

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (options.RewriteHosts)
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Automatic hosts changes require Windows.");
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts");
            var original = File.ReadAllBytes(path);
            File.WriteAllBytes(Path.Combine(RunDirectory, "hosts-before.bin"), original);
            File.WriteAllBytes(Path.Combine(RunDirectory, "hosts-block.bin"), hostsBlock);
            File.WriteAllBytes(path, [.. original, .. hostsBlock]);
            hostsPath = path;
        }
        lifetime.ApplicationStarted.Register(() => State("running"));
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var started = DateTimeOffset.UtcNow;
        var processStarted = NcGuardStopFile.ProcessStartedAt();
        if (options.StopFile is { } path)
            NcGuardStopFile.ClearStale(path, processStarted);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                if ((options.DurationSeconds is { } seconds && (DateTimeOffset.UtcNow - started).TotalSeconds >= seconds) ||
                    NcGuardStopFile.IsRequested(options.StopFile, processStarted))
                { lifetime.StopApplication(); return; }
                await Task.Delay(250, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    public async Task HandleAsync(HttpContext context)
    {
        var began = DateTimeOffset.UtcNow;
        // Route by TLS SNI, like the Python sink. Host headers cannot select another host's fixture.
        var sni = context.Features.Get<ITlsHandshakeFeature>()?.HostName;
        var host = sni is not null && certificates.ContainsKey(sni) ? sni.ToLowerInvariant() : "default";
        var target = context.Features.Get<IHttpRequestFeature>()?.RawTarget ?? context.Request.Path + context.Request.QueryString;
        var rule = rules.FirstOrDefault(r => string.Equals(r.Host, host, StringComparison.OrdinalIgnoreCase) &&
            (r.Method is null || r.Method == context.Request.Method) && (r.Path is null || r.Path == target) &&
            (r.Prefixes is null || r.Prefixes.Any(p => target.StartsWith(p, StringComparison.Ordinal))));
        var limit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = null;
        using var body = new MemoryStream();
        var buffer = new byte[8192]; long received = 0; int count;
        while ((count = await context.Request.Body.ReadAsync(buffer, context.RequestAborted)) != 0)
        {
            received += count;
            body.Write(buffer, 0, Math.Min(count, options.BodyCap - (int)body.Length));
        }
        var bytes = body.ToArray();
        byte[] response;
        int status;
        string? contentTypeOverride = null;
        var pathOnly = PathOnly(target);
        context.Items["ncguard.http"] = true;
        // Fixture rules always beat OAuth builtins and <see cref="NcGuardBuiltinResponses"/> (builtins are last-resort fallbacks only).
        if (rule is not null)
        {
            response = rule.Body;
            status = rule.Status;
        }
        else if (host is "lagavulin.ncsoft.com" or "atp-json.ncsoft.com"
            && context.Request.Method == "GET"
            && (pathOnly.EndsWith("/def.ec", StringComparison.Ordinal) || pathOnly.EndsWith("/def.ec.key", StringComparison.Ordinal))
            && rules.FirstOrDefault(r => r.Path is { } p
                && (p.EndsWith("/def.ec", StringComparison.Ordinal) || p.EndsWith("/def.ec.key", StringComparison.Ordinal))) is { } settingsKeyRule)
        {
            // The settings-server key path carries a per-launch GUID (the fixture holds the captured Steam-mode one);
            // serve the same captured key to any GUID so a non-Steam launch passes the Settings Server fetch.
            response = settingsKeyRule.Body;
            status = settingsKeyRule.Status;
            contentTypeOverride = settingsKeyRule.ContentType;
            logger.LogInformation("NCGuard settings key served for {Host} {Path} from the fixture rule {RulePath}",
                host, pathOnly, settingsKeyRule.Path);
        }
        else if (string.Equals(host, "nccr-api.global.nc.com", StringComparison.OrdinalIgnoreCase)
            && pathOnly.StartsWith("/cr/", StringComparison.Ordinal)
            && context.Request.Method is "GET" or "POST" or "HEAD")
        {
            var nccr = PlatformBootstrapEndpoints.NccrReply(nccrMode, pathOnly);
            status = nccr.Status;
            contentTypeOverride = nccr.ContentType;
            response = nccr.Body;
            if (status != 200)
                logger.LogWarning("NCGuard NCCR {Method} {Path} -> {Status} mode={Mode}", context.Request.Method, pathOnly, status, nccrMode);
        }
        else if (GpaOAuthTokens.IsOAuthTokenPath(host, context.Request.Method, pathOnly))
        {
            var grantType = GpaOAuthTokens.ParseGrantType(bytes);
            response = GpaOAuthTokens.TokenResponse(DateTimeOffset.UtcNow, grantType, bytes);
            status = 200;
            contentTypeOverride = "application/json";
        }
        else if (NcGuardBuiltinResponses.TryReply(host, context.Request.Method, pathOnly, out var builtIn, out contentTypeOverride))
        {
            response = builtIn;
            status = 200;
        }
        else
        {
            response = "loopback-mitm: not answered\n"u8.ToArray();
            status = 404;
            if (NcGuardBuiltinResponses.IsTrackedHost(host))
                logger.LogWarning("Unhandled NCGuard request host={Host} {Method} {Path}", host, context.Request.Method, PathOnly(target));
        }
        if (!options.Capture)
            Interlocked.Increment(ref records);
        else
        {
            await captureLock.WaitAsync(context.RequestAborted);
            try
            {
                var bodyPath = Path.Combine(RunDirectory, "request-bodies.bin");
                await using var output = new FileStream(bodyPath, FileMode.Append, FileAccess.Write, FileShare.Read);
                var offset = output.Position;
                await output.WriteAsync(bytes, context.RequestAborted);
                await output.FlushAsync(context.RequestAborted);
                var record = new { n = ++records, utc = DateTimeOffset.UtcNow, host, method = context.Request.Method,
                    path = target, request_line = $"{context.Request.Method} {target} {context.Request.Protocol}",
                    headers = context.Request.Headers.SelectMany(h => h.Value.Select(v => new[] { h.Key, v })).ToArray(),
                    body_offset = offset, body_len = bytes.Length, received_body_len = received, truncated = received > bytes.Length,
                    body_sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)), response_status = status, response_bytes = response.Length };
                await File.AppendAllTextAsync(Path.Combine(RunDirectory, "mitm-records.jsonl"), JsonSerializer.Serialize(record) + "\n", context.RequestAborted);
            }
            finally { captureLock.Release(); }
        }
        var elapsedMs = (long)(DateTimeOffset.UtcNow - began).TotalMilliseconds;
        LogRequest(host, context.Request.Method, pathOnly, context.Request.Protocol, bytes.Length, status, response.Length,
            elapsedMs,
            string.Equals(host, "sdk.gpa.ncsoft.com", StringComparison.OrdinalIgnoreCase) ? GpaOAuthTokens.ParseGrantType(bytes) : null);
        await Respond(context, rule, status, response, contentTypeOverride);
    }

    void LogRequest(string host, string method, string path, string protocol, int requestBytes, int status, int responseBytes,
        long elapsedMs, string? grantType)
    {
        if (string.Equals(host, "sdk.gpa.ncsoft.com", StringComparison.OrdinalIgnoreCase))
            logger.LogInformation(
                "NCGuard sink host={Host} {Method} {Path} grant={Grant} proto={Protocol} req={RequestBytes}B status={Status} resp={ResponseBytes}B elapsedMs={ElapsedMs}",
                host, method, path, grantType ?? "(none)", protocol, requestBytes, status, responseBytes, elapsedMs);
        else
            logger.LogInformation(
                "NCGuard sink host={Host} {Method} {Path} proto={Protocol} req={RequestBytes}B status={Status} resp={ResponseBytes}B elapsedMs={ElapsedMs}",
                host, method, path, protocol, requestBytes, status, responseBytes, elapsedMs);
        if (PlaytestDebug.Sink is not { Actions: true }) return;
        PlaytestDebug.Action("ncguard_http",
            ("host", host),
            ("method", method),
            ("path", path),
            ("protocol", protocol),
            ("grant_type", grantType),
            ("request_bytes", requestBytes),
            ("response_status", status),
            ("response_bytes", responseBytes),
            ("elapsed_ms", elapsedMs));
    }

    static string PathOnly(string target)
    {
        var q = target.IndexOf('?');
        return q >= 0 ? target[..q] : target;
    }

    private static async Task Respond(HttpContext context, Rule? rule, int status, byte[] response, string? contentTypeOverride = null)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = contentTypeOverride ?? rule?.ContentType ?? "text/plain";
        context.Response.ContentLength = response.Length;
        await context.Response.Body.WriteAsync(response, context.RequestAborted);
    }

    private void State(string status) => File.WriteAllText(Path.Combine(RunDirectory, "state.json"),
        JsonSerializer.Serialize(new { status, utc = DateTimeOffset.UtcNow, port = options.Port, hosts = options.Hosts,
            started_utc = startedAt, finished_utc = status == "finished" ? (DateTimeOffset?)DateTimeOffset.UtcNow : null,
            hosts_file_applied = hostsPath is not null, respond = options.FixtureFile is not null, body_cap = options.BodyCap, records }));

    private void RestoreHosts()
    {
        if (hostsPath is not { } path) return;
        var current = File.ReadAllBytes(path);
        var at = current.AsSpan().IndexOf(hostsBlock);
        if (at < 0) throw new IOException($"NCGuard hosts block changed; inspect {RunDirectory} before restoring.");
        File.WriteAllBytes(path, [.. current.AsSpan(0, at), .. current.AsSpan(at + hostsBlock.Length)]);
        hostsPath = null;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        try { await base.StopAsync(cancellationToken); }
        finally { RestoreHosts(); State("finished"); }
    }
    public override void Dispose()
    {
        RestoreHosts();
        foreach (var cert in certificates.Values) cert.Dispose();
        authority.Dispose();
        base.Dispose();
    }
}
