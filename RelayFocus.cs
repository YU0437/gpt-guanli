using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Automation;

static partial class RunningTasks {
    // Only read the navigation setting. Neither recency nor the last failed
    // turn identifies the thread currently open in the foreground window.
    internal static string LocalRoute(string home){
        var paths=new List<string>();
        Read(Path.Combine(home,".codex-global-state.sqlite"),
            @"SELECT value FROM settings WHERE key='desktop-last-route-v1'
              AND scope LIKE 'electron-owner-atoms:%' LIMIT 2",row=>{
            while(Row(row))paths.Add(Field(row,0));
        });
        return paths.Count==1?RelayFocus.ParseRoute(paths[0]):null;
    }
}

sealed class RelayFocus {
    internal readonly int profile;
    internal readonly string id;
    internal RelayFocus(int profile,string id){this.profile=profile;this.id=id;}

    internal static string ParseRoute(string json){
        if(string.IsNullOrWhiteSpace(json) || json.Length>16384)return null;
        try{
            var value=new JavaScriptSerializer().DeserializeObject(json);
            if(value is Dictionary<string,object> obj)obj.TryGetValue("route",out value);
            if(!(value is string route) || !route.StartsWith("/local/",StringComparison.Ordinal))return null;
            string token=route.Substring(7).Split('?','#')[0].TrimEnd('/');
            return Guid.TryParseExact(token,"D",out var guid)?guid.ToString("D"):null;
        }catch(ArgumentException){return null;}catch(InvalidOperationException){return null;}
    }

    internal static RelayFocus Capture(IntPtr hwnd,ProfileMap map){
        if(hwnd==IntPtr.Zero || !Profiles.Displayed(hwnd))return null;
        Native.GetWindowThreadProcessId(hwnd,out int pid);
        if(!map.TryGetValue(pid,out int i) || i>=Profiles.EnabledCount || !map.Live(pid))return null;
        int windows=0;
        bool found=false;
        Profiles.Windows(map,(w,index)=>{
            if(index!=i)return;
            if(w==hwnd)found=true;
            if(Native.IsWindowVisible(w))windows++;
        });
        if(!found)return null;
        string home=Profiles.Homes[i];
        string id=null;
        if(windows==1 && ProfileExit.Target(map,i)==pid){
            try{id=RunningTasks.LocalRoute(home);}
            catch(IOException){}catch(UnauthorizedAccessException){}
        }
        return new RelayFocus(i,id);
    }

    internal int Match(IEnumerable<Relay.Chat> chats){
        if(id==null)return -1;
        int n=-1,j=0;
        foreach(var c in chats){
            if(c.profile==profile && string.Equals(c.id,id,StringComparison.OrdinalIgnoreCase)){
                if(n>=0)return -1;
                n=j;
            }
            j++;
        }
        return n;
    }
    internal bool StillCurrent(Relay.Chat c){
        return c.profile==profile && id!=null && id==c.id && RunningTasks.LocalRoute(Profiles.Homes[profile])==id;
    }
}

