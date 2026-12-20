using System.Text.RegularExpressions;

namespace Balancer;

sealed partial class ConsoleWindow
{
    // The installed service can predate the dashboard. Display only complete matching inventory rows.
    sealed record Usage(string Root,int Count,string Limit,string Space);
    static Usage[] Measurements(Snapshot state)
    {
        var rows=new List<Usage>();
        foreach(var line in state.Inventory.Split('\n'))
        {
            var parts=line.Trim().Split(" | ");
            if(parts.Length<5 || !Publication.ValidPath(parts[0]) || !parts[2].EndsWith(" profiles") ||
                !int.TryParse(parts[2].Split(' ')[0],out int n) || n<0) continue;
            rows.Add(new(parts[0],n,parts[1],parts[3]));
        }
        return rows.ToArray();
    }

    void MigrationSummary(Snapshot state)
    {
        var sources=state.Settings.Sources();
        var rows=Measurements(state).Where(row=>state.Settings.IsSource(row.Root)).ToArray();
        var count=rows.Length==sources.Length?$"{rows.Sum(r=>r.Count)} profiles on selected sources":"Check source inventory";
        var panel=Card(count,string.Join(Environment.NewLine,sources));
        panel.Controls.Add(Caption(FinishText(state.Settings),10,Accent,true));
        Row(panel,("Analyze / progress",()=>Tools(1)),("Review order",()=>ShowPage(3)));
    }

    void Dashboard(Snapshot state)
    {
        var o=state.Settings;
        var rows=Measurements(state);
        var lines=state.Status.Split('\n',StringSplitOptions.TrimEntries);
        var summary=Regex.Match(lines[0],@"Last inventory (.+?) \| (\d+) pools, (\d+) volumes, (\d+) sessions");
        var stats=new TableLayoutPanel{ColumnCount=4,Dock=DockStyle.Top,AutoSize=true,Margin=Padding.Empty};
        void Metric(string title,string value)
        {
            stats.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,25));
            var tile=Stack();
            tile.Margin=new Padding(0,0,6,8);
            tile.BackColor=Color.White;
            tile.Controls.Add(Caption(title,10,Muted));
            var number=Caption(value,21,Accent,true);
            number.Margin=new Padding(14,0,6,10);
            tile.Controls.Add(number);
            stats.Controls.Add(tile);
        }
        Metric("Pools",summary.Success?summary.Groups[2].Value:"—");
        Metric("Volumes",summary.Success?summary.Groups[3].Value:"—");
        Metric("Profiles seen",summary.Success && rows.Length>0?rows.Sum(r=>r.Count).ToString("N0"):"—");
        Metric("AVD sessions",summary.Success?summary.Groups[4].Value:"—");
        body.Controls.Add(stats);
        var hasSources=o.Sources().Length!=0;
        if(hasSources)
        {
            var sources=rows.Where(r=>o.IsSource(r.Root)).ToArray();
            var title=sources.Length==o.Sources().Length?$"Migration   /   {sources.Sum(r=>r.Count)} profiles on source shares":"Migration   /   Check source inventory";
            var work=Card(title,string.Join(Environment.NewLine,o.Sources()));
            var next=LocalOnly?"Review the source list and prepare host delivery.":
                o.Placement!=Mode.Automatic?"Set location order to Automatic in Balancing plan to publish the new search order.":
                !o.BalanceProfiles || !o.EnableStorageWrites?"Copies are disabled. Review scheduling and sign-in protection before enabling writes.":
                state.Mode!="Active"?"Review activation and the observation deadline before starting.":lines.ElementAtOrDefault(2)??"Check activity for progress.";
            work.Controls.Add(Caption(next,10,Accent,true));
            Row(work,("Open migration",()=>ShowPage(2)),("Balancing plan",()=>ShowPage(1)),("Review & activate",()=>ShowPage(4)));
        }
        else
        {
            Row(Card("Balance locations","Favor locations with spare capacity and performance. Choose whether to move existing profiles."),
                ("Plan ongoing balancing",()=>ShowPage(1)),("Inspect inventory",()=>ShowPage(5)));
            Row(Card("Empty a share","Move selected paths to the end of the search order, then verify each profile before retiring its old location."),
                ("Plan a migration",()=>ShowPage(2)));
        }
        var status=Card(LocalOnly?"Discovery locked":state.Mode,LocalOnly?
            "Only observation and recommendations are enabled. Unlock production controls before accepting a plan.":
            state.Deadline>DateTimeOffset.Now?$"Observation ends {state.Deadline.LocalDateTime:f} local time. An accepted plan can then run.":
            "Observation has ended. Only an accepted, active plan can publish changes.");
        status.Controls.Add(Caption((summary.Success?"Last inventory   "+summary.Groups[1].Value:lines[0])+"     •     "+lines.ElementAtOrDefault(1),10,Muted));
        Row(status,("Refresh",async()=>await Execute("read")),("Scan now",async()=>await Execute("scan")),("Check readiness",()=>Tools(0)));
        var findings=lines.Where(line=>Regex.IsMatch(line,@"^\d{4}\s")).ToArray();
        if(findings.Length>0)
        {
            var box=Card("Needs attention",string.Empty);
            foreach(var item in findings.Take(4))
            {
                var volume=rows.FirstOrDefault(r=>item.StartsWith("3100  "+r.Root.Split('\\').Last()+"  ",StringComparison.OrdinalIgnoreCase));
                var detail=volume==null?item:$"{volume.Root.Split('\\').Last()}   •   {volume.Limit} of target   •   {volume.Space} used   •   Event 3100";
                box.Controls.Add(Caption(detail,10,Color.FromArgb(142,72,9),true));
            }
            Row(box,("Inspect inventory",()=>ShowPage(5)),("All findings",()=>ShowPage(7)));
        }
        Row(Card("Host delivery",state.PublishedList==null?
            "No live order published. A pilot result checks only the baseline.\r\n"+state.Probes:
            $"Published revision {state.PublishedList.Revision}. Confirm the matching revision for each host in Activity."),
            ("Host setup",()=>ShowPage(6)),("Activity",()=>ShowPage(7)));
    }
}
