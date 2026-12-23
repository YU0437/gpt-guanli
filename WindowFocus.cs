using System;
using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Threading;

static class WindowHealth {
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr h,Native.Visitor callback,IntPtr data);
    // A window hidden by Electron can still answer WM_NULL after an external
    // SW_SHOW, even though its page input host remains detached. Probe only
    // child classes/ownership, never titles or page contents.
    internal static bool HasPage(IntPtr h,int pid){
        if(!SameWindow(h,pid) || !Profiles.Displayed(h))return false;
        bool found=false;
        var name=new System.Text.StringBuilder(80);
        EnumChildWindows(h,(child,unused)=>{
            if(Native.GetClassName(child,name,name.Capacity)>0 &&
               name.ToString()=="Chrome_RenderWidgetHostHWND" && SameWindow(child,pid) &&
               Native.IsWindowVisible(child) && IsWindowEnabled(child))found=true;
            return !found;
        },IntPtr.Zero);
        return found;
    }
    internal enum RestoreMode { Activate, Minimized, Hidden }
    internal static RestoreMode Mode(bool visible,bool iconic)=>
        !visible?RestoreMode.Hidden:iconic?RestoreMode.Minimized:RestoreMode.Activate;
    internal static bool MayRepair(bool foreground,bool displayed,bool enabled,bool inputReady,bool alreadyWoken)=>
        foreground && displayed && enabled && !inputReady && !alreadyWoken;
    internal static async Task<bool> Wake(IntPtr h,int pid,Action launch,Func<bool> current){
        if(!SameWindow(h,pid) || !IsWindowEnabled(h) || !current())return false;
        await Task.Run(launch);
        return await WaitReady(()=>SameWindow(h,pid),()=>HasPage(h,pid),()=>Responsive(h,pid),5000);
    }
    [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr h,uint msg,IntPtr w,IntPtr l,uint flags,uint ms,out IntPtr result);
    [DllImport("user32.dll")] static extern bool RedrawWindow(IntPtr h,IntPtr rect,IntPtr region,uint flags);
    [DllImport("user32.dll")] internal static extern bool IsWindowEnabled(IntPtr h);
    internal static bool SameWindow(IntPtr h,int pid){
        int owner;
        return pid>0 && Native.GetWindowThreadProcessId(h,out owner)!=0 && owner==pid;
    }
    // WM_NULL checks the native message loop only. A renderer can still
    // be stuck. Never reload the page or close the process automatically.
    internal static Task<bool> Responsive(IntPtr h,int pid){
        return Task.Run(()=>{
            IntPtr result;
            const uint Block=1,AbortIfHung=2,ErrorOnExit=32;
            return SameWindow(h,pid) && IsWindowEnabled(h) &&
                SendMessageTimeout(h,0,IntPtr.Zero,IntPtr.Zero,Block|AbortIfHung|ErrorOnExit,350,out result)!=IntPtr.Zero;
        });
    }
    internal static void Repaint(IntPtr h,int pid){
        const uint Invalidate=1,AllChildren=128,Frame=1024;
        if(SameWindow(h,pid) && Profiles.Displayed(h) && Native.GetForegroundWindow()==h)
            RedrawWindow(h,IntPtr.Zero,IntPtr.Zero,Invalidate|AllChildren|Frame);
    }
    internal static async Task<bool> WaitReady(Func<bool> valid,Func<bool> displayed,Func<Task<bool>> ping,int timeout=1800){
        var sw=Stopwatch.StartNew();
        while(valid()){
            if(displayed() && await ping() && valid() && displayed())return true;
            if(sw.ElapsedMilliseconds>=timeout)break;
            await Task.Delay(sw.ElapsedMilliseconds<120?16:60);
        }
        return false;
    }
    static readonly object logLock=new object();
    internal static void Record(int index,string outcome,long elapsed){
        try{lock(logLock){
            var file=new FileInfo(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"switch.log"));
            string line=DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff")+" index="+index+" "+outcome+" "+elapsed+"ms"+Environment.NewLine;
            if(file.Exists && file.Length>=256*1024)File.WriteAllText(file.FullName,line);
            else File.AppendAllText(file.FullName,line);
        }}catch(IOException){}catch(UnauthorizedAccessException){}
    }
}

