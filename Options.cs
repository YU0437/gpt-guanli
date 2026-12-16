using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Threading;
using System.Windows.Threading;

static class LoginStart {
    static string Executable => System.Reflection.Assembly.GetExecutingAssembly().Location;
    static string Link => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup),"GPT 轮盘分享版.lnk");
    public static bool Enabled => File.Exists(Link);
    public static void Set(bool enabled){
        if(!enabled && !Enabled)return;
        dynamic shell=Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        dynamic shortcut=shell.CreateShortcut(Link);
        try {
            if(Enabled && !String.Equals((string)shortcut.TargetPath,Executable,StringComparison.OrdinalIgnoreCase))
                throw new IOException("同名启动项已指向其他程序，已保留原文件");
            if(enabled){
                shortcut.TargetPath=Executable;
                shortcut.Arguments="--startup";
                shortcut.WorkingDirectory=AppDomain.CurrentDomain.BaseDirectory;
                shortcut.IconLocation=Executable+",0";
                shortcut.Description="登录 Windows 后启动 GPT 窗口轮盘";
                shortcut.Save();
                if(!Enabled)throw new IOException("未能保存启动快捷方式");
            }else File.Delete(Link);
        }finally{
            Marshal.FinalReleaseComObject(shortcut);
            Marshal.FinalReleaseComObject(shell);
        }
    }
}

