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
Check(cfg.VisualEditing && !cfg.Mcp, "visual editing defaults on while the local MCP server stays opt-in");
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

Check(VisualSteps.SizeError(48) == null && VisualSteps.SizeError(49)?.Contains("No changes made") == true,
    "visual edit size limit rejects oversized requests up front");
var stages = new List<int>();
var releaseStep = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var sequence = VisualSteps.Run(12, 1, start => start(), () => true, async i =>
{
    stages.Add(i);
    if (i == 0) await releaseStep.Task;
}, default);
Check(!sequence.IsCompleted && stages.SequenceEqual(new[] { 0 }), "wait for each edit to finish before dispatching another");
releaseStep.SetResult();
await sequence;
Check(stages.SequenceEqual(Enumerable.Range(0, 12)), "twelve objects processed exactly once in order");
int committed = 0;
var interrupted = VisualSteps.Run(3, 1, start => start(), () => committed < 1,
    i => { committed++; return Task.CompletedTask; }, default);
try { await interrupted; } catch (InvalidOperationException) { }
Check(interrupted.IsFaulted && committed == 1, "document or mode change prevents later edits");
using var stepStop = new CancellationTokenSource();
Action deferredStep = null;
var stopped = VisualSteps.Run(1, 0, start => deferredStep = start, () => true,
    i => { committed++; return Task.CompletedTask; }, stepStop.Token);
stepStop.Cancel();
try { await stopped; } catch (TimeoutException) { }
deferredStep();
Check(stopped.IsFaulted && committed == 1, "stopped visual step cannot execute from a late UI message");

var presence = new McpActivity(() => throw new Exception("connection must not dispatch a tool"));
var sessions = new McpSessions(presence);
string a = sessions.Start("Codex\r\n", null, out var firstLabel), b = sessions.Start("Codex", null, out var secondLabel);
Check(a != b && sessions.Lookup(a, out var clientName) && clientName == "Codex", "separate sessions for identical clients, plain display name");
var waiting = presence.Badges(Environment.TickCount64);
Check(!presence.Busy && firstLabel != secondLabel && waiting.Length == 2 &&
    waiting.All(r => r.State == "Connected" && r.Action == "Waiting for first action"),
    "connections are visible before any drawing or tool and take no queue ownership");
presence.Drawing = new object();
Check(presence.Badges(Environment.TickCount64).Length == 2, "connection badges follow the active drawing");
sessions.End(a);
Check(!sessions.Lookup(a, out _) && sessions.Lookup(null, out _) && sessions.Lookup(b, out _), "end one session and preserve stateless access");
Check(presence.Badges(Environment.TickCount64).Single().Agent == secondLabel &&
    presence.Badges(Environment.TickCount64 + McpActivity.ConnectionMs).Length == 0,
    "disconnect removes just one waiting badge and stale notices expire");
presence.ClearConnections();
Check(presence.Badges(Environment.TickCount64).Length == 0, "server stop clears connection badges");

var queue = new McpActivity(() => { }) { Drawing = new object() };
McpActivity.Badge[] Rows() => queue.Badges(Environment.TickCount64);
var initialized = new McpSessions(queue);
var sid = initialized.Start("Codex", "Structure", out var connectedName);
var connected = Rows().Single();
var trial = queue.Run(sid, "1", "Structure", "Walls", "get_context", () => Task.FromResult("ok"), default);
Check(connectedName.StartsWith("Structure") && Rows().Single().Agent.StartsWith("Walls") &&
    Rows().Single().Color == connected.Color, "first named tool replaces the connection badge in the same color");
queue.Pump(); await trial;
Check(Rows().Single().State == "Done", "connection notice stays replaced after the first action");
queue.Drawing = new object();
var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
int writes = 0;
Task<string> WriteOnce() { writes++; return Task.FromResult("move: 2 entities processed."); }
var first = queue.Run("s1", "1", "Codex", null, "draw", () => release.Task, default);
var second = queue.Run("s2", "1", "Codex", null, "modify", WriteOnce, default, target: "C3,D4");
queue.Pump(); queue.Pump();
var rows = Rows();
Check(rows.Length == 2 && rows[0].State == "Working" && rows[1].State == "Queued" &&
    rows[0].Color != rows[1].Color && rows[0].Agent != rows[1].Agent, "same client, two agents, distinct colors and progress");