// A responding top-level HWND can still lack keyboard focus. Capture only
// numeric wait-chain nodes and input flags, never object names or text.
static class InputHealth {
    [StructLayout(LayoutKind.Sequential)]
    struct GuiInfo {
        public int size,flags;
        public IntPtr active,focus,capture,menu,move,caret;
        public int left,top,right,bottom;
    }
    [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(int tid,ref GuiInfo info);
    [DllImport("user32.dll")] static extern bool IsChild(IntPtr parent,IntPtr child);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h,int msg,IntPtr w,IntPtr l);
    [DllImport("user32.dll")] static extern bool IsHungAppWindow(IntPtr h);
    [DllImport("advapi32.dll")] static extern IntPtr OpenThreadWaitChainSession(int flags,IntPtr callback);
    [DllImport("advapi32.dll")] static extern void CloseThreadWaitChainSession(IntPtr session);
    // wct.h WAITCHAIN_NODE_INFO includes a 128-WCHAR union with 8-byte alignment.
    [StructLayout(LayoutKind.Explicit,Size=280)]
    struct Node {
        [FieldOffset(0)] public int kind;
        [FieldOffset(4)] public int status;
        [FieldOffset(8)] public int pid;
        [FieldOffset(12)] public int tid;
    }
    [DllImport("advapi32.dll",SetLastError=true)] static extern bool GetThreadWaitChain(
        IntPtr session,IntPtr context,int flags,int tid,ref int count,[Out] Node[] nodes,out bool cycle);
    internal static string WaitChain(int tid){
        var session=OpenThreadWaitChainSession(0,IntPtr.Zero);
        if(session==IntPtr.Zero)return "unavailable";
        try{
            int count=16;
            var nodes=new Node[count];
            bool cycle;
            if(!GetThreadWaitChain(session,IntPtr.Zero,1,tid,ref count,nodes,out cycle))
                return "error-"+Marshal.GetLastWin32Error();
            var s=new System.Text.StringBuilder(cycle?"cycle":"snapshot");
            for(int i=0;i<count;i++){
                var n=nodes[i];
                s.Append(n.kind==8?" p"+n.pid+"/t"+n.tid:" type"+n.kind).Append("/").Append(n.status);
            }
            return s.ToString();
        }finally{CloseThreadWaitChainSession(session);}
    }
    static bool Inside(IntPtr h,IntPtr child)=>child!=IntPtr.Zero && (child==h || IsChild(h,child));
    internal static bool HasInput(IntPtr h,int pid,bool requireIdle=false){
        int owner;
        int tid=Native.GetWindowThreadProcessId(h,out owner);
        var g=new GuiInfo{size=Marshal.SizeOf(typeof(GuiInfo))};
        return tid!=0 && owner==pid && GetGUIThreadInfo(tid,ref g) && g.active==h &&
            Inside(h,g.focus) && (!requireIdle || (g.menu==IntPtr.Zero && g.move==IntPtr.Zero && g.capture==IntPtr.Zero));
    }
    internal static bool ButtonDown()=>Native.GetAsyncKeyState(1)<0 || Native.GetAsyncKeyState(2)<0 ||
        Native.GetAsyncKeyState(4)<0 || Native.GetAsyncKeyState(5)<0 || Native.GetAsyncKeyState(6)<0;
    internal static bool SafeToRefocus(IntPtr h,int pid){
        int tid=Native.GetWindowThreadProcessId(h,out int owner);
        var g=new GuiInfo{size=Marshal.SizeOf(typeof(GuiInfo))};
        return owner==pid && tid!=0 && !ButtonDown() && GetGUIThreadInfo(tid,ref g) &&
            g.active==h && g.capture==IntPtr.Zero && g.menu==IntPtr.Zero && g.move==IntPtr.Zero &&
            (g.focus==IntPtr.Zero || Inside(h,g.focus));
    }
    internal static bool StaleCapture(IntPtr h,int pid,out IntPtr capture){
        capture=IntPtr.Zero;
        int owner;
        int tid=Native.GetWindowThreadProcessId(h,out owner);
        var g=new GuiInfo{size=Marshal.SizeOf(typeof(GuiInfo))};
        if(tid==0 || owner!=pid || Native.GetForegroundWindow()!=h ||
            !GetGUIThreadInfo(tid,ref g) || g.active!=h || g.menu!=IntPtr.Zero || g.move!=IntPtr.Zero || !Inside(h,g.capture) ||
            !WindowHealth.SameWindow(g.capture,pid) || !WindowHealth.IsWindowEnabled(h))return false;
        capture=g.capture;
        return !ButtonDown();
    }
    internal static bool CancelStaleCapture(IntPtr h,int pid){
        return StaleCapture(h,pid,out var capture) && PostMessage(capture,0x1F,IntPtr.Zero,IntPtr.Zero);
    }
    internal static string State(IntPtr h,int pid){
        int owner;
        int tid=Native.GetWindowThreadProcessId(h,out owner);
        if(tid==0 || owner!=pid)return "gone";
        var g=new GuiInfo{size=Marshal.SizeOf(typeof(GuiInfo))};
        string state="pid="+pid+" fg="+(Native.GetForegroundWindow()==h)+" enabled="+WindowHealth.IsWindowEnabled(h)+
            " hung="+IsHungAppWindow(h)+" minimized="+Native.IsIconic(h)+
            " visible="+Native.IsWindowVisible(h)+" page="+WindowHealth.HasPage(h,pid);
        if(!GetGUIThreadInfo(tid,ref g))return state+" input=unknown";
        return state+" active="+(g.active==h)+" focus="+(g.focus==IntPtr.Zero?"none":Inside(h,g.focus)?"inside":"outside")+
            " capture="+(g.capture!=IntPtr.Zero)+" flags="+g.flags;
    }
    // WM_NULL only reaches the browser process. For a reported freeze also
    // measure CPU time in its renderer children, without reading page data.
    static int sampling;
    internal static async Task<string> RendererSample(int pid){
        var samples=new System.Collections.Generic.Dictionary<Process,long>();
        try{
            using(var search=new System.Management.ManagementObjectSearcher(
                "SELECT ProcessId,CommandLine FROM Win32_Process WHERE Name='ChatGPT.exe' AND ParentProcessId="+pid)){
                search.Options.Timeout=TimeSpan.FromSeconds(2);
                using(var rows=search.Get())
                foreach(System.Management.ManagementObject row in rows)using(row){
                    if(((string)row["CommandLine"]??"").IndexOf("--type=renderer",StringComparison.Ordinal)<0)continue;
                    var child=Process.GetProcessById(Convert.ToInt32(row["ProcessId"]));
                    samples.Add(child,0);
                    if(child.ProcessName!="ChatGPT")return "changed";
                    samples[child]=child.TotalProcessorTime.Ticks;
                }
            }
            if(samples.Count==0)return "none";
            var sw=Stopwatch.StartNew();
            await Task.Delay(500).ConfigureAwait(false);
            var s=new System.Text.StringBuilder("windowMs="+sw.ElapsedMilliseconds);
            foreach(var pair in samples){
                var p=pair.Key;
                s.Append(" p").Append(p.Id).Append("=");
                if(p.HasExited)s.Append("exited");
                else s.Append((p.TotalProcessorTime.Ticks-pair.Value)/TimeSpan.TicksPerMillisecond).Append("ms");
            }
            return s.ToString();
        }finally{foreach(var p in samples.Keys)p.Dispose();}
    }
    internal static void Diagnose(int i,IntPtr h,int pid,string stage){
        int owner;
        int tid=Native.GetWindowThreadProcessId(h,out owner);
        if(tid==0 || owner!=pid)return;
        string state=State(h,pid);
        Task.Run(async ()=>{
            var sw=Stopwatch.StartNew();
            string chain="unavailable";
            try{if(WindowHealth.SameWindow(h,pid))chain=WaitChain(tid);}
            catch(EntryPointNotFoundException){}
            WindowHealth.Record(i,stage+" "+state+" wait="+chain,sw.ElapsedMilliseconds);
            if(System.Threading.Interlocked.Exchange(ref sampling,1)!=0)return;
            try{
                string sample=await RendererSample(pid);
                if(WindowHealth.SameWindow(h,pid))
                    WindowHealth.Record(i,"renderer-cpu pid="+pid+" "+sample,sw.ElapsedMilliseconds);
            }catch(Exception ex){WindowHealth.Record(i,"renderer-sample "+ex.GetType().Name,sw.ElapsedMilliseconds);}
            finally{System.Threading.Interlocked.Exchange(ref sampling,0);}
        });
    }
}

