using System.Runtime.InteropServices;
namespace ChatGPTMultiAccounts.Core;

public sealed record LocalTask(Guid Id,string Title,string Folder,long Time)
{
    public override string ToString() => $"{DateTimeOffset.FromUnixTimeSeconds(Time).LocalDateTime:yy-MM-dd HH:mm}    {Title}    ·    {Folder}";
}
public static class LocalTasks
{
    const string Sql="winsqlite3.dll";
    [DllImport(Sql)] static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)]string path,out IntPtr db,int flags,IntPtr vfs);
    [DllImport(Sql)] static extern int sqlite3_close(IntPtr db);
    [DllImport(Sql)] static extern int sqlite3_busy_timeout(IntPtr db,int ms);
    [DllImport(Sql)] static extern int sqlite3_prepare_v2(IntPtr db,[MarshalAs(UnmanagedType.LPUTF8Str)]string sql,int size,out IntPtr stmt,IntPtr tail);
    [DllImport(Sql)] static extern int sqlite3_step(IntPtr stmt);
    [DllImport(Sql)] static extern int sqlite3_finalize(IntPtr stmt);
    [DllImport(Sql)] static extern IntPtr sqlite3_column_text(IntPtr stmt,int i);
    public sealed record IndexSummary(int Projects,int Tasks,Guid? Recent)
    {
        public string Label=>Tasks<0?"本地工作空间":(Projects>=0?$"{Projects} 个项目　·　":"")+$"{Tasks} 条本地任务";
    }
    public static IndexSummary Summary(string home)
    {
        IntPtr db=IntPtr.Zero;
        try{
            string file=Path.Combine(home,"state_5.sqlite");
            if(!File.Exists(file)||sqlite3_open_v2(file,out db,1,IntPtr.Zero)!=0)return new(-1,-1,null);
            sqlite3_busy_timeout(db,400);
            string Read(string sql){
                IntPtr stmt=IntPtr.Zero;
                try{
                    if(sqlite3_prepare_v2(db,sql,-1,out stmt,IntPtr.Zero)!=0||sqlite3_step(stmt)!=100)return "";
                    return Marshal.PtrToStringUTF8(sqlite3_column_text(stmt,0))??"";
                }finally{if(stmt!=IntPtr.Zero)sqlite3_finalize(stmt);}
            }
            const string filter=" FROM threads WHERE archived=0 AND source NOT LIKE '%subagent%'";
            return new(int.TryParse(Read("SELECT count(*) FROM projects"),out int n)?n:-1,
                int.TryParse(Read("SELECT count(*)"+filter),out int t)?t:-1,
                Guid.TryParse(Read("SELECT id"+filter+" ORDER BY updated_at DESC,created_at DESC LIMIT 1"),out var id)?id:null);
        }catch{return new(-1,-1,null);}
        finally{if(db!=IntPtr.Zero)sqlite3_close(db);}
    }
    public static List<LocalTask> Load(string home)
    {
        var result=new List<LocalTask>();
        string path=Path.Combine(home,"state_5.sqlite");
        if(!File.Exists(path))return result;
        IntPtr db=IntPtr.Zero,stmt=IntPtr.Zero;
        try
        {
            if(sqlite3_open_v2(path,out db,1,IntPtr.Zero)!=0) throw new MultiException("无法只读打开任务索引。");
            sqlite3_busy_timeout(db,1500);
            const string sql="SELECT id,substr(coalesce(nullif(name,''),title,''),1,180),cwd,updated_at FROM threads WHERE archived=0 AND source NOT LIKE '%subagent%' ORDER BY updated_at DESC,created_at DESC";
            if(sqlite3_prepare_v2(db,sql,-1,out stmt,IntPtr.Zero)!=0) throw new MultiException("此版本的本地任务索引暂不兼容。");
            string Col(int n)=>Marshal.PtrToStringUTF8(sqlite3_column_text(stmt,n))??"";
            int rc;
            while((rc=sqlite3_step(stmt))==100){
                if(!Guid.TryParse(Col(0),out var id)||!long.TryParse(Col(3),out var time)||time<0||time>253402300799)continue;
                string name=Col(1).Replace('\n',' ').Replace('\r',' ').Trim();
                string cwd=Col(2).TrimEnd('\\','/');
                result.Add(new LocalTask(id,name.Length==0?"未命名任务":name,Path.GetFileName(cwd),time));
            }
            if(rc!=101) throw new MultiException("任务索引正在使用，请稍后再试。");
            return result;
        }
        finally {if(stmt!=IntPtr.Zero)sqlite3_finalize(stmt);if(db!=IntPtr.Zero)sqlite3_close(db);}
    }
}
