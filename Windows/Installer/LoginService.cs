// ScreenWeave login-screen input service (compiled for the Windows inbox CLR, C# 5).
//
//   ScreenWeave.Login.exe --service <Sid>   LocalSystem auto-start service (this file)
//   ScreenWeave.Login.exe --host ...        privileged helper (LoginHost.cs, owned by host agent)
//   ScreenWeave.Login.exe --install/--remove/--check   setup (LoginSetup.cs)
//
// The service watches the active console session and keeps exactly one helper
// alive in it, launched from winlogon.exe's token:
//   --host --agent   <Sid>  when an interactive user is logged in (pipe server only)
//   --host --console <Sid>  at the logon screen (owns the core and injects input)
// It never handles an identity or a PIN itself and logs no secret material.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace ScreenWeave {

// Paths and names shared by the service and setup code. Mirrored (by hand) in
// Windows/LoginPackage.cs for the desktop; the contract is the single source.
internal static class LoginSvcPaths {
    internal const string ExeName="ScreenWeave.Login.exe";
    internal const string CoreDll="screenweave.dll";
    internal const string DataFile="desk-v1.json";
    internal const string IdentityFile="identity.v1";
    internal const string PipePrefix="ScreenWeave.LoginInput.v1.";
    internal const string ServicePrefix="ScreenWeave.Login.";
    internal const string ServiceDisplay="ScreenWeave Login";
    internal const string InstallParent="ScreenWeave.Login";
    internal const string DataParent="ScreenWeave";
    internal const string DataLeaf="Login";
    internal const string PreferenceFile="login-input.off";
    internal const string TempPrefix="~sw-login-";
    internal const int MaxProfileBytes=2*1024*1024;
    internal const int MaxIdentityBytes=16*1024;
    internal static readonly string Self=Assembly.GetExecutingAssembly().Location;

    internal static string ProgramFilesBase { get { return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles); } }
    internal static string ProgramFilesRoot { get { return Path.Combine(ProgramFilesBase,InstallParent); } }
    internal static string InstallDir(string sid) { return Path.Combine(ProgramFilesRoot,sid); }
    internal static string ProgramDataBase { get { return Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData); } }
    internal static string DataRoot { get { return Path.Combine(Path.Combine(ProgramDataBase,DataParent),DataLeaf); } }
    internal static string DataDir(string sid) { return Path.Combine(DataRoot,sid); }
    internal static string ProfileDir(string sid) { return Path.Combine(DataDir(sid),"profile"); }
    internal static string ProfilePath(string sid) { return Path.Combine(ProfileDir(sid),DataFile); }
    internal static string IdentityPath(string sid) { return Path.Combine(DataDir(sid),IdentityFile); }
    internal static string ServiceName(string sid) { return ServicePrefix+Hash(sid).Substring(0,12); }
    internal static string PipeName(string sid) { return PipePrefix+sid; }
    internal static string StopEventName(string sid) { return "Global\\ScreenWeave.Login.Stop."+sid; }

    internal static string Hash(string text) {
        using(var sha=SHA256.Create()) {
            byte[] b=sha.ComputeHash(Encoding.UTF8.GetBytes(text));
            var sb=new StringBuilder(b.Length*2);
            for(int i=0;i<b.Length;i++)sb.Append(b[i].ToString("x2"));
            return sb.ToString();
        }
    }

    // A canonical user SID string. Everything that becomes a path segment or
    // a service-name suffix goes through this first.
    internal static bool ValidSid(string sid) {
        if(String.IsNullOrEmpty(sid)||sid.Length<5||sid.Length>184||sid[0]!='S')return false;
        for(int i=0;i<sid.Length;i++){
            char c=sid[i];
            if(!((c>='0'&&c<='9')||c=='-'||c=='S'))return false;
        }
        try {
            var s=new SecurityIdentifier(sid);
            return String.Equals(s.Value,sid,StringComparison.Ordinal);
        } catch { return false; }
    }

    internal static bool IsPlain(string path) {
        try { return (File.GetAttributes(path)&FileAttributes.ReparsePoint)==0; }
        catch { return false; }
    }

    // True when every existing component from root (inclusive) down to the last
    // part is a plain file or directory (no reparse points anywhere).
    internal static bool PlainChain(string root,params string[] parts) {
        string cur=root;
        if(!IsPlain(cur))return false;
        for(int i=0;i<parts.Length;i++) {
            cur=Path.Combine(cur,parts[i]);
            if(!IsPlain(cur))return false;
        }
        return true;
    }

    internal static bool Under(string path,string root) {
        if(String.IsNullOrEmpty(path)||String.IsNullOrEmpty(root))return false;
        string r=root.TrimEnd('\\');
        if(path.Length<=r.Length)return false;
        return path.StartsWith(r+"\\",StringComparison.OrdinalIgnoreCase);
    }
}

