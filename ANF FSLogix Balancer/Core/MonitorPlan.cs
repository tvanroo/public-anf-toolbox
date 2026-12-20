using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Balancer;

public sealed record MonitorPlan(string Vm, string Region, string Workspace, string WorkspaceRegion,
    bool Create, bool Agent, string ActionGroup)
{
    const string Name = @"[a-zA-Z0-9_.()-]+";
    const string Group = @"^/subscriptions/[a-fA-F0-9-]{36}/resourceGroups/" + Name + "/providers/";
    public string VmGroup => Vm[..Vm.IndexOf("/providers/", StringComparison.OrdinalIgnoreCase)];
    public string Prefix => "anf-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Vm.ToUpperInvariant())))[..12].ToLowerInvariant();
    public string NewWorkspace => $"{VmGroup}/providers/Microsoft.OperationalInsights/workspaces/{Prefix}-logs";
    public void Validate()
    {
        static bool Match(string input,string pattern) => Regex.IsMatch(input,pattern+"\\z",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        if (!Match(Vm,Group+@"Microsoft\.Compute/virtualMachines/"+Name) ||
            !Match(Workspace,Group+@"Microsoft\.OperationalInsights/workspaces/[a-z0-9-]{4,63}") ||
            !Match(Region,"^[a-z0-9]+") || !Match(WorkspaceRegion,"^[a-z0-9]+") ||
            Create && (!Workspace.Equals(NewWorkspace,StringComparison.OrdinalIgnoreCase) || WorkspaceRegion!=Region) ||
            ActionGroup.Length>0 && !Match(ActionGroup,Group+@"Microsoft\.Insights/actionGroups/"+Name))
            throw new InvalidDataException("Check Azure resource IDs and region codes. Use the full ARM resource IDs.");
    }
    public JsonNode Template(string template)
    {
        Validate();
        var root=JsonNode.Parse(template)!;
        var p=root["parameters"]!;
        void Set(string name, JsonNode value) => p[name]!["defaultValue"]=value;
        Set("vmName",Vm.Split('/').Last()); Set("vmRegion",Region);
        Set("workspaceId",Workspace); Set("workspaceRegion",WorkspaceRegion);
        Set("createWorkspace",Create); Set("installAgent",Agent);
        Set("enableAlerts",ActionGroup.Length>0);
        Set("actionGroupIds",ActionGroup.Length==0 ? new JsonArray() : new JsonArray(ActionGroup));
        Set("prefix",Prefix);
        root.AsObject().Remove("metadata");
        return root;
    }
    public string Query(Guid token) =>
        $"Event | where TimeGenerated > ago(24h) and _ResourceId =~ '{Vm}' and Source == 'ANF.FSLogixBalancer' and EventID == 1002 and RenderedDescription contains '{token:D}' | project TimeGenerated, Computer, RenderedDescription";
}
