using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

static partial class Profiles {
    const string Family = "OpenAI.Codex_2p2nqsd0c76g0";
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
    static extern int GetPackagesByPackageFamily(string family, ref uint count, IntPtr names, ref uint length, IntPtr buffer);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
    static extern int GetPackagePathByFullName(string name, ref uint length, StringBuilder path);

    internal static string FindCodex(){
        uint count=0, chars=0;
        if(GetPackagesByPackageFamily(Family,ref count,IntPtr.Zero,ref chars,IntPtr.Zero)==122 && count>0 && chars>0){
            var names=Marshal.AllocHGlobal(checked((int)count*IntPtr.Size));
            var text=Marshal.AllocHGlobal(checked((int)chars*2));
            try{
                if(GetPackagesByPackageFamily(Family,ref count,names,ref chars,text)==0){
                    Version best=null;
                    string chosen=null;
                    for(int n=0;n<count;n++){
                        string full=Marshal.PtrToStringUni(Marshal.ReadIntPtr(names,n*IntPtr.Size));
                        var pieces=full.Split('_');
                        if(pieces.Length<2 || !Version.TryParse(pieces[1],out var version))continue;
                        uint size=0;
                        if(GetPackagePathByFullName(full,ref size,null)!=122 || size==0)continue;
                        var path=new StringBuilder((int)size);
                        if(GetPackagePathByFullName(full,ref size,path)!=0)continue;
                        string exe=Path.Combine(path.ToString(),"app","ChatGPT.exe");
                        if(File.Exists(exe) && (best==null || version>best)){best=version;chosen=exe;}
                    }
                    if(chosen!=null)return chosen;
                }
            }finally{
                Marshal.FreeHGlobal(text);
                Marshal.FreeHGlobal(names);
            }
        }
        throw new FileNotFoundException("未找到兼容的 Codex 桌面应用。请先安装并打开 Windows 商店版 Codex。");
    }

    internal static ProcessStartInfo StartInfo(int i,string exe){
        if(i<0 || i>=Count)throw new ArgumentOutOfRangeException(nameof(i));
        var info=new ProcessStartInfo(exe){UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(exe)};
        foreach(string key in info.EnvironmentVariables.Keys.Cast<string>().ToArray())
            if(new[]{"CODEX_","OPENAI_","CHATGPT_","ANTHROPIC_"}.Any(prefix=>key.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)))
                info.EnvironmentVariables.Remove(key);
        if(i!=0){
            string data=Path.Combine(Path.GetDirectoryName(Homes[i]),"desktop-data");
            info.EnvironmentVariables["CODEX_HOME"]=Homes[i];
            info.EnvironmentVariables["CODEX_ELECTRON_USER_DATA_PATH"]=data;
            info.Arguments="--user-data-dir=\""+data+"\"";
        }
        return info;
    }
    public static void Launch(int i){
        var start=StartInfo(i,FindCodex());
        if(i!=0){
            Directory.CreateDirectory(Homes[i]);
            Directory.CreateDirectory(start.EnvironmentVariables["CODEX_ELECTRON_USER_DATA_PATH"]);
        }
        using(var launched=Process.Start(start)){}
        lock(queryLock)cached=null;
    }
    internal static void CheckLaunch(){
        const string sample=@"C:\Program Files\WindowsApps\OpenAI.Codex_test\app\ChatGPT.exe";
        if(Homes.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=Count)throw new Exception("Duplicate profiles");
        for(int i=0;i<Count;i++){
            var info=StartInfo(i,sample);
            if(Identify("ChatGPT.exe "+info.Arguments,sample)!=i)throw new Exception("Profile mapping");
            if(i==0 && (info.Arguments!="" || info.EnvironmentVariables["CODEX_HOME"]!=null ||
                info.EnvironmentVariables["CODEX_ELECTRON_USER_DATA_PATH"]!=null))throw new Exception("Default profile");
            if(i>0 && (info.EnvironmentVariables["CODEX_HOME"]!=Homes[i] ||
                info.EnvironmentVariables["CODEX_ELECTRON_USER_DATA_PATH"]!=Path.Combine(Path.GetDirectoryName(Homes[i]),"desktop-data")))
                throw new Exception("Profile environment");
        }
    }
}
