using System.Text.Json;
namespace Balancer;
sealed partial class ConsoleWindow
{
    void Tools(int section)
    {
            if (last == null || dirty) { MessageBox.Show("Save or refresh the current draft first."); return; }
            using var form = new Connections(last, async () => {
                var previous=last;
                await Execute("read");
                if (ReferenceEquals(last,previous)) throw new IOException("Unable to refresh the service.");
                return last;
            },async (before,computers)=>{
                if (!ReferenceEquals(last,before)) throw new InvalidOperationException("Refresh before editing the audience.");
                var options=JsonSerializer.Deserialize<Options>(JsonSerializer.Serialize(before.Settings))!;
                options.Computers=computers;
                grid.SelectedObject=options;
                dirty=true;
                await Execute("save");
                if (dirty || last==null) throw new InvalidOperationException("Could not save. Review the draft settings.");
                return last;
            });
            form.SelectSection(section);
            form.ShowDialog(this);

    }
    void ExportHost()
    {
            if (last == null || dirty || !last.HostConfig.StartsWith('{'))
            {
                MessageBox.Show("Save a scoped plan and verify the controller signing key first.");
                return;
            }
            using var dlg = new SaveFileDialog { FileName = "host.json", Filter = "JSON file|*.json" };
            if (dlg.ShowDialog() == DialogResult.OK) File.WriteAllText(dlg.FileName, last.HostConfig);

    }
    void Diagnostics()
    {
            if (last == null) return;
            using var dlg = new SaveFileDialog { FileName = "balancer-diagnostics.json", Filter = "JSON file|*.json" };
            if (dlg.ShowDialog() != DialogResult.OK) return;
            try { File.WriteAllText(dlg.FileName, last.Diagnostics); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "Export failed"); }

    }
    bool LocalOnly => last?.HostConfig.StartsWith("Local discovery only", StringComparison.Ordinal) == true;
    async Task Configure()
    {
        if (!LocalOnly || dirty) { MessageBox.Show("Requires a local discovery installation and no unsaved changes."); return; }
        if (last!.Settings.Version() != new Options().Version() &&
            MessageBox.Show("Replace the current draft and its custom settings with a new pilot scope?", "New discovery", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
        using var wizard = new Wizard(false);
        if (wizard.ShowDialog(this) != DialogResult.OK) return;
        grid.SelectedObject = wizard.Draft;
        dirty = true;
        await Execute("save");
        if (!dirty) ShowPage(0);
    }
    async Task Execute(string command)
    {
        if (dirty && command != "save" && command != "pause" &&
            MessageBox.Show("Discard unsaved settings?", "Confirm", MessageBoxButtons.OKCancel) != DialogResult.OK) return;
        if (command == "approve" && (last == null || last.Offer == "" || MessageBox.Show("Authorize this exact paid change?\r\n" + last.OfferLabel, "Approve paid storage", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)) return;
        if (command == "abandon" && MessageBox.Show("Mark the unused controller-created pool for protected cleanup?", "Cancel optimization", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        if (command is "end" or "accept" &&
            MessageBox.Show(Impact(last!.Settings) + "\r\n" + (command=="end"?"End observation now? An accepted plan can start immediately.":"Accept this revision? It can run after observation ends."),
                "Confirm activation", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
        var previouslyEnabled=Enabled;
        Enabled=false;
        try
        {
            last=await AdminClient.Call<Snapshot>(new Request(command,last?.Version??"",command=="save"?(Options?)grid.SelectedObject:null,last?.Offer??""));
            grid.SelectedObject=JsonSerializer.Deserialize<Options>(JsonSerializer.Serialize(last.Settings));
            dirty=false;
            message=command switch {
                "scan"=>"Scan requested. Refresh in a moment to see the latest inventory.",
                "save"=>"Draft saved. Review the new revision before accepting.",
                "test"=>"Test event sent to the Windows Application log.",
                _=>"" };
            ShowPage(current);
        }
        catch(Exception e)
        {
            message=e switch {
                UnauthorizedAccessException=>"Access denied. Open the console as a local administrator on the controller.",
                OperationCanceledException or IOException=>"No confirmation from AnfBalancer. Check the Windows service and Application log, then refresh before retrying. "+e.Message,
                _=>e.Message };
            alert.Text=message;
            alert.Visible=true;
            if(last==null)ShowPage(0);
        }
        finally { Enabled=previouslyEnabled; }
    }
}
