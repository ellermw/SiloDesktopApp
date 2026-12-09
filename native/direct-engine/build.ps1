<#
.SYNOPSIS
Builds SiloPlayer.DirectEngine.exe reproducibly and writes engine.json and
THIRD-PARTY-NOTICES.txt beside it.

.DESCRIPTION
Windows PowerShell 5.1. The build uses the contract's flags
(docs/direct-connections-client.md, "Build"): CGO_ENABLED=0, GOOS=windows,
GOARCH=amd64, GOTOOLCHAIN=local, GOWORK=off, -trimpath, -buildvcs=false and
-ldflags "-s -w -buildid=". The same source and Go toolchain give the same
bytes. Go's caches and temporary files go where the parameters say, never to
their defaults on C:.

Steps:
  1. Check the toolchain is the Go version go.mod names.
  2. go mod verify: the module cache matches go.sum.
  3. Build the binary into OutDir.
  4. Build an audit copy with the same flags but its symbol table kept, and
     fail when the binary links a denylisted package or function (below).
  5. Write engine.json: the SHA-256 and length of the binary as built, before
     any code signing; a hash of the source it was built from; the Go version;
     the shunpike, quic-go fork and Tailscale fork versions; the protocol
     revisions.
  6. Write THIRD-PARTY-NOTICES.txt from the license files of every module
     linked into the Windows binary (go list -deps), read from the module
     cache, and the Go distribution's own license.

.PARAMETER GoRoot
The Go distribution to build with.

.PARAMETER OutDir
Where the binary, engine.json and THIRD-PARTY-NOTICES.txt are written.
Defaults to libs\direct-engine in the repository.

.PARAMETER AlsoDeny
Extra symbol patterns (regular expressions) to deny, for checking that the
denylist check fails when it should.

