using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace KoePilot.Windows
{
    // Chat Completions streaming for DashScope, inspired by SayHand's
    // ChatStreamAdapter. A delta is never itself a desktop command.
    internal static partial class Vision
    {
        const int MaxReplyBytes=1024*1024;
        internal static bool StreamEnabled(Uri url,string model)
        {
            return url.Host.Equals("dashscope.aliyuncs.com",StringComparison.OrdinalIgnoreCase) ||
                url.Host.StartsWith("dashscope-",StringComparison.OrdinalIgnoreCase) &&
                    url.Host.EndsWith(".aliyuncs.com",StringComparison.OrdinalIgnoreCase) ||
                LocalHost(url) && model.Trim().StartsWith("qwen",StringComparison.OrdinalIgnoreCase);
        }

        // ResponseHeadersRead ends HttpClient's timeout at the headers. Cover
        // the body too, including streams that never send a terminating frame.
        static async Task<string> ReadChatBody(HttpResponseMessage response,CancellationToken token,ActionBatch batch,int usedBudget=OutputTokenBudget.StandardFast)
        {
            using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(90000);
                using(timeout.Token.Register(response.Dispose))
                try
                {
                    var type=response.Content.Headers.ContentType;
                    bool sse=type!=null && String.Equals(type.MediaType,"text/event-stream",StringComparison.OrdinalIgnoreCase);
                    if (response.Content.Headers.ContentLength>MaxReplyBytes) throw Invalid();
                    using(var input=await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        return await ReadReply(input,sse,timeout.Token,true,batch,usedBudget).ConfigureAwait(false);
                }
                catch(Exception ex)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    if (ex is OutputTruncatedException) throw;
                    if (ex is IOException || ex is ObjectDisposedException || ex is System.Net.WebException)
                        throw new InvalidOperationException("视觉服务在回答完成前断开，未执行本步。");
                    if (ex is DecoderFallbackException) throw Invalid();
                    throw;
                }
            }
        }

        internal static async Task<string> ReadReply(Stream input,bool sse,CancellationToken token,bool waitForUsage=true,ActionBatch batch=null,int usedBudget=OutputTokenBudget.StandardFast)
        {
            var utf8=new UTF8Encoding(false,true);
            var buffer=new byte[4096];
            var splitter=new ThinkStreamSplitter();
            var data=new StringBuilder();
            int total=0;
            bool finished=false;
            Dictionary<string,object> usage=null;
            Task<int> pendingRead=null;
            using(var line=new MemoryStream())
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    int n;
                    if(pendingRead!=null)
                    {
                        n=await pendingRead.ConfigureAwait(false);
                        pendingRead=null;
                    }
                    else if(sse && finished && waitForUsage)
                    {
                        // With stream_options.include_usage the provider sends a
                        // usage-only chunk after finish_reason. Wait briefly for it
                        // (or [DONE]/EOF). .NET Framework network streams do not
                        // reliably observe ReadAsync cancellation tokens, so race
                        // the read against a short timer and abandon it on timeout
                        // (the response is disposed immediately afterwards).
                        pendingRead=input.ReadAsync(buffer,0,buffer.Length,token);
                        Task first=await Task.WhenAny(pendingRead,Task.Delay(350,token)).ConfigureAwait(false);
                        if(first!=pendingRead)
                        {
                            token.ThrowIfCancellationRequested();
                            if(!pendingRead.IsCompleted)
                            {
                                ObserveAbandoned(pendingRead);
                                pendingRead=null;
                                break;
                            }
                        }
                        n=await pendingRead.ConfigureAwait(false);
                        pendingRead=null;
                    }
                    else
                    {
                        n=await input.ReadAsync(buffer,0,buffer.Length,token).ConfigureAwait(false);
                    }
                    token.ThrowIfCancellationRequested();
                    if (n==0) break;
                    total+=n;
                    if (total>MaxReplyBytes) throw Invalid();
                    if (!sse) { line.Write(buffer,0,n); continue; }
                    int start=0;
                    for(int i=0;i<n;i++)
                    {
                        if (buffer[i]!=10) continue;
                        line.Write(buffer,start,i-start);
                        start=i+1;
                        string part=utf8.GetString(line.GetBuffer(),0,(int)line.Length).TrimEnd('\r').TrimStart('\uFEFF');
                        line.SetLength(0);
                        if (part.StartsWith("data:",StringComparison.Ordinal))
                        {
                            if(data.Length>0) data.Append('\n');
                            data.Append(part.Substring(5).TrimStart(' '));
                        }
                        else if (part.Length==0 && data.Length!=0)
                        {
                            string eventData=data.ToString();
                            data.Clear();
                            if(eventData.Trim()=="[DONE]")
                            {
                                token.ThrowIfCancellationRequested();
                                if(finished) return SynthesizedReply(splitter.VisibleText,usage);
                                throw Invalid();
                            }
                            Dictionary<string,object> chunkUsage;
                            bool chunkFinished;
                            int startVisible=splitter.VisibleLength;
                            int startReasoning=splitter.ReasoningLength;
                            AppendDelta(eventData,splitter,out chunkUsage,out chunkFinished,usedBudget);
                            if (finished && (chunkFinished || splitter.VisibleLength!=startVisible || splitter.ReasoningLength!=startReasoning))
                                throw Invalid();
                            if (batch!=null && splitter.VisibleLength>startVisible)
                                batch.Feed(splitter.VisibleSlice(startVisible));
                            if(chunkUsage!=null) usage=chunkUsage;
                            if(chunkFinished) finished=true;
                            if(finished && (usage!=null || !waitForUsage))
                                return SynthesizedReply(splitter.VisibleText,usage);
                        }
                    }
                    line.Write(buffer,start,n-start);
                }
                if (sse)
                {
                    if(finished) return SynthesizedReply(splitter.VisibleText,usage);
                    throw Invalid();
                }
                return utf8.GetString(line.GetBuffer(),0,(int)line.Length);
            }
        }

        static void ObserveAbandoned(Task<int> pending)
        {
            pending.ContinueWith(delegate(Task<int> t) { var ignored=t.Exception; },
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
        }

        static string SynthesizedReply(string content,Dictionary<string,object> usage)
        {
            if(usage!=null)
                return Json().Serialize(new {choices=new[] {
                    new {finish_reason="stop",message=new {content=content}}
                }, usage=usage});
            return Json().Serialize(new {choices=new[] {
                new {finish_reason="stop",message=new {content=content}}
            }});
        }

        static void AppendDelta(string data,ThinkStreamSplitter splitter,out Dictionary<string,object> usage,out bool finished,int usedBudget=OutputTokenBudget.StandardFast)
        {
            usage=null;
            finished=false;
            var chunk=ReadObject(data);
            if (chunk.ContainsKey("error"))
            {
                string errStr = Convert.ToString(chunk["error"]) ?? "";
                if (errStr.IndexOf("max_output_tokens", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    errStr.IndexOf("max_tokens", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    splitter.Finish();
                    throw new OutputTruncatedException("max_output_tokens", usedBudget, splitter.ReasoningText, splitter.VisibleText);
                }
                throw Invalid();
            }
            object usageValue;
            if(chunk.TryGetValue("usage",out usageValue))
            {
                var map=usageValue as Dictionary<string,object>;
                if(map!=null) usage=map;
            }
            var choices=Required<object[]>(chunk,"choices");
            if (choices.Length==0)
            {
                if(usage!=null) return;
                throw Invalid();
            }
            if (choices.Length!=1) throw Invalid();
            var choice=choices[0] as Dictionary<string,object>;
            if (choice==null || choice.ContainsKey("index") && ExactInt(choice,"index")!=0) throw Invalid();
            var delta=Required<Dictionary<string,object>>(choice,"delta");
            object value;
            if (delta.TryGetValue("tool_calls",out value) && value!=null &&
                (!(value is object[]) || ((object[])value).Length!=0)) throw Invalid();
            foreach(var key in new[]{"function_call","refusal"})
                if(delta.TryGetValue(key,out value) && value!=null) throw Invalid();
            if (delta.TryGetValue("role",out value) && value!=null && !Object.Equals(value,"assistant")) throw Invalid();
            foreach(var rKey in new[]{"reasoning_content","reasoning","reasoning_text"})
            {
                if (delta.TryGetValue(rKey,out value) && value is string)
                    splitter.AppendReasoning((string)value);
            }
            if (delta.TryGetValue("content",out value) && value!=null)
            {
                if (!(value is string)) throw Invalid();
                splitter.FeedContent((string)value);
                if(splitter.VisibleLength>65536) throw Invalid();
            }
            if (!choice.TryGetValue("finish_reason",out value) || value==null) return;
            splitter.Finish();
            if (Object.Equals(value,"length") || Object.Equals(value,"max_output_tokens"))
                throw new OutputTruncatedException(Convert.ToString(value), usedBudget, splitter.ReasoningText, splitter.VisibleText);
            if (!Object.Equals(value,"stop")) throw Invalid();
            if (splitter.VisibleText.Trim().Length==0)
            {
                if (splitter.ReasoningText.Trim().Length>0)
                    throw new OutputTruncatedException("empty_after_reasoning", usedBudget, splitter.ReasoningText, "");
                throw Invalid();
            }
            finished=true;
        }
    }
}
