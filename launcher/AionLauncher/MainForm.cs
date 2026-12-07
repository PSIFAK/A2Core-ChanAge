using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Drawing.Drawing2D;
using Aion.Launcher;

namespace AionLauncher;

/// <summary>
/// The launcher window: a guided setup (sign in, get the server's game version, install), then Play.
/// Each step works out the next one itself; the player only confirms and answers Windows prompts.
/// </summary>
sealed class MainForm : Form
{
    // Aion's palette: deep night blue, gold, warm parchment text.
    static readonly Color Background = Color.FromArgb(11, 15, 26), Panel = Color.FromArgb(20, 27, 43), Line = Color.FromArgb(48, 58, 84),
        Text1 = Color.FromArgb(240, 233, 216), Muted = Color.FromArgb(167, 160, 142), Accent = Color.FromArgb(217, 180, 90),
        AccentHover = Color.FromArgb(236, 206, 132), OnAccent = Color.FromArgb(30, 22, 8), PanelHover = Color.FromArgb(34, 44, 66),
        Input = Color.FromArgb(15, 21, 34), Good = Color.FromArgb(126, 220, 160), Danger = Color.FromArgb(255, 138, 138);
    const string Game = "AION 2";
    static readonly Image? Emblem = LoadEmblem();

    static Image? LoadEmblem()
    {
        using var stream = typeof(MainForm).Assembly.GetManifestResourceStream("emblem.png");
        return stream is null ? null : Image.FromStream(stream);
    }
    static string[] Steps => LauncherLoc.StepLabels;
    const int SignInStep = 0, GameStep = 1, InstallStep = 2, PlayStep = 3;

    Workflow? workflow;
    readonly LauncherSettings settings;
    string? pendingLink;
    SteamInstall? steam = Workflow.FindSteam();
    readonly Rail rail = new() { Dock = DockStyle.Left };
    readonly LinkLabel pickEn = new() { AutoSize = true, LinkBehavior = LinkBehavior.HoverUnderline, Cursor = Cursors.Hand };
    readonly LinkLabel pickRu = new() { AutoSize = true, LinkBehavior = LinkBehavior.HoverUnderline, Cursor = Cursors.Hand };
    Action? rebuildPage;
    string? pageSignInMessage;
    string? pageDownloadMessage;
    string? totpChallengeToken;
    string? totpUsername;
    bool totpRemember;
    AccountClient.LauncherManifest? pageUpdateManifest;
    string? pageUpdateExe;
    ClientSource? pageInstallSource;
    readonly Label heading = new() { Dock = DockStyle.Top, Font = new Font("Segoe UI Semibold", 17F) };
    readonly Label status = new() { Dock = DockStyle.Fill, ForeColor = Muted, TextAlign = ContentAlignment.MiddleLeft };
    readonly Bar progress = new() { Dock = DockStyle.Top, Visible = false };
    // No scrolling: the window grows to fit each page instead (Fit).
    readonly FlowLayoutPanel stack = new() { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = false };
    readonly Panel content = new() { Dock = DockStyle.Fill };
    readonly Panel footer = new() { Dock = DockStyle.Bottom };
    readonly System.Windows.Forms.Timer timer = new();
    bool fitting;
    EventHandler? tick;
    CancellationTokenSource? work;
    int step;
    /// <summary>Set when the updated launcher has been started: this one closes without ending the session.</summary>
    bool handingOver;

    /// <summary>Set when an update is available but the player must sign in before the download ticket works.</summary>
    AccountClient.LauncherManifest? pendingUpdateManifest;

    readonly bool uninstall;

    public MainForm(LauncherSettings settings, bool uninstall = false, string? link = null)
    {
        this.settings = settings;
        workflow = settings.Current is { } server ? new Workflow(server, settings) : null;
        this.uninstall = uninstall;
        pendingLink = link;
        Text = Title;
        // The exe's icon (icon.ico) in the title bar and taskbar.
        try { if (Environment.ProcessPath is { } exe) Icon = Icon.ExtractAssociatedIcon(exe); } catch (Exception error) when (error is ArgumentException or IOException) { }
        ClientSize = new Size(S(800), S(540));
        MinimumSize = new Size(S(760), S(500));
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Background;
        ForeColor = Text1;
        Font = new Font("Segoe UI", 10F);

        rail.Width = S(220);
        rail.BackColor = Panel;
        rail.Paint += PaintRail;
        InitLanguageSwitch();

        content.Padding = new Padding(S(36), S(28), S(36), S(12));
        heading.Height = S(48);
        progress.Height = S(8);
        footer.Height = S(56); footer.Padding = new Padding(0, S(6), 0, 0);
        footer.Controls.Add(status); footer.Controls.Add(progress);
        content.Controls.Add(stack); content.Controls.Add(footer); content.Controls.Add(heading);
        Controls.Add(content); Controls.Add(rail);
        // Every page is built by adding controls to the stack; once they are in, the window is grown to show them all.
        stack.ControlAdded += (_, _) => { if (IsHandleCreated) BeginInvoke(Fit); };
        stack.Layout += (_, _) => { if (IsHandleCreated && !fitting) BeginInvoke(Fit); };
        DpiChanged += (_, _) => BeginInvoke(Fit);
        // The page follows the window: inputs, wide buttons and bars take the page's width, labels wrap to it.
        stack.Resize += (_, _) => Stretch();

        FormClosing += (_, e) =>
        {
            if (work is not null && MessageBox.Show(this, LauncherLoc.DialogStopAndClose, Text, MessageBoxButtons.YesNo) == DialogResult.No) { e.Cancel = true; return; }
            work?.Cancel();
            // A kept session ("Keep me signed in") stays valid for the next start; otherwise the session ends here.
            if (workflow is not null && workflow.Account.SignedIn && !handingOver && workflow.Profile.Session() is null)
                Task.Run(() => workflow.Account.SignOutAsync()).Wait(TimeSpan.FromSeconds(3));
        };
        Shown += async (_, _) => { Fit(); if (uninstall) ShowUninstall(); else await StartAsync(); };
    }

    int S(int pixels) => LogicalToDeviceUnits(pixels);
    string Title => workflow is null ? $"{Install.Name} {Install.Version}" : $"{workflow.Config.Name} {Install.Version}";
    /// <summary>
    /// Copies the selected server's workflow into a local. The nullable field is not considered
    /// not-null after a check or an await, so callers that use it after either must take a copy.
    /// </summary>
    bool TryWorkflow([NotNullWhen(true)] out Workflow current)
    {
        if (workflow is { } value)
        {
            current = value;
            return true;
        }
        current = null!;
        return false;
    }
    /// <summary>The width page controls take: the page's current width (so they follow the window), at least a readable minimum.</summary>
    int ContentWidth => Math.Max(S(320), stack.ClientSize.Width - S(8));

    /// <summary>Re-applies <see cref="ContentWidth"/> to the current page's controls after the window changed size.</summary>
    void Stretch()
    {
        var width = ContentWidth;
        foreach (Control control in stack.Controls)
        {
            switch (control)
            {
                case Label label: label.MaximumSize = new Size(width, 0); break;   // LinkLabel too
                case TextBox or Bar: control.Width = width; break;
                case Button { Tag: "wide" }: control.Width = width; break;
                case FlowLayoutPanel { Tag: "requirement" } row:
                    row.Controls[1].Width = width - S(24) - (row.Controls.Count > 2 ? S(130) : 0);
                    break;
            }
        }
    }

    // ---------- Rail geometry (shared by the painter and Fit) ----------

    int RailTextTop => Emblem is null ? S(22) : S(18) + S(72) + S(10);
    int RailStepsTop => RailTextTop + S(100);
    int RailStepGap => S(56);
    /// <summary>The height the rail needs to show every step.</summary>
    int RailHeight => RailStepsTop + Steps.Length * RailStepGap + S(48);

