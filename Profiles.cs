using System;
using System.IO;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using System.Web.Script.Serialization;
using System.Globalization;
using System.Management;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

enum LimitFailure { None, Five, Week, Unclear }
sealed class Quota {
    public DateTimeOffset stamp;
    public Slot shortTerm, week;
    internal LimitFailure failure;
    internal LimitFailure FailedAt(long now){
        if(failure==LimitFailure.Five && shortTerm?.LeftAt(now)==0)return failure;
        if(failure==LimitFailure.Week && week?.LeftAt(now)==0)return failure;
        if(failure==LimitFailure.Unclear && Exhausted(now))return failure;
        return LimitFailure.None;
    }
    internal bool Exhausted(long now)=>shortTerm?.LeftAt(now)==0 || week?.LeftAt(now)==0;
    public class Slot {
        internal const int FiveHours=300;
        public double used_percent {get;set;} = double.NaN;
        public int window_minutes {get;set;}
        public long? resets_at {get;set;}
        internal bool LimitReached {get;private set;}
        internal Slot AsExhausted(){
            var copy=(Slot)MemberwiseClone();
            copy.LimitReached=true;
            return copy;
        }
        public DateTimeOffset? Reset => resets_at > 0 && resets_at < 253402300800 ? DateTimeOffset.FromUnixTimeSeconds(resets_at.Value).ToLocalTime() : (DateTimeOffset?)null;
        // Project each window independently without changing the saved usage.
        bool Expired(long now)=>resets_at>0 && resets_at<253402300800 && resets_at<=now;
        bool CanRefill=>window_minutes==300 || window_minutes==10080;
        internal bool EstimatedFull=>CanRefill && Expired(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        // Round up so an exhausted account never displays 0:00 before reset.
        internal int? RecoveryMinutes(long now){
            if(window_minutes!=FiveHours || LeftAt(now)!=0 || !Reset.HasValue)return null;
            long seconds=resets_at.Value-now;
            if(seconds<=0 || seconds>window_minutes*60)return null;
            return (int)((seconds+59)/60);
        }
        internal long NextUpdate(long now){
            if(!(resets_at>now))return long.MaxValue;
            long reset=resets_at.Value;
            // The countdown changes on the reset's second, not at :00.
            if(RecoveryMinutes(now) is int minutes)return reset-(minutes-1)*60;
            if(window_minutes==FiveHours && LeftAt(now)==0 && Reset.HasValue)return reset-FiveHours*60;
            return reset;
        }
        internal double? LeftAt(long now){
            if(Expired(now))return CanRefill?100:(double?)null;
            if(LimitReached)return 0;
            return used_percent>=0 && used_percent<=100?100-used_percent:(double?)null;
        }
        public double? Left=>LeftAt(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        public string Display=>Left is double left?left.ToString("0.#")+"%":"—";
    }
    public class Limits {
        public string limit_id {get;set;}
        public Slot primary {get;set;}
        public Slot secondary {get;set;}
        public Slot Get(int minutes) => new[]{primary,secondary}.FirstOrDefault(x=>x?.window_minutes == minutes);
    }
    public class Failure {
        public string codex_error_info {get;set;}
    }
    public class Payload : Failure {
        public string turn_id {get;set;}
        public string type {get;set;}
        public Limits rate_limits {get;set;}
        public Failure error {get;set;}
    }
    public class Entry {
        public string timestamp {get;set;}
        public string type {get;set;}
        public Payload payload {get;set;}
    }
    // Reverse scans end at the newest Codex usage sample. The same boundary
    // must survive an incremental read that contains no new usage sample.
    struct Outcome {
        internal DateTimeOffset? blocked;
        internal bool ended,previousTurn;
        internal void Visit(Payload p,DateTimeOffset time){
            if(p.type=="task_started" || (ended && p.type=="task_complete"))previousTurn=true;
            if(previousTurn || ended)return;
            ended=p.type=="task_complete";
            var error=ended?p.error:p.type=="error"?p:null;
            if(error?.codex_error_info=="usage_limit_exceeded")blocked=time;
            else if(ended)blocked=null;
        }
        internal Quota Finish(Quota q,bool priorBoundary){
            if(q==null)return null;
            if(previousTurn || priorBoundary)return ended || previousTurn ? q.WithFailure(LimitFailure.None) : q;
            q=ApplyLimit(q,blocked);
            if(!ended)return q;
            if(!blocked.HasValue || blocked.Value<q.stamp)return q.WithFailure(LimitFailure.None);
            var failed=blocked.Value;
            long time=failed.ToUnixTimeSeconds();
            bool Empty(Slot s)=>s?.LeftAt(time)==0 && s.Reset>failed;
            bool five=Empty(q.shortTerm),week=Empty(q.week);
            return q.WithFailure(five && week?LimitFailure.Unclear:
                five?LimitFailure.Five:week?LimitFailure.Week:LimitFailure.None);
        }
    }
    // Keep one immutable alternate for a matching failure in another file.
    // Refresh compares references and should not redraw an unchanged sector.
    Quota alternate;
    Quota WithFailure(LimitFailure cause){
        if(failure==cause)return this;
        if(alternate?.failure==cause)return alternate;
        return alternate=new Quota{stamp=stamp,shortTerm=shortTerm,week=week,failure=cause};
    }
    Quota WithRelatedFailure(Quota other){
        if(failure!=LimitFailure.None || other==null)return this;
        long time=stamp.ToUnixTimeSeconds();
        bool SameWindow(Slot a,Slot b)=>a?.LeftAt(time)==0 && b?.LeftAt(time)==0 &&
            a.resets_at>time && b.resets_at>time && Math.Abs(a.resets_at.Value-b.resets_at.Value)<=120;
        bool five=other.failure!=LimitFailure.Week && SameWindow(shortTerm,other.shortTerm);
        bool weekly=other.failure!=LimitFailure.Five && SameWindow(week,other.week);
        return five || weekly?WithFailure(other.failure):this;
    }
    static Quota Parse(string line,ref Outcome outcome) {
        try {
            var e = new JavaScriptSerializer().Deserialize<Entry>(line);
            var p=e?.payload;
            DateTimeOffset t;
            if(e?.type!="event_msg" || p==null || !DateTimeOffset.TryParse(e.timestamp,out t))return null;
            if(p.type!="token_count"){outcome.Visit(p,t.ToLocalTime());return null;}
            var l=p.rate_limits;
            if(l?.limit_id!="codex")return null;
            var q=new Quota { stamp=t.ToLocalTime(), shortTerm=l.Get(300), week=l.Get(10080) };
            return q.week==null && q.shortTerm==null ? null : q;
        } catch (Exception) { return null; }
    }
    // The final usage sample can still say 99% just before a limit error.
    // Only correct the unambiguous window in the same rollout, and never
    // mutate a published sample (the wheel compares references on refresh).
    static Quota ApplyLimit(Quota q,DateTimeOffset? blocked){
        if(q==null || !blocked.HasValue || blocked.Value<q.stamp ||
           blocked.Value-q.stamp>TimeSpan.FromMinutes(1))return q;
        long now=blocked.Value.ToUnixTimeSeconds();
        if(q.Exhausted(now))return q;
        bool NearLimit(Slot s)=>s?.Reset>blocked && s.used_percent>=99 && s.used_percent<100;
        bool five=NearLimit(q.shortTerm),weekly=NearLimit(q.week);
        if(five==weekly)return q;
        return new Quota{stamp=blocked.Value,shortTerm=five?q.shortTerm.AsExhausted():q.shortTerm,
            week=weekly?q.week.AsExhausted():q.week};
    }
    // A writer can keep a file open for hours. Directory timestamps and
    // enumerated sizes may lag live appends, so check the open handle.
    sealed class Sample {
        internal long length,modified,created,boundary;
        internal DateTime checkedAt;
        internal Quota quota;
        internal bool previousTurn;
    }
    static readonly Dictionary<string,Sample> samples=new Dictionary<string,Sample>(StringComparer.OrdinalIgnoreCase);
    static Quota LatestInFile(string path,byte[] chunk){
        using(var f=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete)){
            long size=f.Length;
            long modified=File.GetLastWriteTimeUtc(path).Ticks;
            Sample old;
            var now=DateTime.UtcNow;
            bool recent=samples.TryGetValue(path,out old) && now-old.checkedAt<TimeSpan.FromSeconds(45);
            if(recent && size==old.length && modified==old.modified)return old.quota;
            long created=File.GetCreationTimeUtc(path).Ticks;
            // Re-read the unfinished last line on append. A truncated, replaced
            // or periodically rechecked file always gets a full reverse scan.
            // If an error rounded 1% down to zero, the final outcome must
            // be evaluated against the original percentage on the next write.
            bool append=recent && size>old.length && created==old.created && old.boundary==old.length &&
                old.quota?.shortTerm?.LimitReached!=true && old.quota?.week?.LimitReached!=true;
            long floor=append?old.boundary:0;
            var sample=new Sample{length=size,modified=modified,created=created,boundary=floor,
                checkedAt=append?old.checkedAt:now,previousTurn=append && old.previousTurn};
            sample.quota=Tail(f,size,chunk,sample,append?old.quota:null);
            if(samples.Count>=4096)samples.Clear();
            samples[path]=sample;
            return sample.quota;
        }
    }
    // Traverse complete lines backwards. Huge non-event lines are skipped
    // without materializing them. Only decode candidate event metadata.
    static readonly byte[] eventHeader=Encoding.ASCII.GetBytes("\"event_msg\"");
    internal static bool EventHeader(byte[] bytes,int start,int len)=>Candidate(bytes,start,len,null,eventHeader);
    static readonly byte[] token=Encoding.ASCII.GetBytes("\"token_count\"");
    static readonly byte[] started=Encoding.ASCII.GetBytes("\"task_started\"");
    static readonly byte[] complete=Encoding.ASCII.GetBytes("\"task_complete\"");
    static readonly byte[] error=Encoding.ASCII.GetBytes("\"error\"");
    static bool Candidate(byte[] chunk,int start,int len,byte[] carry,byte[] marker){
        int total=Math.Min(150,len+(carry?.Length??0));
        for(int i=0;i<=total-marker.Length;i++){
            int j=0;
            while(j<marker.Length && (i+j<len?chunk[start+i+j]:carry[i+j-len])==marker[j])j++;
            if(j==marker.Length)return true;
        }
        return false;
    }
    static Quota Tail(FileStream f,long end,byte[] chunk,Sample sample,Quota previous) {
        var outcome=new Outcome();
        byte[] carry=null;
        bool tooLong=false;
        long floor=sample.boundary;
        while(end>floor) {
            int n=(int)Math.Min(chunk.Length,end-floor);
            end-=n;
            f.Position=end;
            int got=0;
            while(got<n){
                int k=f.Read(chunk,got,n-got);
                if(k==0)throw new EndOfStreamException();
                got+=k;
            }
            int last=n;
            while(last>0){
                int sep=Array.LastIndexOf(chunk,(byte)10,last-1,last);
                if(sample.boundary==floor && sep>=0)sample.boundary=end+sep+1;
                int start=sep+1;
                int len=last-start;
                int total=len+(carry?.Length??0);
                if(sep<0 && end>floor){
                    if(total>32768)tooLong=true;
                    if(!tooLong){
                        var joined=new byte[total];
                        Buffer.BlockCopy(chunk,0,joined,0,len);
                        if(carry!=null)Buffer.BlockCopy(carry,0,joined,len,carry.Length);
                        carry=joined;
                    }
                    break;
                }
                if(!tooLong && total>0 && total<=32768 &&
                   (len==0?carry[0]:chunk[start])==(byte)'{' &&
                   (Candidate(chunk,start,len,carry,token) || Candidate(chunk,start,len,carry,complete) ||
                    Candidate(chunk,start,len,carry,error) || Candidate(chunk,start,len,carry,started))){
                    string line=Encoding.UTF8.GetString(chunk,start,len);
                    if(carry!=null)line+=Encoding.UTF8.GetString(carry);
                    var q=Parse(line,ref outcome);
                    if(q!=null){
                        sample.previousTurn=outcome.previousTurn || outcome.ended;
                        return outcome.Finish(q,false);
                    }
                }
                carry=null;tooLong=false;last=sep;
            }
        }
        var result=outcome.Finish(previous,sample.previousTurn);
        sample.previousTurn|=outcome.previousTurn || outcome.ended;
        return result;
    }
    internal static Quota ChangedFile(string path,Quota previous){
        lock(samples){
            var q=LatestInFile(path,new byte[32768]);
            if(q==null || previous==null)return q??previous;
            return q.stamp>=previous.stamp?q.WithRelatedFailure(previous):previous.WithRelatedFailure(q);
        }
    }
    public static Quota Read(string home)=>Read(home,false);
    internal static Quota Read(string home,bool strict){
        lock(samples)return ReadCore(home,strict);
    }
    static Quota ReadCore(string home,bool strict) {
        Quota best=null,lastFailure=null;
        byte[] chunk=new byte[32768];
        foreach(var folder in new[]{"sessions","archived_sessions"}){
            string path=Path.Combine(home,folder);
            if(!Directory.Exists(path))continue;
            try {
                foreach(string file in Directory.EnumerateFiles(path,"rollout-*.jsonl",SearchOption.AllDirectories)){
                    try{
                        var q=LatestInFile(file,chunk);
                        if(q==null)continue;
                        if(best==null || q.stamp>best.stamp)best=q;
                        if(q.failure!=LimitFailure.None && (lastFailure==null || q.stamp>lastFailure.stamp))lastFailure=q;
                    }catch(IOException) when(!strict){}catch(UnauthorizedAccessException) when(!strict){}
                }
            }catch(IOException) when(!strict){}catch(UnauthorizedAccessException) when(!strict){}
        }
        return best?.WithRelatedFailure(lastFailure);
    }
}
// Published maps are immutable. A PID alone is not a stable window identity.
sealed class ProfileMap : Dictionary<int,int> {
    readonly Dictionary<int,long> starts=new Dictionary<int,long>();
    readonly Stopwatch age=Stopwatch.StartNew();
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access,bool inherit,int id);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(IntPtr process,out long created,out long exit,out long kernel,out long user);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(IntPtr process,out uint code);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr process,int flags,StringBuilder path,ref int size);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    static long Started(int pid,bool checkName=false){
        IntPtr p=OpenProcess(0x1000,false,pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if(p==IntPtr.Zero)return 0;
        try{
            long start,exit,kernel,user;
            if(!GetProcessTimes(p,out start,out exit,out kernel,out user) || !GetExitCodeProcess(p,out uint code) || code!=259)return 0;
            if(checkName){
                int n=1024;
                var path=new StringBuilder(n);
                if(!QueryFullProcessImageName(p,0,path,ref n) ||
                   !path.ToString().EndsWith(@"\ChatGPT.exe",StringComparison.OrdinalIgnoreCase))return 0;
            }
            return start;
        }finally{CloseHandle(p);}
    }
    internal static bool IsChatGPT(int pid)=>Started(pid,true)!=0;
    internal void Remember(int pid,int index){
        long start=Started(pid,true);
        if(start==0)return;
        starts[pid]=start;
        this[pid]=index;
    }
    internal bool Live(int pid)=>starts.TryGetValue(pid,out long start) && start==Started(pid);
    internal bool Fresh=>age.ElapsedMilliseconds<4000 && Keys.All(Live);
    internal long[] StartSeconds(){
        var times=Enumerable.Repeat(long.MaxValue,Profiles.Count).ToArray();
        foreach(var entry in this){
            if(!Live(entry.Key))continue;
            var t=DateTimeOffset.FromFileTime(starts[entry.Key]).ToUnixTimeSeconds();
            times[entry.Value]=Math.Min(times[entry.Value],t);
        }
        return times;
    }
}
static partial class Profiles {
    static string Local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    static string User=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static string Root=Path.Combine(Local,@"Packages\OpenAI.Codex_2p2nqsd0c76g0\LocalCache\Local\GPTWheelProfiles");
    // Keep process identities stable even when a running profile is hidden.
    public const int Count=19;
    internal const int DefaultNumbered=4;
    internal static readonly string CountFile=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"profile-count.mode");
    internal static volatile int EnabledCount=DefaultNumbered+1; // includes the default desktop
    internal static int ReadNumbered(string path){
        try{
            if(int.TryParse(File.ReadAllText(path),NumberStyles.Integer,CultureInfo.InvariantCulture,out int n)
                && n>=1 && n<Count)return n;
        }catch(IOException){}catch(UnauthorizedAccessException){}
        return DefaultNumbered;
    }
    internal static void SaveNumbered(string path,int n){
        if(n<1 || n>=Count)throw new ArgumentOutOfRangeException(nameof(n));
        File.WriteAllText(path,n.ToString(CultureInfo.InvariantCulture));
    }
    internal static Quota[] ReadQuotas(){
        var data=new Quota[Count];
        int count=EnabledCount;
        for(int i=0;i<count;i++)data[i]=Quota.Read(Homes[i]);
        return data;
    }
    public static readonly string[] Names=Enumerable.Range(0,Count)
        .Select(i=>i==0?"默认":"窗口 "+i.ToString("D2")).ToArray();
    public static readonly string[] Homes=Enumerable.Range(0,Count)
        .Select(i=>i==0?Path.Combine(User,".codex"):Path.Combine(Root,"Account-"+i.ToString("D2"),"codex")).ToArray();
    public static int Identify(string cmd,string exe) {
        if(string.IsNullOrWhiteSpace(cmd) || cmd.Contains("--type="))return -1;
        var m=System.Text.RegularExpressions.Regex.Match(cmd,"--user-data-dir(?:=|\\s+)(?:\"([^\"]+)\"|(\\S+))",System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if(!m.Success)return !cmd.Contains("--user-data-dir") && exe!=null && exe.IndexOf(@"\WindowsApps\OpenAI.Codex_",StringComparison.OrdinalIgnoreCase)>=0 ? 0:-1;
        var dir=(m.Groups[1].Value+m.Groups[2].Value).TrimEnd('\\');
        for(int i=1;i<Count;i++){
            var suffix="Account-"+i.ToString("D2")+@"\desktop-data";
            if(dir.Equals(Path.Combine(Root,suffix),StringComparison.OrdinalIgnoreCase))return i;
        }
        return -1;
    }
    public static ProfileMap Processes() {
        var map=new ProfileMap();
        using(var search=new ManagementObjectSearcher("SELECT ProcessId,CommandLine,ExecutablePath FROM Win32_Process WHERE Name='ChatGPT.exe'")){
            search.Options.Timeout=TimeSpan.FromSeconds(2);
            using(var rows=search.Get())
            foreach(ManagementObject p in rows)using(p) {
                int i=Identify((string)p["CommandLine"],(string)p["ExecutablePath"]);
                if(i>=0)map.Remember(Convert.ToInt32(p["ProcessId"]),i);
            }
        }
        return map;
    }
    // Share an in-flight query between the wheel, focus watcher and badges.
    // A stalled WMI provider must not lock out future wheel interactions.
    static readonly object queryLock=new object();
    static Task<ProfileMap> query;
    static ProfileMap cached;
    public static async Task<ProfileMap> ProcessesAsync(int requested=-1,bool force=false){
        Task<ProfileMap> pending;
        lock(queryLock){
            // A known, still-live target can be switched while discovery runs.
            if(!force && cached!=null && ((requested<0 && cached.Fresh) ||
                (requested>=0 && cached.Any(p=>p.Value==requested && cached.Live(p.Key)))))return cached;
            if(query==null || query.IsCompleted)query=Task.Run(()=>{
                var fresh=Processes();
                lock(queryLock)cached=fresh;
                return fresh;
            });
            pending=query;
        }
        if(await Task.WhenAny(pending,Task.Delay(2500)).ConfigureAwait(false)!=pending)
            throw new TimeoutException("读取窗口列表超时，请稍后再试。");
        return await pending.ConfigureAwait(false);
    }
    [DllImport("dwmapi.dll")]
    static extern int DwmGetWindowAttribute(IntPtr hwnd,int attr,out int value,int size);
    internal static bool Displayed(IntPtr h){
        if(h==IntPtr.Zero || !Native.IsWindowVisible(h) || Native.IsIconic(h))return false;
        int cloaked;
        return DwmGetWindowAttribute(h,14,out cloaked,sizeof(int))!=0 || cloaked==0;
    }
    // A visible window behind another application is still in the background.
    internal static int DisplayedIndex(IntPtr front,int pid,ProfileMap map,Func<int,bool> live,Func<IntPtr,bool> main){
        return front!=IntPtr.Zero && map.TryGetValue(pid,out int index) && live(pid) && main(front)?index:-1;
    }
    public static int DisplayedIndex(IntPtr foreground,ProfileMap map){
        if(foreground==IntPtr.Zero)return -1;
        Native.GetWindowThreadProcessId(foreground,out int pid);
        return DisplayedIndex(foreground,pid,map,map.Live,h=>Displayed(h) && MainWindow(h,new StringBuilder(80)));
    }
    static bool MainWindow(IntPtr h,StringBuilder name){
        return Native.GetWindow(h,4)==IntPtr.Zero && Native.GetClassName(h,name,80)!=0 &&
            name.ToString()=="Chrome_WidgetWin_1" && Native.GetWindowTextLength(h)>0 && (Native.GetWindowLong(h,-20)&128)==0;
    }
    public static IntPtr[] Windows(ProfileMap map,Action<IntPtr,int> visit=null) {
        var result=new IntPtr[Count];
        if(map.Count==0)return result;
        var name=new StringBuilder(80);
        Native.EnumWindows((h,l)=>{
            int id,index;
            Native.GetWindowThreadProcessId(h,out id);
            if(!map.TryGetValue(id,out index) || !MainWindow(h,name) || !map.Live(id))return true;
            visit?.Invoke(h,index);
            var previous=result[index];
            if(previous==IntPtr.Zero || (!Displayed(previous) && (Displayed(h) ||
               (!Native.IsWindowVisible(previous) && Native.IsWindowVisible(h)))))result[index]=h;
            return true;
        },IntPtr.Zero);
        return result;
    }
}
static class Native {
    public delegate bool Visitor(IntPtr hwnd,IntPtr state);
    [DllImport("user32.dll")] public static extern bool EnumWindows(Visitor visitor,IntPtr data);
    [DllImport("user32.dll")] public static extern int GetWindowThreadProcessId(IntPtr hwnd,out int pid);
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h,int rel);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr h,StringBuilder cls,int size);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] public static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h,int index);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ShowWindowAsync(IntPtr h,int cmd);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h,int msg,IntPtr w,IntPtr l);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h,int id,int mod,int key);
    [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h,int id);
    [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int key);
}
