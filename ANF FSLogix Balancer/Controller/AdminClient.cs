using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
namespace Balancer;

record Request(string Command, string Expected = "", Options? Settings = null, string Offer = "", MigrationFinish Finish=MigrationFinish.Hold);

static class AdminClient
{
    public const string PipeName="ANF.FSLogixBalancer.Admin";
    public static async Task<T> Call<T>(Request request,int seconds=12,string name=PipeName)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        using var pipe=new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(timeout.Token);
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request)+"\n"),timeout.Token);
        using var reader=new StreamReader(pipe,leaveOpen:true);
        var response=await reader.ReadLineAsync(timeout.Token);
        if(string.IsNullOrEmpty(response)) throw new IOException("The controller disconnected before confirming the request.");
        if(response.StartsWith('!'))throw new InvalidOperationException(response[1..]);
        return JsonSerializer.Deserialize<T>(response)??throw new InvalidDataException("Empty controller response.");
    }
}
