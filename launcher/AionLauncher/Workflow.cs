using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aion.Core;
using Aion.Launcher;
using Microsoft.Win32;

namespace AionLauncher;

sealed class LauncherException(string message) : Exception(message);

/// <summary>Where the supported client build can come from on this PC.</summary>
sealed record ClientSource(string Folder, ClientFiles.Mode Mode, string Description);

/// <summary>Setup and play on one saved server, without UI: the form shows status and progress.</summary>
sealed class Workflow(ServerEntry server, LauncherSettings settings)
{
    public SupportedBuild Build { get; private set; } = SupportedBuild.Embedded;
    public LauncherConfig Config => server.Config;
    LauncherConfig config => server.Config;
    public ServerEntry Profile => server;
    public LauncherSettings Settings => settings;
    public AccountClient Account { get; } = new(server.Config);
    public ClientVersion Version { get; private set; } = ClientVersions.Selected(server.Config, server.SelectedClientVersion);
    public string? GameFolder { get; private set; }

    ClientCopy Copy => settings.Copy(Build.Fingerprint);
    public string? InstallFolder => settings.Copies.TryGetValue(Build.Fingerprint, out var copy) ? copy.Folder : null;
    public IEnumerable<string> AllCopies => settings.Copies.Values.Select(c => c.Folder).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The chosen client is there to start: the private copy of <see cref="Build"/>, or for the Steam version the
    /// player's Steam copy (any build; it is never checked against the reference or copied).
    /// </summary>
    public bool Installed => Version.IsSteam
        ? ClientVersions.SteamReady(Version, config, FindSteam(), Build.Executable)
        : InstallFolder is { } folder && File.Exists(Path.Combine(folder, Build.Executable));

    /// <summary>The server's Steam version, when it offers one and the player's Steam copy is there.</summary>
    public ClientVersion? SteamAlternative => ClientVersions.SteamAlternative(config, FindSteam(), Build.Executable);

    public static SteamInstall? FindSteam()
    {
        var path = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
        return path is not null && Directory.Exists(path) ? new SteamInstall(Path.GetFullPath(path)) : null;
    }

    public async Task PrepareAsync(CancellationToken ct)
    {
        try
        {
            if (await Account.ServerConfigAsync(ct) is { } reply)
            {
                server.Config = ServerSetup.Apply(server.Config, new Uri(server.Config.AccountUrl), reply, null);
                Version = ClientVersions.Selected(server.Config, server.SelectedClientVersion);
                settings.Save();
            }
        }
        catch (Exception error) when (error is AccountException or InvalidDataException or System.Text.Json.JsonException) { }
        Build = await BuildForAsync(Version, ct);
    }

    async Task<SupportedBuild> BuildForAsync(ClientVersion version, CancellationToken ct)
    {
        if (version.IsSteam || version.Build is not { Length: > 0 } fingerprint
            || fingerprint.Equals(SupportedBuild.Embedded.Fingerprint, StringComparison.OrdinalIgnoreCase))
            return SupportedBuild.Embedded;
        var cached = Path.Combine(LauncherSettings.BuildsFolder, fingerprint.ToLowerInvariant() + ".json");
        if (File.Exists(cached))
            try { return SupportedBuild.Parse(await File.ReadAllBytesAsync(cached, ct), fingerprint); }
            catch (Exception error) when (error is InvalidDataException or System.Text.Json.JsonException) { File.Delete(cached); }
        var (build, json) = await Account.BuildReferenceAsync(fingerprint, ct);
        Directory.CreateDirectory(LauncherSettings.BuildsFolder);
        await File.WriteAllBytesAsync(cached, json, ct);
        return build;
    }

    public async Task ChooseVersionAsync(ClientVersion version, CancellationToken ct)
    {
        Build = await BuildForAsync(version, ct);
        Version = version;
        server.SelectedClientVersion = version.Id;
        settings.Save();
    }

