namespace Balancer;
sealed partial class ConsoleWindow
{
    static string FinishText(Options o)=>o.Sources().Length==0?"No migration sources selected.":o.Finish switch{
        MigrationFinish.Hold=>"Keep empty sources at the end until reviewed.",
        MigrationFinish.ContinueBalancing=>"Remove cleared paths and continue balancing profiles across the remaining locations. Automatic Azure scaling turns off.",
        _=>"Remove cleared paths and stop storage writes. The final order stays fixed until you resume ranking."};
    internal static string Impact(Options o)=>
        (o.HoldFinalOrder?"Final order held. ":"")+(o.Placement==Mode.Automatic?"Publish signed search order to approved hosts.":"Live publication off.")+
        (o.EnableStorageWrites?$" Storage writes enabled. Profile copies {(o.BalanceProfiles?"on":"off")}. Capacity {o.Capacity}, throughput {o.Throughput}, pool optimization {(o.OptimizePools?"on":"off")}.":" Storage writes off.")+
        (o.Sources().Length==0?"":"\r\n"+FinishText(o)+"\r\n"+string.Join("\r\n",o.Sources()));
    void Balance(Options o)
    {
        void Choice<T>(Control parent,string text,T initial,Action<T> change) where T:struct,Enum
        {
            var row=new FlowLayoutPanel{Dock=DockStyle.Fill,AutoSize=true};
            var box=new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList,Width=215,DataSource=Enum.GetValues<T>()};
            row.Controls.Add(Caption(text,10,Ink));row.Controls.Add(box);parent.Controls.Add(row);
            box.SelectedItem=initial;
            box.SelectionChangeCommitted+=(_,_)=>{change((T)box.SelectedItem!);Edited();};
        }
        void Toggle(Control parent,string text,bool check,Action<bool> change,bool unlocked=true)
        {
            var box=new CheckBox{AutoSize=true,Text=text,Margin=new Padding(17,6,4,4),Checked=check,Enabled=unlocked};
            box.CheckedChanged+=(_,_)=>{change(box.Checked);Edited();};
            parent.Controls.Add(box);
        }
        var policy=Card("1   Balance new sign-ins", "Choose Conservative for fewer changes or Responsive for faster reactions. Selecting a preset replaces custom timing. Off and Recommend keep host settings unchanged. Automatic publishes the signed order after acceptance.");
        var timing=o.Timing();
        var timingLabel=Caption("",10,Accent,true);
        void ShowTiming(Timing t)=>timingLabel.Text=$"{t.HistoryDays} days of history   /   {t.Gap} point gap   /   {t.Reviews} reviews   /   {t.HoldDays} days between changes";
        Choice(policy,"Sensitivity",o.Preset,x=>{o.Preset=x;o.Customize=false;ShowTiming(o.Timing());});
        ShowTiming(timing);policy.Controls.Add(timingLabel);
        if(o.HoldFinalOrder)Toggle(policy,"Keep the final migration order fixed. Clear to resume ongoing ranking.",true,x=>o.HoldFinalOrder=x);
        if(!LocalOnly)Choice(policy,"Location order",o.Placement,x=>o.Placement=x);
        else policy.Controls.Add(Caption("Discovery lock • Automatic publishing and writes are unavailable. Review & activate explains how to unlock them.",10,Muted));
        if(o.Sources().Length>0)Row(Card("Migration rules apply first",FinishText(o)+" To return to ongoing balancing before publication, clear the migration draft."),("Manage sources",()=>Tools(1)));
        var schedule=Card("2   Protect existing sessions","Scheduled restricts switches to the selected days. Opportunistic permits switches at any time. Both preference modes allow work outside the window. AVD must be drained and direct sign-ins protected for every switch.");
        Choice(schedule,"When to switch",o.Schedule,x=>o.Schedule=x);
        var days=new FlowLayoutPanel{AutoSize=true,Dock=DockStyle.Fill};
        foreach(var day in Enum.GetValues<DayOfWeek>())
            Toggle(days,day.ToString()[..3],o.Days.Contains(day),v=>o.Days=v?[..o.Days,day]:o.Days.Where(d=>d!=day).ToArray());
        schedule.Controls.Add(days);
        var times=new FlowLayoutPanel{AutoSize=true,Dock=DockStyle.Fill};
        void Time(string label,string value,Action<string> update)
        {
            var t=new DateTimePicker{Format=DateTimePickerFormat.Custom,CustomFormat="HH:mm",Width=90,ShowUpDown=true,Value=DateTime.Today.Add(TimeOnly.Parse(value).ToTimeSpan())};
            t.ValueChanged+=(_,_)=>{update(t.Value.ToString("HH:mm"));Edited();};
            times.Controls.Add(Caption(label,10,Ink));times.Controls.Add(t);
        }
        Time("Start",o.LocalStart,v=>o.LocalStart=v);Time("End",o.LocalEnd,v=>o.LocalEnd=v);
        times.Controls.Add(Caption(o.TimeZone,10,Muted));schedule.Controls.Add(times);
        Toggle(schedule,"Allow private staging outside the window. This consumes space and bandwidth.",o.PrepareOutsideWindow,x=>o.PrepareOutsideWindow=x);
        var copies=Card("3   Decide what to keep",$"RemoveAfterVerification deletes verified originals. Timed keeps originals for {o.KeepOriginalDays} days. Review holds them for manual review and can prevent automatic completion. Change retention and snapshot settings in Advanced settings.");
        Choice(copies,"Original profiles",o.AfterSwitch,x=>o.AfterSwitch=x);
        Toggle(copies,"Enable profile copies under the approved schedule",o.BalanceProfiles,x=>o.BalanceProfiles=x,!LocalOnly);
        Toggle(copies,"I protect all other sign-in routes, including direct RDP, during switches",o.ExternalProtectionConfirmed,x=>o.ExternalProtectionConfirmed=x,!LocalOnly);
        Toggle(copies,"Allow storage writes across all configured modules after acceptance",o.EnableStorageWrites,x=>o.EnableStorageWrites=x,!LocalOnly);
        Row(copies,("Save draft",async()=>await Execute("save")),("Review plan",()=>ShowPage(4)),("Advanced settings",()=>ShowPage(8)));
    }
    void Review(Snapshot s)
    {
        if(dirty){Row(Card("Save changes to review","A new revision requires fresh inventory and acceptance."),("Save draft",async()=>await Execute("save")),("Discard & refresh",async()=>await Execute("read")));return;}
        var o=s.Settings;
        var box=Card("Saved revision   /   "+s.Version[..8],Impact(o));
        box.Controls.Add(Caption($"{o.Computers.Length} approved computers   /   {o.Paths.Length} mapped locations   /   {o.Schedule}   /   {string.Join(", ",o.Days)}   {o.LocalStart} – {o.LocalEnd}  {o.TimeZone}\r\nOriginals   {o.AfterSwitch}    •    Batch size   {o.BatchSize}    •    Copy limit   {o.CopyMiBs} MiB/s",10,Muted));
        Details(box,s.Order,155);
        Row(box,("Refresh",async()=>await Execute("read")),("Check readiness",()=>Tools(0)),("Edit rules",()=>ShowPage(1)));
        if(LocalOnly)
        {
            Row(Card("Discovery lock is on","Prepare HTTPS and test hosts first. Enabling production controls restarts the service and unlocks live settings across all modules. You still need to save and accept a revision."),
                ("Host deployment",()=>Tools(4)),("Production controls",()=>Tools(1)));return;
        }
        var live=Card("Activation",s.Status.Split('\n').ElementAtOrDefault(1)+
            "\r\nAcceptance permits this plan to run after observation. Ending observation early can start an accepted plan immediately. Pause suspends automation at the next safe boundary. Hosts keep their last settings.");
        Row(live,("Accept / resume",async()=>await Execute("accept")),("Pause",async()=>await Execute("pause")),("End observation early",async()=>await Execute("end")));
        Row(live,("Prepare private folders",()=>Tools(1)),("Deploy host kit",()=>Tools(4)));
        if(s.Offer!="")Row(Card("Paid change",s.OfferLabel),("Approve paid change",async()=>await Execute("approve")));
        Row(Card("Pool cleanup","Cancel only an unused pool plan created by this controller."),("Cancel unused pool plan",async()=>await Execute("abandon")));
    }
}
