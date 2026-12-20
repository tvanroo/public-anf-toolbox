#Requires -Version 5.1
# Read-only lab probe. Files must be signed out and offline. Does not change file content or ACLs.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^\\\\[^\\]+\\[^\\]+\\.+')][string]$Source,
    [Parameter(Mandatory)][ValidatePattern('^\\\\[^\\]+\\[^\\]+\\.+')][string]$Candidate
)
$ErrorActionPreference='Stop'
function Read-OfflineFolder {
    param([string]$Base)
    $root=Get-Item -LiteralPath $Base -Force
    if(!$root.PSIsContainer){ throw 'A profile folder is required' }
    $pending=[Collections.Generic.Stack[IO.FileSystemInfo]]::new()
    $pending.Push($root)
    $rows=[Collections.Generic.List[string]]::new()
    $hasContainer=$false
    while($pending.Count){
        $item=$pending.Pop()
        if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Reparse point requires review'}
        $rel=$item.FullName.Substring($root.FullName.Length)
        $sec=Get-Acl -LiteralPath $item.FullName -Audit
        $sddl=$sec.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::All)
        if(!$sddl){throw 'Missing security evidence'}
        $rows.Add("entry|$rel|$($item.Attributes)|$sddl")
        if($item -is [IO.DirectoryInfo]){
            foreach($child in $item.EnumerateFileSystemInfos()){$pending.Push($child)}
            continue
        }
        if($item.Extension -in '.vhd','.vhdx'){$hasContainer=$true}
        $streams=Get-Item -LiteralPath $item.FullName -Stream '*' -Force
        if(!$streams){throw 'Cannot verify file streams'}
        foreach($stream in $streams){
            if($stream.Stream -eq ':$DATA'){
                $handle=[IO.File]::Open($item.FullName,'Open','Read','Read')
                try {$hash=(Get-FileHash -InputStream $handle -Algorithm SHA256).Hash}
                finally {$handle.Dispose()}
                $rows.Add("bytes|$rel|$($stream.Length)|$hash")
            }else{
                throw 'Alternate data stream found. Manual verification is required.'
            }
        }
    }
    if(!$hasContainer){throw 'No VHD or VHDX file present'}
    $rows.Sort([StringComparer]::Ordinal)
    return $rows.ToArray()
}
if($Source.TrimEnd('\') -eq $Candidate.TrimEnd('\')){throw 'Supply distinct offline trees'}
$before=@(Read-OfflineFolder $Source)
$copy=@(Read-OfflineFolder $Candidate)
$after=@(Read-OfflineFolder $Source)
if((Compare-Object $before $after -CaseSensitive) -or (Compare-Object $before $copy -CaseSensitive)){
    throw 'The trees differ or the source changed. Preserve both copies.'
}
[pscustomobject]@{Result='Matching offline file evidence';Records=$before.Count;AuthorizesRemoval=$false}
