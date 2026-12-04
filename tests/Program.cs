using System.IO;
using System.Net.Http;
using AutoGAD;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Diagnostics;

int checks = 0;
void Check(bool condition, string name) { if (!condition) throw new Exception(name); checks++; Console.WriteLine("PASS " + name); }
var cfg = new Config { Provider = Config.ProviderOpenAi, OpenAiKey = "test-secret-do-not-display", OpenAiModel = "test-model" };
string report = LlmErrors.Describe(cfg, new HttpRequestException("bad " + cfg.ApiKey, new Exception("nested error")));
Check(!report.Contains(cfg.ApiKey) && report.Contains("nested error") && report.Contains("Diagnostic report") && report.Contains("Drawing state"), "diagnostic details and exact-key redaction");
report = LlmErrors.Describe(cfg, new Exception("sk-proj-leakedSecret123 https://u:password@example.com/?api_key=otherSecret"));
Check(!report.Contains("leakedSecret") && !report.Contains("password") && !report.Contains("otherSecret"), "credential and URL redaction");
Check(LlmErrors.Describe(cfg, new LlmApiException("API",404,"model has been deactivated")).Contains("retired"), "deactivated model recovery");
Check(LlmErrors.Describe(cfg, new LlmApiException("API",400,"file must have a file_id or file_data")).Contains("reattach"), "malformed attachment recovery");
Check(ToolErrors.IsFailure("Command had problems: x") && ToolErrors.IsFailure("Error: failed") && ToolErrors.IsFailure("created 2; errors: invalid circle") && ToolErrors.IsFailure("Created 2\nErrors (1): invalid circle") && !ToolErrors.IsFailure("User declined."), "tool failures and partial results classified");
Check(CommandPolicy.Problem("(while T (command))") != null && CommandPolicy.Problem("_.REGEN\n_.SCRIPT\nfile.scr") != null && CommandPolicy.Problem("_.ZOOM\n_E") == null, "reject scripts while preserving ordinary commands");

async Task Exercise(bool cancel, bool stream)
{
    var socket = new TcpListener(IPAddress.Loopback,0); socket.Start(); int port=((IPEndPoint)socket.LocalEndpoint).Port; socket.Stop();
    using var listener = new HttpListener(); listener.Prefixes.Add($"http://127.0.0.1:{port}/"); listener.Start();
    cfg.OpenAiBaseUrl=$"http://127.0.0.1:{port}/v1";
    var ctor=typeof(OpenAiClient).GetConstructor(BindingFlags.Instance|BindingFlags.NonPublic,null,new[]{typeof(Config),typeof(TimeSpan)},null)!;
    var client=(OpenAiClient)ctor.Invoke(new object[]{cfg,TimeSpan.FromMilliseconds(cancel ? 5000 : 350)});
    using var serverStop=new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var server=Task.Run(async()=>{
        try {
            var ctx=await listener.GetContextAsync();
            ctx.Response.ContentType=stream ? "text/event-stream" : "application/json"; ctx.Response.SendChunked=true;
            while(!serverStop.IsCancellationRequested) {
                var bytes=Encoding.UTF8.GetBytes(stream ? ": keep-alive\n\n" : " ");
                await ctx.Response.OutputStream.WriteAsync(bytes,serverStop.Token); await ctx.Response.OutputStream.FlushAsync(serverStop.Token);
                await Task.Delay(20,serverStop.Token);
            }
        } catch(Exception e) when(e is OperationCanceledException || e is HttpListenerException || e is IOException || e is ObjectDisposedException) { }
    });
    using var userCancel=new CancellationTokenSource(); if(cancel) userCancel.CancelAfter(150);
    var sw=Stopwatch.StartNew(); bool expected=false;
    try { await client.CreateMessageAsync(new JsonArray(),new JsonArray(),new JsonArray(),userCancel.Token); }
    catch(OperationCanceledException) when(cancel) { expected=true; }
    catch(TimeoutException) when(!cancel) { expected=true; }
    finally { serverStop.Cancel(); listener.Stop(); await server; }
    Check(expected && sw.Elapsed.TotalSeconds<3, $"{(cancel ? "user cancellation" : "hard deadline")} with {(stream ? "SSE heartbeats" : "slow response body")}");
}
await Exercise(false,true); await Exercise(true,true); await Exercise(false,false);
int calls=0;
var expired=new McpDispatch(()=>{calls++;return Task.FromResult("changed");});
Check(expired.CancelBeforeStart("expired"), "queued MCP dispatch can expire");
expired.TryStart();
try { await expired.Completion; } catch(TimeoutException) { }
Check(calls==0, "expired MCP write never executes later");
var finish=new TaskCompletionSource<string>();
var running=new McpDispatch(()=>{calls++;return finish.Task;});
running.TryStart(); running.TryStart();
Check(!running.CancelBeforeStart("expired") && calls==1 && !running.Completion.IsCompleted, "running MCP write keeps ownership; dual dispatch runs once");
finish.SetResult("done"); Check(await running.Completion=="done", "running MCP result is preserved");
var broken=new McpDispatch(()=>throw new InvalidOperationException("tool failure"));
broken.TryStart(); bool propagated=false;
try { await broken.Completion; } catch(InvalidOperationException) { propagated=true; }
Check(propagated, "MCP dispatch reports tool exception");
Console.WriteLine($"{checks} regression checks passed.");