// Native interop, ACL and atomic-file helpers used by the service and setup.
internal static class LoginSvcInterop {
    internal const uint PROCESS_QUERY_LIMITED_INFORMATION=0x1000;
    internal const uint TOKEN_DUPLICATE=0x0002,TOKEN_QUERY=0x0008,TOKEN_ASSIGN_PRIMARY=0x0001,TOKEN_ADJUST_PRIVILEGES=0x0020,TOKEN_ALL_ACCESS=0xF01FF;
    internal const uint SE_PRIVILEGE_ENABLED=0x2;
    internal const int TokenUIAccess=26;
    internal const uint CREATE_UNICODE_ENVIRONMENT=0x00000400,CREATE_NO_WINDOW=0x08000000;
    internal const uint WAIT_TIMEOUT=0x00000102,WAIT_OBJECT_0=0;
    internal const uint TH32CS_SNAPPROCESS=0x2;
    internal const int WTSUserName=5;
    internal const uint INVALID_SESSION=0xFFFFFFFF;
    internal const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE=0x2000;
    internal const int JobObjectExtendedLimitInformation=9;
    internal const uint STILL_ACTIVE=259;

    // Dedicated directories created by our elevated installer.
    // Protected DACLs only; the owner stays the creating elevated account
    // (Administrators), which AclProtected accepts.
    // Use explicit FileSystemRights rather than generic GRGX. Re-applying a
    // generic-rights SDDL to an existing directory makes Windows split the
    // read/execute ACE into a non-inherited rule plus an inherit-only generic
    // rule, which then fails the protected-ACL check on an update.
    internal const string InstallDirSddl="D:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)";
    internal const string InstallFileSddl="D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x1200a9;;;BU)";
    internal const string DataDirSddl="D:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)";
    internal const string DataFileSddl="D:P(A;;FA;;;SY)(A;;FA;;;BA)";

    // ---- kernel32 ----
    [DllImport("kernel32.dll",SetLastError=true)] static extern IntPtr OpenProcess(uint access,bool inherit,int pid);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll",SetLastError=true)] static extern uint WaitForSingleObject(IntPtr h,uint ms);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool TerminateProcess(IntPtr h,uint code);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("kernel32.dll",SetLastError=true)] static extern IntPtr CreateToolhelp32Snapshot(uint flags,uint pid);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern bool Process32FirstW(IntPtr snap,ref PROCESSENTRY32W entry);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern bool Process32NextW(IntPtr snap,ref PROCESSENTRY32W entry);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool ProcessIdToSessionId(uint pid,out uint session);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern bool QueryFullProcessImageNameW(IntPtr h,uint flags,StringBuilder name,ref uint size);
    [DllImport("kernel32.dll",SetLastError=true)] static extern IntPtr CreateJobObjectW(IntPtr attrs,string name);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool SetInformationJobObject(IntPtr job,int infoClass,IntPtr info,uint length);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool AssignProcessToJobObject(IntPtr job,IntPtr process);
    [DllImport("kernel32.dll",SetLastError=true)] static extern IntPtr LocalFree(IntPtr p);

    // ---- advapi32 ----
    [DllImport("advapi32.dll",SetLastError=true)] static extern bool OpenProcessToken(IntPtr process,uint access,out IntPtr token);
    [DllImport("advapi32.dll",SetLastError=true)] static extern bool GetTokenInformation(IntPtr token,int info,IntPtr buffer,int length,out int returned);
    [DllImport("advapi32.dll",SetLastError=true)] static extern bool DuplicateTokenEx(IntPtr existing,uint access,IntPtr attrs,int impersonationLevel,int tokenType,out IntPtr duplicate);
    [DllImport("advapi32.dll",SetLastError=true)] static extern bool SetTokenInformation(IntPtr token,int info,ref uint value,int length);
    [DllImport("advapi32.dll",SetLastError=true)] static extern bool AdjustTokenPrivileges(IntPtr token,bool disableAll,ref TOKEN_PRIVILEGES state,int length,IntPtr previous,IntPtr returnedLength);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern bool LookupPrivilegeValueW(string system,string name,out LUID luid);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern bool ConvertSidToStringSidW(IntPtr sid,out IntPtr text);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern bool ConvertStringSidToSidW(string text,out IntPtr sid);

