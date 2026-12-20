using System.Text.Json;
namespace Balancer;

// Keep the first field compatible with existing incident queries.
public static class Trail
{
    public static string Line(string resource, string detail, string scope, string version, string correlation)
    {
        static string Clean(string s) => s.Replace('\r',' ').Replace('\n',' ').Replace('\0',' ');
        var text = $"{Clean(resource).Replace('|','/')} | {Clean(detail)}";
        if (text.Length > 14000) text = text[..14000] + " [truncated]";
        return $"{text} | Scope={Clean(scope)} Plan={version} Run={correlation}";
    }

    public static IEnumerable<string> Changes(Options before, Options after)
    {
        var old = JsonSerializer.SerializeToElement(before);
        var current=JsonSerializer.SerializeToElement(after);
        foreach (var item in current.EnumerateObject())
        {
            if (!old.TryGetProperty(item.Name,out var value)) { yield return $"{item.Name} added {item.Value.GetRawText()}"; continue; }
            if (!JsonElement.DeepEquals(value, item.Value))
                yield return $"{item.Name} changed from {value.GetRawText()} to {item.Value.GetRawText()}";
        }
        foreach(var item in old.EnumerateObject()) if(!current.TryGetProperty(item.Name,out _)) yield return $"{item.Name} removed";
    }
}
