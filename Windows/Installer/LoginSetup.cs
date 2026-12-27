// ScreenWeave login-screen input: single entry point, installer and uninstaller.
// Compiled for the Windows inbox CLR (C# 5) together with LoginService.cs and
// the privileged helper (LoginHost.cs & co).
//
//   --host --agent|--console <Sid>   helper modes (LoginHost.cs)
//   --check-host                     helper self-tests (no input injected)
//   --service <Sid>                  LocalSystem service (LoginService.cs)
//   --install <desktopPid> <identityTempFile>   elevated, one UAC per enable/update
//   --remove [<Sid>]                 elevated
//   --check [<Sid>]                  read-only status
//
// Exit codes: 0 ok, 2 usage, 3 not elevated, 4 invalid request/unsafe path,
// 5 I/O failure, 6 service control failure, 7 removal incomplete, 10 not installed.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32;

[assembly: AssemblyTitle("ScreenWeave Login")]
[assembly: AssemblyProduct("ScreenWeave")]
[assembly: AssemblyDescription("ScreenWeave login-screen keyboard and mouse support")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("0.3.5.34")]

namespace ScreenWeave {

internal sealed class SetupException : Exception {
    internal readonly int Code;
    internal SetupException(int code,string message) : base(message) { Code=code; }
}

internal static class LoginSetup {
    internal const int Ok=0,Usage=2,NotElevated=3,Invalid=4,IoFailure=5,ScmFailure=6,Incomplete=7,NotInstalled=10;

    // ---- SCM ----
    const uint SC_MANAGER_ALL_ACCESS=0xF003F,SC_MANAGER_CONNECT=0x0001,SERVICE_QUERY_STATUS=0x0004,SERVICE_STOP=0x0020,SERVICE_DELETE=0x10000;
    const uint SERVICE_ALL_ACCESS=0xF01FF,SERVICE_WIN32_OWN_PROCESS=0x10,SERVICE_AUTO_START=2,SERVICE_ERROR_NORMAL=1;
    const int SERVICE_CONTROL_STOP=1;
    const uint SERVICE_STOPPED=1,SERVICE_START_PENDING=2,SERVICE_STOP_PENDING=3,SERVICE_RUNNING=4,SERVICE_CONTINUE_PENDING=5,SERVICE_PAUSE_PENDING=6,SERVICE_PAUSED=7;
    const int ERROR_SERVICE_DOES_NOT_EXIST=1060,ERROR_SERVICE_NOT_ACTIVE=1062,ERROR_SERVICE_ALREADY_RUNNING=1056,ERROR_SERVICE_MARKED_FOR_DELETE=1072;

