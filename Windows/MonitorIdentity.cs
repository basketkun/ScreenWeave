using System;
using System.Buffers.Binary;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace ScreenWeave;

/// Read monitor metadata only at enumeration time. A connector path can change
/// after re-docking, so prefer a unique serial when the panel supplies one.
/// The raw serial and monitor device path never enter a network message.
internal static class MonitorIdentity {
    [StructLayout(LayoutKind.Sequential)]
    struct InterfaceInfo {public uint size;public Guid guid;public uint flags;public UIntPtr reserved;}
    [StructLayout(LayoutKind.Sequential)]
    struct DeviceInfo {public uint size;public Guid guid;public uint devInst;public UIntPtr reserved;}
    [DllImport("setupapi")]static extern IntPtr SetupDiCreateDeviceInfoList(IntPtr cls,IntPtr owner);
    [DllImport("setupapi",CharSet=CharSet.Unicode)]static extern bool SetupDiOpenDeviceInterfaceW(IntPtr set,string path,uint flags,ref InterfaceInfo info);
    [DllImport("setupapi")]static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr set,ref InterfaceInfo i,IntPtr detail,uint size,out uint needed,ref DeviceInfo dev);
    [DllImport("setupapi")]static extern IntPtr SetupDiOpenDevRegKey(IntPtr set,ref DeviceInfo d,uint scope,uint profile,uint key,uint access);
    [DllImport("setupapi")]static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    internal static string Digest(string value)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..24];

    public static string? FromPath(string path) {
        if(string.IsNullOrWhiteSpace(path))return null;
        var set=SetupDiCreateDeviceInfoList(IntPtr.Zero,IntPtr.Zero);
        if(set==new IntPtr(-1))return null;
        try {
            var info=new InterfaceInfo{size=(uint)Marshal.SizeOf<InterfaceInfo>()};
            var dev=new DeviceInfo{size=(uint)Marshal.SizeOf<DeviceInfo>()};
            if(!SetupDiOpenDeviceInterfaceW(set,path,0,ref info))return null;
            // A zero-length detail buffer returns the associated device info.
            SetupDiGetDeviceInterfaceDetailW(set,ref info,IntPtr.Zero,0,out var needed,ref dev);
            if(needed==0||dev.devInst==0)return null;
            using var handle=new SafeRegistryHandle(SetupDiOpenDevRegKey(set,ref dev,1,0,1,1),true);
            if(handle.IsInvalid)return null;
            using var key=RegistryKey.FromHandle(handle);
            return key.GetValue("EDID") is byte[] b?FromEdid(b):null;
        }catch(Exception ex)when(ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException or ArgumentException){return null;}
        finally{SetupDiDestroyDeviceInfoList(set);}
    }
    internal static string? FromEdid(byte[] b){
        if(b.Length<128||!b.AsSpan(0,8).SequenceEqual(new byte[]{0,255,255,255,255,255,255,0})
            ||(b.Take(128).Sum(x=>(int)x)&255)!=0)return null;
        var model=Convert.ToHexString(b,8,4);
        for(int n=54;n<=108;n+=18){
            if(b[n]!=0||b[n+1]!=0||b[n+2]!=0||b[n+3]!=0xff)continue;
            string s=Encoding.ASCII.GetString(b,n+5,13).Trim('\0',' ','\t','\r','\n');
            if(s.Length>=3&&s.All(c=>c>=32&&c<=126)&&s.Any(c=>c!='0')&&s!="UNKNOWN")
                return Digest("edid-"+model+"-"+s);
        }
        uint number=BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(12,4));
        return number==0||number==uint.MaxValue?null:Digest("edid-"+model+"-"+number);
    }
    internal static bool SelfTest(){
        var sample=new byte[128];Array.Fill(sample,(byte)255,1,6);
        void Seal(){sample[127]=unchecked((byte)-sample.Take(127).Sum(v=>(int)v));}
        Seal();if(FromEdid(sample)!=null)return false;
        sample[12]=34;Seal();var first=FromEdid(sample);
        sample[12]=35;Seal();var second=FromEdid(sample);
        sample[0]=8;
        return first!=null&&second!=null&&first!=second&&FromEdid(sample)==null;
    }
}