sealed class WheelKeys : IDisposable {
    public class Choice {
        public readonly string id,label;
        public readonly int modifier,key;
        public Choice(string id,string label,int modifier=0,int key=0){
            this.id=id;this.label=label;this.modifier=modifier;this.key=key;
        }
    }
    public static readonly Choice[] Options={
        new Choice("pair","F1 + F2"),
        new Choice("grave","Alt + "+(char)96,1,192),
        new Choice("altq","Alt + Q",1,81),
        new Choice("f8","F8",0,119),
        new Choice("f9","F9",0,120),
        new Choice("old","Ctrl + Alt + X",3,88)
    };
    public static string FileName=>Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"hotkey.txt");
    public static Choice Preferred(){
        try{if(File.Exists(FileName)){
            var saved=File.ReadAllText(FileName).Trim();
            return Options.FirstOrDefault(c=>c.id==saved)??Options[0];
        }}catch(IOException){}catch(UnauthorizedAccessException){}
        return Options[0];
    }
    public Choice Selected{get;private set;}
    public string Caption=>Selected?.label??"仅托盘";
    readonly IntPtr window;
    readonly KeyboardProc callback;
    IntPtr hook;
    int hotId;
    const int pairMessage=0x8000+147;
    const int F1=0x70,F2=0x71,F3=0x72,F4=0x73;
    const int ReplayMark=0x4750574B;
    internal sealed class PairState {
        internal enum Result { Pass, Consume, Open, Close, ReplayF2, ReplayF3, ReplayF4, Relay }
        internal volatile int held;
        internal volatile int chord;
        bool combined;
        int passed;
        internal Result Step(int mask,bool up,bool modified){
            if((passed&mask)!=0){
                if(up)passed&=~mask;
                if(!up && mask==1 && !modified)return Result.Consume;
                return Result.Pass;
            }
            if(!up){
                if((held&mask)!=0)return Result.Consume;
                if(modified){passed|=mask;return Result.Pass;}
                if(held==0)combined=false;
                held|=mask;
                if(chord!=0 || (held!=3 && held!=12))return Result.Consume;
                chord=held;
                combined=true;
                return chord==12?Result.Relay:Result.Open;
            }
            if((held&mask)==0)return Result.Pass;
            held&=~mask;
            if((chord&mask)!=0){
                int old=chord;
                chord=0;
                return old==12?Result.Consume:Result.Close;
            }
            // An incomplete chord must never synthesize F1 (browser Help).
            if(!combined && !modified){
                if(mask==2)return Result.ReplayF2;
                if(mask==4)return Result.ReplayF3;
                if(mask==8)return Result.ReplayF4;
            }
            return Result.Consume;
        }
    }
    PairState pair=new PairState();
    Dispatcher keyDispatcher;
    Thread keyThread;
    IntPtr origin;
    public WheelKeys(IntPtr hwnd){
        window=hwnd;
        callback=OnKeyboard;
    }
    // Keep the low-level callback off the WPF drawing and data dispatcher.
    bool StartPair(){
        pair=new PairState();
        escaping=false;
        using(var ready=new ManualResetEventSlim()){
            keyThread=new Thread(()=>{
                try{
                    keyDispatcher=Dispatcher.CurrentDispatcher;
                    hook=SetWindowsHookEx(13,callback,GetModuleHandle(null),0);
                }finally{ready.Set();}
                if(hook==IntPtr.Zero)return;
                try{Dispatcher.Run();}
                finally{UnhookWindowsHookEx(hook);}
            }){IsBackground=true,Name="GPTWheel hotkey"};
            keyThread.SetApartmentState(ApartmentState.STA);
            keyThread.Start();
            ready.Wait();
        }
        return hook!=IntPtr.Zero;
    }
    void StopPair(){
        if(hook==IntPtr.Zero)return;
        keyDispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
        keyThread.Join();
        hook=IntPtr.Zero;
    }
    public bool Bind(Choice candidate){
        if(Selected==candidate)return true;
        if(pair.held!=0)return false;
        if(hook==IntPtr.Zero && !StartPair())return false;
        if(candidate.key==0){
            if(hotId!=0)Native.UnregisterHotKey(window,hotId);
            hotId=0;
        }else{
            int nextId=hotId==1?2:1;
            if(!Native.RegisterHotKey(window,nextId,0x4000|candidate.modifier,candidate.key))return false;
            if(hotId!=0)Native.UnregisterHotKey(window,hotId);
            hotId=nextId;
        }
        Selected=candidate;
        return true;
    }
    static bool Pressed(int key)=>Native.GetAsyncKeyState(key)<0;
    static bool Modified()=>Pressed(16)||Pressed(17)||Pressed(18)||Pressed(91)||Pressed(92);
    public bool Down(){
        var s=Selected;
        if(s==null)return false;
        if(s.key==0)return pair.chord==3;
        return Pressed(s.key)&&((s.modifier&1)==0||Pressed(18))&&((s.modifier&2)==0||Pressed(17));
    }
    public bool Handles(int msg,IntPtr param){
        return (hook!=IntPtr.Zero && msg==pairMessage) ||
               (hotId!=0 && msg==0x312 && param.ToInt32()==hotId);
    }
    public bool IsRelease(int msg,IntPtr param)=>msg==pairMessage && param==IntPtr.Zero;
    public bool IsCancel(int msg,IntPtr param)=>msg==pairMessage && param==new IntPtr(2);
    public bool IsRelay(int msg,IntPtr param)=>msg==pairMessage && param==new IntPtr(5);
    public volatile bool PassiveOpen;
    bool escaping;
    // Windows hotkey registration cannot describe two non-modifier keys.
    // Replay standalone F2/F3/F4 only in the original window.
    IntPtr OnKeyboard(int code,IntPtr msg,IntPtr data){
        if(code<0)return CallNextHookEx(IntPtr.Zero,code,msg,data);
        int k=Marshal.ReadInt32(data);
        // A passive wheel never receives WPF key events. Consume only Esc
        // while it is open, including the matching release after dismissal.
        if(k==27){
            bool released=(Marshal.ReadInt32(data,8)&128)!=0;
            if(!released && PassiveOpen && !escaping){
                escaping=true;
                // Esc must still dismiss a wheel kept open after the chord is released.
                PostMessage(window,pairMessage,new IntPtr(2),IntPtr.Zero);
            }
            if(escaping){if(released)escaping=false;return new IntPtr(1);}
        }
        if(k<F1 || k>F4 || (k<=F2 && Selected!=Options[0]) ||
            Marshal.ReadIntPtr(data,16)==new IntPtr(ReplayMark))
            return CallNextHookEx(IntPtr.Zero,code,msg,data);
        int mask=1<<(k-F1);
        bool up=(Marshal.ReadInt32(data,8)&128)!=0;
        if(!up && pair.held==0)origin=Native.GetForegroundWindow();
        var action=pair.Step(mask,up,Modified());
        if(action==PairState.Result.Pass)return CallNextHookEx(IntPtr.Zero,code,msg,data);
        if(action==PairState.Result.Open || action==PairState.Result.Close)
            PostMessage(window,pairMessage,action==PairState.Result.Open?new IntPtr(1):IntPtr.Zero,IntPtr.Zero);
        if(action==PairState.Result.Relay)PostMessage(window,pairMessage,new IntPtr(5),Native.GetForegroundWindow());
        if((action==PairState.Result.ReplayF2 || action==PairState.Result.ReplayF3 || action==PairState.Result.ReplayF4) &&
            origin!=IntPtr.Zero && origin==Native.GetForegroundWindow()){
            var marker=new IntPtr(ReplayMark);
            byte scan=(byte)Marshal.ReadInt32(data,4);
            keybd_event((byte)k,scan,0,marker);
            keybd_event((byte)k,scan,2,marker);
        }
        return new IntPtr(1);
    }
    public void Dispose(){
        StopPair();
        if(hotId!=0)Native.UnregisterHotKey(window,hotId);
        hotId=0;Selected=null;
    }
    delegate IntPtr KeyboardProc(int code,IntPtr msg,IntPtr data);
    [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int id,KeyboardProc cb,IntPtr mod,uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook,int code,IntPtr msg,IntPtr data);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hwnd,int msg,IntPtr wp,IntPtr lp);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] static extern IntPtr GetModuleHandle(string moduleName);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk,byte scan,uint flags,IntPtr extra);
}
