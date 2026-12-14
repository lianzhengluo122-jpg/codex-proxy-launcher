# Offline tests. This script does not open the launcher or connect to a proxy.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'CodexLauncher.exe'
if (!(Test-Path -LiteralPath $exe)) { throw 'Run src\build.cmd first.' }
$assembly = [Reflection.Assembly]::LoadFrom($exe)
$flags = [Reflection.BindingFlags]'NonPublic,Static'
$parse = $assembly.GetType('CodexProxy.NodeConfig').GetMethod('Parse', $flags)
$engine = $assembly.GetType('CodexProxy.Engine')
$hostFromLine = $engine.GetMethod('ForwardHost', $flags)
$target = $engine.GetMethod('Target', $flags)
$example = [IO.File]::ReadAllText((Join-Path $root 'codex-proxy.example.yaml'))
function Assert-InvalidNodeLayout([string]$Text) {
    try { $null = $parse.Invoke($null, @($Text)) }
    catch {
        if ($_.Exception.GetBaseException() -is [IO.InvalidDataException]) { return }
        throw
    }
    throw 'Config should have failed.'
}
Assert-InvalidNodeLayout $example
$ok = $example.Replace('expected-exit-ip: 192.0.2.1', 'expected-exit-ip: 203.0.113.10')
$ok = $ok.Replace('server: 192.0.2.1', 'server: 198.51.100.10')
$ok = $ok.Replace('00000000-0000-0000-0000-000000000000', [Guid]::NewGuid().ToString())
$ok = $ok.Replace(('A' * 43), ('B' * 42) + 'A').Replace('example.org','test.example.org')
if ($parse.Invoke($null, @($ok)) -ne '203.0.113.10') { throw 'Exit IPv4 mismatch.' }
Assert-InvalidNodeLayout ($ok.Replace('allow-lan: false', 'allow-lan: true'))
Assert-InvalidNodeLayout ($ok.Replace('mixed-port: 17897', 'mixed-port: 7890'))
Assert-InvalidNodeLayout ($ok.Replace('203.0.113.10','127.1'))
Assert-InvalidNodeLayout ($ok.Replace('port: 443','port: 70000'))
Assert-InvalidNodeLayout ($ok + [Environment]::NewLine + 'tun: {enable: true}')
$line = '[TCP] 127.0.0.1:51234 --> api.openai.com:443 match Match using CODEX-PROXY[Primary]'
$domain = $hostFromLine.Invoke($null, @($line))
if ($domain -ne 'api.openai.com' -or !$target.Invoke($null, @($domain))) { throw 'Missed target.' }
if ($hostFromLine.Invoke($null, @($line.Replace('CODEX-PROXY[Primary]', 'DIRECT'))) -ne '') { throw 'Direct route.' }
foreach ($domain in 'api.ipify.org','exampleopenai.com','chatgpt.com.invalid') {
    if ($target.Invoke($null, @($domain))) { throw 'False positive.' }
}
Write-Output 'PASS: config validation, exit selection and traffic recognition.'
