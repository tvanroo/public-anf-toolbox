using System.IO.Pipes;
using System.ServiceProcess;
using System.Text.Json;
using System.Security.Principal;
using System.Diagnostics;

namespace Balancer;

internal static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        if (args.Contains("--service")) { ServiceBase.Run(new Controller()); return; }
        ApplicationConfiguration.Initialize();
        if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
        {
            try { Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" }); }
            catch (System.ComponentModel.Win32Exception) { MessageBox.Show("Local administrator approval is required."); }
            return;
        }
        if(args is ["--check-console"])
        {
            Environment.ExitCode=1;
            try
            {
                using var check=new ConsoleWindow();
                check.CheckLayout();
                Environment.ExitCode=0;
            }
            catch(Exception ex){ Connections.Audit(4102,"Read-only console test failed. "+ex.GetType().Name+" "+ex.Message); }
            return;
        }
        if (Wizard.Installed)
        try { if(!Kit.CheckUpgrade())return; }
        catch(Exception e) {MessageBox.Show(e.Message,"Discovery update");return;}
        Application.Run(new Workspace(args is ["--check-workspace"]));
    }
}
sealed class Controller : ServiceBase
{
    readonly CancellationTokenSource cancel = new();
    Task? main;
    public Controller() { ServiceName = "AnfBalancer"; AutoLog = false; }
    protected override void OnStart(string[] args)
    {
        main = Task.Run(async () =>
        {
            try
            {
                using var engine = new Engine();
                Connections.Audit(1010, "Service started. Inventory and policy safeguards loaded.");
                var token = cancel.Token;
                var tasks = new[] { engine.Admin(token), engine.Listen(token), engine.Run(token) };
                var done = await Task.WhenAny(tasks);
                if (!token.IsCancellationRequested) await done;
                else try { await Task.WhenAll(tasks); } catch (OperationCanceledException) { }
            }
            catch (Exception e) when (!cancel.IsCancellationRequested)
            {
                try { System.Diagnostics.EventLog.WriteEntry("ANF.FSLogixBalancer", "Controller stopped. " + e.GetType().Name, EventLogEntryType.Error, 4500); }
                finally { Environment.Exit(1); }
            }
        });
    }
    protected override void OnStop() { cancel.Cancel(); Connections.Audit(1011, "Service stop requested by Windows."); try { main?.Wait(10000); } catch (AggregateException) { } }
}
