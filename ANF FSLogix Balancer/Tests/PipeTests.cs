using Balancer;
using System.IO.Pipes;
using System.Text.Json;

static class PipeTests
{
    public static async Task Run(Action<bool,string> check)
    {
        foreach(string command in new[]{"read","sources","readiness","save"})
        {
            string name="anf-test-"+Guid.NewGuid().ToString("N");
            using var server=new NamedPipeServerStream(name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous);
            using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var wait=server.WaitForConnectionAsync(limit.Token);
            var call=AdminClient.Call<string[]>(new Request(command),10,name);
            await wait;
            using var reader=new StreamReader(server,leaveOpen:true);
            var request=JsonSerializer.Deserialize<Request>((await reader.ReadLineAsync(limit.Token))!)!;
            check(request.Command==command,"pipe sends "+command);
            using(var writer=new StreamWriter(server,leaveOpen:true))
                await writer.WriteLineAsync(command=="save"?"!revision changed":JsonSerializer.Serialize(new[]{new string('a',65536)}));
            server.Dispose();
            try
            {
                var response=await call;
                check(command!="save" && response.Single().Length==65536,"complete response survives pipe disposal "+command);
            }
            catch(InvalidOperationException e) when(command=="save" && e.Message=="revision changed")
            {check(true,"controller rejection preserved");}
        }
    }
}