// Receive foreground changes out of process. Do no WMI or window operations
// in the callback. A short delay discards intermediate Alt+Tab selections.
sealed class WindowFocus : IDisposable {
    const uint Foreground=3;
    const int MinimizeWithoutActivation=7;
    delegate void WinEvent(IntPtr hook,uint evt,IntPtr h,int obj,int child,uint thread,uint time);
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint first,uint last,IntPtr dll,WinEvent cb,uint pid,uint tid,uint flags);
    [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr h);
    readonly WinEvent callback;
    readonly DispatcherTimer delay=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(850)};
    readonly string disabledPath=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"keep-windows.mode");
    IntPtr hook,pending;
    int revision;
    public bool Enabled {get;private set;}
    bool paused;
    public bool Watching=>hook!=IntPtr.Zero;
    public WindowFocus(){
        callback=Changed;
        delay.Tick+=(s,e)=>{delay.Stop();CheckForeground(pending,revision);};
        Enable(!File.Exists(disabledPath));
    }
    // Invalidate even an in-flight enumeration when a new selection starts.
    public void Pause(bool value){
        paused=value;
        revision++;
        delay.Stop();
    }
    public void Set(bool enabled){
        if(enabled)File.Delete(disabledPath);
        else File.WriteAllText(disabledPath,"1");
        Enable(enabled);
    }
    void Enable(bool enabled){
        Enabled=enabled;
        if(!enabled){Dispose();return;}
        if(!Watching)hook=SetWinEventHook(Foreground,Foreground,IntPtr.Zero,callback,0,0,2);
        Schedule(Native.GetForegroundWindow());
    }
    void Changed(IntPtr h,uint evt,IntPtr window,int obj,int child,uint thread,uint time){
        if(Enabled && evt==Foreground)Schedule(window);
    }
    public void Schedule(IntPtr h){
        if(!Enabled || paused)return;
        revision++;
        delay.Stop();
        pending=h;
        if(h!=IntPtr.Zero)delay.Start();
    }
    bool Current(IntPtr h,int version)=>Enabled && version==revision && Native.GetForegroundWindow()==h;
    static bool Candidate(IntPtr h){
        if(h==IntPtr.Zero || !Native.IsWindowVisible(h) || Native.IsIconic(h) || Native.GetWindow(h,4)!=IntPtr.Zero)return false;
        int pid;
        Native.GetWindowThreadProcessId(h,out pid);
        return ProfileMap.IsChatGPT(pid);
    }
    async void CheckForeground(IntPtr target,int version){
        if(!Current(target,version) || !Candidate(target))return;
        try {
            int pid,index;
            Native.GetWindowThreadProcessId(target,out pid);
            var profiles=await Profiles.ProcessesAsync();
            if(!Current(target,version))return;
            if(!profiles.ContainsKey(pid))profiles=await Profiles.ProcessesAsync(force:true);
            if(!Current(target,version) || !profiles.Live(pid))return;
            if(!profiles.TryGetValue(pid,out index) || index>=Profiles.EnabledCount)return;
            if(!await WindowHealth.Responsive(target,pid) || !Current(target,version) ||
               !WindowHealth.SameWindow(target,pid) || !Profiles.Displayed(target))return;
            var windows=Profiles.Windows(profiles);
            if(windows[index]!=target || !Candidate(target) || !WindowHealth.HasPage(target,pid))return;
            await MinimizeOthers(target,windows,profiles,()=>index<Profiles.EnabledCount && Current(target,version) && InputHealth.HasInput(target,pid,true));
        }catch(System.Management.ManagementException){}catch(COMException){}catch(UnauthorizedAccessException){}catch(TimeoutException){}
    }
    internal static bool MayMinimize(IntPtr h,IntPtr target)=>h!=IntPtr.Zero && h!=target;
    async Task MinimizeOthers(IntPtr target,IntPtr[] windows,System.Collections.Generic.Dictionary<int,int> profiles,Func<bool> current){
        if(target==IntPtr.Zero || Array.IndexOf(windows,target)<0 || Native.IsIconic(target) || !Native.IsWindowVisible(target))return;
        for(int i=0;i<Profiles.EnabledCount;i++){
            var h=windows[i];
            if(!MayMinimize(h,target) || !Profiles.Displayed(h))continue;
            int pid,index;
            Native.GetWindowThreadProcessId(h,out pid);
            if(!profiles.TryGetValue(pid,out index) || index!=i)continue;
            if(!current())return;
            if(!await WindowHealth.Responsive(h,pid))continue;
            if(!current() || !Profiles.Displayed(target) || !WindowHealth.IsWindowEnabled(target))return;
            if(i<Profiles.EnabledCount && WindowHealth.SameWindow(h,pid) && Profiles.Displayed(h) && WindowHealth.IsWindowEnabled(h))
                Native.ShowWindowAsync(h,MinimizeWithoutActivation);
        }
    }
    public void Dispose(){
        Enabled=false;
        revision++;
        delay.Stop();
        if(Watching)UnhookWinEvent(hook);
        hook=IntPtr.Zero;
    }
}
