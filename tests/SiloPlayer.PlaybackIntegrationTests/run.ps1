param([Parameter(Mandatory = $true)][string] $AppDirectory)
$ErrorActionPreference = 'Stop'
$appPath = (Resolve-Path -LiteralPath $AppDirectory).Path
$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$referencePath = Join-Path $repoRoot ('.codex-tmp\playback-integration-reference-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $referencePath -Force | Out-Null
Copy-Item -Path (Join-Path $appPath '*.dll') -Destination $referencePath
Copy-Item -Path (Join-Path $appPath '*.pri') -Destination $referencePath
# WinUI references PRI content at build time, including assets embedded in the
# published application. Supply the source assets only in the test reference.
Copy-Item -LiteralPath (Join-Path $repoRoot 'src\SiloPlayer\Assets') -Destination $referencePath -Recurse
# The application also carries its update script as content, so the build looks for it beside the assembly.
Copy-Item -LiteralPath (Join-Path $appPath 'Updates') -Destination $referencePath -Recurse
dotnet build (Join-Path $PSScriptRoot 'SiloPlayer.PlaybackIntegrationTests.csproj') -nologo -v:q "-p:SiloPlayerAssemblyDirectory=$referencePath"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
# The initial-audio checks play a file with two audio tracks. Unless the caller supplies one, write a
# synthetic one: 20 seconds of Matroska with two mono 16-bit PCM tones, made here without other tools.
function New-TwoAudioFixture([string] $Path) {
    function Number([uint32] $Value) { $b = [BitConverter]::GetBytes($Value); [Array]::Reverse($b); return ,$b }
    function Real([double] $Value) { $b = [BitConverter]::GetBytes($Value); [Array]::Reverse($b); return ,$b }
    function Text([string] $Value) { return ,[Text.Encoding]::ASCII.GetBytes($Value) }
    function Element([string] $Id, [byte[][]] $Parts) {
        $body = New-Object IO.MemoryStream
        foreach ($part in $Parts) { $body.Write($part, 0, $part.Length) }
        $out = New-Object IO.MemoryStream
        for ($i = 0; $i -lt $Id.Length; $i += 2) { $out.WriteByte([Convert]::ToByte($Id.Substring($i, 2), 16)) }
        $size = [BitConverter]::GetBytes([uint64] $body.Length); [Array]::Reverse($size); $size[0] = 1
        $out.Write($size, 0, 8); $body.WriteTo($out)
        return ,$out.ToArray()
    }
    function Track([uint32] $Number, [uint32] $Default) {
        return ,(Element 'AE' @((Element 'D7' @(,(Number $Number))), (Element '73C5' @(,(Number (1000 + $Number)))), (Element '83' @(,(Number 2))),
            (Element '88' @(,(Number $Default))), (Element '9C' @(,(Number 0))), (Element '22B59C' @(,(Text 'eng'))), (Element '86' @(,(Text 'A_PCM/INT/LIT'))),
            (Element 'E1' @((Element 'B5' @(,(Real 8000))), (Element '9F' @(,(Number 1))), (Element '6264' @(,(Number 16)))))))
    }
    $segment = New-Object 'Collections.Generic.List[byte[]]'
    $segment.Add((Element '1549A966' @((Element '2AD7B1' @(,(Number 1000000))), (Element '4D80' @(,(Text 'synthetic'))), (Element '5741' @(,(Text 'synthetic'))), (Element '4489' @(,(Real 20000))))))
    $segment.Add((Element '1654AE6B' @((Track 1 1), (Track 2 0))))
    for ($second = 0; $second -lt 20; $second++) {
        $cluster = New-Object 'Collections.Generic.List[byte[]]'
        $cluster.Add((Element 'E7' @(,(Number ($second * 1000)))))
        for ($block = 0; $block -lt 10; $block++) {
            foreach ($track in 1, 2) {
                $data = New-Object byte[] 1604
                $data[0] = 0x80 -bor $track; $data[1] = [byte](($block * 100) -shr 8); $data[2] = [byte](($block * 100) -band 0xFF); $data[3] = 0x80
                $hz = if ($track -eq 1) { 440 } else { 660 }
                for ($i = 0; $i -lt 800; $i++) {
                    $sample = [int16][Math]::Round(2000 * [Math]::Sin(2 * [Math]::PI * $hz * ($second * 8000 + $block * 800 + $i) / 8000))
                    $data[4 + 2 * $i] = [byte]($sample -band 0xFF); $data[5 + 2 * $i] = [byte](($sample -shr 8) -band 0xFF)
                }
                $cluster.Add((Element 'A3' @(,$data)))
            }
        }
        $segment.Add((Element '1F43B675' $cluster.ToArray()))
    }
    $header = Element '1A45DFA3' @((Element '4286' @(,(Number 1))), (Element '42F7' @(,(Number 1))), (Element '42F2' @(,(Number 4))), (Element '42F3' @(,(Number 8))),
        (Element '4282' @(,(Text 'matroska'))), (Element '4287' @(,(Number 4))), (Element '4285' @(,(Number 2))))
    [IO.File]::WriteAllBytes($Path, [byte[]]($header + (Element '18538067' $segment.ToArray())))
}
if ([string]::IsNullOrWhiteSpace($env:SILO_CORE_AUDIO_FIXTURE_PATH)) {
    $env:SILO_CORE_AUDIO_FIXTURE_PATH = Join-Path $referencePath 'two-audio-tracks.mkv'
    New-TwoAudioFixture $env:SILO_CORE_AUDIO_FIXTURE_PATH
}
& (Join-Path $PSScriptRoot 'bin\Debug\net10.0-windows10.0.22621.0\win-x64\SiloPlayer.PlaybackIntegrationTests.exe')
exit $LASTEXITCODE
