using Aion.Launcher;

namespace Aion.Launcher.Core.Tests;

public sealed class TokenLaunchTests
{
    static LauncherConfig SampleConfig() =>
        new("Test", "https://example", "127.0.0.1", 8087, "test");

    [Fact]
    public void Token_launch_is_the_default_and_can_be_turned_off()
    {
        Assert.True(SampleConfig().TokenLaunchEnabled);
        Assert.False((SampleConfig() with { TokenLaunch = false }).TokenLaunchEnabled);
    }

    [Fact]
    public void Bootstrap_base_url_has_no_launch_code()
    {
        Assert.Equal("http://127.0.0.1:8087", SampleConfig().BootstrapBaseUrl);
    }

    [Fact]
    public void Host_runtime_derives_the_launch_authorization_file()
    {
        var config = SampleConfig() with { HostRuntime = @"C:\game\.start-all\runtime" };
        Assert.Equal(Path.Combine(@"C:\game\.start-all\runtime", "launch-authorization.json"), config.LaunchAuthorizationFile);
        Assert.Null(SampleConfig().LaunchAuthorizationFile);
    }

    [Fact]
    public void Token_arguments_carry_authn_token_and_the_launch_parameter_without_steam()
    {
        var version = ClientVersions.Selected(SampleConfig()) with
        {
            LaunchArgs = ["-steam", "-lp:abc", "-saveddirsuffix=Steam", "-authnToken:old", "-log", "-log"],
        };
        var args = ClientVersions.TokenArguments("test", "ABCDEF", version);
        // -steam and the version's own -lp/-authnToken/-saveddirsuffix are stripped; our GLOBAL_LIVE -lp
        // (the launch gate) is added so the client starts without Steam and off the hosts file.
        Assert.Equal(
            ["-NoDebugExecBindings", "-saveddirsuffix=test", "-authnToken:ABCDEF", "-lp:" + ClientVersions.LaunchParameter(), "-log"],
            args);
    }

    [Fact]
    public void Launch_parameter_reproduces_the_official_global_live_blob()
    {
        // The client only accepts a -lp it can decrypt; GLOBAL_LIVE must match the official Steam value
        // byte for byte (base64(AES-256-ECB(plaintext, "LaunchParameterMakingKeyforAion2"))).
        Assert.Equal(
            "ygquBkDAOdLk9mpXnbmwwBC20APde3oJZRLELUEkBJefDPmnhl9xRC0kjSdQP34wm5XfkKf63+on2FwMbTMySlADK6unFxXQG7ygc9xqwBOLqKVDpoEKg5xfUgwT6QLKCZELDSpOQrzHvOLrb6mNgds5VAPQx/fUDJCP/EMTCt1TAMLSo6shB0XdVdBevAVY",
            ClientVersions.LaunchParameter());
    }

    [Fact]
    public void Token_arguments_need_an_authorization()
    {
        Assert.Throws<ArgumentException>(() => ClientVersions.TokenArguments("test", "", ClientVersions.Selected(SampleConfig())));
    }
}
