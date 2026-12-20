[CmdletBinding()]
param([string]$SigningThumbprint,[string]$TimestampServer,[string]$Output=(Join-Path $PSScriptRoot '../out'))
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot
function Invoke-DotNet {
    & dotnet @args
    if($LASTEXITCODE){throw 'Build step failed'}
}
function Protect-ReleaseFile([string]$Path) {
    if (!$SigningThumbprint) {return}
    & signtool.exe sign /sha1 $SigningThumbprint /fd SHA256 /tr $TimestampServer /td SHA256 $Path
    if($LASTEXITCODE){throw 'Signing failed'}
    & signtool.exe verify /pa /all $Path
    if($LASTEXITCODE){throw 'Signature verification failed'}
}
if($SigningThumbprint -and $TimestampServer -notlike 'https://*'){throw 'Provide an approved timestamp server'}
if(Test-Path $Output){throw 'Select a new empty output directory'}
$Output=(New-Item -ItemType Directory -Path $Output).FullName
Invoke-DotNet build (Join-Path $root 'Balancer.slnx') -c Release
Invoke-DotNet run --project (Join-Path $root 'Tests') -c Release --no-build
& (Join-Path $root 'Tests/Installer.ps1')
Copy-Item -Path (Join-Path $PSScriptRoot '*.ps1') -Exclude Build.ps1 -Destination $Output
foreach($file in Get-ChildItem $Output -Filter '*.ps1'){Protect-ReleaseFile $file.FullName}
foreach($project in 'Host','Controller'){
    $target=Join-Path $Output $project
    $extra=@()
    if ($project -eq 'Controller') {$extra=@("-p:KitDir=$Output")}
    Invoke-DotNet publish (Join-Path $root $project) -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -o $target @extra
    foreach ($file in Get-ChildItem $target -Filter '*.exe'){
        Protect-ReleaseFile $file.FullName
        Move-Item -Path $file.FullName -Destination $Output
    }
}
if(!$SigningThumbprint){Write-Warning 'Unsigned development builds cannot be installed.'}
Get-ChildItem $Output -File | Get-FileHash -Algorithm SHA256 | Select-Object Hash,@{Name='File';Expression={Split-Path $_.Path -Leaf}} |
    Export-Csv -Path (Join-Path $Output 'checksums.csv') -NoTypeInformation
