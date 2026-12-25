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
    internal static bool Available(Quota q)=>q?.shortTerm?.window_minutes==Quota.Slot.FiveHours &&
        q.shortTerm.Left>0 && !q.shortTerm.EstimatedFull &&
        (q.week==null || (q.week.Left>0 && !q.week.EstimatedFull));
    internal static bool Running(Relay.Chat c)=>c?.status=="inProgress" && !c.idle && !string.IsNullOrEmpty(c.turn);
    public sealed class Ticket {
        public string id {get;set;}
        public string turn {get;set;}
        public string fingerprint {get;set;}
        public bool automatic {get;set;}
        public bool confirm {get;set;}
        public bool approved {get;set;}
        public Guid file {get;set;}
    }
    readonly Ticket ticket;
    readonly string originalPath,originalDir;
    readonly CancellationTokenSource cancel=new CancellationTokenSource();
    readonly object gate=new object();
    readonly RelayDesktop desktop;
    readonly string marker;
    readonly int profile;
    bool opened;
    Relay.Draft draft;
    string handoff;
    internal string Id=>ticket.id;
    internal string Turn=>ticket.turn;
    internal bool Discovered=>ticket.automatic;
    internal string Label{get;private set;}
    internal int Profile=>profile;
    internal volatile bool done;
    internal volatile string status="正在核实耗尽事件和原模型";
    internal bool Suspended=>ticket.fingerprint!=null && destination<0;
    internal bool Confirm=>ticket.confirm;
    internal bool Approved=>ticket.approved;
    volatile int waiting;
    internal bool WaitingFor(int i)=>(waiting & (1<<i))!=0 && !done && !Confirm;
    internal DateTimeOffset? WakeAt{get;private set;}
    internal string Badge=>destination>=0?"正在交接":Confirm?"待确认":Suspended?"已挂起":"核实中";
    internal string Markdown=>handoff;
    internal volatile int destination=-1;
    internal AutoRelay(Relay.Chat chat,RelayDesktop client,bool automatic=true,bool confirm=false){
        profile=chat.profile;
        desktop=client;
        marker=Marker(client.folder,profile,chat.id);
        ticket=new Ticket{id=chat.id,turn=chat.turn,automatic=automatic,confirm=confirm};
        Label=chat.Project;
        originalPath=chat.path;originalDir=chat.dir;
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
    // Store only IDs, confirmation state and a checksum. Rebuild the summary
    // from the source on restart, never follow a saved arbitrary file path.
    static string Fingerprint(Relay.Chat c,Relay.Draft d){
        string value=string.Join("\0",c.id,c.turn,c.path,c.dir,c.status,d.size.ToString(),d.modified.ToString(),d.text);
        using(var hash=SHA256.Create())return Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(value)));
    }
    void Persist(string fingerprint,bool confirm){
        lock(gate){
            cancel.Token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(desktop.folder);
            string temp=marker+"."+Guid.NewGuid().ToString("N")+".tmp";
            try{
                File.WriteAllText(temp,new JavaScriptSerializer().Serialize(new Ticket{
                    id=ticket.id,turn=ticket.turn,fingerprint=fingerprint,automatic=ticket.automatic,
                    confirm=confirm,approved=!confirm && (ticket.confirm || ticket.approved),file=ticket.file}));
                if(ticket.fingerprint==null)File.Move(temp,marker);
                else File.Replace(temp,marker,null);
                ticket.fingerprint=fingerprint;
                ticket.approved=!confirm && (ticket.confirm || ticket.approved);
                ticket.confirm=confirm;
            }finally{File.Delete(temp);}
        }
    }
    internal void RequireConfirmation()=>Persist(ticket.fingerprint,true);
    internal void Approve(){
        if(Confirm && Suspended && !done)Persist(ticket.fingerprint,false);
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
        WakeAt=null;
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
            if(!c.idle || !c.NeedsRelay || (Discovered && c.status!="failed")){
                Finish("原任务未因额度耗尽结束，已取消接力");return;
            }
            if(draft==null){
                var final=Relay.Extract(c,true);
                if(!final.Matches(c)){status="等待原任务保存完毕";return;}
                if(Discovered && (!final.localDesktop || !final.quotaFailure)){
                    Finish("已跳过非桌面任务或非额度失败");return;
                }
                string fingerprint=Fingerprint(c,final);
                if(ticket.fingerprint!=null && ticket.fingerprint!=fingerprint){
                    Finish("原任务内容已变化，已取消挂起的接力");return;
                }
                if(ticket.file==Guid.Empty)ticket.file=Guid.NewGuid();
                if(ticket.fingerprint==null)Persist(fingerprint,Confirm);
                draft=final;
            }
            if(!draft.Matches(c) || Fingerprint(c,draft)!=ticket.fingerprint){
                Finish("原任务内容已变化，已取消挂起的接力");return;
            }
            handoff=Path.Combine(desktop.folder,"relay-"+ticket.file.ToString("N")+".md");
            if(!File.Exists(handoff))Relay.Save(draft.text,desktop.folder,ticket.file);
            if(File.ReadAllText(handoff)!=draft.text){Finish("交接文件已被修改，已取消自动发送");return;}
            if(draft.model==null){status="已挂起，无法确认原对话模型，可复制 MD";return;}
            if(Confirm){status="额度已耗尽 · "+draft.model.Display+" · 点击通知确认接力或复制 MD";return;}
            if(Relay.Sending.CurrentCount==0)status="已挂起，等待其他接力完成";
            await Relay.Sending.WaitAsync(token).ConfigureAwait(false);
            try{await Deliver(c,token).ConfigureAwait(false);}
            finally{
                if(!opened)destination=-1;
                Relay.Sending.Release();
            }
        }catch(Exception){
            if(done)return;
            if(opened)Finish("请核对"+Profiles.Names[destination]+" 的接收状态，不会重发");
            else status="已挂起，等待重新核实会话和接手账号";
        }
    }
    async Task Deliver(Relay.Chat c,CancellationToken token){
        var choices=await desktop.Choose(profile,token).ConfigureAwait(false);
        WakeAt=choices.reset;
        waiting=choices.busy;
        foreach(var choice in choices.ranked){
            token.ThrowIfCancellationRequested();
            try{
                await Submit(c,choice,token).ConfigureAwait(false);
                return;
            }catch(RelayModel.Unavailable) when(!opened && !done){
                // The service hasn't accepted a turn. Try the next ranked account.
            }catch(IOException) when(!opened && !done){
                if(!draft.Matches(c))throw;
            }finally{if(!opened)destination=-1;}
        }
        status="已挂起，等待支持 "+draft.model.Display+" 的空闲账号";
    }
    async Task Submit(Relay.Chat c,RelayDesktop.Choice choice,CancellationToken token){
        destination=choice.profile;
        string target=Profiles.Names[destination];
        void Check(){
            token.ThrowIfCancellationRequested();
            desktop.Validate(c,draft,choice);
            if(File.ReadAllText(handoff)!=draft.text)throw new IOException("交接摘要已变化。");
            token.ThrowIfCancellationRequested();
        }
        Check();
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
    internal RelayDesktop(string folder,Func<int,bool> reserved){this.folder=folder;this.reserved=reserved;}
    internal virtual Relay.Chat Current(int i,string id)=>RunningTasks.Chats(i,id).SingleOrDefault();
    internal virtual bool Queued(Relay.Chat c)=>RunningTasks.Queued(Profiles.Homes[c.profile],c);
    internal virtual Task<RelayAccount> Account(int i,bool usage,CancellationToken token)=>RelayAccount.Read(i,usage,token);
    internal sealed class Choice {
        internal int profile;
        internal Quota quota;
        internal RelayAccount account;
    }
    internal sealed class Candidates {
        internal Choice[] ranked=new Choice[0];
        internal DateTimeOffset? reset;
        internal int busy;
    }
    internal static IEnumerable<int> Rank(int source,Quota[] data,IEnumerable<int> candidates)=>
        candidates.Where(i=>i!=source && AutoRelay.Available(data[i]))
            .OrderByDescending(i=>data[i].shortTerm.Left).ThenByDescending(i=>data[i].week?.Left).ThenBy(i=>i);
    internal virtual async Task<Candidates> Choose(int source,CancellationToken token){
        bool Idle(int i)=>i!=source && !reserved(i) && RunningTasks.CanReceive(i);
        var result=new Candidates();
        var eligible=Enumerable.Range(0,Profiles.EnabledCount).Where(i=>{
            if(i==source)return false;
            if(Idle(i))return true;
            result.busy|=1<<i;
            return false;
        }).ToArray();
        if(eligible.Length==0)return result;
        var original=await Account(source,false,token).ConfigureAwait(false);
        var accounts=new RelayAccount[Profiles.Count];
        var data=new Quota[Profiles.Count];
        // Bound the number of simultaneous stdio clients, but compare every
        // verified idle account before starting a turn. Disk estimates don't rank.
        using(var slots=new SemaphoreSlim(3)){
            async Task Probe(int i){
                await slots.WaitAsync(token).ConfigureAwait(false);
                try{
                    if(!Idle(i))return;
                    var next=await Account(i,true,token).ConfigureAwait(false);
                    if(original.Different(next)){
                        accounts[i]=next;
                        data[i]=next.quota;
                    }
                }catch(Exception) when(!token.IsCancellationRequested){}
                finally{slots.Release();}
            }
            await Task.WhenAll(eligible.Select(Probe)).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        return new Candidates{
            busy=result.busy,
            reset=accounts.Select(a=>a?.reset).Min(),
            ranked=Rank(source,data,eligible).Where(Idle)
                .Select(i=>new Choice{profile=i,quota=data[i],account=accounts[i]}).ToArray()
        };
    }
    internal virtual void Validate(Relay.Chat c,Relay.Draft draft,Choice choice){
        if(reserved(choice.profile) || c.profile>=Profiles.EnabledCount || c.profile==Profiles.LoginTarget ||
            choice.quota.stamp<DateTimeOffset.UtcNow.AddMinutes(-1))throw new IOException("账号状态已变化。");
        Relay.Validate(c,draft,choice.profile,choice.quota);
    }
    internal virtual Task<bool> Send(Choice choice,Relay.Chat source,RelayModel model,string prompt,Action check,Action commit,CancellationToken token)=>
        RelayWorker.Start(choice,source,model,prompt,check,commit,token);
}