    void InitLanguageSwitch()
    {
        var bar = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, AutoSize = true, WrapContents = false, BackColor = Color.Transparent,
            Padding = new Padding(S(22), S(6), S(8), S(14)),
        };
        pickEn.LinkClicked += (_, _) => ApplyLanguage(LauncherLanguage.En);
        pickRu.LinkClicked += (_, _) => ApplyLanguage(LauncherLanguage.Ru);
        bar.Controls.Add(pickEn);
        bar.Controls.Add(pickRu);
        rail.Controls.Add(bar);
        RefreshLanguageSwitch();
    }

    void RefreshLanguageSwitch()
    {
        pickEn.Text = LauncherLoc.LangEnglish;
        pickRu.Text = LauncherLoc.LangRussian;
        pickEn.LinkColor = pickEn.ActiveLinkColor = LauncherLoc.Language == LauncherLanguage.En ? Accent : Muted;
        pickRu.LinkColor = pickRu.ActiveLinkColor = LauncherLoc.Language == LauncherLanguage.Ru ? Accent : Muted;
        pickEn.Enabled = pickRu.Enabled = work is null;
    }

    void ApplyLanguage(LauncherLanguage language)
    {
        if (LauncherLoc.Language == language || work is not null) return;
        LauncherLoc.SetLanguage(language);
        settings.UiLanguage = LauncherLoc.StorageValue;
        settings.Save();
        RefreshLanguageSwitch();
        rail.Invalidate();
        rebuildPage?.Invoke();
    }

    // ---------- Title bar in the launcher's colours ----------

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ThemeTitleBar();
        // The constructor's sizes were computed before the window knew its monitor's DPI; redo them now.
        MinimumSize = new Size(S(760), S(520));
        ClientSize = new Size(Math.Max(ClientSize.Width, S(800)), Math.Max(ClientSize.Height, Math.Max(S(560), RailHeight)));
    }

    /// <summary>
    /// The window frame follows the page: dark title bar with the launcher's panel colour, text and
    /// border (Windows 11; Windows 10 gets the dark title bar only). The system's own buttons stay,
    /// so snapping, dragging and the window menu work as usual.
    /// </summary>
    void ThemeTitleBar()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) return;
        var dark = 1;
        DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int));          // DWMWA_USE_IMMERSIVE_DARK_MODE
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
        var caption = ColorRef(Panel); var text = ColorRef(Text1); var border = ColorRef(Line);
        DwmSetWindowAttribute(Handle, 35, ref caption, sizeof(int));       // DWMWA_CAPTION_COLOR
        DwmSetWindowAttribute(Handle, 36, ref text, sizeof(int));          // DWMWA_TEXT_COLOR
        DwmSetWindowAttribute(Handle, 34, ref border, sizeof(int));        // DWMWA_BORDER_COLOR
    }

    static int ColorRef(Color c) => c.R | (c.G << 8) | (c.B << 16);

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>
    /// Grows the window (never shrinks it) so the current page's controls are all in view, whatever
    /// the DPI, fonts or text lengths come to; keeps the window inside the screen's working area.
    /// </summary>
    void Fit()
    {
        if (fitting || IsDisposed || !IsHandleCreated) return;
        fitting = true;
        try
        {
            var controls = stack.Controls.Cast<Control>().Where(c => c.Visible).ToList();
            if (controls.Count == 0) return;
            var pageHeight = controls.Sum(c => c.Height + c.Margin.Vertical);
            var pageWidth = controls.Max(c => c.Width + c.Margin.Horizontal);
            var neededHeight = content.Padding.Vertical + heading.Height + footer.Height + pageHeight + S(8);
            var neededWidth = rail.Width + content.Padding.Horizontal + pageWidth + S(8);
            neededHeight = Math.Max(neededHeight, RailHeight);
            if (neededHeight <= ClientSize.Height && neededWidth <= ClientSize.Width) return;
            var area = Screen.FromControl(this).WorkingArea;
            var frame = Size - ClientSize;
            ClientSize = new Size(Math.Min(Math.Max(neededWidth, ClientSize.Width), area.Width - frame.Width),
                Math.Min(Math.Max(neededHeight, ClientSize.Height), area.Height - frame.Height));
            if (Bottom > area.Bottom) Top = Math.Max(area.Top, area.Bottom - Height);
            if (Right > area.Right) Left = Math.Max(area.Left, area.Right - Width);
        }
        finally { fitting = false; }
    }

    // ---------- Flow ----------

    /// <summary>A downloaded copy first offers to install itself; then update check, kept session, sign-in.</summary>
    async Task StartAsync()
    {
        if (!Install.Running && !settings.NoInstall) { ShowInstallOffer(); return; }
        await ContinueAsync();
    }

    // ---------- Install / uninstall ----------

    void ShowInstallOffer()
    {
        Page(SignInStep, LauncherLoc.TitleInstall(Install.Name), LauncherLoc.IntroInstall(Install.Name, Install.Folder));
        if (Install.Present) AddLabel(LauncherLoc.AlreadyInstalled, muted: true);
        var install = AddButton(LauncherLoc.ButtonInstall, primary: true, null, wide: true);
        AddLink(LauncherLoc.LinkRunWithoutInstalling, async () =>
        {
            settings.NoInstall = true;
            settings.Save();
            await ContinueAsync();
        });
        AcceptButton = install;
        install.Click += async (_, _) =>
        {
            string? installed = null;
            var installConfig = settings.Current!.Config;
            var ok = await RunAsync(async _ => { SetStatus(LauncherLoc.StatusInstalling); installed = await Task.Run(() => Install.Run(installConfig)); }, install);
            if (!ok) return;
            handingOver = true;
            var start = new ProcessStartInfo(installed!) { UseShellExecute = true, WorkingDirectory = Install.Folder };
            if (pendingLink is not null) start.ArgumentList.Add(pendingLink);
            Process.Start(start);
            Close();
        };
        rebuildPage = ShowInstallOffer;
    }

    /// <summary>Started from Apps &amp; features: the same removal as the Play page's Uninstall, without signing in.</summary>
    void ShowUninstall()
    {
        Page(PlayStep, LauncherLoc.TitleRemove(Install.Name), LauncherLoc.IntroRemove(Install.Name));
        var remove = AddButton(LauncherLoc.ButtonRemove, primary: true, null, wide: true);
        AddButton(LauncherLoc.ButtonCancel, primary: false, () => { Close(); return Task.CompletedTask; });
        remove.Click += async (_, _) => { if (await UninstallAsync(remove)) Close(); };
        rebuildPage = ShowUninstall;
    }

    /// <summary>
    /// Firewall rules, hosts lines, settings, optionally the game copy; and the installed program
    /// (shortcuts, Apps &amp; features entry, folder) when there is one. True when done.
    /// </summary>
    async Task<bool> UninstallAsync(params Control[] disable)
    {
        var copies = settings.Copies.Values.Select(c => c.Folder).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists).ToList();
        var answer = copies.Count > 0
            ? MessageBox.Show(this, LauncherLoc.DialogDeleteGameCopies(string.Join(", ", copies)), Text, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question)
            : DialogResult.No;
        if (answer == DialogResult.Cancel) return false;
        return await RunAsync(async _ =>
        {
            SetStatus(LauncherLoc.StatusRemovingFirewall);
            await Elevated.RunAsync("--cleanup");
            if (answer == DialogResult.Yes)
                foreach (var folder in copies)
                {
                    SetStatus(LauncherLoc.StatusDeletingCopy);
                    await Task.Run(() => Directory.Delete(folder, recursive: true));
                }
            if (workflow is not null && workflow.Account.SignedIn) await workflow.Account.SignOutAsync();
            LauncherSettings.Delete();
            settings.Copies.Clear();
            settings.Servers.Clear();
            if (Install.Present || Install.Running) { SetStatus(LauncherLoc.StatusRemovingProgram); Install.Remove(); }
            SetStatus(LauncherLoc.StatusRemoved);
        }, disable);
    }

    async Task ContinueAsync()
    {
        if (pendingLink is { } link)
        {
            pendingLink = null;
            if (ServerSetup.AddressFromLink(link) is { } address) { ShowAddServer(address); return; }
        }
        if (workflow is null) { ShowAddServer(); return; }
        Page(SignInStep, LauncherLoc.TitleConnecting(workflow.Config.Name), null);
        SetStatus(LauncherLoc.StatusGettingServerSettings);
        if (!await RunAsync(workflow.PrepareAsync))
        {
            AddButton(LauncherLoc.ButtonTryAgain, primary: true, async () => await ContinueAsync());
            AddLink(LauncherLoc.LinkChooseAnotherServer, ShowServers);
            return;
        }
        Text = Title;
        rail.Invalidate();
        if (await OfferUpdateAsync()) return;
        await ContinueFromSignInAsync();
    }

    async Task ContinueFromSignInAsync()
    {
        if (workflow!.Profile.Session() is { } saved)
        {
            Page(SignInStep, LauncherLoc.TitleSigningIn, null);
            SetStatus(LauncherLoc.ContinuingOnServer(workflow.Profile.Username ?? "", workflow.Config.Name));
            var resumed = false;
            var ok = await RunAsync(async ct => resumed = await workflow.Account.ResumeAsync(saved, ct));
            if (ok && !resumed)
            {
                workflow.Profile.SetSession(null, null);
                settings.Save();
                ShowSignIn(LauncherLoc.SessionEndedSignInAgain);
                return;
            }
            if (!ok) { ShowSignIn(status.Text); return; }
        }
        await AfterSignInAsync();
    }

    /// <summary>Signed in: install a pending update or carry on.</summary>
    async Task AfterSignInAsync()
    {
        if (!TryWorkflow(out var current)) { ShowAddServer(); return; }
        if (pendingUpdateManifest is { } manifest && current.Account.SignedIn && Environment.ProcessPath is { } exe)
        {
            pendingUpdateManifest = null;
            await InstallUpdateAsync(exe, manifest);
            return;
        }
        await NextAsync();
    }

    /// <summary>Works out where the player is and shows that step.</summary>
    async Task NextAsync()
    {
        if (workflow is null) { ShowAddServer(); return; }
        if (!workflow.Account.SignedIn) { ShowSignIn(); return; }
        if (workflow.Installed) { ShowPlay(); return; }
        steam ??= Workflow.FindSteam();
        if (steam is null) { ShowNoSteam(); return; }
        Page(GameStep, LauncherLoc.TitleLookingForGame, LauncherLoc.IntroLookingForGame);
        ClientSource? source = null;
        if (!await RunAsync(async _ => source = await workflow.FindSourceAsync(steam)))
        {
            AddButton(LauncherLoc.ButtonTryAgain, primary: true, async () => await NextAsync());
            return;
        }
        if (source is not null) ShowInstall(source);
        else ShowDownload();
    }

    // ---------- Servers ----------

    void ShowServers()
    {
        Page(SignInStep, LauncherLoc.TitleServers, LauncherLoc.IntroServers);
        foreach (var server in settings.Servers.ToList())
        {
            var current = workflow is not null && server.Url.Equals(workflow.Config.AccountUrl, StringComparison.OrdinalIgnoreCase);
            var button = AddButton($"{server.Config.Name}   ·   {new Uri(server.Url).Authority}" + (current ? LauncherLoc.ServerListCurrentSuffix : ""), primary: false, async () => await SwitchToAsync(server), wide: true);
            button.TextAlign = ContentAlignment.MiddleLeft;
            button.Margin = new Padding(0, 0, 0, S(6));
        }
        AddButton(LauncherLoc.ButtonAddServer, primary: settings.Servers.Count == 0, () => { ShowAddServer(); return Task.CompletedTask; });
        if (workflow is not null)
            AddLink(LauncherLoc.LinkRemoveServer(workflow.Config.Name), async () =>
            {
                if (MessageBox.Show(this, LauncherLoc.DialogRemoveServer(workflow.Config.Name, Install.Name), Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
                if (workflow.Account.SignedIn) await workflow.Account.SignOutAsync();
                settings.Servers.RemoveAll(s => s.Url.Equals(workflow.Config.AccountUrl, StringComparison.OrdinalIgnoreCase));
                settings.CurrentServer = settings.Servers.FirstOrDefault()?.Url;
                settings.Save();
                workflow = settings.Current is { } next ? new Workflow(next, settings) : null;
                Text = Title;
                await ContinueAsync();
            });
    }

    void ShowAddServer(string? address = null, string? message = null)
    {
        Page(SignInStep, LauncherLoc.TitleAddServer, LauncherLoc.IntroAddServer);
        AddLabel(LauncherLoc.LabelServerAddress);
        var input = AddInput(); input.Text = address ?? "";
        var connect = AddButton(LauncherLoc.TotpContinue, primary: true, null, wide: true);
        if (workflow is not null) AddLink(LauncherLoc.LinkBack, async () => await ContinueAsync());
        AcceptButton = connect;
        ActiveControl = input;
        if (message is not null) SetStatus(message, error: true);
        connect.Click += async (_, _) =>
        {
            ServerProbe? probe = null;
            var ok = await RunAsync(async ct =>
            {
                SetStatus(LauncherLoc.StatusLookingForServer);
                probe = await ServerSetup.ProbeAsync(input.Text, null, ct);
            }, input, connect);
            if (ok) ShowConfirmServer(probe!);
        };
    }

    void ShowConfirmServer(ServerProbe probe)
    {
        var authority = probe.AccountUrl.GetLeftPart(UriPartial.Authority);
        var known = settings.Find(authority);
        Page(SignInStep, known is null ? LauncherLoc.TitleConfirmAddServer(probe.Reply.Name) : LauncherLoc.TitleServerAlreadySaved(probe.Reply.Name), null);
        AddLabel(LauncherLoc.LabelAccountSite(authority));
        AddLabel(LauncherLoc.LabelGameServer(probe.Reply.ServerAddress), muted: true);
        var pin = known?.Config.CertificateThumbprint;
        if (probe.UntrustedThumbprint is { } thumbprint)
        {
            if (known is not null && pin is not null && !pin.Equals(thumbprint, StringComparison.OrdinalIgnoreCase))
            {
                AddLabel(LauncherLoc.CertPinMismatch).ForeColor = Danger;
                AddButton(LauncherLoc.LinkBack, primary: true, async () => await ContinueAsync());
                return;
            }
            AddLabel(LauncherLoc.CertSelfSignedIntro).ForeColor = Danger;
            AddLabel(ServerSetup.Readable(thumbprint)).Font = new Font("Consolas", 10F);
        }
        else if (known?.Config.CertificateThumbprint is not null)
            AddLabel(LauncherLoc.CertNowTrusted, muted: true);
        var add = AddButton(known is null ? LauncherLoc.ButtonAddServerConfirm : LauncherLoc.ButtonUseServer, primary: true, null, wide: true);
        AddButton(LauncherLoc.ButtonCancel, primary: false, async () => { if (workflow is null) ShowAddServer(); else await ContinueAsync(); });
        AcceptButton = add;
        add.Click += async (_, _) =>
        {
            ServerEntry entry;
            try
            {
                var config = ServerSetup.Apply(known?.Config, probe.AccountUrl, probe.Reply, probe.UntrustedThumbprint);
                config = config with { CertificateThumbprint = probe.UntrustedThumbprint };
                entry = known ?? new ServerEntry { Config = config };
                entry.Config = config;
            }
            catch (InvalidDataException error) { SetStatus(LauncherLoc.ErrServerSettingsUnusable(error.Message), error: true); return; }
            if (known is null)
            {
                settings.AdoptLegacySignIn(entry);
                settings.Servers.Add(entry);
            }
            await SwitchToAsync(entry);
        };
    }

    async Task SwitchToAsync(ServerEntry server)
    {
        if (workflow is not null && workflow.Account.SignedIn && workflow.Profile.Session() is null && workflow.Profile != server)
            await workflow.Account.SignOutAsync();
        settings.CurrentServer = server.Url;
        settings.Save();
        if (workflow?.Profile != server) workflow = new Workflow(server, settings);
        Text = Title;
        rail.Invalidate();
        await ContinueAsync();
    }

    // ---------- Sign in ----------

    void ShowSignIn(string? message = null)
    {
        pageSignInMessage = message;
        Page(SignInStep, LauncherLoc.TitleSignIn, LauncherLoc.IntroSignInServer(workflow!.Config.Name));
        // Accounts saved on this server: picking one switches to it (a kept sign-in still valid needs no password),
        // signing in with a new name adds it to the list, so Play always uses the selected account.
        var accounts = workflow.Profile.Accounts
            .Select(a => a.Username)
            .Where(u => u.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        TextBox username = null!;
        TextBox password = null!;
        Button signIn = null!;
        if (accounts.Count > 0)
        {
            AddLabel(LauncherLoc.LabelSavedAccounts, muted: true).Margin = new Padding(0, 0, 0, S(4));
            var pick = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, Width = ContentWidth,
                BackColor = Input, ForeColor = Text1, Font = new Font("Segoe UI", 10.5F),
                Margin = new Padding(0, 0, 0, S(8)), Cursor = Cursors.Hand,
            };
            pick.Items.Add(LauncherLoc.SavedAccountNew);
            foreach (var name in accounts) pick.Items.Add(name);
            var currentIndex = accounts.FindIndex(a => a.Equals(workflow.Profile.Username, StringComparison.OrdinalIgnoreCase));
            pick.SelectedIndex = currentIndex >= 0 ? currentIndex + 1 : 0;
            pick.SelectedIndexChanged += (_, _) =>
            {
                if (pick.SelectedIndex <= 0) { username.Clear(); password.Clear(); SetStatus(""); return; }
                var name = accounts[pick.SelectedIndex - 1];
                username.Text = name;
                password.Clear();
                var saved = workflow.Profile.FindAccount(name)?.Session();
                SetStatus(saved is not null ? LauncherLoc.SavedAccountSessionActive : "");
                ActiveControl = saved is not null ? signIn : password;
            };
            stack.Controls.Add(pick);
        }
        AddLabel(LauncherLoc.LabelUsername);
        username = AddInput(); username.Text = workflow.Profile.Username ?? "";
        AddLabel(LauncherLoc.LabelPassword);
        password = AddInput(password: true);
        var keep = AddCheck(LauncherLoc.KeepSignedIn, workflow.Profile.KeepSignedIn);
        signIn = AddButton(LauncherLoc.ButtonSignIn, primary: true, null, wide: true);
        AddLink(LauncherLoc.LinkAccountHelp, () => Open(workflow.Config.AccountUrl));
        AddLink(LauncherLoc.LinkServersSaved(settings.Servers.Count), ShowServers);
        AcceptButton = signIn;
        ActiveControl = username.Text.Length > 0 ? password : username;
        if (message is not null) SetStatus(message, error: true);

        signIn.Click += async (_, _) =>
        {
            var name = username.Text.Trim();
            var saved = workflow.Profile.FindAccount(name)?.Session();
            if (name.Length == 0 || (password.Text.Length == 0 && saved is null))
            {
                SetStatus(LauncherLoc.EnterUsernamePassword, error: true);
                return;
            }
            var ok = await RunAsync(async ct =>
            {
                SetStatus(LauncherLoc.StatusSigningIn);
                if (password.Text.Length == 0 && saved is not null)
                {
                    // Switching to an account whose kept sign-in is still valid: no password needed.
                    if (!await workflow.Account.ResumeAsync(saved, ct)) throw new LauncherException(LauncherLoc.SessionEndedSignInAgain);
                    workflow.Profile.SetActiveAccount(name, saved, workflow.Profile.FindAccount(name)?.SessionExpiresAt, keep.Checked);
                    settings.Save();
                    return;
                }
                var result = await workflow.Account.SignInAsync(name, password.Text, keep.Checked, ct);
                password.Clear();
                if (result.RequiresTotp)
                {
                    ShowTotpSignIn(result.ChallengeToken!, name, keep.Checked);
                    return;
                }
                workflow.Profile.SetActiveAccount(name, keep.Checked ? workflow.Account.Token : null, workflow.Account.ExpiresAt, keep.Checked);
                settings.Save();
            }, username, password, keep, signIn);
            if (ok && workflow.Account.SignedIn) { SetStatus(""); await AfterSignInAsync(); }
        };
        rebuildPage = () => ShowSignIn(pageSignInMessage);
    }

    void ShowTotpSignIn(string challengeToken, string username, bool remember)
    {
        if (!TryWorkflow(out var current)) { ShowAddServer(); return; }
        totpChallengeToken = challengeToken;
        totpUsername = username;
        totpRemember = remember;
        Page(SignInStep, LauncherLoc.TotpTitle, LauncherLoc.TotpIntro);
        AddLabel(LauncherLoc.TotpCodeLabel);
        var code = AddInput();
        code.MaxLength = 6;
        AddLabel(LauncherLoc.TotpRecoveryLabel, muted: true);
        var recovery = AddInput();
        var submit = AddButton(LauncherLoc.TotpContinue, primary: true, null, wide: true);
        AddButton(LauncherLoc.TotpBack, primary: false, () => { ShowSignIn(); return Task.CompletedTask; });
        AcceptButton = submit;
        ActiveControl = code;
        submit.Click += async (_, _) =>
        {
            if (code.Text.Trim().Length == 0 && recovery.Text.Trim().Length == 0)
            {
                SetStatus(LauncherLoc.TotpMissing, error: true);
                return;
            }
            var ok = await RunAsync(async ct =>
            {
                SetStatus(LauncherLoc.StatusSigningIn);
                await current.Account.CompleteTotpAsync(challengeToken, code.Text.Trim(), recovery.Text.Trim(), ct);
                current.Profile.SetActiveAccount(username, remember ? current.Account.Token : null, current.Account.ExpiresAt, remember);
                settings.Save();
            }, code, recovery, submit);
            code.Clear();
            recovery.Clear();
            if (ok) { SetStatus(""); await AfterSignInAsync(); }
        };
        rebuildPage = () =>
        {
            if (totpChallengeToken is { } t && totpUsername is { } u) ShowTotpSignIn(t, u, totpRemember);
        };
    }

    // ---------- Launcher update ----------

    /// <summary>
    /// When the server's launcher differs from this exe, shows it and offers to install it; the
    /// player decides. True when a page was shown (the player continues from there) or the new
    /// launcher has taken over; false to carry on as usual.
    /// </summary>
    async Task<bool> OfferUpdateAsync()
    {
        if (!TryWorkflow(out var current)) { ShowAddServer(); return true; }
        var exe = Environment.ProcessPath;
        if (exe is null || Environment.GetEnvironmentVariable("AION_LAUNCHER_NO_UPDATE") is { Length: > 0 }) return false;
        Page(SignInStep, LauncherLoc.TitleCheckingUpdates, null);
        AccountClient.LauncherManifest? manifest = null;
        string? own = null;
        var checkedOk = await RunAsync(async ct =>
        {
            SetStatus(LauncherLoc.StatusCheckingNewerVersion);
            manifest = await current.Account.LauncherManifestAsync(ct);
            if (manifest is not null) own = await LauncherUpdate.HashAsync(exe, ct);
        });
        // A failed check (server unreachable, unreadable exe) is not worth stopping for.
        if (!checkedOk || manifest is null || !LauncherUpdate.Needed(manifest, own!, new FileInfo(exe).Length)) return false;

        var version = manifest.Version is { } v ? $" ({v})" : "";
        var intro = current.Account.SignedIn
            ? LauncherLoc.UpdateIntroSignedIn(version)
            : LauncherLoc.UpdateIntroSignInRequired(version);
        Page(SignInStep, LauncherLoc.TitleUpdateAvailable(Install.Name), intro);
        AddLabel(LauncherLoc.InstalledVersion(Install.Version), muted: true);
        var install = AddButton(current.Account.SignedIn ? LauncherLoc.ButtonInstallUpdate : LauncherLoc.ButtonSignInToInstall, primary: true, null, wide: true);
        AddButton(LauncherLoc.ButtonNotNow, primary: false, async () => await ContinueFromSignInAsync());
        AcceptButton = install;
        pageUpdateManifest = manifest;
        pageUpdateExe = exe;
        install.Click += async (_, _) =>
        {
            if (!current.Account.SignedIn)
            {
                pendingUpdateManifest = manifest;
                ShowSignIn(LauncherLoc.SignInToInstallUpdate);
                return;
            }
            await InstallUpdateAsync(exe, manifest!);
        };
        rebuildPage = () =>
        {
            if (pageUpdateManifest is { } m && pageUpdateExe is { } path) ShowUpdateOfferPage(path, m);
        };
        return true;
    }

    void ShowUpdateOfferPage(string exe, AccountClient.LauncherManifest manifest)
    {
        if (!TryWorkflow(out var current)) { ShowAddServer(); return; }
        var version = manifest.Version is { } v ? $" ({v})" : "";
        var intro = current.Account.SignedIn ? LauncherLoc.UpdateIntroSignedIn(version) : LauncherLoc.UpdateIntroSignInRequired(version);
        Page(SignInStep, LauncherLoc.TitleUpdateAvailable(Install.Name), intro);
        AddLabel(LauncherLoc.InstalledVersion(Install.Version), muted: true);
        var install = AddButton(current.Account.SignedIn ? LauncherLoc.ButtonInstallUpdate : LauncherLoc.ButtonSignInToInstall, primary: true, null, wide: true);
        AddButton(LauncherLoc.ButtonNotNow, primary: false, async () => await ContinueFromSignInAsync());
        AcceptButton = install;
        pageUpdateManifest = manifest;
        pageUpdateExe = exe;
        install.Click += async (_, _) =>
        {
            if (!current.Account.SignedIn)
            {
                pendingUpdateManifest = manifest;
                ShowSignIn(LauncherLoc.SignInToInstallUpdate);
                return;
            }
            await InstallUpdateAsync(exe, manifest);
        };
        rebuildPage = () => ShowUpdateOfferPage(exe, manifest);
    }

    async Task InstallUpdateAsync(string exe, AccountClient.LauncherManifest manifest)
    {
        if (!TryWorkflow(out var current)) { ShowAddServer(); return; }
        Page(SignInStep, LauncherLoc.TitleUpdating(Install.Name), LauncherLoc.IntroUpdating);
        var downloaded = exe + LauncherUpdate.NewSuffix;
        var ok = await RunAsync(async ct =>
        {
            SetStatus(LauncherLoc.StatusDownloadingNewVersion);
            await current.Account.DownloadLauncherAsync(downloaded, ProgressReporter(), ct);
            SetStatus(LauncherLoc.StatusCheckingDownload);
            if (await LauncherUpdate.HashAsync(downloaded, ct) != manifest.Sha256.ToLowerInvariant())
                throw new LauncherException(LauncherLoc.DownloadMismatch);
            LauncherUpdate.Swap(exe, downloaded);
        });
        if (!ok)
        {
            try { if (File.Exists(downloaded)) File.Delete(downloaded); } catch (IOException) { }
            var reason = status.Text;
            Page(SignInStep, LauncherLoc.TitleUpdateNotInstalled, LauncherLoc.UpdateFailedBody(reason));
            AddButton(LauncherLoc.ButtonContinueThisVersion, primary: true, async () => await NextAsync());
            AddLink(LauncherLoc.LinkOpenAccountPage, () => Open(current.Config.AccountUrl));
            rebuildPage = () => { /* update failed: static */ };
            return;
        }
        SetStatus(LauncherLoc.StatusStartingNewVersion);
        handingOver = true;
        Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe)! });
        Close();
    }

    // ---------- Get the game ----------

    void ShowNoSteam()
    {
        Page(GameStep, LauncherLoc.TitleSteamNeeded, LauncherLoc.IntroSteamNeeded(Install.Name));
        AddButton(LauncherLoc.ButtonGetSteam, primary: true, () => { Open("https://store.steampowered.com/about/"); return Task.CompletedTask; });
        Every(3000, async () =>
        {
            if ((steam = Workflow.FindSteam()) is not null) { StopTimer(); await NextAsync(); }
        });
        rebuildPage = ShowNoSteam;
    }

    void ShowDownload(string? message = null)
    {
        if (!TryWorkflow(out var current)) { ShowAddServer(); return; }
        pageDownloadMessage = message;
        var resuming = settings.DownloadFolder is not null;
        Page(GameStep, resuming ? LauncherLoc.TitleContinueDownload : LauncherLoc.TitleDownloadGame,
            LauncherLoc.IntroDownloadGame(Install.Name, current.GameVersionText, current.Build.TotalBytes / 1e9));
        var folder = current.DownloadFolder();
        var room = folder is not null && current.HasRoom(folder);
        var spaceRow = AddRequirement(null);
        spaceRow.Set(room, folder is null
            ? LauncherLoc.SpaceRequirementFail(current.Build.TotalBytes / 1e9)
            : LauncherLoc.SpaceRequirementOk(folder, current.StillNeeded(folder) / 1e9, Workflow.FreeBytes(folder) / 1e9)
              + (room ? "" : LauncherLoc.SpaceRequirementNoRoom));
        var start = AddButton(resuming ? LauncherLoc.ButtonContinueDownload : LauncherLoc.ButtonSignInSteamDownload, primary: true, null, wide: true);
        start.Visible = room;
        if (!room) AddButton(LauncherLoc.ButtonCheckAgain, primary: false, () => { ShowDownload(); return Task.CompletedTask; });
        // A started download stays where it is (its files are there); before that the player may pick the folder.
        if (!resuming) AddLink(LauncherLoc.LinkChooseDownloadFolder, ChooseDownloadFolder);
        AddLabel(LauncherLoc.SteamQrHelp(Install.Name), muted: true);
        AddLink(LauncherLoc.LinkExistingFolder, ChooseExistingCopy);
        // Steam moves past the server's build with every official patch; the server may also allow the Steam copy as-is.
        if (current.SteamAlternative is { } steamVersion)
        {
            AddLabel(LauncherLoc.UseSteamCopyNote(steamVersion.Name), muted: true);
            AddButton(LauncherLoc.ButtonUseSteamCopy(steamVersion.Name), primary: false, async () =>
            {
                if (await RunAsync(ct => current.ChooseVersionAsync(steamVersion, ct))) await NextAsync();
            }, wide: true);
        }
        if (message is not null) SetStatus(message, error: true);
        start.Click += async (_, _) => await DownloadAsync();
        // An interrupted download with a saved Steam sign-in continues by itself.
        if (resuming && message is null && settings.SteamSignIn() is not null && folder is not null)
            BeginInvoke(async () => await DownloadAsync());
        rebuildPage = () => ShowDownload(pageDownloadMessage);
    }

    async Task DownloadAsync()
    {
        if (!TryWorkflow(out var current)) { ShowAddServer(); return; }
        string? folder = null;
        var ok = await RunSteamDownloadPageAsync(async (qr, progress, ct) =>
            folder = await current.DownloadAsync(qr, progress, ct));
        if (!ok)
        {
            var reason = status.Text == LauncherLoc.StatusCancelled ? LauncherLoc.PausedDownload : status.Text;
            ShowDownload(reason);
            return;
        }
        Page(InstallStep, LauncherLoc.TitleInstallingDownloaded, LauncherLoc.IntroInstallingDownloaded);
        if (await RunAsync(ct => current.AdoptAsync(folder!, s => SetStatus(s), ProgressReporter(), ct))) await NextAsync();
        else AddButton(LauncherLoc.ButtonTryAgain, primary: true, async () => await NextAsync());
    }

    /// <summary>Steam QR sign-in and download progress (full download, import gaps, or repair).</summary>
    async Task<bool> RunSteamDownloadPageAsync(Func<Action<string>, IProgress<SteamDownload.Status>, CancellationToken, Task> download)
    {
        Page(GameStep, LauncherLoc.TitleDownloadingSteam, null);
        var qrBox = new PictureBox { Width = S(220), Height = S(220), SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.White, Margin = new Padding(0, 0, 0, S(12)), Visible = false };
        var qrHelp = AddLabel("", muted: false);
        stack.Controls.Add(qrBox);
        stack.Controls.SetChildIndex(qrBox, 0);
        qrHelp.Text = LauncherLoc.QrConnecting;
        var bar = new Bar { Width = ContentWidth, Height = S(10), Margin = new Padding(0, S(4), 0, S(6)), Visible = false };
        stack.Controls.Add(bar);
        var amount = AddLabel("");
        var note = AddLabel(LauncherLoc.CloseAnyTimeNote(Install.Name), muted: true);
        note.Visible = false;
        var pause = AddButton(LauncherLoc.ButtonPause, primary: false, null);
        pause.Visible = false;

        var samples = new Queue<(DateTime At, long Bytes)>();
        void ShowQr(string url)
        {
            if (InvokeRequired) { BeginInvoke(() => ShowQr(url)); return; }
            var old = qrBox.Image;
            qrBox.Image = QrBitmap(url);
            old?.Dispose();
            qrBox.Visible = true;
            qrHelp.Text = LauncherLoc.QrInstructions;
            SetStatus(LauncherLoc.QrWaiting);
        }
        var progress = new Progress<SteamDownload.Status>(p =>
        {
            if (!bar.Visible)
            {
                qrBox.Visible = false; bar.Visible = true; note.Visible = true; pause.Visible = true;
                qrHelp.Text = LauncherLoc.QrSignedIn;
            }
            bar.Value = (int)(p.Bytes * 1000 / Math.Max(1, p.Total));
            var now = DateTime.Now;
            samples.Enqueue((now, p.Bytes));
            while (samples.Count > 2 && now - samples.Peek().At > TimeSpan.FromSeconds(20)) samples.Dequeue();
            var (firstAt, firstBytes) = samples.Peek();
            var rate = (now - firstAt).TotalSeconds > 2 ? (p.Bytes - firstBytes) / (now - firstAt).TotalSeconds : 0;
            amount.Text = LauncherLoc.DownloadProgress(p.Bytes, p.Total, p.Remaining,
                rate > 0 ? LauncherLoc.DownloadRatePart(rate / 1e6) : "",
                rate > 0 ? LauncherLoc.DownloadTimePart(FormatRemaining(p.Remaining / rate)) : "");
            SetStatus(p.Phase);
        });

        using var cancel = new CancellationTokenSource();
        pause.Click += (_, _) => cancel.Cancel();
        return await RunAsync(async ct =>
        {
            using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, cancel.Token);
            await download(ShowQr, progress, both.Token);
        });
    }

    static string FormatRemaining(double seconds) => seconds switch
    {
        < 90 => LauncherLoc.RemainingAbout1Min,
        < 3600 => LauncherLoc.RemainingMinutes((int)(seconds / 60)),
        _ => LauncherLoc.RemainingHours(seconds / 3600),
    };

    /// <summary>The QR code for Steam's sign-in URL, drawn module by module (QRCoder for the matrix).</summary>
    static Bitmap QrBitmap(string text)
    {
        using var generator = new QRCoder.QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCoder.QRCodeGenerator.ECCLevel.M);
        var matrix = data.ModuleMatrix;
        const int scale = 8;
        var bitmap = new Bitmap(matrix.Count * scale, matrix.Count * scale);
        using var g = Graphics.FromImage(bitmap);
        g.Clear(Color.White);
        for (var y = 0; y < matrix.Count; y++)
            for (var x = 0; x < matrix.Count; x++)
                if (matrix[y][x]) g.FillRectangle(Brushes.Black, x * scale, y * scale, scale, scale);
        return bitmap;
    }

    Task ChooseDownloadFolder()
    {
        if (!TryWorkflow(out var current)) { ShowAddServer(); return Task.CompletedTask; }
        using var dialog = new FolderBrowserDialog
        {
            Description = LauncherLoc.ChooseDownloadFolderDescription(current.Build.TotalBytes / 1e9),
            UseDescriptionForTitle = true,
        };
        if (dialog.ShowDialog(this) == DialogResult.OK) current.ChooseDownloadFolder(dialog.SelectedPath);
        ShowDownload();
        return Task.CompletedTask;
    }

    async Task ChooseExistingCopy()
    {
        if (!TryWorkflow(out var current)) { ShowAddServer(); return; }
        using var dialog = new FolderBrowserDialog { Description = LauncherLoc.FolderDialogDescription };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        StopTimer();
        var resolved = ClientFiles.ResolveGameFolder(dialog.SelectedPath, current.Build);
        if (resolved is null)
        {
            ShowDownload(LauncherLoc.ErrFolderNoGame);
            return;
        }
        BuildSurvey? survey = null;
        if (!await RunAsync(async ct => survey = await ClientFiles.SurveyAsync(resolved, current.Build, ct)))
        {
            AddButton(LauncherLoc.ButtonBack, primary: true, async () => ShowDownload());
            return;
        }
        if (survey!.Complete)
        {
            Page(InstallStep, LauncherLoc.TitleInstallingDownloaded, LauncherLoc.IntroAdoptFolderCheck);
            if (await RunAsync(ct => current.AdoptAsync(resolved, s => SetStatus(s), ProgressReporter(), ct))) await NextAsync();
            else AddButton(LauncherLoc.ButtonBack, primary: true, async () => ShowDownload());
            return;
        }
        Page(GameStep, LauncherLoc.TitleUseExistingFiles,
            LauncherLoc.IntroUseExisting(survey.PresentBytes, current.Build.TotalBytes, survey.StillNeeded(current.Build)));
        AddLabel(LauncherLoc.IntroExistingFolderChoice, muted: true);
        var inPlace = AddButton(LauncherLoc.UseFolderInPlace, primary: true, null, wide: true);
        var copyPrivate = AddButton(LauncherLoc.CopyThenDownload, primary: false, null, wide: true);
        AddLink(LauncherLoc.LinkBackToDownload, () => { ShowDownload(); return Task.CompletedTask; });
        inPlace.Click += async (_, _) => await ImportExistingAsync(resolved, useInPlace: true);
        copyPrivate.Click += async (_, _) => await ImportExistingAsync(resolved, useInPlace: false);
    }

    async Task ImportExistingAsync(string source, bool useInPlace)
    {
        if (!TryWorkflow(out var current)) { ShowAddServer(); return; }
        var ok = await RunSteamDownloadPageAsync((qr, progress, ct) =>
            current.ImportExistingAsync(source, useInPlace, qr, s => SetStatus(s), progress, ProgressReporter(), ct));
        if (!ok) { ShowDownload(status.Text); return; }
        await NextAsync();
    }

    // ---------- Install ----------

    void ShowInstall(ClientSource source)
    {
        if (!TryWorkflow(out var current)) { ShowAddServer(); return; }
        pageInstallSource = source;
        Page(InstallStep, LauncherLoc.TitleInstallFromSource(source.Description),
            LauncherLoc.IntroInstallFromSource(global::AionLauncher.Install.Name, source.Description, current.TargetFor(source.Folder)));
        AddLabel(LauncherLoc.WindowsFirewallOnce, muted: true);
        async Task RunInstall()
        {
            if (await RunAsync(ct => current.InstallAsync(source, s => SetStatus(s), ProgressReporter(), ct))) { await NextAsync(); return; }
            AddButton(LauncherLoc.ButtonTryAgain, primary: true, async () => await NextAsync());
        }
        BeginInvoke(async () => await RunInstall());
        rebuildPage = () => { if (pageInstallSource is { } s) ShowInstall(s); };
    }

    // ---------- Play ----------

    void ShowPlay()
    {
        if (!TryWorkflow(out var current)) { ShowAddServer(); return; }
        Page(PlayStep, LauncherLoc.TitleReadyToPlay, null);
        var who = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, S(14)) };
        var signedIn = new Label { AutoSize = true, ForeColor = Muted, Text = LauncherLoc.SignedInOnServer(current.Profile.Username ?? "", current.Config.Name), Margin = new Padding(0, S(2), S(6), 0) };
        var signOut = new LinkLabel { AutoSize = true, Text = LauncherLoc.LinkSignOut, LinkColor = Accent, ActiveLinkColor = Accent, Margin = new Padding(0, S(2), 0, 0) };
        var changeAccount = new LinkLabel { AutoSize = true, Text = LauncherLoc.LinkChangeAccount, LinkColor = Accent, ActiveLinkColor = Accent, Margin = new Padding(0, S(2), S(10), 0) };
        changeAccount.LinkClicked += (_, _) => ShowSignIn();
        var servers = new LinkLabel { AutoSize = true, Text = LauncherLoc.LinkChangeServer, LinkColor = Accent, ActiveLinkColor = Accent, Margin = new Padding(0, S(2), S(10), 0) };
        servers.LinkClicked += (_, _) => ShowServers();
        who.Controls.AddRange([signedIn, signOut, changeAccount, servers]);
        stack.Controls.Add(who);
        AddLabel(LauncherLoc.LabelClientVersion, muted: true, size: 9F).Margin = new Padding(0, 0, 0, S(4));
        var versions = ClientVersions.All(current.Config);
        var versionBox = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, Width = ContentWidth, BackColor = Input, ForeColor = Text1,
            Font = new Font("Segoe UI", 10.5F), Margin = new Padding(0, 0, 0, S(6)), Cursor = Cursors.Hand,
        };
        foreach (var version in versions) versionBox.Items.Add(version.Name);
        versionBox.SelectedIndex = Math.Max(0, versions.ToList().FindIndex(v => v.Id == current.Version.Id));
        stack.Controls.Add(versionBox);
        var versionNote = AddLabel("", muted: true, size: 9F);
        void DescribeVersion()
        {
            var version = current.Version;
            var folder = version.IsSteam ? ClientVersions.SteamFolder(version, current.Config, steam ??= Workflow.FindSteam()) : version.ClientPath ?? current.InstallFolder;
            versionNote.Text = version.IsSteam
                ? LauncherLoc.VersionNoteSteam(folder)
                : LauncherLoc.VersionNotePrivate(folder ?? "");
        }
        DescribeVersion();
        versionBox.SelectedIndexChanged += async (_, _) =>
        {
            var chosen = versions[versionBox.SelectedIndex];
            if (chosen.Id == current.Version.Id) return;
            if (!await RunAsync(ct => current.ChooseVersionAsync(chosen, ct), versionBox)) return;
            if (!current.Version.IsSteam && !current.Installed) { await NextAsync(); return; }
            DescribeVersion();
        };
        var patchPaks = AddCheck(LauncherLoc.PatchPaksCheck, settings.AllowClientPatchPaks);
        patchPaks.Margin = new Padding(0, 0, 0, S(8));
        var play = AddButton(LauncherLoc.ButtonPlay, primary: true, null, wide: true);
        play.Height = S(56); play.Font = new Font("Segoe UI Semibold", 14F);
        AcceptButton = play;
        AddLabel(LauncherLoc.PlayFirewallNote(Install.Name), muted: true);

        var tools = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, S(18), 0, S(4)) };
        var verify = MakeButton(LauncherLoc.ButtonVerifyRepair); var repair = MakeButton(LauncherLoc.ButtonRepairFirewall); var uninstall = MakeButton(LauncherLoc.ButtonUninstall);
        var openLogs = MakeButton(LauncherLoc.ButtonOpenLogFolder); var copyDiag = MakeButton(LauncherLoc.ButtonCopyDiagnostics);
        foreach (var button in new[] { verify, repair, openLogs, copyDiag, uninstall }) { button.Width = S(150); button.Height = S(34); }
        tools.Controls.AddRange([verify, repair, openLogs, copyDiag, uninstall]);
        stack.Controls.Add(tools);
        Control[] all = [play, verify, repair, openLogs, copyDiag, uninstall, signOut, changeAccount, servers, versionBox];

        signOut.LinkClicked += async (_, _) =>
        {
            await current.Account.SignOutAsync();
            current.Profile.SetSession(null, null);
            settings.Save();
            ShowSignIn();
        };
        play.Click += async (_, _) =>
        {
            settings.AllowClientPatchPaks = patchPaks.Checked;
            settings.Save();
            var found = steam ??= Workflow.FindSteam();
            if (!current.Config.TokenLaunchEnabled && found is null) { ShowNoSteam(); return; }
            var ok = await RunAsync(async ct =>
            {
                using var game = await current.PlayAsync(found, s => SetStatus(s), ProgressReporter(), ct);
                if (LauncherDiagnostics.LastUserFacingRedirectMessage is { } redirectWarn
                    && LauncherDiagnostics.LastRedirectSummary?.StartsWith("REDIRECT FAILED", StringComparison.Ordinal) == true)
                    SetStatus(redirectWarn, error: true);
                else
                    SetStatus(LauncherLoc.StatusPlaying);
                WindowState = FormWindowState.Minimized;
                await game.WaitForExitAsync(CancellationToken.None);
                // The client may hand over to child processes; wait for the whole copy to close.
                while (Elevated.GameRunning(current.GameFolder ?? current.InstallFolder!)) await Task.Delay(2000, CancellationToken.None);
                WindowState = FormWindowState.Normal;
                SetStatus(LauncherLoc.StatusGameClosed);
            }, all);
            if (!ok) WindowState = FormWindowState.Normal;
        };
        verify.Click += async (_, _) =>
        {
            var repairFiles = false;
            if (!await RunAsync(async ct =>
            {
                SetStatus(LauncherLoc.StatusCheckingAllFiles);
                var result = await current.VerifyAllAsync(ProgressReporter(), ct);
                if (result.Ok)
                {
                    SetStatus(LauncherLoc.AllFilesMatch(result.Checked));
                    return;
                }
                repairFiles = MessageBox.Show(this, LauncherLoc.DialogVerifyRepairDownload(result.Problem!),
                        Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
                if (!repairFiles) SetStatus(LauncherLoc.ProblemChooseVerify(result.Problem!), true);
            }, all)) return;
            if (!repairFiles) return;
            if (!await RunSteamDownloadPageAsync((qr, progress, ct) => current.RepairFilesAsync(qr, progress, ProgressReporter(), ct))) return;
            SetStatus(LauncherLoc.AllFilesMatchShort);
        };
        repair.Click += async (_, _) => await RunAsync(async _ =>
        {
            SetStatus(LauncherLoc.StatusRestoringFirewall);
            SetStatus(await current.RepairFirewallAsync() ? LauncherLoc.FirewallRestored : LauncherLoc.FirewallRepairFailed);
        }, all);
        openLogs.Click += (_, _) =>
        {
            var folder = LauncherDiagnostics.LogsFolder ?? LauncherDiagnostics.LogsDirectoryFor(AppContext.BaseDirectory);
            Directory.CreateDirectory(folder);
            if (LauncherDiagnostics.LogFilePath is { } file) LauncherPlatform.RevealInExplorer(file);
            else LauncherPlatform.RevealInExplorer(folder);
        };
        copyDiag.Click += (_, _) =>
        {
            if (LauncherDiagnostics.LogFilePath is null)
            {
                SetStatus(LauncherLoc.DiagnosticsNoLog, error: true);
                return;
            }
            var report = LauncherDiagnostics.BuildClipboardReport(Install.Version, LauncherDiagnostics.ResolveSourceCommit(), [
                $"server={current.Config.Name} client={current.Version.Id}",
                $"redirect={LauncherDiagnostics.LastRedirectSummary ?? "n/a"}",
            ]);
            Clipboard.SetText(report);
            SetStatus(LauncherLoc.DiagnosticsCopied);
        };
        uninstall.Click += async (_, _) =>
        {
            if (MessageBox.Show(this, LauncherLoc.DialogRemoveLauncher(Install.Name), Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            if (await UninstallAsync(all)) Close();
        };
        rebuildPage = ShowPlay;
    }

    // ---------- Page building ----------

    void Page(int newStep, string title, string? intro)
    {
        StopTimer();
        step = newStep;
        rail.Invalidate();
        heading.Text = title;
        AcceptButton = null;
        // Disposed after the current event: Page often runs from a click on one of these controls.
        var old = stack.Controls.Cast<Control>().ToArray();
        stack.Controls.Clear();
        BeginInvoke(() => { foreach (var control in old) control.Dispose(); });
        SetStatus("");
        if (intro is not null) AddLabel(intro, muted: true).Margin = new Padding(0, 0, 0, S(16));
    }

    void Every(int milliseconds, Func<Task> action)
    {
        StopTimer();
        var running = false;
        tick = async (_, _) =>
        {
            if (running || work is not null) return;
            running = true;
            try { await action(); } finally { running = false; }
        };
        timer.Interval = milliseconds;
        timer.Tick += tick;
        timer.Start();
    }

    void StopTimer()
    {
        timer.Stop();
        if (tick is not null) timer.Tick -= tick;
        tick = null;
    }

    Button MakeButton(string text, bool primary = false)
    {
        var button = new Button
        {
            Text = text, AutoSize = false, Height = S(40), Width = S(170), FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand,
            BackColor = primary ? Accent : Panel, ForeColor = primary ? OnAccent : Text1,
            Font = new Font("Segoe UI Semibold", 10F), Margin = new Padding(0, 0, S(8), 0),
        };
        button.FlatAppearance.BorderColor = primary ? Accent : Line;
        button.FlatAppearance.MouseOverBackColor = primary ? AccentHover : PanelHover;
        button.EnabledChanged += (_, _) => button.BackColor = button.Enabled ? (primary ? Accent : Panel) : Line;
        return button;
    }

    Button AddButton(string text, bool primary, Func<Task>? onClick, bool wide = false)
    {
        var button = MakeButton(text, primary);
        if (wide) { button.Width = ContentWidth; button.Tag = "wide"; }
        button.Margin = new Padding(0, S(4), 0, S(12));
        if (onClick is not null) button.Click += async (_, _) => await onClick();
        stack.Controls.Add(button);
        return button;
    }

    Label AddLabel(string text, bool muted = false, float size = 10F)
    {
        var label = new Label { Text = text, AutoSize = true, UseMnemonic = false, MaximumSize = new Size(ContentWidth, 0), ForeColor = muted ? Muted : Text1, Font = new Font("Segoe UI", size), Margin = new Padding(0, 0, 0, S(8)) };
        stack.Controls.Add(label);
        return label;
    }

    CheckBox AddCheck(string text, bool isChecked)
    {
        var check = new CheckBox { Text = text, AutoSize = true, Checked = isChecked, ForeColor = Text1, Margin = new Padding(0, 0, 0, S(12)), Cursor = Cursors.Hand };
        stack.Controls.Add(check);
        return check;
    }

    TextBox AddInput(bool password = false)
    {
        var input = new TextBox { Width = ContentWidth, BackColor = Input, ForeColor = Text1, BorderStyle = BorderStyle.FixedSingle, UseSystemPasswordChar = password, Margin = new Padding(0, 0, 0, S(12)), Font = new Font("Segoe UI", 11F) };
        stack.Controls.Add(input);
        return input;
    }

    void AddLink(string text, Func<Task> onClick)
    {
        var link = new LinkLabel { Text = text, AutoSize = true, LinkColor = Accent, ActiveLinkColor = Accent, Margin = new Padding(0, S(4), 0, S(8)) };
        link.LinkClicked += async (_, _) => await onClick();
        stack.Controls.Add(link);
    }

    void AddLink(string text, Action onClick) => AddLink(text, () => { onClick(); return Task.CompletedTask; });

    /// <summary>A checklist line: a mark, what is (or is not) in place, and an optional button that fixes it.</summary>
    sealed class Requirement(Label mark, Label text, Button? fix)
    {
        public Button? Fix => fix;
        public bool Ok { get; private set; }
        public void Set(bool ok, string message)
        {
            Ok = ok;
            mark.Text = ok ? "✓" : "✗";
            mark.ForeColor = ok ? Good : Danger;
            text.Text = message;
            if (fix is not null) fix.Visible = !ok;
        }
    }

    Requirement AddRequirement(string? fixText)
    {
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, S(8)), Tag = "requirement" };
        var mark = new Label { AutoSize = false, Width = S(24), Height = S(30), Font = new Font("Segoe UI Semibold", 12F), TextAlign = ContentAlignment.MiddleLeft };
        var text = new Label { AutoSize = false, Width = fixText is null ? ContentWidth - S(24) : ContentWidth - S(24) - S(130), Height = S(30), TextAlign = ContentAlignment.MiddleLeft };
        row.Controls.AddRange([mark, text]);
        Button? fix = null;
        if (fixText is not null)
        {
            fix = MakeButton(fixText); fix.Width = S(124); fix.Height = S(30); fix.Margin = Padding.Empty;
            row.Controls.Add(fix);
        }
        stack.Controls.Add(row);
        return new Requirement(mark, text, fix);
    }

    void SetStatus(string text, bool error = false)
    {
        if (InvokeRequired) { BeginInvoke(() => SetStatus(text, error)); return; }
        status.Text = text; status.ForeColor = error ? Danger : Muted;
    }

    IProgress<(long Done, long Total)> ProgressReporter() => new Progress<(long Done, long Total)>(p =>
    {
        progress.Visible = true;
        progress.Value = p.Total == 0 ? 0 : (int)Math.Clamp(p.Done * 1000 / p.Total, 0, 1000);
    });

    /// <summary>Runs one task with the given controls disabled; errors go to the status line. True when it finished.</summary>
    async Task<bool> RunAsync(Func<CancellationToken, Task> action, params Control[] disable)
    {
        foreach (var control in disable) control.Enabled = false;
        using var cancel = new CancellationTokenSource();
        work = cancel;
        try { await action(cancel.Token); return true; }
        catch (OperationCanceledException) { SetStatus(LauncherLoc.StatusCancelled); return false; }
        catch (AccountException error) when (workflow is not null && !workflow.Account.SignedIn && step != SignInStep)
        {
            workflow.Profile.SetSession(null, null);
            settings.Save();
            ShowSignIn(error.Message);
            return false;
        }
        catch (Exception error) when (error is LauncherException or AccountException or SteamDownloadException or InvalidDataException or IOException
            or UnauthorizedAccessException or TimeoutException or HttpRequestException or SteamKit2.SteamKitWebRequestException or SteamKit2.Authentication.AuthenticationException)
        { SetStatus(error.Message, error: true); return false; }
        finally
        {
            if (work == cancel) work = null;
            progress.Visible = false;
            foreach (var control in disable) if (!control.IsDisposed) control.Enabled = true;
            RefreshLanguageSwitch();
        }
    }

    static string Gb(long bytes) => $"{bytes / 1e9:0.0} GB";

    static void Open(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });

    // ---------- Step rail ----------

    sealed class Rail : System.Windows.Forms.Panel
    {
        public Rail() { DoubleBuffered = true; ResizeRedraw = true; }
    }

    /// <summary>A flat progress bar in the launcher's colours (Value 0-1000).</summary>
    sealed class Bar : Control
    {
        int value;
        public Bar() { DoubleBuffered = true; ResizeRedraw = true; }
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public int Value { get => value; set { this.value = Math.Clamp(value, 0, 1000); Invalidate(); } }
        protected override void OnPaint(PaintEventArgs e)
        {
            using var back = new SolidBrush(Line);
            using var fill = new SolidBrush(Accent);
            e.Graphics.FillRectangle(back, ClientRectangle);
            e.Graphics.FillRectangle(fill, 0, 0, Width * value / 1000, Height);
        }
    }

    void PaintRail(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        // Night sky fading into the page, with a thin gold edge.
        using (var sky = new LinearGradientBrush(rail.ClientRectangle, Color.FromArgb(28, 34, 56), Background, LinearGradientMode.Vertical))
            g.FillRectangle(sky, rail.ClientRectangle);
        using (var edge = new LinearGradientBrush(new Rectangle(rail.Width - S(2), 0, S(2), rail.Height), Accent, Color.FromArgb(0, Accent), LinearGradientMode.Vertical))
            g.FillRectangle(edge, rail.Width - S(2), 0, S(2), rail.Height);
        // The emblem, then the game and server names under it.
        var textTop = RailTextTop;
        if (Emblem is not null)
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(Emblem, new Rectangle(S(24), S(18), S(72), S(72)));
        }
        TextRenderer.DrawText(g, Game, new Font("Segoe UI Black", 15F), new Point(S(22), textTop), Accent);
        var serverName = workflow is { } session ? session.Config.Name : Install.Name;
        TextRenderer.DrawText(g, serverName, new Font("Segoe UI Semibold", 11F), new Rectangle(S(24), textTop + S(34), rail.Width - S(36), S(44)), Text1,
            TextFormatFlags.WordBreak);
        TextRenderer.DrawText(g, "v" + Install.Version, new Font("Segoe UI", 8.5F), new Point(S(24), textTop + S(62)), Muted);
        var top = RailStepsTop; var gap = RailStepGap; var size = S(28); var x = S(24);
        for (var i = 0; i < Steps.Length; i++)
        {
            var y = top + i * gap;
            if (i < Steps.Length - 1)
                using (var pen = new Pen(i < step ? Accent : Line, S(2))) g.DrawLine(pen, x + size / 2, y + size + S(4), x + size / 2, y + gap - S(4));
            var circle = new Rectangle(x, y, size, size);
            var done = i < step; var current = i == step;
            if (done) using (var brush = new SolidBrush(Accent)) g.FillEllipse(brush, circle);
            else using (var pen = new Pen(current ? Accent : Line, S(2))) g.DrawEllipse(pen, circle);
            TextRenderer.DrawText(g, done ? "✓" : (i + 1).ToString(), new Font("Segoe UI Semibold", 10F), circle,
                done ? OnAccent : current ? Accent : Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            TextRenderer.DrawText(g, Steps[i], new Font(current ? "Segoe UI Semibold" : "Segoe UI", 10.5F), new Point(x + size + S(14), y + S(4)),
                current ? Text1 : done ? Muted : Color.FromArgb(110, 106, 94));
        }
    }
}
