using System;
using System.Diagnostics;
using System.Linq;

// A plain right click targets one existing instance, never a process tree.
static class ProfileExit {
    internal static int Target(ProfileMap map,int index){
        var ids=map.Where(p=>p.Value==index).Select(p=>p.Key).ToArray();
        return ids.Length==1?ids[0]:ids.Length==0?0:-1;
    }
    internal static string Check(ProfileMap original,int i,int pid){
        if(RelayWorker.Busy(i))return "接力任务仍在运行，已取消退出。";
        long since=original.StartSeconds()[i];
        if(since==long.MaxValue || Target(original,i)!=pid)return "实例已变化，请重新选择。";
        if(!RunningTasks.IdleForExit(Profiles.Homes[i],since))return "有项目正在运行，已取消退出。";
        return original.Live(pid)?null:"实例已变化，请重新选择。";
    }
    static bool HasVisibleWindow(int pid){
        bool found=false;
        bool complete=Native.EnumWindows((h,l)=>{
            if(WindowHealth.SameWindow(h,pid) && Native.IsWindowVisible(h)){
                found=true;
                return false;
            }
            return true;
        },IntPtr.Zero);
        return found || !complete;
    }
    internal static string Close(ProfileMap original,int i,int pid){
        using(var process=Process.GetProcessById(pid)){
            // Pin this process before comparing its creation time. A newly
            // launched replacement must never inherit the right click.
            if(process.Handle==IntPtr.Zero)return "无法确认实例，已取消退出。";
            string reason=Check(original,i,pid);
            if(reason!=null)return reason;
            int count=0;
            var h=Profiles.Windows(original,(window,index)=>{if(index==i)count++;})[i];
            if(count>1)return "有多个窗口，请先关闭多余的窗口。";
            if(h!=IntPtr.Zero){
                if(!WindowHealth.SameWindow(h,pid) || !WindowHealth.IsWindowEnabled(h))
                    return "窗口已变化或有弹窗，已取消退出。";
                if(Native.IsWindowVisible(h)){
                    const int WM_CLOSE=0x10;
                    if(!Native.PostMessage(h,WM_CLOSE,IntPtr.Zero,IntPtr.Zero))return "无法请求关闭窗口。";
                    if(process.WaitForExit(1500))return null;
                }
            }
            // A close request often only hides the app. Do not override a
            // visible window, a save prompt or newly started work.
            if(process.HasExited)return null;
            if(HasVisibleWindow(pid))return "窗口仍在显示，请先处理弹窗或手动关闭窗口。";
            reason=Check(original,i,pid);
            if(process.HasExited)return null;
            if(reason!=null)return reason;
            if(HasVisibleWindow(pid) || (WindowHealth.SameWindow(h,pid) && !WindowHealth.IsWindowEnabled(h)))
                return "窗口状态已变化，已停止退出。";
            process.Kill();
            return process.WaitForExit(2000)?null:"尚未确认退出，请稍后检查。";
        }
    }
}