    [StructLayout(LayoutKind.Sequential)]
    struct SERVICE_STATUS { public uint dwServiceType,dwCurrentState,dwControlsAccepted,dwWin32ExitCode,dwServiceSpecificExitCode,dwCheckPoint,dwWaitHint; }
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct SERVICE_DESCRIPTIONW { [MarshalAs(UnmanagedType.LPWStr)] public string lpDescription; }
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct SERVICE_FAILURE_ACTIONSW { public int dwResetPeriod; [MarshalAs(UnmanagedType.LPWStr)] public string lpRebootMsg; [MarshalAs(UnmanagedType.LPWStr)] public string lpCommand; public int cActions; public IntPtr lpsaActions; }
    [StructLayout(LayoutKind.Sequential)]
    struct SC_ACTION { public int Type; public int Delay; }

    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern IntPtr OpenSCManagerW(string machine,string database,uint access);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern IntPtr OpenServiceW(IntPtr scm,string name,uint access);
    [DllImport("advapi32.dll",SetLastError=true)] static extern bool CloseServiceHandle(IntPtr service);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern IntPtr CreateServiceW(IntPtr scm,string name,string display,uint access,uint serviceType,uint startType,uint errorControl,string binaryPath,string loadOrderGroup,IntPtr tagId,string dependencies,string startName,string password);
    [DllImport("advapi32.dll",SetLastError=true)] static extern bool DeleteService(IntPtr service);
    [DllImport("advapi32.dll",SetLastError=true)] static extern bool ControlService(IntPtr service,uint control,ref SERVICE_STATUS status);
    [DllImport("advapi32.dll",SetLastError=true)] static extern bool StartServiceW(IntPtr service,uint argc,IntPtr argv);
    [DllImport("advapi32.dll",SetLastError=true)] static extern bool QueryServiceStatus(IntPtr service,out SERVICE_STATUS status);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true,EntryPoint="ChangeServiceConfig2W")] static extern bool ChangeServiceDescription(IntPtr service,uint level,ref SERVICE_DESCRIPTIONW info);
    [DllImport("advapi32.dll",SetLastError=true,EntryPoint="ChangeServiceConfig2W")] static extern bool ChangeServiceFailureActions(IntPtr service,uint level,ref SERVICE_FAILURE_ACTIONSW info);
    [DllImport("advapi32.dll",SetLastError=true,EntryPoint="ChangeServiceConfig2W")] static extern bool ChangeServiceFailureFlag(IntPtr service,uint level,ref int flag);

    [STAThread]
    static int Main(string[] args) {
        try {
            if(args.Length>0&&args[0]=="--host")return LoginHost.Run(args);
            if(args.Length==1&&args[0]=="--check-host")return LoginHost.Check()==0?Ok:1;
            return Run(args);
        } catch(Exception e) {
            WriteError(e.GetType().Name);
            return IoFailure;
        }
    }

    // Non-host dispatch. Also callable from tests without touching Main.
    internal static int Run(string[] args) {
        if(args==null||args.Length==0)return Usage;
        string mode=args[0];
        if(mode=="--service") {
            try { return LoginService.RunService(args); }
            catch(Exception e) { WriteError("service: "+e.GetType().Name);return IoFailure; }
        }
        try {
            if(mode=="--install") {
                if(args.Length!=3)return Usage;
                return Install(args[1],args[2]);
            }
            if(mode=="--remove") {
                if(args.Length==1)return Remove(CurrentSid());
                if(args.Length==2&&LoginSvcPaths.ValidSid(args[1]))return Remove(args[1]);
                return Usage;
            }
            if(mode=="--check") {
                if(args.Length==1)return Check(CurrentSid());
                if(args.Length==2&&LoginSvcPaths.ValidSid(args[1]))return Check(args[1]);
                return Usage;
            }
            return Usage;
        } catch(SetupException e) {
            WriteError(e.Message);return e.Code;
        } catch(UnauthorizedAccessException e) {
            WriteError(e.GetType().Name+": "+e.Message);return Invalid;
        } catch(IOException e) {
            WriteError(e.GetType().Name+": "+e.Message);return IoFailure;
        } catch(Exception e) {
            WriteError(e.GetType().Name+": "+e.Message);return IoFailure;
        }
    }

    static void WriteError(string message) {
        try { Console.Error.WriteLine("ScreenWeave Login: "+message); } catch {}
    }

    static bool IsElevated() {
        try {
            using(var id=WindowsIdentity.GetCurrent())return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        } catch { return false; }
    }
    static string CurrentSid() {
        try { using(var id=WindowsIdentity.GetCurrent())return id.User==null?"":id.User.Value; }
        catch { return ""; }
    }

    // ================= install =================
    static int Install(string pidText,string identityArg) {
        if(!IsElevated())return NotElevated;
        int pid;
        if(!Int32.TryParse(pidText,NumberStyles.None,CultureInfo.InvariantCulture,out pid)||pid<=0)return Usage;
        if(pid==Process.GetCurrentProcess().Id)return Invalid;

        // The desktop that asked for this elevation, its image and its user.
        string exePath=LoginSvcInterop.ProcessImage(pid);
        if(exePath.Length==0)return Invalid;
        string sid=LoginSvcInterop.ProcessUserSid(pid);
        if(!LoginSvcPaths.ValidSid(sid))return Invalid;
        string profile=LoginService.ProfileRoot(sid);
        if(profile.Length==0)return Invalid;
        if(!IsAllowedDesktopPath(exePath,profile))return Invalid;
        string desktopDir=Path.GetDirectoryName(exePath);

        // Identity text: a plain bounded file inside the desktop user's own
        // ScreenWeave folder, placed there for this one elevation.
        string localSW=Path.Combine(Path.Combine(Path.Combine(profile,"AppData"),"Local"),"ScreenWeave");
        string idFull;
        try { idFull=Path.GetFullPath(identityArg); } catch { return Invalid; }
        if(!String.Equals(idFull,identityArg,StringComparison.OrdinalIgnoreCase))return Invalid;
        if(!LoginSvcPaths.Under(idFull,localSW))return Invalid;
        if(!PlainBelow(profile,localSW))return Invalid;
        string[] idSegs=idFull.Substring(localSW.Length+1).Split('\\');
        string walk=localSW;
        for(int i=0;i<idSegs.Length;i++) {
            if(idSegs[i].Length==0||idSegs[i]=="."||idSegs[i]=="..")return Invalid;
            walk=Path.Combine(walk,idSegs[i]);
            if(!LoginSvcPaths.IsPlain(walk))return Invalid;
        }
        if(!File.Exists(idFull))return Invalid;
        var idInfo=new FileInfo(idFull);
        if(idInfo.Length<=0||idInfo.Length>LoginSvcPaths.MaxIdentityBytes)return Invalid;
        byte[] idRaw=File.ReadAllBytes(idFull);
        string identity;
        try { identity=new UTF8Encoding(false,true).GetString(idRaw); } catch { return Invalid; }
        if(!ValidIdentity(identity))return Invalid;

        // Companion core DLL from the desktop directory.
        string dllSource=Path.Combine(desktopDir,LoginSvcPaths.CoreDll);
        if(!LoginSvcPaths.IsPlain(dllSource)||!File.Exists(dllSource))return Invalid;
        long dllLen=new FileInfo(dllSource).Length;
        if(dllLen<65536||dllLen>256L*1024*1024)return Invalid;
        byte[] dllBytes=File.ReadAllBytes(dllSource);
        if(!CoreDllValid(dllBytes))return Invalid;
        byte[] exeBytes=File.ReadAllBytes(LoginSvcPaths.Self);
        if(exeBytes.Length<8192||exeBytes.Length>64*1024*1024||exeBytes[0]!=0x4D||exeBytes[1]!=0x5A)throw new SetupException(IoFailure,"login executable unreadable");

        // Canonical destinations.
        string name=LoginSvcPaths.ServiceName(sid);
        string pfBase=LoginSvcPaths.ProgramFilesBase;
        string installParent=LoginSvcPaths.ProgramFilesRoot;
        string installDir=LoginSvcPaths.InstallDir(sid);
        string pdBase=LoginSvcPaths.ProgramDataBase;
        string dataBase=Path.Combine(pdBase,LoginSvcPaths.DataParent);
        string dataRoot=LoginSvcPaths.DataRoot;
        string dataDir=LoginSvcPaths.DataDir(sid);
        string profileDir=LoginSvcPaths.ProfileDir(sid);
        if(!SafeAncestors(pfBase,new[]{"ScreenWeave.Login",sid},installDir))return Invalid;
        if(!SafeAncestors(pdBase,new[]{"ScreenWeave","Login",sid,"profile"},profileDir))return Invalid;
        if(!Directory.Exists(pfBase)||!LoginSvcPaths.IsPlain(pfBase))return Invalid;
        if(!Directory.Exists(pdBase)||!LoginSvcPaths.IsPlain(pdBase))return Invalid;

        // Create or tighten the protected directories first. This does not
        // disturb a still-running old service and fails safely before any
        // existing registration or binary is removed.
        LoginSvcInterop.EnsureProtectedDirectory(installParent,LoginSvcInterop.InstallDirSddl);
        LoginSvcInterop.EnsureProtectedDirectory(installDir,LoginSvcInterop.InstallDirSddl);
        LoginSvcInterop.EnsureProtectedDirectory(dataBase,LoginSvcInterop.DataDirSddl);
        LoginSvcInterop.EnsureProtectedDirectory(dataRoot,LoginSvcInterop.DataDirSddl);
        LoginSvcInterop.EnsureProtectedDirectory(dataDir,LoginSvcInterop.DataDirSddl);
        LoginSvcInterop.EnsureProtectedDirectory(profileDir,LoginSvcInterop.DataDirSddl);

        // Stop and unregister any previous installation before touching files.
        int scmError;
        if(!StopAndDeleteService(name,out scmError))throw new SetupException(ScmFailure,"service stop/delete error "+scmError);

        string exeDest=Path.Combine(installDir,LoginSvcPaths.ExeName);
        string dllDest=Path.Combine(installDir,LoginSvcPaths.CoreDll);
        byte[] oldExe=ReadPlainIfExists(exeDest);
        byte[] oldDll=ReadPlainIfExists(dllDest);

        bool replaced=false;
        try {
            CleanStaleTemp(installDir);
            LoginSvcInterop.WriteProtectedFile(installDir,exeDest,exeBytes,LoginSvcInterop.InstallFileSddl,30);
            LoginSvcInterop.WriteProtectedFile(installDir,dllDest,dllBytes,LoginSvcInterop.InstallFileSddl,30);
            replaced=true;

            // Identity in the protected data directory.
            LoginSvcInterop.WriteProtectedFile(dataDir,LoginSvcPaths.IdentityPath(sid),Encoding.UTF8.GetBytes(identity),LoginSvcInterop.DataFileSddl,10);
            // Initial profile copy; absence is fine (the service retries before each console launch).
            string reason;
            LoginService.SyncProfile(sid,out reason);

            int regError=RegisterAndStart(name,sid,exeDest);
            if(regError!=0)throw new SetupException(ScmFailure,"service registration error "+regError);
            return Ok;
        } catch(Exception e) {
            if(replaced)Rollback(name,sid,installDir,exeDest,dllDest,oldExe,oldDll);
            if(e is SetupException)throw;
            if(e is UnauthorizedAccessException)throw new SetupException(Invalid,"access denied: "+e.Message);
            if(e is IOException)throw new SetupException(IoFailure,e.Message);
            throw;
        }
    }

    static byte[] ReadPlainIfExists(string path) {
        if(!File.Exists(path))return null;
        if(!LoginSvcPaths.IsPlain(path))throw new SetupException(Invalid,"unsafe existing file");
        return File.ReadAllBytes(path);
    }

    static void CleanStaleTemp(string dir) {
        try {
            foreach(string entry in Directory.GetFiles(dir,LoginSvcPaths.TempPrefix+"*.tmp")) {
                if(!LoginSvcPaths.IsPlain(entry))continue;
                try { File.Delete(entry); } catch {}
            }
        } catch {}
    }

    // Best-effort restore of the previous binaries and service if an update fails midway.
    static void Rollback(string name,string sid,string installDir,string exeDest,string dllDest,byte[] oldExe,byte[] oldDll) {
        try {
            if(oldExe!=null)LoginSvcInterop.WriteProtectedFile(installDir,exeDest,oldExe,LoginSvcInterop.InstallFileSddl,10);
            if(oldDll!=null)LoginSvcInterop.WriteProtectedFile(installDir,dllDest,oldDll,LoginSvcInterop.InstallFileSddl,10);
            if(oldExe!=null) {
                int ignored;
                StopAndDeleteService(name,out ignored);
                RegisterAndStart(name,sid,exeDest);
            }
        } catch {}
    }

    // Identity text from the desktop core is short printable ASCII (base64-like).
    static bool ValidIdentity(string identity) {
        if(String.IsNullOrEmpty(identity)||identity.Length>LoginSvcPaths.MaxIdentityBytes||identity.Length<8)return false;
        for(int i=0;i<identity.Length;i++) {
            char c=identity[i];
            if(c<0x21||c>0x7E)return false;
        }
        return true;
    }

    // The desktop image must be the real ScreenWeave.Desktop.exe living below
    // the desktop user's per-user Programs folder or a Program Files folder,
    // with no reparse points between that root and the file.
    static bool IsAllowedDesktopPath(string exePath,string profile) {
        try {
            string full=Path.GetFullPath(exePath);
            if(!String.Equals(full,exePath,StringComparison.OrdinalIgnoreCase))return false;
            if(!String.Equals(Path.GetFileName(full),"ScreenWeave.Desktop.exe",StringComparison.OrdinalIgnoreCase))return false;
            if(!File.Exists(full)||!LoginSvcPaths.IsPlain(full))return false;
            string dir=Path.GetDirectoryName(full);
            string localPrograms=Path.Combine(Path.Combine(Path.Combine(profile,"AppData"),"Local"),"Programs");
            if(Directory.Exists(localPrograms)&&LoginSvcPaths.Under(dir,localPrograms)&&PlainBelow(localPrograms,dir))return true;
            string[] roots=ProgramRoots();
            for(int i=0;i<roots.Length;i++) {
                if(Directory.Exists(roots[i])&&LoginSvcPaths.Under(dir,roots[i])&&PlainBelow(roots[i],dir))return true;
            }
            return false;
        } catch { return false; }
    }

    static string[] ProgramRoots() {
        var list=new List<string>();
        AddRoot(list,Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        AddRoot(list,Environment.GetEnvironmentVariable("ProgramW6432"));
        return list.ToArray();
    }
    static void AddRoot(List<string> list,string path) {
        if(String.IsNullOrEmpty(path))return;
        try {
            string p=Path.GetFullPath(path).TrimEnd('\\');
            for(int i=0;i<list.Count;i++)if(String.Equals(list[i],p,StringComparison.OrdinalIgnoreCase))return;
            list.Add(p);
        } catch {}
    }

    // baseDir and every existing component below it down to dir are plain directories.
    static bool PlainBelow(string baseDir,string dir) {
        try {
            string b=Path.GetFullPath(baseDir).TrimEnd('\\');
            string d=Path.GetFullPath(dir).TrimEnd('\\');
            if(!Directory.Exists(b)||!LoginSvcPaths.IsPlain(b))return false;
            if(String.Equals(d,b,StringComparison.OrdinalIgnoreCase))return true;
            if(!d.StartsWith(b+"\\",StringComparison.OrdinalIgnoreCase))return false;
            string cur=b;
            string[] segs=d.Substring(b.Length+1).Split('\\');
            for(int i=0;i<segs.Length;i++) {
                if(segs[i].Length==0||segs[i]=="."||segs[i]=="..")return false;
                cur=Path.Combine(cur,segs[i]);
                if(!Directory.Exists(cur)||!LoginSvcPaths.IsPlain(cur))return false;
            }
            return true;
        } catch { return false; }
    }

    // Verifies base\part0\part1... equals leaf and that every existing component
    // is a plain directory (no files, no reparse points anywhere on the chain).
    static bool SafeAncestors(string baseDir,string[] parts,string leaf) {
        try {
            if(!Directory.Exists(baseDir)||!LoginSvcPaths.IsPlain(baseDir))return false;
            string cur=baseDir;
            for(int i=0;i<parts.Length;i++) {
                string p=parts[i];
                if(String.IsNullOrEmpty(p)||p=="."||p==".."||p.IndexOf('\\')>=0||p.IndexOf('/')>=0)return false;
                cur=Path.Combine(cur,p);
                if(File.Exists(cur))return false;
                if(Directory.Exists(cur)&&!LoginSvcPaths.IsPlain(cur))return false;
            }
            return String.Equals(cur,leaf,StringComparison.OrdinalIgnoreCase);
        } catch { return false; }
    }

    // ---- PE export check for screenweave.dll (x64, exports sw_call) ----
    static bool CoreDllValid(byte[] b) {
        try {
            if(b.Length<0x100||b[0]!=0x4D||b[1]!=0x5A)return false;
            int lfanew=BitConverter.ToInt32(b,0x3C);
            if(lfanew<=0||lfanew+24>b.Length)return false;
            if(b[lfanew]!=0x50||b[lfanew+1]!=0x45||b[lfanew+2]!=0||b[lfanew+3]!=0)return false;
            int coff=lfanew+4;
            if(BitConverter.ToUInt16(b,coff)!=0x8664)return false;
            int sections=BitConverter.ToUInt16(b,coff+2);
            int optSize=BitConverter.ToUInt16(b,coff+16);
            int opt=coff+20;
            if(sections<=0||sections>64||opt+optSize>b.Length)return false;
            int magic=BitConverter.ToUInt16(b,opt);
            int dd=magic==0x20B?opt+112:magic==0x10B?opt+96:0;
            if(dd==0||dd+8>opt+optSize)return false;
            uint expRva=BitConverter.ToUInt32(b,dd),expSize=BitConverter.ToUInt32(b,dd+4);
            if(expRva==0||expSize==0)return false;
            int off=RvaToOffset(b,opt+optSize,sections,expRva);
            if(off<0||off+(int)Math.Min(expSize,40u)>b.Length)return false;
            int numNames=BitConverter.ToInt32(b,off+24);
            int namesRva=BitConverter.ToInt32(b,off+32);
            if(numNames<=0||numNames>131072||namesRva<=0)return false;
            int namesOff=RvaToOffset(b,opt+optSize,sections,(uint)namesRva);
            if(namesOff<0)return false;
            for(int i=0;i<numNames;i++) {
                int at=namesOff+i*4;
                if(at+4>b.Length)return false;
                int nameOff=RvaToOffset(b,opt+optSize,sections,BitConverter.ToUInt32(b,at));
                if(nameOff<0||nameOff>=b.Length)continue;
                int end=nameOff;
                while(end<b.Length&&end-nameOff<96&&b[end]!=0)end++;
                if(end-nameOff==7&&Encoding.ASCII.GetString(b,nameOff,7)=="sw_call") {
                    // Refuse a stale core that predates the login-screen ops.
                    // Without this, --install could copy the old DLL from a
                    // still-running previous desktop build and the boot
                    // console host would fail with "unknown op".
                    string text=Encoding.ASCII.GetString(b);
                    return text.Contains("windows_login_ready")
                        && text.Contains("windows_login")
                        && text.Contains("login_host");
                }
            }
            return false;
        } catch { return false; }
    }
    static int RvaToOffset(byte[] b,int secTable,int sections,uint rva) {
        for(int i=0;i<sections;i++) {
            int s=secTable+i*40;
            if(s+40>b.Length)return -1;
            uint vsize=BitConverter.ToUInt32(b,s+8),va=BitConverter.ToUInt32(b,s+12),rawSize=BitConverter.ToUInt32(b,s+16),raw=BitConverter.ToUInt32(b,s+20);
            uint span=Math.Max(vsize,rawSize);
            if(rva>=va&&rva<span+va) {
                long off=(long)raw+(long)(rva-va);
                if(off<0||off>=b.Length)return -1;
                return (int)off;
            }
        }
        return -1;
    }

    // ---- SCM helpers ----
    static bool StopAndDeleteService(string name,out int error) {
        error=0;
        IntPtr scm=OpenSCManagerW(null,null,SC_MANAGER_ALL_ACCESS);
        if(scm==IntPtr.Zero){error=Marshal.GetLastWin32Error();return false;}
        try {
            IntPtr svc=OpenServiceW(scm,name,SERVICE_STOP|SERVICE_QUERY_STATUS|SERVICE_DELETE);
            if(svc==IntPtr.Zero) {
                int e=Marshal.GetLastWin32Error();
                if(e==ERROR_SERVICE_DOES_NOT_EXIST)return true;
                error=e;return false;
            }
            try {
                SERVICE_STATUS st;
                if(!QueryServiceStatus(svc,out st)){error=Marshal.GetLastWin32Error();return false;}
                if(st.dwCurrentState!=SERVICE_STOPPED) {
                    SERVICE_STATUS ignored=new SERVICE_STATUS();
                    if(!ControlService(svc,SERVICE_CONTROL_STOP,ref ignored)) {
                        int e=Marshal.GetLastWin32Error();
                        if(e!=ERROR_SERVICE_NOT_ACTIVE){error=e;return false;}
                    } else if(!WaitStopped(svc,15000)) {
                        error=1053;return false;
                    }
                }
                if(!DeleteService(svc)) {
                    int e=Marshal.GetLastWin32Error();
                    if(e!=ERROR_SERVICE_MARKED_FOR_DELETE){error=e;return false;}
                }
            } finally { CloseServiceHandle(svc); }
            // Deletion is completed asynchronously once handles close.
            for(int i=0;i<80;i++) {
                IntPtr probe=OpenServiceW(scm,name,SERVICE_QUERY_STATUS);
                if(probe==IntPtr.Zero) {
                    int e=Marshal.GetLastWin32Error();
                    if(e==ERROR_SERVICE_DOES_NOT_EXIST)return true;
                    error=e;return false;
                }
                CloseServiceHandle(probe);
                Thread.Sleep(125);
            }
            error=ERROR_SERVICE_MARKED_FOR_DELETE;return false;
        } finally { CloseServiceHandle(scm); }
    }

    static bool WaitStopped(IntPtr svc,int timeoutMs) {
        var sw=Stopwatch.StartNew();
        while(sw.ElapsedMilliseconds<timeoutMs) {
            SERVICE_STATUS st;
            if(!QueryServiceStatus(svc,out st))return false;
            if(st.dwCurrentState==SERVICE_STOPPED)return true;
            Thread.Sleep(100);
        }
        return false;
    }

    static int RegisterAndStart(string name,string sid,string exePath) {
        IntPtr scm=OpenSCManagerW(null,null,SC_MANAGER_ALL_ACCESS);
        if(scm==IntPtr.Zero)return Marshal.GetLastWin32Error();
        IntPtr svc=IntPtr.Zero;
        try {
            string bin="\""+exePath+"\" --service "+sid;
            svc=CreateServiceW(scm,name,LoginSvcPaths.ServiceDisplay,SERVICE_ALL_ACCESS,SERVICE_WIN32_OWN_PROCESS,SERVICE_AUTO_START,SERVICE_ERROR_NORMAL,bin,null,IntPtr.Zero,null,null,null);
            if(svc==IntPtr.Zero)return Marshal.GetLastWin32Error();
            try {
                var desc=new SERVICE_DESCRIPTIONW();
                desc.lpDescription="屏间登录界面键鼠支持。为已配对的 Mac 提供锁屏与开机登录界面的键鼠输入，由屏间桌面程序安装和管理。";
                ChangeServiceDescription(svc,1,ref desc); // best effort
            } catch {}
            try { SetFailureActions(svc); } catch {}
            if(!StartServiceW(svc,0,IntPtr.Zero)) {
                int e=Marshal.GetLastWin32Error();
                if(e!=ERROR_SERVICE_ALREADY_RUNNING)return e;
            }
            var sw=Stopwatch.StartNew();
            while(sw.ElapsedMilliseconds<10000) {
                SERVICE_STATUS st;
                if(!QueryServiceStatus(svc,out st))return Marshal.GetLastWin32Error();
                if(st.dwCurrentState==SERVICE_RUNNING)return 0;
                if(st.dwCurrentState==SERVICE_STOPPED)return st.dwWin32ExitCode!=0?(int)st.dwWin32ExitCode:1066;
                Thread.Sleep(120);
            }
            return 1053;
        } finally {
            if(svc!=IntPtr.Zero)CloseServiceHandle(svc);
            CloseServiceHandle(scm);
        }
    }

    static void SetFailureActions(IntPtr svc) {
        int size=Marshal.SizeOf(typeof(SC_ACTION));
        IntPtr actions=Marshal.AllocHGlobal(size*3);
        try {
            int[] delays={5000,15000,60000};
            for(int i=0;i<3;i++) {
                var a=new SC_ACTION();
                a.Type=1; // SC_ACTION_RESTART
                a.Delay=delays[i];
                Marshal.StructureToPtr(a,new IntPtr(actions.ToInt64()+i*size),false);
            }
            var fa=new SERVICE_FAILURE_ACTIONSW();
            fa.dwResetPeriod=86400;fa.cActions=3;fa.lpsaActions=actions;
            ChangeServiceFailureActions(svc,2,ref fa);
            int flag=1; // restart also after non-crash exits
            ChangeServiceFailureFlag(svc,4,ref flag);
        } finally { Marshal.FreeHGlobal(actions); }
    }

    // ================= remove =================
    static int Remove(string sid) {
        if(!IsElevated())return NotElevated;
        if(!LoginSvcPaths.ValidSid(sid))return Invalid;
        string name=LoginSvcPaths.ServiceName(sid);
        int scmError;
        if(!StopAndDeleteService(name,out scmError))throw new SetupException(ScmFailure,"service stop/delete error "+scmError);

        string pfBase=LoginSvcPaths.ProgramFilesBase;
        string installParent=LoginSvcPaths.ProgramFilesRoot;
        string installDir=LoginSvcPaths.InstallDir(sid);
        string pdBase=LoginSvcPaths.ProgramDataBase;
        string dataBase=Path.Combine(pdBase,LoginSvcPaths.DataParent);
        string dataRoot=LoginSvcPaths.DataRoot;
        string dataDir=LoginSvcPaths.DataDir(sid);
        // Remove only canonical, plain, expected paths.
        if(!SafeAncestors(pfBase,new[]{"ScreenWeave.Login",sid},installDir))return Invalid;
        if(!SafeAncestors(pdBase,new[]{"ScreenWeave","Login",sid},dataDir))return Invalid;

        bool ok=true;
        if(!DeleteTree(installDir))ok=false;
        if(!DeleteTree(dataDir))ok=false;
        TryDeleteEmpty(installParent);
        TryDeleteEmpty(dataRoot);
        TryDeleteEmpty(dataBase);
        return ok?Ok:Incomplete;
    }

    static bool DeleteTree(string path) {
        for(int attempt=0;attempt<40;attempt++) {
            if(!Directory.Exists(path))return true;
            if(!LoginSvcPaths.IsPlain(path))return false;
            try { Directory.Delete(path,true); }
            catch(IOException){Thread.Sleep(200);}
            catch(UnauthorizedAccessException){Thread.Sleep(200);}
        }
        return !Directory.Exists(path);
    }

    static void TryDeleteEmpty(string path) {
        try {
            if(!Directory.Exists(path)||!LoginSvcPaths.IsPlain(path))return;
            string[] entries=Directory.GetFileSystemEntries(path);
            if(entries.Length==0)Directory.Delete(path,false);
        } catch {}
    }

    // ================= check =================
    static int Check(string sid) {
        if(!LoginSvcPaths.ValidSid(sid))return Usage;
        string name=LoginSvcPaths.ServiceName(sid);
        string exe=Path.Combine(LoginSvcPaths.InstallDir(sid),LoginSvcPaths.ExeName);
        string dll=Path.Combine(LoginSvcPaths.InstallDir(sid),LoginSvcPaths.CoreDll);
        bool files=File.Exists(exe)&&File.Exists(dll);
        bool registered=false;int state=-1;
        IntPtr scm=OpenSCManagerW(null,null,SC_MANAGER_CONNECT);
        if(scm!=IntPtr.Zero) {
            IntPtr svc=OpenServiceW(scm,name,SERVICE_QUERY_STATUS);
            if(svc!=IntPtr.Zero) {
                SERVICE_STATUS st;
                if(QueryServiceStatus(svc,out st)){registered=true;state=(int)st.dwCurrentState;}
                CloseServiceHandle(svc);
            }
            CloseServiceHandle(scm);
        }
        // The data directory is intentionally not readable without elevation.
        string data=(IsElevated()&&Directory.Exists(LoginSvcPaths.DataDir(sid)))
            ?(File.Exists(LoginSvcPaths.IdentityPath(sid))?"protected data present":"protected data missing")
            :"protected data not inspected";
        Console.WriteLine("ScreenWeave Login service: "+(registered?("installed ("+StateName(state)+")"):"not installed"));
        Console.WriteLine("Program files: "+(files?"present":"missing or incomplete")+"; "+data);
        return files&&registered?Ok:NotInstalled;
    }

    static string StateName(int state) {
        switch(state) {
            case 1:return "stopped";
            case 2:return "starting";
            case 3:return "stopping";
            case 4:return "running";
            case 5:return "continue pending";
            case 6:return "pause pending";
            case 7:return "paused";
            default:return "unknown";
        }
    }
}
}