    // ---- userenv ----
    [DllImport("userenv.dll",SetLastError=true)] static extern bool CreateEnvironmentBlock(out IntPtr env,IntPtr token,bool inherit);
    [DllImport("userenv.dll",SetLastError=true)] static extern bool DestroyEnvironmentBlock(IntPtr env);

    // ---- wtsapi32 ----
    [DllImport("wtsapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern bool WTSQuerySessionInformationW(IntPtr server,int session,int infoClass,out IntPtr buffer,out int bytes);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr buffer);

    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct PROCESSENTRY32W {
        public uint dwSize,cntUsage,th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID,cntThreads,th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=260)] public string szExeFile;
    }
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct STARTUPINFOW {
        public int cb;
        public IntPtr lpReserved;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpDesktop;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpTitle;
        public int dwX,dwY,dwXSize,dwYSize,dwXCountChars,dwYCountChars,dwFillAttribute,dwFlags;
        public short wShowWindow,cbReserved2;
        public IntPtr lpReserved2,lpStdInput,lpStdOutput,lpStdError;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION { public IntPtr hProcess,hThread; public int dwProcessId,dwThreadId; }
    [StructLayout(LayoutKind.Sequential)]
    struct LUID { public uint LowPart; public int HighPart; }
    [StructLayout(LayoutKind.Sequential)]
    struct TOKEN_PRIVILEGES { public uint PrivilegeCount; public LUID Luid; public uint Attributes; }
    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_BASIC_LIMIT_INFORMATION {
        public long PerProcessUserTimeLimit,PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize,MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass,SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct IO_COUNTERS {
        public ulong ReadOperationCount,WriteOperationCount,OtherOperationCount,ReadTransferCount,WriteTransferCount,OtherTransferCount;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit,JobMemoryLimit,PeakProcessMemoryUsed,PeakJobMemoryUsed;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct TOKEN_USER { public IntPtr Sid; public uint Attributes; }

    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool CreateProcessAsUserW(IntPtr token,string application,StringBuilder commandLine,IntPtr processAttributes,IntPtr threadAttributes,
        bool inheritHandles,uint creationFlags,IntPtr environment,string currentDirectory,ref STARTUPINFOW startupInfo,out PROCESS_INFORMATION processInformation);

    // ---- process / session queries ----
    internal static uint ActiveConsoleSession() { return WTSGetActiveConsoleSessionId(); }

    internal static string QueryUserName(uint session) {
        IntPtr buffer; int bytes;
        if(!WTSQuerySessionInformationW(IntPtr.Zero,(int)session,WTSUserName,out buffer,out bytes)||buffer==IntPtr.Zero)return "";
        try {
            if(bytes<=0)return "";
            string s=Marshal.PtrToStringUni(buffer);
            return s==null?"":s.Trim();
        } finally { WTSFreeMemory(buffer); }
    }

    internal static void FindSessionProcesses(uint session,out uint winlogonPid,out uint explorerPid) {
        winlogonPid=0;explorerPid=0;
        IntPtr snap=CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS,0);
        if(snap==IntPtr.Zero||snap==new IntPtr(-1))return;
        try {
            var e=new PROCESSENTRY32W();
            e.dwSize=(uint)Marshal.SizeOf(typeof(PROCESSENTRY32W));
            if(!Process32FirstW(snap,ref e))return;
            do {
                string name=e.szExeFile;
                bool wl=String.Equals(name,"winlogon.exe",StringComparison.OrdinalIgnoreCase);
                bool ex=String.Equals(name,"explorer.exe",StringComparison.OrdinalIgnoreCase);
                if(!wl&&!ex)continue;
                uint sid;
                if(!ProcessIdToSessionId(e.th32ProcessID,out sid)||sid!=session)continue;
                if(wl&&winlogonPid==0)winlogonPid=e.th32ProcessID;
                if(ex&&explorerPid==0)explorerPid=e.th32ProcessID;
            } while(Process32NextW(snap,ref e));
        } finally { CloseHandle(snap); }
    }

    internal static string ProcessImage(int pid) {
        IntPtr h=OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION,false,pid);
        if(h==IntPtr.Zero)return "";
        try {
            var sb=new StringBuilder(1024);
            uint size=(uint)sb.Capacity;
            if(!QueryFullProcessImageNameW(h,0,sb,ref size))return "";
            return sb.ToString();
        } finally { CloseHandle(h); }
    }

    // SID of the user that owns the process token (never the caller's SID).
    internal static string ProcessUserSid(int pid) {
        IntPtr h=OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION,false,pid);
        if(h==IntPtr.Zero)return "";
        IntPtr token=IntPtr.Zero,buf=IntPtr.Zero;
        try {
            if(!OpenProcessToken(h,TOKEN_QUERY,out token))return "";
            int needed=0;
            GetTokenInformation(token,1,IntPtr.Zero,0,out needed);
            if(needed<=0||needed>4096)return "";
            buf=Marshal.AllocHGlobal(needed);
            if(!GetTokenInformation(token,1,buf,needed,out needed))return "";
            IntPtr sid=Marshal.ReadIntPtr(buf);
            if(sid==IntPtr.Zero)return "";
            IntPtr text;
            if(!ConvertSidToStringSidW(sid,out text)||text==IntPtr.Zero)return "";
            try { return Marshal.PtrToStringUni(text)??""; }
            finally { LocalFree(text); }
        } finally {
            if(buf!=IntPtr.Zero)Marshal.FreeHGlobal(buf);
            if(token!=IntPtr.Zero)CloseHandle(token);
            CloseHandle(h);
        }
    }

