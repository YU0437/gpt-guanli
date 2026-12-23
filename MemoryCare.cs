using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Threading;

// Never touch the browser, GPU, executor or tool processes. Only Windows
// working-set residency is affected. Pages can be faulted back in on demand.
sealed class MemoryCare : IDisposable {
    [StructLayout(LayoutKind.Sequential)]
    struct Memory {
        public uint size,load;
        public ulong total,available,pageTotal,pageAvailable,virtualTotal,virtualAvailable,extended;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Counters {
        public uint size,faults;
        public UIntPtr peak,working,p1,p2,p3,p4,p5,p6;
    }
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref Memory m);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint rights,bool inherit,int pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(IntPtr p,out long created,out long exit,out long kernel,out long user);
    [DllImport("kernel32.dll")] static extern bool K32EmptyWorkingSet(IntPtr h);
    [DllImport("kernel32.dll")] static extern bool K32GetProcessMemoryInfo(IntPtr h,out Counters info,uint size);
    static long Size(IntPtr h)=>K32GetProcessMemoryInfo(h,out var c,(uint)Marshal.SizeOf(typeof(Counters)))?(long)c.working.ToUInt64():0;
    internal static bool Pressure(){
        var m=new Memory{size=(uint)Marshal.SizeOf(typeof(Memory))};
        return GlobalMemoryStatusEx(ref m) && m.available<Math.Min(2048UL<<20,m.total/8);
    }
    readonly DispatcherTimer timer=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromMinutes(1)};
    readonly string optOut=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"no-memory-care.mode");
    readonly Stopwatch clock=Stopwatch.StartNew();
    readonly long[] lastActive=new long[Profiles.Count],nextAllowed=new long[Profiles.Count];
    readonly Func<ProfileMap> current;
    readonly Func<bool> selecting;
    readonly Action<string> notice;
    bool busy,disposed;
    public bool Enabled=>timer.IsEnabled;
    public MemoryCare(Func<ProfileMap> profiles,Func<bool> selecting,Action<string> notify){
        current=profiles;this.selecting=selecting;notice=notify;
        timer.Tick+=(s,e)=>Tick();
        if(!File.Exists(optOut))timer.Start();
    }
    public void Set(bool on){
        if(on){File.Delete(optOut);for(int i=0;i<Profiles.Count;i++)Touch(i);timer.Start();}
        else{File.WriteAllText(optOut,"1");timer.Stop();}
    }
    public void Touch(int i){lastActive[i]=clock.ElapsedMilliseconds;}
    internal static bool Idle(IntPtr h,int pid){
        if(h==IntPtr.Zero || !WindowHealth.SameWindow(h,pid) || !WindowHealth.IsWindowEnabled(h) ||
            (Native.IsWindowVisible(h) && !Native.IsIconic(h)))return false;
        Native.GetWindowThreadProcessId(Native.GetForegroundWindow(),out int foreground);
        return pid!=foreground;
    }
    void Tick(){
        var map=current();
        var windows=Profiles.Windows(map);
        for(int i=0;i<Profiles.Count;i++){
            if(windows[i]==IntPtr.Zero || (Native.IsWindowVisible(windows[i]) && !Native.IsIconic(windows[i])))Touch(i);
        }
        if(!busy && !selecting() && Pressure())Run(false);
    }
    internal static bool Allowed(bool manual,bool pressure,long idleMs,bool busy,int count,bool cooling){
        return !busy && count==0 && !cooling && (manual || (pressure && idleMs>=600000));
    }
    static (int pid,long size) Renderer(int pid){
        int best=0;
        long bytes=0;
        using(var query=new ManagementObjectSearcher("SELECT ProcessId,WorkingSetSize,CommandLine FROM Win32_Process WHERE Name='ChatGPT.exe' AND ParentProcessId="+pid)){
            query.Options.Timeout=TimeSpan.FromSeconds(2);
            using(var rows=query.Get())
            foreach(ManagementObject row in rows)using(row){
                if(!((string)row["CommandLine"]??"").Contains("--type=renderer"))continue;
                long n=Convert.ToInt64(row["WorkingSetSize"]);
                if(n>bytes){bytes=n;best=Convert.ToInt32(row["ProcessId"]);}
            }
        }
        return (best,bytes);
    }
    const long Minimum=96L<<20;
    internal static async Task<long> Trim(ProfileMap map,int i,IntPtr h,int pid,Func<bool> permitted){
        bool safe()=>permitted() && map.Live(pid) && map[pid]==i && Idle(h,pid) && Profiles.Windows(map)[i]==h;
        if(!safe())return 0;
        long beforeQuery=DateTime.UtcNow.ToFileTimeUtc();
        var child=await Task.Run(()=>Renderer(pid));
        if(child.size<Minimum || !safe())return 0;
        IntPtr p=OpenProcess(0x1000|0x100,false,child.pid);
        if(p==IntPtr.Zero)return 0;
        try{
            if(!ProfileMap.IsChatGPT(child.pid) ||
               !GetProcessTimes(p,out long created,out _,out long kernel,out long user) || created>beforeQuery)return 0;
            await Task.Delay(350);
            var state=await Task.Run(()=>{
                var status=new RunningTasks.Status();
                RunningTasks.ReadProfile(Profiles.Homes[i],map.StartSeconds()[i],status,i);
                return status;
            });
            if(state.Busy[i] || state.Running[i]!=0 || !safe())return 0;
            if(!GetProcessTimes(p,out _,out _,out long k,out long u) ||
                k+u-kernel-user>TimeSpan.TicksPerMillisecond*32)return 0;
            long before=Size(p);
            if(before<Minimum || !safe())return 0;
            if(!await Task.Run(()=>Idle(h,pid) && map.Live(pid) && K32EmptyWorkingSet(p)))return 0;
            await Task.Delay(250);
            long after=Size(p);
            return after>0?Math.Max(0,before-after):0;
        }finally{CloseHandle(p);}
    }
    public async void Run(bool manual){
        if(busy){if(manual)notice("正在检查后台窗口，请稍候。");return;}
        busy=true;
        int n=0;
        long delta=0;
        try{
            var map=await Profiles.ProcessesAsync();
            var state=await Task.Run(()=>RunningTasks.Snapshot(map));
            var windows=Profiles.Windows(map);
            foreach(var entry in map.OrderBy(p=>lastActive[p.Value])){
                int i=entry.Value;
                if(state.Busy[i] || state.Running[i]!=0){Touch(i);continue;}
                bool permit()=>i<Profiles.EnabledCount && !disposed && !selecting() && (manual || Enabled) &&
                    Allowed(manual,Pressure(),clock.ElapsedMilliseconds-lastActive[i],state.Busy[i],
                        state.Running[i],clock.ElapsedMilliseconds<nextAllowed[i]);
                if(!permit())continue;
                long saved=await Trim(map,i,windows[i],entry.Key,permit);
                if(saved<=0)continue;
                nextAllowed[i]=clock.ElapsedMilliseconds+1800000;
                n++;
                delta+=saved;
                WindowHealth.Record(i,"idle-renderer working-set-reduction-MiB="+(saved>>20),0);
                if(!manual)break;
            }
            if(manual && !disposed)notice(n==0?"当前没有适合回收的空闲窗口。":
                "已处理 "+n+" 个空闲窗口，渲染进程工作集暂时减少约 "+(delta>>20)+" MB。");
        }catch(Exception ex){
            WindowHealth.Record(-1,"memory-skip-"+ex.GetType().Name,0);
            if(manual && !disposed)notice("部分窗口状态无法确认，已停止回收。");
        }finally{busy=false;}
    }
    public void Dispose(){disposed=true;timer.Stop();}
}
