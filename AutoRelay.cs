using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

// Each job owns exactly one local turn. Never substitute a newer chat, a
// later turn of the same chat, or the last failed task of the profile.
sealed class AutoRelay {
    internal const int Threshold=5;
    internal static bool Low(Quota q)=>q?.shortTerm?.window_minutes==Quota.Slot.FiveHours &&
        q.shortTerm.Left<=Threshold && (q.shortTerm.Reset>DateTimeOffset.UtcNow ||
            (!q.shortTerm.resets_at.HasValue && q.stamp>DateTimeOffset.UtcNow.AddHours(-5)));
    internal static bool Available(Quota q)=>q?.shortTerm?.window_minutes==Quota.Slot.FiveHours &&
        q.shortTerm.Left>Threshold && !q.shortTerm.EstimatedFull &&
        (q.week==null || (q.week.Left>0 && !q.week.EstimatedFull));
    internal static bool Running(Relay.Chat c)=>c?.status=="inProgress" && !c.idle && !string.IsNullOrEmpty(c.turn);
    internal static bool CanArm(Relay.Chat c,Quota q)=>Running(c) ||
        (c?.idle==true && c.NeedsRelay && !string.IsNullOrEmpty(c.turn) && Low(q));
    public sealed class Ticket {
        public string id {get;set;}
        public string turn {get;set;}
        public string fingerprint {get;set;}
        public bool automatic {get;set;}
    }
    readonly Ticket ticket;
    readonly bool alreadyStopped;
    readonly string originalPath,originalDir;
    readonly CancellationTokenSource cancel=new CancellationTokenSource();
    readonly object gate=new object();
    readonly RelayDesktop desktop;
    readonly string marker;
    readonly int profile;
    bool requested,opened;
    Relay.Draft draft;
    string handoff;
    internal string Id=>ticket.id;
    internal string Turn=>ticket.turn;
    internal bool Discovered=>ticket.automatic;
    internal string Label{get;private set;}
    internal int Profile=>profile;
    internal volatile bool done;
    internal const string Watching="已开启，五小时剩余 5% 时自动接力";
    internal volatile string status=Watching;
    internal bool Suspended=>ticket.fingerprint!=null && destination<0;
    internal string Badge=>destination>=0?"正在交接":Suspended?"已挂起":
        requested?"等待停止":"监测中";
    internal volatile int destination=-1;
    internal AutoRelay(Relay.Chat chat,RelayDesktop client,bool automatic=false){
        profile=chat.profile;
        desktop=client;
        marker=Marker(client.folder,profile,chat.id);
        ticket=new Ticket{id=chat.id,turn=chat.turn,automatic=automatic};
        Label=chat.Project;
        originalPath=chat.path;originalDir=chat.dir;
        alreadyStopped=chat.idle;
    }
    AutoRelay(int i,Ticket saved,RelayDesktop client,string file){
        profile=i;ticket=saved;desktop=client;
        marker=file;
        status="已挂起，正在重新核对原任务";
    }
    static string Marker(string folder,int i,string id=null)=>Path.Combine(folder,"pending-"+i.ToString("D2")+
        (id==null?"":"-"+Guid.ParseExact(id,"D").ToString("N"))+".json");
    internal static AutoRelay Restore(int i,RelayDesktop client)=>RestoreAll(i,client).SingleOrDefault();
    internal static IEnumerable<AutoRelay> RestoreAll(int i,RelayDesktop client){
        if(!Directory.Exists(client.folder))yield break;
        // Include the original one-per-profile ticket format on upgrades.
        foreach(string file in Directory.EnumerateFiles(client.folder,"pending-"+i.ToString("D2")+"*.json")){
            if(new FileInfo(file).Length>4096)throw new IOException("接力记录过长。");
            var t=new JavaScriptSerializer().Deserialize<Ticket>(File.ReadAllText(file));
            if(!Guid.TryParseExact(t?.id,"D",out _) || string.IsNullOrWhiteSpace(t.turn) || t.fingerprint?.Length!=44 ||
                (file!=Marker(client.folder,i) && file!=Marker(client.folder,i,t.id)))
                throw new IOException("接力记录无效。");
            yield return new AutoRelay(i,t,client,file);
        }
    }
    // Store only the task identifiers and a checksum. Rebuild the summary
    // from the source on restart, never follow a saved arbitrary file path.
    static string Fingerprint(Relay.Chat c,Relay.Draft d){
        string value=string.Join("\0",c.id,c.turn,c.path,c.dir,c.status,d.size.ToString(),d.modified.ToString(),d.text);
        using(var hash=SHA256.Create())return Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(value)));
    }
    void Suspend(string fingerprint){
        lock(gate){
            cancel.Token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(desktop.folder);
            string temp=marker+"."+Guid.NewGuid().ToString("N")+".tmp";
            try{
                File.WriteAllText(temp,new JavaScriptSerializer().Serialize(new Ticket{
                    id=ticket.id,turn=ticket.turn,fingerprint=fingerprint,automatic=ticket.automatic}));
                File.Move(temp,marker);
                ticket.fingerprint=fingerprint;
            }finally{File.Delete(temp);}
        }
    }
    void Clear(){
        if(ticket.fingerprint!=null){
            File.Delete(marker);
            ticket.fingerprint=null;
        }
    }
    internal void Cancel(bool shutdown=false){
        lock(gate){
            if(!shutdown)Clear();
            cancel.Cancel();
            done=true;
        }
    }
    void Finish(string message){
        lock(gate){
            Clear();
            status=message;
            done=true;
        }
    }
    bool Matches(Relay.Chat c)=>c!=null && c.profile==profile && c.id==ticket.id && c.turn==ticket.turn &&
        (originalPath==null || (originalPath==c.path && originalDir==c.dir));
    internal async Task Step(){
        if(done)return;
        try{
            var token=cancel.Token;
            token.ThrowIfCancellationRequested();
            if(profile>=Profiles.EnabledCount || profile==Profiles.LoginTarget){
                status="已挂起，原账号被隐藏或正在登录";return;
            }
            var c=desktop.Current(profile,ticket.id);
            if(c!=null && string.IsNullOrEmpty(c.turn)){status="等待核实原任务轮次";return;}
            if(!Matches(c)){Finish("原会话或轮次已变化，已取消自动接力");return;}
            Label=c.Project;
            if(c.idle && c.status=="completed"){Finish("原任务已完成，无需接力");return;}
            if(!Directory.Exists(c.dir)){status="等待原项目目录可用";return;}
            if(desktop.Queued(c)){status="原会话有排队消息，等待处理";return;}
            if(ticket.fingerprint==null){
                if(!c.idle && !Running(c)){status="等待确认原任务状态";return;}
                if(!requested && (Discovered || !alreadyStopped) && c.idle && c.status!="failed"){
                    Finish("原任务已手动停止，已取消自动接力");return;
                }
                if(!requested){
                    var q=desktop.Usage(profile);
                    if(q?.shortTerm?.Left==null){status="等待五小时额度记录";return;}
                    if(!Low(q)){
                        if(c.idle)Finish("五小时额度未触发接力，已结束监测");
                        else status=Watching;
                        return;
                    }
                }
                if(Running(c)){
                    if(requested){status="已请求停止，等待原任务结束";return;}
                    // Ensure the transcript contains a usable user request
                    // before interrupting. Extract again after the final write.
                    Directory.CreateDirectory(desktop.folder);
                    if(File.Exists(marker)){status="已有挂起记录，请先核实，未停止原任务";return;}
                    if(draft==null || !draft.Matches(c))draft=Relay.Extract(c,true);
                    if(Discovered && !draft.localDesktop){Finish("已跳过非桌面会话");return;}
                    if(draft.model==null){status="等待确认原对话模型，未停止任务";return;}
                    void Check(){
                        var fresh=desktop.Current(profile,ticket.id);
                        if(!Matches(fresh) || !Running(fresh) || desktop.Queued(fresh) ||
                            !Low(desktop.Usage(profile)))throw new IOException("状态已变化。");
                        token.ThrowIfCancellationRequested();
                    }
                    desktop.Stop(c,Check,()=>{
                        token.ThrowIfCancellationRequested();
                        requested=true;
                    });
                    status=requested?"已请求停止，等待原任务结束":"等待确认停止按钮，若额度耗尽将自动接力";
                    return;
                }
            }
            if(!c.idle || !c.NeedsRelay){Finish("原任务已恢复或状态变化，已取消自动接力");return;}
            if(draft==null || ticket.fingerprint==null){
                var final=Relay.Extract(c,true);
                if(!final.Matches(c)){status="等待原任务保存完毕";return;}
                if(Discovered && c.status=="failed" && !final.terminalRecorded &&
                    c.ended>DateTimeOffset.UtcNow.AddSeconds(-30).ToUnixTimeSeconds()){
                    status="等待原会话写入失败原因";return;
                }
                if(Discovered && (!final.localDesktop || (c.status=="failed" && !final.quotaFailure))){
                    Finish("已跳过非桌面任务或非额度失败");return;
                }
                if(final.model==null){status="已挂起，无法确认原对话模型";return;}
                string fingerprint=Fingerprint(c,final);
                if(ticket.fingerprint==null)Suspend(fingerprint);
                else if(ticket.fingerprint!=fingerprint){Finish("原任务内容已变化，已取消挂起的接力");return;}
                draft=final;
            }
            if(!draft.Matches(c) || Fingerprint(c,draft)!=ticket.fingerprint){
                Finish("原任务内容已变化，已取消挂起的接力");return;
            }
            if(Relay.Sending.CurrentCount==0)status="已挂起，等待其他接力完成";
            await Relay.Sending.WaitAsync(token).ConfigureAwait(false);
            try{await Deliver(c,token).ConfigureAwait(false);}
            finally{
                if(!opened)destination=-1;
                Relay.Sending.Release();
            }
        }catch(RelayModel.Unavailable) when(!opened && !done){
            status="已挂起，正在查找支持 "+draft.model.Display+" 的其他账号";
        }catch(Exception){
            if(done)return;
            if(opened)Finish("请核对"+Profiles.Names[destination]+" 的接收状态，不会重发");
            else status=requested && ticket.fingerprint==null?"等待确认原任务已停止":
                ticket.fingerprint!=null?"已挂起，等待重新核实会话和接手账号":"暂时无法核实原任务，稍后重试";
        }
    }
    async Task Deliver(Relay.Chat c,CancellationToken token){
        var choice=await desktop.Choose(profile,token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if(choice==null){status="已挂起，等待可用 "+draft.model.Display+" 的空闲账号";return;}
        destination=choice.profile;
        string target=Profiles.Names[destination];
        void Check(){
            token.ThrowIfCancellationRequested();
            desktop.Validate(c,draft,choice);
            if(handoff!=null && File.ReadAllText(handoff)!=draft.text)throw new IOException("交接摘要已变化。");
            token.ThrowIfCancellationRequested();
        }
        if(handoff!=null && !File.Exists(handoff))handoff=null;
        Check();
        if(handoff==null)handoff=Relay.Save(draft.text,desktop.folder);
        string prompt=Relay.Prompt(handoff,c.dir);
        status="正在交给"+target+" · "+draft.model.Display;
        bool sent=await desktop.Send(choice,c,draft.model,prompt,Check,()=>{
            Check();
            // Remove the retry ticket immediately before submitting the turn.
            lock(gate){
                token.ThrowIfCancellationRequested();
                Clear();
                opened=true;
            }
        },token).ConfigureAwait(false);
        Finish(sent?target+" 已收到接力任务 · "+draft.model.Display:"请核对"+target+" 的接收状态，不会重发");
    }
}