    // ---- token / launch ----
    internal static void EnablePrivileges() {
        IntPtr token;
        if(!OpenProcessToken(GetCurrentProcess(),TOKEN_ADJUST_PRIVILEGES|TOKEN_QUERY,out token))return;
        try {
            string[] names={"SeAssignPrimaryTokenPrivilege","SeIncreaseQuotaPrivilege","SeTcbPrivilege","SeDebugPrivilege"};
            for(int i=0;i<names.Length;i++) {
                LUID luid;
                if(!LookupPrivilegeValueW(null,names[i],out luid))continue;
                var tp=new TOKEN_PRIVILEGES();
                tp.PrivilegeCount=1;tp.Luid=luid;tp.Attributes=SE_PRIVILEGE_ENABLED;
                AdjustTokenPrivileges(token,false,ref tp,0,IntPtr.Zero,IntPtr.Zero);
                // ERROR_NOT_ALL_ASSIGNED is ignored: absent privileges are optional.
            }
        } finally { CloseHandle(token); }
    }

    internal static bool IsAlive(IntPtr hProcess) {
        return hProcess!=IntPtr.Zero&&WaitForSingleObject(hProcess,0)==WAIT_TIMEOUT;
    }

    // Launches exe as SYSTEM in the active console session using a primary
    // token duplicated from that session's winlogon.exe. The returned process
    // handle stays open for the caller; the job handle kills the helper (and
    // anything it starts) when closed, even if the service is terminated hard.
    internal static bool LaunchAsSystem(string exe,string arguments,string workDir,uint winlogonPid,out int pid,out IntPtr process,out IntPtr job,out string error) {
        pid=0;process=IntPtr.Zero;job=IntPtr.Zero;error="";
        IntPtr hProc=OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION,false,(int)winlogonPid);
        if(hProc==IntPtr.Zero){error="OpenProcess(winlogon)="+Marshal.GetLastWin32Error();return false;}
        IntPtr hToken=IntPtr.Zero,hDup=IntPtr.Zero,env=IntPtr.Zero;
        try {
            if(!OpenProcessToken(hProc,TOKEN_DUPLICATE|TOKEN_QUERY|TOKEN_ASSIGN_PRIMARY,out hToken)){error="OpenProcessToken="+Marshal.GetLastWin32Error();return false;}
            const int SecurityImpersonation=2,TokenPrimary=1;
            if(!DuplicateTokenEx(hToken,TOKEN_ALL_ACCESS,IntPtr.Zero,SecurityImpersonation,TokenPrimary,out hDup)){error="DuplicateTokenEx="+Marshal.GetLastWin32Error();return false;}
            uint uiAccess=1;
            SetTokenInformation(hDup,TokenUIAccess,ref uiAccess,4); // best effort; ignored on failure
            if(!CreateEnvironmentBlock(out env,hDup,false))env=IntPtr.Zero;

            var si=new STARTUPINFOW();
            si.cb=Marshal.SizeOf(typeof(STARTUPINFOW));
            si.lpDesktop="winsta0\\Default";
            var cmd=new StringBuilder("\""+exe+"\" "+arguments);
            var pi=new PROCESS_INFORMATION();
            uint flags=CREATE_UNICODE_ENVIRONMENT|CREATE_NO_WINDOW;
            bool ok=CreateProcessAsUserW(hDup,exe,cmd,IntPtr.Zero,IntPtr.Zero,false,flags,env,workDir,ref si,out pi);
            if(!ok){error="CreateProcessAsUser="+Marshal.GetLastWin32Error();return false;}
            CloseHandle(pi.hThread);
            process=pi.hProcess;pid=pi.dwProcessId;

            IntPtr newJob=CreateJobObjectW(IntPtr.Zero,null);
            if(newJob!=IntPtr.Zero) {
                var info=new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                info.BasicLimitInformation.LimitFlags=JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
                int len=Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
                IntPtr mem=Marshal.AllocHGlobal(len);
                try {
                    Marshal.StructureToPtr(info,mem,false);
                    if(!SetInformationJobObject(newJob,JobObjectExtendedLimitInformation,mem,(uint)len)||!AssignProcessToJobObject(newJob,process)) {
                        CloseHandle(newJob);newJob=IntPtr.Zero; // job is an extra guard only
                    }
                } finally { Marshal.FreeHGlobal(mem); }
            }
            job=newJob;
            return true;
        } catch {
            if(process!=IntPtr.Zero){CloseHandle(process);process=IntPtr.Zero;}
            error="launch exception";return false;
        } finally {
            if(env!=IntPtr.Zero)DestroyEnvironmentBlock(env);
            if(hDup!=IntPtr.Zero)CloseHandle(hDup);
            if(hToken!=IntPtr.Zero)CloseHandle(hToken);
            CloseHandle(hProc);
        }
    }

    internal static void StopProcess(IntPtr process,IntPtr job,EventWaitHandle graceful) {
        // Give the helper's injector thread a short chance to release any
        // synthetic key/button on the active input desktop before the process
        // is terminated. This is best effort; a hung helper is still killed.
        if(graceful!=null){ try { graceful.Set(); } catch {} }
        if(process!=IntPtr.Zero) {
            try {
                if(graceful==null||WaitForSingleObject(process,700)!=WAIT_OBJECT_0)
                    TerminateProcess(process,1);
                WaitForSingleObject(process,3000);
            } catch {}
            CloseHandle(process);
        }
        if(job!=IntPtr.Zero)CloseHandle(job); // kills anything left in the job
        if(graceful!=null){ try { graceful.Reset(); } catch {} }
    }

    // ---- ACL / atomic files ----
    internal static DirectorySecurity DirectoryAcl(string sddl) {
        var sec=new DirectorySecurity();sec.SetSecurityDescriptorSddlForm(sddl);return sec;
    }
    internal static FileSecurity FileAcl(string sddl) {
        var sec=new FileSecurity();sec.SetSecurityDescriptorSddlForm(sddl);return sec;
    }

    // Creates the directory with the protected ACL or, when it already exists,
    // re-applies it. Refuses reparse points and non-directories.
    internal static void EnsureProtectedDirectory(string path,string sddl) {
        if(File.Exists(path))throw new IOException("not a directory");
        if(Directory.Exists(path)) {
            if(!LoginSvcPaths.IsPlain(path))throw new IOException("reparse point");
            DirectorySecurity current=Directory.GetAccessControl(path);
            current.SetSecurityDescriptorSddlForm(sddl);
            Directory.SetAccessControl(path,current);
        } else {
            Directory.CreateDirectory(path,DirectoryAcl(sddl));
        }
        if(!LoginSvcPaths.IsPlain(path)||!AclProtected(path,true,sddl==InstallDirSddl))throw new UnauthorizedAccessException("unsafe directory ACL");
    }

    // Verifies owner is SYSTEM/Administrators, DACL is protected and only
    // SYSTEM/Administrators (and optionally Builtin Users read/execute) are allowed.
    internal static bool AclProtected(string path,bool directory,bool allowUsersRead) {
        try {
            FileSystemSecurity acl=directory?(FileSystemSecurity)Directory.GetAccessControl(path):(FileSystemSecurity)File.GetAccessControl(path);
            if(!acl.AreAccessRulesProtected)return false;
            string owner=acl.GetOwner(typeof(SecurityIdentifier)).Value;
            if(owner!="S-1-5-18"&&owner!="S-1-5-32-544")return false;
            foreach(FileSystemAccessRule rule in acl.GetAccessRules(true,true,typeof(SecurityIdentifier))) {
                if(rule.AccessControlType!=AccessControlType.Allow)continue;
                string id=rule.IdentityReference.Value;
                if(id=="S-1-5-18"||id=="S-1-5-32-544")continue;
                if(allowUsersRead&&id=="S-1-5-32-545") {
                    const uint rx=0x20000000u|0x10000000u|(uint)(FileSystemRights.ReadAndExecute|FileSystemRights.Synchronize);
                    if(((uint)rule.FileSystemRights&~rx)==0)continue;
                }
                return false;
            }
            return true;
        } catch { return false; }
    }

    // Writes data to dir\dest through a sibling temp file with an explicit
    // protected ACL, then swaps it in atomically. Retries brief locks.
    internal static void WriteProtectedFile(string dir,string dest,byte[] data,string fileSddl,int retries) {
        if(File.Exists(dest)&&!LoginSvcPaths.IsPlain(dest))throw new IOException("unsafe destination");
        string tmp=Path.Combine(dir,LoginSvcPaths.TempPrefix+Guid.NewGuid().ToString("N")+".tmp");
        try {
            using(var fs=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None)) {
                fs.Write(data,0,data.Length);fs.Flush(true);
            }
            FileSecurity current=File.GetAccessControl(tmp);
            current.SetSecurityDescriptorSddlForm(fileSddl);
            File.SetAccessControl(tmp,current);
            if(!AclProtected(tmp,false,fileSddl==InstallFileSddl))throw new UnauthorizedAccessException("unsafe file ACL");
            for(int attempt=0;;attempt++) {
                try {
                    if(File.Exists(dest))File.Replace(tmp,dest,null);
                    else File.Move(tmp,dest);
                    return;
                } catch(IOException) {
                    if(attempt>=retries)throw;
                    Thread.Sleep(150);
                } catch(UnauthorizedAccessException) {
                    if(attempt>=retries)throw;
                    Thread.Sleep(150);
                }
            }
        } finally {
            try { if(File.Exists(tmp))File.Delete(tmp); } catch {}
        }
    }
}

