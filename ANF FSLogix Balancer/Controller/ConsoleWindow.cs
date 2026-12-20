namespace Balancer;

sealed partial class ConsoleWindow : Form
{
    static readonly Color Ink=Color.FromArgb(21,43,63), Accent=Color.FromArgb(0,103,101),
        Muted=Color.FromArgb(69,91,110), Paper=Color.FromArgb(240,245,248);
    readonly string[] sections=["Overview","Balancing plan","Migration","Location order","Review & activate","Inventory","Hosts & access","Activity","Advanced settings"];
    readonly List<Button> links=[];
    readonly Panel viewport=new(){Dock=DockStyle.Fill,AutoScroll=true};
    readonly PropertyGrid grid=new(){Height=450,ToolbarVisible=false};
    readonly Label alert=new(){AutoSize=true,BackColor=Color.FromArgb(255,240,206),Padding=new Padding(12),Dock=DockStyle.Top};
    readonly Label badge=new(){Dock=DockStyle.Top,Height=44,TextAlign=ContentAlignment.MiddleLeft,Padding=new Padding(24,0,0,0),BackColor=Color.White,ForeColor=Accent};
    readonly TableLayoutPanel body=Stack();
    static TableLayoutPanel Stack()=>new(){ColumnCount=1,ColumnStyles={new ColumnStyle(SizeType.Percent,100)},AutoSize=true,AutoSizeMode=AutoSizeMode.GrowAndShrink,Dock=DockStyle.Top};
    Snapshot? last;
    bool dirty;
    int current;
    string message="";
    public ConsoleWindow(int page=0,int tool=-1)
    {
        Icon=System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        Text=$"ANF FSLogix Balancer    •    {Environment.MachineName}    •    v{Application.ProductVersion.Split('+')[0]}";
        AutoScaleMode=AutoScaleMode.Dpi;
        StartPosition=FormStartPosition.CenterScreen;
        Font=new Font("Segoe UI",10);
        ForeColor=Ink; BackColor=Paper;
        ClientSize=new Size(1150,775); MinimumSize=new Size(860,570);
        var rail=new Panel{Dock=DockStyle.Left,Width=222,BackColor=Ink,AutoScroll=true};
        var menu=Stack();
        rail.Controls.Add(menu);
        var brand=Caption("FSLogix Balancer",13,Color.White,true);
        brand.Image=Icon?.ToBitmap();
        brand.ImageAlign=ContentAlignment.MiddleLeft;
        brand.Padding=new Padding(42,12,0,12);
        brand.Margin=new Padding(12,9,0,9);
        menu.Controls.Add(brand);
        foreach(var name in sections)
        {
            if(links.Count is 1 or 5)menu.Controls.Add(Caption(links.Count==1?"PLAN":"OPERATIONS",9,Color.LightBlue,true));
            int i=links.Count;
            var link=ButtonFor(name,()=>ShowPage(i));
            link.TextAlign=ContentAlignment.MiddleLeft;link.Margin=new Padding(0);
            link.Dock=DockStyle.Fill;link.ForeColor=Color.White;
            links.Add(link);menu.Controls.Add(link);
        }
        var content=new Panel{Dock=DockStyle.Fill};
        Controls.Add(content);Controls.Add(rail);
        viewport.Controls.Add(body);
        body.Padding=new Padding(20,10,22,24);
        content.Controls.Add(viewport);content.Controls.Add(alert);content.Controls.Add(badge);
        content.Resize+=(_,_)=>alert.MaximumSize=new Size(Math.Max(300,content.Width-8),0);
        alert.Visible=false;
        grid.PropertyValueChanged+=(_,_)=>Edited();
        Shown+=async(_,_)=>{
            current=page;
            await Execute("read");
            if(tool>=0 && last!=null){Tools(tool);Close();return;}
            if(last?.Settings is { Pools.Length:0,Accounts.Length:0,HostPools.Length:0 } && LocalOnly)await Configure();
        };
        FormClosing+=(_,e)=>e.Cancel=dirty && MessageBox.Show("Discard your unsaved draft?","Close",MessageBoxButtons.YesNo)!=DialogResult.Yes;
        FormClosed+=(_,_)=>grid.Dispose();
    }
    internal void CheckLayout()
    {
        if(Icon==null)throw new InvalidOperationException("Missing app identity");
        // Exercise the installed client and page construction without submitting a command that changes state.
        _=Handle;
        last=Task.Run(()=>AdminClient.Call<Snapshot>(new Request("read"))).GetAwaiter().GetResult();
        grid.SelectedObject=last.Settings;
        for(int pass=0;pass<2;pass++)
        {
            ClientSize=pass==0?new Size(1150,775):new Size(900,600);
            for(int i=0;i<sections.Length;i++)
            {
                ShowPage(i);
                PerformLayout();
                if(body.Controls.Count<2 || dirty)throw new InvalidOperationException("Unexpected page state "+sections[i]);
            }
        }
        _=Task.Run(()=>AdminClient.Call<SourceResult>(new Request("sources"),65)).GetAwaiter().GetResult();
    }
    void Edited(){dirty=true;badge.Text="Unsaved changes    /    Save the draft before review or refresh to discard it.";}
    static Label Caption(string value,float size,Color color,bool bold=false)=>new(){
        AutoSize=true,Text=value,UseMnemonic=false,Font=new Font("Segoe UI",size,bold?FontStyle.Bold:FontStyle.Regular),
        ForeColor=color,Margin=new Padding(15,10,12,7),Dock=DockStyle.Fill};
    internal static Button ButtonFor(string name,Action fn,bool primary=false)
    {
        var b=new Button{AutoSize=true,Text=name,UseMnemonic=false,Cursor=Cursors.Hand,FlatStyle=FlatStyle.Flat,
            BackColor=primary?Accent:Color.FromArgb(224,239,240),ForeColor=primary?Color.White:Ink,
            Padding=new Padding(11,6,11,6),Margin=new Padding(3,3,6,3)};
        b.FlatAppearance.BorderSize=0;
        b.Click+=(_,_)=>fn();
        return b;
    }
    TableLayoutPanel Card(string title,string explain)
    {
        var box=Stack();box.BackColor=Color.White;box.Margin=new Padding(0,5,0,8);box.Padding=new Padding(4,3,4,11);
        box.Controls.Add(Caption(title,13,Ink,true));
        if(explain!="")box.Controls.Add(Caption(explain,10,Muted));
        body.Controls.Add(box);return box;
    }
    static void Row(Control card,params (string Label,Action Run)[] actions)
    {
        var row=new FlowLayoutPanel{Dock=DockStyle.Fill,AutoSize=true,Margin=new Padding(12,5,10,2)};
        foreach(var (label,fn) in actions) row.Controls.Add(ButtonFor(label,fn,row.Controls.Count==0));
        card.Controls.Add(row);
    }
    static void Details(Control card,string value,int height=235)
    {
        card.Controls.Add(new TextBox{ReadOnly=true,Multiline=true,BorderStyle=BorderStyle.None,ScrollBars=ScrollBars.Vertical,
            Height=height,Text=value,Margin=new Padding(16,5,12,4),Dock=DockStyle.Top,BackColor=Paper,ForeColor=Ink});
    }
    void ShowPage(int index)
    {
        current=index;
        body.SuspendLayout();
        grid.Parent=null;
        while(body.Controls.Count>0)body.Controls[0].Dispose();
        viewport.AutoScrollPosition=Point.Empty;
        for(int i=0;i<links.Count;i++)
        {
            links[i].BackColor=i==index?Accent:Ink;
            links[i].FlatAppearance.MouseOverBackColor=i==index?Accent:Color.FromArgb(33,66,91);
        }
        alert.Visible=message!="";alert.Text=message;
        badge.Text=last==null?"Controller unavailable":$"{last.Settings.Scope}     /     {(LocalOnly?"Discovery locked":last.Mode)}     /     Storage writes {(last.Settings.EnableStorageWrites?"requested":"off")}     /     Plan {last.Version[..8]}";
        if(dirty)Edited();
        body.Controls.Add(Caption(sections[index],22,Ink,true));
        try
        {
            if(last==null){Row(Card("Connect to the controller","Check AnfBalancer in Windows Services on this VM."),("Reconnect",async()=>await Execute("read")));return;}
            var o=last.Settings;
            switch(index)
            {
                case 0: Dashboard(last);break;
                case 1: Balance((Options)grid.SelectedObject!);break;
                case 2:
                    if(o.Sources().Length>0)MigrationSummary(last);
                    Row(Card("1   Choose the locations to empty","A migration is a balancing rule. Destinations go first in VHDLocations, the ordered list FSLogix searches at sign-in. Sources stay searchable at the end for existing profiles. Select trusted paths reported by hosts or register another SMB share."),
                        ("Select sources & preview",()=>Tools(1)),("Other SMB shares",()=>Tools(2)));
                    Row(Card("2   Protect users during copies", "The controller can stage private copies early. Switching requires an empty, drained AVD environment plus protection against direct sign-ins. Users may be unable to connect. New migration drafts keep originals for seven days."),
                        ("Set balancing rules",()=>ShowPage(1)),("Test service access",()=>Tools(0)));
                    Row(Card("3   Verify before removing paths",FinishText(o)+" Keep sign-ins protected until all hosts report the final order. Removing a path leaves the share intact."),
                        ("Progress & completion",()=>Tools(1)),("View order",()=>ShowPage(3)),("Review plan",()=>ShowPage(4)));
                    break;
                case 3:
                    Details(Card("FSLogix search order","The proposed list is a preview. Hosts keep their last list until they receive a signed revision. The first available location is preferred for new profiles."),last.Order,320);
                    Row(Card("Check the rollout","Use pilot results to verify the baseline. Check live receipts in Activity after publication."),("Host results",()=>Tools(4)),("Review plan",()=>ShowPage(4)));break;
                case 4: Review(last);break;
                case 5:
                    var inventory=Card("Capacity and performance","The limiting metric is shown as a percentage of its target. P90 means 90% of samples are at or below that rate. GiB measures storage and MiB/s measures transfer speed.");
                    Row(inventory,("Scan now",async()=>await Execute("scan")),("Refresh",async()=>await Execute("read")));
                    if(LocalOnly)Row(inventory,("Change discovery scope",async()=>await Configure()));
                    Details(inventory,last.Inventory,370);break;
                case 6:
                    Row(Card("1   Check permissions","Validate SMB access under the Windows service identity and Azure access under the VM identity."),("Check readiness",()=>Tools(0)));
                    var host=Card("2   Deliver the list","Prepare HTTPS, select computers and export a Group Policy or Intune kit. A read-only pilot reports the current order without editing the registry.");
                    Row(host,("Deployment kit",()=>Tools(4)),("Refresh results",async()=>await Execute("read")));
                    if(!LocalOnly)Row(host,("Export host.json",ExportHost));
                    Details(Card("Pilot results","These checks are separate from live policy receipts."),last.Probes,145);break;
                case 7:
                    Row(Card("Windows Application log","Filter on ANF.FSLogixBalancer for decisions and causes. Azure Monitor forwarding is optional and can incur charges."),
                        ("Event history",()=>Tools(5)),("Azure Monitor",()=>Tools(3)),("Send test event",async()=>await Execute("test")),("Export diagnostics",Diagnostics));
                    Details(Card("Service and host status",""),last.Status,180);
                    Details(Card("Recent decisions",""),last.Activity);break;
                case 8:
                    var advanced=Card("All policy settings","Saving a changed revision invalidates acceptance. Automatic scaling can incur charges. Set absolute limits before enabling it. Use Migration to select sources.");
                    Row(advanced,("Save draft",async()=>await Execute("save")),("Discard & refresh",async()=>await Execute("read")),("Review plan",()=>ShowPage(4)));
                    grid.Dock=DockStyle.Top;advanced.Controls.Add(grid);break;
            }
        }
        finally {body.ResumeLayout(true);}
    }
}
