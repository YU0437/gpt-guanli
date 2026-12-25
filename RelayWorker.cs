using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

// The desktop and the stdio client do not share an in-memory turn. Keep the
// owning connection alive and route interrupts to that connection by both IDs.
sealed class RelayWorker {
    static readonly object gate=new object();
    static readonly Dictionary<int,RelayWorker> live=new Dictionary<int,RelayWorker>();
    // The destination desktop can launch after its first turn starts. Keep
    // just the IDs briefly so even a fast quota failure survives the next poll.
    sealed class LastTurn {
        internal string thread,turn;
        internal DateTime until;
    }
    static readonly Dictionary<int,LastTurn> recent=new Dictionary<int,LastTurn>();
    internal static Action<string> Notify;
    readonly RelayChannel rpc;
    internal readonly int profile;
    internal readonly string thread,turn;
    internal readonly RelayModel model;
    internal readonly string directory;
    internal static bool Busy(int i){lock(gate)return live.ContainsKey(i);}
    internal static int[] ProfilesInUse(){lock(gate)return live.Keys.ToArray();}
    internal static int[] RecentProfiles(){
        lock(gate)return live.Keys.Concat(recent.Where(x=>x.Value.until>DateTime.UtcNow).Select(x=>x.Key)).Distinct().ToArray();
    }
    internal static bool Track(Relay.Chat c){
        lock(gate)return Owns(c) || (recent.TryGetValue(c.profile,out var last) && last.thread==c.id &&
            last.turn==c.turn && c.idle && last.until>DateTime.UtcNow);
    }
    internal static RelayWorker[] Active(){lock(gate)return live.Values.ToArray();}
    internal static bool Owns(Relay.Chat c){
        lock(gate)return live.TryGetValue(c.profile,out var job) && job.thread==c.id && job.turn==c.turn;
    }
    internal static bool TryStop(Relay.Chat c,Action check,Action requested){
        RelayWorker job;
        lock(gate)if(!live.TryGetValue(c.profile,out job) || job.thread!=c.id || job.turn!=c.turn)return false;
        check();
        if(!Owns(c))return true;
        requested();
        job.Interrupt();
        return true;
    }
    internal void Interrupt()=>rpc.Interrupt(thread,turn);
    internal RelayWorker(RelayChannel rpc,int i,string thread,string turn,RelayModel model,string directory){
        this.rpc=rpc;profile=i;this.thread=thread;this.turn=turn;this.model=model;this.directory=directory;
    }
    internal static async Task<bool> Start(RelayDesktop.Choice choice,Relay.Chat source,RelayModel model,string prompt,
        Action check,Action commit,CancellationToken token){
        int i=choice.profile;
        check();
        var rpc=RelayChannel.Open(i);
        bool transferred=false;
        try{
            using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(token)){
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var verified=await RelayAccount.Query(rpc,true,timeout.Token).ConfigureAwait(false);
                if(!choice.account.Same(verified) || !AutoRelay.Available(verified.quota))
                    throw new IOException("接手账号的登录或额度已变化。");
                choice.quota=verified.quota;
                check();
                string id=await rpc.Prepare(model,source.dir,timeout.Token).ConfigureAwait(false);
                string turn=await rpc.Start(id,model,prompt,commit,timeout.Token).ConfigureAwait(false);
                var job=new RelayWorker(rpc,i,id,turn,model,source.dir);
                lock(gate)live.Add(i,job);
                transferred=true;
                _=Task.Run(job.Run);
                for(int n=0;n<32;n++){
                    try{
                        if(RunningTasks.Received(Profiles.Homes[i],source.dir,prompt,id,model)){
                            _=job.View(source.profile);
                            return true;
                        }
                    }catch(IOException){}catch(UnauthorizedAccessException){}
                    await Task.Delay(250).ConfigureAwait(false);
                }
                return false;
            }
        }finally{if(!transferred)rpc.Dispose();}
    }
    void Report(string message){
        WindowHealth.Record(profile,"relay "+message,0);
        Notify?.Invoke(Profiles.Names[profile]+" · "+message);
    }
    internal async Task View(int source=-1){
        try{await Relay.View(profile,thread,source).ConfigureAwait(false);}
        catch(Exception){Report("无法自动显示接手会话，请在该窗口查看项目记录。");}
    }
    static string Text(Dictionary<string,object> d,string key)=>d!=null && d.TryGetValue(key,out var v)?v as string:null;
    internal async Task<string> Follow(){
        bool rerouted=false;
        while(true){
            var msg=await rpc.Next().ConfigureAwait(false);
            if(msg.method==null)continue;
            var p=msg.@params;
            bool same=Text(p,"threadId")==thread;
            if(msg.id!=null){
                if(!same || !RelayInteraction.Answer(rpc,msg,profile,turn))rpc.Unsupported(msg);
                continue;
            }
            if(!same)continue;
            if(msg.method=="model/rerouted" && Text(p,"turnId")==turn && Text(p,"toModel")!=model.id){
                rerouted=true;
                Interrupt();
            }
            if(msg.method!="turn/completed" || !p.TryGetValue("turn",out var raw) ||
                !(raw is Dictionary<string,object> ended) || Text(ended,"id")!=turn)continue;
            if(rerouted)return "服务端切换了模型，已请求停止，请核对接手会话。";
            string state=Text(ended,"status");
            return state=="completed"?"接力任务已完成":state=="interrupted"?"接力任务已停止":"接力任务未完成，请核对记录。";
        }
    }
    async Task Run(){
        string outcome;
        try{outcome=await Follow().ConfigureAwait(false);}
        catch(Exception){outcome="接力连接中断，请核对接手会话，不会重复提交。";}
        finally{
            try{rpc.Dispose();}
            finally{
                lock(gate){
                    recent[profile]=new LastTurn{thread=thread,turn=turn,until=DateTime.UtcNow.AddMinutes(2)};
                    live.Remove(profile);
                }
            }
        }
        Report(outcome);
    }
}