// The LocalSystem auto-start service.
internal sealed class LoginService : ServiceBase {
    readonly string sid, serviceName;
    readonly ManualResetEvent stopEvent=new ManualResetEvent(false);
    Thread worker;
    IntPtr helperProcess=IntPtr.Zero,job=IntPtr.Zero;
    int helperPid;
    int helperSession;
    string helperMode="";
    long helperStarted;
    int failures;
    long retryAfter;
    string profileCache="";
    string lastNote="";
    bool stopping;
    EventWaitHandle helperStop;

    internal LoginService(string sid) {
        this.sid=sid;
        serviceName=LoginSvcPaths.ServiceName(sid);
        ServiceName=serviceName;
        CanStop=true;CanShutdown=true;CanHandlePowerEvent=false;CanHandleSessionChangeEvent=false;CanPauseAndContinue=false;
        AutoLog=false;
        try {
            bool created;
            helperStop=new EventWaitHandle(false,EventResetMode.ManualReset,LoginSvcPaths.StopEventName(sid),out created);
        } catch { helperStop=null; }
    }

    // Called by Main for `--service <Sid>`.
    internal static int RunService(string[] args) {
        if(args.Length!=2||!LoginSvcPaths.ValidSid(args[1]))return 2;
        ServiceBase.Run(new LoginService(args[1]));
        return 0;
    }

