namespace SiloPlayer.Core.Services.Updates;

/// <summary>
/// The netsh arguments of the inbound rules the elevated updater keeps for each installed version.
/// installer/SiloInstaller.iss writes the same rules on install and removes them on uninstall.
/// </summary>
public static class InstallationFirewallRules
{
    public const string SiloCastRuleName = "Silo Desktop SiloCast (Private LAN)";
    public const string DirectEngineRuleName = "Silo Desktop Direct Connections";

    /// <summary>The direct-connection helper inside a version directory, as the version's inventory names it.</summary>
    public const string DirectEngineInventoryPath = "DirectEngine/SiloPlayer.DirectEngine.exe";

    public static string DirectEngineExecutable(string versionDirectory) =>
        Path.Combine(versionDirectory, "DirectEngine", "SiloPlayer.DirectEngine.exe");

    public static string[] AddSiloCast(string executable) =>
    [
        "advfirewall", "firewall", "add", "rule", "name=" + SiloCastRuleName, "dir=in", "action=allow",
        "program=" + executable, "enable=yes", "profile=private", "remoteip=localsubnet",
    ];

    public static string[] DeleteSiloCast(string executable) =>
        ["advfirewall", "firewall", "delete", "rule", "name=" + SiloCastRuleName, "program=" + executable];

    // The server can be anywhere on the internet, so this rule cannot be limited to the local subnet. It is
    // limited to UDP and to this one program, which drops every packet the server's keys do not authenticate.
    // Without it Windows shows its "allow access" prompt the first time the helper binds its socket.
    public static string[] AddDirectEngine(string helper) =>
    [
        "advfirewall", "firewall", "add", "rule", "name=" + DirectEngineRuleName, "dir=in", "action=allow",
        "protocol=UDP", "program=" + helper, "enable=yes", "profile=any",
    ];

    public static string[] DeleteDirectEngine(string helper) =>
        ["advfirewall", "firewall", "delete", "rule", "name=" + DirectEngineRuleName, "program=" + helper];
}
