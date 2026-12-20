namespace Balancer;

public static class SmbSource
{
    public static string Validate(string input, IEnumerable<string> existing, IEnumerable<string> managed)
    {
        var path=input.Trim().TrimEnd('\\');
        if(path.Length>1024 || input.Any(char.IsControl) || !Publication.ValidPath(path))
            throw new InvalidDataException(@"Enter a trusted UNC folder such as \\server\share\profiles.");
        var parts=path.Split('\\');
        if(Uri.CheckHostName(parts[2])!=UriHostNameType.Dns || parts[2].Contains("..") ||
           parts[2].Equals("localhost",StringComparison.OrdinalIgnoreCase) ||
           new[]{"admin$","ipc$","print$"}.Contains(parts[3],StringComparer.OrdinalIgnoreCase) ||
           (parts[3].Length==2 && parts[3][1]=='$'))
            throw new InvalidDataException("Use the SMB server DNS name and a profile share.");
        static bool Overlap(string a,string b)=>Publication.Approved(a,b)||Publication.Approved(b,a);
        if(managed.Any(p=>!p.Equals(path,StringComparison.OrdinalIgnoreCase) && Overlap(p,path))) throw new InvalidDataException("This overlaps a managed location. Review the selected ANF paths.");
        if(existing.Any(p=>!p.Equals(path,StringComparison.OrdinalIgnoreCase) && Overlap(p,path)))
            throw new InvalidDataException("This overlaps a registered SMB source.");
        return path;
    }
}

public record ObservedLocations(DateTimeOffset At,string[] Paths);
public record SourceChoice(string Path,string[] Hosts,bool Managed)
{
    public override string ToString()=>$"{Path}    •    {(Managed?"ANF":"SMB")}    •    {Hosts.Length} hosts";
}
public record SourceInventory(SourceChoice[] Choices,string[] Missing)
{
    public static SourceInventory Collect(Options o,DateTimeOffset now,Func<string,ObservedLocations?> read)
    {
        var managed=o.Mappings().Values.Select(m=>m.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found=new Dictionary<string,List<string>>(StringComparer.OrdinalIgnoreCase);
        var missing=new List<string>();
        foreach(var host in o.Computers)
        {
            var report=read(host);
            if(report==null || report.Paths.Length==0 || report.At>now || now-report.At>TimeSpan.FromMinutes(o.ReportGraceMinutes))
            { missing.Add(host);continue; }
            foreach(var path in report.Paths.Select(p=>p.TrimEnd((char)92)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if(!found.TryGetValue(path,out var hosts))found[path]=hosts=[];
                hosts.Add(host);
            }
        }
        return new(found.Select(p=>new SourceChoice(p.Key,p.Value.ToArray(),managed.Contains(p.Key))).ToArray(),missing.ToArray());
    }
}