    protected override void OnStart(string[] args) {
        try {
            stopEvent.Reset();
            worker=new Thread(Loop);
            worker.IsBackground=true;
            worker.Name="ScreenWeave Login service";
            worker.Start();
        } catch(Exception e) { Log("start failed: "+e.GetType().Name); throw; }
    }

    protected override void OnStop() {
        StopWorker();
    }

    protected override void OnShutdown() {
        StopWorker();
    }

    void StopWorker() {
        if(stopping)return;
        stopping=true;
        try { stopEvent.Set(); } catch {}
        Thread t=worker;
        if(t!=null&&t.IsAlive) { try { t.Join(8000); } catch {} }
        StopHelper();
    }

    protected override void Dispose(bool disposing) {
        if(disposing) {
            try { StopWorker(); } catch {}
            try { stopEvent.Close(); } catch {}
        }
        base.Dispose(disposing);
    }

    void Loop() {
        LoginSvcInterop.EnablePrivileges();
        Log("service started");
        while(!stopping) {
            try { Tick(); }
            catch(Exception e) { Note("tick: "+e.GetType().Name+" "+e.Message); }
            if(stopEvent.WaitOne(500))break;
        }
        StopHelper();
        Log("service stopped");
    }

    // Static helpers shared with setup.
    internal static string ProfileRoot(string sid) {
        try {
            using(var key=Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\"+sid,false)) {
                if(key==null)return "";
                string p=key.GetValue("ProfileImagePath") as string;
                if(String.IsNullOrEmpty(p))return "";
                p=Environment.ExpandEnvironmentVariables(p).Trim();
                if(p.Length==0||!Path.IsPathRooted(p))return "";
                p=Path.GetFullPath(p);
                if(p.Length>3)p=p.TrimEnd('\\');
                if(!Directory.Exists(p)||!LoginSvcPaths.IsPlain(p))return "";
                return p;
            }
        } catch { return ""; }
    }