Check(!queue.TryStartChat() && queue.ActiveBadge?.Agent == rows[0].Agent && (int)queue.Status()["queued_calls"] == 1,
    "chat excluded and status available while native work runs");
queue.Cancel("s1", "1");
Check(!first.IsCompleted && !second.IsCompleted && writes == 0, "running operation retains ownership during cancellation");
release.SetResult("Created 2 entities: handles A1,B2");
await first;
queue.Pump(); queue.Pump(); await second;
Check(writes == 1 && !queue.Busy && Rows().Any(r => r.Action == "Added 2 entities  ·  #B2") &&
    Rows().Any(r => r.Action == "Moved 2 entities  ·  #D4"), "FIFO executes exactly once and reports last created and moved handles");
Check(queue.Badges(Environment.TickCount64 + McpActivity.VisibleMs).Length == 0, "recent activity expires");
var denied = queue.Run("s1", "2", "Codex", null, "save_drawing", () => Task.FromResult("User declined the save."), default);
queue.Pump(); await denied;
Check(Rows().Any(r => r.Color == rows[0].Color && r.State == "Declined"), "stable agent color and declined outcome");
var partial = McpActivity.Outcome(rows[0], "draw", "Created 1 entity: handles F1\nErrors (1): private path");
Check(partial.State == "Error" && !partial.Action.Contains("private"), "partial result is an error without raw tool output");
var switched = queue.Run("s1", "3", "Codex", null, "modify", WriteOnce, default);
queue.Drawing = new object(); queue.Pump();
Check((await switched).Contains("drawing changed") && writes == 1 && Rows().Length == 0, "drawing switch blocks queued writes and hides old badges");
var stale = queue.Run("s2", "2", "Codex", null, "modify", WriteOnce, default);
queue.Pump();
Check((await stale).Contains("different drawing") && writes == 1, "agent must check the new active drawing between calls");
var inspect = queue.Run("s2", "3", "Codex", null, "get_context", () => Task.FromResult("ok"), default);
queue.Pump(); await inspect;
var resumed = queue.Run("s2", "4", "Codex", null, "create_table", () => Task.FromResult("Table inserted: handle CA, 2 rows"), default);
queue.Pump(); await resumed;
Check(Rows().Single().Action.EndsWith("#CA"), "checking context binds the new drawing and shows table handle");
var pending = queue.Run("s1", "4", "Codex", "Walls", "modify", WriteOnce, default);
var other = queue.Run("s1", "5", "Codex", "Lights", "modify", WriteOnce, default);
Check(Rows().Where(r => r.State == "Queued").Select(r => r.Color).Distinct().Count() == 2, "named agents sharing a connection get separate colors");
queue.Cancel("s1", "4");
try { await pending; } catch (TimeoutException) { }
queue.Pump(); await other;
Check(writes == 2 && !queue.Busy && Rows().Any(r => r.State == "Cancelled" && r.Agent.StartsWith("Walls")),
    "session cancellation removes only the matching queued request");
var late = queue.Run("s2", "6", "Codex", null, "draw", WriteOnce, default, timeoutMs: 30);
try { await late; } catch (TimeoutException) { }
queue.Pump();
Check(late.IsFaulted && writes == 2 && queue.TryStartChat(), "expired request cannot execute and chat can acquire ownership");
Check(ToolErrors.IsFailure(await queue.Run("s2", "7", "Codex", null, "draw", WriteOnce, default)), "chat excludes MCP admission");
queue.EndChat();
using var stop = new CancellationTokenSource();
var full = Enumerable.Range(0, McpActivity.Capacity).Select(i =>
    queue.Run("client" + i, "1", "Codex", null, "draw", WriteOnce, stop.Token)).ToArray();
Check(Rows().Select(r => r.Color).Distinct().Count() == McpActivity.Capacity &&
    (await queue.Run("extra", "2", "Codex", null, "draw", WriteOnce, default)).Contains("queue full"), "bounded queue and unique live colors");
stop.Cancel();
try { await Task.WhenAll(full); } catch (TimeoutException) { }
queue.Pump();
Check(full.All(t => t.IsFaulted) && !queue.Busy && writes == 2, "shutdown cancels every pending write");

