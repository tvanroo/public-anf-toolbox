using System.Text.Json;
namespace Balancer;

sealed partial class Workspace
{
    readonly MonitorAzure operatorAzure=new();
    string? workbook;
    Guid marker;
    string? markerWorkspace;
    async Task<object?> Monitoring(string action,JsonElement msg)
    {
        if(action=="monitorWorkbook"){
            Launch("https://portal.azure.com/#resource"+(workbook??throw new InvalidOperationException("Deploy the workbook first.")));
            return null;
        }
        if(action is not ("monitorFind" or "monitorDeploy" or "monitorExport" or "monitorTest" or "monitorVerify"))
            throw new InvalidOperationException("Unknown operation.");
        using var managed=new MonitorAzure();
        var signIn=msg.GetProperty("operator").GetBoolean();
        var azure=signIn?operatorAzure:managed;
        var vm=await azure.Identify();
        if(action=="monitorFind"){
            var (workspaces,agent)=await azure.Discover(vm);
            string[] groups=[];
            try{groups=await azure.ActionGroups(vm);}catch(HttpRequestException){}
            return new{vm,workspaces,agent,groups};
        }
        var choice=msg.GetProperty("workspace").GetString()!.Trim().Split(" | ");
        var plan=vm with{Create=choice[0]=="",Workspace=choice[0]==""?vm.NewWorkspace:choice[0],
            WorkspaceRegion=choice.Length>1?choice[1]:vm.Region,Agent=msg.GetProperty("agent").GetBoolean(),
            ActionGroup=msg.GetProperty("group").GetString()!.Trim()};
        plan.Validate();
        if(action=="monitorExport"){
            using var dialog=new SaveFileDialog{FileName="balancer-monitor.json",Filter="Azure template|*.json"};
            if(dialog.ShowDialog(this)!=DialogResult.OK)return "Export canceled.";
            await File.WriteAllTextAsync(dialog.FileName,plan.Template(Kit.Template).ToJsonString(Engine.Pretty));
            return "Saved "+dialog.FileName;
        }
        if(action=="monitorDeploy"){
            await Review("Deploy Azure Monitor",(signIn?"Signed-in operator":"VM identity")+"\r\n"+Connections.Summary(plan));
            Connections.Audit(1013,"Requested Azure deployment. "+Connections.Summary(plan));
            workbook=await azure.Deploy(plan,plan.Template(Kit.Template));
            Connections.Audit(1014,"Azure confirmed deployment. Workbook "+workbook);
        }
        if(action!="monitorVerify"){
            var id=Guid.NewGuid();
            Connections.Audit(1002,"Azure Monitor delivery test "+id.ToString("D"));
            marker=id;markerWorkspace=plan.Workspace;
        }
        if(marker==Guid.Empty||markerWorkspace!=plan.Workspace)throw new InvalidOperationException("Send a test to this workspace first.");
        bool verified=false;
        string detail;
        try{
            verified=await azure.Verify(plan,marker);
            detail=verified?"Azure returned the matching event.":"Event written locally. Allow a few minutes for ingestion, then check again.";
        }catch(Exception ex){detail="Event written locally. Azure query failed. "+ex.Message;}
        Connections.Audit(1015,$"Ingestion verified={verified} Marker={marker} Workspace={plan.Workspace}");
        return new{deployed=action=="monitorDeploy",verified,detail,marker,workspace=plan.Workspace};
    }
}
