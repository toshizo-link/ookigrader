[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OldPackage,
    [Parameter(Mandatory)][string]$UpdateMedia
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:RUNNER_OS -ne 'Windows') {
    throw 'This test expects a disposable GitHub-hosted Windows runner.'
}
$isAdmin=([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (!$isAdmin) { throw 'Elevated test runner required.' }
$old=(Resolve-Path -LiteralPath $OldPackage).Path
$media=(Resolve-Path -LiteralPath $UpdateMedia).Path
$install=Join-Path $env:ProgramFiles 'Ooki Grader'
$data=Join-Path $env:ProgramData 'OokiGrader\Data'
$svc='OokiGrader.Host'
if ((Test-Path $data) -or (Test-Path $install) -or (Get-Service -Name $svc -ErrorAction SilentlyContinue)) { throw 'Expected a fresh runner.' }
$dns='ooki-smoke.test'
$port=14843
$origin="https://${dns}:$port"
$certOutput=Join-Path $env:ProgramData 'OokiSmokeCertificate'
$oldInventory=Get-Content -Raw -LiteralPath (Join-Path $old 'release-inventory.json') | ConvertFrom-Json
if ($oldInventory.version -ne '0.9.28') { throw 'Unexpected initial version.' }
$null=& (Join-Path $old 'New-OokiGraderCertificate.ps1') -PrimaryDnsName $dns -OutputDirectory $certOutput -CreateLocalCa -AcknowledgeLocalCaPrivateKeyRisk -Confirm:$false
$cert=Get-Content -Raw -LiteralPath (Join-Path $certOutput 'certificate-metadata.json') | ConvertFrom-Json
$null=& (Join-Path $old 'Install-OokiGrader.ps1') -PackageRoot $old -Version '0.9.28' -InstallRoot $install -DataRoot $data -HostCertificatePath $cert.hostCertificatePath -DnsName $dns -HttpsPort $port -SchoolSubnet '10.254.253.252/32' -ListenAddress '127.0.0.1' -ServiceName $svc -AllowChecksumVerifiedOnSitePackage -Confirm:$false
$manifest=Join-Path $data 'operations\installation.json'
function Assert-InstalledVersion([string]$version) {
    $entry=Get-Content -Raw -LiteralPath $manifest | ConvertFrom-Json
    $service=Get-CimInstance Win32_Service -Filter "Name='$svc'"
    $expected=Join-Path $install "versions\$version\OokiGrader.Host.exe"
    if ($entry.version -ne $version -or $service.State -ne 'Running' -or !$service.PathName.Contains($expected,[StringComparison]::OrdinalIgnoreCase)) {
        throw "Service or manifest did not switch to $version."
    }
    $health=Invoke-WebRequest -Uri "$origin/health/ready" -TimeoutSec 15 -NoProxy
    if ($health.StatusCode -ne 200) { throw 'Ready endpoint did not return 200.' }
}
Assert-InstalledVersion '0.9.28'
$web=[Microsoft.PowerShell.Commands.WebRequestSession]::new()
$user='upgrade-check'
$pw=[Guid]::NewGuid().ToString('N')+'!a1'
$csrf=''
function Call-Api([string]$method,[string]$route,$payload=$null) {
    $headers=@{'Origin'=$origin;'Idempotency-Key'=[Guid]::NewGuid().ToString()}
    if ($csrf) {$headers['X-CSRF-Token']=$csrf}
    $argsForRequest=@{Uri="$origin/api/v1$route";Method=$method;WebSession=$web;Headers=$headers;TimeoutSec=30;NoProxy=$true}
    if ($null -ne $payload) {
        $argsForRequest.ContentType='application/json; charset=utf-8'
        $argsForRequest.Body=($payload | ConvertTo-Json -Compress -Depth 8)
    }
    Invoke-RestMethod @argsForRequest
}
$bootstrap=(Get-Content -Raw -LiteralPath (Join-Path $data 'bootstrap-token.txt')).Trim()
$null=Call-Api POST '/bootstrap/complete' @{token=$bootstrap;username=$user;password=$pw;schoolName='Release QA';displayName='Test teacher'}
$null=Call-Api POST '/auth/login' @{username=$user;password=$pw}
$csrf=(Call-Api GET '/auth/csrf').token
$student=Call-Api POST '/students' @{studentNumber='SYNTHETIC-001';familyName='Test';givenName='Student';displayName='Test Student';gradeLabel='6';schoolClass='A';familyNameKana='テスト';givenNameKana='セイト'}
$settings=Call-Api PUT '/admin/school-manager' @{enabled=$true;dryRun=$true;username='dummy-upgrade';password=([Guid]::NewGuid().ToString('N'));baseUrl='https://fsm.flens.jp/'}
if (!$settings.configured -or !$settings.enabled -or !$settings.dryRun) {throw 'Test School Manager settings were not saved.'}
function Get-SecretHashes {
    $hashes=@(Get-ChildItem -LiteralPath (Join-Path $data 'secrets') -Recurse -File | ForEach-Object { (Get-FileHash -LiteralPath $_.FullName).Hash } | Sort-Object)
    if ($hashes.Count -eq 0) {throw 'Expected a protected synthetic credential.'}
    return ($hashes -join ',')
}
$beforeHashes=Get-SecretHashes
$entry=Join-Path $media 'Update-OokiGrader-Host.ps1'
# Launch the shipped PowerShell entry point invoked by the teacher's CMD; only the operator's answer is piped in.
# Only a synthetic disposable host is used. No volume is claimed to be encrypted.
'UPDATE WITHOUT BACKUP' | & "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -ExecutionPolicy Bypass -File $entry
if ($LASTEXITCODE -ne 0) {throw "Update media failed with exit code $LASTEXITCODE."}
Assert-InstalledVersion '1.0.0'
$web=[Microsoft.PowerShell.Commands.WebRequestSession]::new();$csrf=''
$null=Call-Api POST '/auth/login' @{username=$user;password=$pw}
$csrf=(Call-Api GET '/auth/csrf').token
$after=Call-Api GET "/students/$($student.id)"
$settings=Call-Api GET '/admin/school-manager'
if ($after.studentNumber -ne 'SYNTHETIC-001' -or !$settings.configured -or !$settings.enabled -or !$settings.dryRun -or $settings.username -ne 'dummy-upgrade' -or (Get-SecretHashes) -ne $beforeHashes) {throw 'Existing state changed during upgrade.'}
if (@((Call-Api GET '/admin/school-manager/deliveries').items).Count -ne 0) {throw 'An unexpected delivery was created.'}
$health=Call-Api GET '/admin/health'
if (!$health.maintenanceMode) {throw 'Expected the updater to leave maintenance on until administrator review.'}
$null=Call-Api POST '/admin/maintenance:exit' @{}
$newStudent=Call-Api POST '/students' @{studentNumber='SYNTHETIC-002';familyName='After';givenName='Upgrade';displayName='After Upgrade';gradeLabel='6';schoolClass='A';familyNameKana='テスト';givenNameKana='セイト'}
if (!$newStudent.id) {throw 'Post-upgrade write did not succeed.'}
Restart-Service -Name $svc
(Get-Service -Name $svc).WaitForStatus('Running',[TimeSpan]::FromSeconds(60))
$ready=$false
foreach ($attempt in 1..30) {
    try {Assert-InstalledVersion '1.0.0';$ready=$true;break} catch {Start-Sleep -Seconds 1}
}
if (!$ready) {throw 'Restarted service did not pass TLS readiness.'}
Write-Output 'PASS: 0.9.28 Windows service install, HTTPS readiness, shipped 1.0.0 updater, manifest and service-path change, saved login/student/School Manager credentials, exit maintenance, new student and service restart. No real sends or AI use.'
