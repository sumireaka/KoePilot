using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace KoePilot.Windows
{
    internal static class ChatStreamTests
    {
        const string Proposal="{\"message\":\"点设置\",\"action\":{\"kind\":\"click\",\"x\":100,\"y\":80}}";
        const string Finish="data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n";

        static string Usage(long prompt,long completion)
        {
            return "data: "+new JavaScriptSerializer().Serialize(new {
                choices=new object[0],
                usage=new { prompt_tokens=prompt, completion_tokens=completion, total_tokens=prompt+completion }
            })+"\n\n";
        }

        static string Frame(string content)
        {
            return "data: "+new JavaScriptSerializer().Serialize(new {choices=new[] {
                new {index=0, delta=new {content=content,role="assistant",reasoning_content="ignore",tool_calls=new object[0]}}
            }})+"\r\n\r\n";
        }

        static void Check(bool ok,string why)
        {
            if (!ok) throw new Exception("Chat stream: "+why);
        }

        static void Reject(string events)
        {
            try
            {
                using(var input=new MemoryStream(Encoding.UTF8.GetBytes(events)))
                    Vision.ReadReply(input,true,CancellationToken.None).GetAwaiter().GetResult();
                throw new Exception("Accepted invalid completion");
            }
            catch (Vision.InvalidStep) {}
        }

        static void Send(Stream stream,string part)
        {
            byte[] data=Encoding.UTF8.GetBytes(part);
            stream.Write(data,0,data.Length);
        }

        static void Loopback(bool cancel,bool fallback)
        {
            var server=new TcpListener(IPAddress.Loopback,0);
            server.Start();
            try
            {
                string endpoint="http://127.0.0.1:"+((IPEndPoint)server.LocalEndpoint).Port+"/v1";
                using(var cts=new CancellationTokenSource(6500))
                {
                    var reply=Vision.AskAsync(endpoint,"qwen3-vl-test","",new byte[]{255,216,255,217},"点击设置","",false,cts.Token);
                    for(int attempt=0;attempt<(fallback?2:1);attempt++)
                    {
                        var accept=server.AcceptTcpClientAsync();
                        Check(accept.Wait(3000),"connect");
                        using(var peer=accept.Result)
                        using(var stream=peer.GetStream())
                        {
                            stream.ReadTimeout=3000;
                            var reader=new StreamReader(stream,Encoding.GetEncoding(28591),false,1024,true);
                            string line;
                            int length=0;
                            while(!String.IsNullOrEmpty(line=reader.ReadLine()))
                                if (line.StartsWith("Content-Length:",StringComparison.OrdinalIgnoreCase))
                                    length=Int32.Parse(line.Substring(15));
                            Check(length>0 && length<65536,"request");
                            var body=new char[length];
                            Check(reader.ReadBlock(body,0,length)==length,"body");
                            var payload=new string(body);
                            Check(payload.Contains("\"stream\":"+(attempt==0?"true":"false")) &&
                                payload.Contains("\"enable_thinking\":false"),"request flags");
                            if(attempt==0)
                                Check(payload.Contains("\"stream_options\":{\"include_usage\":true}"),"stream usage request flag");
                            if(fallback)
                            {
                                if(attempt==0) Send(stream,"HTTP/1.1 422 Test\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
                                else Send(stream,"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: application/json\r\n\r\n"+
                                    new JavaScriptSerializer().Serialize(new {choices=new[]{new {message=new {content=Proposal}}}}));
                                continue;
                            }
                            Send(stream,"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: text/event-stream; charset=utf-8\r\n\r\n"+
                                ": hello\r\n\r\n"+Frame(Proposal.Substring(0,16))+Frame(Proposal.Substring(16)));
                            Thread.Sleep(60);
                            Check(!reply.IsCompleted,"wait for stop");
                            if(cancel) cts.Cancel();
                            else Send(stream,Finish);
                            Check(Task.WhenAny(reply,Task.Delay(2200)).Result==reply,"still waiting for EOF");
                        }
                    }
                    if (cancel) { Check(reply.IsCanceled,"cancel body read"); return; }
                    var decision=reply.GetAwaiter().GetResult();
                    Check(decision.Message=="点设置" && decision.Action.Kind=="click" && decision.Action.X==100,"action");
                }
            }
            finally {server.Stop();}
        }

        // End-to-end: request include_usage, read the trailing usage-only SSE
        // chunk, synthesize a normal response, and let Vision record the cost.
        static void UsageLoopback()
        {
            var server=new TcpListener(IPAddress.Loopback,0);
            server.Start();
            string dir=Path.Combine(Path.GetTempPath(),"koepilot-chat-cost-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string path=Path.Combine(dir,"costs.jsonl");
            var previous=CostLedger.Current;
            var ledger=new CostLedger(path);
            CostLedger.Current=ledger;
            ledger.Configure(2.0,8.0,0,0);
            try
            {
                string endpoint="http://127.0.0.1:"+((IPEndPoint)server.LocalEndpoint).Port+"/v1";
                using(var cts=new CancellationTokenSource(6500))
                {
                    var reply=Vision.AskAsync(endpoint,"qwen3-vl-test","",new byte[]{255,216,255,217},"点击设置","",false,cts.Token);
                    using(var peer=server.AcceptTcpClient())
                    using(var stream=peer.GetStream())
                    {
                        stream.ReadTimeout=3000;
                        var reader=new StreamReader(stream,Encoding.GetEncoding(28591),false,1024,true);
                        string line; int length=0;
                        while(!String.IsNullOrEmpty(line=reader.ReadLine()))
                            if(line.StartsWith("Content-Length:",StringComparison.OrdinalIgnoreCase))
                                length=Int32.Parse(line.Substring(15));
                        var body=new char[length];
                        Check(reader.ReadBlock(body,0,length)==length,"usage loopback body");
                        string request=new string(body);
                        Check(request.Contains("\"stream\":true") && request.Contains("\"include_usage\":true"),"usage loopback flags");
                        Send(stream,"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: text/event-stream; charset=utf-8\r\n\r\n"+
                            Frame(Proposal.Substring(0,16))+Frame(Proposal.Substring(16))+Finish+Usage(123,45)+"data: [DONE]\n\n");
                    }
                    var decision=reply.GetAwaiter().GetResult();
                    Check(decision.Action.Kind=="click" && decision.Action.X==100,"usage loopback action");
                }
                var sum=ledger.Summary();
                Check(sum.TotalCalls==1 && sum.TotalPrompt==123 && sum.TotalCompletion==45,"usage recorded");
                Check(Math.Abs((double)sum.TotalCost-0.000606)<0.0000005,"usage cost calculated");
                ledger.Configure(2.0,8.0,0.0001,0);
                using(var cts=new CancellationTokenSource(2000))
                {
                    bool blocked=false;
                    try { Vision.AskAsync("http://127.0.0.1:"+((IPEndPoint)server.LocalEndpoint).Port+"/v1",
                        "qwen3-vl-test","",new byte[]{255,216,255,217},"点击设置","",false,cts.Token).GetAwaiter().GetResult(); }
                    catch(InvalidOperationException ex) { blocked=ex.Message.Contains("预算"); }
                    Check(blocked,"vision budget gate");
                }
            }
            finally
            {
                CostLedger.Current=previous;
                try { if(Directory.Exists(dir)) Directory.Delete(dir,true); } catch(Exception) { }
                server.Stop();
            }
        }

        static void BatchQueue()
        {
            // MaxSteps = 4 (v0.6.1 click + type + tab + type): step 23 fits (23..26), step 24+ does not.
            Check(ActionBatch.Fits(23,26) && !ActionBatch.Fits(24,26) && !ActionBatch.Fits(25,26) && !ActionBatch.Fits(26,26), "26 step cutoff");
            const string head = "{\"message\":\"测试\\\"}{\",\"steps\":[{\"kind\":\"click_element\",\"id\":1}";
            const string type = ",{\"kind\":\"type\",\"text\":\"测\\u8bd5\\\"}\\\\\"}";
            const string key = ",{\"kind\":\"key\",\"key\":\"enter\"}]}";
            foreach (var wrong in new[] { head+type+type+"]}", head+type+key.Substring(0,key.Length-2)+type+"]}",
                head+",{\"kind\":\"key\",\"key\":\"ctrl+a\"}]}", head+",{\"kind\":\"key\",\"key\":\"tab\"}]}" })
            {
                try { BatchReader.Parse(wrong); throw new Exception("Unsupported or post-submit batch step"); }
                catch (Vision.InvalidStep) { }
            }
            Func<string, Decision> parse = content => Vision.Parse(new JavaScriptSerializer().Serialize(new {
                choices = new[] { new { message = new { content } } }
            }),false);
            var answer = new TaskCompletionSource<Decision>();
            var batch = new ActionBatch(() => false);
            batch.Bind(answer.Task);
            var first = batch.NextAsync();
            foreach (char c in head.Substring(0, head.Length - 1)) batch.Feed(c.ToString());
            Check(!first.IsCompleted, "open object cannot execute");
            batch.Feed("}");
            Check(first.Wait(1000) && first.Result.Action.ElementId == 1, "closed click_element");
            foreach (char c in type) batch.Feed(c.ToString());
            Check(batch.NextAsync().Result.Action.Text == "测试\"}\\", "split escapes");
            batch.Feed(key);
            var enter = batch.NextAsync();
            Check(!enter.IsCompleted, "Enter waits for stop and whole reply");
            var full = parse(head+type+key);
            answer.SetResult(full);
            Check(full.Batch.Length == 3 && enter.Result.Action.Key == "enter" && batch.NextAsync().Result == null,
                "exactly once despite stream + final parse");

            var bad = new ActionBatch(() => false);
            bad.Bind(new TaskCompletionSource<Decision>().Task);
            bad.Feed(head);
            Check(bad.NextAsync().Result.Action.Kind == "click_element", "early first");
            bad.Feed(",{\"kind\":\"click\",\"x\":1,\"y\":2}]}");
            bool rejected = false;
            try { bad.Check(); } catch (InvalidOperationException) { rejected = true; }
            Check(rejected, "invalid tail cancels batch");
            var cancel = new TaskCompletionSource<Decision>();
            var cancelled = new ActionBatch(() => false);
            cancelled.Bind(cancel.Task);
            cancelled.Feed(head);
            cancelled.NextAsync().GetAwaiter().GetResult();
            var waiting = cancelled.NextAsync();
            cancel.SetCanceled();
            try { waiting.GetAwaiter().GetResult(); throw new Exception("ignored stream cancellation"); }
            catch (OperationCanceledException) { }
            bool paused = false;
            var queued = new ActionBatch(() => paused);
            queued.Bind(Task.FromResult(parse(head + type + "]}")));
            Check(queued.NextAsync().Result.Action.Kind == "click_element", "buffered batch");
            paused = true;
            try { queued.NextAsync().GetAwaiter().GetResult(); throw new Exception("stale step after pause"); }
            catch (InvalidOperationException) { }
            Check(ActionBatch.AllowsEnter("搜索天气") && !ActionBatch.AllowsEnter("输入天气") &&
                !ActionBatch.AllowsEnter("在搜索框输入天气，不要回车") && !ActionBatch.AllowsEnter("在搜索框输入天气") &&
                !ActionBatch.AllowsEnter("enter text in search field") && ActionBatch.AllowsEnter("press Enter"), "submission intent");
            Check(!ActionBatch.Stable("limit","click") && !ActionBatch.Stable("focus","type") &&
                !ActionBatch.Stable("unavailable","key") && ActionBatch.Stable("skip","wait"),"reaction gates");
            var before = TypedFeedback.Selection(new[] { 1 }, "1111", "");
            var after = TypedFeedback.Selection(new[] { 1 }, "1111", "1111");
            Check(TypedFeedback.Confirmed(before, after) && !TypedFeedback.Confirmed(after, after) &&
                !TypedFeedback.Confirmed(before, TypedFeedback.Selection(new[] { 2 }, "1111", "1111")) &&
                !TypedFeedback.Confirmed(before, TypedFeedback.Selection(new[] { 1 }, "1111", "11111")),
                "selection requires a new exact match in the same document");
            Console.WriteLine("ActionBatch: object boundaries, escaped JSON, final Enter, cancellation, invalid tail, pause and reaction checks passed.");
        }

        internal static void Run()
        {
            BatchQueue();
            Check(Vision.StreamEnabled(new Uri("https://dashscope.aliyuncs.com/v1"),"qwen3") &&
                !Vision.StreamEnabled(new Uri("https://dashscope.aliyuncs.com.example.org/v1"),"qwen3"),"provider");
            string data=Frame(Proposal);
            Reject(data);
            Reject(data+"data: [DONE]\n\n");
            Reject(data+Finish.Replace("stop","length"));
            Reject(data+Finish+Frame("extra"));
            Reject(data+Finish.Replace("0","1"));
            Reject(data+Finish.Replace("\"delta\":{}","\"delta\":{\"refusal\":\"no\"}"));
            Reject(data+Finish.Replace("\"delta\":{}","\"delta\":{\"tool_calls\":[{}]}"));
            Reject(data+"data: {\"choices\":[{},{}]}\n\n");
            Reject(data+"data: {\"error\":\"failed\"}\n\n");
            Reject(Frame(new string('x',65537))+Finish);
            Reject(new string(' ',1048577));
            var split=":"+new string(' ',4092-Encoding.UTF8.GetByteCount(data.Substring(0,data.IndexOf('点'))))+"\n\n"+data+Finish;
            using(var input=new MemoryStream(Encoding.UTF8.GetBytes(split)))
                Check(Vision.Content(Vision.ReadReply(input,true,CancellationToken.None).GetAwaiter().GetResult(),false)==Proposal,"UTF8 boundary");
            Loopback(false,false);
            Loopback(true,false);
            Loopback(false,true);
            UsageLoopback();
            Console.WriteLine("Chat: streamed action before EOF, UTF-8, incomplete frames, cancellation, no-think fallback, usage billing passed.");
        }
    }
}