// All calls on the real desktop are made on worker threads. The test client
// runs the same state machine with temporary transcripts and no UI actions.
class RelayDesktop {
    internal readonly string folder;
    readonly Func<int,bool> reserved;
    // Pause live account checks on a failed candidate. Local idle checks
    // still run every tick, so a newly idle profile can take over immediately.
    readonly DateTime[] retry=new DateTime[Profiles.Count];
    internal RelayDesktop(string folder,Func<int,bool> reserved){this.folder=folder;this.reserved=reserved;}
    internal virtual Relay.Chat Current(int i,string id)=>RunningTasks.Chats(i,id).SingleOrDefault();
    internal virtual bool Queued(Relay.Chat c)=>RunningTasks.Queued(Profiles.Homes[c.profile],c);
    internal virtual Quota Usage(int i)=>Quota.Read(Profiles.Homes[i],true);
    internal virtual Task<RelayAccount> Account(int i,bool usage,CancellationToken token)=>RelayAccount.Read(i,usage,token);
    internal virtual void Stop(Relay.Chat c,Action check,Action requested){
        if(!RelayWorker.TryStop(c,check,requested))RelaySend.TryStop(c,check,requested);
    }
    internal sealed class Choice {
        internal int profile;
        internal Quota quota;
        internal RelayAccount account;
    }
    internal static IEnumerable<int> Rank(int source,Quota[] data,IEnumerable<int> candidates)=>
        candidates.Where(i=>i!=source && (data[i]?.shortTerm?.Left==null || data[i].shortTerm.Left>AutoRelay.Threshold) &&
            data[i]?.week?.Left!=0).OrderByDescending(i=>Relay.Left(data[i])).ThenByDescending(i=>data[i]?.shortTerm?.Left);
    internal virtual async Task<Choice> Choose(int source,CancellationToken token){
        var data=new Quota[Profiles.Count];
        var eligible=new List<int>();
        for(int i=0;i<Profiles.EnabledCount;i++){
            token.ThrowIfCancellationRequested();
            if(i==source || reserved(i) || retry[i]>DateTime.UtcNow || !RunningTasks.CanReceive(i))continue;
            eligible.Add(i);
            data[i]=Quota.Read(Profiles.Homes[i]);
        }
        RelayAccount original=null;
        foreach(int i in Rank(source,data,eligible)){
            token.ThrowIfCancellationRequested();
            if(reserved(i) || i>=Profiles.EnabledCount || i==Profiles.LoginTarget)continue;
            if(original==null){
                if(retry[source]>DateTime.UtcNow)return null;
                try{original=await Account(source,false,token).ConfigureAwait(false);}
                catch{retry[source]=DateTime.UtcNow.AddSeconds(30);throw;}
            }
            try{
                var next=await Account(i,true,token).ConfigureAwait(false);
                if(!original.Different(next) || !AutoRelay.Available(next.quota)){
                    retry[i]=DateTime.UtcNow.AddMinutes(1);continue;
                }
                if(!reserved(i) && RunningTasks.CanReceive(i))
                    return new Choice{profile=i,quota=next.quota,account=next};
            }catch(Exception) when(!token.IsCancellationRequested){retry[i]=DateTime.UtcNow.AddSeconds(30);}
        }
        return null;
    }
    internal virtual void Validate(Relay.Chat c,Relay.Draft draft,Choice choice){
        if(reserved(choice.profile) || c.profile>=Profiles.EnabledCount || c.profile==Profiles.LoginTarget ||
            choice.quota.stamp<DateTimeOffset.UtcNow.AddMinutes(-1))throw new IOException("账号状态已变化。");
        Relay.Validate(c,draft,choice.profile,choice.quota);
    }
    internal virtual async Task<bool> Send(Choice choice,Relay.Chat source,RelayModel model,string prompt,Action check,Action commit,CancellationToken token){
        int i=choice.profile;
        try{
            bool sent=await RelayWorker.Start(choice,source,model,prompt,check,commit,token).ConfigureAwait(false);
            retry[i]=DateTime.MinValue;
            return sent;
        }catch{
            retry[i]=DateTime.UtcNow.AddSeconds(30);
            throw;
        }
    }
}