.PARAMETER AlsoDenyPackages
Extra package paths to deny, for the same check.
#>
[CmdletBinding(PositionalBinding = $false)]
param(
    [string]$GoRoot = 'D:\SiloPlayer-work\tools\go1.27.5\go',
    [string]$GoCache = 'D:\SiloPlayer-work\tools\gocache',
    [string]$GoModCache = 'D:\SiloPlayer-work\tools\gopath\pkg\mod',
    [string]$GoPath = 'D:\SiloPlayer-work\tools\gopath',
    [string]$GoTmpDir = 'D:\SiloPlayer-work\tools\gotmp',
    [string]$OutDir = '',
    [string[]]$AlsoDeny = @(),
    [string[]]$AlsoDenyPackages = @()
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0

$source = $PSScriptRoot
$repo = (Resolve-Path (Join-Path $source '..\..')).Path
if ($OutDir -eq '') { $OutDir = Join-Path $repo 'libs\direct-engine' }
$exeName = 'SiloPlayer.DirectEngine.exe'
$ldflags = '-s -w -buildid='

# ---------------------------------------------------------------------------
# Denylist. The helper writes no file and no registry value, installs no
# service and changes no route, DNS setting or firewall rule. magicsock links
# several Tailscale packages that can do those things (net/dns,
# wgengine/router, net/tstun, util/winutil, atomicfile, tka) for the parts of
# them it uses; the linker drops the functions nothing calls. The check
# therefore works at two levels:
#   - packages that exist only for a denied purpose must not be linked at all;
#   - functions that do a denied thing must not be in the binary.
# ---------------------------------------------------------------------------

# Package paths; a trailing "/..." also matches every package below.
$deniedPackages = @(
    'tailscale.com/logpolicy',          # log files and log upload
    'tailscale.com/logtail/...',        # log upload and its on-disk buffer (filch)
    'tailscale.com/log/...',            # file and socket-stat loggers
    'tailscale.com/ipn',                # tailscaled prefs and state store interfaces
    'tailscale.com/ipn/store/...',      # state stores (files, registry, cloud)
    'tailscale.com/ipn/ipnlocal',
    'tailscale.com/ipn/ipnserver',
    'tailscale.com/ipn/localapi',
    'tailscale.com/ipn/ipnauth',
    'tailscale.com/ipn/conffile',
    'tailscale.com/paths',              # state directory paths
    'tailscale.com/wgengine',           # the userspace engine that owns a TUN device
    'tailscale.com/wgengine/router/osrouter', # OS route and firewall programming
    'tailscale.com/wgengine/netstack',  # the netstack data plane
    'tailscale.com/net/tshttpproxy',    # proxy discovery (the helper uses no proxy)
    'tailscale.com/wf',                 # Windows Filtering Platform rules
    'inet.af/wf',
    'tailscale.com/util/syspolicy/source', # registry policy store
    'tailscale.com/util/winutil/policy',
    'tailscale.com/util/winutil/s4u',
    'tailscale.com/util/osdiag',
    'tailscale.com/clientupdate/...',   # self-update, which installs software
    'tailscale.com/feature/taildrop',   # file transfer to disk
    'tailscale.com/tsd',
    'golang.org/x/sys/windows/svc/...', # service install and control, event log
    'golang.zx2c4.com/wireguard/windows/services',
    'golang.zx2c4.com/wireguard/windows/conf'
) + $AlsoDenyPackages

# Function symbols (regular expressions on the names go tool nm prints).
$deniedSymbols = @(
    # Registry writers
    '^(golang\.org/x/sys/windows/registry|internal/syscall/windows/registry)\.(CreateKey|DeleteKey|Key\.Set[A-Za-z]*|Key\.DeleteValue|regCreateKeyEx|regSetValueEx|regDeleteKey|regDeleteValue)$',
    '^tailscale\.com/util/winutil\.(SetReg[A-Za-z]*|DeleteReg[A-Za-z]*)$',
    # Service install and control
    '^golang\.org/x/sys/windows\.(CreateService|OpenSCManager|DeleteService|ChangeServiceConfig2?|StartService|ControlService)$',
    # DNS configuration (NRPT registry rules, adapter DNS, ipconfig /flushdns and /registerdns)
    '^tailscale\.com/net/dns\.(NewOSConfigurator|NewManager|Flush|flushCaches|registerDNS)$',
    '^tailscale\.com/net/dns\.\(\*(windowsManager|nrptRuleDatabase|Manager)\)\.',
    # Routes, addresses, interfaces, TUN devices, firewall
    '^golang\.zx2c4\.com/wireguard/windows/tunnel/winipcfg\.(LUID\.(Set|Add|Delete|Flush)[A-Za-z]*|\(\*Mib[A-Za-z0-9]+\)\.(Create|Set|Delete)[A-Za-z]*)$',
    '^golang\.zx2c4\.com/wintun\.(CreateAdapter|OpenAdapter|\(\*Adapter\)\..*)$',
    '^tailscale\.com/wgengine/router\.(New|newUserspaceRouter[A-Za-z]*|\(\*(winRouter|firewallTweaker)\)\..*)$',
    '^tailscale\.com/net/tstun\.(New|Wrap|WrapTAP)$',
    'Fwpm[A-Za-z]*',
    # Files: state, logs, disk config, qlog traces
    '^tailscale\.com/atomicfile\.(WriteFile|Rename)$',
    '^tailscale\.com/tka\.(ChonkDir|\(\*FS\)\..*)$',
    '^tailscale\.com/envknob\.(ApplyDiskConfig|Setenv)$',
    '^os\.(WriteFile|Create|Mkdir|MkdirAll|MkdirTemp|Rename|Symlink|Link|Truncate|Chmod|Chtimes|Chown|Lchown)$',
    '^github\.com/quic-go/quic-go/qlog\.DefaultConnectionTracer$',
    '^github\.com/quic-go/quic-go/qlogwriter\.(NewFileSeq|NewConnectionFileSeq)$'
) + $AlsoDeny

function Invoke-Go {
    param([string[]]$GoArgs, [switch]$Capture)
    $go = Join-Path $GoRoot 'bin\go.exe'
    if ($Capture) {
        $out = & $go @GoArgs
        if ($LASTEXITCODE -ne 0) { throw ('go ' + ($GoArgs -join ' ') + ' failed with exit code ' + $LASTEXITCODE) }
        return $out
    }
    & $go @GoArgs
    if ($LASTEXITCODE -ne 0) { throw ('go ' + ($GoArgs -join ' ') + ' failed with exit code ' + $LASTEXITCODE) }
}

function Write-TextFile([string]$Path, [string]$Text) {
    $utf8 = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($Path, $Text, $utf8)
}

# --- Environment: everything Go reads is set here, nothing is inherited. ---
foreach ($name in @('GOFLAGS', 'GOEXPERIMENT', 'GODEBUG', 'GOAMD64', 'GOROOT_FINAL', 'GOENV', 'CC', 'CXX', 'CGO_CFLAGS', 'CGO_LDFLAGS')) {
    Remove-Item -ErrorAction SilentlyContinue "Env:$name"
}
$env:GOENV = 'off'
$env:GOROOT = $GoRoot
$env:GOPATH = $GoPath
$env:GOCACHE = $GoCache
$env:GOMODCACHE = $GoModCache
$env:GOTMPDIR = $GoTmpDir
$env:GOTOOLCHAIN = 'local'
$env:GOWORK = 'off'
$env:CGO_ENABLED = '0'
$env:GOOS = 'windows'
$env:GOARCH = 'amd64'
$env:GOAMD64 = 'v1'
$env:GOFLAGS = '-mod=readonly'
foreach ($d in @($GoCache, $GoTmpDir, $OutDir)) { New-Item -ItemType Directory -Force $d | Out-Null }

Push-Location $source
try {
    # 1. Toolchain
    $goMod = Get-Content -Raw (Join-Path $source 'go.mod')
    if ($goMod -notmatch '(?m)^go (\d+\.\d+(\.\d+)?)\s*$') { throw 'go.mod names no Go version' }
    $wantGo = 'go' + $Matches[1]
    $haveGo = (Invoke-Go @('env', 'GOVERSION') -Capture | Select-Object -First 1).Trim()
    if ($haveGo -ne $wantGo) { throw "The toolchain at $GoRoot is $haveGo; go.mod asks for $wantGo." }
    Write-Host "Go: $haveGo"

    # 2. Module cache integrity
    Invoke-Go @('mod', 'verify')

    # 3. Build
    $exe = Join-Path $OutDir $exeName
    Invoke-Go @('build', '-trimpath', '-buildvcs=false', "-ldflags=$ldflags", '-o', $exe, '.')

    # 4. Denylist. A package is linked when any of its symbols (code, data or
    # type descriptors) is in the binary; the import graph alone also holds
    # packages whose every function the linker dropped.
    $audit = Join-Path $GoTmpDir ('direct-engine-audit-' + [guid]::NewGuid().ToString('N') + '.exe')
    try {
        Invoke-Go @('build', '-trimpath', '-buildvcs=false', '-ldflags=-buildid=', '-o', $audit, '.')
        $symbols = Invoke-Go @('tool', 'nm', $audit) -Capture
    } finally {
        Remove-Item -Force -ErrorAction SilentlyContinue $audit
    }
    $packagePatterns = foreach ($d in $deniedPackages) {
        if ($d.EndsWith('/...')) { [regex]::Escape($d.Substring(0, $d.Length - 4)) + '(?:/[A-Za-z0-9_-]+)*' }
        else { [regex]::Escape($d) }
    }
    $packageRegex = New-Object System.Text.RegularExpressions.Regex('(?:^|[^A-Za-z0-9_./-])(' + ($packagePatterns -join '|') + ')\.')
    $denyRegex = New-Object System.Text.RegularExpressions.Regex(($deniedSymbols | ForEach-Object { '(?:' + $_ + ')' }) -join '|')
    $lineRegex = New-Object System.Text.RegularExpressions.Regex('^\s*[0-9a-fA-F]*\s+([A-Za-z])\s+(.+)$')
    $linkedDenied = @()
    $seenPackages = @{}
    $functionCount = 0
    $symbolCount = 0
    foreach ($line in $symbols) {
        $m = $lineRegex.Match($line)
        if (-not $m.Success) { continue }
        $symbolCount++
        $name = $m.Groups[2].Value
        $pm = $packageRegex.Match($name)
        if ($pm.Success -and -not $seenPackages.ContainsKey($pm.Groups[1].Value)) {
            $seenPackages[$pm.Groups[1].Value] = $true
            $linkedDenied += ($pm.Groups[1].Value + ' (package; for example ' + $name + ')')
        }
        if ($m.Groups[1].Value -eq 'T' -or $m.Groups[1].Value -eq 't') {
            $functionCount++
            if ($denyRegex.IsMatch($name)) { $linkedDenied += "$name (function)" }
        }
    }
    if ($functionCount -lt 1000) { throw "The symbol table lists only $functionCount functions; the denylist check cannot be trusted." }
    if ($linkedDenied.Count -gt 0) {
        Remove-Item -Force -ErrorAction SilentlyContinue $exe
        throw ("The binary links denylisted code:`n  " + (($linkedDenied | Sort-Object -Unique) -join "`n  "))
    }
    $graph = Invoke-Go @('list', '-deps', '.') -Capture
    $graphOnly = @($graph | Where-Object { $p = $_; @($deniedPackages | Where-Object { $p -eq $_ -or ($_.EndsWith('/...') -and ($p -eq $_.Substring(0, $_.Length - 4) -or $p.StartsWith($_.Substring(0, $_.Length - 3)))) }).Count -gt 0 })
    Write-Host ("Denylist: {0} symbols ({1} functions) checked, none denied." -f $symbolCount, $functionCount)
    foreach ($p in $graphOnly) { Write-Host "  $p is imported, but none of its code is linked." }

    # 5. engine.json
    $bytes = [System.IO.File]::ReadAllBytes($exe)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $hash = (($sha.ComputeHash($bytes) | ForEach-Object { $_.ToString('x2') }) -join '')
    $buildInfo = Invoke-Go @('version', '-m', $exe) -Capture
    $mods = @{}
    $pendingDep = $null
    foreach ($line in $buildInfo) {
        $f = $line.Trim() -split '\s+'
        if ($f.Count -ge 3 -and $f[0] -eq 'dep') { $mods[$f[1]] = @{ version = $f[2]; replace = $null }; $pendingDep = $f[1] }
        elseif ($f.Count -ge 3 -and $f[0] -eq '=>' -and $pendingDep) { $mods[$pendingDep].replace = @{ path = $f[1]; version = $f[2] } }
        else { $pendingDep = $null }
    }
    function Get-ModuleText([string]$path) {
        if (-not $mods.ContainsKey($path)) { throw "The binary's build information does not list $path." }
        $m = $mods[$path]
        if ($m.replace) { return ('{{"path":"{0}","version":"{1}","replaced_by":"{2}","replaced_version":"{3}"}}' -f $path, $m.version, $m.replace.path, $m.replace.version) }
        return ('{{"path":"{0}","version":"{1}"}}' -f $path, $m.version)
    }
    $shunpikeDir = (Invoke-Go @('list', '-m', '-f', '{{.Dir}}', 'github.com/darthShadow/shunpike') -Capture | Select-Object -First 1).Trim()
    $typesGo = Get-Content -Raw (Join-Path $shunpikeDir 'coordination\protocol\types.go')
    if ($typesGo -notmatch '(?m)^const Revision = "([^"]+)"') { throw 'protocol.Revision not found in the shunpike module.' }
    $revision = $Matches[1]
    $lf = "`n"
    # The source the binary was built from: every non-test .go file, go.mod and
    # go.sum of this directory, as "<name> <sha256>" lines in ordinal name
    # order. tests/SiloPlayer.Tests/DirectEngineAssetTests.cs computes the same
    # value, so a change to the source without a rebuild fails the unit tests.
    $sourceNames = @(Get-ChildItem -LiteralPath $source -File |
        Where-Object { ($_.Name -like '*.go' -and $_.Name -notlike '*_test.go') -or $_.Name -eq 'go.mod' -or $_.Name -eq 'go.sum' } |
        ForEach-Object { $_.Name })
    [Array]::Sort($sourceNames, [StringComparer]::Ordinal)
    $listing = ''
    foreach ($n in $sourceNames) {
        $fileHash = (($sha.ComputeHash([System.IO.File]::ReadAllBytes((Join-Path $source $n))) | ForEach-Object { $_.ToString('x2') }) -join '')
        $listing += $n + ' ' + $fileHash + $lf
    }
    $sourceHash = (($sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($listing)) | ForEach-Object { $_.ToString('x2') }) -join '')
    $json = '{' + $lf +
        '  "file": "' + $exeName + '",' + $lf +
        '  "sha256": "' + $hash + '",' + $lf +
        '  "length": ' + $bytes.Length + ',' + $lf +
        '  "hash_of": "the binary as built, before code signing",' + $lf +
        '  "source_sha256": "' + $sourceHash + '",' + $lf +
        '  "go_version": "' + $haveGo + '",' + $lf +
        '  "goos": "windows",' + $lf +
        '  "goarch": "amd64",' + $lf +
        '  "build_flags": "CGO_ENABLED=0 GOTOOLCHAIN=local GOWORK=off -trimpath -buildvcs=false -ldflags \"' + $ldflags + '\"",' + $lf +
        '  "modules": {' + $lf +
        '    "shunpike": ' + (Get-ModuleText 'github.com/darthShadow/shunpike') + ',' + $lf +
        '    "quic_go": ' + (Get-ModuleText 'github.com/quic-go/quic-go') + ',' + $lf +
        '    "tailscale": ' + (Get-ModuleText 'tailscale.com') + $lf +
        '  },' + $lf +
        '  "control_protocol": 1,' + $lf +
        '  "protocol_revisions": ["' + $revision + '"]' + $lf +
        '}' + $lf
    Write-TextFile (Join-Path $OutDir 'engine.json') $json

    # 6. THIRD-PARTY-NOTICES.txt
    $fmt = '{{if not .Standard}}{{.ImportPath}}|{{.Dir}}|{{with .Module}}{{.Path}}|{{.Version}}|{{.Dir}}|{{with .Replace}}{{.Path}} {{.Version}}{{end}}{{end}}{{end}}'
    $pkgInfo = Invoke-Go @('list', '-deps', '-f', $fmt, '.') -Capture
    $modules = @{}
    foreach ($line in $pkgInfo) {
        if ($line -eq '') { continue }
        $f = $line.Split('|')
        if ($f.Count -lt 6 -or $f[2] -eq '' -or $f[2] -eq 'silo.local/direct-engine') { continue }
        $key = $f[2]
        if (-not $modules.ContainsKey($key)) { $modules[$key] = @{ version = $f[3]; dir = $f[4]; replace = $f[5]; files = @{} } }
        # License files at the module root and in every directory from the
        # package up to it (some packages carry their own, e.g. tempfork).
        $dir = $f[1]
        $modDir = $f[4].TrimEnd('\')
        while ($true) {
            foreach ($lic in (Get-ChildItem -LiteralPath $dir -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -match '^(LICEN[CS]E|COPYING|NOTICE|PATENTS)(\..*)?$' })) {
                $modules[$key].files[$lic.FullName] = $true
            }
            if ($dir.TrimEnd('\') -ieq $modDir -or $dir.Length -le $modDir.Length) { break }
            $dir = Split-Path -Parent $dir
        }
    }
    $sb = New-Object System.Text.StringBuilder
    $rule = ('=' * 78)
    [void]$sb.Append('Third-party notices for ' + $exeName + $lf + $lf)
    [void]$sb.Append('Generated by native/direct-engine/build.ps1 from the license files that the Go' + $lf)
    [void]$sb.Append('module cache holds for every module linked into the Windows amd64 build' + $lf)
    [void]$sb.Append('(go list -deps), and from the Go distribution, whose standard library and' + $lf)
    [void]$sb.Append('runtime are linked into every Go program.' + $lf)
    $goLicenses = @('LICENSE', 'PATENTS') | ForEach-Object { Join-Path $GoRoot $_ } | Where-Object { Test-Path $_ }
    $sections = @(@{ title = "Go standard library and runtime ($haveGo)"; files = $goLicenses; root = $GoRoot })
    $missing = @()
    foreach ($key in ($modules.Keys | Sort-Object)) {
        $m = $modules[$key]
        $title = "$key $($m.version)"
        if ($m.replace -ne '') { $title += " => $($m.replace)" }
        $files = @($m.files.Keys | Sort-Object)
        if ($files.Count -eq 0) { $missing += $title }
        $sections += @{ title = $title; files = $files; root = $m.dir }
    }
    if ($missing.Count -gt 0) { throw ("No license file found for:`n  " + ($missing -join "`n  ")) }
    foreach ($s in $sections) {
        [void]$sb.Append($lf + $rule + $lf + $s.title + $lf + $rule + $lf)
        foreach ($file in $s.files) {
            $rel = $file.Substring($s.root.TrimEnd('\').Length).TrimStart('\').Replace('\', '/')
            $text = [System.IO.File]::ReadAllText($file).Replace("`r`n", $lf).TrimEnd() + $lf
            [void]$sb.Append($lf + '--- ' + $rel + ' ---' + $lf + $lf + $text)
        }
    }
    Write-TextFile (Join-Path $OutDir 'THIRD-PARTY-NOTICES.txt') $sb.ToString()

    Write-Host "Built $exe"
    Write-Host ("  length {0} bytes, sha256 {1}" -f $bytes.Length, $hash)
    Write-Host ("  notices: {0} modules plus the Go distribution" -f $modules.Count)
} finally {
    Pop-Location
}
