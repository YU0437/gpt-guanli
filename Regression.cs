using System;
using System.IO;
using System.Text;
using Result=WheelKeys.PairState.Result;

static partial class Regression {
    // Only the console check build includes the SQLite fixture writer.
    static partial void ExitDatabase();
    static partial void AutoRelayChecks();
    internal static void Check(){
        Pair();
        Badges();
        MemoryPolicy();
        ExitPolicy();
        ExitDatabase();
        new Face().CheckHitAreas();
        new Face().CheckCompactLayouts();
        new Face().CheckStatusArt();
        QuotaUpdates();
        QuotaReset();
        CheckRelay();
        AutoRelayChecks();
        Console.WriteLine("Passed: F1/F2, F3/F4, rollover, modifiers, 10816 hit points, quota append/truncate/archive.");
    }
    static void CheckRelay(){
        string first=Guid.NewGuid().ToString("D"),current=Guid.NewGuid().ToString("D");
        var focus=new RelayFocus(4,current);
        if(RelayFocus.ParseRoute("\"/local/"+current+"\"")!=current ||
           RelayFocus.ParseRoute("{\"route\":\"/local/"+current+"?tab=1\",\"row\":{}}")!=current ||
           RelayFocus.ParseRoute("\"/cloud/"+current+"\"")!=null ||
           RelayFocus.ParseRoute("{\"route\":\"/local/new\"}")!=null ||
           RelayFocus.ParseRoute("not-json")!=null)throw new Exception("shortcut route");
        var open=new Relay.Chat{profile=4,id=current,status="completed",updated=10};
        var other=new Relay.Chat{profile=4,id=first,status="failed",updated=20};
        if(focus.Match(Relay.Prioritize(new[]{open,other}))!=1 ||
            focus.Match(new[]{other})!=-1 || focus.Match(new[]{open,open})!=-1 ||
            new RelayFocus(2,current).Match(new[]{open})!=-1 ||
            new RelayFocus(4,null).Match(new[]{open})!=-1)throw new Exception("shortcut thread match");
        if(!RelaySend.IsSend("发送") || RelaySend.IsSend("停止") || RelaySend.IsSend("重新发送") ||
           !RelaySend.Exact("  prompt\n","prompt") || RelaySend.Exact("prompt plus more","prompt") ||
           RelaySend.Exact("old","new") || RelaySend.Exact("",""))throw new Exception("send guard");
        Console.WriteLine("Passed: exact active thread, missing, ambiguous, other profile and composer guards.");
        var dir=Path.Combine(Path.GetTempPath(),"接力 & checks "+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path=Path.Combine(dir,"rollout-test.jsonl");
        try{
            var utf=new UTF8Encoding(false);
            var lines=new[]{
                "{\"type\":\"event_msg\",\"payload\":{\"type\":\"user_message\",\"message\":\"旧目标\"}}",
                "{\"type\":\"event_msg\",\"payload\":{\"type\":\"agent_message\",\"message\":\"上一轮进度\"}}",
                new string('x',1200000),
                "{\"type\":\"event_msg\",\"payload\":{\"type\":\"item_completed\",\"item\":{\"type\":\"UserMessage\",\"content\":[{\"type\":\"text\",\"text\":\"新目标\\napi_key=secretValue\"},{\"type\":\"local_image\",\"path\":\"private-image\"}]}}}",
                "{\"type\":\"event_msg\",\"payload\":{\"type\":\"item_completed\",\"item\":{\"type\":\"AgentMessage\",\"content\":[{\"type\":\"Text\",\"text\":\"最新进度\"}]}}}",
                "{\"type\":\"event_msg\",\"payload\":{\"type\":\"item_completed\",\"item\":{\"type\":\"FileChange\",\"changes\":{\"Face.cs\":{\"unified_diff\":\"private-diff\"}}}}}",
                "{\"type\":\"event_msg\",\"payload\":{\"type\":\"item_completed\",\"item\":{\"type\":\"CommandExecution\",\"command\":\".\\\\build.ps1\",\"exit_code\":1,\"aggregated_output\":\"private-output\"}}}",
                "{\"type\":\"response_item\",\"payload\":{\"type\":\"message\",\"role\":\"developer\",\"content\":\"private-instructions\"}}",
                "{\"type\":\"event_msg\",\"payload\":{\"type\":\"user_message\""
            };
            File.WriteAllLines(path,lines,utf);
            var c=new Relay.Chat{path=path,dir=dir,id="test",turn="abc",status="failed",idle=true};
            var draft=Relay.Extract(c);
            foreach(string word in new[]{"旧目标","新目标","上一轮进度","最新进度","Face.cs","退出码 1","附件"})
                if(!draft.text.Contains(word))throw new Exception("missing handover detail "+word);
            if(draft.text.Contains("private-") || draft.text.Contains("secretValue"))throw new Exception("unsafe relay data");
            string prompt=Relay.Prompt(path,dir),link=Relay.Link(dir,prompt);
            if(prompt!="继续这个任务 「"+dir+"」「"+path+"」。")throw new Exception("relay prompt");
            var sorted=Relay.Prioritize(new[]{
                new Relay.Chat{status="completed",updated=15},new Relay.Chat{status="failed",updated=10},
                new Relay.Chat{status="interrupted",updated=11},new Relay.Chat{status="cancelled",updated=8},
                new Relay.Chat{status="inProgress",updated=17},new Relay.Chat{status="queued",updated=14}});
            if(sorted[0].updated!=11 || sorted[1].updated!=10 || sorted[2].updated!=8 || sorted[3].NeedsRelay ||
               sorted[4].NeedsRelay || sorted[5].NeedsRelay || sorted[3].updated!=17)throw new Exception("relay priority");
            if(Relay.ShortTitle("[界面优化](codex://threads/id)",dir)!="界面优化" ||
                Relay.ShortTitle("# Files mentioned by the user: ## 图.zip: C:/test ## My request: 新任务",dir)!="新任务")
                throw new Exception("relay title");
            if(!Uri.UnescapeDataString(link).EndsWith("&prompt="+prompt) || link.Contains(" ") || link.Contains("新目标"))
                throw new Exception("unsafe relay link");
            Relay.CheckSource(c,draft,new[]{c});
            void Blocked(){
                try{Relay.CheckSource(c,draft,new[]{c});}
                catch(IOException){return;}
                throw new Exception("stale or busy relay accepted");
            }
            c.idle=false;Blocked();c.idle=true;
            c.turn="new";Blocked();c.turn="abc";
            File.AppendAllText(path,"\n");Blocked();
            var q=new Quota{shortTerm=new Quota.Slot{used_percent=22},week=new Quota.Slot{used_percent=100}};
            if(Relay.Left(q)!=0 || Relay.Left(null)!=null)throw new Exception("weekly relay eligibility");
            Console.WriteLine("Passed: relay preview, redaction, oversized records, URI, busy, changed, weekly guards.");
        }finally{File.Delete(path);Directory.Delete(dir);}
    }
    static void ExitPolicy(){
        if(!Wheel.WantsExit(true,false) || Wheel.WantsExit(true,true) ||
           Wheel.WantsExit(false,true) || Wheel.WantsExit(false,false))
            throw new Exception("plain right click, Shift recovery or left click");
        for(int i=0;i<Profiles.Count;i++){
            int pid=500+i;
            var map=new ProfileMap{{pid+100,(i+1)%Profiles.Count}};
            if(ProfileExit.Target(map,i)!=0)throw new Exception("exit absent");
            map.Add(pid,i);
            if(ProfileExit.Target(map,i)!=pid)throw new Exception("exit target");
            map.Add(pid+200,i);
            if(ProfileExit.Target(map,i)!=-1)throw new Exception("ambiguous exit");
            if(ProfileExit.Check(map,i,pid)==null)throw new Exception("stale or ambiguous instance");
            var queued=new RunningTasks.Status();
            new RunningTasks.Receipt().Visit("next","queued",110,false,100,queued,i);
            if(!queued.Busy[i] || queued.Running[i]!=0)throw new Exception("queued vs running");
        }
        Console.WriteLine("Passed: plain right-click exit regardless of quota, Shift recovery, left click and instance guards.");
    }
    static void QuotaReset(){
        const long reset=1700000000;
        var slot=new Quota.Slot{window_minutes=300,used_percent=100,resets_at=reset};
        for(int seconds=1;seconds<=18000;seconds++){
            long now=reset-seconds;
            int minutes=(int)Math.Ceiling(seconds/60.0);
            if(slot.RecoveryMinutes(now)!=minutes || slot.NextUpdate(now)!=now+1+(seconds-1)%60)
                throw new Exception("recovery countdown "+seconds);
        }
        if(slot.RecoveryMinutes(reset)!=null || slot.NextUpdate(reset)!=long.MaxValue ||
            slot.RecoveryMinutes(reset-18001)!=null || slot.NextUpdate(reset-18001)!=reset-18000 ||
            new Quota.Slot{window_minutes=300,used_percent=100}.RecoveryMinutes(reset-1)!=null ||
            new Quota.Slot{window_minutes=10080,used_percent=100,resets_at=reset}.RecoveryMinutes(reset-1)!=null)
            throw new Exception("invalid recovery countdown");
        var near=new Quota.Slot{window_minutes=300,used_percent=99,resets_at=reset};
        if(near.RecoveryMinutes(reset-90)!=null || near.NextUpdate(reset-90)!=reset ||
            near.AsExhausted().RecoveryMinutes(reset-90)!=2)throw new Exception("confirmed recovery countdown");
        Console.WriteLine("Passed: five-hour countdown, minute boundaries, missing reset, weekly and confirmed limits.");
        if(slot.LeftAt(reset-1)!=0 || slot.LeftAt(reset)!=100 || slot.LeftAt(reset+1)!=100 ||
           slot.Display!="100%" || !slot.EstimatedFull || slot.used_percent!=100)
            throw new Exception("five-hour reset");
        var fresh=new Quota.Slot{window_minutes=300,used_percent=12,resets_at=DateTimeOffset.UtcNow.AddHours(5).ToUnixTimeSeconds()};
        var week=new Quota.Slot{window_minutes=10080,used_percent=84,resets_at=reset};
        if(fresh.EstimatedFull || fresh.Left!=88 || week.LeftAt(reset-1)!=16 ||
           week.LeftAt(reset)!=100 || week.LeftAt(reset+1)!=100 || !week.EstimatedFull ||
           week.Display!="100%" || week.used_percent!=84 ||
           new Quota.Slot{window_minutes=300}.Display!="—")throw new Exception("quota projection scope");
        var freshWeek=new Quota.Slot{window_minutes=10080,used_percent=7,resets_at=DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeSeconds()};
        if(freshWeek.EstimatedFull || freshWeek.Display!="93%" || new Quota.Slot{window_minutes=10080}.Display!="—")
            throw new Exception("weekly update");
        Console.WriteLine("Passed: 5h 0% -> 100% -> 88%, weekly 16% -> 100% -> 93%, unknown unchanged.");
    }
    static void Badges(){
        string id=Guid.NewGuid().ToString("D"),stream=Guid.NewGuid().ToString("D");
        if(RunningTasks.StreamId(id,@"\\?\C:\sessions\rollout-2026-"+id+"_"+stream+".jsonl")!=stream ||
           RunningTasks.StreamId(id,"rollout-2026-"+stream+".jsonl")!=stream ||
           RunningTasks.StreamId(id,"other-"+stream+".jsonl")!=id)throw new Exception("rollout mapping");
        var status=new RunningTasks.Status();
        for(int i=0;i<Profiles.Count;i++){
            var t=new RunningTasks.Receipt{first="older",last="recent"};
            if(!t.Visit("active","inProgress",105,false,100,status,i) ||
               !t.Visit("recent","failed",104,true,100,status,i) ||
               t.Visit("older","completed",101,true,100,status,i) ||
               status.Running[i]!=1 || !status.Unread[i] || !status.Failed[i] || !status.Busy[i])
                throw new Exception("simultaneous badges");
            var read=new RunningTasks.Receipt{last="recent"};
            var clean=new RunningTasks.Status();
            if(read.Visit("recent","completed",120,true,100,clean,i) || clean.Unread[i])throw new Exception("read receipt");
            var queued=new RunningTasks.Receipt{first="later",last="later"};
            var pending=new RunningTasks.Status();
            if(!queued.Visit("later","queued",140,false,100,pending,i) ||
               !queued.Visit("next","queued",130,false,100,pending,i) ||
               queued.Visit("now","inProgress",120,false,100,pending,i) ||
               pending.Running[i]!=1 || !pending.Busy[i] || pending.Unread[i])
                throw new Exception("running task behind queued follow-ups");
            new RunningTasks.Receipt().Visit("old","inProgress",91,false,100,clean,i);
            new RunningTasks.Receipt{first="x",last="x"}.Visit("x","interrupted",130,true,100,clean,i);
            if(clean.Running[i]!=0 || clean.Failed[i] || clean.Unread[i])throw new Exception("stale turn");
            clean.Running[i]=-1;
            clean.Retain(status,i);
            if(clean.Running[i]!=1 || !clean.Failed[i] || !clean.Unread[i])throw new Exception("retry state");
        }
        Console.WriteLine("Passed: alternate rollout ID, concurrent badges, read transitions, failed, stale and busy data.");
    }
    static void MemoryPolicy(){
        for(int b=0;b<64;b++){
            bool allowed=MemoryCare.Allowed((b&1)>0,(b&2)>0,(b&4)>0?600000:599999,(b&8)>0,(b&16)>0?1:0,(b&32)>0);
            if(allowed!=((b&56)==0 && ((b&1)!=0 || (b&6)==6)))throw new Exception("idle memory policy");
        }
        if(MemoryCare.Allowed(true,true,1000000,false,-1,false))throw new Exception("unknown task state");
        Console.WriteLine("Passed: idle, pressure, cooldown, busy, unreadable and foreground safeguards.");
    }
    static void Pair(){
        var state=new WheelKeys.PairState();
        void Step(int key,bool up,Result expected,bool modified=false){
            if(state.Step(key,up,modified)!=expected)throw new Exception("chord "+key+" up="+up+" expected "+expected);
        }
        Step(1,false,Result.Consume);
        Step(1,false,Result.Consume);
        Step(1,true,Result.Consume);
        Step(2,false,Result.Consume);
        Step(2,true,Result.ReplayF2);
        Step(4,false,Result.Consume);
        Step(4,true,Result.ReplayF3);
        Step(8,false,Result.Consume);
        Step(8,true,Result.ReplayF4);
        Step(8,false,Result.Pass,true);
        Step(8,true,Result.Pass,true);
        foreach(int first in new[]{4,8})
            foreach(int released in new[]{4,8}){
                Step(first,false,Result.Consume);
                Step(12-first,false,Result.Relay);
                Step(first,false,Result.Consume);
                Step(released,true,Result.Consume);
                Step(12-released,true,Result.Consume);
                if(state.held!=0 || state.chord!=0)throw new Exception("stuck F3/F4");
            }
        Step(4,false,Result.Pass,true);
        Step(4,true,Result.Pass);
        Step(1,false,Result.Consume);
        Step(2,false,Result.Open);
        Step(4,false,Result.Consume);
        Step(4,true,Result.Consume);
        Step(1,true,Result.Close);
        Step(2,true,Result.Consume);
        foreach(int first in new[]{1,2}){
            Step(first,false,Result.Pass,true);
            Step(first,false,first==1?Result.Consume:Result.Pass);
            Step(first,true,Result.Pass);
            foreach(int released in new[]{1,2}){
                Step(first,false,Result.Consume);
                Step(3-first,false,Result.Open);
                Step(first,false,Result.Consume);
                Step(released,true,Result.Close);
                Step(released,false,Result.Open);
                Step(released,true,Result.Close);
                Step(3-released,true,Result.Consume);
                if(state.held!=0)throw new Exception("stuck chord");
            }
        }
        Step(2,false,Result.Consume);
        Step(2,true,Result.Consume,true);
        Step(1,false,Result.Consume);
        Step(1,true,Result.Consume);
    }
    static void QuotaUpdates(){
        string root=Path.Combine(Path.GetTempPath(),"GPTWheel-check-"+Guid.NewGuid().ToString("N"));
        string live=Path.Combine(root,"sessions"),archive=Path.Combine(root,"archived_sessions");
        string file=Path.Combine(live,"rollout-test.jsonl"),other=Path.Combine(archive,"rollout-archive.jsonl");
        var utf=new UTF8Encoding(false);
        string Row(int n)=>"{\"timestamp\":\"2026-12-01T00:00:0"+n+"Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"rate_limits\":{\"limit_id\":\"codex\",\"primary\":{\"window_minutes\":300,\"used_percent\":"+n+"}}}}";
        void Expect(int n){
            if(Quota.Read(root)?.shortTerm?.used_percent!=n)throw new Exception("quota expected "+n);
        }
        Directory.CreateDirectory(live);
        Directory.CreateDirectory(archive);
        try{
            File.WriteAllText(file,Row(1)+"\n",utf);
            Expect(1);
            using(var writer=new FileStream(file,FileMode.Append,FileAccess.Write,FileShare.ReadWrite)){
                void Append(string text){
                    byte[] bytes=utf.GetBytes(text);
                    writer.Write(bytes,0,bytes.Length);
                    writer.Flush();
                }
                Append(new string('x',70000)+"\n"+Row(2).Substring(0,48));
                Expect(1);
                Append(Row(2).Substring(48)+"\n");
                Expect(2);
                Append(Row(3)+"\n"+new string('x',32767+66-Row(3).Length));
                Expect(3);
            }
            File.WriteAllText(file,Row(4)+"\n",utf);
            Expect(4);
            File.WriteAllText(other,Row(5)+"\n",utf);
            Expect(5);
            File.Delete(other);
            Expect(4);
            QuotaLimitErrors(root,file,other,utf);
        }finally{
            File.Delete(other);
            File.Delete(file);
            Directory.Delete(live);
            Directory.Delete(archive);
            Directory.Delete(root);
        }
    }
    static void QuotaLimitErrors(string root,string file,string other,Encoding utf){
        const long reset=1797316873;
        string Event(string time,string payload)=>"{\"timestamp\":\"2026-12-15T"+time+"Z\",\"type\":\"event_msg\",\"payload\":"+payload+"}\n";
        string Usage(int five,int week,string time="04:12:39.446")=>Event(time,
            "{\"type\":\"token_count\",\"rate_limits\":{\"limit_id\":\"codex\","+
            "\"primary\":{\"window_minutes\":300,\"used_percent\":"+five+",\"resets_at\":1797316873},"+
            "\"secondary\":{\"window_minutes\":10080,\"used_percent\":"+week+",\"resets_at\":1797839861}}}");
        string premium=Event("04:12:39.977","{\"type\":\"token_count\",\"rate_limits\":{\"limit_id\":\"premium\"}}");
        string error=Event("04:12:39.985","{\"type\":\"task_complete\",\"error\":{\"codex_error_info\":\"usage_limit_exceeded\"}}");
        void Expect(int five,int week){
            var q=Quota.Read(root,true);
            if(q?.shortTerm?.LeftAt(reset-1)!=five || q?.week?.LeftAt(reset-1)!=week)
                throw new Exception("limit correction expected "+five+"/"+week);
        }
        File.AppendAllText(file,Usage(99,47),utf);
        var before=Quota.Read(root);
        Expect(1,53);
        File.AppendAllText(file,premium+error.Substring(0,80),utf);
        Expect(1,53);
        File.AppendAllText(file,error.Substring(80),utf);
        Expect(0,53);
        var after=Quota.Read(root);
        if(before.shortTerm.LeftAt(reset-1)!=1 || !after.Exhausted(reset-1) || after.Exhausted(reset) ||
           after.shortTerm.LeftAt(reset)!=100 || after.shortTerm.used_percent!=99)throw new Exception("limit cache or reset");
        if(before.failure!=LimitFailure.None || after.FailedAt(reset-1)!=LimitFailure.Five ||
           after.FailedAt(reset)!=LimitFailure.None || Quota.Read(root)!=after)
            throw new Exception("five-hour failure, expiry or immutable cache");
        File.WriteAllText(file,"",utf);
        File.WriteAllText(other,"",utf);
        if(Quota.Read(root)!=null)throw new Exception("quota after truncation");
        File.WriteAllText(other,Usage(99,47)+premium+error,utf);
        Expect(0,53);
        File.AppendAllText(other,Usage(99,47,"04:12:41"),utf);
        Expect(1,53);
        File.WriteAllText(file,Event("04:12:42","{\"type\":\"error\",\"codex_error_info\":\"usage_limit_exceeded\"}"),utf);
        Expect(1,53);
        File.Delete(other);
        File.AppendAllText(file,Usage(99,47)+error.Replace("usage_limit_exceeded","server_error"),utf);
        Expect(1,53);
        File.AppendAllText(file,Usage(99,99)+error,utf);
        Expect(1,1);
        File.AppendAllText(file,Usage(99,100)+error,utf);
        Expect(1,0);
        File.AppendAllText(file,Usage(99,47)+error.Replace("04:12:39","04:14:39"),utf);
        Expect(1,53);
        File.AppendAllText(file,Usage(40,99)+Event("04:12:40","{\"type\":\"error\",\"codex_error_info\":\"usage_limit_exceeded\"}"),utf);
        Expect(60,0);
        void Failure(LimitFailure cause){
            if(Quota.Read(root,true)?.FailedAt(reset-1)!=cause)throw new Exception("expected limit failure "+cause);
        }
        Failure(LimitFailure.None);
        File.AppendAllText(file,Event("04:12:41","{\"type\":\"task_complete\",\"error\":{\"codex_error_info\":\"usage_limit_exceeded\"}}"),utf);
        Failure(LimitFailure.Week);
        var weekly=Quota.Read(root);
        if(weekly.FailedAt(reset)!=LimitFailure.Week || weekly.FailedAt(1797839861)!=LimitFailure.None)
            throw new Exception("independent weekly failure expiry");
        string provisional=Event("04:12:40","{\"type\":\"error\",\"codex_error_info\":\"usage_limit_exceeded\"}");
        File.AppendAllText(file,Usage(40,99)+provisional,utf);
        Expect(60,0);
        File.AppendAllText(file,Event("04:12:41","{\"type\":\"task_complete\",\"error\":null}"),utf);
        Failure(LimitFailure.None);
        Expect(60,1);
        string start=Event("04:12:39.800","{\"type\":\"task_started\"}");
        string success=Event("04:12:39.900","{\"type\":\"task_complete\",\"error\":null}");
        File.AppendAllText(file,Usage(100,25)+success,utf);
        Failure(LimitFailure.None);
        File.AppendAllText(file,Usage(45,100)+error.Replace("usage_limit_exceeded","server_error"),utf);
        Failure(LimitFailure.None);
        File.AppendAllText(file,Usage(100,100)+error,utf);
        Failure(LimitFailure.Unclear);
        File.AppendAllText(file,Usage(85,40)+error,utf);
        Failure(LimitFailure.None);
        File.AppendAllText(file,Usage(40,100)+start,utf);
        Failure(LimitFailure.None);
        File.AppendAllText(file,error,utf);
        Failure(LimitFailure.None);
        File.AppendAllText(file,Usage(100,50)+success+error,utf);
        Failure(LimitFailure.None);
        File.AppendAllText(file,Usage(99,13)+error.Replace("04:12:39","04:16:39"),utf);
        Failure(LimitFailure.None);
        File.AppendAllText(file,Usage(38,100)+error.Replace("04:12:39","04:16:39"),utf);
        Failure(LimitFailure.Week);
        File.WriteAllText(other,Usage(45,100,"04:16:40"),utf);
        Failure(LimitFailure.Week);
        var combined=Quota.Read(root);
        if(combined.shortTerm.used_percent!=45 || Quota.Read(root)!=combined)
            throw new Exception("parallel usage or cached warning");
        File.AppendAllText(other,Usage(45,100,"04:16:41").Replace("1797839861","1798444661"),utf);
        Failure(LimitFailure.None);
        File.Delete(other);
        File.AppendAllText(file,Usage(38,74,"04:16:40"),utf);
        Failure(LimitFailure.None);
        Console.WriteLine("Passed: explicit five-hour and weekly task failures, successful and unrelated results, ambiguous windows, resets, turn boundaries and appends.");
        Console.WriteLine("Passed: limit errors, genuine 1%, partial append, archive, reset, fresh and ambiguous samples.");
    }
}
