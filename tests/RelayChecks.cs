using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

// Only the console check uses these fixtures. Never control a real window,
// connect a real account or put test data in a user's Codex directory.
static partial class Regression {
    static void RequireRelay(bool ok,string name){
        if(!ok)throw new Exception("auto relay: "+name);
    }
    static Quota Limits(double left,double weekly=75)=>new Quota{
        stamp=DateTimeOffset.UtcNow,
        shortTerm=new Quota.Slot{window_minutes=300,used_percent=100-left},
        week=new Quota.Slot{window_minutes=10080,used_percent=100-weekly}
    };
    static partial void AutoRelayChecks(){
        var expired=Limits(0);
        expired.shortTerm.resets_at=DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeSeconds();
        RequireRelay(AutoRelay.Low(Limits(5)) && AutoRelay.Low(Limits(0)) &&
            !AutoRelay.Low(Limits(5.1)) && !AutoRelay.Low(Limits(80,0)) &&
            !AutoRelay.Low(new Quota{week=Limits(0,0).week}) && !AutoRelay.Low(expired) &&
            !AutoRelay.Low(null) && !AutoRelay.Low(Limits(double.NaN)),"five-hour threshold only");
        RequireRelay(!AutoRelay.Available(Limits(5)) && AutoRelay.Available(Limits(6)) &&
            !AutoRelay.Available(Limits(100,0)) && !AutoRelay.Available(expired) &&
            !AutoRelay.Available(null) && !AutoRelay.Available(new Quota{week=Limits(10).week}),"receiver quota");
        var data=new[]{Limits(100),Limits(5),Limits(99,0),Limits(80,50),Limits(60,75),Limits(80,60)};
        RequireRelay(RelayDesktop.Rank(0,data,Enumerable.Range(0,data.Length)).SequenceEqual(new[]{5,4,3}),"rank");
        RequireRelay(RelaySend.IsStop("Stop generating") && RelaySend.IsStop("停止") &&
            !RelaySend.IsStop("停止所有任务") && !RelaySend.IsStop("发送") && !RelaySend.IsStop("Stop sharing"),
            "stop whitelist");
        RequireRelay(RelaySend.IsComposer("ProseMirror") && RelaySend.IsComposer("tiptap ProseMirror active") &&
            !RelaySend.IsComposer("otherProseMirror") && !RelaySend.IsComposer(null),"composer class");
        var stale=Limits(2);
        stale.stamp=DateTimeOffset.UtcNow.AddHours(-7);
        RequireRelay(!AutoRelay.Low(stale),"expired usage sample without reset");
        CheckRelayIdle();
        CheckRelayAccounts();
        CheckRelayLifecycle();
        CheckRelayFlow();
    }
    static void CheckRelayIdle(){
        string home=Path.Combine(Path.GetTempPath(),"GPTWheel-receiver-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        string state=Path.Combine(home,"state_5.sqlite"),history=Path.Combine(home,"thread_history_1.sqlite"),
            queue=Path.Combine(home,"queue_1.sqlite");
        void Test(bool expected,string name){
            bool idle;
            try{idle=RunningTasks.IdleForRelay(home);}catch(IOException){idle=false;}
            RequireRelay(idle==expected,name);
        }
        try{
            Test(false,"missing state");
            Fixture(state,sql=>{
                sql(@"CREATE TABLE threads(id TEXT PRIMARY KEY,rollout_path,cwd,archived,thread_source,agent_role,first_user_message)");
                Test(true,"new empty profile");
                sql(@"INSERT INTO threads VALUES('primary','missing','D:\another-project',0,'user',NULL,'prompt-1')");
                RequireRelay(RunningTasks.Received(home,@"d:\another-project\","prompt-1") &&
                    !RunningTasks.Received(home,@"D:\wrong","prompt-1") &&
                    !RunningTasks.Received(home,@"D:\another-project","prompt-2"),"exact receipt and project");
                Test(false,"no projected history");
                Fixture(history,turn=>{
                    turn(@"CREATE TABLE thread_turns(thread_id,turn_id,status,started_at,completed_at,rollout_ordinal)");
                    Test(false,"missing stream");
                    turn("INSERT INTO thread_turns VALUES('primary','a','inProgress',1,NULL,1)");
                    Test(false,"different workspace busy");
                    turn("UPDATE thread_turns SET status='completed', completed_at=2");
                    Test(true,"completed");
                    turn("INSERT INTO thread_turns VALUES('hidden-child','b','inProgress',1,NULL,1)");
                    Test(false,"background stream");
                    turn("INSERT INTO thread_turns VALUES('hidden-child','c','queued',NULL,NULL,2)");
                    Test(false,"queued behind running");
                    turn("UPDATE thread_turns SET status='interrupted',completed_at=2 WHERE turn_id='b'");
                    Test(false,"only queued");
                    turn("UPDATE thread_turns SET status='notKnown',completed_at=3 WHERE turn_id='c'");
                    Test(false,"unknown state");
                    turn("UPDATE thread_turns SET status='failed',completed_at=NULL WHERE turn_id='c'");
                    Test(false,"no end timestamp");
                    turn("INSERT INTO thread_turns VALUES('hidden-child','d','completed',3,4,3)");
                    Test(true,"stale replaced by ended");
                    turn("BEGIN EXCLUSIVE");
                    try{Test(false,"locked history");}finally{turn("ROLLBACK");}
                    Fixture(queue,enqueue=>{
                        Test(false,"unrecognized queue");
                        enqueue("CREATE TABLE queued_items(thread_id TEXT); INSERT INTO queued_items VALUES('background')");
                        Test(false,"independent queue");
                        var chat=new Relay.Chat{id="primary"};
                        RequireRelay(!RunningTasks.Queued(home,chat),"unrelated queue on source");
                        enqueue("INSERT INTO queued_items VALUES('primary')");
                        RequireRelay(RunningTasks.Queued(home,chat),"own source queue");
                        enqueue("DELETE FROM queued_items");
                        Test(true,"queue drained");
                        enqueue("BEGIN EXCLUSIVE");
                        try{Test(false,"locked queue");}finally{enqueue("ROLLBACK");}
                    });
                });
            });
            Console.WriteLine("Passed: receiver idle across projects, child streams, separate queue, stale or missing projections and locked databases.");
        }finally{
            File.Delete(queue);File.Delete(history);File.Delete(state);Directory.Delete(home);
        }
    }
    static void CheckRelayAccounts(){
        const string usage=@"{""rateLimitsByLimitId"":{""codex"":{""primary"":{""windowDurationMins"":10080,""usedPercent"":42},
            ""secondary"":{""windowDurationMins"":300,""usedPercent"":34}}}}";
        RelayAccount Account(string id,string email,string limits=null){
            string responses="{\"id\":1,\"result\":{}}\n{\"method\":\"account/updated\"}\n"+
                "{\"id\":2,\"result\":{\"userId\":\""+id+"\",\"account\":{\"type\":\"chatgpt\",\"email\":\""+email+"\"}}}\n"+
                "{\"id\":3,\"result\":"+(limits??"null").Replace("\n","").Replace("\r","")+"}";
            var output=new StringWriter();
            var result=RelayAccount.Query(new StringReader(responses),output,limits!=null,CancellationToken.None).GetAwaiter().GetResult();
            string requests=output.ToString();
            RequireRelay(requests.Contains("account/read") && !requests.Contains("account/login") &&
                requests.Contains("account/rateLimits/read")== (limits!=null) && !requests.Contains(email),"read-only client calls");
            return result;
        }
        var a=Account("a","a@invalid");
        var b=Account("b","b@invalid",usage);
        RequireRelay(a.Different(b) && !a.Different(Account("b","A@INVALID")) &&
            !a.Different(Account("a","changed@invalid")) && !a.Different(null),"same real account in two windows");
        RequireRelay(b.quota.shortTerm.Left==66 && b.quota.week.Left==58 && AutoRelay.Available(b.quota),"multi-bucket, reversed windows");
        RequireRelay(!AutoRelay.Available(Account("b","b@invalid","{\"ordinaryUsageAllowed\":false,"+usage.Substring(1)).quota),
            "server denied usage");
        RequireRelay(!AutoRelay.Available(Account("b","b@invalid",usage.Replace("34","100")).quota),"exhausted at recheck");
        var info=Profiles.ServerInfo(0,@"C:\app\ChatGPT.exe");
        RequireRelay(info.Arguments=="app-server --stdio" && info.RedirectStandardInput &&
            info.EnvironmentVariables["CODEX_HOME"]==null && info.CreateNoWindow,"default account isolation");
        Console.WriteLine("Passed: different login, non-mutating account checks and live five-hour and weekly quota validation.");
    }
    sealed class FakeDesktop:RelayDesktop {
        internal Relay.Chat chat;
        internal Quota quota=Limits(45,0);
        internal bool queued,idle,canStop=true,uncertain,busyOnOpen;
        internal int stops,opens,sends,checks;
        internal FakeDesktop(string root):base(root,i=>false){
            chat=new Relay.Chat{profile=0,id=Guid.NewGuid().ToString("D"),turn="turn-1",dir=root,
                path=Path.Combine(root,"rollout-"+Guid.NewGuid().ToString("D")+".jsonl"),status="inProgress"};
            File.WriteAllLines(chat.path,new[]{
                "{\"type\":\"event_msg\",\"payload\":{\"type\":\"user_message\",\"message\":\"目标\\napi_key=private-value\"}}",
                "{\"type\":\"event_msg\",\"payload\":{\"type\":\"agent_message\",\"message\":\"已修改文件\"}}",
                "{\"type\":\"event_msg\",\"payload\":{\"type\":\"item_completed\",\"item\":{\"type\":\"FileChange\",\"changes\":{\"app.cs\":{\"unified_diff\":\"private-diff\"}}}}}",
                "{\"type\":\"event_msg\",\"payload\":{\"type\":\"item_completed\",\"item\":{\"type\":\"CommandExecution\",\"command\":[\"npm\",\"test\"],\"exit_code\":0,\"aggregated_output\":\"private-output\"}}}"
            },new UTF8Encoding(false));
        }
        internal override Relay.Chat Current(int i,string id)=>chat;
        internal override bool Queued(Relay.Chat c)=>queued;
        internal override Quota Usage(int i)=>quota;
        internal override void Stop(Relay.Chat c,Action check,Action requested){
            if(!canStop)return;
            check();requested();stops++;
        }
        internal override Task<Choice> Choose(int source,CancellationToken token)=>
            Task.FromResult(idle?new Choice{profile=1,quota=Limits(90)}:null);
        internal override void Validate(Relay.Chat c,Relay.Draft draft,Choice choice){
            checks++;
            if(!idle || !c.idle || choice.profile==c.profile || !draft.Matches(chat))throw new IOException();
        }
        internal override Task<bool> Send(int i,Relay.Chat source,string prompt,Action check,Action commit){
            if(busyOnOpen)idle=false;
            commit();opens++;
            check();sends++;
            if(uncertain)throw new IOException();
            return Task.FromResult(true);
        }
        internal void End(string status){chat.idle=true;chat.status=status;}
    }
    static void CheckRelayLifecycle(){
        string root=Path.Combine(Path.GetTempPath(),"GPTWheel-auto-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        void Tick(AutoRelay job)=>job.Step().GetAwaiter().GetResult();
        try{
            var client=new FakeDesktop(root);
            var job=new AutoRelay(client.chat,client);
            Tick(job);
            RequireRelay(client.stops==0 && !job.done,"weekly-only must not stop");
            client.quota=Limits(5);client.queued=true;Tick(job);
            client.queued=false;client.canStop=false;Tick(job);
            RequireRelay(client.stops==0 && client.opens==0,"queue or no matched stop button");
            client.canStop=true;Tick(job);Tick(job);
            RequireRelay(client.stops==1 && client.opens==0 && !job.done,"stop once and wait");
            File.AppendAllText(client.chat.path,"{\"type\":\"event_msg\",\"payload\":{\"type\":\"agent_message\",\"message\":\"停止前最后进度\"}}\n");
            client.End("interrupted");Tick(job);Tick(job);
            RequireRelay(!job.done && client.opens==0 && job.status.Contains("挂起"),"suspend without target");
            job.Cancel(true);
            job=AutoRelay.Restore(0,client);
            RequireRelay(job!=null && job.Id==client.chat.id,"restart ticket");
            client.idle=true;client.busyOnOpen=true;Tick(job);
            RequireRelay(client.opens==0 && !job.done && AutoRelay.Restore(0,client)!=null,"busy during target startup");
            client.idle=true;client.busyOnOpen=false;Tick(job);Tick(job);
            RequireRelay(job.done && client.sends==1 && client.opens==1 && client.checks>=5 &&
                AutoRelay.Restore(0,client)==null,"resume and send once");
            string summary=File.ReadAllText(Directory.GetFiles(root,"relay-*.md").Single());
            foreach(string expected in new[]{"最近进展","目标","停止前最后进度","app.cs","npm test 退出码 0"})
                RequireRelay(summary.Contains(expected),"summary "+expected);
            RequireRelay(!summary.Contains("private-"),"unredacted summary");
            foreach(string mode in new[]{"completed","turn","changed","cancel","uncertain","manual-stop"}){
                client=new FakeDesktop(root){quota=Limits(1)};
                job=new AutoRelay(client.chat,client);
                if(mode!="manual-stop")Tick(job);
                client.End(mode=="completed"?"completed":"interrupted");
                Tick(job);
                if(mode=="turn")client.chat.turn="turn-2";
                if(mode=="changed")File.AppendAllText(client.chat.path,"{}\n");
                if(mode=="cancel")job.Cancel();
                client.idle=true;client.uncertain=mode=="uncertain";
                Tick(job);Tick(job);
                RequireRelay(job.done && client.sends==(client.uncertain?1:0) && AutoRelay.Restore(0,client)==null,mode);
            }
            Console.WriteLine("Passed: arm, 5% trigger, confirmed stop, summary, hold, restart, busy-at-open, resume, changes, cancel and never retry ambiguous sends.");
        }finally{
            foreach(var f in Directory.GetFiles(root))File.Delete(f);
            Directory.Delete(root);
        }
    }
    // The only stubs in this path are account RPC and native window actions.
    // Exercise the actual quota reader, thread mapping, queue, ranking,
    // validation, on-disk suspension and acknowledgement together.
    sealed class LocalProfiles:RelayDesktop {
        internal Action<string> sourceTurn,targetTurn,targetState;
        internal int stops,sends;
        internal bool race=true;
        internal LocalProfiles(string folder):base(folder,i=>false){}
        internal override Task<RelayAccount> Account(int i,bool usage,CancellationToken token){
            var response=string.Join("\n",new[]{
                "{\"id\":1,\"result\":{}}",
                "{\"id\":2,\"result\":{\"userId\":\""+(i==2?"receiver":"sender")+"\",\"account\":{\"type\":\"chatgpt\"}}}",
                "{\"id\":3,\"result\":{\"rateLimits\":{\"limitId\":\"codex\",\"primary\":{\"windowDurationMins\":300,\"usedPercent\":10}}}}"
            });
            return RelayAccount.Query(new StringReader(response),new StringWriter(),usage,token);
        }
        internal override void Stop(Relay.Chat c,Action check,Action requested){
            check();requested();stops++;
            sourceTurn("UPDATE thread_turns SET status='interrupted',completed_at=10");
        }
        internal override void Validate(Relay.Chat c,Relay.Draft draft,Choice choice)=>
            Relay.Validate(c,draft,choice.profile,choice.quota,new[]{0,1,2});
        internal override Task<bool> Send(int i,Relay.Chat source,string prompt,Action check,Action commit){
            if(race)targetTurn("UPDATE thread_turns SET status='inProgress',completed_at=NULL");
            commit();check();sends++;
            targetState("UPDATE threads SET cwd='"+source.dir.Replace("'","''")+"',first_user_message='"+prompt.Replace("'","''")+"'");
            return Task.FromResult(i==2 && RunningTasks.Received(Profiles.Homes[i],source.dir,prompt));
        }
    }
    static void CheckRelayFlow(){
        int initial=Profiles.EnabledCount;
        var originals=Profiles.Homes.Take(3).ToArray();
        string root=Path.Combine(Path.GetTempPath(),"GPTWheel-flow-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string id=Guid.NewGuid().ToString("D");
        var client=new LocalProfiles(root);
        void Make(int i){
            if(i==3){
                var chat=client.Current(0,id);
                RequireRelay(AutoRelay.Running(chat) && AutoRelay.Low(client.Usage(0)),"real active projection and threshold");
                var job=new AutoRelay(chat,client);
                void Tick()=>job.Step().GetAwaiter().GetResult();
                Tick();Tick();
                RequireRelay(client.stops==1 && client.sends==0 && !job.done && AutoRelay.Restore(0,client)!=null,"last-minute busy guard");
                client.race=false;
                client.targetTurn("UPDATE thread_turns SET status='completed',completed_at=11");
                Tick();Tick();
                RequireRelay(job.done && job.destination==2 && client.sends==1 && job.status.Contains("已收到") &&
                    AutoRelay.Restore(0,client)==null,"end-to-end acknowledgement");
                return;
            }
            string home=Profiles.Homes[i]=Path.Combine(root,"account"+i);
            string sessions=Path.Combine(home,"sessions");
            Directory.CreateDirectory(sessions);
            string key=i==0?id:Guid.NewGuid().ToString("D");
            string path=Path.Combine(sessions,"rollout-"+key+".jsonl");
            string cwd=Path.Combine(root,"project"+i);
            Directory.CreateDirectory(cwd);
            var now=DateTimeOffset.UtcNow;
            File.WriteAllLines(path,new[]{
                "{\"type\":\"event_msg\",\"payload\":{\"type\":\"user_message\",\"message\":\"测试新任务\"}}",
                "{\"timestamp\":\""+now.ToString("O")+"\",\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"rate_limits\":"+
                "{\"limit_id\":\"codex\",\"primary\":{\"used_percent\":"+(i==0?95:i*10)+",\"window_minutes\":300,\"resets_at\":"+now.AddHours(1).ToUnixTimeSeconds()+"}}}}"
            },new UTF8Encoding(false));
            Fixture(Path.Combine(home,"state_5.sqlite"),state=>{
                state("CREATE TABLE threads(id,rollout_path,cwd,title,updated_at,archived,thread_source,agent_role,first_user_message);"+
                    "INSERT INTO threads VALUES('"+key+"','"+path.Replace("'","''")+"','"+cwd.Replace("'","''")+"','test',1,0,'user',NULL,'original')");
                Fixture(Path.Combine(home,"thread_history_1.sqlite"),turn=>{
                    turn("CREATE TABLE thread_turns(thread_id,turn_id,status,started_at,completed_at,rollout_ordinal);"+
                        "INSERT INTO thread_turns VALUES('"+key+"','turn-1',"+(i==0?"'inProgress',1,NULL":"'completed',1,2")+",1)");
                    if(i==0)client.sourceTurn=turn;
                    if(i==2){client.targetTurn=turn;client.targetState=state;}
                    Make(i+1);
                });
            });
        }
        try{
            Profiles.EnabledCount=3;
            Make(0);
            Console.WriteLine("Passed: end-to-end SQLite plus rollout, duplicate login excluded, receiver races and exact delivery receipt.");
        }finally{
            Array.Copy(originals,Profiles.Homes,3);
            Profiles.EnabledCount=initial;
            foreach(var file in Directory.GetFiles(root,"*",SearchOption.AllDirectories))File.Delete(file);
            foreach(var dir in Directory.GetDirectories(root,"*",SearchOption.AllDirectories).OrderByDescending(d=>d.Length))Directory.Delete(dir);
            Directory.Delete(root);
        }
    }
}