    // True when the configured user paused login-screen input in the UI.
    internal static bool DisabledByPreference(string profileRoot) {
        if(String.IsNullOrEmpty(profileRoot))return false;
        try {
            string dir=Path.Combine(profileRoot,"AppData");
            dir=Path.Combine(dir,"Local");
            dir=Path.Combine(dir,"ScreenWeave");
            return File.Exists(Path.Combine(dir,LoginSvcPaths.PreferenceFile));
        } catch { return false; }
    }

    string Profile() {
        if(profileCache.Length==0)profileCache=ProfileRoot(sid);
        return profileCache;
    }

    void Tick() {
        uint session=LoginSvcInterop.ActiveConsoleSession();
        if(session==LoginSvcInterop.INVALID_SESSION||session==0) { DropHelper("no active console session");return; }

        // The user's own pause switch also applies before anyone is signed in:
        // never start the logon-screen helper while login input is disabled.
        string profile=Profile();
        if(DisabledByPreference(profile)) { DropHelper("disabled by preference");return; }

        uint winlogonPid,explorerPid;
        LoginSvcInterop.FindSessionProcesses(session,out winlogonPid,out explorerPid);
        // The shell process, not a possibly lingering account name, tells us
        // whether this console session has finished signing in. At first-boot
        // logon (and after logoff) winlogon/LogonUI exist but explorer does not;
        // a locked but signed-in desktop keeps explorer alive.
        bool loggedIn=explorerPid!=0;
        string mode=loggedIn?"agent":"console";
        long now=Stopwatch.GetTimestamp();

        if(helperProcess!=IntPtr.Zero) {
            bool alive=LoginSvcInterop.IsAlive(helperProcess);
            if(alive&&helperMode==mode&&helperSession==(int)session) {
                if(failures!=0&&Ms(helperStarted,now)>=10000)failures=0;
                return;
            }
            bool quick=Ms(helperStarted,now)<5000;
            if(alive) {
                Note("helper mode "+helperMode+" -> "+mode);
                StopHelper();
                failures=0;retryAfter=0;
                // fall through and launch the replacement in this tick
            } else {
                Note("helper exited pid="+helperPid+" code="+HelperExitCode());
                StopHelper();
                if(quick) { failures=failures>=8?8:failures+1; FailDelay(now); } else { failures=0;retryAfter=0; }
                return; // next tick (or retry window) relaunches
            }
        }
        if(now<retryAfter)return;

        if(mode=="console") {
            string reason;
            if(!SyncProfile(sid,out reason))Note("profile not synced: "+reason);
        }
        if(winlogonPid==0) { FailLaunch("no winlogon.exe in session "+session,now);return; }
        string expected=Path.Combine(LoginSvcPaths.InstallDir(sid),LoginSvcPaths.ExeName);
        if(!String.Equals(LoginSvcPaths.Self,expected,StringComparison.OrdinalIgnoreCase)) { FailLaunch("unexpected image path",now);return; }

        string error;
        int pid;IntPtr process,jobHandle;
        string arguments="--host --"+mode+" "+sid;
        if(!LoginSvcInterop.LaunchAsSystem(LoginSvcPaths.Self,arguments,Path.GetDirectoryName(LoginSvcPaths.Self),winlogonPid,out pid,out process,out jobHandle,out error)) {
            FailLaunch(error,now);return;
        }
        job=jobHandle;helperProcess=process;helperPid=pid;helperMode=mode;helperSession=(int)session;helperStarted=Stopwatch.GetTimestamp();
        failures=0;retryAfter=0;
        Log("helper started pid="+pid+" mode="+mode+" session="+session);
    }

    int HelperExitCode() {
        try { uint code; if(GetExitCodeProcess(helperProcess,out code))return (int)code; } catch {}
        return -1;
    }
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool GetExitCodeProcess(IntPtr process,out uint code);

