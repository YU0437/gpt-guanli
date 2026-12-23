using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

// Compiled only into Check.exe. All writes go to fresh temporary fixtures.
static partial class Regression {
    [DllImport("winsqlite3.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int sqlite3_open_v2(byte[] path,out IntPtr db,int flags,IntPtr vfs);
    [DllImport("winsqlite3.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int sqlite3_exec(IntPtr db,byte[] sql,IntPtr callback,IntPtr arg,IntPtr error);
    [DllImport("winsqlite3.dll",CallingConvention=CallingConvention.Cdecl)]
    static extern int sqlite3_close(IntPtr db);

    static partial void ExitDatabase(){
        string home=Path.Combine(Path.GetTempPath(),"GPTWheel-exit-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        string state=Path.Combine(home,"state_5.sqlite"),history=Path.Combine(home,"thread_history_1.sqlite");
        void Expect(bool idle,string label){
            if(RunningTasks.IdleForExit(home,100)!=idle)throw new Exception("exit guard: "+label);
        }
        void Refuse(string label){
            try{RunningTasks.IdleForExit(home,100);}
            catch(IOException){return;}
            throw new Exception("unverified status accepted: "+label);
        }
        void Fixture(string path,Action<Action<string>> run){
            if(File.Exists(path))throw new Exception("unexpected existing database");
            int rc=sqlite3_open_v2(Encoding.UTF8.GetBytes(path+"\0"),out var db,6,IntPtr.Zero);
            try{
                if(rc!=0)throw new Exception("fixture creation failed");
                run(sql=>{
                    if(sqlite3_exec(db,Encoding.UTF8.GetBytes(sql+"\0"),IntPtr.Zero,IntPtr.Zero,IntPtr.Zero)!=0)
                        throw new Exception("fixture SQL failed");
                });
            }finally{if(db!=IntPtr.Zero)sqlite3_close(db);}
        }
        try{
            if(RunningTasks.IdleForExit(home,long.MaxValue))throw new Exception("unknown process");
            Refuse("missing state and history");
            Fixture(state,sql=>{
                sql("CREATE TABLE threads(id TEXT PRIMARY KEY)");
                Expect(true,"first launch");
                sql("INSERT INTO threads VALUES('main')");
                Refuse("missing history for existing thread");
            });
            Fixture(history,sql=>{
                Refuse("unknown schema");
                sql(@"CREATE TABLE thread_turns(thread_id,status,started_at,completed_at,rollout_ordinal);
                      INSERT INTO thread_turns VALUES('main','inProgress',99,NULL,1);");
                Expect(true,"stale record from prior process");
                sql("UPDATE thread_turns SET started_at=100");
                Expect(false,"running at process start");
                sql(@"INSERT INTO thread_turns VALUES('main','queued',NULL,NULL,2);
                      INSERT INTO thread_turns VALUES('main','queued',NULL,NULL,3);");
                Expect(false,"two queued requests behind a live turn");
                sql("UPDATE thread_turns SET status='completed',completed_at=101 WHERE rollout_ordinal=1");
                Expect(true,"only queued");
                sql("INSERT INTO thread_turns VALUES('child','inProgress',NULL,NULL,1)");
                Expect(false,"running outside sidebar with unknown start");
                sql("INSERT INTO thread_turns VALUES('child','completed',110,112,2)");
                Expect(true,"superseded record");
                sql("BEGIN EXCLUSIVE");
                try{Refuse("locked history");}finally{sql("ROLLBACK");}
                Expect(true,"lock released");
                sql("INSERT INTO thread_turns VALUES('new','inProgress',115,NULL,1)");
                Expect(false,"new task during close");
            });
            Console.WriteLine("Passed: live, queued, stale, new and background turns, missing or locked history and exit recheck.");
        }finally{
            File.Delete(history);
            File.Delete(state);
            Directory.Delete(home);
        }
    }
}