var segment = new DrawingStroke("Line  #1", new[] { new WorldPoint(10, 20, 0), new WorldPoint(110, 20, 0) });
var poly = new DrawingStroke("Polyline  #2", new[] { new WorldPoint(230, 100, 0),
    new WorldPoint(230, 200, 0), new WorldPoint(330, 200, 0), new WorldPoint(230, 100, 0) });
var motion = new DrawingMotion(connected, new object(), new[] { segment, poly }, 0);
var mid = motion.At((long)(motion.End * .22));
Check(mid.Current == 0 && Math.Abs(mid.Tip.X - 60) < 1 && mid.Tip.Y == 20,
    "pointer interpolates along the actual line");
var turn = motion.At((long)(motion.End * .72));
Check(turn.Current == 1 && turn.Vertex == 1 && turn.Tip.Y == 200 && Math.Abs(turn.Tip.X - 280) < 2,
    "pointer turns at polyline vertices");
Check(motion.At(motion.End + 1).Tip == poly.Points[0], "closed polyline ends at its first vertex");
var area = new System.Drawing.Size(800, 600);
int pan = 0;
System.Drawing.Point Project(WorldPoint p) => new((int)p.X + pan, (int)p.Y);
var color = System.Drawing.Color.SkyBlue;
var projected = PointerWindow.Project(motion, (long)(motion.End * .6), color, Project, area);
Check(projected.Paths.Count == 2 && projected.Paths[0][0].X == 230 && projected.Paths[1][^1].X == 110 &&
    projected.Detail.Contains("2/2") && projected.Name == connected.Agent, "separate paths, named badge and progress");
pan = 42;
Check(PointerWindow.Project(motion, (long)(motion.End * .6), color, Project, area).Tip.X == projected.Tip.X + 42,
    "pointer reprojects with a viewport pan");
pan = -400;
Check(PointerWindow.Project(motion, motion.End, color, Project, area) == null, "off-screen edits have no false edge pointer");
var single = new DrawingMotion(connected, new object(), new[] { new DrawingStroke("Text", new[] { segment.Points[0] }) }, 0);
Check(single.At(200).Tip == segment.Points[0], "text and other single-point edits remain anchored");
var batch = new DrawingMotion(connected, new object(), Enumerable.Repeat(segment, 5000).ToArray(), 0);
Check(batch.End <= 8000 && batch.At(batch.End).Current == 4999, "large batches have a bounded animation and reach the last entity");
var furniture = Enumerable.Range(0, 12).Select(i =>
    new DrawingStroke("Layer · Block  #" + i, DrawingStroke.Footprint(
        new WorldPoint(10 + 50 * i, 20, 2), new WorldPoint(40 + 50 * i, 50, 8)))).ToArray();
var layerEdit = new DrawingMotion(connected, new object(), furniture, 0);
var quick = new DrawingMotion(connected, new object(), new[] { segment }, 30, VisualSteps.InspectMs);
Check(quick.End == 30 + VisualSteps.InspectMs && quick.At(quick.End).Tip == segment.Points[1],
    "inspection motion reaches the object endpoint within one step");
pan = 0;
Check(furniture[0].Points.SequenceEqual(new WorldPoint[] {
    new(10,20,5), new(40,20,5), new(40,50,5), new(10,50,5), new(10,20,5)
}), "furniture outline follows block bounds at mid-height");
Check(Enumerable.Range(0, furniture.Length).All(i => {
    var cursor = PointerWindow.Project(layerEdit, (long)(layerEdit.End * (i + 0.5) / furniture.Length), color, Project, area);
    return cursor != null && cursor.Detail.EndsWith($"{i+1}/12") && cursor.Tip.X >= 10 + 50 * i &&
        cursor.Tip.X <= 40 + 50 * i && cursor.Tip.Y is >= 20 and <= 50;
}), "one layer update visits each of twelve furniture blocks in order");
Check(DrawingStroke.Footprint(new(10, 10, 0), new(10, 10, 0)).Length == 1 &&
    DrawingStroke.Footprint(new(10, 10, 0), new(10, 40, 0)).Length == 2, "degenerate block extents reduce to a point or line");
Console.WriteLine($"{checks} regression checks passed.");
