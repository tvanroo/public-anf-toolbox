using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Azure.Identity;
using Azure.Core;

namespace Balancer;

internal sealed class IdentitySetup : IDisposable
{
    const string Arm="https://management.azure.com";
    const string Compute="?api-version=2024-07-01";
    const string Reader="acdd72a7-3385-48ef-bd42-f606fba81ae7";
    readonly HttpClient http=new(new HttpClientHandler{AllowAutoRedirect=false,UseProxy=false}){Timeout=TimeSpan.FromSeconds(25)};
    static void Log(int id,string message)
    {
        if(Wizard.Installed)Connections.Audit(id,message);
    }
    public void Dispose()=>http.Dispose();
    record Test(string Scope,string Path);
    public record Result(string Machine,string[] Passed,string[] Missing,bool NeedsIdentity);
    static readonly StringComparer Eq=StringComparer.OrdinalIgnoreCase;

    async Task<JsonNode> Send(string path,string? token=null,HttpMethod? method=null,object? payload=null)
    {
        using var req=new HttpRequestMessage(method??HttpMethod.Get,(token==null?"http://169.254.169.254/metadata":Arm)+path);
        if(token==null)req.Headers.Add("Metadata","true");
        else req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
        if(payload!=null)req.Content=new StringContent(System.Text.Json.JsonSerializer.Serialize(payload),Encoding.UTF8,"application/json");
        using var res=await http.SendAsync(req);
        if(!res.IsSuccessStatusCode)
        {
            string? code=null;
            try{code=JsonNode.Parse(await res.Content.ReadAsStringAsync())?["error"]?["code"]?.ToString();}
            catch(Exception){}
            if(res.StatusCode==HttpStatusCode.Conflict && code=="RoleAssignmentExists")return new JsonObject();
            throw new HttpRequestException($"Azure returned {(int)res.StatusCode} {code} for {path.Split('?')[0]}.",null,res.StatusCode);
        }
        var text=await res.Content.ReadAsStringAsync();
        return string.IsNullOrWhiteSpace(text)?new JsonObject():JsonNode.Parse(text)!;
    }
    async Task<string> Vm()
    {
        var id=(await Send("/instance/compute?api-version=2021-02-01"))["resourceId"]!.ToString();
        if(!Regex.IsMatch(id,@"^/subscriptions/[\da-f-]{36}/resourceGroups/[\w.()-]+/providers/Microsoft\.Compute/virtualMachines/[\w.-]+\z",RegexOptions.IgnoreCase))
            throw new InvalidOperationException("Azure VM metadata is unavailable.");
        return id;
    }
    public async Task<Result> Inspect(Options? plan)
    {
        var vm=await Vm();
        string token;
        try{token=(await Send("/identity/oauth2/token?api-version=2018-02-01&resource=https%3A%2F%2Fmanagement.azure.com%2F"))["access_token"]!.ToString();}
        catch(HttpRequestException e) when(e.StatusCode==HttpStatusCode.BadRequest){return new(vm,[],[],true);}
        var tests=new List<Test>{new(vm,vm+Compute)};
        if(plan!=null)
        {
            plan.Validate();
            foreach(var account in plan.Accounts.Concat(plan.Pools.Select(p=>p[..p.LastIndexOf("/capacityPools/",StringComparison.OrdinalIgnoreCase)])).Distinct(Eq))
                tests.Add(new(account,account+"?api-version=2025-12-01"));
            foreach(var pool in plan.Pools)
                tests.Add(new(pool,pool+"/volumes?api-version=2025-12-01"));
            foreach(var pool in plan.HostPools)
                foreach(var suffix in new[]{"/sessionHosts","/userSessions"})
                    tests.Add(new(pool,pool+suffix+"?api-version=2024-04-03"));
        }
        if(plan==null || plan.Pools.Length+plan.Accounts.Length+plan.HostPools.Length==0)
        {
            var group=vm[..vm.IndexOf("/providers/",StringComparison.OrdinalIgnoreCase)];
            tests.Add(new(group,group+"/resources?api-version=2021-04-01"));
        }
        HashSet<string> passed=new(Eq), denied=new(Eq);
        for(int i=0;i<tests.Count;i++)
        {
            var test=tests[i];
            try
            {
                var result=await Send(test.Path,token);
                if(i==0)
                {
                    if(!Guid.TryParse(result["identity"]?["principalId"]?.ToString(),out _))return new(vm,[],[],true);
                    foreach(var nic in result["properties"]?["networkProfile"]?["networkInterfaces"]?.AsArray()??new JsonArray())
                    {
                        string id=nic!["id"]!.ToString();
                        if(Regex.IsMatch(id,@"^/subscriptions/[\da-f-]{36}/resourceGroups/[\w.()-]+/providers/Microsoft\.Network/networkInterfaces/[\w.-]+\z",RegexOptions.IgnoreCase))
                            tests.Add(new(id,id+"?api-version=2024-05-01"));
                    }
                }
                passed.Add(test.Scope);
            }
            catch(HttpRequestException e) when(e.StatusCode==HttpStatusCode.Forbidden){denied.Add(test.Scope);}
        }
        return new(vm,passed.Except(denied,Eq).ToArray(),denied.Where(p=>!denied.Any(q=>p.StartsWith(q+"/",StringComparison.OrdinalIgnoreCase))).ToArray(),false);
    }
    public async Task<Result> Repair(Options? plan,IWin32Window owner,Func<string,string,Task>? review=null)
    {
        var before=await Inspect(plan);
        if(!before.NeedsIdentity && before.Missing.Length==0)return before;
        var action=before.NeedsIdentity?"Enable this VM’s system-assigned identity if it is missing. Existing user-assigned identities stay attached.":
            "Grant Reader to this VM’s identity at these scopes. Reader can view each resource and its children. It cannot change them.\r\n\r\n"+string.Join("\r\n",before.Missing);
        if(review!=null)await review("Sign in and apply",before.Machine+"\r\n\r\n"+action);
        else if(MessageBox.Show(owner,$"{before.Machine}\r\n\r\n{action}\r\n\r\nSign in to Microsoft and apply these changes?","Review Azure access",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)
            throw new OperationCanceledException("Azure access unchanged.");
        var opts=new InteractiveBrowserCredentialOptions();
        if(Guid.TryParse(Environment.GetEnvironmentVariable("ANF_BALANCER_CLIENT_ID"),out var client))opts.ClientId=client.ToString();
        var credential=new InteractiveBrowserCredential(opts);
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var token=(await credential.GetTokenAsync(new TokenRequestContext([Arm+"/.default"]),timeout.Token)).Token;
        var vm=await Send(before.Machine+Compute,token);
        if(!Eq.Equals(vm["id"]?.ToString(),before.Machine))throw new InvalidDataException("The sign-in did not resolve this VM.");
        var identity=vm["identity"];
        if(before.NeedsIdentity)
        {
            if(identity?["principalId"]==null)
            {
                var assigned=identity?["userAssignedIdentities"]?.AsObject();
                var patch=new JsonObject{["type"]="SystemAssigned"};
                if(assigned is {Count:>0})
                {
                    var users=new JsonObject();
                    foreach(var item in assigned)users[item.Key]=new JsonObject();
                    patch["type"]="SystemAssigned, UserAssigned";
                    patch["userAssignedIdentities"]=users;
                }
                Log(1114,"Requested system identity on "+before.Machine);
                await Send(before.Machine+Compute,token,HttpMethod.Patch,new{identity=patch});
            }
        }
        else
        {
            if(!Guid.TryParse(identity?["principalId"]?.ToString(),out var principal))throw new InvalidOperationException("System identity changed. Recheck access.");
            var current=await Inspect(plan);
            if(!Eq.Equals(current.Machine,before.Machine))throw new InvalidOperationException("VM changed.");
            foreach(var scope in current.Missing.Intersect(before.Missing,Eq))
            {
                var sub=Guid.Parse(scope.Split('/')[2]);
                var role=$"/subscriptions/{sub}/providers/Microsoft.Authorization/roleDefinitions/{Reader}";
                var path=$"{scope}/providers/Microsoft.Authorization/roleAssignments/{Guid.NewGuid()}?api-version=2022-04-01";
                Log(1114,$"Requested Reader for VM identity {principal} at {scope}");
                await Send(path,token,HttpMethod.Put,new{properties=new{principalId=principal,principalType="ServicePrincipal",roleDefinitionId=role}});
                Log(1114,"Reader assignment acknowledged at "+scope);
            }
        }
        var after=await Inspect(plan);
        for(int i=0;i<3 && (after.NeedsIdentity || after.Missing.Length>0);i++)
        {
            await Task.Delay(4000);
            after=await Inspect(plan);
        }
        Log(1114,$"Azure readback. Identity pending {after.NeedsIdentity}, scopes denied {after.Missing.Length}.");
        return after;
    }
}
