using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

static partial class RunningTasks {
    internal static List<Relay.Chat> Chats(int profile,string thread=null){
        string home=Profiles.Homes[profile];
        var list=new List<Relay.Chat>();
        Read(Path.Combine(home,"state_5.sqlite"),@"SELECT id,rollout_path,cwd,title,updated_at FROM threads
            WHERE archived=0 AND (thread_source='user' OR thread_source IS NULL) AND agent_role IS NULL"+
            (thread==null?"":" AND id=?1")+" ORDER BY updated_at DESC",row=>{
            if(thread!=null && sqlite3_bind_text(row,1,Utf(thread),-1,new IntPtr(-1))!=0)
                throw new IOException("无法核实原会话。");
            while(Row(row)){
                var path=Relay.Local(Field(row,1));
                var dir=Relay.Local(Field(row,2));
                var id=Field(row,0);
                if(path==null || dir==null || !Guid.TryParse(id,out _) ||
                    !path.StartsWith(Path.Combine(home,"sessions") + "\\",StringComparison.OrdinalIgnoreCase) ||
                    !Path.GetFileName(path).StartsWith("rollout-",StringComparison.OrdinalIgnoreCase) ||
                    !path.EndsWith(".jsonl",StringComparison.OrdinalIgnoreCase))continue;
                list.Add(new Relay.Chat{profile=profile,id=id,path=path,dir=dir,
                    title=Relay.ShortTitle(Field(row,3),dir),updated=sqlite3_column_int64(row,4)});
            }
        });
        if(list.Count==0)return list;
        Read(Path.Combine(home,"thread_history_1.sqlite"),Turns,row=>{
            foreach(var c in list){
                string stream=StreamId(c.id,c.path);
                foreach(var id in new[]{stream,c.id}.Distinct()){
                    if(sqlite3_reset(row)!=0 || sqlite3_bind_text(row,1,Utf(id),-1,new IntPtr(-1))!=0)
                        throw new IOException("无法查询会话状态");
                    if(!Row(row))continue;
                    c.turn=Field(row,0);
                    c.status=Field(row,1);
                    c.started=sqlite3_column_int64(row,2);
                    c.ended=sqlite3_column_int64(row,3);
                    c.idle=sqlite3_column_type(row,3)!=5 && Terminal(c.status);
                    break;
                }
            }
        });
        return list;
    }
}

