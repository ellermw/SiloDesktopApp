using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Models.Updates;
using SiloPlayer.Core.Services.Updates;

namespace SiloPlayer.Tests;

/// <summary>
/// How the direct-connection helper travels into the installed product: the app project copies it to
/// DirectEngine\, installer/build.ps1 checks it against its record before signing, the installer and the
/// elevated updater keep its firewall rule, and a live helper keeps its version directory in use.
/// </summary>
public sealed class DirectEnginePackagingTests
{
    private const string HelperName = "SiloPlayer.DirectEngine.exe";

    [Fact]
    public async Task DirectEngine_build_check_accepts_the_pinned_helper_and_refuses_every_mismatch()
    {
        var root = Path.Combine(Path.GetTempPath(), "silo-direct-engine-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var binary = new byte[1024 * 1024 + 4096];
            RandomNumberGenerator.Fill(binary);
            binary[0] = (byte)'M'; binary[1] = (byte)'Z';
            var hash = Convert.ToHexString(SHA256.HashData(binary));
            var other = (byte[])binary.Clone();
            other[^1] ^= 0xFF;

            void Case(string name, byte[]? source, string? record, bool publishHelper = true, byte[]? publishedHelper = null, bool publishRecord = true)
            {
                var sourceDirectory = Path.Combine(root, name, "source");
                var published = Path.Combine(root, name, "published");
                Directory.CreateDirectory(sourceDirectory);
                Directory.CreateDirectory(published);
                if (source is not null) File.WriteAllBytes(Path.Combine(sourceDirectory, HelperName), source);
                File.WriteAllText(Path.Combine(sourceDirectory, "engine.json"), record ?? Record(hash.ToLowerInvariant(), binary.Length));
                File.WriteAllText(Path.Combine(sourceDirectory, "THIRD-PARTY-NOTICES.txt"), "notices");
                if (publishHelper) File.WriteAllBytes(Path.Combine(published, HelperName), publishedHelper ?? source ?? binary);
                if (publishRecord) File.Copy(Path.Combine(sourceDirectory, "engine.json"), Path.Combine(published, "engine.json"));
                File.Copy(Path.Combine(sourceDirectory, "THIRD-PARTY-NOTICES.txt"), Path.Combine(published, "THIRD-PARTY-NOTICES.txt"));
            }
            Case("good", binary, null);
            Case("missing", null, null, publishHelper: false);
            Case("lfs-pointer", Encoding.ASCII.GetBytes($"version https://git-lfs.github.com/spec/v1\noid sha256:{hash.ToLowerInvariant()}\nsize {binary.Length}\n"), null);
            var notPe = (byte[])binary.Clone(); notPe[0] = 0;
            Case("not-pe", notPe, Record(Convert.ToHexString(SHA256.HashData(notPe)), notPe.Length));
            Case("wrong-hash", binary, Record(Convert.ToHexString(SHA256.HashData(other)), binary.Length));
            Case("wrong-length", binary, Record(hash, binary.Length + 1));
            Case("published-missing", binary, null, publishHelper: false);
            Case("published-differs", binary, null, publishedHelper: other);
            Case("published-record-missing", binary, null, publishRecord: false);

            var results = await RunBuildFunctionAsync(root);
            Assert.Equal("ok:" + hash, results["good"]);
            Assert.Contains("The direct-connection helper is missing", results["missing"]);
            Assert.Contains("Git LFS pointer", results["lfs-pointer"]);
            Assert.Contains("is not a Windows PE binary", results["not-pe"]);
            Assert.Contains("does not match the sha256 in libs/direct-engine/engine.json", results["wrong-hash"]);
            Assert.Contains("not the length in libs/direct-engine/engine.json", results["wrong-length"]);
            Assert.Contains(@"The publish output has no DirectEngine\SiloPlayer.DirectEngine.exe", results["published-missing"]);
            Assert.Contains(@"The published DirectEngine\SiloPlayer.DirectEngine.exe differs", results["published-differs"]);
            Assert.Contains(@"The publish output has no DirectEngine\engine.json", results["published-record-missing"]);
            Assert.Equal(9, results.Count);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void DirectEngine_build_check_runs_after_the_libmpv_check_and_before_signing()
    {
        var build = Read("installer", "build.ps1");
        var definition = build.IndexOf("function Assert-DirectEngineAsset {", StringComparison.Ordinal);
        var call = build.IndexOf("$DirectEngineSha256 = Assert-DirectEngineAsset -SourceDirectory \"$RepoRoot\\libs\\direct-engine\" -PublishedDirectory (Join-Path $PublishDir 'DirectEngine')", StringComparison.Ordinal);
        var libmpv = build.IndexOf("throw \"Published libmpv-2.dll does not match the verified repository asset.\"", StringComparison.Ordinal);
        var signing = build.IndexOf("=== Signing locally produced and unsigned application binaries ===", StringComparison.Ordinal);
        Assert.True(libmpv > 0 && definition > libmpv && call > definition && signing > call,
            "engine.json records the unsigned binary, so the helper must be checked before signing changes its bytes.");
        // The signing stage covers every EXE under the publish root, which holds versions\<v>\DirectEngine.
        Assert.Contains("$PublishBinaries = Get-ChildItem $PublishRoot -Recurse -File -Include *.exe,*.dll", build);
        Assert.Contains("$PublishDir=Join-Path $PublishRoot \"versions\\$FourPartVersion\"", build);
        Assert.Contains("directEngineSha256=$DirectEngineSha256", build);
        Assert.True(build.IndexOf("engineSha256=$PublishedMpvHash", StringComparison.Ordinal)
            < build.IndexOf("directEngineSha256=$DirectEngineSha256", StringComparison.Ordinal));
        // The resource scan that refuses administration and editor files does not match the helper's folder.
        foreach (var pattern in new[] { "'Admin'", "'SetupWizard'", "'Impersonation'", "'MarkerEditor'" })
            Assert.Contains(pattern, build);
        Assert.DoesNotContain("admin", "DirectEngine/" + HelperName, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DirectEngine_files_are_copied_beside_the_app_in_build_and_publish_output()
    {
        var project = Read("src", "SiloPlayer", "SiloPlayer.csproj");
        var start = project.IndexOf("<None Include=\"..\\..\\libs\\direct-engine\\SiloPlayer.DirectEngine.exe;..\\..\\libs\\direct-engine\\engine.json;..\\..\\libs\\direct-engine\\THIRD-PARTY-NOTICES.txt\">", StringComparison.Ordinal);
        Assert.True(start > 0, "The app project must include the three libs/direct-engine files.");
        var item = project[start..project.IndexOf("</None>", start, StringComparison.Ordinal)];
        Assert.Contains("<CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>", item);
        Assert.Contains("<CopyToPublishDirectory>PreserveNewest</CopyToPublishDirectory>", item);
        Assert.Contains("<Link>DirectEngine\\%(Filename)%(Extension)</Link>", item);
    }

    [Fact]
    public void DirectEngine_installer_adds_and_removes_its_own_rule_and_keeps_the_SiloCast_rule()
    {
        var lines = Read("installer", "SiloInstaller.iss").ReplaceLineEndings("\n").Split('\n');
        const string program = @"program=""""{app}\versions\{#MyAppFourPartVersion}\DirectEngine\SiloPlayer.DirectEngine.exe""""";
        var run = Section(lines, "[Run]");
        var uninstall = Section(lines, "[UninstallRun]");
        var delete = $@"Filename: ""{{sys}}\netsh.exe""; Parameters: ""advfirewall firewall delete rule name=""""Silo Desktop Direct Connections"""" {program}""; Flags: runhidden waituntilterminated";
        var add = $@"Filename: ""{{sys}}\netsh.exe""; Parameters: ""advfirewall firewall add rule name=""""Silo Desktop Direct Connections"""" dir=in action=allow protocol=UDP {program} enable=yes profile=any""; Flags: runhidden waituntilterminated";
        Assert.Contains(delete, run);
        Assert.Contains(add, run);
        Assert.True(Array.IndexOf(run, delete) < Array.IndexOf(run, add));
        Assert.Contains(@"Filename: ""{sys}\netsh.exe""; Parameters: ""advfirewall firewall delete rule name=""""Silo Desktop Direct Connections""""""; Flags: runhidden waituntilterminated; RunOnceId: ""SiloDirectConnectionsFirewall""", uninstall);

        // The SiloCast rule is unchanged.
        Assert.Contains(@"Filename: ""{sys}\netsh.exe""; Parameters: ""advfirewall firewall add rule name=""""Silo Desktop SiloCast (Private LAN)"""" dir=in action=allow program=""""{app}\versions\{#MyAppFourPartVersion}\{#MyAppExeName}"""" enable=yes profile=private remoteip=localsubnet""; Flags: runhidden waituntilterminated", run);
        Assert.Contains(@"Filename: ""{sys}\netsh.exe""; Parameters: ""advfirewall firewall delete rule name=""""Silo Desktop SiloCast (Private LAN)""""""; Flags: runhidden waituntilterminated; RunOnceId: ""SiloCastPrivateLanFirewall""", uninstall);
        Assert.Single(lines, line => line.Contains("Silo Desktop SiloCast (Private LAN)", StringComparison.Ordinal) && line.StartsWith("Filename:", StringComparison.Ordinal) && line.Contains(" add rule ", StringComparison.Ordinal));

        // The installer's rule is the one the updater writes.
        var updater = string.Join(' ', InstallationFirewallRules.AddDirectEngine("PROGRAM")).Replace("program=PROGRAM", program.Replace("\"\"", "\""), StringComparison.Ordinal)
            .Replace("name=Silo Desktop Direct Connections", "name=\"Silo Desktop Direct Connections\"", StringComparison.Ordinal);
        Assert.Contains("Parameters: \"" + updater.Replace("\"", "\"\"") + "\"", add);
    }

    [Fact]
    public void DirectEngine_firewall_arguments_are_UDP_for_the_helper_only_and_SiloCast_is_unchanged()
    {
        const string helper = @"C:\Program Files\Silo Desktop Player\versions\1.2.3.0\DirectEngine\SiloPlayer.DirectEngine.exe";
        Assert.Equal(new[] { "advfirewall", "firewall", "add", "rule", "name=Silo Desktop Direct Connections", "dir=in", "action=allow",
            "protocol=UDP", "program=" + helper, "enable=yes", "profile=any" }, InstallationFirewallRules.AddDirectEngine(helper));
        Assert.Equal(new[] { "advfirewall", "firewall", "delete", "rule", "name=Silo Desktop Direct Connections", "program=" + helper },
            InstallationFirewallRules.DeleteDirectEngine(helper));
        Assert.DoesNotContain(InstallationFirewallRules.AddDirectEngine(helper), argument => argument.StartsWith("remoteip=", StringComparison.Ordinal) || argument.StartsWith("edge=", StringComparison.Ordinal));
        Assert.Equal(helper, InstallationFirewallRules.DirectEngineExecutable(@"C:\Program Files\Silo Desktop Player\versions\1.2.3.0"));
        Assert.Equal("DirectEngine/SiloPlayer.DirectEngine.exe", InstallationFirewallRules.DirectEngineInventoryPath);

        const string client = @"C:\Program Files\Silo Desktop Player\versions\1.2.3.0\SiloPlayer.exe";
        Assert.Equal(new[] { "advfirewall", "firewall", "add", "rule", "name=Silo Desktop SiloCast (Private LAN)", "dir=in", "action=allow",
            "program=" + client, "enable=yes", "profile=private", "remoteip=localsubnet" }, InstallationFirewallRules.AddSiloCast(client));
        Assert.Equal(new[] { "advfirewall", "firewall", "delete", "rule", "name=Silo Desktop SiloCast (Private LAN)", "program=" + client },
            InstallationFirewallRules.DeleteSiloCast(client));
    }

    [Fact]
    public void DirectEngine_rule_is_added_by_the_elevated_worker_only_for_the_verified_inventory_helper()
    {
        var worker = Read("src", "SiloPlayer.UpdateHost", "UpdateWorker.cs");
        var authorize = Body(worker, "public void AuthorizeNewClient(string executable)");
        var identity = authorize.IndexOf("SideBySideInstallation.VerifyInstalledClientIdentity(root,version);", StringComparison.Ordinal);
        var siloCast = authorize.IndexOf("UpdateFirewall.Authorize(executable);", StringComparison.Ordinal);
        var find = authorize.IndexOf("SideBySideInstallation.FindInstalledClientFile(root,version,InstallationFirewallRules.DirectEngineInventoryPath) is { } helper", StringComparison.Ordinal);
        var helper = authorize.IndexOf("UpdateFirewall.AuthorizeDirectEngine(helper);", StringComparison.Ordinal);
        Assert.True(identity > 0 && siloCast > identity && find > siloCast && helper > find);
        Assert.Single(authorize.Split("AuthorizeDirectEngine(").Skip(1));

        Assert.Contains("public void AuthorizeCurrentDirectEngine(string helper)=>UpdateFirewall.AuthorizeDirectEngine(helper);", worker);
        var retire = Body(worker, "public void RetireUnusedAuthorization(string versionDirectory)");
        var retireSiloCast = retire.IndexOf("UpdateFirewall.Retire(Path.Combine(versionDirectory,\"SiloPlayer.exe\"));", StringComparison.Ordinal);
        var retireHelper = retire.IndexOf("UpdateFirewall.RetireDirectEngine(InstallationFirewallRules.DirectEngineExecutable(versionDirectory));", StringComparison.Ordinal);
        Assert.True(retireHelper > 0 && retireSiloCast > retireHelper,
            "An already-missing SiloCast rule must not prevent the helper rule from being retired.");

        var firewall = Read("src", "SiloPlayer.UpdateHost", "UpdateFirewall.cs");
        // The SiloCast add still has to succeed; the helper's add and removal never fail the update.
        Assert.Contains("Run(InstallationFirewallRules.AddSiloCast(executable),required:true,SiloCastRule);", firewall);
        Assert.Contains("internal static void Retire(string executable)=>Run(InstallationFirewallRules.DeleteSiloCast(executable),required:true,SiloCastRule);", firewall);
        foreach (var method in new[] { "internal static void AuthorizeDirectEngine(string helper)", "internal static void RetireDirectEngine(string helper)" })
        {
            var body = firewall[firewall.IndexOf(method, StringComparison.Ordinal)..];
            body = body[..body.IndexOf("\n    }", StringComparison.Ordinal)];
            Assert.Contains("catch(Exception ex) when(ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)", body);
            Assert.Contains("Console.Error.WriteLine($\"The direct connections firewall rule could not be", body);
        }
    }

    [Fact]
    public void DirectEngine_process_counts_in_every_version_in_use_check()
    {
        Assert.Equal(new[] { "SiloPlayer", "SiloPlayer.UpdateHost", "SiloPlayer.DirectEngine" }, SideBySideInstallation.VersionProcessNames);
        var core = Read("src", "SiloPlayer.Core", "Services", "Updates", "SideBySideInstallation.cs");
        Assert.Contains("foreach (var name in VersionProcessNames)", Body(core, "public static bool? CheckVersionDirectoryUsage(string directory)"));
        var worker = Read("src", "SiloPlayer.UpdateHost", "UpdateWorker.cs");
        Assert.Contains("foreach(var name in SideBySideInstallation.VersionProcessNames)", Body(worker, "public bool IsVersionInUse(string versionDirectory)"));
    }

    [Fact]
    public void DirectEngine_helper_is_found_only_in_its_versions_verified_inventory()
    {
        using var installation = new Installation();
        installation.Initialize();
        Assert.Null(SideBySideInstallation.FindInstalledClientFile(installation.Root, "1.0.0.1", InstallationFirewallRules.DirectEngineInventoryPath));
        Assert.Throws<InvalidDataException>(() => SideBySideInstallation.VerifyInstalledClientFile(installation.Root, "1.0.0.1", InstallationFirewallRules.DirectEngineInventoryPath));

        var staged = SideBySideInstallation.Stage(installation.Root, installation.Package("1.0.0.2", directEngine: true), _ => { }, default);
        var helper = InstallationFirewallRules.DirectEngineExecutable(staged.VersionDirectory);
        Assert.Equal(Path.GetFullPath(helper), SideBySideInstallation.FindInstalledClientFile(installation.Root, "1.0.0.2", InstallationFirewallRules.DirectEngineInventoryPath));

        File.AppendAllText(helper, "changed");
        Assert.Throws<InvalidDataException>(() => SideBySideInstallation.FindInstalledClientFile(installation.Root, "1.0.0.2", InstallationFirewallRules.DirectEngineInventoryPath));
    }

    [Fact]
    public void DirectEngine_live_helper_keeps_its_version_directory_from_cleanup()
    {
        using var installation = new Installation();
        installation.Initialize();
        var staged = SideBySideInstallation.Stage(installation.Root, installation.Package("1.0.0.2", directEngine: true), _ => { }, default);
        // The staged version is now neither active nor previous: only a live process keeps it.
        SideBySideInstallation.Rollback(installation.Root, staged.TransactionId);
        var helper = InstallationFirewallRules.DirectEngineExecutable(staged.VersionDirectory);
        using var process = Process.Start(new ProcessStartInfo(helper)
        { ArgumentList = { "-n", "30", "127.0.0.1" }, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        try
        {
            Assert.True(SpinWait.SpinUntil(() => SideBySideInstallation.CheckVersionDirectoryUsage(staged.VersionDirectory) == true, 5000));
            SideBySideInstallation.CleanupOwnedVersions(installation.Root, SideBySideInstallation.IsVersionDirectoryInUse);
            Assert.True(File.Exists(Path.Combine(staged.VersionDirectory, "SiloPlayer.dll")));
            Assert.True(File.Exists(helper));
        }
        finally { if (!process.HasExited) process.Kill(true); process.WaitForExit(); }
        Assert.NotEqual(true, SideBySideInstallation.CheckVersionDirectoryUsage(staged.VersionDirectory));
    }

    private sealed class Installation : IDisposable
    {
        private readonly string sandbox = Path.Combine(Path.GetTempPath(), "silo-direct-engine-install-" + Guid.NewGuid().ToString("N"));
        public string Root => Path.Combine(sandbox, "installation");
        public Installation() => Directory.CreateDirectory(Root);

        public void Initialize()
        {
            var package = Package("1.0.0.1");
            var target = Path.Combine(Root, "versions", "1.0.0.1");
            Directory.CreateDirectory(target);
            foreach (var file in package.Manifest.Files)
                File.Copy(Path.Combine(package.Directory, "client", file.Path), Path.Combine(target, file.Path));
            SideBySideInstallation.Initialize(Root, package.Manifest);
        }

        public PreparedUpdatePackage Package(string version, bool directEngine = false)
        {
            var directory = Path.Combine(sandbox, Guid.NewGuid().ToString("N"));
            var entries = new List<UpdateFileEntry>();
            long offset = 0;
            void Add(string path, byte[] bytes)
            {
                var file = Path.Combine(directory, "client", path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllBytes(file, bytes);
                var hash = Convert.ToHexString(SHA256.HashData(bytes));
                entries.Add(new(path, bytes.Length, hash, offset++, 1, hash, "client"));
            }
            Add("SiloPlayer.exe", Encoding.UTF8.GetBytes("synthetic exe " + version));
            Add("SiloPlayer.dll", Encoding.UTF8.GetBytes("synthetic dll " + version));
            // A real, harmless program under the helper's name, so a live process has the helper's image path.
            if (directEngine)
                Add(InstallationFirewallRules.DirectEngineInventoryPath,
                    File.ReadAllBytes(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "ping.exe")));
            var manifest = new UpdateManifest(1, version, offset, new string('A', 64), entries, BootstrapProtocol: 1);
            var manifestPath = Path.Combine(directory, "manifest.json");
            File.WriteAllBytes(manifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest));
            return new(directory, manifestPath, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(manifestPath))), manifest);
        }

        public void Dispose() { try { Directory.Delete(sandbox, true); } catch { } }
    }

    private static string Record(string hash, long length) =>
        $$"""{"file":"{{HelperName}}","sha256":"{{hash}}","length":{{length}},"hash_of":"the binary as built, before code signing"}""";

    private static async Task<Dictionary<string, string>> RunBuildFunctionAsync(string root)
    {
        static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
        var script = Path.Combine(root, "probe.ps1");
        await File.WriteAllTextAsync(script, $$"""
            $ErrorActionPreference='Stop'
            $tokens=$null;$errors=$null
            $ast=[Management.Automation.Language.Parser]::ParseFile({{Quote(Path.Combine(TestRepository.Root, "installer", "build.ps1"))}},[ref]$tokens,[ref]$errors)
            if($errors.Count){throw 'build.ps1 has parsing errors'}
            $function=$ast.Find({param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Assert-DirectEngineAsset'},$true)
            if(!$function){throw 'The direct-connection helper check is missing'}
            . ([scriptblock]::Create($function.Extent.Text))
            $results=@{}
            foreach($case in Get-ChildItem -LiteralPath {{Quote(root)}} -Directory){
                try{$results[$case.Name]='ok:'+(Assert-DirectEngineAsset -SourceDirectory (Join-Path $case.FullName 'source') -PublishedDirectory (Join-Path $case.FullName 'published'))}
                catch{$results[$case.Name]='error:'+$_.Exception.Message}
            }
            ConvertTo-Json -Compress -InputObject $results
            """);
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(process.ExitCode == 0, await output + await error);
        return JsonSerializer.Deserialize<Dictionary<string, string>>(await output)!;
    }

    private static string[] Section(string[] lines, string header)
    {
        var start = Array.IndexOf(lines, header);
        Assert.True(start >= 0, header);
        var end = Array.FindIndex(lines, start + 1, line => line.StartsWith('['));
        return lines[(start + 1)..(end < 0 ? lines.Length : end)];
    }

    private static string Body(string source, string signature)
    {
        var body = source[source.IndexOf(signature, StringComparison.Ordinal)..];
        return body[..body.IndexOf("\n        }", StringComparison.Ordinal)];
    }

    private static string Read(params string[] parts) =>
        File.ReadAllText(Path.Combine([TestRepository.Root, .. parts])).ReplaceLineEndings("\n");
}
