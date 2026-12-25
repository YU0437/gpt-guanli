using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

// Windows directory notifications are the only source of background discovery.
// Do not open every rollout or query processes when a token is written.
sealed class RelayDiscovery : IDisposable {
    internal static readonly string OffFile=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"auto-relay-off.mode");
    readonly HashSet<string> dismissed=new HashSet<string>(StringComparer.Ordinal);
    static string Key(int i,string id,string turn)=>i+"/"+id+"/"+turn;
    internal void Dismiss(AutoRelay job)=>dismissed.Add(Key(job.Profile,job.Id,job.Turn));
    internal void Dismiss(Relay.Chat c)=>dismissed.Add(Key(c.profile,c.id,c.turn));
    internal bool Allowed(Relay.Chat c)=>!dismissed.Contains(Key(c.profile,c.id,c.turn));
    readonly List<Subscription> subscriptions=new List<Subscription>();
    internal void Bind(Action<Relay.Chat> failed,Action<int,bool,string> changed,Action<int> error,Action<int> idle,Action<int,int> empty){
        Dispose();
        for(int i=0;i<Profiles.EnabledCount;i++){
            try{subscriptions.Add(new Subscription(i,Profiles.Homes[i],failed,changed,error){IdleChange=idle,Empty=empty});}
            catch(Exception){error(i);}
        }
    }
    public void Dispose(){
        foreach(var sub in subscriptions)sub.Dispose();
        subscriptions.Clear();
    }
    internal sealed class Subscription : IDisposable {
        readonly int profile;
        readonly string home,sessions;
        readonly Action<Relay.Chat> failed;
        readonly Action<int,bool,string> changed;
        readonly Action<int> error;
        readonly DateTimeOffset since=DateTimeOffset.UtcNow;
        readonly object gate=new object();
        readonly Dictionary<string,Cursor> cursors=new Dictionary<string,Cursor>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> seen=new HashSet<string>();
        FileSystemWatcher root,logs;
        volatile bool disposed;
        int recovering;
        internal Subscription(int index,string path,Action<Relay.Chat> failure,Action<int,bool,string> update,Action<int> unavailable){
            profile=index;home=path;sessions=Path.Combine(home,"sessions");
            failed=failure;changed=update;error=unavailable;
            try{Attach();}catch{Dispose();throw;}
        }
        void Attach(){
            lock(gate){
                if(disposed)return;
                root?.Dispose();logs?.Dispose();logs=null;
                // A newly enabled account may not have a home or sessions yet.
                string dir=home;
                while(!Directory.Exists(dir))dir=Path.GetDirectoryName(dir)??throw new DirectoryNotFoundException();
                bool ready=dir==home;
                string filter=ready?"*":home.Substring(dir.Length).TrimStart('\\').Split('\\')[0];
                root=new FileSystemWatcher(dir,filter){NotifyFilter=NotifyFilters.DirectoryName|
                    (ready?NotifyFilters.FileName|NotifyFilters.Size|NotifyFilters.LastWrite:0)};
                root.Created+=RootChanged;root.Renamed+=RootChanged;root.Deleted+=RootChanged;
                if(ready)root.Changed+=RootChanged;
                root.Error+=Lost;
                root.EnableRaisingEvents=true;
                if(!ready || !Directory.Exists(sessions))return;
                logs=new FileSystemWatcher(sessions,"rollout-*.jsonl"){
                    IncludeSubdirectories=true,InternalBufferSize=32768,
                    NotifyFilter=NotifyFilters.Size|NotifyFilters.LastWrite|NotifyFilters.FileName};
                logs.Created+=OnWrite;logs.Changed+=OnWrite;logs.Renamed+=OnWrite;
                logs.Error+=Lost;
                logs.EnableRaisingEvents=true;
            }
        }
        internal Action<int> IdleChange;
        internal Action<int,int> Empty;
        readonly Dictionary<int,DateTimeOffset> reported=new Dictionary<int,DateTimeOffset>();
        void Usage(Quota.Slot slot,DateTimeOffset time){
            if(slot==null || (slot.window_minutes!=300 && slot.window_minutes!=10080) || slot.Left!=0)return;
            lock(gate){
                if(reported.TryGetValue(slot.window_minutes,out var until) && until>time)return;
                reported[slot.window_minutes]=slot.Reset??time.AddMinutes(slot.window_minutes);
            }
            Empty?.Invoke(profile,slot.window_minutes);
        }
        void RootChanged(object sender,FileSystemEventArgs e){
            if(disposed)return;
            if(e.FullPath==sessions || sender is FileSystemWatcher watcher && watcher.Path!=home){
                Recover();return;
            }
            if(e.Name=="thread_history_1.sqlite" || e.Name=="thread_history_1.sqlite-wal"){
                IdleChange?.Invoke(profile);return;
            }
            if(e.Name=="queue_1.sqlite" || e.Name=="queue_1.sqlite-wal" ||
                (e.Name=="auth.json" && e.ChangeType!=WatcherChangeTypes.Changed))changed(profile,true,null);
        }
        void Lost(object sender,ErrorEventArgs args)=>Recover();
        // One reconciliation only on buffer overflow or creation of a watched
        // directory. Reattach first so concurrent writes are also delivered.
        void Recover(){
            if(Interlocked.Exchange(ref recovering,1)!=0)return;
            _=Task.Run(async()=>{
                try{
                    await Task.Delay(180).ConfigureAwait(false);
                    Attach();
                    if(disposed || logs==null)return;
                    if(File.Exists(Path.Combine(home,"state_5.sqlite")))
                        foreach(var c in RunningTasks.Chats(profile))if(c.idle && c.status=="failed" &&
                            c.ended>=since.ToUnixTimeSeconds())Schedule(c.path);
                    changed(profile,true,null);
                }catch(Exception){if(!disposed)error(profile);}
                finally{Interlocked.Exchange(ref recovering,0);}
            });
        }
        sealed class Cursor {
            internal long position;
            internal bool reading,dirty;
        }
        void OnWrite(object sender,FileSystemEventArgs e)=>Schedule(e.FullPath);
        void Schedule(string path){
            lock(gate){
                if(disposed)return;
                if(!cursors.TryGetValue(path,out var c)){
                    if(cursors.Count>=128){
                        var old=cursors.FirstOrDefault(p=>!p.Value.reading).Key;
                        if(old!=null)cursors.Remove(old);
                    }
                    cursors[path]=c=new Cursor();
                }
                if(c.reading){c.dirty=true;return;}
                c.reading=true;
                _=Task.Run(()=>Drain(path,c));
            }
        }
        async Task Drain(string path,Cursor c){
            int failures=0;
            while(!disposed){
                await Task.Delay(180).ConfigureAwait(false); // coalesce write bursts, never periodic
                lock(gate){if(disposed)return;c.dirty=false;}
                bool retry=false;
                try{Read(path,c);failures=0;}
                catch(FileNotFoundException){}
                catch(DirectoryNotFoundException){}
                catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException){
                    retry=++failures<3;
                    if(!retry && !disposed)error(profile);
                }
                lock(gate){
                    if(!c.dirty && !retry){c.reading=false;return;}
                }
            }
        }
        // Only complete lines advance the cursor. A split UTF-8 record is
        // re-read on its next write. Skip large tool output without parsing it.
        void Read(string path,Cursor c){
            const int limit=128*1024;
            using(var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete)){
                long end=file.Length;
                if(end==c.position)return;
                long start=c.position>end?0:c.position;
                if(start==0 && end>limit)start=end-limit;
                file.Position=start;
                var bytes=new byte[(int)Math.Min(limit,end-start)];
                while(file.Position<end && !disposed){
                    long at=file.Position;
                    int length=file.Read(bytes,0,(int)Math.Min(bytes.Length,end-at));
                    if(length==0)break;
                    int from=0;
                    while(from<length){
                        int stop=Array.IndexOf(bytes,(byte)10,from,length-from);
                        if(stop<0)break;
                        if(stop>from && stop-from<limit && Quota.EventHeader(bytes,from,stop-from)){
                            string line=Encoding.UTF8.GetString(bytes,from,stop-from);
                            if(line.Contains("\"event_msg\"") && (line.Contains("\"task_complete\"") ||
                                line.Contains("\"turn_aborted\"") || line.Contains("\"token_count\"") ||
                                line.Contains("\"task_started\"")))Event(path,line);
                        }
                        c.position=at+stop+1;
                        from=stop+1;
                    }
                    if(file.Position>=end)break;
                    if(from>0)file.Position=c.position;
                    else c.position=file.Position;
                }
            }
        }
        void Event(string path,string line){
            Quota.Entry record;
            try{record=new JavaScriptSerializer().Deserialize<Quota.Entry>(line.TrimStart('\uFEFF'));}
            catch(Exception){return;}
            var p=record?.payload;
            if(record?.type!="event_msg" || p==null || !DateTimeOffset.TryParse(record.timestamp,out var time) ||
                time<since || time>DateTimeOffset.UtcNow.AddMinutes(1) || disposed)return;
            if(p.type=="token_count" && p.rate_limits?.limit_id=="codex"){
                Usage(p.rate_limits.primary,time);
                Usage(p.rate_limits.secondary,time);
            }
            bool ended=p.type=="task_complete" || p.type=="turn_aborted";
            if(ended || p.type=="task_started" || p.rate_limits?.limit_id=="codex")changed(profile,ended,path);
            if(p.type!="task_complete" || p.error?.codex_error_info!="usage_limit_exceeded" ||
                string.IsNullOrWhiteSpace(p.turn_id))return;
            lock(gate)if(!seen.Add(path+"\0"+p.turn_id))return;
            _=Resolve(path,p.turn_id);
        }
        async Task Resolve(string path,string turn){
            // SQLite and the append-only journal are committed separately.
            // Only this specific failure gets a finite settlement window.
            foreach(int delay in new[]{0,120,420,1100,2400}){
                if(delay!=0)await Task.Delay(delay).ConfigureAwait(false);
                if(disposed)return;
                try{
                    var chat=RunningTasks.Chats(profile).SingleOrDefault(c=>
                        string.Equals(c.path,path,StringComparison.OrdinalIgnoreCase) && c.turn==turn);
                    if(chat==null || !chat.idle)continue;
                    if(chat.status=="failed" && !disposed)failed(chat);
                    return;
                }catch(Exception){/* Projection still unavailable. */}
            }
            if(!disposed)error(profile);
        }
        public void Dispose(){
            lock(gate){disposed=true;root?.Dispose();logs?.Dispose();}
        }
    }
}