// Restrict both actions to the matched composer's buttons. No global
// keystrokes or clipboard writes. A missed send match leaves a draft.
static class RelaySend {
    static readonly Condition Edit=new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Edit);
    static readonly Condition Button=new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Button);
    internal static bool Exact(string value,string prompt)=>!string.IsNullOrEmpty(prompt) &&
        string.Equals(value?.Trim(),prompt,StringComparison.Ordinal);
    internal static bool IsSend(string name)=>name=="发送" || name=="发送消息" || name=="Send" || name=="Send message" ||
        name=="发送提示" || name=="Send prompt";
    internal static bool IsStop(string name)=>name=="停止" || name=="停止生成" || name=="停止任务" ||
        name=="停止回复" || name=="Stop" || name=="Stop generating" || name=="Stop task" || name=="Stop response";

    static bool Current(IntPtr hwnd,int pid,ProfileMap map,int target,bool automatic)=>
        hwnd!=IntPtr.Zero && (automatic || Native.GetForegroundWindow()==hwnd) && map.Live(pid) &&
        map.TryGetValue(pid,out int i) && i==target && WindowHealth.SameWindow(hwnd,pid) && Profiles.Displayed(hwnd) &&
        WindowHealth.IsWindowEnabled(hwnd);
    internal static bool IsComposer(string name)=>name!=null && name.Split(' ').Contains("ProseMirror");
    static bool Composer(AutomationElement input)=>IsComposer(input.Current.ClassName) &&
        !input.Current.IsOffscreen && input.Current.IsEnabled;
    static bool Matches(AutomationElement input,string prompt){
        if(!Composer(input))return false;
        if(input.TryGetCurrentPattern(ValuePattern.Pattern,out var value))
            return Exact(((ValuePattern)value).Current.Value,prompt);
        return input.TryGetCurrentPattern(TextPattern.Pattern,out var text) &&
            Exact(((TextPattern)text).DocumentRange.GetText(-1),prompt);
    }
    static bool Locate(IntPtr hwnd,string prompt,out AutomationElement input,out InvokePattern send){
        input=null;send=null;
        var root=AutomationElement.FromHandle(hwnd);
        if(root==null)return false;
        foreach(AutomationElement editor in root.FindAll(TreeScope.Descendants,Edit)){
            if(prompt==null?!Composer(editor):!Matches(editor,prompt))continue;
            if(input!=null)return false;
            input=editor;
        }
        if(input==null)return false;
        var panel=input;
        // Some builds wrap just the editor in an extra group. Never search
        // the whole window or document for a generic Stop button.
        for(int depth=0;depth<3;depth++){
            panel=TreeWalker.ControlViewWalker.GetParent(panel);
            if(panel==null || Automation.Compare(panel,root) || panel.Current.ControlType==ControlType.Document)return false;
            foreach(AutomationElement b in panel.FindAll(TreeScope.Descendants,Button)){
                if(!(prompt==null?IsStop(b.Current.Name):IsSend(b.Current.Name)) || !b.Current.IsEnabled || b.Current.IsOffscreen)continue;
                if(send!=null || !b.TryGetCurrentPattern(InvokePattern.Pattern,out var pattern))return false;
                send=(InvokePattern)pattern;
            }
            if(send!=null)return true;
        }
        return false;
    }
    internal static bool TryStop(Relay.Chat chat,Action recheck,Action requested){
        var map=Profiles.Processes();
        int pid=ProfileExit.Target(map,chat.profile);
        if(pid<=0)return false;
        int count=0;
        var hwnd=Profiles.Windows(map,(h,i)=>{if(i==chat.profile)count++;})[chat.profile];
        bool Same()=>map.Live(pid) && WindowHealth.SameWindow(hwnd,pid) && WindowHealth.IsWindowEnabled(hwnd) &&
            Profiles.Displayed(hwnd) && RunningTasks.LocalRoute(Profiles.Homes[chat.profile])==chat.id;
        if(count!=1 || !Same() || !Locate(hwnd,null,out var input,out var stop))return false;
        recheck();
        if(!Same() || !Composer(input))return false;
        // Never click a stale control that has turned back into Send.
        if(!Locate(hwnd,null,out var editor,out stop) || !Automation.Compare(input,editor) || !Same())return false;
        requested();
        stop.Invoke();
        return true;
    }
    internal static async Task<bool> TrySend(IntPtr hwnd,int pid,ProfileMap map,int target,string prompt,Action recheck,bool automatic){
        bool Visible()=>Current(hwnd,pid,map,target,automatic);
        var elapsed=Stopwatch.StartNew();
        bool seen=false;
        while(elapsed.ElapsedMilliseconds<6500){
            await Task.Delay(230).ConfigureAwait(false);
            if(!Visible()){
                if(seen)return false;
                continue;
            }
            seen=true;
            AutomationElement editor;
            InvokePattern send;
            try{if(!Locate(hwnd,prompt,out editor,out send))continue;}
            catch(ElementNotAvailableException){continue;}
            recheck();
            if(!Visible() || !Locate(hwnd,prompt,out var fresh,out send) ||
                !Automation.Compare(editor,fresh) || !Visible() || elapsed.ElapsedMilliseconds>=6500)return false;
            // Do not retry Invoke, even when the app does not acknowledge it.
            send.Invoke();
            return true;
        }
        return false;
    }
}
