using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Text;

namespace Balancer;

internal sealed class MonitorAzure : IDisposable
{
    global::Azure.Identity.InteractiveBrowserCredential? interactive;
    public void UseOperator()
    {
        var options=new global::Azure.Identity.InteractiveBrowserCredentialOptions();
        if(Guid.TryParse(Environment.GetEnvironmentVariable("ANF_BALANCER_CLIENT_ID"),out var clientId))options.ClientId=clientId.ToString();
        interactive=new(options);
    }
    readonly HttpClient client = new(new HttpClientHandler { AllowAutoRedirect=false,UseProxy=false }) { Timeout=TimeSpan.FromSeconds(40) };
    const string Arm="https://management.azure.com";
    const string Imds="http://169.254.169.254/metadata/";
    public void Dispose() => client.Dispose();

    async Task<JsonNode> Call(string url, string? credential=null, JsonNode? payload=null, bool post=false)
    {
        using var req = new HttpRequestMessage(payload==null ? HttpMethod.Get : post ? HttpMethod.Post : HttpMethod.Put,url);
        if(credential==null) req.Headers.Add("Metadata","true");
        else req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",credential);
        if(payload!=null) req.Content=new StringContent(payload.ToJsonString(),Encoding.UTF8,"application/json");
        using var result=await client.SendAsync(req);
        if(result.StatusCode==HttpStatusCode.Forbidden)
            throw new UnauthorizedAccessException("Azure denied this request. Sign in with an account that can access the workspace and controller resource group.");
        result.EnsureSuccessStatusCode();
        return JsonNode.Parse(await result.Content.ReadAsStringAsync()) ?? throw new InvalidDataException("Azure returned no response.");
    }
    async Task<string> Token(string audience=Arm+"/") => interactive!=null?
        (await interactive.GetTokenAsync(new global::Azure.Core.TokenRequestContext([audience.TrimEnd('/')+"/.default"]),CancellationToken.None)).Token:
        (await Call(Imds+"identity/oauth2/token?api-version=2018-02-01&resource="+Uri.EscapeDataString(audience)))["access_token"]!.ToString();
    public async Task<MonitorPlan> Identify()
    {
        var info=await Call(Imds+"instance/compute?api-version=2021-02-01");
        string id=info["resourceId"]!.ToString(), region=info["location"]!.ToString();
        var plan=new MonitorPlan(id,region,"",region,true,false,"");
        return plan with { Workspace=plan.NewWorkspace };
    }
    public async Task<(string[] Workspaces,bool HasAgent)> Discover(MonitorPlan plan)
    {
        plan.Validate();
        var auth=await Token();
        var vm=await Call(Arm+plan.Vm+"?api-version=2024-07-01",auth);
        bool installed=vm["resources"]?.AsArray().Any(r=>r?["properties"]?["type"]?.ToString()=="AzureMonitorWindowsAgent" ||
            r?["name"]?.ToString()=="AzureMonitorWindowsAgent")==true;
        var list=await Call(Arm+plan.VmGroup+"/providers/Microsoft.OperationalInsights/workspaces?api-version=2023-09-01",auth);
        return (list["value"]!.AsArray().Select(w=>w!["id"]+" | "+w["location"]).ToArray(),installed);
    }
    public async Task<string[]> ActionGroups(MonitorPlan plan)
    {
        plan.Validate();
        var result=await Call(Arm+plan.VmGroup+"/providers/Microsoft.Insights/actionGroups?api-version=2023-01-01",await Token());
        return result["value"]!.AsArray().Select(g=>g!["id"]!.ToString()).ToArray();
    }
    public async Task<string> Deploy(MonitorPlan plan, JsonNode template)
    {
        plan.Validate();
        string auth=await Token();
        if(plan.Create)
        {
            try {
                await Call(Arm+plan.Workspace+"?api-version=2023-09-01",auth);
                throw new InvalidOperationException("Workspace exists. Choose it from the list and retry without creation.");
            } catch(HttpRequestException ex) when (ex.StatusCode==HttpStatusCode.NotFound) {}
        }
        var url=Arm+plan.VmGroup+"/providers/Microsoft.Resources/deployments/"+plan.Prefix+"-"+Guid.NewGuid().ToString("N")+"?api-version=2022-09-01";
        var result=await Call(url,auth,new JsonObject {["properties"]=new JsonObject {["mode"]="Incremental",["template"]=template}});
        for(int i=0;i<90;i++)
        {
            var props=result["properties"]!;
            switch(props["provisioningState"]?.ToString())
            {
                case "Succeeded": return props["outputs"]!["workbookId"]!["value"]!.ToString();
                case "Failed": case "Canceled": throw new InvalidOperationException("Deployment failed. Review the deployment in Azure. "+props["error"]?["code"]);
            }
            await Task.Delay(5000);
            result=await Call(url,auth);
        }
        throw new TimeoutException("Deployment still pending. Check Azure deployment history before retrying.");
    }
    public async Task<bool> Verify(MonitorPlan plan, Guid marker)
    {
        plan.Validate();
        var workspace=await Call(Arm+plan.Workspace+"?api-version=2023-09-01",await Token());
        var id=Guid.Parse(workspace["properties"]!["customerId"]!.ToString());
        var query=await Call($"https://api.loganalytics.azure.com/v1/workspaces/{id}/query",
            await Token("https://api.loganalytics.io"),new JsonObject {["query"]=plan.Query(marker)},true);
        return query["tables"]![0]!["rows"]!.AsArray().Count>0;
    }
}