    void FailLaunch(string error,long now) {
        failures=failures>=8?8:failures+1;
        FailDelay(now);
        Note("launch failed ("+failures+"): "+error+" next in "+Ms(retryAfter,now)+"ms");
    }
    void FailDelay(long now) {
        long delayMs=500L<<(failures>5?5:failures);
        if(delayMs>8000)delayMs=8000;
        retryAfter=now+delayMs*Stopwatch.Frequency/1000;
    }

    void DropHelper(string why) {
        if(helperProcess!=IntPtr.Zero) { Note("stopping helper: "+why); StopHelper(); }
    }

    void StopHelper() {
        IntPtr p=helperProcess,j=job;
        helperProcess=IntPtr.Zero;job=IntPtr.Zero;helperPid=0;helperMode="";helperSession=0;
        if(p!=IntPtr.Zero||j!=IntPtr.Zero) { try { LoginSvcInterop.StopProcess(p,j,helperStop); } catch {} }
    }

    static long Ms(long from,long to) {
        if(to<=from)return 0;
        return (to-from)*1000/Stopwatch.Frequency;
    }

    // ---- profile sync (also called by setup for the initial copy) ----
    // Copies <profile>\AppData\Local\ScreenWeave\desk-v1.json into the
    // protected profile directory when it is a plain, bounded JSON object.
    internal static bool SyncProfile(string sid,out string reason) {
        reason="";
        string root=ProfileRoot(sid);
        if(root.Length==0){reason="no profile for sid";return false;}
        string[] parts={"AppData","Local","ScreenWeave",LoginSvcPaths.DataFile};
        if(!LoginSvcPaths.PlainChain(root,parts)){reason="unsafe source path";return false;}
        string source=root;
        for(int i=0;i<parts.Length;i++)source=Path.Combine(source,parts[i]);
        if(!File.Exists(source)){reason="no source profile";return false;}
        var fi=new FileInfo(source);
        if(fi.Length<=0||fi.Length>LoginSvcPaths.MaxProfileBytes){reason="source size";return false;}
        byte[] data;
        try {
            using(var fs=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read)) {
                long len=fs.Length;
                if(len<=0||len>LoginSvcPaths.MaxProfileBytes){reason="source size";return false;}
                data=new byte[(int)len];
                int off=0;
                while(off<data.Length) {
                    int n=fs.Read(data,off,data.Length-off);
                    if(n<=0)break;
                    off+=n;
                }
                if(off!=data.Length){reason="short read";return false;}
            }
        } catch(IOException){reason="source unreadable";return false;}
        catch(UnauthorizedAccessException){reason="source denied";return false;}

        string text;
        try {
            var strict=new UTF8Encoding(false,true);
            text=strict.GetString(data);
        } catch { reason="not utf8";return false; }
        if(text.Length>0&&text[0]=='\uFEFF')text=text.Substring(1);
        try {
            var ser=new JavaScriptSerializer();
            ser.MaxJsonLength=LoginSvcPaths.MaxProfileBytes+4096;
            ser.RecursionLimit=64;
            object parsed=ser.DeserializeObject(text);
            if(!(parsed is Dictionary<string,object>)){reason="not a json object";return false;}
        } catch { reason="invalid json";return false; }

        try {
            string dir=LoginSvcPaths.ProfileDir(sid);
            LoginSvcInterop.EnsureProtectedDirectory(dir,LoginSvcInterop.DataDirSddl);
            LoginSvcInterop.WriteProtectedFile(dir,Path.Combine(dir,LoginSvcPaths.DataFile),data,LoginSvcInterop.DataFileSddl,8);
            return true;
        } catch(Exception e) { reason="write "+e.GetType().Name;return false; }
    }

    // ---- tiny diagnostic log (never identity, keys or PINs) ----
    void Note(string message) {
        if(String.Equals(message,lastNote,StringComparison.Ordinal))return;
        lastNote=message;
        Log(message);
    }

    void Log(string message) {
        try {
            string dir=LoginSvcPaths.DataDir(sid);
            if(!Directory.Exists(dir))return;
            string file=Path.Combine(dir,"service.log");
            try { if(File.Exists(file)&&new FileInfo(file).Length>262144)File.Delete(file+".old"); } catch {}
            string line=DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss")+"Z "+message+Environment.NewLine;
            try { if(File.Exists(file)&&new FileInfo(file).Length>262144)File.Move(file,file+".old"); } catch {}
            File.AppendAllText(file,line,new UTF8Encoding(false));
        } catch {}
    }
}
}
