using System.Diagnostics;
using SiloPlayer.Core.Services.Updates;

namespace SiloPlayer.UpdateHost;

internal static class UpdateFirewall
{
    private const string SiloCastRule="Private LAN receiver",DirectEngineRule="direct connections";
    internal static void Authorize(string executable)
    {
        Run(InstallationFirewallRules.DeleteSiloCast(executable),required:false,SiloCastRule);
        Run(InstallationFirewallRules.AddSiloCast(executable),required:true,SiloCastRule);
    }
    internal static void Retire(string executable)=>Run(InstallationFirewallRules.DeleteSiloCast(executable),required:true,SiloCastRule);
    // Not required: without the rule the helper still reaches most servers (replies to its own outbound
    // UDP pass the firewall), so a failed add is recorded and never blocks or fails the update.
    internal static void AuthorizeDirectEngine(string helper)
    {
        try
        {
            Run(InstallationFirewallRules.DeleteDirectEngine(helper),required:false,DirectEngineRule);
            Run(InstallationFirewallRules.AddDirectEngine(helper),required:true,DirectEngineRule);
        }
        catch(Exception ex) when(ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {Console.Error.WriteLine($"The direct connections firewall rule could not be added: {ex.GetType().Name}");}
    }
    // A version without a helper has no rule to remove, so this never fails the cleanup either.
    internal static void RetireDirectEngine(string helper)
    {
        try{Run(InstallationFirewallRules.DeleteDirectEngine(helper),required:false,DirectEngineRule);}
        catch(Exception ex) when(ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {Console.Error.WriteLine($"The direct connections firewall rule could not be removed: {ex.GetType().Name}");}
    }
    private static void Run(string[] args,bool required,string rule)
    {
        var start=new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"netsh.exe"))
            {UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden};
        foreach(var arg in args)start.ArgumentList.Add(arg);
        using var process=Process.Start(start)??throw new IOException($"The {rule} rule could not be created.");
        if(!process.WaitForExit(15000) || (required && process.ExitCode!=0))throw new IOException($"The {rule} rule could not be updated.");
        // Retain previous-version authorization until its activation has been confirmed.
    }
}
