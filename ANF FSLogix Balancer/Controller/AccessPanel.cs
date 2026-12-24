using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;

namespace Balancer;

sealed partial class Connections
{
    static readonly string Shell = Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe");
    internal static async Task IdentityGuide(Options? options=null)
    {
        using var setup=new IdentitySetup();
        var result=await setup.Repair(options,Form.ActiveForm!);
        MessageBox.Show(result.NeedsIdentity?"Identity pending. Recheck access after Azure finishes provisioning.":
            result.Missing.Length>0?"Read access pending. Recheck these scopes before continuing.\r\n"+string.Join("\r\n",result.Missing):
            $"Verified Azure read access on {result.Passed.Length} scopes. No further action needed.","Azure access");
    }
    void AddReadiness()
    {
        var page=Page("Access and readiness");
        Heading(page,"1   Azure identity and AVD","Use the VM’s managed service principal for Azure REST access. The Windows service uses its own domain identity for SMB and Kerberos.");
        Row(page,("Check & repair Azure access",()=>IdentityGuide(state.Settings)),("Check readiness",CheckAccess));
        Heading(page,"2   Windows authentication","Prepare HTTPS first. Check the port-specific HTTP name below. Registration needs delegated AD permission. If denied, give the command to your directory administrator. Never remove another service’s registration.");
        Row(page,("Check domain and SPN",()=>Spn(false)),("Register missing SPN",()=>Spn(true)),("Check pilot receipts",Evidence));
        Heading(page,"3   File permissions","In the NetApp account open Active Directory connections → Edit → Administrators. Preserve every existing entry. Add only the account name shown below, without the domain. This grants privileges across the connection. Recheck after saving. Test copy and restore on disposable data before enabling balancing.");
        Row(page,("Open NetApp accounts",()=>Open("https://portal.azure.com/#browse/Microsoft.NetApp%2FnetAppAccounts")),("Service logon policy",()=>Open(Path.Combine(Environment.SystemDirectory,"secpol.msc"))));
        page.Controls.Add(results);
    }
    readonly TextBox results=new(){Width=780,Height=230,Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Vertical};
    async Task CheckAccess()
    {
        state=await refresh();
        results.Text="Checking configured shares and Azure permissions as the running service…";
        results.Lines=await AdminClient.Call<string[]>(new Request("readiness"),95);
        notes.Text=state.Probes;
        await Spn(false);
    }
    async Task Spn(bool repair)
    {
        if(repair && !Confirm("Register the missing HTTP service name on the controller domain account?"))return;
        notes.Text=await RunSpn(repair)+"\r\n"+state.Probes;
    }
    internal static async Task<string> RunSpn(bool repair)
    {
        const string script="""
        $ErrorActionPreference='Stop'
        $svc=Get-CimInstance Win32_Service -Filter "Name='AnfBalancer'"
        $account=$svc.StartName
        if($account -notmatch '^[\w.-]+\\[\w.$-]+$'){throw 'Verify domain service logon in Services'}
        "ANF Administrators entry  "+($account -split '\\')[-1]
        if(!(Test-ComputerSecureChannel)){throw 'Domain trust failed. Check DNS, time and secure channel.'}
        "Domain trust OK"
        $boot=Get-Content (Join-Path $env:ProgramFiles 'ANF Balancer\service.json') -Raw|ConvertFrom-Json
        $uri=[uri]$boot.Endpoint
        if(!$uri -or $uri.Scheme -ne 'https' -or $uri.IsDefaultPort -or $uri.Host -ne [Net.Dns]::GetHostEntry($env:COMPUTERNAME).HostName){throw 'Prepare HTTPS on a dedicated port first'}
        $spn="HTTP/$($uri.Host):$($uri.Port)"
        $sid=([System.Security.Principal.NTAccount]$account).Translate([System.Security.Principal.SecurityIdentifier])
        $tool=Join-Path $env:SystemRoot 'System32\setspn.exe'
        $domain=(Get-CimInstance Win32_ComputerSystem).Domain
        $spns=@()
        $entry=$null
        try {
            $entry=[ADSI]"LDAP://$domain/<SID=$($sid.Value)>"
            $entry.RefreshCache(@('servicePrincipalName'))
            $spns=@($entry.Properties['servicePrincipalName'])
        } catch {
            $entry=$null
            $spns=@(& $tool -L $account 2>$null | ForEach-Object { $_.Trim() } | Where-Object { $_ -like 'HTTP/*' })
        }
        if($spns -contains $spn){"Registered $spn on $account";exit 0}
        "Review registration of $spn for $account."
        if($repair){
            & $tool -S $spn $account
            if($LASTEXITCODE){throw 'Registration failed. Check duplicates and delegated permission.'}
            if($entry){
                $entry.RefreshCache(@('servicePrincipalName'))
                if($entry.Properties['servicePrincipalName'] -notcontains $spn){throw 'Recheck after replication'}
            } else {
                $check=@(& $tool -L $account 2>$null | ForEach-Object { $_.Trim() })
                if($check -notcontains $spn){throw 'Recheck after replication'}
            }
        }
        & $tool -F -Q $spn
        if($LASTEXITCODE -ne 0){"Confirm ownership with a directory administrator before registration."}
        exit 0
        """;
        var message=await Kit.Run(Shell,"-NoProfile","-NonInteractive","-Command",(repair?"$repair=$true;":"$repair=$false;")+script);
        if(repair)message=await RunSpn(false);
        Audit(message.Contains("Review")&&!repair?4215:1111,message);
        return message;
    }
}
