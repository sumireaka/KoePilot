using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace KoePilot.Windows
{
    // A provider may repeat a final or deliver it late, after the next speech
    // onset. Two rapid distinct utterances are valid.
    internal sealed class TranscriptGate
    {
        readonly HashSet<string> retired = new HashSet<string>(StringComparer.Ordinal);
        readonly Queue<string> order = new Queue<string>();
        readonly StringBuilder buffer = new StringBuilder();
        bool pending, abandoned;
        bool playback, micOnset, rejectedInput;
        readonly Queue<string> rejectedReplies = new Queue<string>();
        int micTick;

        // One local onset admits one provider utterance. A playback transition never
        // revokes an item that was already in progress. Check BEFORE Start retires it.
        internal void GuardPlayback(bool active)
        {
            lock (buffer) playback=active;
        }

        internal void MicrophoneDetected()
        {
            lock (buffer) { micOnset=true; micTick=Environment.TickCount; }
        }

        bool Admit(string id)
        {
            if (!playback || micOnset && unchecked((uint)(Environment.TickCount-micTick)) < 4000)
                return true;
            rejectedInput=true;
            Retire(id);
            return false;
        }

        internal void TypedInput()
        {
            lock (buffer) rejectedInput=false;
        }

        // Server-side VAD can produce a response (even a task-cancel tool)
        // for a rejected item. Preserve any already active, identified reply.
        internal bool RejectOutput(RealtimeEvent ev, string activeId)
        {
            switch (ev.Kind)
            {
                case RealtimeEventKind.ResponseCreated:
                case RealtimeEventKind.AssistantAudioDelta:
                case RealtimeEventKind.AssistantTextDelta:
                case RealtimeEventKind.AssistantTextDone:
                case RealtimeEventKind.FunctionCallDone:
                case RealtimeEventKind.ResponseDone: break;
                default: return false;
            }
            lock (buffer)
            {
                string id=ev.ResponseId;
                if (!String.IsNullOrEmpty(id) && rejectedReplies.Contains(id)) return true;
                if (!rejectedInput || !String.IsNullOrEmpty(id) && id==activeId) return false;
                if (!String.IsNullOrEmpty(id))
                {
                    rejectedReplies.Enqueue(id);
                    if (rejectedReplies.Count>32) rejectedReplies.Dequeue();
                }
                return true;
            }
        }

        string current="", unkeyed="";
        int unkeyedAt;
        void Retire(string id)
        {
            if (String.IsNullOrEmpty(id) || !retired.Add(id)) return;
            order.Enqueue(id);
            if (order.Count>128) retired.Remove(order.Dequeue());
        }
        internal bool HasPartial(string id)
        {
            lock (buffer) return pending && current == id;
        }

        internal bool Start(string id)
        {
            lock (buffer)
            {
                if (!String.IsNullOrEmpty(id) && retired.Contains(id)) return false;
                if (pending && !String.IsNullOrEmpty(id) && current==id) return false;
                if (!Admit(id)) return false;
                rejectedInput=micOnset=false;
                if (current!=id) Retire(current);
                unkeyed="";
                current=id ?? "";
                pending=true;
                abandoned=false;
                buffer.Clear();
                return true;
            }
        }
        internal void Abandon()
        {
            lock (buffer)
            {
                micOnset=false;
                // Stopping an already routed job must not consume the next final.
                if (!pending) return;
                Retire(current);
                abandoned=true;
                pending=false;
                buffer.Clear();
            }
        }
        internal bool Receive(RealtimeEvent ev,out bool implicitStart,out string words)
        {
            lock (buffer)
            {
                words="";
                implicitStart=false;
                bool done=ev.Kind==RealtimeEventKind.UserTranscriptDone;
                bool final=done || ev.Kind==RealtimeEventKind.UserTranscriptFailed;
                bool wasPending=pending;
                // Some services omit speech_started and send the first partial or final directly.
                if (!abandoned && retired.Contains(ev.ItemId)) return false;
                bool discardedTail=abandoned && (current.Length==0 || String.IsNullOrEmpty(ev.ItemId) || ev.ItemId==current);
                if (!pending && !discardedTail && !Admit(ev.ItemId)) return false;
                if (done) words=ev.Text.Length>0 ? ev.Text : buffer.ToString().Trim();
                if (!Accept(ev.ItemId,final,words))
                {
                    // A retransmitted anonymous final may follow repeated
                    // deltas. Do not carry them into the next utterance.
                    if (final && !pending) buffer.Clear();
                    return false;
                }
                rejectedInput=false;
                if (!wasPending || final) micOnset=false;
                implicitStart=!wasPending && !final;
                if (final) buffer.Clear();
                else if (ev.Kind!=RealtimeEventKind.SpeechStopped && ev.Text.Length>0)
                {
                    if (ev.Kind==RealtimeEventKind.UserTranscriptReplace) buffer.Clear();
                    if (buffer.Length<2000) buffer.Append(ev.Text);
                    words=buffer.ToString().Trim();
                }
                return true;
            }
        }
        internal bool Accept(string id,bool final,string words="")
        {
            if (abandoned)
            {
                // Without IDs an explicit onset or the end of the discarded
                // utterance is the only reliable boundary. A different known
                // ID can also begin a turn on providers that omit VAD events.
                bool same=current.Length==0 || String.IsNullOrEmpty(id) || id==current;
                if (same && !final) return false;
                if (id!=current && retired.Contains(id)) return false;
                abandoned=false;
                current="";
                if (same)
                {
                    Retire(id);
                    unkeyed=words;
                    unkeyedAt=Environment.TickCount;
                    return false;
                }
            }
            if (!String.IsNullOrEmpty(id))
            {
                if (retired.Contains(id) || current.Length!=0 && id!=current) return false;
                current=id;
            }
            pending=!final;
            if (final)
            {
                // Without a provider item id or speech onset, only ignore
                // identical retransmissions. Never reject a different request.
                if (current.Length==0 && !String.IsNullOrEmpty(words))
                {
                    if (words==unkeyed && unchecked((uint)(Environment.TickCount-unkeyedAt))<650) return false;
                    unkeyed=words;
                    unkeyedAt=Environment.TickCount;
                }
                else unkeyed="";
                Retire(current);
                current="";
            }
            return true;
        }
    }

    internal sealed partial class PanelController
    {
        internal Func<Target,PlaybackCommand,CancellationToken,Task<PlaybackResult>> ControlPlayer=Playback.Run;
        bool routed, refused, heardFinal, protectResult, editOffered, readOnly;
        bool waitForWords
        {
            get { return dispatchGate.IsSoftPaused; }
            set { if (value) dispatchGate.SoftPause(); else dispatchGate.ResumeSoftPause(); }
        }
        int turnSerial;
        string voicePrompt = "";
        bool awaitingInterpretation, pttTurn, earlyIntent;
        internal Action<string> LocalOpen=Desktop.OpenOrFocusApp;
        // Only a standalone, affirmative user request may start the one-shot loopback.
        static readonly Regex ListenSpeaker = new Regex(
            @"^(?:(?:koepilot|小助手|小koe|请问|请你?|麻烦你?|你?能不能|你?能否|你?可不可以|你?可以|帮我|给我|你)[，,\s]*){0,5}" +
            @"(?:听(?:一听|听|一下|下)?|识别(?:一下)?|转写(?:一下)?)\s*" +
            @"(?:(?:电脑|系统)(?:里|上)?(?:正在|在)?(?:播放|放出|发出|放)?的?(?:外放(?:的?(?:声音|音频))?|声音|音频)|外放(?:的?(?:声音|音频))?)" +
            @"(?:可以吗|好吗|行吗|吧|吗)?[。！？?!.]*$", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50));

        internal static bool IsListenSpeakerCommand(string text)
        {
            if (String.IsNullOrWhiteSpace(text) || text.Length>80 || Utterance.Refusal(text) || Utterance.IsQuestion(text)) return false;
            return ListenSpeaker.IsMatch(Regex.Replace(text.Trim(), @"\s+", ""));
        }

        internal static bool IsResumeCommand(string text)
        {
            return !String.IsNullOrWhiteSpace(text) && text.Length <= 40 &&
                Regex.IsMatch(text.Trim(), @"^(?:继续|接着做|接着来|继续操作|继续执行|继续刚才的任务|恢复任务|resume|continue)[。！!吧呀啊]*$", RegexOptions.IgnoreCase);
        }

        internal static bool IsTaskStatusQuery(string text)
        {
            return !String.IsNullOrWhiteSpace(text) && text.Length <= 48 &&
                Regex.IsMatch(text.Trim(), @"^(?:(?:koepilot|小助手|小koe|请问)[，,\s]*)*(?:现在|当前|任务)?(?:做到哪(?:一步|里|儿)?了?|进行到哪(?:一步|里|儿)?了?|执行到哪(?:一步|里|儿)?了?|什么进度|任务进度(?:怎么样|如何)?|还在(?:做|执行|运行)吗)[。！？?!]*$", RegexOptions.IgnoreCase);
        }

        static readonly HashSet<string> InAppPanelNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "设置", "菜单", "筛选", "选集", "下载", "下载管理", "下载界面", "收藏", "历史", "历史记录",
            "个人中心", "主页", "首页", "评论", "评论区", "弹幕", "字幕", "播放列表", "目录", "详情"
        };

        internal static string OpenRequest(string text)
        {
            if (String.IsNullOrWhiteSpace(text) || Utterance.Refusal(text) || Utterance.IsQuestion(text)) return null;
            var m=Regex.Match(text.Trim(),@"^(?:(?:koepilot|小助手|小koe|请问|请你?|麻烦你?|你?能不能|你?能否|你?可不可以|你?可以|帮我|给我)[，,\s]*)*(?:打开|启动|切换到|切到|open )\s*(.{1,40}?)(?:可以吗|好吗|行吗|吧|吗)?[。！？?!]*$",RegexOptions.IgnoreCase);
            string query=Regex.Replace(m.Groups[1].Value.Trim(),@"^[bBＢｂ]\s*站$","B站");
            if (!m.Success || AppCatalog.IsBlockedName(query) || InAppPanelNames.Contains(query)) return null;
            if (query.IndexOfAny(new[] { '搜', '查', '找', '点', '看', '播' }) >= 0) return null;
            if (AppCatalog.FindKnownWebUrl(query)!=null || AppCatalog.FindSystemExecutable(query)!=null ||
                AppCatalog.AliasMap.ContainsKey(query))
                return query;
            var shortcut = AppCatalog.FindShortcut(query);
            return shortcut != null && shortcut.Name.Equals(query, StringComparison.OrdinalIgnoreCase) ? query : null;
        }

        void OpenLocal(string request,string name,bool fromEarlyClause=false)
        {
            if (stage==Stage.AutoRun) StopAutoTask("");
            if (!fromEarlyClause) { routed=protectResult=heardFinal=true; }
            else { protectResult=true; }
            editOffered=refused=false;
            goal=request;
            currentJobId=Guid.NewGuid();
            Guid jobId = currentJobId;
            if (fromEarlyClause) earlyClauseJobId = jobId;
            taskState.Begin(currentJobId,request,request,"桌面");
            completionTracker.Reset();
            autoPaused=false;
            stepLabel="正在打开 "+name;
            bubbleText=brainPlanLine=routeStatus="";
            bubbleIsError=false;
            ResetRunMetrics();
            Render(Stage.AutoRun);
            Run(async token=>{
                if (ArmHardwareTakeover && !keys.Escape(true)) throw new InvalidOperationException("无法注册 Esc 急停。");
                var decision=new Decision {Message="打开指定应用",Action=new AgentAction {Kind="open_app",Text=name}};
                var reason=Policy.BlockReason(request,"",decision,false);
                if (reason!=null) throw new InvalidOperationException(reason);
                var sw=Stopwatch.StartNew();
                if (liveTelemetry != null) liveTelemetry.MarkFirstAction(fromEarlyClause ? "early_local_open" : "local_open");
                await Task.Run(()=>{ token.ThrowIfCancellationRequested(); LocalOpen(name); },token);
                token.ThrowIfCancellationRequested();
                timeline.Record("live.route",fromEarlyClause?"early_local_open":"local_open",null,sw.ElapsedMilliseconds);
                RememberRequest(request);
                FinishAutoTask(RunOutcomeState.Completed,"已发出打开「"+name+"」的请求。",false);
                ContinueAfterEarlyLocal(jobId);
            });
        }

        async void AwaitIntent(int epoch, bool explicitWake)
        {
            await Task.Delay(2600);
            if (closing || epoch!=turnSerial || !LiveConnected || !awaitingInterpretation || routed) return;
            awaitingInterpretation=false;
            refused=true;
            if (explicitWake && String.IsNullOrWhiteSpace(bubbleText))
                RouteHint("还没确定要执行的动作。请补充目标，或点这里改字后按回车。","clarify",true);
            else
            {
                routeStatus="对话中 · 未执行桌面操作";
                RefreshHudUi();
            }
        }
        string seekLead="";
        int seekLeadAt;
        IntPtr seekWindow;
        string seekTitle="";
        uint seekPid;
        bool seekCorrectionOnly;

        void RememberSeek(string lead,bool correctionOnly)
        {
            seekWindow=Desktop.Foreground();
            var title=new StringBuilder(512);
            Native.GetWindowText(seekWindow,title,title.Capacity);
            Native.GetWindowThreadProcessId(seekWindow,out seekPid);
            seekTitle=title.ToString();
            seekLead=lead;
            seekCorrectionOnly=correctionOnly;
            seekLeadAt=Environment.TickCount;
        }

        string RecentSeek(bool correction)
        {
            if (seekLead.Length==0 || seekCorrectionOnly && !correction ||
                unchecked((uint)(Environment.TickCount-seekLeadAt))>4500 ||
                seekWindow==IntPtr.Zero || Desktop.Foreground()!=seekWindow) return "";
            // A browser may switch tabs without changing the top-level HWND.
            uint pid;
            var title=new StringBuilder(512);
            if (Native.GetWindowThreadProcessId(seekWindow,out pid)==0 || pid!=seekPid ||
                Native.GetWindowText(seekWindow,title,title.Capacity)==0 || title.ToString()!=seekTitle) return "";
            return seekLead;
        }

        string lastDesktopRequest="";
        DestructiveSnapshot lastDesktopWindow;
        DateTime desktopAt;
        string routeStatus="";
        CancellationTokenSource directWork;

        // Owned by the dispatcher. Aborting the current plan must not cancel
        // the job, renew its step budget or outlive a replacement job.
        sealed class LivePlan : IDisposable
        {
            internal readonly CancellationToken Job;
            CancellationTokenSource work;
            internal bool Dispatching, RetiredBatch, TakeoverPaused;
            internal CancellationToken Token { get { return work.Token; } }

            internal LivePlan(CancellationToken job)
            {
                Job = job;
                work = CancellationTokenSource.CreateLinkedTokenSource(job);
            }

            internal void Cancel() { work.Cancel(); }
            internal void Restart(bool retiredBatch)
            {
                work.Dispose();
                work = CancellationTokenSource.CreateLinkedTokenSource(Job);
                RetiredBatch = retiredBatch;
                TakeoverPaused = false;
            }
            public void Dispose() { work.Dispose(); }
        }

        LivePlan activePlan;

        void InterruptInput()
        {
            if (directWork != null) directWork.Cancel();
            var plan = activePlan;
            if (plan == null || !plan.Dispatching || plan.Token.IsCancellationRequested) return;
            batchRevision++;
            plan.Cancel();
            Remember("语音或暂停打断了上一动作，可能只完成一部分。先核对最新画面，不得盲目重发、重复输入或提交。");
        }

        void ResetVoiceTurn(bool awaiting)
        {
            turnSerial++;
            earlyClause.Reset(turnSerial);
            pendingAfterEarlyLocal = null;
            earlyLeadContext = "";
            previewButton=null;
            awaitingInterpretation=pttTurn=earlyIntent=false;
            routed=refused=heardFinal=protectResult=editOffered=false;
            currentTurnTranscript=routeStatus="";
            waitForWords=awaiting;
            if (awaiting)
            {
                InterruptInput();
                OnsetDeadline(turnSerial);
            }
        }

        // Only explicit user stops and timeouts retire unfinished speech.
        // StopAutoTask is also used to replace work during a correction.
        void AbortVoiceInput()
        {
            if (live==null) return;
            CancelEarlyClause("abort");
            live.AbandonInput();
            if (directWork!=null) directWork.Cancel();
            ResetVoiceTurn(false);
            heardFinal=refused=protectResult=true;
            lastDesktopRequest=seekLead="";
            ReleaseVoiceInput();
        }

        // A failed transcription ends only its own input. Keep the job,
        // desktop context, and any explicit pause intact.
        void DropEmptyTurn(string message, string code)
        {
            ResetVoiceTurn(false);
            heardFinal=refused=protectResult=true;
            ReleaseVoiceInput();
            if (stage==Stage.AutoRun)
            {
                timeline.Record("live.ignored", code);
                RefreshHudUi();
            }
            else RouteHint(message, code, false);
        }

        async void OnsetDeadline(int turn)
        {
            await Task.Delay(5000);
            if (closing || turn!=turnSerial || !waitForWords || heardFinal) return;
            var socket = live as RealtimeSocketSession;
            if (String.IsNullOrWhiteSpace(currentTurnTranscript) && !(socket != null && socket.RecognizingSpeech))
            {
                if (live!=null) live.AbandonInput();
                DropEmptyTurn("未收到完整指令。", "asr_onset_idle");
                return;
            }
            await Task.Delay(25000);
            if (closing || turn!=turnSerial || !waitForWords || heardFinal) return;
            if (live!=null) live.AbandonInput();
            DropEmptyTurn("未收到完整指令。", "asr_timeout");
        }

        async void TranscriptionDeadline()
        {
            int epoch=turnSerial;
            await Task.Delay(3500);
            if (closing || !LiveConnected || turnSerial!=epoch || heardFinal) return;
            live.AbandonInput();
            DropEmptyTurn("没有收到完整字幕。请重说，或点输入框打字。","no_final");
        }

        void RouteHint(string message,string code,bool canEdit)
        {
            timeline.Record("live.route",code);
            protectResult=true;
            editOffered=canEdit && !String.IsNullOrWhiteSpace(latestSpokenGoal);
            routeStatus=editOffered ? "点击下方提示可修改识别文字" : "";
            ShowBubble(message,true);
        }

        void EditHeard()
        {
            if (stage!=Stage.Hud || !editOffered) return;
            string text=latestSpokenGoal;
            editOffered=false;
            routeStatus="";
            OpenLauncher();
            Box("Prompt").Text=text;
            Box("Prompt").SelectAll();
            RefreshHudUi();
        }

        static bool DesktopTool(LiveDecisionKind kind)
        {
            return kind==LiveDecisionKind.PerformAction || kind==LiveDecisionKind.LocateClick ||
                kind==LiveDecisionKind.DelegateTask || kind==LiveDecisionKind.SteerTask || kind==LiveDecisionKind.ResumeTask;
        }

        bool ToolClaimed(LiveToolCall call)
        {
            if (!DesktopTool(call.Kind) && !(protectResult &&
                (call.Kind==LiveDecisionKind.AnswerUser || call.Kind==LiveDecisionKind.AskUser))) return false;
            if (!heardFinal && !refused && !live.Muted && DesktopTool(call.Kind) &&
                call.Kind!=LiveDecisionKind.ResumeTask && !String.IsNullOrWhiteSpace(currentTurnTranscript))
                earlyIntent=true;
            if (awaitingInterpretation && heardFinal && !routed && !refused && prefs.Ready() && (!live.Muted || pttTurn) &&
                (call.Kind==LiveDecisionKind.DelegateTask || call.Kind==LiveDecisionKind.SteerTask ||
                 call.Kind==LiveDecisionKind.PerformAction || call.Kind==LiveDecisionKind.LocateClick))
            {
                awaitingInterpretation=false;
                routed=true;
                routeStatus="";
                timeline.Record("live.route","semantic");
                // A tool may resolve conversational ellipsis (e.g. "死亡笔记" -> "在当前页面搜索死亡笔记"),
                // while Policy checks both utterances so it can never expand authority into sensitive actions.
                string spoken = (currentTurnTranscript ?? "").Trim();
                if (stage == Stage.AutoRun && call.Kind != LiveDecisionKind.SteerTask &&
                    !pttTurn && !SkydiveVoice.HasWakeAddress(spoken) && !SkydiveVoice.HasDirectUserAddress(spoken))
                {
                    awaitingInterpretation = false;
                    refused = protectResult = true;
                    var blocked = toolReceipts.BuildFunctionOutput(call.CallId, currentJobId, voiceEpoch, "blocked",
                        "当前正在执行后台任务，未带指令词的杂音不会打断任务。如需调整请说「不对，改成…」或调用 steer_task。", step);
                    if (blocked != null && LiveConnected) live.SendRawEvent(blocked);
                    timeline.Record("live.ignored", "unaddressed_tool_during_task");
                    RefreshHudUi();
                    return true;
                }
                string semanticHint = null;
                bool safeSemanticText = false;
                if (!String.IsNullOrWhiteSpace(call.Text) && !String.Equals(call.Text.Trim(), spoken, StringComparison.OrdinalIgnoreCase))
                {
                    var probe = new Decision { Message = call.Text, Action = new AgentAction { Kind = "click", Label = "目标" } };
                    if (Policy.BlockReason(call.Text, "", probe, false) == null)
                    {
                        safeSemanticText = true;
                        semanticHint = "实时对话上下文解析意图（不扩大操作权限）：" + call.Text;
                    }
                }
                if (call.Scope == "page" || !String.IsNullOrEmpty(call.Site))
                    semanticHint = (semanticHint == null ? "" : semanticHint + "\n") + InPageSearchGuidance;
                if (stage == Stage.AutoRun && call.Kind == LiveDecisionKind.SteerTask)
                    ApplyInFlightSteer(safeSemanticText ? call.Text : (spoken.Length > 0 ? spoken : call.Text), semanticHint);
                else
                    LaunchAutoGoal(spoken.Length > 0 ? spoken : call.Text, false, call.Kind == LiveDecisionKind.SteerTask, semanticHint);
                var ack=toolReceipts.BuildFunctionOutput(call.CallId,currentJobId,voiceEpoch,"accepted","按本轮用户意图交给视觉执行器。",step);
                if (ack!=null && LiveConnected) live.SendRawEvent(ack);
                return true;
            }
            if (heardFinal && !routed && !refused && !protectResult && (!live.Muted || pttTurn) &&
                !String.IsNullOrWhiteSpace(currentTurnTranscript))
            {
                routed=true;
                return false;
            }
            bool duplicate=routed && !refused;
            var receipt=toolReceipts.BuildFunctionOutput(call.CallId,Guid.Empty,voiceEpoch,duplicate?"status":"blocked",
                duplicate ? "本轮已由本机接管。请勿重复执行或提前声称完成。" : "当前没有可执行的本轮用户指令。",0);
            if (receipt!=null && LiveConnected) live.SendRawEvent(receipt);
            timeline.Record("live.tool.skipped",duplicate?"already_routed":"no_action");
            return true;
        }

        void RememberRequest(string request)
        {
            lastDesktopRequest=request;
            desktopAt=DateTime.UtcNow;
            lastDesktopWindow=Desktop.CaptureSnapshot(Desktop.Foreground());
        }

        bool HasContext()
        {
            return !String.IsNullOrEmpty(lastDesktopRequest) && DateTime.UtcNow-desktopAt<TimeSpan.FromMinutes(3) &&
                lastDesktopWindow!=null && lastDesktopWindow.SameTarget(Desktop.CaptureSnapshot(Desktop.Foreground()),CloseTarget.Window);
        }

        bool IsSearchTermFollowUp(string text)
        {
            if (!HasContext() || String.IsNullOrWhiteSpace(text)) return false;
            string clean = text.Trim().TrimEnd('。', '！', '!', '？', '?', '.', '，', ',');
            if (clean.Length < 2 || clean.Length > 16) return false;
            if (SkydiveVoice.IsConversationalFiller(clean) || Utterance.Refusal(text) ||
                Utterance.IsQuestion(text) || Utterance.NeedsClarification(text)) return false;
            if (Regex.IsMatch(clean, @"^(?:你好|谢谢|不用|算了|是的|对的|明白|知道了|讲个|聊聊|为什么|怎么)")) return false;
            // Short follow-ups are legitimate keywords ("第二个", "死亡笔记"),
            // but complaints aimed at the assistant are not search terms.
            if (Regex.IsMatch(clean, @"(?:不是这个|不是那个|错了|搞错|弄错|没叫|没让|谁让|谁叫)") ||
                Regex.IsMatch(clean, @"你.*(?:错|没|别|不|搜|查|找|点|输|打|弄|搞|干|做|听|看|说)")) return false;
            // Must be a pure keyword/noun, never an action/drill-down/aspect sentence like "具体查一下" or "看一下演出时间"!
            if (Regex.IsMatch(clean, @"(?:帮我|给我|请你|麻烦|具体|详细|仔细|深入|进一步|展开|点进|点开|点击|打开|进入|查看|看看|看一下|看下|查一下|查一查|查下|查查|搜一下|搜下|找一下|找下|了解|方面|它的|这个的|那里的|这家的|多少钱|几点|怎么走|怎么去|在哪)"))
                return false;
            return Regex.IsMatch(lastDesktopRequest ?? "", @"(?:搜索|搜一下|搜一搜|站内搜|搜索框|查一下|查找|\bsearch\b)|(?:在|去).{1,12}搜", RegexOptions.IgnoreCase);
        }

        void RouteFinal(string text,bool wasPtt)
        {
            waitForWords=awaitingInterpretation=false;
            turnSerial++;
            heardFinal=true;
            pttTurn=wasPtt;
            bool classified=earlyIntent;
            earlyIntent=false;
            string lead=RecentSeek(false);
            seekLead="";
            routed=refused=editOffered=protectResult=false;
            routeStatus="";
            if (stage==Stage.Settings || live.Muted && !wasPtt)
            {
                refused=true;
                return;
            }
            if (SkydiveVoice.IsStopCommand(text) || SpokenRevision.Finish(text) || SpeechReleaseGate.IsPoliteOrLiveStop(text))
            {
                ClearPendingDetail();
                refused=true;
                pendingDanglingCondition="";
                recentScrollMemory.Clear();
                if (followController.IsActive) followController.RequestStop(FollowEndReason.SpeechStop);
                Desktop.ReleaseHeldMouseByVoice();
                if (stage==Stage.AutoRun) StopAutoTask("");
                lastDesktopRequest="";
                protectResult=true;
                ShowBubble("已停止操作。",false);
                timeline.Record("live.route","stop");
                return;
            }
            if (SpeechConditionGuard.IsPureExclamation(text))
            {
                refused=true;
                timeline.Record("live.ignored","pure_exclamation");
                RefreshHudUi();
                return;
            }
            // v0.6.5 dangling condition 0ms local merge & 5.5s hold.
            if (pendingDanglingCondition.Length > 0)
            {
                bool expired = (DateTime.UtcNow - pendingDanglingUtc).TotalSeconds > 5.5;
                string held = pendingDanglingCondition;
                pendingDanglingCondition = "";
                if (!expired)
                {
                    string merged = SpeechConditionGuard.MergeDanglingConditionIfNeeded(held, text);
                    if (merged != null)
                    {
                        text = currentTurnTranscript = liveUserLine = latestSpokenGoal = merged;
                        timeline.Record("live.route", "dangling_merged");
                    }
                }
            }
            if (SpeechConditionGuard.IsDanglingCondition(text))
            {
                pendingDanglingCondition = text;
                pendingDanglingUtc = DateTime.UtcNow;
                refused = true;
                protectResult = true;
                routeStatus = "等待补充条件后的动作…";
                if (stage == Stage.AutoRun) autoPaused = true;
                timeline.Record("live.route", "dangling_hold");
                RefreshHudUi();
                return;
            }
            if (Utterance.Refusal(text))
            {
                ClearPendingDetail();
                refused=true;
                if (stage==Stage.AutoRun) StopAutoTask("");
                RouteHint("已听到取消或否定指令，没有继续操作。","negative",false);
                return;
            }
            if (IsListenSpeakerCommand(text))
            {
                routed=protectResult=true;
                if (stage==Stage.AutoRun) StopAutoTask("");
                timeline.Record("live.route","listen_speaker");
                ToggleListenSpeaker();
                return;
            }
            if (IsTaskStatusQuery(text))
            {
                routed=protectResult=true;
                timeline.Record("live.route","status");
                ShowBubble(taskState.StatusSummary(0),false);
                return;
            }
            // macOS v0.6.0 LiveSpeechContinuity: screen-inspection / verification
            // questions during a running job go to the realtime visual arbiter
            // instead of being swallowed as chatter or stopping the job.
            if (stage == Stage.AutoRun && LiveSpeechContinuity.IsVisualVerificationQuestion(text))
            {
                refused = protectResult = true;
                voicePrompt = text;
                routeStatus = "已将问题交给实时视觉核验，当前任务继续";
                timeline.Record("live.route", "visual_verify");
                RefreshHudUi();
                return;
            }
            if (TryToggleGuideMode(text))
            {
                routed=protectResult=true;
                return;
            }
            if (prefs.GuideMode)
            {
                if (!prefs.Ready())
                {
                    refused=protectResult=true;
                    RouteHint("引导模式需要先配置视觉模型。","guide_no_model",true);
                    return;
                }
                routed=protectResult=true;
                timeline.Record("live.route","guide");
                LaunchAutoGoal(text,false,false,null,true);
                return;
            }
            if (lead.Length>0)
            {
                var joined=PlaybackCommand.CompleteLead(lead,text);
                if (joined!=null) text=currentTurnTranscript=liveUserLine=latestSpokenGoal=joined;
            }
            if (TryGoalDetail(text))
            {
                routed = protectResult = true;
                return;
            }
            string correlatedGoal, correlationHint;
            if (prefs.Ready() && workingMemory.TryCorrelateFollowUp(text, out correlatedGoal, out correlationHint))
            {
                routed=protectResult=true;
                if (stage==Stage.AutoRun) StopAutoTask("");
                timeline.Record("live.route","topic_followup");
                LaunchAutoGoal(correlatedGoal,false,false,correlationHint);
                return;
            }
            if (prefs.Ready() && AgentIntent.Delegate(text))
            {
                routed=protectResult=true;
                timeline.Record("live.route","agent");
                LaunchAutoGoal(text);
                return;
            }
            string incomplete=PlaybackCommand.SeekLead(text);
            if (incomplete.Length>0)
            {
                if (stage==Stage.AutoRun) StopAutoTask("");
                RememberSeek(incomplete,false);
                refused=true;
                RouteHint("要跳到哪里？可以直接说「第十分钟」，也可以点这里修改。","missing_time",true);
                return;
            }
            var media=PlaybackCommand.Parse(text);
            if (media!=null)
            {
                if (media.Kind==PlaybackCommand.Mode.Absolute)
                    RememberSeek(media.Bilibili ? "B站跳到":"跳到",true);
                StartPlayback(text,media);
                return;
            }
            bool follow=Utterance.Context(text);
            if (IsResumeCommand(text))
            {
                routed=true;
                if (stage==Stage.AutoRun) { ResumeAutoFromPause(); return; }
                var cp=taskState.GetResumeTarget();
                if (cp!=null && prefs.Ready()) { LaunchAutoGoal(cp.Goal,true,false); return; }
                RouteHint("没有能继续的任务。请告诉我下一步要做什么。","nothing_to_resume",true);
                return;
            }
            if (follow && !HasContext() && !Regex.IsMatch(text,@"^(选|点|播放|看|打开)"))
            {
                refused=true;
                if (stage==Stage.AutoRun)
                {
                    protectResult=true;
                    timeline.Record("live.ignored","missing_context_during_task");
                    RefreshHudUi();
                    return;
                }
                RouteHint("请说明要操作哪个对象，例如「点搜索结果里的第二个」。","missing_context",true);
                return;
            }
            int delta;
            IntPtr scrollHwnd = Desktop.Foreground();
            var scrollSnap = Desktop.CaptureSnapshot(scrollHwnd);
            bool directScroll = SkydiveVoice.TryDirectScroll(text, out delta);
            bool repeatScroll = !directScroll && scrollSnap != null &&
                recentScrollMemory.TryResolve(text, scrollHwnd, scrollSnap.Pid, scrollSnap.ProcessName, out delta);
            if (directScroll || repeatScroll)
            {
                if (stage==Stage.AutoRun) StopAutoTask("");
                routed=protectResult=true;
                try
                {
                    Desktop.QuickScroll(delta);
                    if (scrollSnap != null)
                        recentScrollMemory.Remember(delta, scrollHwnd, scrollSnap.Pid, scrollSnap.ProcessName);
                    timeline.Record("live.route", repeatScroll ? "repeat_scroll" : "scroll");
                    ShowBubble(delta<0?"已向下滚动。":"已向上滚动。",false);
                    PushLiveFrameAsync("result",true);
                }
                catch (Exception ex) { RouteHint(ex.Message,"scroll_failed",true); }
                return;
            }
            string localKey;
            if (stage == Stage.Hud && LiveKeyboardPolicy.TryParseLocalShortcut(text, out localKey))
            {
                routed = protectResult = true;
                recentScrollMemory.Clear();
                try
                {
                    // This path is limited to exact voice shortcuts in an idle
                    // HUD. Model-generated Escape remains blocked by Policy.
                    if (speakerEscape || pending != null || directWork != null) throw new FocusChanged();
                    Desktop.ExecuteVoiceShortcut(text, localKey);
                    timeline.Record("live.route", "local_shortcut:" + localKey);
                    ShowBubble("已按下 " + localKey.ToUpperInvariant() + "。", false);
                }
                catch (Exception ex) { RouteHint(ex.Message, "shortcut_failed", true); }
                return;
            }
            string app=OpenRequest(text);
            if (app!=null)
            {
                OpenLocal(text,app);
                return;
            }
            bool observe=Utterance.Observe(text) && (!Utterance.Direct(text) || Utterance.IsQuestion(text));
            bool searchFollowUp = !observe && IsSearchTermFollowUp(text);
            bool request=SkydiveVoice.ShouldAutoExecute(text,false) || QuickButton.Label(text)!=null || follow && HasContext() || searchFollowUp;
            if (!request && !observe)
            {
                if (Utterance.NeedsClarification(text))
                {
                    refused=true;
                    if (stage==Stage.AutoRun)
                    {
                        protectResult=true;
                        timeline.Record("live.ignored","clarify_during_task");
                        RefreshHudUi();
                        return;
                    }
                    RouteHint("还缺少明确目标。可以说「点右上角设置」或「快进到第十分钟」。","clarify",true);
                    return;
                }
                bool pureChat = Utterance.Refusal(text) || Utterance.IsQuestion(text) ||
                    SkydiveVoice.IsConversationalFiller(text) ||
                    Regex.IsMatch(text,@"讲个|聊聊|解释|介绍|推荐|说个|回答|告诉|你好|笑话|你是谁|什么是|为什么|说说|今天.*天气.*怎么样");
                bool hasWake = SkydiveVoice.HasWakeAddress(text);
                if (stage == Stage.AutoRun && !hasWake && !wasPtt)
                {
                    refused = protectResult = true;
                    timeline.Record("live.ignored", "chatter_during_task");
                    RefreshHudUi();
                    return;
                }
                if (prefs.Ready() && !pureChat)
                {
                    if (classified && stage != Stage.AutoRun)
                    {
                        routed=true;
                        string earlyHint = earlyLeadContext;
                        earlyLeadContext = "";
                        timeline.Record("live.route","semantic_early");
                        LaunchAutoGoal(text,false,false,String.IsNullOrEmpty(earlyHint)?null:earlyHint);
                        return;
                    }
                    voicePrompt = (String.IsNullOrEmpty(earlyLeadContext) ? "" : ("（" + earlyLeadContext + "）")) + text;
                    awaitingInterpretation=true;
                    routeStatus = !String.IsNullOrEmpty(earlyLeadContext) ? "前置动作已完成 · 等待后续处理"
                        : (hasWake ? "正在理解指令…" : "对话中 · 等待语义工具判断");
                    earlyLeadContext = "";
                    timeline.Record("live.route","waiting_for_intent");
                    RefreshHudUi();
                    AwaitIntent(turnSerial, hasWake);
                    return;
                }
                refused=true;
                string prefixNote = String.IsNullOrEmpty(earlyLeadContext) ? "" : ("（" + earlyLeadContext + "）");
                voicePrompt = prefixNote + (workingMemory.HasActiveTopic() && text.IndexOf(workingMemory.ActiveTopic, StringComparison.OrdinalIgnoreCase) < 0
                    ? "（当前屏幕上下文主题：" + workingMemory.ActiveTopic + "）" + text
                    : text);
                timeline.Record("live.route","conversation");
                routeStatus = String.IsNullOrEmpty(earlyLeadContext) ? "对话中 · 未执行桌面操作" : "前置动作已完成 · 继续响应后续指令";
                earlyLeadContext = "";
                RefreshHudUi();
                return;
            }
            if (!prefs.Ready())
            {
                if (!observe && QuickButton.IsMedia(text))
                {
                    earlyLeadContext = "";
                    StartLocalMediaButton(text);
                    return;
                }
                refused=observe;
                routeStatus=observe?"请配置视觉模型后再看屏":"等待实时模型处理 · 可在设置中添加视觉模型";
                voicePrompt = (String.IsNullOrEmpty(earlyLeadContext) ? "" : ("（" + earlyLeadContext + "）")) + text;
                earlyLeadContext = "";
                timeline.Record("live.route","live_only");
                RefreshHudUi();
                return;
            }
            routed=true;
            string cleanTerm = text.Trim().TrimEnd('。', '！', '!', '.', '，', ',');
            string effectiveText = searchFollowUp ? "在当前界面搜索框搜索「" + cleanTerm + "」" : text;
            string hint = searchFollowUp
                ? InPageSearchGuidance + "\n用户刚补充了要在当前搜索框输入的关键词「" + cleanTerm + "」，请直接定位画面中的搜索框，清空旧内容并输入「" + cleanTerm + "」按回车搜索。"
                : (follow && HasContext() ? "用户在同一窗口补充上一条请求。上一条仅作指代参考，不得重做：" + lastDesktopRequest
                    : (SkydiveVoice.IsInPageSearchRequest(text) ? InPageSearchGuidance : null));
            if (!String.IsNullOrEmpty(earlyLeadContext))
            {
                hint = String.IsNullOrEmpty(hint) ? earlyLeadContext : (earlyLeadContext + "\n" + hint);
                earlyLeadContext = "";
            }
            if (stage==Stage.AutoRun) StopAutoTask("");
            timeline.Record("live.route",observe?"observe":(follow||searchFollowUp)?"follow_up":"vision");
            LaunchAutoGoal(effectiveText,false,follow || searchFollowUp,hint,observe);
        }

        void StartPlayback(string text,PlaybackCommand cmd,bool fromEarlyClause=false)
        {
            if (stage==Stage.AutoRun) StopAutoTask("");
            if (!fromEarlyClause) { routed=protectResult=heardFinal=true; }
            else { protectResult=true; }
            editOffered=refused=false;
            routeStatus="";
            latestSpokenGoal=text;
            currentJobId=Guid.NewGuid();
            Guid jobId = currentJobId;
            if (fromEarlyClause) earlyClauseJobId = jobId;
            goal=text;
            taskState.Begin(currentJobId,text,text,"播放器");
            completionTracker.Reset();
            autoPaused=false;
            stepLabel=cmd.ToString();
            bubbleText="正在核对播放器和进度…";
            bubbleIsError=false;
            brainPlanLine="";
            ResetRunMetrics();
            Render(Stage.AutoRun);
            var timer=Stopwatch.StartNew();
            Run(async token => {
                if (ArmHardwareTakeover && !keys.Escape(true)) throw new InvalidOperationException("无法注册 Esc 急停。");
                if (Desktop.IsOwnWindow(Desktop.Foreground()))
                {
                    Desktop.RestoreExternalFocus(lastExternalWindow);
                    await Task.Delay(60,token);
                }
                var active=Desktop.Foreground();
                var target=Target.Available().FirstOrDefault(t=>t.Handle==active);
                if (liveTelemetry != null) liveTelemetry.MarkFirstAction(fromEarlyClause ? "early_playback" : "playback");
                var result=await ControlPlayer(target,cmd,token);
                token.ThrowIfCancellationRequested();
                timeline.Record("playback.result",result.Confirmed?"verified":result.Sent?"sent":"unsupported",
                    new Dictionary<string,string>{{"mode",cmd.Kind.ToString()},{"route",result.Route}},timer.ElapsedMilliseconds);
                if (!result.Sent) editOffered=true;
                RememberRequest(text);
                FinishAutoTask(result.Confirmed?RunOutcomeState.Completed:result.Sent?RunOutcomeState.Question:RunOutcomeState.Failed,
                    result.Message,false);
                ContinueAfterEarlyLocal(jobId);
            });
        }

        async Task WaitForInput(CancellationToken token)
        {
            while (!dispatchGate.MayCommit)
                await Task.Delay(16,token);
            token.ThrowIfCancellationRequested();
        }
    }
}