static class Relay {
    internal sealed class Chat {
        internal int profile;
        internal string id,path,dir,title,status,turn;
        internal long updated,started,ended;
        internal bool idle;
        public string Project=>Path.GetFileName((dir??"").TrimEnd('\\'));
        public string Name=>string.IsNullOrWhiteSpace(title)?Project:title;
        public string Time=>DateTimeOffset.FromUnixTimeSeconds(updated).ToLocalTime().ToString("MM/dd  HH:mm");
        public string Badge=>State;
        public bool NeedsRelay=>status=="failed" || status=="interrupted" || status=="cancelled";
        public bool Busy=>!idle;
        internal string State=>!idle?(status=="inProgress"?"执行中":status=="queued"?"排队中":"状态未确认"):
            status=="failed"?"失败":status=="completed"?"已结束":"已中断";
        public override string ToString()=>Name;
    }
    internal static List<Chat> Prioritize(IEnumerable<Chat> items)=>items.OrderByDescending(c=>c.NeedsRelay)
        .ThenByDescending(c=>c.updated).ToList();
    internal static string ShortTitle(string raw,string dir){
        var s=raw??"";
        int request=s.IndexOf("## My request:",StringComparison.OrdinalIgnoreCase);
        if(request>=0)s=s.Substring(request+"## My request:".Length);
        else if(s.TrimStart().StartsWith("# Files mentioned by the user",StringComparison.OrdinalIgnoreCase)){
            var file=Regex.Match(s,@"##\s*([^:\r\n]+):");
            if(file.Success)s=file.Groups[1].Value;
        }
        s=Regex.Replace(s,@"\[([^\]\r\n]+)\]\((?:codex:|https?:|file:)[^)]*\)","$1",RegexOptions.IgnoreCase);
        s=Regex.Replace(s,@"(?:codex|https?)://\S+","",RegexOptions.IgnoreCase);
        s=Regex.Replace(s,@"^\s*继续这个任务\s*「.+?」「.+?」[。.]?", "继续 "+Path.GetFileName(dir.TrimEnd('\\')));
        return TrimText(s,120);
    }
    internal static string Local(string path){
        if(string.IsNullOrEmpty(path))return null;
        if(path.StartsWith(@"\\?\",StringComparison.Ordinal))path=path.Substring(4);
        if(!Regex.IsMatch(path,@"^[A-Za-z]:[\\/]") || path.IndexOf(':',2)>=0)return null;
        try{return Path.GetFullPath(path);}catch(ArgumentException){return null;}catch(IOException){return null;}
    }
    internal static string TrimText(string text,int limit){
        if(string.IsNullOrEmpty(text))return "";
        text=Regex.Replace(text,@"\s+"," ").Trim();
        return text.Length<=limit?text:text.Substring(0,limit-1)+"…";
    }
    static string Clean(string text){
        text=Regex.Replace(text,@"(?is)-----BEGIN [^-]*PRIVATE KEY-----.*?(?:-----END [^-]*PRIVATE KEY-----|\z)","[私钥已遮盖]");
        text=Regex.Replace(text,@"(?i)\b(sk-[a-z0-9_-]{12,}|gh[pousr]_[a-z0-9_]{15,}|github_pat_[a-z0-9_]{15,}|eyJ[\w-]+\.[\w-]+\.[\w-]+)\b","[已遮盖]");
        text=Regex.Replace(text,@"(?i)(https?://)[^/\s@]+:[^/\s@]+@","$1[已遮盖]@");
        return Regex.Replace(text,@"(?im)(?:bearer\s+|(?:password|passwd|api[_-]?key|secret|token|cookie|authorization|密码|密钥)[""']?\s*[:=：]\s*).*$","[敏感字段已遮盖]");
    }
    internal sealed class Draft {
        internal string text,turn,path;
        internal long size,modified;
        internal RelayModel model;
        internal bool quotaFailure,terminalRecorded,localDesktop;
        internal bool Matches(Chat c){
            var f=new FileInfo(c.path);
            return path==c.path && turn==c.turn && f.Exists && size==f.Length && modified==f.LastWriteTimeUtc.Ticks;
        }
    }
    // Only visible messages and structured activity metadata are eligible. Never
    // forward tool payloads, internal instructions, raw reasoning or attachments.
    sealed class Events {
        readonly JavaScriptSerializer json=new JavaScriptSerializer{MaxJsonLength=1024*1024};
        readonly Queue<string> recent=new Queue<string>();
        readonly Queue<string> requests=new Queue<string>();
        readonly Queue<string> progress=new Queue<string>(),checks=new Queue<string>();
        readonly HashSet<string> files=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly string turn;
        string initial,last,provider,origin;
        internal RelayModel model;
        internal bool quotaFailure,terminalRecorded;
        internal bool LocalDesktop=>origin=="Codex Desktop" || origin=="gptwheel";
        internal Events(string turn){this.turn=turn;}
        int skipped,attachments;
        static string Get(Dictionary<string,object> obj,string key)=>obj.TryGetValue(key,out var v)?v as string:null;
        static Dictionary<string,object> Child(Dictionary<string,object> obj,string key)=>
            obj.TryGetValue(key,out var v)?v as Dictionary<string,object>:null;
        static void Keep(Queue<string> list,string line,int count){
            list.Enqueue(line);
            if(list.Count>count)list.Dequeue();
        }
        void Add(string line)=>Keep(recent,line,24);
        void Message(bool user,string value){
            if(string.IsNullOrWhiteSpace(value))return;
            value=Clean(value.Trim());
            if(user){
                if(initial==null)initial=TrimText(value,1800);
                if(last!=null){
                    requests.Enqueue(TrimText(last,750));
                    if(requests.Count>8)requests.Dequeue();
                }
                last=value.Length>4500?value.Substring(0,3000)+"\n…（略）…\n"+value.Substring(value.Length-1400):value;
                Add("用户 · "+TrimText(value,350));
            }else{
                Keep(progress,TrimText(value,850),4);
                Add("助手 · "+progress.Last());
            }
        }
        internal void Line(string line){
            bool context=line.Contains("\"turn_context\"") || line.Contains("\"session_meta\"");
            if(!context && (!line.Contains("\"event_msg\"") ||
                !(line.Contains("\"UserMessage\"") || line.Contains("\"AgentMessage\"") ||
                  line.Contains("\"FileChange\"") || line.Contains("\"CommandExecution\"") ||
                  line.Contains("\"user_message\"") || line.Contains("\"agent_message\"") ||
                  line.Contains("\"task_complete\"") || line.Contains("\"error\"") || line.Contains("\"turn_aborted\""))))return;
            Dictionary<string,object> root;
            try{root=json.Deserialize<Dictionary<string,object>>(line);}
            catch(Exception e) when(e is ArgumentException || e is InvalidOperationException){skipped++;return;}
            if(root==null)return;
            var p=Child(root,"payload");
            if(p==null)return;
            string record=Get(root,"type");
            if(record=="session_meta"){
                provider=Get(p,"model_provider");
                origin=Get(p,"originator");
                return;
            }
            if(record=="turn_context"){
                // The sidebar default and earlier turns can both be different.
                // A later context for this same turn supersedes the first one.
                if(!string.IsNullOrEmpty(turn) && Get(p,"turn_id")==turn){
                    var sandbox=Child(p,"sandbox_policy");
                    model=RelayModel.Parse(provider,Get(p,"model"),Get(p,"effort"),
                        sandbox==null?null:Get(sandbox,"type"));
                }
                return;
            }
            if(record!="event_msg")return;
            string type=Get(p,"type");
            if(type=="task_complete" && Get(p,"turn_id")==turn){
                terminalRecorded=true;
                var failure=Child(p,"error");
                quotaFailure=failure!=null && Get(failure,"codex_error_info")=="usage_limit_exceeded";
                return;
            }
            if(type=="user_message" || type=="agent_message"){Message(type=="user_message",Get(p,"message"));return;}
            if(type=="error" || type=="turn_aborted"){Add("执行 · "+(type=="error"?"原任务报错，请核实中断位置":"原任务已中断"));return;}
            if(type!="item_completed")return;
            var item=Child(p,"item");
            if(item==null)return;
            type=Get(item,"type");
            if(type=="UserMessage" || type=="AgentMessage"){
                if(!item.TryGetValue("content",out var content) || !(content is System.Collections.IEnumerable parts))return;
                var body=new StringBuilder();
                foreach(var part in parts){
                    if(!(part is Dictionary<string,object> block))continue;
                    var kind=Get(block,"type");
                    if(kind=="text" || kind=="Text")body.AppendLine(Get(block,"text"));
                    else if(type=="UserMessage")attachments++;
                }
                Message(type=="UserMessage",body.ToString());
            }else if(type=="FileChange"){
                var changes=Child(item,"changes");
                if(changes!=null)foreach(var name in changes.Keys.Take(40))if(files.Count<60)files.Add(TrimText(name,240));
            }else if(type=="CommandExecution" && item.TryGetValue("exit_code",out var code) && code is int exit){
                var command=Get(item,"command");
                if(command==null && item.TryGetValue("command",out var args) && args is System.Collections.IEnumerable parts)
                    command=string.Join(" ",parts.OfType<string>());
                var test=Regex.Match(command??"",@"(?i)\b(build\.ps1|npm test|pytest|cargo test|dotnet test|go test|pnpm test|yarn test|tsc|mvn test)\b");
                if(exit!=0 || test.Success){
                    string result=(test.Success?test.Value:"命令")+" 退出码 "+exit;
                    Keep(checks,result,6);
                    Add("执行 · "+result);
                }
            }
        }
        // An image or a tool result can be tens of megabytes on one line.
        // Keep a bounded buffer and skip oversized records without decoding them.
        internal void Read(Stream input){
            byte[] chunk=new byte[65536],line=new byte[json.MaxJsonLength];
            int count=0,read;
            bool discard=false;
            while((read=input.Read(chunk,0,chunk.Length))>0){
                for(int start=0;start<read;){
                    int end=Array.IndexOf(chunk,(byte)10,start,read-start);
                    int added=(end<0?read:end)-start;
                    if(!discard && count+added>line.Length){discard=true;skipped++;}
                    if(!discard){Buffer.BlockCopy(chunk,start,line,count,added);count+=added;}
                    if(end<0)break;
                    if(!discard && count>0)Line(Encoding.UTF8.GetString(line,0,count));
                    start=end+1;count=0;discard=false;
                }
            }
            if(count>0 && !discard)Line(Encoding.UTF8.GetString(line,0,count));
        }
        internal string Render(Chat chat,bool summary){
            if(last==null)throw new IOException("没有读到可交接的用户消息。请确认会话已保存到本机。");
            var b=new StringBuilder();
            b.AppendLine("# 任务接力").AppendLine("原项目  "+chat.dir).AppendLine("原会话状态  "+chat.State);
            if(summary)b.AppendLine("\n## 接续说明").AppendLine("五小时额度不足，原任务暂停。请核对项目中已保存的改动和验证结果，从尚未完成的步骤继续。不要覆盖其他改动或重复已完成的操作。");
            b.AppendLine("\n## 最近一次用户要求").AppendLine(last);
            if(requests.Count>0){
                b.AppendLine("\n## 最初目标与后续调整").AppendLine(initial);
                foreach(var msg in requests)if(msg!=initial)b.AppendLine("• "+msg);
            }
            if(summary && progress.Count>0)b.AppendLine("\n## 最近进展（助手记录）").AppendLine(string.Join("\n",progress.Distinct()));
            if(files.Count>0)b.AppendLine("\n## 涉及的文件（以磁盘现状为准）").AppendLine(string.Join("\n",files));
            if(!summary)b.AppendLine("\n## 最近的对话与执行记录（按时间顺序）").AppendLine(string.Join("\n",recent));
            else if(checks.Count>0)b.AppendLine("\n## 验证与异常（最近记录）").AppendLine(string.Join("\n",checks));
            if(attachments>0)b.AppendLine("\n原会话有附件或非文本内容，未复制。若完成任务需要，请用户重新提供。");
            if(skipped>0)b.AppendLine("有部分过长或未完整写入的记录未读取。");
            return Clean(b.ToString());
        }
    }
    internal static Draft Extract(Chat chat,bool summary=false){
        var f=new FileInfo(chat.path);
        var draft=new Draft{path=chat.path,size=f.Length,modified=f.LastWriteTimeUtc.Ticks,turn=chat.turn};
        var events=new Events(chat.turn);
        using(var stream=new FileStream(chat.path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
            events.Read(stream);
        draft.text=events.Render(chat,summary);
        draft.model=events.model;
        draft.localDesktop=events.LocalDesktop;
        draft.quotaFailure=events.quotaFailure;
        draft.terminalRecorded=events.terminalRecorded;
        return draft;
    }

    static readonly Draft[] snapshots=new Draft[Profiles.Count];
    internal static Draft Preview(Chat c){
        var draft=snapshots[c.profile];
        return draft!=null && draft.Matches(c)?draft:Extract(c);
    }
    internal static double? Left(Quota q){
        double? a=q?.shortTerm?.Left,b=q?.week?.Left;
        return a.HasValue && b.HasValue?Math.Min(a.Value,b.Value):a??b;
    }
    internal static void Prepare(int i,double? left){
        if(!(left<=10)){snapshots[i]=null;return;}
        var c=RunningTasks.Chats(i).FirstOrDefault();
        if(c==null || c.updated<DateTimeOffset.UtcNow.AddHours(-6).ToUnixTimeSeconds()){snapshots[i]=null;return;}
        var old=snapshots[i];
        if(old!=null && old.Matches(c))return;
        if(left>5 && old?.turn==c.turn && old?.path==c.path)return;
        snapshots[i]=Extract(c);
    }
    internal static void CheckSource(Chat c,Draft draft,IEnumerable<Chat> current){
        var fresh=current.FirstOrDefault(t=>t.id==c.id && t.profile==c.profile);
        if(fresh==null || !fresh.idle || fresh.status!=c.status || fresh.dir!=c.dir || !draft.Matches(fresh))
            throw new IOException("原会话仍在运行或内容有变化，请刷新后再接力。");
        if(!Directory.Exists(c.dir))throw new IOException("原工作目录已不存在，无法接力。");
    }
    internal static bool SameDirectory(string a,string b)=>string.Equals(a.TrimEnd('\\'),b.TrimEnd('\\'),StringComparison.OrdinalIgnoreCase);
    internal static void Validate(Chat c,Draft draft,int target,Quota verified=null,IEnumerable<int> running=null){
        if(target<0 || target>=Profiles.EnabledCount || target==c.profile)throw new IOException("请选择其他接手账号。");
        var quota=Quota.Read(Profiles.Homes[target],true);
        if(verified==null ? !(Left(quota)>0) : !AutoRelay.Available(verified) ||
            (quota!=null && quota.stamp>=verified.stamp && !AutoRelay.Available(quota)))
            throw new IOException("接手账号没有可确认的可用额度，请刷新。");
        foreach(int i in (running??Profiles.Processes().Values.Concat(RelayWorker.ProfilesInUse())).Concat(new[]{c.profile}).Distinct().Where(i=>i!=target)){
            if(RunningTasks.Chats(i).Any(t=>SameDirectory(t.dir,c.dir) && (!t.idle || RunningTasks.Queued(Profiles.Homes[i],t))))
                throw new IOException(Profiles.Names[i]+" 在同一目录有任务运行、排队或状态不明，请先核实。");
        }
        CheckSource(c,draft,RunningTasks.Chats(c.profile,c.id));
        if(RunningTasks.Queued(Profiles.Homes[c.profile],c))throw new IOException("原会话有排队消息。");
        if(!RunningTasks.CanReceive(target))throw new IOException("接手账号正在运行、排队或状态不明，请稍后再试。");
    }
    internal static readonly string Folder=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"GPTWheel","Relay");
    internal static void Cleanup(){
        if(!Directory.Exists(Folder))return;
        foreach(string path in Directory.EnumerateFiles(Folder,"relay-*.md")){
            if(Guid.TryParseExact(Path.GetFileNameWithoutExtension(path).Substring(6),"N",out _) &&
                File.GetLastWriteTimeUtc(path)<DateTime.UtcNow.AddDays(-7))File.Delete(path);
        }
    }
    internal static string Save(string text,string folder=null){
        folder=folder??Folder;
        Directory.CreateDirectory(folder);
        string path=Path.Combine(folder,"relay-"+Guid.NewGuid().ToString("N")+".md");
        using(var f=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        using(var w=new StreamWriter(f,new UTF8Encoding(true)))w.Write(text);
        return path;
    }
    internal static string Prompt(string path,string dir)=>"继续这个任务 「"+dir+"」「"+path+"」。";
    internal static string Link(string dir,string prompt)=>"codex://new?path="+Uri.EscapeDataString(dir)+"&prompt="+Uri.EscapeDataString(prompt);
    internal static readonly System.Threading.SemaphoreSlim Sending=new System.Threading.SemaphoreSlim(1,1);
    // Route to the selected Electron instance, never the system-wide URL handler.
    internal static Task OpenDraft(int target,string dir,string prompt,Action beforeOpen)=>
        Route(target,Link(dir,prompt),true,beforeOpen,-1);
    internal static Task View(int target,string thread,int source){
        string id=Guid.ParseExact(thread,"D").ToString("D");
        // View the already submitted thread. A deep link never sends this turn.
        return Route(target,"codex://threads/"+id,false,()=>{},source);
    }
    static async Task Route(int target,string url,bool draft,Action beforeOpen,int source){
        if(target<0 || target>=Profiles.EnabledCount || target==Profiles.LoginTarget)throw new IOException("窗口已变化。");
        var map=await Profiles.ProcessesAsync(target,true).ConfigureAwait(false);
        if(!map.ContainsValue(target)){
            if(draft && !RunningTasks.CanReceive(target))throw new IOException("接手账号已不空闲。");
            Profiles.Launch(target);
            for(int attempt=0;attempt<24;attempt++){
                await Task.Delay(500).ConfigureAwait(false);
                map=await Profiles.ProcessesAsync(target,true).ConfigureAwait(false);
                if(Profiles.Windows(map)[target]!=IntPtr.Zero)break;
            }
        }
        int windows=0;
        var hwnd=Profiles.Windows(map,(w,i)=>{if(i==target)windows++;})[target];
        Native.GetWindowThreadProcessId(hwnd,out int pid);
        if(hwnd==IntPtr.Zero || windows!=1 || !map.Live(pid) || map[pid]!=target || map.Values.Count(i=>i==target)!=1)
            throw new IOException("无法确认接手窗口，请使用下方的手动接力。");
        string exe,cmd;
        using(var p=new ManagementObject("Win32_Process.Handle='"+pid+"'")){
            exe=(string)p["ExecutablePath"];cmd=(string)p["CommandLine"];
        }
        if(Profiles.Identify(cmd,exe)!=target || !File.Exists(exe) || !map.Live(pid))throw new IOException("接手窗口已变化，请重试。");
        var info=new ProcessStartInfo(exe){UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(exe)};
        info.EnvironmentVariables["CODEX_HOME"]=Profiles.Homes[target];
        if(target!=0){
            var match=Regex.Match(cmd,"--user-data-dir=(?:\"([^\"]+)\"|(\\S+))",RegexOptions.IgnoreCase);
            string data=match.Groups[1].Success?match.Groups[1].Value:match.Groups[2].Value;
            if(!Directory.Exists(data) || data.Contains("\""))throw new IOException("找不到接手账号的数据目录。");
            info.EnvironmentVariables["CODEX_ELECTRON_USER_DATA_PATH"]=data;
            info.Arguments="--user-data-dir=\""+data+"\" ";
        }
        info.Arguments+="\""+url+"\"";
        void CheckWindow(){
            if(!map.Live(pid) || !WindowHealth.SameWindow(hwnd,pid) || !WindowHealth.IsWindowEnabled(hwnd))
                throw new IOException("接手窗口已变化或有弹窗。");
        }
        CheckWindow();
        beforeOpen();
        CheckWindow();
        // A monitored turn can finish while the user is in another app.
        // Do not force that app to lose focus. The client may still activate
        // its own window when handling the link.
        bool activate=source<0 || Profiles.DisplayedIndex(Native.GetForegroundWindow(),map)==source;
        if(Native.IsIconic(hwnd))Native.ShowWindowAsync(hwnd,activate?9:4);
        if(activate)Native.SetForegroundWindow(hwnd);
        using(var launched=Process.Start(info)){}
    }
}
