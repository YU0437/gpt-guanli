using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

// Query metadata only. Each handle is read-only and is closed after the snapshot.
static partial class RunningTasks {
    const string Library="winsqlite3.dll";
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_open_v2(byte[] name,out IntPtr db,int flags,IntPtr vfs);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_busy_timeout(IntPtr db,int ms);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_prepare_v2(IntPtr db,byte[] query,int bytes,out IntPtr statement,IntPtr tail);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_step(IntPtr statement);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_bind_text(IntPtr statement,int index,byte[] text,int bytes,IntPtr destructor);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_reset(IntPtr statement);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_column_type(IntPtr statement,int column);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] static extern IntPtr sqlite3_column_text16(IntPtr statement,int column);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] static extern long sqlite3_column_int64(IntPtr statement,int column);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_finalize(IntPtr statement);
    [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_close(IntPtr db);
    static byte[] Utf(string s)=>Encoding.UTF8.GetBytes(s+"\0");

    static void Read(string path,string sql,Action<IntPtr> query){
        IntPtr db=IntPtr.Zero,stmt=IntPtr.Zero;
        try{
            if(sqlite3_open_v2(Utf(path),out db,1,IntPtr.Zero)!=0)throw new IOException("状态文件暂不可用");
            sqlite3_busy_timeout(db,45);
            if(sqlite3_prepare_v2(db,Utf(sql),-1,out stmt,IntPtr.Zero)!=0)throw new IOException("无法识别任务状态表");
            query(stmt);
        } finally {
            if(stmt!=IntPtr.Zero)sqlite3_finalize(stmt);
            if(db!=IntPtr.Zero)sqlite3_close(db);
        }
    }
    static bool Row(IntPtr stmt){
        int rc=sqlite3_step(stmt);
        if(rc==100)return true;
        if(rc==101)return false;
        throw new IOException("任务状态暂不可用");
    }
    internal sealed class Status {
        public readonly int[] Running=new int[Profiles.Count];
        public readonly bool[] Unread=new bool[Profiles.Count];
        public readonly bool[] Failed=new bool[Profiles.Count];
        public readonly bool[] Busy=new bool[Profiles.Count];
        public void Retain(Status previous,int i){
            if(Running[i]>=0 || previous==null)return;
            Running[i]=previous.Running[i];
            Unread[i]=previous.Unread[i];
            Failed[i]=previous.Failed[i];
        }
    }
    const string Turns=@"SELECT turn_id,status,started_at,completed_at FROM thread_turns
        WHERE thread_id=?1 ORDER BY rollout_ordinal DESC";
    const string UserThreads=@"SELECT t.id, r.first_unread_turn, r.last_published_turn, t.rollout_path
        FROM threads t LEFT JOIN thread_read_receipts r ON t.id=r.thread_id
        WHERE t.archived=0 AND (t.thread_source='user' OR t.thread_source IS NULL) AND t.agent_role IS NULL";
    static string Field(IntPtr row,int col)=>Marshal.PtrToStringUni(sqlite3_column_text16(row,col));
    // The sidebar ID can survive a fork or a replacement rollout. The current
    // rollout names the history stream, the sidebar still owns its read receipt.
    internal static string StreamId(string id,string path){
        if(string.IsNullOrEmpty(path))return id;
        int start=path.Length-42;
        if(start<1 || (path[start-1]!='-' && path[start-1]!='_') ||
           !path.EndsWith(".jsonl",StringComparison.OrdinalIgnoreCase))return id;
        int file=path.LastIndexOfAny(new[]{'\\','/'})+1;
        if(start-file<8 || string.Compare(path,file,"rollout-",0,8,StringComparison.OrdinalIgnoreCase)!=0)return id;
        string key=path.Substring(start,36);
        return Guid.TryParseExact(key,"D",out var guid)?guid.ToString("D"):id;
    }
    internal sealed class Receipt {
        internal string id,stream,first,last;
        bool needLatest=true,inRange;
        internal bool Visit(string turn,string state,long started,bool ended,long since,Status result,int i){
            // A queued follow-up may precede the running turn in reverse order.
            if(needLatest){
                needLatest=state=="queued";
                if(!ended && state=="inProgress" && started>=since)result.Running[i]++;
                if(!ended && (state=="inProgress" || needLatest))result.Busy[i]=true;
            }
            if(string.IsNullOrEmpty(first))return needLatest;
            if(turn==last || turn==first)inRange=true;
            if(inRange && ended){
                if(state=="completed")result.Unread[i]=true;
                if(state=="failed")result.Failed[i]=true;
            }
            if(turn==first || (result.Unread[i] && result.Failed[i]))first=null;
            return needLatest || first!=null;
        }
    }
    static bool Scan(IntPtr row,string key,Receipt receipt,long since,Status result,int i){
        if(sqlite3_reset(row)!=0 || sqlite3_bind_text(row,1,Utf(key),-1,new IntPtr(-1))!=0)
            throw new IOException("无法读取会话");
        if(!Row(row))return false;
        do{
            if(!receipt.Visit(Field(row,0),Field(row,1),sqlite3_column_int64(row,2),
                sqlite3_column_type(row,3)!=5,since,result,i))break;
        }while(Row(row));
        return true;
    }
    internal static void ReadProfile(string home,long since,Status result,int i){
        string history=Path.Combine(home,"thread_history_1.sqlite");
        if(!File.Exists(history))throw new IOException("任务记录暂不可用");
        var threads=new List<Receipt>();
        Read(Path.Combine(home,"state_5.sqlite"),UserThreads,row=>{
            while(Row(row)){
                string id=Field(row,0);
                threads.Add(new Receipt{id=id,stream=StreamId(id,Field(row,3)),first=Field(row,1),last=Field(row,2)});
            }
        });
        var seen=new HashSet<string>(StringComparer.Ordinal);
        Read(history,Turns,row=>{
            foreach(var t in threads){
                bool fresh=seen.Add(t.stream);
                if(!fresh && string.IsNullOrEmpty(t.first))continue;
                if(Scan(row,t.stream,t,fresh?since:long.MaxValue,result,i))continue;
                if(t.stream!=t.id && Scan(row,t.id,t,seen.Add(t.id)?since:long.MaxValue,result,i))continue;
                result.Busy[i]=true; // Not yet projected. Never treat as safely idle.
            }
        });
    }
    // Relay must not take a slot from a queued follow-up. Newer clients keep
    // this queue separately from the projected turn history.
    internal static bool Queued(string home,Relay.Chat chat=null){
        string path=Path.Combine(home,"queue_1.sqlite");
        try{File.GetAttributes(path);}catch(FileNotFoundException){return false;}
        bool queued=false;
        Read(path,"SELECT 1 FROM queued_items"+(chat==null?"":" WHERE thread_id IN (?1,?2)")+" LIMIT 1",row=>{
            if(chat!=null && (sqlite3_bind_text(row,1,Utf(chat.id),-1,new IntPtr(-1))!=0 ||
                sqlite3_bind_text(row,2,Utf(StreamId(chat.id,chat.path)),-1,new IntPtr(-1))!=0))
                throw new IOException("无法核实排队消息。");
            queued=Row(row);
        });
        return queued;
    }
    internal static bool Terminal(string state)=>state=="completed" || state=="failed" ||
        state=="interrupted" || state=="cancelled";
    internal static bool IdleForRelay(string home){
        // Verify projections even when a thread was filtered out of the local
        // chat picker (e.g. an unavailable working directory or remote path).
        var threads=new List<Receipt>();
        Read(Path.Combine(home,"state_5.sqlite"),
            @"SELECT id,rollout_path FROM threads WHERE archived=0 AND
              (thread_source='user' OR thread_source IS NULL) AND agent_role IS NULL",row=>{
            while(Row(row)){
                string id=Field(row,0);
                if(string.IsNullOrEmpty(id))throw new IOException("无法识别接手会话。");
                threads.Add(new Receipt{id=id,stream=StreamId(id,Field(row,1))});
            }
        });
        if(Queued(home))return false;
        string history=Path.Combine(home,"thread_history_1.sqlite");
        if(threads.Count==0){
            try{File.GetAttributes(history);}
            catch(FileNotFoundException){
                bool empty=false;
                Read(Path.Combine(home,"state_5.sqlite"),"SELECT 1 FROM threads LIMIT 1",row=>empty=!Row(row));
                return empty && !File.Exists(history) && !Queued(home);
            }
        }
        bool idle=true;
        // Include child tasks, background work and streams outside the sidebar.
        // A superseded stale record is harmless. The newest one must have ended.
        Read(history,@"SELECT 1 FROM thread_turns t
            WHERE (t.completed_at IS NULL OR t.status IS NULL OR
                t.status NOT IN ('completed','failed','interrupted','cancelled'))
              AND NOT EXISTS (SELECT 1 FROM thread_turns n WHERE n.thread_id=t.thread_id
                  AND n.rollout_ordinal>t.rollout_ordinal) LIMIT 1",row=>idle=!Row(row));
        if(!idle)return false;
        Read(history,Turns,row=>{
            bool? Known(string key){
                if(sqlite3_reset(row)!=0 || sqlite3_bind_text(row,1,Utf(key),-1,new IntPtr(-1))!=0)
                    throw new IOException("无法核实接手会话。");
                if(!Row(row))return null;
                return Terminal(Field(row,1)) && sqlite3_column_type(row,3)!=5;
            }
            foreach(var t in threads){
                var projected=Known(t.stream);
                if(!projected.HasValue && t.stream!=t.id)projected=Known(t.id);
                if(projected!=true){idle=false;break;}
            }
        });
        return idle && !Queued(home);
    }
    // Every handoff has a new random filename. A matching first message in
    // the intended project is stronger evidence of delivery than Invoke().
    internal static bool Received(string home,string dir,string prompt,string thread=null,RelayModel model=null){
        bool found=false;
        Read(Path.Combine(home,"state_5.sqlite"),
            "SELECT cwd"+(model==null?"":",id,model_provider,model,reasoning_effort")+
            " FROM threads WHERE first_user_message=?1 AND archived=0 AND agent_role IS NULL LIMIT 2",row=>{
            if(sqlite3_bind_text(row,1,Utf(prompt),-1,new IntPtr(-1))!=0)throw new IOException("无法核实接力结果。");
            if(Row(row)){
                string local=Relay.Local(Field(row,0));
                found=local!=null && Relay.SameDirectory(local,dir) &&
                    (model==null || (thread==Field(row,1) && Field(row,2)=="openai" && Field(row,3)==model.id &&
                    (model.effort==null || Field(row,4)==model.effort))) && !Row(row);
            }
        });
        return found;
    }
    internal static bool CanReceive(int i){
        if(i<0 || i>=Profiles.EnabledCount || i==Profiles.LoginTarget || RelayWorker.Busy(i))return false;
        try{return IdleForRelay(Profiles.Homes[i]);}
        catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException){return false;}
    }
    // Busy also covers queued work and missing projections. Manual exit only
    // blocks live turns. Query all streams, including work outside the sidebar.
    internal static bool IdleForExit(string home,long since){
        if(since==long.MaxValue)return false;
        string history=Path.Combine(home,"thread_history_1.sqlite");
        bool idle=false;
        if(!File.Exists(history)){
            // A new profile has no history until its first session. Recheck
            // for concurrent creation and refuse to guess if threads exist.
            Read(Path.Combine(home,"state_5.sqlite"),"SELECT 1 FROM threads LIMIT 1",row=>idle=!Row(row));
            if(!File.Exists(history)){
                if(!idle)throw new IOException("无法核实任务状态，请稍后再试。");
                return true;
            }
        }
        // A queued follow-up must not supersede the running turn.
        Read(history,
            @"SELECT 1 FROM thread_turns t WHERE t.completed_at IS NULL
              AND t.status='inProgress'
              AND (t.started_at IS NULL OR t.started_at >= "+since.ToString(System.Globalization.CultureInfo.InvariantCulture)+@")
              AND NOT EXISTS (SELECT 1 FROM thread_turns n WHERE n.thread_id=t.thread_id
                              AND n.rollout_ordinal>t.rollout_ordinal AND n.status<>'queued') LIMIT 1",
            row=>idle=!Row(row));
        return idle;
    }
    internal static Status Snapshot(ProfileMap processes){
        var status=new Status();
        var starts=processes.StartSeconds();
        int count=Profiles.EnabledCount;
        for(int i=count;i<Profiles.Count;i++)status.Busy[i]=true;
        for(int i=0;i<count;i++){
            try { ReadProfile(Profiles.Homes[i],starts[i],status,i); }
            catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException){
                bool unused=starts[i]==long.MaxValue && !Directory.Exists(Profiles.Homes[i]);
                status.Running[i]=unused?0:-1;status.Busy[i]=true;
                status.Unread[i]=status.Failed[i]=false;
            }
        }
        return status;
    }
}
