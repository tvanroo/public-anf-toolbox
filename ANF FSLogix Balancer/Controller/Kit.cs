using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Balancer;

static class Kit
{
    public static byte[] Read(string file)
    {
        using var src=Assembly.GetExecutingAssembly().GetManifestResourceStream("Kit."+file)
            ?? throw new InvalidOperationException("This build lacks signed deployment assets. Install the packaged release.");
        using var buffer=new MemoryStream();
        src.CopyTo(buffer);
        return buffer.ToArray();
    }
    public static string Template => Encoding.UTF8.GetString(Read("monitor.json"));
    static void Extract(string directory,string file)
    {
        using var stream=new FileStream(Path.Combine(directory,file),FileMode.CreateNew,FileAccess.Write);
        stream.Write(Read(file));
    }
    public static async Task<string> Run(string file, params string[] args)
    {
        var start=new ProcessStartInfo(file){RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false,CreateNoWindow=true};
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var p=Process.Start(start)!;
        var stdout=p.StandardOutput.ReadToEndAsync();
        var stderr=p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        if (p.ExitCode!=0) throw new InvalidOperationException($"Exit {p.ExitCode}. {await stderr} {await stdout}");
        return await stdout;
    }
    public static bool CheckUpgrade()
    {
        var installed=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"ANF Balancer","AnfBalancer.exe");
        if (string.Equals(installed,Environment.ProcessPath,StringComparison.OrdinalIgnoreCase) || !File.Exists(installed)) return true;
        using(var stream=File.OpenRead(installed))
            if(Convert.ToHexString(SHA256.HashData(stream)) is not ("BAE8B676FD3928E2ECC6CA49E8C0CB6C9CF09745314F1BE6C00BC4B46E494208" or "3DAC08E2849D4D3F4FBAF4917C197B1981D5333C29279A132463500461A9CAE4" or "9CD2DD69EA58662ECFC7ED903E379AC1CB3C41FFD13FC6F9200B7E30C6B7D5F9" or "DE10AF374D942631EBB61073FD5FAE6632B3807FDC45B83B3B4EDF11F0BEECCB" or "C639FC76EEEFB58137E05E1DDF14BE8246D15504AF6D47501E191383F9DEEE4C" or "02B2205A1314C274AEC8B13724C7EA891C7BA3CB61FABB8CB03611F08612F7EB")) return true;
        if(MessageBox.Show("Update the discovery service? Close the previous console first. Setup will verify this signed build, keep a backup and restart AnfBalancer. Settings and the discovery lock are retained.",
            "Upgrade discovery pilot",MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes) return false;
        string dir=Path.Combine(Path.GetDirectoryName(installed)!,"Setup-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        Extract(dir,"Update-Discovery.ps1");
        Run(Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe"),
            "-NoProfile","-NonInteractive","-File",Path.Combine(dir,"Update-Discovery.ps1"),"-Package",Environment.ProcessPath!).GetAwaiter().GetResult();
        return true;
    }
    public static async Task<string> Enable(string dns,string? thumbprint)
    {
        string dir=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"ANF Balancer","Setup-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string ps=Path.Combine(dir,"Enable-Endpoint.ps1");
        Extract(dir,"Enable-Endpoint.ps1");
        var args=new List<string>{"-NoProfile","-NonInteractive","-File",ps,"-DnsName",dns};
        if (thumbprint!=null) args.AddRange(["-Existing",thumbprint]);
        return await Run(Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe"),args.ToArray());
    }
    public static X509Certificate2[] Candidates(string dns)
    {
        using var store=new X509Store(StoreName.My,StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly);
        return store.Certificates.OfType<X509Certificate2>().Where(c=>c.HasPrivateKey && c.NotBefore<=DateTime.Now &&
            c.NotAfter>DateTime.Now.AddDays(30) && c.MatchesHostname(dns,false,false) && c.GetRSAPublicKey()?.KeySize>=2048 &&
            c.Extensions.OfType<X509EnhancedKeyUsageExtension>().Any(e=>e.EnhancedKeyUsages.OfType<Oid>().Any(o=>o.Value=="1.3.6.1.5.5.7.3.1"))).ToArray();
    }
    public static string Export(Snapshot state,string directory,bool audit)
    {
        var cfg=state.Pilot ?? throw new InvalidOperationException("Set up HTTPS and refresh before exporting.");
        var o=state.Settings;
        if (o.Computers.Length==0 || o.Paths.Length==0) throw new InvalidOperationException("Save the approved computer accounts and volume paths in Settings first.");
        var cert=Candidates(new Uri(cfg.Endpoint).Host).SingleOrDefault(c=>
            Convert.ToBase64String(c.GetRSAPublicKey()!.ExportSubjectPublicKeyInfo())==cfg.PublicKey)
            ?? throw new InvalidOperationException("The configured TLS key is missing or near expiry. Check Local Computer certificates.");
        var paths=o.Mappings().Values.Select(m=>m.Path).ToArray();
        var baseline=audit?paths:state.PublishedList?.Paths ?? throw new InvalidOperationException("No active publication. Export a read-only pilot first.");
        if (!audit && (state.Mode!="Active" || o.Placement!=Mode.Automatic || state.PublishedList?.Scope!=o.Scope ||
            JsonNode.Parse(state.Diagnostics)!["DeliveryReady"]?.GetValue<bool>()!=true))
            throw new InvalidOperationException("Live delivery requires a current, verified publication and an accepted active plan.");
        var id=HostConfig.Identity(cfg.Endpoint,cfg.Scope,cfg.PublicKey,paths);
        var host=cfg with { AuditOnly=audit, Deployment=id, Audience=o.Computers,
            LeafSha256=cert.Subject==cert.Issuer ? cert.GetCertHashString(HashAlgorithmName.SHA256) : null };
        var root=Path.Combine(directory,$"ANF-{o.Scope}-{(audit?"Pilot":"Live")}-{Guid.NewGuid():N}");
        var content=Path.Combine(root,"Host");
        Directory.CreateDirectory(content);
        foreach (string file in new[]{"AnfProfileSync.exe","Install-Host.ps1","Test-Deployment.ps1"}) Extract(content,file);
        var json=JsonSerializer.SerializeToNode(host)!;
        json["Baseline"]=Publication.Digest(baseline);
        json["Build"]=Convert.ToHexString(SHA256.HashData(Read("AnfProfileSync.exe")));
        string config=Path.Combine(content,"host.json");
        File.WriteAllText(config,json.ToJsonString(Engine.Pretty));
        string hash=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(config)));
        File.WriteAllBytes(Path.Combine(root,"Controller.cer"),cert.Export(X509ContentType.Cert));
        File.WriteAllLines(Path.Combine(root,"Expected-order.txt"),baseline);
        File.WriteAllLines(Path.Combine(root,"Computers.txt"),o.Computers);
        File.WriteAllText(Path.Combine(content,"Startup.cmd"),"@echo off\r\npowershell.exe -NoProfile -NonInteractive -File \"%~dp0Install-Host.ps1\"\r\nexit /b %errorlevel%\r\n",Encoding.ASCII);
        File.WriteAllText(Path.Combine(root,"Start here.txt"),$"""
            {o.Scope}   {(audit?"READ ONLY PILOT":"LIVE POLICY")}   {cfg.Endpoint}
            Deployment {id}
            SHA-256 of host.json   {hash}
            {o.Computers.Length} approved computers in Computers.txt. The exported path order is in Expected-order.txt.
            {(audit?"This checks the saved mapping order. It never sets VHDLocations.":"This applies the current signed order. Use an image with working initial paths.")}
            Controller.cer contains only public material. {(host.LeafSha256!=null?"Pilot helper pins this certificate. Do not import it as a trusted root. Re-export on renewal.":"Ensure the machine trusts the certificate chain.")}
            Ensure pilot hosts resolve the controller DNS name and can reach TCP {new Uri(cfg.Endpoint).Port}.
            Restrict write access to the package to deployment administrators. Grant computers read access.

            Group Policy
            Copy the complete Host folder to an administrator-controlled UNC path.
            In gpmc.msc edit your pilot GPO. Computer Configuration > Policies > Windows Settings > Scripts > Startup > Add.
            Browse to Host\Startup.cmd on that share. Link only to the pilot computer OU and apply computer security filtering.
            Run gpupdate /target:computer /force and restart the pilot. Check gpresult /scope computer /r.

            Intune
            Use Package for Intune in the console or IntuneWinAppUtil.exe -c Host -s Startup.cmd -o Intune -q
            Go to Intune > Apps > Windows > Add > Windows app (Win32). Upload the .intunewin and select System install behavior.
            Install command   Startup.cmd
            Uninstall command   powershell.exe -NoProfile -NonInteractive -File Install-Host.ps1 -Uninstall
            Set 64-bit registry detection. Key HKEY_LOCAL_MACHINE\\SOFTWARE\\ANFProfileSync, value Package, string equals {hash}.
            Assign to the pilot device group only. Check device installation status. Use one delivery method per device.

            Verification
            In elevated 64-bit PowerShell on the host run .\Host\Test-Deployment.ps1 -RunNow
            Review Application / ANFProfileSync on the host. Check pilot ID 1110 or live receipt 1101 on the controller.
            Check controller status for the correct host and revision. Task installation alone does not prove delivery.
            To remove, first unassign the package, then run Install-Host.ps1 -Uninstall. The last registry order is retained.
            """);
        return root;
    }
}