    public string TargetFor(string source)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var root = ClientFiles.SameVolume(source, local)
            ? Path.Combine(local, "A2CorePrivate")
            : Path.Combine(Path.GetPathRoot(Path.GetFullPath(source))!, "A2CorePrivate");
        return Path.Combine(root, CopyName);
    }

    string CopyName => Build.Fingerprint.Equals(SupportedBuild.Embedded.Fingerprint, StringComparison.OrdinalIgnoreCase)
        ? "AION2"
        : "AION2-" + Build.Fingerprint[..12];

    /// <summary>The game version the server runs, for the player, or null when the server names none.</summary>
    public string? GameVersionText => string.IsNullOrWhiteSpace(Version.Name) ? null : Version.Name;

    /// <summary>Whether <paramref name="folder"/>'s drive has room for what is still to download.</summary>
    public bool HasRoom(string folder) => FreeBytes(folder) > StillNeeded(folder) + DownloadReserveBytes;

    /// <summary>
    /// The player picked where to download (before a download starts): a folder named for the copy is made inside it.
    /// A started download stays where it is, its files are there.
    /// </summary>
    public void ChooseDownloadFolder(string parent)
    {
        settings.DownloadChoice = Path.Combine(Path.GetFullPath(parent), CopyName);
        settings.DownloadChoiceBuild = Build.Fingerprint;
        settings.Save();
    }

    public static long FreeBytes(string folder) => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace;

    public async Task<ClientSource?> FindSourceAsync(SteamInstall steam)
    {
        if (steam.FindApp() is { } app && (app.Manifest == Build.ManifestId || (await ClientFiles.CheckAsync(app.Folder, Build, CheckLevel.Sizes)).Ok))
        {
            var mode = ClientFiles.SameVolume(app.Folder, TargetFor(app.Folder)) ? ClientFiles.Mode.HardLink : ClientFiles.Mode.Copy;
            if (mode == ClientFiles.Mode.HardLink || FreeBytes(TargetFor(app.Folder)) > Build.TotalBytes)
                return new(app.Folder, mode, app.Manifest == Build.ManifestId ? LauncherLoc.SteamSourceInstall : LauncherLoc.SteamSourceInstallSizes);
        }
        return null;
    }

    public long StillNeeded(string folder) => Build.TotalBytes - (Directory.Exists(folder) ? ClientFiles.PresentBytes(folder, Build) : 0);

    public const long DownloadReserveBytes = 2L << 30;

    public void EnsureDownloadSpace(string folder)
    {
        var needed = StillNeeded(folder) + DownloadReserveBytes;
        if (FreeBytes(folder) < needed)
            throw new LauncherException(LauncherLoc.ErrNotEnoughSpace(Path.GetPathRoot(Path.GetFullPath(folder))!, $"{needed / 1e9:0.#}", $"{StillNeeded(folder) / 1e9:0.#}"));
    }

    /// <summary>
    /// Where the download goes: the folder of an interrupted download, else the folder the player chose, else %LOCALAPPDATA%
    /// on the system drive when it has room, else &lt;drive&gt;:\A2CorePrivate on the fixed drive with the most free space.
    /// Null when no drive has room.
    /// </summary>
    public string? DownloadFolder()
    {
        if (settings.DownloadFolder is { } previous && Build.Fingerprint.Equals(settings.DownloadBuild, StringComparison.OrdinalIgnoreCase)) return previous;
        if (settings.DownloadChoice is { } chosen && Build.Fingerprint.Equals(settings.DownloadChoiceBuild, StringComparison.OrdinalIgnoreCase)) return chosen;
        var local = TargetFor(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        if (FreeBytes(local) > StillNeeded(local) + DownloadReserveBytes) return local;
        var best = DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
            .OrderByDescending(d => d.AvailableFreeSpace).FirstOrDefault();
        return best is not null && best.AvailableFreeSpace > StillNeeded(Path.Combine(best.RootDirectory.FullName, "A2CorePrivate", CopyName)) + DownloadReserveBytes
            ? Path.Combine(best.RootDirectory.FullName, "A2CorePrivate", CopyName) : null;
    }

    public async Task<string> DownloadAsync(Action<string> qrCode, IProgress<SteamDownload.Status> progress, CancellationToken ct) =>
        await DownloadAsync(DownloadFolder() ?? throw new LauncherException(LauncherLoc.ErrNoDriveSpace(Build.TotalBytes / 1e9)),
            null, qrCode, progress, ct);

    public async Task<string> DownloadAsync(string folder, IReadOnlySet<string>? onlyPaths, Action<string> qrCode, IProgress<SteamDownload.Status> progress, CancellationToken ct)
    {
        EnsureDownloadSpace(folder);
        settings.DownloadFolder = folder;
        settings.DownloadBuild = Build.Fingerprint;
        settings.Save();
        using var steam = new SteamDownload();
        steam.QrCode += qrCode;
        var signIn = await steam.SignInAsync(settings.SteamSignIn(), ct);
        settings.SetSteamSignIn(signIn);
        settings.Save();
        await steam.DownloadAsync(Build, folder, progress, ct, onlyPaths);
        return folder;
    }

    public async Task InstallAsync(ClientSource source, Action<string> status, IProgress<(long, long)> progress, CancellationToken ct)
    {
        var target = TargetFor(source.Folder);
        Directory.CreateDirectory(target);
        status(source.Mode == ClientFiles.Mode.HardLink ? LauncherLoc.StatusLinkingSteam : LauncherLoc.StatusCopyingSteam);
        await ClientFiles.PlaceAsync(source.Folder, target, Build, source.Mode, progress, ct);
        status(LauncherLoc.StatusCheckingGameFiles);
        var check = await ClientFiles.CheckAsync(target, Build, CheckLevel.Quick, progress, ct);
        if (!check.Ok) throw new LauncherException(LauncherLoc.ErrInstallMismatch(check.Problem!));
        await FinishAsync(target, status);
    }

    public async Task AdoptAsync(string folder, Action<string> status, IProgress<(long, long)> progress, CancellationToken ct)
    {
        folder = ClientFiles.ResolveGameFolder(folder, Build)
            ?? throw new LauncherException(LauncherLoc.ErrNoGameFolder);
        status(LauncherLoc.StatusCheckingGameFiles);
        var check = await ClientFiles.CheckAsync(folder, Build, CheckLevel.Quick, progress, ct);
        if (!check.Ok) throw new LauncherException(LauncherLoc.ErrWrongVersion(check.Problem!));
        await FinishAsync(Path.GetFullPath(folder), status);
    }

    public async Task ImportExistingAsync(string pickedFolder, bool useInPlace, Action<string> qrCode, Action<string> status,
        IProgress<SteamDownload.Status> downloadProgress, IProgress<(long, long)> checkProgress, CancellationToken ct)
    {
        var source = ClientFiles.ResolveGameFolder(pickedFolder, Build)
            ?? throw new LauncherException(LauncherLoc.ErrNoGameFolder);
        status(LauncherLoc.StatusCheckingMatches);
        var survey = await ClientFiles.SurveyAsync(source, Build, ct);
        if (survey.Complete)
        {
            await AdoptAsync(source, status, checkProgress, ct);
            return;
        }
        var target = useInPlace ? source : TargetFor(source);
        if (!useInPlace)
        {
            Directory.CreateDirectory(target);
            var mode = ClientFiles.SameVolume(source, target) ? ClientFiles.Mode.HardLink : ClientFiles.Mode.Copy;
            status(mode == ClientFiles.Mode.HardLink ? LauncherLoc.StatusLinkingMatching : LauncherLoc.StatusCopyingMatching);
            await ClientFiles.PlaceMatchingAsync(source, target, Build, mode, checkProgress, ct);
            survey = await ClientFiles.SurveyAsync(target, Build, ct);
            if (survey.Complete)
            {
                await FinishAsync(target, status);
                return;
            }
        }
        EnsureDownloadSpace(target);
        settings.DownloadFolder = target;
        settings.DownloadBuild = Build.Fingerprint;
        settings.Save();
        status(LauncherLoc.StatusDownloadingMissing(survey.ToDownload.Count, survey.StillNeeded(Build) / 1e9));
        await DownloadAsync(target, survey.ToDownload.ToHashSet(StringComparer.OrdinalIgnoreCase), qrCode, downloadProgress, ct);
        var after = await ClientFiles.CheckAsync(target, Build, CheckLevel.Quick, checkProgress, ct);
        if (!after.Ok) throw new LauncherException(LauncherLoc.ErrStillMismatch(after.Problem!));
        TryDelete(Path.Combine(target, SteamDownload.StateFile));
        await FinishAsync(target, status);
    }

    static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { } }

    async Task FinishAsync(string folder, Action<string> status)
    {
        status(LauncherLoc.StatusAllowFirewall);
        if (!await Elevated.RunAsync("--setup-firewall", folder, config.ServerAddress))
            throw new LauncherException(LauncherLoc.ErrFirewallDeclined);
        Copy.Folder = folder;
        Copy.VerifiedStamp = QuickStamp(folder);
        Copy.FirewallAddress = config.ServerAddress;
        settings.DownloadFolder = null;
        settings.DownloadBuild = null;
        settings.DownloadChoice = null;
        settings.DownloadChoiceBuild = null;
        settings.SetSteamSignIn(null);
        settings.Save();
    }

    public static bool FirewallRulesPresent()
    {
        using var process = Process.Start(new ProcessStartInfo("netsh", $"advfirewall firewall show rule name=\"{FirewallRules.RuleName}\"")
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0;
    }

    public async Task<bool> RepairFirewallAsync()
    {
        // The Steam copy has no rules (they would block the official game too), and with it alone there is no private copy.
        if (InstallFolder is not { } folder)
            throw new LauncherException(Version.IsSteam
                ? LauncherLoc.ErrNoPrivateCopyForFirewall
                : LauncherLoc.ErrGameNotInstalled);
        if (!await Elevated.RunAsync("--setup-firewall", folder, config.ServerAddress)) return false;
        Copy.FirewallAddress = config.ServerAddress;
        settings.Save();
        return true;
    }

    public async Task<Process> PlayAsync(SteamInstall? steam, Action<string> status, IProgress<(long, long)> progress, CancellationToken ct)
    {
        LauncherDiagnostics.Write("play", "begin");
        var version = Version;
        var token = config.TokenLaunchEnabled;
        var folder = version.IsSteam
            ? ClientVersions.SteamFolder(version, config, steam) ?? throw new LauncherException(LauncherLoc.ErrSteamCopyMissing)
            : version.ClientPath ?? InstallFolder ?? throw new LauncherException(LauncherLoc.ErrGameNotInstalled);
        LogPlayContext(version, folder, steam);
        var includeConfigHosts = RedirectHostSelection.IncludeConfigHosts(version, config);
        if (Elevated.GameRunning(folder)) throw new LauncherException(LauncherLoc.ErrGameAlreadyRunning);
        GameFolder = folder;

        if (!token)
        {
            if (Process.GetProcessesByName("steam").Length == 0)
            {
                status(LauncherLoc.StatusStartingSteam);
                Process.Start(new ProcessStartInfo("steam://open/main") { UseShellExecute = true });
                for (var i = 0; i < 60 && Process.GetProcessesByName("steam").Length == 0; i++) await Task.Delay(1000, ct);
                await Task.Delay(5000, ct);
            }

            if (!version.IsSteam)
            {
                status(LauncherLoc.StatusCheckingGameFiles);
                var sizes = await ClientFiles.CheckAsync(folder, Build, CheckLevel.Sizes, null, ct);
                if (!sizes.Ok) throw new LauncherException(LauncherLoc.ErrGameFilesChanged(sizes.Problem!));
                var stamp = QuickStamp(folder);
                if (stamp != Copy.VerifiedStamp)
                {
                    var quick = await ClientFiles.CheckAsync(folder, Build, CheckLevel.Quick, progress, ct);
                    if (!quick.Ok) throw new LauncherException(LauncherLoc.ErrGameFilesChangedUninstall(quick.Problem!));
                    Copy.VerifiedStamp = stamp;
                    settings.Save();
                }
                if (!FirewallRulesPresent() || Copy.FirewallAddress != config.ServerAddress)
                {
                    status(Copy.FirewallAddress is { } other && other != config.ServerAddress
                        ? LauncherLoc.StatusRepaintFirewall : LauncherLoc.StatusRestoringFirewall);
                    if (!await RepairFirewallAsync()) throw new LauncherException(LauncherLoc.ErrFirewallMissing);
                }
            }
        }
        else
        {
            // The token launch needs the selected account: its launch authorization becomes the client's -authnToken.
            if (server.Session() is not { } kept || !await Account.ResumeAsync(kept, ct))
                throw new LauncherException(LauncherLoc.ErrSignInToPlay);
            LauncherDiagnostics.Write("token-launch", "account " + (server.Username ?? "?") + " session resumed");
        }

        var executable = Build.Executable;
        var arguments = Array.Empty<string>();
        if (steam is not null)
        {
            var app = AppInfo.Read(await File.ReadAllBytesAsync(steam.AppInfoPath, ct), SteamInstall.AppId);
            var (steamExecutable, steamArguments) = AppInfo.LaunchArguments(app, config.SavedDirSuffix);
            if (!steamExecutable.Equals(Build.Executable, StringComparison.OrdinalIgnoreCase))
                throw new LauncherException(LauncherLoc.ErrSteamLaunchChanged);
            executable = steamExecutable;
            arguments = ClientVersions.Arguments(steamArguments, version);
        }
        else if (!token)
        {
            throw new LauncherException(LauncherLoc.ErrSteamCopyMissing);
        }

        status(LauncherLoc.StatusGettingLaunchCode);
        AccountClient.Launch launch;
        try
        {
            launch = await Account.AuthorizeLaunchAsync(ct);
            LauncherDiagnostics.Write("launch-pairing", $"ok authorization_len={launch.Authorization.Length} redeem_url={config.BootstrapUrl(launch.Authorization)}");
        }
        catch (Exception error)
        {
            LauncherDiagnostics.Write("launch-pairing", "failed " + error.Message);
            LauncherDiagnostics.SetRedirectResult(false, "launch pairing failed", error.Message);
            throw;
        }
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (token)
        {
            arguments = ClientVersions.TokenArguments(config.SavedDirSuffix, launch.Authorization, version);
            WriteTokenLaunchFiles(localAppData, launch.Authorization);
        }
        else
        {
            var bootstrapUrl = config.BootstrapUrl(launch.Authorization);
            var suffixIni = GamePlatformIni.PathFor(localAppData, config.SavedDirSuffix);
            GamePlatformIni.Write(suffixIni, bootstrapUrl);
            if (config.WriteDefaultSavedIniEnabled)
            {
                var defaultIni = GamePlatformIni.DefaultPathFor(localAppData);
                GamePlatformIni.Write(defaultIni, bootstrapUrl);
                DnsInject.Log($"wrote GamePlatform.ini to {suffixIni} and default Saved {defaultIni}");
            }
            else DnsInject.Log($"wrote GamePlatform.ini to {suffixIni}");
        }

        if (!version.IsSteam)
        {
            LauncherDiagnostics.Write("patch", $"client_paks enabled={settings.AllowClientPatchPaks}");
            ClientPatchSupport.DeployIfEnabled(folder, settings.AllowClientPatchPaks);
        }
        else if (settings.AllowClientPatchPaks && !token)
        {
            LauncherDiagnostics.Write("patch", "skipped on Steam copy");
            status(LauncherLoc.StatusPatchNotOnSteam);
        }

        // A Steam copy is normally started by Steam: -applaunch gives the client a fresh platform ticket (-lp).
        // The token launch drives the same login through the platform instead (see the direct start below).
        if (!token && version.IsSteam)
        {
            LauncherDiagnostics.Write("launch-path", "steam -applaunch (DNS inject not used; hosts session only)");
            LauncherDiagnostics.Write("redirect", $"steam config_hosts={includeConfigHosts} (json={config.RedirectConfigHostsEnabled} auto=true)");
            LauncherDiagnostics.LogHostRedirectPlan("redirect-map", config.Server, includeConfigHosts);
            status(LauncherLoc.StatusPointingHosts);
            var hostsOk = await EnsureHostsSessionAsync(folder, status, includeConfigHosts, ct);
            if (!hostsOk)
            {
                LauncherDiagnostics.SetRedirectResult(false, "hosts redirect skipped or not applied",
                    LauncherDiagnostics.LastUserFacingRedirectMessage ?? LauncherLoc.ErrRedirectHostsMissing);
            }
            status(LauncherLoc.StatusStartingGame);
            var steamExe = Path.Combine(steam?.Root ?? throw new LauncherException(LauncherLoc.ErrSteamCopyMissing), "steam.exe");
            if (!File.Exists(steamExe)) throw new LauncherException(LauncherLoc.ErrSteamCopyMissing);
            var startedAt = DateTime.Now;
            var launchArgs = $"-applaunch {SteamInstall.AppId}";
            DnsInject.Log($"steam launch: \"{steamExe}\" {launchArgs}");
            LauncherDiagnostics.Write("process", $"start steam.exe args={launchArgs} direct=false");
            Process.Start(new ProcessStartInfo(steamExe, launchArgs) { UseShellExecute = true });
            for (var attempt = 0; attempt < 240; attempt++)
            {
                await Task.Delay(500, ct);
                foreach (var process in Process.GetProcessesByName("AION2"))
                {
                    try
                    {
                        if (process.StartTime < startedAt) continue;
                        var path = process.MainModule?.FileName;
                        if (path is not null && path.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
                        {
                            DnsInject.Log($"steam launch started {path}");
                            LauncherDiagnostics.Write("process", $"game pid={process.Id} path={path} via=steam");
                            FinalizeRedirectSummary(version.IsSteam, hostsOk, injected: false);
                            return process;
                        }
                    }
                    catch (Exception) { }
                }
            }
            LauncherDiagnostics.SetRedirectResult(false, "game process not detected");
            throw new LauncherException(LauncherLoc.ErrGameDidNotStart);
        }

        status(LauncherLoc.StatusStartingGame);
        var exe = Path.Combine(folder, executable.Replace('/', '\\'));
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        var expectedSuffix = "-saveddirsuffix=" + config.SavedDirSuffix;
        var hasSavedDirSuffix = arguments.Any(a => a.Equals(expectedSuffix, StringComparison.OrdinalIgnoreCase));
        DnsInject.Log($"game command line: \"{exe}\" {string.Join(" ", arguments)}; saveddirsuffix present={hasSavedDirSuffix} expected={expectedSuffix}");

        var redirectMode = RedirectModeSelection.Resolve(settings.RedirectMode, config);
        LauncherDiagnostics.Write("redirect", $"mode={redirectMode} config_hosts={includeConfigHosts} (json={config.RedirectConfigHostsEnabled} auto={version.IsSteam}) target={config.ServerAddress}");
        LauncherDiagnostics.LogHostRedirectPlan("redirect-map", config.Server, includeConfigHosts);
        if (!token && RedirectModeSelection.PreferInject(settings.RedirectMode, config))
        {
            var dllPath = DnsInject.PrepareRedirectBundle(config.Server, includeConfigHosts);
            if (dllPath is not null)
            {
                LauncherDiagnostics.Write("inject", $"bundle dll={dllPath}");
                var process = DnsInject.TryStartWithInject(info, dllPath, out var injectError);
                if (process is not null)
                {
                    LauncherDiagnostics.Write("process", $"game pid={process.Id} path={exe} via=inject suspended=false");
                    LauncherDiagnostics.SetRedirectResult(true);
                    return process;
                }
                DnsInject.Log($"DNS inject failed ({injectError}); falling back to hosts session.");
                LauncherDiagnostics.Write("inject", "failed " + (injectError ?? "unknown"));
                status(LauncherLoc.StatusDnsInjectFailed);
            }
            else
            {
                DnsInject.Log("A2Core.Redirect.dll is missing; falling back to hosts session.");
                LauncherDiagnostics.Write("inject", "dll missing");
            }
            status(LauncherLoc.StatusDnsInjectUnavailable);
        }
        else LauncherDiagnostics.Write("redirect", "inject disabled by mode=hosts");

        status(LauncherLoc.StatusPointingHosts);
        // The token launch runs on the elevated host's own hosts block (it owns the nine NC hosts while it
        // runs), so the launcher does not add a second block that the sink would remove on shutdown.
        var hostsApplied = token
            ? HostsFile.HasNcGuardBlock(await File.ReadAllTextAsync(HostsFile.SystemPath, ct))
                || await EnsureHostsSessionAsync(folder, status, includeConfigHosts, ct)
            : await EnsureHostsSessionAsync(folder, status, includeConfigHosts, ct);
        if (token) LauncherDiagnostics.Write("hosts", hostsApplied ? "token launch: redirect active" : "token launch: no hosts block");
        LauncherDiagnostics.Write("process", $"start game.exe direct=true args={string.Join(' ', arguments)}");
        var started = Process.Start(info) ?? throw new LauncherException(LauncherLoc.ErrGameDidNotStart);
        LauncherDiagnostics.Write("process", $"game pid={started.Id} path={exe} via=direct-exe");
        FinalizeRedirectSummary(version.IsSteam, hostsApplied, injected: false);
        return started;
    }

    /// <returns>False when hosts redirect was skipped or never appeared in the hosts file.</returns>
    async Task<bool> EnsureHostsSessionAsync(string folder, Action<string> status, bool includeConfigHosts, CancellationToken ct)
    {
        // The NCGuard sink owns its nine-host block while it runs (it removes it on shutdown). Adding the
        // launcher's block as well makes the sink's RestoreHosts see a changed file and abort.
        var hostsText = await File.ReadAllTextAsync(HostsFile.SystemPath, ct);
        if (HostsFile.HasNcGuardBlock(hostsText))
        {
            DnsInject.Log("NCGuard sink hosts block present; the launcher leaves it alone.");
            LauncherDiagnostics.Write("hosts", "skipped NCGuard sink owns hosts file");
            LauncherDiagnostics.SetRedirectResult(false, "NCGuard hosts block present", LauncherLoc.ErrRedirectNcGuardHosts);
            return false;
        }
        var helper = Elevated.Start("--hosts-session", folder, config.ServerAddress,
            includeConfigHosts ? "config-hosts" : "noconfig-hosts")
            ?? throw new LauncherException(LauncherLoc.ErrHostsCancelled);
        helper.Dispose();
        LauncherDiagnostics.Write("hosts", $"elevated helper started for session configHosts={includeConfigHosts}");
        for (var i = 0; i < 30 && !HostsFile.HasBlock(hostsText = await File.ReadAllTextAsync(HostsFile.SystemPath, ct)); i++)
            await Task.Delay(500, ct);
        hostsText = await File.ReadAllTextAsync(HostsFile.SystemPath, ct);
        var hasBlock = HostsFile.HasBlock(hostsText);
        LauncherDiagnostics.Write("hosts", hasBlock ? "launcher block present" : "launcher block missing after wait");
        LauncherDiagnostics.LogHostRedirectVerify("hosts", hostsText, config.Server, includeConfigHosts);
        if (!hasBlock)
        {
            LauncherDiagnostics.SetRedirectResult(false, "hosts block not added", LauncherLoc.ErrRedirectHostsMissing);
            throw new LauncherException(LauncherLoc.ErrHostsNotAdded);
        }
        return true;
    }

    /// <summary>
    /// Hands the launch authorization to the host through its launch-authorization file (it mints the game ticket
    /// from it per authn_token) and empties the client's GamePlatform.ini: with the hosts redirect the Settings
    /// Server value comes from the sink, and an override there stops the client at NP:0:0.
    /// </summary>
    void WriteTokenLaunchFiles(string localAppData, string authorization)
    {
        if (config.LaunchAuthorizationFile is { } path)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, JsonSerializer.Serialize(new { authorization, worldId = 1204 }));
                LauncherDiagnostics.Write("token-launch", $"authorization file {path}");
                DnsInject.Log($"token launch: wrote {path}");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new LauncherException(LauncherLoc.ErrLaunchAuthorizationFile(path, error.Message));
            }
        }
        else LauncherDiagnostics.Write("token-launch", "no hostRuntime in launcher.json; the host cannot mint the ticket");
        foreach (var ini in new[] { GamePlatformIni.PathFor(localAppData, config.SavedDirSuffix), GamePlatformIni.DefaultPathFor(localAppData) })
        {
            try
            {
                if (File.Exists(ini)) File.WriteAllText(ini, string.Empty);
                DnsInject.Log($"token launch: cleared {ini}");
            }
            catch (IOException) { }
        }
    }

    void LogPlayContext(ClientVersion version, string folder, SteamInstall? steam)
    {
        var exeRel = Build.Executable.Replace('/', '\\');
        var exe = Path.Combine(folder, exeRel);
        LauncherDiagnostics.Write("client", $"id={version.Id} kind={version.Kind} name={version.Name} path={folder}");
        LauncherDiagnostics.Write("client", $"exe={exe} file_version={LauncherPlatform.TryReadExeFileVersion(exe) ?? "unknown"}");
        if (steam?.FindApp() is { } app)
            LauncherDiagnostics.Write("steam", $"folder={app.Folder} manifest={app.Manifest} buildid={app.BuildId}");
        LauncherDiagnostics.Write("server", $"address={config.ServerAddress} bootstrap_port={config.BootstrapPort} saved_suffix={config.SavedDirSuffix}");
        LauncherDiagnostics.Write("process", LauncherPlatform.DescribeElevation());
        if (version.IsSteam && !ClientBuildProfiles.ProtocolIsVerified(version.Id))
            LauncherDiagnostics.Write("client", "protocol_profile=" + ClientBuildProfiles.ProtocolProfileId(version.Id)
                + " verified=false note=immediate post-login disconnect is a known 2.0.13 server limitation (opcode capture pending), not config-host TLS rejection");
    }

    static void FinalizeRedirectSummary(bool isSteam, bool hostsOk, bool injected)
    {
        if (injected)
        {
            LauncherDiagnostics.SetRedirectResult(true);
            return;
        }
        if (hostsOk)
            LauncherDiagnostics.SetRedirectResult(true);
        else if (isSteam)
            LauncherDiagnostics.SetRedirectResult(false, "Steam copy: hosts redirect not active",
                LauncherDiagnostics.LastUserFacingRedirectMessage ?? LauncherLoc.ErrRedirectSteamNoHook);
        else
            LauncherDiagnostics.SetRedirectResult(false, "hosts redirect not active",
                LauncherDiagnostics.LastUserFacingRedirectMessage ?? LauncherLoc.ErrRedirectHostsMissing);
    }

    public async Task<BuildCheck> VerifyAllAsync(IProgress<(long, long)> progress, CancellationToken ct)
    {
        // The Steam copy is newer than the reference by design; only a private copy is checked.
        if (Version.IsSteam || InstallFolder is not { } folder)
            return BuildCheck.Fail(Version.IsSteam ? LauncherLoc.SteamCopyNotChecked : LauncherLoc.ErrGameNotInstalled, 0);
        var result = await ClientFiles.CheckAsync(folder, Build, CheckLevel.Full, progress, ct);
        if (result.Ok) { Copy.VerifiedStamp = QuickStamp(folder); settings.Save(); }
        return result;
    }

    public async Task RepairFilesAsync(Action<string> qrCode, IProgress<SteamDownload.Status> downloadProgress, IProgress<(long, long)> verifyProgress, CancellationToken ct)
    {
        var folder = InstallFolder ?? throw new LauncherException(LauncherLoc.ErrGameNotInstalled);
        var bad = await ClientFiles.FindHashMismatchesAsync(folder, Build, verifyProgress, ct);
        if (bad.Count == 0)
        {
            Copy.VerifiedStamp = QuickStamp(folder);
            settings.Save();
            return;
        }
        await DownloadAsync(folder, bad.ToHashSet(StringComparer.OrdinalIgnoreCase), qrCode, downloadProgress, ct);
        var after = await ClientFiles.FindHashMismatchesAsync(folder, Build, verifyProgress, ct);
        if (after.Count > 0) throw new LauncherException(LauncherLoc.ErrRepairFile(after[0]));
        TryDelete(Path.Combine(folder, SteamDownload.StateFile));
        Copy.VerifiedStamp = QuickStamp(folder);
        settings.Save();
    }

    string QuickStamp(string folder)
    {
        var text = new StringBuilder();
        foreach (var file in Build.Files.Where(f => f.Quick))
        {
            var info = new FileInfo(Path.Combine(folder, file.Path));
            text.Append(file.Path).Append('|').Append(info.Exists ? info.Length : -1).Append('|').Append(info.Exists ? info.LastWriteTimeUtc.Ticks : 0).Append('\n');
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }
}
